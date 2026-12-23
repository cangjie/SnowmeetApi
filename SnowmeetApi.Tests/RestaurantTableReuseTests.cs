using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
namespace SnowmeetApi.Tests;

// 用户 2026-12-23：厅5 先出过码没人扫，店员再选这桌手动填金额又出码，同一笔账建了两张单。同桌有未付款的原单时要沿用
public class RestaurantTableReuseTests
{
    static RestaurantSelfPayController C(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    static async Task<JsonElement> Issue(CoachFixture f, decimal bill, string? mtNo = null, string table = "厅5", params SelfPayDiscountItem[] discounts)
    {
        var r = R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = bill, meituanOrderNo = mtNo,
            discounts = discounts.ToList(), tables = new() { new() { tableNo = table } } }, "session-1"));
        Assert.True(r.code == 0, r.message);
        return JsonSerializer.SerializeToElement(r.data);
    }
    // 第一次出码：匹配上美团单并建好小程序订单
    static async Task<(string mtNo, int orderId)> First(CoachFixture f, decimal receivable = 100m, params SelfPayDiscountItem[] discounts)
    {
        var no = "REUSE" + Guid.NewGuid().ToString("N");
        MeituanUnpaidSnapshotCache.PutRange(new[] { new MeituanOrderSyncService.SyncOrderItem { order_no = no, meituan_order_id = no, kind = "店内", status = 200,
            business_date = DateTime.Today.ToString("yyyy-MM-dd"), status_name = "待结账", raw_table_name = "【厅5】", amount = receivable, receivable = receivable, content_hash = "h" } });
        await Issue(f, receivable - discounts.Sum(d => d.Amount), no, "厅5", discounts);
        var link = await f.NewContext().meituanOrderLink.SingleAsync(l => l.meituan_order_no == no && l.active);
        return (no, link.order_id);
    }
    static Task<int> Orders(CoachFixture f) => f.NewContext().order.CountAsync(o => o.type == "餐饮");
    static async Task<string> Scan(CoachFixture f)
    {
        var s = await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3")).code);
        return s.code;
    }

    [Theory]
    [InlineData(100)]
    [InlineData(90)]
    public async Task TypingTheAmountAgainReusesTheUnpaidOrderOfTheTable(int bill)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        var view = await Issue(f, bill);
        Assert.Equal(orderId, view.GetProperty("orderId").GetInt32());
        Assert.Equal(1, await Orders(f));
        var code = await Scan(f);
        var paid = R(await C(f).Submit(new() { code = code, totalAmount = bill }, "session-3"));
        Assert.True(paid.code == 0, paid.message);
        Assert.Equal(orderId, (await f.NewContext().orderPayment.SingleAsync()).order_id);
        Assert.Equal(1, await Orders(f));
        var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == orderId);
        Assert.Equal(bill, Math.Round((decimal)o.totalCharge, 2));
        Assert.Contains(no, (await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).tables_json);
    }

    [Fact]
    public async Task ReusingWithTheSameDueKeepsTheDiscountsAlreadyOnTheOrder()
    {
        await using var f = await CoachFixture.Create();
        var (_, orderId) = await First(f, 100m, new SelfPayDiscountItem("餐饮减免", 20m, "上菜慢"));
        await Issue(f, 80m);
        var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == orderId);
        Assert.Equal(100, o.total_amount);
        Assert.Equal(80, Math.Round((decimal)o.totalCharge, 2));
        Assert.Equal("上菜慢", Assert.Single(o.discounts!, d => d.valid == 1).memo);
        Assert.Equal(1, await Orders(f));
    }

    [Fact]
    public async Task AnAbandonedPendingPaymentDoesNotBlockTheNextCustomer()
    {
        await using var f = await CoachFixture.Create();
        var (_, orderId) = await First(f);
        var old = await Scan(f);
        Assert.Equal(0, R(await C(f).Submit(new() { code = old, totalAmount = 100m }, "session-3")).code);
        await Issue(f, 100m);
        var code = await Scan(f);
        Assert.NotEqual(old, code);
        var r = R(await C(f).Submit(new() { code = code, totalAmount = 100m }, "session-3"));
        Assert.True(r.code == 0, r.message);
        Assert.Equal(orderId, (await f.NewContext().orderPayment.SingleAsync(p => p.valid == 1)).order_id);
    }

    [Theory]
    [InlineData("otherTable")]
    [InlineData("meituanSettled")]
    [InlineData("closed")]
    [InlineData("onAccount")]
    [InlineData("paid")]
    [InlineData("oldOrder")]
    [InlineData("unlinked")]
    public async Task OtherSituationsStillGetTheirOwnOrder(string situation)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        var db = f.NewContext();
        var o = await db.order.AsTracking().SingleAsync(x => x.id == orderId);
        if (situation == "meituanSettled") (await db.meituanOrder.AsTracking().SingleAsync(m => m.order_no == no)).status = 300;
        if (situation == "closed") o.closed = 1;
        if (situation == "onAccount") o.pay_option = "挂账";
        if (situation == "oldOrder") o.create_date = DateTime.Now.AddDays(-2);
        if (situation == "unlinked") (await db.meituanOrderLink.AsTracking().SingleAsync()).active = false;
        if (situation == "paid") db.orderPayment.Add(new OrderPayment { order_id = orderId, amount = 100, pay_method = "微信支付", status = "支付成功", valid = 1, create_date = DateTime.Now });
        await db.SaveChangesAsync();
        await Issue(f, 100m, null, situation == "otherTable" ? "厅6" : "厅5");
        Assert.Null((await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).order_id);
    }

    [Fact]
    public async Task ANewMeituanBillOnTheSameTableGetsItsOwnOrderAndTwoOpenOnesAreNotGuessed()
    {
        await using var f = await CoachFixture.Create();
        var a = await First(f);
        var b = await First(f, 60m);
        Assert.NotEqual(a.orderId, b.orderId);
        await Issue(f, 60m);
        Assert.Null((await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).order_id);
    }
}
