using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 养护与租赁订单条件查询下推等价性与 SQL 形态测试。
/// </summary>
public class OrderFilterPushdownTests
{
    private const string Wanlong = "万龙服务中心";
    private const string Flagship = "崇礼旗舰店";
    private static readonly DateTime DayStart = new(2026, 12, 10, 0, 0, 0);
    private static readonly DateTime DayEnd = new(2026, 12, 12, 0, 0, 0);

    [Fact]
    public void 日期区间与下推谓词不生成CONVERT或LTRIM()
    {
        using var db = new SnowmeetApi.Data.ApplicationDBContext(
            new DbContextOptionsBuilder<SnowmeetApi.Data.ApplicationDBContext>()
                .UseSqlServer("Server=.;Database=dummy;Trusted_Connection=True;")
                .Options);

        string careSql = db.order
            .Where(o => o.valid == 1 && o.type == "养护" && o.shop == Wanlong)
            .WhereBizDateInRange(DayStart, DayEnd)
            .WhereCommonOrderFilters("养护", isTest: false, isPackage: true, isEntertain: true,
                haveDiscount: true, haveWarranty: true, hasDeposit: true, keyword: "打蜡")
            .ToQueryString();

        Assert.DoesNotContain("CONVERT(date", careSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LTRIM", careSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RTRIM", careSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[o].[is_test]", careSql);
        Assert.Contains("[o].[is_package]", careSql);
        Assert.Contains("order_payment", careSql);
        Assert.Contains("discount", careSql);

        string rentSql = db.order
            .Where(o => o.valid == 1 && o.type == "租赁" && o.shop == Flagship)
            .WhereBizDateInRange(DayStart, DayEnd)
            .WhereCloseDateInRange(DayStart, DayEnd)
            .WhereCommonOrderFilters("租赁", isTest: false, isPackage: false, isEntertain: false,
                haveDiscount: false, haveWarranty: null, hasDeposit: false, keyword: "雪鞋")
            .ToQueryString();

        Assert.DoesNotContain("CONVERT(date", rentSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LTRIM(RTRIM([o].[type]))", rentSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LTRIM(RTRIM([o].[shop]))", rentSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[o].[close_date] >=", rentSql);
        Assert.Contains("[o].[close_date] <", rentSql);
    }

    [Fact]
    public async Task 日期半开区间边界与极值安全()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        f.Db.order.AddRange(
            new Order { id = 8101, type = "养护", shop = Wanlong, valid = 1, biz_date = DayStart.AddSeconds(-1), create_date = DayStart, pay_option = "普通" },
            new Order { id = 8102, type = "养护", shop = Wanlong, valid = 1, biz_date = DayStart, create_date = DayStart, pay_option = "普通" },
            new Order { id = 8103, type = "养护", shop = Wanlong, valid = 1, biz_date = DayEnd.AddHours(23).AddMinutes(59).AddSeconds(59), create_date = DayEnd, pay_option = "普通" },
            new Order { id = 8104, type = "养护", shop = Wanlong, valid = 1, biz_date = DayEnd.AddDays(1), create_date = DayEnd.AddDays(1), pay_option = "普通" }
        );
        await f.Db.SaveChangesAsync();

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        var ranged = await ctl.GetCommonOrders(null, null, null, null, "养护", DayStart, DayEnd);
        Assert.Equal(new[] { 8103, 8102 }, ranged.Select(o => o.id).ToArray());

        var unbounded = await ctl.GetCommonOrders(null, null, null, null, "养护", null, DateTime.MaxValue);
        Assert.Equal(4, unbounded.Count);
    }

    [Fact]
    public async Task 养护与租赁下推条件与原内存过滤完全等价()
    {
        await using var f = await CoachFixture.Create(withPricing: false);

        // 养护 4 单：覆盖测试单、复合单、招待(care级)、质保(valid=1 vs valid=0)、减免、储值、关键词(order/care/task)
        f.Db.order.AddRange(
            new Order
            {
                id = 8201, type = "养护", shop = Wanlong, valid = 1, is_test = 0, is_package = 1, entertain = 0,
                biz_date = DayStart.AddHours(10), create_date = DayStart.AddHours(10), pay_option = "普通", memo = "订单备注A",
                cares = new List<Care> { new Care { valid = 1, entertain = true, warranty = true, memo = "板面划伤" } },
                discounts = new List<Discount> { new Discount { valid = 1, amount = 20, biz_type = "养护" } },
                payments = new List<OrderPayment> { new OrderPayment { valid = 1, status = "支付成功", pay_method = "储值支付", amount = 100 } }
            },
            new Order
            {
                id = 8202, type = "养护", shop = Flagship, valid = 1, is_test = 1, is_package = 0, entertain = 1,
                biz_date = DayStart.AddHours(11), create_date = DayStart.AddHours(11), pay_option = "普通", memo = "测试单",
                cares = new List<Care>
                {
                    new Care { valid = 1, entertain = false, warranty = false, tasks = new List<CareTask> { new CareTask { valid = 1, memo = "手工打蜡" } } },
                    new Care { valid = 0, warranty = true, memo = "已作废装备" }
                }
            }
        );

        // 租赁 2 单：覆盖招待(rental级/retail级/未提交appending不计)、减免、储值、关键词(rental/rentItem/detail)
        f.Db.order.AddRange(
            new Order
            {
                id = 8301, type = "租赁", shop = Flagship, valid = 1, is_test = 0, is_package = 0, entertain = 0,
                biz_date = DayStart.AddHours(9), close_date = DayEnd.AddHours(18), create_date = DayStart.AddHours(9), pay_option = "普通",
                rentals = new List<Rental>
                {
                    new Rental
                    {
                        valid = 1, entertain = true, memo = "VIP招待",
                        rentItems = new List<RentItem> { new RentItem { valid = 1, memo = "单板雪鞋" } },
                        details = new List<RentalDetail> { new RentalDetail { valid = 1, memo = "首日租金" } }
                    }
                },
                payments = new List<OrderPayment> { new OrderPayment { valid = 1, status = "支付成功", pay_method = "储值支付", amount = 200 } }
            },
            new Order
            {
                id = 8302, type = "租赁", shop = Wanlong, valid = 1, is_test = 0, is_package = 1, entertain = 0,
                biz_date = DayStart.AddHours(12), create_date = DayStart.AddHours(12), pay_option = "普通",
                rentals = new List<Rental>
                {
                    new Rental { valid = 1, appending = true, entertain = true, memo = "未提交草稿" }
                },
                retails = new List<Retail> { new Retail { valid = 1, order_type = "招待" } },
                discounts = new List<Discount> { new Discount { valid = 1, amount = 50, biz_type = "租赁" } }
            }
        );
        await f.Db.SaveChangesAsync();

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());

        // 养护验证
        var care1 = await ctl.GetCommonOrders(null, Wanlong, null, null, "养护", DayStart, DayEnd,
            isTest: false, isEntertain: true, isPackage: true, haveDiscount: true, haveWarranty: true, hasDeposit: true, keyword: "板面");
        Assert.Equal(new[] { 8201 }, care1.Select(o => o.id).ToArray());

        var care2 = await ctl.GetCommonOrders(null, null, null, null, "养护", DayStart, DayEnd,
            isTest: true, haveWarranty: false, hasDeposit: false, keyword: "打蜡");
        Assert.Equal(new[] { 8202 }, care2.Select(o => o.id).ToArray());

        // 已作废装备的质保不应命中
        var careInvalidWarranty = await ctl.GetCommonOrders(null, null, null, null, "养护", DayStart, DayEnd,
            isTest: true, haveWarranty: true);
        Assert.Empty(careInvalidWarranty);

        // 租赁验证
        var rent1 = await ctl.GetCommonOrders(null, Flagship, null, null, "租赁", DayStart, DayEnd,
            isTest: false, isEntertain: true, closeStartDate: DayEnd, closeEndDate: DayEnd, hasDeposit: true, keyword: "雪鞋");
        Assert.Equal(new[] { 8301 }, rent1.Select(o => o.id).ToArray());

        var rent2 = await ctl.GetCommonOrders(null, Wanlong, null, null, "租赁", DayStart, DayEnd,
            isTest: false, isEntertain: true, isPackage: true, haveDiscount: true, hasDeposit: false);
        Assert.Equal(new[] { 8302 }, rent2.Select(o => o.id).ToArray());

        // 未提交 appending 租赁的备注不应命中
        var rentDraftKeyword = await ctl.GetCommonOrders(null, Wanlong, null, null, "租赁", DayStart, DayEnd, keyword: "未提交草稿");
        Assert.Empty(rentDraftKeyword);
    }
}
