using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SnowmeetApi.Services.Fnb.Kds;

public sealed record KdsDishView(KdsDish Dish, decimal Pending, decimal Prepared, decimal Cooking, decimal Ready,
    decimal Served, int Version, bool CanServe, IReadOnlyList<KdsCompletion> Completions);
public sealed record KdsOrderView(string Key, string TableNo, DateTimeOffset? OpenedAt, IReadOnlyList<KdsDishView> Dishes);
public sealed record KdsBatchPortion(string DishKey, string TableNo, decimal Quantity);
public sealed record KdsBatchView(Guid Id, string Name, string Unit, IReadOnlyList<KdsBatchPortion> Portions);
public sealed record KdsTableStatus(string Key, string Status, DateTimeOffset? WaitingSince);
public sealed record KdsBoard(string State, DateTimeOffset? LastSuccessfulCollectionAt,
    IReadOnlyList<KdsOrderView> Orders, IReadOnlyList<KdsBatchView> Batches, IReadOnlyList<KdsTableStatus> Tables);
public sealed record KdsPortion(string DishKey, decimal Quantity, int Version);
public sealed record KdsDishCommand(Guid RequestId, string Action, KdsPortion Portion, string? Stage = null);
public sealed record KdsRowStep(string Stage, KdsPortion Portion);
public sealed record KdsRowCommand(Guid RequestId, IReadOnlyList<KdsRowStep>? Steps);
public sealed record KdsBatchCommand(Guid RequestId, IReadOnlyList<KdsPortion>? Portions = null, Guid? BatchId = null);

public sealed class KdsBoardService(IKdsStateStore store, TimeProvider? clock = null)
{
    static readonly TimeSpan CompletionRetention = TimeSpan.FromMinutes(5);
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    sealed record Line(KdsOrder Order, KdsDish Dish, KdsDishProgress Progress);

    public KdsBoard View(KdsSnapshot snapshot) => store.Update(state =>
    {
        var now = _clock.GetUtcNow();
        var fresh = snapshot.State == "ready" && snapshot.LastSuccessfulCollectionAt >= (state.LastSnapshotAt ?? DateTimeOffset.MinValue);
        var lines = ReadLines(state, snapshot, fresh, now);
        if (fresh) Cleanup(state, snapshot.LastSuccessfulCollectionAt!.Value);
        var currentKeys = lines.Select(line => line.Dish.Key).ToHashSet();
        var visible = lines.Select(line => (OrderKey: line.Order.Key, line.Order.TableNo, line.Order.OpenedAt,
                Dish: ToView(line.Dish, line.Progress, CanServe(line, lines), now)))
            .Concat(state.Dishes.Values
                .Where(progress => progress.LineInfo != null && !currentKeys.Contains(progress.LineInfo.Dish.Key) &&
                    progress.Completions.Any(completion => completion.ExpiresAt > now))
                .Select(progress =>
                {
                    var info = progress.LineInfo!;
                    return (info.OrderKey, info.TableNo, info.OpenedAt,
                        Dish: new KdsDishView(info.Dish, 0, 0, 0, 0, progress.Served, progress.Version, false,
                            progress.Completions.Where(completion => completion.ExpiresAt > now).ToArray()));
                }));
        var orders = visible.Where(item => item.Dish.Pending + item.Dish.Prepared + item.Dish.Cooking + item.Dish.Ready > 0 ||
                item.Dish.Completions.Count > 0)
            .GroupBy(item => (item.OrderKey, item.TableNo, item.OpenedAt))
            .OrderBy(group => group.Key.OpenedAt ?? DateTimeOffset.MaxValue)
            .Select(group => new KdsOrderView(group.Key.OrderKey, group.Key.TableNo, group.Key.OpenedAt,
                group.Select(item => item.Dish).ToArray())).ToArray();
        var batches = lines.SelectMany(line => line.Progress.Cooking.Select(batch => (line, batch)))
            .GroupBy(entry => entry.batch.Key)
            .Select(entries => new KdsBatchView(entries.Key, entries.First().line.Dish.Name,
                entries.First().line.Dish.Unit, entries.Select(entry => new KdsBatchPortion(
                    entry.line.Dish.Key, entry.line.Order.TableNo, entry.batch.Value)).ToArray())).ToArray();
        // The table status must still count portions that have already faded out of the matrix.
        var tables = lines.GroupBy(line => string.IsNullOrEmpty(line.Order.TableNo) ? line.Order.Key : line.Order.TableNo)
            .Select(group =>
            {
                var pending = group.Where(line => line.Progress.Served < line.Dish.Quantity).ToArray();
                var status = pending.Length == 0 ? "served"
                    : group.Any(line => line.Progress.Served > 0) ? "partial" : "waiting";
                return new KdsTableStatus(group.Key, status, pending.Min(line => line.Order.OpenedAt));
            }).ToArray();
        return new KdsBoard(fresh ? "ready" : snapshot.State == "unavailable" ? "unavailable" : "stale",
            snapshot.LastSuccessfulCollectionAt, orders, batches, tables);
    });

