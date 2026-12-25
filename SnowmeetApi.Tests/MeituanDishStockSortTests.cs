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
            .UseSqlite(conn)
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
            Delta("2026-12-20 20:00:00", 3), Delta("2026-12-21 08:59:59", 1), // 算 12-20，剩 6
            Delta("2026-12-21 09:00:00", 2, 1),                                // 剩 5，再设 20：入 15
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
        Assert.Equal(("2026-12-20 09:00:00", "2026-12-22 08:59:59", false), (past.period_start, past.as_of_time, past.is_realtime));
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
        var svc = new MeituanDishStockService(db);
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
        Assert.Equal("2026-12-20 09:00:00", picked.period_start);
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
