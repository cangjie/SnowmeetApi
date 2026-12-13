using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>
/// 判断订单售出的卡是否均已无有效使用。实际退款必须在持有订单锁和卡锁时重新调用。
/// </summary>
public static class CardOrderRefundEligibility
{
    public sealed record Result(bool CanRefund, string? Reason, int[] CardIds);

    public static async Task<Result> EvaluateAsync(ApplicationDBContext db, int orderId)
    {
        var saleRows = await db.retail.AsNoTracking()
            .Where(r => r.order_id == orderId && r.valid == 1 && (r.punch_card_id != null
                || db.product.Any(p => p.id == r.product_id && db.category.Any(c => c.code == p.category_code
                    && (c.name == "次卡" || c.name == "季卡")))))
            .Select(r => new { r.id, r.punch_card_id }).ToListAsync();

        if (saleRows.Count == 0)
            return new Result(false, "未找到订单售卡记录", Array.Empty<int>());
        if (saleRows.Any(r => r.punch_card_id == null))
            return new Result(false, "订单售卡记录不完整，请联系管理员核对", Array.Empty<int>());

        int[] cardIds = saleRows.Select(r => r.punch_card_id!.Value).OrderBy(id => id).ToArray();
        if (cardIds.Distinct().Count() != cardIds.Length)
            return new Result(false, "订单售卡记录重复，请联系管理员核对", cardIds);

        var cards = await db.punchCard.AsNoTracking().Where(c => cardIds.Contains(c.id))
            .Select(c => new { c.id, c.source_retail_id, c.total, c.punches, c.is_refund, c.refund_pending }).ToListAsync();
        if (cards.Count != cardIds.Length || saleRows.Any(r => !cards.Any(c =>
                c.id == r.punch_card_id && c.source_retail_id == r.id)))
            return new Result(false, "订单售卡与会员卡不一致，请联系管理员核对", cardIds);
        if (cards.Any(c => c.is_refund))
            return new Result(false, "订单中的卡已退款，请联系管理员核对", cardIds);
        if (cards.Any(c => c.refund_pending))
            return new Result(false, "订单中的卡正在退款处理中", cardIds);
        var uses = await db.punchCardUsed.AsNoTracking().Where(u => cardIds.Contains(u.card_id) && u.valid).ToListAsync();
        if (cards.Any(c => (c.punches ?? 0) != 0) || uses.Count > 0)
        {
            // 仅允许刚购卡用于本单、尚未开展养护的核销；其他订单或不一致的卡余额仍不可整单退款。
            var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1);
            var cares = await db.care.AsNoTracking().Where(c => c.order_id == orderId && c.valid == 1).ToListAsync();
            int[] careIds = cares.Select(c => c.id).ToArray();
            var tasks = await db.careTask.AsNoTracking().Where(t => careIds.Contains(t.care_id)).ToListAsync();
            bool onlyThisUnworkedCare = order != null && CareCardSaleService.IsSingleOrder(order)
                && cares.Count > 0 && cares.All(c => !c.is_cancel)
                && CareRefundClosureService.HasOnlySafetyWork(tasks)
                && uses.All(u => u.order_id == orderId && u.biz_type == "养护"
                    && cares.Any(c => c.id == u.biz_id && c.use_card && c.card_id == u.card_id))
                && cards.All(c => (c.punches ?? 0) == (c.total == null ? 0 : uses.Where(u => u.card_id == c.id).Sum(u => u.punch_count)));
            if (!onlyThisUnworkedCare)
                return new Result(false, "订单中的卡仍有其他使用记录或养护已开始，请先核对", cardIds);
        }

        return new Result(true, null, cardIds);
    }
}
