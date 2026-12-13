using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers.CoachPlatform;
using SnowmeetApi.Controllers.DistributorPortal;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.CoachPlatform;

namespace SnowmeetApi.Tests;

public sealed class CoachCouponQuotaTests
{
    private static CoachAdminController Admin(CoachFixture f) => new(f.NewContext(), f.Config);
    private static DistributorController Dist(CoachFixture f) => new(f.NewContext(), f.Config);
    private static CouponBatchController ClaimCtl(CoachFixture f) => new(f.NewContext(), f.Config);

    private static JsonElement J(object? data) => JsonSerializer.SerializeToElement(data);

    private static async Task SetupIntroducersAsync(CoachFixture f)
    {
        f.Db.introducer.Add(new Introducer { member_id = CoachFixture.CoachMember, coach_id = f.CoachId, type = IntroducerRules.TypeCoach, name = "张教练", valid = 1 });
        f.Db.introducer.Add(new Introducer { member_id = CoachFixture.CoachMember2, coach_id = f.Coach2Id, type = IntroducerRules.TypeOrg, name = "李机构", valid = 1 });
        await f.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Admin_Release_Validates_Template_And_Records_Batches_Without_Generating_Tickets()
    {
        await using var f = await CoachFixture.Create();
        await SetupIntroducersAsync(f);

        f.Db.ticketTemplate.Add(new TicketTemplate { id = 201, name = "隐藏模板", memo = "m", type = "养护券", biz_type = "养护", hide = 1, valid = 1 });
        f.Db.ticketTemplate.Add(new TicketTemplate { id = 202, name = "停用模板", memo = "m", type = "养护券", biz_type = "养护", hide = 0, valid = 0 });
        f.Db.ticketTemplate.Add(new TicketTemplate { id = 203, name = "过期模板", memo = "m", type = "养护券", biz_type = "养护", hide = 0, valid = 1, expire_date = DateTime.Now.AddDays(-1) });
        await f.Db.SaveChangesAsync();

        // 非管理员被拦
        Assert.Equal(3, (await Admin(f).ReleaseCouponQuota("session-7", new(new() { f.CoachId }, 16, 5, "m", "r0"))).code);
        // 隐藏 / 停用 / 过期模板被拦
        Assert.Equal(1, (await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 201, 5, "m", "r1"))).code);
        Assert.Equal(1, (await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 202, 5, "m", "r2"))).code);
        Assert.Equal(1, (await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 203, 5, "m", "r3"))).code);

        int ticketsBefore = await f.Db.ticket.AsNoTracking().CountAsync();
        int cardsBefore = await f.Db.card.AsNoTracking().CountAsync();

        // 释放第 1 批
        var r1 = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId, f.Coach2Id }, 16, 3, "12月活动", "req-rel-1"));
        Assert.Equal(0, r1.code);
        var j1 = J(r1.data);
        Assert.Equal(2, j1.GetProperty("released").GetInt32());
        Assert.Equal(6, j1.GetProperty("totalCount").GetInt32());

        // 同 requestId 幂等不重复建批次
        var r1Retry = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId, f.Coach2Id }, 16, 3, "12月活动", "req-rel-1"));
        Assert.Equal(0, r1Retry.code);
        Assert.Equal(0, J(r1Retry.data).GetProperty("released").GetInt32());
        Assert.Equal(2, J(r1Retry.data).GetProperty("skipped").GetInt32());

        // 同分销商 + 同模板再释放第 2 批，记录为独立批次
        var r2 = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 16, 2, "追加", "req-rel-2"));
        Assert.Equal(0, r2.code);
        Assert.Equal(2, await f.Db.coachCouponQuotaBatch.AsNoTracking().CountAsync(b => b.coach_id == f.CoachId));

        // 释放批次时绝对不提前生成 ticket / card / grant
        Assert.Equal(ticketsBefore, await f.Db.ticket.AsNoTracking().CountAsync());
        Assert.Equal(cardsBefore, await f.Db.card.AsNoTracking().CountAsync());
        Assert.Equal(0, await f.Db.coachCouponGrant.AsNoTracking().CountAsync());
        Assert.True(await f.Db.coreDataModLog.AsNoTracking().AnyAsync(l => l.table_name == "coach_coupon_quota_batch" && l.scene == "管理员释放分销商优惠券批次"));
    }

    [Fact]
    public async Task Single_Share_Lazy_Generation_No_Daily_Or_Batch_Limits_And_Revoke_Flow()
    {
        await using var f = await CoachFixture.Create();
        await SetupIntroducersAsync(f);

        // 模板 16 释放 3 张给张教练
        var rel = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 16, 3, "测试批次", "req-flow-1"));
        int batchId = J(rel.data).GetProperty("batches")[0].GetProperty("batchId").GetInt32();

        // 分销商发 2 张（1 张卡片、1 张二维码）→ 不生成 ticket
        var s1 = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"));
        var s2 = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "qr"));
        Assert.Equal(0, s1.code);
        Assert.Equal(0, s2.code);
        int share1Id = J(s1.data).GetProperty("shareId").GetInt32();
        string token1 = J(s1.data).GetProperty("sharePath").GetString()!.Split("s=")[1];
        string token2 = J(s2.data).GetProperty("sharePath").GetString()!.Split("s=")[1];
        Assert.Equal(0, await f.Db.ticket.AsNoTracking().CountAsync());

        // 撤回第 1 张未领取的分享 → 名额退回批次，且原链接失效
        Assert.Equal(0, (await Dist(f).RevokeMyCouponShare("session-2", new(share1Id))).code);
        var viewRevoked = J((await ClaimCtl(f).GetSingleShare(token1, "session-3")).data).GetProperty("view");
        Assert.Equal(CouponBatchState.Invalid, viewRevoked.GetProperty("state").GetString());

        // 重新发 2 张，占满 3 张额度；再发第 4 张被拒
        var s3 = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"));
        var s4 = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"));
        Assert.Equal(0, s3.code);
        Assert.Equal(0, s4.code);
        Assert.Equal(1, (await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"))).code);
        string token3 = J(s3.data).GetProperty("sharePath").GetString()!.Split("s=")[1];
        string token4 = J(s4.data).GetProperty("sharePath").GetString()!.Split("s=")[1];

        // 同一位顾客 StudentA 在同一天连续领取同一批次的 3 张单张分享 → 全部成功（无每日/每批次限制）
        var c2 = await ClaimCtl(f).ClaimSingleShare(token2, "session-3");
        var c3 = await ClaimCtl(f).ClaimSingleShare(token3, "session-3");
        var c4 = await ClaimCtl(f).ClaimSingleShare(token4, "session-3");
        Assert.Equal(CouponBatchState.ClaimedByMe, J(c2.data).GetProperty("view").GetProperty("state").GetString());
        Assert.Equal(CouponBatchState.ClaimedByMe, J(c3.data).GetProperty("view").GetProperty("state").GetString());
        Assert.Equal(CouponBatchState.ClaimedByMe, J(c4.data).GetProperty("view").GetProperty("state").GetString());
        string code2 = J(c2.data).GetProperty("view").GetProperty("code").GetString()!;
        Assert.Equal(3, await f.Db.ticket.AsNoTracking().CountAsync(t => t.member_id == CoachFixture.StudentA));

        // 同一顾客重复点开同一链接 → 幂等返回 claimed_by_me 和同一券码
        var c2Again = await ClaimCtl(f).ClaimSingleShare(token2, "session-3");
        Assert.Equal(CouponBatchState.ClaimedByMe, J(c2Again.data).GetProperty("view").GetProperty("state").GetString());
        Assert.Equal(code2, J(c2Again.data).GetProperty("view").GetProperty("code").GetString());

        // 另一位顾客 StudentB 点开已被领走的链接 → sold_out
        var c2Other = await ClaimCtl(f).ClaimSingleShare(token2, "session-4");
        Assert.Equal(CouponBatchState.SoldOut, J(c2Other.data).GetProperty("view").GetProperty("state").GetString());

        // 顾客归属已建立，且管理员报表可见
        Assert.True(await f.Db.distributorCustomer.AsNoTracking().AnyAsync(dc => dc.member_id == CoachFixture.StudentA));
        var report = J((await Admin(f).GetDistributionSummary("session-1", f.CoachId)).data);
        Assert.Single(report.GetProperty("coupons").EnumerateArray());
        Assert.Equal(3, report.GetProperty("coupons")[0].GetProperty("claimed").GetInt32());
    }

    [Fact]
    public async Task Admin_Revoke_Batch_Invalidates_Pending_Shares_And_Keeps_Claimed_Tickets()
    {
        await using var f = await CoachFixture.Create();
        await SetupIntroducersAsync(f);

        var rel = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 16, 3, "", "req-rev-1"));
        int batchId = J(rel.data).GetProperty("batches")[0].GetProperty("batchId").GetInt32();

        var sClaimed = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"));
        var sPending = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "qr"));
        string tokClaimed = J(sClaimed.data).GetProperty("sharePath").GetString()!.Split("s=")[1];
        string tokPending = J(sPending.data).GetProperty("sharePath").GetString()!.Split("s=")[1];
        int pendingShareId = J(sPending.data).GetProperty("shareId").GetInt32();

        // 第 1 张被顾客领走
        var claimRes = await ClaimCtl(f).ClaimSingleShare(tokClaimed, "session-3");
        string claimedCode = J(claimRes.data).GetProperty("view").GetProperty("code").GetString()!;

        // 管理员撤销停用批次
        var rev = await Admin(f).RevokeCouponQuotaBatch("session-1", new(batchId));
        Assert.Equal(0, rev.code);
        Assert.Equal(1, J(rev.data).GetProperty("invalidatedPending").GetInt32());

        // 分销商不能继续从该批次发券，也不能取待领分享的二维码
        Assert.Equal(1, (await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"))).code);
        Assert.Null(await new CoachCouponQuotaService(f.NewContext(), f.Config).OwnShareAsync(f.CoachId, pendingShareId, DateTime.Now));

        // 已发出未领取的分享一并失效
        var pendingView = J((await ClaimCtl(f).GetSingleShare(tokPending, "session-4")).data).GetProperty("view");
        Assert.Equal(CouponBatchState.Invalid, pendingView.GetProperty("state").GetString());
        var pendingClaim = J((await ClaimCtl(f).ClaimSingleShare(tokPending, "session-4")).data).GetProperty("view");
        Assert.Equal(CouponBatchState.Invalid, pendingClaim.GetProperty("state").GetString());

        // 已领到手的券继续有效
        Ticket? ticket = await f.Db.ticket.AsNoTracking().FirstOrDefaultAsync(t => t.code == claimedCode);
        Assert.NotNull(ticket);
        Assert.Equal(1, ticket!.valid);
    }

    [Fact]
    public async Task Concurrent_Claims_On_Same_Single_Share_Only_Generate_One_Ticket()
    {
        await using var f = await CoachFixture.Create();
        await SetupIntroducersAsync(f);

        var rel = await Admin(f).ReleaseCouponQuota("session-1", new(new() { f.CoachId }, 16, 1, "", "req-conc-1"));
        int batchId = J(rel.data).GetProperty("batches")[0].GetProperty("batchId").GetInt32();
        var s1 = await Dist(f).CreateMyCouponShare("session-2", new(batchId, "card"));
        string token = J(s1.data).GetProperty("sharePath").GetString()!.Split("s=")[1];

        var t1 = ClaimCtl(f).ClaimSingleShare(token, "session-3");
        var t2 = ClaimCtl(f).ClaimSingleShare(token, "session-4");
        var results = await Task.WhenAll(t1, t2);
        var states = results.Select(r => J(r.data).GetProperty("view").GetProperty("state").GetString()).ToList();

        Assert.Single(states, s => s == CouponBatchState.ClaimedByMe);
        Assert.Single(states, s => s == CouponBatchState.SoldOut);
        Assert.Equal(1, await f.Db.ticket.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Retired_Http_Endpoints_Are_Disabled()
    {
        await using var f = await CoachFixture.Create();
        await SetupIntroducersAsync(f);

        Assert.Equal(1, (await Admin(f).GrantCoupons("session-1", new(new() { f.CoachId }, 16, 1, "g1"))).code);
        Assert.Equal(1, (await Admin(f).SetCouponFloors("session-1", new(f.CoachId, new()))).code);
        Assert.Equal(1, (await Dist(f).MakeMyCoupons("session-2", new("万龙服务中心", "单项", "fixed", 80, 1, "m1"))).code);
        Assert.Equal(1, (await Dist(f).CreateMyCouponBatch("session-2", new("测试", new(), 1, "b1"))).code);
        Assert.Equal(1, (await Dist(f).DeleteMyCouponBatch("session-2", new(1))).code);
    }

    [Fact]
    public async Task ListCouponTemplates_Returns_Rules_And_Validity_For_Valid_NonHidden_Templates()
    {
        await using var f = await CoachFixture.Create();
        f.Db.ticketTemplate.Add(new TicketTemplate { id = 301, name = "隐藏券", memo = "m", type = "养护券", biz_type = "养护", hide = 1, valid = 1 });
        f.Db.productTicketTemplate.Add(new ProductTicketTemplate { ticket_template_id = 16, product_id = 200, fixed_price = 68, valid = true, create_date = DateTime.Now });
        f.Db.productTicketTemplate.Add(new ProductTicketTemplate { ticket_template_id = 12, product_id = 201, discount_rate = 0.8, valid = true, create_date = DateTime.Now });
        await f.Db.SaveChangesAsync();

        var res = await Admin(f).ListCouponTemplates("session-1");
        Assert.Equal(0, res.code);
        var templates = J(res.data).GetProperty("templates").EnumerateArray().ToList();
        Assert.DoesNotContain(templates, t => t.GetProperty("id").GetInt32() == 301);

        var tpl16 = templates.First(t => t.GetProperty("id").GetInt32() == 16);
        Assert.Equal("永久有效", tpl16.GetProperty("validityText").GetString());
        var rules16 = tpl16.GetProperty("rules").EnumerateArray().ToList();
        Assert.Single(rules16);
        Assert.Contains("万龙服务中心 · 单项：一口价 ¥68", rules16[0].GetProperty("summary").GetString());

        var tpl12 = templates.First(t => t.GetProperty("id").GetInt32() == 12);
        var rules12 = tpl12.GetProperty("rules").EnumerateArray().ToList();
        Assert.Single(rules12);
        Assert.Contains("8 折", rules12[0].GetProperty("summary").GetString());
    }
}
