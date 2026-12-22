using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.CoachPlatform;
using SnowmeetApi.Controllers.DistributorPortal;
using SnowmeetApi.Models;
using SnowmeetApi.Services.CoachPlatform;

namespace SnowmeetApi.Tests;

// 分销商（教练 / KOL / 机构）自己生成单张优惠券：按管理员设的「优惠券底价」（原来的价格设置）生成一批券放进自己的券包，再转发给顾客。
// 优惠券底价按一口价（不能低于）、折扣（不能低于）、减免（不能超过）三种方式各自设置，没设的方式没有开放。
// 一批券 = 一个隐藏的养护券模板 + 模板上针对单项 / 双项养护商品的价格规则（复用现有开单计价）+ N 张券 + 分销商发券登记。
// （文件名沿用早期只给机构的版本；2026-11-17 起教练和 KOL 也能发券、底价换成优惠券底价。）
// 2026-12-13 起分销商不再自己制券、管理员不再设底价，只测停用功能的用例已删，留下已发出的券仍在用的部分和底价规则。
public class OrgCouponMakerTests
{
    private const string Wl = "万龙服务中心", Cl = "崇礼旗舰店";

    // 教练 1（会员 2）默认是「教练」，教练 2（会员 6）是「机构」。
    // 机构的优惠券底价：万龙单项 一口价 ≥ 60 / 折扣 ≥ 7 折 / 减免 ≤ 30；万龙双项 只开放折扣 ≥ 7 折；崇礼单项 只开放一口价 ≥ 100；崇礼双项 没开放。
    // 教练 1 的优惠券底价：万龙单项 只开放减免 ≤ 50；崇礼单项 一口价 ≥ 80 / 折扣 ≥ 8 折。
    private static async Task<CoachFixture> NewFixture(bool withFloors = true, string firstType = "教练")
    {
        var f = await CoachFixture.Create(withPricing: false);
        foreach (var (member, coach, type) in new[] { (CoachFixture.CoachMember, f.CoachId, firstType), (CoachFixture.CoachMember2, f.Coach2Id, "机构") })
        {
            var relation = new OrderShareRelation { name = type + member, type = "个人", valid = true };
            f.Db.orderShareRelation.Add(relation);
            await f.Db.SaveChangesAsync();
            f.Db.introducer.Add(new Introducer { member_id = member, coach_id = coach, type = type, name = member == CoachFixture.CoachMember ? "某教练" : "某机构", relation_id = relation.id, valid = 1 });
            await f.Db.SaveChangesAsync();
        }
        f.Db.ChangeTracker.Clear();
        if (withFloors)
        {
            await SetCouponFloors(f, f.Coach2Id, new() { new(Wl, "单项", 60, 0.7, 30), new(Wl, "双项", null, 0.7, null), new(Cl, "单项", 100, null, null) });
            await SetCouponFloors(f, f.CoachId, new() { new(Wl, "单项", null, null, 50), new(Cl, "单项", 80, 0.8, null) });
        }
        return f;
    }

    private static DistributorController Dist(CoachFixture f) => new(f.NewContext(), f.Config);
    private static CoachAdminController Admin(CoachFixture f) => new(f.NewContext(), f.Config);
    private static JsonElement J(object? data) => JsonSerializer.SerializeToElement(data);
    private static CoachCouponMakerService Maker(CoachFixture f) => new(f.NewContext(), f.Config);

    private static async Task SetCouponFloors(CoachFixture f, int coachId, List<CouponFloorInput> care)
    {
        // 设底价的接口 2026-12-13 已停用，直接写数据
        var db = f.NewContext();
        db.coachCouponFloor.AddRange(care.Select(c => new CoachCouponFloor { coach_id = coachId, shop = c.shop, tier = c.tier, min_fixed = c.min_fixed, min_rate = c.min_rate, max_off = c.max_off }));
        await db.SaveChangesAsync();
    }

    private static async Task<CoachCouponMakerService.MakeResult> Make(CoachFixture f, string shop, string tier, string mode, double value, int count = 3, string req = "r1", int? coachId = null)
    {
        int id = coachId ?? f.Coach2Id;
        var coach = await f.NewContext().coach.AsNoTracking().SingleAsync(c => c.id == id);
        var intro = await f.NewContext().introducer.AsNoTracking().SingleAsync(i => i.coach_id == id);
        return await Maker(f).MakeAsync(coach, intro, new MakeCouponInput(shop, tier, mode, value, count, req), DateTime.Now);
    }

