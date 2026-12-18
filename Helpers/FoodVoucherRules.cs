using System;
using System.Collections.Generic;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers;

public static class FoodVoucherRules
{
    public const int TemplateId = 24;

    public static bool IsEligibleCare(Order order, Care current, Care[] cares)
    {
        if (order.valid != 1 || order.type != "养护" || order.shop?.Trim() != "万龙服务中心"
            || order.member_id == null || current.valid != 1 || current.is_cancel)
            return false;
        string product = CarePricingRules.ResolveProductName(current);
        if (product.StartsWith("单项", StringComparison.Ordinal) || product.StartsWith("双项", StringComparison.Ordinal)) return true;
        return cares.Where(c => c.valid == 1 && !c.is_cancel && c.need_repair == 1)
            .Sum(c => (decimal)c.repair_charge) > 200m;
    }

    // 扣除租金减免，赔偿和超时费用及对应减免不算租金；每条减免只扣一次。
    public static decimal NetRent(Order order)
    {
        decimal total = 0m;
        foreach (var rental in order.rentals.Where(r => r.valid == 1 && !r.entertain && !r.experience))
        {
            var details = rental.details.Where(d => d.valid == 1).ToArray();
            var rentIds = details.Where(d => (d.charge_type ?? "").Trim() == "租金").Select(d => d.id).ToHashSet();
            var rent = details.Where(d => rentIds.Contains(d.id)).Sum(d => (decimal)d.amount);
            var discount = rental.discounts.Where(d => d.valid == 1 && d.biz_id == rental.id
                && (d.sub_biz_type ?? "").Trim() != "赔偿金" && (d.sub_biz_type ?? "").Trim() != "超时费"
                && (d.sub_biz_id == null || rentIds.Contains(d.sub_biz_id.Value)))
                .Sum(d => (decimal)d.amount);
            total += Math.Max(0m, rent - discount);
        }
        return decimal.Round(total, 2, MidpointRounding.AwayFromZero);
    }

    // 万龙两店 200、崇礼旗舰店 150：租金严格大于它才赠餐券（结算时和押金支付后用同一套门槛）。
    private static decimal RentThreshold(Order order) => order.shop?.Trim() switch
    {
        "万龙服务中心" or "万龙体验中心" => 200m,
        "崇礼旗舰店" => 150m,
        _ => 0m
    };

    // 预计第一天的租金（2026-12-18 用户定：顾客付押金后就按它判断，不等归还）。
    // 逐个租赁各取自己的第一天，再合计；招待、体验不计。
    //  - 第一天的租金明细已经生成：取这一天有效的租金明细，减去挂在这些明细上的减免；
    //  - 明细还没生成（延时租赁、先租后取等）：取第一天的价格预设，价格减预设减免；
    //  - 这个租赁有过租金明细、但现在全部作废（次卡、季卡抵掉或人工免收）：按 0 算，不退回去按预设价。
    //    rentalsWithRentRows 由调用方查库传入（订单加载时只带有效明细，看不出「曾经有过」）。
    public static decimal ExpectedFirstDayRent(Order order, ISet<int>? rentalsWithRentRows = null)
    {
        decimal total = 0m;
        foreach (var rental in (order.rentals ?? new()).Where(r => r.valid == 1 && !r.entertain && !r.experience))
        {
            var rows = (rental.details ?? new()).Where(d => d.valid == 1 && (d.charge_type ?? "").Trim() == "租金").ToArray();
            if (rows.Length > 0)
            {
                var firstDay = rows.Min(d => d.rental_date.Date);
                var ids = rows.Where(d => d.rental_date.Date == firstDay).Select(d => d.id).ToHashSet();
                var rent = rows.Where(d => ids.Contains(d.id)).Sum(d => (decimal)d.amount);
                var discount = (rental.discounts ?? new()).Where(d => d.valid == 1 && d.biz_id == rental.id
                    && d.sub_biz_id != null && ids.Contains(d.sub_biz_id.Value)).Sum(d => (decimal)d.amount);
                total += Math.Max(0m, rent - discount);
            }
            else if (rentalsWithRentRows == null || !rentalsWithRentRows.Contains(rental.id))
            {
                var preset = (rental.pricePresets ?? new()).OrderBy(p => p.rent_date).FirstOrDefault();
                if (preset != null) total += Math.Max(0m, (decimal)preset.price - (decimal)preset.discount);
            }
        }
        return decimal.Round(total, 2, MidpointRounding.AwayFromZero);
    }

