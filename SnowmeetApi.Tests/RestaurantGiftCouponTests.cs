using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
namespace SnowmeetApi.Tests;

// 2027-01-02：餐饮订单赠券。选一种券和张数，同桌各自扫码领，或者全部发给订单会员
public class RestaurantGiftCouponTests
{
    private static RestaurantGiftCouponController C(CoachFixture f) => new(f.NewContext(), f.Config);
    private static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    private static JsonElement V(ApiResult<object?> r) { Assert.True(r.code == 0, r.message); return JsonSerializer.SerializeToElement(r.data); }
    private static async Task<int> Claim(CoachFixture f, int batch, string session)
        => ((ApiResult<object>)((OkObjectResult)(await new TicketShareController(f.NewContext(), f.Config).ClaimStaffBatch(batch, session)).Result!).Value!).code;
    private static async Task<int> NewOrder(CoachFixture f, int? member = null)
    {
        int id = (await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 100 }, 9)).id;
        if (member != null) await f.NewContext().order.Where(o => o.id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.member_id, member));
        return id;
    }
    private static RestaurantGiftCouponController.GiveInput Input(int order, string way, int count, string? request = null)
        => new() { orderId = order, templateId = 12, way = way, count = count, requestId = request ?? Guid.NewGuid().ToString() };

    [Fact]
    public async Task EveryoneAtTheTableScansForOneUntilTheyRunOut()
    {
        await using var f = await CoachFixture.Create();
        int order = await NewOrder(f);
        Assert.Equal("没有权限", R(await C(f).Give(Input(order, "qr", 2), "session-3")).message);
        Assert.Equal("订单没有会员，请用二维码让顾客领取", R(await C(f).Give(Input(order, "member", 2), "session-7")).message);
        var given = V(R(await C(f).Give(Input(order, "qr", 2), "session-7")));
        int batch = given.GetProperty("batchId").GetInt32();
        Assert.Equal(JsonValueKind.Null, given.GetProperty("state").GetProperty("member").ValueKind);
        Assert.Empty(await f.NewContext().ticket.ToListAsync());

        Assert.Equal(0, await Claim(f, batch, "session-3"));
        Assert.Equal(1, await Claim(f, batch, "session-3")); // 每人一张
        Assert.Equal(0, await Claim(f, batch, "session-4"));
        Assert.Equal(1, await Claim(f, batch, "session-5")); // 领满了
        var tickets = await f.NewContext().ticket.OrderBy(t => t.member_id).ToListAsync();
        Assert.Equal(new int?[] { CoachFixture.StudentA, CoachFixture.StudentB }, tickets.Select(t => t.member_id));
        var code = (await f.NewContext().order.SingleAsync(o => o.id == order)).code;
        // 不能写 order_id，否则会员页会算成用在这张餐饮订单上
        Assert.All(tickets, t => Assert.Equal(("餐饮赠券", 10, null, "餐饮订单 " + code + " 赠送"), (t.channel, t.staff_id ?? 0, t.order_id, t.create_memo)));

        var gift = V(R(await C(f).State(order, "session-1"))).GetProperty("gifts").EnumerateArray().Single();
        Assert.Equal((2, 2, false, "店员"), (gift.GetProperty("total").GetInt32(), gift.GetProperty("claimed").GetInt32(), gift.GetProperty("open").GetBoolean(), gift.GetProperty("staffName").GetString()));
        Assert.Empty(V(R(await C(f).State(await NewOrder(f), "session-1"))).GetProperty("gifts").EnumerateArray());

        // 学员A 的用掉了；学员B 的转赠给了学员C（券码不变），仍显示是学员B 领的
        await f.NewContext().ticket.Where(t => t.member_id == CoachFixture.StudentA).ExecuteUpdateAsync(s => s.SetProperty(t => t.used, 1).SetProperty(t => t.used_time, new DateTime(2027, 1, 3, 9, 5, 0)));
        await f.NewContext().ticket.Where(t => t.member_id == CoachFixture.StudentB).ExecuteUpdateAsync(s => s.SetProperty(t => t.member_id, CoachFixture.StudentC));
        // 没有姓名的显示昵称
        await f.NewContext().member.Where(m => m.id == CoachFixture.StudentC).ExecuteUpdateAsync(s => s.SetProperty(m => m.real_name, ""));
        var list = V(R(await C(f).State(order, "session-1"))).GetProperty("gifts")[0].GetProperty("tickets").EnumerateArray()
            .OrderBy(t => t.GetProperty("name").GetString()).ToList();
        string S(JsonElement e, string key) => e.GetProperty(key).GetString()!;
        Assert.Equal(("学员A", "1003", "已使用", "01-03 09:05"), (S(list[0], "name"), S(list[0], "cellTail"), S(list[0], "status"), S(list[0], "usedTime")));
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("transferredTo").ValueKind);
        Assert.Equal(("学员B", "1004", "未使用", ""), (S(list[1], "name"), S(list[1], "cellTail"), S(list[1], "status"), S(list[1], "usedTime")));
        Assert.Equal(("昵称5", "1005"), (S(list[1].GetProperty("transferredTo"), "name"), S(list[1].GetProperty("transferredTo"), "cellTail")));
    }

    [Fact]
    public async Task AllCanGoStraightToTheOrderMemberAndARetryDoesNotDoubleThem()
    {
        await using var f = await CoachFixture.Create();
        int order = await NewOrder(f, CoachFixture.StudentB);
        var input = Input(order, "member", 4);
        int batch = V(R(await C(f).Give(input, "session-7"))).GetProperty("batchId").GetInt32();
        Assert.Equal(batch, V(R(await C(f).Give(input, "session-7"))).GetProperty("batchId").GetInt32());
        input.count = 5; // 没收到结果、改了张数又点：上次其实发出去了，不能再发
        Assert.Equal(1, R(await C(f).Give(input, "session-7")).code);
        var tickets = await f.NewContext().ticket.ToListAsync();
        Assert.Equal(4, tickets.Count);
        Assert.All(tickets, t => Assert.Equal((CoachFixture.StudentB, "mini-4", 1, 0), (t.member_id ?? 0, t.open_id, t.valid, t.used)));
        Assert.Equal(1, await Claim(f, batch, "session-3")); // 直接发的不能再扫码领
        Assert.Equal("赠券二维码不存在", R(await C(f).Stop(batch, "session-7")).message);
        var state = V(R(await C(f).State(order, "session-7")));
        Assert.Equal("学员B", state.GetProperty("member").GetProperty("name").GetString());
        Assert.Equal("1004", state.GetProperty("member").GetProperty("cellTail").GetString());
        Assert.Equal("member", state.GetProperty("gifts")[0].GetProperty("way").GetString());
        Assert.Equal(4, state.GetProperty("gifts")[0].GetProperty("tickets").GetArrayLength());
    }

    [Fact]
    public async Task AnyStaffCanStopTheQrCodeAndBadRequestsAreRefused()
    {
        await using var f = await CoachFixture.Create();
        int order = await NewOrder(f);
        int batch = V(R(await C(f).Give(Input(order, "qr", 3), "session-7"))).GetProperty("batchId").GetInt32();
        Assert.Equal(0, await Claim(f, batch, "session-3"));
        var gift = V(R(await C(f).Stop(batch, "session-1"))).GetProperty("state").GetProperty("gifts")[0];
        Assert.True(gift.GetProperty("stopped").GetBoolean()); Assert.False(gift.GetProperty("open").GetBoolean());
        Assert.Equal(1, await Claim(f, batch, "session-4"));
        Assert.Equal(1, (await f.NewContext().ticket.SingleAsync()).valid); // 领走的不受影响

        Assert.Equal(1, R(await C(f).Give(Input(order, "qr", 0), "session-7")).code);
        Assert.Equal(1, R(await C(f).Give(Input(order, "qr", 51), "session-7")).code);
        await f.NewContext().ticketTemplate.Where(t => t.id == 12).ExecuteUpdateAsync(s => s.SetProperty(t => t.expire_date, DateTime.Today.AddDays(-1)));
        Assert.Equal("这种券已过期", R(await C(f).Give(Input(order, "qr", 1), "session-7")).message);
        Assert.DoesNotContain(V(R(await C(f).State(order, "session-7"))).GetProperty("templates").EnumerateArray(), t => t.GetProperty("id").GetInt32() == 12);
        await f.NewContext().order.Where(o => o.id == order).ExecuteUpdateAsync(s => s.SetProperty(o => o.valid, 0));
        Assert.Equal("订单已失效，不能赠券", R(await C(f).Give(Input(order, "qr", 1), "session-7")).message);
    }

    [Fact]
    public async Task OrderGiftsStayOutOfThePromotionBatchListAndQuota()
    {
        await using var f = await CoachFixture.Create();
        await f.NewContext().ticketTemplate.Where(t => t.id == 12).ExecuteUpdateAsync(s => s.SetProperty(t => t.marketing_promotion, 1));
        V(R(await C(f).Give(Input(await NewOrder(f), "qr", 50), "session-7")));
        for (int i = 0; i < 2; i++)
            Assert.Equal(0, ((ApiResult<object>)((OkObjectResult)(await new StaffCouponBatchController(f.NewContext()).Create("session-7", new(12, 500, "multiple", Guid.NewGuid().ToString()))).Result!).Value!).code);
        var list = (ApiResult<object>)((OkObjectResult)(await new StaffCouponBatchController(f.NewContext()).Batches(12, "session-7")).Result!).Value!;
        Assert.Equal(2, JsonSerializer.SerializeToElement(list.data).GetProperty("batches").GetArrayLength());
    }
}
