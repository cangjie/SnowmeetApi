using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;
using Svc = SnowmeetApi.Services.Fnb.MeituanDishStockService;

namespace SnowmeetApi.Tests;

public class MeituanDishExpiryTests
{
    static readonly DateTime Day = new(2026, 12, 28);
    static DateTime At(string time) => Day.Add(TimeSpan.Parse(time));
    static string OpKey(string time) => "op:" + At(time).ToString("yyyy-MM-dd HH:mm:ss.fff");

    static async Task<(ApplicationDBContext db, SqliteConnection conn, Svc svc)> Create(bool on = true)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(conn).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, conn, new Svc(db) { ExpiryEnabled = () => on });
    }

    static MeituanDishOutStockOp Set(string time, decimal? qty, string code = "D1", string plan = "按总数设置") => new()
    {
        dish_code = code, dish_name = "可口可乐", dish_tag = "", category_name = "饮料", plan_type = plan, set_qty = qty, op_time = At(time), captured_at = At(time)
    };

    static MeituanDishOutStockDelta Sell(string time, decimal sold, decimal ret = 0, string code = "D1") => new()
    {
        dish_code = code, dish_name = "可口可乐", dish_tag = "", category_name = "饮料", deduct_qty = sold, return_qty = ret,
        window_start = At(time), window_end = At(time).AddMinutes(1)
    };

    static MeituanDishStocktake Count(string time, decimal qty, string code = "D1") => new()
    {
        stocktake_date = Day, as_of_time = At(time), categories = "全部", staff_name = "店长",
        lines = new List<MeituanDishStocktakeLine> { new() { dish_code = code, dish_name = "可口可乐", dish_tag = "", category_name = "饮料", actual_qty = qty } }
    };

    static Svc.SaveDishBatchItem Loose(int qty, string expire) => new() { loose_qty = qty, expire_date = expire };

    static Task Save(Svc svc, string? key, string now, params Svc.SaveDishBatchItem[] items) =>
        svc.SaveBatchesAsync(1, "店员", new() { dish_code = "D1", source_key = key, items = items.ToList() }, At(now));

    // 直接写一条登记，不经过保存时的数量限制：之后补到的美团记录会让入库数变，登记的就可能对不上
    static async Task Put(ApplicationDBContext db, string key, decimal qty, string expire)
    {
        foreach (var old in await db.meituanDishBatch.AsTracking().Where(x => x.source_key == key).ToListAsync()) old.valid = 0;
        db.Add(new MeituanDishBatch { dish_code = "D1", source_key = key, loose_qty = (int)qty, qty = qty, expire_date = DateTime.Parse(expire), create_date = At("06:00") });
        await db.SaveChangesAsync();
    }

    static string Text(Svc.DishExpiryView v) => string.Join(" ", v.lots.Select(x => $"{x.expire_date[2..]}={x.qty:0.###}").Append($"未知={v.unknown_qty:0.###}"));

    // 返回各到期日的剩余，顺便核对合计一定等于结余、列表和明细一致
    static async Task<string> Left(Svc svc, string at)
    {
        var d = await svc.GetDishExpiryAsync("D1", "", nowOverride: At(at));
        Assert.Equal(d.stock, d.lots.Sum(x => x.qty) + d.unknown_qty);
        var item = (await svc.GetSnapshotAsync(Day, nowOverride: At(at), rangeStart: Day, categoriesCsv: "全部")).items.Single(x => x.dish_code == "D1");
        Assert.Equal(item.theoretical_qty, d.stock);
        Assert.Equal(Text(item.expiry!), Text(d));
        return Text(d);
    }

    [Fact]
    public async Task PlanExample_SellsEarliestExpiryFirst_AtAnyTime()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 20), Set("16:00", 128), Sell("17:00", 5), Sell("18:00", 30));
        await db.SaveChangesAsync();
        await Save(svc, OpKey("08:00"), "09:00", Loose(20, "2027-03-01"));
        await Save(svc, OpKey("16:00"), "19:00", Loose(48, "2027-05-20"), Loose(60, "2027-06-10")); // 卖完才登记，也从入库时算起

        Assert.Equal("27-03-01=20 未知=0", await Left(svc, "15:00"));
        Assert.Equal("27-03-01=20 27-05-20=48 27-06-10=60 未知=0", await Left(svc, "16:30"));
        Assert.Equal("27-03-01=15 27-05-20=48 27-06-10=60 未知=0", await Left(svc, "17:30"));
        Assert.Equal("27-05-20=33 27-06-10=60 未知=0", await Left(svc, "20:00"));
        // 指定过去的时刻和当时看到的一样
        Assert.Equal("27-03-01=15 27-05-20=48 27-06-10=60 未知=0", Text(await svc.GetDishExpiryAsync("D1", "", At("17:30"), At("20:00"))));
    }

    [Fact]
    public async Task ReturnsLossesGainsAndLowering_FollowTheRules()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 10), Set("09:00", 30), Sell("10:00", 12), Sell("11:00", 0, 3), Count("12:00", 17), Count("13:00", 22), Set("14:00", 20), Set("14:10", null, plan: "取消-按总数设置"),
            Sell("14:20", 4), Set("14:30", 20), Sell("15:00", 1, 1));
        await db.SaveChangesAsync();
        await Save(svc, OpKey("08:00"), "08:10", Loose(10, "2027-03-01"));
        await Save(svc, OpKey("09:00"), "09:10", Loose(20, "2027-05-20"));

        Assert.Equal("27-05-20=18 未知=0", await Left(svc, "10:30"));
        Assert.Equal("27-03-01=1 27-05-20=20 未知=0", await Left(svc, "11:30")); // 退 3：最近卖的 2 瓶是 05-20，再上一瓶是 03-01
        Assert.Equal("27-05-20=17 未知=0", await Left(svc, "12:30"));            // 盘少 4
        Assert.Equal("27-05-20=17 未知=5", await Left(svc, "13:30"));            // 盘多 5
        Assert.Equal("27-05-20=17 未知=3", await Left(svc, "14:05"));            // 总数调低 2，先扣未知的
        Assert.Equal("27-05-20=17 未知=3", await Left(svc, "15:30"));            // 取消设置期间不算；一卖一退不变
    }

    [Fact]
    public async Task OversoldAndMismatchedQuantity_StillAddUp()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 3), Sell("09:00", 5), Set("10:00", 40), Sell("11:00", 1));
        await db.SaveChangesAsync();
        Assert.Equal("未知=-2", await Left(svc, "09:30"));
        // 入库 42，只登记了 30：其余 12 里有 2 补了卖超的
        await Put(db, OpKey("10:00"), 30, "2027-05-20");
        Assert.Equal("27-05-20=30 未知=10", await Left(svc, "10:30"));
        Assert.Equal("27-05-20=30 未知=9", await Left(svc, "11:30"));
        // 登记的比入库多，合计仍然是 40
        await Put(db, OpKey("10:00"), 50, "2027-05-20");
        Assert.Equal("27-05-20=40 未知=0", await Left(svc, "10:30"));
        // 清掉登记
        await Save(svc, OpKey("10:00"), "10:25");
        Assert.Equal("未知=40", await Left(svc, "10:30"));
        Assert.Equal(2, await db.meituanDishBatch.CountAsync(x => x.valid == 0)); // 改过的留有记录
    }

    [Fact]
    public async Task Inbound_TotalMustEqualInboundQty_AndCanBeIgnored()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 10), Set("16:00", 100));
        await db.SaveChangesAsync();
        foreach (var qty in new[] { 89, 91 })
            Assert.Contains("入库 90", (await Assert.ThrowsAsync<ArgumentException>(() => Save(svc, OpKey("16:00"), "17:00", Loose(50, "2027-05-20"), Loose(qty - 50, "2027-06-10")))).Message);
        Assert.Equal("未知=100", await Left(svc, "17:00"));

        await svc.SaveBatchesAsync(1, "店员", new() { dish_code = "D1", source_key = OpKey("16:00"), ignored = true }, At("17:00"));
        var d = await svc.GetDishExpiryAsync("D1", "", nowOverride: At("17:10"));
        Assert.True(d.inbounds[0].ignored);
        Assert.Equal((90m, "未知=100"), (d.inbounds[0].qty, Text(d)));

        await Save(svc, OpKey("16:00"), "17:20", Loose(50, "2027-05-20"), Loose(40, "2027-06-10")); // 说错了，其实是进货
        Assert.Equal("27-05-20=50 27-06-10=40 未知=10", await Left(svc, "17:30"));
        Assert.False((await svc.GetDishExpiryAsync("D1", "", nowOverride: At("17:30"))).inbounds[0].ignored);
    }

    [Fact]
    public async Task Inbound_PacksAndSupplier_WithoutExpiry_AndConfirmedMismatch()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 10), Set("16:00", 128), Set("17:00", 120), Set("10:00", 24, "D2"));
        await db.SaveChangesAsync();
        Task Register(string? supplier, Svc.SaveDishBatchItem[] items, bool allow = false, string code = "D1", string time = "16:00", bool ignored = false) =>
            svc.SaveBatchesAsync(1, "店员", new() { dish_code = code, source_key = OpKey(time), supplier = supplier, allow_mismatch = allow, ignored = ignored, items = items.ToList() }, At("18:00"));
        Task<Svc.DishExpiryDetail> Detail(string code = "D1") => svc.GetDishExpiryAsync(code, "", nowOverride: At("18:30"));
        async Task<string> Marks() => string.Join(" ", (await svc.GetSnapshotAsync(Day, nowOverride: At("18:30"), rangeStart: Day, categoriesCsv: "全部")).items
            .Single(x => x.dish_code == "D1").inbounds!.Select(x => $"{x.source_key[14..19]}={x.registered}"));
        static Svc.SaveDishBatchItem NoDate(int packs, int units, int loose = 0) => new() { pack_count = packs, units_per_pack = units, loose_qty = loose };

        // 调低的那次不算入库
        Assert.Equal("08:00=False 16:00=False", await Marks());
        // 系统算出来入库 118，实际进了 5 件 120：不确认不给存，确认了照实存，库存不变
        await Fails("入库 118，登记的合计是 120", () => Register("老王商贸", new[] { NoDate(5, 24) }));
        Assert.Empty((await Detail()).suppliers);
        await Register(" 老王商贸 ", new[] { NoDate(5, 24) }, allow: true);
        Assert.Equal("未知=120", await Left(svc, "18:30"));
        Assert.Equal("08:00=False 16:00=True", await Marks());
        var d = await Detail();
        var row = Assert.Single(d.inbounds[0].batches);
        Assert.Equal((118m, "老王商贸", 5, 24, 120m, ""), (d.inbounds[0].qty, d.inbounds[0].supplier, row.pack_count, row.units_per_pack!.Value, row.qty, row.expire_date));
        Assert.Equal("老王商贸", d.last_supplier);

        // 一部分填了到期日；旧小程序不传供应商，原来的留着
        await Register(null, new[] { Packs(2, 24, 0, "2027-06-01"), NoDate(2, 24, 22) });
        Assert.Equal("27-06-01=48 未知=72", await Left(svc, "18:30"));
        Assert.Equal("老王商贸", (await Detail()).inbounds[0].supplier);

        // 同分类的商品共用名单，同名不重复；最近用过的在前；去掉后以前登记的照常显示，再用又回来
        await Register("老李", new[] { NoDate(1, 24) }, code: "D2", time: "10:00");
        Assert.Equal(new[] { "老李", "老王商贸" }, (await Detail()).suppliers);
        await svc.RemoveSupplierAsync("饮料", "老王商贸");
        d = await Detail();
        Assert.Equal(("老李", null, "老王商贸"), (Assert.Single(d.suppliers), d.last_supplier, d.inbounds[0].supplier));
        await Register("老王商贸", new[] { NoDate(4, 24, 22) });
        Assert.Equal(new[] { "老王商贸", "老李" }, (await Detail()).suppliers);
        Assert.Equal(2, await db.meituanDishSupplier.CountAsync());

        // 酒水的名单和饮料分开：互相看不到，同名各算各的，去掉一边不影响另一边
        var beer = Set("11:00", 24, "D3");
        beer.category_name = "酒水";
        db.Add(beer);
        await db.SaveChangesAsync();
        Assert.Equal((0, "酒水"), ((await Detail("D3")).suppliers.Count, (await Detail("D3")).category_name));
        await Register("老李", new[] { NoDate(1, 24) }, code: "D3", time: "11:00");
        Assert.Equal(new[] { "老李" }, (await Detail("D3")).suppliers);
        await svc.RemoveSupplierAsync("酒水", "老李");
        Assert.Empty((await Detail("D3")).suppliers);
        Assert.Equal(new[] { "老王商贸", "老李" }, (await Detail()).suppliers);

        // 不选供应商、不是进货
        await Register("", new[] { NoDate(4, 24, 22) });
        Assert.Null((await Detail()).inbounds[0].supplier);
        await Register(null, Array.Empty<Svc.SaveDishBatchItem>(), ignored: true);
        d = await Detail();
        Assert.Equal((true, 0), (d.inbounds[0].ignored, d.inbounds[0].batches.Count));
        Assert.Equal("08:00=False 16:00=True", await Marks());
        await Fails("最多 30 个字", () => Register(new string('长', 31), new[] { NoDate(4, 24, 22) }));
    }

    [Fact]
    public async Task Fix_RegistersExistingStock_ButNoMoreThanUnknown()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Count("08:00", 20), Sell("09:00", 4), Sell("12:00", 6));
        await db.SaveChangesAsync();
        await Save(svc, null, "10:00", Loose(10, "2027-03-01"));
        Assert.Equal("27-03-01=10 未知=6", await Left(svc, "11:00"));
        Assert.Equal("27-03-01=10 未知=0", await Left(svc, "12:30"));
        Assert.Contains("只有 0", (await Assert.ThrowsAsync<ArgumentException>(() => Save(svc, null, "13:00", Loose(1, "2027-04-01")))).Message);
        // 改补登的数量：按当时的 16 算；补登前的时刻不受影响
        var key = (await svc.GetDishExpiryAsync("D1", "", nowOverride: At("13:00"))).inbounds.Single(x => x.kind == "fix").source_key;
        await Save(svc, key, "13:10", Loose(16, "2027-03-01"));
        await Assert.ThrowsAsync<ArgumentException>(() => Save(svc, key, "13:10", Loose(17, "2027-03-01")));
        Assert.Equal("27-03-01=10 未知=0", await Left(svc, "13:30"));
        Assert.Equal("未知=16", await Left(svc, "09:30"));
        // 之后又补登记了那次盘点的到期日，补登的不会重复算
        await Save(svc, "count:1", "13:40", Loose(20, "2027-02-01"));
        Assert.Equal("27-02-01=10 未知=0", await Left(svc, "13:50"));
        // 盘点单删了，登记的不丢，按登记时刻当补登算
        db.Add(Set("07:00", 20));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("delete from meituan_dish_stocktake_line; delete from meituan_dish_stocktake;");
        Assert.Equal(10m, (await svc.GetDishExpiryAsync("D1", "", nowOverride: At("14:00"))).stock);
        Assert.Equal("27-03-01=10 未知=0", await Left(svc, "14:00"));
    }

    static Svc.SaveDishBatchItem Packs(int packs, int units, int loose, string expire) => new() { pack_count = packs, units_per_pack = units, loose_qty = loose, expire_date = expire };

    static Task SaveSettings(Svc svc, string? shortName, string? product, int? ml, int[] sizes, string code = "D1") =>
        svc.SaveSettingsAsync(1, "店员", new() { dish_code = code, short_name = shortName, product_name = product, bottle_ml = ml, pack_sizes = sizes.ToList() });

    static async Task Fails(string message, Func<Task> act) => Assert.Contains(message, (await Assert.ThrowsAsync<ArgumentException>(act)).Message);

    static async Task<string> Settings(Svc svc, string code = "D1")
    {
        var x = (await svc.GetSnapshotAsync(Day, nowOverride: At("20:00"), categoriesCsv: "全部")).items.Single(x => x.dish_code == code);
        return $"{x.short_name ?? "-"} {x.product_name ?? "-"} {x.bottle_ml?.ToString() ?? "-"} {string.Join("/", x.pack_sizes)}";
    }

    [Fact]
    public async Task Inbound_MixedPackSizes_CountedInBottles()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 60), Set("16:00", 121));
        await db.SaveChangesAsync();
        await SaveSettings(svc, null, "可口可乐", 330, new[] { 24, 12 });
        Assert.Equal(new[] { 12, 24 }, (await svc.GetDishExpiryAsync("D1", "", nowOverride: At("17:00"))).pack_sizes);

        string k1 = OpKey("08:00"), k2 = OpKey("16:00");
        await Fails("入库 60，登记的合计是 48", () => Save(svc, k1, "17:00", Packs(2, 24, 0, "2027-06-01")));
        await Save(svc, k1, "17:00", Packs(2, 24, 0, "2027-06-01"), Packs(1, 12, 0, "2027-05-01"));
        await Save(svc, k2, "17:00", Packs(2, 24, 0, "2027-06-01"), Packs(1, 12, 1, "2027-05-01"));
        Assert.Equal("27-05-01=25 27-06-01=96 未知=0", await Left(svc, "17:30"));

        // 当场填的 15 能存，还加进商品设置
        await Save(svc, k1, "17:10", Packs(4, 15, 0, "2027-06-01"));
        Assert.Equal("- 可口可乐 330 12/15/24", await Settings(svc));
        // 去掉 24：以前登记的、推算的都不变；改原来那次入库也不会把 24 又加回来
        string before = await Left(svc, "17:30");
        await SaveSettings(svc, null, "可口可乐", 330, new[] { 12, 15 });
        Assert.Equal(before, await Left(svc, "17:30"));
        await Save(svc, k2, "17:20", Packs(2, 24, 0, "2027-06-02"), Packs(1, 12, 1, "2027-05-01"));
        Assert.Equal("- 可口可乐 330 12/15", await Settings(svc));
        var rows = (await svc.GetDishExpiryAsync("D1", "", nowOverride: At("17:30"))).inbounds[0].batches;
        Assert.Equal(new[] { "1×12+1", "2×24+0" }, rows.Select(x => $"{x.pack_count}×{x.units_per_pack}+{x.loose_qty}"));
        // 去掉以后能再加回来
        await SaveSettings(svc, null, "可口可乐", 330, new[] { 12, 15, 24 });
        Assert.Equal("- 可口可乐 330 12/15/24", await Settings(svc));
        Assert.Equal(4, await db.meituanDishProduct.CountAsync());
        // 新小程序的商品设置不传每件数量：别的全清空也不动它
        await svc.SaveSettingsAsync(1, "店员", new() { dish_code = "D1" });
        Assert.Equal("- - - 12/15/24", await Settings(svc));
        await svc.SaveSettingsAsync(1, "店员", new() { dish_code = "D1", product_name = "可口可乐", bottle_ml = 330 });
        Assert.Equal("- 可口可乐 330 12/15/24", await Settings(svc));
        Assert.Equal(4, await db.meituanDishProduct.CountAsync());
        // 入库登记里长按去掉：只去掉这一种，登记过的不变；全去掉后旧小程序那份也没有了；没有的不报错
        before = await Left(svc, "17:30");
        foreach (int n in new[] { 12, 99 }) await svc.RemovePackSizeAsync(1, "店员", "D1", "", n);
        Assert.Equal("- 可口可乐 330 15/24", await Settings(svc));
        Assert.Equal(15, (await db.meituanDishSpec.SingleAsync()).bottles_per_case);
        foreach (int n in new[] { 15, 24 }) await svc.RemovePackSizeAsync(1, "店员", "D1", "", n);
        Assert.Equal("- 可口可乐 330 ", await Settings(svc));
        Assert.Equal(before, await Left(svc, "17:30"));

        // 生产日期加保质期；各种填错的都不会存进去
        await Save(svc, k2, "17:30", new Svc.SaveDishBatchItem { pack_count = 4, units_per_pack = 15, loose_qty = 1, production_date = "2026-05-31", shelf_months = 9 });
        await Fails("到期日", () => Save(svc, null, "17:00", new Svc.SaveDishBatchItem { loose_qty = 1 }));
        await Fails("保质期", () => Save(svc, k2, "17:00", new Svc.SaveDishBatchItem { loose_qty = 1, production_date = "2026-12-01" }));
        await Fails("晚于今天", () => Save(svc, k2, "17:00", new Svc.SaveDishBatchItem { loose_qty = 1, production_date = "2026-12-29", shelf_months = 6 }));
        await Fails("填数量", () => Save(svc, k2, "17:00", new Svc.SaveDishBatchItem { expire_date = "2027-06-10" }));
        await Fails("每件多少瓶", () => Save(svc, k2, "17:00", new Svc.SaveDishBatchItem { pack_count = 1, expire_date = "2027-06-10" }));
        await Fails("每件多少瓶", () => Save(svc, k2, "17:00", Packs(1, 10000, 0, "2027-06-10")));
        await Fails("找不到这次入库", () => Save(svc, OpKey("12:00"), "17:00", Loose(1, "2027-06-10")));
        Assert.Equal("27-02-28=61 27-06-01=60 未知=0", await Left(svc, "17:40"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settings_SavedTogether_WhateverTheSwitch(bool on)
    {
        var (db, conn, svc) = await Create(on);
        await using var _ = conn;
        var other = Set("08:00", 5, "D2");
        other.dish_name = "可口可乐350";
        db.AddRange(Set("08:00", 24), other, Sell("09:00", 3), Count("10:00", 20));
        await db.SaveChangesAsync();
        async Task<string> Numbers() => string.Join("|", (await svc.GetSnapshotAsync(Day, nowOverride: At("20:00"), rangeStart: Day, categoriesCsv: "全部")).items
            .OrderBy(x => x.dish_code).Select(x => $"{x.theoretical_qty} {x.opening_qty} {x.stock_in_qty} {x.sale_qty} {x.adjust_qty}"));
        string numbers = await Numbers();

        await SaveSettings(svc, " 摩登罐 ", " 可口可乐 ", 300, new[] { 24, 12 });
        await SaveSettings(svc, "易拉罐", "可口可乐", 350, new[] { 15 }, "D2");
        Assert.Equal("摩登罐 可口可乐 300 12/24", await Settings(svc));
        Assert.Equal("易拉罐 可口可乐 350 15", await Settings(svc, "D2"));
        Assert.Equal(new[] { "可口可乐" }, (await svc.GetSnapshotAsync(Day, nowOverride: At("20:00"))).product_names);
        Assert.Equal(numbers, await Numbers()); // 盘点、差异、库存推算都不变

        // 有一项不对，四项都不改
        await Fails("已经给「可口可乐350」用了", () => SaveSettings(svc, "易拉罐", "别的", 1, new[] { 1 }));
        await Fails("12 重复", () => SaveSettings(svc, "新", "别的", 1, new[] { 12, 24, 12 }));
        await Fails("每件数量", () => SaveSettings(svc, "新", "别的", 1, new[] { 0 }));
        await Fails("规格", () => SaveSettings(svc, "新", "别的", 100000, new[] { 1 }));
        await Fails("商品名", () => SaveSettings(svc, "新", new string('长', 31), 1, new[] { 1 }));
        await Fails("简称", () => SaveSettings(svc, new string('长', 21), "别的", 1, new[] { 1 }));
        Assert.Equal("摩登罐 可口可乐 300 12/24", await Settings(svc));

        db.Add(new MeituanDishStocktakeDiff { stocktake = new() { stocktake_date = Day, as_of_time = At("17:00"), categories = "全部", staff_name = "店长" }, stocktake_date = Day, as_of_time = At("17:00"), dish_code = "D1", dish_name = "可口可乐", dish_tag = "", valid = 1 });
        await db.SaveChangesAsync();
        var diff = (await svc.GetStocktakeDiffsAsync(Day, Day)).Single();
        Assert.Equal(("可口可乐", 300), (diff.product_name, diff.bottle_ml!.Value));

        await SaveSettings(svc, "", "", null, Array.Empty<int>());
        Assert.Equal("- - - ", await Settings(svc));
        Assert.Equal(1, await db.meituanDishSpec.CountAsync());
        Assert.Equal(2, await db.meituanDishProduct.CountAsync(x => x.valid == 0)); // 去掉的不删行
    }

    [Fact]
    public async Task OldClientSpec_NeverClearsProductName()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.Add(Set("08:00", 24));
        await db.SaveChangesAsync();
        Task Old(int? ml, int? perCase) => svc.SaveSpecAsync(1, "店员", new() { dish_code = "D1", bottle_ml = ml, bottles_per_case = perCase });
        await Old(330, 15);
        Assert.Equal("- - 330 15", await Settings(svc)); // 旧小程序设的，新的也看得到
        await SaveSettings(svc, "可乐", "可口可乐", 330, new[] { 24 });
        Assert.Equal("可乐 可口可乐 330 24", await Settings(svc));
        await Old(null, null);
        Assert.Equal("可乐 可口可乐 - 24", await Settings(svc));
        await Old(500, null);
        Assert.Equal("可乐 可口可乐 500 24", await Settings(svc));
    }

    [Fact]
    public async Task ShortNames_CannotRepeat_ButCanSwap()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 24), Set("08:00", 5, "D2"));
        await db.SaveChangesAsync();
        Task Names(params (string Code, string Name)[] xs) => svc.SaveShortNamesAsync(1, "店长", new() { items = xs.Select(x => new Svc.SaveDishShortNameItem { dish_code = x.Code, short_name = x.Name }).ToList() });
        async Task<string> All() => string.Join(" ", (await db.meituanDishShortName.OrderBy(x => x.dish_code).ToListAsync()).Select(x => x.short_name));
        await Names(("D1", "Cola"), ("D2", "罐"));
        await Fails("简称「cola」", () => Names(("D2", "cola")));
        await Fails("简称「新」", () => Names(("D1", "新"), ("D2", "新")));
        Assert.Equal("Cola 罐", await All());
        await Names(("D1", "罐"), ("D2", "Cola"));
        Assert.Equal("罐 Cola", await All());
        await Names(("D1", ""), ("D2", "罐"));
        Assert.Equal("罐", await All());
    }

    [Fact]
    public async Task RandomTimelines_AlwaysAddUpToStock()
    {
        for (int seed = 0; seed < 25; seed++)
        {
            var (db, conn, svc) = await Create();
            await using var _ = conn;
            var rnd = new Random(seed);
            var keys = new List<string>();
            for (int m = 0; m < 40; m++)
            {
                string t = $"{7 + m / 6:00}:{m % 6 * 10:00}";
                switch (rnd.Next(6))
                {
                    case 0: db.Add(Set(t, rnd.Next(0, 80))); keys.Add(OpKey(t)); break;
                    case 1: db.Add(Set(t, null, plan: "取消-按总数设置")); break;
                    case 2: db.Add(Count(t, rnd.Next(0, 60))); break;
                    default: db.Add(Sell(t, rnd.Next(0, 12), rnd.Next(0, 4))); break;
                }
            }
            await db.SaveChangesAsync();
            foreach (var key in keys) await Put(db, key, rnd.Next(1, 70), $"2027-0{rnd.Next(1, 9)}-01"); // 调低总数的不是入库，也一起放进去
            try { await Save(svc, null, "11:05", Loose(rnd.Next(1, 20), "2027-09-01")); }
            catch (ArgumentException ex) { Assert.Contains("到期日未知的只有", ex.Message); }
            foreach (var at in new[] { "09:05", "11:06", "12:35", "16:00" })
            {
                var d = await svc.GetDishExpiryAsync("D1", "", nowOverride: At(at));
                if (d.stock == null) continue;
                await Left(svc, at);
                Assert.All(d.lots, x => Assert.True(x.qty > 0));
                Assert.True(d.unknown_qty >= 0 || d.lots.Count == 0);
            }
        }
    }

    [Fact]
    public async Task SwitchOff_SameNumbersAndNeverTouchesNewTables()
    {
        var (db, conn, svc) = await Create();
        await using var _ = conn;
        db.AddRange(Set("08:00", 20), Set("16:00", 128), Sell("17:00", 5), Count("18:00", 100), Sell("19:00", 3), Set("10:00", 9, "D2"));
        await db.SaveChangesAsync();
        await Save(svc, OpKey("16:00"), "17:00", Loose(108, "2027-05-20"));
        Task<Svc.DishStockSnapshotResponse> Snap(Svc s) => s.GetSnapshotAsync(Day, nowOverride: At("20:00"), rangeStart: Day, categoriesCsv: "全部", draftStaffId: 1);
        string Json(Svc.DishStockSnapshotResponse r)
        {
            r.expiry_on = false;
            r.items.ForEach(x => { x.expiry = null; x.inbounds = null; });
            return JsonSerializer.Serialize(r);
        }

        var on = await Snap(svc);
        Assert.True(on.expiry_on);
        Assert.All(on.items, x => Assert.NotNull(x.expiry));

        // 关掉开关，新表连建都没建：盘点页照常，数字一模一样
        await db.Database.ExecuteSqlRawAsync("alter table meituan_dish_batch rename to b2;");
        var off = new Svc(db) { ExpiryEnabled = () => false };
        var offSnap = await Snap(off);
        Assert.False(offSnap.expiry_on);
        Assert.All(offSnap.items, x => Assert.Null(x.expiry));
        Assert.Equal(Json(on), Json(offSnap));
        await off.SaveDraftAsync(1, new() { stocktake_date = "2026-12-28", items = new() { new() { dish_code = "D1", category_name = "饮料", qtys = new() { new() { place_id = 0, qty = 97 } } } } }, At("20:00"));
        await off.SaveSpecAsync(1, "店员", new() { dish_code = "D1", bottle_ml = 330 });
        foreach (var act in new Func<Task>[] { () => off.GetDishExpiryAsync("D1", ""), () => Save(off, null, "20:00", Loose(1, "2027-01-01")) })
            Assert.Contains("没有打开", (await Assert.ThrowsAsync<ArgumentException>(act)).Message);

        // 开关开着但表出了问题：按没开处理，盘点页不受影响
        Assert.False((await Snap(svc)).expiry_on);

        // 再打开，之前登记的都还在
        await db.Database.ExecuteSqlRawAsync("alter table b2 rename to meituan_dish_batch;");
        Assert.Equal("27-05-20=97 未知=0", Text((await Snap(svc)).items.Single(x => x.dish_code == "D1").expiry!));
    }
}
