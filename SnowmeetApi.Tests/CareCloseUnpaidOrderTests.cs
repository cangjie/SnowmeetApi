using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class CareCloseUnpaidOrderTests
{
    private static ApiResult<Order?> Result(ActionResult<ApiResult<Order?>> response) =>
        (ApiResult<Order?>)((OkObjectResult)response.Result!).Value!;

    [Theory]
    [InlineData(120)]
    [InlineData(0)]
    public async Task UnpaidCareOrderCanBeClosedAndPendingPaymentInvalidated(double amount)
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, recepting = 0, dealed = 0,
            total_amount = amount, paying_amount = amount, cares = new List<Care> { new() { equipment = "双板", need_edge = 1 } } };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "现金", status = "待支付", valid = 1, amount = amount });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        Assert.Equal(0, Result(await ctl.CloseUnpaidCareOrder(order.id, "session-7")).code);
        Assert.Equal(0, Result(await ctl.CloseUnpaidCareOrder(order.id, "session-7")).code);
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.payments).SingleAsync(o => o.id == order.id);
        Assert.Equal(1, saved.closed);
        Assert.Equal("订单关闭", saved.orderStatus);
        Assert.Equal(0, Assert.Single(saved.payments).valid);
        Assert.Single(await read.coreDataModLog.Where(l => l.key_value == order.id && l.field_name == "closed" && l.current_value == "1").ToListAsync());
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("wechat-paid-invalid")]
    [InlineData("debt")]
    [InlineData("effective")]
    [InlineData("wrong-type")]
    [InlineData("unauthorized")]
    public async Task CannotClosePaidEffectiveOtherTypeOrUnauthorizedOrder(string scenario)
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = scenario == "wrong-type" ? "租赁" : "养护", shop = "万龙服务中心",
            valid = 1, recepting = 0, dealed = scenario == "effective" ? 1 : 0, total_amount = 120 };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        if (scenario is "paid" or "debt" or "wechat-paid-invalid") f.Db.orderPayment.Add(new OrderPayment { order_id = order.id,
            pay_method = scenario == "wechat-paid-invalid" ? "微信支付" : "现金", status = scenario == "debt" ? "待支付" : "支付成功",
            is_debt = scenario == "debt" ? 1 : 0, valid = scenario == "wechat-paid-invalid" ? 0 : 1, amount = 1 });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        Assert.NotEqual(0, Result(await ctl.CloseUnpaidCareOrder(order.id, scenario == "unauthorized" ? "bad-session" : "session-7")).code);
        await using var read = f.NewContext();
        Assert.Equal(0, (await read.order.SingleAsync(o => o.id == order.id)).closed);
    }

    [Fact]
    public async Task UnconfirmedChannelCloseLeavesOrderAndPaymentOpen()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, recepting = 0, total_amount = 100 };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "待支付",
            out_trade_no = "pending-trade", prepay_id = "pending-prepay", mch_id = null, valid = 1, amount = 100 });
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "现金", status = "待支付", valid = 1, amount = 100 });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var result = Result(await ctl.CloseUnpaidCareOrder(order.id, "session-7"));
        Assert.NotEqual(0, result.code);
        Assert.Contains("支付单", result.message);
        await using var read = f.NewContext();
        Assert.Equal(0, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.All(await read.orderPayment.Where(p => p.order_id == order.id).ToListAsync(), payment => Assert.Equal(1, payment.valid));
        Assert.Empty(await read.coreDataModLog.Where(l => l.key_value == order.id && l.field_name == "closed").ToListAsync());
    }

    [Fact]
    public async Task ClosedCareCannotBePaidOrWrittenOff()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, recepting = 0, closed = 1,
            wechat_unverified = true, total_amount = 0, paying_amount = 0,
            cares = new List<Care> { new() { equipment = "双板", need_edge = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        Assert.NotEqual(0, Result(await ctl.WriteoffCareOrder(order.id, "session-7")).code);
        Assert.NotEqual(0, Result(await ctl.PayWithDeposit(order.id, "session-7")).code);
        Assert.NotEqual(0, Result(await ctl.EffectUnpaidOrder(order.id, "现金", false, "session-7")).code);
        var careCtl = new CareController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => careCtl.EffectCareOrder(order.id));
        var ali = (ApiResult<OrderPayment?>)((OkObjectResult)(await ctl.GetAlipayMiniPayment(order.id, null, "session-7")).Result!).Value!;
        Assert.NotEqual(0, ali.code);
        await using var read = f.NewContext();
        Assert.Equal(0, (await read.order.SingleAsync(o => o.id == order.id)).dealed);
        Assert.Empty(await read.orderPayment.Where(p => p.order_id == order.id).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyLinkedCardSaleClosesTogetherOnlyIfNeitherOrderWasPaid(bool paid)
    {
        await using var f = await CoachFixture.Create();
        var care = new Order { type = "养护", shop = "万龙服务中心", valid = 1, recepting = 0, total_amount = 100 };
        f.Db.order.Add(care); await f.Db.SaveChangesAsync();
        var retail = new Order { type = "零售", shop = "万龙服务中心", valid = 1, recepting = 0,
            order_source = "care_card_reception", source_order_no = care.id.ToString(), total_amount = 200 };
        f.Db.order.Add(retail); await f.Db.SaveChangesAsync();
        f.Db.orderPayment.Add(new OrderPayment { order_id = retail.id, pay_method = "现金", valid = 1, amount = 200,
            status = paid ? "支付成功" : "待支付" });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var saleInfo = await SnowmeetApi.Services.CareCardSaleService.GetInfoAsync(db, care);
        Assert.Equal(paid, saleInfo!.hasPaymentOrDebt);
        var ctl = new OrderController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var result = Result(await ctl.CloseUnpaidCareOrder(care.id, "session-7"));
        Assert.Equal(paid ? 1 : 0, result.code);
        await using var read = f.NewContext();
        Assert.Equal(paid ? 0 : 1, (await read.order.SingleAsync(o => o.id == care.id)).closed);
        Assert.Equal(paid ? 0 : 1, (await read.order.SingleAsync(o => o.id == retail.id)).closed);
        Assert.Equal(paid ? 1 : 0, (await read.orderPayment.SingleAsync(p => p.order_id == retail.id)).valid);
    }
}
