using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class OrderShopSourceTests
{
    private static async Task<int> AddOrder(CoachFixture f, string shop = "崇礼旗舰店")
    {
        var order = new Order { shop = shop, type = "养护", staff_id = 9, valid = 0 };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        return order.id;
    }

    private static async Task<ApiResult<bool>> Log(CoachFixture f, int orderId, OrderShopSource source, string session = "session-1")
    {
        var controller = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        return Assert.IsType<ApiResult<bool>>(Assert.IsType<OkObjectResult>((await controller.LogShopSource(orderId, source, session)).Result).Value);
    }

    private static Task<List<CoreDataModLog>> Logs(CoachFixture f, int orderId) => f.NewContext().coreDataModLog.AsNoTracking()
        .Where(l => l.table_name == "order" && l.field_name == "shop_source" && l.key_value == orderId).ToListAsync();

    [Fact]
    public async Task SavesSourceAndSignals_OncePerOrder()
    {
        await using var f = await CoachFixture.Create();
        int id = await AddOrder(f);
        var source = new OrderShopSource { shop = "崇礼旗舰店", source = "手动选择", autoShop = "万龙服务中心", platform = "android", waitMs = 2100,
            beacons = new() { new() { shop = "万龙服务中心", rssi = -62.5, max = -60, count = 2, match = "MAC 70D07EBB6C9E" } } };
        Assert.Equal(0, (await Log(f, id, source)).code);
        Assert.Equal(0, (await Log(f, id, new OrderShopSource { shop = "崇礼旗舰店", source = "自动识别" })).code);

        var log = Assert.Single(await Logs(f, id));
        Assert.Equal("开单门店来源", log.scene);
        Assert.Equal(9, log.staff_id);
        Assert.Contains("手动选择", log.current_value); // 中文直接可读，不转成 \uXXXX
        using var json = JsonDocument.Parse(log.current_value!);
        Assert.Equal("崇礼旗舰店", json.RootElement.GetProperty("orderShop").GetString());
        Assert.Equal("万龙服务中心", json.RootElement.GetProperty("autoShop").GetString());
        Assert.Equal(-62.5, json.RootElement.GetProperty("beacons")[0].GetProperty("rssi").GetDouble());
        Assert.Equal("崇礼旗舰店", (await f.NewContext().order.SingleAsync(o => o.id == id)).shop);
    }

    [Fact]
    public async Task RejectsNonStaff_UnknownOrder_AndUnknownSource()
    {
        await using var f = await CoachFixture.Create();
        int id = await AddOrder(f);
        var ok = new OrderShopSource { shop = "崇礼旗舰店", source = "自动识别" };
        Assert.Equal(1, (await Log(f, id, ok, "session-3")).code);
        Assert.Equal(1, (await Log(f, 999999, ok)).code);
        Assert.Equal(1, (await Log(f, id, new OrderShopSource { shop = "崇礼旗舰店", source = "随便写" })).code);
        Assert.Empty(await Logs(f, id));
    }

    [Fact]
    public async Task OversizedInput_StaysWithinColumnLimit()
    {
        await using var f = await CoachFixture.Create();
        int id = await AddOrder(f);
        string big = new('店', 5000);
        var source = new OrderShopSource { shop = big, source = "自动识别", autoShop = big, reason = big, platform = big,
            beacons = Enumerable.Range(0, 500).Select(_ => new OrderShopSource.Beacon { shop = big, match = big, rssi = -60 }).ToList() };
        Assert.Equal(0, (await Log(f, id, source)).code);
        var value = Assert.Single(await Logs(f, id)).current_value!;
        Assert.True(value.Sum(c => c > 127 ? 2 : 1) <= 4000); // 列是 varchar(4000)，中文占 2 字节
        using var _ = JsonDocument.Parse(value);
    }
}
