using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Storage;
using SnowmeetApi.Services.Tickets;

namespace SnowmeetApi.Services.CoachPlatform;

public sealed class SingleCouponShareView
{
    public string state { get; set; } = CouponBatchState.Invalid;
    public string message { get; set; } = "";
    public string name { get; set; } = "";
    public string memo { get; set; } = "";
    public string distributorName { get; set; } = "";
    public int total { get; set; } = 1;
    public int remaining { get; set; }
    public DateTime? validUntil { get; set; }
    public string validityText { get; set; } = "";
    public string? code { get; set; }
    public bool isSingleShare { get; set; } = true;
}

/// <summary>
/// 分销商优惠券额度批次与单张延迟生成服务（用户 2026-12-13）：
/// - 管理员按「有效且非隐藏的优惠券模板」给分销商释放额度批次（不提前生成券）；
/// - 管理员可撤销/停用批次：停用后不能再新发，已发出未领取的分享一并失效，已领到手的券继续有效；
/// - 分销商每次发一张（小程序卡片或二维码）占 1 个名额，未领可撤回退回名额；
/// - 顾客点开领取时才真正生成 ticket/card，且取消每日/每批次领取限制。
/// </summary>
public sealed class CoachCouponQuotaService(ApplicationDBContext db, IConfiguration config, string? publicBaseUrl = null)
{
    public const int MaxReleaseCoaches = 100;
    public const int MaxReleasePerCoach = 500;
    public const int MaxReleaseTotal = 10000;
    public const string Channel = "分销商批次发放";
    public const string ClaimPage = "/pages/coach/coupon_claim/coupon_claim";

    private static readonly Regex TokenPattern = new("^[0-9a-zA-Z]{8,32}$", RegexOptions.Compiled);

    public static string SharePath(string token) => ClaimPage + "?s=" + token;

    public static string ValidityText(TicketTemplate? tpl, DateTime now)
    {
        if (tpl == null) return "";
        if (tpl.expire_date != null) return "有效期至 " + tpl.expire_date.Value.ToString("yyyy-MM-dd");
        if (tpl.available_days != null && tpl.available_days > 0) return "领取后 " + tpl.available_days + " 天有效";
        return "长期有效";
    }

    private static bool IsTemplateExpired(TicketTemplate? tpl, DateTime now) =>
        tpl?.expire_date != null && tpl.expire_date.Value.Date < now.Date;

    // ---------- 管理员：释放批次 / 列表 / 撤销停用 ----------

