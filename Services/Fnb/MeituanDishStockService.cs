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
            public decimal? theoretical_qty { get; set; }
            public decimal? saved_actual_qty { get; set; }
            public decimal? saved_diff_qty { get; set; }
            public string? saved_note { get; set; }
        }

        public sealed class DishStockSnapshotResponse
        {
            public string date { get; set; } = "";
            public string as_of_time { get; set; } = "";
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

        public async Task<DishStockSnapshotResponse> GetSnapshotAsync(
            DateTime? targetDate = null,
            TimeSpan? targetTime = null,
            string? categoriesCsv = null,
            int? stocktakeId = null,
            DateTime? nowOverride = null,
            CancellationToken ct = default)
        {
            DateTime now = nowOverride ?? DateTime.Now;
            DateTime date = (targetDate ?? now.Date).Date;
            bool isToday = date == now.Date;

            var dayStocktakes = await _db.meituanDishStocktake.AsNoTracking()
                .Where(x => x.stocktake_date == date)
                .OrderByDescending(x => x.id)
                .ToListAsync(ct);

            MeituanDishStocktake? selected = null;
            if (stocktakeId.HasValue)
                selected = dayStocktakes.FirstOrDefault(x => x.id == stocktakeId.Value);
            else if (!isToday && !targetTime.HasValue && dayStocktakes.Count > 0)
                selected = dayStocktakes[0];

            DateTime asOfTime;
            bool isRealtime = false;
            if (selected != null)
            {
                asOfTime = selected.as_of_time;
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
                .ToDictionary(g => g.Key, g => g.Last());

            var deltasByKey = deltas
                .GroupBy(x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()))
                .ToDictionary(g => g.Key, g => g.ToList());

            var items = new List<DishStockSnapshotItem>();
            foreach (var kv in metaByKey)
            {
                var key = kv.Key;
                var meta = kv.Value;
                if (filterCats != null && !filterCats.Contains(meta.Cat))
                    continue;

                opsByKey.TryGetValue(key, out var latestOp);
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
                    theoretical_qty = theoretical,
                    saved_actual_qty = savedLine?.actual_qty,
                    saved_diff_qty = savedLine?.diff_qty,
                    saved_note = savedLine?.note
                });
            }

            items = items
                .OrderByDescending(x => x.tracked)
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
                as_of_time = asOfTime.ToString("yyyy-MM-dd HH:mm:ss"),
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
    }
}
