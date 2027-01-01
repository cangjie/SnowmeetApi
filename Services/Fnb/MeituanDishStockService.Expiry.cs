using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Fnb
{
    // 沽清盘点的入库登记：每次入库几件、哪家供应商、哪天到期，再按到期顺序推算各到期日还剩多少。
    // 只在 BuildLedger 算好的每一步变动上再分一次批次，不改库存本身，所以各批次合计一定等于结余。
    public sealed partial class MeituanDishStockService
    {
        /// <summary>
        /// 入库登记（含到期日）的开关：工作目录 config.dishExpiry 内容为 1 才打开，每次请求都读，改了马上生效、不用重启。
        /// 关着时不碰 meituan_dish_batch 表，盘点和没有这个功能时一样。商品设置（商品名、规格、每件数量）不受它影响。
        /// </summary>
        public Func<bool> ExpiryEnabled { get; set; } = () => MeituanCollectorMonitor.ReadConfigLine("config.dishExpiry") == "1";

        const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

        /// <summary>BuildLedger 的一步变动，四个数最多只有一两个不为 0</summary>
        readonly record struct StockStep(DateTime Time, object Raw, decimal Set, decimal Sold, decimal Ret, decimal Adjust)
        {
            /// <summary>登记到期日时用来认出是哪次入库；不是入库的为 null</summary>
            public string? InboundKey => Set <= 0m ? null
                : Raw is MeituanDishOutStockOp op ? "op:" + op.op_time.ToString(TimeFormat, CultureInfo.InvariantCulture)
                : Raw is MeituanDishStocktakeLine line ? "count:" + line.stocktake_id : null;
        }

        public sealed class DishExpiryLot
        {
            public string expire_date { get; set; } = "";
            public decimal qty { get; set; }
        }

        public class DishExpiryView
        {
            /// <summary>还有剩的到期日，早的在前</summary>
            public List<DishExpiryLot> lots { get; set; } = new();
            /// <summary>到期日未知的数量；卖超了、结余为负时是负数</summary>
            public decimal unknown_qty { get; set; }
        }

        public sealed class DishBatchView
        {
            public int pack_count { get; set; }
            public int? units_per_pack { get; set; }
            public int loose_qty { get; set; }
            public decimal qty { get; set; }
            public string? production_date { get; set; }
            public int? shelf_months { get; set; }
            /// <summary>没填到期日的是空字符串</summary>
            public string expire_date { get; set; } = "";
        }

        public sealed class DishInboundBrief
        {
            public string source_key { get; set; } = "";
            /// <summary>登记过，或者说过不是进货</summary>
            public bool registered { get; set; }
        }

        public sealed class DishInboundView
        {
            public string source_key { get; set; } = "";
            /// <summary>op 调高总数，count 第一次盘点，fix 给现有库存补登</summary>
            public string kind { get; set; } = "";
            public string time { get; set; } = "";
            public string? operator_name { get; set; }
            /// <summary>入库数量；补登的是登记的数量</summary>
            public decimal qty { get; set; }
            /// <summary>这次入库里到期日未知、还没卖掉的</summary>
            public decimal unknown_left { get; set; }
            /// <summary>店员说这次不是进货</summary>
            public bool ignored { get; set; }
            public string? supplier { get; set; }
            public string? staff_name { get; set; }
            public List<DishBatchView> batches { get; set; } = new();
        }

        public sealed class DishExpiryDetail : DishExpiryView
        {
            public string at { get; set; } = "";
            public string dish_name { get; set; } = "";
            /// <summary>那个时刻的结余；没有库存数时为 null</summary>
            public decimal? stock { get; set; }
            /// <summary>商品设置里每件多少瓶，可以有几种，从小到大</summary>
            public List<int> pack_sizes { get; set; } = new();
            public string category_name { get; set; } = "";
            /// <summary>这个商品的分类里可选的供应商，最近用过的在前</summary>
            public List<string> suppliers { get; set; } = new();
            /// <summary>这个商品上次登记的供应商，登记时默认选它</summary>
            public string? last_supplier { get; set; }
            /// <summary>各次入库，新的在前</summary>
            public List<DishInboundView> inbounds { get; set; } = new();
        }

        public sealed class SaveDishBatchItem
        {
            public int pack_count { get; set; }
            /// <summary>这一行每件多少瓶，可以是商品设置里没有的，存的时候会加进去</summary>
            public int? units_per_pack { get; set; }
            public int loose_qty { get; set; }
            /// <summary>可以不填，算到期日未知；给现有库存补登时必填</summary>
            public string? expire_date { get; set; }
            /// <summary>包装上只有生产日期的，填生产日期和保质期，到期日由后端算</summary>
            public string? production_date { get; set; }
            public int? shelf_months { get; set; }
        }

        public sealed class SaveDishBatchesRequest
        {
            public string dish_code { get; set; } = "";
            public string? dish_tag { get; set; }
            /// <summary>哪次入库；不填表示给现有库存补登</summary>
            public string? source_key { get; set; }
            /// <summary>这次调高总数不是进货，不用登记</summary>
            public bool ignored { get; set; }
            /// <summary>供应商名字，这个商品的分类里没有的会加进去；空字符串是不选，不传（旧小程序）就保留原来登记的</summary>
            public string? supplier { get; set; }
            /// <summary>合计和入库数对不上，店员已经确认过</summary>
            public bool allow_mismatch { get; set; }
            /// <summary>整次重新提交，原来登记的都换掉；空的表示清掉登记</summary>
            public List<SaveDishBatchItem> items { get; set; } = new();
        }

        sealed class ExpiryData
        {
            public ILookup<(string, string), MeituanDishBatch> Batches = Array.Empty<MeituanDishBatch>().ToLookup(x => ("", ""));

            public DishExpiryView ViewOf(string code, string tag, List<StockStep> steps, DateTime end)
            {
                var view = new DishExpiryView();
                Fill(view, ExpiryReplay.Run(steps, Batches[(code, tag)], end));
                return view;
            }

            public List<DishInboundBrief> InboundsOf(string code, string tag, List<StockStep> steps, DateTime? start)
            {
                var keys = Batches[(code, tag)].Select(x => x.source_key).ToHashSet();
                return steps.Where(x => x.Raw is MeituanDishOutStockOp && x.InboundKey != null && x.Time >= start)
                    .Select(x => new DishInboundBrief { source_key = x.InboundKey!, registered = keys.Contains(x.InboundKey!) }).ToList();
            }

            public static void Fill(DishExpiryView view, ExpiryReplay replay)
            {
                view.lots = replay.Dated.Where(x => x.Value != 0m)
                    .Select(x => new DishExpiryLot { expire_date = x.Key.ToString("yyyy-MM-dd"), qty = x.Value }).ToList();
                view.unknown_qty = replay.UnknownQty;
            }
        }

        /// <summary>开关没开返回 null。读表出错也按没开处理，不能让盘点页跟着打不开</summary>
        async Task<ExpiryData?> LoadExpiryAsync(CancellationToken ct)
        {
            if (!ExpiryEnabled()) return null;
            try
            {
                var batches = await _db.meituanDishBatch.AsNoTracking().Where(x => x.valid == 1).ToListAsync(ct);
                return new ExpiryData
                {
                    Batches = batches.OrderBy(x => x.id).ToLookup(x => (x.dish_code, x.dish_tag))
                };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Console.WriteLine($"[DishExpiry] 读取到期日失败，这次按没开处理: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 把每一步变动分到各到期日：
        /// 卖出、盘少、总数调低从最早到期的扣，到期日未知的当作最早；退库加回最近卖出的那批；盘多、没登记的入库算到期日未知。
        /// </summary>
        sealed class ExpiryReplay
        {
            public sealed class UnknownPart { public decimal Qty; }
            public sealed record Inbound(string Key, DateTime Time, decimal Qty, object? Raw, UnknownPart Unknown);

            public readonly SortedDictionary<DateTime, decimal> Dated = new();
            public readonly List<Inbound> Inbounds = new();
            readonly List<UnknownPart> _unknown = new(); // 先来的在前
            readonly Stack<(DateTime? Expire, UnknownPart? Part, decimal Qty)> _sold = new();
            decimal _short; // 卖超的数量，之后来货先补它

            public decimal UnknownQty => _unknown.Sum(x => x.Qty) - _short;

            public static ExpiryReplay Run(IEnumerable<StockStep> steps, IEnumerable<MeituanDishBatch> batches, DateTime end)
            {
                var r = new ExpiryReplay();
                var stepList = steps.ToList();
                var byKey = batches.GroupBy(x => x.source_key).ToDictionary(g => g.Key, g => g.OrderBy(x => x.expire_date).ToList());
                var inboundKeys = stepList.Select(x => x.InboundKey).OfType<string>().ToHashSet();
                // 补登的按补登时刻算；盘点单删了等原因找不到入库的，按登记时刻当补登算，不丢
                var fixes = new Queue<(DateTime Time, string Key, List<MeituanDishBatch> Rows)>(byKey
                    .Where(x => !inboundKeys.Contains(x.Key) && x.Value.Any(b => b.ignored == 0))
                    .Select(x => (Time: FixTime(x.Key) ?? x.Value.Min(b => b.create_date), x.Key, x.Value))
                    .Where(x => x.Time <= end).OrderBy(x => x.Time));

                foreach (var step in stepList)
                {
                    while (fixes.Count > 0 && fixes.Peek().Time < step.Time) r.Fix(fixes.Dequeue());
                    if (step.InboundKey is string key) r.In(key, step, byKey.GetValueOrDefault(key) ?? new());
                    else r.Take(-step.Set, false);
                    r.Take(step.Sold, true);
                    r.Return(step.Ret);
                    if (step.Adjust > 0m) r.AddUnknown(step.Adjust);
                    else r.Take(-step.Adjust, false);
                }
                while (fixes.Count > 0) r.Fix(fixes.Dequeue());
                return r;
            }

            public static DateTime? FixTime(string key) => key.StartsWith("fix:")
                && DateTime.TryParseExact(key[4..], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

            void In(string key, StockStep step, List<MeituanDishBatch> rows)
            {
                // 没填到期日的和没登记的一样，算到期日未知
                var dated = rows.Where(x => x.expire_date.HasValue).ToList();
                decimal rest = step.Set - dated.Sum(x => x.qty);
                var part = AddUnknown(Math.Max(rest, 0m));
                foreach (var b in dated) AddDated(b.expire_date!.Value, b.qty);
                // 登记的比入库多：多出来的说明原有库存里也有，先顶掉到期日未知的
                if (rest < 0m) Take(-rest, false);
                Inbounds.Add(new Inbound(key, step.Time, step.Set, step.Raw, part));
            }

            // 只能把到期日未知的换成有日期的，最多换这么多
            void Fix((DateTime Time, string Key, List<MeituanDishBatch> Rows) fix)
            {
                foreach (var b in fix.Rows.Where(x => x.expire_date.HasValue))
                {
                    decimal left = b.qty;
                    foreach (var p in _unknown)
                    {
                        decimal n = Math.Min(p.Qty, left);
                        p.Qty -= n;
                        left -= n;
                    }
                    if (b.qty > left) Dated[b.expire_date!.Value] = Dated.GetValueOrDefault(b.expire_date.Value) + b.qty - left;
                }
                Inbounds.Add(new Inbound(fix.Key, fix.Time, fix.Rows.Sum(x => x.qty), null, new UnknownPart()));
            }

            decimal PayShort(decimal qty)
            {
                decimal n = Math.Min(_short, qty);
                _short -= n;
                return qty - n;
            }

            UnknownPart AddUnknown(decimal qty, UnknownPart? part = null)
            {
                if (part == null) _unknown.Add(part = new UnknownPart());
                part.Qty += PayShort(qty);
                return part;
            }

            void AddDated(DateTime expire, decimal qty)
            {
                qty = PayShort(qty);
                if (qty > 0m) Dated[expire] = Dated.GetValueOrDefault(expire) + qty;
            }

            void Take(decimal qty, bool sale)
            {
                if (qty <= 0m) return;
                foreach (var p in _unknown)
                {
                    decimal n = Math.Min(p.Qty, qty);
                    if (n <= 0m) continue;
                    p.Qty -= n;
                    qty -= n;
                    if (sale) _sold.Push((null, p, n));
                }
                foreach (var expire in Dated.Keys.ToList())
                {
                    decimal n = Math.Min(Dated[expire], qty);
                    if (n <= 0m) continue;
                    Dated[expire] -= n;
                    qty -= n;
                    if (sale) _sold.Push((expire, null, n));
                }
                if (qty <= 0m) return;
                _short += qty;
                if (sale) _sold.Push((null, null, qty));
            }

            void Return(decimal qty)
            {
                while (qty > 0m && _sold.Count > 0)
                {
                    var last = _sold.Pop();
                    decimal n = Math.Min(last.Qty, qty);
                    if (last.Qty > n) _sold.Push((last.Expire, last.Part, last.Qty - n));
                    if (last.Expire.HasValue) AddDated(last.Expire.Value, n);
                    else AddUnknown(n, last.Part);
                    qty -= n;
                }
                if (qty > 0m) AddUnknown(qty);
            }
        }

        async Task<(List<StockStep> Steps, StockLedger Ledger, string Name, string Category)> LoadDishStepsAsync(string code, string tag, DateTime end, CancellationToken ct)
        {
            var ops = await _db.meituanDishOutStockOp.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.op_time <= end).ToListAsync(ct);
            var deltas = await _db.meituanDishOutStockDelta.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.window_start <= end).ToListAsync(ct);
            var counts = await _db.meituanDishStocktakeLine.AsNoTracking().Include(x => x.stocktake).Include(x => x.places)
                .Where(x => x.dish_code == code && x.dish_tag == tag && x.actual_qty != null && (x.count_time ?? x.stocktake!.as_of_time) <= end).ToListAsync(ct);
            var steps = new List<StockStep>();
            var led = BuildLedger(ops, deltas, counts, await LoadPlacesAsync(ct), null, end, steps);
            string name = ops.OrderBy(x => x.op_time).LastOrDefault()?.dish_name ?? deltas.OrderBy(x => x.window_start).LastOrDefault()?.dish_name ?? counts.LastOrDefault()?.dish_name ?? "";
            string category = ops.OrderByDescending(x => x.op_time).Select(x => x.category_name)
                .Concat(deltas.OrderByDescending(x => x.window_start).Select(x => x.category_name))
                .Concat(counts.Select(x => x.category_name)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
            return (steps, led, name.Trim(), category.Trim());
        }

        Task<List<MeituanDishBatch>> LoadDishBatchesAsync(string code, string tag, CancellationToken ct) =>
            _db.meituanDishBatch.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.valid == 1).OrderBy(x => x.id).ToListAsync(ct);

        async Task<List<int>> LoadPackSizesAsync(string code, string tag, CancellationToken ct) => PackSizesOf(
            await _db.meituanDishProduct.AsNoTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.valid == 1).ToListAsync(ct),
            await _db.meituanDishSpec.AsNoTracking().FirstOrDefaultAsync(x => x.dish_code == code && x.dish_tag == tag, ct));

        // 找不到就加一个，已经去掉的重新启用。没选返回 null
        async Task<int?> SupplierIdAsync(string category, string? text, int staffId, string staffName, DateTime now, CancellationToken ct)
        {
            string name = (text ?? "").Trim();
            if (name.Length == 0) return null;
            if (name.Length > 30) throw new ArgumentException("供应商名字最多 30 个字");
            var row = await _db.meituanDishSupplier.AsTracking().FirstOrDefaultAsync(x => x.category_name == category && x.name == name, ct);
            if (row == null)
                _db.meituanDishSupplier.Add(row = new MeituanDishSupplier { category_name = category, name = name, staff_id = staffId, staff_name = (staffName ?? "").Trim(), create_date = now, update_date = now });
            else if (row.valid != 1)
            {
                row.valid = 1;
                row.update_date = now;
            }
            await _db.SaveChangesAsync(ct);
            return row.id;
        }

        /// <summary>从一个分类的可选名单里去掉一个供应商，别的分类和以前登记的不变</summary>
        public async Task RemoveSupplierAsync(string? categoryName, string? text, CancellationToken ct = default)
        {
            if (!ExpiryEnabled()) throw new ArgumentException("入库登记没有打开");
            string category = (categoryName ?? "").Trim(), name = (text ?? "").Trim();
            var row = await _db.meituanDishSupplier.AsTracking().FirstOrDefaultAsync(x => x.category_name == category && x.name == name && x.valid == 1, ct);
            if (row == null) return;
            row.valid = 0;
            row.update_date = DateTime.Now;
            await _db.SaveChangesAsync(ct);
        }

        /// <summary>以后登记这个商品不再列出某种每件数量，以前登记的不变</summary>
        public async Task RemovePackSizeAsync(int staffId, string staffName, string? dishCode, string? dishTag, int units, CancellationToken ct = default)
        {
            var (code, tag) = CheckExpiryDish(dishCode, dishTag);
            await SaveSettingsLock.WaitAsync(ct);
            try
            {
                var now = DateTime.Now;
                var rows = await _db.meituanDishProduct.AsTracking().Where(x => x.dish_code == code && x.dish_tag == tag && x.valid == 1).ToListAsync(ct);
                foreach (var row in rows.Where(x => x.units_per_pack == units))
                {
                    row.valid = 0;
                    row.updated_staff_id = staffId;
                    row.updated_staff_name = (staffName ?? "").Trim();
                    row.update_date = now;
                }
                // 旧小程序存的那份也要去掉，不然还会列出来
                var spec = await _db.meituanDishSpec.AsTracking().FirstOrDefaultAsync(x => x.dish_code == code && x.dish_tag == tag, ct);
                if (spec?.bottles_per_case == units)
                {
                    spec.bottles_per_case = rows.Where(x => x.valid == 1).Min(x => x.units_per_pack);
                    spec.updated_staff_id = staffId;
                    spec.updated_staff_name = (staffName ?? "").Trim();
                    spec.update_date = now;
                }
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                SaveSettingsLock.Release();
            }
        }

        (string Code, string Tag) CheckExpiryDish(string? code, string? tag)
        {
            if (!ExpiryEnabled()) throw new ArgumentException("入库登记没有打开");
            code = (code ?? "").Trim();
            if (code.Length == 0) throw new ArgumentException("没有选商品");
            return (code, (tag ?? "").Trim());
        }

        /// <summary>一个商品到某个时刻，各到期日还剩多少，以及每次入库登记了什么</summary>
        public async Task<DishExpiryDetail> GetDishExpiryAsync(string? dishCode, string? dishTag, DateTime? at = null, DateTime? nowOverride = null, CancellationToken ct = default)
        {
            var (code, tag) = CheckExpiryDish(dishCode, dishTag);
            DateTime now = nowOverride ?? DateTime.Now;
            DateTime end = at < now ? at.Value : now;
            var (steps, led, dishName, category) = await LoadDishStepsAsync(code, tag, end, ct);
            var batches = await LoadDishBatchesAsync(code, tag, ct);
            var replay = ExpiryReplay.Run(steps, batches, end);
            var suppliers = await _db.meituanDishSupplier.AsNoTracking().ToListAsync(ct);
            var supplierNames = suppliers.ToDictionary(x => x.id, x => x.name);
            var lastUsed = await _db.meituanDishBatch.AsNoTracking().Where(x => x.valid == 1 && x.supplier_id != null)
                .GroupBy(x => x.supplier_id!.Value).Select(g => new { g.Key, Last = g.Max(x => x.id) }).ToDictionaryAsync(x => x.Key, x => x.Last, ct);
            int lastId = batches.LastOrDefault(x => x.supplier_id.HasValue)?.supplier_id ?? 0;

            var res = new DishExpiryDetail
            {
                at = end.ToString("yyyy-MM-dd HH:mm:ss"),
                dish_name = dishName,
                stock = led.Known ? led.Stock : null,
                pack_sizes = await LoadPackSizesAsync(code, tag, ct),
                category_name = category,
                suppliers = suppliers.Where(x => x.valid == 1 && x.category_name == category).OrderByDescending(x => lastUsed.GetValueOrDefault(x.id)).ThenByDescending(x => x.id).Select(x => x.name).ToList(),
                last_supplier = suppliers.FirstOrDefault(x => x.id == lastId && x.valid == 1 && x.category_name == category)?.name
            };
            ExpiryData.Fill(res, replay);
            res.inbounds = replay.Inbounds.AsEnumerable().Reverse().Select(x =>
            {
                var rows = batches.Where(b => b.source_key == x.Key).ToList();
                return new DishInboundView
                {
                    source_key = x.Key,
                    kind = x.Raw is MeituanDishOutStockOp ? "op" : x.Raw != null ? "count" : "fix",
                    time = x.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                    operator_name = (x.Raw as MeituanDishOutStockOp)?.operator_name ?? (x.Raw as MeituanDishStocktakeLine)?.stocktake?.staff_name,
                    qty = x.Qty,
                    unknown_left = x.Unknown.Qty,
                    ignored = rows.Any(b => b.ignored == 1),
                    supplier = supplierNames.GetValueOrDefault(rows.LastOrDefault()?.supplier_id ?? 0),
                    staff_name = rows.LastOrDefault()?.staff_name,
                    batches = rows.Where(b => b.ignored == 0).OrderBy(b => b.expire_date ?? DateTime.MaxValue).ThenBy(b => b.id).Select(b => new DishBatchView
                    {
                        pack_count = b.pack_count,
                        units_per_pack = b.units_per_pack,
                        loose_qty = b.loose_qty,
                        qty = b.qty,
                        production_date = b.production_date?.ToString("yyyy-MM-dd"),
                        shelf_months = b.shelf_months,
                        expire_date = b.expire_date?.ToString("yyyy-MM-dd") ?? ""
                    }).ToList()
                };
            }).ToList();
            return res;
        }

        static DateTime? ParseDate(string? text, string name)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2020 and <= 2050) return d;
            throw new ArgumentException($"{name}不对");
        }

        /// <summary>登记一次入库的件数、供应商、到期日，或者给现有库存补登到期日。只做记录，不改库存</summary>
        public async Task SaveBatchesAsync(int staffId, string staffName, SaveDishBatchesRequest body, DateTime? nowOverride = null, CancellationToken ct = default)
        {
            var (code, tag) = CheckExpiryDish(body?.dish_code, body?.dish_tag);
            DateTime now = nowOverride ?? DateTime.Now;
            var items = body!.ignored ? new() : (body.items ?? new()).Where(x => x != null).ToList();
            if (items.Count > 30) throw new ArgumentException("一次最多登记 30 行");
            string source = (body.source_key ?? "").Trim();
            bool isNew = source.Length == 0;
            if (isNew) source = "fix:" + now.ToString(TimeFormat, CultureInfo.InvariantCulture);
            DateTime? fixTime = ExpiryReplay.FixTime(source);
            if ((body.ignored && fixTime.HasValue) || (isNew && items.Count == 0)) throw new ArgumentException("没有要保存的到期日");

            // 也会往商品设置里加每件数量，和商品设置排队
            await SaveSettingsLock.WaitAsync(ct);
            try
            {
                var batches = await LoadDishBatchesAsync(code, tag, ct);
                var (steps, _, _, category) = await LoadDishStepsAsync(code, tag, fixTime ?? now, ct);
                var olds = batches.Where(x => x.source_key == source).ToList();
                if (!isNew && olds.Count == 0 && steps.All(x => x.InboundKey != source))
                    throw new ArgumentException("找不到这次入库，请关掉重新打开再登记");

                var rows = new List<MeituanDishBatch>();
                foreach (var x in items)
                {
                    if (x.pack_count is < 0 or > 9999 || x.loose_qty is < 0 or > 9999) throw new ArgumentException("数量要在 0 到 9999 之间");
                    int? units = x.pack_count > 0 ? x.units_per_pack : null;
                    if (x.pack_count > 0 && units is not (>= 1 and <= 9999)) throw new ArgumentException("请选每件多少瓶，要在 1 到 9999 之间");
                    decimal qty = x.pack_count * (units ?? 0) + x.loose_qty;
                    if (qty <= 0m) throw new ArgumentException("每一行都要填数量");

                    var made = ParseDate(x.production_date, "生产日期");
                    var expire = ParseDate(x.expire_date, "到期日");
                    if (made.HasValue)
                    {
                        if (made > now.Date) throw new ArgumentException("生产日期不能晚于今天");
                        if (x.shelf_months is not (>= 1 and <= 120)) throw new ArgumentException("保质期要在 1 到 120 个月之间");
                        expire = made.Value.AddMonths(x.shelf_months.Value);
                    }
                    if (expire == null && fixTime.HasValue) throw new ArgumentException("每一行都要填到期日");
                    rows.Add(NewBatch(source, x.pack_count, units, x.loose_qty, qty, made, made.HasValue ? x.shelf_months : null, expire));
                }
                if (body.ignored) rows.Add(NewBatch(source, 0, null, 0, 0m, null, null, null));

                if (fixTime.HasValue && rows.Count > 0)
                {
                    decimal unknown = ExpiryReplay.Run(steps, batches.Where(x => x.source_key != source), fixTime.Value).UnknownQty;
                    if (rows.Sum(x => x.qty) > unknown) throw new ArgumentException($"到期日未知的只有 {Math.Max(unknown, 0m):0.###}，不能补登更多");
                }
                // 一次入库登记的合计和入库数对不上，要店员确认过才存：入库数是按推算的结余减出来的，结余不准时实际进的货会对不上
                decimal filled = rows.Sum(x => x.qty);
                if (!body.allow_mismatch && items.Count > 0 && steps.Where(x => x.InboundKey == source).Select(x => (decimal?)x.Set).FirstOrDefault() is decimal inbound && filled != inbound)
                    throw new ArgumentException($"入库 {inbound:0.###}，登记的合计是 {filled:0.###}，要一样才能保存");

                int? supplierId = body.ignored || fixTime.HasValue || rows.Count == 0 ? null
                    : body.supplier == null ? olds.LastOrDefault()?.supplier_id
                    : await SupplierIdAsync(category, body.supplier, staffId, staffName, now, ct);
                foreach (var row in rows) row.supplier_id = supplierId;

                var oldIds = olds.Select(x => x.id).ToList();
                foreach (var old in await _db.meituanDishBatch.AsTracking().Where(x => oldIds.Contains(x.id)).ToListAsync(ct))
                {
                    old.valid = 0;
                    old.update_date = now;
                }
                _db.meituanDishBatch.AddRange(rows);
                // 当场填的每件数量加进商品设置，下次可以直接选。这次入库原来就登记过的不加：可能是店里后来去掉的
                var known = (await LoadPackSizesAsync(code, tag, ct)).Concat(olds.Select(x => x.units_per_pack).OfType<int>()).ToHashSet();
                await AddPackSizesAsync(staffId, staffName, code, tag, rows.Select(x => x.units_per_pack).OfType<int>().Distinct().Where(n => !known.Contains(n)), ct);
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                SaveSettingsLock.Release();
            }

            MeituanDishBatch NewBatch(string key, int packs, int? units, int loose, decimal qty, DateTime? made, int? months, DateTime? expire) => new()
            {
                dish_code = code, dish_tag = tag, source_key = key, ignored = body.ignored ? 1 : 0, pack_count = packs,
                units_per_pack = units, loose_qty = loose, qty = qty, production_date = made, shelf_months = months, expire_date = expire,
                staff_id = staffId, staff_name = (staffName ?? "").Trim(), create_date = now, update_date = now
            };
        }
    }
}
