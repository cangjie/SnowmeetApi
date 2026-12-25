using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class FlagshipSingleDayPricingTests
{
    private static RentController Controller(CoachFixture f) => new(f.NewContext(), f.Config,
        new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    [Theory]
    [InlineData("崇礼旗舰店", false, "门市", 150, "门市")]
    [InlineData("崇礼旗舰店", false, "预约", 150, "门市")]
    [InlineData("崇礼旗舰店", true, "预约", 80, "预约")]
    [InlineData("万龙服务中心", false, "门市", 80, "门市")]
    public async Task 首日生效时旧版夜场预设按旗舰店规则取价_手改和其他门店不变(string shop, bool manual, string scene, double expected, string expectedScene)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = shop, valid = 1 };
        db.order.Add(order); await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, category_id = 31, valid = 1, start_date = DateTime.Today.AddHours(17) };
        db.rental.Add(rental); await db.SaveChangesAsync();
        string day = DateTime.Today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rental.id, rent_date = DateTime.Today,
            rent_type = "夜场", day_type = day, scene = scene, price = 80, manual = manual });
        db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = shop == "崇礼旗舰店" ? 2 : 1,
            day_type = day, rent_type = "日场", scene = "门市", price = 150, valid = 1 });
        await db.SaveChangesAsync();
        var controller = new RentController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        await controller.SetRentalDetail(rental.id, DateTime.Today, 9);

        var detail = await f.NewContext().rentalDetail.SingleAsync(d => d.rental_id == rental.id && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(expected, detail.amount);
        Assert.Equal(expectedScene, detail.scene);
    }

    private static async Task<(int orderId, int rentalId, int itemId)> SeedPrecharged(CoachFixture f, bool useCoach = false,
        double presetDiscount = 0, bool continueRental = true, bool multiDay = false, bool manual = false)
    {
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "崇礼旗舰店", valid = 1,
            member_id = useCoach ? CoachFixture.StudentA : null, create_date = DateTime.Now };
        db.order.Add(order); await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, name = "雪板", category_id = 31, valid = 1, start_date = DateTime.Today };
        if (useCoach)
        {
            var card = new CoachCard { coach_id = f.CoachId, member_id = CoachFixture.StudentA,
                token = Guid.NewGuid().ToString("N"), status = CoachCard.StatusClaimed,
                start_date = DateTime.Today.AddDays(-1), end_date = DateTime.Today.AddDays(5), rental_rate_snapshot = .5 };
            db.coachCard.Add(card); await db.SaveChangesAsync();
            rental.coach_card_id = card.id;
        }
        db.rental.Add(rental); await db.SaveChangesAsync();
        var item = new RentItem { rental_id = rental.id, name = "雪板", class_name = "雪板", noCode = true, atOnce = true, valid = 0 };
        db.rentItem.Add(item);
        string day = DateTime.Today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rental.id, rent_date = DateTime.Today,
            rent_type = multiDay ? "多日" : "日场", day_type = day, scene = multiDay ? "门市" : "预约",
            price = multiDay ? 130 : 120, discount = presetDiscount, manual = manual });
        foreach (string type in new[] { "平日", "周末" })
        {
            db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = 2, day_type = type, rent_type = "日场", scene = "门市", price = 150, valid = 1 });
            db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = 2, day_type = type, rent_type = "多日", scene = "门市", price = 130, valid = 1 });
            if (!multiDay) db.rentPrice.Add(new RentPrice { category_id = 31, shop_id = 2, day_type = type, rent_type = "多日", scene = "预约", price = 100, valid = 1 });
        }
        await db.SaveChangesAsync();
        await Controller(f).EffectRental(rental.id, 9);
        if (!continueRental) return (order.id, rental.id, item.id);
        await Controller(f).ContinueRentOrder(DateTime.Today.AddDays(1));
        var before = await f.NewContext().rentalDetail.AsNoTracking().Where(d => d.rental_id == rental.id && d.valid == 1).ToListAsync();
        Assert.Equal(2, before.Count);
        return (order.id, rental.id, item.id);
    }

    [Fact]
    public async Task 当天最后一件归还_撤销提前续租_首日恢复门市日场价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f);

        var result = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        var api = Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result).Value);
        Assert.Equal(0, api.code);
        var rows = await f.NewContext().rentalDetail.AsNoTracking().Where(d => d.rental_id == s.rentalId && d.charge_type == "租金").ToListAsync();
        var today = Assert.Single(rows, d => d.valid == 1);
        Assert.Equal(DateTime.Today, today.rental_date.Date);
        Assert.Equal(150, today.amount);
        Assert.Equal("门市", today.scene);
        Assert.Equal(0, Assert.Single(rows, d => d.rental_date.Date == DateTime.Today.AddDays(1)).valid);
    }

    [Theory]
    [InlineData(false, false, 150)]   // 续租前归还
    [InlineData(true, false, 150)]    // 已预生成次日租金后归还
    [InlineData(false, true, 130)]    // 店员手改过价的以店员为准
    public async Task 选连租价_首日收多日价_当天归还恢复门市日场价(bool continued, bool manual, double expected)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f, continueRental: continued, multiDay: true, manual: manual);
        var before = await f.NewContext().rentalDetail.AsNoTracking()
            .Where(d => d.rental_id == s.rentalId && d.valid == 1 && d.charge_type == "租金").ToListAsync();
        Assert.Equal(continued ? 2 : 1, before.Count);
        Assert.All(before, d => { Assert.Equal(130, d.amount); Assert.Equal("门市", d.scene); });

        var result = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        Assert.Equal(0, Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result).Value).code);
        var today = await f.NewContext().rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(DateTime.Today, today.rental_date.Date);
        Assert.Equal(expected, today.amount);
    }

    [Fact]
    public async Task 选连租价_学员卡优惠随单日价重算_改起租时间后仍按多日价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f, useCoach: true, continueRental: false, multiDay: true);
        var rent = await f.NewContext().rental.SingleAsync(r => r.id == s.rentalId);
        var next = DateTime.Today.AddHours(rent.start_date!.Value.Hour == 14 ? 15 : 14);
        var changed = await Controller(f).ChangeRentalStartDateByStaff(s.rentalId,
            new RentController.ChangeRentalStartDateRequest { expectedStart = rent.start_date, start = next }, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(changed.Result).Value).code);
        var first = await f.NewContext().rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(130, first.amount);

        var returned = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        Assert.Equal(0, Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(returned.Result).Value).code);
        var db = f.NewContext();
        Assert.Equal(150, (await db.rentalDetail.SingleAsync(d => d.id == first.id)).amount);
        Assert.Equal(75, (await db.discount.SingleAsync(d => d.biz_id == s.rentalId && d.sub_biz_id == first.id && d.valid == 1)).amount);
    }

    [Fact]
    public async Task 自动续租改多日价时_首日学员卡优惠同步重算()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f, useCoach: true);
        var db = f.NewContext();
        var first = await db.rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.rental_date.Date == DateTime.Today && d.valid == 1);
        Assert.Equal(100, first.amount);
        Assert.Equal(50, (await db.discount.SingleAsync(d => d.biz_id == s.rentalId && d.sub_biz_id == first.id && d.valid == 1)).amount);
        var use = await db.coachCardUse.SingleAsync(u => u.biz_id == s.rentalId && u.sub_biz_id == first.id && u.status == CoachCardUse.StatusEffective);
        Assert.Equal(100, use.base_amount);
        Assert.Equal(50, use.discount_amount);
    }

    [Fact]
    public async Task 预设减免与学员卡优惠优势反转时_保留首日并继续生成次日租金()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f, useCoach: true, presetDiscount: 60, continueRental: false);

        await Controller(f).ContinueRentOrder(DateTime.Today.AddDays(1));

        var db = f.NewContext();
        var rows = await db.rentalDetail.Where(d => d.rental_id == s.rentalId && d.valid == 1 && d.charge_type == "租金").ToListAsync();
        Assert.Equal(2, rows.Count);
        var first = Assert.Single(rows, d => d.rental_date.Date == DateTime.Today);
        Assert.Equal(150, first.amount);
        Assert.Equal(75, (await db.discount.SingleAsync(d => d.biz_id == s.rentalId && d.sub_biz_id == first.id && d.valid == 1)).amount);
        Assert.True(await db.coreDataModLog.AnyAsync(l => l.table_name == "rental_detail" && l.key_value == first.id && l.field_name == "续租待核对"));
    }

    [Fact]
    public async Task 续租后修改起租时间_当天归还仍恢复单日价并重算学员卡()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f, useCoach: true);
        var rent = await f.NewContext().rental.SingleAsync(r => r.id == s.rentalId);
        var next = DateTime.Today.AddHours(rent.start_date!.Value.Hour == 14 ? 15 : 14);
        var changed = await Controller(f).ChangeRentalStartDateByStaff(s.rentalId,
            new RentController.ChangeRentalStartDateRequest { expectedStart = rent.start_date, start = next }, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(changed.Result).Value).code);

        var returned = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        Assert.Equal(0, Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(returned.Result).Value).code);
        var db = f.NewContext();
        var active = await db.rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.valid == 1 && d.charge_type == "租金");
        Assert.Equal(150, active.amount);
        Assert.Equal(75, (await db.discount.SingleAsync(d => d.biz_id == s.rentalId && d.sub_biz_id == active.id && d.valid == 1)).amount);
        var use = await db.coachCardUse.SingleAsync(u => u.biz_id == s.rentalId && u.sub_biz_id == active.id && u.status == CoachCardUse.StatusEffective);
        Assert.Equal(150, use.base_amount);
        Assert.Equal(75, use.discount_amount);
    }

    [Fact]
    public async Task 旧接口手动修改租金后_归还前提示核对且不改账目()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f);
        var db = f.NewContext();
        var first = await db.rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.rental_date.Date == DateTime.Today && d.valid == 1);
        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("RentalDetail", "amount", first.id, "旧版手工修改", null, 9, "100", "90", ""));
        await db.rentalDetail.Where(d => d.id == first.id).ExecuteUpdateAsync(u => u.SetProperty(d => d.amount, 90));
        await db.SaveChangesAsync();

        var result = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        var api = Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result).Value);
        Assert.Equal(1, api.code);
        Assert.Contains("核对", api.message);
        var after = f.NewContext();
        Assert.Equal(90, (await after.rentalDetail.SingleAsync(d => d.id == first.id)).amount);
        Assert.Equal(2, await after.rentalDetail.CountAsync(d => d.rental_id == s.rentalId && d.valid == 1));
        Assert.False(await after.rentItemLog.AnyAsync(l => l.rent_item_id == s.itemId && l.status == "已归还"));
    }

    [Fact]
    public async Task 原单日价记录缺失时_归还前提示核对且不沿用多日价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var s = await SeedPrecharged(f);
        var db = f.NewContext();
        var first = await db.rentalDetail.SingleAsync(d => d.rental_id == s.rentalId && d.rental_date.Date == DateTime.Today && d.valid == 1);
        await db.coreDataModLog.Where(l => l.key_value == first.id &&
            ((l.table_name == "rental_detail" && l.field_name == "单日基准") ||
             (l.table_name == "RentDetail" && l.field_name == "amount"))).ExecuteDeleteAsync();

        var result = await Controller(f).SetRentItemStatus(s.itemId, "已归还", "session-1");

        var api = Assert.IsType<ApiResult<Rental>>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result).Value);
        Assert.Equal(1, api.code);
        Assert.Contains("核对", api.message);
        Assert.Equal(2, await f.NewContext().rentalDetail.CountAsync(d => d.rental_id == s.rentalId && d.valid == 1));
    }

    [Fact]
    public async Task 续租收到过期快照时_不能给已经归还的商品续租()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "崇礼旗舰店", valid = 1 };
        db.order.Add(order); await db.SaveChangesAsync();
        var rental = new Rental { order_id = order.id, name = "雪板", category_id = 31, valid = 1, start_date = DateTime.Today };
        db.rental.Add(rental); await db.SaveChangesAsync();
        var item = new RentItem { rental_id = rental.id, name = "雪板", noCode = true, valid = 1 };
        db.rentItem.Add(item); await db.SaveChangesAsync();
        db.rentItemLog.Add(new RentItemLog { rent_item_id = item.id, status = "已发放", valid = 1 });
        db.rentalDetail.Add(new RentalDetail { rental_id = rental.id, rental_date = DateTime.Today, charge_type = "租金", amount = 150, valid = 1 });
        await db.SaveChangesAsync();
        var stale = await Controller(f).GetRental(rental.id);
        db.rentItemLog.Add(new RentItemLog { rent_item_id = item.id, status = "已归还", valid = 1 });
        await db.rental.Where(r => r.id == rental.id).ExecuteUpdateAsync(s => s.SetProperty(r => r.settled, 1));
        await db.SaveChangesAsync();

        await Controller(f).ContinueRental(stale, DateTime.Today.AddDays(1));

        Assert.False(await f.NewContext().rentalDetail.AnyAsync(d => d.rental_id == rental.id && d.rental_date.Date == DateTime.Today.AddDays(1) && d.valid == 1));
    }
}
