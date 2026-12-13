using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.CoachPlatform;
using SnowmeetApi.Services.StaffAccounts;

namespace SnowmeetApi.Controllers.CoachPlatform;

// 管理员后台「教练管理」（小程序 pages/coach/admin）。只对系统管理员（title_level ≥ 300）开放。
[ApiController]
[Route("api/[controller]/[action]")]
public sealed class CoachAdminController(ApplicationDBContext db, IConfiguration config) : CoachApiBase(db)
{
    private readonly CoachAdminService _admin = new(db, config);
    private readonly CoachQueryService _query = new(db, SnowmeetApi.Services.Storage.FileStorageOptions.From(config).PublicBaseUrl);
    private readonly CoachCardService _cards = new(db, config);

    public sealed record AddCoachInput(int? memberId, string? cell, string? name);
    public sealed record UpdateCoachInput(int coachId, string? name, bool? valid);
    public sealed record SetPricingInput(int coachId, List<CarePriceInput>? care, double? rental_rate);
    public sealed record SetFloorsInput(int coachId, List<CareFloorInput>? care, double? rental_min_rate);
    public sealed record SetCouponFloorsInput(int coachId, List<CouponFloorInput>? care);
    public sealed record CardIdInput(int cardId);
    public sealed record GrantInput(List<int>? coachIds, int templateId, int countEach, string? requestId);
    public sealed record ReleaseQuotaInput(List<int>? coachIds, int templateId, int countEach, string? memo, string? requestId);
    public sealed record RevokeQuotaBatchInput(int batchId);

    private async Task<ApiResult<object>> AsAdmin(string? sessionKey, Func<Staff, Task<object?>> action)
    {
        if (await SessionAsync(sessionKey) == null) return Result(2, "登录已失效，请重新进入小程序");
        Staff? op = await new StaffController(Db).GetStaffBySessionKey(sessionKey!);
        if (!StaffAccountRules.IsAdmin(op)) return Result(3, "只有系统管理员可以管理教练");
        return await Run(() => action(op!));
    }

    private async Task<object> CoachViewAsync(Models.Coach c)
    {
        List<CoachCarePrice> prices = await _admin.GetCarePricesAsync(c.id);
        object counts = await _query.CardCountsAsync(c.id);
        string? tail = await PhoneTailAsync(c.member_id);
        string? introducerType = await Db.introducer.AsNoTracking().Where(i => i.coach_id == c.id && i.valid == 1).Select(i => i.type).FirstOrDefaultAsync();
        return new
        {
            id = c.id, memberId = c.member_id, name = c.display_name, valid = c.valid == 1, phoneTail = tail, introducerType,
            rentalRate = c.rental_rate, carePrices = prices.Select(p => new { p.shop, p.tier, p.mode, p.value }), cards = counts,
        };
    }

    private async Task<string> PhoneTailAsync(int memberId)
    {
        string? cell = await Db.memberSocialAccount.AsNoTracking().Where(a => a.member_id == memberId && a.valid == 1 && a.type == MemberSocialAccount.TYPE_CELL)
            .OrderByDescending(a => a.id).Select(a => a.num).FirstOrDefaultAsync();
        return CoachCardRules.PhoneTail(cell);
    }

    [HttpGet]
    public Task<ApiResult<object>> ListCoaches(string sessionKey) => AsAdmin(sessionKey, async _ =>
    {
        List<Models.Coach> coaches = await Db.coach.AsNoTracking().OrderByDescending(c => c.valid).ThenBy(c => c.id).ToListAsync();
        List<object> rows = new();
        int issued = 0, claimed = 0; double consumption = 0;
        foreach (Models.Coach c in coaches)
        {
            var (students, amount) = await _query.SummaryAsync(c.id);
            object view = await CoachViewAsync(c);
            var counts = (dynamic)((dynamic)view).cards;
            issued += (int)counts.total; claimed += (int)counts.claimed; consumption += amount;
            int grants = await Db.coachCouponGrant.AsNoTracking().CountAsync(g => g.coach_id == c.id);
            rows.Add(new { coach = view, students, seasonAmount = amount, couponsGranted = grants });
        }
        return new { stats = new { coaches = coaches.Count(c => c.valid == 1), cardsIssued = issued, cardsClaimed = claimed, consumption = CoachCardRules.Money(consumption) }, coaches = rows };
    });

