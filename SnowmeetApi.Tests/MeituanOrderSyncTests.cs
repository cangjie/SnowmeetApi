using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers.Fnb;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanOrderSyncTests
{
    static async Task<(int orderId, int roId)> SeedMiniOrderAsync(
        ApplicationDBContext db,
        string code,
        string tableNo,
        decimal roAmount,
        DateTime anchorTime,
        decimal? billAmount = null,
        bool isTest = false,
        bool paid = true)
    {
        var ord = new SnowmeetApi.Models.Order
        {
            code = code,
            type = "餐饮",
            shop = "多呆一会儿吧",
            total_amount = (double)roAmount,
            valid = 1,
            dealed = 1,
            is_test = isTest ? 1 : 0,
            create_date = anchorTime
        };
        db.order.Add(ord);
        await db.SaveChangesAsync();

        var ro = new RestaurantOrder
        {
            order_id = ord.id,
            table_no = tableNo,
            amount = roAmount,
            deleted = false,
            checkout_time = anchorTime,
            request_id = Guid.NewGuid().ToString("N"),
            create_date = anchorTime
        };
        db.restaurantOrder.Add(ro);

        if (paid)
        {
            db.orderPayment.Add(new OrderPayment
            {
                order_id = ord.id,
                pay_method = "微信支付",
                amount = (double)roAmount,
                status = "支付成功",
                valid = 1,
                paid_date = anchorTime,
                create_date = anchorTime
            });
        }

        if (billAmount.HasValue || !paid)
        {
            db.restaurantSelfPaySession.Add(new RestaurantSelfPaySession
            {
                code = "rs_v" + Guid.NewGuid().ToString("N")[..31],
                staff_id = 65,
                order_id = ord.id,
                bill_amount = billAmount,
                create_date = anchorTime,
                expire_date = anchorTime.AddMinutes(2)
            });
        }

        await db.SaveChangesAsync();
        return (ord.id, ro.id);
    }

    static MeituanOrderSyncService.SyncOrderItem MtItem(
        string orderNo,
        string tableName,
        decimal amount,
        decimal receivable,
        decimal payed,
        DateTime orderTime,
        DateTime? checkoutTime,
        int status = 300,
        string payTypes = "自定义记账-易龙雪聚小程序-微信（自）",
        string hash = "h1",
        int version = 1) => new()
    {
        order_no = orderNo,
        meituan_order_id = "MT_" + orderNo,
        business_date = (checkoutTime ?? orderTime).ToString("yyyy-MM-dd"),
        kind = "店内",
        source_name = "扫码点餐",
        status = status,
        status_name = status == 200 ? "未结账" : "已结账",
        raw_table_name = tableName,
        amount = amount,
        receivable = receivable,
        payed = payed,
        income = payed,
        discount = amount - receivable,
        pay_type_names = payTypes,
        order_time = orderTime.ToString("yyyy-MM-dd HH:mm:ss"),
        checkout_time = checkoutTime?.ToString("yyyy-MM-dd HH:mm:ss"),
        version = version,
        content_hash = hash,
        latest_json = "{}"
    };

    [Fact]
    public async Task MatchTiers_CoverL1BillAmount_L2Delay_L3Split_L4Diff_L5CrossTable_AndExcludesNonMini()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();

        // L1: bill_amount matches Meituan (255), even though customer underpaid 240
        var (_, roL1) = await SeedMiniOrderAsync(db, "QJ_L1", "厅2", 240m, new DateTime(2026, 12, 9, 19, 32, 14), billAmount: 255m);
        // L2: 95 minutes earlier than Meituan checkout, amount matches
        var (_, roL2) = await SeedMiniOrderAsync(db, "QJ_L2", "厅6", 311m, new DateTime(2026, 12, 7, 19, 52, 20));
        // L3: split payment 137 + 5 = 142
        var (_, roL3a) = await SeedMiniOrderAsync(db, "QJ_L3A", "厅1", 137m, new DateTime(2026, 12, 7, 19, 59, 35));
        var (_, roL3b) = await SeedMiniOrderAsync(db, "QJ_L3B", "厅1", 5m, new DateTime(2026, 12, 7, 20, 0, 19));
        // L4: amount differs (500 vs 334) on unique table in tight window
        var (_, roL4) = await SeedMiniOrderAsync(db, "QJ_L4", "厅2", 500m, new DateTime(2026, 12, 8, 20, 51, 11));
        // L5: table differs (散台 vs 卡3), amount and time match within 15m
        var (_, roL5) = await SeedMiniOrderAsync(db, "QJ_L5", "散台", 188m, new DateTime(2026, 12, 9, 20, 10, 0));

        var svc = new MeituanOrderSyncService(f.NewContext());
        var batch = new MeituanOrderSyncService.SyncBatchRequest
        {
            orders = new()
            {
                MtItem("MT_L1", "【厅2】", 266m, 255m, 255m, new DateTime(2026, 12, 9, 18, 40, 0), new DateTime(2026, 12, 9, 19, 48, 52)),
                MtItem("MT_L2", "【厅6】", 311m, 311m, 311m, new DateTime(2026, 12, 7, 18, 43, 5), new DateTime(2026, 12, 7, 21, 27, 30)),
                MtItem("MT_L3", "【厅1】", 166m, 142m, 142m, new DateTime(2026, 12, 7, 18, 51, 46), new DateTime(2026, 12, 7, 21, 27, 15)),
                MtItem("MT_L4", "【厅2】", 582m, 334m, 334m, new DateTime(2026, 12, 8, 18, 35, 55), new DateTime(2026, 12, 8, 21, 11, 38)),
                MtItem("MT_L5", "【卡3】", 188m, 188m, 188m, new DateTime(2026, 12, 9, 19, 30, 0), new DateTime(2026, 12, 9, 20, 15, 0)),
                MtItem("MT_GUA", "【厅3】", 258m, 258m, 258m, new DateTime(2026, 12, 9, 17, 31, 0), new DateTime(2026, 12, 9, 19, 34, 0), payTypes: "挂账消费"),
            }
        };

        var res = await svc.MatchAndSyncAsync(batch);

        Assert.Equal(5, res.matched_new);
        Assert.Equal(1, res.unmatched);

        var byNo = res.results.ToDictionary(r => r.order_no);
        Assert.Equal("L1", byNo["MT_L1"].match_tier);
        Assert.Equal(new[] { roL1 }, byNo["MT_L1"].restaurant_order_ids);
        Assert.Equal(-15m, byNo["MT_L1"].amount_diff);

        Assert.Equal("L2", byNo["MT_L2"].match_tier);
        Assert.Equal(new[] { roL2 }, byNo["MT_L2"].restaurant_order_ids);

        Assert.Equal("L3", byNo["MT_L3"].match_tier);
        Assert.Equal(new[] { roL3a, roL3b }, byNo["MT_L3"].restaurant_order_ids.OrderBy(x => x));

        Assert.Equal("L4", byNo["MT_L4"].match_tier);
        Assert.Equal(new[] { roL4 }, byNo["MT_L4"].restaurant_order_ids);
        Assert.Equal(166m, byNo["MT_L4"].amount_diff);

        Assert.Equal("L5", byNo["MT_L5"].match_tier);
        Assert.Equal(new[] { roL5 }, byNo["MT_L5"].restaurant_order_ids);

        Assert.False(byNo["MT_GUA"].linked);
    }

    [Fact]
    public async Task UpdatesRecordFieldLevelModLogs_AndAreIdempotent()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        await SeedMiniOrderAsync(db, "QJ_U1", "卡1", 498m, new DateTime(2026, 12, 9, 19, 48, 0), billAmount: 498m);

        var svc = new MeituanOrderSyncService(f.NewContext());
        var first = MtItem("MT_U1", "【卡1】", 517m, 498m, 498m, new DateTime(2026, 12, 9, 18, 24, 0), new DateTime(2026, 12, 9, 19, 48, 30), hash: "h1", version: 1);
        var r1 = await svc.MatchAndSyncAsync(new() { orders = new() { first } });
        Assert.Equal(1, r1.matched_new);

        // Idempotent re-push
        var r1Again = await svc.MatchAndSyncAsync(new() { orders = new() { first } });
        Assert.Equal(1, r1Again.unchanged);

        // Update with field-level diff
        var diffDoc = JsonDocument.Parse("[{\"path\":\"detail.orderBase.receivable\",\"old\":49800,\"new\":48000},{\"path\":\"detail.orderBase.comment\",\"old\":\"\",\"new\":\"抹零\"}]");
        var updated = MtItem("MT_U1", "【卡1】", 517m, 480m, 480m, new DateTime(2026, 12, 9, 18, 24, 0), new DateTime(2026, 12, 9, 19, 50, 0), hash: "h2", version: 2);
        updated.changes = new()
        {
            new()
            {
                at = "2026-12-09 19:50:10",
                version = 2,
                items = new() { "应收 498.00→480.00", "整单备注 →抹零" },
                diff = new()
                {
                    new() { path = "detail.orderBase.receivable", old = diffDoc.RootElement[0].GetProperty("old").Clone(), @new = diffDoc.RootElement[0].GetProperty("new").Clone() },
                    new() { path = "detail.orderBase.comment", old = diffDoc.RootElement[1].GetProperty("old").Clone(), @new = diffDoc.RootElement[1].GetProperty("new").Clone() },
                }
            }
        };

        var r2 = await svc.MatchAndSyncAsync(new() { orders = new() { updated } });
        Assert.Equal(1, r2.updated);

        var verifyDb = f.NewContext();
        var mt = await verifyDb.meituanOrder.SingleAsync(x => x.order_no == "MT_U1");
        Assert.Equal(2, mt.current_version);
        Assert.Equal(480m, mt.receivable);

        var logs = await verifyDb.meituanOrderModLog.Where(x => x.order_no == "MT_U1").OrderBy(x => x.id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.Equal("detail.orderBase.receivable", logs[0].field_name);
        Assert.Equal("49800", logs[0].prev_value);
        Assert.Equal("48000", logs[0].current_value);
        Assert.Equal("detail.orderBase.comment", logs[1].field_name);
        Assert.Equal("抹零", logs[1].current_value);
    }

    [Fact]
    public async Task AmbiguousCandidates_DoNotAutoLink()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        await SeedMiniOrderAsync(db, "QJ_A1", "卡1", 100m, new DateTime(2026, 12, 9, 19, 0, 0));
        await SeedMiniOrderAsync(db, "QJ_A2", "卡1", 100m, new DateTime(2026, 12, 9, 19, 5, 0));

        var svc = new MeituanOrderSyncService(f.NewContext());
        var res = await svc.MatchAndSyncAsync(new()
        {
            orders = new()
            {
                MtItem("MT_AMB", "【卡1】", 100m, 100m, 100m, new DateTime(2026, 12, 9, 18, 40, 0), new DateTime(2026, 12, 9, 19, 10, 0))
            }
        });

        Assert.Equal(0, res.matched_new);
        Assert.Equal(1, res.unmatched);
        Assert.Contains("歧义", res.results[0].match_reason);
    }
}