    public string? Move(KdsSnapshot snapshot, KdsDishCommand command) =>
        Apply(snapshot, command.RequestId, command, lines =>
        {
            var line = FindPortion(lines, command.Portion);
            if (line == null) return "菜品或数量已变化，请刷新后再操作";
            var progress = line.Progress;
            var quantity = command.Portion.Quantity;
            switch (command.Action)
            {
                case "advance":
                case "rollback":
                    var error = Step(line, lines, command, quantity);
                    if (error != null) return error;
                    break;
                case "prepare" when progress.Pending >= quantity:
                    progress.Pending -= quantity;
                    progress.Prepared += quantity;
                    break;
                case "ready" when (line.Dish.Station is "cold" or "direct") && progress.Prepared >= quantity:
                    progress.Prepared -= quantity;
                    progress.Ready += quantity;
                    break;
                case "serve" when progress.Ready >= quantity:
                    if (!CanServe(line, lines)) return "请先上这桌的凉菜";
                    progress.Ready -= quantity;
                    progress.Served += quantity;
                    AddCompletion(progress, "served", quantity, _clock.GetUtcNow());
                    break;
                default:
                    return "当前状态不支持此操作";
            }
            progress.Version++;
            return null;
        });

    static readonly string[] RowStages = ["ready", "cooking", "prepared", "pending"];

    /// <summary>同一道菜各桌一起前进一步：先全部检查，有一条不行就都不动。</summary>
    public string? AdvanceRow(KdsSnapshot snapshot, KdsRowCommand command) =>
        Apply(snapshot, command.RequestId, command, lines =>
        {
            var steps = command.Steps;
            if (steps == null || steps.Count == 0 || steps.Any(step => step?.Portion == null || !RowStages.Contains(step.Stage)) ||
                steps.Select(step => (step.Portion.DishKey, step.Stage)).Distinct().Count() != steps.Count)
                return "没有可以前进的菜品";
            var selected = steps.Select(step => (step.Stage, step.Portion.Quantity, Line: FindPortion(lines, step.Portion))).ToArray();
            var matchKey = selected[0].Line?.Dish.MatchKey;
            foreach (var (stage, quantity, line) in selected)
            {
                if (line == null || line.Dish.MatchKey != matchKey) return "菜品或数量已变化，请刷新后再操作";
                var progress = line.Progress;
                var available = stage switch
                {
                    "ready" => progress.Ready,
                    "cooking" => progress.Cooking.Values.Sum(),
                    "prepared" => progress.Prepared,
                    _ => progress.Pending
                };
                if (available < quantity) return "菜品或数量已变化，请刷新后再操作";
                if (stage == "ready" && !CanServe(line, lines)) return "请先上这桌的凉菜";
                if (stage is "prepared" or "cooking" && line.Dish.Station is not ("cook" or "cold" or "direct"))
                    return "请先确认这道菜的分类";
            }
            // 从最靠后的状态开始，免得刚前进的份数又被算一次
            foreach (var (stage, quantity, line) in selected.OrderBy(step => Array.IndexOf(RowStages, step.Stage)))
            {
                var portion = new KdsPortion(line!.Dish.Key, quantity, line.Progress.Version);
                var error = Step(line, lines, new(command.RequestId, "advance", portion, stage), quantity);
                if (error != null) throw new InvalidOperationException(error); // 不保存，整行都不动
            }
            foreach (var line in selected.Select(step => step.Line!).Distinct()) line.Progress.Version++;
            return null;
        });

