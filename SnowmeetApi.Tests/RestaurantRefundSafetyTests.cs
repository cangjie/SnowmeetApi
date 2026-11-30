using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class RestaurantRefundSafetyTests
{
    [Fact]
    public async Task ConfirmedRefundRecomputesOutstandingForFurtherPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await Controller().Refund(orderId, new() { new() { payment_id = paymentId, amount = 30, reason = "退款" } }, "session-1");
        var pending = await Controller().GetOrder(orderId);
        Assert.Equal(30, pending.paying_amount);
        var result = await Controller().EffectUnpaidOrder(orderId, "现金", false, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(result.Result).Value).code);
        var settled = await Controller().GetOrder(orderId);
        Assert.Equal(100, settled.surplusAmount);
        Assert.Equal(0, settled.paying_amount);
    }
    [Fact]
    public async Task AppendAfterRefundChargesFinalTotalLessActualNetReceived()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var refund = await Controller().Refund(orderId, new() { new() { payment_id = paymentId, amount = 30, reason = "部分退款" } }, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(refund.Result).Value).code);
        await new RestaurantOrderAppendService(fixture.NewContext()).AppendAsync(orderId,
            new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 50, discount = 10 }, 9);
        var pending = await Controller().GetOrder(orderId);
        Assert.Equal(70, pending.paying_amount);
        Assert.Equal("部分支付", pending.orderStatus);
        var second = await Controller().EffectUnpaidOrder(orderId, "现金", false, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(second.Result).Value).code);
        var settled = await Controller().GetOrder(orderId);
        Assert.Equal(170, settled.paidAmount);
        Assert.Equal(30, settled.refundAmount);
        Assert.Equal(140, settled.surplusAmount);
    }

    [Fact]
    public async Task RestaurantTotalsCoverAllFilteredPagesAndSubtractRefunds()
    {
        await using var fixture = await CoachFixture.Create();
        var (paidId, paymentId) = await PaidOrder(fixture);
        var service = new RestaurantOrderService(fixture.NewContext());
        await service.CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 50, discount = 10, entertain = true, isTest = true }, 9);
        await service.CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅3", amount = 20, discount = 5, isTest = false }, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.Refund(paidId, new() { new() { payment_id = paymentId, amount = 30, reason = "退款" } }, "session-1");
        async Task<OrderController.PagedOrderResult> Query(bool? test, bool? entertain, int page) {
            var response = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today,
                "session-1", null, isTest: test, isEntertain: entertain, pageIndex: page, pageSize: 1);
            var result = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            return result.data!;
        }
        void Totals(OrderController.PagedOrderResult result, int count, decimal amount, decimal discount, decimal entertain, decimal paid, decimal refund, decimal balance) {
            decimal Value(string name) {
                var property = result.GetType().GetProperty(name);
                Assert.NotNull(property);
                return Convert.ToDecimal(property.GetValue(result));
            }
            Assert.Equal(count, result.total);
            Assert.Equal(amount, Value("restaurantTotalAmount"));
            Assert.Equal(discount, Value("restaurantDiscountAmount"));
            Assert.Equal(entertain, Value("restaurantEntertainAmount"));
            Assert.Equal(balance, Value("restaurantEarnAmount"));
            Assert.Equal(paid, Value("restaurantPaidAmount"));
            Assert.Equal(refund, Value("restaurantRefundAmount"));
            Assert.Equal(balance, Value("restaurantBalanceAmount"));
        }
        Totals(await Query(null, null, 1), 3, 170, 15, 40, 100, 30, 70);
        Totals(await Query(null, null, 2), 3, 170, 15, 40, 100, 30, 70);
        Totals(await Query(true, null, 1), 2, 150, 10, 40, 100, 30, 70);
        Totals(await Query(null, true, 1), 1, 50, 10, 40, 0, 0, 0);
        Totals(await Query(null, false, 1), 2, 120, 5, 0, 100, 30, 70);
    }

    private static async Task<(int orderId, int paymentId)> PaidOrder(CoachFixture fixture)
    {
        var request = new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 100m, isTest = true };
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var payment = await fixture.NewContext().orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        return (order.id, payment.id);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1.001)]
    public async Task RejectsInvalidRefundAmountWithoutCreatingARefund(double amount)
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.Refund(orderId, new() { new() { payment_id = paymentId, amount = amount, reason = "退款" } }, "session-1");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.NotEqual(0, result.code);
        Assert.Equal(0, await fixture.NewContext().orderPaymentRefund.CountAsync(r => r.order_id == orderId));
    }

    [Fact]
    public async Task RejectsDuplicatedPaymentAndExcessiveRefundThenAllowsValidPartialRefund()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        async Task<ApiResult<Order?>> Refund(params double[] amounts)
        {
            var response = await Controller().Refund(orderId, amounts.Select(a => new OrderPaymentRefund { payment_id = paymentId, amount = a, reason = "退款" }).ToList(), "session-1");
            return Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        }
        Assert.NotEqual(0, (await Refund(60, 60)).code);
        Assert.NotEqual(0, (await Refund(101)).code);
        Assert.Equal(0, (await Refund(30)).code);
        Assert.NotEqual(0, (await Refund(71)).code);
        Assert.Equal(1, await fixture.NewContext().orderPaymentRefund.CountAsync(r => r.order_id == orderId));
    }

    [Fact]
    public async Task RestaurantRefundHonorsSelectedAmountsForEachPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, firstPaymentId) = await PaidOrder(fixture);
        var db = fixture.NewContext();
        var second = new OrderPayment { order_id = orderId, amount = 50, pay_method = "现金", status = "支付成功", valid = 1, out_trade_no = "restaurant-multi-refund-test" };
        db.orderPayment.Add(second);
        await db.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.Refund(orderId, new() {
            new() { payment_id = firstPaymentId, amount = 7, reason = "多笔退款" },
            new() { payment_id = second.id, amount = 15, reason = "多笔退款" }
        }, "session-1");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        var rows = await fixture.NewContext().orderPaymentRefund.AsNoTracking().Where(r => r.order_id == orderId).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.payment_id == firstPaymentId && r.amount == 7 && r.reason == "多笔退款");
        Assert.Contains(rows, r => r.payment_id == second.id && r.amount == 15 && r.reason == "多笔退款");
    }

    [Fact]
    public async Task PendingRefundOccupiesRefundableAmount()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        var db = fixture.NewContext();
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = orderId, payment_id = paymentId, amount = 40, state = 0, refund_id = "pending-1" });
        await db.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.Refund(orderId, new() { new() { payment_id = paymentId, amount = 61, reason = "退款" } }, "session-1");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.NotEqual(0, result.code);
        Assert.Equal(1, await fixture.NewContext().orderPaymentRefund.CountAsync(r => r.order_id == orderId));
    }

    [Fact]
    public async Task UnsupportedPaymentMethodCannotBeRecordedAsACompletedRefund()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        var db = fixture.NewContext();
        var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == paymentId);
        payment.pay_method = "储值支付";
        await db.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.Refund(orderId, new() { new() { payment_id = paymentId, amount = 10, reason = "退款" } }, "session-1");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.NotEqual(0, result.code);
        Assert.Equal(0, await fixture.NewContext().orderPaymentRefund.CountAsync(r => r.order_id == orderId));
    }

    [Fact]
    public async Task ConcurrentRefundsCannotExceedOriginalPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        async Task<int> Refund()
        {
            var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
            var response = await controller.Refund(orderId, new() { new() { payment_id = paymentId, amount = 60, reason = "退款" } }, "session-1");
            return Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value).code;
        }
        var codes = await Task.WhenAll(Refund(), Refund());
        Assert.Single(codes, code => code == 0);
        Assert.Single(codes, code => code != 0);
        Assert.Equal(60, await fixture.NewContext().orderPaymentRefund.Where(r => r.order_id == orderId).SumAsync(r => r.amount));
    }

    [Fact]
    public async Task RestaurantPagedListReturnsPaymentTimeAndRefundTotals()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, paymentId) = await PaidOrder(fixture);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var refunded = await controller.Refund(orderId, new() { new() { payment_id = paymentId, amount = 30, reason = "退款" } }, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(refunded.Result).Value).code);
        var response = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today,
            "session-1", null, isTest: true, pageIndex: 1, pageSize: 50);
        var result = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        var item = Assert.Single(result.data!.items);
        Assert.Equal(orderId, item.id);
        Assert.Equal("厅1", item.restaurantInfo!.table_no);
        Assert.Equal(100, item.paidAmount);
        Assert.Equal(30, item.refundAmount);
        Assert.Equal(70, item.surplusAmount);
        Assert.NotNull(Assert.Single(item.availablePayments).paid_date);
    }

    [Fact]
    public async Task RestaurantPagedListAllowsLegacyOrdersWithoutRestaurantInfo()
    {
        await using var fixture = await CoachFixture.Create();
        var (orderId, _) = await PaidOrder(fixture);
        var db = fixture.NewContext();
        await db.restaurantOrder.Where(r => r.order_id == orderId).ExecuteDeleteAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today,
            "session-1", null, isTest: true, pageIndex: 1, pageSize: 50);
        var result = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Null(Assert.Single(result.data!.items).restaurantInfo);
    }
}
