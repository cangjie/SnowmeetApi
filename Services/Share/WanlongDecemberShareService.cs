using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services.Share;

/// <summary>2026-12 起万龙租赁的关单资格及自动/手动分账。</summary>
public sealed class WanlongDecemberShareService(ApplicationDBContext db)
{
    public const string AutoMethod = "wl_auto";
    public const string ManualMethod = "wl_manual";
    public static readonly DateTime Start = new(2026, 12, 1);

    public static bool IsWanlongRental(Order order) => order.type == "租赁" && WanlongShareRules.IsWanlongShop(order.shop);
    public static bool Applies(Order order) => order.valid == 1 && order.type == "租赁"
        && order.create_date >= Start && WanlongShareRules.IsWanlongShop(order.shop);

    // 成功代表渠道已实际受理；即使后来作废记录也不能据此再隐藏订单。
    public Task<bool> HasSucceededAutoShareAsync(int orderId) => db.paymentShare.AsNoTracking().AnyAsync(p => p.success == true
        && p.orderShare.order_id == orderId && p.orderShare.auto_share
        && (p.orderShare.share_method == null || p.orderShare.share_method == "auto" || p.orderShare.share_method == AutoMethod));

    public static bool AlwaysHidden(Order order) => order.is_test != 0 || order.entertain == 1
        || (order.pay_option ?? "").Trim() == "招待" || (order.rentals ?? new List<Rental>()).Any(r => r.entertain);

