using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Fnb
{
    public sealed class MeituanDishStockService
    {
        readonly ApplicationDBContext _db;

        public MeituanDishStockService(ApplicationDBContext db)
        {
            _db = db;
        }

        public sealed class StocktakeBrief
        {
            public int id { get; set; }
            public string stocktake_date { get; set; } = "";
            public string as_of_time { get; set; } = "";
            public string categories { get; set; } = "";
            public int staff_id { get; set; }
            public string staff_name { get; set; } = "";
            public string? remark { get; set; }
            public int total_items { get; set; }
            public int diff_items { get; set; }
            public string create_date { get; set; } = "";
        }

        public sealed class DishStockSnapshotItem
        {
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string dish_tag { get; set; } = "";
            public string category_name { get; set; } = "";
            public string? unit_name { get; set; }
            public bool tracked { get; set; }
            public string? plan_type { get; set; }
            public string? anchor_time { get; set; }
            public decimal? anchor_qty { get; set; }
            public decimal deduct_qty { get; set; }
            public decimal return_qty { get; set; }
            /// <summary>上一个营业日（所选日期前一天 9 点到当天 9 点）的扣减和退库</summary>
            public decimal prev_deduct_qty { get; set; }
            public decimal prev_return_qty { get; set; }
            /// <summary>按时间段查询时才有：期内入库（总数调高）、出库（扣减 + 总数调低）、退库（退菜）；从没设过总数的菜为 null</summary>
            public decimal? in_qty { get; set; }
            public decimal? out_qty { get; set; }
            public decimal? period_return_qty { get; set; }
            public decimal? theoretical_qty { get; set; }
            public decimal? saved_actual_qty { get; set; }
            public decimal? saved_diff_qty { get; set; }
            public string? saved_note { get; set; }
            public int? sort_order { get; set; }
            /// <summary>店里给菜起的简称，没设为 null</summary>
            public string? short_name { get; set; }
        }

        public sealed class SaveDishShortNameItem
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? short_name { get; set; }
        }

        public sealed class SaveDishShortNameRequest
        {
            public List<SaveDishShortNameItem> items { get; set; } = new();
        }

        public sealed class SaveDishSortItem
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            public int sort_order { get; set; }
        }

        public sealed class SaveDishSortRequest
        {
            public List<SaveDishSortItem> items { get; set; } = new();
        }

        public sealed class DishStockSnapshotResponse
        {
            public string date { get; set; } = "";
            /// <summary>按时间段查询时的统计起点</summary>
            public string? period_start { get; set; }
            public string as_of_time { get; set; } = "";
            public string prev_date { get; set; } = "";
            public bool is_today { get; set; }
            public bool is_realtime { get; set; }
            public string categories { get; set; } = "";
            public List<string> available_categories { get; set; } = new();
            public string? last_sync_at { get; set; }
            public string? refresh_warning { get; set; }
            public StocktakeBrief? selected_stocktake { get; set; }
            public List<StocktakeBrief> day_stocktakes { get; set; } = new();
            public List<DishStockSnapshotItem> items { get; set; } = new();
        }

        public sealed class SaveStocktakeLineInput
        {
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? category_name { get; set; }
            public string? unit_name { get; set; }
            public string? anchor_time { get; set; }
            public decimal? anchor_qty { get; set; }
            public decimal deduct_qty { get; set; }
            public decimal return_qty { get; set; }
            public decimal? theoretical_qty { get; set; }
            public decimal? actual_qty { get; set; }
            public string? note { get; set; }
        }

        public sealed class SaveStocktakeRequest
        {
            public string stocktake_date { get; set; } = "";
            public string? as_of_time { get; set; }
            public string? categories { get; set; }
            public string? remark { get; set; }
            public List<SaveStocktakeLineInput> lines { get; set; } = new();
        }

        static List<string>? ParseCategories(string? csv, out string normalized)
        {
            string raw = (csv ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                normalized = "饮料,酒水";
                return new List<string> { "饮料", "酒水" };
            }
            if (raw.Equals("all", StringComparison.OrdinalIgnoreCase) || raw == "全部")
            {
                normalized = "全部";
                return null;
            }
            var list = raw.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct()
                .ToList();
            if (list.Count == 0)
            {
                normalized = "饮料,酒水";
                return new List<string> { "饮料", "酒水" };
            }
            normalized = string.Join(",", list);
            return list;
        }

        static StocktakeBrief ToBrief(MeituanDishStocktake s) => new()
        {
            id = s.id,
            stocktake_date = s.stocktake_date.ToString("yyyy-MM-dd"),
            as_of_time = s.as_of_time.ToString("yyyy-MM-dd HH:mm:ss"),
            categories = s.categories,
            staff_id = s.staff_id,
            staff_name = s.staff_name,
            remark = s.remark,
            total_items = s.total_items,
            diff_items = s.diff_items,
            create_date = s.create_date.ToString("yyyy-MM-dd HH:mm:ss")
        };

        static int CategoryOrder(string? cat) => (cat ?? "") switch
        {
            "饮料" => 0,
            "酒水" => 1,
            _ => 2
        };

        /// <summary>营业日从早上 9 点算到次日 9 点</summary>
        const int BizStartHour = 9;

        static DateTime BizDayStart(DateTime time) => time.AddHours(-BizStartHour).Date.AddHours(BizStartHour);

        // 期内出入库。和库存推算同一口径：只有设了总数的时候扣减才算数。
        // 取消设置后再设总数，和取消前最后的库存比，不把整个总数都算成入库。
        static (decimal? In, decimal? Out, decimal? Return) PeriodFlow(
            IEnumerable<MeituanDishOutStockOp> ops, IEnumerable<MeituanDishOutStockDelta> deltas, DateTime start, DateTime end)
        {
            var timeline = ops.Where(o => o.op_time <= end)
                .Select(o => (Time: o.op_time, Order: 0, Id: o.id, Op: (MeituanDishOutStockOp?)o, Delta: (MeituanDishOutStockDelta?)null))
                .Concat(deltas.Where(d => d.window_start <= end)
                    .Select(d => (Time: d.window_start, Order: 1, Id: d.id, Op: (MeituanDishOutStockOp?)null, Delta: (MeituanDishOutStockDelta?)d)))
                .OrderBy(x => x.Time).ThenBy(x => x.Order).ThenBy(x => x.Id);
            bool tracked = false, everTracked = false;
            decimal stock = 0m, inQty = 0m, outQty = 0m, returnQty = 0m;
            foreach (var x in timeline)
            {
                decimal add = 0m, sub, ret = 0m;
                if (x.Op != null)
                {
                    tracked = string.Equals(x.Op.plan_type.Trim(), "按总数设置", StringComparison.Ordinal) && x.Op.set_qty.HasValue;
                    if (!tracked) continue;
                    everTracked = true;
                    decimal change = x.Op.set_qty!.Value - stock;
                    add = Math.Max(change, 0m);
                    sub = Math.Max(-change, 0m);
                }
                else
                {
                    if (!tracked) continue;
                    ret = x.Delta!.return_qty;
                    sub = x.Delta.deduct_qty;
                }
                stock += add - sub + ret;
                if (x.Time < start) continue;
                inQty += add;
                outQty += sub;
                returnQty += ret;
            }
            return everTracked ? (inQty, outQty, returnQty) : (null, null, null);
        }

        /// <param name="rangeStart">给了就按时间段查：从这天 9 点到 targetDate 次日 9 点（没到就算到现在）</param>
        public async Task<DishStockSnapshotResponse> GetSnapshotAsync(
            DateTime? targetDate = null,
            TimeSpan? targetTime = null,
            string? categoriesCsv = null,
            int? stocktakeId = null,
            DateTime? nowOverride = null,
            CancellationToken ct = default,
            DateTime? rangeStart = null)
        {
            DateTime now = nowOverride ?? DateTime.Now;
            DateTime date = (targetDate ?? now.Date).Date;
            DateTime? firstDate = rangeStart?.Date;
            if (firstDate > date) firstDate = date;
            DateTime rangeEnd = date.AddDays(1).AddHours(BizStartHour);
            bool isToday = firstDate.HasValue ? rangeEnd > now : date == now.Date;
            DateTime listFrom = firstDate ?? date;

            var dayStocktakes = await _db.meituanDishStocktake.AsNoTracking()
                .Where(x => x.stocktake_date >= listFrom && x.stocktake_date <= date)
                .OrderByDescending(x => x.id)
                .ToListAsync(ct);

            MeituanDishStocktake? selected = null;
            if (stocktakeId.HasValue)
                selected = dayStocktakes.FirstOrDefault(x => x.id == stocktakeId.Value);
            else if (!firstDate.HasValue && !isToday && !targetTime.HasValue && dayStocktakes.Count > 0)
                selected = dayStocktakes[0];

            DateTime asOfTime;
            bool isRealtime = false;
            if (selected != null)
            {
                asOfTime = selected.as_of_time;
            }
            else if (firstDate.HasValue)
            {
                isRealtime = isToday;
                asOfTime = isToday ? now : rangeEnd.AddSeconds(-1);
            }
            else if (targetTime.HasValue)
            {
                asOfTime = date.Add(targetTime.Value);
            }
            else if (isToday)
            {
                asOfTime = now;
                isRealtime = true;
            }
            else
            {
                asOfTime = date.AddHours(9);
            }

            DateTime? periodStart = firstDate?.AddHours(BizStartHour);
            // 以前半夜存的盘点记在自然日上，盘点时刻早于当天 9 点，从那个营业日算起
            if (selected != null && periodStart > asOfTime) periodStart = BizDayStart(asOfTime);

            var filterCats = ParseCategories(categoriesCsv, out string normalizedCats);

            var ops = await _db.meituanDishOutStockOp.AsNoTracking()
                .Where(x => x.op_time <= asOfTime)
                .OrderBy(x => x.op_time)
                .ThenBy(x => x.id)
                .ToListAsync(ct);

            var deltas = await _db.meituanDishOutStockDelta.AsNoTracking()
                .Where(x => x.window_start <= asOfTime)
                .ToListAsync(ct);

            var metaByKey = new Dictionary<(string Code, string Tag), (string Name, string Cat, string? Unit)>();
            var allCats = new HashSet<string>(StringComparer.Ordinal);

            foreach (var d in deltas)
            {
                var key = (d.dish_code.Trim(), (d.dish_tag ?? "").Trim());
                string cat = (d.category_name ?? "").Trim();
                if (!string.IsNullOrEmpty(cat)) allCats.Add(cat);
                metaByKey[key] = (d.dish_name.Trim(), cat, metaByKey.TryGetValue(key, out var prev) ? prev.Unit : null);
            }
            foreach (var op in ops)
            {
                var key = (op.dish_code.Trim(), (op.dish_tag ?? "").Trim());
                string cat = (op.category_name ?? "").Trim();
                if (!string.IsNullOrEmpty(cat)) allCats.Add(cat);
                metaByKey[key] = (op.dish_name.Trim(), cat, string.IsNullOrWhiteSpace(op.unit_name) ? null : op.unit_name.Trim());
            }

            Dictionary<(string Code, string Tag), MeituanDishStocktakeLine>? savedLineMap = null;
            if (selected != null)
            {
                var savedLines = await _db.meituanDishStocktakeLine.AsNoTracking()
                    .Where(x => x.stocktake_id == selected.id)
                    .ToListAsync(ct);
                savedLineMap = new Dictionary<(string Code, string Tag), MeituanDishStocktakeLine>();
                foreach (var l in savedLines)
                {
                    var key = (l.dish_code.Trim(), (l.dish_tag ?? "").Trim());
                    savedLineMap[key] = l;
                    if (!metaByKey.ContainsKey(key))
                    {
                        string cat = (l.category_name ?? "").Trim();
                        if (!string.IsNullOrEmpty(cat)) allCats.Add(cat);
                        metaByKey[key] = (l.dish_name.Trim(), cat, l.unit_name);
                    }
                }
            }

            var opsByKey = ops
                .GroupBy(x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()))
                .ToDictionary(g => g.Key, g => g.ToList());

            var deltasByKey = deltas
                .GroupBy(x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()))
                .ToDictionary(g => g.Key, g => g.ToList());

            DateTime prevEnd = date.AddHours(9);
            DateTime prevStart = prevEnd.AddDays(-1);
            var items = new List<DishStockSnapshotItem>();
            foreach (var kv in metaByKey)
            {
                var key = kv.Key;
                var meta = kv.Value;
                if (filterCats != null && !filterCats.Contains(meta.Cat))
                    continue;

                opsByKey.TryGetValue(key, out var opList);
                var latestOp = opList?[^1];
                bool tracked = latestOp != null &&
                               string.Equals(latestOp.plan_type.Trim(), "按总数设置", StringComparison.Ordinal) &&
                               latestOp.set_qty.HasValue;

                decimal deduct = 0m;
                decimal ret = 0m;
                decimal? theoretical = null;
                if (tracked && latestOp != null)
                {
                    DateTime anchorTime = latestOp.op_time;
                    if (deltasByKey.TryGetValue(key, out var dList))
                    {
                        foreach (var d in dList)
                        {
                            if (d.window_start >= anchorTime && d.window_start <= asOfTime)
                            {
                                deduct += d.deduct_qty;
                                ret += d.return_qty;
                            }
                        }
                    }
                    theoretical = latestOp.set_qty!.Value - deduct + ret;
                }

                var prevDay = deltasByKey.TryGetValue(key, out var all)
                    ? all.Where(d => d.window_start >= prevStart && d.window_start < prevEnd).ToList()
                    : new List<MeituanDishOutStockDelta>();

                var flow = periodStart.HasValue
                    ? PeriodFlow(opList ?? new(), all ?? new(), periodStart.Value, asOfTime)
                    : (In: null, Out: null, Return: null);

                MeituanDishStocktakeLine? savedLine = null;
                savedLineMap?.TryGetValue(key, out savedLine);

                items.Add(new DishStockSnapshotItem
                {
                    dish_code = key.Code,
                    dish_name = meta.Name,
                    dish_tag = key.Tag,
                    category_name = meta.Cat,
                    unit_name = meta.Unit,
                    tracked = tracked,
                    plan_type = latestOp?.plan_type,
                    anchor_time = latestOp?.op_time.ToString("yyyy-MM-dd HH:mm:ss"),
                    anchor_qty = tracked ? latestOp!.set_qty : null,
                    deduct_qty = deduct,
                    return_qty = ret,
                    prev_deduct_qty = prevDay.Sum(d => d.deduct_qty),
                    prev_return_qty = prevDay.Sum(d => d.return_qty),
                    in_qty = flow.In,
                    out_qty = flow.Out,
                    period_return_qty = flow.Return,
                    theoretical_qty = theoretical,
                    saved_actual_qty = savedLine?.actual_qty,
                    saved_diff_qty = savedLine?.diff_qty,
                    saved_note = savedLine?.note
                });
            }

            var sortRows = await _db.meituanDishStockSort.AsNoTracking().ToListAsync(ct);
            var sortMap = new Dictionary<(string code, string tag), int>();
            foreach (var s in sortRows)
                sortMap[(s.dish_code ?? "", s.dish_tag ?? "")] = s.sort_order;
            foreach (var it in items)
            {
                if (sortMap.TryGetValue((it.dish_code, it.dish_tag), out int order))
                    it.sort_order = order;
            }

            var shortNames = (await _db.meituanDishShortName.AsNoTracking().ToListAsync(ct))
                .ToDictionary(x => (x.dish_code, x.dish_tag), x => x.short_name);
            foreach (var it in items)
                it.short_name = shortNames.GetValueOrDefault((it.dish_code, it.dish_tag));

            items = items
                .OrderBy(x => x.sort_order.HasValue ? 0 : 1)
                .ThenBy(x => x.sort_order ?? int.MaxValue)
                .ThenByDescending(x => x.tracked)
                .ThenBy(x => CategoryOrder(x.category_name))
                .ThenBy(x => x.category_name, StringComparer.Ordinal)
                .ThenBy(x => x.dish_name, StringComparer.Ordinal)
                .ToList();

            var latestDeltaEnd = await _db.meituanDishOutStockDelta.AsNoTracking()
                .OrderByDescending(x => x.window_end)
                .Select(x => (DateTime?)x.window_end)
                .FirstOrDefaultAsync(ct);
            var latestOpCap = await _db.meituanDishOutStockOp.AsNoTracking()
                .OrderByDescending(x => x.captured_at)
                .Select(x => (DateTime?)x.captured_at)
                .FirstOrDefaultAsync(ct);
            DateTime? lastSync = latestDeltaEnd ?? latestOpCap;

            var orderedCats = allCats
                .OrderBy(c => CategoryOrder(c))
                .ThenBy(c => c, StringComparer.Ordinal)
                .ToList();

            return new DishStockSnapshotResponse
            {
                date = date.ToString("yyyy-MM-dd"),
                period_start = periodStart?.ToString("yyyy-MM-dd HH:mm:ss"),
                as_of_time = asOfTime.ToString("yyyy-MM-dd HH:mm:ss"),
                prev_date = prevStart.ToString("yyyy-MM-dd"),
                is_today = isToday,
                is_realtime = isRealtime,
                categories = normalizedCats,
                available_categories = orderedCats,
                last_sync_at = lastSync?.ToString("yyyy-MM-dd HH:mm:ss"),
                selected_stocktake = selected != null ? ToBrief(selected) : null,
                day_stocktakes = dayStocktakes.Select(ToBrief).ToList(),
                items = items
            };
        }

        public async Task<StocktakeBrief> SaveStocktakeAsync(
            int staffId,
            string staffName,
            SaveStocktakeRequest body,
            CancellationToken ct = default)
        {
            if (body == null ||
                !DateTime.TryParseExact((body.stocktake_date ?? "").Trim(), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var stDate))
                throw new ArgumentException("stocktake_date 必须为 yyyy-MM-dd 格式", nameof(body));

            DateTime now = DateTime.Now;
            DateTime asOf = DateTime.TryParse((body.as_of_time ?? "").Trim(), out var parsedAsOf)
                ? parsedAsOf
                : now;

            var validLines = (body.lines ?? new List<SaveStocktakeLineInput>())
                .Where(l => l != null && !string.IsNullOrWhiteSpace(l.dish_code) && l.actual_qty.HasValue)
                .ToList();
            if (validLines.Count == 0)
                throw new ArgumentException("请至少录入一项实盘数量", nameof(body));

            var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                int diffItems = 0;
                var entity = new MeituanDishStocktake
                {
                    stocktake_date = stDate.Date,
                    as_of_time = asOf,
                    categories = string.IsNullOrWhiteSpace(body.categories) ? "饮料,酒水" : body.categories.Trim(),
                    staff_id = staffId,
                    staff_name = (staffName ?? "").Trim(),
                    remark = string.IsNullOrWhiteSpace(body.remark) ? null : body.remark.Trim(),
                    total_items = validLines.Count,
                    diff_items = 0,
                    create_date = now,
                    update_date = now
                };

                foreach (var src in validLines)
                {
                    decimal? diff = src.theoretical_qty.HasValue
                        ? src.actual_qty!.Value - src.theoretical_qty.Value
                        : null;
                    if (diff.HasValue && diff.Value != 0m)
                        diffItems++;

                    DateTime? anchorDt = DateTime.TryParse(src.anchor_time?.Trim(), out var aDt) ? aDt : null;
                    entity.lines.Add(new MeituanDishStocktakeLine
                    {
                        dish_code = src.dish_code.Trim(),
                        dish_name = (src.dish_name ?? "").Trim(),
                        dish_tag = (src.dish_tag ?? "").Trim(),
                        category_name = string.IsNullOrWhiteSpace(src.category_name) ? null : src.category_name.Trim(),
                        unit_name = string.IsNullOrWhiteSpace(src.unit_name) ? null : src.unit_name.Trim(),
                        anchor_time = anchorDt,
                        anchor_qty = src.anchor_qty,
                        deduct_qty = src.deduct_qty,
                        return_qty = src.return_qty,
                        theoretical_qty = src.theoretical_qty,
                        actual_qty = src.actual_qty,
                        diff_qty = diff,
                        note = string.IsNullOrWhiteSpace(src.note) ? null : src.note.Trim(),
                        create_date = now
                    });
                }

                entity.diff_items = diffItems;
                _db.meituanDishStocktake.Add(entity);
                await _db.SaveChangesAsync(ct);
                if (tx != null)
                    await tx.CommitAsync(ct);

                return ToBrief(entity);
            }
            finally
            {
                if (tx != null)
                    await tx.DisposeAsync();
            }
        }

        public async Task<int> SaveSortAsync(
            int staffId,
            string staffName,
            SaveDishSortRequest body,
            CancellationToken ct = default)
        {
            var valid = (body?.items ?? new List<SaveDishSortItem>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.dish_code) && x.sort_order > 0)
                .ToList();
            if (valid.Count == 0)
                throw new ArgumentException("请至少提供一条有效排序记录", nameof(body));

            var dedup = new Dictionary<(string code, string tag), (int SortOrder, int Index)>();
            for (int i = 0; i < valid.Count; i++)
            {
                var x = valid[i];
                dedup[(x.dish_code.Trim(), (x.dish_tag ?? "").Trim())] = (x.sort_order, i);
            }

            var submittedOrdered = dedup
                .OrderBy(kv => kv.Value.SortOrder)
                .ThenBy(kv => kv.Value.Index)
                .Select(kv => kv.Key)
                .ToList();
            var submittedSet = new HashSet<(string code, string tag)>(submittedOrdered);

            DateTime now = DateTime.Now;
            string trimmedStaff = (staffName ?? "").Trim();
            var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var existing = await _db.meituanDishStockSort.AsTracking()
                    .OrderBy(x => x.sort_order)
                    .ThenBy(x => x.id)
                    .ToListAsync(ct);
                var byKey = existing.ToDictionary(x => (x.dish_code ?? "", x.dish_tag ?? ""));

                int nextOrder = 1;
                foreach (var key in submittedOrdered)
                {
                    if (byKey.TryGetValue(key, out var row))
                    {
                        row.sort_order = nextOrder++;
                        row.updated_staff_id = staffId;
                        row.updated_staff_name = trimmedStaff;
                        row.update_date = now;
                    }
                    else
                    {
                        _db.meituanDishStockSort.Add(new MeituanDishStockSort
                        {
                            dish_code = key.code,
                            dish_tag = key.tag,
                            sort_order = nextOrder++,
                            updated_staff_id = staffId,
                            updated_staff_name = trimmedStaff,
                            update_date = now
                        });
                    }
                }

                foreach (var row in existing)
                {
                    var key = (row.dish_code ?? "", row.dish_tag ?? "");
                    if (submittedSet.Contains(key))
                        continue;

                    if (row.sort_order != nextOrder)
                    {
                        row.sort_order = nextOrder;
                        row.update_date = now;
                    }
                    nextOrder++;
                }

                await _db.SaveChangesAsync(ct);
                if (tx != null)
                    await tx.CommitAsync(ct);
                return submittedOrdered.Count;
            }
            finally
            {
                if (tx != null)
                    await tx.DisposeAsync();
            }
        }

        /// <summary>只改提交的菜；简称留空表示取消简称</summary>
        public async Task<int> SaveShortNamesAsync(
            int staffId,
            string staffName,
            SaveDishShortNameRequest body,
            CancellationToken ct = default)
        {
            var submitted = new Dictionary<(string code, string tag), string>();
            foreach (var x in body?.items ?? new List<SaveDishShortNameItem>())
            {
                if (x == null || string.IsNullOrWhiteSpace(x.dish_code)) continue;
                string name = (x.short_name ?? "").Trim();
                if (name.Length > 20) throw new ArgumentException("简称最多 20 个字", nameof(body));
                submitted[(x.dish_code.Trim(), (x.dish_tag ?? "").Trim())] = name;
            }
            if (submitted.Count == 0)
                throw new ArgumentException("没有要保存的简称", nameof(body));

            var existing = (await _db.meituanDishShortName.AsTracking().ToListAsync(ct))
                .ToDictionary(x => (x.dish_code, x.dish_tag));
            foreach (var (key, name) in submitted)
            {
                existing.TryGetValue(key, out var row);
                if (name.Length == 0)
                {
                    if (row != null) _db.meituanDishShortName.Remove(row);
                    continue;
                }
                if (row == null)
                {
                    row = new MeituanDishShortName { dish_code = key.code, dish_tag = key.tag };
                    _db.meituanDishShortName.Add(row);
                }
                row.short_name = name;
                row.updated_staff_id = staffId;
                row.updated_staff_name = (staffName ?? "").Trim();
                row.update_date = DateTime.Now;
            }
            await _db.SaveChangesAsync(ct);
            return submitted.Count;
        }

        public async Task<List<StocktakeBrief>> GetStocktakeHistoryAsync(
            DateTime startDate,
            DateTime endDate,
            CancellationToken ct = default)
        {
            var s = startDate.Date;
            var e = endDate.Date;
            var list = await _db.meituanDishStocktake.AsNoTracking()
                .Where(x => x.stocktake_date >= s && x.stocktake_date <= e)
                .OrderByDescending(x => x.stocktake_date)
                .ThenByDescending(x => x.id)
                .Take(100)
                .ToListAsync(ct);
            return list.Select(ToBrief).ToList();
        }

        public sealed class DishStockHistoryEvent
        {
            public string event_type { get; set; } = "";
            public string event_time { get; set; } = "";
            public string? window_end { get; set; }
            public string title { get; set; } = "";
            public string? operator_name { get; set; }
            public decimal? set_qty { get; set; }
            public decimal? deduct_qty { get; set; }
            public decimal? return_qty { get; set; }
            public decimal? net_change { get; set; }
            public decimal? stock_before { get; set; }
            public decimal? stock_after { get; set; }
            public decimal? actual_qty { get; set; }
            public decimal? theoretical_qty { get; set; }
            public decimal? diff_qty { get; set; }
            public string? note { get; set; }
        }

        /// <summary>小程序订单关联的美团单里的这个菜，一笔一条：item_time 点单（对应扣减），return_time 退菜（对应退库）</summary>
        public sealed class DishOrderLine
        {
            public int order_id { get; set; }
            public string order_code { get; set; } = "";
            public string meituan_order_no { get; set; } = "";
            public string table_name { get; set; } = "";
            public decimal qty { get; set; }
            public string item_time { get; set; } = "";
            public string? return_time { get; set; }
        }

        public sealed class DishStockHistoryResponse
        {
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string dish_tag { get; set; } = "";
            public string? category_name { get; set; }
            public string? unit_name { get; set; }
            public bool tracked { get; set; }
            public decimal? current_stock { get; set; }
            public List<DishStockHistoryEvent> events { get; set; } = new();
            public List<DishOrderLine> order_lines { get; set; } = new();
            /// <summary>没有关联小程序订单的美团单里这道菜的每一笔，只用来显示桌号；null 表示没查到采集机。</summary>
            public List<DishOrderLine>? unlinked_lines { get; set; }
        }

        public async Task<DishStockHistoryResponse> GetDishHistoryAsync(
            string dishCode,
            string? dishTag = null,
            int days = 30,
            bool includeTest = false,
            CancellationToken ct = default)
        {
            string code = (dishCode ?? "").Trim();
            if (string.IsNullOrEmpty(code))
                throw new ArgumentException("dishCode 不能为空", nameof(dishCode));
            string tag = (dishTag ?? "").Trim();
            bool hasTag = tag.Length > 0;

            var ops = await _db.meituanDishOutStockOp.AsNoTracking()
                .Where(x => x.dish_code == code && (!hasTag || x.dish_tag == tag))
                .OrderBy(x => x.op_time)
                .ThenBy(x => x.id)
                .ToListAsync(ct);

            var deltas = await _db.meituanDishOutStockDelta.AsNoTracking()
                .Where(x => x.dish_code == code && (!hasTag || x.dish_tag == tag) && (x.deduct_qty != 0m || x.return_qty != 0m))
                .OrderBy(x => x.window_start)
                .ThenBy(x => x.id)
                .ToListAsync(ct);

            var stocktakes = await _db.meituanDishStocktakeLine.AsNoTracking()
                .Include(x => x.stocktake)
                .Where(x => x.dish_code == code && (!hasTag || x.dish_tag == tag) && x.actual_qty != null)
                .ToListAsync(ct);

            var timeline = new List<(DateTime Time, int Priority, int Id, string Kind, object Raw)>();
            foreach (var op in ops)
                timeline.Add((op.op_time, 0, op.id, "op", op));
            foreach (var d in deltas)
                timeline.Add((d.window_start, 1, d.id, "delta", d));
            foreach (var st in stocktakes)
            {
                if (st.stocktake != null)
                    timeline.Add((st.stocktake.as_of_time, 2, st.id, "stocktake", st));
            }

            timeline = timeline
                .OrderBy(x => x.Time)
                .ThenBy(x => x.Priority)
                .ThenBy(x => x.Id)
                .ToList();

            string dishName = "";
            string? catName = null;
            string? unitName = null;
            string resolvedTag = tag;
            bool tracked = false;
            decimal? runningStock = null;
            var built = new List<(DateTime Time, DishStockHistoryEvent Ev)>();

            foreach (var item in timeline)
            {
                if (item.Kind == "op")
                {
                    var op = (MeituanDishOutStockOp)item.Raw;
                    dishName = op.dish_name;
                    catName = op.category_name ?? catName;
                    unitName = op.unit_name ?? unitName;
                    if (!hasTag && string.IsNullOrEmpty(resolvedTag)) resolvedTag = op.dish_tag;

                    decimal? before = runningStock;
                    if (string.Equals(op.plan_type.Trim(), "按总数设置", StringComparison.Ordinal) && op.set_qty.HasValue)
                    {
                        tracked = true;
                        runningStock = op.set_qty.Value;
                        built.Add((item.Time, new DishStockHistoryEvent
                        {
                            event_type = "op_set",
                            event_time = op.op_time.ToString("yyyy-MM-dd HH:mm:ss"),
                            title = "按总数设置",
                            operator_name = op.operator_name,
                            set_qty = op.set_qty.Value,
                            stock_before = before,
                            stock_after = runningStock
                        }));
                    }
                    else
                    {
                        tracked = false;
                        runningStock = null;
                        built.Add((item.Time, new DishStockHistoryEvent
                        {
                            event_type = "op_cancel",
                            event_time = op.op_time.ToString("yyyy-MM-dd HH:mm:ss"),
                            title = op.plan_type,
                            operator_name = op.operator_name,
                            stock_before = before,
                            stock_after = null
                        }));
                    }
                }
                else if (item.Kind == "delta")
                {
                    var d = (MeituanDishOutStockDelta)item.Raw;
                    if (string.IsNullOrEmpty(dishName)) dishName = d.dish_name;
                    catName ??= d.category_name;
                    if (!hasTag && string.IsNullOrEmpty(resolvedTag)) resolvedTag = d.dish_tag;

                    decimal net = d.return_qty - d.deduct_qty;
                    decimal? before = runningStock;
                    if (tracked && runningStock.HasValue)
                        runningStock = runningStock.Value + net;

                    built.Add((item.Time, new DishStockHistoryEvent
                    {
                        event_type = "delta",
                        event_time = d.window_start.ToString("yyyy-MM-dd HH:mm:ss"),
                        window_end = d.window_end.ToString("yyyy-MM-dd HH:mm:ss"),
                        title = d.deduct_qty > 0 && d.return_qty > 0 ? "沽清扣减/退库" : (d.return_qty > 0 ? "沽清退库" : "沽清扣减"),
                        deduct_qty = d.deduct_qty,
                        return_qty = d.return_qty,
                        net_change = net,
                        stock_before = before,
                        stock_after = runningStock
                    }));
                }
                else
                {
                    var l = (MeituanDishStocktakeLine)item.Raw;
                    var st = l.stocktake!;
                    if (string.IsNullOrEmpty(dishName)) dishName = l.dish_name;
                    catName ??= l.category_name;
                    unitName ??= l.unit_name;

                    built.Add((item.Time, new DishStockHistoryEvent
                    {
                        event_type = "stocktake",
                        event_time = st.as_of_time.ToString("yyyy-MM-dd HH:mm:ss"),
                        title = "小程序盘点",
                        operator_name = st.staff_name,
                        actual_qty = l.actual_qty,
                        theoretical_qty = l.theoretical_qty,
                        diff_qty = l.diff_qty,
                        note = l.note ?? st.remark
                    }));
                }
            }

            DateTime? cutoff = days > 0 ? DateTime.Now.Date.AddDays(-days) : null;
            var events = built
                .Select((x, idx) => (x.Time, idx, x.Ev))
                .Where(x => !cutoff.HasValue || x.Time >= cutoff.Value)
                .OrderByDescending(x => x.idx)
                .Select(x => x.Ev)
                .ToList();

            return new DishStockHistoryResponse
            {
                dish_code = code,
                dish_name = dishName,
                dish_tag = resolvedTag,
                category_name = catName,
                unit_name = unitName,
                tracked = tracked,
                current_stock = runningStock,
                events = events,
                order_lines = await LoadLinkedOrderLinesAsync(code, cutoff, includeTest, ct)
            };
        }

        async Task<List<DishOrderLine>> LoadLinkedOrderLinesAsync(string code, DateTime? cutoff, bool includeTest, CancellationToken ct)
        {
            // 跨营业日的单按开单时间多往前取两天，再按每一笔的时间精确筛
            DateTime? orderFrom = cutoff?.AddDays(-2);
            var rows = await (from l in _db.meituanOrderLink.AsNoTracking()
                              join o in _db.order.AsNoTracking() on l.order_id equals o.id
                              join m in _db.meituanOrder.AsNoTracking() on l.meituan_order_id equals m.id
                              where l.active && o.valid == 1 && (o.is_test == 0 || (includeTest && o.is_test == 1))
                                    && (orderFrom == null || m.order_time == null || m.order_time >= orderFrom)
                                    && m.latest_json.Contains(code)
                              orderby l.id
                              select new { l.meituan_order_id, o.id, o.code, m.order_no, m.table_no, m.raw_table_name, m.latest_json })
                .ToListAsync(ct);

            var result = new List<DishOrderLine>();
            // 一张美团单关联多张小程序单（分开付款）时只算一次，单号都列出来
            foreach (var g in rows.GroupBy(x => x.meituan_order_id))
            {
                var first = g.First();
                string codes = string.Join("、", g.Select(x => (x.code ?? "").Trim()).Where(x => x.Length > 0).Distinct());
                string table = string.IsNullOrWhiteSpace(first.table_no) ? MeituanOrderSyncService.NormalizeTableNo(first.raw_table_name) : first.table_no!;
                foreach (var line in MeituanOrderViewService.ReadDishTimeLines(first.latest_json, code))
                {
                    if (cutoff.HasValue && line.ItemTime < cutoff.Value && !(line.ReturnTime >= cutoff.Value)) continue;
                    result.Add(new DishOrderLine
                    {
                        order_id = first.id,
                        order_code = codes,
                        meituan_order_no = first.order_no,
                        table_name = table,
                        qty = line.Qty,
                        item_time = line.ItemTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        return_time = line.ReturnTime?.ToString("yyyy-MM-dd HH:mm:ss")
                    });
                }
            }
            return result.OrderBy(x => x.item_time, StringComparer.Ordinal).ToList();
        }
    }
}
