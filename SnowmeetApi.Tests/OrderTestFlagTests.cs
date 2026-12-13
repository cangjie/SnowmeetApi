using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

/// <summary>
/// 订单详情页「设为测试 / 设为营业」（Order/SetOrderTestByStaff）：租赁、养护、餐饮、零售订单，只有系统管理员（职级 ≥300）能改。
/// 测试单不计入营业数据，改标记时跟着改：养护首单标记、万龙 12 月起租赁单的隐匿、餐饮自助收款会话里的测试标记。
/// </summary>
public class OrderTestFlagTests
{
    private const string Wanlong = "万龙服务中心";
    private const string AdminSession = "session-1";     // 会员 1 → 员工 9（职级 300）
    private const string ClerkSession = "session-7";     // 会员 7 → 员工 10（职级 100）
    private static readonly DateTime Now = DateTime.Now;

    private static async Task<int> AddOrder(CoachFixture f, string type, int isTest = 0, string shop = Wanlong,
        DateTime? created = null, bool hide = false, int valid = 1, int? memberId = null, Action<Order>? change = null)
    {
        var o = new Order { type = type, shop = shop, valid = valid, is_test = isTest, hide = hide, member_id = memberId ?? CoachFixture.StudentA,
            biz_date = created ?? Now.AddHours(-1), create_date = created ?? Now.AddHours(-1), pay_option = "普通" };
        change?.Invoke(o);
        f.Db.order.Add(o);
        await f.Db.SaveChangesAsync();
        return o.id;
    }

    private static async Task<(int code, string message)> Set(CoachFixture f, int orderId, bool isTest, string session = AdminSession)
    {
        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        var result = await ctl.SetOrderTestByStaff(orderId, isTest, session);
        var api = (ApiResult<object>)((OkObjectResult)result.Result!).Value!;
        return (api.code, api.message);
    }

    private static Order Saved(CoachFixture f, int id) => f.NewContext().order.AsNoTracking().Single(o => o.id == id);

    private static List<CoreDataModLog> Logs(CoachFixture f, int id, string field = "is_test")
        => f.NewContext().coreDataModLog.AsNoTracking().Where(l => l.key_value == id && l.field_name == field).OrderBy(l => l.id).ToList();

