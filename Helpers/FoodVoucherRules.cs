using System;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers;

public static class FoodVoucherRules
{
    public const int TemplateId = 24;

    public static bool IsEligibleCare(Order order, Care current, Care[] completed)
    {
        if (order.valid != 1 || order.is_test != 0 || order.type != "养护" || order.shop?.Trim() != "万龙服务中心"
            || order.member_id == null || current.valid != 1 || current.is_cancel)
            return false;
        string product = CarePricingRules.ResolveProductName(current);
        if (product.StartsWith("单项", StringComparison.Ordinal) || product.StartsWith("双项", StringComparison.Ordinal)) return true;
        return completed.Where(c => c.valid == 1 && !c.is_cancel && c.need_repair == 1)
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

    public static bool IsEligibleRent(Order order, decimal confirmedRefunds, decimal? refundsBeforeActivation = null,
        decimal? paidBeforeActivation = null, bool returnedBeforeActivation = false)
    {
        if (order.valid != 1 || order.is_test != 0 || order.type != "租赁" || order.member_id == null
            || order.rentals == null || order.rentals.Count == 0 || order.rentals.Any(r => r.valid == 1 && r.settled != 1)
            || (order.paying_amount.HasValue && order.paying_amount.Value > 0.001)) return false;
        var threshold = order.shop?.Trim() switch { "万龙服务中心" or "万龙体验中心" => 200m, "崇礼旗舰店" => 150m, _ => 0m };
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