    [HttpGet]
    public Task<ApiResult<object>> GetCoach(string sessionKey, int id) => AsAdmin(sessionKey, async _ =>
    {
        Models.Coach c = await Db.coach.AsNoTracking().FirstOrDefaultAsync(x => x.id == id) ?? throw new CoachException("没有找到这位教练");
        return await CoachViewAsync(c);
    });

    [HttpGet]
    public Task<ApiResult<object>> LookupMember(string sessionKey, string cell) => AsAdmin(sessionKey, async _ => await _admin.LookupMemberAsync(cell));

    [HttpPost]
    public Task<ApiResult<object>> AddCoach(string sessionKey, [FromBody] AddCoachInput input) => AsAdmin(sessionKey, async op =>
    {
        Models.Coach c = await _admin.AddCoachAsync(op, input.memberId, input.cell, input.name);
        return await CoachViewAsync(c);
    });

    [HttpPost]
    public Task<ApiResult<object>> UpdateCoach(string sessionKey, [FromBody] UpdateCoachInput input) => AsAdmin(sessionKey, async _ =>
    {
        Models.Coach c = await _admin.UpdateCoachAsync(input.coachId, input.name, input.valid);
        return await CoachViewAsync(c);
    });

    [HttpPost]
    public Task<ApiResult<object>> SetCoachPricing(string sessionKey, [FromBody] SetPricingInput input) => AsAdmin(sessionKey, async _ =>
    {
        Models.Coach c = await _admin.SetPricingAsync(input.coachId, new PricingInput(input.care, input.rental_rate));
        return await CoachViewAsync(c);
    });

    /// <summary>优惠券底价（原来的「价格设置」）：限制这位分销商自己生成的单张优惠券不能低于多少钱、多少折扣、减免不能超过多少。三种方式各自可空，空 = 没开放，分销商界面不显示。</summary>
    [HttpGet]
    public Task<ApiResult<object>> GetCouponFloors(string sessionKey, int coachId) =>
        AsAdmin(sessionKey, async _ => await new CoachFloorService(Db, config).GetCouponFloorViewAsync(coachId));

    [HttpPost]
    public Task<ApiResult<object>> SetCouponFloors(string sessionKey, [FromBody] SetCouponFloorsInput input) =>
        AsAdmin(sessionKey, _ => throw new CoachException("优惠券底价功能已停用，请改用管理员按模板释放优惠券批次"));

    /// <summary>机构自己制作会员卡时的底价（下限）：养护每店×单项/双项 + 租赁。没设的格子机构不能设优惠。</summary>
    [HttpGet]
    public Task<ApiResult<object>> GetCoachFloors(string sessionKey, int coachId) =>
        AsAdmin(sessionKey, async _ => await new CoachFloorService(Db, config).GetFloorViewAsync(coachId));

    [HttpPost]
    public Task<ApiResult<object>> SetCoachFloors(string sessionKey, [FromBody] SetFloorsInput input) => AsAdmin(sessionKey, async op =>
    {
        var svc = new CoachFloorService(Db, config);
        await svc.SetFloorsAsync(input.coachId, new FloorInput(input.care, input.rental_min_rate), op);
        return await svc.GetFloorViewAsync(input.coachId);
    });

    [HttpGet]
    public Task<ApiResult<object>> ListCoachCards(string sessionKey, int coachId, string? status = null) =>
        AsAdmin(sessionKey, async _ => new { counts = await _query.CardCountsAsync(coachId), cards = await _query.ListCardsAsync(coachId, status) });

    [HttpGet]
    public Task<ApiResult<object>> GetDistributionSummary(string sessionKey, int coachId) =>
        AsAdmin(sessionKey, async _ => await new CoachDistributionReportService(Db).SummaryAsync(coachId, DateTime.Now));

    [HttpGet]
    public Task<ApiResult<object>> GetDistributionRecipients(string sessionKey, int coachId, string kind, int templateId, int page = 1, int pageSize = 20) =>
        AsAdmin(sessionKey, async _ => await new CoachDistributionReportService(Db).RecipientsAsync(coachId, kind, templateId, page, pageSize, DateTime.Now));

    [HttpPost]
    public Task<ApiResult<object>> RevokeCard(string sessionKey, [FromBody] CardIdInput input) =>
        AsAdmin(sessionKey, async _ => { await _cards.RevokeAsync(input.cardId, null, DateTime.Now); return new { cardId = input.cardId }; });

