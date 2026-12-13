using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using System.Text.Json;

namespace SnowmeetApi.Tests;

// 顾客扫码报到后，店员开好的单不需要顾客在手机上付款（招待、质保、0 元、线下收款）时，
// 顾客端轮询结果里要带上这张单的内容；stage 保持原值，旧版小程序不受影响。
public class ReceptCheckinDoneOrderTests
{
    private const int MemberId = CoachFixture.StudentA;
    private const string Session = "session-3";

    private static readonly string Code = ReceptCheckinRules.BuildCode("abcdefghij", 100);

    private static async Task<CoachFixture> Setup(DateTime scanTime)
    {
        var f = await CoachFixture.Create(withPricing: false);
        await using var db = f.NewContext();
        db.scanQrCode.Add(new ScanQrCode
        {
            id = 100, code = Code, platform = "wechat_mini", scene = "店铺接待", purpose = "顾客扫码进小程序",
            staff_id = 9, scaned = 1, scaner_member_id = MemberId, scaner_openid = "mini-3",
            cell = "13800001003", scan_time = scanTime, expire_time = scanTime.AddMinutes(2)
        });
        await db.SaveChangesAsync();
        return f;
    }

    private static Order CareOrder(DateTime bizDate, Action<Order>? change = null)
    {
        var order = new Order
        {
            code = "WF_YH_261213_00001", type = "养护", shop = "万龙服务中心", member_id = MemberId,
            staff_id = 9, valid = 1, dealed = 1, recepting = 0, pay_option = "招待", total_amount = 0,
            biz_date = bizDate, create_date = bizDate,
            cares = new List<Care>
            {
                new Care
                {
                    equipment = "双板", brand = "Salomon", scale = "170", need_edge = 1, edge_degree = "89",
                    need_wax = 1, need_unwax = 1, with_bag = true, with_pole = true, entertain = true,
                    member_pick_date = bizDate.Date, task_flow_code = "261213-00001-01", valid = 1,
                    memo = "店员内部备注"
                }
            }
        };
        change?.Invoke(order);
        return order;
    }

    private static async Task Add(CoachFixture f, params Order[] orders)
    {
        await using var db = f.NewContext();
        db.order.AddRange(orders);
        await db.SaveChangesAsync();
    }

    private static QrCodeController Controller(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor());

    private static QrCodeController.ReceptCheckinView View(ActionResult<ApiResult<QrCodeController.ReceptCheckinView>> result)
    {
        var body = Assert.IsType<ApiResult<QrCodeController.ReceptCheckinView>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(0, body.code);
        return body.data!;
    }

    private static async Task<QrCodeController.ReceptCheckinView> Poll(CoachFixture f)
        => View(await Controller(f).GetReceptCheckinByCustomer(Code, Session));

