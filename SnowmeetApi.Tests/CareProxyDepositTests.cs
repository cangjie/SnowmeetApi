using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using View = SnowmeetApi.Controllers.CareProxyDepositController.CardView;

namespace SnowmeetApi.Tests;

/// <summary>养护单「他人储值支付」：先开工、付清才能取板、没动工才能取消、差额送板顾客付、餐券付清后发。</summary>
public class CareProxyDepositTests
{
    private const string Clerk = "session-7", Owner = "session-3", Payer = "session-4", Other = "session-5";
    private const int AccountId = 40;

    private static ApiResult<T> Read<T>(ActionResult<ApiResult<T>> response) =>
        (ApiResult<T>)((OkObjectResult)response.Result!).Value!;
    private static HttpContextAccessor Http => new() { HttpContext = new DefaultHttpContext() };
    private static CareProxyDepositController Proxy(ApplicationDBContext db, CoachFixture f) => new(db, f.Config, Http);
    private static OrderController Orders(ApplicationDBContext db, CoachFixture f) => new(db, f.Config, Http);
    private static CareController Cares(ApplicationDBContext db, CoachFixture f) => new(db, f.Config, Http);

    // 送板顾客 StudentA 的未付款养护单；StudentB 有储值 balance
    private static async Task<Order> Seed(CoachFixture f, double balance, double total = 230, int careCount = 1)
    {
        f.Db.depositAccount.Add(new DepositAccount { id = AccountId, member_id = CoachFixture.StudentB, type = "服务储值", sub_type = "",
            deposit_no = "p-1", valid = 1, income_amount = balance, consume_amount = 0, create_date = DateTime.Now });
        f.Db.depositBalance.Add(new DepositBalance { deposit_id = AccountId, member_id = CoachFixture.StudentB, amount = balance, valid = 1, create_date = DateTime.Now });
        var order = new Order { type = "养护", shop = "万龙服务中心", code = "WF_YH_261226_00001", valid = 1, recepting = 0, dealed = 0,
            member_id = CoachFixture.StudentA, total_amount = total, paying_amount = total,
            cares = Enumerable.Range(0, careCount).Select(_ => new Care { equipment = "双板", valid = 1, need_edge = 1, need_wax = 1 }).ToList() };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        return order;
    }

    private static async Task<string> Start(CoachFixture f, int orderId)
    {
        await using var db = f.NewContext();
        var result = Read(await Proxy(db, f).Start(orderId, Clerk));
        Assert.True(result.code == 0, result.message);
        return result.data!.careProxyDeposit!.token;
    }
    private static async Task<ApiResult<View?>> Pay(CoachFixture f, string token, double amount, string session = Payer)
    {
        await using var db = f.NewContext();
        return Read(await Proxy(db, f).Pay(new() { token = token, amount = amount }, session));
    }
    private static async Task<View> Card(CoachFixture f, string token, string session)
    {
        await using var db = f.NewContext();
        return Read(await Proxy(db, f).GetCard(token, session)).data!;
    }
    private static async Task<ApiResult<Care?>> SetTask(CoachFixture f, int orderId, string name, string status, bool cancel = false, string? deal = null)
    {
        await using var db = f.NewContext();
        var id = await db.careTask.Where(t => t.task_name == name && db.care.Any(c => c.id == t.care_id && c.order_id == orderId))
            .OrderBy(t => t.id).Select(t => t.id).FirstAsync();
        return Read(await Cares(db, f).SetTaskStatus(id, status, "测试", Clerk, dealMethod: deal, isCancel: cancel, cancelReason: cancel ? "不做了" : null));
    }
    private static async Task<Order> Load(CoachFixture f, int id)
    {
        await using var db = f.NewContext();
        return await Orders(db, f).GetOrder(id);
    }
    private static async Task<int> VoucherEvents(CoachFixture f, int id)
    {
        await using var db = f.NewContext();
        return await db.coreDataModLog.CountAsync(l => l.table_name == "food_voucher_care_payment" && l.key_value == id);
    }
    private static async Task<double> Balance(CoachFixture f)
    {
        await using var db = f.NewContext();
        return Math.Round((await db.depositAccount.SingleAsync(a => a.id == AccountId)).avaliableAmount, 2);
    }

