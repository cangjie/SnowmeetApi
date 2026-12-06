using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>顾客扫码并验证手机号后，按消费记录补发一张老顾客券。</summary>
public sealed class ReceptOldCustomerCouponService(ApplicationDBContext db)
{
    private const int TemplateId = 16;
    private const string MarkerField = "recept_coupon_check";

    public async Task EnsureAsync(int checkinId)
    {
        var initial = await db.scanQrCode.AsNoTracking().FirstOrDefaultAsync(s => s.id == checkinId);
        if (!IsVerifiedScan(initial)) return;
        var memberId = initial!.scaner_member_id!.Value;
        if (await db.coreDataModLog.AsNoTracking().AnyAsync(l => l.table_name == "scan_qrcode"
            && l.field_name == MarkerField && l.key_value == checkinId && l.member_id == memberId)) return;
        await using var tx = await db.Database.BeginTransactionAsync();
        // 两个接待码同时扫到同一会员时，检查券包与发券必须串行。
        await CareCardSaleService.LockAsync(db, "recept-old-coupon:" + memberId);
        var scan = await db.scanQrCode.AsNoTracking().FirstOrDefaultAsync(s => s.id == checkinId);
        if (!IsVerifiedScan(scan) || scan!.scaner_member_id != memberId) return;
        bool checkedAlready = await db.coreDataModLog.AsNoTracking().AnyAsync(l => l.table_name == "scan_qrcode"
            && l.field_name == MarkerField && l.key_value == checkinId && l.member_id == memberId);
        if (checkedAlready) { await tx.CommitAsync(); return; }

        var now = DateTime.Now;
        var today = now.Date;
        var tomorrow = today.AddDays(1);
        string outcome = "无消费记录";
        if (await MemberConsumption.HasPaidOrderAsync(db, memberId))
        {
            bool available = await db.ticket.AsNoTracking().AnyAsync(t => t.member_id == memberId && t.template_id == TemplateId
                && t.valid == 1 && t.used == 0 && t.shared != 1 && t.is_active == 1
                && (t.start_date == null || t.start_date < tomorrow) && (t.expire_date == null || t.expire_date >= today));
            outcome = "已有可用券";
            if (!available)
            {
                var template = await db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(t => t.id == TemplateId && t.valid == 1);
                if (template == null || string.IsNullOrWhiteSpace(template.name) || (template.biz_type ?? "").Trim() != "养护")
                    throw new InvalidOperationException("老顾客券模板不可用");
                var expiry = TicketTemplateRules.ResolveTicketExpireDate(template, now);
                if (expiry < today) throw new InvalidOperationException("老顾客券模板已过期");
                string? code = null;
                for (int i = 0; i < 100; i++)
                {
                    var candidate = Util.GetRandomCode(9);
                    if (!await db.ticket.AnyAsync(t => t.code == candidate) && !await db.card.AnyAsync(c => c.card_no == candidate))
                    { code = candidate; break; }
                }
                if (code == null) throw new InvalidOperationException("优惠券编号生成失败");
                db.ticket.Add(new Ticket {
                    code = code, template_id = TemplateId, name = template.name.Trim(), memo = (template.memo ?? "").Trim(),
                    member_id = memberId, staff_id = scan.staff_id, open_id = (scan.scaner_openid ?? "").Trim(),
                    biz_type = "养护", channel = "扫码接待", create_memo = "扫码接待自动补发老顾客券",
                    miniapp_recept_path = (template.miniapp_recept_path ?? "").Trim(),
                    create_date = now, accepted_time = now, start_date = now, expire_date = expiry,
                    valid = 1, is_active = 1, used = 0, shared = 0
                });
                outcome = "已补发：" + code;
            }
        }
        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("scan_qrcode", MarkerField, checkinId,
            "扫码接待老顾客券", memberId, scan.staff_id, null, outcome, outcome));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private static bool IsVerifiedScan(ScanQrCode? scan) => scan != null && ReceptCheckinRules.IsCheckinCode(scan.code)
        && scan.scene == "店铺接待" && scan.purpose == "顾客扫码进小程序" && scan.platform == "wechat_mini"
        && ReceptCheckinRules.IsVerified(scan) && scan.scaner_member_id > 0 && !string.IsNullOrWhiteSpace(scan.scaner_openid);
}
