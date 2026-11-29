using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using Xunit;

namespace SnowmeetApi.Tests;

public class CareMemoHistoryTests
{
    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private const string Clerk = "session-7";      // 店员（职级 100，staff 10）
    private const string Customer = "session-3";   // 普通顾客

    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static OrderController OrderCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    private static async Task<(int orderId, int careId)> PlaceOrderAsync(CoachFixture f)
    {
        var draft = new Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
                    equipment = "双板",
                    brand = "APO",
                    scale = "178",
                    need_wax = 1,
                    need_unwax = 1
                }
            }
        };
        var saved = ((ApiResult<Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft, Clerk)).Result!).Value!).data!;
        var placed = ((ApiResult<Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved.id, Clerk)).Result!).Value!).data!;
        int careId = await f.NewContext().care.AsNoTracking().Where(c => c.order_id == placed.id).Select(c => c.id).SingleAsync();
        return (placed.id, careId);
    }

    [Fact]
    public void Build_FiltersByTableAndField_NormalizesNulls_AndOrdersNewestFirst()
    {
        DateTime t0 = new(2026, 11, 29, 10, 0, 0);
        Staff clerk = new() { id = 10, name = "王店员" };
        var logs = new List<CoreDataModLog>
        {
            // 空等价改动（null -> "" / "null" -> "  "）：不计入历史
            new() { id = 1, table_name = "care", field_name = "memo", prev_value = null, current_value = "null", create_date = t0 },
            // 同表别的字段：忽略
            new() { id = 2, table_name = "Care", field_name = "brand", prev_value = "APO", current_value = "Atomic", create_date = t0.AddMinutes(1) },
            // 别的表的 memo：忽略
            new() { id = 3, table_name = "Order", field_name = "memo", prev_value = "", current_value = "订单备注", create_date = t0.AddMinutes(2) },
            // 两条真实改动：先写入的 id=4，后写入的 id=5（同一时刻靠 id 倒序）
            new() { id = 4, table_name = "Care", field_name = "memo", prev_value = null, current_value = "  板底划痕 ", staff_id = 10, staff = clerk, scene = "养护订单详情页修改装备信息", create_date = t0.AddMinutes(5) },
            new() { id = 5, table_name = "care", field_name = "memo", prev_value = "板底划痕", current_value = "", staff_id = null, scene = "养护订单详情页修改装备信息", create_date = t0.AddMinutes(5) },
        };

        var items = CareMemoHistoryRules.Build("care", logs);

        Assert.Equal(2, items.Count);
        Assert.Equal(("板底划痕", "", "未记录"), (items[0].from, items[0].to, items[0].staffName));
        Assert.Equal(("", "板底划痕", "王店员"), (items[1].from, items[1].to, items[1].staffName));
    }

    [Fact]
    public async Task GetCareMemoHistory_ReturnsNewestFirst_AndValidatesAuthAndCareId()
    {
        await using var f = await CoachFixture.Create();
        var (_, careId) = await PlaceOrderAsync(f);

        // 1. "" -> "板底有划痕" -> "板底有深划痕" -> 清空 ""
        foreach (string? nextMemo in new[] { "板底有划痕", "板底有深划痕", "" })
        {
            Care current = await f.NewContext().care.AsNoTracking().SingleAsync(c => c.id == careId);
            current.memo = nextMemo;
            var saveRes = (ApiResult<Care>)((OkObjectResult)(await CareCtl(f).UpdateCareByStaff(current, "养护订单详情页修改装备信息", Clerk)).Result!).Value!;
            Assert.Equal(0, saveRes.code);
        }

        var histRes = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetCareMemoHistory(careId, Clerk)).Result!).Value!;
        Assert.Equal(0, histRes.code);
        var items = histRes.data!;
        Assert.Equal(3, items.Count);
        Assert.Equal(new[]
        {
            ("板底有深划痕", "", "店员"),
            ("板底有划痕", "板底有深划痕", "店员"),
            ("", "板底有划痕", "店员")
        }, items.Select(i => (i.from, i.to, i.staffName)).ToArray());

        // 非员工拒绝、不存在的装备报错
        var nonStaff = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetCareMemoHistory(careId, Customer)).Result!).Value!;
        Assert.Equal(1, nonStaff.code);
        var missing = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetCareMemoHistory(999999, Clerk)).Result!).Value!;
        Assert.Equal(1, missing.code);
    }

    [Fact]
    public async Task GetOrderMemoHistory_ReturnsNewestFirst_AndValidatesAuthAndOrderId()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PlaceOrderAsync(f);

        foreach (string nextMemo in new[] { "下午三点取", "改约明天早上", "" })
        {
            Order current = await f.NewContext().order.AsNoTracking().SingleAsync(o => o.id == orderId);
            current.memo = nextMemo;
            var saveRes = (ApiResult<Order>)((OkObjectResult)(await OrderCtl(f).UpdateOrderByStaff(current, "养护订单详情页修改备注", Clerk)).Result!).Value!;
            Assert.Equal(0, saveRes.code);
        }

        var histRes = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetOrderMemoHistory(orderId, Clerk)).Result!).Value!;
        Assert.Equal(0, histRes.code);
        var items = histRes.data!;
        Assert.Equal(3, items.Count);
        Assert.Equal(new[]
        {
            ("改约明天早上", "", "店员"),
            ("下午三点取", "改约明天早上", "店员"),
            ("", "下午三点取", "店员")
        }, items.Select(i => (i.from, i.to, i.staffName)).ToArray());

        var nonStaff = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetOrderMemoHistory(orderId, Customer)).Result!).Value!;
        Assert.Equal(1, nonStaff.code);
        var missing = (ApiResult<List<CareMemoHistoryItem>?>)((OkObjectResult)(await CareCtl(f).GetOrderMemoHistory(999999, Clerk)).Result!).Value!;
        Assert.Equal(1, missing.code);
    }
}
