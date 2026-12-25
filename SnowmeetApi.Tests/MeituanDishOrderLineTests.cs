using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanDishOrderLineTests
{
    private static long Ms(DateTime beijing) => new DateTimeOffset(beijing, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    private static string Json(params (string code, decimal qty, DateTime at, DateTime? returned)[] items) => JsonSerializer.Serialize(new
    {
        detail = new { itemList = items.Select(i => new { spuId = long.Parse(i.code), name = "菜", count = i.qty, status = i.returned == null ? 2 : 3, createdTime = Ms(i.at), modifyTime = Ms(i.returned ?? i.at) }) }
    });

    [Fact]
    public async Task Dish_history_lists_only_linked_mini_orders_and_counts_a_shared_meituan_order_once()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        conn.Open();
        var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(conn).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
        await db.Database.EnsureCreatedAsync();
        var at = DateTime.Today.AddDays(-1).AddHours(19);
        MeituanOrder Mt(string no, string json, DateTime? time = null) { var m = new MeituanOrder { order_no = no, raw_table_name = "【卡2】", order_time = time ?? at, latest_json = json }; db.meituanOrder.Add(m); return m; }
        Order Mini(string code, int valid = 1, int test = 0) { var o = new Order { code = code, valid = valid, is_test = test, shop = "x", type = "餐饮" }; db.order.Add(o); return o; }
        var shared = Mt("N1", Json(("101", 4, at, null), ("102", 1, at, null), ("101", 1, at.AddMinutes(1), at.AddMinutes(5))));
        var test = Mt("N2", Json(("101", 2, at.AddHours(1), null)));
        var invalid = Mt("N3", Json(("101", 3, at, null)));
        Mt("N4", Json(("101", 5, at, null)));                                   // 没关联
        var old = Mt("N5", Json(("101", 6, at.AddDays(-60), null)), at.AddDays(-60));
        var unlinked = Mt("N6", Json(("101", 7, at, null)));
        var a = Mini("QJ_A"); var b = Mini("QJ_B"); var t = Mini("QJ_T", test: 1); var x = Mini("QJ_X", valid: 0); var o5 = Mini("QJ_O"); var u = Mini("QJ_U");
        await db.SaveChangesAsync();
        foreach (var (m, o, active) in new[] { (shared, a, true), (shared, b, true), (test, t, true), (invalid, x, true), (old, o5, true), (unlinked, u, false) })
            db.meituanOrderLink.Add(new MeituanOrderLink { meituan_order_id = m.id, meituan_order_no = m.order_no, order_id = o.id, active = active });
        await db.SaveChangesAsync();

        var lines = (await new MeituanDishStockService(db).GetDishHistoryAsync("101", "", 30)).order_lines;
        Assert.Equal(new[] { 4m, 1m }, lines.Select(l => l.qty));
        Assert.All(lines, l => Assert.Equal(("N1", "QJ_A、QJ_B", "卡2"), (l.meituan_order_no, l.order_code, l.table_name)));
        Assert.Equal((at.ToString("yyyy-MM-dd HH:mm:ss"), null), (lines[0].item_time, lines[0].return_time));
        Assert.Equal(at.AddMinutes(5).ToString("yyyy-MM-dd HH:mm:ss"), lines[1].return_time);

        var withTest = (await new MeituanDishStockService(db).GetDishHistoryAsync("101", "", 30, includeTest: true)).order_lines;
        Assert.Equal(new[] { "N1", "N1", "N2" }, withTest.Select(l => l.meituan_order_no));
    }

    [Fact]
    public async Task Snapshot_shows_the_previous_business_day_of_the_selected_date()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(conn).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
        await db.Database.EnsureCreatedAsync();
        void Delta(string at, decimal deduct, decimal ret = 0)
        {
            var t = DateTime.Parse(at);
            db.meituanDishOutStockDelta.Add(new MeituanDishOutStockDelta { window_start = t, window_end = t.AddMinutes(5), dish_code = "D1", dish_name = "可乐", category_name = "饮料", deduct_qty = deduct, return_qty = ret, captured_at = t });
        }
        Delta("2026-12-21 05:59:59", 100);
        Delta("2026-12-21 06:00:00", 1);
        Delta("2026-12-21 20:00:00", 2, 1);
        Delta("2026-12-22 00:30:00", 4);       // 半夜卖的算前一天
        Delta("2026-12-22 19:00:00", 50);
        // 当天设过总数，不影响上一日
        db.meituanDishOutStockOp.Add(new MeituanDishOutStockOp { dish_code = "D1", dish_name = "可乐", category_name = "饮料", plan_type = "按总数设置", set_qty = 60, op_time = DateTime.Parse("2026-12-22 12:00:00"), captured_at = DateTime.Now });
        await db.SaveChangesAsync();

        var svc = new MeituanDishStockService(db);
        var today = await svc.GetSnapshotAsync(new DateTime(2026, 12, 22), nowOverride: new DateTime(2026, 12, 22, 21, 0, 0));
        Assert.Equal("2026-12-21", today.prev_date);
        var item = Assert.Single(today.items);
        Assert.Equal((7m, 1m, 50m, 10m), (item.prev_deduct_qty, item.prev_return_qty, item.deduct_qty, item.theoretical_qty));
        var next = await svc.GetSnapshotAsync(new DateTime(2026, 12, 23), nowOverride: new DateTime(2026, 12, 23, 10, 0, 0));
        Assert.Equal(("2026-12-22", 50m), (next.prev_date, next.items[0].prev_deduct_qty));
    }

    [Fact]
    public void Broken_order_json_yields_no_lines()
    {
        foreach (var bad in new[] { null, "", "{oops", "[]", "{\"detail\":null}", "{\"detail\":{\"itemList\":[null,{\"spuId\":1}]}}" })
            Assert.Empty(MeituanOrderViewService.ReadDishTimeLines(bad, "1"));
    }
}
