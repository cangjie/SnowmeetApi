using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanDishStockSortTests
{
    private static (ApplicationDBContext db, SqliteConnection conn) CreateDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(conn).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
        var db = new ApplicationDBContext(options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    [Fact]
    public async Task SaveSortAndSnapshot_OrdersByCustomSortThenUnsortedDefault()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;

        var now = DateTime.Today.AddHours(10);
        db.meituanDishOutStockOp.AddRange(
            new MeituanDishOutStockOp { dish_code = "D1", dish_name = "可乐", dish_tag = "", category_name = "饮料", plan_type = "按总数", set_qty = 10, op_time = now, captured_at = now },
            new MeituanDishOutStockOp { dish_code = "D2", dish_name = "雪碧", dish_tag = "", category_name = "饮料", plan_type = "按总数", set_qty = 8, op_time = now, captured_at = now },
            new MeituanDishOutStockOp { dish_code = "D3", dish_name = "朝日啤酒", dish_tag = "", category_name = "酒水", plan_type = "单日沽清", set_qty = null, op_time = now, captured_at = now }
        );
        await db.SaveChangesAsync();

        var svc = new MeituanDishStockService(db);

        // Save custom order: D3 (untracked) first, D2 second; leave D1 unsorted
        int saved = await svc.SaveSortAsync(10, "店长", new MeituanDishStockService.SaveDishSortRequest
        {
            items = new List<MeituanDishStockService.SaveDishSortItem>
            {
                new() { dish_code = "D3", dish_tag = "", sort_order = 1 },
                new() { dish_code = "D2", dish_tag = "", sort_order = 2 }
            }
        });
        Assert.Equal(2, saved);

        // Update D2 to 1 and D3 to 2 idempotently
        await svc.SaveSortAsync(10, "店长", new MeituanDishStockService.SaveDishSortRequest
        {
            items = new List<MeituanDishStockService.SaveDishSortItem>
            {
                new() { dish_code = "D2", dish_tag = "", sort_order = 1 },
                new() { dish_code = "D3", dish_tag = "", sort_order = 2 }
            }
        });

        var snap = await svc.GetSnapshotAsync(DateTime.Today, null, "饮料,酒水");
        Assert.Equal(3, snap.items.Count);
        Assert.Equal(new[] { "D2", "D3", "D1" }, snap.items.Select(x => x.dish_code).ToArray());
        Assert.Equal(1, snap.items[0].sort_order);
        Assert.Equal(2, snap.items[1].sort_order);
        Assert.Null(snap.items[2].sort_order);
    }

    [Fact]
    public async Task SaveSort_EachPlaceKeepsItsOwnOrder()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        var now = DateTime.Today.AddHours(10);
        foreach (var code in new[] { "D1", "D2", "D3" })
            db.meituanDishOutStockOp.Add(new MeituanDishOutStockOp { dish_code = code, dish_name = code, dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 10, op_time = now, captured_at = now });
        db.meituanDishPlace.AddRange(new MeituanDishPlace { id = 1, name = "餐柜", sort_order = 1 }, new MeituanDishPlace { id = 2, name = "餐库", sort_order = 2 }, new MeituanDishPlace { id = 3, name = "旧柜", sort_order = 3, valid = 0 });
        await db.SaveChangesAsync();
        var svc = new MeituanDishStockService(db);
        Task<int> Save(int place, params string[] codes) => svc.SaveSortAsync(10, "店长", new MeituanDishStockService.SaveDishSortRequest
        {
            place_id = place,
            items = codes.Select((c, i) => new MeituanDishStockService.SaveDishSortItem { dish_code = c, sort_order = i + 1 }).ToList()
        });
        async Task<string> Show() => string.Join(" ", (await svc.GetSnapshotAsync(DateTime.Today, null, "饮料")).items
            .Select(x => $"{x.dish_code}:{x.sort_order}/{string.Join(",", x.place_sorts.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"))}"));

        await Save(0, "D1", "D2", "D3");
        await Save(1, "D3", "D1", "D2");
        await Save(2, "D2", "D3", "D1");
        Assert.Equal("D1:1/1=2,2=3 D2:2/1=3,2=1 D3:3/1=1,2=2", await Show());
        // 改一套不影响别的；没提交的接在后面
        await Save(1, "D2");
        await Save(0, "D3", "D2", "D1");
        Assert.Equal("D3:1/1=2,2=2 D2:2/1=1,2=1 D1:3/1=3,2=3", await Show());
        await Assert.ThrowsAsync<ArgumentException>(() => Save(3, "D1"));
    }

    [Fact]
    public async Task SaveSort_SubsetSubmission_RenormalizesWithoutDuplicateSortOrder()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;

        var now = DateTime.Today.AddHours(10);
        db.meituanDishOutStockOp.AddRange(
            new MeituanDishOutStockOp { dish_code = "D1", dish_name = "可乐", dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 10, op_time = now, captured_at = now },
            new MeituanDishOutStockOp { dish_code = "D2", dish_name = "雪碧", dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 8, op_time = now, captured_at = now },
            new MeituanDishOutStockOp { dish_code = "D3", dish_name = "芬达", dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 6, op_time = now, captured_at = now }
        );
        await db.SaveChangesAsync();

        var svc = new MeituanDishStockService(db);

        await svc.SaveSortAsync(10, "店长", new MeituanDishStockService.SaveDishSortRequest
        {
            items = new List<MeituanDishStockService.SaveDishSortItem>
            {
                new() { dish_code = "D1", dish_tag = "", sort_order = 1 },
                new() { dish_code = "D2", dish_tag = "", sort_order = 2 },
                new() { dish_code = "D3", dish_tag = "", sort_order = 3 }
            }
        });

        await svc.SaveSortAsync(10, "店长", new MeituanDishStockService.SaveDishSortRequest
        {
            items = new List<MeituanDishStockService.SaveDishSortItem>
            {
                new() { dish_code = "D3", dish_tag = "", sort_order = 1 },
                new() { dish_code = "D1", dish_tag = "", sort_order = 2 }
            }
        });

        var rows = await db.meituanDishStockSort.OrderBy(x => x.sort_order).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "D3", "D1", "D2" }, rows.Select(x => x.dish_code).ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(x => x.sort_order).ToArray());

        var snap = await svc.GetSnapshotAsync(DateTime.Today, null, "饮料");
        Assert.Equal(new[] { "D3", "D1", "D2" }, snap.items.Select(x => x.dish_code).ToArray());
        Assert.Equal(new int?[] { 1, 2, 3 }, snap.items.Select(x => x.sort_order).ToArray());
    }

    private static MeituanDishOutStockOp Set(string time, decimal? qty, string code = "D1") => new()
    {
        dish_code = code, dish_name = code, dish_tag = "", category_name = "饮料", plan_type = qty.HasValue ? "按总数设置" : "取消设置",
        set_qty = qty, op_time = DateTime.Parse(time), captured_at = DateTime.Parse(time)
    };

    private static MeituanDishOutStockDelta Delta(string time, decimal deduct, decimal ret = 0m, string code = "D1") => new()
    {
        dish_code = code, dish_name = code, dish_tag = "", category_name = "饮料", deduct_qty = deduct, return_qty = ret,
        window_start = DateTime.Parse(time), window_end = DateTime.Parse(time).AddMinutes(1)
    };

    [Fact]
    public async Task RangeSnapshot_InOutAndBalanceAddUpAcrossBusinessDays()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishOutStockOp.AddRange(
            Set("2026-12-20 10:00:00", 10), Set("2026-12-21 12:00:00", 20), Set("2026-12-22 12:00:00", 15),
            Set("2026-12-22 13:00:00", null), Set("2026-12-22 14:00:00", 16), Set("2026-12-21 12:00:00", null, "D2"));
        db.meituanDishOutStockDelta.AddRange(
            Delta("2026-12-20 20:00:00", 3), Delta("2026-12-21 05:59:59", 1), // 算 12-20，剩 6
            Delta("2026-12-21 06:00:00", 2, 1),                                // 剩 5，再设 20：入 15
            Delta("2026-12-22 01:00:00", 4),                                   // 半夜算 12-21，剩 16
            Delta("2026-12-22 15:00:00", 5));
        await db.SaveChangesAsync();
        var svc = new MeituanDishStockService(db);
        var now = new DateTime(2026, 12, 22, 21, 0, 0);
        async Task<(decimal?, decimal?, decimal?, decimal?)> Row(int from, int to, string code = "D1")
        {
            var snap = await svc.GetSnapshotAsync(new DateTime(2026, 12, to), categoriesCsv: "全部", nowOverride: now, rangeStart: new DateTime(2026, 12, from));
            var x = snap.items.Single(i => i.dish_code == code);
            return (x.in_qty, x.out_qty, x.period_return_qty, x.theoretical_qty);
        }

        Assert.Equal((10m, 4m, 0m, 6m), await Row(20, 20));
        Assert.Equal((15m, 6m, 1m, 16m), await Row(21, 21));
        // 12-22：总数调低 1 算出库；取消后再设 16，只比取消前多 1
        Assert.Equal((1m, 6m, 0m, 11m), await Row(22, 22));
        Assert.Equal((26m, 16m, 1m, 11m), await Row(20, 22));
        Assert.Equal((null, null, null, null), await Row(20, 22, "D2"));

        var past = await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: now, rangeStart: new DateTime(2026, 12, 20));
        Assert.Equal(("2026-12-20 06:00:00", "2026-12-22 05:59:59", false), (past.period_start, past.as_of_time, past.is_realtime));
        // 半夜查前一天仍是实时
        var night = await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: new DateTime(2026, 12, 22, 1, 30, 0), rangeStart: new DateTime(2026, 12, 21));
        Assert.True(night.is_realtime);
        // 旧版小程序不带起始日期：不返回出入库
        Assert.Null((await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: now)).items[0].in_qty);
    }

    [Fact]
    public async Task RangeSnapshot_ShowsSavedCountsOnlyWhenPicked()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishOutStockOp.Add(Set("2026-12-20 10:00:00", 10));
        db.meituanDishOutStockDelta.Add(Delta("2026-12-20 20:00:00", 3));
        await db.SaveChangesAsync();
        var svc = new MeituanDishStockService(db) { AllowPastStocktake = () => true };
        // 旧版半夜存的，日期记的是自然日 12-21
        var saved = await svc.SaveStocktakeAsync(1, "店员", new MeituanDishStockService.SaveStocktakeRequest
        {
            stocktake_date = "2026-12-21", as_of_time = "2026-12-21 01:00:00",
            lines = new() { new() { dish_code = "D1", dish_name = "D1", theoretical_qty = 7, actual_qty = 6 } }
        });
        var now = new DateTime(2026, 12, 22, 21, 0, 0);
        var plain = await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: now, rangeStart: new DateTime(2026, 12, 20));
        Assert.Null(plain.selected_stocktake);
        Assert.Single(plain.day_stocktakes);
        var picked = await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), stocktakeId: saved.id, nowOverride: now, rangeStart: new DateTime(2026, 12, 21));
        var d1 = picked.items.Single();
        Assert.Equal((10m, 3m, 7m, 6m), (d1.in_qty, d1.out_qty, d1.theoretical_qty, d1.saved_actual_qty));
        Assert.Equal("2026-12-20 06:00:00", picked.period_start);
    }

    [Fact]
    public async Task Stocktake_RecordsDishesWhoseTotalDiffers()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishPlace.AddRange(new MeituanDishPlace { name = "餐柜", sort_order = 1 }, new MeituanDishPlace { name = "餐库", sort_order = 2 });
        await db.SaveChangesAsync();
        var ids = db.meituanDishPlace.OrderBy(x => x.sort_order).Select(x => x.id).ToArray();
        var svc = new MeituanDishStockService(db) { AllowPastStocktake = () => true };
        MeituanDishStockService.SaveStocktakeLineInput Line(string code, decimal? theo, decimal a, decimal b) => new()
        {
            dish_code = code, dish_name = code, dish_tag = "店内", theoretical_qty = theo,
            places = new() { new() { place_id = ids[0], qty = a, theoretical_qty = theo }, new() { place_id = ids[1], qty = b, theoretical_qty = 0 } }
        };
        Task<MeituanDishStockService.StocktakeBrief> Save(string time, params MeituanDishStockService.SaveStocktakeLineInput[] lines) =>
            svc.SaveStocktakeAsync(9, "店员", new MeituanDishStockService.SaveStocktakeRequest { stocktake_date = time[..10], as_of_time = time, lines = lines.ToList() });
        string Rows() => string.Join(" | ", db.meituanDishStocktakeDiff.AsNoTracking().Include(x => x.places).Where(x => x.valid == 1).OrderBy(x => x.id).ToList()
            .Select(x => $"{x.stocktake_id} {x.dish_code} {x.as_of_time:MM-dd HH:mm} {x.theoretical_qty:0.#}/{x.actual_qty:0.#} " + string.Join(" ", x.places.OrderBy(p => p.place_id).Select(p => $"{p.place_name}{p.theoretical_qty:0.#}/{p.actual_qty:0.#}"))));

        // D2 总数对得上（只是换了位置）、D3 没有理论值，都不记
        var first = await Save("2026-12-21 22:00:00", Line("D1", 13, 5, 7), Line("D2", 6, 2, 4), Line("D3", null, 1, 0));
        Assert.Equal($"{first.id} D1 12-21 22:00 13/12 餐柜13/5 餐库0/7", Rows());
        // 旧小程序不分位置，只有总数
        var old = await Save("2026-12-22 22:00:00", new MeituanDishStockService.SaveStocktakeLineInput { dish_code = "D4", dish_name = "D4", theoretical_qty = 3, actual_qty = 5 });
        Assert.EndsWith($"{old.id} D4 12-22 22:00 3/5 ", Rows());
        // 原样再存一次（连点、超时重发）：不多出盘点单，也不多出异常记录
        var before = Rows();
        db.ChangeTracker.Clear();
        Assert.Equal(first.id, (await Save("2026-12-21 22:00:00", Line("D1", 13, 5, 7), Line("D2", 6, 2, 4), Line("D3", null, 1, 0))).id);
        Assert.Equal((before, 2, 2), (Rows(), db.meituanDishStocktakeDiff.Count(), db.meituanDishStocktake.Count()));
        // 不打开那张单、直接重盘：页面上的结余已经是盘过的 12，仍按第一次的理论值 13 比
        db.ChangeTracker.Clear();
        await Save("2026-12-21 22:00:00", Line("D1", 12, 5, 6));
        Assert.EndsWith($"{first.id} D1 12-21 22:00 13/11 餐柜13/5 餐库0/6", Rows());
        // 接着盘：D1 改对了，多盘了 D5，D2 清空；还是那一张单，没提到的 D3 留着
        db.ChangeTracker.Clear();
        var again = await svc.SaveStocktakeAsync(9, "店员", new MeituanDishStockService.SaveStocktakeRequest
        {
            stocktake_date = "2026-12-21", as_of_time = "2026-12-21 22:00:00", categories = "酒水", remark = "补盘",
            lines = new() { Line("D1", 13, 6, 7), Line("D5", 2, 1, 0) }, cleared = new() { new() { dish_code = "D2", dish_tag = "店内" } }
        });
        Assert.Equal((first.id, 3, 1, "全部", "补盘"), (again.id, again.total_items, again.diff_items, again.categories, again.remark));
        Assert.Equal($"{old.id} D4 12-22 22:00 3/5  | {first.id} D5 12-21 22:00 2/1 餐柜2/1 餐库0/0", Rows());
        db.ChangeTracker.Clear();
        Assert.Equal("D1:6+7 D3:1+0 D5:1+0", string.Join(" ", db.meituanDishStocktakeLine.Include(l => l.places).Where(l => l.stocktake_id == first.id).ToList()
            .OrderBy(l => l.dish_code).Select(l => l.dish_code + ":" + string.Join("+", l.places.OrderBy(p => p.place_id).Select(p => $"{p.qty:0.#}")))));
        // 别人盘的另存一张
        var other = await svc.SaveStocktakeAsync(10, "别人", new MeituanDishStockService.SaveStocktakeRequest { stocktake_date = "2026-12-21", as_of_time = "2026-12-21 22:00:00", lines = new() { Line("D6", 1, 1, 0) } });
        Assert.NotEqual(first.id, other.id);

        // 异常列表：只列有效的，最近的在前；仓位按现在的顺序、名字用当时的，有简称带简称
        db.meituanDishShortName.Add(new MeituanDishShortName { dish_code = "D5", dish_tag = "店内", short_name = "五" });
        foreach (var p in db.meituanDishPlace.AsTracking().ToList()) { p.sort_order = 3 - p.sort_order; p.name = "新" + p.name; }
        await db.SaveChangesAsync();
        async Task<string> Diffs(string s, string e) => string.Join(" | ", (await svc.GetStocktakeDiffsAsync(DateTime.Parse(s), DateTime.Parse(e)))
            .Select(x => $"{x.stocktake_id} {x.dish_code}{x.short_name} {x.as_of_time} {x.staff_name} {x.theoretical_qty:0.#}/{x.actual_qty:0.#} " + string.Join(" ", x.places.Select(p => $"{p.place_name}{p.theoretical_qty:0.#}/{p.actual_qty:0.#}"))));
        string d5 = $"{first.id} D5五 2026-12-21 22:00:00 店员 2/1 餐库0/0 餐柜2/1";
        Assert.Equal($"{old.id} D4 2026-12-22 22:00:00 店员 3/5  | {d5}", await Diffs("2026-12-21", "2026-12-22"));
        Assert.Equal(d5, await Diffs("2026-12-20", "2026-12-21"));
    }

    [Fact]
    public async Task Stocktake_ConcurrentSavesKeepOneSheet()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            ApplicationDBContext Db() => new(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite($"DataSource={path};Pooling=False").UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
            await using (var db = Db()) await db.Database.EnsureCreatedAsync();
            var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var db = Db();
                return (await new MeituanDishStockService(db) { AllowPastStocktake = () => true }.SaveStocktakeAsync(9, "店员", new MeituanDishStockService.SaveStocktakeRequest
                {
                    stocktake_date = "2026-12-21", as_of_time = "2026-12-21 22:00:00",
                    lines = new() { new() { dish_code = "D1", dish_name = "D1", theoretical_qty = 3, actual_qty = 2 } }
                })).id;
            })));
            await using var check = Db();
            Assert.Equal((1, 1, 1, 1), (ids.Distinct().Count(), check.meituanDishStocktake.Count(), check.meituanDishStocktakeLine.Count(), check.meituanDishStocktakeDiff.Count()));
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public async Task Snapshot_AllMeansDrinksOnly()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        MeituanDishOutStockOp Of(string code, string cat) { var op = Set("2026-12-20 10:00:00", 5, code); op.category_name = cat; return op; }
        db.meituanDishOutStockOp.AddRange(Of("D1", "饮料"), Of("D2", "酒水"), Of("D3", "烧烤"));
        await db.SaveChangesAsync();
        foreach (var cats in new[] { "全部", "all", null })
        {
            var snap = await new MeituanDishStockService(db).GetSnapshotAsync(new DateTime(2026, 12, 21), categoriesCsv: cats);
            Assert.Equal("D1,D2", string.Join(",", snap.items.Select(x => x.dish_code).Order()));
            Assert.Equal(2, snap.available_categories.Count);
        }
    }

    [Fact]
    public async Task PastStocktake_IsRejectedUnlessTheSwitchIsOn()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        bool on = false;
        var svc = new MeituanDishStockService(db) { AllowPastStocktake = () => on };
        var now = DateTime.Now;
        var today = now.AddHours(-MeituanDishStockService.BizStartHour).Date;
        Task<MeituanDishStockService.StocktakeBrief> Save(DateTime date, DateTime asOf) => svc.SaveStocktakeAsync(1, "店员", new MeituanDishStockService.SaveStocktakeRequest
        {
            stocktake_date = date.ToString("yyyy-MM-dd"), as_of_time = asOf.ToString("yyyy-MM-dd HH:mm:ss"),
            lines = new() { new() { dish_code = "D1", dish_name = "D1", theoretical_qty = 7, actual_qty = 6 } }
        });
        async Task<bool> Can(DateTime end, int? id = null) =>
            (await svc.GetSnapshotAsync(end, stocktakeId: id, rangeStart: today.AddDays(-3))).can_stocktake;
        var yesterdayEnd = today.AddHours(MeituanDishStockService.BizStartHour).AddSeconds(-1);

        await Assert.ThrowsAsync<ArgumentException>(() => Save(today.AddDays(-1), yesterdayEnd));
        await Assert.ThrowsAsync<ArgumentException>(() => Save(today, yesterdayEnd)); // 截止日期是今天，但打开的是以前的盘点单
        Assert.Empty(db.meituanDishStocktake);
        await Save(today, now);
        Assert.Equal((true, false), (await Can(today), await Can(today.AddDays(-1))));

        on = true; // 打开后马上生效
        var old = await Save(today.AddDays(-1), yesterdayEnd);
        Assert.True(await Can(today.AddDays(-1)));
        on = false;
        Assert.False(await Can(today, old.id));
    }

    [Fact]
    public async Task Stocktake_CarriesForwardByPlaceUntilTotalIsResetInMeituan()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishOutStockOp.AddRange(Set("2026-12-20 10:00:00", 20), Set("2026-12-23 10:00:00", 30), Set("2026-12-23 11:00:00", 28), Set("2026-12-20 10:00:00", null, "D2"));
        db.meituanDishOutStockDelta.AddRange(
            Delta("2026-12-20 20:00:00", 3, 1),              // 剩 18
            Delta("2026-12-21 20:00:00", 2),                 // 剩 16，盘到 餐柜 3、餐库 10、便柜 2 = 15
            Delta("2026-12-22 20:00:00", 5), Delta("2026-12-22 21:00:00", 0, 1),
            Delta("2026-12-22 22:00:00", 9, 0, "D2"));
        db.meituanDishPlace.AddRange(new MeituanDishPlace { name = "餐柜", sort_order = 1 }, new MeituanDishPlace { name = "餐库", sort_order = 2 }, new MeituanDishPlace { name = "便柜", sort_order = 3 });
        await db.SaveChangesAsync();
        var ids = db.meituanDishPlace.OrderBy(x => x.sort_order).Select(x => x.id).ToArray();
        List<MeituanDishStockService.PlaceQty> At(params decimal[] qtys) => qtys.Select((q, i) => new MeituanDishStockService.PlaceQty { place_id = ids[i], qty = q }).ToList();
        var svc = new MeituanDishStockService(db) { AllowPastStocktake = () => true };
        Task<MeituanDishStockService.StocktakeBrief> Save(string time, params MeituanDishStockService.SaveStocktakeLineInput[] lines) =>
            svc.SaveStocktakeAsync(1, "店员", new MeituanDishStockService.SaveStocktakeRequest { stocktake_date = time[..10], as_of_time = time, lines = lines.ToList() });
        var first = await Save("2026-12-21 22:00:00",
            new MeituanDishStockService.SaveStocktakeLineInput { dish_code = "D1", dish_name = "D1", theoretical_qty = 16, places = At(3, 10, 2) },
            new MeituanDishStockService.SaveStocktakeLineInput { dish_code = "D2", dish_name = "D2", actual_qty = 12 }); // 旧小程序不分位置
        Assert.Equal((2, 1), (first.total_items, first.diff_items));

        async Task<string> Row(int from, int to, string code = "D1", int? id = null)
        {
            var snap = await svc.GetSnapshotAsync(new DateTime(2026, 12, to), categoriesCsv: "全部", stocktakeId: id,
                nowOverride: new DateTime(2026, 12, 23, 21, 0, 0), rangeStart: new DateTime(2026, 12, from));
            var x = snap.items.Single(i => i.dish_code == code);
            if (x.place_qtys != null) Assert.Equal(x.theoretical_qty, x.place_qtys.Sum());
            Assert.Equal(x.theoretical_qty, x.opening_qty + x.stock_in_qty - x.sale_qty + x.adjust_qty);
            if (x.opening_place_qtys != null) Assert.Equal(x.opening_qty, x.opening_place_qtys.Sum());
            string F(decimal? v) => v?.ToString("0.###") ?? "-";
            return string.Join(" ", new[] { x.opening_qty, x.stock_in_qty, x.sale_qty, x.adjust_qty }.Concat((x.place_qtys ?? new List<decimal> { }).Select(q => (decimal?)q)).Append(x.theoretical_qty).Select(F))
                + (id.HasValue ? $" | {string.Join(" ", x.saved_place_qtys!.Select(q => F(q)))} {F(x.saved_actual_qty)}" : "");
        }

        // 期初 入库 销售 差 餐柜 餐库 便柜 结余；没盘点过的只有结余，不分位置
        Assert.Equal("0 20 2 0 18", await Row(20, 20));
        Assert.Equal("18 0 2 -1 3 10 2 15", await Row(21, 21));
        // 卖 5：餐柜 3 扣完再扣餐库 2；退的 1 回餐柜
        Assert.Equal("15 0 4 0 1 8 2 11", await Row(22, 22));
        // 期初分位置：盘点前不知道放在哪，盘点后是盘到的数再减掉之后卖的
        async Task<string> Opening(int day) => string.Join(" ", ((await svc.GetSnapshotAsync(new DateTime(2026, 12, day), categoriesCsv: "全部",
            nowOverride: new DateTime(2026, 12, 23, 21, 0, 0), rangeStart: new DateTime(2026, 12, day))).items.Single(i => i.dish_code == "D1").opening_place_qtys ?? new()).Select(q => q.ToString("0.###")));
        Assert.Equal(new[] { "", "", "3 10 2", "1 8 2" }, new[] { await Opening(20), await Opening(21), await Opening(22), await Opening(23) });
        // 美团重新设总数后以美团为准；调低算入库负数，不算销售
        Assert.Equal("11 17 0 0 18 8 2 28", await Row(23, 23));
        Assert.Equal("0 37 8 -1 18 8 2 28", await Row(20, 23));
        // 看盘点单时，结余是盘点之前的，填的数另外给
        Assert.Equal("18 0 2 0 16 | 3 10 2 15", await Row(21, 21, id: first.id));
        // 没设总数的，盘点后也有结余；第一次盘到的算入库
        Assert.Equal("0 12 0 0 12 0 0 12", await Row(21, 21, "D2"));
        Assert.Equal("12 0 9 0 3 0 0 3", await Row(22, 22, "D2"));
        Assert.Equal("- - - - - | 12 0 0 12", await Row(21, 21, "D2", first.id));

        // 同一时刻另一个人又盘一次：以后一张为准，差异从前一张算起
        var second = await svc.SaveStocktakeAsync(2, "另一个人", new MeituanDishStockService.SaveStocktakeRequest { stocktake_date = "2026-12-21", as_of_time = "2026-12-21 22:00:00",
            lines = new() { new() { dish_code = "D1", dish_name = "D1", theoretical_qty = 15, places = At(14, 0, 0) } } });
        Assert.Equal("18 0 2 -1 3 10 2 15 | 14 0 0 14", await Row(21, 21, id: second.id));
        Assert.Equal("18 0 2 0 16 | 3 10 2 15", await Row(21, 21, id: first.id));
        Assert.Equal("18 0 2 -2 14 0 0 14", await Row(21, 21));

        // 增减位置：餐库删掉后，盘在那里的算到默认位置；看以前那张单仍显示餐库这一列
        async Task<string> Change(string items, params int[] removed)
        {
            try
            {
                var saved = await svc.SavePlacesAsync(1, "店长", new MeituanDishStockService.SaveDishPlacesRequest
                {
                    items = items.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':')).Select(x => new MeituanDishStockService.SaveDishPlaceItem { id = int.Parse(x[0]), name = x[1] }).ToList(),
                    removed_ids = removed.ToList()
                });
                return string.Join(",", saved.Select(x => x.name));
            }
            catch (ArgumentException ex) { db.ChangeTracker.Clear(); return ex.Message.Split(" (")[0]; }
        }
        Assert.Equal("至少要留一个位置", await Change("", ids));
        Assert.Equal("位置「冰箱」重复了", await Change($"{ids[0]}:冰箱,0:冰箱"));
        Assert.Equal("便柜,前台,冰箱", await Change($"{ids[2]}:便柜,{ids[0]}:前台,0:冰箱", ids[1]));
        Assert.Equal("位置已被别人改过，请重新打开再改", await Change($"{ids[1]}:餐库"));
        Assert.Equal("便柜,前台,冰箱", await Change("")); // 没提到的都留着
        Assert.Equal("18 0 2 0 16 | 2 3 0 10 15", await Row(21, 21, id: first.id));
        Assert.Equal("18 0 2 -2 0 14 0 14", await Row(21, 21));
        var old = await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), stocktakeId: first.id, rangeStart: new DateTime(2026, 12, 21));
        Assert.Equal("便柜,前台,冰箱,餐库*", string.Join(",", old.places.Select(x => x.name + (x.removed ? "*" : ""))));

        var hist = await svc.GetDishHistoryAsync("D1", days: 0);
        Assert.Equal(28m, hist.current_stock);
        Assert.Equal(new[] { "28", "30", "10", "9", "14", "15", "16", "18", "20" }, hist.events.Select(e => e.stock_after?.ToString("0.###")).ToArray());
    }

    [Fact]
    public async Task Stocktake_EachDishKeepsItsOwnCountTime_AndDraftsArePerStaff()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        // A 12:05 盘、12:30 又卖 1；B 13:00 盘、12:30 卖过 2；C 是酒水
        var wine = Set("2026-12-21 09:00:00", 6, "C"); wine.category_name = "酒水";
        db.meituanDishOutStockOp.AddRange(Set("2026-12-21 09:00:00", 10, "A"), Set("2026-12-21 09:00:00", 8, "B"), wine);
        db.meituanDishOutStockDelta.AddRange(Delta("2026-12-21 12:30:00", 1, 0, "A"), Delta("2026-12-21 12:30:00", 2, 0, "B"));
        db.meituanDishPlace.AddRange(new MeituanDishPlace { name = "餐柜", sort_order = 1 }, new MeituanDishPlace { name = "餐库", sort_order = 2 });
        await db.SaveChangesAsync();
        var ids = db.meituanDishPlace.OrderBy(x => x.sort_order).Select(x => x.id).ToArray();
        var svc = new MeituanDishStockService(db) { AllowPastStocktake = () => true };
        var day = new DateTime(2026, 12, 21);
        DateTime At(string t) => day.Add(TimeSpan.Parse(t));
        List<MeituanDishStockService.PlaceQty> Q(params decimal[] q) => q.Select((v, i) => new MeituanDishStockService.PlaceQty { place_id = ids[i], qty = v }).ToList();
        Task<MeituanDishStockService.SaveDraftResponse> Draft(string time, int sheet, int staff, params MeituanDishStockService.SaveDraftItemInput[] items) =>
            svc.SaveDraftAsync(staff, new() { stocktake_date = "2026-12-21", stocktake_id = sheet, categories = "饮料", items = items.ToList() }, At(time));
        MeituanDishStockService.SaveDraftItemInput In(string code, double? age, params decimal[] q) => new() { dish_code = code, dish_tag = "", category_name = code == "C" ? "酒水" : "饮料", qtys = Q(q), age_seconds = age };
        Task<MeituanDishStockService.DishStockSnapshotResponse> Snap(string time, int? sheet = null, int staff = 1, bool open = false) =>
            svc.GetSnapshotAsync(day, categoriesCsv: "全部", stocktakeId: sheet, nowOverride: At(time), rangeStart: day, draftStaffId: staff, openDraft: open);
        string Rows(IEnumerable<MeituanDishStockService.DishStockSnapshotItem> items) => string.Join(" ", items.OrderBy(x => x.dish_code)
            .Select(x => $"{x.dish_code}:卖{x.sale_qty:0.#}剩{x.theoretical_qty:0.#}{(x.count_time == null ? "" : "@" + x.count_time[11..16])}"));

        // 没网晚传了 60 秒，盘点时间仍是填的那一刻
        var first = await Draft("12:06:00", 0, 1, In("A", 60, 7, 3));
        Assert.Equal(("A:卖0剩10@12:05", "2026-12-21 12:05:00"), (Rows(first.items), first.draft!.as_of_time));
        // 13:00 回来：A 停在 12:05，没盘的 B 是现在的
        db.ChangeTracker.Clear();
        var back = await Snap("13:00:00", open: true);
        Assert.Equal(("A:卖0剩10@12:05 B:卖2剩6", "饮料"), (Rows(back.items), back.categories));
        Assert.Equal("7+3", string.Join("+", back.draft!.items.Single().qtys.Select(x => $"{x.qty:0.#}")));
        // 只点「无误」、数没变，盘点时间不动；重新填了数就改成现在的
        var a = In("A", null, 7, 3); a.confirmed = true;
        Assert.Equal("A:卖0剩10@12:05 B:卖2剩6@13:00 C:卖0剩6@13:00", Rows((await Draft("13:00:00", 0, 1, a, In("B", 0, 5), In("C", 0, 6))).items));
        // 各看各的
        Assert.Null((await Snap("13:00:00", staff: 2)).draft);
        await Draft("13:00:00", 0, 2, In("B", 0, 1));
        Assert.Equal(3, (await Snap("13:01:00")).draft!.items.Count);
        Assert.Equal("A:卖1剩9@13:01", Rows((await Draft("13:01:00", 0, 3, In("A", 0, 9))).items));
        // 草稿不影响库存
        Assert.Equal("A:卖1剩9 B:卖2剩6 C:卖0剩6", Rows((await Snap("13:01:00", staff: 9)).items));

        // 只保存饮料：每个商品记自己的盘点时间，A 之后卖的 1 从盘到的数里再扣；酒水草稿接着记在这张单下
        MeituanDishStockService.SaveStocktakeLineInput Line(string code, decimal theo, string time, params decimal[] q) => new() { dish_code = code, dish_name = code, category_name = "饮料", theoretical_qty = theo, count_time = "2026-12-21 " + time, places = Q(q) };
        db.ChangeTracker.Clear();
        var saved = await svc.SaveStocktakeAsync(1, "店员", new() { stocktake_date = "2026-12-21", as_of_time = "2026-12-21 12:05:00", categories = "饮料", draft_stocktake_id = 0,
            lines = new() { Line("A", 10, "12:05:00", 7, 3), Line("B", 6, "13:00:00", 5, 0) } });
        Assert.Equal((2, 1), (saved.total_items, saved.diff_items));
        db.ChangeTracker.Clear();
        var after = await Snap("14:00:00", staff: 9);
        Assert.Equal("A:卖1剩9 B:卖2剩5 C:卖0剩6", Rows(after.items));
        Assert.Equal(new decimal[] { 6, 3 }, after.items.Single(x => x.dish_code == "A").place_qtys!);
        Assert.Equal((0m, -1m), (after.items.Single(x => x.dish_code == "A").adjust_qty, after.items.Single(x => x.dish_code == "B").adjust_qty));
        // 重新进来接着这张单盘酒水；看这张单时每个商品停在各自盘点的时刻
        var again = await Snap("14:00:00", open: true);
        Assert.Equal((saved.id, "C"), (again.selected_stocktake!.id, again.draft!.items.Single().dish_code));
        Assert.Equal("A:卖0剩10@12:05 B:卖2剩6@13:00 C:卖0剩6@13:00", Rows((await Snap("14:00:00", saved.id)).items));
        Assert.Equal("12:05:00", (await svc.GetDishHistoryAsync("A", days: 0)).events.Single(e => e.event_type == "stocktake").event_time[11..]);
        // 清空、以前日期的不再恢复
        await svc.SaveDraftAsync(1, new() { stocktake_date = "2026-12-21", stocktake_id = saved.id, clear = true }, At("14:00:00"));
        Assert.Equal(0, db.meituanDishStocktakeDraft.Count(x => x.staff_id == 1));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.SaveDraftAsync(2, new() { stocktake_date = "2026-12-21", items = new() { In("B", 0, 2) } }, day.AddDays(1).AddHours(7)));
        await svc.SaveDraftAsync(2, new() { stocktake_date = "2026-12-22", items = new() { In("B", 0, 2) } }, day.AddDays(1).AddHours(7));
        Assert.Equal(1, db.meituanDishStocktakeDraft.Count(x => x.staff_id == 2));
    }

    [Fact]
    public async Task Spec_SetChangeAndClear_OnlyTouchesTheSubmittedDish()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishOutStockOp.AddRange(new[] { ("D1", ""), ("D1", "大"), ("D2", "") }.Select(d => new MeituanDishOutStockOp { dish_code = d.Item1, dish_tag = d.Item2,
            dish_name = "东方树叶", category_name = "饮料", plan_type = "按总数设置", set_qty = 10, op_time = new DateTime(2026, 12, 20, 10, 0, 0) }));
        await db.SaveChangesAsync();
        var svc = new MeituanDishStockService(db);
        Task Save(string code, int? ml, int? perCase, string? tag = null) => svc.SaveSpecAsync(1, "店长", new() { dish_code = code, dish_tag = tag, bottle_ml = ml, bottles_per_case = perCase });
        async Task<string> Specs() => string.Join(" ", (await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: new DateTime(2026, 12, 21, 21, 0, 0)))
            .items.OrderBy(x => x.dish_code).ThenBy(x => x.dish_tag).Select(x => $"{x.bottle_ml?.ToString() ?? "-"}/{x.bottles_per_case?.ToString() ?? "-"}"));

        Assert.Equal("-/- -/- -/-", await Specs());
        await Save("D1", 500, 15);
        await Save("D2", null, 24);
        Assert.Equal("500/15 -/- -/24", await Specs());
        await Save("D1", 900, 12, "大");
        await Save("D1", 550, null);
        Assert.Equal("550/- 900/12 -/24", await Specs());
        await Save("D2", null, null);
        await Save("D2", null, null); // 本来就没有，再清一次也不报错
        Assert.Equal("550/- 900/12 -/-", await Specs());
        Assert.Equal(2, await db.meituanDishSpec.CountAsync());
        foreach (var (code, ml, n) in new (string, int?, int?)[] { ("D1", 0, 1), ("D1", 100000, 1), ("D1", 500, 0), ("D1", 500, 10000), (" ", 500, 1) })
            await Assert.ThrowsAsync<ArgumentException>(() => Save(code, ml, n));
        Assert.Equal("550/- 900/12 -/-", await Specs());
    }

    [Fact]
    public async Task ShortNames_SetChangeAndClear_OnlyTouchSubmittedDishes()
    {
        var (db, conn) = CreateDb();
        await using var _ = conn;
        db.meituanDishOutStockOp.AddRange(
            new MeituanDishOutStockOp { dish_code = "D1", dish_name = "【山姆】100%NFC原榨金奇异果汁", dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 10, op_time = new DateTime(2026, 12, 20, 10, 0, 0) },
            new MeituanDishOutStockOp { dish_code = "D2", dish_name = "雪碧", dish_tag = "", category_name = "饮料", plan_type = "按总数设置", set_qty = 8, op_time = new DateTime(2026, 12, 20, 10, 0, 0) });
        await db.SaveChangesAsync();
        var svc = new MeituanDishStockService(db);
        Task<int> Save(params (string Code, string? Name)[] names) => svc.SaveShortNamesAsync(1, "店长", new MeituanDishStockService.SaveDishShortNameRequest
        {
            items = names.Select(n => new MeituanDishStockService.SaveDishShortNameItem { dish_code = n.Code, short_name = n.Name }).ToList()
        });
        async Task<string> Names() => string.Join(",", (await svc.GetSnapshotAsync(new DateTime(2026, 12, 21), nowOverride: new DateTime(2026, 12, 21, 21, 0, 0)))
            .items.OrderBy(x => x.dish_code).Select(x => x.short_name ?? "-"));

        Assert.Equal("-,-", await Names());
        await Save(("D1", " 奇异果汁 "), ("D2", "雪"));
        Assert.Equal("奇异果汁,雪", await Names());
        await Save(("D1", "奇异果"));
        Assert.Equal("奇异果,雪", await Names());
        await Save(("D2", "  "));
        Assert.Equal("奇异果,-", await Names());
        Assert.Equal(1, await db.meituanDishShortName.CountAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => Save(("D1", new string('长', 21))));
        await Assert.ThrowsAsync<ArgumentException>(() => Save());
    }
}
