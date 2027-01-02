using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services.Fnb;

// 美团未结账期间加菜、退菜后，小程序订单的应付跟着变（用户 2026-12-19 定）。已收的钱不动，多出来的是预付余额，不够的要补收。
// 只跟“原来就和美团一致”的订单；店员手动改过金额的、一单对多张美团单的不动，由页面提示差额。
public sealed class RestaurantMeituanFollowService(ApplicationDBContext db)
{
    public sealed record Previous(int Status, decimal Amount, decimal Receivable);
    const string LogScene = "修改餐饮明细";
    const string MemoPrefix = "美团同步应收 ";
    static readonly Regex FollowMemo = new(@"→(\d+(?:\.\d+)?)(?:，含手动追加 (\d+(?:\.\d+)?))?$", RegexOptions.Compiled);
    static readonly Regex RateReason = new(@"^(\d+(?:\.\d+)?)折$", RegexOptions.Compiled);

    static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    static decimal Amt(Discount d) => R2((decimal)d.amount);

    public async Task<bool> FollowAsync(MeituanOrder mt, Previous prev, CancellationToken ct = default)
    {
        // 美团已结账的旧单不动；关闭、作废的美团单可能是并台转台，也不自动清零
        if (prev.Status != 200 || (mt.status != 200 && mt.status != 300)) return false;
        var links = await db.meituanOrderLink.AsNoTracking().Where(l => l.active && l.meituan_order_no == mt.order_no
            && db.order.Any(o => o.id == l.order_id && o.valid == 1 && o.closed == 0)).ToListAsync(ct); // 关掉的测试单不算，不然新单不跟着改价
        if (links.Count != 1 || links[0].match_tier == "ON_ACCOUNT") return false;
        var link = links[0];
        if (await db.meituanOrderLink.AsNoTracking().CountAsync(l => l.active && l.order_id == link.order_id, ct) != 1) return false;

        return await RentAppendOrderLock.Run(db, link.order_id, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == link.order_id && o.type == "餐饮" && o.valid == 1
                && o.closed == 0 && o.order_source == RestaurantOrder.OrderSource, ct);
            var line = await db.restaurantOrder.AsTracking().SingleOrDefaultAsync(r => r.id == link.restaurant_order_id && r.order_id == link.order_id && !r.deleted, ct);
            if (order == null || line?.amount == null || line.entertain == true) return false;
            await db.Entry(order).ReloadAsync(ct);
            await db.Entry(line).ReloadAsync(ct);

            var valid = await db.discount.AsTracking().Where(d => d.order_id == order.id && d.valid == 1).ToListAsync(ct);
            var mini = valid.Where(d => d.sub_biz_type == RestaurantDiscountService.MiniSelfPaySubBizType).OrderBy(d => d.id).ToList();
            var oldMini = mini.Sum(Amt);
            // 店员常在美团的加菜同步过来之前，先在小程序里手动追加同一笔钱（用户 2027-01-02）：追加过的从美团涨的里面扣掉，不再加一次。
            // covered 是以前已经这样扣过的，记在上次同步的日志里
            var table = MeituanOrderSyncService.NormalizeTableNo(line.table_no);
            var appended = R2((await db.restaurantOrder.AsNoTracking().Where(r => r.order_id == order.id && r.id != line.id && !r.deleted
                    && r.amount != null && r.entertain != true).ToListAsync(ct))
                .Where(r => MeituanOrderSyncService.NormalizeTableNo(r.table_no) == table).Sum(r => r.amount!.Value));
            var (known, logged) = await KnownBasesAsync(order.id, line.id, prev, ct);
            var covered = Math.Min(logged, appended);
            var oldBase = R2(line.amount!.Value + oldMini + covered);
            if (!known.Contains(oldBase)) return false;

            // 店员常把小程序里的优惠在美团上照着再做一遍，这部分不能再扣一次：两边都有优惠时只跟原价的变化
            var newBase = R2(mini.Count == 0 || mt.discount == 0m ? mt.receivable : oldBase + mt.amount - prev.Amount);
            if (newBase == oldBase || newBase < 0m) return false;
            var newCovered = covered + Math.Min(appended - covered, Math.Max(0m, newBase - oldBase));
            var newGross = R2(newBase - newCovered);

            var now = DateTime.Now;
            var kept = Recalculate(mini, newBase, mt.latest_json);
            var newMini = kept.Sum(x => x.Amount);
            // 追加的明细比美团剩下的还多、或者优惠大过这条明细：说不清该减哪条，留给店员
            if (newCovered > 0m && newGross < newMini) return false;
            var newAmount = Math.Max(0m, newGross - newMini);
            if (newAmount < line.discount_amount) return false;
            string Snapshot() => JsonSerializer.Serialize(new { line.table_no, line.amount, line.discount_amount, line.entertain, line.checkout_time, line.memo });
            var before = Snapshot();
            foreach (var d in mini)
            {
                var match = kept.FirstOrDefault(x => ReferenceEquals(x.Source, d));
                if (match != null && match.Amount == Amt(d)) continue;
                d.valid = 0; d.update_date = now;
                if (match != null && match.Amount > 0m)
                    db.discount.Add(new Discount { order_id = order.id, biz_type = d.biz_type, sub_biz_type = d.sub_biz_type, amount = (double)match.Amount,
                        memo = d.memo, staff_id = d.staff_id, member_id = d.member_id, valid = 1, create_date = now, update_date = now });
            }
            // 原价只按这条明细的变化量增减，其它明细和优惠不受影响
            order.total_amount = (double)R2((decimal)order.total_amount + (newAmount + newMini) - (oldBase - covered));
            line.amount = newAmount;
            var due = Math.Max(0m, R2((decimal)order.total_amount - valid.Where(d => !mini.Contains(d)).Sum(d => (decimal)d.amount) - newMini));
            var netPaid = await NetPaidAsync(db, order.id, ct);
            ApplyDue(order, due, netPaid, now);

            foreach (var s in await db.restaurantSelfPaySession.AsTracking().Where(x => x.order_id == order.id && !x.stopped && x.submission_json == null).ToListAsync(ct))
                s.stopped = true;
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("restaurant_order", "detail", line.id, LogScene, null, null, before, Snapshot(),
                FormattableString.Invariant($"{MemoPrefix}{oldBase:0.00}→{newBase:0.00}")
                + (newCovered > 0m ? FormattableString.Invariant($"，含手动追加 {newCovered:0.00}") : "")));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        });
    }

    // 应付和已收决定订单还差多少；多收的留作预付余额，不自动退
    public static void ApplyDue(Order order, decimal due, decimal netPaid, DateTime now)
    {
        var remaining = Math.Max(0m, R2(due - netPaid));
        order.paying_amount = (double)remaining;
        order.dealed = remaining > 0m ? 0 : 1;
        order.pay_flow_status = netPaid > 0m ? (remaining > 0m ? Order.PayFlowStatus.待支付 : Order.PayFlowStatus.已支付).ToString() : null;
        order.update_date = now;
    }

    public static async Task<decimal> NetPaidAsync(ApplicationDBContext db, int orderId, CancellationToken ct = default)
    {
        var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.status == "支付成功"
            && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝")).ToListAsync(ct);
        var ids = payments.Select(p => p.id).ToHashSet();
        var refunds = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == orderId && r.state == 1 && ids.Contains(r.payment_id)).ToListAsync(ct);
        return Math.Max(0m, R2(payments.Sum(p => (decimal)p.amount) - refunds.Sum(r => (decimal)r.amount)));
    }

    // 订单金额等于其中任何一个，说明没被人手动改过：变化前的美团应收、出码时的美团应收、上次同步到的应收
    async Task<(HashSet<decimal> known, decimal covered)> KnownBasesAsync(int orderId, int lineId, Previous prev, CancellationToken ct)
    {
        var result = new HashSet<decimal> { R2(prev.Receivable) };
        var session = await db.restaurantSelfPaySession.AsNoTracking().Where(s => s.order_id == orderId).OrderByDescending(s => s.id)
            .Select(s => s.tables_json).FirstOrDefaultAsync(ct);
        if (Controllers.RestaurantSelfPayController.ExtractMtReceivable(session) is decimal issued) result.Add(R2(issued));
        var memo = await db.coreDataModLog.AsNoTracking().Where(l => l.table_name == "restaurant_order" && l.field_name == "detail" && l.key_value == lineId
                && l.scene == LogScene && l.manual_memo != null && l.manual_memo.StartsWith(MemoPrefix))
            .OrderByDescending(l => l.id).Select(l => l.manual_memo).FirstOrDefaultAsync(ct);
        var applied = FollowMemo.Match(memo ?? "");
        if (applied.Success) result.Add(R2(decimal.Parse(applied.Groups[1].Value, CultureInfo.InvariantCulture)));
        return (result, applied.Groups[2].Success ? decimal.Parse(applied.Groups[2].Value, CultureInfo.InvariantCulture) : 0m);
    }

    sealed record Kept(Discount Source, decimal Amount);

    // 打折、整单招待按新菜单重算；赠掉的菜在美团退了就取消这份赠菜；减免、抹零不变。合计不超过原应收
    static List<Kept> Recalculate(List<Discount> mini, decimal newBase, string? latestJson)
    {
        var dishes = ParseDishes(latestJson);
        var active = dishes.Where(d => !d.isReturned && !d.isGift).ToList();
        var rows = new List<Kept>();
        foreach (var d in mini)
        {
            if (d.biz_type == RestaurantDiscountService.GiftBizType && dishes.Any(x => x.name == d.memo))
            {
                var dish = active.FirstOrDefault(x => x.name == d.memo && x.totalPrice == Amt(d));
                if (dish == null) continue;
                active.Remove(dish);
            }
            rows.Add(new Kept(d, Amt(d)));
        }
        bool IsRate(Discount d) => d.biz_type == RestaurantDiscountService.ManualDiscountBizType && RateReason.IsMatch(d.memo ?? "");
        bool IsAll(Discount d) => d.biz_type == RestaurantDiscountService.EntertainBizType && d.memo == "整单招待";
        var excluded = active.Where(x => x.noRateDiscount).Sum(x => x.totalPrice);
        var fixedSum = rows.Where(x => !IsRate(x.Source) && !IsAll(x.Source) && x.Source.biz_type != RestaurantDiscountService.OddmentBizType).Sum(x => x.Amount);
        for (var i = 0; i < rows.Count; i++)
        {
            if (!IsRate(rows[i].Source)) continue;
            var rate = decimal.Parse(RateReason.Match(rows[i].Source.memo!).Groups[1].Value, CultureInfo.InvariantCulture);
            rows[i] = rows[i] with { Amount = rate is > 0m and < 10m ? R2(Math.Max(0m, newBase - fixedSum - excluded) * (1m - rate / 10m)) : rows[i].Amount };
        }
        for (var i = 0; i < rows.Count; i++)
            if (IsAll(rows[i].Source)) rows[i] = rows[i] with { Amount = Math.Max(0m, newBase - rows.Where((_, j) => j != i).Sum(x => x.Amount)) };
        var left = newBase;
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i] = rows[i] with { Amount = Math.Min(rows[i].Amount, left) };
            left -= rows[i].Amount;
        }
        return rows;
    }

    static List<MeituanOrderViewService.MeituanDishView> ParseDishes(string? latestJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(latestJson) ? "{}" : latestJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var detail)
                ? MeituanOrderViewService.ParseDetail(detail).Dishes.ToList() : new();
        }
        catch (JsonException) { return new(); }
    }
}
