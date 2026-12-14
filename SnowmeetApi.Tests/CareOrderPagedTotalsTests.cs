using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class CareOrderPagedTotalsTests
{
    private const string Wanlong = "万龙服务中心";

    [Fact]
    public void TotalIncludesAllFilteredPagesAndUsesNetReceivedAmount()
    {
        var orders = new List<Order>
        {
            new() { id = 1, contact_num = "13800137788", biz_date = new DateTime(2026, 11, 1), payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 100, refunds = new() { new OrderPaymentRefund { amount = 20, state = 1 } } } } },
            new() { id = 2, contact_num = "13800137788", biz_date = new DateTime(2026, 11, 2), payments = new() { new OrderPayment { pay_method = "现金", status = "支付成功", amount = 50 }, new OrderPayment { pay_method = "微信支付", status = "待支付", amount = 300 } } },
            new() { id = 3, contact_num = "13900136699", payments = new() { new OrderPayment { pay_method = "现金", status = "支付成功", amount = 999 } } }
        };
        var filtered = OrderQueryRules.FilterByCustomerCellSuffix(orders, "7788");
        var first = OrderController.PagedOrderResult.Create(filtered, 1, 1, true);
        var second = OrderController.PagedOrderResult.Create(filtered, 2, 1, true);
        Assert.Equal(2, first.total);
        Assert.Equal(130, first.totalEarnAmount);
        Assert.Equal(130, second.totalEarnAmount);
        Assert.Equal(2, Assert.Single(first.items).id);
        Assert.Equal(1, Assert.Single(second.items).id);
        Assert.Equal(0, OrderController.PagedOrderResult.Create(new List<Order>(), 1, 10, true).totalEarnAmount);
    }

    [Fact]
    public void SummarizeOrders_AppliesCardSalesFreeCareSkippedOrdersAndEffectiveOnly()
    {
        var normal = new Order
        {
            id = 1, type = "养护", total_amount = 200, dealed = 1,
            cares = new()
            {
                new Care { valid = 1, common_charge = 230, discount = 30 },
                new Care { valid = 1, common_charge = 100, discount = 20, is_cancel = true }
            },
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 200, valid = 1 } }
        };
        var cardSale = new Order
        {
            id = 2, type = "养护", total_amount = 1800, dealed = 1, careCardAmount = 1800,
            cares = new() { new Care { valid = 1, use_card = true, displayCharge = 0, displayDiscount = 0 } },
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 1800, valid = 1 } }
        };
        var free = new Order
        {
            id = 3, type = "养护", total_amount = 0, dealed = 1,
            cares = new() { new Care { valid = 1, entertain = true, displayCharge = 168, displayDiscount = 168 } }
        };
        var freeDraft = new Order
        {
            id = 4, type = "养护", total_amount = 0, dealed = 0,
            cares = new() { new Care { valid = 1, entertain = true, displayCharge = 120, displayDiscount = 120 } }
        };
        var partialRefund = new Order
        {
            id = 5, type = "养护", total_amount = 200, dealed = 1,
            cares = new() { new Care { valid = 1, common_charge = 230, discount = 30 } },
            payments = new()
            {
                new OrderPayment
                {
                    pay_method = "微信支付", status = "支付成功", amount = 200, valid = 1,
                    refunds = new()
                    {
                        new OrderPaymentRefund { amount = 30, state = 1, refund_id = "rf-part" },
                        // 含卡退款尚未成功时不能提前扣收款或计入退款。
                        new OrderPaymentRefund { amount = 25, state = 0, refund_id = "pending", card_refund_batch_id = 1 }
                    }
                }
            }
        };
        var fullRefund = new Order
        {
            id = 6, type = "养护", total_amount = 150, dealed = 1, careCardAmount = 900,
            cares = new() { new Care { valid = 1, common_charge = 170, discount = 20 } },
            payments = new()
            {
                new OrderPayment
                {
                    pay_method = "微信支付", status = "支付成功", amount = 150, valid = 1,
                    refunds = new() { new OrderPaymentRefund { amount = 150, state = 1, refund_id = "rf-full" } }
                }
            }
        };
        var pendingGen = new Order
        {
            id = 7, type = "养护", total_amount = 100, dealed = 0,
            cares = new() { new Care { valid = 1, common_charge = 100 } }
        };
        var unpaid = new Order
        {
            id = 8, type = "养护", total_amount = 100, dealed = 0,
            cares = new() { new Care { valid = 1, common_charge = 100 } },
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "待支付", amount = 100, valid = 1 } }
        };
        var closedOrder = new Order
        {
            id = 9, type = "养护", total_amount = 100, dealed = 0, closed = 1,
            cares = new() { new Care { valid = 1, common_charge = 100 } }
        };

        var all = new[] { normal, cardSale, free, partialRefund, fullRefund, pendingGen, unpaid, closedOrder };
        Assert.Equal((628.0, 1800.0, 228.0, 180.0, 2170.0), CareAmountRules.SummarizeOrders(all));
        // 新版保留退款前的金额和卡款，退款仍只扣一次。
        Assert.Equal((798.0, 2700.0, 248.0, 180.0, 2170.0), CareAmountRules.SummarizeOrders(all, includeRefundedAmounts: true));

        // 招待筛选只统计 dealed == 1 的已生效订单
        var entertainList = new[] { free, freeDraft };
        Assert.Equal((168.0, 0.0, 168.0, 0.0, 0.0), CareAmountRules.SummarizeOrders(entertainList, effectiveOnly: true));
    }

    [Fact]
    public void ReceiptBreakdown_UsesNetDepositAndOtherReceiptsWithSameRefundRules()
    {
        var order = new Order { dealed = 1, payments = new()
        {
            new OrderPayment { pay_method = "储值支付", status = "支付成功", valid = 1, amount = 100,
                refunds = new() { new OrderPaymentRefund { amount = 25, state = 1, refund_id = "" } } },
            new OrderPayment { pay_method = "现金", status = "支付成功", valid = 1, amount = 50,
                refunds = new() { new OrderPaymentRefund { amount = 10, state = 1, refund_id = "" } } },
            new OrderPayment { pay_method = "储值支付", status = "待支付", valid = 1, amount = 999 },
            new OrderPayment { pay_method = "储值支付", status = "支付成功", valid = 0, amount = 999 },
        } };
        var other = new Order { dealed = 0, payments = new()
        {
            new OrderPayment { pay_method = "储值支付", status = "支付成功", valid = 1, amount = 50,
                refunds = new() { new OrderPaymentRefund { amount = 20, state = 0, refund_id = "pending", card_refund_batch_id = 1 } } },
        } };
        var fullyRefunded = new Order { dealed = 1, payments = new()
        {
            new OrderPayment { pay_method = "储值支付", status = "支付成功", valid = 1, amount = 30,
                refunds = new() { new OrderPaymentRefund { amount = 30, state = 1, refund_id = "" } } },
        } };
        var orders = new[] { order, other, fullyRefunded };
        Assert.Equal((125.0, 40.0), CareAmountRules.SummarizeReceiptBreakdown(orders));
        Assert.Equal((75.0, 40.0), CareAmountRules.SummarizeReceiptBreakdown(orders, effectiveOnly: true));
        var summary = CareAmountRules.SummarizeOrders(orders);
        var breakdown = CareAmountRules.SummarizeReceiptBreakdown(orders);
        Assert.Equal(summary.earn, breakdown.deposit + breakdown.actual);

        // 普通退款已有渠道退款号时，沿用现有 refundAmount 口径（即使尚待回调）。
        var pending = new Order { payments = new() { new OrderPayment { pay_method = "储值支付", status = "支付成功", valid = 1, amount = 40,
            refunds = new() { new OrderPaymentRefund { amount = 10, state = 0, refund_id = "accepted" } } } } };
        Assert.Equal((30.0, 0.0), CareAmountRules.SummarizeReceiptBreakdown(new[] { pending }));
    }

    [Fact]
    public async Task PagedCareList_ReturnsIdenticalFullResultSetTotalsOnEveryPage()
    {
        await using var f = await CoachFixture.Create();
        var now = DateTime.Now;

        // 4 单分布在两页（pageSize = 2），覆盖：普通付费、养护购卡、招待免单、全额退款
        var o1 = new Order
        {
            type = "养护", shop = Wanlong, valid = 1, is_test = 0, dealed = 1, member_id = CoachFixture.StudentA,
            biz_date = now.AddHours(-4), create_date = now.AddHours(-4), pay_option = "普通", total_amount = 200,
            cares = new() { new Care { equipment = "双板", need_edge = 1, need_wax = 1, biz_type = "雪季养护", valid = 1, common_charge = 230, discount = 30, create_date = now.AddHours(-4) } },
            payments = new() { new OrderPayment { pay_method = "储值支付", status = "支付成功", amount = 200, valid = 1,
                refunds = new() { new OrderPaymentRefund { amount = 30, state = 1, refund_id = "rf-part" } } } }
        };
        var o2 = new Order
        {
            type = "养护", shop = Wanlong, valid = 1, is_test = 0, dealed = 1, member_id = CoachFixture.StudentA,
            biz_date = now.AddHours(-3), create_date = now.AddHours(-3), pay_option = "普通", total_amount = 1800,
            sub_type = "养护购卡", order_source = CareCardSaleService.SingleOrderSource,
            cares = new() { new Care { equipment = "双板", need_edge = 1, need_wax = 1, biz_type = "雪季养护", valid = 1, use_card = true, common_charge = 0, create_date = now.AddHours(-3) } },
            retails = new() { new Retail { retail_type = "养护卡", deal_price = 1800, valid = 1 } },
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 1800, valid = 1 } }
        };
        var o3 = new Order
        {
            type = "养护", shop = Wanlong, valid = 1, is_test = 0, dealed = 1, entertain = 1, member_id = CoachFixture.StudentB,
            biz_date = now.AddHours(-2), create_date = now.AddHours(-2), pay_option = "招待", total_amount = 0,
            // 万龙服务中心双项标准价在夹具里是 168
            cares = new() { new Care { equipment = "双板", need_edge = 1, need_wax = 1, biz_type = "雪季养护", valid = 1, entertain = true, create_date = now.AddHours(-2) } }
        };
        var o4 = new Order
        {
            type = "养护", shop = Wanlong, valid = 1, is_test = 0, dealed = 1, member_id = CoachFixture.StudentC,
            biz_date = now.AddHours(-1), create_date = now.AddHours(-1), pay_option = "普通", total_amount = 150,
            cares = new() { new Care { equipment = "双板", need_edge = 1, biz_type = "雪季养护", valid = 1, common_charge = 170, discount = 20, create_date = now.AddHours(-1) } },
            payments = new()
            {
                new OrderPayment
                {
                    pay_method = "微信支付", status = "支付成功", amount = 150, valid = 1,
                    refunds = new() { new OrderPaymentRefund { amount = 150, state = 1, refund_id = "rf-4" } }
                }
            }
        };
        // 另外加一单零售，验证非养护查询不填这些汇总字段
        var retailOrder = new Order
        {
            type = "零售", shop = Wanlong, valid = 1, is_test = 0, dealed = 1, member_id = CoachFixture.StudentA,
            biz_date = now.AddHours(-1), create_date = now.AddHours(-1), total_amount = 500,
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 500, valid = 1 } }
        };

        f.Db.order.AddRange(o1, o2, o3, o4, retailOrder);
        await f.Db.SaveChangesAsync();

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        var res1 = await ctl.GetOrdersByStaffPaged(null, null, "养护", null, now.AddDays(-1).Date, now.Date, "session-7", null, pageIndex: 1, pageSize: 2);
        var res2 = await ctl.GetOrdersByStaffPaged(null, null, "养护", null, now.AddDays(-1).Date, now.Date, "session-7", null, pageIndex: 2, pageSize: 2);
        var p1 = ((ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)res1.Result!).Value!).data!;
        var p2 = ((ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)res2.Result!).Value!).data!;

        foreach (var p in new[] { p1, p2 })
        {
            Assert.Equal(4, p.total);
            Assert.Equal(2, p.items.Count);
            Assert.Equal(398.0, p.totalChargeAmount);   // 230 + 0 + 168（o4 全额退款跳过）
            Assert.Equal(1800.0, p.totalCardAmount);
            Assert.Equal(198.0, p.totalDiscountAmount); // 30 + 0 + 168
            Assert.Equal(180.0, p.totalRefundAmount);  // 部分退款 30 + 全额退款 150
            Assert.Equal(1970.0, p.totalEarnAmount);   // 200 - 30 + 1800 + 0 + (150 - 150)，不重复扣退款
            Assert.Equal(170.0, p.totalDepositEarnAmount);
            Assert.Equal(1800.0, p.totalActualEarnAmount);
            Assert.Equal(568.0, p.careChargeBeforeRefundAmount); // 原金额含全额退款 170
            Assert.Equal(1800.0, p.careCardBeforeRefundAmount);
            Assert.Equal(218.0, p.careDiscountBeforeRefundAmount); // 原减免含全额退款 20
            Assert.Equal(p.totalEarnAmount, p.careChargeBeforeRefundAmount + p.careCardBeforeRefundAmount
                - p.careDiscountBeforeRefundAmount - p.totalRefundAmount);
        }

        // 第 1 页是 o4、o3；第 2 页是 o2、o1（确保两页各自包含需要定价/查卡的订单并覆盖跨页）
        Assert.Equal(new[] { o4.id, o3.id }, p1.items.Select(i => i.id).ToArray());
        Assert.Equal(new[] { o2.id, o1.id }, p2.items.Select(i => i.id).ToArray());

        var depositRes = await ctl.GetOrdersByStaffPaged(null, null, "养护", null, now.AddDays(-1).Date, now.Date,
            "session-7", null, pageIndex: 1, pageSize: 2, hasDeposit: true);
        var depositPaged = ((ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)depositRes.Result!).Value!).data!;
        Assert.Equal(1, depositPaged.total);
        Assert.Equal(170.0, depositPaged.totalEarnAmount);
        Assert.Equal(170.0, depositPaged.totalDepositEarnAmount);
        Assert.Equal(0.0, depositPaged.totalActualEarnAmount);

        var retailRes = await ctl.GetOrdersByStaffPaged(null, null, "零售", null, now.AddDays(-1).Date, now.Date, "session-7", null, pageIndex: 1, pageSize: 10);
        var retailPaged = ((ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)retailRes.Result!).Value!).data!;
        Assert.Null(retailPaged.totalEarnAmount);
        Assert.Null(retailPaged.totalDepositEarnAmount);
        Assert.Null(retailPaged.totalActualEarnAmount);
        Assert.Null(retailPaged.totalChargeAmount);
        Assert.Null(retailPaged.totalCardAmount);
        Assert.Null(retailPaged.totalDiscountAmount);
        Assert.Null(retailPaged.totalRefundAmount);
        Assert.Null(retailPaged.careChargeBeforeRefundAmount);
    }

    [Fact]
    public void RefundedOrder_KeepsCancelledCareAmountsInNewTotalsOnly()
    {
        var order = new Order
        {
            type = "养护", total_amount = 150, dealed = 1,
            cares = new() { new Care { valid = 1, is_cancel = true, common_charge = 170, discount = 20 } },
            payments = new() { new OrderPayment { pay_method = "微信支付", status = "支付成功", amount = 150, valid = 1,
                refunds = new() { new OrderPaymentRefund { amount = 150, state = 1, refund_id = "refunded" } } } }
        };
        Assert.Equal((0.0, 0.0, 0.0, 150.0, 0.0), CareAmountRules.SummarizeOrders(new[] { order }));
        Assert.Equal((170.0, 0.0, 20.0, 150.0, 0.0), CareAmountRules.SummarizeOrders(new[] { order }, includeRefundedAmounts: true));
    }
}
