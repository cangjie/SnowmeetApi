using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class RentalZeroDepositConfirmationTests
{
    private static HttpContextAccessor Http() => new() { HttpContext = new DefaultHttpContext() };
    private static RentController Rent(CoachFixture f) => new(f.NewContext(), f.Config, Http());

    private static async Task<(int orderId, int rentalId, int itemId)> Seed(
        CoachFixture f, bool atOnce, DateTime start)
    {
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "万龙服务中心", valid = 1,
            paying_amount = 0, dealed = 0, staff_id = 9 };
        db.order.Add(order);
        await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, name = "免押金套餐", valid = 1,
            noGuaranty = true, category_id = 31, staff_id = 9, start_date = start };
        db.rental.Add(rental);
        await db.SaveChangesAsync();
        var item = new RentItem { rental_id = rental.id, name = "雪板", class_name = "雪板",
            noCode = true, atOnce = atOnce, valid = 0 };
        db.rentItem.Add(item);
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rental.id,
            rent_date = start.Date, rent_type = "日场", day_type = "平日", scene = "门市", price = 150 });
        await db.SaveChangesAsync();
        return (order.id, rental.id, item.id);
    }

    private static async Task Confirm(CoachFixture f, int orderId)
    {
        var result = await new OrderController(f.NewContext(), f.Config, Http())
            .EffectUnpaidOrder(orderId, "免费", false, "session-1");
        var api = Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(0, api.code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ConfirmIssuesImmediateItemAndChargesOnScheduledStart(int daysFromToday)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var start = DateTime.Now.Date.AddDays(daysFromToday);
        var (orderId, rentalId, itemId) = await Seed(f, true, start);

        await Confirm(f, orderId);

        Assert.Contains(await f.Db.rentItemLog.AsNoTracking().Where(l => l.rent_item_id == itemId).ToListAsync(),
            l => l.status == "已发放" && l.valid == 1);
        var rent = await f.Db.rentalDetail.AsNoTracking().SingleAsync(d => d.rental_id == rentalId && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(start, rent.rental_date.Date);
        Assert.Equal(150, rent.amount);
        Assert.Empty(await f.Db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId).ToListAsync());
    }

    [Fact]
    public async Task ConfirmWaitsForLaterPickupBeforeCharging()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (orderId, rentalId, itemId) = await Seed(f, false, DateTime.Now.Date);

        await Confirm(f, orderId);
        Assert.Empty(await f.Db.rentalDetail.AsNoTracking().Where(d => d.rental_id == rentalId && d.charge_type == "租金").ToListAsync());
        Assert.Empty(await f.Db.rentItemLog.AsNoTracking().Where(l => l.rent_item_id == itemId && l.status == "已发放").ToListAsync());

        await Rent(f).SetRentItemStatus(itemId, "已发放", "session-1");
        var rent = await f.Db.rentalDetail.AsNoTracking().SingleAsync(d => d.rental_id == rentalId && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(150, rent.amount);
    }

    [Fact]
    public async Task PlacingAndConfirmingZeroDepositOrderDoesNotIssueHospitalityItemTwice()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (orderId, rentalId, itemId) = await Seed(f, true, DateTime.Now.Date);
        var db = f.NewContext();
        await db.order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.valid, 0));
        await db.rental.Where(r => r.id == rentalId).ExecuteUpdateAsync(s => s.SetProperty(r => r.valid, 0));
        var hospitality = new Rental { order_id = orderId, name = "招待装备", valid = 0, entertain = true,
            noGuaranty = true, category_id = 31, staff_id = 9, start_date = DateTime.Now.Date };
        db.rental.Add(hospitality);
        await db.SaveChangesAsync();
        var hospitalityItem = new RentItem { rental_id = hospitality.id, name = "护具", class_name = "护具",
            noCode = true, atOnce = true, valid = 0 };
        db.rentItem.Add(hospitalityItem);
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = hospitality.id, rent_date = DateTime.Now.Date,
            rent_type = "日场", day_type = "平日", scene = "门市", price = 50 });
        await db.SaveChangesAsync();

        var placed = await new OrderController(f.NewContext(), f.Config, Http()).PlaceRentOrder(orderId, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Order>>(Assert.IsType<OkObjectResult>(placed.Result).Value).code);
        await Confirm(f, orderId);
        var second = await new OrderController(f.NewContext(), f.Config, Http()).EffectUnpaidOrder(orderId, "免费", false, "session-1");
        Assert.Equal(1, Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(second.Result).Value).code);

        var logs = await f.Db.rentItemLog.AsNoTracking().Where(l => l.status == "已发放" &&
            (l.rent_item_id == itemId || l.rent_item_id == hospitalityItem.id)).ToListAsync();
        Assert.Single(logs, l => l.rent_item_id == itemId);
        Assert.Single(logs, l => l.rent_item_id == hospitalityItem.id);
        Assert.Equal(150, (await f.Db.rentalDetail.AsNoTracking().SingleAsync(d => d.rental_id == rentalId && d.valid == 1)).amount);
        Assert.Equal(0, (await Rent(f).GetRental(hospitality.id)).totalRentalAmount);
    }
}
