using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>餐券按订单发放。处理记录与发券在同一事务内写入，失败可重试。</summary>
public sealed class FoodVoucherService(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http)
{
    private const string MarkerTable = "food_voucher_event";
    private const string ActivationField = "activation";
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<bool> TryGrantForCareEventAsync(int logId, DateTime eventTime)
    {
        var since = await ActivateAsync(eventTime);
        return await ProcessAsync("care", logId, since);
    }

    public async Task<bool> TryGrantForRefundAsync(int refundId, DateTime eventTime)
    {
        var since = await ActivateAsync(eventTime);
        return await ProcessAsync("refund", refundId, since);
    }

    public async Task<FoodVoucherSummary?> GetOrderFoodVoucherAsync(int orderId)
    {
        var ticket = await db.ticket.AsNoTracking()
            .Where(t => t.template_id == FoodVoucherRules.TemplateId && t.order_id == orderId && t.valid == 1)
            .OrderByDescending(t => t.create_date)
            .FirstOrDefaultAsync();
        if (ticket == null)
        {
            return null;
        }
        return new FoodVoucherSummary
        {
            granted = true,
            pending = false,
            code = (ticket.code ?? "").Trim(),
            name = (ticket.name ?? "").Trim(),
            expireDate = ticket.expire_date
        };
    }

    /// <summary>
    /// 基于已加载的订单实例计算餐券发放状态；禁止在此内部再调 OrderController.GetOrder，避免递归。
    /// </summary>
    public async Task<FoodVoucherSummary> GetOrderFoodVoucherStatusAsync(Models.Order order)
    {
        if (order == null)
        {
            return new FoodVoucherSummary();
        }
        var granted = await GetOrderFoodVoucherAsync(order.id);
        if (granted != null)
        {
            return granted;
        }
        if (order.type == "租赁" && order.valid == 1 && order.is_test == 0 && order.member_id != null)
        {
            var paidIds = order.availablePayments.Select(p => p.id).ToArray();
            if (paidIds.Length > 0)
            {
                var refunds = await db.orderPaymentRefund.AsNoTracking()
                    .Where(r => paidIds.Contains(r.payment_id))
                    .Select(r => new { r.state, r.refund_id, r.amount, r.create_date, r.update_date })
                    .ToListAsync();
                var pendingSubmitted = refunds.Where(r => r.state == 0 && !string.IsNullOrWhiteSpace(r.refund_id))
                    .Sum(r => (decimal)r.amount);
                if (pendingSubmitted > 0m)
                {
                    var since = await db.coreDataModLog.AsNoTracking()
                        .Where(x => x.table_name == MarkerTable && x.field_name == ActivationField && x.key_value == FoodVoucherRules.TemplateId)
                        .OrderBy(x => x.id)
                        .Select(x => (DateTime?)x.create_date)
                        .FirstOrDefaultAsync();
                    var confirmed = refunds.Where(r => r.state == 1).ToList();
                    decimal prior = since.HasValue
                        ? confirmed.Where(r => (r.update_date ?? r.create_date) < since.Value).Sum(r => (decimal)r.amount)
                        : 0m;
                    decimal priorPaid = since.HasValue
                        ? order.availablePayments.Where(p => p.is_debt == 0 && (p.paid_date ?? p.create_date) < since.Value).Sum(p => (decimal)p.amount)
                        : 0m;
                    bool allReturnedBefore = false;
                    if (since.HasValue)
                    {
                        var rentals = (order.rentals ?? new()).Where(r => r.valid == 1).ToArray();
                        var rentalIds = rentals.Select(r => r.id).ToArray();
                        var returnedBefore = await db.coreDataModLog.AsNoTracking()
                            .Where(l => l.table_name == "Rental" && l.field_name == "settled"
                                && l.current_value == "1" && l.create_date < since.Value && rentalIds.Contains(l.key_value))
                            .Select(l => l.key_value)
                            .Distinct()
                            .ToListAsync();
                        allReturnedBefore = rentals.Length > 0 && rentals.All(r => r.settled == 1
                            && (returnedBefore.Contains(r.id) || (r.update_date ?? r.create_date) < since.Value));
                    }
                    var confirmedSum = confirmed.Sum(r => (decimal)r.amount);
                    if (FoodVoucherRules.IsEligibleRent(order, confirmedSum + pendingSubmitted, prior, priorPaid, allReturnedBefore))
                    {
                        return new FoodVoucherSummary { granted = false, pending = true };
                    }
                }
            }
        }
        return new FoodVoucherSummary { granted = false, pending = false };
    }

