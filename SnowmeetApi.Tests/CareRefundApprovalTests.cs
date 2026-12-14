using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class CareRefundApprovalTests
{
    private static async Task<(int orderId, int paymentId)> Seed(CoachFixture f, bool started, bool invalidCare = false)
    {
        var order = new Order { type = "养护", code = "TEST_YH_00001", shop = "万龙服务中心", pay_option = "普通",
            valid = 1, dealed = 1, total_amount = 100 };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        var care = new Care { order_id = order.id, equipment = "双板", valid = invalidCare ? 0 : 1 };
        f.Db.care.Add(care); await f.Db.SaveChangesAsync();
        f.Db.careTask.AddRange(new CareTask { care_id = care.id, task_name = "安全检查", status = "已完成" },
            new CareTask { care_id = care.id, task_name = "修刃", status = started ? "已开始" : "未开始",
                start_time = started ? DateTime.Now : null });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", amount = 100,
            valid = 1, out_trade_no = "test-only" };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync(); f.Db.ChangeTracker.Clear();
        return (order.id, payment.id);
    }

    private static List<OrderPaymentRefund> Refunds(int paymentId, double amount = 100) =>
        new() { new OrderPaymentRefund { payment_id = paymentId, amount = amount, reason = "顾客申请退款" } };

    private static ApiResult<T> Result<T>(ActionResult<ApiResult<T>> action) =>
        Assert.IsType<ApiResult<T>>(Assert.IsType<OkObjectResult>(action.Result).Value);

    private static CareRefundApprovalController Approval(CoachFixture f) =>
        new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyStartedCareRequiresClerkApproval(bool started, bool invalidCare)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await Seed(f, started, invalidCare);
        await using var db = f.NewContext();
        Assert.Equal(started, await CareRefundApprovalService.RequiresApprovalAsync(db, orderId, 100));
        Assert.False(await CareRefundApprovalService.RequiresApprovalAsync(db, orderId, 200));
    }

    [Fact]
    public async Task ClerkCannotBypassApprovalAndManagerApprovesOnlyOnce()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, paymentId) = await Seed(f, true);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        await using (var db = f.NewContext())
        {
            var blocked = Result(await new OrderController(db, f.Config, http).Refund(orderId, Refunds(paymentId), "session-7"));
            Assert.Equal(1, blocked.code);
            Assert.Contains("店长授权", blocked.message);
            var oldEntry = await new SnowmeetApi.Controllers.Order.OrderPaymentController(db, f.Config, http)
                .Refund(paymentId, 100, "顾客申请", "session-7");
            Assert.IsType<BadRequestObjectResult>(oldEntry.Result);
            Assert.Empty(await db.orderPaymentRefund.ToListAsync());
        }
        var controller = Approval(f);
        var requested = Result(await controller.Request(orderId, Refunds(paymentId), "session-7"));
        Assert.Equal(0, requested.code);
        Assert.Equal(1, Result(await controller.Request(orderId, Refunds(paymentId), "session-7")).code);
        await using var read = f.NewContext();
        var request = await read.careRefundApproval.SingleAsync();
        Assert.Equal("pending", request.status);
        Assert.Empty(await read.orderPaymentRefund.ToListAsync());
        Assert.Equal(1, Result(await controller.List("session-7")).code);
        var managerList = Result(await controller.List("session-1"));
        Assert.Equal(0, managerList.code);
        Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(managerList.data).Cast<object>());
        Assert.Equal(1, Result(await controller.Approve(request.id, "session-7")).code);
        Assert.Equal(0, Result(await controller.Approve(request.id, "session-1")).code);
        Assert.Equal(1, Result(await controller.Approve(request.id, "session-1")).code);
        await using var after = f.NewContext();
        Assert.Equal("submitted", (await after.careRefundApproval.SingleAsync()).status);
        Assert.Single(await after.orderPaymentRefund.ToListAsync());
        Assert.Equal(100, (await after.orderPaymentRefund.SingleAsync()).amount);
    }

    [Fact]
    public async Task ManagerCanRefundStartedCareWithoutAnApplication()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, paymentId) = await Seed(f, true);
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        Assert.Equal(0, Result(await ctl.Refund(orderId, Refunds(paymentId), "session-1")).code);
        Assert.Single(await db.orderPaymentRefund.ToListAsync());
        Assert.Empty(await db.careRefundApproval.ToListAsync());
    }

    [Fact]
    public async Task ClerkCanRefundWhenOnlySafetyCheckWasDone()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, paymentId) = await Seed(f, false);
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        Assert.Equal(0, Result(await ctl.Refund(orderId, Refunds(paymentId), "session-7")).code);
        Assert.Single(await db.orderPaymentRefund.ToListAsync());
        Assert.Empty(await db.careRefundApproval.ToListAsync());
    }

    [Fact]
    public async Task RejectDoesNotRefundAndAnotherApplicationCanBeSubmitted()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, paymentId) = await Seed(f, true);
        var controller = Approval(f);
        Assert.Equal(0, Result(await controller.Request(orderId, Refunds(paymentId), "session-7")).code);
        await using var read = f.NewContext();
        int id = (await read.careRefundApproval.SingleAsync()).id;
        Assert.Equal(1, Result(await controller.Reject(id, "session-7")).code);
        Assert.Equal(0, Result(await controller.Reject(id, "session-1")).code);
        Assert.Equal(1, Result(await controller.Approve(id, "session-1")).code);
        Assert.Equal(0, Result(await controller.Request(orderId, Refunds(paymentId), "session-7")).code);
        Assert.Empty(await read.orderPaymentRefund.ToListAsync());
    }

    [Fact]
    public async Task InvalidAmountAndUnstartedCareCannotCreateApplication()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, paymentId) = await Seed(f, false);
        var controller = Approval(f);
        Assert.Equal(1, Result(await controller.Request(orderId, Refunds(paymentId), "session-7")).code);
        Assert.Equal(1, Result(await controller.Request(orderId, Refunds(paymentId, -1), "session-7")).code);
        await using var read = f.NewContext();
        Assert.Empty(await read.careRefundApproval.ToListAsync());
    }
}