    [HttpGet]
    public Task<ApiResult<object>> ListCouponTemplates(string sessionKey) => AsAdmin(sessionKey, async _ =>
    {
        List<TicketTemplate> templates = await Db.ticketTemplate.AsNoTracking()
            .Where(t => t.valid == 1 && t.hide == 0)
            .OrderBy(t => t.id)
            .ToListAsync();
        List<int> templateIds = templates.Select(t => t.id).ToList();
        List<ProductTicketTemplate> allRules = templateIds.Count == 0 ? new()
            : await Db.productTicketTemplate.AsNoTracking()
                .Where(p => templateIds.Contains(p.ticket_template_id) && p.valid)
                .OrderBy(p => p.product_id).ToListAsync();
        List<int> productIds = allRules.Where(r => r.product_id > 0).Select(r => r.product_id).Distinct().ToList();
        Dictionary<int, Product> productById = productIds.Count == 0 ? new()
            : await Db.product.AsNoTracking().Where(p => productIds.Contains(p.id)).ToDictionaryAsync(p => p.id);
        List<int> shopIds = productById.Values.Where(p => p.shop_id != null).Select(p => p.shop_id!.Value).Distinct().ToList();
        Dictionary<int, string> shopById = shopIds.Count == 0 ? new()
            : await Db.shop.AsNoTracking().Where(s => shopIds.Contains(s.id)).ToDictionaryAsync(s => s.id, s => (s.name ?? "").Trim());

        static string FormatDiscount(ProductTicketTemplate r)
        {
            if (r.fixed_price != null)
                return r.fixed_price.Value == 0 ? "免费（一口价 ¥0）" : "一口价 ¥" + Math.Round(r.fixed_price.Value, 2).ToString("0.##");
            if (r.discount_rate != null)
                return Math.Round(r.discount_rate.Value * 10, 2).ToString("0.##") + " 折";
            if (r.discount_amount != null)
                return "立减 ¥" + Math.Round(r.discount_amount.Value, 2).ToString("0.##");
            return "未设优惠";
        }

        return new
        {
            templates = templates.Select(t =>
            {
                var rules = allRules.Where(r => r.ticket_template_id == t.id).Select(r =>
                {
                    string discountText = FormatDiscount(r);
                    if (r.product_id == 0)
                    {
                        return new { productId = 0, shop = "", productName = "全部商品", discountText, summary = "全部商品：" + discountText };
                    }
                    productById.TryGetValue(r.product_id, out Product? pr);
                    string shopName = pr != null && pr.shop_id != null && shopById.TryGetValue(pr.shop_id.Value, out string? sn) ? sn : "";
                    string productName = pr != null ? (pr.name ?? "").Trim() : "商品 #" + r.product_id;
                    string summary = (shopName != "" ? shopName + " · " : "") + productName + "：" + discountText;
                    return new { productId = r.product_id, shop = shopName, productName, discountText, summary };
                }).ToList();

                return new
                {
                    t.id,
                    t.name,
                    t.memo,
                    t.biz_type,
                    bizTypeText = string.IsNullOrWhiteSpace(t.biz_type) ? "未设业务类型" : t.biz_type.Trim(),
                    t.expire_date,
                    t.available_days,
                    validityText = TicketTemplateRules.DescribeValidity(t),
                    rules,
                };
            }).ToList(),
        };
    });

    [HttpPost]
    public Task<ApiResult<object>> GrantCoupons(string sessionKey, [FromBody] GrantInput input) =>
        AsAdmin(sessionKey, _ => throw new CoachException("直接向分销商发券功能已停用，请改用「释放优惠券额度」按批次分配"));

    [HttpPost]
    public Task<ApiResult<object>> ReleaseCouponQuota(string sessionKey, [FromBody] ReleaseQuotaInput input) =>
        AsAdmin(sessionKey, async op => await new CoachCouponQuotaService(Db, config).ReleaseAsync(op, input.coachIds, input.templateId, input.countEach, input.memo, input.requestId, DateTime.Now));

    [HttpGet]
    public Task<ApiResult<object>> ListCouponQuotaBatches(string sessionKey, int coachId) =>
        AsAdmin(sessionKey, async _ => await new CoachCouponQuotaService(Db, config).ListAdminBatchesAsync(coachId, DateTime.Now));

    [HttpPost]
    public Task<ApiResult<object>> RevokeCouponQuotaBatch(string sessionKey, [FromBody] RevokeQuotaBatchInput input) =>
        AsAdmin(sessionKey, async op => await new CoachCouponQuotaService(Db, config).RevokeBatchAsync(op, input.batchId, DateTime.Now));
}
