using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class RestaurantVoucherTests
{
    private const string StaffSession = "session-1"; // 员工 9
    private const int Diner = CoachFixture.StudentA, Friend = CoachFixture.StudentB;

    private static RestaurantOrderController C(CoachFixture f) => new(f.NewContext());
    private static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;

    private static async Task<int> NewOrder(CoachFixture f, int? memberId = Diner, int dealed = 1, int valid = 1,
        string type = "餐饮", string source = RestaurantOrder.OrderSource)
    {
        var db = f.NewContext();
        var order = new Order { type = type, order_source = source, shop = "多呆一会儿吧", code = "CY_" + Guid.NewGuid().ToString("N")[..8],
            member_id = memberId, total_amount = 100, paying_amount = 100, valid = valid, dealed = dealed, staff_id = 9,
            biz_date = DateTime.Now, create_date = DateTime.Now };
        db.order.Add(order);
        await db.SaveChangesAsync();
        await AddLine(f, order.id, original: true);
        return order.id;
    }

    private static async Task<int> AddLine(CoachFixture f, int orderId, bool original = false)
    {
        var db = f.NewContext();
        var line = new RestaurantOrder { order_id = orderId, is_original = original, table_no = original ? "厅1" : "厅2",
            amount = original ? 100 : 0, entertain = false, memo = "", staff_id = 9, request_id = Guid.NewGuid().ToString(),
            checkout_time = DateTime.Today.AddHours(12), create_date = DateTime.Now };
        db.restaurantOrder.Add(line);
        await db.SaveChangesAsync();
        return line.id;
    }

    private static async Task<int> LineOf(CoachFixture f, int orderId)
        => (await f.NewContext().restaurantOrder.SingleAsync(x => x.order_id == orderId && x.is_original)).id;

    private static async Task<string> NewTicket(CoachFixture f, string code, int? memberId = Diner, int used = 0, int valid = 1,
        int active = 1, int shared = 0, int templateId = 24, DateTime? expire = null, DateTime? start = null, int? sourceOrderId = 555)
    {
        var db = f.NewContext();
        db.ticket.Add(new Ticket { code = code, name = "多呆一会儿吧餐券", template_id = templateId, member_id = memberId, open_id = "mini-" + memberId,
            used = used, valid = valid, is_active = active, shared = shared, order_id = sourceOrderId, biz_type = "餐饮",
            create_date = DateTime.Now, start_date = start ?? DateTime.Now.AddDays(-1), expire_date = expire ?? DateTime.Now.AddDays(30) });
        await db.SaveChangesAsync();
        return code;
    }

    private static async Task<RestaurantVoucherService.State> State(CoachFixture f, int orderId)
        => (RestaurantVoucherService.State)R(await C(f).GetVouchers(orderId, StaffSession)).data!;

    // 不指定明细时核销在原单那一条上
    private static async Task<ApiResult<object?>> Redeem(CoachFixture f, int orderId, string code, string? memo = null, int? lineId = null)
        => R(await C(f).RedeemVoucher(orderId, new() { lineId = lineId ?? await LineOf(f, orderId), code = code, memo = memo }, StaffSession));
    private static async Task<ApiResult<object?>> Check(CoachFixture f, int orderId, string code, int? lineId = null)
        => R(await C(f).CheckVoucher(orderId, lineId ?? await LineOf(f, orderId), code, StaffSession));

    private static Task<Ticket> Read(CoachFixture f, string code) => f.NewContext().ticket.AsNoTracking().SingleAsync(t => t.code == code);

    [Fact]
    public async Task OwnVoucherIsListedAndRedeemedWithoutLosingItsSourceOrder()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001");

        var before = await State(f, orderId);
        Assert.True(before.canRedeem);
        var own = Assert.Single(before.memberVouchers);
        Assert.Equal("100000001", own.code);
        Assert.Equal("昵称3", own.holderName);
        Assert.Equal("1003", own.holderCellTail);

        var result = await Redeem(f, orderId, "100000001", "  招牌奶茶 ");
        Assert.Equal(0, result.code);
        var state = (RestaurantVoucherService.State)result.data!;
        var row = Assert.Single(state.redeemed);
        Assert.Equal("招牌奶茶", row.memo);
        Assert.Equal("管理员", row.staffName);
        Assert.Equal("昵称3", row.holderName);
        Assert.Empty(state.memberVouchers);

        var ticket = await Read(f, "100000001");
        Assert.Equal(1, ticket.used);
        Assert.NotNull(ticket.used_time);
        Assert.Equal(555, ticket.order_id); // 赠券来源订单不能被覆盖，发券防重靠它
        var discount = await f.NewContext().discount.SingleAsync(d => d.order_id == orderId);
        Assert.Equal(0, discount.amount);
        Assert.Equal("100000001", discount.ticket_code);
        Assert.Equal(Diner, discount.member_id);
        Assert.Equal(9, discount.staff_id);
        Assert.Null(discount.biz_id); // 租赁按 biz_id 取减免，不能占用
        Assert.Equal("餐饮明细", discount.sub_biz_type);
        Assert.Equal(await LineOf(f, orderId), discount.sub_biz_id);
        Assert.Equal(discount.sub_biz_id, row.lineId);
        Assert.Equal(1, await f.NewContext().ticketLog.CountAsync(l => l.code == "100000001" && l.memo == "核销"));
        // 订单金额不因为券变化
        var order = await f.NewContext().order.Include(o => o.discounts).SingleAsync(o => o.id == orderId);
        Assert.Equal(100, order.totalCharge);
    }

    [Fact]
    public async Task OneLineTakesSeveralVouchersFromSameAndDifferentHolders()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        var first = await LineOf(f, orderId);
        await NewTicket(f, "100000001");
        await NewTicket(f, "100000002");
        await NewTicket(f, "100000003", Friend);

        Assert.Equal(0, (await Redeem(f, orderId, "100000001")).code);
        // 核销完第一张后，本人名下剩余可用券仍会列出，且同一明细可继续核销同一持券人的第二张
        Assert.Equal("100000002", Assert.Single((await State(f, orderId)).memberVouchers).code);
        Assert.Equal(0, (await Check(f, orderId, "100000002", first)).code);
        Assert.Equal(0, (await Redeem(f, orderId, "100000002", lineId: first)).code);
        Assert.Empty((await State(f, orderId)).memberVouchers);

        // 另一位持券人的券也可以核销在同一条明细上
        Assert.Equal(0, (await Check(f, orderId, "100000003", first)).code);
        var friend = await Redeem(f, orderId, "100000003", lineId: first);
        Assert.Equal(0, friend.code);
        Assert.Equal(new[] { first, first, first }, ((RestaurantVoucherService.State)friend.data!).redeemed.Select(r => r.lineId));
    }

    [Fact]
    public async Task AnyRestaurantTemplateAndDistributorVoucherCanBeRedeemedOnSameLine()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        db.ticketTemplate.Add(new TicketTemplate { id = 999, name = "餐饮新品券", biz_type = "餐饮", valid = 1, hide = 0 });
        await db.SaveChangesAsync();

        var orderId = await NewOrder(f);
        var first = await LineOf(f, orderId);
        await NewTicket(f, "200000001", templateId: 999);
        db = f.NewContext();
        db.ticket.Add(new Ticket { code = "200000002", name = "多呆一会儿吧餐券", template_id = 24, member_id = Diner, open_id = "mini-" + Diner,
            used = 0, valid = 1, is_active = 1, shared = 0, biz_type = "", channel = "分销商批次发放",
            create_date = DateTime.Now, start_date = DateTime.Now.AddDays(-1), expire_date = DateTime.Now.AddDays(30) });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Redeem(f, orderId, "200000001", lineId: first)).code);
        Assert.Equal(0, (await Redeem(f, orderId, "200000002", lineId: first)).code);
        Assert.Equal(2, (await State(f, orderId)).redeemed.Count(r => r.lineId == first));
    }

    [Fact]
    public async Task VoucherNeedsALiveLineOfThisOrder()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001");
        var elsewhere = await LineOf(f, await NewOrder(f));
        var removed = await AddLine(f, orderId);
        await f.NewContext().restaurantOrder.Where(x => x.id == removed).ExecuteUpdateAsync(s => s.SetProperty(x => x.deleted, true));
        foreach (var lineId in new[] { 0, elsewhere, removed })
        {
            Assert.Equal("餐饮明细不存在或已删除", (await Check(f, orderId, "100000001", lineId)).message);
            Assert.Equal("餐饮明细不存在或已删除", (await Redeem(f, orderId, "100000001", lineId: lineId)).message);
        }
        Assert.Equal(0, (await Read(f, "100000001")).used);
    }

    [Fact]
    public async Task ARedeemedLineCanBeEditedButNotDeletedUntilTheVoucherIsRevoked()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        var second = await AddLine(f, orderId);
        await NewTicket(f, "100000001");
        var id = ((RestaurantVoucherService.State)(await Redeem(f, orderId, "100000001", lineId: second)).data!).redeemed.Single().id;

        await new RestaurantOrderAppendService(f.NewContext()).UpdateLineAsync(orderId, second,
            new() { tableNo = "卡2", amount = 0, checkoutTime = DateTime.Today.ToString("yyyy-MM-dd") + " 12:00" }, 9);
        Assert.Equal(second, (await State(f, orderId)).redeemed.Single().lineId);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new RestaurantOrderAppendService(f.NewContext()).DeleteLineAsync(orderId, second, 9));
        Assert.Equal("这条明细核销过餐券，请先撤销核销再删除", refused.Message);
        Assert.False((await f.NewContext().restaurantOrder.SingleAsync(x => x.id == second)).deleted);

        Assert.Equal(0, R(await C(f).RevokeVoucher(orderId, new() { redemptionId = id }, StaffSession)).code);
        await new RestaurantOrderAppendService(f.NewContext()).DeleteLineAsync(orderId, second, 9);
        Assert.True((await f.NewContext().restaurantOrder.SingleAsync(x => x.id == second)).deleted);
    }

    [Fact]
    public async Task RepeatedTapIsIdempotentAndAUsedVoucherCannotMoveToAnotherOrder()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001");
        Assert.Equal(0, (await Redeem(f, orderId, "100000001")).code);
        Assert.Equal(0, (await Redeem(f, orderId, "100000001")).code);
        Assert.Equal(1, await f.NewContext().discount.CountAsync(d => d.order_id == orderId));
        Assert.Equal(1, await f.NewContext().ticketLog.CountAsync(l => l.code == "100000001"));

        var other = await Redeem(f, await NewOrder(f, Friend), "100000001");
        Assert.Equal(1, other.code);
        Assert.Equal("这张券已经使用过", other.message);
    }

    [Fact]
    public async Task TablemateVoucherWorksOnAnOrderWithoutAMember()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f, memberId: null);
        await NewTicket(f, "100000009", Friend);
        var state = await State(f, orderId);
        Assert.True(state.canRedeem);
        Assert.Empty(state.memberVouchers);

        var check = await Check(f, orderId, " 100000009 ");
        Assert.Equal(0, check.code);
        var voucher = (RestaurantVoucherService.Voucher)check.data!;
        Assert.Equal("昵称4", voucher.holderName);
        Assert.Equal("1004", voucher.holderCellTail);
        Assert.Equal(0, (await Read(f, "100000009")).used); // 预查不写数据
        Assert.Equal(0, (await Redeem(f, orderId, "100000009")).code);
    }

    [Theory]
    [InlineData("used", "这张券已经使用过")]
    [InlineData("void", "这张券已作废")]
    [InlineData("inactive", "这张券还没有激活")]
    [InlineData("shared", "这张券正在转赠中，请持券人先撤回")]
    [InlineData("expired", "这张券已过期")]
    [InlineData("future", "这张券还没到可用日期")]
    [InlineData("otherTemplate", "这不是多呆餐券")]
    [InlineData("noHolder", "这张券没有持有人，不能核销")]
    [InlineData("missing", "没有找到这张券")]
    public async Task UnusableVouchersAreRefusedAndNotListed(string kind, string message)
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        if (kind != "missing")
            await NewTicket(f, "100000001", memberId: kind == "noHolder" ? null : Diner, used: kind == "used" ? 1 : 0,
                valid: kind == "void" ? 0 : 1, active: kind == "inactive" ? 0 : 1, shared: kind == "shared" ? 1 : 0,
                templateId: kind == "otherTemplate" ? 12 : 24, expire: kind == "expired" ? DateTime.Today.AddDays(-1) : null,
                start: kind == "future" ? DateTime.Today.AddDays(1) : null);
        var check = await Check(f, orderId, "100000001");
        Assert.Equal(1, check.code);
        Assert.Equal(message, check.message);
        var redeem = await Redeem(f, orderId, "100000001");
        Assert.Equal(1, redeem.code);
        Assert.Equal(message, redeem.message);
        Assert.Empty((await State(f, orderId)).memberVouchers);
        Assert.Equal(0, await f.NewContext().discount.CountAsync());
    }

    [Fact]
    public async Task VoucherStaysUsableThroughItsExpiryDay()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001", expire: DateTime.Today);
        Assert.Single((await State(f, orderId)).memberVouchers);
        Assert.Equal(0, (await Redeem(f, orderId, "100000001")).code);
    }

    [Theory]
    [InlineData(0, 1, "订单完成收款后才能核销")]
    [InlineData(1, 0, "订单已失效，不能核销")]
    public async Task UnfinishedOrVoidOrdersCannotRedeem(int dealed, int valid, string message)
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f, dealed: dealed, valid: valid);
        await NewTicket(f, "100000001");
        var state = await State(f, orderId);
        Assert.False(state.canRedeem);
        Assert.Equal(message, state.blockReason);
        Assert.Empty(state.memberVouchers);
        var result = await Redeem(f, orderId, "100000001");
        Assert.Equal(1, result.code);
        Assert.Equal(message, result.message);
        Assert.Equal(0, (await Read(f, "100000001")).used);
    }

    [Fact]
    public async Task OnlyRestaurantOrdersAndStaffCanRedeem()
    {
        await using var f = await CoachFixture.Create();
        await NewTicket(f, "100000001");
        var care = await NewOrder(f, type: "养护", source: "");
        Assert.Equal("餐饮订单不存在", (await Redeem(f, care, "100000001")).message);
        var orderId = await NewOrder(f);
        Assert.Equal("没有权限", R(await C(f).RedeemVoucher(orderId, new() { code = "100000001" }, "session-3")).message);
        Assert.Equal("没有权限", R(await C(f).GetVouchers(orderId, "session-3")).message);
        Assert.Equal("没有权限", R(await C(f).CheckVoucher(orderId, await LineOf(f, orderId), "100000001", "session-3")).message);
        Assert.Equal("没有权限", R(await C(f).RevokeVoucher(orderId, new() { redemptionId = 1 }, "session-3")).message);
        Assert.Equal(0, (await Read(f, "100000001")).used);
    }

    [Fact]
    public async Task RevokingGivesTheVoucherBackOnceAndItCanBeRedeemedAgain()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001");
        var redeemed = (RestaurantVoucherService.State)(await Redeem(f, orderId, "100000001")).data!;
        var id = redeemed.redeemed.Single().id;

        var elsewhere = R(await C(f).RevokeVoucher(await NewOrder(f), new() { redemptionId = id }, StaffSession));
        Assert.Equal("没有找到这条核销记录", elsewhere.message);

        var revoked = R(await C(f).RevokeVoucher(orderId, new() { redemptionId = id }, StaffSession));
        Assert.Equal(0, revoked.code);
        var state = (RestaurantVoucherService.State)revoked.data!;
        Assert.Empty(state.redeemed);
        Assert.Single(state.memberVouchers);
        var ticket = await Read(f, "100000001");
        Assert.Equal(0, ticket.used);
        Assert.Null(ticket.used_time);
        Assert.Equal(555, ticket.order_id);
        Assert.Equal(0, (await f.NewContext().discount.SingleAsync(d => d.id == id)).valid);

        Assert.Equal(0, R(await C(f).RevokeVoucher(orderId, new() { redemptionId = id }, StaffSession)).code);
        Assert.Equal(1, await f.NewContext().ticketLog.CountAsync(l => l.memo == "撤销核销"));
        Assert.Equal(0, (await Redeem(f, orderId, "100000001")).code);
        Assert.Equal(1, (await Read(f, "100000001")).used);
    }

    [Fact]
    public async Task RevokeStillWorksAfterTheOrderIsVoided()
    {
        await using var f = await CoachFixture.Create();
        var orderId = await NewOrder(f);
        await NewTicket(f, "100000001");
        var id = ((RestaurantVoucherService.State)(await Redeem(f, orderId, "100000001")).data!).redeemed.Single().id;
        await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.valid, 0));
        Assert.Equal(0, R(await C(f).RevokeVoucher(orderId, new() { redemptionId = id }, StaffSession)).code);
        Assert.Equal(0, (await Read(f, "100000001")).used);
    }

    [Fact]
    public async Task MemberRecentOrdersShowTheVoucherOnTheMealNotOnTheOrderThatGaveIt()
    {
        await using var f = await CoachFixture.Create();
        var source = await NewOrder(f, type: "养护", source: "");
        var meal = await NewOrder(f);
        await NewTicket(f, "100000001", sourceOrderId: source);
        Assert.Equal(0, (await Redeem(f, meal, "100000001")).code);

        var rows = await new MemberRecentOrderService(f.NewContext()).GetAsync(Diner);
        Assert.Equal("多呆一会儿吧餐券", Assert.Single(rows.Single(r => r.id == meal).tickets).name);
        Assert.Empty(rows.Single(r => r.id == source).tickets);
    }
}
