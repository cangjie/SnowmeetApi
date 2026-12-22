using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 非雪季养护的项目是固定的：「先双项，晚点寄存」必带修刃 + 热蜡 + 刮蜡，「直接寄存」不带单项服务。
/// 起因：WF_YH_261221_00010 选了先双项，但开单页连续操作丢了联动，只剩修刃，按单项 ¥170 收款（2026-12-22）。
/// 不带 changedField 的重新计价和下单，都要由服务端收敛到固定项目。
/// 夹具：万龙服务中心单项 120 / 双项 168。
/// </summary>
public class CareSummerServicesTests
{
    private sealed class Http : IHttpContextAccessor { public HttpContext? HttpContext { get; set; } = new DefaultHttpContext(); }
    private const string Wanlong = "万龙服务中心";

    private static Care C(string? summer, int edge, int wax, int unwax, int urgent = 0) =>
        new() { equipment = "双板", brand = "品牌", scale = "159", need_edge = edge, need_wax = wax, need_unwax = unwax,
            edge_degree = edge == 1 ? "88" : null, summer = summer, urgent = urgent, biz_type = summer == null ? "雪季养护" : "非雪季养护" };

    private static async Task<(JsonElement care, double charge)> Preview(CoachFixture f, Care care)
    {
        var res = await new CareController(f.NewContext(), f.Config, new Http()).CalcCareCharge(
            new CareController.CalcCareChargeRequest { shop = Wanlong, memberId = CoachFixture.StudentA, care = care }, "session-7");
        var env = Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(res.Result).Value);
        Assert.Equal(0, env.code);
        var data = JsonSerializer.SerializeToElement(env.data);
        return (data.GetProperty("care"), data.GetProperty("commonCharge").GetDouble());
    }

    private static (int, int, int) Services(JsonElement c) =>
        (c.GetProperty("need_edge").GetInt32(), c.GetProperty("need_wax").GetInt32(), c.GetProperty("need_unwax").GetInt32());

    [Fact]
    public async Task Preview_LaterWithOnlyEdge_IsCompletedToTwoItemsAndPrice()
    {
        await using var f = await CoachFixture.Create();
        var (care, charge) = await Preview(f, C("later", 1, 0, 0, urgent: 1));
        Assert.Equal((1, 1, 1), Services(care));
        Assert.Equal(0, care.GetProperty("urgent").GetInt32());
        Assert.Equal("88", care.GetProperty("edge_degree").GetString());   // 店员填的角度不改
        Assert.Equal(168, charge);
    }

    [Fact]
    public async Task Preview_NowWithLeftoverServices_IsCleared()
    {
        await using var f = await CoachFixture.Create();
        var (care, _) = await Preview(f, C("now", 1, 1, 1));
        Assert.Equal((0, 0, 0), Services(care));
    }

    [Fact]
    public async Task Preview_OrdinaryCare_IsUntouched()
    {
        await using var f = await CoachFixture.Create();
        var (care, charge) = await Preview(f, C(null, 1, 0, 0));
        Assert.Equal((1, 0, 0), Services(care));
        Assert.Equal(120, charge);
    }

    [Fact]
    public async Task PlaceOrder_LaterWithOnlyEdge_IsStoredAndChargedAsTwoItems()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        var order = new SnowmeetApi.Models.Order { type = "养护", shop = Wanlong, member_id = CoachFixture.StudentA, valid = 0, recepting = 1, staff_id = 9, code = "YH_20261222_SUMMER" };
        db.order.Add(order); await db.SaveChangesAsync();
        var draft = C("later", 1, 0, 0);
        draft.order_id = order.id; draft.valid = 0;
        db.care.Add(draft); await db.SaveChangesAsync();

        var res = await new OrderController(f.NewContext(), f.Config, new Http()).PlaceCareOrder(order.id, "session-1");
        var env = Assert.IsType<ApiResult<SnowmeetApi.Models.Order>>(Assert.IsType<OkObjectResult>(res.Result).Value);
        Assert.True(env.code == 0, env.message);
        var saved = await f.NewContext().care.AsNoTracking().SingleAsync(c => c.id == draft.id);
        Assert.Equal((1, 1, 1), (saved.need_edge, saved.need_wax, saved.need_unwax));
        Assert.Equal(168, saved.common_charge);
    }
}
