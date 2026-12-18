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
}