    string? Step(Line line, Line[] lines, KdsDishCommand command, decimal quantity)
    {
        var progress = line.Progress;
        var isCooked = line.Dish.Station == "cook";
        var isDirect = line.Dish.Station is "cold" or "direct";
        var forward = command.Action == "advance";
        if (line.Dish.ServeAtOnce && (forward ? command.Stage is "pending" or "prepared" or "ready" : command.Stage == "served"))
            return ServeAtOnce(progress, command.Stage!, quantity, forward);
        switch (command.Stage, forward)
        {
            case ("pending", true) when line.Dish.MakeAtOnce && progress.Pending >= quantity:
                progress.Pending -= quantity;
                progress.Ready += quantity;
                break;
            // 改版前已经点到「已配菜」的烧烤，也是下一步就出菜
            case ("prepared", true) when line.Dish.MakeAtOnce && progress.Prepared >= quantity:
                progress.Prepared -= quantity;
                progress.Ready += quantity;
                break;
            case ("ready", false) when line.Dish.MakeAtOnce && progress.Ready >= quantity:
                progress.Ready -= quantity;
                progress.Pending += quantity;
                break;
            case ("pending", true) when progress.Pending >= quantity:
                progress.Pending -= quantity;
                progress.Prepared += quantity;
                break;
            case ("prepared", true) when progress.Prepared >= quantity && (isCooked || isDirect):
                progress.Prepared -= quantity;
                if (isCooked) progress.Cooking.Add(command.RequestId, quantity);
                else progress.Ready += quantity;
                break;
            case ("cooking", true) when isCooked && progress.Cooking.Values.Sum() >= quantity:
                RemoveCooking(progress, quantity);
                progress.Ready += quantity;
                break;
            case ("ready", true) when progress.Ready >= quantity:
                if (!CanServe(line, lines)) return "请先上这桌的凉菜";
                progress.Ready -= quantity;
                progress.Served += quantity;
                AddCompletion(progress, "served", quantity, _clock.GetUtcNow());
                break;
            case ("prepared", false) when progress.Prepared >= quantity:
                progress.Prepared -= quantity;
                progress.Pending += quantity;
                break;
            case ("cooking", false) when isCooked && progress.Cooking.Values.Sum() >= quantity:
                RemoveCooking(progress, quantity);
                progress.Prepared += quantity;
                break;
            case ("ready", false) when progress.Ready >= quantity && (isCooked || isDirect):
                progress.Ready -= quantity;
                if (isCooked) progress.Cooking.Add(command.RequestId, quantity);
                else progress.Prepared += quantity;
                break;
            case ("served", false) when progress.Served >= quantity:
                if (!TakeBackServed(progress, quantity)) return "已超出上菜回退时限";
                progress.Ready += quantity;
                break;
            default:
                return "当前状态无法推进或回退";
        }
        return null;
    }

    // 酒水、饮料只有「没上」和「已上菜」；改版前已经配好、出好的也直接上菜
    string? ServeAtOnce(KdsDishProgress progress, string stage, decimal quantity, bool forward)
    {
        if (!forward)
        {
            if (progress.Served < quantity) return "当前状态无法推进或回退";
            if (!TakeBackServed(progress, quantity)) return "已超出上菜回退时限";
            progress.Pending += quantity;
            return null;
        }
        var available = stage == "pending" ? progress.Pending : stage == "prepared" ? progress.Prepared : progress.Ready;
        if (available < quantity) return "当前状态无法推进或回退";
        if (stage == "pending") progress.Pending -= quantity;
        else if (stage == "prepared") progress.Prepared -= quantity;
        else progress.Ready -= quantity;
        progress.Served += quantity;
        AddCompletion(progress, "served", quantity, _clock.GetUtcNow());
        return null;
    }

