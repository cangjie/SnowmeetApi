using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers.CoachPlatform;
using SnowmeetApi.Controllers.DistributorPortal;
using SnowmeetApi.Models;
using SnowmeetApi.Services.CoachPlatform;
using SnowmeetApi.Services.Tickets;

namespace SnowmeetApi.Tests;

// 分销商「制作优惠券」改成批次分享（用户 2026-11-18）：每做一次 = 一个批次（规定张数、一个二维码 / 小程序卡片），
// 创建批次时不生成券，顾客领取时才生成；领满不能再领；每个 openid 每天只能领一次、同一批次也只能领一次；没人领取过的批次可删除。
// 2026-12-13 起分销商不再自己建批次，这里只保留停用前分享出去的旧批次仍在用的部分：领取、查看和开单计价。
public class CoachCouponBatchTests
{
    private const string Wl = "万龙服务中心";

    // 教练 2（会员 6）= 机构，万龙单项优惠券底价：一口价 ≥ 60 / 折扣 ≥ 7 折 / 减免 ≤ 30；教练 1（会员 2）= 教练，万龙单项 / 双项只开放减免 ≤ 50
    // （SQLite 测试库里同一个商品只能挂一个券模板的价格规则，所以「另一个分销商」的批次用双项，和机构的单项不撞）
    private static async Task<CoachFixture> NewFixture()
    {
        var f = await CoachFixture.Create(withPricing: false);
        foreach (var (member, coach, type) in new[] { (CoachFixture.CoachMember, f.CoachId, "教练"), (CoachFixture.CoachMember2, f.Coach2Id, "机构") })
        {
            var relation = new OrderShareRelation { name = type + member, type = "个人", valid = true };
            f.Db.orderShareRelation.Add(relation);
            await f.Db.SaveChangesAsync();
            f.Db.introducer.Add(new Introducer { member_id = member, coach_id = coach, type = type, name = member == CoachFixture.CoachMember ? "某教练" : "某机构", relation_id = relation.id, valid = 1 });
            await f.Db.SaveChangesAsync();
        }
        f.Db.ChangeTracker.Clear();
        // 设底价的接口 2026-12-13 已停用，这里直接写数据，用来造出停用前的旧批次
        f.Db.coachCouponFloor.AddRange(
            new CoachCouponFloor { coach_id = f.Coach2Id, shop = Wl, tier = "单项", min_fixed = 60, min_rate = 0.7, max_off = 30 },
            new CoachCouponFloor { coach_id = f.Coach2Id, shop = Wl, tier = "双项", min_rate = 0.7 },
            new CoachCouponFloor { coach_id = f.CoachId, shop = Wl, tier = "单项", max_off = 50 },
            new CoachCouponFloor { coach_id = f.CoachId, shop = Wl, tier = "双项", max_off = 50 });
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        return f;
    }

    private static JsonElement J(object? data) => JsonSerializer.SerializeToElement(data);
    private static CoachCouponBatchService Svc(CoachFixture f) => new(f.NewContext(), f.Config);
    private static DistributorController Dist(CoachFixture f) => new(f.NewContext(), f.Config);
    private static CouponBatchController Claimer(CoachFixture f) => new(f.NewContext(), f.Config);

    private static CoachCouponMakerService.CouponItemInput Item(string tier, string mode, double value, string shop = Wl) => new(shop, tier, mode, value);
    private static CoachCouponBatchService.CreateInput One(string tier, string mode, double value, int count, string req, string name = "测试券", string shop = Wl)
        => new(name, new() { Item(tier, mode, value, shop) }, count, req);

    private static async Task<(Coach coach, Introducer intro)> Own(CoachFixture f, int coachId)
        => (await f.NewContext().coach.AsNoTracking().SingleAsync(c => c.id == coachId), await f.NewContext().introducer.AsNoTracking().SingleAsync(i => i.coach_id == coachId));

