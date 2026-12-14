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
    public sealed class MeituanDishOutStockSyncService
    {
        readonly ApplicationDBContext _db;

        public MeituanDishOutStockSyncService(ApplicationDBContext db)
        {
            _db = db;
        }

        public sealed class SyncDishOutStockItem
        {
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? category_name { get; set; }
            public decimal deduct_qty { get; set; }
            public decimal return_qty { get; set; }
            public int out_stock_count { get; set; }
            public string? raw_json { get; set; }
        }

        public sealed class SyncDishOutStockRequest
        {
            public string stat_date { get; set; } = "";
            public string? window_start { get; set; }
            public string? window_end { get; set; }
            public string? captured_at { get; set; }
            public List<SyncDishOutStockItem> items { get; set; } = new();
        }

        public sealed class SyncDishOutStockResult
        {
            public string stat_date { get; set; } = "";
            public int received { get; set; }
            public int inserted { get; set; }
            public int updated { get; set; }
            public int deleted { get; set; }
            public int total_saved { get; set; }
        }

        static bool TryParseDate(string? raw, out DateTime date)
        {
            if (!string.IsNullOrWhiteSpace(raw) &&
                DateTime.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                date = date.Date;
                return true;
            }
            date = default;
            return false;
        }

        static DateTime ParseDateTimeOr(string? raw, DateTime fallback)
        {
            if (!string.IsNullOrWhiteSpace(raw) && DateTime.TryParse(raw.Trim(), out var dt))
                return dt;
            return fallback;
        }

        static string TrimMax(string? value, int maxLen)
        {
            string s = (value ?? "").Trim();
            return s.Length <= maxLen ? s : s[..maxLen];
        }

        public async Task<SyncDishOutStockResult> SyncBatchAsync(SyncDishOutStockRequest body, CancellationToken ct = default)
        {
            if (body == null || !TryParseDate(body.stat_date, out var statDate))
                throw new ArgumentException("stat_date 必须为 yyyy-MM-dd 格式", nameof(body));

            DateTime defaultStart = statDate.AddDays(-1).AddHours(9);
            DateTime defaultEnd = statDate.AddHours(8).AddMinutes(59).AddSeconds(59);
            DateTime windowStart = ParseDateTimeOr(body.window_start, defaultStart);
            DateTime windowEnd = ParseDateTimeOr(body.window_end, defaultEnd);
            DateTime now = DateTime.Now;
            DateTime capturedAt = ParseDateTimeOr(body.captured_at, now);

            var rawItems = body.items ?? new List<SyncDishOutStockItem>();
            var deduped = new Dictionary<(string Code, string Tag), SyncDishOutStockItem>();
            foreach (var item in rawItems)
            {
                if (item == null) continue;
                string code = TrimMax(item.dish_code, 64);
                if (string.IsNullOrEmpty(code)) continue;
                string tag = TrimMax(item.dish_tag, 128);
                deduped[(code, tag)] = item;
            }

            var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var existing = await _db.meituanDishOutStock
                    .AsTracking()
                    .Where(x => x.stat_date == statDate)
                    .ToListAsync(ct);
                var existingByKey = existing.ToDictionary(
                    x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()),
                    x => x);

                int inserted = 0;
                int updated = 0;
                foreach (var kv in deduped)
                {
                    var key = kv.Key;
                    var src = kv.Value;
                    string name = TrimMax(src.dish_name, 200);
                    string? cat = string.IsNullOrWhiteSpace(src.category_name) ? null : TrimMax(src.category_name, 128);

                    if (existingByKey.TryGetValue(key, out var row))
                    {
                        row.window_start = windowStart;
                        row.window_end = windowEnd;
                        row.dish_name = name;
                        row.category_name = cat;
                        row.deduct_qty = src.deduct_qty;
                        row.return_qty = src.return_qty;
                        row.out_stock_count = src.out_stock_count;
                        row.raw_json = src.raw_json;
                        row.captured_at = capturedAt;
                        row.update_date = now;
                        updated++;
                    }
                    else
                    {
                        _db.meituanDishOutStock.Add(new MeituanDishOutStock
                        {
                            stat_date = statDate,
                            window_start = windowStart,
                            window_end = windowEnd,
                            dish_code = key.Code,
                            dish_name = name,
                            dish_tag = key.Tag,
                            category_name = cat,
                            deduct_qty = src.deduct_qty,
                            return_qty = src.return_qty,
                            out_stock_count = src.out_stock_count,
                            raw_json = src.raw_json,
                            captured_at = capturedAt,
                            create_date = now,
                            update_date = now
                        });
                        inserted++;
                    }
                }

                var toDelete = existing
                    .Where(x => !deduped.ContainsKey((x.dish_code.Trim(), (x.dish_tag ?? "").Trim())))
                    .ToList();
                if (toDelete.Count > 0)
                    _db.meituanDishOutStock.RemoveRange(toDelete);

                await _db.SaveChangesAsync(ct);
                if (tx != null)
                    await tx.CommitAsync(ct);

                return new SyncDishOutStockResult
                {
                    stat_date = statDate.ToString("yyyy-MM-dd"),
                    received = rawItems.Count,
                    inserted = inserted,
                    updated = updated,
                    deleted = toDelete.Count,
                    total_saved = deduped.Count
                };
            }
            finally
            {
                if (tx != null)
                    await tx.DisposeAsync();
            }
        }

        public sealed class SyncOpItem
        {
            public string op_time { get; set; } = "";
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? category_name { get; set; }
            public string? spec_name { get; set; }
            public string? unit_name { get; set; }
            public string plan_type { get; set; } = "";
            public decimal? set_qty { get; set; }
            public string? operator_name { get; set; }
            public string? raw_json { get; set; }
        }

        public sealed class SyncDeltaSlice
        {
            public string window_start { get; set; } = "";
            public string window_end { get; set; } = "";
            public bool is_anchor_split { get; set; }
            public List<SyncDishOutStockItem> items { get; set; } = new();
        }

        public sealed class SyncRealtimeRequest
        {
            public string? captured_at { get; set; }
            public List<SyncOpItem> ops { get; set; } = new();
            public List<SyncDeltaSlice> deltas { get; set; } = new();
        }

        public sealed class SyncRealtimeResult
        {
            public int ops_inserted { get; set; }
            public int ops_updated { get; set; }
            public int slices_processed { get; set; }
            public int delta_inserted { get; set; }
            public int delta_updated { get; set; }
            public int delta_deleted { get; set; }
        }

        public async Task<SyncRealtimeResult> SyncRealtimeAsync(SyncRealtimeRequest body, CancellationToken ct = default)
        {
            if (body == null)
                throw new ArgumentException("请求体不能为空", nameof(body));

            DateTime now = DateTime.Now;
            DateTime capturedAt = ParseDateTimeOr(body.captured_at, now);
            var res = new SyncRealtimeResult();

            var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                // 1. 幂等写入操作流水 (meituan_dish_out_stock_op)
                var dedupOps = new Dictionary<(DateTime OpTime, string Code, string Tag, string PlanType), SyncOpItem>();
                foreach (var op in body.ops ?? new List<SyncOpItem>())
                {
                    if (op == null) continue;
                    if (!DateTime.TryParse(op.op_time?.Trim(), out var opTime)) continue;
                    string code = TrimMax(op.dish_code, 64);
                    string planType = TrimMax(op.plan_type, 64);
                    if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(planType)) continue;
                    string tag = TrimMax(op.dish_tag, 128);
                    dedupOps[(opTime, code, tag, planType)] = op;
                }

                if (dedupOps.Count > 0)
                {
                    DateTime minOp = dedupOps.Keys.Min(k => k.OpTime);
                    DateTime maxOp = dedupOps.Keys.Max(k => k.OpTime);
                    var existingOps = await _db.meituanDishOutStockOp
                        .AsTracking()
                        .Where(x => x.op_time >= minOp && x.op_time <= maxOp)
                        .ToListAsync(ct);
                    var existingOpMap = existingOps.ToDictionary(
                        x => (x.op_time, x.dish_code.Trim(), (x.dish_tag ?? "").Trim(), x.plan_type.Trim()),
                        x => x);

                    foreach (var kv in dedupOps)
                    {
                        var k = kv.Key;
                        var src = kv.Value;
                        string name = TrimMax(src.dish_name, 200);
                        string? cat = string.IsNullOrWhiteSpace(src.category_name) ? null : TrimMax(src.category_name, 128);
                        string? spec = string.IsNullOrWhiteSpace(src.spec_name) ? null : TrimMax(src.spec_name, 64);
                        string? unit = string.IsNullOrWhiteSpace(src.unit_name) ? null : TrimMax(src.unit_name, 32);
                        string? opName = string.IsNullOrWhiteSpace(src.operator_name) ? null : TrimMax(src.operator_name, 64);

                        if (existingOpMap.TryGetValue(k, out var row))
                        {
                            row.dish_name = name;
                            row.category_name = cat;
                            row.spec_name = spec;
                            row.unit_name = unit;
                            row.set_qty = src.set_qty;
                            row.operator_name = opName;
                            row.raw_json = src.raw_json;
                            row.captured_at = capturedAt;
                            row.update_date = now;
                            res.ops_updated++;
                        }
                        else
                        {
                            _db.meituanDishOutStockOp.Add(new MeituanDishOutStockOp
                            {
                                op_time = k.OpTime,
                                dish_code = k.Code,
                                dish_name = name,
                                dish_tag = k.Tag,
                                category_name = cat,
                                spec_name = spec,
                                unit_name = unit,
                                plan_type = k.PlanType,
                                set_qty = src.set_qty,
                                operator_name = opName,
                                raw_json = src.raw_json,
                                captured_at = capturedAt,
                                create_date = now,
                                update_date = now
                            });
                            res.ops_inserted++;
                        }
                    }
                }

                // 2. 幂等写入不重叠时间片扣减/退库 (meituan_dish_out_stock_delta)
                foreach (var slice in body.deltas ?? new List<SyncDeltaSlice>())
                {
                    if (slice == null) continue;
                    if (!DateTime.TryParse(slice.window_start?.Trim(), out var ws) ||
                        !DateTime.TryParse(slice.window_end?.Trim(), out var we))
                        continue;

                    res.slices_processed++;
                    var dedupSlice = new Dictionary<(string Code, string Tag), SyncDishOutStockItem>();
                    foreach (var item in slice.items ?? new List<SyncDishOutStockItem>())
                    {
                        if (item == null) continue;
                        string code = TrimMax(item.dish_code, 64);
                        if (string.IsNullOrEmpty(code)) continue;
                        string tag = TrimMax(item.dish_tag, 128);
                        dedupSlice[(code, tag)] = item;
                    }

                    var existingRows = await _db.meituanDishOutStockDelta
                        .AsTracking()
                        .Where(x => x.window_start == ws && x.window_end == we)
                        .ToListAsync(ct);
                    var existingMap = existingRows.ToDictionary(
                        x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()),
                        x => x);

                    foreach (var kv in dedupSlice)
                    {
                        var k = kv.Key;
                        var src = kv.Value;
                        string name = TrimMax(src.dish_name, 200);
                        string? cat = string.IsNullOrWhiteSpace(src.category_name) ? null : TrimMax(src.category_name, 128);

                        if (existingMap.TryGetValue(k, out var row))
                        {
                            row.dish_name = name;
                            row.category_name = cat;
                            row.deduct_qty = src.deduct_qty;
                            row.return_qty = src.return_qty;
                            row.out_stock_count = src.out_stock_count;
                            row.is_anchor_split = slice.is_anchor_split;
                            row.raw_json = src.raw_json;
                            row.captured_at = capturedAt;
                            row.update_date = now;
                            res.delta_updated++;
                        }
                        else
                        {
                            _db.meituanDishOutStockDelta.Add(new MeituanDishOutStockDelta
                            {
                                window_start = ws,
                                window_end = we,
                                dish_code = k.Code,
                                dish_name = name,
                                dish_tag = k.Tag,
                                category_name = cat,
                                deduct_qty = src.deduct_qty,
                                return_qty = src.return_qty,
                                out_stock_count = src.out_stock_count,
                                is_anchor_split = slice.is_anchor_split,
                                raw_json = src.raw_json,
                                captured_at = capturedAt,
                                create_date = now,
                                update_date = now
                            });
                            res.delta_inserted++;
                        }
                    }

                    var toDelete = existingRows
                        .Where(x => !dedupSlice.ContainsKey((x.dish_code.Trim(), (x.dish_tag ?? "").Trim())))
                        .ToList();
                    if (toDelete.Count > 0)
                    {
                        _db.meituanDishOutStockDelta.RemoveRange(toDelete);
                        res.delta_deleted += toDelete.Count;
                    }
                }

                await _db.SaveChangesAsync(ct);
                if (tx != null)
                    await tx.CommitAsync(ct);

                return res;
            }
            finally
            {
                if (tx != null)
                    await tx.DisposeAsync();
            }
        }
    }
}
