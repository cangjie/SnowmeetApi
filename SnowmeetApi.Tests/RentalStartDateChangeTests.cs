using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class RentalStartDateChangeTests
{
    private static RentController Controller(CoachFixture f) => new(f.NewContext(), f.Config,
        new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    private static async Task<(int orderId, int rentalId, int detailId, DateTime start)> Seed(CoachFixture f)
    {
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "崇礼旗舰店", valid = 1, create_date = DateTime.Today.AddHours(8) };
        db.order.Add(order); await db.SaveChangesAsync();
        var start = DateTime.Today.AddHours(10);
        var rental = new Rental { order_id = order.id, name = "雪板", category_id = 31, valid = 1, start_date = start };
        db.rental.Add(rental); await db.SaveChangesAsync();
        var item = new RentItem { rental_id = rental.id, noCode = true, valid = 1, name = "雪板" };
        db.rentItem.Add(item); await db.SaveChangesAsync();
        db.rentItemLog.Add(new RentItemLog { rent_item_id = item.id, status = "已发放", valid = 1, create_date = DateTime.Today.AddHours(10) });
        var detail = new RentalDetail { rental_id = rental.id, rental_date = DateTime.Today, charge_type = "租金", amount = 111, valid = 1 };
        db.rentalDetail.Add(detail); await db.SaveChangesAsync();
        db.discount.Add(new Discount { order_id = order.id, biz_type = "租赁", biz_id = rental.id, sub_biz_type = "日租金",
            sub_biz_id = detail.id, amount = 10, valid = 1 });
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rental.id, rent_date = DateTime.Today,
            rent_type = "日场", day_type = "平日", scene = "门市", price = 111, discount = 10, manual = true });
        foreach (var dayType in new[] { "平日", "周末" })
            foreach (var (type, amount) in new[] { ("日场", 150d), ("下午场", 120d), ("夜场", 80d), ("多日", 90d) })
                db.rentPrice.Add(new RentPrice { type = "分类", category_id = 31, shop_id = 2, day_type = dayType,
                    rent_type = type, scene = "门市", price = amount, valid = 1 });
        await db.SaveChangesAsync();
        return (order.id, rental.id, detail.id, start);
    }

    private static async Task<ApiResult<Rental?>> Change(CoachFixture f, int rentalId, DateTime expected, DateTime next, string session = "session-1") =>
        Assert.IsType<ApiResult<Rental?>>(Assert.IsType<OkObjectResult>((await Controller(f).ChangeRentalStartDateByStaff(rentalId,
            new RentController.ChangeRentalStartDateRequest { expectedStart = expected, start = next }, session)).Result).Value);

    [Theory]
    [InlineData(0, 14, 150)]
    [InlineData(0, 17, 150)]
    [InlineData(1, 17, 150)]
    public async Task 修改起租时间重建价格和减免并记录历史(int dayOffset, int hour, double expectedAmount)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var next = DateTime.Today.AddDays(dayOffset).AddHours(hour);
        Assert.Equal(0, (await Change(f, s.rentalId, s.start, next)).code);
        var db = f.NewContext();
        Assert.Equal(next, (await db.rental.SingleAsync(r => r.id == s.rentalId)).start_date);
        var details = await db.rentalDetail.Where(d => d.rental_id == s.rentalId && d.charge_type == "租金").ToListAsync();
        Assert.Equal(0, details.Single(d => d.id == s.detailId).valid);
        var active = Assert.Single(details.Where(d => d.valid == 1));
        Assert.Equal(next.Date, active.rental_date.Date);
        Assert.Equal(expectedAmount, active.amount);
        Assert.Equal(0, (await db.discount.SingleAsync(d => d.sub_biz_id == s.detailId)).valid);
        var history = Assert.IsType<ApiResult<List<RentController.RentalStartDateHistoryItem>?>>(Assert.IsType<OkObjectResult>(
            (await Controller(f).GetRentalStartDateHistory(s.orderId, "session-1")).Result).Value);
        var entry = Assert.Single(history.data!);
        Assert.Equal("管理员", entry.staffName);
        Assert.Equal(s.start.ToString("yyyy-MM-dd HH:mm:ss"), entry.previous);
        Assert.Equal(next.ToString("yyyy-MM-dd HH:mm:ss"), entry.current);
    }

    [Fact]
    public async Task 过期修改及历史订单都被拒绝且没有副作用()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        Assert.Equal(1, (await Change(f, s.rentalId, s.start.AddMinutes(1), DateTime.Today.AddDays(1))).code);
        Assert.Equal(1, (await Change(f, s.rentalId, s.start, DateTime.Today.AddDays(-1))).code);
        await f.NewContext().order.Where(o => o.id == s.orderId).ExecuteUpdateAsync(x => x.SetProperty(o => o.create_date, DateTime.Today.AddDays(-1)));
        Assert.Equal(1, (await Change(f, s.rentalId, s.start, DateTime.Today.AddDays(1))).code);
        var db = f.NewContext();
        Assert.Equal(s.start, (await db.rental.SingleAsync(r => r.id == s.rentalId)).start_date);
        Assert.Equal(1, (await db.rentalDetail.SingleAsync(d => d.id == s.detailId)).valid);
        Assert.Empty(await db.coreDataModLog.Where(l => l.field_name == "start_date").ToListAsync());
    }

    [Fact]
    public async Task 价目缺失与已归还时不修改()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var db = f.NewContext();
        await db.rentPrice.ExecuteDeleteAsync();
        Assert.Equal(1, (await Change(f, s.rentalId, s.start, DateTime.Today.AddDays(1))).code);
        await db.rental.Where(r => r.id == s.rentalId).ExecuteUpdateAsync(x => x.SetProperty(r => r.settled, 1));
        Assert.Equal(1, (await Change(f, s.rentalId, s.start, DateTime.Today.AddDays(1))).code);
        Assert.Equal(1, (await f.NewContext().rentalDetail.SingleAsync(d => d.id == s.detailId)).valid);
    }

    [Fact]
    public async Task 夜间已生成次日租金时重算全部日期()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var db = f.NewContext();
        db.rentalDetail.Add(new RentalDetail { rental_id = s.rentalId, rental_date = DateTime.Today.AddDays(1),
            charge_type = "租金", amount = 50, valid = 1 });
        await db.SaveChangesAsync();
        Assert.Equal(0, (await Change(f, s.rentalId, s.start, DateTime.Today.AddHours(14))).code);
        var active = await f.NewContext().rentalDetail.Where(d => d.rental_id == s.rentalId && d.charge_type == "租金" && d.valid == 1)
            .OrderBy(d => d.rental_date).ToListAsync();
        Assert.Equal(new[] { DateTime.Today, DateTime.Today.AddDays(1) }, active.Select(d => d.rental_date.Date));
        Assert.Equal(new[] { 90d, 90d }, active.Select(d => d.amount));
    }

    [Fact]
    public async Task 已选会籍卡按新租金重新计算减免()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var db = f.NewContext();
        var card = new CoachCard { coach_id = f.CoachId, member_id = CoachFixture.StudentA, token = Guid.NewGuid().ToString("N"),
            status = CoachCard.StatusClaimed, start_date = DateTime.Today.AddDays(-1), end_date = DateTime.Today.AddDays(5), rental_rate_snapshot = .5 };
        db.coachCard.Add(card); await db.SaveChangesAsync();
        await db.order.Where(o => o.id == s.orderId).ExecuteUpdateAsync(x => x.SetProperty(o => o.member_id, CoachFixture.StudentA));
        await db.rental.Where(r => r.id == s.rentalId).ExecuteUpdateAsync(x => x.SetProperty(r => r.coach_card_id, card.id));
        Assert.Equal(0, (await Change(f, s.rentalId, s.start, DateTime.Today.AddHours(17))).code);
        var after = f.NewContext();
        var active = await after.rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.charge_type == "租金" && d.valid == 1);
        Assert.Equal(150, active.amount);
        Assert.Equal(75, (await after.discount.SingleAsync(d => d.sub_biz_id == active.id && d.valid == 1)).amount);
        Assert.True(await after.coachCardUse.AnyAsync(u => u.sub_biz_id == active.id && u.status == CoachCardUse.StatusEffective));
    }

    [Fact]
    public async Task 原先手动免除的日期仍免除_有效两日按连租价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var db = f.NewContext();
        var waived = new RentalDetail { rental_id = s.rentalId, rental_date = DateTime.Today.AddDays(1), charge_type = "租金", amount = 80, valid = 0 };
        db.rentalDetail.Add(waived);
        db.rentalDetail.Add(new RentalDetail { rental_id = s.rentalId, rental_date = DateTime.Today.AddDays(2), charge_type = "租金", amount = 80, valid = 1 });
        await db.SaveChangesAsync();
        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "valid", waived.id, "员工免除", null, 9, "1", "0", "免除当日租金"));
        await db.SaveChangesAsync();
        Assert.Equal(0, (await Change(f, s.rentalId, s.start, DateTime.Today.AddHours(14))).code);
        var active = await f.NewContext().rentalDetail.Where(d => d.rental_id == s.rentalId && d.charge_type == "租金" && d.valid == 1)
            .OrderBy(d => d.rental_date).ToListAsync();
        Assert.Equal(new[] { DateTime.Today, DateTime.Today.AddDays(2) }, active.Select(d => d.rental_date.Date));
        Assert.Equal(new[] { 90d, 90d }, active.Select(d => d.amount));
    }

    [Fact]
    public async Task 无法归属的租赁减免不会被遗漏或重复计算()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await Seed(f);
        var db = f.NewContext();
        db.discount.Add(new Discount { order_id = s.orderId, biz_type = "租赁", biz_id = s.rentalId,
            sub_biz_type = "", sub_biz_id = null, amount = 25, valid = 1 });
        await db.SaveChangesAsync();
        Assert.Equal(1, (await Change(f, s.rentalId, s.start, DateTime.Today.AddDays(1))).code);
        Assert.Equal(s.start, (await f.NewContext().rental.SingleAsync(r => r.id == s.rentalId)).start_date);
    }
}
