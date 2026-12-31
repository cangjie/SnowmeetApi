using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public sealed class RestaurantDiscountSyncTests
{
    [Fact]
    public void ExtractDiscountsFromMeituanLatestJson_ExtractsGiftDiscountAndOddmentInYuan()
    {
        const string latestJson = """
        {
          "detail": {
            "orderBase": {
              "oddment": 250,
              "comment": ""
            },
            "discountList": [
              { "type": 1, "discountAmount": 3800, "discountInfo": "赠菜-薯条" },
              { "type": 6, "discountAmount": 2000, "discountInfo": "整单减免" }
            ]
          }
        }
        """;

        var items = RestaurantDiscountService.ExtractDiscountsFromMeituanLatestJson(latestJson);

        Assert.Equal(3, items.Count);
        Assert.Contains(items, x => x.Type == "餐饮赠菜" && x.Amount == 38.00m && x.Reason == "赠菜-薯条");
        Assert.Contains(items, x => x.Type == "餐饮减免" && x.Amount == 20.00m && x.Reason == "整单减免");
        Assert.Contains(items, x => x.Type == "餐饮抹零" && x.Amount == 2.50m);
    }

    [Fact]
    public void ExtractDiscountsFromMeituanLatestJson_ExtractsOnAccountEntertain()
    {
        const string latestJson = """
        {
          "detail": {
            "orderBase": {
              "oddment": 0,
              "comment": "老板招待"
            },
            "payList": [
              { "status": 1, "payType": 21, "payTypeName": "挂账消费", "payed": 15000 }
            ]
          }
        }
        """;

        var items = RestaurantDiscountService.ExtractDiscountsFromMeituanLatestJson(latestJson);

        var entertain = Assert.Single(items);
        Assert.Equal("餐饮招待", entertain.Type);
        Assert.Equal(150.00m, entertain.Amount);
        Assert.Equal("老板招待", entertain.Reason);
    }

    [Fact]
    public async Task SyncMeituanDiscountsToOrderAsync_SyncsWhenNoMiniProgramDiscountExists()
    {
        await using var fixture = await CoachFixture.Create();
        var order = new Order
        {
            type = "餐饮",
            total_amount = 100.0,
            paying_amount = 100.0,
            valid = 1,
            closed = 0,
            create_date = DateTime.Now,
            update_date = DateTime.Now
        };
        fixture.Db.order.Add(order);
        await fixture.Db.SaveChangesAsync();

        fixture.Db.orderPayment.Add(new OrderPayment
        {
            order_id = order.id,
            amount = 100.0,
            status = "支付成功",
            valid = 1,
            pay_method = "微信支付",
            create_date = DateTime.Now
        });
        await fixture.Db.SaveChangesAsync();

        var mtOrder = new MeituanOrder
        {
            order_no = "MT_TEST_001",
            latest_json = """
            {
              "detail": {
                "orderBase": { "oddment": 500 },
                "discountList": [ { "type": 1, "discountAmount": 2000, "discountInfo": "赠菜" } ]
              }
            }
            """
        };

        var svc = new RestaurantDiscountService(fixture.Db);
        var synced = await svc.SyncMeituanDiscountsToOrderAsync(order.id, mtOrder);

        Assert.True(synced);
        var updatedOrder = await fixture.Db.order.Include(o => o.payments).Include(o => o.discounts).SingleAsync(o => o.id == order.id);
        Assert.Equal(125.0, updatedOrder.total_amount);
        Assert.Equal(100.0, updatedOrder.totalCharge);
        Assert.Equal(2, updatedOrder.discounts.Count(d => d.valid == 1 && d.sub_biz_type == RestaurantDiscountService.MeituanSyncSubBizType));
    }

    [Fact]
    public async Task SyncMeituanDiscountsToOrderAsync_DoesNotOverwriteMiniSelfPayDiscounts()
    {
        await using var fixture = await CoachFixture.Create();
        var order = new Order
        {
            type = "餐饮",
            total_amount = 100.0,
            paying_amount = 100.0,
            valid = 1,
            closed = 0,
            create_date = DateTime.Now,
            update_date = DateTime.Now
        };
        fixture.Db.order.Add(order);
        await fixture.Db.SaveChangesAsync();

        var svc = new RestaurantDiscountService(fixture.Db);
        await svc.ApplyMiniSelfPayDiscountsAsync(
            order.id,
            80m,
            new[] { new SelfPayDiscountItem("餐饮招待", 20m, "老板招待") },
            staffId: 1);

        var mtOrder = new MeituanOrder
        {
            order_no = "MT_TEST_002",
            latest_json = """
            {
              "detail": {
                "discountList": [ { "type": 6, "discountAmount": 5000, "discountInfo": "美团减免" } ]
              }
            }
            """
        };

        var synced = await svc.SyncMeituanDiscountsToOrderAsync(order.id, mtOrder);
        Assert.False(synced);

        var updatedOrder = await fixture.Db.order.SingleAsync(o => o.id == order.id);
        Assert.Equal(1, updatedOrder.entertain);
        var validDiscounts = await fixture.Db.discount.Where(d => d.order_id == order.id && d.valid == 1).ToListAsync();
        Assert.Single(validDiscounts);
        Assert.Equal(RestaurantDiscountService.MiniSelfPaySubBizType, validDiscounts[0].sub_biz_type);
        Assert.Equal(20.0, validDiscounts[0].amount);
    }

    [Fact]
    public async Task SyncMeituanDiscountsToOrderAsync_IsIdempotentWhenDiscountsUnchanged()
    {
        await using var fixture = await CoachFixture.Create();
        var order = new Order
        {
            type = "餐饮",
            total_amount = 100.0,
            paying_amount = 100.0,
            valid = 1,
            closed = 0,
            create_date = DateTime.Now,
            update_date = DateTime.Now
        };
        fixture.Db.order.Add(order);
        await fixture.Db.SaveChangesAsync();

        var mtOrder = new MeituanOrder
        {
            order_no = "MT_TEST_IDEM",
            latest_json = """
            {
              "detail": {
                "orderBase": { "oddment": 500 },
                "discountList": [ { "type": 1, "discountAmount": 2000, "discountInfo": "赠菜" } ]
              }
            }
            """
        };

        var svc = new RestaurantDiscountService(fixture.Db);
        Assert.True(await svc.SyncMeituanDiscountsToOrderAsync(order.id, mtOrder));
        Assert.False(await svc.SyncMeituanDiscountsToOrderAsync(order.id, mtOrder));

        var allDiscounts = await fixture.Db.discount.Where(d => d.order_id == order.id).ToListAsync();
        Assert.Equal(2, allDiscounts.Count);
        Assert.All(allDiscounts, d => Assert.Equal(1, d.valid));
    }

    // 用户 2026-12-31（订单 75427）：美团备注招待、按挂账结掉的单，招待金额被加到总额上，待收还挂着全额
    static MeituanOrder EntertainedBill(decimal yuan, string comment = "【崔洋招待】,朱哥") => new()
    {
        order_no = "MT_ENTERTAIN",
        latest_json = $$$"""{"detail":{"orderBase":{"oddment":0,"comment":"{{{comment}}}"},"payList":[{"status":1,"payType":21,"payTypeName":"挂账消费","payed":{{{(int)(yuan * 100)}}} }]}}"""
    };

    static async Task<Order> SelfPayOrder(CoachFixture f, double amount, double paid = 0, bool code = true)
    {
        var order = new Order { shop = "多呆一会儿吧", type = "餐饮", order_source = RestaurantOrder.OrderSource, total_amount = amount, paying_amount = amount - paid,
            biz_date = DateTime.Now, create_date = DateTime.Now };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.restaurantOrder.Add(new RestaurantOrder { order_id = order.id, is_original = true, table_no = "厅8", amount = (decimal)amount, request_id = Guid.NewGuid().ToString() });
        if (code) f.Db.restaurantSelfPaySession.Add(new RestaurantSelfPaySession { code = "rs_v" + order.id, order_id = order.id, expire_date = DateTime.Now.AddYears(1) });
        if (paid > 0) f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, amount = paid, status = "支付成功", valid = 1, pay_method = "微信支付", create_date = DateTime.Now });
        await f.Db.SaveChangesAsync();
        return order;
    }
    static Task<Order> Load(CoachFixture f, int id) => f.NewContext().order.AsNoTracking().Include(o => o.discounts).Include(o => o.payments).SingleAsync(o => o.id == id);

    [Theory]
    [InlineData(701, 0, 701, 0, "已招待")]     // 全部招待
    [InlineData(701, 100, 601, 0, "支付成功")] // 顾客先付了 100，剩下的招待
    [InlineData(701, 0, 500, 201, "待生成")]   // 只招待一部分，剩下的还要收
    public async Task EntertainedOnAccountBillIsTakenOffWhatIsDue(double amount, double paid, double entertained, double remaining, string status)
    {
        await using var f = await CoachFixture.Create();
        var id = (await SelfPayOrder(f, amount, paid)).id;
        Assert.True(await new RestaurantDiscountService(f.NewContext()).SyncMeituanDiscountsToOrderAsync(id, EntertainedBill((decimal)entertained)));
        var order = await Load(f, id);
        Assert.Equal(amount, order.total_amount);
        Assert.Equal(remaining, order.paying_amount);
        Assert.Equal(remaining > 0 ? 0 : 1, order.dealed);
        Assert.Equal(status, order.orderStatus);
        Assert.True((await f.NewContext().restaurantSelfPaySession.AsNoTracking().SingleAsync()).stopped);
    }

    [Fact]
    public async Task ReSyncingEntertainmentNeverDeductsTwiceAndRepairsDoubledOrders()
    {
        await using var f = await CoachFixture.Create();
        var id = (await SelfPayOrder(f, 701)).id;
        await new RestaurantDiscountService(f.NewContext()).SyncMeituanDiscountsToOrderAsync(id, EntertainedBill(500));
        await new RestaurantDiscountService(f.NewContext()).SyncMeituanDiscountsToOrderAsync(id, EntertainedBill(600)); // 改成招待 600
        var order = await Load(f, id);
        Assert.Equal((701d, 101d), (order.total_amount, order.paying_amount));

        // 备注去掉招待、改成赠菜：招待减掉的要加回来
        await new RestaurantDiscountService(f.NewContext()).SyncMeituanDiscountsToOrderAsync(id, new MeituanOrder { order_no = "MT_GIFT",
            latest_json = """{"detail":{"discountList":[{"type":1,"discountAmount":2000,"discountInfo":"赠菜"}]}}""" });
        order = await Load(f, id);
        Assert.Equal((721d, 701d, 0), (order.total_amount, order.paying_amount, order.dealed));

        // 以前算错的单（总额翻倍），美团再有变化时自动改对
        var bad = (await SelfPayOrder(f, 701, code: false)).id;
        await using (var db = f.NewContext())
        {
            (await db.order.AsTracking().SingleAsync(o => o.id == bad)).total_amount = 1402;
            db.discount.Add(new Discount { order_id = bad, biz_type = "餐饮招待", sub_biz_type = "meituan_sync", amount = 701, memo = "旧备注招待", valid = 1 });
            await db.SaveChangesAsync();
        }
        await new RestaurantDiscountService(f.NewContext()).SyncMeituanDiscountsToOrderAsync(bad, EntertainedBill(701));
        order = await Load(f, bad);
        Assert.Equal((701d, 0d, 1), (order.total_amount, order.paying_amount, order.dealed));
    }

    // 用户 2026-12-31：生成了收款码就应该是待支付，不能还显示待生成
    [Fact]
    public async Task OrderWithACollectCodeIsWaitingForPayment()
    {
        await using var f = await CoachFixture.Create();
        var withCode = (await SelfPayOrder(f, 50)).id;
        var without = (await SelfPayOrder(f, 60, code: false)).id;
        await using (var db = f.NewContext())
        {
            (await db.restaurantSelfPaySession.AsTracking().SingleAsync()).stopped = true; // 码作废了也算出过
            await db.SaveChangesAsync();
        }
        var controller = new SnowmeetApi.Controllers.OrderController(f.NewContext(), f.Config, new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() });
        var response = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today, "session-1", null);
        var items = ((ApiResult<SnowmeetApi.Controllers.OrderController.PagedOrderResult>)((Microsoft.AspNetCore.Mvc.OkObjectResult)response.Result!).Value!).data!.items;
        Assert.Equal("待支付", items.Single(o => o.id == withCode).orderStatus);
        Assert.Equal("待生成", items.Single(o => o.id == without).orderStatus);
        var detail = await controller.GetOrderByStaff(withCode, "session-1");
        Assert.Equal("待支付", ((ApiResult<Order?>)((Microsoft.AspNetCore.Mvc.OkObjectResult)detail.Result!).Value!).data!.orderStatus);
    }
}