    [Theory]
    [InlineData("租赁")]
    [InlineData("养护")]
    [InlineData("餐饮")]
    [InlineData("零售")]
    public async Task 系统管理员_设为测试再改回营业_各记一条日志(string type)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, type);

        Assert.Equal(0, (await Set(f, id, true)).code);
        Assert.Equal(1, Saved(f, id).is_test);
        Assert.Equal(0, (await Set(f, id, false)).code);
        Assert.Equal(0, Saved(f, id).is_test);

        var logs = Logs(f, id);
        Assert.Equal(new[] { "0→1", "1→0" }, logs.Select(l => l.prev_value + "→" + l.current_value));
        Assert.All(logs, l => Assert.Equal(9, l.staff_id));
    }

    [Theory]
    [InlineData(100, ClerkSession)]
    [InlineData(200, ClerkSession)]
    [InlineData(299, ClerkSession)]
    [InlineData(100, "session-not-exist")]
    public async Task 职级不到300或会话无效_拒绝_订单不变(int level, string session)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var clerk = f.Db.staff.Single(s => s.id == 10);
        clerk.title_level = level;
        await f.Db.SaveChangesAsync();
        int id = await AddOrder(f, "租赁");

        var (code, message) = await Set(f, id, true, session);

        Assert.Equal(1, code);
        Assert.Equal("没有权限", message);
        Assert.Equal(0, Saved(f, id).is_test);
        Assert.Empty(Logs(f, id));
    }

    [Fact]
    public async Task 已经是目标状态_成功返回_不记日志()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "零售", isTest: 1);

        Assert.Equal(0, (await Set(f, id, true)).code);
        Assert.Empty(Logs(f, id));
    }

    [Theory]
    [InlineData("雪票", 1)]
    [InlineData("内部养护", 1)]
    [InlineData("租赁", 0)]          // 作废的订单
    public async Task 不支持的类型或作废订单_拒绝(string type, int valid)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, type, valid: valid);

        Assert.Equal(1, (await Set(f, id, true)).code);
        Assert.Equal(0, Saved(f, id).is_test);
    }

    [Fact]
    public async Task 养护单改标记_顾客养护首单标记跟着改()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        Action<Order> withCare = o => o.cares.Add(new Care { equipment = "双板", valid = 1, create_date = Now, biz_type = "雪季养护" });
        int first = await AddOrder(f, "养护", created: Now.AddDays(-5), change: withCare);
        int second = await AddOrder(f, "养护", created: Now.AddDays(-1), change: withCare);
        await CareFirstOrderService.ReconcileAsync(f.NewContext(), CoachFixture.StudentA);
        int? Mark() => f.NewContext().memberCareFirstOrder.AsNoTracking().Single(r => r.member_id == CoachFixture.StudentA).order_id;
        Assert.Equal(first, Mark());

        await Set(f, first, true);
        Assert.Equal(second, Mark());

        await Set(f, first, false);
        Assert.Equal(first, Mark());
    }

    [Fact]
    public async Task 万龙12月起的租赁单设为测试_隐匿_改回营业仍隐匿()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "租赁", created: new DateTime(2026, 12, 5));

        await Set(f, id, true);
        Assert.True(Saved(f, id).hide);
        Assert.Single(Logs(f, id, "hide"));

        await Set(f, id, false);
        Assert.True(Saved(f, id).hide);     // 是否重新显示、分账由关单规则和人工决定，这里不自动放开
    }

    [Theory]
    [InlineData(Wanlong, "2026-11-20")]          // 12 月以前
    [InlineData("崇礼旗舰店", "2026-12-05")]      // 不是万龙
    public async Task 其他租赁单设为测试_不动隐匿(string shop, string created)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "租赁", shop: shop, created: DateTime.Parse(created));

        await Set(f, id, true);

        Assert.False(Saved(f, id).hide);
    }

    [Fact]
    public async Task 已经自动分账成功的单_设为测试也不隐匿()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "租赁", created: new DateTime(2026, 12, 5));
        f.Db.orderShare.Add(new OrderShare { id = 71, order_id = id, relation_id = 4, amount = 30, valid = true, auto_share = true });
        f.Db.paymentShare.Add(new PaymentShare { id = 711, share_id = 71, payment_id = 1, out_trade_no = "A", amount = 30,
            valid = true, success = true, submit_time = Now, response_time = Now });
        await f.Db.SaveChangesAsync();

        Assert.Equal(0, (await Set(f, id, true)).code);

        Assert.Equal(1, Saved(f, id).is_test);
        Assert.False(Saved(f, id).hide);
    }

    // 别处开着的详情页拿着旧数据整单保存（改备注、改联系人），不能把管理员改过的标记写回去。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 整单保存的接口_不改测试标记(bool withDetail)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "零售");
        var stale = Saved(f, id);                       // 页面打开时读到的：营业订单
        await Set(f, id, true);                         // 之后管理员改成了测试
        stale.memo = "旧页面保存的备注";

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        if (withDetail) await ctl.UpdateOrderWithDetailByStaff(stale, "零售详情页修改", AdminSession);
        else await ctl.UpdateOrderByStaff(stale, "零售详情页修改顾客信息", AdminSession);

        var saved = Saved(f, id);
        Assert.Equal("旧页面保存的备注", saved.memo);
        Assert.Equal(1, saved.is_test);
    }

    [Theory]
    [InlineData("{\"version\":2,\"tables\":[{\"tableNo\":\"厅1\"}],\"isTest\":false}")]
    [InlineData(null)]
    public async Task 餐饮自助收款订单_会话里的测试标记一起改(string? tablesJson)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        int id = await AddOrder(f, "餐饮", change: o => { o.order_source = RestaurantOrder.OrderSource; o.source_order_no = "rs_v_test"; });
        f.Db.restaurantSelfPaySession.Add(new RestaurantSelfPaySession { code = "rs_v_test", staff_id = 9, order_id = id,
            tables_json = tablesJson, expire_date = Now.AddHours(1) });
        await f.Db.SaveChangesAsync();

        await Set(f, id, true);

        var session = f.NewContext().restaurantSelfPaySession.AsNoTracking().Single(s => s.order_id == id);
        using var doc = JsonDocument.Parse(session.tables_json!);
        Assert.True(doc.RootElement.GetProperty("isTest").GetBoolean());
        if (tablesJson != null) Assert.Equal("厅1", doc.RootElement.GetProperty("tables")[0].GetProperty("tableNo").GetString());
    }
}