    bool TakeBackServed(KdsDishProgress progress, decimal quantity)
    {
        var now = _clock.GetUtcNow();
        if (progress.Completions.Where(item => item.Status == "served" && item.ExpiresAt > now)
            .Sum(item => item.Quantity) < quantity)
            return false;
        RemoveServedCompletions(progress, quantity, now);
        progress.Served -= quantity;
        return true;
    }

    static void RemoveCooking(KdsDishProgress progress, decimal quantity)
    {
        foreach (var id in progress.Cooking.Keys.ToArray())
        {
            var removed = Math.Min(quantity, progress.Cooking[id]);
            progress.Cooking[id] -= removed;
            if (progress.Cooking[id] == 0) progress.Cooking.Remove(id);
            quantity -= removed;
            if (quantity == 0) break;
        }
    }

    public string? Batch(KdsSnapshot snapshot, KdsBatchCommand command) =>
        Apply(snapshot, command.RequestId, command, lines =>
        {
            if (command.BatchId is { } batchId)
            {
                if (command.Portions != null) return "一次只能开炒或出锅";
                var cooking = lines.Where(line => line.Progress.Cooking.ContainsKey(batchId)).ToArray();
                if (cooking.Length == 0) return "这锅已完成或所选菜品已退单";
                foreach (var line in cooking)
                {
                    line.Progress.Cooking.Remove(batchId, out var quantity);
                    line.Progress.Ready += quantity;
                    line.Progress.Version++;
                }
                return null;
            }

            var portions = command.Portions;
            if (portions == null || portions.Count == 0 ||
                portions.Select(portion => portion.DishKey).Distinct().Count() != portions.Count)
                return "请为每条菜品选择一次份数";
            var selected = portions.Select(portion => (Portion: portion, Line: FindPortion(lines, portion))).ToArray();
            var matchKey = selected[0].Line?.Dish.MatchKey;
            if (selected.Any(entry => entry.Line == null || entry.Line.Dish.Station != "cook" ||
                entry.Line.Dish.MatchKey != matchKey || entry.Line.Progress.Prepared < entry.Portion.Quantity))
                return "规格或已配菜份数已变化，请重新选锅";
            foreach (var (portion, line) in selected)
            {
                line!.Progress.Prepared -= portion.Quantity;
                line.Progress.Cooking.Add(command.RequestId, portion.Quantity);
                line.Progress.Version++;
            }
            return null;
        });

    string? Apply<T>(KdsSnapshot snapshot, Guid requestId, T command, Func<Line[], string?> action)
    {
        if (requestId == Guid.Empty) return "缺少操作编号";
        return store.Update(state =>
        {
            var payload = JsonSerializer.Serialize(command);
            if (state.Receipts.TryGetValue(requestId, out var receipt))
                return receipt.Payload == payload ? null : "操作编号已使用，请刷新后重试";
            if (snapshot.State != "ready" || snapshot.LastSuccessfulCollectionAt is not { } capturedAt ||
                capturedAt < state.LastSnapshotAt)
                return "美团数据未更新，请等采集恢复";
            var lines = ReadLines(state, snapshot, true, _clock.GetUtcNow());
            var error = action(lines);
            if (error == null) state.Receipts[requestId] = new(payload, DateTimeOffset.UtcNow);
            Cleanup(state, capturedAt);
            return error;
        });
    }

    static Line? FindPortion(Line[] lines, KdsPortion portion) => portion.Quantity <= 0 ? null :
        lines.FirstOrDefault(line => line.Dish.Key == portion.DishKey && line.Progress.Version == portion.Version);

    static bool CanServe(Line line, Line[] lines)
    {
        if (line.Dish.Station is "cold" or "direct") return true;
        if (line.Dish.Station != "cook" || string.IsNullOrWhiteSpace(line.Order.TableNo)) return false;
        // 同桌有凉菜时，任意一道凉菜上了桌，热菜就能上（同桌多单合并判断）
        var cold = lines.Where(other => other.Order.TableNo == line.Order.TableNo &&
            other.Dish.Station is "cold" or "unknown").ToArray();
        return cold.Length == 0 || cold.Any(other => other.Progress.Served > 0);
    }