    private static async Task<CoachException> Rejected(Task<CoachCouponMakerService.MakeResult> t) => await Assert.ThrowsAsync<CoachException>(() => t);

    // 开单计价：用现有 CareController.CalcCharge 按券算服务费（券的价格规则就挂在模板上）
    private static async Task<(double charge, double discount)> Price(CoachFixture f, string code, string shop, bool urgent, bool two)
    {
        var db = f.NewContext();
        Ticket ticket = await db.ticket.Include(t => t.template).ThenInclude(t => t.productTicketTemplates).AsNoTracking().SingleAsync(t => t.code == code);
        var care = new Care { need_edge = 1, need_wax = two ? 1 : 0, urgent = urgent ? 1 : 0, valid = 1 };
        return await new CareController(db, f.Config, ShareFixture.Http).CalcCharge(shop, care, ticket);
    }

    private static async Task<string> FirstCode(CoachFixture f, int templateId) =>
        (await f.NewContext().ticket.AsNoTracking().OrderBy(t => t.code).FirstAsync(t => t.template_id == templateId)).code;

    // ---------- 优惠券底价的纯规则 ----------

    [Theory]
    [InlineData("fixed", 60, null)]
    [InlineData("fixed", 59.99, "一口价不能低于 ¥60")]
    [InlineData("rate", 0.7, null)]
    [InlineData("rate", 0.69, "折扣不能低于 7 折")]
    [InlineData("off", 30, null)]
    [InlineData("off", 30.01, "减免不能超过 ¥30")]
    [InlineData("off", 1, null)]
    public void Coupon_values_are_checked_against_the_three_floors(string mode, double value, string? expected)
    {
        var floor = new CoachCouponFloor { min_fixed = 60, min_rate = 0.7, max_off = 30 };
        string? msg = SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(floor, mode, value, "万龙 单项");
        if (expected == null) Assert.Null(msg); else Assert.Contains(expected, msg);
    }

    [Fact]
    public void A_mode_the_admin_did_not_set_is_not_open_and_a_cell_with_no_mode_is_closed()
    {
        var rules = typeof(SnowmeetApi.Helpers.CoachFloorRules);
        var onlyOff = new CoachCouponFloor { max_off = 50 };
        Assert.Equal(new[] { "off" }, SnowmeetApi.Helpers.CoachFloorRules.CouponModes(onlyOff));
        Assert.Equal(new[] { "fixed", "rate", "off" }, SnowmeetApi.Helpers.CoachFloorRules.CouponModes(new CoachCouponFloor { min_fixed = 0, min_rate = 0.5, max_off = 1 }));
        Assert.Empty(SnowmeetApi.Helpers.CoachFloorRules.CouponModes(null));
        Assert.Empty(SnowmeetApi.Helpers.CoachFloorRules.CouponModes(new CoachCouponFloor()));
        Assert.Contains("没有开放折扣", SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(onlyOff, "rate", 0.9, "x"));
        Assert.Contains("没有开放一口价", SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(onlyOff, "fixed", 100, "x"));
        Assert.Contains("还没有开放", SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(null, "fixed", 100, "x"));
        Assert.Contains("请选择", SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(onlyOff, "none", 0, "x"));
        Assert.NotNull(rules);
        // 0 元一口价是有效的底价（原来「一口价 0」的老设置迁过来就是这样）
        Assert.Null(SnowmeetApi.Helpers.CoachFloorRules.CheckCoupon(new CoachCouponFloor { min_fixed = 0 }, "fixed", 0, "x"));
    }

    // ---------- 停用前已生成的优惠券：计价和转赠仍在用 ----------