    public async Task<DateTime> ActivateAsync(DateTime startedAt)
    {
        await Gates[0].WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, "food-voucher:activation");
            var marker = await db.coreDataModLog.AsNoTracking().Where(x => x.table_name == MarkerTable
                && x.field_name == ActivationField && x.key_value == FoodVoucherRules.TemplateId).OrderBy(x => x.id).FirstOrDefaultAsync();
            if (marker == null)
            {
                marker = CoreDataModLog.CreateManualLog(MarkerTable, ActivationField, FoodVoucherRules.TemplateId,
                    "多呆餐券自动发放启用", null, null, null, null, "不补发启用前完成的业务");
                marker.create_date = startedAt;
                db.coreDataModLog.Add(marker); await db.SaveChangesAsync();
            }
            await tx.CommitAsync();
            return marker.create_date;
        }
        finally { Gates[0].Release(); }
    }

    public async Task<int> SweepAsync(DateTime since)
    {
        // 每种来源独立记录处理结果；下一轮只重试失败的事件。
        var care = await (from log in db.coreDataModLog.AsNoTracking()
            join task in db.careTask.AsNoTracking() on log.key_value equals task.id
            join c in db.care.AsNoTracking() on task.care_id equals c.id
            join o in db.order.AsNoTracking() on c.order_id equals o.id
            where log.table_name == "care_task" && log.field_name == "status" && log.current_value == "已完成"
                && log.prev_value != "已完成" && log.create_date >= since && task.task_name == "发板"
                && o.type == "养护" && o.shop == "万龙服务中心" && o.valid == 1 && o.is_test == 0
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "care" && m.key_value == log.id)
            orderby log.id select log.id).Take(100).ToListAsync();
        var refunds = await (from r in db.orderPaymentRefund.AsNoTracking() join o in db.order.AsNoTracking() on r.order_id equals o.id
            where (r.reason == "租赁退押金" || r.reason == "购买次卡多退") && r.state == 1 && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "refund" && m.key_value == r.id)
            orderby r.id select r.id).Take(100).ToListAsync();
        var returns = await (from log in db.coreDataModLog.AsNoTracking()
            join rental in db.rental.AsNoTracking() on log.key_value equals rental.id
            join o in db.order.AsNoTracking() on rental.order_id equals o.id
            where log.table_name == "Rental" && log.field_name == "settled" && log.current_value == "1" && log.prev_value != "1"
                && log.create_date >= since && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "return" && m.key_value == log.id)
            orderby log.id select log.id).Take(100).ToListAsync();
        var payments = await (from p in db.orderPayment.AsNoTracking() join o in db.order.AsNoTracking() on p.order_id equals o.id
            where o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店") && p.status == "支付成功" && p.paid_date >= since
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "payment" && m.key_value == p.id)
            orderby p.id select p.id).Take(100).ToListAsync();
        var benefits = await (from b in db.rentalBenefitSettlement.AsNoTracking() join o in db.order.AsNoTracking() on b.order_id equals o.id
            where b.create_date >= since && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "benefit" && m.key_value == b.order_id)
            orderby b.order_id select b.order_id).Take(100).ToListAsync();
        var punches = await (from p in db.punchCardUsed.AsNoTracking() join o in db.order.AsNoTracking() on p.order_id equals o.id
            where p.valid && p.biz_type == "租赁" && p.create_date >= since && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "punch" && m.key_value == p.id)
            orderby p.id select p.id).Take(100).ToListAsync();
        var seasons = await (from s in db.rentalSeasonCardUse.AsNoTracking() join o in db.order.AsNoTracking() on s.order_id equals o.id
            where s.valid && s.create_date >= since && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "season" && m.key_value == s.id)
            orderby s.id select s.id).Take(100).ToListAsync();
        var cardSales = await (from r in db.retail.AsNoTracking() join o in db.order.AsNoTracking() on r.order_id equals o.id
            where r.valid == 1 && r.order_type == "租赁附加" && r.punch_card_id != null
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))
                && o.type == "租赁" && o.valid == 1 && o.is_test == 0
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "card_sale" && m.key_value == r.id)
            orderby r.id select r.id).Take(100).ToListAsync();
        int granted = 0;
        foreach (var (kind, id) in care.Select(id => ("care", id)).Concat(refunds.Select(id => ("refund", id)))
            .Concat(returns.Select(id => ("return", id)))
            .Concat(payments.Select(id => ("payment", id))).Concat(benefits.Select(id => ("benefit", id)))
            .Concat(punches.Select(id => ("punch", id))).Concat(seasons.Select(id => ("season", id))).Concat(cardSales.Select(id => ("card_sale", id))))
        {
            try { if (await ProcessAsync(kind, id, since)) granted++; }
            catch (Exception ex) { db.ChangeTracker.Clear(); Console.Error.WriteLine($"多呆餐券处理失败 {kind}={id}：{ex.Message}"); }
        }
        return granted;
    }

    public async Task<bool> ProcessAsync(string kind, int eventId, DateTime since)
    {
        int? orderId = kind switch {
            "care" => await (from log in db.coreDataModLog.AsNoTracking() join t in db.careTask.AsNoTracking() on log.key_value equals t.id
                join c in db.care.AsNoTracking() on t.care_id equals c.id where log.id == eventId select c.order_id).FirstOrDefaultAsync(),
            "refund" => await db.orderPaymentRefund.AsNoTracking().Where(r => r.id == eventId
                && (r.reason == "租赁退押金" || r.reason == "购买次卡多退") && r.state == 1
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))).Select(r => (int?)r.order_id).FirstOrDefaultAsync(),
            "payment" => await db.orderPayment.AsNoTracking().Where(p => p.id == eventId && p.status == "支付成功" && p.paid_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "punch" => await db.punchCardUsed.AsNoTracking().Where(p => p.id == eventId && p.valid && p.biz_type == "租赁" && p.create_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "season" => await db.rentalSeasonCardUse.AsNoTracking().Where(p => p.id == eventId && p.valid && p.create_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "card_sale" => await db.retail.AsNoTracking().Where(r => r.id == eventId && r.valid == 1 && r.order_type == "租赁附加"
                && r.punch_card_id != null && (r.create_date >= since || (r.update_date != null && r.update_date >= since)))
                .Select(r => (int?)r.order_id).FirstOrDefaultAsync(),
            "return" => await (from log in db.coreDataModLog.AsNoTracking() join r in db.rental.AsNoTracking() on log.key_value equals r.id
                where log.id == eventId && log.table_name == "Rental" && log.field_name == "settled" && log.current_value == "1"
                    && log.prev_value != "1" && log.create_date >= since select r.order_id).FirstOrDefaultAsync(),
            "benefit" => await db.rentalBenefitSettlement.AsNoTracking().Where(b => b.order_id == eventId && b.create_date >= since)
                .Select(b => (int?)b.order_id).FirstOrDefaultAsync(),
            _ => null
        };
        if (orderId == null) return false;
        var gate = Gates[(int)((uint)orderId.Value % (uint)Gates.Length)];
        await gate.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, "food-voucher:order:" + orderId.Value);
            if (await db.coreDataModLog.AnyAsync(m => m.table_name == MarkerTable && m.field_name == kind && m.key_value == eventId))
            { await tx.CommitAsync(); return false; }
            var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId);
            bool eligible = false;
            if (order != null && kind == "care")
            {
                var current = await (from log in db.coreDataModLog.AsNoTracking() join t in db.careTask.AsNoTracking() on log.key_value equals t.id
                    join c in db.care.AsNoTracking() on t.care_id equals c.id
                    where log.id == eventId && log.create_date >= since && log.table_name == "care_task" && log.field_name == "status"
                        && log.current_value == "已完成" && log.prev_value != "已完成" && t.valid == 1 && t.task_name == "发板" && t.status == "已完成"
                    select c).FirstOrDefaultAsync();
                if (current != null)
                {
                    var completed = await db.care.AsNoTracking().Where(c => c.order_id == orderId && c.valid == 1 && !c.is_cancel
                        && c.tasks.Any(t => t.valid == 1 && t.task_name == "发板" && t.status == "已完成")).ToArrayAsync();
                    eligible = FoodVoucherRules.IsEligibleCare(order, current, completed);
                }
            }
            else if (order != null && order.type == "租赁")
            {
                var loaded = await new OrderController(db, config, http).GetOrder(orderId.Value);
                var paidIds = loaded.availablePayments.Select(p => p.id).ToArray();
                var confirmed = await db.orderPaymentRefund.AsNoTracking().Where(r => paidIds.Contains(r.payment_id) && r.state == 1)
                    .Select(r => new { r.amount, r.create_date, r.update_date }).ToListAsync();
                var prior = confirmed.Where(r => (r.update_date ?? r.create_date) < since).Sum(r => (decimal)r.amount);
                var priorPaid = loaded.availablePayments.Where(p => p.is_debt == 0 && (p.paid_date ?? p.create_date) < since)
                    .Sum(p => (decimal)p.amount);
                var rentals = loaded.rentals.Where(r => r.valid == 1).ToArray();
                var rentalIds = rentals.Select(r => r.id).ToArray();
                var returnedBefore = await db.coreDataModLog.AsNoTracking().Where(l => l.table_name == "Rental" && l.field_name == "settled"
                    && l.current_value == "1" && l.create_date < since && rentalIds.Contains(l.key_value))
                    .Select(l => l.key_value).Distinct().ToListAsync();
                bool allReturnedBefore = rentals.Length > 0 && rentals.All(r => r.settled == 1
                    && (returnedBefore.Contains(r.id) || (r.update_date ?? r.create_date) < since));
                eligible = FoodVoucherRules.IsEligibleRent(loaded, confirmed.Sum(x => (decimal)x.amount), prior, priorPaid, allReturnedBefore);
            }
            bool granted = false;
            if (eligible && order?.member_id != null && await db.member.AnyAsync(m => m.id == order.member_id && m.valid == 1 && m.merge_id == null)
                && !await db.ticket.AnyAsync(t => t.template_id == FoodVoucherRules.TemplateId && t.order_id == orderId))
            {
                var template = await db.ticketTemplate.AsNoTracking().SingleOrDefaultAsync(t => t.id == FoodVoucherRules.TemplateId && t.valid == 1);
                if (template == null || template.name.Trim() != "多呆一会儿吧餐券" || (template.biz_type ?? "").Trim() != "餐饮")
                    throw new InvalidOperationException("餐券模板不可用");
                var now = DateTime.Now;
                var expiry = TicketTemplateRules.ResolveTicketExpireDate(template, now);
                if (expiry.Date < now.Date) throw new InvalidOperationException("餐券模板已过期");
                string? code = null;
                for (int i = 0; i < 100; i++)
                {
                    var candidate = Util.GetRandomCode(9);
                    if (!await db.ticket.AnyAsync(t => t.code == candidate) && !await db.card.AnyAsync(c => c.card_no == candidate)) { code = candidate; break; }
                }
                if (code == null) throw new InvalidOperationException("券码生成失败");
                var openId = await db.memberSocialAccount.AsNoTracking().Where(m => m.member_id == order.member_id && m.valid == 1
                    && m.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID).OrderByDescending(m => m.id).Select(m => m.num).FirstOrDefaultAsync();
                db.ticket.Add(new Ticket { code = code, template_id = template.id, name = template.name.Trim(), memo = (template.memo ?? "").Trim(),
                    member_id = order.member_id, order_id = orderId, open_id = (openId ?? "").Trim(), biz_type = "餐饮", channel = "订单赠券",
                    create_memo = "多呆餐券自动赠送", miniapp_recept_path = (template.miniapp_recept_path ?? "").Trim(),
                    create_date = now, accepted_time = now, start_date = now, expire_date = expiry, valid = 1, is_active = 1, used = 0, shared = 0 });
                granted = true;
            }
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(MarkerTable, kind, eventId, "多呆餐券自动发放",
                order?.member_id, null, null, granted ? "已发券" : eligible ? "已有券或无有效会员" : "未达到条件", "订单 " + orderId));
            await db.SaveChangesAsync(); await tx.CommitAsync(); return granted;
        }
        finally { gate.Release(); }
    }
}
