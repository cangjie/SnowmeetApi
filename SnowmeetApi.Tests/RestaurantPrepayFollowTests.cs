using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.Fnb;
namespace SnowmeetApi.Tests;

// 用户 2026-12-19：客人可能先预付，后续加菜从预付里扣，所以付没付过款的单都要跟着美团更新
public class RestaurantPrepayFollowTests
{
    sealed class Table(CoachFixture f)
    {
        public readonly string No = "FOLLOW" + Guid.NewGuid().ToString("N");
        public int OrderId, LineId, Version;
        RestaurantSelfPayController C() => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;

        public MeituanOrderSyncService.SyncOrderItem Item(int status, decimal discount, (string name, decimal price, string cate)[] dishes)
        {
            var amount = dishes.Sum(d => d.price);
            return new() { order_no = No, meituan_order_id = "1", business_date = DateTime.Today.ToString("yyyy-MM-dd"), kind = "店内", status = status,
                status_name = status == 200 ? "待结账" : "已结账", raw_table_name = "【厅1】", amount = amount, discount = discount, receivable = amount - discount,
                payed = status == 300 ? amount - discount : 0, pay_type_names = status == 300 ? "小程序" : "", version = ++Version, content_hash = "h" + Version,
                latest_json = JsonSerializer.Serialize(new { detail = new { itemList = dishes.Select(d => new { d.name, price = d.price * 100, actualPrice = d.price * 100,
                    totalPrice = d.price * 100, status = 2, count = 1, cateName = d.cate }) } }) };
        }
        public async Task Open(decimal bill, SelfPayDiscountItem[] discounts, params (string, decimal, string)[] dishes)
        {
            var item = Item(200, 0, dishes);
            MeituanUnpaidSnapshotCache.PutRange(new[] { item });
            Assert.Equal(0, R(await C().Create(new() { flowVersion = 2, allocationMode = "first", billAmount = bill, meituanOrderNo = No,
                meituanReceivable = item.receivable, discounts = discounts.ToList(), tables = new() { new() { tableNo = "厅1" } } }, "session-1")).code);
            var line = await f.NewContext().restaurantOrder.SingleAsync();
            (OrderId, LineId) = (line.order_id, line.id);
            Assert.Equal(1, await f.NewContext().meituanOrderLink.CountAsync());
        }
        public async Task Pay(decimal amount)
        {
            var s = await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync();
            Assert.Equal(0, R(await C().Scan(new() { code = s.code, flowVersion = 2 }, "session-3")).code);
            Assert.Equal(0, R(await C().Submit(new() { code = s.code, totalAmount = amount }, "session-3")).code);
            s = await f.NewContext().restaurantSelfPaySession.SingleAsync(x => x.id == s.id);
            var db = f.NewContext();
            var p = await db.orderPayment.AsTracking().SingleAsync(x => x.id == s.payment_id);
            Assert.Equal((double)amount, p.amount, 2);
            p.status = "支付成功"; p.paid_date = DateTime.Now; await db.SaveChangesAsync();
            await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).DealSuccessPaidOrder(OrderId, p.id);
            Assert.True(JsonSerializer.SerializeToElement(R(await C().StaffStatus(s.id, "session-1")).data).GetProperty("orderReady").GetBoolean());
        }
        public Task Meituan(params (string, decimal, string)[] dishes) => Sync(Item(200, 0, dishes));
        public async Task Sync(MeituanOrderSyncService.SyncOrderItem item)
        {
            var db = f.NewContext();
            await new MeituanOrderSyncService(db).MatchAndSyncAsync(new() { orders = new() { item } });
            Assert.DoesNotContain(db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged);
        }
        public async Task Expect(decimal due, decimal total, decimal remaining)
        {
            var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == OrderId);
            Assert.Equal(due, (await f.NewContext().restaurantOrder.SingleAsync(x => x.id == LineId)).amount);
            Assert.Equal(due, Math.Round((decimal)o.totalCharge, 2));
            Assert.Equal(total, Math.Round((decimal)o.total_amount, 2));
            Assert.Equal(remaining, Math.Round((decimal)(o.paying_amount ?? 0), 2));
            Assert.Equal(remaining > 0 ? 0 : 1, o.dealed);
        }
    }
    static readonly (string, decimal, string) A = ("豆腐牛腩", 100, "炒菜"), B = ("脆皮茄子", 100, "炒菜"), K = ("羊肉", 100, "炒菜"), Beer = ("朝日听", 20, "酒水");

    [Fact]
    public async Task PrepaidMoneyCoversLaterDishesThenTheRestIsDueAndRemovedDishesLeaveABalance()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(300, [], A, B, K);
        await t.Pay(500);
        await t.Expect(300, 300, 0);
        await t.Meituan(A, B, K, ("排骨", 120, "炒菜"));
        await t.Expect(420, 420, 0);
        await t.Meituan(A, B, K, ("排骨", 120, "炒菜"), ("鱼", 140, "炒菜"));
        await t.Expect(560, 560, 60);
        await t.Meituan(A, B);
        await t.Expect(200, 200, 0);
        await t.Sync(t.Item(300, 0, [A, B, K]));
        await t.Expect(300, 300, 0);
        // 美团结完账的旧单不再跟
        await t.Sync(t.Item(300, 0, [A]));
        await t.Expect(300, 300, 0);
        Assert.Equal(500, (await f.NewContext().orderPayment.SingleAsync()).amount, 2);
        var lines = await new RestaurantOrderAppendService(f.NewContext()).GetLinesAsync(t.OrderId);
        Assert.Equal("已支付", Assert.Single(lines).payment_state);
    }

    // 2027-01-02 厅1：美团的加菜还没同步过来，店员先手动追加并收了 28，同步后又加一次，收齐的单变成还差 28
    [Theory]
    [InlineData("厅1", true)]
    [InlineData("厅1", false)]
    [InlineData("厅2", true)] // 别的桌的明细和这张美团单没关系，照常加
    public async Task ADishTheStaffAlreadyAppendedByHandIsNotAddedAgain(string table, bool paid)
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        async Task Check(decimal line, decimal total, decimal remaining)
        {
            var o = await f.NewContext().order.SingleAsync(x => x.id == t.OrderId);
            Assert.Equal((line, total, remaining), ((await f.NewContext().restaurantOrder.SingleAsync(x => x.id == t.LineId)).amount!.Value,
                Math.Round((decimal)o.total_amount, 2), Math.Round((decimal)(o.paying_amount ?? 0), 2)));
        }
        await t.Open(200, [], A, B);
        decimal got = paid ? 220 : 0;
        if (paid) await t.Pay(220);
        await new RestaurantOrderAppendService(f.NewContext()).AppendAsync(t.OrderId,
            new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = table, amount = 20m, checkoutTime = "2027-01-02 19:22" }, 9);
        decimal Left(decimal total) => Math.Max(0, total - got);
        await Check(200, 220, Left(220));
        await t.Meituan(A, B, Beer);
        if (table == "厅2") { await Check(220, 240, Left(240)); return; }
        await Check(200, 220, Left(220));
        // 之后再加菜、退菜，照常跟
        await t.Meituan(A, B, Beer, K);
        await Check(300, 320, Left(320));
        await t.Meituan(A, B, Beer);
        await Check(200, 220, Left(220));
        // 加菜比手动追加的多，只加多出来的
        await new RestaurantOrderAppendService(f.NewContext()).AppendAsync(t.OrderId,
            new RestaurantAppendRequest { requestId = Guid.NewGuid().ToString(), tableNo = table, amount = 20m, checkoutTime = "2027-01-02 19:30" }, 9);
        await t.Meituan(A, B, Beer, Beer, K);
        await Check(300, 340, Left(340));
    }

    [Fact]
    public async Task UnpaidOrderFollowsAndPartialPaymentKeepsTheRestDue()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(200, [], A, B);
        await t.Meituan(A, B, K);
        await t.Expect(300, 300, 300);
        Assert.True((await f.NewContext().restaurantSelfPaySession.SingleAsync()).stopped);
        await using var g = await CoachFixture.Create(); var p = new Table(g);
        await p.Open(200, [], A, B);
        await p.Pay(150);
        await p.Expect(200, 200, 50);
        await p.Meituan(A, B, K);
        await p.Expect(300, 300, 150);
    }

    [Fact]
    public async Task RateIsRecalculatedWithoutDrinksAndOtherDiscountsStay()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        // 220：减免 20，打 8 折只算 (220-20-20)*20% = 36
        await t.Open(164, [new("餐饮减免", 20, "上菜慢"), new("餐饮减免", 36, "8折")], A, B, Beer);
        await t.Expect(164, 220, 164);
        await t.Meituan(A, B, K, Beer, Beer);
        // 340：(340-20-40)*20% = 56
        await t.Expect(264, 340, 264);
        var rows = await f.NewContext().discount.Where(d => d.valid == 1).OrderBy(d => d.memo).ToListAsync();
        Assert.Equal(new[] { 56d, 20d }, rows.OrderByDescending(r => r.amount).Select(r => r.amount));
    }

    [Fact]
    public async Task GiftIsDroppedWhenTheDishIsReturnedAndFullEntertainCoversNewDishes()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(200, [new("餐饮赠菜", 100, "豆腐牛腩")], A, B, K);
        var item = t.Item(200, 0, [B, K]);
        item.latest_json = item.latest_json.Replace("\"itemList\":[", "\"itemList\":[{\"name\":\"\\u8C46\\u8150\\u725B\\u8169\",\"price\":10000,\"totalPrice\":10000,\"status\":3,\"count\":1},");
        await t.Sync(item);
        await t.Expect(200, 200, 200);
        await using var g = await CoachFixture.Create(); var e = new Table(g);
        await e.Open(0, [new("餐饮招待", 100, "整单招待")], A);
        await e.Meituan(A, B);
        await e.Expect(0, 200, 0);
    }

    [Fact]
    public async Task DiscountCopiedIntoMeituanIsNotDeductedTwiceAndLaterDishesStillFollow()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(160, [new("餐饮减免", 40, "8折")], A, B);
        await t.Sync(t.Item(200, 40, [A, B]));
        await t.Expect(160, 200, 160);
        await t.Sync(t.Item(200, 40, [A, B, K]));
        await t.Expect(240, 300, 240);
        // 没在小程序设优惠的，直接跟美团应收
        await using var g = await CoachFixture.Create(); var m = new Table(g);
        await m.Open(200, [], A, B);
        await m.Sync(m.Item(200, 40, [A, B]));
        var o = await g.NewContext().order.Include(x => x.discounts).SingleAsync();
        Assert.Equal(160, o.totalCharge, 2); Assert.Equal(160, o.paying_amount!.Value, 2);
    }

    [Fact]
    public async Task ManuallyChangedOrClosedOrdersAreLeftAlone()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(200, [], A, B);
        await new RestaurantOrderAppendService(f.NewContext()).UpdateLineAsync(t.OrderId, t.LineId,
            new RestaurantAppendRequest { tableNo = "厅1", amount = 180m, checkoutTime = "2026-12-19 19:00" }, 9);
        await t.Meituan(A, B, K);
        await t.Expect(180, 180, 180);
        // 店员改成和美团一致后恢复跟随
        await new RestaurantOrderAppendService(f.NewContext()).UpdateLineAsync(t.OrderId, t.LineId,
            new RestaurantAppendRequest { tableNo = "厅1", amount = 300m, checkoutTime = "2026-12-19 19:00" }, 9);
        await t.Meituan(A, B, K, Beer);
        await t.Expect(320, 320, 320);
        var closed = t.Item(600, 0, []);
        await t.Sync(closed);
        await t.Expect(320, 320, 320);
    }

    [Fact]
    public async Task PrepaidOrderCanStillChangeDiscountsUntilMeituanIsSettled()
    {
        await using var f = await CoachFixture.Create(); var t = new Table(f);
        await t.Open(300, [], A, B, K);
        await t.Pay(250);
        var service = new RestaurantDiscountService(f.NewContext());
        await service.SetOrderDiscountsAsync(t.OrderId, t.LineId, 300, [new("餐饮减免", 60, "8折")], 9);
        await t.Expect(240, 300, 0);
        await t.Sync(t.Item(300, 60, [A, B, K]));
        await t.Expect(240, 300, 0);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new RestaurantDiscountService(f.NewContext()).SetOrderDiscountsAsync(t.OrderId, t.LineId, 240, [], 9));
        Assert.Contains("美团已结账", ex.Message);
    }
}
