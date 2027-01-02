using System;
using System.Collections.Concurrent;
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
            public decimal? on_account_amount { get; set; }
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
            public bool IsOnAccount { get; init; }
            public string? PreMatchedMeituanOrderNo { get; init; }
        }

        public static string? ExtractPreMatchedMeituanOrderNo(string? tablesJson)
        {
            if (string.IsNullOrWhiteSpace(tablesJson) || !tablesJson.TrimStart().StartsWith("{", StringComparison.Ordinal))
                return null;
            try
            {
                using var doc = JsonDocument.Parse(tablesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("meituanOrderNo", out var el) &&
                    el.ValueKind == JsonValueKind.String)
                {
                    var val = (el.GetString() ?? "").Trim();
                    return string.IsNullOrEmpty(val) ? null : val;
                }
            }
            catch
            {
            }
            return null;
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

        public static readonly DateTime DefaultOnAccountAutoCreateSince = new(2026, 12, 1);
        public DateTime OnAccountAutoCreateSince { get; set; } = DefaultOnAccountAutoCreateSince;

        public static bool IsOnAccountOrder(SyncOrderItem item)
        {
            if (!string.Equals(item.kind?.Trim(), "店内", StringComparison.Ordinal)) return false;
            if (item.status != 300) return false;
            if ((item.on_account_amount ?? 0m) > 0m) return true;
            return !string.IsNullOrWhiteSpace(item.pay_type_names) &&
                   item.pay_type_names.Contains("挂账", StringComparison.Ordinal);
        }

        public static decimal ResolveOnAccountAmount(SyncOrderItem item)
        {
            if (item.on_account_amount.HasValue && item.on_account_amount.Value > 0m)
                return decimal.Round(item.on_account_amount.Value, 2);

            if (!string.IsNullOrWhiteSpace(item.latest_json))
            {
                try
                {
                    using var doc = JsonDocument.Parse(item.latest_json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("detail", out var detailEl) &&
                        detailEl.ValueKind == JsonValueKind.Object &&
                        detailEl.TryGetProperty("payList", out var payList) &&
                        payList.ValueKind == JsonValueKind.Array)
                    {
                        decimal sumFen = 0m;
                        foreach (var p in payList.EnumerateArray())
                        {
                            if (p.ValueKind != JsonValueKind.Object) continue;
                            int st = p.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.Number && stEl.TryGetInt32(out var stVal) ? stVal : 1;
                            if (st != 1) continue;
                            int payType = p.TryGetProperty("payType", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number && ptEl.TryGetInt32(out var ptVal) ? ptVal : 0;
                            string payName = p.TryGetProperty("payTypeName", out var pnEl) && pnEl.ValueKind == JsonValueKind.String ? (pnEl.GetString() ?? "") : "";
                            if (payType == 21 || payName.Contains("挂账", StringComparison.Ordinal))
                            {
                                if (p.TryGetProperty("payed", out var pyEl) && pyEl.ValueKind == JsonValueKind.Number && pyEl.TryGetDecimal(out var pyFen))
                                    sumFen += pyFen;
                            }
                        }
                        if (sumFen > 0m) return decimal.Round(sumFen / 100m, 2);
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(item.pay_type_names) &&
                item.pay_type_names.Trim() == "挂账消费")
            {
                return item.payed > 0m ? decimal.Round(item.payed, 2) : decimal.Round(item.receivable, 2);
            }
            return 0m;
        }

        public static bool IsEligibleForMatching(SyncOrderItem item)
        {
            if (!string.Equals(item.kind?.Trim(), "店内", StringComparison.Ordinal)) return false;
            if (item.status == 200) return true;
            if (item.status == 300 && !string.IsNullOrWhiteSpace(item.pay_type_names) &&
                item.pay_type_names.Contains("小程序", StringComparison.Ordinal))
                return true;
            if (IsOnAccountOrder(item)) return true;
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
                bool isOnAcc = IsOnAccountOrder(item);
                var pool = candidates
                    .Where(c => !usedRoIds.Contains(c.RestaurantOrderId) && (isOnAcc || !c.IsOnAccount))
                    .ToList();
                var matchPool = isOnAcc ? pool.Where(c => c.IsOnAccount).ToList() : pool;

                // L0: Pre-matched via self-pay table selection
                var preMatched = matchPool
                    .Where(c => !string.IsNullOrEmpty(c.PreMatchedMeituanOrderNo) &&
                                string.Equals(c.PreMatchedMeituanOrderNo, item.order_no, StringComparison.Ordinal))
                    .ToList();

                MatchDecision? decision;
                string failReason;
                if (preMatched.Count > 0)
                {
                    var chosen = preMatched.FirstOrDefault(c => c.TableNo == normTable) ?? preMatched[0];
                    decimal mtPayable = item.status == 200
                        ? item.receivable
                        : (item.payed > 0m ? item.payed : item.receivable);
                    decision = new MatchDecision
                    {
                        Tier = "PRE_MATCH",
                        Reason = "自助收款开单预匹配固化（同步补写）",
                        AmountDiff = chosen.RoAmount - mtPayable,
                        Candidates = new List<CandidateMini> { chosen }
                    };
                    failReason = "";
                }
                else
                {
                    var fallbackPool = matchPool.Where(c => string.IsNullOrEmpty(c.PreMatchedMeituanOrderNo)).ToList();
                    (decision, failReason) = TryMatch(item, fallbackPool, sameTableInWindow);
                }

                if (decision == null && isOnAcc)
                {
                    decimal onAccAmount = ResolveOnAccountAmount(item);
                    DateTime bizDate = ParseBusinessDate(item.business_date);
                    if (onAccAmount > 0m)
                    {
                        if (bizDate < OnAccountAutoCreateSince)
                        {
                            summary.unmatched++;
                            summary.results.Add(new SyncOrderResult
                            {
                                order_no = item.order_no,
                                linked = false,
                                match_reason = $"早于挂账自动建单起始日期({OnAccountAutoCreateSince:yyyy-MM-dd})"
                            });
                            continue;
                        }
                        var autoCreated = await AutoCreateOnAccountOrderAsync(item, onAccAmount, ct);
                        existingByNo[item.order_no] = autoCreated;
                        var firstLink = autoCreated.links.FirstOrDefault();
                        if (firstLink != null) usedRoIds.Add(firstLink.restaurant_order_id);
                        summary.matched_new++;
                        summary.results.Add(new SyncOrderResult
                        {
                            order_no = item.order_no,
                            linked = true,
                            updated = true,
                            db_id = autoCreated.id,
                            synced_version = autoCreated.current_version,
                            synced_hash = autoCreated.content_hash,
                            match_tier = firstLink?.match_tier ?? "ON_ACCOUNT",
                            match_reason = firstLink?.match_reason ?? "美团挂账单自动同步建单",
                            amount_diff = 0m,
                            order_ids = firstLink != null ? new List<int> { firstLink.order_id } : new List<int>(),
                            restaurant_order_ids = firstLink != null ? new List<int> { firstLink.restaurant_order_id } : new List<int>()
                        });
                        continue;
                    }
                }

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
                    OrderTotal = o.total_amount,
                    IsOnAccount = r.is_on_account || o.pay_option == "挂账"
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
                .Select(g => new
                {
                    OrderId = g.Key,
                    BillAmount = g.OrderByDescending(x => x.id).Select(x => x.bill_amount).FirstOrDefault(),
                    TablesJson = g.OrderByDescending(x => x.id).Select(x => x.tables_json).FirstOrDefault()
                })
                .ToDictionaryAsync(x => x.OrderId, x => new { x.BillAmount, x.TablesJson }, ct);

            var roCountByOrder = roRows.GroupBy(x => x.OrderId).ToDictionary(g => g.Key, g => g.Count());

            var result = new List<CandidateMini>();
            foreach (var row in roRows)
            {
                if (linkedSet.Contains(row.RoId)) continue;
                bool hasPaid = paidPayments.TryGetValue(row.OrderId, out var paidDate);
                bool hasSession = sessions.TryGetValue(row.OrderId, out var sessionInfo);
                decimal roAmt = row.RoAmount ?? (decimal)row.OrderTotal;
                bool isFreeConfirmed = !hasPaid && roAmt == 0m && row.Entertain != true && hasSession;
                if (!hasPaid && !isFreeConfirmed && !row.IsOnAccount) continue;

                decimal? effectiveBill = (hasSession && sessionInfo!.BillAmount.HasValue && roCountByOrder[row.OrderId] == 1)
                    ? sessionInfo.BillAmount.Value
                    : null;

                result.Add(new CandidateMini
                {
                    OrderId = row.OrderId,
                    RestaurantOrderId = row.RoId,
                    OrderCode = row.OrderCode ?? "",
                    TableNo = NormalizeTableNo(row.TableNo),
                    RoAmount = roAmt,
                    BillAmount = effectiveBill,
                    AnchorTime = hasPaid ? paidDate : (row.RoCheckout ?? row.OrderCreate),
                    IsOnAccount = row.IsOnAccount,
                    PreMatchedMeituanOrderNo = hasSession ? ExtractPreMatchedMeituanOrderNo(sessionInfo!.TablesJson) : null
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
                on_account_amount = ResolveOnAccountAmount(item) is decimal oaAmt && oaAmt > 0m ? oaAmt : null,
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
            foreach (var linkedOrderId in decision.Candidates.Select(c => c.OrderId).Distinct())
            {
                await new RestaurantDiscountService(_db).SyncMeituanDiscountsToOrderAsync(linkedOrderId, entity, ct);
            }
            return entity;
        }

        async Task<MeituanOrder> AutoCreateOnAccountOrderAsync(SyncOrderItem item, decimal onAccAmount, CancellationToken ct)
        {
            var now = DateTime.Now;
            DateTime bizDate = ParseBusinessDate(item.business_date);
            DateTime bizTime = ParseBeijingTime(item.checkout_time) ?? ParseBeijingTime(item.order_time) ?? bizDate.Date.AddHours(12);
            string reqId = Trunc("mt:" + item.order_no, 36) ?? ("mt:" + item.order_no);
            string normTable = NormalizeTableNo(item.raw_table_name);
            if (string.IsNullOrWhiteSpace(normTable)) normTable = "未填";
            bool isMixed = !string.IsNullOrWhiteSpace(item.pay_type_names) &&
                           item.pay_type_names.Trim() != "挂账消费" &&
                           Math.Abs(item.receivable - onAccAmount) > 0.01m;
            string memo = isMixed
                ? $"混合支付，原单应收 ¥{item.receivable:0.00}，其中挂账 ¥{onAccAmount:0.00}"
                : "";

            string prefix = "QJ_CY_" + bizTime.ToString("yyMMdd") + "_";
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await CareCardSaleService.LockAsync(_db, "restaurant-code:" + prefix);

            var existingRo = await _db.restaurantOrder.AsNoTracking().FirstOrDefaultAsync(r => r.request_id == reqId && !r.deleted, ct);
            Models.Order order;
            RestaurantOrder ro;
            if (existingRo != null)
            {
                ro = existingRo;
                order = await _db.order.AsNoTracking().SingleAsync(o => o.id == existingRo.order_id, ct);
            }
            else
            {
                var codes = await _db.order.AsNoTracking()
                    .Where(o => o.code != null && o.code.StartsWith(prefix))
                    .Select(o => o.code!)
                    .ToListAsync(ct);
                int seq = codes.Select(c => int.TryParse(c.Substring(prefix.Length), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;

                order = new Models.Order
                {
                    shop = "多呆一会儿吧",
                    type = "餐饮",
                    code = prefix + seq.ToString("D5"),
                    order_source = RestaurantOrder.OrderSource,
                    source_order_no = reqId,
                    pay_option = "挂账",
                    member_id = null,
                    staff_id = null,
                    memo = memo,
                    total_amount = (double)onAccAmount,
                    paying_amount = (double)onAccAmount,
                    entertain = 0,
                    dealed = 0,
                    valid = 1,
                    closed = 0,
                    is_test = 0,
                    recepting = 0,
                    biz_date = bizTime,
                    create_date = now
                };
                _db.order.Add(order);
                await _db.SaveChangesAsync(ct);

                ro = new RestaurantOrder
                {
                    order_id = order.id,
                    is_original = true,
                    table_no = Trunc(normTable, 30) ?? "未填",
                    amount = onAccAmount,
                    discount_amount = 0m,
                    entertain = false,
                    memo = memo,
                    staff_id = null,
                    checkout_time = bizTime,
                    request_id = reqId,
                    is_on_account = true,
                    on_account_confirm_status = "unconfirmed",
                    on_account_name = Trunc(item.on_account_name, 64),
                    create_date = now
                };
                _db.restaurantOrder.Add(ro);
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
                    "Order", "OrderState", order.id, "美团挂账自动建单", null, null, null, "挂账未结",
                    $"美团单号 {item.order_no}，挂账人 {item.on_account_name ?? "未留"}，金额 ¥{onAccAmount:0.00}"));
                await _db.SaveChangesAsync(ct);
            }

            var entity = new MeituanOrder
            {
                order_no = item.order_no,
                meituan_order_id = item.meituan_order_id ?? "",
                business_date = bizDate,
                kind = item.kind ?? "店内",
                source_name = Trunc(item.source_name, 64),
                status = item.status,
                status_name = Trunc(item.status_name, 32),
                raw_table_name = Trunc(item.raw_table_name, 64),
                table_no = Trunc(normTable, 32),
                amount = item.amount,
                receivable = item.receivable,
                payed = item.payed,
                income = item.income,
                discount = item.discount,
                pay_type_names = Trunc(item.pay_type_names, 255),
                on_account_name = Trunc(item.on_account_name, 64),
                on_account_amount = onAccAmount,
                comment = Trunc(item.comment, 500),
                order_time = ParseBeijingTime(item.order_time),
                checkout_time = ParseBeijingTime(item.checkout_time),
                current_version = Math.Max(1, item.version),
                content_hash = Trunc(item.content_hash, 64) ?? "",
                latest_json = string.IsNullOrWhiteSpace(item.latest_json) ? "{}" : item.latest_json,
                create_date = now,
                update_date = now
            };
            entity.links.Add(new MeituanOrderLink
            {
                meituan_order_no = item.order_no,
                order_id = order.id,
                restaurant_order_id = ro.id,
                match_tier = "ON_ACCOUNT",
                match_reason = "美团挂账单自动同步建单",
                amount_diff = 0m,
                active = true,
                create_date = now
            });
            AppendModLogs(entity, item, previousVersion: 0, now);
            _db.meituanOrder.Add(entity);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return entity;
        }

        // 订单金额没跟上不影响美团单入库，下次美团再变时会按最新应收补齐
        async Task FollowLinkedOrderAsync(MeituanOrder mt, RestaurantMeituanFollowService.Previous previous, CancellationToken ct)
        {
            try { await new RestaurantMeituanFollowService(_db).FollowAsync(mt, previous, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"餐饮订单跟随美团单 {mt.order_no} 更新失败：{ex}");
                foreach (var entry in _db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
                    entry.State = EntityState.Detached;
            }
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
            decimal prevReceivable = existing.receivable;
            var previous = new RestaurantMeituanFollowService.Previous(existing.status, existing.amount, existing.receivable);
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
            decimal newOnAcc = ResolveOnAccountAmount(item);
            if (newOnAcc > 0m) existing.on_account_amount = newOnAcc;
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

            var autoLink = links.FirstOrDefault(l => l.match_tier == "ON_ACCOUNT");
            if (autoLink != null)
            {
                var linkedOrder = await _db.order.AsTracking().FirstOrDefaultAsync(o => o.id == autoLink.order_id && o.valid == 1, ct);
                var linkedRo = await _db.restaurantOrder.AsTracking().FirstOrDefaultAsync(r => r.id == autoLink.restaurant_order_id && !r.deleted, ct);
                if (linkedOrder != null && linkedRo != null)
                {
                    decimal paidAmt = await _db.orderPayment.AsNoTracking()
                        .Where(p => p.order_id == linkedOrder.id && p.valid == 1 && p.status == "支付成功")
                        .SumAsync(p => (decimal)p.amount, ct);
                    if (paidAmt == 0m)
                    {
                        if (newOnAcc <= 0m || item.status == 400)
                        {
                            linkedOrder.closed = 1;
                            linkedOrder.paying_amount = null;
                            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
                                "Order", "OrderState", linkedOrder.id, "美团挂账单同步关闭", null, null, "挂账未结", "订单关闭",
                                $"美团单 {existing.order_no} 状态={item.status} 挂账金额={newOnAcc:0.00}"));
                        }
                        else if (linkedRo.amount != newOnAcc)
                        {
                            linkedRo.amount = newOnAcc;
                            linkedRo.on_account_name = Trunc(item.on_account_name, 64);
                            linkedOrder.total_amount = (double)newOnAcc;
                            linkedOrder.paying_amount = (double)newOnAcc;
                        }
                        await _db.SaveChangesAsync(ct);
                    }
                    else
                    {
                        var trackedLink = await _db.meituanOrderLink.AsTracking().FirstOrDefaultAsync(l => l.id == autoLink.id, ct);
                        if (trackedLink != null)
                        {
                            trackedLink.amount_diff = decimal.Round((decimal)linkedOrder.total_amount - newOnAcc, 2);
                            await _db.SaveChangesAsync(ct);
                        }
                    }
                }
            }

            await FollowLinkedOrderAsync(existing, previous, ct);
            foreach (var linkedOrderId in links.Select(l => l.order_id).Distinct())
            {
                await new RestaurantDiscountService(_db).SyncMeituanDiscountsToOrderAsync(linkedOrderId, existing, ct);
            }

            if (Math.Abs(existing.receivable - prevReceivable) > 0.005m)
            {
                var linkedOrderIds = links.Select(l => l.order_id).Distinct().ToList();
                foreach (var linkedOrderId in linkedOrderIds)
                {
                    var linkedOrder = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == linkedOrderId, ct);
                    bool isUnpaidOpen = linkedOrder != null && linkedOrder.valid == 1 && linkedOrder.closed == 0 && linkedOrder.dealed == 0
                        && !await _db.orderPayment.AsNoTracking().AnyAsync(p => p.order_id == linkedOrderId && p.valid == 1 && p.status == "支付成功", ct);
                    if (!isUnpaidOpen) continue;

                    var activeSessions = await _db.restaurantSelfPaySession.AsTracking()
                        .Where(s => s.order_id == linkedOrderId && !s.stopped)
                        .ToListAsync(ct);
                    foreach (var s in activeSessions) s.stopped = true;

                    var pendingPayments = await _db.orderPayment.AsTracking()
                        .Where(p => p.order_id == linkedOrderId && p.valid == 1 && p.status == "待支付" && (p.out_trade_no == null || p.out_trade_no == ""))
                        .ToListAsync(ct);
                    foreach (var p in pendingPayments) p.valid = 0;
                }
                await _db.SaveChangesAsync(ct);
            }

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

        public async Task<bool> SolidifyPreMatchedSelfPayAsync(
            int orderId,
            MeituanCollectorTriggerClient? trigger = null,
            CancellationToken ct = default,
            bool allowUnpaid = false)
        {
            if (orderId <= 0) return false;

            var order = await _db.order.AsNoTracking()
                .FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1 &&
                                          (o.type == "餐饮" || o.shop == "多呆一会儿吧"), ct);
            if (order == null) return false;

            bool hasPaid = await _db.orderPayment.AsNoTracking()
                .AnyAsync(p => p.order_id == orderId && p.valid == 1 && p.status == "支付成功", ct);
            if (!allowUnpaid && order.dealed != 1 && !hasPaid && order.total_amount != 0)
                return false;

            var session = await _db.restaurantSelfPaySession.AsNoTracking()
                .Where(s => s.order_id == orderId)
                .OrderByDescending(s => s.id)
                .FirstOrDefaultAsync(ct);
            string? mtOrderNo = ExtractPreMatchedMeituanOrderNo(session?.tables_json);
            if (string.IsNullOrEmpty(mtOrderNo)) return false;

            var ro = await _db.restaurantOrder.AsNoTracking()
                .Where(r => r.order_id == orderId && !r.deleted)
                .OrderByDescending(r => r.is_original)
                .ThenBy(r => r.id)
                .FirstOrDefaultAsync(ct);
            if (ro == null) return false;

            var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
                : null;
            try
            {
                if (_db.Database.IsSqlServer())
                    await CareCardSaleService.LockAsync(_db, "meituan-solidify:" + mtOrderNo);

                if (await _db.meituanOrderLink.AsNoTracking().AnyAsync(l => l.active && l.restaurant_order_id == ro.id, ct))
                {
                    if (tx != null) await tx.CommitAsync(ct);
                    return true;
                }

                bool mtLinkedElsewhere = await (
                    from l in _db.meituanOrderLink.AsNoTracking()
                    join o in _db.order.AsNoTracking() on l.order_id equals o.id
                    where l.active && l.meituan_order_no == mtOrderNo && o.valid == 1 && (o.is_test == order.is_test || o.closed == 0)
                    select l.id).AnyAsync(ct);
                if (mtLinkedElsewhere)
                {
                    if (tx != null) await tx.CommitAsync(ct);
                    return false;
                }

                decimal roAmt = ro.amount ?? (decimal)order.total_amount;
                var now = DateTime.Now;
                var existingMt = await _db.meituanOrder.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.order_no == mtOrderNo, ct);
                if (existingMt != null)
                {
                    decimal mtAmt = existingMt.status == 200
                        ? existingMt.receivable
                        : (existingMt.payed > 0m ? existingMt.payed : existingMt.receivable);
                    _db.meituanOrderLink.Add(new MeituanOrderLink
                    {
                        meituan_order_id = existingMt.id,
                        meituan_order_no = mtOrderNo,
                        order_id = order.id,
                        restaurant_order_id = ro.id,
                        match_tier = "PRE_MATCH",
                        match_reason = "自助收款开单时预匹配固化",
                        amount_diff = roAmt - mtAmt,
                        active = true,
                        create_date = now
                    });
                    await _db.SaveChangesAsync(ct);
                    if (tx != null) await tx.CommitAsync(ct);
                    await FollowLinkedOrderAsync(existingMt, new(existingMt.status, existingMt.amount, existingMt.receivable), ct);
                    await new RestaurantDiscountService(_db).SyncMeituanDiscountsToOrderAsync(order.id, existingMt, ct);
                    return true;
                }

                if (!MeituanUnpaidSnapshotCache.TryGet(mtOrderNo, out var syncItem) &&
                    trigger != null && !string.IsNullOrWhiteSpace(ro.table_no))
                {
                    var res = await trigger.GetUnpaidOrdersAsync(NormalizeTableNo(ro.table_no), ct);
                    if (res.Ok && res.Data is JsonElement el)
                    {
                        var fetched = MeituanOrderViewService.ParseCollectorUnpaidSyncItems(el);
                        MeituanUnpaidSnapshotCache.PutRange(fetched);
                        MeituanUnpaidSnapshotCache.TryGet(mtOrderNo, out syncItem);
                    }
                    // 店员选的可能是前天及更早的未结单
                    if (syncItem == null)
                    {
                        var older = await trigger.GetOlderUnpaidOrdersAsync(NormalizeTableNo(ro.table_no), ct);
                        if (older.Ok && older.Data is JsonElement olderEl && MeituanCollectorTriggerClient.IsOlderScope(olderEl))
                        {
                            MeituanUnpaidSnapshotCache.PutRange(MeituanOrderViewService.ParseCollectorUnpaidSyncItems(olderEl));
                            MeituanUnpaidSnapshotCache.TryGet(mtOrderNo, out syncItem);
                        }
                    }
                }

                if (syncItem == null)
                {
                    if (tx != null) await tx.CommitAsync(ct);
                    return false;
                }

                decimal mtPayable = syncItem.status == 200
                    ? syncItem.receivable
                    : (syncItem.payed > 0m ? syncItem.payed : syncItem.receivable);
                var decision = new MatchDecision
                {
                    Tier = "PRE_MATCH",
                    Reason = "自助收款开单时预匹配固化",
                    AmountDiff = roAmt - mtPayable,
                    Candidates = new List<CandidateMini>
                    {
                        new()
                        {
                            OrderId = order.id,
                            RestaurantOrderId = ro.id,
                            OrderCode = order.code ?? "",
                            TableNo = NormalizeTableNo(ro.table_no),
                            RoAmount = roAmt,
                            AnchorTime = now,
                            PreMatchedMeituanOrderNo = mtOrderNo
                        }
                    }
                };
                var inserted = await InsertMatchedOrderAsync(syncItem, decision, ct);
                if (tx != null) await tx.CommitAsync(ct);
                await FollowLinkedOrderAsync(inserted, new(inserted.status, inserted.amount, inserted.receivable), ct);
                return true;
            }
            finally
            {
                if (tx != null) await tx.DisposeAsync();
            }
        }
    }

    public static class MeituanUnpaidSnapshotCache
    {
        static readonly ConcurrentDictionary<string, (MeituanOrderSyncService.SyncOrderItem Item, DateTime CachedUtc)> Cache =
            new(StringComparer.Ordinal);
        static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

        public static void PutRange(IEnumerable<MeituanOrderSyncService.SyncOrderItem> items)
        {
            var now = DateTime.UtcNow;
            foreach (var it in items)
            {
                if (it == null || string.IsNullOrWhiteSpace(it.order_no)) continue;
                Cache[it.order_no.Trim()] = (it, now);
            }
            if (Cache.Count > 500)
            {
                var cutoff = now - Ttl;
                foreach (var kv in Cache)
                {
                    if (kv.Value.CachedUtc < cutoff)
                        Cache.TryRemove(kv.Key, out _);
                }
            }
        }

        public static bool TryGet(string orderNo, out MeituanOrderSyncService.SyncOrderItem? item)
        {
            item = null;
            if (string.IsNullOrWhiteSpace(orderNo)) return false;
            if (Cache.TryGetValue(orderNo.Trim(), out var entry))
            {
                if (DateTime.UtcNow - entry.CachedUtc <= Ttl)
                {
                    item = entry.Item;
                    return true;
                }
                Cache.TryRemove(orderNo.Trim(), out _);
            }
            return false;
        }
    }
}
