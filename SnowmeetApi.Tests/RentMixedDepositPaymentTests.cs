using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

// 2026-12-19 租赁退租：储值付租金支持「混合」——储值不够付整笔租金时，储值有多少先扣多少，差额继续从押金里扣。
// 设计见 snowmeet_ai_doc/docs/superpowers/specs/2026-12-19-rental-mixed-deposit-rent-design.md。
// 账务公式（应退押金 = 押金 − 租金 + 已用储值支付额）本来就按「所有成功储值支付」加总，不用改；
// 这里钉住的是 PayWithDeposit 新增的可选参数 amount：
//   · 不传（旧版小程序）= 原行为：整笔租金，余额不够回「储值余额不足」；
//   · 传了 = 只扣这个数，且必须 0 < amount ≤ 租金合计、amount ≤ 实际可扣储值（服务储值、未过期的账户），
//     余额在预览后变了就拒绝，绝不静默少扣——否则小程序按预览值退的押金会和实扣对不上。
public class RentMixedDepositPaymentTests
{
    private static HttpContextAccessor Http() => new() { HttpContext = new DefaultHttpContext() };

    private static ApiResult<Order?> Api(ActionResult<ApiResult<Order?>> result) =>
        (ApiResult<Order?>)((OkObjectResult)result.Result!).Value!;

    // 订单会员 = StudentA；租金合计 = rent（一条有效租金明细）；储值账户：(id, 剩余额, 是否已过期)。
    private static async Task<int> Seed(CoachFixture f, double rent, params (int id, double left, bool expired)[] accounts)
    {
        var order = new Order { type = "租赁", shop = "万龙服务中心", valid = 1, recepting = 0, pay_option = "普通",
            member_id = CoachFixture.StudentA };
        order.rentals.Add(new Rental { name = "双板套餐", valid = 1, guaranty = 5000,
            details = new List<RentalDetail> { new() { charge_type = "租金", rental_date = DateTime.Today, amount = rent, valid = 1 } } });
        f.Db.order.Add(order);
        foreach (var (id, left, expired) in accounts)
        {
            f.Db.depositAccount.Add(new DepositAccount { id = id, member_id = CoachFixture.StudentA, type = "服务储值", sub_type = "",
                deposit_no = "mixed-" + id, valid = 1, income_amount = left, consume_amount = 0, create_date = DateTime.Now,
                expire_date = expired ? DateTime.Now.AddDays(-3) : null });
            f.Db.depositBalance.Add(new DepositBalance { deposit_id = id, member_id = CoachFixture.StudentA, amount = left, valid = 1, create_date = DateTime.Now });
        }
        await f.Db.SaveChangesAsync();
        return order.id;
    }

