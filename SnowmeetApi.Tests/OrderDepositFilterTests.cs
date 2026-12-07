using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class OrderDepositFilterTests
{
    [Theory]
    [InlineData("租赁")]
    [InlineData("养护")]
    public async Task 储值筛选在分页与汇总前执行_和列表标签口径一致(string type)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var now = DateTime.Now;
        Order Make(string status, int valid, string method, int n) => new()
        {
            type = type, shop = "万龙服务中心", valid = 1, is_test = 0, member_id = CoachFixture.StudentA,
            biz_date = now.AddMinutes(-n), create_date = now.AddMinutes(-n), pay_option = "普通", dealed = 1,
            payments = new() { new OrderPayment { pay_method = method, status = status, valid = valid, amount = 50 } }
        };
        var paidA = Make("支付成功", 1, "储值支付", 1);
        var paidB = Make("支付成功", 1, "储值支付", 2);
        paidB.payments[0].refunds.Add(new OrderPaymentRefund { amount = 50, state = 1, refund_id = "deposit-refund" });
        var pending = Make("待支付", 1, "储值支付", 3);
        var invalid = Make("支付成功", 0, "储值支付", 4);
        var other = Make("支付成功", 1, "微信支付", 5);
        var orders = new[] { paidA, paidB, pending, invalid, other };
        if (type == "养护")
            foreach (var o in orders) o.cares.Add(new Care { valid = 1, equipment = "双板", biz_type = "雪季养护", common_charge = 50 });
        f.Db.order.AddRange(orders); await f.Db.SaveChangesAsync();

        async Task<OrderController.PagedOrderResult> Query(bool? filter, int page = 1)
        {
            var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
            var response = await ctl.GetOrdersByStaffPaged(null, null, type, null, now.AddDays(-2), now.AddDays(1),
                "session-7", null, pageIndex: page, pageSize: 1, hasDeposit: filter);
            var api = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            Assert.Equal(0, api.code);
            return api.data!;
        }

        var all = await Query(null);
        Assert.Equal(5, all.total);
        Assert.Null(all.depositFilterApplied);
        var first = await Query(true);
        var second = await Query(true, 2);
        Assert.True(first.depositFilterApplied);
        Assert.Equal(2, first.total);
        Assert.Equal(first.total, second.total);
        Assert.Equal(new[] { paidA.id, paidB.id }.OrderBy(x => x),
            first.items.Concat(second.items).Select(o => o.id).OrderBy(x => x));
        if (type == "养护")
        {
            Assert.Equal(50, first.totalEarnAmount);
            Assert.Equal(first.totalEarnAmount, second.totalEarnAmount);
        }
        var without = await Query(false);
        Assert.True(without.depositFilterApplied);
        Assert.Equal(3, without.total);
        Assert.Contains(Assert.Single(without.items).id, new[] { pending.id, invalid.id, other.id });
    }
}
