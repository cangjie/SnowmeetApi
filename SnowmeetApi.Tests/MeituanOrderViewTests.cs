using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.Fnb;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanOrderViewTests
{
    sealed class StubHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }

    static MeituanCollectorTriggerClient.TriggerConfig Cfg() => new()
    {
        url = "http://172.31.40.36:9223",
        token = "tok-secret-123"
    };

    [Theory]
    [InlineData(0, 1, "普通", 0, true, "已支付")]
    [InlineData(0, 1, "挂账", 0, true, "已支付")]
    [InlineData(0, 0, "普通", 0, true, "部分支付")]
    [InlineData(0, 0, "挂账", 0, false, "已挂账")]
    [InlineData(0, 1, "普通", 1, false, "已招待")]
    [InlineData(0, 1, "普通", 0, false, "已完成")]
    [InlineData(0, 0, "普通", 1, false, "未支付")]
    [InlineData(1, 1, "普通", 0, true, "已关闭")]
    public void MiniOrderStateDescribesWhetherTheOrderIsSettled(int closed, int dealed, string payOption, int entertain, bool hasPaid, string expected)
        => Assert.Equal(expected, MeituanOrderViewService.MiniOrderState(closed, dealed, payOption, entertain, hasPaid));

    [Theory]
    [InlineData("\"cateId\":227767223", "酒水", true)]
    [InlineData("\"cateId\":228212795", "饮料", true)]
    [InlineData("\"cateId\":228143859", "咖啡", true)]
    [InlineData("\"cateId\":\"277336786\"", "特调饮品", true)]
    [InlineData("\"cateId\":228255396", "炒菜", false)]
    [InlineData("\"cateId\":1,\"cateName\":\"酒水\"", "酒水", true)]
    [InlineData("\"cateId\":227767223,\"cateName\":\"改名后\"", "改名后", false)]
    [InlineData("\"cateId\":999", "", false)]
    [InlineData("\"cateId\":null", "", false)]
    [InlineData("\"count\":1", "", false)]
    public void ParseDetail_ResolvesCategoryAndRateDiscountExclusion(string fields, string category, bool excluded)
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{\"itemList\":[{\"name\":\"菜\",\"price\":100,\"totalPrice\":100,\"status\":2," + fields + "}]}");
        var dish = Assert.Single(MeituanOrderViewService.ParseDetail(doc.RootElement).Dishes);
        Assert.Equal(category, dish.categoryName);
        Assert.Equal(excluded, dish.noRateDiscount);
    }

    [Fact]
    public void ParseDetail_ExtractsNormalGiftReturnedSpecsAttrsAndDiscounts()
    {
        string rawDetail = """
        {
          "orderBase": {
            "orderNo": "MT100",
            "peopleCount": 4
          },
          "discountList": [
            {
              "discountInfo": "赠菜",
              "discountAmount": 400,
              "detail": "{\"actualUsedDiscountPlanList\":[{\"conditionGoodsList\":[{\"goodsNo\":\"g_gift_1\"}]}]}"
            },
            {
              "discountInfo": "赠菜",
              "discountAmount": 300,
              "detail": "{}"
            }
          ],
          "itemList": [
            {
              "name": "豆腐牛腩",
              "spuName": "豆腐牛腩",
              "specs": "大份",
              "attrs": "[{\"name\":\"做法\",\"values\":[{\"value\":\"微辣\"}]}]",
              "unit": "份",
              "count": 1.0,
              "price": 7800,
              "actualPrice": 7800,
              "totalPrice": 7800,
              "status": 2,
              "itemNo": "g_norm_1",
              "comment": "",
              "reason": ""
            },
            {
              "name": "炭烤卤猪耳",
              "spuName": "炭烤卤猪耳",
              "specs": "",
              "attrs": "[]",
              "unit": "串",
              "count": 2.0,
              "price": 400,
              "actualPrice": 0,
              "totalPrice": 0,
              "status": 2,
              "itemNo": "g_gift_1",
              "comment": "",
              "reason": ""
            },
            {
              "name": "油炸花生米",
              "spuName": "油炸花生米",
              "specs": "",
              "attrs": "[]",
              "unit": "份",
              "count": 1.0,
              "price": 1800,
              "actualPrice": 1800,
              "totalPrice": 1800,
              "status": 3,
              "itemNo": "g_ret_1",
              "comment": "",
              "reason": "换辣卤花生"
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(rawDetail);
        var parsed = MeituanOrderViewService.ParseDetail(doc.RootElement);

        Assert.Equal(4, parsed.PeopleCount);
        Assert.Equal(2, parsed.NormalDishCount);
        Assert.Equal(1, parsed.ReturnedDishCount);

        var disc = Assert.Single(parsed.Discounts);
        Assert.Equal("赠菜", disc.name);
        Assert.Equal(7.00m, disc.amount);

        Assert.Equal(3, parsed.Dishes.Count);
        Assert.Equal("豆腐牛腩", parsed.Dishes[0].name);
        Assert.Equal("大份", parsed.Dishes[0].specs);
        Assert.Equal("微辣", parsed.Dishes[0].attrsText);
        Assert.Equal(78.00m, parsed.Dishes[0].totalPrice);
        Assert.False(parsed.Dishes[0].isGift);
        Assert.False(parsed.Dishes[0].isReturned);

        Assert.True(parsed.Dishes[1].isGift);
        Assert.False(parsed.Dishes[1].isReturned);
        Assert.Equal(4.00m, parsed.Dishes[1].unitPrice);
        Assert.Equal(0m, parsed.Dishes[1].totalPrice);

        Assert.True(parsed.Dishes[2].isReturned);
        Assert.False(parsed.Dishes[2].isGift);
        Assert.Equal("换辣卤花生", parsed.Dishes[2].reason);
    }

    static string Op(string time, string who, string text) => JsonSerializer.Serialize(new
    {
        operateTime = new DateTimeOffset(DateTime.Parse("2026-12-24 " + time), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
        creatorName = who, description = text
    });

    static List<RestaurantOperationLog.Event> MeituanEvents(params string[] ops)
    {
        using var doc = JsonDocument.Parse("{\"opLogList\":[" + string.Join(",", ops.Reverse()) + "]}");
        return RestaurantOperationLog.FromMeituan(doc.RootElement, new DateTime(2026, 12, 24, 18, 24, 18), null);
    }

    [Fact]
    public void OperationLog_HidesOrderedDishesAndSkipsPrintingNoise()
    {
        var log = MeituanEvents(
            Op("18:20:00", "收银员", "开台：【厅4】"),
            Op("18:24:18", "顾客/系统", "接单"),
            Op("18:24:18", "顾客/系统", "下单制作：帕斯雀牛肉披萨x1"),
            Op("18:34:08", "收银员", "下单制作：沙棘饮x2"),
            Op("18:34:29", "顾客/系统", "下单制作：沙葱炒羊肉x1"),
            Op("18:34:40", "顾客/系统", "下单制作：米饭x1"),
            Op("18:34:43", "收银员", "退菜-取消打印退菜单：沙棘饮x2"),
            Op("18:34:48", "收银员", "退菜：沙棘饮x2（原因:多点)(￥12.00)"),
            Op("18:40:00", "收银员", "转台：【厅4】转【厅1】"),
            Op("20:20:00", "收银员", "打印小票：客单"),
            Op("20:24:18", "收银员", "结账：订单金额:￥250.00,  优惠合计:-￥10.00，(赠菜：-￥10.00),支付合计:￥240.00 (挂账消费:￥240.00)"),
            Op("20:25:00", "收银员", "反结账：更换结账方式"),
            Op("20:25:01", "收银员", "退款：挂账消费:￥240.00"));
        Assert.Equal(new[] { "开台|【厅4】", "顾客下单|", "收银员加菜|", "顾客加菜|", "收银员退菜|沙棘饮x2，多点，¥12.00", "转台|【厅4】转【厅1】",
            "收银机结账|¥240.00", "反结账|更换结账方式", "收银机退款|挂账消费:¥240.00" }, log.Select(x => x.Name + "|" + x.Detail));
        Assert.Equal(new DateTime(2026, 12, 24, 18, 24, 18), log[1].Time);
    }

    [Fact]
    public void OperationLog_DropsAuxiliaryUnitFromReturnedDish() =>
        Assert.Equal("豆腐牛腩x1，多点，¥78.00", MeituanEvents(Op("16:15:20", "收银员", "退菜：豆腐牛腩x1（原因:多点)(￥78.00)(辅助单位：0.0克)"))
            .Single(x => x.Name == "收银员退菜").Detail);

    [Fact]
    public void OperationLog_FallsBackToOrderAndCheckoutTimes()
    {
        var opened = new DateTime(2026, 12, 24, 18, 0, 0);
        var log = RestaurantOperationLog.FromMeituan(default, opened, opened.AddHours(1));
        Assert.Equal(new[] { "下单", "收银机结账" }, log.Select(x => x.Name));
    }

    [Fact]
    public async Task OperationLog_MergesMiniProgramStepsOnlyWhenAsked()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        var t = new DateTime(2026, 12, 24, 20, 22, 26);
        var order = new SnowmeetApi.Models.Order { code = "OPLOG", shop = "崇礼旗舰店", type = "餐饮", create_date = t };
        db.order.Add(order);
        var mt = new MeituanOrder { order_no = "MT_LOG", business_date = t.Date, kind = "店内", status = 300, order_time = t.AddHours(-2),
            checkout_time = t.AddMinutes(2), latest_json = "{\"detail\":{}}" };
        db.meituanOrder.Add(mt);
        await db.SaveChangesAsync();
        db.meituanOrderLink.Add(new MeituanOrderLink { meituan_order_id = mt.id, meituan_order_no = mt.order_no, order_id = order.id, match_tier = "L1", active = true });
        db.restaurantSelfPaySession.Add(new RestaurantSelfPaySession { code = "rs_log", staff_id = 1, order_id = order.id, create_date = t.AddMilliseconds(200),
            scan_date = t.AddSeconds(50), expire_date = t.AddHours(1) });
        db.orderPayment.AddRange(
            new OrderPayment { order_id = order.id, pay_method = "微信支付", amount = 240, status = "支付成功", paid_date = t.AddSeconds(70) },
            new OrderPayment { order_id = order.id, pay_method = "微信支付", amount = 1, status = "待支付" });
        await db.SaveChangesAsync();

        var svc = new MeituanOrderViewService(f.NewContext());
        var log = Assert.Single(await svc.GetByOrderIdAsync(order.id, includeOperations: true)).operations;
        Assert.Equal(new[] { "下单", "店员出收款码", "顾客扫码", "微信支付成功", "收银机结账" }, log.Select(x => x.name));
        Assert.Equal("2026-12-24 20:23:36", log[3].time);
        Assert.Equal("¥240.00", log[3].detail);
        Assert.Empty(Assert.Single(await svc.GetByOrderIdAsync(order.id)).operations);
    }

    [Fact]
    public async Task ViewService_BuildsListSummariesAndLineDetailViews()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();

        var mt1 = new MeituanOrder
        {
            order_no = "MT_A",
            meituan_order_id = "1",
            business_date = new DateTime(2026, 12, 9),
            kind = "店内",
            status = 300,
            status_name = "已结账",
            raw_table_name = "【厅3】",
            table_no = "厅3",
            amount = 264m,
            receivable = 250m,
            payed = 250m,
            discount = 14m,
            pay_type_names = "自定义记账-易龙雪聚小程序-微信（自）",
            order_time = new DateTime(2026, 12, 9, 19, 10, 0),
            checkout_time = new DateTime(2026, 12, 9, 20, 20, 0),
            current_version = 1,
            content_hash = "h1",
            latest_json = """
            {"detail":{"orderBase":{"peopleCount":3},"discountList":[{"discountInfo":"赠菜","discountAmount":1400,"detail":"{}"}],"itemList":[{"name":"锅包肉","specs":"","attrs":"[]","unit":"份","count":1,"price":6500,"actualPrice":6500,"totalPrice":6500,"status":2,"itemNo":"x1","comment":"","reason":""}]}}
            """
        };
        db.meituanOrder.Add(mt1);
        await db.SaveChangesAsync();

        db.meituanOrderLink.AddRange(
            new MeituanOrderLink
            {
                meituan_order_id = mt1.id,
                meituan_order_no = mt1.order_no,
                order_id = 74190,
                restaurant_order_id = 38,
                match_tier = "L1",
                match_reason = "桌号+bill_amount一致",
                amount_diff = 0m,
                active = true
            },
            new MeituanOrderLink
            {
                meituan_order_id = mt1.id,
                meituan_order_no = mt1.order_no,
                order_id = 74191,
                restaurant_order_id = 39,
                match_tier = "L3",
                match_reason = "拆分支付匹配",
                amount_diff = 12.50m,
                active = true
            });
        await db.SaveChangesAsync();

        var svc = new MeituanOrderViewService(f.NewContext());
        var summaries = await svc.GetListSummariesAsync(new[] { 74190, 74191, 99999 });

        Assert.True(summaries.ContainsKey(74190));
        Assert.False(summaries[74190].hasAmountDiff);
        Assert.False(summaries[74190].hasGift);
        Assert.Equal("已结账", summaries[74190].firstStatusName);
        Assert.Equal(250m, summaries[74190].totalPayed);
        Assert.True(MeituanOrderViewService.HasGiftInLatestJson("""{"detail":{"itemList":[{"name":"毛豆","price":100,"actualPrice":0,"totalPrice":0,"status":2}]}}"""));

        Assert.True(summaries[74191].hasAmountDiff);
        Assert.Equal(12.50m, summaries[74191].totalAmountDiff);
        Assert.False(summaries.ContainsKey(99999));

        var details = await svc.GetByOrderIdAsync(74190);
        var d = Assert.Single(details);
        Assert.Equal(38, d.restaurantOrderId);
        Assert.Equal("L1", d.matchTier);
        Assert.Equal(3, d.peopleCount);
        Assert.Single(d.dishes);
        Assert.Equal("锅包肉", d.dishes[0].name);
        Assert.Single(d.discounts);
    }

    [Fact]
    public async Task TableUnpaidOrders_HandlesRefreshOfflineAndAuth()
    {
        await using var f = await CoachFixture.Create();
        var monitor = new MeituanCollectorMonitor(_ => Task.FromResult(true));

        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/trigger/today")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"orders\":3}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "ok": true,
                  "table": "厅2",
                  "normalized_table": "厅2",
                  "fetched_at": "2026-12-09 22:30:00",
                  "last_round_at": "2026-12-09 22:29:50",
                  "round_running": false,
                  "waiting_login": false,
                  "orders": [
                    {
                      "order_no": "170549072612090099",
                      "business_date": "2026-12-09",
                      "raw_table_name": "【厅2】",
                      "table_no": "厅2",
                      "updated_at": "2026-12-09 22:29:49",
                      "captured_at": "2026-12-09 22:29:48",
                      "version": 1,
                      "detail": {
                        "orderBase": {
                          "orderNo": "170549072612090099",
                          "status": 200,
                          "statusName": "未结账",
                          "peopleCount": 2,
                          "amount": 13600,
                          "receivable": 12800,
                          "discount": 800,
                          "payed": 0,
                          "orderTime": 1796821800000
                        },
                        "itemList": [
                          {"name": "锅包肉", "specs": "", "attrs": "[]", "unit": "份", "count": 1, "price": 6500, "actualPrice": 6500, "totalPrice": 6500, "status": 2, "itemNo": "a1", "comment": "", "reason": ""}
                        ],
                        "discountList": []
                      }
                    }
                  ]
                }
                """, Encoding.UTF8, "application/json")
            };
        });

        var trigger = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);
        var ctrl = new MeituanCollectorController(monitor, trigger, f.NewContext())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Unauthenticated / non-staff fails with 401
        Assert.IsType<UnauthorizedResult>((await ctrl.TableUnpaidOrders(tableNo: "厅2", sessionKey: null)).Result);
        Assert.IsType<UnauthorizedResult>((await ctrl.TableUnpaidOrders(tableNo: "厅2", sessionKey: "bad-session")).Result);
        Assert.IsType<UnauthorizedResult>((await ctrl.TableUnpaidOrders(tableNo: "厅2", sessionKey: "session-3")).Result);

        // Staff session-7 (seeded in CoachFixture, title_level = 100) succeeds
        var action = await ctrl.TableUnpaidOrders(tableNo: "【厅2】", sessionKey: "session-7", refresh: true);
        var okObj = Assert.IsType<OkObjectResult>(action.Result);
        var payload = Assert.IsType<ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>>(okObj.Value);
        Assert.Equal(0, payload.code);
        Assert.True(payload.data.collectorOnline);
        Assert.Equal("2026-12-09 22:29:50", payload.data.lastRoundAt);
        var orderView = Assert.Single(payload.data.orders);
        Assert.Equal("170549072612090099", orderView.orderNo);
        Assert.Equal(128.00m, orderView.receivable);
        Assert.Equal("2026-12-09 22:29:48", orderView.capturedAt);
        Assert.True(Math.Abs((DateTime.UtcNow.AddHours(8) - DateTime.Parse(payload.data.serverNow)).TotalMinutes) < 2);
        Assert.Single(orderView.dishes);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/trigger/today", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("/unpaid", handler.Requests[1].RequestUri!.AbsolutePath);

        // Collector unreachable gracefully returns collectorOnline = false
        var errTrigger = new MeituanCollectorTriggerClient(new HttpClient(new StubHandler(_ => throw new HttpRequestException("down"))), Cfg);
        var errCtrl = new MeituanCollectorController(monitor, errTrigger, f.NewContext())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var errAction = await errCtrl.TableUnpaidOrders(tableNo: "厅2", sessionKey: "session-7", refresh: false);
        var errOk = Assert.IsType<OkObjectResult>(errAction.Result);
        var errPayload = Assert.IsType<ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>>(errOk.Value);
        Assert.Equal(0, errPayload.code);
        Assert.False(errPayload.data.collectorOnline);
        Assert.Contains("无法连接采集机", errPayload.data.message);
    }

    [Fact]
    public async Task PagedRestaurantOrders_FiltersByHasMeituanGiftAndHasVoucher()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        var today = DateTime.Today.AddHours(19);

        var oGift = new SnowmeetApi.Models.Order
        {
            code = "QJ_CY_GIFT",
            shop = "多呆一会儿吧",
            type = "餐饮",
            order_source = RestaurantOrder.OrderSource,
            biz_date = DateTime.Today,
            total_amount = 100,
            valid = 1,
            dealed = 1,
            staff_id = 10,
            create_date = today
        };
        var oVoucher = new SnowmeetApi.Models.Order
        {
            code = "QJ_CY_VOUCHER",
            shop = "多呆一会儿吧",
            type = "餐饮",
            order_source = RestaurantOrder.OrderSource,
            biz_date = DateTime.Today,
            total_amount = 200,
            valid = 1,
            dealed = 1,
            staff_id = 10,
            create_date = today.AddMinutes(5)
        };
        db.order.AddRange(oGift, oVoucher);
        await db.SaveChangesAsync();

        db.orderPayment.AddRange(
            new OrderPayment { order_id = oGift.id, amount = 100, pay_method = "微信支付", status = "支付成功", valid = 1, staff_id = 10, paid_date = today, create_date = today },
            new OrderPayment { order_id = oVoucher.id, amount = 200, pay_method = "微信支付", status = "支付成功", valid = 1, staff_id = 9, paid_date = today, create_date = today });
        db.discount.Add(new Discount { order_id = oVoucher.id, biz_type = "餐饮券", amount = 0, valid = 1, ticket_code = "T001", create_date = today });

        var mtGift = new MeituanOrder
        {
            order_no = "MT_GIFT_1",
            meituan_order_id = "G1",
            business_date = DateTime.Today,
            kind = "店内",
            status = 300,
            status_name = "已结账",
            raw_table_name = "【厅1】",
            table_no = "厅1",
            amount = 110,
            receivable = 100,
            payed = 100,
            discount = 10,
            latest_json = """{"detail":{"orderBase":{},"itemList":[{"name":"毛豆","price":1000,"actualPrice":0,"totalPrice":0,"status":2,"count":1}]}}"""
        };
        var mtNormal = new MeituanOrder
        {
            order_no = "MT_NORM_1",
            meituan_order_id = "N1",
            business_date = DateTime.Today,
            kind = "店内",
            status = 300,
            status_name = "已结账",
            raw_table_name = "【厅2】",
            table_no = "厅2",
            amount = 200,
            receivable = 200,
            payed = 200,
            discount = 0,
            latest_json = """{"detail":{"orderBase":{},"itemList":[{"name":"锅包肉","price":6500,"actualPrice":6500,"totalPrice":6500,"status":2,"count":1}]}}"""
        };
        db.meituanOrder.AddRange(mtGift, mtNormal);
        await db.SaveChangesAsync();
        db.meituanOrderLink.AddRange(
            new MeituanOrderLink { meituan_order_id = mtGift.id, meituan_order_no = mtGift.order_no, order_id = oGift.id, restaurant_order_id = 1, match_tier = "L1", active = true },
            new MeituanOrderLink { meituan_order_id = mtNormal.id, meituan_order_no = mtNormal.order_no, order_id = oVoucher.id, restaurant_order_id = 2, match_tier = "L1", active = true });
        await db.SaveChangesAsync();

        var ctrl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        async Task<OrderController.PagedOrderResult> Query(bool? gift, bool? voucher)
        {
            var res = await ctrl.GetOrdersByStaffPaged(
                orderId: null, shop: "多呆一会儿吧", type: "餐饮", subType: null,
                startDate: DateTime.Today, endDate: DateTime.Today, sessionKey: "session-7",
                payOption: null, hasMeituanGift: gift, hasVoucher: voucher, pageIndex: 1, pageSize: 20);
            var ok = Assert.IsType<OkObjectResult>(res.Result);
            var api = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(ok.Value);
            return api.data;
        }

        var giftOnly = await Query(true, null);
        var gItem = Assert.Single(giftOnly.items);
        Assert.Equal("QJ_CY_GIFT", gItem.code);
        Assert.True(gItem.meituanSummary?.hasGift);
        Assert.False(gItem.hasRestaurantVoucher);
        Assert.Equal(100m, giftOnly.restaurantPaidAmount);

        var voucherOnly = await Query(null, true);
        var vItem = Assert.Single(voucherOnly.items);
        Assert.Equal("QJ_CY_VOUCHER", vItem.code);
        Assert.True(vItem.hasRestaurantVoucher);
        Assert.False(vItem.meituanSummary?.hasGift);
        Assert.Equal(200m, voucherOnly.restaurantPaidAmount);

        var noGiftVoucher = await Query(false, false);
        Assert.Empty(noGiftVoucher.items);
        Assert.Equal(0m, noGiftVoucher.restaurantPaidAmount);
    }
}
