using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class RestaurantOnAccountTests
{
    private static (ApplicationDBContext db, SqliteConnection conn) CreateDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(conn)
            .Options;
        var db = new ApplicationDBContext(options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    [Fact]
    public async Task Sync_AutoCreatesUnconfirmedOnAccount_AndRespectsCutoffAndIdempotency()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        var svc = new MeituanOrderSyncService(db);

        var req = new MeituanOrderSyncService.SyncBatchRequest
        {
            orders = new List<MeituanOrderSyncService.SyncOrderItem>
            {
                new()
                {
                    order_no = "170549072611300001",
                    meituan_order_id = "1",
                    business_date = "2026-11-30",
                    kind = "店内",
                    status = 300,
                    status_name = "已结账",
                    raw_table_name = "【厅1】",
                    amount = 100m,
                    receivable = 100m,
                    payed = 100m,
                    pay_type_names = "挂账消费",
                    on_account_name = "老账",
                    on_account_amount = 100m
                },
                new()
                {
                    order_no = "170549072612140006",
                    meituan_order_id = "2",
                    business_date = "2026-12-14",
                    kind = "店内",
                    status = 300,
                    status_name = "已结账",
                    raw_table_name = "【厅5】",
                    amount = 268m,
                    receivable = 268m,
                    payed = 268m,
                    pay_type_names = "挂账消费",
                    on_account_name = "崔洋",
                    on_account_amount = 268m,
                    checkout_time = "2026-12-14 20:15:00"
                }
            }
        };

        var res = await svc.MatchAndSyncAsync(req);
        Assert.Equal(1, res.matched_new);
        Assert.Equal(1, res.unmatched);

        var order = await db.order.AsNoTracking().SingleAsync();
        Assert.Equal("挂账", order.pay_option);
        Assert.Null(order.member_id);
        Assert.Null(order.staff_id);
        Assert.Equal(268d, order.total_amount);
        Assert.Equal(268d, order.paying_amount);
        Assert.Equal(0, order.dealed);

        var ro = await db.restaurantOrder.AsNoTracking().SingleAsync();
        Assert.True(ro.is_on_account);
        Assert.Equal("unconfirmed", ro.on_account_confirm_status);
        Assert.Equal("崔洋", ro.on_account_name);
        Assert.Equal("厅5", ro.table_no);

        order.restaurantInfo = ro;
        Assert.Equal("挂账未结", order.orderStatus);

        // Idempotent re-sync
        var res2 = await svc.MatchAndSyncAsync(new MeituanOrderSyncService.SyncBatchRequest { orders = new() { req.orders[1] } });
        Assert.Equal(0, res2.matched_new);
        Assert.Equal(1, res2.unchanged);
        Assert.Equal(1, await db.order.CountAsync());
    }

    [Fact]
    public async Task ConfirmOnAccount_BindsMemberAndStaff()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;

        var staff = new Staff { id = 10, name = "收银员A", title_level = 100 };
        var member = new Member { id = 200, real_name = "崔洋", cell = "13900001129", valid = 1 };
        db.staff.Add(staff);
        db.member.Add(member);
        var order = new SnowmeetApi.Models.Order
        {
            shop = "多呆一会儿吧",
            type = "餐饮",
            code = "QJ_CY_261214_00001",
            order_source = RestaurantOrder.OrderSource,
            pay_option = "挂账",
            total_amount = 136d,
            paying_amount = 136d,
            dealed = 0,
            valid = 1
        };
        db.order.Add(order);
        await db.SaveChangesAsync();

        db.restaurantOrder.Add(new RestaurantOrder
        {
            order_id = order.id,
            is_original = true,
            table_no = "散1",
            amount = 136m,
            is_on_account = true,
            on_account_confirm_status = "unconfirmed",
            on_account_name = "崔洋",
            request_id = "mt:170549072612120008"
        });
        await db.SaveChangesAsync();

        var oaSvc = new RestaurantOnAccountService(db);
        var created = await oaSvc.CreateConfirmAsync(order.id, staff.id);
        Assert.StartsWith("oa_", created.code);

        var confirmed = await oaSvc.ConfirmByCustomerAsync(created.code, member);
        Assert.Equal("confirmed", confirmed.status);

        var updatedOrder = await db.order.AsNoTracking().SingleAsync(o => o.id == order.id);
        Assert.Equal(member.id, updatedOrder.member_id);
        Assert.Equal(staff.id, updatedOrder.staff_id);
        Assert.True(updatedOrder.wechat_unverified);

        var updatedRo = await db.restaurantOrder.AsNoTracking().SingleAsync(r => r.order_id == order.id);
        Assert.Equal("confirmed", updatedRo.on_account_confirm_status);
        Assert.Equal(member.id, updatedRo.on_account_confirmed_member_id);
        Assert.Equal(staff.id, updatedRo.on_account_confirmed_staff_id);
    }

    [Fact]
    public async Task SelfPayOnAccount_CreateScanConfirm_CreatesConfirmedOrder_AndMatchesLaterMeituanOrderWithoutDuplicate()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;

        var staff = new Staff { id = 11, name = "收银员B", title_level = 100 };
        var member = new Member { id = 201, real_name = "张三", cell = "13800002222", valid = 1 };
        var otherMember = new Member { id = 202, real_name = "李四", cell = "13800003333", valid = 1 };
        db.staff.Add(staff);
        db.member.AddRange(member, otherMember);

        var session = new RestaurantSelfPaySession
        {
            code = "rs_g" + Guid.NewGuid().ToString("N")[..31],
            staff_id = staff.id,
            tables_json = "{\"version\":2,\"tables\":[{\"tableNo\":\"包1\",\"amount\":null}],\"allocationMode\":\"first\"}",
            bill_amount = 18m,
            create_date = DateTime.Now,
            expire_date = DateTime.Now.AddMinutes(5)
        };
        db.restaurantSelfPaySession.Add(session);
        await db.SaveChangesAsync();

        var oaSvc = new RestaurantOnAccountService(db);
        var view = await oaSvc.GetCustomerViewAsync(session.code, member);
        Assert.Equal("pending", view.status);
        Assert.Equal("包1", view.tableNo);
        Assert.Equal(18m, view.totalAmount);

        var scannedSession = await db.restaurantSelfPaySession.AsNoTracking().SingleAsync(x => x.id == session.id);
        Assert.NotNull(scannedSession.scan_date);

        var confirmed = await oaSvc.ConfirmByCustomerAsync(session.code, member);
        Assert.Equal("confirmed", confirmed.status);
        Assert.True(confirmed.orderId > 0);

        var order = await db.order.AsNoTracking().SingleAsync(o => o.id == confirmed.orderId);
        Assert.Equal("挂账", order.pay_option);
        Assert.Equal(member.id, order.member_id);
        Assert.Equal(staff.id, order.staff_id);
        Assert.Equal(18d, order.paying_amount);
        Assert.Equal(0, order.dealed);

        // Idempotent for same member, rejected for another member
        var confirmedAgain = await oaSvc.ConfirmByCustomerAsync(session.code, member);
        Assert.Equal(order.id, confirmedAgain.orderId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => oaSvc.ConfirmByCustomerAsync(session.code, otherMember));

        // Subsequent Meituan sync matches existing confirmed order instead of auto-creating a duplicate
        var syncSvc = new MeituanOrderSyncService(db);
        var syncRes = await syncSvc.MatchAndSyncAsync(new MeituanOrderSyncService.SyncBatchRequest
        {
            orders = new List<MeituanOrderSyncService.SyncOrderItem>
            {
                new()
                {
                    order_no = "170549072612160002",
                    meituan_order_id = "2002",
                    business_date = DateTime.Today.ToString("yyyy-MM-dd"),
                    kind = "店内",
                    status = 300,
                    status_name = "已结账",
                    raw_table_name = "【包1】",
                    amount = 18m,
                    receivable = 18m,
                    payed = 18m,
                    pay_type_names = "挂账消费",
                    on_account_name = "张三",
                    on_account_amount = 18m,
                    checkout_time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                }
            }
        });
        Assert.Equal(1, syncRes.matched_new);
        Assert.Equal(1, await db.order.CountAsync());
        Assert.Single(syncRes.results[0].order_ids, order.id);
    }
}