    static KdsDishView ToView(KdsDish dish, KdsDishProgress progress, bool canServe, DateTimeOffset now) =>
        new(dish, progress.Pending, progress.Prepared, progress.Cooking.Values.Sum(), progress.Ready,
            progress.Served, progress.Version, canServe,
            progress.Completions.Where(completion => completion.ExpiresAt > now).ToArray());

    static void AddCompletion(KdsDishProgress progress, string status, decimal quantity, DateTimeOffset now) =>
        progress.Completions.Add(new(status, quantity, now + CompletionRetention));

    static void Reconcile(KdsDishProgress progress, decimal quantity, DateTimeOffset now)
    {
        var returned = progress.Total - quantity;
        var servedBefore = progress.Served;
        progress.Reconcile(quantity);
        progress.Version++;
        if (returned <= 0) return;

        RemoveServedCompletions(progress, servedBefore - progress.Served, now);
        AddCompletion(progress, "returned", returned, now);
    }

    static void RemoveServedCompletions(KdsDishProgress progress, decimal quantity, DateTimeOffset now)
    {
        for (var i = progress.Completions.Count - 1; i >= 0 && quantity > 0; i--)
        {
            var completion = progress.Completions[i];
            if (completion.Status != "served" || completion.ExpiresAt <= now) continue;
            var removed = Math.Min(quantity, completion.Quantity);
            quantity -= removed;
            if (removed == completion.Quantity) progress.Completions.RemoveAt(i);
            else progress.Completions[i] = completion with { Quantity = completion.Quantity - removed };
        }
    }

    static Line[] ReadLines(KdsProgressState state, KdsSnapshot snapshot, bool fresh, DateTimeOffset now)
    {
        var lines = new List<Line>();
        var seenAt = snapshot.LastSuccessfulCollectionAt ?? DateTimeOffset.MinValue;
        foreach (var order in snapshot.Orders)
        {
            foreach (var dish in order.Dishes)
            {
                if (!state.Dishes.TryGetValue(dish.Key, out var progress))
                {
                    if (fresh && dish.PreviewKey is { } previous && state.Dishes.Remove(previous, out var saved))
                        progress = saved;
                    else
                        progress = new KdsDishProgress { Pending = dish.Quantity, LastSeen = seenAt };
                    if (fresh) state.Dishes.Add(dish.Key, progress);
                }
                if (fresh)
                {
                    if (progress.Total != dish.Quantity) Reconcile(progress, dish.Quantity, now);
                    progress.LastSeen = seenAt;
                    progress.LineInfo = new(order.Key, order.TableNo, order.OpenedAt, dish);
                }
                lines.Add(new Line(order, dish, progress));
            }
        }
        if (fresh)
        {
            var activeOrders = snapshot.Orders.Select(order => order.Key).ToHashSet();
            var currentKeys = lines.Select(line => line.Dish.Key).ToHashSet();
            foreach (var (key, progress) in state.Dishes)
            {
                progress.Completions.RemoveAll(completion => completion.ExpiresAt <= now);
                // Disappearing orders may be settled. A disappearing line within an active order is a return.
                if (progress.LineInfo != null && activeOrders.Contains(progress.LineInfo.OrderKey) &&
                    !currentKeys.Contains(key) && progress.Total > 0)
                    Reconcile(progress, 0, now);
            }
            state.LastSnapshotAt = seenAt;
        }
        return lines.ToArray();
    }

    static void Cleanup(KdsProgressState state, DateTimeOffset seenAt)
    {
        foreach (var key in state.Dishes.Where(entry => entry.Value.LastSeen < seenAt.AddDays(-7)).Select(entry => entry.Key).ToArray())
            state.Dishes.Remove(key);
        foreach (var key in state.Receipts.Where(entry => entry.Value.At < seenAt.AddDays(-1)).Select(entry => entry.Key).ToArray())
            state.Receipts.Remove(key);
    }
}
