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
        /// 全额退款单资金流已归零；未支付的有效单（待生成 / 待支付 / 订单关闭）尚未收款，均不计入（与前端口径一致）。
        /// </summary>
        public static bool ShouldSkipOrderAmounts(Order order)
        {
            bool isTemp = order.cares == null || order.cares.Count == 0;
            string status = (order.orderStatus ?? "").Trim();
            return status == "全额退款" || (!isTemp && (status == "待生成" || status == "待支付" || status == "订单关闭"));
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
        /// 计算全部筛选结果集的养护汇总（应收、卡类零售、减免、共计收款），按分四舍五入。
        /// </summary>
        public static (double charge, double card, double discount, double earn) SummarizeOrders(
            IEnumerable<Order> orders, bool effectiveOnly = false)
        {
            IEnumerable<Order> source = effectiveOnly ? orders.Where(o => o.dealed == 1) : orders;
            double charge = 0;
            double card = 0;
            double discount = 0;
            double earn = 0;
            foreach (Order order in source)
            {
                earn += order.totalEarnAmount;
                if (ShouldSkipOrderAmounts(order))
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
                    if (care.is_cancel)
                    {
                        continue;
                    }
                    var (c, d) = CareAmounts(care);
                    charge += c;
                    discount += d;
                }
            }
            return (Cents(charge), Cents(card), Cents(discount), Cents(earn));
        }

        private static double Cents(double value)
        {
            return Math.Round(value, 2, MidpointRounding.AwayFromZero);
        }
    }
}
