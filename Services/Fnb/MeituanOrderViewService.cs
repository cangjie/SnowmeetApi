using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Fnb
{
    public sealed class MeituanOrderViewService
    {
        readonly ApplicationDBContext? _db;

        public MeituanOrderViewService(ApplicationDBContext? db = null)
        {
            _db = db;
        }

        public sealed class MeituanDishView
        {
            internal string ItemNumber { get; set; } = "";
            internal string ProductKey { get; set; } = "";
            internal bool CollectorRetreat { get; set; }
            internal bool CollectorPresent { get; set; }
            // 美团整单撤掉时一起变成「已退」的菜；撤单前单独退的不算
            internal bool CanceledWithOrder { get; set; }
            public string name { get; set; } = "";
            public string specs { get; set; } = "";
            public string attrsText { get; set; } = "";
            public string unit { get; set; } = "";
            public decimal count { get; set; }
            public decimal unitPrice { get; set; }
            public decimal actualPrice { get; set; }
            public decimal totalPrice { get; set; }
            public bool isReturned { get; set; }
            public bool isGift { get; set; }
            public string comment { get; set; } = "";
            public string reason { get; set; } = "";
            public string categoryName { get; set; } = "";
            // 酒水、饮料、咖啡、特调饮品不参与打折（用户 2026-12-19 定）
            public bool noRateDiscount { get; set; }
        }

        public static readonly IReadOnlySet<string> NoRateDiscountCategories = new HashSet<string>(StringComparer.Ordinal) { "酒水", "饮料", "咖啡", "特调饮品" };

        // 2026-12-19 菜品库的分类。采集机新同步的菜品自带 cateName，这里只给以前入库的订单兜底
        static readonly IReadOnlyDictionary<string, string> KnownCategories = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["228255396"] = "炒菜", ["227782181"] = "热卤", ["227442918"] = "凉菜", ["228212787"] = "烧烤", ["227623677"] = "主食",
            ["254476056"] = "意式拿坡里披萨", ["227767223"] = "酒水", ["228212795"] = "饮料", ["228143859"] = "咖啡", ["277336786"] = "特调饮品",
            ["229816682"] = "美团团购套餐", ["227643623"] = "精酿啤酒", ["228228475"] = "草原蒙餐", ["228250055"] = "汤品",
            ["229639002"] = "白酒", ["229639003"] = "啤酒", ["279155185"] = "已停售", ["227439899"] = "加料", ["227439900"] = "餐盒"
        };

        static string ResolveCategory(JsonElement item)
        {
            string name = ReadString(item, "cateName").Trim();
            if (name.Length > 0) return name;
            string id = item.TryGetProperty("cateId", out var el) && el.ValueKind is JsonValueKind.Number or JsonValueKind.String ? el.ToString().Trim() : "";
            return KnownCategories.TryGetValue(id, out var known) ? known : "";
        }

        public sealed class MeituanDiscountView
        {
            public string name { get; set; } = "";
            public decimal amount { get; set; }
        }

        public sealed class MeituanOrderDetailView
        {
            public int? linkId { get; set; }
            public int? meituanId { get; set; }
            public int? orderId { get; set; }
            public string orderCode { get; set; } = "";
            // 关联的小程序订单状态，见 MiniOrderState
            public string orderState { get; set; } = "";
            // 小程序已收的钱，收款页的桌台列表用
            public decimal orderPaid { get; set; }
            public int? restaurantOrderId { get; set; }
            public string matchTier { get; set; } = "";
            public string matchReason { get; set; } = "";
            public decimal amountDiff { get; set; }
            public string orderNo { get; set; } = "";
            public string businessDate { get; set; } = "";
            public int status { get; set; }
            public string statusName { get; set; } = "";
            public string tableNo { get; set; } = "";
            public string rawTableName { get; set; } = "";
            public int? peopleCount { get; set; }
            public decimal amount { get; set; }
            public decimal discount { get; set; }
            public decimal receivable { get; set; }
            public decimal payed { get; set; }
            public string payTypeNames { get; set; } = "";
            public string comment { get; set; } = "";
            internal DateTimeOffset? CollectorOpenedAt { get; set; }
            public string? orderTime { get; set; }
            public string? checkoutTime { get; set; }
            public int currentVersion { get; set; } = 1;
            public string? updateDate { get; set; }
            // 采集机从美团抓这张单的时间，内容没变也会更新
            public string? capturedAt { get; set; }
            public int normalDishCount { get; set; }
            public int returnedDishCount { get; set; }
            public List<MeituanDishView> dishes { get; set; } = new();
            public List<MeituanDiscountView> discounts { get; set; } = new();
            public bool isPreCreatedUnpaid { get; set; }
            internal bool IsOlder { get; set; }
            public List<SelfPayDiscountItem> miniDiscounts { get; set; } = new();
            // 只有店员看订单时才填，见 GetByOrderIdAsync 的 includeOperations
            public List<RestaurantOperationLog.Entry> operations { get; set; } = new();
        }

        // 收款页弹窗用：小程序订单是否已经了结（已支付 / 已挂账 / 已招待 / 已完成 / 已关闭），没了结的是未支付、部分支付
        public static string MiniOrderState(int closed, int dealed, string? payOption, int entertain, bool hasPaid)
        {
            if (closed == 1) return "已关闭";
            if (hasPaid) return dealed == 1 ? "已支付" : "部分支付";
            if ((payOption ?? "").Trim() == "挂账") return "已挂账";
            if (dealed != 1) return "未支付";
            return entertain == 1 ? "已招待" : "已完成";
        }

        public sealed class TableUnpaidMeituanResponse
        {
            public bool collectorOnline { get; set; }
            public bool waitingLogin { get; set; }
            public bool roundRunning { get; set; }
            public string? lastRoundAt { get; set; }
            public string? fetchedAt { get; set; }
            // 服务器现在的北京时间：收款页拿它和 capturedAt 比，不用手机自己的时钟
            public string serverNow { get; set; } = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            public string? message { get; set; }
            public string? refreshWarning { get; set; }
            // 刷新已经在采集机上排队，等不及抓完就先返回了，页面过一会儿再查就有
            public bool refreshPending { get; set; }
            public MeituanOrderDetailView? matchedOrder { get; set; }
            public List<MeituanOrderDetailView> linkedOrders { get; set; } = new();
            // 美团已结账、小程序还没付款、桌子还没翻台的；只在查全部桌台时返回
            public List<MeituanOrderDetailView> settledUnpaidOrders { get; set; } = new();
            public MeituanOrderDetailView? recentLinkedOrder { get; set; }
            public List<MeituanOrderDetailView> orders { get; set; } = new();
            // 前天及更早、一直没结账的单（关联没关联小程序订单都在这里），只在 includeOlder 时查；不能自动选，要店员点
            public List<MeituanOrderDetailView> olderOrders { get; set; } = new();
        }

        public sealed record ParsedDetail(
            int? PeopleCount,
            List<MeituanDishView> Dishes,
            List<MeituanDiscountView> Discounts,
            int NormalDishCount,
            int ReturnedDishCount);

        public static ParsedDetail ParseDetail(JsonElement detailElement)
        {
            if (detailElement.ValueKind != JsonValueKind.Object)
                return new ParsedDetail(null, new List<MeituanDishView>(), new List<MeituanDiscountView>(), 0, 0);

            int? peopleCount = null;
            if (detailElement.TryGetProperty("orderBase", out var ob) && ob.ValueKind == JsonValueKind.Object)
            {
                int ppl = ReadInt(ob, "peopleCount");
                if (ppl > 0) peopleCount = ppl;
            }

            var giftItemNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var discountTotals = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var discountOrder = new List<string>();

            if (detailElement.TryGetProperty("discountList", out var discList) && discList.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in discList.EnumerateArray())
                {
                    if (d.ValueKind != JsonValueKind.Object) continue;
                    string info = ReadString(d, "discountInfo").Trim();
                    if (string.IsNullOrEmpty(info)) info = ReadString(d, "discountInfoFromDb").Trim();
                    if (string.IsNullOrEmpty(info)) info = "优惠";
                    decimal amt = FenToYuan(ReadDecimal(d, "discountAmount"));
                    if (amt != 0m)
                    {
                        if (!discountTotals.ContainsKey(info))
                        {
                            discountTotals[info] = 0m;
                            discountOrder.Add(info);
                        }
                        discountTotals[info] += amt;
                    }
                    if (info.Contains("赠", StringComparison.Ordinal))
                        ExtractGiftGoodsNos(ReadString(d, "detail"), giftItemNos);
                }
            }

            var discounts = discountOrder
                .Select(name => new MeituanDiscountView { name = name, amount = decimal.Round(discountTotals[name], 2) })
                .ToList();

            // 撤单会把每个菜的修改时间更新成撤单时间（实际最多差 1 毫秒），留 1 秒余量
            long? canceledAt = detailElement.TryGetProperty("orderBase", out var canceledBase) && ReadInt(canceledBase, "status") == 600
                && ReadLongNullable(canceledBase, "cancelTime") is long cancelMs && cancelMs > 0 ? cancelMs : null;
            var dishes = new List<MeituanDishView>();
            if (detailElement.TryGetProperty("itemList", out var itemList) && itemList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemList.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string name = ReadString(item, "name").Trim();
                    if (string.IsNullOrEmpty(name)) name = ReadString(item, "spuName").Trim();
                    if (string.IsNullOrEmpty(name)) continue;

                    string specs = ReadString(item, "specs").Trim();
                    string attrsText = ParseAttrsText(ReadString(item, "attrs"));
                    string unit = ReadString(item, "unit").Trim();
                    decimal count = ReadDecimalNullable(item, "count") ?? 1m;
                    decimal unitPrice = FenToYuan(ReadDecimal(item, "price"));
                    decimal actualPrice = FenToYuan(ReadDecimal(item, "actualPrice"));
                    decimal totalPrice = FenToYuan(ReadDecimal(item, "totalPrice"));
                    int status = ReadInt(item, "status");
                    string itemNo = ReadString(item, "itemNo").Trim();
                    string comment = ReadString(item, "comment").Trim();
                    string reason = ReadString(item, "reason").Trim();

                    bool isReturned = status == 3;
                    bool isGift = !isReturned && (
                        (unitPrice > 0m && totalPrice == 0m && actualPrice == 0m)
                        || (!string.IsNullOrEmpty(itemNo) && giftItemNos.Contains(itemNo))
                        || comment.Contains("赠", StringComparison.Ordinal));

                    string category = ResolveCategory(item);
                    dishes.Add(new MeituanDishView
                    {
                        ItemNumber = itemNo,
                        ProductKey = ReadString(item, "skuId").Trim() is { Length: > 0 } sku
                            ? sku : ReadString(item, "spuId").Trim(),
                        CollectorRetreat = ReadBool(item, "retreat") || ReadInt(item, "retreat") == 1,
                        CollectorPresent = ReadBool(item, "present") || ReadInt(item, "present") == 1,
                        categoryName = category,
                        noRateDiscount = NoRateDiscountCategories.Contains(category),
                        name = name,
                        specs = specs,
                        attrsText = attrsText,
                        unit = unit,
                        count = count,
                        unitPrice = unitPrice,
                        actualPrice = actualPrice,
                        totalPrice = totalPrice,
                        isReturned = isReturned,
                        CanceledWithOrder = isReturned && canceledAt is long c && ReadLongNullable(item, "modifyTime") is long m && m >= c - 1000,
                        isGift = isGift,
                        comment = comment,
                        reason = reason
                    });
                }
            }

            int normalCount = dishes.Count(d => !d.isReturned);
            int returnedCount = dishes.Count(d => d.isReturned);
            return new ParsedDetail(peopleCount, dishes, discounts, normalCount, returnedCount);
        }

        public static bool HasGiftInLatestJson(string? latestJson)
        {
            if (string.IsNullOrWhiteSpace(latestJson)) return false;
            try
            {
                using var doc = JsonDocument.Parse(latestJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("detail", out var detailEl))
                    return false;
                return ParseDetail(detailEl).Dishes.Any(d => d.isGift);
            }
            catch
            {
                return false;
            }
        }

        public async Task<Dictionary<int, MeituanOrderListSummary>> GetListSummariesAsync(
            IEnumerable<int> orderIds,
            CancellationToken ct = default)
        {
            if (_db == null) throw new InvalidOperationException("Database context is required");
            var idList = orderIds.Where(id => id > 0).Distinct().ToList();
            var map = new Dictionary<int, MeituanOrderListSummary>();
            if (idList.Count == 0) return map;

            var links = await _db.meituanOrderLink.AsNoTracking()
                .Include(l => l.meituanOrder)
                .Where(l => l.active && idList.Contains(l.order_id))
                .OrderBy(l => l.id)
                .ToListAsync(ct);

            foreach (var grp in links.GroupBy(l => l.order_id))
            {
                var distinctOrders = grp
                    .Where(l => l.meituanOrder != null)
                    .Select(l => l.meituanOrder!)
                    .GroupBy(o => o.id)
                    .Select(g => g.First())
                    .ToList();
                var orderNos = grp
                    .Select(l => string.IsNullOrWhiteSpace(l.meituanOrder?.order_no) ? l.meituan_order_no : l.meituanOrder!.order_no)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct()
                    .ToList();
                var linkRows = grp.ToList();
                decimal totalDiff = linkRows.Sum(l => l.amount_diff);
                map[grp.Key] = new MeituanOrderListSummary
                {
                    linkedCount = distinctOrders.Count > 0 ? distinctOrders.Count : orderNos.Count,
                    orderNos = orderNos,
                    firstStatusName = distinctOrders.FirstOrDefault()?.status_name ?? "",
                    totalAmount = decimal.Round(distinctOrders.Sum(o => o.amount), 2),
                    totalReceivable = decimal.Round(distinctOrders.Sum(o => o.receivable), 2),
                    totalPayed = decimal.Round(distinctOrders.Sum(o => o.payed), 2),
                    totalDiscount = decimal.Round(distinctOrders.Sum(o => o.discount), 2),
                    totalAmountDiff = decimal.Round(totalDiff, 2),
                    hasAmountDiff = linkRows.Any(l => Math.Abs(l.amount_diff) > 0.01m),
                    hasGift = distinctOrders.Any(o => HasGiftInLatestJson(o.latest_json)),
                    matchTiers = linkRows.Select(l => l.match_tier).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList(),
                    onAccountName = distinctOrders.Select(o => o.on_account_name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                    onAccountAmount = distinctOrders.Any(o => o.on_account_amount.HasValue)
                        ? decimal.Round(distinctOrders.Sum(o => o.on_account_amount ?? 0m), 2)
                        : null
                };
            }
            return map;
        }

        public async Task<List<MeituanOrderDetailView>> GetByOrderIdAsync(int orderId, CancellationToken ct = default, bool includeOperations = false)
        {
            if (_db == null) throw new InvalidOperationException("Database context is required");
            if (orderId <= 0) return new List<MeituanOrderDetailView>();

            var links = await _db.meituanOrderLink.AsNoTracking()
                .Include(l => l.meituanOrder)
                .Where(l => l.active && l.order_id == orderId)
                .OrderBy(l => l.restaurant_order_id)
                .ThenBy(l => l.id)
                .ToListAsync(ct);

            var miniEvents = includeOperations && links.Count > 0
                ? await RestaurantOperationLog.FromMiniOrderAsync(_db, orderId, ct)
                : new List<RestaurantOperationLog.Event>();
            var result = new List<MeituanOrderDetailView>(links.Count);
            foreach (var link in links)
            {
                var mo = link.meituanOrder;
                if (mo == null) continue;
                ParsedDetail parsed = new(null, new List<MeituanDishView>(), new List<MeituanDiscountView>(), 0, 0);
                List<RestaurantOperationLog.Event>? meituanEvents = null;
                if (!string.IsNullOrWhiteSpace(mo.latest_json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(mo.latest_json);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("detail", out var detailEl))
                        {
                            parsed = ParseDetail(detailEl);
                            if (includeOperations) meituanEvents = RestaurantOperationLog.FromMeituan(detailEl, mo.order_time, mo.checkout_time);
                        }
                    }
                    catch
                    {
                    }
                }

                if (includeOperations) meituanEvents ??= RestaurantOperationLog.FromMeituan(default, mo.order_time, mo.checkout_time);
                result.Add(new MeituanOrderDetailView
                {
                    operations = includeOperations ? RestaurantOperationLog.Merge(meituanEvents!, miniEvents) : new(),
                    linkId = link.id,
                    meituanId = mo.id,
                    orderId = link.order_id,
                    restaurantOrderId = link.restaurant_order_id,
                    matchTier = link.match_tier,
                    matchReason = link.match_reason,
                    amountDiff = decimal.Round(link.amount_diff, 2),
                    orderNo = mo.order_no,
                    businessDate = mo.business_date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    status = mo.status,
                    statusName = mo.status_name ?? (mo.status == 200 ? "未结账" : mo.status == 300 ? "已结账" : mo.status.ToString(CultureInfo.InvariantCulture)),
                    tableNo = !string.IsNullOrWhiteSpace(mo.table_no) ? mo.table_no! : MeituanOrderSyncService.NormalizeTableNo(mo.raw_table_name),
                    rawTableName = mo.raw_table_name ?? "",
                    peopleCount = parsed.PeopleCount,
                    amount = decimal.Round(mo.amount, 2),
                    discount = decimal.Round(mo.discount, 2),
                    receivable = decimal.Round(mo.receivable, 2),
                    payed = decimal.Round(mo.payed, 2),
                    payTypeNames = mo.pay_type_names ?? "",
                    comment = mo.comment ?? "",
                    orderTime = mo.order_time?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    checkoutTime = mo.checkout_time?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    currentVersion = mo.current_version,
                    updateDate = mo.update_date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    normalDishCount = parsed.NormalDishCount,
                    returnedDishCount = parsed.ReturnedDishCount,
                    dishes = parsed.Dishes,
                    discounts = parsed.Discounts
                });
            }
            return result;
        }

        public static TableUnpaidMeituanResponse ParseCollectorUnpaid(JsonElement root)
        {
            var resp = new TableUnpaidMeituanResponse
            {
                collectorOnline = true,
                waitingLogin = ReadBool(root, "waiting_login"),
                roundRunning = ReadBool(root, "round_running"),
                lastRoundAt = ReadNullableString(root, "last_round_at"),
                fetchedAt = ReadNullableString(root, "fetched_at")
            };

            if (resp.waitingLogin)
                resp.message = "美团管家登录已失效，请提醒店员在采集电脑重新登录";

            if (!root.TryGetProperty("orders", out var ordersEl) || ordersEl.ValueKind != JsonValueKind.Array)
                return resp;

            foreach (var item in ordersEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                item.TryGetProperty("detail", out var detailEl);
                JsonElement ob = default;
                bool hasOb = detailEl.ValueKind == JsonValueKind.Object &&
                             detailEl.TryGetProperty("orderBase", out ob) &&
                             ob.ValueKind == JsonValueKind.Object;

                var parsed = ParseDetail(detailEl);
                decimal amount = hasOb ? FenToYuan(ReadDecimal(ob, "amount")) : 0m;
                decimal? receivableNullable = hasOb ? ReadDecimalNullable(ob, "receivable") : null;
                decimal receivable = receivableNullable.HasValue ? FenToYuan(receivableNullable.Value) : amount;
                decimal discount = hasOb ? FenToYuan(ReadDecimal(ob, "discount")) : 0m;
                decimal payed = hasOb ? FenToYuan(ReadDecimal(ob, "payed")) : 0m;
                int status = hasOb ? ReadInt(ob, "status") : 200;
                string statusName = hasOb ? ReadString(ob, "statusName").Trim() : "";
                if (string.IsNullOrEmpty(statusName)) statusName = status == 200 ? "未结账" : status.ToString(CultureInfo.InvariantCulture);

                string orderNo = ReadString(item, "order_no").Trim();
                if (string.IsNullOrEmpty(orderNo) && hasOb) orderNo = ReadString(ob, "orderNo").Trim();

                string rawTable = ReadString(item, "raw_table_name");
                if (string.IsNullOrEmpty(rawTable) && hasOb) rawTable = ReadString(ob, "tableName");
                string tableNo = ReadString(item, "table_no");
                if (string.IsNullOrEmpty(tableNo)) tableNo = MeituanOrderSyncService.NormalizeTableNo(rawTable);

                resp.orders.Add(new MeituanOrderDetailView
                {
                    orderNo = orderNo,
                    businessDate = ReadString(item, "business_date"),
                    status = status,
                    statusName = statusName,
                    tableNo = tableNo,
                    rawTableName = rawTable,
                    peopleCount = parsed.PeopleCount,
                    amount = amount,
                    discount = discount,
                    receivable = receivable,
                    payed = payed,
                    comment = hasOb ? ReadString(ob, "comment").Trim() : "",
                    CollectorOpenedAt = hasOb ? EpochMsToBeijing(ReadLongNullable(ob, "orderTime")) : null,
                    orderTime = hasOb ? EpochMsToBeijingString(ReadLongNullable(ob, "orderTime")) : null,
                    checkoutTime = hasOb ? EpochMsToBeijingString(ReadLongNullable(ob, "checkoutTime")) : null,
                    currentVersion = ReadInt(item, "version") is int v and > 0 ? v : 1,
                    updateDate = ReadNullableString(item, "updated_at"),
                    capturedAt = ReadNullableString(item, "captured_at"),
                    normalDishCount = parsed.NormalDishCount,
                    returnedDishCount = parsed.ReturnedDishCount,
                    dishes = parsed.Dishes,
                    discounts = parsed.Discounts
                });
            }

            return resp;
        }

        public static List<MeituanOrderSyncService.SyncOrderItem> ParseCollectorUnpaidSyncItems(JsonElement root)
        {
            var list = new List<MeituanOrderSyncService.SyncOrderItem>();
            if (!root.TryGetProperty("orders", out var ordersEl) || ordersEl.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in ordersEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                item.TryGetProperty("detail", out var detailEl);
                JsonElement ob = default;
                bool hasOb = detailEl.ValueKind == JsonValueKind.Object &&
                             detailEl.TryGetProperty("orderBase", out ob) &&
                             ob.ValueKind == JsonValueKind.Object;

                string orderNo = ReadString(item, "order_no").Trim();
                if (string.IsNullOrEmpty(orderNo) && hasOb) orderNo = ReadString(ob, "orderNo").Trim();
                if (string.IsNullOrEmpty(orderNo)) continue;

                string mtId = hasOb && ob.TryGetProperty("id", out var idEl)
                    ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : (idEl.GetString() ?? ""))
                    : "";
                string rawTable = ReadString(item, "raw_table_name");
                if (string.IsNullOrEmpty(rawTable) && hasOb) rawTable = ReadString(ob, "tableName");
                decimal amount = hasOb ? FenToYuan(ReadDecimal(ob, "amount")) : 0m;
                decimal? receivableNullable = hasOb ? ReadDecimalNullable(ob, "receivable") : null;
                decimal receivable = receivableNullable.HasValue ? FenToYuan(receivableNullable.Value) : amount;
                decimal discount = hasOb ? FenToYuan(ReadDecimal(ob, "discount")) : 0m;
                decimal payed = hasOb ? FenToYuan(ReadDecimal(ob, "payed")) : 0m;
                decimal income = hasOb ? FenToYuan(ReadDecimal(ob, "income")) : 0m;
                int status = hasOb ? ReadInt(ob, "status") : 200;
                if (status <= 0) status = 200;
                string statusName = hasOb ? ReadString(ob, "statusName").Trim() : "";
                if (string.IsNullOrEmpty(statusName)) statusName = status == 200 ? "未结账" : status.ToString(CultureInfo.InvariantCulture);

                string latestJson = detailEl.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Serialize(new { detail = detailEl, refunds = Array.Empty<object>() })
                    : "{}";

                list.Add(new MeituanOrderSyncService.SyncOrderItem
                {
                    order_no = orderNo,
                    meituan_order_id = mtId,
                    business_date = ReadString(item, "business_date"),
                    kind = "店内",
                    source_name = hasOb ? ReadNullableString(ob, "sourceName") : null,
                    status = status,
                    status_name = statusName,
                    raw_table_name = rawTable,
                    amount = amount,
                    receivable = receivable,
                    payed = payed,
                    income = income,
                    discount = discount,
                    comment = hasOb ? ReadString(ob, "comment").Trim() : null,
                    order_time = hasOb ? EpochMsToBeijingString(ReadLongNullable(ob, "orderTime")) : null,
                    checkout_time = hasOb ? EpochMsToBeijingString(ReadLongNullable(ob, "checkoutTime")) : null,
                    version = ReadInt(item, "version") is int v and > 0 ? v : 1,
                    content_hash = "",
                    latest_json = latestJson
                });
            }
            return list;
        }

        static void ExtractGiftGoodsNos(string? detailJson, HashSet<string> giftItemNos)
        {
            if (string.IsNullOrWhiteSpace(detailJson)) return;
            try
            {
                using var doc = JsonDocument.Parse(detailJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                if (!doc.RootElement.TryGetProperty("actualUsedDiscountPlanList", out var plans) || plans.ValueKind != JsonValueKind.Array)
                    return;
                foreach (var plan in plans.EnumerateArray())
                {
                    if (plan.ValueKind != JsonValueKind.Object) continue;
                    if (!plan.TryGetProperty("conditionGoodsList", out var goods) || goods.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var g in goods.EnumerateArray())
                    {
                        if (g.ValueKind != JsonValueKind.Object) continue;
                        string no = ReadString(g, "goodsNo").Trim();
                        if (!string.IsNullOrEmpty(no)) giftItemNos.Add(no);
                    }
                }
            }
            catch
            {
            }
        }

        static string ParseAttrsText(string? attrsJson)
        {
            if (string.IsNullOrWhiteSpace(attrsJson) || attrsJson.Trim() == "[]") return "";
            try
            {
                using var doc = JsonDocument.Parse(attrsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return "";
                var parts = new List<string>();
                foreach (var group in doc.RootElement.EnumerateArray())
                {
                    if (group.ValueKind != JsonValueKind.Object) continue;
                    bool added = false;
                    if (group.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in vals.EnumerateArray())
                        {
                            if (v.ValueKind != JsonValueKind.Object) continue;
                            string text = ReadString(v, "value").Trim();
                            if (!string.IsNullOrEmpty(text) && !parts.Contains(text))
                            {
                                parts.Add(text);
                                added = true;
                            }
                        }
                    }
                    if (!added)
                    {
                        string gname = ReadString(group, "name").Trim();
                        if (!string.IsNullOrEmpty(gname) && !parts.Contains(gname))
                            parts.Add(gname);
                    }
                }
                return string.Join("、", parts);
            }
            catch
            {
                return "";
            }
        }

        static decimal FenToYuan(decimal fen) => decimal.Round(fen / 100m, 2);

        static string? EpochMsToBeijingString(long? ms) =>
            EpochMsToBeijing(ms)?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        static DateTimeOffset? EpochMsToBeijing(long? ms)
        {
            if (ms is not > 0 or > 253402271999999L) return null;
            return DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).ToOffset(TimeSpan.FromHours(8));
        }

        public sealed record DishTimeLine(decimal Qty, DateTime ItemTime, DateTime? ReturnTime);

        /// <summary>订单原文里某个菜的每一笔：点单时间对应沽清扣减；退菜会把那一笔的修改时间更新成退菜时间，对应沽清退库。</summary>
        public static List<DishTimeLine> ReadDishTimeLines(string? latestJson, string dishCode)
        {
            var lines = new List<DishTimeLine>();
            if (string.IsNullOrWhiteSpace(latestJson)) return lines;
            try
            {
                using var doc = JsonDocument.Parse(latestJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.Object
                    || !detail.TryGetProperty("itemList", out var items) || items.ValueKind != JsonValueKind.Array)
                    return lines;
                foreach (var item in items.EnumerateArray())
                {
                    if (ReadString(item, "spuId").Trim() != dishCode) continue;
                    if (ReadLongNullable(item, "createdTime") is not long created || created <= 0) continue;
                    DateTime? returned = ReadInt(item, "status") == 3
                        ? BeijingTime(ReadLongNullable(item, "modifyTime") is long m && m > 0 ? m : created)
                        : null;
                    lines.Add(new DishTimeLine(ReadDecimalNullable(item, "count") ?? 1m, BeijingTime(created), returned));
                }
            }
            catch (JsonException)
            {
            }
            return lines;
        }

        static DateTime BeijingTime(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(8)).DateTime;

        static string ReadString(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return "";
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                _ => ""
            };
        }

        static string? ReadNullableString(JsonElement el, string prop)
        {
            string s = ReadString(el, prop).Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        static bool ReadBool(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return false;
            return v.ValueKind == JsonValueKind.True;
        }

        static int ReadInt(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out decimal d)) return (int)d;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int si)) return si;
            return 0;
        }

        static long? ReadLongNullable(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)) return l;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (long)d;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long sl)) return sl;
            return null;
        }

        static decimal ReadDecimal(JsonElement el, string prop) => ReadDecimalNullable(el, prop) ?? 0m;

        static decimal? ReadDecimalNullable(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out decimal d)) return d;
            if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal sd)) return sd;
            return null;
        }
    }
}