    // 顾客已经付了押金（成功、非挂账）且预计第一天租金超过门槛：立即赠券，不等归还和退押金。
    // 没达到的、免押金的订单仍走归还、退押金时的 IsEligibleRent 补发。
    public static bool IsEligibleRentOnDeposit(Order order, ISet<int>? rentalsWithRentRows = null)
    {
        if (order.valid != 1 || order.type != "租赁" || order.member_id == null
            || order.rentals == null || order.rentals.Count == 0) return false;
        var threshold = RentThreshold(order);
        if (threshold == 0m) return false;
        bool paidDeposit = (order.guarantys ?? new()).Any(g => g.valid == 1 && (g.amount ?? 0) > 0
            && (g.guarantyPayments ?? new()).Any(p => p.payment != null && p.payment.status == "支付成功"
                && p.payment.valid == 1 && p.payment.is_debt == 0));
        return paidDeposit && ExpectedFirstDayRent(order, rentalsWithRentRows) > threshold;
    }

    public static bool IsEligibleRent(Order order, decimal confirmedRefunds, decimal? refundsBeforeActivation = null,
        decimal? paidBeforeActivation = null, bool returnedBeforeActivation = false)
    {
        if (order.valid != 1 || order.type != "租赁" || order.member_id == null
            || order.rentals == null || order.rentals.Count == 0 || order.rentals.Any(r => r.valid == 1 && r.settled != 1)
            || (order.paying_amount.HasValue && order.paying_amount.Value > 0.001)) return false;
        var threshold = RentThreshold(order);
        if (threshold == 0m) return false;
        var rent = NetRent(order);
        var charge = order.rentals.Where(r => r.valid == 1 && !r.experience).Sum(r => Math.Max(0m,
            (decimal)r.totalRentalAmount + (decimal)r.totalOvertimeAmount + (decimal)r.totalRepairationAmount
            - r.availableDiscounts.Sum(d => (decimal)d.amount)));
        var paidGuaranty = (order.guarantys ?? new()).Where(g => g.valid == 1 && g.guarantyPayments.Count > 0
                && g.guarantyPayments.All(p => p.payment != null && p.payment.status == "支付成功"
                    && p.payment.valid == 1 && p.payment.is_debt == 0))
            .Sum(g => (decimal)(g.amount ?? 0));
        var beforeCard = paidGuaranty - charge + (decimal)order.depositPaidAmount;
        var needed = Math.Max(0m, (decimal)order.RefundableAfterCardSale((double)beforeCard));
        var paidAfterRefund = order.availablePayments.Where(p => p.is_debt == 0).Sum(p => (decimal)p.amount) - confirmedRefunds;
        if (needed > 0m && refundsBeforeActivation.HasValue && refundsBeforeActivation.Value + 0.001m >= needed) return false;
        if (refundsBeforeActivation > 0m && paidBeforeActivation.HasValue
            && decimal.Round(paidBeforeActivation.Value - refundsBeforeActivation.Value - charge - (decimal)order.rentCardSaleAmount,
                2, MidpointRounding.AwayFromZero) == 0m) return false;
        if (returnedBeforeActivation && paidBeforeActivation.HasValue && refundsBeforeActivation.HasValue
            && refundsBeforeActivation.Value + 0.001m >= needed
            && decimal.Round(paidBeforeActivation.Value - refundsBeforeActivation.Value - charge - (decimal)order.rentCardSaleAmount,
                2, MidpointRounding.AwayFromZero) == 0m) return false;
        return rent > threshold && confirmedRefunds + 0.001m >= needed
            && decimal.Round(paidAfterRefund - charge - (decimal)order.rentCardSaleAmount, 2, MidpointRounding.AwayFromZero) == 0m;
    }
}