    private static async Task<List<OrderPayment>> DepositPayments(CoachFixture f, int orderId) =>
        await f.NewContext().orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.pay_method == "储值支付").ToListAsync();

    private static async Task<double> Consumed(CoachFixture f, int accountId) =>
        (await f.NewContext().depositAccount.AsNoTracking().SingleAsync(a => a.id == accountId)).consume_amount;

    // ───────────── 不传 amount：旧行为不变 ─────────────

    [Fact]
    public async Task WithoutAmount_EnoughBalance_PaysTheWholeRent()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 500, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7"));

        Assert.Equal(0, api.code);
        var pays = await DepositPayments(f, orderId);
        Assert.Equal(180, Assert.Single(pays).amount);
        Assert.Equal("支付成功", pays[0].status);
        Assert.Equal(180, api.data!.depositPaidAmount);
        Assert.Equal(180, await Consumed(f, 50));
    }

    [Fact]
    public async Task WithoutAmount_InsufficientBalance_StillRefusesAndMovesNoMoney()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 100, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7"));

        Assert.NotEqual(0, api.code);
        Assert.Contains("储值余额不足", api.message);
        Assert.Empty(await DepositPayments(f, orderId));
        Assert.Equal(0, await Consumed(f, 50));
    }

    // ───────────── 传 amount：混合 ─────────────

    [Fact]
    public async Task WithAmount_BelowRent_PaysExactlyThatAmount_AndTheRefundFormulaStillHolds()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 100, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 100));

        Assert.Equal(0, api.code);
        var pay = Assert.Single(await DepositPayments(f, orderId));
        Assert.Equal(100, pay.amount);
        Assert.Equal("支付成功", pay.status);
        Assert.Equal(100, await Consumed(f, 50));
        var flow = await f.NewContext().depositBalance.AsNoTracking().SingleAsync(b => b.payment_id == pay.id);
        Assert.Equal(-100, flow.amount);
        // 应退押金 = 押金 − 租金 + 储值支付额：5000 − 180 + 100，其余 80 从押金里扣
        Assert.Equal(180, api.data!.totalRentSummaryAmount);
        Assert.Equal(100, api.data.depositPaidAmount);
        Assert.Equal(4920, 5000 - api.data.totalRentSummaryAmount!.Value + api.data.depositPaidAmount);
    }

    [Fact]
    public async Task WithAmount_IsRespectedEvenWhenTheBalanceCouldCoverMore()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 500, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 100));

        Assert.Equal(0, api.code);
        Assert.Equal(100, Assert.Single(await DepositPayments(f, orderId)).amount);
        Assert.Equal(100, await Consumed(f, 50));
    }

    [Fact]
    public async Task WithAmount_EqualToTheWholeRent_BehavesLikeTheOldFullPayment()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 500, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 180));

        Assert.Equal(0, api.code);
        Assert.Equal(180, Assert.Single(await DepositPayments(f, orderId)).amount);
    }

    [Fact]
    public async Task WithAmount_MoreThanTheUsableBalance_IsRefused_AndNothingIsWritten()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 100, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 150));

        Assert.NotEqual(0, api.code);
        Assert.Contains("储值余额已变化", api.message);
        Assert.Empty(await DepositPayments(f, orderId));
        Assert.Equal(0, await Consumed(f, 50));
        Assert.Empty(await f.NewContext().depositBalance.AsNoTracking().Where(b => b.payment_id != null).ToListAsync());
    }

    [Fact]
    public async Task WithAmount_MoreThanTheRent_IsRefused()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 500, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 200));

        Assert.NotEqual(0, api.code);
        Assert.Contains("超过租金", api.message);
        Assert.Empty(await DepositPayments(f, orderId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.005)]
    [InlineData(double.NaN)]
    public async Task WithAmount_NotAPositiveMoneyValue_IsRefused(double amount)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 500, false));

        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: amount));

        Assert.NotEqual(0, api.code);
        Assert.Empty(await DepositPayments(f, orderId));
        Assert.Equal(0, await Consumed(f, 50));
    }

    [Fact]
    public async Task WithAmount_CalledAgainAfterPaying_DoesNotDeductTwice_AndDoesNotFail()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int orderId = await Seed(f, 180, (50, 100, false));
        await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 100);

        // 第二次：余额已经只剩 0，但订单已有储值支付，直接返回订单，不再扣也不报错
        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 100));

        Assert.Equal(0, api.code);
        Assert.Equal(100, Assert.Single(await DepositPayments(f, orderId)).amount);
        Assert.Equal(100, await Consumed(f, 50));
    }

    [Fact]
    public async Task WithAmount_UsableBalanceIgnoresExpiredAccounts_LikeTheActualConsumption()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        // 账户 50 还剩 50；账户 51 已过期、账面剩 3000，页面的「可用储值」会算上它，但 ConsumeDeposit 不会扣它
        int orderId = await Seed(f, 180, (50, 50, false), (51, 3000, true));

        var tooMuch = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 100));
        Assert.NotEqual(0, tooMuch.code);
        Assert.Contains("50.00", tooMuch.message);
        Assert.Empty(await DepositPayments(f, orderId));

        var ok = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(orderId, "session-7", amount: 50));
        Assert.Equal(0, ok.code);
        Assert.Equal(50, Assert.Single(await DepositPayments(f, orderId)).amount);
        Assert.Equal(50, await Consumed(f, 50));
        Assert.Equal(0, await Consumed(f, 51));
    }

    [Fact]
    public async Task WithAmount_OnANonRentalOrder_IsIgnored_AndThePayableAmountIsStillWhatGetsDeducted()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        f.Db.depositAccount.Add(new DepositAccount { id = 50, member_id = CoachFixture.StudentA, type = "服务储值", sub_type = "",
            deposit_no = "mixed-50", valid = 1, income_amount = 500, consume_amount = 0, create_date = DateTime.Now });
        f.Db.depositBalance.Add(new DepositBalance { deposit_id = 50, member_id = CoachFixture.StudentA, amount = 500, valid = 1, create_date = DateTime.Now });
        var care = new Order { type = "养护", shop = "万龙服务中心", code = "WF_YH_261219_00001", valid = 1, recepting = 0, dealed = 0,
            member_id = CoachFixture.StudentA, total_amount = 120, paying_amount = 120, wechat_unverified = true, pay_with_deposit = true,
            cares = new List<Care> { new() { equipment = "双板", need_edge = 1, need_wax = 1 } } };
        f.Db.order.Add(care);
        await f.Db.SaveChangesAsync();

        // 养护订单没有「混合」：带不带 amount 都按订单应付整笔扣（养护的储值意向走另一套流程）
        var api = Api(await new OrderController(f.NewContext(), f.Config, Http()).PayWithDeposit(care.id, "session-7", amount: 30));

        Assert.Equal(0, api.code);
        Assert.Equal(120, Assert.Single(await DepositPayments(f, care.id)).amount);
        Assert.Equal(120, await Consumed(f, 50));
    }

    // ───────────── 纯规则 ─────────────

    [Theory]
    [InlineData(100, 180, 100)]    // 恰好等于余额
    [InlineData(180, 180, 500)]    // 恰好等于租金
    [InlineData(0.01, 180, 500)]   // 最小单位
    [InlineData(99.99, 180.5, 99.99)]
    public void Rules_AcceptsAValidAmount(double amount, double rent, double usable) =>
        Assert.Null(RentDepositPayRules.Validate(amount, rent, usable));

    [Theory]
    [InlineData(0, 180, 500, "无效")]
    [InlineData(-1, 180, 500, "无效")]
    [InlineData(double.NaN, 180, 500, "无效")]
    [InlineData(double.PositiveInfinity, 180, 500, "无效")]
    [InlineData(1.234, 180, 500, "无效")]
    [InlineData(181, 180, 500, "超过租金")]
    [InlineData(150, 180, 100, "储值余额已变化")]
    public void Rules_RejectsTheRest(double amount, double rent, double usable, string reason) =>
        Assert.Contains(reason, RentDepositPayRules.Validate(amount, rent, usable));

    [Fact]
    public void Rules_TheBalanceMessageTellsTheClerkTheRealUsableAmount() =>
        Assert.Contains("100.00", RentDepositPayRules.Validate(150, 180, 100));
}
