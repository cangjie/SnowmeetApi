using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using System.Text.Json;

namespace SnowmeetApi.Tests;

public class CareAdditionalOldCouponTests
{
    [Fact]
    public async Task AdditionalEquipmentGetsOneSupplementSelectedAndRetryDoesNotIssueAgain()
    {
        await using var f = await CoachFixture.Create();
        var template = await f.Db.ticketTemplate.AsTracking().SingleAsync(t => t.id == 16);
        template.biz_type = "养护"; template.available_days = 30;
        var order = new Order { shop = "万龙服务中心", type = "养护", member_id = CoachFixture.StudentA, valid = 0, recepting = 1,
            cares = new List<Care> { new() { equipment = "双板", ticket_code = "ORIGINAL", need_edge = 1 }, new() { equipment = "单板", need_edge = 1 } } };
        f.Db.order.Add(order);
        f.Db.ticket.Add(new Ticket { code = "ORIGINAL", name = "老顾客券", open_id = "mini-3", member_id = CoachFixture.StudentA,
            template_id = 16, biz_type = "养护", valid = 1, is_active = 1 });
        await f.Db.SaveChangesAsync();
        int careId = order.cares[1].id;
        var method = typeof(CareController).GetMethod("SupplementOldCustomerCoupon");
        Assert.NotNull(method);
        await using var db = f.NewContext();
        var ctl = new CareController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        async Task<ApiResult<Ticket?>> Invoke()
        {
            var task = (Task<ActionResult<ApiResult<Ticket?>>>)method!.Invoke(ctl, new object[] { order.id, careId, "session-7", "wechat_mini_openid" })!;
            return (ApiResult<Ticket?>)((OkObjectResult)(await task).Result!).Value!;
        }
        var first = await Invoke();
        Assert.Equal(0, first.code);
        Assert.NotNull(first.data);
        Assert.NotEqual("ORIGINAL", first.data!.code);
        Assert.Equal("养护开单补发老顾客券:" + careId, first.data.create_memo);
        Assert.Equal(first.data.code, (await Invoke()).data!.code);
        await using var read = f.NewContext();
        Assert.Equal(2, await read.ticket.CountAsync(t => t.member_id == CoachFixture.StudentA && t.template_id == 16));
        Assert.Equal(first.data.code, (await read.care.SingleAsync(c => c.id == careId)).ticket_code);
    }

    [Theory]
    [InlineData("SUPPLEMENT", false)]
    [InlineData("ORIGINAL", true)]
    [InlineData(null, true)]
    public async Task DeletingDraftEquipmentDeletesOnlyItsCurrentlySelectedSupplement(string? selectedCode, bool keepSupplement)
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { shop = "万龙服务中心", type = "养护", member_id = CoachFixture.StudentA, valid = 0, recepting = 1,
            cares = new List<Care> { new() { equipment = "双板", ticket_code = "ORIGINAL" }, new() { equipment = "单板", ticket_code = "SUPPLEMENT" } } };
        f.Db.order.Add(order);
        await f.Db.SaveChangesAsync();
        int removedId = order.cares[1].id;
        f.Db.ticket.AddRange(
            new Ticket { code = "ORIGINAL", name = "老顾客券", open_id = "mini-3", member_id = CoachFixture.StudentA, template_id = 16, valid = 1, is_active = 1 },
            new Ticket { code = "SUPPLEMENT", name = "老顾客券", open_id = "mini-3", member_id = CoachFixture.StudentA, template_id = 16, valid = 1, is_active = 1,
                biz_type = "养护", biz_id = order.id, create_memo = "养护开单补发老顾客券:" + removedId });
        await f.Db.SaveChangesAsync();
        string json = $$"""
            {"id":{{order.id}},"shop":"万龙服务中心","type":"养护","member_id":3,"valid":0,"recepting":1,
             "cares":[{"id":{{order.cares[0].id}},"order_id":{{order.id}},"equipment":"双板","ticket_code":"ORIGINAL"}],
             "removedCareCoupons":[{"careId":{{removedId}},"ticketCode":{{JsonSerializer.Serialize(selectedCode)}}}]}
            """;
        var posted = JsonSerializer.Deserialize<Order>(json)!;
        Assert.Equal(removedId, Assert.Single(posted.removedCareCoupons!).careId);
        Assert.Equal(selectedCode, posted.removedCareCoupons![0].ticketCode);
        await using var db = f.NewContext();
        var savedTicket = await db.ticket.SingleAsync(t => t.code == "SUPPLEMENT");
        Assert.Equal(order.id, savedTicket.biz_id);
        Assert.Equal(CoachFixture.StudentA, (await db.order.SingleAsync(o => o.id == order.id)).member_id);
        Assert.False(await db.care.AnyAsync(c => c.id != removedId && c.ticket_code == "SUPPLEMENT"));
        Assert.False(await db.discount.AnyAsync(d => d.ticket_code == "SUPPLEMENT"));
        var ctl = new CareController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var result = await ctl.SaveCareRecept(posted, "session-7");
        Assert.Equal(0, ((ApiResult<Order?>)((OkObjectResult)result.Result!).Value!).code);
        await using var read = f.NewContext();
        Assert.True(await read.ticket.AnyAsync(t => t.code == "ORIGINAL"));
        Assert.Equal(keepSupplement, await read.ticket.AnyAsync(t => t.code == "SUPPLEMENT"));
        Assert.False(await read.care.AnyAsync(c => c.id == removedId));
    }
}