    [Fact]
    public async Task A_reduction_batch_takes_the_same_amount_off_base_and_urgent_prices()
    {
        await using var f = await NewFixture();
        var made = await Make(f, Wl, "单项", "off", 30, 2);
        Assert.Contains("减30元", made.name);
        Assert.Contains("减30元", made.memo);
        Assert.DoesNotContain("¥", made.name + made.memo);
        var rules = await f.NewContext().productTicketTemplate.AsNoTracking().Where(r => r.ticket_template_id == made.templateId).ToListAsync();
        Assert.Equal(2, rules.Count);
        Assert.All(rules, r => { Assert.Equal(30, r.discount_amount); Assert.Null(r.fixed_price); Assert.Null(r.discount_rate); });
        string code = await FirstCode(f, made.templateId);
        Assert.Equal((120.0, 30.0), await Price(f, code, Wl, urgent: false, two: false));   // 单项 120 立减 30
        Assert.Equal((180.0, 30.0), await Price(f, code, Wl, urgent: true, two: false));    // 单项加急 180 立减 30，加急加价照收
    }

    [Fact]
    public async Task Without_any_coupon_floor_nothing_can_be_made_and_the_card_floor_does_not_count()
    {
        await using var f = await NewFixture(withFloors: false);
        Assert.Contains("还没有开放", (await Rejected(Make(f, Wl, "单项", "fixed", 68))).Message);
        // 会籍卡底价是另一份（只管机构自己的会籍卡），不能拿来发优惠券
        Assert.Equal(0, (await Admin(f).SetCoachFloors("session-1", new CoachAdminController.SetFloorsInput(f.Coach2Id, new() { new(Wl, "单项", 0.7, 60) }, 0.8))).code);
        Assert.Contains("还没有开放", (await Rejected(Make(f, Wl, "单项", "fixed", 68))).Message);
    }

    [Fact]
    public async Task Made_coupons_can_be_forwarded_and_accepting_one_gives_the_customer_to_the_distributor()
    {
        await using var f = await NewFixture();
        var made = await Make(f, Wl, "单项", "off", 30, 2);
        string code = await FirstCode(f, made.templateId);
        var tickets = new TicketMigrationTests.TestTicketController(f.NewContext(), f.Config);
        Assert.Equal(0, TicketMigrationTests.Result(await tickets.SetTicketToMiniShare(code, "session-6")).code);       // 模板不可转赠，但分销商发出的券可以
        Assert.Equal(0, TicketMigrationTests.Result(await new TicketMigrationTests.TestTicketController(f.NewContext(), f.Config).AcceptMiniTicket(code, "", "session-4")).code);
        var rel = await f.NewContext().distributorCustomer.AsNoTracking().SingleAsync(c => c.member_id == CoachFixture.StudentB);
        Assert.Equal(("接券", code), (rel.source, rel.source_ref));
        var intro = await f.NewContext().introducer.AsNoTracking().SingleAsync(i => i.coach_id == f.Coach2Id);
        Assert.Equal(intro.id, rel.introducer_id);
        var coupons = J((await new CoachController(f.NewContext(), f.Config).GetMyCoupons("session-6")).data);
        Assert.Equal(2, coupons.GetProperty("items").GetArrayLength());
        Assert.Equal(1, coupons.GetProperty("summary").GetProperty("accepted").GetInt32());
    }

    // ---------- 整季会籍卡 ----------

    [Fact]
    public async Task Only_organizations_can_issue_season_long_cards_coaches_and_kols_cannot()
    {
        await using var f = await NewFixture();
        var coachMade = await new CoachController(f.NewContext(), f.Config).CreateCard("session-2");       // 会员 2 = 教练
        Assert.Equal(1, coachMade.code);
        Assert.Contains("只有机构", coachMade.message);
        await f.NewContext().introducer.Where(i => i.coach_id == f.CoachId).ExecuteUpdateAsync(x => x.SetProperty(i => i.type, "KOL"));
        var kolMade = await new CoachController(f.NewContext(), f.Config).CreateCard("session-2");
        Assert.Equal(1, kolMade.code);
        Assert.Contains("只有机构", kolMade.message);
        Assert.Empty(await f.NewContext().coachCard.Where(c => c.coach_id == f.CoachId).ToListAsync());
        // 机构仍然按卡种发卡（没选卡种提示选卡种，不是被这条规则拦下）
        var org = await new CoachController(f.NewContext(), f.Config).CreateCard("session-6");
        Assert.Equal(1, org.code);
        Assert.Contains("卡种", org.message);
    }
}