    public async Task<bool> EligibleAsync(Order order, DateTime closedAt)
    {
        if (!Applies(order)) return false;
        if (AlwaysHidden(order)) return false;
        if ((order.rentals ?? new List<Rental>()).Any(r => r.use_card || r.coach_card_id != null)) return false;
        if ((order.pay_option ?? "").Contains("次卡") || (order.pay_option ?? "").Contains("季卡")) return false;
        var payments = (order.payments ?? new List<OrderPayment>())
            .Where(p => p.valid == 1 && p.status == "支付成功").ToList();
        if (payments.Count == 0 || payments.Any(p => (p.pay_method ?? "").Trim() == "储值支付")) return false;
        var rentalIds = (order.rentals ?? new List<Rental>()).Select(r => r.id).ToList();
        if (await db.discount.AsNoTracking().AnyAsync(d => d.valid == 1
            && (d.order_id == order.id || (d.biz_type == "租赁" && d.biz_id != null && rentalIds.Contains(d.biz_id.Value))))) return false;
        if ((order.rentals ?? new List<Rental>()).SelectMany(r => r.details ?? new List<RentalDetail>())
            .Any(d => d.valid == 1 && (d.charge_type.Trim() == "赔偿金" || d.charge_type.Trim() == "超时费"))) return false;
        if (await db.punchCardUsed.AsNoTracking().AnyAsync(u => u.valid && u.order_id == order.id)
            || await db.rentalSeasonCardUse.AsNoTracking().AnyAsync(u => u.valid && u.order_id == order.id)
            || await db.coachCardUse.AsNoTracking().AnyAsync(u => u.status == CoachCardUse.StatusEffective
                && (u.order_id == order.id || (u.biz_type == "租赁" && rentalIds.Contains(u.biz_id))))
            || await db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == order.id && s.coupon_code != null && s.coupon_code != "")) return false;
        var refunds = payments.SelectMany(p => p.refunds ?? new List<OrderPaymentRefund>()).ToList();
        // 渠道账单可先于系统状态确认成功；仍未确认的退款不能当作无退款。
        foreach (var payment in payments)
        foreach (var refund in payment.refunds ?? new List<OrderPaymentRefund>())
        {
            if (refund.state == 1) continue;
            if (payment.pay_method != "微信支付" || payment.mch_id == null || string.IsNullOrWhiteSpace(refund.refund_id)) return false;
            string? merchant = await db.wepayKeys.AsNoTracking().Where(k => k.id == payment.mch_id)
                .Select(k => k.mch_id).FirstOrDefaultAsync();
            string number = refund.refund_id.Trim();
            if (string.IsNullOrWhiteSpace(merchant) || !await db.wepayBalance.AsNoTracking().AnyAsync(b =>
                b.mch_id.Trim() == merchant.Trim() && b.refund_no.Trim() == number
                && b.pay_status == "REFUND" && b.refund_status == "SUCCESS")) return false;
        }
        if (refunds.Count == 0) return true;
        await new RentalReportDateService(db).SetReportDatesAsync(new List<Order> { order });
        return order.reportSettlementAt.HasValue && order.reportSettlementAt.Value.Date == closedAt.Date;
    }

    private static double Amount(double rent, decimal rate)
        => (double)Math.Round((decimal)rent * rate, 2, MidpointRounding.AwayFromZero);

    private static double ChannelCap(OrderPayment payment)
        => (double)(decimal.Floor((decimal)WanlongShareRules.ShareBase(payment) * 30m) / 100m);

    public async Task<string?> AutoProblemAsync(Order order, OrderShare share, PaymentShare row)
    {
        if (order == null || order.hide || order.closed != 1 || share.relation_id != WanlongShareRules.WanlongRelationId
            || row.share_id != share.id || share.plan_date == null
            || row.can_not_share || row.success != null || !await EligibleAsync(order, share.plan_date.Value.Date.AddDays(-1)))
            return "订单当前不满足自动分账条件，待人工处理";
        var payments = order.payments.Where(p => p.valid == 1 && p.status == "支付成功").ToList();
        if (payments.Count != 1 || payments[0].id != row.payment_id || !ShareWorkflowRules.CanUsePayment(order, payments[0]))
            return "付款不满足渠道分账条件，待人工处理";
        double rent = order.rentals.Sum(WanlongShareRules.RentAfterDiscounts);
        if (Math.Abs(Amount(rent, 0.3m) - share.amount) > 0.001 || Math.Abs(row.amount - share.amount) > 0.001)
            return "租金或分账金额已变更，待人工处理";
        double others = await db.paymentShare.AsNoTracking()
            .Where(p => p.valid && p.payment_id == row.payment_id && p.id != row.id)
            .SumAsync(p => (double?)p.amount) ?? 0;
        if (Math.Round(others + row.amount, 2) > ChannelCap(payments[0]) + 0.001)
            return "超过渠道可分额度，待人工处理";
        return null;
    }

    public async Task ProcessAtCloseAsync(Order order, DateTime closedAt)
    {
        if (!Applies(order)) return;
        // 关单方法已有时复用其事务；否则独立事务防止并发重复生成。
        await using var tx = db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable) : null;
        var created = new List<object>();
        bool originalHide = order.hide;
        try
        {
            bool eligible = await EligibleAsync(order, closedAt);
            if (!eligible)
            {
                // 已隐匿的历史订单不批量改动；原本可见且已自动分账成功的订单不能再隐匿。
                order.hide = originalHide || !await HasSucceededAutoShareAsync(order.id);
                var hideLog = LogHideChange(order, originalHide, closedAt);
                if (hideLog != null) created.Add(hideLog);
                db.order.Entry(order).State = EntityState.Modified;
                await db.SaveChangesAsync();
                if (tx != null) await tx.CommitAsync();
                return;
            }
            if (await db.orderShare.AnyAsync(s => s.order_id == order.id && s.relation_id == WanlongShareRules.WanlongRelationId && s.valid))
            {
                // 已存在记录时不重算、不覆盖，也不打开隐匿；由人工核对。
                if (tx != null) await tx.CommitAsync();
                return;
            }
            var payments = order.payments.Where(p => p.valid == 1 && p.status == "支付成功").ToList();
            double rent = order.rentals.Sum(WanlongShareRules.RentAfterDiscounts);
            order.hide = false;
            var unhideLog = LogHideChange(order, originalHide, closedAt);
            if (unhideLog != null) created.Add(unhideLog);
            db.order.Entry(order).State = EntityState.Modified;
            if (payments.Count == 1 && Amount(rent, 0.3m) > 0)
            {
                var payment = payments[0];
                var auto = new OrderShare { order_id = order.id, relation_id = WanlongShareRules.WanlongRelationId,
                    amount = Amount(rent, 0.3m), valid = true, auto_share = true, share_method = AutoMethod,
                    plan_date = closedAt.Date.AddDays(1), create_date = closedAt };
                db.orderShare.Add(auto); created.Add(auto);
                // 一次保存以获得 share id，与关单、其他明细同一事务。
                await db.SaveChangesAsync();
                double already = await db.paymentShare.AsNoTracking().Where(p => p.valid && p.payment_id == payment.id)
                    .SumAsync(p => (double?)p.amount) ?? 0;
                bool usable = ShareWorkflowRules.CanUsePayment(order, payment);
                bool over = Math.Round(already + auto.amount, 2) > ChannelCap(payment) + 0.001;
                int seq = await db.paymentShare.CountAsync(p => p.payment_id == payment.id) + 1;
                var row = new PaymentShare { payment_id = payment.id, share_id = auto.id, amount = auto.amount,
                    valid = true, can_not_share = !usable || over,
                    memo = !usable ? "付款不满足渠道分账条件，待人工处理" : over ? "超过渠道可分额度，待人工处理" : null,
                    out_trade_no = (payment.out_trade_no ?? ("PAY" + payment.id)).Trim() + "_FZ_" + seq.ToString().PadLeft(2, '0'),
                    create_date = closedAt };
                db.paymentShare.Add(row); created.Add(row);
                auto.dealed = true;
            }
            double manualAmount = Amount(rent, payments.Count == 1 ? 0.2m : 0.5m);
            if (manualAmount > 0)
            {
                var manual = new OrderShare { order_id = order.id, relation_id = WanlongShareRules.WanlongRelationId,
                    amount = manualAmount, valid = true, auto_share = false, share_method = ManualMethod, create_date = closedAt };
                db.orderShare.Add(manual); created.Add(manual);
            }
            await db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
        }
        catch
        {
            if (tx != null) await tx.RollbackAsync();
            foreach (var entity in created) db.Entry(entity).State = EntityState.Detached;
            order.hide = originalHide;
            db.order.Entry(order).State = EntityState.Modified;
            throw;
        }
    }

    private CoreDataModLog? LogHideChange(Order order, bool before, DateTime now)
    {
        if (before == order.hide) return null;
        var log = new CoreDataModLog { table_name = "Order", field_name = "hide", key_value = order.id,
            scene = "万龙租赁关单分账", prev_value = before ? "1" : "0", current_value = order.hide ? "1" : "0",
            trace_id = 0, is_manual = 0, create_date = now };
        db.coreDataModLog.Add(log);
        return log;
    }
}