    private static async Task<CoachCouponBatch> Batch(CoachFixture f, int count = 3, string req = "r1", string mode = "fixed", double value = 68, int? coachId = null)
    {
        var (coach, intro) = await Own(f, coachId ?? f.Coach2Id);
        return (await Svc(f).CreateAsync(coach, intro, One("单项", mode, value, count, req), DateTime.Now)).batch;
    }

    private static async Task<CouponShareView> Claim(CoachFixture f, CoachCouponBatch batch, int memberId, DateTime? now = null, string? openId = null)
    {
        var member = await f.NewContext().member.AsNoTracking().SingleAsync(m => m.id == memberId);
        return await Svc(f).ClaimAsync(batch.token, member, openId ?? "mini-" + memberId, now ?? DateTime.Now);
    }

    private static Task<int> TicketCount(CoachFixture f) => f.NewContext().ticket.AsNoTracking().CountAsync(t => t.channel == CoachCouponMakerService.Channel);

    // ---------- 一张券适用于多个服务（和做会员卡选项目一样）----------

    private static async Task<(double charge, double discount)> Price(CoachFixture f, string code, bool urgent, bool two)
    {
        var db = f.NewContext();
        Ticket ticket = await db.ticket.Include(t => t.template).ThenInclude(t => t.productTicketTemplates).AsNoTracking().SingleAsync(t => t.code == code);
        var care = new Care { need_edge = 1, need_wax = two ? 1 : 0, urgent = urgent ? 1 : 0, valid = 1 };
        return await new SnowmeetApi.Controllers.CareController(db, f.Config, ShareFixture.Http).CalcCharge(Wl, care, ticket);
    }

