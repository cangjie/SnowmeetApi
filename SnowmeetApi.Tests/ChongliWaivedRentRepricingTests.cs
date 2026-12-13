using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class ChongliWaivedRentRepricingTests
{
    private static RentController Controller(CoachFixture f) => new(f.NewContext(), f.Config,
        new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    private static async Task<(int rentalId, int[] ids)> Seed(CoachFixture f, string shop, int days, bool prices = true)
    {
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = shop, valid = 1 };
        db.order.Add(order); await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, name = "雪板", category_id = 31, valid = 1 };
        db.rental.Add(rental); await db.SaveChangesAsync();
        var rows = Enumerable.Range(0, days).Select(i => new RentalDetail { rental_id = rental.id,
            charge_type = "租金", rental_date = new DateTime(2026, 12, 7).AddDays(i), scene = "门市", amount = 100, valid = 1 }).ToArray();
        db.rentalDetail.AddRange(rows);
        if (prices)
            foreach (var type in new[] { "平日", "周末" })
            {
                db.rentPrice.Add(new RentPrice { type = "分类", category_id = 31, shop_id = 2, scene = "门市", day_type = type, rent_type = "日场", price = 150, valid = 1 });
                db.rentPrice.Add(new RentPrice { type = "分类", category_id = 31, shop_id = 2, scene = "门市", day_type = type, rent_type = "多日", price = 90, valid = 1 });
            }
        await db.SaveChangesAsync();
        return (rental.id, rows.Select(r => r.id).ToArray());
    }

    private static async Task<ApiResult<Rental?>> Waive(CoachFixture f, int rentalId, int detailId) =>
        Assert.IsType<ApiResult<Rental?>>(Assert.IsType<OkObjectResult>((await Controller(f)
            .UpdateRentalDayChargesByStaff(rentalId, detailId, 100, 0, 0, "手动免除", "session-1", waived: true)).Result).Value);

    [Theory]
    [InlineData(2, 150)]
    [InlineData(3, 90)]
    [InlineData(4, 90)]
    public async Task 免除后按该商品剩余有效天数重新计价(int days, double expected)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", days);
        var db = f.NewContext();
        var rental = await db.rental.AsNoTracking().SingleAsync(r => r.id == rentalId);
        var other = new Rental { order_id = rental.order_id, name = "雪鞋", category_id = 31, valid = 1 };
        db.rental.Add(other); await db.SaveChangesAsync();
        db.rentalDetail.Add(new RentalDetail { rental_id = other.id, charge_type = "租金", rental_date = new DateTime(2026, 12, 7), amount = 77, valid = 1 });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);
        var after = f.NewContext();
        var rows = await after.rentalDetail.Where(d => d.rental_id == rentalId).OrderBy(d => d.id).ToListAsync();
        Assert.Equal(0, rows[0].valid);
        Assert.Equal(100, rows[0].amount);
        Assert.All(rows.Skip(1), d => { Assert.Equal(expected, d.amount); Assert.Equal("门市", d.scene); Assert.NotNull(d.rent_price_id); });
        Assert.Equal(77, (await after.rentalDetail.SingleAsync(d => d.rental_id == other.id)).amount);
        Assert.Equal(days - 1, await after.coreDataModLog.CountAsync(l => l.table_name == "rental_detail" && l.field_name == "amount"));
    }

    [Fact]
    public async Task 缺少价目时不作废租金也不修改其他金额()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", 2, prices: false);
        var result = await Waive(f, rentalId, ids[0]);
        Assert.Equal(1, result.code);
        Assert.Contains("缺少", result.message);
        var rows = await f.NewContext().rentalDetail.Where(d => d.rental_id == rentalId).ToListAsync();
        Assert.All(rows, d => { Assert.Equal(1, d.valid); Assert.Equal(100, d.amount); });
    }

    [Fact]
    public async Task 其他门店免除不重算()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "万龙服务中心", 2, prices: false);
        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);
        Assert.Equal(100, (await f.NewContext().rentalDetail.SingleAsync(d => d.id == ids[1])).amount);
    }

    [Fact]
    public async Task 全部免除时无需价目()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", 1, prices: false);
        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);
        Assert.Equal(0, (await f.NewContext().rentalDetail.SingleAsync(d => d.id == ids[0])).valid);
    }

    [Fact]
    public async Task 套餐免除后剩一天_按原日类型的门市日场价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", 2, prices: false);
        var db = f.NewContext();
        await db.rental.Where(r => r.id == rentalId).ExecuteUpdateAsync(s => s.SetProperty(r => r.package_id, 88));
        var original = new RentPrice { type = "套餐", shop_id = 2, package_id = 88, scene = "预约", day_type = "节假日", rent_type = "多日", price = 100, valid = 1 };
        db.rentPrice.Add(original); await db.SaveChangesAsync();
        var dayPrice = new RentPrice { type = "套餐", shop_id = 2, package_id = 88, scene = "门市", day_type = "节假日", rent_type = "日场", price = 250, valid = 1 };
        db.rentPrice.Add(dayPrice);
        await db.rentalDetail.Where(d => d.id == ids[1]).ExecuteUpdateAsync(s => s.SetProperty(d => d.scene, "预约").SetProperty(d => d.rent_price_id, original.id));
        await db.SaveChangesAsync();
        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);
        var remaining = await f.NewContext().rentalDetail.SingleAsync(d => d.id == ids[1]);
        Assert.Equal(250, remaining.amount);
        Assert.Equal("门市", remaining.scene);
        Assert.Equal(dayPrice.id, remaining.rent_price_id);
    }

    [Fact]
    public async Task 免除后剩一天_学员卡优惠按门市日场价重算()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", 2);
        var db = f.NewContext();
        var rental = await db.rental.SingleAsync(r => r.id == rentalId);
        db.discount.Add(new Discount { order_id = rental.order_id, biz_type = "租赁", biz_id = rentalId,
            sub_biz_type = "日租金", sub_biz_id = ids[1], amount = 50, valid = 1 });
        db.coachCardUse.Add(new CoachCardUse { order_id = rental.order_id, biz_type = "租赁", biz_id = rentalId,
            sub_biz_id = ids[1], mode_value = .5, base_amount = 100, discount_amount = 50, status = CoachCardUse.StatusEffective });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);

        var after = f.NewContext();
        Assert.Equal(150, (await after.rentalDetail.SingleAsync(d => d.id == ids[1])).amount);
        Assert.Equal(75, (await after.discount.SingleAsync(d => d.sub_biz_id == ids[1] && d.valid == 1)).amount);
        var use = await after.coachCardUse.SingleAsync(u => u.sub_biz_id == ids[1] && u.status == CoachCardUse.StatusEffective);
        Assert.Equal(150, use.base_amount);
        Assert.Equal(75, use.discount_amount);
    }

    [Fact]
    public async Task 免除一天时保留剩余天的手工价格()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (rentalId, ids) = await Seed(f, "崇礼旗舰店", 2);
        var db = f.NewContext();
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rentalId, rent_date = new DateTime(2026, 12, 8),
            rent_type = "多日", day_type = "平日", scene = "门市", price = 100, manual = true });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Waive(f, rentalId, ids[0])).code);

        var remaining = await f.NewContext().rentalDetail.SingleAsync(d => d.id == ids[1]);
        Assert.Equal(100, remaining.amount);
        Assert.Equal(1, remaining.valid);
    }
}
