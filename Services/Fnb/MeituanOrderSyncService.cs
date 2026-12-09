using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Fnb
{
    public sealed class MeituanOrderSyncService
    {
        readonly ApplicationDBContext _db;

        public MeituanOrderSyncService(ApplicationDBContext db)
        {
            _db = db;
        }

        public sealed class SyncDiffItem
        {
            public string path { get; set; } = "";
            public JsonElement? old { get; set; }
            public JsonElement? @new { get; set; }
        }

        public sealed class SyncChangeEntry
        {
            public string? at { get; set; }
            public int version { get; set; }
            public List<string>? items { get; set; }
            public List<SyncDiffItem>? diff { get; set; }
        }

        public sealed class SyncOrderItem
        {
            public string order_no { get; set; } = "";
            public string meituan_order_id { get; set; } = "";
            public string business_date { get; set; } = "";
            public string kind { get; set; } = "店内";
            public string? source_name { get; set; }
            public int status { get; set; }
            public string? status_name { get; set; }
            public string? raw_table_name { get; set; }
            public decimal amount { get; set; }
            public decimal receivable { get; set; }
            public decimal payed { get; set; }
            public decimal income { get; set; }
            public decimal discount { get; set; }
            public string? pay_type_names { get; set; }
            public string? on_account_name { get; set; }
            public string? comment { get; set; }
            public string? order_time { get; set; }
            public string? checkout_time { get; set; }
            public int version { get; set; } = 1;
            public string content_hash { get; set; } = "";
            public string latest_json { get; set; } = "{}";
            public List<SyncChangeEntry>? changes { get; set; }
        }

        public sealed class SyncBatchRequest
        {
            public List<SyncOrderItem> orders { get; set; } = new();
        }

        public sealed class SyncOrderResult
        {
            public string order_no { get; set; } = "";
            public bool linked { get; set; }
            public bool updated { get; set; }
            public int? db_id { get; set; }
            public int synced_version { get; set; }
            public string? synced_hash { get; set; }
            public string? match_tier { get; set; }
            public string? match_reason { get; set; }
            public decimal amount_diff { get; set; }
            public List<int> order_ids { get; set; } = new();
            public List<int> restaurant_order_ids { get; set; } = new();
        }

        public sealed class SyncBatchResult
        {
            public int received { get; set; }
            public int matched_new { get; set; }
            public int updated { get; set; }
            public int unchanged { get; set; }
            public int unmatched { get; set; }
            public List<SyncOrderResult> results { get; set; } = new();
        }

        public sealed class CandidateMini
        {
            public int OrderId { get; init; }
            public int RestaurantOrderId { get; init; }
            public string OrderCode { get; init; } = "";
            public string TableNo { get; init; } = "";
            public decimal RoAmount { get; init; }
            public decimal? BillAmount { get; init; }
            public decimal EffectiveAmount => BillAmount ?? RoAmount;
            public DateTime AnchorTime { get; init; }
        }

        public sealed class MatchDecision
        {
            public string Tier { get; init; } = "";
            public string Reason { get; init; } = "";
            public decimal AmountDiff { get; init; }
            public List<CandidateMini> Candidates { get; init; } = new();
        }

        public static string NormalizeTableNo(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string cleaned = Regex.Replace(raw.Trim(), @"[\s【】\[\]\(\)（）]+", "");
            return cleaned;
        }

        public static bool IsEligibleForMatching(SyncOrderItem item)
        {
            if (!string.Equals(item.kind?.Trim(), "店内", StringComparison.Ordinal)) return false;
            if (item.status == 200) return true;
            if (item.status == 300 && !string.IsNullOrWhiteSpace(item.pay_type_names) &&
                item.pay_type_names.Contains("小程序", StringComparison.Ordinal))
                return true;
            return false;
        }

        public async Task<SyncBatchResult> MatchAndSyncAsync(SyncBatchRequest request, CancellationToken ct = default)
        {
            var items = request?.orders ?? new List<SyncOrderItem>();
            var summary = new SyncBatchResult { received = items.Count };
            if (items.Count == 0) return summary;

            var existingList = await _db.meituanOrder
                .AsTracking()
                .Include(x => x.links)
                .ToListAsync(ct);
            var existingByNo = existingList.ToDictionary(x => x.order_no, StringComparer.Ordinal);

            var candidates = await LoadUnlinkedCandidatesAsync(ct);
            var usedRoIds = new HashSet<int>();

            // Track remaining unmatched eligible items in this batch (for L4 same-table overlap check)
            var unmatchedEligible = items
                .Where(x => !string.IsNullOrWhiteSpace(x.order_no) && !existingByNo.ContainsKey(x.order_no) && IsEligibleForMatching(x))
                .ToList();

            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.order_no)) continue;

                if (existingByNo.TryGetValue(item.order_no, out var existing))
                {
                    var res = await ApplyUpdateIfNeededAsync(existing, item, ct);
                    summary.results.Add(res);
                    if (res.updated) summary.updated++;
                    else summary.unchanged++;
                    continue;
                }

                if (!IsEligibleForMatching(item))
                {
                    summary.unmatched++;
                    summary.results.Add(new SyncOrderResult
                    {
                        order_no = item.order_no,
                        linked = false,
                        match_reason = "非小程序/未结账堂食单，暂不匹配"
                    });
                    continue;
                }

                string normTable = NormalizeTableNo(item.raw_table_name);
                int sameTableInWindow = CountOverlappingSameTable(item, normTable, unmatchedEligible, existingByNo);
                var pool = candidates.Where(c => !usedRoIds.Contains(c.RestaurantOrderId)).ToList();
                var (decision, failReason) = TryMatch(item, pool, sameTableInWindow);
                if (decision == null)
                {
                    summary.unmatched++;
                    summary.results.Add(new SyncOrderResult
                    {
                        order_no = item.order_no,
                        linked = false,
                        match_reason = failReason
                    });
                    continue;
                }

                var created = await InsertMatchedOrderAsync(item, decision, ct);
                existingByNo[item.order_no] = created;
                foreach (var c in decision.Candidates)
                    usedRoIds.Add(c.RestaurantOrderId);

                summary.matched_new++;
                summary.results.Add(new SyncOrderResult
                {
                    order_no = item.order_no,
                    linked = true,
                    updated = true,
                    db_id = created.id,
                    synced_version = created.current_version,
                    synced_hash = created.content_hash,
                    match_tier = decision.Tier,
                    match_reason = decision.Reason,
                    amount_diff = decision.AmountDiff,
                    order_ids = decision.Candidates.Select(c => c.OrderId).Distinct().ToList(),
                    restaurant_order_ids = decision.Candidates.Select(c => c.RestaurantOrderId).ToList()
                });
            }

            return summary;
        }

        async Task<List<CandidateMini>> LoadUnlinkedCandidatesAsync(CancellationToken ct)
        {
            var linkedRoIds = await _db.meituanOrderLink.AsNoTracking()
                .Where(l => l.active)
                .Select(l => l.restaurant_order_id)
                .Distinct()
                .ToListAsync(ct);
            var linkedSet = new HashSet<int>(linkedRoIds);

            var roRows = await (
                from r in _db.restaurantOrder.AsNoTracking()
                join o in _db.order.AsNoTracking() on r.order_id equals o.id
                where !r.deleted && o.valid == 1 && o.is_test == 0 && (o.type == "餐饮" || o.shop == "多呆一会儿吧")
                select new
                {
                    RoId = r.id,
                    OrderId = o.id,
                    OrderCode = o.code,
                    TableNo = r.table_no,
                    RoAmount = r.amount,
                    Entertain = r.entertain,
                    RoCheckout = r.checkout_time,
                    OrderCreate = o.create_date,
                    OrderTotal = o.total_amount
                }).ToListAsync(ct);

            var orderIds = roRows.Select(x => x.OrderId).Distinct().ToList();
            if (orderIds.Count == 0) return new List<CandidateMini>();

            var paidPayments = await _db.orderPayment.AsNoTracking()
                .Where(p => orderIds.Contains(p.order_id) && p.valid == 1 && p.status == "支付成功")
                .GroupBy(p => p.order_id)
                .Select(g => new { OrderId = g.Key, PaidDate = g.Max(p => p.paid_date ?? p.create_date) })
                .ToDictionaryAsync(x => x.OrderId, x => x.PaidDate, ct);

            var sessions = await _db.restaurantSelfPaySession.AsNoTracking()
                .Where(s => s.order_id != null && orderIds.Contains(s.order_id.Value))
                .GroupBy(s => s.order_id!.Value)
                .Select(g => new { OrderId = g.Key, BillAmount = g.OrderByDescending(x => x.id).Select(x => x.bill_amount).FirstOrDefault() })
                .ToDictionaryAsync(x => x.OrderId, x => x.BillAmount, ct);

            var roCountByOrder = roRows.GroupBy(x => x.OrderId).ToDictionary(g => g.Key, g => g.Count());

            var result = new List<CandidateMini>();
            foreach (var row in roRows)
            {
                if (linkedSet.Contains(row.RoId)) continue;
                bool hasPaid = paidPayments.TryGetValue(row.OrderId, out var paidDate);
                bool hasSession = sessions.TryGetValue(row.OrderId, out var billAmount);
                decimal roAmt = row.RoAmount ?? (decimal)row.OrderTotal;
                bool isFreeConfirmed = !hasPaid && roAmt == 0m && row.Entertain != true && hasSession;
                if (!hasPaid && !isFreeConfirmed) continue;

                decimal? effectiveBill = (hasSession && billAmount.HasValue && roCountByOrder[row.OrderId] == 1)
                    ? billAmount.Value
                    : null;

                result.Add(new CandidateMini
                {
                    OrderId = row.OrderId,
                    RestaurantOrderId = row.RoId,
                    OrderCode = row.OrderCode ?? "",
                    TableNo = NormalizeTableNo(row.TableNo),
                    RoAmount = roAmt,
                    BillAmount = effectiveBill,
                    AnchorTime = hasPaid ? paidDate : (row.RoCheckout ?? row.OrderCreate)
                });
            }
            return result;
        }

        public static (MatchDecision? decision, string failReason) TryMatch(
            SyncOrderItem item,
            IReadOnlyList<CandidateMini> pool,
            int sameTableEligibleInBatch = 1)
        {
            string mtTable = NormalizeTableNo(item.raw_table_name);
            DateTime? mtOrderTime = ParseBeijingTime(item.order_time);
            DateTime? mtCheckoutTime = ParseBeijingTime(item.checkout_time);
            DateTime refTime = mtCheckoutTime ?? mtOrderTime ?? DateTime.Now;
            decimal mtPayable = item.status == 200
                ? item.receivable
                : (item.payed > 0m ? item.payed : item.receivable);

            bool ExactAmt(CandidateMini c) =>
                c.EffectiveAmount == mtPayable || (item.receivable > 0m && c.EffectiveAmount == item.receivable);

            if (!string.IsNullOrEmpty(mtTable))
            {
                var tablePool = pool.Where(c => c.TableNo == mtTable).ToList();

                // L1: same table + exact amount (preferring bill_amount) + |anchor - refTime| <= 30m
                var l1 = tablePool.Where(c => ExactAmt(c) && Math.Abs((c.AnchorTime - refTime).TotalMinutes) <= 30).ToList();
                if (l1.Count == 1)
                {
                    var c = l1[0];
                    string src = c.BillAmount.HasValue ? $"账单金额={c.BillAmount:0.00}" : $"实付={c.RoAmount:0.00}";
                    return (new MatchDecision
                    {
                        Tier = "L1",
                        Reason = $"L1严格匹配：桌号[{mtTable}]、{src}、时间差{Math.Abs((c.AnchorTime - refTime).TotalMinutes):0.0}分钟",
                        AmountDiff = c.RoAmount - mtPayable,
                        Candidates = new List<CandidateMini> { c }
                    }, "");
                }
                if (l1.Count > 1) return (null, $"L1命中{l1.Count}条候选，存在歧义");

                // L2: same table + exact amount + [order_time - 5m, (checkout_time ?? now) + 4h]
                var l2 = tablePool.Where(c => ExactAmt(c) && InWindow(c.AnchorTime, mtOrderTime, mtCheckoutTime, TimeSpan.FromMinutes(5), TimeSpan.FromHours(4))).ToList();
                if (l2.Count == 1)
                {
                    var c = l2[0];
                    string src = c.BillAmount.HasValue ? $"账单金额={c.BillAmount:0.00}" : $"实付={c.RoAmount:0.00}";
                    return (new MatchDecision
                    {
                        Tier = "L2",
                        Reason = $"L2放宽时间匹配：桌号[{mtTable}]、{src}、位于下单至结账后4小时窗口内",
                        AmountDiff = c.RoAmount - mtPayable,
                        Candidates = new List<CandidateMini> { c }
                    }, "");
                }
                if (l2.Count > 1) return (null, $"L2命中{l2.Count}条候选，存在歧义");

                // L3: same table + sum of 2..5 mini payments == mtPayable in L2 window
                var l3Pool = tablePool
                    .Where(c => InWindow(c.AnchorTime, mtOrderTime, mtCheckoutTime, TimeSpan.FromMinutes(5), TimeSpan.FromHours(4)))
                    .OrderBy(c => c.AnchorTime)
                    .ToList();
                if (l3Pool.Count >= 2 && l3Pool.Count <= 12)
                {
                    var subsets = FindSumSubsets(l3Pool, mtPayable, maxSize: 5);
                    if (subsets.Count == 1)
                    {
                        var picked = subsets[0];
                        return (new MatchDecision
                        {
                            Tier = "L3",
                            Reason = $"L3拆单合并匹配：桌号[{mtTable}] {picked.Count}笔实付合计={picked.Sum(x => x.RoAmount):0.00}",
                            AmountDiff = picked.Sum(x => x.RoAmount) - mtPayable,
                            Candidates = picked
                        }, "");
                    }
                    if (subsets.Count > 1) return (null, $"L3命中{subsets.Count}组拆单组合，存在歧义");
                }

                // L4: same table + tight window [order_time - 5m, (checkout_time ?? now) + 1h] + 1:1 unique
                var l4 = tablePool
                    .Where(c => InWindow(c.AnchorTime, mtOrderTime, mtCheckoutTime, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1)))
                    .ToList();
                if (l4.Count == 1 && sameTableEligibleInBatch <= 1)
                {
                    var c = l4[0];
                    decimal diff = c.RoAmount - mtPayable;
                    return (new MatchDecision
                    {
                        Tier = "L4",
                        Reason = $"L4放宽金额匹配：桌号[{mtTable}]窄窗口唯一对应，金额差{diff:+0.00;-0.00;0.00}",
                        AmountDiff = diff,
                        Candidates = new List<CandidateMini> { c }
                    }, "");
                }
                if (l4.Count > 1 || (l4.Count == 1 && sameTableEligibleInBatch > 1))
                    return (null, $"L4同桌存在多个候选（小程序{l4.Count}笔/美团{sameTableEligibleInBatch}笔），需人工确认");
            }

            // L5: relaxed table (exact amount globally + |anchor - refTime| <= 15m + unique)
            var l5 = pool.Where(c => ExactAmt(c) && Math.Abs((c.AnchorTime - refTime).TotalMinutes) <= 15).ToList();
            if (l5.Count == 1)
            {
                var c = l5[0];
                return (new MatchDecision
                {
                    Tier = "L5",
                    Reason = $"L5跨桌号匹配：金额={mtPayable:0.00}、时间差{Math.Abs((c.AnchorTime - refTime).TotalMinutes):0.0}分钟（小程序[{c.TableNo}] vs 美团[{mtTable}]）",
                    AmountDiff = c.RoAmount - mtPayable,
                    Candidates = new List<CandidateMini> { c }
                }, "");
            }
            if (l5.Count > 1) return (null, $"L5全局同金额命中{l5.Count}条，存在歧义");

            return (null, "未找到满足L1-L5条件的微信餐饮订单");
        }

        static int CountOverlappingSameTable(
            SyncOrderItem current,
            string normTable,
            List<SyncOrderItem> unmatchedEligible,
            Dictionary<string, MeituanOrder> existingByNo)
        {
            if (string.IsNullOrEmpty(normTable)) return 0;
            DateTime curStart = (ParseBeijingTime(current.order_time) ?? ParseBeijingTime(current.checkout_time) ?? DateTime.Now).AddHours(-2);
            DateTime curEnd = (ParseBeijingTime(current.checkout_time) ?? DateTime.Now).AddHours(2);
            int count = 0;
            foreach (var other in unmatchedEligible)
            {
                if (existingByNo.ContainsKey(other.order_no)) continue;
                if (NormalizeTableNo(other.raw_table_name) != normTable) continue;
                DateTime oStart = ParseBeijingTime(other.order_time) ?? ParseBeijingTime(other.checkout_time) ?? DateTime.Now;
                DateTime oEnd = ParseBeijingTime(other.checkout_time) ?? DateTime.Now;
                if (oStart <= curEnd && oEnd >= curStart)
                    count++;
            }
            return count;
        }

        static bool InWindow(DateTime anchor, DateTime? orderTime, DateTime? checkoutTime, TimeSpan beforeOrder, TimeSpan afterCheckout)
        {
            DateTime low = (orderTime ?? checkoutTime ?? DateTime.Now) - beforeOrder;
            DateTime high = (checkoutTime ?? DateTime.Now) + afterCheckout;
            return anchor >= low && anchor <= high;
        }

        static List<List<CandidateMini>> FindSumSubsets(List<CandidateMini> items, decimal target, int maxSize)
        {
            var found = new List<List<CandidateMini>>();
            void Dfs(int start, List<CandidateMini> cur, decimal sum)
            {
                if (found.Count > 1) return;
                if (cur.Count >= 2 && sum == target)
                {
                    found.Add(new List<CandidateMini>(cur));
                    return;
                }
                if (cur.Count >= maxSize || sum > target) return;
                for (int i = start; i < items.Count; i++)
                {
                    cur.Add(items[i]);
                    Dfs(i + 1, cur, sum + items[i].RoAmount);
                    cur.RemoveAt(cur.Count - 1);
                }
            }
            Dfs(0, new List<CandidateMini>(), 0m);
            return found;
        }

        async Task<MeituanOrder> InsertMatchedOrderAsync(SyncOrderItem item, MatchDecision decision, CancellationToken ct)
        {
            var now = DateTime.Now;
            var entity = new MeituanOrder
            {
                order_no = item.order_no,
                meituan_order_id = item.meituan_order_id ?? "",
                business_date = ParseBusinessDate(item.business_date),
                kind = item.kind ?? "店内",
                source_name = Trunc(item.source_name, 64),
                status = item.status,
                status_name = Trunc(item.status_name, 32),
                raw_table_name = Trunc(item.raw_table_name, 64),
                table_no = Trunc(NormalizeTableNo(item.raw_table_name), 32),
                amount = item.amount,
                receivable = item.receivable,
                payed = item.payed,
                income = item.income,
                discount = item.discount,
                pay_type_names = Trunc(item.pay_type_names, 255),
                on_account_name = Trunc(item.on_account_name, 64),
                comment = Trunc(item.comment, 500),
                order_time = ParseBeijingTime(item.order_time),
                checkout_time = ParseBeijingTime(item.checkout_time),
                current_version = Math.Max(1, item.version),
                content_hash = Trunc(item.content_hash, 64) ?? "",
                latest_json = string.IsNullOrWhiteSpace(item.latest_json) ? "{}" : item.latest_json,
                create_date = now,
                update_date = now
            };

            foreach (var c in decision.Candidates)
            {
                entity.links.Add(new MeituanOrderLink
                {
                    meituan_order_no = item.order_no,
                    order_id = c.OrderId,
                    restaurant_order_id = c.RestaurantOrderId,
                    match_tier = decision.Tier,
                    match_reason = Trunc(decision.Reason, 500) ?? "",
                    amount_diff = decision.AmountDiff,
                    active = true,
                    create_date = now
                });
            }

            AppendModLogs(entity, item, previousVersion: 0, now);

            _db.meituanOrder.Add(entity);
            await _db.SaveChangesAsync(ct);
            return entity;
        }

        async Task<SyncOrderResult> ApplyUpdateIfNeededAsync(MeituanOrder existing, SyncOrderItem item, CancellationToken ct)
        {
            var links = existing.links.Where(l => l.active).ToList();
            string tier = links.FirstOrDefault()?.match_tier ?? "";
            string reason = links.FirstOrDefault()?.match_reason ?? "";
            decimal diffAmt = links.FirstOrDefault()?.amount_diff ?? 0m;
            var orderIds = links.Select(l => l.order_id).Distinct().ToList();
            var roIds = links.Select(l => l.restaurant_order_id).ToList();

            bool hashChanged = !string.IsNullOrWhiteSpace(item.content_hash) &&
                               !string.Equals(existing.content_hash, item.content_hash, StringComparison.Ordinal);
            bool versionAhead = item.version > existing.current_version;

            if (!hashChanged && !versionAhead)
            {
                return new SyncOrderResult
                {
                    order_no = existing.order_no,
                    linked = true,
                    updated = false,
                    db_id = existing.id,
                    synced_version = existing.current_version,
                    synced_hash = existing.content_hash,
                    match_tier = tier,
                    match_reason = reason,
                    amount_diff = diffAmt,
                    order_ids = orderIds,
                    restaurant_order_ids = roIds
                };
            }

            int prevVer = existing.current_version;
            var now = DateTime.Now;
            existing.meituan_order_id = string.IsNullOrWhiteSpace(item.meituan_order_id) ? existing.meituan_order_id : item.meituan_order_id;
            existing.business_date = ParseBusinessDate(item.business_date);
            existing.kind = item.kind ?? existing.kind;
            existing.source_name = Trunc(item.source_name, 64);
            existing.status = item.status;
            existing.status_name = Trunc(item.status_name, 32);
            existing.raw_table_name = Trunc(item.raw_table_name, 64);
            existing.table_no = Trunc(NormalizeTableNo(item.raw_table_name), 32);
            existing.amount = item.amount;
            existing.receivable = item.receivable;
            existing.payed = item.payed;
            existing.income = item.income;
            existing.discount = item.discount;
            existing.pay_type_names = Trunc(item.pay_type_names, 255);
            existing.on_account_name = Trunc(item.on_account_name, 64);
            existing.comment = Trunc(item.comment, 500);
            existing.order_time = ParseBeijingTime(item.order_time) ?? existing.order_time;
            existing.checkout_time = ParseBeijingTime(item.checkout_time) ?? existing.checkout_time;
            existing.current_version = Math.Max(prevVer + 1, item.version);
            existing.content_hash = Trunc(item.content_hash, 64) ?? existing.content_hash;
            if (!string.IsNullOrWhiteSpace(item.latest_json))
                existing.latest_json = item.latest_json;
            existing.update_date = now;

            int appended = AppendModLogs(existing, item, prevVer, now);
            if (appended == 0)
            {
                _db.meituanOrderModLog.Add(new MeituanOrderModLog
                {
                    meituan_order_id = existing.id,
                    order_no = existing.order_no,
                    version = existing.current_version,
                    field_name = "_summary",
                    prev_value = null,
                    current_value = existing.content_hash,
                    scene = $"美团同步更新 v{existing.current_version}",
                    changed_at = now,
                    create_date = now
                });
            }

            await _db.SaveChangesAsync(ct);

            return new SyncOrderResult
            {
                order_no = existing.order_no,
                linked = true,
                updated = true,
                db_id = existing.id,
                synced_version = existing.current_version,
                synced_hash = existing.content_hash,
                match_tier = tier,
                match_reason = reason,
                amount_diff = diffAmt,
                order_ids = orderIds,
                restaurant_order_ids = roIds
            };
        }

        int AppendModLogs(MeituanOrder entity, SyncOrderItem item, int previousVersion, DateTime fallbackNow)
        {
            int count = 0;
            if (item.changes == null) return 0;
            foreach (var ch in item.changes.Where(c => c.version > previousVersion).OrderBy(c => c.version))
            {
                DateTime changedAt = ParseBeijingTime(ch.at) ?? fallbackNow;
                string scene = Trunc(string.Join("；", ch.items ?? new List<string>()), 500) ?? $"美团订单变更 v{ch.version}";
                if (string.IsNullOrWhiteSpace(scene)) scene = $"美团订单变更 v{ch.version}";

                if (ch.diff != null && ch.diff.Count > 0)
                {
                    foreach (var d in ch.diff)
                    {
                        var logRow = new MeituanOrderModLog
                        {
                            order_no = entity.order_no,
                            version = ch.version,
                            field_name = Trunc(d.path, 255) ?? "_unknown",
                            prev_value = FormatJsonVal(d.old),
                            current_value = FormatJsonVal(d.@new),
                            scene = scene,
                            changed_at = changedAt,
                            create_date = fallbackNow
                        };
                        if (entity.id > 0)
                        {
                            logRow.meituan_order_id = entity.id;
                            _db.meituanOrderModLog.Add(logRow);
                        }
                        else
                        {
                            entity.modLogs.Add(logRow);
                        }
                        count++;
                    }
                }
                else
                {
                    var logRow = new MeituanOrderModLog
                    {
                        order_no = entity.order_no,
                        version = ch.version,
                        field_name = "_summary",
                        prev_value = null,
                        current_value = scene,
                        scene = scene,
                        changed_at = changedAt,
                        create_date = fallbackNow
                    };
                    if (entity.id > 0)
                    {
                        logRow.meituan_order_id = entity.id;
                        _db.meituanOrderModLog.Add(logRow);
                    }
                    else
                    {
                        entity.modLogs.Add(logRow);
                    }
                    count++;
                }
            }
            return count;
        }

        static string? FormatJsonVal(JsonElement? el)
        {
            if (!el.HasValue) return null;
            var v = el.Value;
            return v.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => v.GetString(),
                _ => v.GetRawText()
            };
        }

        static DateTime ParseBusinessDate(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                string norm = text.Trim().Replace('/', '-');
                if (DateTime.TryParseExact(norm, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    return d.Date;
                if (DateTime.TryParse(norm, CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                    return d.Date;
            }
            return DateTime.Today;
        }

        static DateTime? ParseBeijingTime(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string s = text.Trim();
            if (DateTime.TryParseExact(s, new[] { "yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                return dt;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                return dt;
            return null;
        }

        static string? Trunc(string? s, int maxLen)
        {
            if (s == null) return null;
            return s.Length <= maxLen ? s : s.Substring(0, maxLen);
        }
    }
}
