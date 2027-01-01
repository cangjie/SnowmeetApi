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
    public sealed partial class MeituanDishStockService
    {
        readonly ApplicationDBContext _db;

        public MeituanDishStockService(ApplicationDBContext db)
        {
            _db = db;
        }

        /// <summary>
        /// 测试开关：能不能盘点以前的日期。工作目录 config.allowPastStocktake 内容为 1 时打开，没有这个文件或是别的内容都算关闭。
        /// 每次请求现读，改了马上生效，不用重启后端，也不用改小程序。
        /// </summary>
        public Func<bool> AllowPastStocktake { get; set; } = () => MeituanCollectorMonitor.ReadConfigLine("config.allowPastStocktake") == "1";

        /// <summary>开关关闭时只能盘当前营业日：日期和盘点时刻都不能早于它（打开以前的盘点单再保存，时刻是以前的，也不行）</summary>
        bool CanStocktake(DateTime date, DateTime asOf, DateTime now)
        {
            var today = BizDayStart(now);
            return (date.Date >= today.Date && asOf >= today) || AllowPastStocktake();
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
            /// <summary>上一个营业日（所选日期前一天 6 点到当天 6 点）的扣减和退库</summary>
            public decimal prev_deduct_qty { get; set; }
            public decimal prev_return_qty { get; set; }
            /// <summary>按时间段查询时才有：期内入库（总数调高）、出库（扣减 + 总数调低）、退库（退菜）；从没设过总数的菜为 null</summary>
            public decimal? in_qty { get; set; }
            public decimal? out_qty { get; set; }
            public decimal? period_return_qty { get; set; }
            /// <summary>按时间段查询时才有。期初 + 入库 − 销售 + 差 = 结余（theoretical_qty）。
            /// 入库是设总数带来的增减（调低为负），销售已减去退菜，差是期内盘点的盈亏</summary>
            public decimal? opening_qty { get; set; }
            /// <summary>期初分在各位置多少，和返回的 places 一一对应；期初之前没盘点过的为 null，不知道放在哪</summary>
            public List<decimal>? opening_place_qtys { get; set; }
            public decimal? stock_in_qty { get; set; }
            public decimal? sale_qty { get; set; }
            public decimal? adjust_qty { get; set; }
            /// <summary>结余；之前盘点过的从盘点数接着算。看某张盘点单时是那次盘点之前的</summary>
            public decimal? theoretical_qty { get; set; }
            /// <summary>结余分在各位置多少，和返回的 places 一一对应；没有结余、或从没盘点过（不知道放在哪）的为 null</summary>
            public List<decimal>? place_qtys { get; set; }
            public decimal? saved_actual_qty { get; set; }
            /// <summary>所看的盘点单在各位置填的数，和 places 一一对应</summary>
            public List<decimal>? saved_place_qtys { get; set; }
            public decimal? saved_diff_qty { get; set; }
            public string? saved_note { get; set; }
            public int? sort_order { get; set; }
            /// <summary>各存放位置自己的顺序（位置 id → 第几位），没单独设过的位置不在里面</summary>
            public Dictionary<int, int> place_sorts { get; set; } = new();
            /// <summary>店里给菜起的简称，没设为 null</summary>
            public string? short_name { get; set; }
            /// <summary>这个商品是几点盘的（所看的盘点单或草稿里的）。有值时这一行的各项数字都算到这个时刻</summary>
            public string? count_time { get; set; }
            /// <summary>单瓶容量（毫升），没设为 null</summary>
            public int? bottle_ml { get; set; }
            /// <summary>只给旧小程序用，新的看 pack_sizes</summary>
            public int? bottles_per_case { get; set; }
            /// <summary>人工填的商品名，不同商品可以一样；没设为 null</summary>
            public string? product_name { get; set; }
            /// <summary>每件多少瓶，可以有几种，从小到大</summary>
            public List<int> pack_sizes { get; set; } = new();
            /// <summary>各到期日还剩多少，合计等于 theoretical_qty。开关没开、没有结余时为 null</summary>
            public DishExpiryView? expiry { get; set; }
            /// <summary>这段时间里的每次入库（调高总数）登记了没有，早的在前。开关没开时为 null</summary>
            public List<DishInboundBrief>? inbounds { get; set; }
        }

        public sealed class DishPlace
        {
            public int id { get; set; }
            public string name { get; set; } = "";
            /// <summary>已经删掉的位置，只因为所看的盘点单在那里盘过才列出来</summary>
            public bool removed { get; set; }
        }

        public sealed class SaveDishPlaceItem
        {
            /// <summary>新增的不填</summary>
            public int? id { get; set; }
            public string? name { get; set; }
        }

        public sealed class SaveDishPlacesRequest
        {
            /// <summary>按显示顺序，第一个是默认位置</summary>
            public List<SaveDishPlaceItem> items { get; set; } = new();
            public List<int> removed_ids { get; set; } = new();
        }

        public sealed class PlaceQty
        {
            public int place_id { get; set; }
            public decimal qty { get; set; }
            /// <summary>这个位置推算应有多少，只用来写盘点异常记录</summary>
            public decimal? theoretical_qty { get; set; }
        }

        public sealed class SaveDishSpecRequest
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            public int? bottle_ml { get; set; }
            public int? bottles_per_case { get; set; }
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
            /// <summary>哪个存放位置的顺序，0 是通用</summary>
            public int place_id { get; set; }
            public List<SaveDishSortItem> items { get; set; } = new();
        }

        /// <summary>草稿里的一个商品</summary>
        public sealed class StocktakeDraftItem
        {
            public string dish_code { get; set; } = "";
            public string dish_tag { get; set; } = "";
            public string category_name { get; set; } = "";
            /// <summary>填了数的位置，空着的不在里面</summary>
            public List<PlaceQty> qtys { get; set; } = new();
            /// <summary>点「无误」之前填的，取消时恢复</summary>
            public List<PlaceQty>? before { get; set; }
            public bool confirmed { get; set; }
            public DateTime count_time { get; set; }
        }

        public sealed class StocktakeDraftView
        {
            public int stocktake_id { get; set; }
            public string as_of_time { get; set; } = "";
            public string categories { get; set; } = "";
            public string? remark { get; set; }
            public List<StocktakeDraftItem> items { get; set; } = new();
        }

        public sealed class SaveDraftItemInput
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? category_name { get; set; }
            public List<PlaceQty> qtys { get; set; } = new();
            public List<PlaceQty>? before { get; set; }
            public bool confirmed { get; set; }
            /// <summary>改回和保存过的一样，不用留草稿了</summary>
            public bool remove { get; set; }
            /// <summary>数量是多少秒之前填的，盘点时间按服务器时钟往前推，不受手机时间不准、没网晚传的影响；数量没变的不给，盘点时间不动</summary>
            public double? age_seconds { get; set; }
        }

        public sealed class SaveDraftRequest
        {
            public string stocktake_date { get; set; } = "";
            /// <summary>页面选的起始日期，返回的行按它算期初</summary>
            public string? start_date { get; set; }
            public int stocktake_id { get; set; }
            public string? categories { get; set; }
            /// <summary>null 表示这次没改备注</summary>
            public string? remark { get; set; }
            public bool remove_remark { get; set; }
            /// <summary>清空整张草稿</summary>
            public bool clear { get; set; }
            /// <summary>这次改了的商品，没提到的不动；可以为空，只取最新的核对数字</summary>
            public List<SaveDraftItemInput> items { get; set; } = new();
        }

        public sealed class SaveDraftResponse
        {
            public StocktakeDraftView? draft { get; set; }
            /// <summary>草稿里的和这次改了的商品，数字算到各自盘点的时刻</summary>
            public List<DishStockSnapshotItem> items { get; set; } = new();
        }

        public sealed class DishStockSnapshotResponse
        {
            /// <summary>自己在所看的盘点单（或新盘点）上还没保存的草稿</summary>
            public StocktakeDraftView? draft { get; set; }
            public string date { get; set; } = "";
            /// <summary>按时间段查询时的统计起点</summary>
            public string? period_start { get; set; }
            public string as_of_time { get; set; } = "";
            public string prev_date { get; set; } = "";
            public bool is_today { get; set; }
            public bool is_realtime { get; set; }
            /// <summary>现在看的这个日期能不能盘点，不能时小程序只给看</summary>
            public bool can_stocktake { get; set; }
            public string categories { get; set; } = "";
            public List<string> available_categories { get; set; } = new();
            public string? last_sync_at { get; set; }
            public string? refresh_warning { get; set; }
            public StocktakeBrief? selected_stocktake { get; set; }
            public List<StocktakeBrief> day_stocktakes { get; set; } = new();
            public List<DishPlace> places { get; set; } = new();
            /// <summary>到期日功能有没有打开，没打开时小程序不显示任何到期日相关的内容</summary>
            public bool expiry_on { get; set; }
            /// <summary>全店用过的商品名，去重</summary>
            public List<string> product_names { get; set; } = new();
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
            /// <summary>几点盘的，不给按整张单的 as_of_time；单里已有的商品保留第一次的</summary>
            public string? count_time { get; set; }
            /// <summary>各位置的数量，给了 actual_qty 就按它们相加算</summary>
            public List<PlaceQty>? places { get; set; }
            public string? note { get; set; }
        }

        public sealed class SaveStocktakeRequest
        {
            public string stocktake_date { get; set; } = "";
            public string? as_of_time { get; set; }
            public string? categories { get; set; }
            /// <summary>这些是哪张草稿里的（0 是新盘点），保存后从草稿去掉；旧小程序不给</summary>
            public int? draft_stocktake_id { get; set; }
            /// <summary>接着同一张单保存时：null 保留原来的备注，空字符串清掉</summary>
            public string? remark { get; set; }
            public List<SaveStocktakeLineInput> lines { get; set; } = new();
            /// <summary>接着同一张单保存时，原来盘过、这次清空了的商品</summary>
            public List<StocktakeDishKey> cleared { get; set; } = new();
        }

        public sealed class StocktakeDishKey
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
        }

        /// <summary>盘点只管这几个分类，「全部」也只是它们加起来；别的菜在美团设过总数（比如设成 0 停售）也不进盘点表</summary>
        static readonly string[] StocktakeCategories = { "饮料", "酒水" };

        static List<string> ParseCategories(string? csv, out string normalized)
        {
            string raw = (csv ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                normalized = string.Join(",", StocktakeCategories);
                return StocktakeCategories.ToList();
            }
            if (raw.Equals("all", StringComparison.OrdinalIgnoreCase) || raw == "全部")
            {
                normalized = "全部";
                return StocktakeCategories.ToList();
            }
            var list = raw.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct()
                .ToList();
            if (list.Count == 0)
            {
                normalized = string.Join(",", StocktakeCategories);
                return StocktakeCategories.ToList();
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

        /// <summary>营业日从早上 6 点算到次日 6 点</summary>
        public const int BizStartHour = 6;

        static DateTime BizDayStart(DateTime time) => time.AddHours(-BizStartHour).Date.AddHours(BizStartHour);

        /// <summary>一道菜从头推到某个时刻的库存账。In/Out/Return 是旧小程序看的入库、出库、退库</summary>
        sealed class StockLedger
        {
            /// <summary>现在有没有库存数：设过总数或盘点过，且之后没有取消设置</summary>
            public bool Known;
            public bool EverKnown;
            /// <summary>盘点过没有。没盘点过时 Places 只有合计可用，分在哪个位置是不知道的</summary>
            public bool Counted, OpeningCounted;
            public decimal Opening, In, Out, Return, SetChange, Sale, Adjust;
            /// <summary>各位置的数量，加起来就是结余；第一个是默认位置</summary>
            public decimal[] Places = Array.Empty<decimal>();
            public decimal[] OpeningPlaces = Array.Empty<decimal>();
            public decimal Stock => Places.Sum();

            // 入库、退库进默认位置；卖出从默认位置起依次扣，都扣完了还不够就记成默认位置负数
            public void Move(decimal change)
            {
                for (int i = 0; i < Places.Length && change < 0m; i++)
                {
                    decimal n = Math.Min(Math.Max(Places[i], 0m), -change);
                    Places[i] -= n;
                    change += n;
                }
                Places[0] += change;
            }
        }

        // 盘点填的数接着往后算，直到美团那边重新设总数。只有知道库存数的时候扣减才算数。
        // 取消设置后再设总数，和取消前最后的库存比，不把整个总数都算成入库。
        // periodStart 为空时只推库存，不分期内期外。steps 给了就把每一步变动记进去，推算到期日用
        static StockLedger BuildLedger(
            IEnumerable<MeituanDishOutStockOp> ops, IEnumerable<MeituanDishOutStockDelta> deltas,
            IEnumerable<MeituanDishStocktakeLine> counts, List<DishPlace> places, DateTime? periodStart, DateTime end,
            List<StockStep>? steps = null)
        {
            var timeline = ops.Where(o => o.op_time <= end)
                .Select(o => (Time: o.op_time, Order: 0, Id: o.id, Raw: (object)o))
                .Concat(deltas.Where(d => d.window_start <= end)
                    .Select(d => (Time: d.window_start, Order: 1, Id: d.id, Raw: (object)d)))
                .Concat(counts.Select(c => (Time: c.CountedAt, Order: 2, Id: c.id, Raw: (object)c)))
                .OrderBy(x => x.Time).ThenBy(x => x.Order).ThenBy(x => x.Id);
            var led = new StockLedger { Places = new decimal[places.Count], OpeningPlaces = new decimal[places.Count] };
            foreach (var x in timeline)
            {
                decimal set = 0m, sold = 0m, ret = 0m, adjust = 0m;
                decimal before = led.Stock;
                if (x.Raw is MeituanDishOutStockOp op)
                {
                    led.Known = string.Equals(op.plan_type.Trim(), "按总数设置", StringComparison.Ordinal) && op.set_qty.HasValue;
                    if (!led.Known) continue;
                    set = op.set_qty!.Value - before;
                    led.Move(set);
                }
                else if (x.Raw is MeituanDishOutStockDelta d)
                {
                    if (!led.Known) continue;
                    sold = d.deduct_qty;
                    ret = d.return_qty;
                    led.Move(-sold);
                    led.Move(ret);
                }
                else
                {
                    var c = (MeituanDishStocktakeLine)x.Raw;
                    led.Places = PlacesOf(c, places);
                    // 之前没有库存数的，第一次盘到的和第一次设总数一样算入库，不算盘点差异
                    if (led.Known) adjust = led.Stock - before;
                    else set = led.Stock - before;
                    led.Known = led.Counted = true;
                }
                led.EverKnown = true;
                steps?.Add(new StockStep(x.Time, x.Raw, set, sold, ret, adjust));
                if (!(x.Time >= periodStart))
                {
                    led.Opening = led.Stock;
                    led.OpeningPlaces = led.Places.ToArray();
                    led.OpeningCounted = led.Counted;
                    continue;
                }
                led.SetChange += set;
                led.In += Math.Max(set, 0m);
                led.Out += sold + Math.Max(-set, 0m);
                led.Return += ret;
                led.Sale += sold - ret;
                led.Adjust += adjust;
            }
            return led;
        }

        // 没分位置的、以及盘在已删除位置上的，都算在默认位置
        static decimal[] PlacesOf(MeituanDishStocktakeLine line, List<DishPlace> places)
        {
            var qtys = new decimal[places.Count];
            foreach (var p in line.places)
                qtys[Math.Max(places.FindIndex(x => x.id == p.place_id), 0)] += p.qty;
            if (line.places.Count == 0) qtys[0] = line.actual_qty ?? 0m;
            return qtys;
        }

        async Task<List<DishPlace>> LoadPlacesAsync(CancellationToken ct)
        {
            var places = await _db.meituanDishPlace.AsNoTracking()
                .Where(x => x.valid == 1).OrderBy(x => x.sort_order).ThenBy(x => x.id)
                .Select(x => new DishPlace { id = x.id, name = x.name })
                .ToListAsync(ct);
            if (places.Count == 0) places.Add(new DishPlace { name = "餐柜" });
            return places;
        }

        /// <param name="rangeStart">给了就按时间段查：从这天 6 点到 targetDate 次日 6 点（没到就算到现在）</param>
        /// <param name="draftStaffId">给了就带上这个店员当天的盘点草稿，草稿里的商品算到各自盘点的时刻</param>
        /// <param name="openDraft">刚进盘点页：有草稿就直接打开最后改的那张，分类也用草稿的</param>
        public async Task<DishStockSnapshotResponse> GetSnapshotAsync(
            DateTime? targetDate = null,
            TimeSpan? targetTime = null,
            string? categoriesCsv = null,
            int? stocktakeId = null,
            DateTime? nowOverride = null,
            CancellationToken ct = default,
            DateTime? rangeStart = null,
            int? draftStaffId = null,
            bool openDraft = false)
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

            // 草稿只有当前营业日的；它接着的那张盘点单被删掉了的不算
            var drafts = new List<MeituanDishStocktakeDraft>();
            if (draftStaffId.HasValue && firstDate.HasValue && date == BizDayStart(now).Date)
                drafts = (await _db.meituanDishStocktakeDraft.AsNoTracking()
                        .Where(x => x.staff_id == draftStaffId.Value && x.stocktake_date == date)
                        .OrderByDescending(x => x.update_date).ToListAsync(ct))
                    .Where(x => x.stocktake_id == 0 || dayStocktakes.Any(s => s.id == x.stocktake_id)).ToList();
            if (openDraft && drafts.Count > 0)
            {
                stocktakeId = drafts[0].stocktake_id == 0 ? null : drafts[0].stocktake_id;
                categoriesCsv = drafts[0].categories;
            }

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
                asOfTime = date.AddHours(BizStartHour);
            }

            DateTime? periodStart = firstDate?.AddHours(BizStartHour);
            // 以前半夜存的盘点记在自然日上，盘点时刻早于当天 6 点，从那个营业日算起
            if (selected != null && periodStart > asOfTime) periodStart = BizDayStart(asOfTime);

            var filterCats = ParseCategories(categoriesCsv, out string normalizedCats);

            var draft = drafts.FirstOrDefault(x => x.stocktake_id == (selected?.id ?? 0));
            var draftItems = DraftItemsOf(draft).ToDictionary(x => (x.dish_code, x.dish_tag));
            var savedLines = selected == null ? new List<MeituanDishStocktakeLine>() : await _db.meituanDishStocktakeLine.AsNoTracking()
                .Include(x => x.places)
                .Where(x => x.stocktake_id == selected.id)
                .ToListAsync(ct);
            // 盘过的商品各自算到盘点的时刻，可能比整张单的时刻晚
            DateTime loadEnd = savedLines.Select(x => x.count_time ?? asOfTime).Concat(draftItems.Values.Select(x => x.count_time)).Append(asOfTime).Max();

            var ops = await _db.meituanDishOutStockOp.AsNoTracking()
                .Where(x => x.op_time <= loadEnd)
                .OrderBy(x => x.op_time)
                .ThenBy(x => x.id)
                .ToListAsync(ct);

            var deltas = await _db.meituanDishOutStockDelta.AsNoTracking()
                .Where(x => x.window_start <= loadEnd)
                .ToListAsync(ct);

            // 看某张盘点单时，只算它之前的盘点
            int selectedId = selected?.id ?? 0;
            var countsByKey = (await _db.meituanDishStocktakeLine.AsNoTracking()
                    .Include(x => x.stocktake)
                    .Include(x => x.places)
                    .Where(x => x.actual_qty != null && x.stocktake_id != selectedId && (x.count_time ?? x.stocktake!.as_of_time) <= loadEnd)
                    .ToListAsync(ct))
                .ToLookup(x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()));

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

            var places = await LoadPlacesAsync(ct);
            Dictionary<(string Code, string Tag), MeituanDishStocktakeLine>? savedLineMap = null;
            if (selected != null)
            {
                // 这张单在已删除的位置上盘到过东西，那一列也要显示
                var goneIds = savedLines.SelectMany(x => x.places).Where(p => p.qty != 0m).Select(p => p.place_id)
                    .Distinct().Where(id => places.All(p => p.id != id)).ToList();
                if (goneIds.Count > 0)
                    places.AddRange(await _db.meituanDishPlace.AsNoTracking()
                        .Where(x => goneIds.Contains(x.id)).OrderBy(x => x.sort_order).ThenBy(x => x.id)
                        .Select(x => new DishPlace { id = x.id, name = x.name, removed = true })
                        .ToListAsync(ct));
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

            var expiry = await LoadExpiryAsync(ct); // 开关没开时是 null，后面都不算
            DateTime prevEnd = date.AddHours(BizStartHour);
            DateTime prevStart = prevEnd.AddDays(-1);
            var items = new List<DishStockSnapshotItem>();
            foreach (var kv in metaByKey)
            {
                var key = kv.Key;
                var meta = kv.Value;
                if (!filterCats.Contains(meta.Cat))
                    continue;

                MeituanDishStocktakeLine? savedLine = null;
                savedLineMap?.TryGetValue(key, out savedLine);
                var draftItem = draftItems.GetValueOrDefault(key);
                DateTime? countTime = savedLine != null ? savedLine.count_time : draftItem?.count_time;
                DateTime end = countTime ?? asOfTime;

                var opList = opsByKey.TryGetValue(key, out var keyOps) ? keyOps.Where(x => x.op_time <= end).ToList() : new();
                var latestOp = opList.LastOrDefault();
                bool tracked = latestOp != null &&
                               string.Equals(latestOp.plan_type.Trim(), "按总数设置", StringComparison.Ordinal) &&
                               latestOp.set_qty.HasValue;

                decimal deduct = 0m;
                decimal ret = 0m;
                if (tracked && latestOp != null)
                {
                    DateTime anchorTime = latestOp.op_time;
                    if (deltasByKey.TryGetValue(key, out var dList))
                    {
                        foreach (var d in dList)
                        {
                            if (d.window_start >= anchorTime && d.window_start <= end)
                            {
                                deduct += d.deduct_qty;
                                ret += d.return_qty;
                            }
                        }
                    }
                }

                var prevDay = deltasByKey.TryGetValue(key, out var all)
                    ? all.Where(d => d.window_start >= prevStart && d.window_start < prevEnd).ToList()
                    : new List<MeituanDishOutStockDelta>();

                var counts = countsByKey[key].Where(c => c.CountedAt < end || (c.CountedAt == end && (selectedId == 0 || c.stocktake_id < selectedId)));
                var steps = expiry == null ? null : new List<StockStep>();
                var led = BuildLedger(opList, all ?? new(), counts, places, periodStart, end, steps);
                bool hasFlow = periodStart.HasValue && led.EverKnown;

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
                    in_qty = hasFlow ? led.In : null,
                    out_qty = hasFlow ? led.Out : null,
                    period_return_qty = hasFlow ? led.Return : null,
                    opening_qty = hasFlow ? led.Opening : null,
                    opening_place_qtys = hasFlow && led.OpeningCounted ? led.OpeningPlaces.ToList() : null,
                    stock_in_qty = hasFlow ? led.SetChange : null,
                    sale_qty = hasFlow ? led.Sale : null,
                    adjust_qty = hasFlow ? led.Adjust : null,
                    theoretical_qty = led.Known ? led.Stock : null,
                    place_qtys = led.Known && led.Counted ? led.Places.ToList() : null,
                    saved_actual_qty = savedLine?.actual_qty,
                    saved_place_qtys = savedLine?.actual_qty == null ? null : PlacesOf(savedLine, places).ToList(),
                    saved_diff_qty = savedLine?.diff_qty,
                    saved_note = savedLine?.note,
                    count_time = countTime?.ToString("yyyy-MM-dd HH:mm:ss"),
                    expiry = steps != null && led.Known ? expiry!.ViewOf(key.Code, key.Tag, steps, end) : null,
                    inbounds = steps == null ? null : expiry!.InboundsOf(key.Code, key.Tag, steps, periodStart)
                });
            }

            var placeSorts = (await _db.meituanDishPlaceSort.AsNoTracking().ToListAsync(ct))
                .ToLookup(x => (x.dish_code ?? "", x.dish_tag ?? ""));
            foreach (var it in items)
                it.place_sorts = placeSorts[(it.dish_code, it.dish_tag)].ToDictionary(x => x.place_id, x => x.sort_order);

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

            var specs = (await _db.meituanDishSpec.AsNoTracking().ToListAsync(ct))
                .ToDictionary(x => (x.dish_code, x.dish_tag));
            var packs = (await _db.meituanDishProduct.AsNoTracking().Where(x => x.valid == 1).ToListAsync(ct))
                .ToLookup(x => (x.dish_code, x.dish_tag));
            foreach (var it in items)
            {
                var spec = specs.GetValueOrDefault((it.dish_code, it.dish_tag));
                it.pack_sizes = PackSizesOf(packs[(it.dish_code, it.dish_tag)], spec);
                if (spec == null) continue;
                it.product_name = spec.product_name;
                it.bottle_ml = spec.bottle_ml;
                it.bottles_per_case = spec.bottles_per_case;
            }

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

            var orderedCats = allCats.Where(StocktakeCategories.Contains)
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
                can_stocktake = CanStocktake(date, asOfTime, now),
                categories = normalizedCats,
                available_categories = orderedCats,
                last_sync_at = lastSync?.ToString("yyyy-MM-dd HH:mm:ss"),
                selected_stocktake = selected != null ? ToBrief(selected) : null,
                day_stocktakes = dayStocktakes.Select(ToBrief).ToList(),
                places = places,
                expiry_on = expiry != null,
                product_names = specs.Values.Select(x => x.product_name).OfType<string>().Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
                draft = ToView(draft),
                items = items
            };
        }

        static List<StocktakeDraftItem> DraftItemsOf(MeituanDishStocktakeDraft? draft) =>
            draft == null ? new() : JsonSerializer.Deserialize<List<StocktakeDraftItem>>(draft.items_json) ?? new();

        static StocktakeDraftView? ToView(MeituanDishStocktakeDraft? draft) => draft == null ? null : new()
        {
            stocktake_id = draft.stocktake_id,
            as_of_time = draft.as_of_time.ToString("yyyy-MM-dd HH:mm:ss"),
            categories = draft.categories,
            remark = draft.remark,
            items = DraftItemsOf(draft)
        };

        static DateTime ToSecond(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond);

        /// <summary>存盘点草稿：只改这次提到的商品，数量变了的重新记盘点时间。返回草稿和按各自盘点时刻算的核对数字</summary>
        public async Task<SaveDraftResponse> SaveDraftAsync(int staffId, SaveDraftRequest body, DateTime? nowOverride = null, CancellationToken ct = default)
        {
            DateTime now = ToSecond(nowOverride ?? DateTime.Now);
            DateTime dayStart = BizDayStart(now);
            if (!DateTime.TryParseExact((body?.stocktake_date ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date != dayStart.Date)
                throw new ArgumentException("只能存当天盘点的草稿");

            var changed = (body!.items ?? new()).Where(x => !string.IsNullOrWhiteSpace(x?.dish_code)).ToList();
            await SaveStocktakeLock.WaitAsync(ct);
            try
            {
                var mine = await _db.meituanDishStocktakeDraft.AsTracking().Where(x => x.staff_id == staffId).ToListAsync(ct);
                _db.meituanDishStocktakeDraft.RemoveRange(mine.Where(x => x.stocktake_date < date)); // 以前没保存的不再恢复
                var draft = mine.FirstOrDefault(x => x.stocktake_date == date && x.stocktake_id == body.stocktake_id);
                var items = body.clear ? new() : DraftItemsOf(draft);
                foreach (var x in changed)
                {
                    string code = x.dish_code.Trim(), tag = (x.dish_tag ?? "").Trim();
                    var old = items.FirstOrDefault(i => i.dish_code == code && i.dish_tag == tag);
                    if (old != null) items.Remove(old);
                    if (x.remove) continue;
                    DateTime at = x.age_seconds is double age && age >= 0 && age < 86400 ? ToSecond(now.AddSeconds(-age)) : old?.count_time ?? now;
                    items.Add(new StocktakeDraftItem
                    {
                        dish_code = code, dish_tag = tag, category_name = (x.category_name ?? "").Trim(),
                        qtys = x.qtys ?? new(), before = x.before, confirmed = x.confirmed,
                        count_time = at < dayStart ? dayStart : at
                    });
                }
                string? remark = body.clear || body.remove_remark ? null : body.remark ?? draft?.remark;
                if (remark?.Length > 500) remark = remark[..500];

                if (items.Count == 0 && remark == null)
                {
                    if (draft != null) _db.meituanDishStocktakeDraft.Remove(draft);
                    draft = null;
                }
                else
                {
                    if (draft == null)
                        _db.meituanDishStocktakeDraft.Add(draft = new MeituanDishStocktakeDraft
                        {
                            staff_id = staffId, stocktake_date = date, stocktake_id = body.stocktake_id, create_date = now,
                            as_of_time = items.Select(x => x.count_time).Append(now).Min()
                        });
                    draft.items_json = JsonSerializer.Serialize(items);
                    draft.remark = remark;
                    if (changed.Count > 0 || body.remark != null)
                    {
                        draft.categories = string.IsNullOrWhiteSpace(body.categories) ? draft.categories : body.categories.Trim();
                        draft.update_date = nowOverride ?? DateTime.Now;
                    }
                }
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                SaveStocktakeLock.Release();
            }

            var snap = await GetSnapshotAsync(date, categoriesCsv: "全部", stocktakeId: body.stocktake_id == 0 ? null : body.stocktake_id, nowOverride: nowOverride, ct: ct,
                rangeStart: DateTime.TryParse(body.start_date?.Trim(), out var start) ? start : date, draftStaffId: staffId);
            var keys = (snap.draft?.items ?? new()).Select(x => (x.dish_code, x.dish_tag))
                .Concat(changed.Select(x => (x.dish_code.Trim(), (x.dish_tag ?? "").Trim()))).ToHashSet();
            return new SaveDraftResponse { draft = snap.draft, items = snap.items.Where(x => keys.Contains((x.dish_code, x.dish_tag))).ToList() };
        }

        // 保存盘点后，存进去的商品从草稿去掉；别的分类还没存的，接着记在刚存的那张单下
        async Task DropSavedDraftAsync(int staffId, DateTime date, int draftStocktakeId, int savedId, HashSet<(string, string)> saved, CancellationToken ct)
        {
            var drafts = await _db.meituanDishStocktakeDraft.AsTracking()
                .Where(x => x.staff_id == staffId && x.stocktake_date == date && (x.stocktake_id == draftStocktakeId || x.stocktake_id == savedId)).ToListAsync(ct);
            var draft = drafts.FirstOrDefault(x => x.stocktake_id == draftStocktakeId);
            if (draft == null) return;
            var target = drafts.FirstOrDefault(x => x.stocktake_id == savedId) ?? draft;
            var rest = DraftItemsOf(draft).Where(x => !saved.Contains((x.dish_code, x.dish_tag))).ToList();
            if (target != draft)
            {
                rest = DraftItemsOf(target).Where(x => rest.All(r => (r.dish_code, r.dish_tag) != (x.dish_code, x.dish_tag))).Concat(rest).ToList();
                _db.meituanDishStocktakeDraft.Remove(draft);
            }
            target.remark = null;
            target.items_json = JsonSerializer.Serialize(rest);
            if (rest.Count == 0) _db.meituanDishStocktakeDraft.Remove(target);
            else target.stocktake_id = savedId;
        }

        /// <summary>同时只处理一次保存，连点或超时重发时后一次能看到前一次存的单</summary>
        static readonly SemaphoreSlim SaveStocktakeLock = new(1, 1);

        /// <summary>
        /// 保存盘点。同一个人、同一盘点日期和时刻只有一张单：连点、重发、存过再接着盘，都更新那张单，不另外生成。
        /// 单里已有的商品保留第一次的理论值，只改实际值。
        /// </summary>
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
            if (!CanStocktake(stDate, asOf, now))
                throw new ArgumentException("只能盘点当天的库存，请把截止日期选到今天");

            foreach (var l in body.lines ?? new List<SaveStocktakeLineInput>())
            {
                if (l?.places?.Count > 0) l.actual_qty = l.places.Sum(p => p.qty);
            }
            var validLines = (body.lines ?? new List<SaveStocktakeLineInput>())
                .Where(l => l != null && !string.IsNullOrWhiteSpace(l.dish_code) && l.actual_qty.HasValue)
                .ToList();
            if (validLines.Count == 0)
                throw new ArgumentException("请至少录入一项实盘数量", nameof(body));

            await SaveStocktakeLock.WaitAsync(ct);
            try
            {
                await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
                string categories = string.IsNullOrWhiteSpace(body.categories) ? "饮料,酒水" : body.categories.Trim();
                // 后端默认不跟踪查询结果，要改的必须 AsTracking，否则旧单会被当成新单插入
                var entity = await _db.meituanDishStocktake.AsTracking().Include(x => x.lines).ThenInclude(x => x.places)
                    .Where(x => x.staff_id == staffId && x.stocktake_date == stDate.Date && x.as_of_time == asOf)
                    .OrderByDescending(x => x.id).FirstOrDefaultAsync(ct);
                if (entity == null)
                {
                    entity = new MeituanDishStocktake
                    {
                        stocktake_date = stDate.Date,
                        as_of_time = asOf,
                        categories = categories,
                        staff_id = staffId,
                        staff_name = (staffName ?? "").Trim(),
                        create_date = now
                    };
                    _db.meituanDishStocktake.Add(entity);
                }
                else if (entity.categories != categories)
                {
                    entity.categories = "全部"; // 先盘饮料又盘酒水
                }
                if (body.remark != null) entity.remark = body.remark.Trim().Length == 0 ? null : body.remark.Trim();
                entity.update_date = now;

                MeituanDishStocktakeLine? Find(string? code, string? tag) =>
                    entity.lines.FirstOrDefault(l => l.dish_code == (code ?? "").Trim() && l.dish_tag == (tag ?? "").Trim());

                var saved = new List<(MeituanDishStocktakeLine line, SaveStocktakeLineInput src)>();
                foreach (var src in validLines)
                {
                    var line = Find(src.dish_code, src.dish_tag);
                    if (line == null)
                    {
                        line = new MeituanDishStocktakeLine
                        {
                            dish_code = src.dish_code.Trim(),
                            dish_name = (src.dish_name ?? "").Trim(),
                            dish_tag = (src.dish_tag ?? "").Trim(),
                            category_name = string.IsNullOrWhiteSpace(src.category_name) ? null : src.category_name.Trim(),
                            unit_name = string.IsNullOrWhiteSpace(src.unit_name) ? null : src.unit_name.Trim(),
                            anchor_time = DateTime.TryParse(src.anchor_time?.Trim(), out var aDt) ? aDt : null,
                            anchor_qty = src.anchor_qty,
                            deduct_qty = src.deduct_qty,
                            return_qty = src.return_qty,
                            theoretical_qty = src.theoretical_qty,
                            count_time = CountTimeOf(src.count_time, stDate, now),
                            create_date = now
                        };
                        entity.lines.Add(line);
                    }
                    line.actual_qty = src.actual_qty;
                    line.diff_qty = line.actual_qty - line.theoretical_qty;
                    line.note = string.IsNullOrWhiteSpace(src.note) ? null : src.note.Trim();
                    var qtys = (src.places ?? new()).GroupBy(p => p.place_id).ToDictionary(g => g.Key, g => g.Sum(p => p.qty));
                    line.places.RemoveAll(p => !qtys.ContainsKey(p.place_id));
                    foreach (var (placeId, qty) in qtys)
                    {
                        var place = line.places.FirstOrDefault(p => p.place_id == placeId);
                        if (place == null) line.places.Add(place = new MeituanDishStocktakeLinePlace { place_id = placeId });
                        place.qty = qty;
                    }
                    saved.RemoveAll(x => x.line == line);
                    saved.Add((line, src));
                }

                var cleared = (body.cleared ?? new()).Select(k => Find(k?.dish_code, k?.dish_tag))
                    .Where(l => l != null && saved.All(x => x.line != l)).Select(l => l!).Distinct().ToList();
                foreach (var line in cleared) entity.lines.Remove(line);

                entity.total_items = entity.lines.Count;
                entity.diff_items = entity.lines.Count(l => l.diff_qty is decimal d && d != 0m);
                await UpdateDiffRecordsAsync(entity, saved, cleared, now, ct);
                await _db.SaveChangesAsync(ct);
                if (body.draft_stocktake_id is int draftId)
                {
                    await DropSavedDraftAsync(staffId, stDate.Date, draftId, entity.id,
                        saved.Select(x => (x.line.dish_code, x.line.dish_tag)).Concat(cleared.Select(l => (l.dish_code, l.dish_tag))).ToHashSet(), ct);
                    await _db.SaveChangesAsync(ct);
                }
                if (tx != null)
                    await tx.CommitAsync(ct);

                return ToBrief(entity);
            }
            finally
            {
                SaveStocktakeLock.Release();
            }
        }

        // 不能早于盘点那天开始营业，也不能晚于现在
        static DateTime? CountTimeOf(string? text, DateTime date, DateTime now)
        {
            if (!DateTime.TryParse(text?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
            DateTime start = date.Date.AddHours(BizStartHour);
            return t < start ? start : t > now ? ToSecond(now) : t;
        }

        /// <summary>
        /// 盘点异常记录：总数的实际值和理论值对不上的商品各记一条，随盘点单一起保存。
        /// 同一商品同一盘点时刻只有一条有效：数没变的不动，改了数的旧记录作废再记新的，改对了或清空了的只作废。
        /// </summary>
        async Task UpdateDiffRecordsAsync(
            MeituanDishStocktake entity,
            List<(MeituanDishStocktakeLine line, SaveStocktakeLineInput src)> saved,
            List<MeituanDishStocktakeLine> cleared,
            DateTime now,
            CancellationToken ct)
        {
            var codes = saved.Select(x => x.line.dish_code).Concat(cleared.Select(l => l.dish_code)).Distinct().ToList();
            var olds = await _db.meituanDishStocktakeDiff.AsTracking().Include(x => x.places)
                .Where(x => x.valid == 1 && x.as_of_time == entity.as_of_time && codes.Contains(x.dish_code)).ToListAsync(ct);
            List<MeituanDishStocktakeDiff> OldsOf(MeituanDishStocktakeLine l) =>
                olds.Where(x => x.dish_code == l.dish_code && x.dish_tag == l.dish_tag).ToList();
            foreach (var old in cleared.SelectMany(OldsOf).Where(x => x.stocktake_id == entity.id)) old.valid = 0;

            var names = await _db.meituanDishPlace.AsNoTracking().ToDictionaryAsync(x => x.id, x => x.name, ct);
            foreach (var (line, src) in saved)
            {
                var lineOlds = OldsOf(line);
                MeituanDishStocktakeDiff? record = null;
                if (line.theoretical_qty is decimal theoretical && line.actual_qty is decimal actual && theoretical != actual)
                {
                    // 理论值沿用第一次的，各位置的理论值也要用同一次的，不然加起来对不上
                    var first = lineOlds.FirstOrDefault(x => x.stocktake_id == entity.id && x.theoretical_qty == theoretical);
                    decimal? PlaceTheoretical(int placeId) => first != null
                        ? first.places.FirstOrDefault(p => p.place_id == placeId)?.theoretical_qty
                        : src.theoretical_qty == theoretical ? src.places?.FirstOrDefault(p => p.place_id == placeId)?.theoretical_qty : null;
                    if (first != null && first.actual_qty == actual && first.places.Count == line.places.Count
                        && line.places.All(p => first.places.Any(o => o.place_id == p.place_id && o.actual_qty == p.qty)))
                        record = first;
                    else
                        _db.meituanDishStocktakeDiff.Add(new MeituanDishStocktakeDiff
                        {
                            stocktake = entity,
                            dish_code = line.dish_code,
                            dish_name = line.dish_name,
                            dish_tag = line.dish_tag,
                            stocktake_date = entity.stocktake_date,
                            as_of_time = entity.as_of_time,
                            theoretical_qty = theoretical,
                            actual_qty = actual,
                            staff_id = entity.staff_id,
                            staff_name = entity.staff_name,
                            create_date = now,
                            places = line.places.Select(p => new MeituanDishStocktakeDiffPlace
                            {
                                place_id = p.place_id,
                                place_name = names.GetValueOrDefault(p.place_id, ""),
                                theoretical_qty = PlaceTheoretical(p.place_id),
                                actual_qty = p.qty
                            }).ToList()
                        });
                }
                foreach (var old in lineOlds.Where(x => x != record)) old.valid = 0;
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

            int placeId = body!.place_id;
            if (placeId == 0)
                return await SaveSortRowsAsync(_db.meituanDishStockSort, _db.meituanDishStockSort,
                    () => new MeituanDishStockSort(), staffId, staffName, submittedOrdered, submittedSet, ct);
            if (!await _db.meituanDishPlace.AnyAsync(x => x.id == placeId && x.valid == 1, ct))
                throw new ArgumentException("这个存放位置已经删除，请刷新后重试", nameof(body));
            return await SaveSortRowsAsync(_db.meituanDishPlaceSort, _db.meituanDishPlaceSort.Where(x => x.place_id == placeId),
                () => new MeituanDishPlaceSort { place_id = placeId }, staffId, staffName, submittedOrdered, submittedSet, ct);
        }

        /// <summary>提交的排在前面，没提交的按原顺序接在后面。scope 是这一套顺序已有的行</summary>
        private async Task<int> SaveSortRowsAsync<T>(
            DbSet<T> set,
            IQueryable<T> scope,
            Func<T> create,
            int staffId,
            string staffName,
            List<(string code, string tag)> submittedOrdered,
            HashSet<(string code, string tag)> submittedSet,
            CancellationToken ct) where T : MeituanDishSortRow
        {
            DateTime now = DateTime.Now;
            string trimmedStaff = (staffName ?? "").Trim();
            var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var existing = await scope.AsTracking()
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
                        var added = create();
                        added.dish_code = key.code;
                        added.dish_tag = key.tag;
                        added.sort_order = nextOrder++;
                        added.updated_staff_id = staffId;
                        added.updated_staff_name = trimmedStaff;
                        added.update_date = now;
                        set.Add(added);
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

        const int MaxPlaces = 8;

        /// <summary>保存存放位置：改名、排序、新增、删除。没提到的位置（别人刚加的）留着排在后面</summary>
        public async Task<List<DishPlace>> SavePlacesAsync(
            int staffId,
            string staffName,
            SaveDishPlacesRequest body,
            CancellationToken ct = default)
        {
            var rows = await _db.meituanDishPlace.AsTracking().Where(x => x.valid == 1)
                .OrderBy(x => x.sort_order).ThenBy(x => x.id).ToListAsync(ct);
            var removed = new HashSet<int>(body?.removed_ids ?? new());
            var ordered = new List<MeituanDishPlace>();
            foreach (var x in body?.items ?? new List<SaveDishPlaceItem>())
            {
                string name = (x?.name ?? "").Trim();
                if (name.Length == 0) throw new ArgumentException("位置名称不能为空");
                if (name.Length > 4) throw new ArgumentException("位置名称最多 4 个字");
                MeituanDishPlace? row;
                if (x!.id > 0)
                {
                    row = rows.FirstOrDefault(r => r.id == x.id);
                    if (row == null || removed.Contains(row.id) || ordered.Contains(row))
                        throw new ArgumentException("位置已被别人改过，请重新打开再改");
                }
                else
                {
                    row = new MeituanDishPlace();
                    _db.meituanDishPlace.Add(row);
                }
                row.name = name;
                ordered.Add(row);
            }
            ordered.AddRange(rows.Where(r => !removed.Contains(r.id) && !ordered.Contains(r)));
            if (ordered.Count == 0) throw new ArgumentException("至少要留一个位置");
            if (ordered.Count > MaxPlaces) throw new ArgumentException($"最多 {MaxPlaces} 个位置");
            var same = ordered.GroupBy(x => x.name).FirstOrDefault(g => g.Count() > 1);
            if (same != null) throw new ArgumentException($"位置「{same.Key}」重复了");

            foreach (var row in rows.Where(r => removed.Contains(r.id))) row.valid = 0;
            for (int i = 0; i < ordered.Count; i++) ordered[i].sort_order = i + 1;
            foreach (var row in rows.Concat(ordered).Distinct().Where(r => _db.Entry(r).State != EntityState.Unchanged))
            {
                row.updated_staff_id = staffId;
                row.updated_staff_name = (staffName ?? "").Trim();
                row.update_date = DateTime.Now;
            }
            await _db.SaveChangesAsync(ct);
            return ordered.Select(x => new DishPlace { id = x.id, name = x.name }).ToList();
        }

        /// <summary>旧小程序的「设置规格」，新的用 SaveSettingsAsync。两项都空就删掉规格，但设过商品名的只清这两项</summary>
        public async Task SaveSpecAsync(int staffId, string staffName, SaveDishSpecRequest body, CancellationToken ct = default)
        {
            string code = (body?.dish_code ?? "").Trim(), tag = (body?.dish_tag ?? "").Trim();
            if (code.Length == 0) throw new ArgumentException("没有要保存的商品");
            if (body!.bottle_ml is < 1 or > 99999) throw new ArgumentException("单瓶容量要在 1 到 99999 毫升之间");
            if (body.bottles_per_case is < 1 or > 9999) throw new ArgumentException("整件数量要在 1 到 9999 瓶之间");

            var row = await _db.meituanDishSpec.AsTracking().FirstOrDefaultAsync(x => x.dish_code == code && x.dish_tag == tag, ct);
            if (body.bottle_ml == null && body.bottles_per_case == null && row?.product_name == null)
            {
                if (row != null) _db.meituanDishSpec.Remove(row);
            }
            else
            {
                if (row == null) _db.meituanDishSpec.Add(row = new MeituanDishSpec { dish_code = code, dish_tag = tag });
                row.bottle_ml = body.bottle_ml;
                row.bottles_per_case = body.bottles_per_case;
                row.updated_staff_id = staffId;
                row.updated_staff_name = (staffName ?? "").Trim();
                row.update_date = DateTime.Now;
            }
            await _db.SaveChangesAsync(ct);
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

            await SaveSettingsLock.WaitAsync(ct);
            try
            {
                await ApplyShortNamesAsync(staffId, staffName, submitted, ct);
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                SaveSettingsLock.Release();
            }
            return submitted.Count;
        }

        // 查重名用，同一时刻只让一个人存
        static readonly SemaphoreSlim SaveSettingsLock = new(1, 1);

        /// <summary>简称和商品一对一，重名就报错。把提交的和库里的放在一起比，所以两个商品可以在同一次里互换简称。这里不提交</summary>
        async Task ApplyShortNamesAsync(int staffId, string staffName, Dictionary<(string code, string tag), string> submitted, CancellationToken ct)
        {
            var existing = (await _db.meituanDishShortName.AsTracking().ToListAsync(ct))
                .ToDictionary(x => (x.dish_code, x.dish_tag));
            var owners = existing.Where(x => !submitted.ContainsKey(x.Key)).Select(x => (x.Key, Name: x.Value.short_name))
                .Concat(submitted.Where(x => x.Value.Length > 0).Select(x => (x.Key, Name: x.Value)))
                .ToLookup(x => x.Name, x => x.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, name) in submitted)
            {
                // 没改的不查，不然别的几项也存不了
                if (name.Length == 0 || existing.GetValueOrDefault(key)?.short_name == name) continue;
                var other = owners[name].Where(x => x != key).Cast<(string code, string tag)?>().FirstOrDefault();
                if (other.HasValue)
                    throw new ArgumentException($"简称「{name}」已经给「{await DishNameAsync(other.Value.code, other.Value.tag, ct)}」用了，换一个");
            }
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
        }

        async Task<string> DishNameAsync(string code, string tag, CancellationToken ct)
        {
            string? name = await _db.meituanDishOutStockOp.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag)
                    .OrderByDescending(x => x.op_time).Select(x => x.dish_name).FirstOrDefaultAsync(ct)
                ?? await _db.meituanDishOutStockDelta.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag)
                    .OrderByDescending(x => x.window_start).Select(x => x.dish_name).FirstOrDefaultAsync(ct);
            return string.IsNullOrWhiteSpace(name) ? code : name.Trim();
        }

        // 旧小程序只存在 meituan_dish_spec 里的那种也算上
        static List<int> PackSizesOf(IEnumerable<MeituanDishProduct> products, MeituanDishSpec? spec) =>
            products.Select(x => x.units_per_pack).Append(spec?.bottles_per_case).OfType<int>().Distinct().OrderBy(x => x).ToList();

        public sealed class SaveDishSettingsRequest
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            public string? short_name { get; set; }
            public string? product_name { get; set; }
            public int? bottle_ml { get; set; }
            /// <summary>不传就不动：新小程序只在入库登记里填每件数量</summary>
            public List<int>? pack_sizes { get; set; }
        }

        /// <summary>一个商品的简称、商品名、单瓶容量、每件数量一起存，空的就是去掉。已登记的到期日不受影响</summary>
        public async Task SaveSettingsAsync(int staffId, string staffName, SaveDishSettingsRequest body, CancellationToken ct = default)
        {
            string code = (body?.dish_code ?? "").Trim(), tag = (body?.dish_tag ?? "").Trim();
            if (code.Length == 0) throw new ArgumentException("没有选商品");
            string shortName = (body!.short_name ?? "").Trim(), productName = (body.product_name ?? "").Trim();
            var sizes = body.pack_sizes ?? new();
            if (shortName.Length > 20) throw new ArgumentException("简称最多 20 个字");
            if (productName.Length > 30) throw new ArgumentException("商品名最多 30 个字");
            if (body.bottle_ml is < 1 or > 99999) throw new ArgumentException("规格要在 1 到 99999 毫升之间");
            if (sizes.Any(x => x is < 1 or > 9999)) throw new ArgumentException("每件数量要在 1 到 9999 之间");
            if (sizes.GroupBy(x => x).FirstOrDefault(g => g.Count() > 1) is { } same) throw new ArgumentException($"每件数量 {same.Key} 重复了");
            if (sizes.Count > 20) throw new ArgumentException("每件数量最多 20 种");

            await SaveSettingsLock.WaitAsync(ct);
            try
            {
                if (body.pack_sizes == null) sizes = await LoadPackSizesAsync(code, tag, ct);
                await ApplyShortNamesAsync(staffId, staffName, new() { [(code, tag)] = shortName }, ct);
                var spec = await _db.meituanDishSpec.AsTracking().FirstOrDefaultAsync(x => x.dish_code == code && x.dish_tag == tag, ct);
                if (productName.Length == 0 && body.bottle_ml == null && sizes.Count == 0)
                {
                    if (spec != null) _db.meituanDishSpec.Remove(spec);
                }
                else
                {
                    if (spec == null) _db.meituanDishSpec.Add(spec = new MeituanDishSpec { dish_code = code, dish_tag = tag });
                    spec.product_name = productName.Length == 0 ? null : productName;
                    spec.bottle_ml = body.bottle_ml;
                    spec.bottles_per_case = sizes.Count == 0 ? null : sizes.Min();
                    spec.updated_staff_id = staffId;
                    spec.updated_staff_name = (staffName ?? "").Trim();
                    spec.update_date = DateTime.Now;
                }
                var rows = await _db.meituanDishProduct.AsTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.valid == 1).ToListAsync(ct);
                foreach (var row in rows.Where(x => x.units_per_pack is not int n || !sizes.Contains(n)))
                {
                    row.valid = 0;
                    row.updated_staff_id = staffId;
                    row.updated_staff_name = (staffName ?? "").Trim();
                    row.update_date = DateTime.Now;
                }
                await AddPackSizesAsync(staffId, staffName, code, tag, sizes.Where(n => rows.All(x => x.units_per_pack != n)), ct);
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                SaveSettingsLock.Release();
            }
        }

        // 只加进来，不提交
        async Task AddPackSizesAsync(int staffId, string staffName, string code, string tag, IEnumerable<int> sizes, CancellationToken ct)
        {
            var list = sizes.ToList();
            if (list.Count == 0) return;
            string name = await DishNameAsync(code, tag, ct);
            if (name.Length > 30) name = name[..30];
            _db.meituanDishProduct.AddRange(list.Select(n => new MeituanDishProduct
            {
                dish_code = code, dish_tag = tag, name = name, units_per_pack = n, updated_staff_id = staffId, updated_staff_name = (staffName ?? "").Trim()
            }));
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

        public sealed class StocktakeDiffPlace
        {
            public int place_id { get; set; }
            public string place_name { get; set; } = "";
            public decimal? theoretical_qty { get; set; }
            public decimal actual_qty { get; set; }
        }

        public sealed class StocktakeDiffItem
        {
            public int id { get; set; }
            public int stocktake_id { get; set; }
            public string dish_code { get; set; } = "";
            public string dish_name { get; set; } = "";
            public string dish_tag { get; set; } = "";
            public string? short_name { get; set; }
            /// <summary>现在设的商品名和单瓶容量，没设为 null</summary>
            public string? product_name { get; set; }
            public int? bottle_ml { get; set; }
            public string as_of_time { get; set; } = "";
            public string staff_name { get; set; } = "";
            public decimal theoretical_qty { get; set; }
            public decimal actual_qty { get; set; }
            public List<StocktakeDiffPlace> places { get; set; } = new();
        }

        /// <summary>有效的盘点异常记录，最近盘的在前；仓位按现在的顺序排，已删除的放最后</summary>
        public async Task<List<StocktakeDiffItem>> GetStocktakeDiffsAsync(
            DateTime startDate,
            DateTime endDate,
            CancellationToken ct = default)
        {
            var s = startDate.Date;
            var e = endDate.Date;
            var rows = await _db.meituanDishStocktakeDiff.AsNoTracking().Include(x => x.places)
                .Where(x => x.valid == 1 && x.stocktake_date >= s && x.stocktake_date <= e)
                .OrderByDescending(x => x.as_of_time).ThenByDescending(x => x.stocktake_id).ThenBy(x => x.id)
                .ToListAsync(ct);
            var shortNames = (await _db.meituanDishShortName.AsNoTracking().ToListAsync(ct))
                .ToDictionary(x => (x.dish_code, x.dish_tag), x => x.short_name);
            var order = (await _db.meituanDishPlace.AsNoTracking().Where(x => x.valid == 1).ToListAsync(ct))
                .ToDictionary(x => x.id, x => x.sort_order);
            var specs = (await _db.meituanDishSpec.AsNoTracking().ToListAsync(ct)).ToDictionary(x => (x.dish_code, x.dish_tag));
            return rows.Select(x => new StocktakeDiffItem
            {
                id = x.id,
                stocktake_id = x.stocktake_id,
                dish_code = x.dish_code,
                dish_name = x.dish_name,
                dish_tag = x.dish_tag,
                short_name = shortNames.GetValueOrDefault((x.dish_code, x.dish_tag)),
                product_name = specs.GetValueOrDefault((x.dish_code, x.dish_tag))?.product_name,
                bottle_ml = specs.GetValueOrDefault((x.dish_code, x.dish_tag))?.bottle_ml,
                as_of_time = x.as_of_time.ToString("yyyy-MM-dd HH:mm:ss"),
                staff_name = x.staff_name,
                theoretical_qty = x.theoretical_qty,
                actual_qty = x.actual_qty,
                places = x.places.OrderBy(p => order.GetValueOrDefault(p.place_id, int.MaxValue)).ThenBy(p => p.place_id)
                    .Select(p => new StocktakeDiffPlace
                    {
                        place_id = p.place_id,
                        place_name = p.place_name,
                        theoretical_qty = p.theoretical_qty,
                        actual_qty = p.actual_qty
                    }).ToList()
            }).ToList();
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
                    timeline.Add((st.CountedAt, 2, st.id, "stocktake", st));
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

                    // 盘点后从实盘数接着算；差异按当时推算的库存算，晚到的扣减也算进去了
                    decimal? before = runningStock;
                    runningStock = l.actual_qty;
                    tracked = true;
                    built.Add((item.Time, new DishStockHistoryEvent
                    {
                        event_type = "stocktake",
                        event_time = l.CountedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        title = "小程序盘点",
                        operator_name = st.staff_name,
                        actual_qty = l.actual_qty,
                        theoretical_qty = before,
                        diff_qty = l.actual_qty - before,
                        stock_before = before,
                        stock_after = runningStock,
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
