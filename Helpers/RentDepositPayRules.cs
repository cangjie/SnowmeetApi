using System;

namespace SnowmeetApi.Helpers
{
    // 租赁退租「储值付租金」的混合支付（2026-12-19）：PayWithDeposit 的可选参数 amount = 这次要从储值里扣多少，
    // 其余租金继续从押金里扣。应退押金公式（押金 − 租金 + 已用储值支付额）本来就按「所有成功的储值支付」加总，
    // 不受这里影响；这里只管一件事：小程序按预览传来的扣款额，服务端能不能照扣。
    //
    // 不通过就整笔拒绝、不能静默少扣：小程序退押金用的是预览算好的金额，实扣和预览对不上就会多退或少退。
    // 设计：snowmeet_ai_doc/docs/superpowers/specs/2026-12-19-rental-mixed-deposit-rent-design.md
    public static class RentDepositPayRules
    {
        // 返回 null = 可以扣；否则是给店员看的拒绝原因。
        //   rentTotal    订单租金合计（order.totalRentSummaryAmount）
        //   usableDeposit 实际能扣的储值：服务储值、未过期的账户余额之和（与 ConsumeDeposit 同一口径，不含已过期账户）
        public static string? Validate(double amount, double rentTotal, double usableDeposit)
        {
            if (!double.IsFinite(amount) || amount <= 0 || Math.Abs(amount * 100 - Math.Round(amount * 100)) > 0.000001)
                return "储值金额无效";
            amount = Math.Round(amount, 2);
            if (amount > Math.Round(rentTotal, 2)) return "储值金额超过租金";
            if (amount > Math.Round(usableDeposit, 2))
                return "储值余额已变化，请刷新后重试（当前可用于抵扣的储值 ¥" + Math.Round(usableDeposit, 2).ToString("0.00") + "）";
            return null;
        }
    }
}
