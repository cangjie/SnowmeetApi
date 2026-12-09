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
        Assert.Equal("已结账", summaries[74190].firstStatusName);
        Assert.Equal(250m, summaries[74190].totalPayed);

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
}
