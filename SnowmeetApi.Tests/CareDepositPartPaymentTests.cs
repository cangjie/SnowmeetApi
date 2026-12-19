using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

/// <summary>养护混合支付：储值先抵扣一部分，剩余应付走微信/支付宝/现金等原有收款；储值部分退款自动退回储值账户。</summary>
public class CareDepositPartPaymentTests
{
    private const int AccountId = 30;
    private const string Clerk = "session-7";   // 店员，title_level 100
    private const string Admin = "session-1";   // 管理员，title_level 300

    private static ApiResult<Order?> Result(ActionResult<ApiResult<Order?>> response) =>
        (ApiResult<Order?>)((OkObjectResult)response.Result!).Value!;

    private static OrderController Controller(ApplicationDBContext db, CoachFixture f) =>
        new(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    /// <summary>会员 A 有一个储值账户（余额 balance），名下一张未生效、已核验本人、勾了储值意向的养护单（应付 total）。</summary>
    private static async Task<Order> Seed(CoachFixture f, double balance, double total = 230, bool verified = true)
    {
        f.Db.depositAccount.Add(new DepositAccount { id = AccountId, member_id = CoachFixture.StudentA, type = "服务储值", sub_type = "",
            deposit_no = "t-" + AccountId, valid = 1, income_amount = balance, consume_amount = 0, create_date = DateTime.Now });
        f.Db.depositBalance.Add(new DepositBalance { deposit_id = AccountId, member_id = CoachFixture.StudentA, amount = balance,
            valid = 1, create_date = DateTime.Now });
        var order = new Order { type = "养护", shop = "万龙服务中心", code = "WF_YH_261218_00001", valid = 1, recepting = 0, dealed = 0,
            member_id = CoachFixture.StudentA, total_amount = total, paying_amount = total, wechat_unverified = verified,
            pay_with_deposit = true, cares = new List<Care> { new() { equipment = "双板", valid = 1, need_edge = 1, need_wax = 1 } } };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        return order;
    }

    private static async Task<double> Available(CoachFixture f)
    {
        await using var read = f.NewContext();
        var account = await read.depositAccount.AsNoTracking().SingleAsync(a => a.id == AccountId);
        return Math.Round(account.income_amount - account.consume_amount, 2);
    }

    [Fact]
    public async Task PartialDepositDeductsBalanceAndLeavesRemainderToPay()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        await using var db = f.NewContext();
        var result = Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk));
        Assert.Equal(0, result.code);
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.payments).SingleAsync(o => o.id == order.id);
        Assert.Equal(0, saved.dealed);                       // 还没付清，不生效
        Assert.Equal(130, saved.paying_amount);              // 剩余应付
        Assert.False(saved.pay_with_deposit);                // 储值意向已用掉，结算页改走普通收款
        var payment = Assert.Single(saved.payments);
        Assert.Equal(("储值支付", "支付成功", 100.0), (payment.pay_method, payment.status, payment.amount));
        var flow = Assert.Single(await read.depositBalance.Where(b => b.payment_id == payment.id).ToListAsync());
        Assert.Equal(-100, flow.amount);
        Assert.Equal(order.id, flow.order_id);
        Assert.Equal(0, await Available(f));
        Assert.Equal(1, await read.care.CountAsync(c => c.order_id == order.id && c.task_flow_code == null));   // 养护没有开始
    }

    [Fact]
    public async Task PayingTheRemainderEffectsTheOrder()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        var wechat = new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "支付成功", valid = 1, amount = 130,
            member_id = CoachFixture.StudentA, paid_date = DateTime.Now };
        f.Db.orderPayment.Add(wechat);
        await f.Db.SaveChangesAsync();
        await using (var db = f.NewContext())
            await Controller(db, f).DealSuccessPaidOrder(order.id, wechat.id);
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.cares).SingleAsync(o => o.id == order.id);
        Assert.Equal(1, saved.dealed);
        Assert.Null(saved.paying_amount);
        Assert.All(saved.cares, c => Assert.NotNull(c.task_flow_code));
    }

    [Fact]
    public async Task ShortPaymentKeepsMixedOrderUneffectedWithRemainingAmount()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        var wechat = new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "支付成功", valid = 1, amount = 50,
            member_id = CoachFixture.StudentA, paid_date = DateTime.Now };
        f.Db.orderPayment.Add(wechat);
        await f.Db.SaveChangesAsync();
        await using (var db = f.NewContext())
            await Controller(db, f).DealSuccessPaidOrder(order.id, wechat.id);
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.cares).SingleAsync(o => o.id == order.id);
        Assert.Equal(0, saved.dealed);                       // 储值 100 + 微信 50 < 230，不能生效
        Assert.Equal(80, saved.paying_amount);
        Assert.All(saved.cares, c => Assert.Null(c.task_flow_code));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(230)]     // 够付整单，请走原来的整单储值
    [InlineData(300)]
    [InlineData(100.001)]
    public async Task InvalidAmountIsRejectedWithoutTouchingBalance(double amount)
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 500);
        await using var db = f.NewContext();
        Assert.NotEqual(0, Result(await Controller(db, f).PayCareDepositPart(order.id, amount, Clerk)).code);
        await using var read = f.NewContext();
        Assert.Empty(await read.orderPayment.Where(p => p.order_id == order.id).ToListAsync());
        Assert.Equal(230, (await read.order.SingleAsync(o => o.id == order.id)).paying_amount);
        Assert.Equal(500, await Available(f));
    }

    [Fact]
    public async Task AmountAboveBalanceIsRejected()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 80);
        await using var db = f.NewContext();
        var result = Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk));
        Assert.NotEqual(0, result.code);
        Assert.Contains("余额不足", result.message);
        Assert.Equal(80, await Available(f));
    }

    [Theory]
    [InlineData("unverified")]
    [InlineData("unauthorized")]
    [InlineData("effective")]
    [InlineData("closed")]
    [InlineData("paid-before")]
    public async Task OnlyVerifiedUnpaidOpenCareOrderOfStaffCanUseIt(string scenario)
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100, verified: scenario != "unverified");
        // 库上下文全局不跟踪，改已有行要用批量更新
        if (scenario == "effective")
            await f.Db.order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.dealed, 1));
        if (scenario == "closed")
            await f.Db.order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.closed, 1));
        if (scenario == "paid-before")
        {
            f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 20 });
            await f.Db.SaveChangesAsync();
        }
        await using var db = f.NewContext();
        Assert.NotEqual(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, scenario == "unauthorized" ? "bad-session" : Clerk)).code);
        Assert.Equal(100, await Available(f));
        await using var read = f.NewContext();
        Assert.DoesNotContain(await read.orderPayment.Where(p => p.order_id == order.id).ToListAsync(), p => p.pay_method == "储值支付");
    }

    [Fact]
    public async Task WholeDepositPaymentIsRefusedAfterPartialDeduction()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 500);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        await using var again = f.NewContext();
        Assert.NotEqual(0, Result(await Controller(again, f).PayWithDeposit(order.id, Clerk)).code);
        Assert.Equal(400, await Available(f));
    }

    [Fact]
    public async Task UndoGivesBalanceBackAndRestoresFullAmountDue()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        // 余款已出过待支付的收款单，撤销时一并作废
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "现金", status = "待支付", valid = 1, amount = 130 });
        await f.Db.SaveChangesAsync();
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).UndoCareDepositPart(order.id, Clerk)).code);
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.payments).SingleAsync(o => o.id == order.id);
        Assert.Equal(230, saved.paying_amount);
        Assert.True(saved.pay_with_deposit);                 // 回到开单时勾选储值的状态
        Assert.Equal(0, saved.dealed);
        Assert.Equal(0, saved.paidAmount);
        Assert.All(saved.payments, p => Assert.Equal(0, p.valid));
        Assert.Equal(100, await Available(f));
        Assert.Contains(await read.coreDataModLog.Where(l => l.key_value == order.id).ToListAsync(), l => (l.scene ?? "").Contains("撤销储值抵扣"));
    }

    [Theory]
    [InlineData("other-paid")]
    [InlineData("effective")]
    [InlineData("nothing-to-undo")]
    [InlineData("unauthorized")]
    public async Task UndoIsRefusedWhenOrderHasMoneyFromOtherChannelOrIsEffective(string scenario)
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        if (scenario != "nothing-to-undo")
            await using (var db = f.NewContext())
                Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        if (scenario == "other-paid")
            f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "支付成功", valid = 1, amount = 30 });
        if (scenario == "effective")
            await f.Db.order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.dealed, 1));
        await f.Db.SaveChangesAsync();
        await using var undo = f.NewContext();
        Assert.NotEqual(0, Result(await Controller(undo, f).UndoCareDepositPart(order.id, scenario == "unauthorized" ? "bad-session" : Clerk)).code);
        await using var read = f.NewContext();
        if (scenario != "nothing-to-undo")
        {
            Assert.Equal(0, await Available(f));
            Assert.Equal(1, await read.orderPayment.CountAsync(p => p.order_id == order.id && p.pay_method == "储值支付" && p.valid == 1));
        }
    }

    private static async Task<(int depositPaymentId, int cashPaymentId)> EffectiveMixedOrder(CoachFixture f, Order order)
    {
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        var cash = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 130,
            member_id = CoachFixture.StudentA, paid_date = DateTime.Now };
        f.Db.orderPayment.Add(cash);
        await f.Db.SaveChangesAsync();
        await using (var db = f.NewContext())
            await Controller(db, f).DealSuccessPaidOrder(order.id, cash.id);
        await using var read = f.NewContext();
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).dealed);
        return (await read.orderPayment.Where(p => p.order_id == order.id && p.pay_method == "储值支付").Select(p => p.id).SingleAsync(), cash.id);
    }

    private static OrderPaymentRefund Refund(int paymentId, double amount) => new() { payment_id = paymentId, amount = amount, reason = "测试退款" };

    [Fact]
    public async Task RefundOfDepositPartReturnsMoneyToAccountOnce()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        var (depositPaymentId, _) = await EffectiveMixedOrder(f, order);
        Assert.Equal(0, await Available(f));
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(depositPaymentId, 40) }, Admin)).code);
        Assert.Equal(40, await Available(f));
        await using var read = f.NewContext();
        var back = Assert.Single(await read.depositBalance.Where(b => b.payment_id == depositPaymentId && b.amount > 0).ToListAsync());
        Assert.Equal((40.0, order.id, AccountId), (back.amount, back.order_id, back.deposit_id));
        Assert.Equal("订单退款", back.biz_type);
        Assert.Equal(1, back.valid);
        var refundId = (await read.orderPaymentRefund.SingleAsync(r => r.payment_id == depositPaymentId)).id;
        Assert.Equal(refundId.ToString(), back.biz_id);
        // 再退剩下的 60，合计退回 100；超额退款被拒，余额不再变化
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(depositPaymentId, 60) }, Admin)).code);
        Assert.Equal(100, await Available(f));
        await using (var db = f.NewContext())
            Assert.NotEqual(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(depositPaymentId, 1) }, Admin)).code);
        Assert.Equal(100, await Available(f));
    }

    [Fact]
    public async Task RefundOfOtherChannelDoesNotTouchDeposit()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        var (_, cashPaymentId) = await EffectiveMixedOrder(f, order);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(cashPaymentId, 130) }, Admin)).code);
        Assert.Equal(0, await Available(f));
        await using var read = f.NewContext();
        Assert.Empty(await read.depositBalance.Where(b => b.amount > 0 && b.payment_id != null).ToListAsync());
    }

    [Fact]
    public async Task RefundSplitAcrossDepositAndCashReturnsOnlyDepositShare()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        var (depositPaymentId, cashPaymentId) = await EffectiveMixedOrder(f, order);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id,
                new List<OrderPaymentRefund> { Refund(cashPaymentId, 130), Refund(depositPaymentId, 100) }, Admin)).code);
        Assert.Equal(100, await Available(f));
        await using var read = f.NewContext();
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).dealed);
    }

    [Fact]
    public async Task FullRefundOfMixedOrderClosesOrderAndReturnsDepositOnce()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        var (depositPaymentId, cashPaymentId) = await EffectiveMixedOrder(f, order);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id,
                new List<OrderPaymentRefund> { Refund(cashPaymentId, 130), Refund(depositPaymentId, 100) }, Admin)).code);
        await using var read = f.NewContext();
        // 全额退款、没开始养护 → 自动关单；储值只退回一次
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.Equal(100, await Available(f));
        Assert.Single(await read.depositBalance.Where(b => b.payment_id == depositPaymentId && b.amount > 0).ToListAsync());
    }

    [Fact]
    public async Task SinglePaymentRefundEntryAlsoReturnsDepositOnce()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        var (depositPaymentId, cashPaymentId) = await EffectiveMixedOrder(f, order);
        await using (var db = f.NewContext())
        {
            var ctl = new OrderPaymentController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
            // 现金那笔退款不动储值；储值那笔退 30 → 退回 30，且只退一次
            Assert.IsType<OkObjectResult>((await ctl.Refund(cashPaymentId, 50, "测试", Admin)).Result);
            Assert.Equal(0, await Available(f));
            Assert.IsType<OkObjectResult>((await ctl.Refund(depositPaymentId, 30, "测试", Admin)).Result);
        }
        Assert.Equal(30, await Available(f));
        await using var read = f.NewContext();
        var back = Assert.Single(await read.depositBalance.Where(b => b.payment_id == depositPaymentId && b.amount > 0).ToListAsync());
        Assert.Equal(30, back.amount);
        Assert.Equal("订单退款", back.biz_type);
    }

    [Fact]
    public async Task CloseAndReopenAreRefusedWhileDepositIsDeducted()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 100);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 100, Clerk)).code);
        // 已扣储值的订单：不能直接关单、不能退回原单修改，必须先撤销储值抵扣
        await using (var db = f.NewContext())
            Assert.NotEqual(0, Result(await Controller(db, f).CloseUnpaidCareOrder(order.id, Clerk)).code);
        await using (var db = f.NewContext())
        {
            var saved = await db.order.AsNoTracking().SingleAsync(o => o.id == order.id);
            var (allowed, _) = await CareCardSaleService.CheckCareOrderReopenableAsync(db, saved);
            Assert.False(allowed);
        }
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).UndoCareDepositPart(order.id, Clerk)).code);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).CloseUnpaidCareOrder(order.id, Clerk)).code);
        Assert.Equal(100, await Available(f));
    }

    [Fact]
    public async Task RefundOfPartialDepositWithUnpaidRemainingChannelReturnsDeposit()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 11);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayCareDepositPart(order.id, 11, Clerk)).code);
        // 模拟尾款拉起微信支付但未支付成功（待支付），此时直接退储值那笔
        f.Db.orderPayment.Add(new OrderPayment
        {
            order_id = order.id,
            pay_method = "微信支付",
            status = "待支付",
            valid = 1,
            amount = 219,
            staff_id = 10,
            create_date = DateTime.Now
        });
        await f.Db.SaveChangesAsync();
        await using var readBefore = f.NewContext();
        int depositPaymentId = await readBefore.orderPayment
            .Where(p => p.order_id == order.id && p.pay_method == "储值支付")
            .Select(p => p.id).SingleAsync();
        Assert.Equal(0, await Available(f));

        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(depositPaymentId, 11) }, Admin)).code);

        Assert.Equal(11, await Available(f));
        await using var readAfter = f.NewContext();
        var back = Assert.Single(await readAfter.depositBalance.Where(b => b.payment_id == depositPaymentId && b.amount > 0 && b.valid == 1).ToListAsync());
        Assert.Equal(11, back.amount);
        Assert.Equal("订单退款", back.biz_type);
        Assert.Equal(1, (await readAfter.order.SingleAsync(o => o.id == order.id)).closed);
    }

    [Fact]
    public async Task RefundOfDepositOnlyCareOrderReturnsDepositOnce()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, balance: 230);
        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).PayWithDeposit(order.id, Clerk)).code);
        await using var readBefore = f.NewContext();
        int depositPaymentId = await readBefore.orderPayment
            .Where(p => p.order_id == order.id && p.pay_method == "储值支付")
            .Select(p => p.id).SingleAsync();
        Assert.Equal(0, await Available(f));

        await using (var db = f.NewContext())
            Assert.Equal(0, Result(await Controller(db, f).Refund(order.id, new List<OrderPaymentRefund> { Refund(depositPaymentId, 230) }, Admin)).code);

        Assert.Equal(230, await Available(f));
        await using var readAfter = f.NewContext();
        Assert.Single(await readAfter.depositBalance.Where(b => b.payment_id == depositPaymentId && b.amount > 0 && b.valid == 1).ToListAsync());
    }
}