    [Fact]
    public async Task One_coupon_can_cover_several_services_each_with_its_own_price()
    {
        await using var f = await NewFixture();
        var (coach, intro) = await Own(f, f.Coach2Id);
        var batch = (await Svc(f).CreateAsync(coach, intro, new("万龙双服务券", new() { Item("单项", "fixed", 68), Item("双项", "rate", 0.8) }, 5, "multi"), DateTime.Now)).batch;
        var tpl = await f.NewContext().ticketTemplate.AsNoTracking().SingleAsync(t => t.id == batch.template_id);
        Assert.Equal("万龙双服务券", tpl.name);
        Assert.Contains("万龙服务中心单项养护：养护服务费按68元收取", tpl.memo);
        Assert.Contains("万龙服务中心双项养护：享8折", tpl.memo);
        Assert.Contains("任选其一", tpl.memo);
        // 单项、双项（含各自的加急商品）都挂了价格规则
        Assert.Equal(4, await f.NewContext().productTicketTemplate.AsNoTracking().CountAsync(r => r.ticket_template_id == tpl.id));

        // 批次列表里写明这张券的优惠项目：每个服务的方式和价格（只列单项 / 双项基础商品的规则，加急商品的换算规则不列）
        var listed = J((await Dist(f).GetMyCouponMaker("session-6")).data).GetProperty("batches").EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == batch.id);
        var items = listed.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("shop").GetString(), i.GetProperty("tier").GetString(), i.GetProperty("mode").GetString(), i.GetProperty("value").GetDouble())).ToList();
        Assert.Equal(new[] { (Wl, "单项", "fixed", 68.0), (Wl, "双项", "rate", 0.8) }, items);

        var code = (await Claim(f, batch, CoachFixture.StudentA)).code!;
        var ticket = await f.NewContext().ticket.AsNoTracking().SingleAsync(t => t.code == code);
        Assert.Equal(("万龙双服务券", tpl.memo), (ticket.name, ticket.memo));
        // 开单计价：单项一口价 68，双项 8 折；加急单：一口价 = 券价 + 加急加价（180 − 120），折扣率一样
        Assert.Equal(68, Math.Round((await Price(f, code, urgent: false, two: false)) is var a ? a.charge - a.discount : 0, 2));
        Assert.Equal(134.4, Math.Round((await Price(f, code, urgent: false, two: true)) is var b ? b.charge - b.discount : 0, 2));
        Assert.Equal(128, Math.Round((await Price(f, code, urgent: true, two: false)) is var c ? c.charge - c.discount : 0, 2));
        Assert.Equal(182.4, Math.Round((await Price(f, code, urgent: true, two: true)) is var d ? d.charge - d.discount : 0, 2));
    }

    [Theory]
    [InlineData("fixed", 68.0)]
    [InlineData("rate", 0.8)]
    [InlineData("off", 20.0)]
    public async Task The_batch_list_shows_the_discount_item_for_each_mode(string mode, double value)
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3, "m", mode, value);
        var listed = J((await Dist(f).GetMyCouponMaker("session-6")).data).GetProperty("batches").EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == batch.id);
        var item = listed.GetProperty("items").EnumerateArray().Single();
        Assert.Equal((Wl, "单项", mode, value), (item.GetProperty("shop").GetString(), item.GetProperty("tier").GetString(), item.GetProperty("mode").GetString(), item.GetProperty("value").GetDouble()));
    }

    // ---------- 领取：这时才生成券 ----------

    [Fact]
    public async Task A_ticket_is_generated_only_when_someone_claims_and_it_belongs_to_the_claimer()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3);
        Assert.Equal(0, await TicketCount(f));
        var view = await Claim(f, batch, CoachFixture.StudentA);
        Assert.Equal(CouponBatchState.ClaimedByMe, view.state);
        Assert.Matches("^[0-9A-Za-z]{9}$", view.code!);
        Assert.Equal(1, await TicketCount(f));

        var ticket = await f.NewContext().ticket.AsNoTracking().SingleAsync(t => t.code == view.code);
        Assert.Equal((CoachFixture.StudentA, "mini-3", batch.template_id, 0, 1), (ticket.member_id, ticket.open_id, ticket.template_id, ticket.used, ticket.valid));
        Assert.Equal(CoachCouponMakerService.Channel, ticket.channel);
        Assert.Equal(1, ticket.is_active);
        Assert.NotNull(ticket.expire_date);
        // 发放记录、领取记录、批次进度
        var grant = await f.NewContext().coachCouponGrant.AsNoTracking().SingleAsync(g => g.ticket_code == view.code);
        Assert.Equal((f.Coach2Id, batch.template_id), (grant.coach_id, grant.template_id));
        var claim = await f.NewContext().coachCouponClaim.AsNoTracking().SingleAsync(c => c.ticket_code == view.code);
        Assert.Equal((batch.id, CoachFixture.StudentA, "mini-3"), (claim.batch_id, claim.member_id, claim.open_id));
        Assert.Equal(DateTime.Now.Date, claim.claim_date);
        Assert.Equal(1, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
        Assert.Equal(2, view.remaining);
        // 顾客归属：先到先得，领券的顾客成为这位分销商的顾客
        var intro = await f.NewContext().introducer.AsNoTracking().SingleAsync(i => i.coach_id == f.Coach2Id);
        Assert.Equal(intro.id, (await f.NewContext().distributorCustomer.AsNoTracking().SingleAsync(c => c.member_id == CoachFixture.StudentA && c.valid == 1)).introducer_id);
    }

    [Fact]
    public async Task The_claimed_ticket_is_priced_by_the_existing_rules_and_shows_in_the_distributors_coupon_list_as_accepted()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3);
        var code = (await Claim(f, batch, CoachFixture.StudentA)).code!;
        // 开单计价：券的价格规则挂在模板上，一口价 68（单项）
        var db = f.NewContext();
        var ticket = await db.ticket.Include(t => t.template).ThenInclude(t => t.productTicketTemplates).AsNoTracking().SingleAsync(t => t.code == code);
        var (charge, _) = await new SnowmeetApi.Controllers.CareController(db, f.Config, ShareFixture.Http).CalcCharge(Wl, new Care { need_edge = 1, need_wax = 0, urgent = 0, valid = 1 }, ticket);
        Assert.Equal(68, charge);
        // 分销商的「我的券」：这张券已被顾客领取，带领取人
        var coupons = J((await new CoachController(f.NewContext(), f.Config).GetMyCoupons("session-6")).data).GetProperty("items").EnumerateArray().Single();
        Assert.Equal("accepted", coupons.GetProperty("state").GetString());
        Assert.Equal("学员A", coupons.GetProperty("acceptedName").GetString());
    }

    [Fact]
    public async Task The_same_member_can_claim_a_batch_only_once_and_gets_the_same_ticket_back()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 5);
        var first = await Claim(f, batch, CoachFixture.StudentA);
        // 同一天再点、第二天再点：都是「已领取」并带同一张券，不再生成、不占名额
        foreach (var day in new[] { DateTime.Now, DateTime.Now.AddDays(1) })
        {
            var again = await Claim(f, batch, CoachFixture.StudentA, day);
            Assert.Equal(CouponBatchState.ClaimedByMe, again.state);
            Assert.Equal(first.code, again.code);
        }
        Assert.Equal(1, await TicketCount(f));
        Assert.Equal(1, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
    }

    [Fact]
    public async Task One_claim_per_openid_per_day_across_all_batches_but_the_next_day_is_fine()
    {
        await using var f = await NewFixture();
        var a = await Batch(f, 5, "a");
        var b = await Batch(f, 5, "b");                                                                  // 同价格的另一个批次
        var (c1, i1) = await Own(f, f.CoachId);
        var other = (await Svc(f).CreateAsync(c1, i1, One("双项", "off", 40, 5, "o"), DateTime.Now)).batch;   // 另一个分销商的批次

        Assert.Equal(CouponBatchState.ClaimedByMe, (await Claim(f, a, CoachFixture.StudentA)).state);
        foreach (var blocked in new[] { b, other })
        {
            var view = await Claim(f, blocked, CoachFixture.StudentA);
            Assert.Equal(CouponBatchState.DailyLimit, view.state);
            Assert.Contains("今天", view.message);
            Assert.Null(view.code);
        }
        Assert.Equal(1, await TicketCount(f));
        Assert.Equal(0, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(x => x.id == b.id)).claimed_count);   // 被拦下的没占名额
        // 打开领取页时就能看到「今天已领过」，不用点领取
        Assert.Equal(CouponBatchState.DailyLimit, (await Svc(f).GetShareAsync(b.token, CoachFixture.StudentA, "mini-3", DateTime.Now)).state);
        // 第二天可以领别的批次
        Assert.Equal(CouponBatchState.ClaimedByMe, (await Claim(f, b, CoachFixture.StudentA, DateTime.Now.AddDays(1))).state);
        Assert.Equal(2, await TicketCount(f));
    }

    [Fact]
    public async Task The_limits_follow_the_openid_not_just_the_member_id()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 5);
        Assert.Equal(CouponBatchState.ClaimedByMe, (await Claim(f, batch, CoachFixture.StudentA)).state);
        // 另一个会员记录但是同一个 openid：同一批次不能再领一张
        var second = await Claim(f, batch, CoachFixture.StudentB, openId: "mini-3");
        Assert.NotEqual(CouponBatchState.Claimable, second.state);
        Assert.Equal(1, await TicketCount(f));
        Assert.Equal(1, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
    }

    // ---------- 领满不能再领 ----------

    [Fact]
    public async Task When_the_claimed_count_reaches_the_batch_size_nobody_else_can_claim()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 2);
        Assert.Equal(CouponBatchState.ClaimedByMe, (await Claim(f, batch, CoachFixture.StudentA)).state);
        Assert.Equal(CouponBatchState.ClaimedByMe, (await Claim(f, batch, CoachFixture.StudentB)).state);
        var late = await Claim(f, batch, CoachFixture.StudentC);
        Assert.Equal(CouponBatchState.SoldOut, late.state);
        Assert.Equal(2, await TicketCount(f));
        Assert.Equal(2, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
        // 领完后，领过的人再打开仍是「已领取」（带券码），没领过的是「已领完」
        Assert.Equal(CouponBatchState.ClaimedByMe, (await Svc(f).GetShareAsync(batch.token, CoachFixture.StudentA, "mini-3", DateTime.Now)).state);
        Assert.Equal(CouponBatchState.SoldOut, (await Svc(f).GetShareAsync(batch.token, CoachFixture.StudentC, "mini-5", DateTime.Now)).state);
    }

    [Fact]
    public async Task Concurrent_claims_of_the_last_slot_give_exactly_one_ticket()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 1);
        var results = await Task.WhenAll(new[] { CoachFixture.StudentA, CoachFixture.StudentB, CoachFixture.StudentC }.Select(m => Claim(f, batch, m)));
        Assert.Equal(1, results.Count(r => r.state == CouponBatchState.ClaimedByMe));
        Assert.Equal(2, results.Count(r => r.state == CouponBatchState.SoldOut));
        Assert.Equal(1, await TicketCount(f));
        Assert.Equal(1, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
        Assert.Equal(1, await f.NewContext().coachCouponClaim.AsNoTracking().CountAsync());
    }

    // ---------- 其它状态 ----------

    [Fact]
    public async Task The_distributor_cannot_claim_their_own_batch_and_bad_batches_are_invalid()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3);
        var self = await Claim(f, batch, CoachFixture.CoachMember2);
        Assert.Equal(CouponBatchState.Self, self.state);
        Assert.Equal(0, await TicketCount(f));
        Assert.Equal(0, (await f.NewContext().coachCouponBatch.AsNoTracking().SingleAsync(b => b.id == batch.id)).claimed_count);
        foreach (var bad in new[] { "", "short", "has space in token 1234567", "zzzzzzzzzzzzzzzzzzzzzzzz" })
            Assert.Equal(CouponBatchState.Invalid, (await Svc(f).GetShareAsync(bad, CoachFixture.StudentA, "mini-3", DateTime.Now)).state);
    }

    [Fact]
    public async Task A_stopped_distributor_or_a_disabled_template_or_an_expired_season_cannot_be_claimed()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3);
        // 过了有效期
        var expired = await Svc(f).GetShareAsync(batch.token, CoachFixture.StudentA, "mini-3", DateTime.Now.AddYears(2));
        Assert.Equal(CouponBatchState.Expired, expired.state);
        Assert.Equal(CouponBatchState.Expired, (await Claim(f, batch, CoachFixture.StudentA, DateTime.Now.AddYears(2))).state);
        // 券模板被停用
        await f.Db.Database.ExecuteSqlRawAsync("UPDATE ticket_template SET valid = 0 WHERE id = " + batch.template_id);
        Assert.Equal(CouponBatchState.Invalid, (await Claim(f, batch, CoachFixture.StudentA)).state);
        await f.Db.Database.ExecuteSqlRawAsync("UPDATE ticket_template SET valid = 1 WHERE id = " + batch.template_id);
        Assert.Equal(CouponBatchState.Claimable, (await Svc(f).GetShareAsync(batch.token, CoachFixture.StudentA, "mini-3", DateTime.Now)).state);
        // 分销商被停用
        await f.Db.Database.ExecuteSqlRawAsync("UPDATE coach SET valid = 0 WHERE id = " + f.Coach2Id);
        Assert.Equal(CouponBatchState.Invalid, (await Claim(f, batch, CoachFixture.StudentA)).state);
        Assert.Equal(0, await TicketCount(f));
    }

    // ---------- 删除批次 ----------

    [Fact]
    public async Task The_link_of_a_deleted_batch_no_longer_works()
    {
        await using var f = await NewFixture();
        var (coach, intro) = await Own(f, f.Coach2Id);
        var batch = await Batch(f, 3);
        await Svc(f).DeleteAsync(coach, intro, batch.id, DateTime.Now);
        Assert.Equal(CouponBatchState.Invalid, (await Claim(f, batch, CoachFixture.StudentA)).state);
        Assert.Equal(0, await TicketCount(f));
        Assert.Empty(await Svc(f).ListAsync(coach));
    }

    // ---------- 分销商看批次 ----------

    [Fact]
    public async Task The_maker_view_lists_batches_with_progress_claimers_and_share_paths()
    {
        await using var f = await NewFixture();
        await f.Db.Database.ExecuteSqlRawAsync("UPDATE member SET nick_name = '雪友小A', avatar = '/upload/20261118/avatar_a.jpg' WHERE id = " + CoachFixture.StudentA);
        var older = await Batch(f, 5, "a");
        var newer = await Batch(f, 2, "b");
        var code = (await Claim(f, older, CoachFixture.StudentA)).code!;
        await f.Db.Database.ExecuteSqlRawAsync("UPDATE ticket SET used = 1 WHERE code = '" + code + "'");
        await Claim(f, newer, CoachFixture.StudentB, DateTime.Now.AddDays(1));

        var view = J((await Dist(f).GetMyCouponMaker("session-6")).data);
        var batches = view.GetProperty("batches").EnumerateArray().ToList();
        Assert.Equal(new[] { newer.id, older.id }.OrderByDescending(x => x), batches.Select(b => b.GetProperty("id").GetInt32()));   // 新的在前
        var a = batches.Single(b => b.GetProperty("id").GetInt32() == older.id);
        Assert.Equal((5, 1, 4, false, false), (a.GetProperty("total").GetInt32(), a.GetProperty("claimed").GetInt32(), a.GetProperty("remaining").GetInt32(), a.GetProperty("soldOut").GetBoolean(), a.GetProperty("canDelete").GetBoolean()));
        Assert.Equal("/pages/coach/coupon_claim/coupon_claim?c=" + older.token, a.GetProperty("sharePath").GetString());
        var claimer = a.GetProperty("claimers").EnumerateArray().Single();
        Assert.Equal(("雪友小A", "https://img.snowmeet.top/upload/20261118/avatar_a.jpg", code, true), (claimer.GetProperty("nickName").GetString(), claimer.GetProperty("avatarUrl").GetString(), claimer.GetProperty("ticketCode").GetString(), claimer.GetProperty("used").GetBoolean()));
        var fresh = await Batch(f, 4, "c");
        var all = J((await Dist(f).GetMyCouponMaker("session-6")).data).GetProperty("batches").EnumerateArray().Single(b => b.GetProperty("id").GetInt32() == fresh.id);
        Assert.True(all.GetProperty("canDelete").GetBoolean());                                           // 没人领取过的可删
        Assert.Equal(CoachCouponBatchService.MaxBatchSize, view.GetProperty("maxBatchSize").GetInt32());
    }

    // ---------- 领取页接口 ----------

    [Fact]
    public async Task The_claim_endpoints_need_a_login_and_a_member_and_return_the_view()
    {
        await using var f = await NewFixture();
        var batch = await Batch(f, 3);
        Assert.Equal(2, (await Claimer(f).GetShare(batch.token, "nope")).code);
        Assert.Equal(2, (await Claimer(f).Claim(batch.token, "nope")).code);
        // 还没授权手机号（没有会员）：能看，不能领
        var anon = J((await Claimer(f).GetShare(batch.token, "session-new")).data);
        Assert.True(anon.GetProperty("needMember").GetBoolean());
        Assert.Equal("claimable", anon.GetProperty("view").GetProperty("state").GetString());
        Assert.Equal(5, (await Claimer(f).Claim(batch.token, "session-new")).code);
        Assert.Equal(0, await TicketCount(f));
        // 会员：看到券名、说明、剩余；领取后是 claimed_by_me + 券码
        var share = J((await Claimer(f).GetShare(batch.token, "session-3")).data).GetProperty("view");
        Assert.Equal((3, 3, "某机构"), (share.GetProperty("total").GetInt32(), share.GetProperty("remaining").GetInt32(), share.GetProperty("distributorName").GetString()));
        Assert.Equal("测试券", share.GetProperty("name").GetString());
        var claimed = J((await Claimer(f).Claim(batch.token, "session-3")).data);
        Assert.False(claimed.GetProperty("needMember").GetBoolean());
        Assert.Equal("claimed_by_me", claimed.GetProperty("view").GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(claimed.GetProperty("view").GetProperty("code").GetString()));
    }
}