    public async Task<object> ReleaseAsync(Staff op, List<int>? coachIds, int templateId, int countEach, string? memo, string? requestId, DateTime now)
    {
        List<int> ids = (coachIds ?? new()).Where(id => id > 0).Distinct().ToList();
        string req = (requestId ?? "").Trim();
        string cleanMemo = (memo ?? "").Trim();
        if (ids.Count == 0) throw new CoachException("请选择要释放额度的分销商");
        if (ids.Count > MaxReleaseCoaches) throw new CoachException("一次最多给 " + MaxReleaseCoaches + " 位分销商释放额度");
        if (countEach < 1 || countEach > MaxReleasePerCoach) throw new CoachException("每位分销商可释放 1～" + MaxReleasePerCoach + " 张");
        if (ids.Count * countEach > MaxReleaseTotal) throw new CoachException("单次释放合计不能超过 " + MaxReleaseTotal + " 张");
        if (req.Length == 0 || req.Length > 60) throw new CoachException("缺少请求编号，请重新提交");
        if (cleanMemo.Length > 200) throw new CoachException("批次备注最多 200 字");

        TicketTemplate? tpl = await db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(t => t.id == templateId && t.valid == 1 && t.hide == 0);
        if (tpl == null) throw new CoachException("只能选择有效且非隐藏的优惠券模板");
        if (IsTemplateExpired(tpl, now)) throw new CoachException("该优惠券模板已过期，不能释放");

        return await MiniTicketTransaction.Run(db, async () =>
        {
            List<Models.Coach> coaches = await db.coach.AsNoTracking().Where(c => ids.Contains(c.id) && c.valid == 1).ToListAsync();
            if (coaches.Count != ids.Count) throw new CoachException("所选分销商里有已停用或不存在的，请刷新后重试");
            foreach (Models.Coach coach in coaches)
                if (!await DistributorAccess.CanIssueAsync(db, coach)) throw new CoachException("分销商「" + coach.display_name + "」身份存在冲突或已停用");

            Dictionary<int, CoachCouponQuotaBatch> existingByCoach = (await db.coachCouponQuotaBatch.AsNoTracking()
                .Where(b => ids.Contains(b.coach_id) && b.request_id == req).ToListAsync())
                .ToDictionary(b => b.coach_id);

            int released = 0, skipped = 0;
            var batchSummaries = new List<object>();
            foreach (Models.Coach coach in coaches)
            {
                if (existingByCoach.TryGetValue(coach.id, out CoachCouponQuotaBatch? existing))
                {
                    skipped++;
                    batchSummaries.Add(new
                    {
                        batchId = existing.id, coachId = coach.id, coachName = coach.display_name,
                        templateId = existing.template_id, templateName = (tpl.name ?? "").Trim(),
                        totalCount = existing.total_count, repeated = true,
                    });
                    continue;
                }
                var batch = new CoachCouponQuotaBatch
                {
                    coach_id = coach.id, template_id = tpl.id, total_count = countEach,
                    issued_count = 0, claimed_count = 0, request_id = req, staff_id = op.id,
                    memo = cleanMemo, status = CoachCouponQuotaBatch.StatusActive, create_date = now,
                };
                db.coachCouponQuotaBatch.Add(batch);
                await db.SaveChangesAsync();
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
                    "coach_coupon_quota_batch", "quota_batch", batch.id, "管理员释放分销商优惠券批次",
                    coach.member_id, op.id, null, (tpl.name ?? "").Trim() + " × " + countEach, coach.display_name));
                await db.SaveChangesAsync();
                released++;
                batchSummaries.Add(new
                {
                    batchId = batch.id, coachId = coach.id, coachName = coach.display_name,
                    templateId = tpl.id, templateName = (tpl.name ?? "").Trim(),
                    totalCount = countEach, repeated = false,
                });
            }
            return (object)new { released, skipped, totalCount = released * countEach, batches = batchSummaries };
        });
    }

    public async Task<object> ListAdminBatchesAsync(int coachId, DateTime now)
    {
        Models.Coach? coach = await db.coach.AsNoTracking().FirstOrDefaultAsync(c => c.id == coachId);
        if (coach == null) throw new CoachException("没有找到这位分销商");
        List<CoachCouponQuotaBatch> batches = await db.coachCouponQuotaBatch.AsNoTracking()
            .Where(b => b.coach_id == coachId).OrderByDescending(b => b.create_date).ThenByDescending(b => b.id).ToListAsync();
        if (batches.Count == 0) return new { batches = new List<object>() };

        List<int> templateIds = batches.Select(b => b.template_id).Distinct().ToList();
        Dictionary<int, TicketTemplate> templates = await db.ticketTemplate.AsNoTracking()
            .Where(t => templateIds.Contains(t.id)).ToDictionaryAsync(t => t.id);

        List<int> staffIds = batches.Select(b => b.staff_id).Concat(batches.Where(b => b.revoked_by_staff_id != null).Select(b => b.revoked_by_staff_id!.Value)).Distinct().ToList();
        Dictionary<int, string> staffNames = staffIds.Count == 0 ? new()
            : await db.staff.AsNoTracking().Where(s => staffIds.Contains(s.id)).ToDictionaryAsync(s => s.id, s => (s.name ?? "").Trim());

        List<int> batchIds = batches.Select(b => b.id).ToList();
        var claimedShares = await db.coachCouponShare.AsNoTracking()
            .Where(s => batchIds.Contains(s.quota_batch_id) && s.status == CoachCouponShare.StatusClaimed && s.ticket_code != null)
            .Select(s => new { s.quota_batch_id, s.ticket_code }).ToListAsync();
        List<string> codes = claimedShares.Select(s => s.ticket_code!).Distinct().ToList();
        HashSet<string> usedCodes = codes.Count == 0 ? new()
            : (await db.ticket.AsNoTracking().Where(t => codes.Contains(t.code) && t.used == 1).Select(t => t.code).ToListAsync()).ToHashSet();

        return new
        {
            batches = batches.Select(b =>
            {
                templates.TryGetValue(b.template_id, out TicketTemplate? tpl);
                int usedCount = claimedShares.Count(s => s.quota_batch_id == b.id && usedCodes.Contains(s.ticket_code!));
                return new
                {
                    id = b.id, templateId = b.template_id,
                    templateName = (tpl?.name ?? "历史模板").Trim(),
                    templateMemo = (tpl?.memo ?? "").Trim(),
                    templateValid = tpl != null && tpl.valid == 1,
                    templateExpired = IsTemplateExpired(tpl, now),
                    validityText = ValidityText(tpl, now),
                    totalCount = b.total_count,
                    issuedCount = b.issued_count,
                    claimedCount = b.claimed_count,
                    pendingCount = Math.Max(0, b.issued_count - b.claimed_count),
                    usedCount,
                    remainingCount = Math.Max(0, b.total_count - b.issued_count),
                    status = b.status,
                    memo = b.memo,
                    staffName = staffNames.TryGetValue(b.staff_id, out string? sn) ? sn : "",
                    revokedByStaffName = b.revoked_by_staff_id != null && staffNames.TryGetValue(b.revoked_by_staff_id.Value, out string? rsn) ? rsn : "",
                    createDate = b.create_date,
                    revokedAt = b.revoked_at,
                    canRevoke = b.status == CoachCouponQuotaBatch.StatusActive,
                };
            }).ToList(),
        };
    }

    public Task<object> RevokeBatchAsync(Staff op, int batchId, DateTime now) => MiniTicketTransaction.Run(db, async () =>
    {
        CoachCouponQuotaBatch batch = await db.coachCouponQuotaBatch.AsTracking().FirstOrDefaultAsync(b => b.id == batchId)
            ?? throw new CoachException("没有找到这个释放批次");
        if (batch.status == CoachCouponQuotaBatch.StatusRevoked)
            return (object)new { id = batchId, alreadyRevoked = true, invalidatedPending = 0 };

        batch.status = CoachCouponQuotaBatch.StatusRevoked;
        batch.revoked_at = now;
        batch.revoked_by_staff_id = op.id;
        batch.update_date = now;
        await db.SaveChangesAsync();

        int invalidatedPending = await db.coachCouponShare.AsNoTracking()
            .CountAsync(s => s.quota_batch_id == batchId && s.status == CoachCouponShare.StatusIssued);
        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
            "coach_coupon_quota_batch", "quota_batch", batch.id, "管理员撤销分销商优惠券批次",
            null, op.id, CoachCouponQuotaBatch.StatusActive, CoachCouponQuotaBatch.StatusRevoked,
            "已领 " + batch.claimed_count + "，作废待领 " + invalidatedPending));
        await db.SaveChangesAsync();
        return (object)new { id = batchId, alreadyRevoked = false, invalidatedPending };
    });

    // ---------- 分销商：查看额度批次 / 发一张（占名额）/ 撤回未领 ----------

    private async Task<string?> BlockedAsync(Models.Coach coach, Introducer intro)
    {
        if (!DistributorMenuRules.HasMenu(intro.type)) return "只有教练、KOL 和机构可以发放优惠券";
        if (coach.valid != 1 || !await DistributorAccess.CanIssueAsync(db, coach)) return "你的分销商身份已停用或存在冲突，不能发放优惠券";
        return null;
    }

    public async Task<object> ListDistributorViewAsync(Models.Coach coach, Introducer intro, DateTime now)
    {
        string? blocked = await BlockedAsync(coach, intro);
        List<CoachCouponQuotaBatch> batches = await db.coachCouponQuotaBatch.AsNoTracking()
            .Where(b => b.coach_id == coach.id)
            .OrderBy(b => b.status == CoachCouponQuotaBatch.StatusActive ? 0 : 1)
            .ThenByDescending(b => b.create_date).ThenByDescending(b => b.id).ToListAsync();
        if (batches.Count == 0) return new { canIssue = blocked == null, reason = blocked ?? "", name = coach.display_name, batches = new List<object>() };

        List<int> templateIds = batches.Select(b => b.template_id).Distinct().ToList();
        Dictionary<int, TicketTemplate> templates = await db.ticketTemplate.AsNoTracking()
            .Where(t => templateIds.Contains(t.id)).ToDictionaryAsync(t => t.id);

        List<int> batchIds = batches.Select(b => b.id).ToList();
        List<CoachCouponShare> shares = await db.coachCouponShare.AsNoTracking()
            .Where(s => batchIds.Contains(s.quota_batch_id) && s.status != CoachCouponShare.StatusRevoked)
            .OrderByDescending(s => s.create_date).ThenByDescending(s => s.id).ToListAsync();

        List<int> memberIds = shares.Where(s => s.member_id != null).Select(s => s.member_id!.Value).Distinct().ToList();
        List<string> codes = shares.Where(s => s.ticket_code != null).Select(s => s.ticket_code!).Distinct().ToList();
        Dictionary<string, int> usedByCode = codes.Count == 0 ? new()
            : (await db.ticket.AsNoTracking().Where(t => codes.Contains(t.code)).Select(t => new { t.code, t.used }).ToListAsync())
                .ToDictionary(t => t.code, t => t.used);
        var people = await new CoachQueryService(db).LoadPeopleAsync(memberIds);
        var profiles = memberIds.Count == 0 ? new()
            : (await db.memberProfile.AsNoTracking().Where(p => memberIds.Contains(p.member_id)).Select(p => new { p.member_id, p.nick_name, p.avatar }).ToListAsync())
                .ToDictionary(p => p.member_id);
        string baseUrl = publicBaseUrl ?? new FileStorageOptions().PublicBaseUrl;

        return new
        {
            canIssue = blocked == null,
            reason = blocked ?? "",
            name = coach.display_name,
            batches = batches.Select(b =>
            {
                templates.TryGetValue(b.template_id, out TicketTemplate? tpl);
                bool tplValid = tpl != null && tpl.valid == 1;
                bool tplExpired = IsTemplateExpired(tpl, now);
                bool batchActive = b.status == CoachCouponQuotaBatch.StatusActive;
                int remaining = Math.Max(0, b.total_count - b.issued_count);
                bool canShare = blocked == null && batchActive && tplValid && !tplExpired && remaining > 0;
                var batchShares = shares.Where(s => s.quota_batch_id == b.id).Select(s =>
                {
                    bool pending = s.status == CoachCouponShare.StatusIssued;
                    bool invalidated = pending && (!batchActive || !tplValid || tplExpired);
                    string? nickName = null, avatarUrl = null, personName = null, phoneTail = null;
                    if (s.member_id != null)
                    {
                        if (profiles.TryGetValue(s.member_id.Value, out var pr))
                        {
                            nickName = string.IsNullOrWhiteSpace(pr.nick_name) ? null : pr.nick_name.Trim();
                            avatarUrl = string.IsNullOrWhiteSpace(pr.avatar) ? null : UploadPaths.PublicUrl(baseUrl, pr.avatar);
                        }
                        if (people.TryGetValue(s.member_id.Value, out var p))
                        {
                            personName = p.name;
                            phoneTail = p.tail;
                        }
                    }
                    return new
                    {
                        id = s.id,
                        status = s.status,
                        channel = s.channel,
                        sharePath = pending && !invalidated ? SharePath(s.token) : null,
                        canReshare = pending && !invalidated,
                        canRevoke = pending,
                        invalidatedByBatch = invalidated,
                        createDate = s.create_date,
                        claimedAt = s.claimed_at,
                        ticketCode = s.ticket_code,
                        used = s.ticket_code != null && usedByCode.TryGetValue(s.ticket_code, out int u) && u == 1,
                        nickName, avatarUrl, name = personName, phoneTail,
                    };
                }).ToList();

                return new
                {
                    id = b.id,
                    templateId = b.template_id,
                    name = (tpl?.name ?? "历史模板").Trim(),
                    memo = (tpl?.memo ?? "").Trim(),
                    batchMemo = b.memo,
                    status = b.status,
                    templateValid = tplValid,
                    templateExpired = tplExpired,
                    validityText = ValidityText(tpl, now),
                    total = b.total_count,
                    issued = b.issued_count,
                    claimed = b.claimed_count,
                    pending = Math.Max(0, b.issued_count - b.claimed_count),
                    remaining,
                    canShare,
                    createDate = b.create_date,
                    revokedAt = b.revoked_at,
                    shares = batchShares,
                };
            }).ToList(),
        };
    }

    public async Task<object> CreateShareAsync(Models.Coach coach, Introducer intro, int quotaBatchId, string? channel, DateTime now)
    {
        string? blocked = await BlockedAsync(coach, intro);
        if (blocked != null) throw new CoachException(blocked, 3);
        string ch = (channel ?? "").Trim().ToLowerInvariant() == CoachCouponShare.ChannelQr
            ? CoachCouponShare.ChannelQr : CoachCouponShare.ChannelCard;

        return await MiniTicketTransaction.Run(db, async () =>
        {
            CoachCouponQuotaBatch batch = await db.coachCouponQuotaBatch.AsNoTracking()
                .FirstOrDefaultAsync(b => b.id == quotaBatchId && b.coach_id == coach.id)
                ?? throw new CoachException("没有找到这个优惠券批次");
            if (batch.status != CoachCouponQuotaBatch.StatusActive) throw new CoachException("这个批次已停用，不能继续发券");
            TicketTemplate? tpl = await db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(t => t.id == batch.template_id && t.valid == 1);
            if (tpl == null) throw new CoachException("优惠券模板已停用，不能继续发券");
            if (IsTemplateExpired(tpl, now)) throw new CoachException("优惠券模板已过期，不能继续发券");

            int rows = await db.coachCouponQuotaBatch
                .Where(b => b.id == quotaBatchId && b.coach_id == coach.id && b.status == CoachCouponQuotaBatch.StatusActive && b.issued_count < b.total_count)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.issued_count, b => b.issued_count + 1).SetProperty(b => b.update_date, (DateTime?)now));
            if (rows != 1) throw new CoachException("这个批次的优惠券额度已发完或已停用");

            var share = new CoachCouponShare
            {
                quota_batch_id = batch.id,
                coach_id = coach.id,
                template_id = batch.template_id,
                token = CoachCardRules.NewToken(),
                channel = ch,
                status = CoachCouponShare.StatusIssued,
                create_date = now,
            };
            db.coachCouponShare.Add(share);
            await db.SaveChangesAsync();
            return (object)new
            {
                shareId = share.id,
                quotaBatchId = batch.id,
                templateId = batch.template_id,
                name = (tpl.name ?? "").Trim(),
                channel = ch,
                sharePath = SharePath(share.token),
                createDate = now,
            };
        });
    }

    public async Task<CoachCouponShare?> OwnShareAsync(int coachId, int shareId, DateTime now)
    {
        CoachCouponShare? share = await db.coachCouponShare.AsNoTracking()
            .FirstOrDefaultAsync(s => s.id == shareId && s.coach_id == coachId && s.status == CoachCouponShare.StatusIssued);
        if (share == null) return null;
        CoachCouponQuotaBatch? batch = await db.coachCouponQuotaBatch.AsNoTracking()
            .FirstOrDefaultAsync(b => b.id == share.quota_batch_id && b.status == CoachCouponQuotaBatch.StatusActive);
        if (batch == null) return null;
        TicketTemplate? tpl = await db.ticketTemplate.AsNoTracking()
            .FirstOrDefaultAsync(t => t.id == share.template_id && t.valid == 1);
        if (tpl == null || IsTemplateExpired(tpl, now)) return null;
        return share;
    }

    public Task<object> RevokeShareAsync(Models.Coach coach, int shareId, DateTime now) => MiniTicketTransaction.Run(db, async () =>
    {
        CoachCouponShare? share = await db.coachCouponShare.AsNoTracking()
            .FirstOrDefaultAsync(s => s.id == shareId && s.coach_id == coach.id);
        if (share == null) throw new CoachException("没有找到这条分享记录");

        int rows = await db.coachCouponShare
            .Where(s => s.id == shareId && s.coach_id == coach.id && s.status == CoachCouponShare.StatusIssued)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.status, CoachCouponShare.StatusRevoked)
                .SetProperty(s => s.revoked_at, (DateTime?)now)
                .SetProperty(s => s.update_date, (DateTime?)now));
        if (rows != 1) throw new CoachException("这条分享已被领取或已撤回，不能撤回");

        await db.coachCouponQuotaBatch
            .Where(b => b.id == share.quota_batch_id && b.issued_count > b.claimed_count)
            .ExecuteUpdateAsync(u => u
                .SetProperty(b => b.issued_count, b => b.issued_count - 1)
                .SetProperty(b => b.update_date, (DateTime?)now));

        return (object)new { shareId, quotaBatchId = share.quota_batch_id };
    });

    // ---------- 顾客：打开单张领取页 / 领取（无每日或每批次限制） ----------

    private static SingleCouponShareView Fail(string state, string message) => new() { state = state, message = message };

    private sealed record ShareContext(SingleCouponShareView View, CoachCouponShare? Share, CoachCouponQuotaBatch? Batch, Models.Coach? Coach, TicketTemplate? Template);

    private async Task<ShareContext> EvaluateSingleAsync(string? token, int? memberId, DateTime now)
    {
        string t = (token ?? "").Trim();
        if (!TokenPattern.IsMatch(t)) return new(Fail(CouponBatchState.Invalid, "这个领取链接无效"), null, null, null, null);
        CoachCouponShare? share = await db.coachCouponShare.AsNoTracking().FirstOrDefaultAsync(s => s.token == t);
        if (share == null || share.status == CoachCouponShare.StatusRevoked)
            return new(Fail(CouponBatchState.Invalid, "这张优惠券已被撤回，不能领取了"), share, null, null, null);

        CoachCouponQuotaBatch? batch = await db.coachCouponQuotaBatch.AsNoTracking().FirstOrDefaultAsync(b => b.id == share.quota_batch_id);
        Models.Coach? coach = await db.coach.AsNoTracking().FirstOrDefaultAsync(c => c.id == share.coach_id);
        TicketTemplate? tpl = await db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(x => x.id == share.template_id);
        string distributor = coach == null ? "" : ((await db.introducer.AsNoTracking()
            .Where(i => i.coach_id == coach.id && i.valid == 1).Select(i => i.name).FirstOrDefaultAsync())?.Trim() ?? coach.display_name);

        var view = new SingleCouponShareView
        {
            name = (tpl?.name ?? "").Trim(),
            memo = (tpl?.memo ?? "").Trim(),
            distributorName = distributor,
            total = 1,
            remaining = share.status == CoachCouponShare.StatusIssued ? 1 : 0,
            validUntil = tpl?.expire_date,
            validityText = ValidityText(tpl, now),
            isSingleShare = true,
        };
        ShareContext Done(string state, string message) { view.state = state; view.message = message; return new(view, share, batch, coach, tpl); }

        if (share.status == CoachCouponShare.StatusClaimed)
        {
            if (memberId != null && share.member_id == memberId)
            {
                view.code = share.ticket_code;
                if (!string.IsNullOrEmpty(share.ticket_code))
                {
                    Ticket? ticket = await db.ticket.AsNoTracking().FirstOrDefaultAsync(tk => tk.code == share.ticket_code);
                    if (ticket != null) view.validUntil = ticket.expire_date;
                }
                return Done(CouponBatchState.ClaimedByMe, "你已经领过这张优惠券了");
            }
            return Done(CouponBatchState.SoldOut, "这张优惠券已经被别人领走了");
        }

        if (batch == null || batch.status != CoachCouponQuotaBatch.StatusActive)
            return Done(CouponBatchState.Invalid, "这批优惠券已停用，无法领取");
        if (coach == null || coach.valid != 1 || !await DistributorAccess.CanIssueAsync(db, coach))
            return Done(CouponBatchState.Invalid, "这批优惠券已经不能领取了");
        if (tpl == null || tpl.valid != 1)
            return Done(CouponBatchState.Invalid, "这批优惠券已经不能领取了");
        if (IsTemplateExpired(tpl, now))
            return Done(CouponBatchState.Expired, "这张优惠券已经过期了");
        if (memberId != null && memberId == coach.member_id)
            return Done(CouponBatchState.Self, "这是你自己发出的优惠券，转发给顾客即可，本人不能领取");

        view.state = CouponBatchState.Claimable;
        view.message = "";
        return new(view, share, batch, coach, tpl);
    }

    public async Task<SingleCouponShareView> GetSingleShareAsync(string? token, int? memberId, DateTime now) =>
        (await EvaluateSingleAsync(token, memberId, now)).View;

    public Task<SingleCouponShareView> ClaimSingleShareAsync(string? token, Member member, string openId, DateTime now) => MiniTicketTransaction.Run(db, async () =>
    {
        openId = (openId ?? "").Trim();
        ShareContext ctx = await EvaluateSingleAsync(token, member.id, now);
        if (ctx.View.state != CouponBatchState.Claimable) return ctx.View;

        CoachCouponShare share = ctx.Share!;
        CoachCouponQuotaBatch batch = ctx.Batch!;
        Models.Coach coach = ctx.Coach!;
        TicketTemplate tpl = ctx.Template!;

        string code = await new CoachCouponMakerService(db, config).NewCodeAsync();
        string memberOpenId = openId != "" ? openId : (await db.memberSocialAccount.AsNoTracking()
            .Where(m => m.member_id == member.id && m.valid == 1 && m.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID)
            .OrderByDescending(m => m.id).Select(m => m.num).FirstOrDefaultAsync()) ?? "";

        int shareRows = await db.coachCouponShare
            .Where(s => s.id == share.id && s.status == CoachCouponShare.StatusIssued)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.status, CoachCouponShare.StatusClaimed)
                .SetProperty(s => s.member_id, (int?)member.id)
                .SetProperty(s => s.open_id, memberOpenId)
                .SetProperty(s => s.ticket_code, code)
                .SetProperty(s => s.claimed_at, (DateTime?)now)
                .SetProperty(s => s.update_date, (DateTime?)now));
        if (shareRows != 1) return Fail(CouponBatchState.SoldOut, "这张优惠券已经被别人领走了");

        int batchRows = await db.coachCouponQuotaBatch
            .Where(b => b.id == batch.id && b.status == CoachCouponQuotaBatch.StatusActive && b.claimed_count < b.issued_count)
            .ExecuteUpdateAsync(u => u
                .SetProperty(b => b.claimed_count, b => b.claimed_count + 1)
                .SetProperty(b => b.update_date, (DateTime?)now));
        if (batchRows != 1) throw new CoachException("这批优惠券已停用，无法领取");

        DateTime expire = TicketTemplateRules.ResolveTicketExpireDate(tpl, now);
        db.card.Add(new Card { card_no = code, is_ticket = 1, type = "", create_date = now });
        db.ticket.Add(new Ticket
        {
            code = code,
            template_id = tpl.id,
            name = (tpl.name ?? "").Trim(),
            memo = (tpl.memo ?? "").Trim(),
            member_id = member.id,
            open_id = memberOpenId,
            start_date = now,
            expire_date = expire,
            used = 0,
            is_active = 1,
            valid = 1,
            shared = 0,
            printed = 0,
            channel = Channel,
            staff_id = batch.staff_id,
            create_memo = "分销商批次#" + batch.id + "领取",
            miniapp_recept_path = (tpl.miniapp_recept_path ?? "").Trim(),
            create_date = now,
            accepted_time = now,
        });
        db.coachCouponGrant.Add(new CoachCouponGrant
        {
            coach_id = coach.id,
            ticket_code = code,
            template_id = tpl.id,
            grant_key = "qshare-" + share.id,
            staff_id = batch.staff_id,
            create_date = now,
        });

        string? coachOpenId = await db.memberSocialAccount.AsNoTracking()
            .Where(m => m.member_id == coach.member_id && m.valid == 1 && m.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID)
            .OrderByDescending(m => m.id).Select(m => m.num).FirstOrDefaultAsync();
        if (!string.IsNullOrEmpty(coachOpenId) && !string.IsNullOrEmpty(memberOpenId) && coachOpenId != memberOpenId)
            db.ticketLog.Add(new TicketLog { code = code, sender_open_id = coachOpenId, accepter_open_id = memberOpenId, memo = "领取分销商发放的优惠券", transact_time = now });

        await db.SaveChangesAsync();
        await new DistributorCustomerService(db).TryOnTicketAcceptedAsync(code, coach.member_id, member.id, now);

        SingleCouponShareView view = ctx.View;
        view.state = CouponBatchState.ClaimedByMe;
        view.message = "";
        view.code = code;
        view.remaining = 0;
        view.validUntil = expire;
        return view;
    });
}
