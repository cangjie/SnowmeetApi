using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Deposit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SnowmeetApi.Services
{
    // 养护混合支付：储值先抵扣一部分，剩余应付走微信/支付宝/现金等原有收款。
    // 储值抵扣记成一笔「储值支付」付款（OrderPayment）+ 储值流水（DepositBalance，负数）；
    // 订单在「已付 + 挂账」达到订单总额之前保持未生效；储值部分退款自动把钱退回储值账户。
    public static class CareDepositPartService
    {
        public const string PartScene = "储值部分抵扣";
        public const string UndoScene = "撤销储值抵扣";
        public const string RefundBizType = "订单退款";
        public const string UndoBizType = "撤销储值抵扣";
        public const string DepositPayMethod = "储值支付";

        private static bool IsDeposit(OrderPayment p) => (p.pay_method ?? "").Trim() == DepositPayMethod;
        private static bool IsSuccess(OrderPayment p) => (p.status ?? "").Trim() == "支付成功";

        // 与 Order.availablePayments 同口径：微信/支付宝只看支付成功，其余方式还要 valid=1。
        private static bool IsAvailablePaid(OrderPayment p)
        {
            if (!IsSuccess(p)) return false;
            string method = (p.pay_method ?? "").Trim();
            return method == "微信支付" || method == "支付宝" || p.valid == 1;
        }

        // 订单上有效的储值抵扣（支付成功、valid=1 的储值支付）。
        public static async Task<List<OrderPayment>> GetDepositPaymentsAsync(ApplicationDBContext db, int orderId)
        {
            var list = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.valid == 1).ToListAsync();
            return list.Where(p => IsDeposit(p) && IsSuccess(p)).ToList();
        }

        // 订单上除储值抵扣之外已经收到的钱或已挂账的金额（支付成功的其它方式、有效挂账）。
        public static async Task<bool> HasOtherPaymentAsync(ApplicationDBContext db, int orderId)
        {
            var list = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId).ToListAsync();
            return list.Any(p => !IsDeposit(p) && (IsAvailablePaid(p) || (p.valid == 1 && p.is_debt == 1)));
        }

        // 订单还差多少没收（总额 − 已付 − 挂账）。订单没有有效储值抵扣时返回 null（走原有「一次付清」规则，行为不变）。
        public static async Task<double?> OutstandingAsync(ApplicationDBContext db, Models.Order order)
        {
            if (order == null || (order.type ?? "").Trim() != "养护") return null;
            var list = await db.orderPayment.AsNoTracking().Where(p => p.order_id == order.id).ToListAsync();
            if (!list.Any(p => IsDeposit(p) && IsSuccess(p) && p.valid == 1)) return null;
            double paid = list.Where(IsAvailablePaid).Sum(p => p.amount);
            double debt = list.Where(p => !IsAvailablePaid(p) && p.valid == 1 && p.is_debt == 1).Sum(p => p.amount);
            return Math.Max(0, Math.Round(order.total_amount - paid - debt, 2, MidpointRounding.AwayFromZero));
        }

        // 把一笔储值付款的钱退回储值账户：按当初扣款的账户顺序，每个账户最多退回当初扣掉且尚未退回的部分。
        // 必须在持有数据库事务时调用（与退款记录同一个事务提交）。
        public static async Task CreditBackAsync(ApplicationDBContext db, OrderPayment payment, double amount,
            string bizType, string bizId, string memo, int? staffId)
        {
            amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0) return;
            if (db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("储值退回必须在事务中执行");
            var debits = await db.depositBalance.AsNoTracking()
                .Where(b => b.payment_id == payment.id && b.valid == 1 && b.amount < 0).OrderBy(b => b.id).ToListAsync();
            if (debits.Count == 0) throw new InvalidOperationException("未找到这笔储值付款的扣款流水，无法自动退回储值");
            int memberId = debits[0].member_id;
            await DepositSummaryService.LockMemberAsync(db, memberId);
            var credits = await db.depositBalance.AsNoTracking()
                .Where(b => b.payment_id == payment.id && b.valid == 1 && b.amount > 0).ToListAsync();
            double remain = amount;
            foreach (var group in debits.GroupBy(d => d.deposit_id))
            {
                if (remain <= 0) break;
                double capacity = Math.Round(-group.Sum(d => d.amount) - credits.Where(c => c.deposit_id == group.Key).Sum(c => c.amount), 2);
                if (capacity <= 0) continue;
                double take = Math.Min(capacity, remain);
                db.depositBalance.Add(new DepositBalance
                {
                    deposit_id = group.Key,
                    member_id = memberId,
                    amount = take,
                    payment_id = payment.id,
                    order_id = payment.order_id,
                    biz_id = bizId,
                    biz_type = bizType,
                    memo = memo,
                    source = "",
                    valid = 1,
                    create_date = DateTime.Now
                });
                remain = Math.Round(remain - take, 2);
            }
            if (remain > 0.001) throw new InvalidOperationException("退回储值的金额超过了这笔储值付款的扣款金额");
            await db.SaveChangesAsync();
            await new DepositSummaryService(db).RecalculateLockedAsync(memberId, "储值退回流水汇总", staffId);
        }

        // 一笔已确认成功（state=1）的退款：如果它退的是养护混合支付订单里的储值付款，自动把钱退回储值账户（每笔退款只退一次）。
        // 只处理「订单上还有储值以外的其它收款」的混合支付订单；整单只用储值付的订单保持原有做法，不在这里改。
        // 必须在持有数据库事务时调用。返回是否真的退回了储值。
        public static async Task<bool> CreditBackRefundAsync(ApplicationDBContext db, OrderPaymentRefund refund, int? staffId)
        {
            if (refund == null || refund.id <= 0 || refund.state != 1 || refund.amount <= 0) return false;
            var payment = await db.orderPayment.AsNoTracking().FirstOrDefaultAsync(p => p.id == refund.payment_id);
            if (payment == null || !IsDeposit(payment)) return false;
            bool isCare = await db.order.AsNoTracking().AnyAsync(o => o.id == payment.order_id && o.type == "养护");
            if (!isCare || !await HasOtherPaymentAsync(db, payment.order_id)) return false;   // 不是混合支付订单
            string bizId = refund.id.ToString();
            if (await db.depositBalance.AsNoTracking().AnyAsync(b => b.biz_type == RefundBizType && b.biz_id == bizId && b.valid == 1))
                return false;
            await CreditBackAsync(db, payment, refund.amount, RefundBizType, bizId, "订单退款退回储值", staffId);
            return true;
        }

        public static async Task CreditBackRefundsAsync(ApplicationDBContext db, IEnumerable<OrderPaymentRefund> refunds, int? staffId)
        {
            if (refunds == null) return;
            foreach (var refund in refunds) await CreditBackRefundAsync(db, refund, staffId);
        }
    }
}