    [Fact]
    public async Task StartLetsWorkBeginButOrderStaysUnpaid()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        string token = await Start(f, order.id);
        Assert.Equal(token, await Start(f, order.id));                 // 重复点不会换卡片
        var saved = await Load(f, order.id);
        Assert.Equal((0, 230.0), (saved.dealed, saved.paying_amount!.Value));
        Assert.All(saved.cares, c => Assert.NotNull(c.task_flow_code));
        Assert.Equal(CareProxyDepositService.PendingStatus, saved.orderStatus);
        Assert.True(SnowmeetApi.Helpers.CareAmountRules.ShouldSkipOrderAmounts(saved));   // 没收到钱，不进应收汇总
        Assert.Equal(0, await VoucherEvents(f, order.id));             // 没付清不发餐券
        Assert.Equal(0, (await SetTask(f, order.id, "修刃", "已开始")).code);
        Assert.Equal(CareProxyDepositService.UnpaidPickMessage, (await SetTask(f, order.id, "发板", "已完成")).message);
        Assert.NotEqual(0, (await SetTask(f, order.id, "发板", "强行中止")).code);
    }

    [Fact]
    public async Task FullDepositSettlesOrderAndAllowsPickup()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        string token = await Start(f, order.id);
        var card = await Card(f, token, Payer);
        Assert.Equal((500.0, 230.0, false), (card.depositBalance, card.depositToPay, card.isOrderMember));
        var paid = await Pay(f, token, 230);
        Assert.True(paid.code == 0, paid.message);
        Assert.True(paid.data!.settled);
        var saved = await Load(f, order.id);
        Assert.Equal((1, CoachFixture.StudentA), (saved.dealed, saved.member_id!.Value));   // 订单仍归送板顾客
        var payment = Assert.Single(saved.payments!);
        Assert.Equal(("储值支付", CoachFixture.StudentB, true, 230.0), (payment.pay_method, payment.member_id!.Value, payment.is_proxy_pay, payment.amount));
        Assert.Equal(270, await Balance(f));
        Assert.Equal(1, await VoucherEvents(f, order.id));
        Assert.Equal(4, saved.cares.Single().tasks.Count);             // 没有重复建任务
        Assert.Equal(0, (await SetTask(f, order.id, "发板", "已完成")).code);
        Assert.NotEqual(0, (await Pay(f, token, 230)).code);           // 不会再扣一次
        Assert.Equal(270, await Balance(f));
    }

    [Fact]
    public async Task ShortDepositLeavesRemainderForOrderMemberOnly()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 100);
        string token = await Start(f, order.id);
        var paid = await Pay(f, token, 100);
        Assert.True(paid.code == 0, paid.message);
        Assert.Equal((false, 130.0, 100.0), (paid.data!.settled, paid.data.remaining, paid.data.depositPaid));
        Assert.Equal(0, await Balance(f));
        Assert.NotEqual(0, (await SetTask(f, order.id, "发板", "已完成")).code);
        Assert.NotEqual(0, (await Pay(f, token, 130, Other)).code);    // 没有储值的人付不了
        await using (var db = f.NewContext())
            Assert.NotEqual(0, Read(await Proxy(db, f).PayRemainder(new() { token = token }, Payer)).code);
        int paymentId;
        await using (var db = f.NewContext())
        {
            var result = Read(await Proxy(db, f).PayRemainder(new() { token = token }, Owner));
            Assert.True(result.code == 0, result.message);
            paymentId = result.data!.Value;
        }
        await using (var db = f.NewContext())
        {
            var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == paymentId);
            Assert.Equal(("微信支付", 130.0, "待支付"), (payment.pay_method, payment.amount, payment.status));
            payment.status = "支付成功"; payment.member_id = CoachFixture.StudentA; payment.paid_date = DateTime.Now;
            await db.SaveChangesAsync();
        }
        await using (var db = f.NewContext()) await Orders(db, f).DealSuccessPaidOrder(order.id, paymentId);
        Assert.Equal(1, (await Load(f, order.id)).dealed);
        Assert.Equal(1, await VoucherEvents(f, order.id));
        Assert.Equal(0, (await SetTask(f, order.id, "发板", "已完成")).code);
    }

    // 第一个人不够，别人接着用储值付（2026-12-27 用户定）；退款各退各的
    [Fact]
    public async Task SeveralPeopleCanPayInTurnAndRefundsGoBackToEach()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 100);
        f.Db.depositAccount.Add(new DepositAccount { id = 41, member_id = 5, type = "服务储值", sub_type = "", deposit_no = "p-2", valid = 1,
            income_amount = 500, consume_amount = 0, create_date = DateTime.Now });
        f.Db.depositBalance.Add(new DepositBalance { deposit_id = 41, member_id = 5, amount = 500, valid = 1, create_date = DateTime.Now });
        await f.Db.SaveChangesAsync();
        string token = await Start(f, order.id);
        Assert.Equal(0, (await Pay(f, token, 100)).code);
        Assert.Equal(0, (await Card(f, token, Payer)).depositToPay);   // 第一个人已经扣光
        Assert.Equal(130, (await Card(f, token, Other)).depositToPay);
        var second = await Pay(f, token, 130, Other);
        Assert.True(second.code == 0, second.message);
        Assert.True(second.data!.settled);
        Assert.Equal(new[] { (100.0, false), (130.0, true) }, second.data.payers.Select(p => (p.amount, p.isMe)));
        Assert.Equal(230, second.data.depositPaid);
        Assert.Equal(1, (await Load(f, order.id)).dealed);
        Assert.Equal(1, await VoucherEvents(f, order.id));
        Assert.Equal(0, (await SetTask(f, order.id, "发板", "已完成")).code);

        await using var db = f.NewContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            foreach (var p in await db.orderPayment.Where(p => p.order_id == order.id).ToListAsync())
            {
                var refund = new OrderPaymentRefund { order_id = order.id, payment_id = p.id, amount = p.amount, state = 1, refund_id = "r" + p.id, reason = "", create_date = DateTime.Now };
                db.orderPaymentRefund.Add(refund);
                await db.SaveChangesAsync();
                Assert.True(await CareDepositPartService.CreditBackRefundAsync(db, refund, null));
            }
            await tx.CommitAsync();
        }
        await using var check = f.NewContext();
        Assert.Equal(new[] { 100.0, 500.0 }, (await check.depositAccount.Where(a => a.id == AccountId || a.id == 41).OrderBy(a => a.id).ToListAsync()).Select(a => Math.Round(a.avaliableAmount, 2)));
    }

    [Fact]
    public async Task StaffCanCollectRemainderInCashButNotOnAccount()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 100);
        string token = await Start(f, order.id);
        Assert.Equal(0, (await Pay(f, token, 100)).code);
        await using (var db = f.NewContext())
            Assert.NotEqual(0, ((dynamic)((OkObjectResult)(await Orders(db, f).EffectUnpaidOrder(order.id, null, true, Clerk)).Result!).Value!).code);
        await using (var db = f.NewContext())
            Assert.Equal(0, ((dynamic)((OkObjectResult)(await Orders(db, f).EffectUnpaidOrder(order.id, "现金", false, Clerk)).Result!).Value!).code);
        var saved = await Load(f, order.id);
        Assert.Equal((1, 230.0), (saved.dealed, saved.paidAmount));
    }

    [Fact]
    public async Task StaleAmountOwnCardAndEmptyDepositAreRejectedWithoutDeduction()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        string token = await Start(f, order.id);
        Assert.NotEqual(0, (await Pay(f, token, 200)).code);
        Assert.NotEqual(0, (await Pay(f, token, 230, Owner)).code);
        Assert.NotEqual(0, (await Pay(f, token, 230, Other)).code);
        Assert.NotEqual(0, (await Pay(f, "nope", 230)).code);
        Assert.Equal(500, await Balance(f));
        Assert.Empty((await Load(f, order.id)).payments!);
    }

    [Fact]
    public async Task CancelIsAllowedOnlyBeforeWorkStartsThenOrderCanClose()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        string token = await Start(f, order.id);
        async Task<int> Close() { await using var db = f.NewContext(); return Read(await Orders(db, f).CloseUnpaidCareOrder(order.id, Clerk)).code; }
        Assert.NotEqual(0, await Close());                             // 装备还没取消不能关
        Assert.Equal(0, (await SetTask(f, order.id, "安全检查", "已完成")).code);
        Assert.Equal(0, (await SetTask(f, order.id, "发板", "已完成", cancel: true)).code);
        Assert.Equal(0, await Close());
        Assert.NotEqual(0, (await Pay(f, token, 230)).code);
        Assert.True((await Card(f, token, Payer)).closed);
        Assert.Equal(500, await Balance(f));
    }

    [Fact]
    public async Task CancelIsBlockedAfterWorkStarts()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        await Start(f, order.id);
        Assert.Equal(0, (await SetTask(f, order.id, "修刃", "已开始")).code);
        Assert.NotEqual(0, (await SetTask(f, order.id, "发板", "已完成", cancel: true)).code);
        Assert.False((await Load(f, order.id)).cares.Single().is_cancel);
    }

    [Fact]
    public async Task ExpressIsBlockedUntilPaidButStorageIsNot()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        await Start(f, order.id);
        f.Db.careTask.Add(new CareTask { care_id = order.cares[0].id, task_name = "寄存或快递", status = "已开始", valid = 1, sort = 50, create_date = DateTime.Now });
        await f.Db.SaveChangesAsync();
        Assert.NotEqual(0, (await SetTask(f, order.id, "寄存或快递", "已完成", deal: "快递")).code);
        Assert.Equal(0, (await SetTask(f, order.id, "寄存或快递", "已完成", deal: "寄存")).code);
    }

    [Fact]
    public async Task StartRejectsWrongOrders()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        async Task<int> Try(string session = Clerk) { await using var db = f.NewContext(); return Read(await Proxy(db, f).Start(order.id, session)).code; }
        Assert.NotEqual(0, await Try(Payer));                          // 顾客不能选
        order.cares[0].ticket_code = "T1"; await f.Db.SaveChangesAsync();
        Assert.NotEqual(0, await Try());                               // 用了券、没核验本人
        order.cares[0].ticket_code = null; order.member_id = null; await f.Db.SaveChangesAsync();
        Assert.NotEqual(0, await Try());
        order.member_id = CoachFixture.StudentA; order.paying_amount = 0; await f.Db.SaveChangesAsync();
        Assert.NotEqual(0, await Try());
        Assert.Empty(await f.NewContext().careProxyDeposit.ToListAsync());
    }

    [Fact]
    public async Task RefundGoesBackToThePayersDeposit()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        string token = await Start(f, order.id);
        Assert.Equal(0, (await Pay(f, token, 230)).code);
        await using var db = f.NewContext();
        var payment = await db.orderPayment.SingleAsync(p => p.order_id == order.id);
        var refund = new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 230, state = 1, refund_id = "r1", reason = "", create_date = DateTime.Now };
        db.orderPaymentRefund.Add(refund);
        await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await CareDepositPartService.CreditBackRefundAsync(db, refund, null));
            await tx.CommitAsync();
        }
        Assert.Equal(500, await Balance(f));
    }

    [Fact]
    public async Task NormalOrdersAreUnaffected()
    {
        await using var f = await CoachFixture.Create();
        var order = await Seed(f, 500);
        await using (var db = f.NewContext())
            Assert.Equal(0, ((dynamic)((OkObjectResult)(await Orders(db, f).EffectUnpaidOrder(order.id, "现金", false, Clerk)).Result!).Value!).code);
        Assert.Equal(1, await VoucherEvents(f, order.id));
        Assert.Null((await Load(f, order.id)).careProxyDeposit);
        Assert.Equal(0, (await SetTask(f, order.id, "发板", "已完成")).code);
    }
}
