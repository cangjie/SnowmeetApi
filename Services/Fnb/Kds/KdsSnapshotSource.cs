using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SnowmeetApi.Services.Fnb.Kds;

public sealed record KdsDish(string Key, string MatchKey, string Name, string Specs, string Attributes,
    string Unit, decimal Quantity, string Category, string Note, bool IsGift, string Station)
{
    /// <summary>烧烤、主食只有「待制作」「已出菜」「已上菜」，不分配菜和炒制。</summary>
    public bool MakeAtOnce => Station == "cook" && (Category is "烧烤" or "主食");
    /// <summary>酒水、饮料不用配、不用炒，点一下就算上菜。</summary>
    public bool ServeAtOnce => Station == "direct" && (Category is "酒水" or "饮料");
    internal string? PreviewKey { get; init; }
}
public sealed record KdsOrder(string Key, string TableNo, DateTimeOffset? OpenedAt, IReadOnlyList<KdsDish> Dishes);
public sealed record KdsSnapshot(string State, DateTimeOffset? LastSuccessfulCollectionAt, IReadOnlyList<KdsOrder> Orders);

public sealed record KdsRefreshStatus(Guid Id, string State, string? Message = null);

public sealed class KdsSnapshotSource(MeituanCollectorTriggerClient collector, IConfiguration config,
    ILogger<KdsSnapshotSource>? logger = null)
{
    sealed record RefreshOutcome(DateTimeOffset FinishedAt, string? Error);
    sealed record RefreshOperation(Guid Id, Task<RefreshOutcome> Task);
    static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(10);
    readonly object _refreshGate = new();
    RefreshOperation? _refresh;
    static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    static readonly Regex PrivateRemark = new(@"(?<!\d)(?:\+?86[ -]?)?(?:1[3-9]\d{9}|0\d{2,3}[- ]?\d{7,8})(?!\d)|手机号|电话|住址|地址|联系人",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly string[] CookCategories =
        ["炒菜", "烧烤", "主食", "意式拿坡里披萨", "草原蒙餐", "汤品", "热卤"];
    static readonly string[] DirectCategories =
        ["酒水", "饮料", "咖啡", "特调饮品", "精酿啤酒", "白酒", "啤酒", "加料", "餐盒"];

    public KdsRefreshStatus StartRefresh()
    {
        lock (_refreshGate)
        {
            // Several kitchen screens can wait for the same collector round.
            if (_refresh == null || (_refresh.Task.IsCompleted &&
                DateTimeOffset.UtcNow - _refresh.Task.GetAwaiter().GetResult().FinishedAt >= RefreshCooldown))
                _refresh = new RefreshOperation(Guid.NewGuid(), RefreshAsync());
            return DescribeRefresh(_refresh);
        }
    }

    public KdsRefreshStatus? GetRefresh(Guid id)
    {
        lock (_refreshGate)
            return _refresh?.Id == id ? DescribeRefresh(_refresh) : null;
    }

    async Task<RefreshOutcome> RefreshAsync()
    {
        try
        {
            // The queued collector request must outlive the short HTTP request from the browser.
            var response = await collector.TriggerTodayAsync(wait: true, fullDay: true);
            var error = response.Data is JsonElement result && result.ValueKind == JsonValueKind.Object
                ? Text(result, "error") : null;
            string? message;
            if (error is "waiting_login" or "need_login")
                message = "美团管家需要重新登录。";
            else if (response.StatusCode == 504)
                message = "等待美团抓取超时，看板会继续自动更新。";
            else if (!response.Ok || response.Data is not JsonElement summary ||
                summary.ValueKind != JsonValueKind.Object || !summary.TryGetProperty("ok", out var ok) ||
                ok.ValueKind != JsonValueKind.True)
                message = "本轮美团抓取未成功，继续显示上次结果。";
            else
                message = null;

            return new(DateTimeOffset.UtcNow, message);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "KDS manual collector refresh failed");
            return new(DateTimeOffset.UtcNow, "本轮美团抓取未成功，继续显示上次结果。");
        }
    }

    static KdsRefreshStatus DescribeRefresh(RefreshOperation operation)
    {
        if (!operation.Task.IsCompleted) return new(operation.Id, "running");
        var outcome = operation.Task.GetAwaiter().GetResult();
        return outcome.Error == null
            ? new(operation.Id, "completed")
            : new(operation.Id, "failed", outcome.Error);
    }

    public async Task<KdsSnapshot> ReadAsync(CancellationToken ct)
    {
        var response = await collector.GetAllUnpaidOrdersCachedAsync(ct: ct);
        if (!response.Ok || response.Data is not JsonElement root ||
            root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("orders", out var orders) ||
            orders.ValueKind != JsonValueKind.Array)
            return new("unavailable", null, []);

        var parsed = MeituanOrderViewService.ParseCollectorUnpaid(root);
        var successfulAt = Date(Text(root, "last_successful_round_at"));
        var healthy = root.TryGetProperty("last_round_ok", out var lastRoundOk) && lastRoundOk.ValueKind == JsonValueKind.True;
        if (!root.TryGetProperty("last_round_ok", out _) && !parsed.waitingLogin)
        {
            // Compatibility with the collector deployed before the KDS metadata was added.
            var status = await collector.GetStatusAsync(ct);
            if (status.Ok && status.Data is JsonElement health && health.ValueKind == JsonValueKind.Object &&
                health.TryGetProperty("last_round", out var lastRound) && lastRound.ValueKind == JsonValueKind.Object &&
                lastRound.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
                Text(lastRound, "at") == parsed.lastRoundAt)
            {
                healthy = !health.TryGetProperty("waiting_login", out var waiting) || waiting.ValueKind != JsonValueKind.True;
                successfulAt = Date(parsed.lastRoundAt);
            }
        }

        var age = DateTimeOffset.UtcNow - successfulAt;
        var fresh = !parsed.waitingLogin && healthy && age is { TotalSeconds: >= -30 and <= 180 };
        return new(fresh ? "ready" : "stale", successfulAt, parsed.orders
            .Where(order => order.status == 200 && order.orderNo.Length > 0)
            .DistinctBy(order => order.orderNo)
            .OrderBy(order => order.CollectorOpenedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(order => order.orderNo, StringComparer.Ordinal)
            .Select(MapOrder)
            .ToArray());
    }

    KdsOrder MapOrder(MeituanOrderViewService.MeituanOrderDetailView order)
    {
        var groups = order.dishes.Where(dish => !dish.isReturned && !dish.CollectorRetreat && dish.count > 0)
            .GroupBy(dish => (Signature: Signature(dish), Identity: dish.ItemNumber)).ToArray();
        var duplicateIds = groups.Where(group => group.Key.Identity.Length > 0)
            .GroupBy(group => group.Key.Identity).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        var dishes = groups.Select(group =>
        {
            var dish = group.First();
            var configuredStation = config[$"Kds:Stations:{dish.categoryName}"];
            var station = configuredStation is "cold" or "cook" or "direct" ? configuredStation
                : dish.categoryName == "凉菜" ? "cold"
                : CookCategories.Contains(dish.categoryName) ? "cook"
                : DirectCategories.Contains(dish.categoryName) ? "direct" : "unknown";
            var stableId = group.Key.Identity.Length > 0 && !duplicateIds.Contains(group.Key.Identity);
            var previewKey = Key(order.orderNo, group.Key.Identity, group.Key.Signature);
            var lineKey = stableId ? Key(order.orderNo, group.Key.Identity) : previewKey;
            return new KdsDish(lineKey, group.Key.Signature, dish.name, dish.specs, dish.attrsText, dish.unit,
                group.Key.Identity.Length == 0 ? group.Sum(item => item.count) : dish.count,
                dish.categoryName, PrivateRemark.IsMatch(dish.comment) ? "" : dish.comment,
                group.Any(item => item.isGift || item.CollectorPresent), station)
            { PreviewKey = stableId ? previewKey : null };
        }).ToArray();

        return new(Key(order.orderNo), order.tableNo.Trim(), order.CollectorOpenedAt, dishes);
    }

    static string Signature(MeituanOrderViewService.MeituanDishView dish) =>
        Key(dish.ProductKey, dish.name, dish.specs, dish.attrsText, dish.unit, dish.categoryName, dish.comment);

    static string Key(params string[] fields) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));

    static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static DateTimeOffset? Date(string? text)
    {
        if (DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(local.DateTime, Beijing);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? timestamp : null;
    }
}
