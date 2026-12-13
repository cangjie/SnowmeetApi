using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 归还接口返回的那一项租赁，页面直接拿来刷新。旗舰店归还前会重算并用跟踪方式读租金明细，
/// 这些记录曾被重复挂进返回结果：2026-12-13 订单 QJ_ZL_261211_00001 归还后页面显示租金 240，库里是 120。
/// 返回的租金明细和减免必须和库里一致。
/// </summary>
public class FlagshipReturnResponseTests
{
    private static RentController Controller(CoachFixture f)
        => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    private static async Task<(int orderId, int rentalId, int itemId)> Seed(CoachFixture f, ApplicationDBContext db, DateTime start, int itemValid)
    {
        var order = new Order { type = "租赁", shop = "崇礼旗舰店", valid = 1, create_date = start };
        db.order.Add(order); await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, name = "雪板", category_id = 31, valid = 1, start_date = start };
        db.rental.Add(rental); await db.SaveChangesAsync();
        var item = new RentItem { rental_id = rental.id, name = "雪板", class_name = "雪板", noCode = true, atOnce = true, valid = itemValid };
        db.rentItem.Add(item); await db.SaveChangesAsync();
        return (order.id, rental.id, item.id);
    }

    private static async Task<Rental> Return(CoachFixture f, int itemId)
    {
        var result = await Controller(f).SetRentItemStatus(itemId, "已归还", "session-1");
        var api = Assert.IsType<ApiResult<Rental>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(0, api.code);
        return api.data!;
    }

    private static string Summary(IEnumerable<RentalDetail> details, IEnumerable<Discount> discounts, IEnumerable<Discount> onDetails)
    {
        var rent = details.Where(d => d.valid == 1 && d.charge_type == "租金").ToList();
        var own = discounts.Where(d => d.valid == 1).ToList();
        var day = onDetails.Where(d => d.valid == 1).ToList();
        return $"租金 {rent.Count} 条 {rent.Sum(d => d.amount)}；减免 {own.Count} 条 {own.Sum(d => d.amount)}；明细上的减免 {day.Count} 条";
    }

    private static async Task<string> Stored(CoachFixture f, int rentalId)
    {
        var details = await f.NewContext().rentalDetail.AsNoTracking().Where(d => d.rental_id == rentalId).ToListAsync();
        var discounts = await f.NewContext().discount.AsNoTracking().Where(d => d.biz_type == "租赁" && d.biz_id == rentalId).ToListAsync();
        var liveIds = details.Where(d => d.valid == 1).Select(d => d.id).ToHashSet();
        return Summary(details, discounts, discounts.Where(d => d.sub_biz_id != null && liveIds.Contains(d.sub_biz_id.Value)));
    }

    private static string Returned(Rental rental)
        => Summary(rental.details, rental.discounts, rental.details.Where(d => d.valid == 1).SelectMany(d => d.discounts ?? new List<Discount>()));

    [Fact]
    public async Task 归还两天的旗舰店租赁_返回的租金和减免不重复()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var db = f.NewContext();
        var s = await Seed(f, db, DateTime.Today.AddDays(-1), itemValid: 1);
        db.rentItemLog.Add(new RentItemLog { rent_item_id = s.itemId, status = "已发放", create_date = DateTime.Now.AddDays(-1) });
        foreach (var day in new[] { DateTime.Today.AddDays(-1), DateTime.Today })
            db.rentalDetail.Add(new RentalDetail { rental_id = s.rentalId, rental_date = day, charge_type = "租金", amount = 60, valid = 1, scene = "门市", memo = "" });
        await db.SaveChangesAsync();
        int today = db.rentalDetail.AsNoTracking().Single(d => d.rental_id == s.rentalId && d.rental_date == DateTime.Today).id;
        db.discount.Add(new Discount { order_id = s.orderId, biz_type = "租赁", biz_id = s.rentalId, sub_biz_type = "日租金", sub_biz_id = today, amount = 10, valid = 1, memo = "" });
        await db.SaveChangesAsync();

        var rental = await Return(f, s.itemId);

        Assert.Equal("租金 2 条 120；减免 1 条 10；明细上的减免 1 条", await Stored(f, s.rentalId));
        Assert.Equal(await Stored(f, s.rentalId), Returned(rental));
    }

    [Fact]
    public async Task 当天归还并撤销提前续租_返回的租金和减免不重复()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var db = f.NewContext();
        var s = await Seed(f, db, DateTime.Today, itemValid: 0);
        string dayType = DateTime.Today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = s.rentalId, rent_date = DateTime.Today, rent_type = "日场", day_type = dayType, scene = "门市", price = 150 });
        foreach (string type in new[] { "平日", "周末" })
        {
            db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = 2, day_type = type, rent_type = "日场", scene = "门市", price = 150, valid = 1 });
            db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = 2, day_type = type, rent_type = "多日", scene = "门市", price = 130, valid = 1 });
        }
        await db.SaveChangesAsync();
        await Controller(f).EffectRental(s.rentalId, 9);
        await Controller(f).ContinueRentOrder(DateTime.Today.AddDays(1));
        int first = f.NewContext().rentalDetail.AsNoTracking().Single(d => d.rental_id == s.rentalId && d.valid == 1 && d.rental_date == DateTime.Today).id;
        var seed = f.NewContext();
        seed.discount.Add(new Discount { order_id = s.orderId, biz_type = "租赁", biz_id = s.rentalId, sub_biz_type = "日租金", sub_biz_id = first, amount = 10, valid = 1, memo = "" });
        await seed.SaveChangesAsync();

        var rental = await Return(f, s.itemId);

        Assert.Equal("租金 1 条 150；减免 1 条 10；明细上的减免 1 条", await Stored(f, s.rentalId));
        Assert.Equal(await Stored(f, s.rentalId), Returned(rental));
    }
}
