using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services.Fnb;

public sealed record SelfPayDiscountItem(string Type, decimal Amount, string? Reason);

public sealed class RestaurantDiscountService
{
    public const string MeituanSyncSubBizType = "meituan_sync";
    public const string MiniSelfPaySubBizType = "mini_selfpay";
    public const string CouponBizType = "餐饮券";
    public const string GiftBizType = "餐饮赠菜";
    public const string EntertainBizType = "餐饮招待";
    public const string ManualDiscountBizType = "餐饮减免";
    public const string OddmentBizType = "餐饮抹零";

    public static readonly IReadOnlySet<string> AllowedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        GiftBizType,
        EntertainBizType,
        ManualDiscountBizType,
        OddmentBizType
    };

    private readonly ApplicationDBContext _db;

    public RestaurantDiscountService(ApplicationDBContext db)
    {
        _db = db;
    }

    public static List<SelfPayDiscountItem> ValidateAndNormalize(IEnumerable<SelfPayDiscountItem>? items)
    {
        var result = new List<SelfPayDiscountItem>();
        if (items == null) return result;

        foreach (var item in items)
        {
            var type = (item.Type ?? string.Empty).Trim();
            if (!AllowedTypes.Contains(type))
            {
                throw new ArgumentException($"不支持的优惠类型: {type}");
            }

            var amount = Math.Round(item.Amount, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0)
            {
                throw new ArgumentException($"优惠金额必须大于 0: {type}");
            }

            var reason = string.IsNullOrWhiteSpace(item.Reason) ? null : item.Reason.Trim();
            if (reason != null && reason.Length > 200)
            {
                reason = reason[..200];
            }

            result.Add(new SelfPayDiscountItem(type, amount, reason));
        }

        return result;
    }

    public async Task ApplyMiniSelfPayDiscountsAsync(
        int orderId,
        decimal billAmount,
        IReadOnlyList<SelfPayDiscountItem> items,
        int staffId,
        CancellationToken ct = default)
    {
        var normalized = ValidateAndNormalize(items);
        var order = await _db.order.AsTracking()
            .Include(o => o.discounts)
            .FirstOrDefaultAsync(o => o.id == orderId, ct);

        if (order == null) return;

        var now = DateTime.Now;
        var existingDiscounts = await _db.discount.AsTracking()
            .Where(d => d.order_id == orderId && d.valid == 1)
            .ToListAsync(ct);

        foreach (var d in existingDiscounts)
        {
            if (d.sub_biz_type == MeituanSyncSubBizType || d.sub_biz_type == MiniSelfPaySubBizType)
            {
                d.valid = 0;
                d.update_date = now;
            }
        }

        foreach (var item in normalized)
        {
            _db.discount.Add(new Discount
            {
                order_id = orderId,
                biz_type = item.Type,
                sub_biz_type = MiniSelfPaySubBizType,
                amount = (double)item.Amount,
                memo = item.Reason ?? "",
                staff_id = staffId,
                member_id = order.member_id,
                valid = 1,
                create_date = now,
                update_date = now
            });
        }

        var preservedOtherDiscounts = existingDiscounts
            .Where(d => d.valid == 1 && d.sub_biz_type != MeituanSyncSubBizType && d.sub_biz_type != MiniSelfPaySubBizType)
            .Sum(d => (decimal)d.amount);
        var totalDiscounts = preservedOtherDiscounts + normalized.Sum(x => x.Amount);

        order.total_amount = (double)Math.Round(billAmount + totalDiscounts, 2, MidpointRounding.AwayFromZero);
        order.entertain = (normalized.Any(x => x.Type == EntertainBizType) ||
                           existingDiscounts.Any(d => d.valid == 1 && d.biz_type == EntertainBizType)) ? 1 : 0;
        order.update_date = now;

        await _db.SaveChangesAsync(ct);
    }

    public async Task<bool> SyncMeituanDiscountsToOrderAsync(
        int orderId,
        MeituanOrder? meituanOrder,
        CancellationToken ct = default)
    {
        if (meituanOrder == null || string.IsNullOrWhiteSpace(meituanOrder.latest_json))
        {
            return false;
        }

        var order = await _db.order.AsTracking()
            .Include(o => o.payments)
            .Include(o => o.discounts)
            .FirstOrDefaultAsync(o => o.id == orderId, ct);

        if (order == null) return false;

        // Read totalCharge before mutating any Discount rows so EF relationship fixup does not alter it.
        var paidOrDue = Math.Round((decimal)order.totalCharge, 2, MidpointRounding.AwayFromZero);

        var existingValid = await _db.discount.AsTracking()
            .Where(d => d.order_id == orderId && d.valid == 1)
            .ToListAsync(ct);

        // Mini-program discounts (anything other than meituan_sync and 餐饮券) always take precedence.
        var hasMiniProgramDiscount = existingValid.Any(d =>
            d.sub_biz_type != MeituanSyncSubBizType &&
            (d.biz_type ?? "").Trim() != CouponBizType);

        if (hasMiniProgramDiscount)
        {
            return false;
        }

        var extracted = ExtractDiscounts(meituanOrder.latest_json, out var waivedByEntertain);
        if (extracted.Count == 0)
        {
            return false;
        }

        var existingSyncKey = existingValid
            .Where(d => d.sub_biz_type == MeituanSyncSubBizType)
            .Select(d => (Type: (d.biz_type ?? "").Trim(), Amount: Math.Round((decimal)d.amount, 2, MidpointRounding.AwayFromZero), Reason: (d.memo ?? "").Trim()))
            .OrderBy(x => x.Type, StringComparer.Ordinal)
            .ThenBy(x => x.Amount)
            .ThenBy(x => x.Reason, StringComparer.Ordinal)
            .ToList();
        var extractedKey = extracted
            .Select(x => (Type: x.Type.Trim(), Amount: Math.Round(x.Amount, 2, MidpointRounding.AwayFromZero), Reason: (x.Reason ?? "").Trim()))
            .OrderBy(x => x.Type, StringComparer.Ordinal)
            .ThenBy(x => x.Amount)
            .ThenBy(x => x.Reason, StringComparer.Ordinal)
            .ToList();
        if (existingSyncKey.Count == extractedKey.Count && existingSyncKey.SequenceEqual(extractedKey))
        {
            return false;
        }

        var now = DateTime.Now;

        // 备注招待、按挂账结的单，美团应收仍是全额，招待的钱要从待收里减掉（用户 2026-12-31）。
        // 上次同步时已经减过的先加回来：明细金额不随招待变，比现在的应付多出来的就是减过的。
        var oldEntertain = existingValid
            .Where(d => d.sub_biz_type == MeituanSyncSubBizType && (d.biz_type ?? "").Trim() == EntertainBizType)
            .Sum(d => Math.Round((decimal)d.amount, 2, MidpointRounding.AwayFromZero));
        var dueChanged = waivedByEntertain > 0m;
        if (oldEntertain > 0m)
        {
            var lines = await _db.restaurantOrder.AsNoTracking().Where(r => r.order_id == orderId && !r.deleted && r.amount != null)
                .Select(r => r.amount!.Value).ToListAsync(ct);
            var coupons = existingValid.Where(d => (d.biz_type ?? "").Trim() == CouponBizType).Sum(d => (decimal)d.amount);
            var restored = Math.Clamp(Math.Round(lines.Sum() - coupons - paidOrDue, 2, MidpointRounding.AwayFromZero), 0m, oldEntertain);
            paidOrDue += restored;
            dueChanged |= restored > 0m;
        }
        paidOrDue = Math.Max(0m, paidOrDue - waivedByEntertain);

        foreach (var d in existingValid.Where(d => d.sub_biz_type == MeituanSyncSubBizType))
        {
            d.valid = 0;
            d.update_date = now;
        }

        foreach (var item in extracted)
        {
            _db.discount.Add(new Discount
            {
                order_id = orderId,
                biz_type = item.Type,
                sub_biz_type = MeituanSyncSubBizType,
                amount = (double)item.Amount,
                memo = item.Reason ?? "",
                member_id = order.member_id,
                valid = 1,
                create_date = now,
                update_date = now
            });
        }

        var couponTotal = existingValid
            .Where(d => d.valid == 1 && (d.biz_type ?? "").Trim() == CouponBizType)
            .Sum(d => (decimal)d.amount);
        var totalDiscounts = couponTotal + extracted.Sum(x => x.Amount);

        order.total_amount = (double)Math.Round(paidOrDue + totalDiscounts, 2, MidpointRounding.AwayFromZero);
        if (extracted.Any(x => x.Type == EntertainBizType))
        {
            order.entertain = 1;
        }
        order.update_date = now;
        if (dueChanged && order.closed == 0)
        {
            RestaurantMeituanFollowService.ApplyDue(order, paidOrDue, await RestaurantMeituanFollowService.NetPaidAsync(_db, orderId, ct), now);
            // 待收变了，原来给顾客的收款码作废；顾客正在付的不拦
            var sessions = await _db.restaurantSelfPaySession.AsTracking()
                .Where(x => x.order_id == orderId && !x.stopped && x.submission_json == null).ToListAsync(ct);
            foreach (var s in sessions) s.stopped = true;
        }

        await _db.SaveChangesAsync(ct);
        return true;
    }

    // 自助收款的优惠、美团同步的优惠都不在明细金额里（明细记的是优惠后的金额），算订单原价时要加回来
    public static bool IsOnTopOfLines(Discount d) => d.sub_biz_type == MeituanSyncSubBizType || d.sub_biz_type == MiniSelfPaySubBizType;

    // 订单详情页改优惠：items 是改完后的完整列表，替换原来的小程序优惠；原价不变，明细金额和应付跟着变。没收款，或预付过但美团还没结账的订单可以改。
    public Task<Order> SetOrderDiscountsAsync(int orderId, int lineId, decimal expectedAmount,
        IEnumerable<SelfPayDiscountItem>? items, int staffId, CancellationToken ct = default)
    {
        List<SelfPayDiscountItem> normalized;
        try { normalized = ValidateAndNormalize(items); }
        catch (ArgumentException ex) { throw new InvalidOperationException(ex.Message); }
        return RentAppendOrderLock.Run(_db, orderId, async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var order = await _db.order.AsTracking().SingleOrDefaultAsync(o => o.id == orderId && o.type == "餐饮"
                && o.valid == 1 && o.order_source == RestaurantOrder.OrderSource, ct);
            if (order == null || order.closed != 0) throw new InvalidOperationException("订单不存在或已关闭");
            if ((order.pay_option ?? "").Trim() == "挂账") throw new InvalidOperationException("挂账订单不能改优惠");
            var payments = await _db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId).ToListAsync(ct);
            var netPaid = await RestaurantMeituanFollowService.NetPaidAsync(_db, orderId, ct);
            // 预付过的单，美团没结账前还能改优惠；结完账再改要走退款
            if (payments.Any(p => p.status == "支付成功"))
            {
                if (!await _db.meituanOrderLink.AsNoTracking().AnyAsync(l => l.active && l.order_id == orderId && l.meituanOrder!.status == 200, ct))
                    throw new InvalidOperationException("订单已收款且美团已结账，不能再改优惠");
                if (await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == orderId && r.state != 1, ct))
                    throw new InvalidOperationException("退款结果尚未确认，请先核查");
            }
            if (payments.Any(p => p.valid == 1 && p.status == "待支付")) throw new InvalidOperationException("当前收款尚未结束，请先完成或取消收款");
            var line = await _db.restaurantOrder.AsTracking().SingleOrDefaultAsync(r => r.id == lineId && r.order_id == orderId && !r.deleted, ct);
            if (line == null) throw new InvalidOperationException("餐饮明细不存在或已删除");
            if (line.amount == null || line.amount != expectedAmount) throw new InvalidOperationException("订单金额已变化，请刷新后重试");
            if (line.entertain == true) throw new InvalidOperationException("该明细已整单招待，不能再改优惠");

            var valid = await _db.discount.AsTracking().Where(d => d.order_id == orderId && d.valid == 1).ToListAsync(ct);
            var replaced = valid.Where(IsOnTopOfLines).ToList();
            var oldMini = replaced.Where(d => d.sub_biz_type == MiniSelfPaySubBizType).Sum(d => Math.Round((decimal)d.amount, 2));
            var synced = replaced.Where(d => d.sub_biz_type == MeituanSyncSubBizType).Sum(d => Math.Round((decimal)d.amount, 2));
            var newMini = normalized.Sum(x => x.Amount);
            var amount = line.amount.Value + oldMini - newMini;
            if (amount < line.discount_amount) throw new InvalidOperationException("优惠合计不能超过账单金额");

            var now = DateTime.Now;
            string Snapshot() => JsonSerializer.Serialize(new { line.table_no, line.amount, line.discount_amount, line.entertain, line.checkout_time, line.memo });
            var before = Snapshot();
            foreach (var d in replaced) { d.valid = 0; d.update_date = now; }
            foreach (var item in normalized)
                _db.discount.Add(new Discount { order_id = orderId, biz_type = item.Type, sub_biz_type = MiniSelfPaySubBizType,
                    amount = (double)item.Amount, memo = item.Reason ?? "", staff_id = staffId, member_id = order.member_id,
                    valid = 1, create_date = now, update_date = now });
            line.amount = amount;
            // 美团同步的优惠作废后不再从原价里扣，原价也要去掉这部分
            order.total_amount = (double)Math.Round((decimal)order.total_amount - synced, 2);
            var others = valid.Where(d => d.valid == 1).ToList();
            var due = Math.Round((decimal)order.total_amount - others.Sum(d => (decimal)d.amount) - newMini, 2);
            if (due < 0) throw new InvalidOperationException("优惠合计不能超过订单应付金额");
            order.entertain = normalized.Any(x => x.Type == EntertainBizType) || others.Any(d => d.biz_type == EntertainBizType) ? 1 : 0;
            RestaurantMeituanFollowService.ApplyDue(order, due, netPaid, now);
            // 金额变了，原来给顾客的收款码作废
            var sessions = await _db.restaurantSelfPaySession.AsTracking().Where(x => x.order_id == orderId && !x.stopped).ToListAsync(ct);
            foreach (var s in sessions) s.stopped = true;
            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("restaurant_order", "detail", line.id, "修改餐饮明细", null, staffId,
                before, Snapshot(), "订单详情改优惠"));
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return order;
        });
    }

    public static List<SelfPayDiscountItem> ExtractDiscountsFromMeituanLatestJson(string latestJson) => ExtractDiscounts(latestJson, out _);

    // waivedByEntertain：备注招待、用挂账结掉的金额，美团没有从应收里减
    private static List<SelfPayDiscountItem> ExtractDiscounts(string latestJson, out decimal waivedByEntertain)
    {
        waivedByEntertain = 0m;
        var list = new List<SelfPayDiscountItem>();
        if (string.IsNullOrWhiteSpace(latestJson)) return list;

        try
        {
            using var doc = JsonDocument.Parse(latestJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("detail", out var detailEl) ||
                detailEl.ValueKind != JsonValueKind.Object)
            {
                return list;
            }

            if (detailEl.TryGetProperty("discountList", out var discountList) &&
                discountList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in discountList.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var yuan = FenToYuan(GetDecimal(item, "discountAmount"));
                    if (yuan <= 0) continue;

                    var typeCode = GetInt(item, "type");
                    var name = GetString(item, "discountInfo")
                        ?? GetString(item, "discountInfoFromDb")
                        ?? GetString(item, "discountName")
                        ?? GetString(item, "name");
                    var bizType = MapMeituanDiscountType(typeCode, name);
                    var reason = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                    list.Add(new SelfPayDiscountItem(bizType, yuan, reason));
                }
            }

            if (detailEl.TryGetProperty("orderBase", out var orderBase) &&
                orderBase.ValueKind == JsonValueKind.Object)
            {
                var oddmentYuan = FenToYuan(GetDecimal(orderBase, "oddment"));
                if (oddmentYuan > 0 && !list.Any(x => x.Type == OddmentBizType))
                {
                    list.Add(new SelfPayDiscountItem(OddmentBizType, oddmentYuan, "美团手动抹零"));
                }

                var comment = GetString(orderBase, "comment");
                if (!string.IsNullOrWhiteSpace(comment) &&
                    comment.Contains("招待", StringComparison.Ordinal) &&
                    !list.Any(x => x.Type == EntertainBizType))
                {
                    decimal entertainFen = 0m;
                    if (detailEl.TryGetProperty("payList", out var payList) &&
                        payList.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in payList.EnumerateArray())
                        {
                            if (p.ValueKind != JsonValueKind.Object) continue;
                            var st = p.TryGetProperty("status", out _) ? GetInt(p, "status") : 1;
                            if (st != 1) continue;
                            var payType = GetInt(p, "payType");
                            var payName = GetString(p, "payTypeName") ?? "";
                            if (payType == 21 || payName.Contains("挂账", StringComparison.Ordinal))
                            {
                                entertainFen += GetDecimal(p, "payed");
                            }
                        }
                    }

                    var entertainYuan = FenToYuan(entertainFen);
                    if (entertainYuan > 0)
                    {
                        waivedByEntertain = entertainYuan;
                        list.Add(new SelfPayDiscountItem(EntertainBizType, entertainYuan, comment.Trim()));
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON
        }

        return list;
    }

    private static decimal FenToYuan(decimal fen) => Math.Round(fen / 100m, 2, MidpointRounding.AwayFromZero);

    private static string MapMeituanDiscountType(int typeCode, string? name)
    {
        if (typeCode == 1 || (!string.IsNullOrEmpty(name) && name.Contains("赠", StringComparison.Ordinal)))
        {
            return GiftBizType;
        }

        if (!string.IsNullOrEmpty(name) && name.Contains("招待", StringComparison.Ordinal))
        {
            return EntertainBizType;
        }

        if (!string.IsNullOrEmpty(name) && name.Contains("抹零", StringComparison.Ordinal))
        {
            return OddmentBizType;
        }

        return ManualDiscountBizType;
    }

    private static decimal GetDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return 0m;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var d)) return d;
        if (val.ValueKind == JsonValueKind.String && decimal.TryParse(val.GetString(), out var ds)) return ds;
        return 0m;
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) return i;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var isVal)) return isVal;
        return 0;
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : null;
    }
}