    [Fact]
    public async Task 招待养护单开好后轮询结果带上订单内容()
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2)));

        var view = await Poll(f);

        // 旧版小程序只认原有的 stage，不能换成新值
        Assert.Equal(ReceptCheckinRules.CUSTOMER_WAITING, view.stage);
        Assert.Null(view.paymentId);
        var order = Assert.IsType<ReceptCheckinOrder>(view.order);
        Assert.Equal("WF_YH_261213_00001", order.code);
        Assert.Equal("养护", order.type);
        Assert.Equal("万龙服务中心", order.shop);
        Assert.Equal("招待", order.payOption);
        Assert.Equal(0, order.totalAmount);
        var care = Assert.Single(order.cares);
        Assert.Equal("双板", care.equipment);
        Assert.Equal("Salomon", care.brand);
        Assert.Equal("170", care.scale);
        Assert.Equal(1, care.need_edge);
        Assert.Equal("89", care.edge_degree);
        Assert.Equal(1, care.need_wax);
        Assert.Equal(1, care.need_unwax);
        Assert.True(care.with_bag);
        Assert.True(care.with_pole);
        Assert.True(care.entertain);
        Assert.Equal("261213-00001-01", care.task_flow_code);
        // 店员备注不给顾客
        Assert.DoesNotContain("店员内部备注", JsonSerializer.Serialize(order,
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task 重新打开报到页也能看到开好的单()
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2)));

        var view = View(await Controller(f).ScanReceptCheckin(Code, Session));

        Assert.NotNull(view.order);
    }

    [Fact]
    public async Task 等了超过60分钟才刷新仍能看到开好的单()
    {
        DateTime scan = DateTime.Now.AddMinutes(-90);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(30)));

        var view = await Poll(f);

        Assert.NotNull(view.order);
    }

    [Theory]
    [InlineData("还没生效")]
    [InlineData("已作废")]
    [InlineData("别人的单")]
    [InlineData("扫码前开的")]
    [InlineData("第二天开的")]
    [InlineData("雪票")]
    [InlineData("顾客自助下的")]
    public async Task 不是这次接待开好的单不带出来(string kind)
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2), o =>
        {
            if (kind == "还没生效") o.dealed = 0;
            if (kind == "已作废") o.valid = 0;
            if (kind == "别人的单") o.member_id = CoachFixture.StudentB;
            if (kind == "扫码前开的") o.biz_date = scan.AddMinutes(-1);
            if (kind == "第二天开的") o.biz_date = scan.AddHours(13);
            if (kind == "雪票") o.type = "雪票";
            if (kind == "顾客自助下的") o.staff_id = null;
        }));

        var view = await Poll(f);

        Assert.Equal(ReceptCheckinRules.CUSTOMER_WAITING, view.stage);
        Assert.Null(view.order);
    }

    [Fact]
    public async Task 还有待支付款时照旧去付款_不带订单内容()
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(1)));
        await Add(f, CareOrder(scan.AddMinutes(2), o => { o.code = "WF_YH_261213_00002"; o.dealed = 0; o.pay_option = "普通"; }));
        int paymentId;
        await using (var db = f.NewContext())
        {
            var unpaid = await db.order.SingleAsync(o => o.code == "WF_YH_261213_00002");
            var payment = new OrderPayment
            {
                order_id = unpaid.id, pay_method = "微信支付", status = "待支付", amount = 100, valid = 1,
                create_date = scan.AddMinutes(3)
            };
            db.orderPayment.Add(payment);
            await db.SaveChangesAsync();
            paymentId = payment.id;
        }

        var view = await Poll(f);

        Assert.Equal(ReceptCheckinRules.CUSTOMER_WEPAY, view.stage);
        Assert.Equal(paymentId, view.paymentId);
        Assert.Null(view.order);
    }

    // 租赁下单和「确认生效」都不会把 recepting 归 0，生效与否只看 dealed
    [Fact]
    public async Task 租赁招待单确认生效后能带出_只列有效的租赁名称()
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2), o =>
        {
            o.type = "租赁"; o.recepting = 1; o.cares = new List<Care>();
            o.rentals = new List<Rental> { new() { name = "双板套餐", valid = 1 }, new() { name = "删掉的", valid = 0 } };
        }));

        var order = Assert.IsType<ReceptCheckinOrder>((await Poll(f)).order);

        Assert.Equal("租赁", order.type);
        Assert.Equal(new[] { "双板套餐" }, order.itemNames);
        Assert.Empty(order.cares);
    }

    [Fact]
    public async Task 零售单只列有效的商品名称()
    {
        DateTime scan = DateTime.Now.AddMinutes(-5);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2), o =>
        {
            o.type = "零售"; o.cares = new List<Care>();
            o.retails = new List<Retail> { new() { retail_type = "雪蜡", valid = 1 }, new() { retail_type = "删掉的", valid = 0 } };
        }));

        var order = Assert.IsType<ReceptCheckinOrder>((await Poll(f)).order);

        Assert.Equal(new[] { "雪蜡" }, order.itemNames);
    }

    [Fact]
    public async Task 同一次接待开了两张取最新的一张()
    {
        DateTime scan = DateTime.Now.AddMinutes(-10);
        await using var f = await Setup(scan);
        await Add(f, CareOrder(scan.AddMinutes(2)));
        await Add(f, CareOrder(scan.AddMinutes(5), o => o.code = "WF_YH_261213_00002"));

        var view = await Poll(f);

        Assert.Equal("WF_YH_261213_00002", view.order!.code);
    }
}
