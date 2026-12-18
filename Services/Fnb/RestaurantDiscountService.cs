using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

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

        var extracted = ExtractDiscountsFromMeituanLatestJson(meituanOrder.latest_json);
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

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public static List<SelfPayDiscountItem> ExtractDiscountsFromMeituanLatestJson(string latestJson)
    {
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
