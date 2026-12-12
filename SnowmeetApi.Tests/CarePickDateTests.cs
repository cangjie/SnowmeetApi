using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class CarePickDateTests
{
    private const string Wanlong = "万龙服务中心";

    [Fact]
    public async Task SaveCareRecept_PreservesExplicitPickDateAndNormalizesToMidnight()
    {
        await using var f = await CoachFixture.Create();
        var ctl = new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var expected = DateTime.Today.AddDays(3);
        var order = new Order
        {
            shop = Wanlong,
            member_id = CoachFixture.StudentA,
            cares = new List<Care>
            {
                new Care
                {
                    equipment = "双板",
                    need_edge = 1,
                    biz_type = "雪季养护",
                    member_pick_date = expected.AddHours(15).AddMinutes(42),
                },
            },
        };

        var result = await ctl.SaveCareRecept(order, "session-7");
        var api = (ApiResult<Order?>)((OkObjectResult)result.Result!).Value!;
        Assert.Equal(0, api.code);
        Assert.NotNull(api.data);
        var savedCare = f.NewContext().care.Single(c => c.order_id == api.data!.id);
        Assert.Equal(expected, savedCare.member_pick_date);
    }

    [Theory]
    [InlineData(0, 2, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, null, false)]
    [InlineData(1, null, false)]
    public async Task PlaceCareOrder_PreservesExplicitPickDateAndFallsBackWhenNull(
        int urgent, int? offsetDays, bool expectTodayFallback)
    {
        await using var f = await CoachFixture.Create();
        DateTime? explicitDate = offsetDays.HasValue ? DateTime.Today.AddDays(offsetDays.Value).AddHours(14) : null;
        var draft = new Order
        {
            type = "养护",
            shop = Wanlong,
            valid = 0,
            recepting = 1,
            member_id = CoachFixture.StudentA,
            biz_date = DateTime.Now,
            create_date = DateTime.Now,
            cares = new List<Care>
            {
                new Care
                {
                    equipment = "双板",
                    need_edge = 1,
                    urgent = urgent,
                    biz_type = "雪季养护",
                    valid = 0,
                    create_date = DateTime.Now,
                    member_pick_date = explicitDate,
                },
            },
        };
        f.Db.order.Add(draft);
        await f.Db.SaveChangesAsync();

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        var res = await ctl.PlaceCareOrder(draft.id, "session-7");
        var api = (ApiResult<Order>)((OkObjectResult)res.Result!).Value!;
        Assert.Equal(0, api.code);

        var expected = explicitDate.HasValue
            ? explicitDate.Value.Date
            : (urgent == 1 || expectTodayFallback ? DateTime.Today : DateTime.Today.AddDays(1));
        var stored = f.NewContext().care.Single(c => c.order_id == draft.id);
        Assert.Equal(expected, stored.member_pick_date);
    }

    [Fact]
    public async Task GetOrdersByStaffPaged_ReturnsCareMemberPickDate()
    {
        await using var f = await CoachFixture.Create();
        var pick = DateTime.Today.AddDays(4);
        var order = new Order
        {
            type = "养护",
            shop = Wanlong,
            valid = 1,
            is_test = 0,
            member_id = CoachFixture.StudentA,
            biz_date = DateTime.Now.AddHours(-1),
            create_date = DateTime.Now.AddHours(-1),
            pay_option = "普通",
            cares = new List<Care>
            {
                new Care
                {
                    equipment = "单板",
                    need_wax = 1,
                    need_unwax = 1,
                    biz_type = "雪季养护",
                    common_charge = 168,
                    valid = 1,
                    create_date = DateTime.Now.AddHours(-1),
                    member_pick_date = pick,
                },
            },
        };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        var res = await ctl.GetOrdersByStaffPaged(null, null, "养护", null,
            DateTime.Today.AddDays(-1), DateTime.Today, "session-7", null, pageIndex: 1, pageSize: 50);
        var api = (ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)res.Result!).Value!;
        var item = api.data!.items.Single(o => o.id == order.id);
        Assert.Equal(pick, item.cares.Single().member_pick_date);
    }
}
