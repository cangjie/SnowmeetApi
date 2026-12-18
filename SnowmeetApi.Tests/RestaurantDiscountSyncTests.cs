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
}
