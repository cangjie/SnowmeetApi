using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
namespace SnowmeetApi.Tests;

// 2027-01-02：餐饮除了出码，店员还能当场收 京东收银、现金，自己代付，或者挂账；自助收款页（给收款码）和订单收款页（给订单）都能用
public class RestaurantCounterCollectTests
{
    private static RestaurantSelfPayController C(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    private static OrderController Orders(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    private static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    private static JsonElement View(ApiResult<object?> r) { Assert.True(r.code == 0, r.message); return JsonSerializer.SerializeToElement(r.data); }

    // code：自助收款页手填金额出的码（还没建订单）；meituan：匹配了美团单（出码就建单）；order：订单收款页
    private static async Task<RestaurantSelfPayController.CollectBody> Target(CoachFixture f, string way, decimal due = 100m)
    {
        if (way == "order")
            return new() { due = due, orderId = (await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = due }, 9)).id };
        var v = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = due, tables = new() { new() { tableNo = "厅1" } },
            meituanOrderNo = way == "meituan" ? "COUNTER1" : null, meituanReceivable = way == "meituan" ? due : null }, "session-1")));
        return new() { due = due, id = v.GetProperty("id").GetInt32() };
    }

    [Theory]
    [InlineData("code", "现金", 100, 0)]
    [InlineData("code", "京东收银", 60, 40)]
    [InlineData("meituan", "京东收银", 100, 0)]
    [InlineData("meituan", "现金", 60, 40)]
    [InlineData("order", "现金", 130, 0)]
    [InlineData("order", "京东收银", 60, 40)]
    public async Task StaffConfirmsTheAmountAndItCountsAsReceived(string way, string method, int amount, int remaining)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, way);
        body.payMethod = method; body.amount = amount;
        Assert.Equal("没有权限", R(await C(f).Collect(body, "session-3")).message);
        var done = View(R(await C(f).Collect(body, "session-1")));
        var orderId = done.GetProperty("orderId").GetInt32();
        Assert.Equal(remaining, done.GetProperty("remaining").GetDecimal());

        var order = await Orders(f).GetOrder(orderId);
        Assert.Equal(100, order.totalCharge, 2);
        Assert.Equal(remaining, order.paying_amount ?? 0, 2);
        Assert.Equal(remaining > 0 ? 0 : 1, order.dealed);
        Assert.Null(order.member_id);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == orderId);
        Assert.Equal((method, (double)amount, "支付成功", (int?)9), (payment.pay_method, payment.amount, payment.status, payment.staff_id));
        Assert.Equal("厅1", (await f.NewContext().restaurantOrder.SingleAsync(x => x.order_id == orderId)).table_no);
        Assert.False(await f.NewContext().restaurantSelfPaySession.AnyAsync(s => s.order_id == orderId && !s.stopped));

        // 网络不好又点了一次：不能再记一笔
        Assert.Equal(1, R(await C(f).Collect(body, "session-1")).code);
        Assert.Equal(1, await f.NewContext().orderPayment.CountAsync(p => p.order_id == orderId));
        if (remaining == 0) return;
        // 剩下的换一种方式收
        Assert.Equal(0m, View(R(await C(f).Collect(new() { orderId = orderId, payMethod = "现金", amount = remaining, due = remaining }, "session-1"))).GetProperty("remaining").GetDecimal());
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).dealed);
    }

    [Theory]
    [InlineData("现金", 0, "请填写正确的金额")]
    [InlineData("现金", -5, "请填写正确的金额")]
    [InlineData("现金", 10.123, "请填写正确的金额")]
    [InlineData("微信支付", 10, "支付方式无效")]
    [InlineData("随便写", 10, "支付方式无效")]
    public async Task WrongInputRecordsNothing(string method, double amount, string message)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, "code");
        body.payMethod = method; body.amount = (decimal)amount;
        Assert.Equal(message, R(await C(f).Collect(body, "session-1")).message);
        body.payMethod = "现金"; body.amount = 90m; body.due = 90m;
        Assert.Contains("应付金额有变化", R(await C(f).Collect(body, "session-1")).message);
        Assert.Equal(0, await f.NewContext().order.CountAsync());
        Assert.Equal(0, await f.NewContext().orderPayment.CountAsync());
    }

    [Fact]
    public async Task DiscountsChosenOnThePageAreKept()
    {
        await using var f = await CoachFixture.Create();
        var v = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 80m, tables = new() { new() { tableNo = "厅1" } },
            discounts = new() { new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 20m, "8折") } }, "session-1")));
        var done = View(R(await C(f).Collect(new() { id = v.GetProperty("id").GetInt32(), due = 80m, amount = 80m, payMethod = "现金" }, "session-1")));
        var order = await Orders(f).GetOrder(done.GetProperty("orderId").GetInt32());
        Assert.Equal((100d, 80d, 1), (order.total_amount, order.totalCharge, order.dealed));
    }

    [Theory]
    [InlineData("code", null)]
    [InlineData("meituan", "13712340001")]
    [InlineData("order", null)]
    [InlineData("order", "13712340001")]
    public async Task StaffPaysOnTheirOwnPhoneAndTheOrderIsNeverTheirs(string way, string? phone)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, way);
        body.amount = 60m; body.phone = phone;
        Assert.Equal("没有权限", R(await C(f).StaffPay(body, "session-3")).message);
        // 第一次拉起后取消，再付一次
        var first = View(R(await C(f).StaffPay(body, "session-1")));
        var again = View(R(await C(f).StaffPay(body, "session-1")));
        int orderId = again.GetProperty("orderId").GetInt32(), paymentId = again.GetProperty("paymentId").GetInt32();
        Assert.Equal(first.GetProperty("orderId").GetInt32(), orderId);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == orderId && p.valid == 1);
        Assert.Equal((paymentId, 60d, "微信支付", "待支付"), (payment.id, payment.amount, payment.pay_method, payment.status));
        Assert.True(payment.is_proxy_pay);
        Assert.Equal(1, payment.is_staff_paid);
        Assert.True((await RestaurantSelfPayAccess.Check(f.NewContext(), paymentId, "session-1")).allowed);

        var db = f.NewContext();
        await db.orderPayment.Where(p => p.id == paymentId).ExecuteUpdateAsync(s => s.SetProperty(p => p.status, "支付成功").SetProperty(p => p.paid_date, DateTime.Now));
        await Orders(f).DealSuccessPaidOrder(orderId, paymentId);
        var status = View(R(await C(f).StaffStatus(again.GetProperty("sessionId").GetInt32(), "session-1")));
        Assert.True(status.GetProperty("paymentSucceeded").GetBoolean());
        Assert.True(status.GetProperty("orderReady").GetBoolean());
        var order = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        Assert.Equal(40, order.paying_amount ?? 0, 2);
        if (phone == null) Assert.Null(order.member_id);
        else Assert.Equal((await f.NewContext().memberSocialAccount.SingleAsync(m => m.num == phone)).member_id, order.member_id);
    }

    [Fact]
    public async Task ACodeIssuedAfterStaffCancelledStillGivesTheOrderToTheCustomer()
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, "order");
        body.amount = 100m;
        View(R(await C(f).StaffPay(body, "session-1")));
        var code = View(R(await C(f).CreateForOrder(new() { orderId = body.orderId }, "session-1"))).GetProperty("code").GetString()!;
        View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3")));
        View(R(await C(f).Submit(new() { code = code, totalAmount = 100m }, "session-3")));
        var byCustomer = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == body.orderId && p.valid == 1);
        Assert.Equal((false, (int?)null), (byCustomer.is_proxy_pay, byCustomer.is_staff_paid));
        // 顾客还没付成，店员改收现金：微信那笔作废，只记现金
        body.payMethod = "现金";
        View(R(await C(f).Collect(body, "session-1")));
        Assert.Equal("现金", (await f.NewContext().orderPayment.SingleAsync(p => p.order_id == body.orderId && p.valid == 1)).pay_method);
    }

    // 2027-01-02：店员代付付成了，微信通知没到，再点就报「原收款未能取消」。改成先问微信，付成的补记上，不再收一次
    [Theory]
    [InlineData("staff", 100, 0)]
    [InlineData("staff", 60, 40)]
    [InlineData("cash", 100, 0)]
    [InlineData("code", 100, 0)]
    [InlineData("account", 100, 0)]
    public async Task APaidWepayWhoseNoticeNeverArrivedIsRecordedInsteadOfCollectedAgain(string next, int amount, int remaining)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, "order");
        body.amount = amount;
        var paymentId = View(R(await C(f).StaffPay(body, "session-1"))).GetProperty("paymentId").GetInt32();
        await f.NewContext().orderPayment.Where(p => p.id == paymentId).ExecuteUpdateAsync(s => s.SetProperty(p => p.prepay_id, "wx1").SetProperty(p => p.out_trade_no, "T_ZF_01"));
        int asked = 0;
        var c = C(f);
        c.WepayPaidQuery = p => { asked++; Assert.Equal(paymentId, p.id); return Task.FromResult<string?>("4200"); };
        body.payMethod = "现金"; body.amount = 100m;
        var result = next switch
        {
            "staff" => R(await c.StaffPay(body, "session-1")),
            "cash" => R(await c.Collect(body, "session-1")),
            "code" => R(await c.CreateForOrder(new() { orderId = body.orderId }, "session-1")),
            _ => R(await c.MarkOrderOnAccount(new() { orderId = body.orderId, onAccountName = "张三", phone = "13712340001" }, "session-1"))
        };
        if (next is "staff" or "cash")
            Assert.Equal((amount, remaining), (View(result).GetProperty("settled").GetInt32(), View(result).GetProperty("remaining").GetInt32()));
        else Assert.Equal(1, result.code);
        Assert.Equal(1, asked);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == body.orderId);
        Assert.Equal(("支付成功", "4200", 1), (payment.status, payment.wepay_trans_id, payment.valid));
        Assert.NotNull(payment.paid_date);
        var order = await f.NewContext().order.SingleAsync(o => o.id == body.orderId);
        Assert.Equal((remaining > 0 ? 0 : 1, (double)remaining), (order.dealed, order.paying_amount ?? 0));
        Assert.Null(order.member_id);
        Assert.NotEqual("挂账", order.pay_option);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenWepaySaysUnpaidOrCannotAnswerNothingIsRecorded(bool broken)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, "order");
        body.amount = 100m;
        var paymentId = View(R(await C(f).StaffPay(body, "session-1"))).GetProperty("paymentId").GetInt32();
        await f.NewContext().orderPayment.Where(p => p.id == paymentId).ExecuteUpdateAsync(s => s.SetProperty(p => p.prepay_id, "wx1").SetProperty(p => p.out_trade_no, "T_ZF_01"));
        var c = C(f);
        c.WepayPaidQuery = _ => broken ? throw new Exception("timeout") : Task.FromResult<string?>(null);
        // 测试环境没有商户密钥，关不了微信单：照旧报错，不会多收
        Assert.Equal(1, R(await c.StaffPay(body, "session-1")).code);
        Assert.Equal("待支付", (await f.NewContext().orderPayment.SingleAsync(p => p.order_id == body.orderId)).status);
        Assert.Equal(0, (await f.NewContext().order.SingleAsync(o => o.id == body.orderId)).dealed);
    }

    [Theory]
    [InlineData("localhost:5001", "mini.snowmeet.top")]
    [InlineData("127.0.0.1:5001", "mini.snowmeet.top")]
    [InlineData("mini.snowmeet.top", "mini.snowmeet.top")]
    public void LocalTestingSendsPaymentNoticesOnline(string host, string expected)
        => Assert.Equal(expected, SnowmeetApi.Helpers.PaymentNotifyRules.Host(new HostString(host)));

    [Theory]
    [InlineData("code")]
    [InlineData("meituan")]
    [InlineData("order")]
    public async Task OnAccountKeepsWhoClickedAndTheCustomerContact(string way)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, way);
        async Task<ApiResult<object?>> Mark(string? name, string? phone) => way == "order"
            ? R(await C(f).MarkOrderOnAccount(new() { orderId = body.orderId, onAccountName = name, phone = phone }, "session-1"))
            : R(await C(f).MarkOnAccount(new() { id = body.id, onAccountName = name, phone = phone }, "session-1"));
        Assert.Equal("请填写顾客姓名", (await Mark(" ", "13712340001")).message);
        Assert.Equal("请填写顾客手机号", (await Mark("张三", "")).message);
        Assert.Equal("请输入正确的手机号", (await Mark("张三", "123")).message);
        Assert.False(await f.NewContext().order.AnyAsync(o => o.pay_option == "挂账"));

        var orderId = View(await Mark(" 张三 ", "13712340001")).GetProperty("orderId").GetInt32();
        var order = (Order)((dynamic)((ObjectResult)(await Orders(f).GetOrderByStaff(orderId, "session-1")).Result!).Value!).data;
        Assert.Equal(("挂账", "张三", "13712340001"), (order.pay_option, order.contact_name, order.contact_num));
        Assert.Equal(100, order.paying_amount!.Value, 2);
        Assert.StartsWith((await f.NewContext().staff.SingleAsync(s => s.id == 9)).name.Trim() + " ", order.onAccountStaff);
        var owner = await f.NewContext().memberSocialAccount.SingleAsync(m => m.num == "13712340001");
        Assert.Equal(owner.member_id, order.member_id);
        Assert.Equal("张三", (await f.NewContext().member.SingleAsync(m => m.id == owner.member_id)).real_name);
        Assert.Equal("张三", (await f.NewContext().restaurantOrder.SingleAsync(x => x.order_id == orderId)).on_account_name);
        // 挂账以后用现金还一部分
        Assert.Equal(70m, View(R(await C(f).Collect(new() { orderId = orderId, payMethod = "现金", amount = 30m, due = 100m }, "session-1"))).GetProperty("remaining").GetDecimal());
    }

    // 「他人代付」只记在付款记录上：订单归谁和不勾时一样，可以中途勾选、取消，不换码
    [Theory]
    [InlineData("code", "wechat", true)]
    [InlineData("meituan", "wechat", true)]
    [InlineData("meituan", "wechat", false)]
    [InlineData("order", "wechat", true)]
    [InlineData("order", "wechat", false)]
    public async Task ProxyPayIsOnlyRecordedOnThePayment(string way, string channel, bool marked)
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, way);
        var issued = way == "order" ? View(R(await C(f).CreateForOrder(new() { orderId = body.orderId, payChannel = channel }, "session-1")))
            : View(R(await C(f).StaffStatus(body.id, "session-1")));
        Assert.False(issued.GetProperty("proxyPay").GetBoolean());
        int id = issued.GetProperty("id").GetInt32(); var code = issued.GetProperty("code").GetString()!;
        Assert.Equal("没有权限", R(await C(f).SetProxyPay(new() { id = id, proxyPay = true }, "session-3")).message);
        Assert.True(View(R(await C(f).SetProxyPay(new() { id = id, proxyPay = true }, "session-1"))).GetProperty("proxyPay").GetBoolean());
        View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3")));
        var v = View(R(await C(f).Submit(new() { code = code, totalAmount = 60m }, "session-3")));
        int orderId = v.GetProperty("orderId").GetInt32(), paymentId = v.GetProperty("paymentId").GetInt32();
        Assert.True((await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId)).is_proxy_pay);
        // 顾客已经提交、还没付，店员取消勾选也算数
        if (!marked) View(R(await C(f).SetProxyPay(new() { id = id, proxyPay = false }, "session-1")));

        await f.NewContext().orderPayment.Where(p => p.id == paymentId).ExecuteUpdateAsync(s => s.SetProperty(p => p.status, "支付成功").SetProperty(p => p.paid_date, DateTime.Now));
        await Orders(f).DealSuccessPaidOrder(orderId, paymentId);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId);
        Assert.Equal(marked, payment.is_proxy_pay);
        Assert.Equal(CoachFixture.StudentA, payment.member_id);
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).member_id);
        Assert.Equal("已经付款，不能再改", R(await C(f).SetProxyPay(new() { id = id, proxyPay = !marked }, "session-1")).message);
        if (way == "order")
            Assert.False(View(R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1"))).GetProperty("proxyPay").GetBoolean());
    }

    [Fact]
    public async Task ProxyPayDoesNotTakeAnOrderAwayFromItsMember()
    {
        await using var f = await CoachFixture.Create();
        var body = await Target(f, "order");
        await f.NewContext().order.Where(o => o.id == body.orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.member_id, CoachFixture.StudentB));
        var first = View(R(await C(f).CreateForOrder(new() { orderId = body.orderId }, "session-1")));
        View(R(await C(f).SetProxyPay(new() { id = first.GetProperty("id").GetInt32(), proxyPay = true }, "session-1")));
        // 换成支付宝码，勾选跟着走
        Assert.True(View(R(await C(f).CreateForOrder(new() { orderId = body.orderId, payChannel = "alipay" }, "session-1"))).GetProperty("proxyPay").GetBoolean());
        var code = first.GetProperty("code").GetString()!;
        View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3")));
        int paymentId = View(R(await C(f).Submit(new() { code = code, totalAmount = 100m }, "session-3"))).GetProperty("paymentId").GetInt32();
        await f.NewContext().orderPayment.Where(p => p.id == paymentId).ExecuteUpdateAsync(s => s.SetProperty(p => p.status, "支付成功").SetProperty(p => p.paid_date, DateTime.Now));
        await Orders(f).DealSuccessPaidOrder(body.orderId, paymentId);
        Assert.True((await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId)).is_proxy_pay);
        Assert.Equal(CoachFixture.StudentB, (await f.NewContext().order.SingleAsync(o => o.id == body.orderId)).member_id);
    }
}
