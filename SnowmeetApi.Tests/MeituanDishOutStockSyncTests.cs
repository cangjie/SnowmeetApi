using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.Fnb;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanDishOutStockSyncTests
{
    [Fact]
    public async Task SyncBatch_InsertsUpdatesAndDeletesIdempotently()
    {
        await using var f = await CoachFixture.Create();
        var db = f.Db;
        var svc = new MeituanDishOutStockSyncService(db);

        var first = await svc.SyncBatchAsync(new MeituanDishOutStockSyncService.SyncDishOutStockRequest
        {
            stat_date = "2026-12-14",
            window_start = "2026-12-13 09:00:00",
            window_end = "2026-12-14 08:59:59",
            captured_at = "2026-12-14 09:00:10",
            items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
            {
                new()
                {
                    dish_code = "11037050172",
                    dish_name = "朝日听",
                    dish_tag = "收银点餐/店内菜品",
                    category_name = "酒水",
                    deduct_qty = 7.5m,
                    return_qty = 4m,
                    out_stock_count = 0,
                    raw_json = "{\"spuId\":\"11037050172\"}"
                },
                new()
                {
                    dish_code = "10927001562",
                    dish_name = "汤力水",
                    dish_tag = "收银点餐/店内菜品",
                    category_name = "饮料",
                    deduct_qty = 1m,
                    return_qty = 0m,
                    out_stock_count = 0
                }
            }
        });

        Assert.Equal("2026-12-14", first.stat_date);
        Assert.Equal(2, first.inserted);
        Assert.Equal(0, first.updated);
        Assert.Equal(0, first.deleted);
        Assert.Equal(2, first.total_saved);

        // Re-sync same stat_date: 1 updated, 1 deleted, 1 inserted
        var second = await svc.SyncBatchAsync(new MeituanDishOutStockSyncService.SyncDishOutStockRequest
        {
            stat_date = "2026-12-14",
            items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
            {
                new()
                {
                    dish_code = "11037050172",
                    dish_name = "朝日听",
                    dish_tag = "收银点餐/店内菜品",
                    category_name = "酒水",
                    deduct_qty = 8m,
                    return_qty = 4m,
                    out_stock_count = 1
                },
                new()
                {
                    dish_code = "10929077827",
                    dish_name = "可口可乐【零度】",
                    dish_tag = "收银点餐/店内菜品",
                    category_name = "饮料",
                    deduct_qty = 1m,
                    return_qty = 0m,
                    out_stock_count = 3
                }
            }
        });

        Assert.Equal(1, second.inserted);
        Assert.Equal(1, second.updated);
        Assert.Equal(1, second.deleted);
        Assert.Equal(2, second.total_saved);

        var rows = await db.meituanDishOutStock.OrderBy(x => x.dish_code).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("10929077827", rows[0].dish_code);
        Assert.Equal("11037050172", rows[1].dish_code);
        Assert.Equal(8m, rows[1].deduct_qty);
        Assert.Equal(1, rows[1].out_stock_count);
    }

    [Fact]
    public async Task SyncBatch_DeduplicatesSameCodeAndTag_AndAllowsEmptyClear()
    {
        await using var f = await CoachFixture.Create();
        var db = f.Db;
        var svc = new MeituanDishOutStockSyncService(db);

        var res = await svc.SyncBatchAsync(new MeituanDishOutStockSyncService.SyncDishOutStockRequest
        {
            stat_date = "2026-12-14",
            items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
            {
                new() { dish_code = "1001", dish_name = "A", dish_tag = "店内", deduct_qty = 1m },
                new() { dish_code = "1001", dish_name = "A2", dish_tag = "店内", deduct_qty = 3m },
                new() { dish_code = "", dish_name = "Ignored", dish_tag = "店内", deduct_qty = 1m }
            }
        });

        Assert.Equal(1, res.inserted);
        Assert.Equal(1, res.total_saved);
        var saved = await db.meituanDishOutStock.SingleAsync();
        Assert.Equal("A2", saved.dish_name);
        Assert.Equal(3m, saved.deduct_qty);

        var cleared = await svc.SyncBatchAsync(new MeituanDishOutStockSyncService.SyncDishOutStockRequest
        {
            stat_date = "2026-12-14",
            items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>()
        });
        Assert.Equal(1, cleared.deleted);
        Assert.Equal(0, cleared.total_saved);
        Assert.Empty(await db.meituanDishOutStock.ToListAsync());
    }

    [Fact]
    public async Task Controller_SyncDishOutStock_ChecksToken_And_DishOutStockReturnsRows()
    {
        await using var f = await CoachFixture.Create();
        var db = f.Db;
        string tmpDir = Path.Combine(Path.GetTempPath(), "mt_ctrl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string prevWorking = Util.workingPath;
        Util.workingPath = tmpDir;
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "config.meituanCollectorToken"), "secret-token-123");
            var monitor = MeituanCollectorMonitor.Create(null!);
            var trigger = new MeituanCollectorTriggerClient();
            var ctrl = new MeituanCollectorController(monitor, trigger, db)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            // Unauthorized without token
            var unauth = await ctrl.SyncDishOutStock(new MeituanDishOutStockSyncService.SyncDishOutStockRequest { stat_date = "2026-12-14" });
            Assert.IsType<UnauthorizedResult>(unauth.Result);

            // Authorized with token
            ctrl.ControllerContext.HttpContext.Request.Headers["X-Collector-Token"] = "secret-token-123";
            var ok = await ctrl.SyncDishOutStock(new MeituanDishOutStockSyncService.SyncDishOutStockRequest
            {
                stat_date = "2026-12-14",
                items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
                {
                    new() { dish_code = "11037050172", dish_name = "朝日听", dish_tag = "收银点餐/店内菜品", category_name = "酒水", deduct_qty = 7m, return_qty = 4m, out_stock_count = 0 }
                }
            });
            var okObj = Assert.IsType<OkObjectResult>(ok.Result);
            var apiRes = Assert.IsType<ApiResult<MeituanDishOutStockSyncService.SyncDishOutStockResult?>>(okObj.Value);
            Assert.Equal(0, apiRes.code);
            Assert.Equal(1, apiRes.data!.inserted);

            var queryRes = await ctrl.DishOutStock(date: "2026-12-14");
            var qObj = Assert.IsType<OkObjectResult>(queryRes.Result);
            var qApi = Assert.IsType<ApiResult<object?>>(qObj.Value);
            Assert.Equal(0, qApi.code);
            var list = Assert.IsAssignableFrom<IEnumerable<object>>(qApi.data);
            Assert.Single(list);
        }
        finally
        {
            Util.workingPath = prevWorking;
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task Snapshot_shows_the_last_query_time_even_when_nothing_was_deducted()
    {
        await using var f = await CoachFixture.Create();
        string tmpDir = Path.Combine(Path.GetTempPath(), "mt_query_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string prevWorking = Util.workingPath;
        Util.workingPath = tmpDir;
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "config.meituanCollectorToken"), "secret-token-123");
            string statePath = Path.Combine(tmpDir, "state.json");
            MeituanCollectorMonitor Monitor() => new(_ => Task.FromResult(true), () => new DateTime(2026, 12, 23, 11, 35, 0), statePath); // 北京 19:35
            MeituanCollectorController Ctrl(string token = "secret-token-123")
            {
                var ctrl = new MeituanCollectorController(Monitor(), new MeituanCollectorTriggerClient(), f.Db)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };
                ctrl.ControllerContext.HttpContext.Request.Headers["X-Collector-Token"] = token;
                return ctrl;
            }
            async Task Sync(string start, string end, decimal deduct = 0, string token = "secret-token-123")
            {
                var slice = new MeituanDishOutStockSyncService.SyncDeltaSlice { window_start = start, window_end = end };
                if (deduct > 0) slice.items.Add(new() { dish_code = "101", dish_name = "椰子水", category_name = "饮料", deduct_qty = deduct });
                await Ctrl(token).SyncDishOutStockRealtime(new() { deltas = new() { slice } });
            }
            // 每次都用新的 monitor 读，等于服务重启后也还在
            async Task<string?> Shown()
            {
                var ok = Assert.IsType<OkObjectResult>((await Ctrl().DishStockSnapshot(sessionKey: "session-7")).Result);
                return Assert.IsType<ApiResult<MeituanDishStockService.DishStockSnapshotResponse?>>(ok.Value).data!.last_sync_at;
            }

            Assert.Null(await Shown());
            await Sync("2026-12-23 19:09:14", "2026-12-23 19:15:00", deduct: 1);
            Assert.Equal("2026-12-23 19:15:00", await Shown());
            await Sync("2026-12-23 19:15:01", "2026-12-23 19:30:49");                        // 没有新扣减
            Assert.Equal("2026-12-23 19:30:49", await Shown());
            await Sync("2026-12-20 09:00:00", "2026-12-20 12:00:00", deduct: 2);             // 补查历史
            await Sync("2026-12-23 19:30:50", "2026-12-24 08:00:00");                        // 时间不对（未来）
            await Sync("2026-12-23 19:30:50", "2026-12-23 19:34:00", token: "bad");          // 未授权
            Assert.Equal("2026-12-23 19:30:49", await Shown());
        }
        finally
        {
            Util.workingPath = prevWorking;
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task RealtimeSync_And_DishStockSnapshot_CalculatesResetAndHistoryCorrectly()
    {
        await using var f = await CoachFixture.Create();
        var db = f.Db;
        var syncSvc = new MeituanDishOutStockSyncService(db);
        var stockSvc = new MeituanDishStockService(db) { AllowPastStocktake = () => true };

        var r = await syncSvc.SyncRealtimeAsync(new MeituanDishOutStockSyncService.SyncRealtimeRequest
        {
            captured_at = "2026-12-14 18:30:00",
            ops = new List<MeituanDishOutStockSyncService.SyncOpItem>
            {
                new() { op_time = "2026-12-13 10:00:00", dish_code = "D1", dish_name = "可乐", dish_tag = "店内", category_name = "饮料", unit_name = "听", plan_type = "按总数设置", set_qty = 20m },
                new() { op_time = "2026-12-14 17:00:00", dish_code = "D1", dish_name = "可乐", dish_tag = "店内", category_name = "饮料", unit_name = "听", plan_type = "按总数设置", set_qty = 24m },
                new() { op_time = "2026-12-14 11:00:00", dish_code = "D2", dish_name = "朝日听", dish_tag = "店内", category_name = "酒水", unit_name = "听", plan_type = "按总数设置", set_qty = 10m },
                new() { op_time = "2026-12-14 16:00:00", dish_code = "D2", dish_name = "朝日听", dish_tag = "店内", category_name = "酒水", unit_name = "听", plan_type = "取消-按总数设置", set_qty = null },
                new() { op_time = "2026-12-14 12:00:00", dish_code = "D3", dish_name = "烤肠", dish_tag = "店内", category_name = "烧烤", unit_name = "根", plan_type = "按总数设置", set_qty = 5m }
            },
            deltas = new List<MeituanDishOutStockSyncService.SyncDeltaSlice>
            {
                new()
                {
                    window_start = "2026-12-13 10:00:00",
                    window_end = "2026-12-14 16:59:59",
                    items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
                    {
                        new() { dish_code = "D1", dish_name = "可乐", dish_tag = "店内", category_name = "饮料", deduct_qty = 6m, return_qty = 1m }
                    }
                },
                new()
                {
                    window_start = "2026-12-14 17:00:00",
                    window_end = "2026-12-14 18:30:00",
                    is_anchor_split = true,
                    items = new List<MeituanDishOutStockSyncService.SyncDishOutStockItem>
                    {
                        new() { dish_code = "D1", dish_name = "可乐", dish_tag = "店内", category_name = "饮料", deduct_qty = 3m, return_qty = 0m }
                    }
                }
            }
        });
        Assert.Equal(5, r.ops_inserted);
        Assert.Equal(2, r.slices_processed);

        // 1. 实时（18:30）：D1 应取 17:00 锚点 24 - 3 = 21；D2 已取消总数设置（tracked=false）；D3 不在默认饮料/酒水
        var snapNow = await stockSvc.GetSnapshotAsync(
            targetDate: new DateTime(2026, 12, 14),
            nowOverride: new DateTime(2026, 12, 14, 18, 30, 0));
        Assert.True(snapNow.is_realtime);
        Assert.Equal(2, snapNow.items.Count);
        var d1 = snapNow.items.Single(x => x.dish_code == "D1");
        Assert.True(d1.tracked);
        Assert.Equal(24m, d1.anchor_qty);
        Assert.Equal(3m, d1.deduct_qty);
        Assert.Equal(21m, d1.theoretical_qty);
        var d2 = snapNow.items.Single(x => x.dish_code == "D2");
        Assert.False(d2.tracked);
        Assert.Null(d2.theoretical_qty);

        // 2. 历史时间点（12-14 15:00）：D1 应取 12-13 10:00 锚点 20 - 6 + 1 = 15；D2 尚未取消（10）
        var snap1500 = await stockSvc.GetSnapshotAsync(
            targetDate: new DateTime(2026, 12, 14),
            targetTime: new TimeSpan(15, 0, 0),
            nowOverride: new DateTime(2026, 12, 14, 18, 30, 0));
        var d1Old = snap1500.items.Single(x => x.dish_code == "D1");
        Assert.Equal(15m, d1Old.theoretical_qty);
        var d2Old = snap1500.items.Single(x => x.dish_code == "D2");
        Assert.True(d2Old.tracked);
        Assert.Equal(10m, d2Old.theoretical_qty);

        // 3. 保存盘点单并回看历史
        var saved = await stockSvc.SaveStocktakeAsync(65, "苍杰", new MeituanDishStockService.SaveStocktakeRequest
        {
            stocktake_date = "2026-12-14",
            as_of_time = "2026-12-14 18:30:00",
            categories = "饮料,酒水",
            remark = "晚班盘点",
            lines = new List<MeituanDishStockService.SaveStocktakeLineInput>
            {
                new() { dish_code = "D1", dish_name = "可乐", dish_tag = "店内", category_name = "饮料", theoretical_qty = 21m, actual_qty = 19m }
            }
        });
        Assert.Equal(1, saved.total_items);
        Assert.Equal(1, saved.diff_items);

        var history = await stockSvc.GetStocktakeHistoryAsync(new DateTime(2026, 12, 14), new DateTime(2026, 12, 14));
        Assert.Single(history);
        Assert.Equal(-2m, (await stockSvc.GetSnapshotAsync(new DateTime(2026, 12, 14), stocktakeId: saved.id)).items.Single(x => x.dish_code == "D1").saved_diff_qty);

        // 4. 单品库存变化历史（按时间倒序）
        var d1Hist = await stockSvc.GetDishHistoryAsync("D1", "店内", days: 30);
        Assert.True(d1Hist.tracked);
        Assert.Equal(19m, d1Hist.current_stock); // 盘点后从实盘数接着算
        Assert.Equal((21m, 19m, -2m), (d1Hist.events[0].stock_before, d1Hist.events[0].stock_after, d1Hist.events[0].diff_qty));
        Assert.Equal(5, d1Hist.events.Count);
        Assert.Equal("stocktake", d1Hist.events[0].event_type);
        Assert.Equal(19m, d1Hist.events[0].actual_qty);
        Assert.Equal("delta", d1Hist.events[1].event_type);
        Assert.Equal(24m, d1Hist.events[1].stock_before);
        Assert.Equal(21m, d1Hist.events[1].stock_after);
        Assert.Equal("op_set", d1Hist.events[2].event_type);
        Assert.Equal(15m, d1Hist.events[2].stock_before);
        Assert.Equal(24m, d1Hist.events[2].stock_after);

        var d2Hist = await stockSvc.GetDishHistoryAsync("D2", "店内", days: 30);
        Assert.False(d2Hist.tracked);
        Assert.Null(d2Hist.current_stock);
        Assert.Equal("op_cancel", d2Hist.events[0].event_type);
        Assert.Equal(10m, d2Hist.events[0].stock_before);
    }
}
