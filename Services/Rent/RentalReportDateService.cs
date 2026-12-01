using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Rent;

/// <summary>结算报表专用时间，不改变订单的真实关单时间或其他接口。</summary>
public sealed class RentalReportDateService(ApplicationDBContext db)
{
    public async Task<List<int>> CandidateOrderIdsAsync(DateTime start, DateTime endExclusive)
    {
        // 先取关单日期内的候选，最后再按整单最后一次成功退款重新过滤。
        var ids = await db.order.AsNoTracking()
            .Where(o => o.type == "租赁" && o.valid == 1 && o.closed == 1 && o.close_date >= start && o.close_date < endExclusive)
            .Select(o => o.id).ToListAsync();

        var systemIds = await (from r in db.orderPaymentRefund.AsNoTracking()
            join p in db.orderPayment.AsNoTracking() on r.payment_id equals p.id
            where p.status == "支付成功" && r.state == 1
                && ((r.update_date != null && r.update_date >= start && r.update_date < endExclusive)
                    || (r.update_date == null && r.create_date >= start && r.create_date < endExclusive))
            select p.order_id).Distinct().ToListAsync();
        ids.AddRange(systemIds);

        // 账单的日期可能早于系统补记状态的日期，也可能已经成功但状态尚未同步。
        var billNumbers = await db.wepayBalance.AsNoTracking()
            .Where(b => b.trans_date >= start && b.trans_date < endExclusive && b.pay_status == "REFUND"
                && b.refund_status == "SUCCESS" && b.refund_no != null && b.refund_no != "")
            .Select(b => b.refund_no.Trim()).Distinct().ToListAsync();
        if (billNumbers.Count > 0)
        {
            var billIds = await (from r in db.orderPaymentRefund.AsNoTracking()
                join p in db.orderPayment.AsNoTracking() on r.payment_id equals p.id
                where p.pay_method == "微信支付" && p.status == "支付成功"
                    && r.refund_id != null && billNumbers.Contains(r.refund_id.Trim())
                select p.order_id).Distinct().ToListAsync();
            ids.AddRange(billIds);
        }
        return ids.Distinct().ToList();
    }

    public async Task SetReportDatesAsync(List<Order> orders)
    {
        var payments = orders.SelectMany(o => o.availablePayments).ToList();
        var merchantIds = payments.Where(p => p.pay_method == "微信支付" && p.mch_id.HasValue)
            .Select(p => p.mch_id!.Value).Distinct().ToList();
        var merchants = await db.wepayKeys.AsNoTracking().Where(k => merchantIds.Contains(k.id))
            .Select(k => new { k.id, k.mch_id }).ToDictionaryAsync(k => k.id, k => k.mch_id);
        var refundNumbers = payments.Where(p => p.pay_method == "微信支付")
            .SelectMany(p => p.refunds ?? new List<OrderPaymentRefund>())
            .Where(r => !string.IsNullOrWhiteSpace(r.refund_id)).Select(r => r.refund_id.Trim()).Distinct().ToList();
        var bills = refundNumbers.Count == 0 ? new List<WepayBalance>() : await db.wepayBalance.AsNoTracking()
            .Where(b => b.pay_status == "REFUND" && b.refund_status == "SUCCESS"
                && b.refund_no != null && refundNumbers.Contains(b.refund_no.Trim()))
            .Select(b => new WepayBalance { id = b.id, mch_id = b.mch_id, refund_no = b.refund_no, trans_date = b.trans_date })
            .ToListAsync();
        var billDates = bills.GroupBy(b => (Merchant: (b.mch_id ?? "").Trim(), Refund: (b.refund_no ?? "").Trim()))
            .ToDictionary(g => g.Key, g => g.Max(b => b.trans_date));

        foreach (var order in orders)
        {
            DateTime? latest = null;
            string? source = null;
            foreach (var payment in order.availablePayments)
            {
                foreach (var refund in payment.refunds ?? new List<OrderPaymentRefund>())
                {
                    DateTime? timestamp = null;
                    string? timestampSource = null;
                    if (payment.pay_method == "微信支付" && payment.mch_id.HasValue
                        && merchants.TryGetValue(payment.mch_id.Value, out var merchant)
                        && !string.IsNullOrWhiteSpace(refund.refund_id)
                        && billDates.TryGetValue(((merchant ?? "").Trim(), refund.refund_id.Trim()), out var billDate))
                    {
                        timestamp = billDate;
                        timestampSource = "wechat_bill";
                    }
                    else if (refund.state == 1)
                    {
                        // 回调/查询更新、或者退款发起时间，均不保证等于渠道真正成功时间。
                        timestamp = refund.update_date ?? refund.create_date;
                        timestampSource = "estimated";
                    }
                    if (timestamp.HasValue && (!latest.HasValue || timestamp > latest))
                    {
                        latest = timestamp;
                        source = timestampSource;
                    }
                }
            }
            order.reportSettlementAt = latest ?? order.close_date;
            order.reportSettlementSource = source ?? "closed";
        }
    }
}
