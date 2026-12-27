using System;
using System.Collections.Generic;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    // 养护订单列表里每件装备显示的「金额」「减免」（只用于展示，不改库；填到 Care.displayCharge / displayDiscount）：
    //   · 普通装备：金额 = 项目收费 + 附加费；减免 = 手动减免 + 券减免（都是下单时落库的值，与详情页同口径）；
    //   · 招待 / 质保装备：下单时不计价，库里项目收费、减免都是 0。展示时按这件装备所做的项目算标准价
    //     （和开单时的服务费走同一套定价，见 OrderController.FillCareDisplayAmountsAsync）：
    //     金额 = 标准价 + 附加费，减免 = 金额，净额 0——「0 元订单无非是按所做项目计算金额，再减免到 0 元」。
    public static class CareAmountRules
    {
        public static bool IsFreeCare(Care care)
        {
            return care.warranty || care.entertain;
        }

        public static (double charge, double discount) FromStored(Care care)
        {
            return (Cents(care.common_charge + care.repair_charge), Cents(care.discount + care.ticket_discount));
        }

        public static (double charge, double discount) ForFreeCare(Care care, double standardCommonCharge)
        {
            double charge = Cents(standardCommonCharge + care.repair_charge);
            return (charge, charge);
        }

        /// <summary>
        /// 汇总时是否跳过本单的装备应收/减免与卡类零售：
        /// 旧版汇总跳过全额退款；新版同时展示退款时保留退款前金额，避免重复抵减。
        /// 未支付的有效单（待生成 / 待支付 / 订单关闭）始终跳过。
        /// </summary>
        public static bool ShouldSkipOrderAmounts(Order order, bool includeRefundedAmounts = false)
        {
            bool isTemp = order.cares == null || order.cares.Count == 0;
            string status = (order.orderStatus ?? "").Trim();
            return (!includeRefundedAmounts && status == "全额退款") || (!isTemp && (status == "待生成" || status == "待支付" || status == "订单关闭"
                || status == SnowmeetApi.Services.CareProxyDepositService.PendingStatus));
        }

        /// <summary>
        /// 取单件装备在列表里的展示金额 / 减免：优先使用预填充的 displayCharge / displayDiscount，缺失时回退库内字段。
        /// </summary>
        public static (double charge, double discount) CareAmounts(Care care)
        {
            if (care.displayCharge.HasValue && care.displayDiscount.HasValue)
            {
                return (care.displayCharge.Value, care.displayDiscount.Value);
            }
            return FromStored(care);
        }

        /// <summary>
        /// 计算全部筛选结果集的养护汇总；退款与订单 refundAmount 同口径，收款已扣过退款。
        /// </summary>
        public static (double charge, double card, double discount, double refund, double earn) SummarizeOrders(
            IEnumerable<Order> orders, bool effectiveOnly = false, bool includeRefundedAmounts = false)
        {
            IEnumerable<Order> source = effectiveOnly ? orders.Where(o => o.dealed == 1) : orders;
            double charge = 0;
            double card = 0;
            double discount = 0;
            double refund = 0;
            double earn = 0;
            foreach (Order order in source)
            {
                // 全额退款单的应收不计入，但实际退款仍须汇总。
                refund += order.refundAmount;
                earn += order.totalEarnAmount;
                if (ShouldSkipOrderAmounts(order, includeRefundedAmounts))
                {
                    continue;
                }
                card += order.careCardAmount ?? 0;
                if (order.cares == null)
                {
                    continue;
                }
                foreach (Care care in order.cares)
                {
                    // 已退款的订单保留取消装备的原始金额，用退款栏反映资金退回。
                    if (care.is_cancel && !(includeRefundedAmounts && order.refundAmount > 0))
                    {
                        continue;
                    }
                    var (c, d) = CareAmounts(care);
                    charge += c;
                    discount += d;
                }
            }
            return (Cents(charge), Cents(card), Cents(discount), Cents(refund), Cents(earn));
        }

        /// <summary>把净收款分为储值消费和其他支付；退款筛选与 Order.refundAmount 一致。</summary>
        public static (double deposit, double actual) SummarizeReceiptBreakdown(IEnumerable<Order> orders, bool effectiveOnly = false)
        {
            IEnumerable<Order> source = effectiveOnly ? orders.Where(o => o.dealed == 1) : orders;
            double deposit = 0, earn = 0;
            foreach (Order order in source)
            {
                earn += order.totalEarnAmount;
                foreach (OrderPayment payment in order.availablePayments.Where(p => p.pay_method == "储值支付"))
                {
                    double refunds = (payment.refunds ?? new List<OrderPaymentRefund>())
                        .Where(r => r.refund_id != null && (r.state == 1 || !r.refund_id.Trim().Equals(""))
                            && (r.card_refund_batch_id == null || r.state == 1))
                        .Sum(r => r.amount);
                    deposit += payment.amount - refunds;
                }
            }
            double depositTotal = Cents(deposit);
            return (depositTotal, Cents(Cents(earn) - depositTotal));
        }

        private static double Cents(double value)
        {
            return Math.Round(value, 2, MidpointRounding.AwayFromZero);
        }
    }
}
