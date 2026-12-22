using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class RestaurantOrderTests
{
    private static RestaurantOrderRequest Request(string token) => new() { requestId = token, tableNo = "卡1", amount = 38.50m, memberId = CoachFixture.StudentA, isTest = true };

    [Fact]
    public async Task ZeroRestaurantAmountIsAcceptedButMissingAmountRejected()
    {
        await using var fixture = await CoachFixture.Create();
        var zero = Request(Guid.NewGuid().ToString()); zero.amount = 0;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(zero, 9);
        Assert.Equal(0, order.total_amount);
        var missing = new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", entertain = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(missing, 9));
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 0 }, 9);
        var lines = await service.GetLinesAsync(order.id);
        Assert.Equal(2, lines.Count);
        await service.UpdateLineAsync(order.id, lines[1].id, new RestaurantAppendRequest { tableNo = "厅3", amount = 0, checkoutTime = "2026-11-30 13:00" }, 9);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅4" }, 9));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(88, 88)]
    public async Task SingleTableWithNothingToCollectTakesEffectAtCreationAndIsNotEntertainment(double amount, double discount)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.amount = (decimal)amount; request.discount = (decimal)discount; request.memberId = CoachFixture.StudentA;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        Assert.Equal(1, order.dealed);
        Assert.Equal(0, order.paying_amount);
        Assert.Equal(0, order.entertain);
        var db = fixture.NewContext();
        var loaded = await db.order.Include(o => o.discounts).Include(o => o.payments).SingleAsync(o => o.id == order.id);
        Assert.Equal(0, loaded.totalCharge);
        Assert.Equal("已下单", loaded.orderStatus);
        Assert.Equal("无需支付", loaded.payType);
        Assert.Empty(loaded.payments);
        var log = await db.coreDataModLog.SingleAsync(x => x.key_value == order.id && x.table_name == "Order" && x.field_name == "OrderState");
        Assert.Equal("已下单", log.current_value);
        // 重复提交返回同一张单
        var again = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        Assert.Equal(order.id, again.id);
    }

    [Fact]
    public async Task FirstTableEntertainedOtherTableStillRequiresPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.entertain = true;
        request.additionalLines = new() { new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 20 } };
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        Assert.Equal(20, order.paying_amount);
        Assert.Equal(0, order.dealed);
        Assert.Equal(2, order.restaurantLines.Count);
        var db = fixture.NewContext();
        var log = await db.coreDataModLog.SingleAsync(x => x.key_value == order.id && x.table_name == "Order" && x.field_name == "OrderState");
        Assert.Equal("待支付", log.current_value);
    }

    [Fact]
    public async Task CreateMultipleRestaurantTablesAtomicallyAndRetry()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.amount = 100; request.discount = 10;
        request.additionalLines = new() { new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "卡2", amount = 50, discount = 5, entertain = true, checkoutTime = "2026-11-30 18:20", memo = "招待" } };
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var same = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        Assert.Equal(order.id, same.id);
        var lines = await new RestaurantOrderAppendService(fixture.NewContext()).GetLinesAsync(order.id);
        Assert.Equal(2, lines.Count);
        Assert.Equal("卡2", lines[1].table_no);
        var loaded = await new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(order.id);
        Assert.Equal(150, loaded.total_amount);
        Assert.Equal(90, loaded.totalCharge);
        Assert.Equal(90, loaded.paying_amount);
        request.additionalLines[0].amount = 51;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        request.additionalLines.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
    }

    [Fact]
    public async Task InvalidAdditionalRestaurantTableDoesNotCreateAnyOrder()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.additionalLines = new() { new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "卡2" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        Assert.False(await fixture.NewContext().restaurantOrder.AnyAsync(r => r.request_id == request.requestId));
    }

    [Fact]
    public async Task RestaurantLineEditRecalculatesPayableAndKeepsActualPayments()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        await service.UpdateLineAsync(order.id, line.id, new RestaurantAppendRequest {
            tableNo = "厅2", amount = 50, discount = 5, memo = "加菜", checkoutTime = "2026-11-29 12:30"
        }, 9);
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(45, loaded.totalCharge);
        Assert.Equal(38.5, loaded.paidAmount);
        Assert.Equal(6.5, loaded.paying_amount);
        var edited = Assert.Single(await service.GetLinesAsync(order.id));
        Assert.Equal("厅2", edited.table_no);
        Assert.Equal("加菜", edited.memo);
        Assert.Equal(new DateTime(2026, 11, 29, 12, 30, 0), edited.checkout_time);
    }

    [Fact]
    public async Task RestaurantLineDeleteOnlyAllowsUnpaidLinesInOrder()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 20 }, 9);
        var lines = await service.GetLinesAsync(order.id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, lines[0].id, 9));
        await service.DeleteLineAsync(order.id, lines[1].id, 9);
        Assert.Single(await service.GetLinesAsync(order.id));
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(38.5, loaded.totalCharge);
        Assert.Equal(0, loaded.paying_amount ?? 0);
    }

    [Fact]
    public async Task RestaurantAppendAfterRefundChargesAgainstNetReceived()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        await service.UpdateLineAsync(order.id, line.id, new RestaurantAppendRequest { tableNo = "卡1", amount = 30, checkoutTime = "2026-11-29 12:30" }, 9);
        var db = fixture.NewContext();
        var payment = await db.orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 8.5, state = 1, reason = "调价退款" });
        await db.SaveChangesAsync();
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 20 }, 9);
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(30, loaded.surplusAmount);
        Assert.Equal(50, loaded.totalCharge);
        Assert.Equal(20, loaded.paying_amount);
    }

    [Fact]
    public async Task RestaurantLineUpdateRejectsStaleSnapshot()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        var request = new RestaurantAppendRequest { tableNo = "卡2", amount = 40, checkoutTime = "2026-11-29 12:30",
            expected = new RestaurantLineExpected { tableNo = "过期桌号", amount = line.amount, discount = line.discount_amount, entertain = false,
                checkoutTime = line.checkout_time?.ToString("yyyy-MM-dd HH:mm"), memo = line.memo } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateLineAsync(order.id, line.id, request, 9));
        Assert.Equal("卡1", (await service.GetLinesAsync(order.id))[0].table_no);
    }

    [Fact]
    public async Task PartialPaymentProtectsOnlyLinesThatReceivedAnAllocation()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 100;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 100 }, 9);
        var db = fixture.NewContext();
        db.orderPayment.Add(new OrderPayment { order_id = order.id, amount = 100, pay_method = "现金", status = "支付成功", valid = 1 });
        await db.SaveChangesAsync();
        var lines = await service.GetLinesAsync(order.id);
        Assert.False(lines[0].can_delete);
        Assert.True(lines[1].can_delete);
        Assert.Equal("已支付", lines[0].payment_state);
        Assert.Equal("未支付", lines[1].payment_state);
        Assert.Equal(100m, lines[0].allocated_paid);
        Assert.Equal(0m, lines[1].allocated_paid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, lines[0].id, 9));
        await service.DeleteLineAsync(order.id, lines[1].id, 9);
        var loaded = await new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(order.id);
        Assert.Equal(100, loaded.totalCharge);
        Assert.Equal(0, loaded.paying_amount);
    }

    [Fact]
    public async Task PartiallyPaidAndFreeLinesHaveDistinctPaymentStates()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 100;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 50, entertain = true }, 9);
        var db = fixture.NewContext();
        db.orderPayment.Add(new OrderPayment { order_id = order.id, amount = 40, pay_method = "现金", status = "支付成功", valid = 1 });
        await db.SaveChangesAsync();
        var lines = await service.GetLinesAsync(order.id);
        Assert.Equal("部分支付", lines[0].payment_state);
        Assert.Equal(40m, lines[0].allocated_paid);
        Assert.False(lines[0].can_delete);
        Assert.Equal("无需支付", lines[1].payment_state);
        Assert.True(lines[1].can_delete);
    }

    [Fact]
    public async Task RefundedLineRetainsPaymentHistoryAndCannotBeDeleted()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 0.01m;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "卡3", amount = 0.02m }, 9);
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "包2", amount = 0.03m }, 9);
        var db = fixture.NewContext();
        var payment = await db.orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 0.01, state = 1, reason = "已退款" });
        await db.SaveChangesAsync();

        var lines = await service.GetLinesAsync(order.id);
        Assert.Equal(3, lines.Count);
        Assert.Equal("已支付", lines[0].payment_state);
        Assert.False(lines[0].can_delete);
        Assert.All(lines.Skip(1), item => Assert.True(item.can_delete));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(lines,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.Equal("已支付", json.RootElement[0].GetProperty("payment_state").GetString());
        Assert.False(json.RootElement[0].TryGetProperty("allocated_refund", out _));
        Assert.False(json.RootElement[0].GetProperty("can_delete").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, lines[0].id, 9));
        await service.DeleteLineAsync(order.id, lines[1].id, 9);
        var remaining = await service.GetLinesAsync(order.id);
        Assert.Equal(new[] { "卡1", "包2" }, remaining.Select(item => item.table_no).ToArray());
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(0.04, loaded.totalCharge);
        Assert.Equal(0.04, loaded.paying_amount);
    }

    [Fact]
    public async Task RefundsDoNotAssignStatesOrAmountsToRestaurantLines()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 100;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 100 }, 9);
        var db = fixture.NewContext();
        var payment = new OrderPayment { order_id = order.id, amount = 200, pay_method = "现金", status = "支付成功", valid = 1 };
        db.orderPayment.Add(payment);
        await db.SaveChangesAsync();
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 50, state = 1, reason = "部分退款" });
        await db.SaveChangesAsync();
        var lines = await service.GetLinesAsync(order.id);
        Assert.All(lines, line => Assert.Equal("已支付", line.payment_state));
        Assert.All(lines, line => Assert.False(line.can_delete));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(lines,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.False(json.RootElement[0].TryGetProperty("allocated_refund", out _));
        Assert.False(json.RootElement[0].TryGetProperty("refund_unallocated", out _));
    }

    [Fact]
    public async Task EditedDiscountTakesEffectAtEditTimeWhenAttributingLaterPaymentAndRefund()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 0.01m;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await Controller().EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "卡3", amount = 0.02m }, 9);
        var db = fixture.NewContext();
        var first = await db.orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = first.id, amount = 0.01, state = 1, reason = "原单退款" });
        await db.SaveChangesAsync();
        var lines = await service.GetLinesAsync(order.id);
        await service.UpdateLineAsync(order.id, lines[0].id, new RestaurantAppendRequest {
            tableNo = "卡1", amount = 0.01m, discount = 0.01m, checkoutTime = "2026-11-29 11:06"
        }, 9);
        await Controller().EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var second = await db.orderPayment.AsNoTracking().Where(p => p.order_id == order.id).OrderByDescending(p => p.id).FirstAsync();
        Assert.Equal(0.02, second.amount);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = second.id, amount = 0.01, state = 1, reason = "卡3部分退款" });
        await db.SaveChangesAsync();
        await service.UpdateLineAsync(order.id, lines[1].id, new RestaurantAppendRequest {
            tableNo = "卡3", amount = 0.02m, discount = 0.02m, checkoutTime = "2026-11-29 13:54"
        }, 9);
        lines = await service.GetLinesAsync(order.id);
        Assert.Equal("已支付", lines[0].payment_state);
        Assert.Equal("已支付", lines[1].payment_state);
        Assert.False(lines[1].can_delete);
    }

    [Fact]
    public async Task UnconfirmedRefundBlocksEditingAndFurtherPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await Controller().EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var db = fixture.NewContext();
        var payment = await db.orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 10, state = 0, reason = "未确认" });
        await db.SaveChangesAsync();
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateLineAsync(order.id, line.id,
            new RestaurantAppendRequest { tableNo = "卡2", amount = 40, checkoutTime = "2026-11-29 12:30" }, 9));
        var result = await Controller().EffectUnpaidOrder(order.id, "现金", false, "session-1");
        Assert.Equal(1, Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(result.Result).Value).code);
    }

    [Fact]
    public async Task DeletingUnpaidOriginalKeepsAuditAndStillAllowsNewLines()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var original = Assert.Single(await service.GetLinesAsync(order.id));
        await service.DeleteLineAsync(order.id, original.id, 9);
        Assert.Empty(await service.GetLinesAsync(order.id));
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 20 }, 9);
        var active = Assert.Single(await service.GetLinesAsync(order.id));
        Assert.Equal("厅1", active.table_no);
        var db = fixture.NewContext();
        Assert.True((await db.restaurantOrder.AsNoTracking().SingleAsync(x => x.id == original.id)).deleted);
        var loaded = await new OrderController(db, fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(order.id);
        Assert.Equal(20, loaded.totalCharge);
        Assert.Equal(20, loaded.paying_amount);
    }

    [Fact]
    public async Task EditingPaidLineToEntertainedRecomputesDiscountWithoutErasingPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        await service.UpdateLineAsync(order.id, line.id, new RestaurantAppendRequest { tableNo = "卡1", amount = 38.5m, discount = 5,
            entertain = true, checkoutTime = "2026-11-29 12:30" }, 9);
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(0, loaded.totalCharge);
        Assert.Equal(38.5, loaded.surplusAmount);
        Assert.Equal(5, loaded.restaurantManualDiscountAmount);
        Assert.Equal(33.5, loaded.restaurantEntertainAmount);
        Assert.Equal(0, loaded.paying_amount);
        var edited = Assert.Single(await service.GetLinesAsync(order.id));
        Assert.False(edited.can_delete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, edited.id, 9));
    }

    [Fact]
    public async Task EditingAnEarlierLineDoesNotMakeHistoricallyPaidLaterLineDeletable()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = 50;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(order.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 50 }, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var before = await service.GetLinesAsync(order.id);
        await service.UpdateLineAsync(order.id, before[0].id,
            new RestaurantAppendRequest { tableNo = "卡1", amount = 100, checkoutTime = "2026-11-29 12:30" }, 9);
        var after = await service.GetLinesAsync(order.id);
        Assert.False(after[1].can_delete);
        Assert.Equal("已支付", after[1].payment_state);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, after[1].id, 9));
    }

    [Fact]
    public async Task RefundedLineRemainsProtectedAfterChangingToFree()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var db = fixture.NewContext();
        var payment = await db.orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 38.5, state = 1, reason = "退款" });
        await db.SaveChangesAsync();
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var line = Assert.Single(await service.GetLinesAsync(order.id));
        await service.UpdateLineAsync(order.id, line.id, new RestaurantAppendRequest {
            tableNo = "卡1", amount = 38.5m, entertain = true, checkoutTime = "2026-11-29 12:30"
        }, 9);
        var edited = Assert.Single(await service.GetLinesAsync(order.id));
        Assert.Equal("已支付", edited.payment_state);
        Assert.False(edited.can_delete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteLineAsync(order.id, edited.id, 9));
    }

    [Theory]
    [InlineData(false, false, 38.50, 20.00, 58.50)]
    [InlineData(true, false, 38.50, 20.00, 20.00)]
    [InlineData(false, true, 38.50, 20.00, 38.50)]
    [InlineData(true, true, 38.50, 20.00, 0)]
    public async Task AppendRestaurantItemsUsesOneOrderAndOnlyChargesNonEntertainedItems(bool originalEntertain, bool appendedEntertain, decimal originalAmount, decimal appendedAmount, double payable)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.amount = originalAmount; request.entertain = originalEntertain;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        Assert.Single(await fixture.NewContext().restaurantOrder.AsNoTracking().Where(x => x.order_id == order.id).ToListAsync());
        var type = typeof(RestaurantOrderService).Assembly.GetType("SnowmeetApi.Services.RestaurantOrderAppendService");
        Assert.NotNull(type);
        var service = Activator.CreateInstance(type, fixture.NewContext())!;
        var method = type.GetMethod("AppendAsync"); Assert.NotNull(method);
        var appended = new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = appendedAmount, entertain = appendedEntertain };
        Task<Order> Add() => (Task<Order>)method.Invoke(service, new object[] { order.id, appended, 9 })!;
        var result = await Add();
        Assert.Equal(order.id, result.id);
        Assert.Equal(order.id, (await Add()).id);
        Assert.Equal(2, await fixture.NewContext().restaurantOrder.CountAsync(x => x.order_id == order.id));
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal((double)(originalAmount + appendedAmount), loaded.total_amount);
        Assert.Equal(payable, loaded.totalCharge);
        Assert.Equal(payable, loaded.paying_amount);
        Assert.Equal(originalEntertain || appendedEntertain, loaded.haveEntertain);
        Assert.Equal(2, loaded.restaurantLines.Count);
        Assert.Equal("卡1", loaded.restaurantLines[0].table_no);
        Assert.Equal("厅2", loaded.restaurantLines[1].table_no);
        Assert.Equal(originalEntertain && appendedEntertain, loaded.allEntrtain);
        Assert.Equal(order.id, (await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9)).id);
    }

    [Fact]
    public async Task PaidRestaurantOrderCanAppendAndPayOnlyNewAmount()
    {
        await using var fixture = await CoachFixture.Create();
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var first = await Controller().EffectUnpaidOrder(original.id, "现金", false, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(first.Result).Value).code);
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        await service.AppendAsync(original.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 20, discount = 5 }, 9);
        var pending = await Controller().GetOrder(original.id);
        Assert.Equal(15, pending.paying_amount);
        Assert.Equal(53.50, pending.totalCharge);
        var second = await Controller().EffectUnpaidOrder(original.id, "现金", false, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(second.Result).Value).code);
        var loaded = await Controller().GetOrder(original.id);
        Assert.Equal(53.50, loaded.paidAmount);
        var payments = await fixture.NewContext().orderPayment.AsNoTracking().Where(x => x.order_id == original.id).OrderBy(x => x.id).ToListAsync();
        Assert.Equal(new[] { 38.50, 15 }, payments.Select(p => p.amount).ToArray());
    }

    [Fact]
    public async Task OldClientOriginalWithEmptyNewFieldsIsFilledBeforeAppend()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.entertain = true; request.memo = "原备注";
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var db = fixture.NewContext();
        var oldRow = await db.restaurantOrder.AsTracking().SingleAsync(x => x.order_id == original.id);
        oldRow.amount = null; oldRow.entertain = null; oldRow.memo = null; oldRow.staff_id = null;
        await db.SaveChangesAsync();
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var prior = Assert.Single(await service.GetLinesAsync(original.id));
        Assert.Equal(38.5m, prior.amount); Assert.True(prior.entertain); Assert.Equal("原备注", prior.memo);
        await service.AppendAsync(original.id, new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 20 }, 9);
        var rows = await fixture.NewContext().restaurantOrder.AsNoTracking().Where(x => x.order_id == original.id).OrderBy(x => x.id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].is_original); Assert.Equal(38.5m, rows[0].amount); Assert.True(rows[0].entertain);
        Assert.False(rows[1].is_original); Assert.Equal(20m, rows[1].amount);
        var loaded = await new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(original.id);
        Assert.Equal("卡1", loaded.restaurantInfo!.table_no);
        Assert.Equal(20, loaded.paying_amount);
    }

    [Fact]
    public async Task RestaurantAppendEndpointsRequireStaffAndReturnRowsFromRestaurantOrder()
    {
        await using var fixture = await CoachFixture.Create();
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var request = new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 20 };
        var denied = await new RestaurantOrderController(fixture.NewContext()).Append(original.id, request, "invalid-session");
        Assert.Equal(1, Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(denied.Result).Value).code);
        var added = await new RestaurantOrderController(fixture.NewContext()).Append(original.id, request, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(added.Result).Value).code);
        var linesResult = await new RestaurantOrderController(fixture.NewContext()).GetLines(original.id, "session-1");
        var lines = Assert.IsType<ApiResult<List<RestaurantOrder>?>>(Assert.IsType<OkObjectResult>(linesResult.Result).Value).data!;
        Assert.Equal(2, lines.Count);
        Assert.True(lines[0].is_original); Assert.Equal("卡1", lines[0].table_no);
        Assert.False(lines[1].is_original); Assert.Equal("厅2", lines[1].table_no);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var listResult = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today,
            "session-1", null, isTest: true);
        var list = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(listResult.Result).Value).data!;
        var listed = Assert.Single(list.items);
        Assert.Equal("卡1", listed.restaurantInfo!.table_no);
        Assert.Equal(2, listed.restaurantLines.Count);
        Assert.Equal(58.5m, list.restaurantTotalAmount);
    }

    [Fact]
    public async Task ActivePaymentBlocksAppendAndOldCancellationDoesNotCancelNewPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var firstResult = await Controller().GetWepayPayment(original.id, null, "session-1");
        var first = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(firstResult.Result).Value).data!;
        var service = new RestaurantOrderAppendService(fixture.NewContext());
        var append = new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 10 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AppendAsync(original.id, append, 9));
        await Controller().CancelPaying(original.id, "session-1", paymentId: first.id);
        await service.AppendAsync(original.id, append, 9);
        var secondResult = await Controller().GetWepayPayment(original.id, null, "session-1");
        var second = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(secondResult.Result).Value).data!;
        Assert.Equal(48.50, second.amount);
        await Controller().CancelPaying(original.id, "session-1", paymentId: first.id);
        Assert.Equal(1, (await fixture.NewContext().orderPayment.AsNoTracking().SingleAsync(x => x.id == second.id)).valid);
    }

    [Fact]
    public async Task LatePaymentCallbackRetainsUnpaidAppendedBalance()
    {
        await using var fixture = await CoachFixture.Create();
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var db = fixture.NewContext();
        var oldPayment = new OrderPayment { order_id = original.id, pay_method = "微信支付", amount = 38.5, status = "待支付", valid = 0 };
        db.orderPayment.Add(oldPayment); await db.SaveChangesAsync();
        await new RestaurantOrderAppendService(fixture.NewContext()).AppendAsync(original.id,
            new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 15 }, 9);
        var callbackDb = fixture.NewContext();
        var payment = await callbackDb.orderPayment.AsTracking().SingleAsync(p => p.id == oldPayment.id);
        payment.status = "支付成功"; payment.valid = 1; await callbackDb.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.DealSuccessPaidOrder(original.id, oldPayment.id);
        var loaded = await controller.GetOrder(original.id);
        Assert.Equal(38.5, loaded.paidAmount);
        Assert.Equal(15, loaded.paying_amount);
        Assert.Equal(0, loaded.dealed);
    }

    [Fact]
    public async Task PreviouslyPaidWechatPaymentCannotBeReusedForAnEqualNewBalance()
    {
        await using var fixture = await CoachFixture.Create();
        var original = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var db = fixture.NewContext();
        var trackedOrder = await db.order.AsTracking().SingleAsync(o => o.id == original.id);
        trackedOrder.dealed = 1; trackedOrder.paying_amount = null;
        var oldPayment = new OrderPayment { order_id = original.id, pay_method = "微信支付", amount = 38.5, status = "支付成功", valid = 1 };
        db.orderPayment.Add(oldPayment); await db.SaveChangesAsync();
        await new RestaurantOrderAppendService(fixture.NewContext()).AppendAsync(original.id,
            new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅2", amount = 38.5m }, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.WechatPayByOrderPayment(oldPayment.id, "session-3");
        var result = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(1, result.code);
        Assert.Equal("支付单已完成或已取消", result.message);
    }

    [Fact]
    public async Task RestaurantMemoUpdatesAreAuditedAndStaleEditsAreRejected()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.memo = "原备注";
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var serviceType = typeof(RestaurantOrderService).Assembly.GetType("SnowmeetApi.Services.RestaurantOrderMemoService");
        Assert.NotNull(serviceType);
        var service = Activator.CreateInstance(serviceType, fixture.NewContext())!;
        var method = serviceType.GetMethod("UpdateAsync");
        Assert.NotNull(method);
        Task Update(string memo, string expected) => (Task)method.Invoke(service, new object[] { order.id, memo, expected, 9 })!;
        await Update("新备注", "原备注");
        await Update("新备注", "新备注");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Update("旧页面覆盖", "原备注"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Update(new string('字', 201), "新备注"));
        var saved = await fixture.NewContext().order.AsNoTracking().SingleAsync(o => o.id == order.id);
        Assert.Equal("新备注", saved.memo);
        var logs = await fixture.NewContext().coreDataModLog.AsNoTracking().Where(l => l.table_name == "Order" && l.field_name == "memo" && l.key_value == order.id).ToListAsync();
        var log = Assert.Single(logs);
        Assert.Equal("原备注", log.prev_value);
        Assert.Equal("新备注", log.current_value);
        Assert.Equal(9, log.staff_id);
    }

    [Fact]
    public async Task RestaurantMemoEndpointsRequireStaffAndReturnHistory()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new RestaurantOrderController(fixture.NewContext());
        var request = new RestaurantOrderController.UpdateMemoRequest { memo = "新备注", expectedMemo = "" };
        var denied = await controller.UpdateMemo(order.id, request, "invalid-session");
        Assert.Equal(1, Assert.IsType<ApiResult<object?>>(Assert.IsType<OkObjectResult>(denied.Result).Value).code);
        var updated = await controller.UpdateMemo(order.id, request, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<object?>>(Assert.IsType<OkObjectResult>(updated.Result).Value).code);
        var historyResult = await controller.GetMemoHistory(order.id, "session-1");
        var history = Assert.IsType<ApiResult<List<RestaurantOrderMemoService.MemoHistory>?>>(Assert.IsType<OkObjectResult>(historyResult.Result).Value).data!;
        var entry = Assert.Single(history);
        Assert.Equal("", entry.previous);
        Assert.Equal("新备注", entry.current);
        Assert.True(entry.staffId.HasValue);
        var deniedHistory = await controller.GetMemoHistory(order.id, "invalid-session");
        Assert.Equal(1, Assert.IsType<ApiResult<List<RestaurantOrderMemoService.MemoHistory>?>>(Assert.IsType<OkObjectResult>(deniedHistory.Result).Value).code);
    }

    [Fact]
    public async Task EntertainedRestaurantOrderIsEffectiveWithoutPaymentAndCanBeFiltered()
    {
        await using var fixture = await CoachFixture.Create();
        var token = Guid.NewGuid().ToString();
        RestaurantOrderRequest Make(bool entertain) => System.Text.Json.JsonSerializer.Deserialize<RestaurantOrderRequest>(
            System.Text.Json.JsonSerializer.Serialize(new { requestId = token, tableNo = "卡1", amount = 38.50m, discount = 8.50m, isTest = true, entertain }))!;
        var service = new RestaurantOrderService(fixture.NewContext());
        var order = await service.CreateAsync(Make(true), 9);
        var normal = await service.CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(1, loaded.entertain);
        Assert.True(loaded.haveEntertain);
        Assert.Equal(1, loaded.dealed);
        Assert.Equal(38.50, loaded.total_amount);
        Assert.Equal(8.50m, loaded.restaurantInfo!.discount_amount);
        Assert.Equal(8.50, loaded.discountAmount);
        Assert.Equal(0, loaded.totalCharge);
        Assert.Equal(0, loaded.paying_amount);
        Assert.Empty(loaded.availablePayments);
        Assert.Equal(order.id, (await service.CreateAsync(Make(true), 9)).id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(Make(false), 9));
        var online = await controller.GetWepayPayment(order.id, null, "session-1");
        Assert.Equal("本单无需在线支付", Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(online.Result).Value).message);
        async Task<OrderController.PagedOrderResult> Query(bool? value) {
            var response = await controller.GetOrdersByStaffPaged(null, "多呆一会儿吧", "餐饮", null, DateTime.Today, DateTime.Today, "session-1", null, isEntertain: value);
            return Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(response.Result).Value).data!;
        }
        Assert.Contains((await Query(true)).items, x => x.id == order.id);
        Assert.DoesNotContain((await Query(true)).items, x => x.id == normal.id);
        Assert.Contains((await Query(false)).items, x => x.id == normal.id);
        Assert.DoesNotContain((await Query(false)).items, x => x.id == order.id);
        Assert.Equal(2, (await Query(null)).total);
    }

    [Fact]
    public async Task RestaurantMemoIsSavedAndCannotChangeOnIdempotentRetry()
    {
        await using var fixture = await CoachFixture.Create();
        var id = Guid.NewGuid().ToString();
        RestaurantOrderRequest Make(string memo) => System.Text.Json.JsonSerializer.Deserialize<RestaurantOrderRequest>(
            System.Text.Json.JsonSerializer.Serialize(new { requestId = id, tableNo = "卡1", amount = 38.50m, isTest = true, memo }))!;
        var service = new RestaurantOrderService(fixture.NewContext());
        var saved = await service.CreateAsync(Make("少辣，靠窗"), 9);
        var readBack = await new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(saved.id);
        Assert.Equal("少辣，靠窗", readBack.memo);
        Assert.Equal(saved.id, (await service.CreateAsync(Make("少辣，靠窗"), 9)).id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(Make("不要辣"), 9));
    }

    [Fact]
    public async Task RestaurantMemoLongerThan200CharactersIsRejected()
    {
        await using var fixture = await CoachFixture.Create();
        var request = System.Text.Json.JsonSerializer.Deserialize<RestaurantOrderRequest>(System.Text.Json.JsonSerializer.Serialize(
            new { requestId = Guid.NewGuid().ToString(), tableNo = "卡1", amount = 10m, memo = new string('字', 201) }))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        Assert.Equal(0, await fixture.NewContext().order.CountAsync(o => o.type == "餐饮"));
    }

    [Fact]
    public async Task CheckoutTimeIsRecordedAndChangingItOnRetryIsRejected()
    {
        await using var fixture = await CoachFixture.Create();
        var token = Guid.NewGuid().ToString();
        RestaurantOrderRequest Make(string checkoutTime) => System.Text.Json.JsonSerializer.Deserialize<RestaurantOrderRequest>(
            $"{{\"requestId\":\"{token}\",\"tableNo\":\"卡1\",\"amount\":38.50,\"isTest\":true,\"checkoutTime\":\"{checkoutTime}\"}}")!;
        var service = new RestaurantOrderService(fixture.NewContext());
        var order = await service.CreateAsync(Make("2026-11-27 18:35"), 9);
        var infoJson = System.Text.Json.JsonSerializer.SerializeToElement(order.restaurantInfo);
        Assert.Equal("2026-11-27T18:35:00", infoJson.GetProperty("checkout_time").GetString());
        var loaded = await new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(order.id);
        Assert.Equal("2026-11-27T18:35:00", System.Text.Json.JsonSerializer.SerializeToElement(loaded.restaurantInfo).GetProperty("checkout_time").GetString());
        await service.CreateAsync(Make("2026-11-27 18:35"), 9);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(Make("2026-11-27 18:36"), 9));
    }

    [Fact]
    public async Task OlderClientDefaultsCheckoutTimeToCurrentMinuteAndCanRetry()
    {
        await using var fixture = await CoachFixture.Create();
        var service = new RestaurantOrderService(fixture.NewContext());
        var request = Request(Guid.NewGuid().ToString());
        var before = DateTime.Now.AddMinutes(-1);
        var order = await service.CreateAsync(request, 9);
        var checkoutTime = order.restaurantInfo!.checkout_time!.Value;
        Assert.InRange(checkoutTime, before, DateTime.Now);
        Assert.Equal(0, checkoutTime.Second);
        Assert.Equal(order.id, (await service.CreateAsync(request, 9)).id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2026-02-30 18:35")]
    [InlineData("2026-11-27 18:35:00")]
    public async Task InvalidCheckoutTimeDoesNotCreateAnOrder(string checkoutTime)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.checkoutTime = checkoutTime;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        Assert.Equal(0, await fixture.NewContext().order.CountAsync(o => o.type == "餐饮"));
    }

    [Fact]
    public async Task CreatesRestaurantOrderWithTableAndIdempotentRetry()
    {
        await using var fixture = await CoachFixture.Create();
        var service = new RestaurantOrderService(fixture.NewContext());
        var request = Request(Guid.NewGuid().ToString());
        var order = await service.CreateAsync(request, 9);
        var retry = await service.CreateAsync(request, 9);
        Assert.Equal(order.id, retry.id);
        Assert.Equal("多呆一会儿吧", order.shop);
        Assert.Equal("餐饮", order.type);
        Assert.StartsWith("QJ_CY_" + DateTime.Now.ToString("yyMMdd") + "_", order.code);
        Assert.Equal(38.50, order.total_amount);
        Assert.Equal(38.50, order.paying_amount);
        Assert.Equal(1, order.is_test);
        Assert.Equal("卡1", order.restaurantInfo!.table_no);
        Assert.Equal(1, await fixture.NewContext().order.CountAsync(o => o.type == "餐饮"));
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal("卡1", loaded.restaurantInfo!.table_no);
    }

    [Fact]
    public async Task ReusedRequestCannotChangeTableOrAmount()
    {
        await using var fixture = await CoachFixture.Create();
        var service = new RestaurantOrderService(fixture.NewContext());
        var request = Request(Guid.NewGuid().ToString());
        await service.CreateAsync(request, 9);
        request.amount = 99m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(request, 9));
    }

    [Theory]
    [InlineData(0, 38.50)]
    [InlineData(8.50, 30)]
    [InlineData(38.50, 0)]
    public async Task DiscountIsRecordedAndOnlyNetAmountIsPayable(double discount, double net)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString());
        request.discount = (decimal)discount;
        var service = new RestaurantOrderService(fixture.NewContext());
        var order = await service.CreateAsync(request, 9);
        var retry = await service.CreateAsync(request, 9);
        Assert.Equal(order.id, retry.id);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var loaded = await controller.GetOrder(order.id);
        Assert.Equal(38.50, loaded.total_amount);
        Assert.Equal((decimal)discount, loaded.restaurantInfo!.discount_amount);
        Assert.Equal(discount, loaded.discountAmount);
        Assert.Equal(net, loaded.totalCharge);
        Assert.Equal(net, loaded.paying_amount);
        var rows = await fixture.NewContext().discount.Where(x => x.order_id == order.id && x.valid == 1).ToListAsync();
        Assert.Equal(discount > 0 ? 1 : 0, rows.Count);
        if (rows.Count > 0)
        {
            Assert.Equal(discount, rows[0].amount);
            Assert.Null(rows[0].biz_id); // 不关联旧的 fd_order 菜品明细
        }
        request.discount = request.discount == 0 ? 1 : 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(request, 9));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(38.51)]
    [InlineData(0.001)]
    public async Task InvalidDiscountDoesNotCreateAnOrder(double discount)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.discount = (decimal)discount;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        Assert.Equal(0, await fixture.NewContext().order.CountAsync(o => o.type == "餐饮"));
    }

    [Theory]
    [InlineData("微信支付")]
    [InlineData("支付宝")]
    public async Task OnlinePaymentUsesNetAmountAndRejectsDifferentAmount(string method)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.discount = 8.50m;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        ApiResult<OrderPayment?> Unwrap(object? value) => Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(value).Value);
        ApiResult<OrderPayment?> rejected = method == "微信支付"
            ? Unwrap((await controller.GetWepayPayment(order.id, 38.5, "session-1")).Result)
            : Unwrap((await controller.GetAlipayMiniPayment(order.id, 38.5, "session-1")).Result);
        Assert.Equal(1, rejected.code);
        Assert.Equal("付款金额与实收金额不一致", rejected.message);
        ApiResult<OrderPayment?> result = method == "微信支付"
            ? Unwrap((await controller.GetWepayPayment(order.id, null, "session-1")).Result)
            : Unwrap((await controller.GetAlipayMiniPayment(order.id, null, "session-1")).Result);
        Assert.Equal(0, result.code);
        Assert.Equal(30, result.data!.amount);
        if (method == "微信支付") Assert.Equal(15, result.data.mch_id);
    }

    [Theory]
    [InlineData("普通", 50, 0, 1)]      // 多付：结清
    [InlineData("普通", 20, 18.5, 0)]   // 少付：还差 18.5
    [InlineData("挂账", 50, 0, 1)]      // 挂账多付：平账
    [InlineData("挂账", 20, 18.5, 0)]
    public async Task CustomerCanChooseAmountOnStaffIssuedCode(string payOption, double amount, double remaining, int dealed)
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        await fixture.NewContext().order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.pay_option, payOption));
        OrderController Controller() => new(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var issued = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>((await Controller().GetWepayPayment(order.id, null, "session-1")).Result).Value).data!;
        async Task<OrderPayment> Payment() => await fixture.NewContext().orderPayment.AsNoTracking().SingleAsync(p => p.id == issued.id);
        var controller = Controller();
        Assert.Null(await controller.ApplyCustomerAmountAsync(await controller.GetOrder(order.id), await Payment(), amount));
        Assert.Equal(amount, (await Payment()).amount);
        var log = await fixture.NewContext().coreDataModLog.AsNoTracking().SingleAsync(l => l.table_name == "order_payment" && l.field_name == "amount" && l.key_value == issued.id);
        Assert.Equal("38.50", log.prev_value);

        await fixture.NewContext().orderPayment.Where(p => p.id == issued.id).ExecuteUpdateAsync(s => s.SetProperty(p => p.status, "支付成功"));
        await Controller().DealSuccessPaidOrder(order.id, issued.id);
        var saved = await fixture.NewContext().order.AsNoTracking().SingleAsync(o => o.id == order.id);
        Assert.Equal(remaining, saved.paying_amount ?? 0, 2);
        Assert.Equal(dealed, saved.dealed);
        if (payOption == "挂账") Assert.Equal(dealed == 1 ? "挂账已结" : "挂账部分结", (await Controller().GetOrder(order.id)).orderStatus);
    }

    [Fact]
    public async Task CustomerAmountIsRejectedWhenInvalidPaidOrOldChannelTradeCannotBeClosed()
    {
        await using var fixture = await CoachFixture.Create();
        var created = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var order = await controller.GetOrder(created.id);
        OrderPayment Pending() => new() { id = 987654, order_id = created.id, pay_method = "微信支付", amount = 38.5, status = "待支付", valid = 1 };
        foreach (var bad in new[] { 0, -1, 1.001, double.NaN, 10000001 })
            Assert.Equal("请输入正确的付款金额", await controller.ApplyCustomerAmountAsync(order, Pending(), bad));
        var paid = Pending(); paid.status = "支付成功";
        Assert.Equal("支付单已完成或已取消", await controller.ApplyCustomerAmountAsync(order, paid, 50));
        // 旧金额已在微信建单、关不掉：不换金额，避免两个金额都能付
        var submitted = Pending(); submitted.prepay_id = "wx-old"; submitted.out_trade_no = "OLD_01"; submitted.mch_id = -1;
        Assert.StartsWith("原支付单关闭失败", await controller.ApplyCustomerAmountAsync(order, submitted, 50));
        Assert.Equal(38.5, submitted.amount);
        order.type = "养护";
        Assert.Equal("这笔订单不能修改付款金额", await controller.ApplyCustomerAmountAsync(order, Pending(), 50));
    }

    [Fact]
    public async Task HistoricalRestaurantOrderRetainsPartialAlipayPayment()
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var db = fixture.NewContext();
        var historical = await db.order.AsTracking().SingleAsync(o => o.id == order.id);
        historical.order_source = null;
        await db.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.GetAlipayMiniPayment(order.id, 10, "session-1");
        var result = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        Assert.Equal(10, result.data!.amount);
    }

    [Fact]
    public async Task FullyDiscountedOrderNeedsNoPaymentAndOlderPendingOnesCanStillBeConfirmed()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.discount = request.amount!.Value;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var payment = await controller.GetWepayPayment(order.id, null, "session-1");
        var rejected = Assert.IsType<ApiResult<OrderPayment?>>(Assert.IsType<OkObjectResult>(payment.Result).Value);
        Assert.Equal("本单无需在线支付", rejected.message);
        // 部署前开的 0 元单还停在 dealed=0，仍走原来的「确认生效」
        await fixture.NewContext().order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.dealed, 0));
        var response = await controller.EffectUnpaidOrder(order.id, "免费", false, "session-1");
        var result = Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        var saved = await fixture.NewContext().order.AsNoTracking().SingleAsync(o => o.id == order.id);
        Assert.Equal(1, saved.dealed);
        Assert.Equal(0, await fixture.NewContext().orderPayment.CountAsync(p => p.order_id == order.id));
    }

    [Fact]
    public async Task CashPaymentRecordsTheNetAmount()
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.discount = 8.50m;
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9);
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.EffectUnpaidOrder(order.id, "现金", false, "session-1");
        var result = Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        var payment = await fixture.NewContext().orderPayment.AsNoTracking().SingleAsync(p => p.order_id == order.id);
        Assert.Equal(30, payment.amount);
        Assert.Equal("支付成功", payment.status);
    }

    [Fact]
    public void CentRoundingDoesNotMarkFullyPaidRestaurantOrderAsPartiallyPaid()
    {
        var order = new Order {
            type = "餐饮", shop = "多呆一会儿吧", order_source = RestaurantOrder.OrderSource, total_amount = 0.05,
            discounts = new List<Discount> { new() { amount = 0.03, valid = 1 } },
            payments = new List<OrderPayment> { new() { amount = 0.02, valid = 1, pay_method = "现金", status = "支付成功" } }
        };
        Assert.Equal(0.02, order.totalCharge);
        Assert.Equal("支付成功", order.orderStatus);
    }

    [Theory]
    [InlineData("微信支付", "wepay")]
    [InlineData("支付宝", "alipay")]
    public async Task CustomerPaymentGetsCurrentRestaurantOrderAndTable(string method, string expectedStage)
    {
        await using var fixture = await CoachFixture.Create();
        var order = await new RestaurantOrderService(fixture.NewContext()).CreateAsync(Request(Guid.NewGuid().ToString()), 9);
        var payment = new OrderPayment { order_id = order.id, pay_method = method, amount = 38.50, status = "待支付", valid = 1 };
        fixture.Db.orderPayment.Add(payment);
        await fixture.Db.SaveChangesAsync();
        var controller = new OrderController(fixture.NewContext(), fixture.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await controller.GetOrderFromPaymentByCustomer(payment.id, "session-3");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        Assert.Equal(order.id, result.data!.id);
        Assert.Equal("卡1", result.data.restaurantInfo!.table_no);
        var scan = new ScanQrCode { scaned = 1, scaner_member_id = CoachFixture.StudentA, cell = "13800000000", scan_time = payment.create_date.AddMinutes(-1) };
        payment.order = result.data;
        var stage = ReceptCheckinRules.CustomerStage(scan, new[] { payment }, DateTime.Now);
        Assert.Equal(expectedStage, stage.stage);
        Assert.Equal(payment.id, stage.paymentId);
    }

    [Theory]
    [InlineData("", 20)]
    [InlineData("卡1", -1)]
    public async Task InvalidDataCannotCreateOrder(string table, decimal amount)
    {
        await using var fixture = await CoachFixture.Create();
        var request = Request(Guid.NewGuid().ToString()); request.tableNo = table; request.amount = amount;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantOrderService(fixture.NewContext()).CreateAsync(request, 9));
        Assert.Equal(0, await fixture.NewContext().order.CountAsync(o => o.type == "餐饮"));
    }
}
