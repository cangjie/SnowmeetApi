using Microsoft.AspNetCore.Http;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

// 按编号查租赁订单：新发放的装备编号存在 code、name 为空，老数据编号写在 name 里，两种都要搜得到。
public class RentOrderFuzzySearchTests
{
    private static async Task<int> SeedOrder(CoachFixture f, string? name, string? code, int itemValid = 1)
    {
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "万龙体验中心", valid = 1, biz_date = DateTime.Now };
        db.order.Add(order);
        await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, valid = 1, start_date = DateTime.Now };
        db.rental.Add(rental);
        await db.SaveChangesAsync();
        db.rentItem.Add(new RentItem { rental_id = rental.id, valid = itemValid, name = name, code = code });
        await db.SaveChangesAsync();
        return order.id;
    }

    private static Task<List<Order>?> Search(CoachFixture f, string key) =>
        new RentController(f.NewContext(), f.Config, new HttpContextAccessor()).GetOrdersFuzzy(key);

    [Fact]
    public async Task FindsOrderWhenNumberIsOnlyInCode()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int byCode = await SeedOrder(f, name: "", code: "009");

        var orders = await Search(f, "009");

        Assert.Contains(orders!, o => o.id == byCode);
    }

    [Fact]
    public async Task StillFindsOrderWhenNumberIsInName()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int byName = await SeedOrder(f, name: "009", code: null);
        int byCode = await SeedOrder(f, name: null, code: "009");

        var orders = await Search(f, "009");

        Assert.Equal(new[] { byCode, byName }, orders!.Select(o => o.id).ToArray());
    }

    [Fact]
    public async Task IgnoresInvalidItemsAndOtherCodes()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await SeedOrder(f, name: null, code: "009", itemValid: 0);
        await SeedOrder(f, name: null, code: "123");

        var orders = await Search(f, "009");

        Assert.Empty(orders!);
    }

    [Fact]
    public async Task CodeMatchIsCaseInsensitive()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await SeedOrder(f, name: null, code: "AB12");

        var orders = await Search(f, "ab1");

        Assert.Contains(orders!, o => o.id == id);
    }
}
