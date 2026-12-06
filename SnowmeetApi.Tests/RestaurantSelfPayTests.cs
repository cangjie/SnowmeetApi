using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Controllers.Order;
namespace SnowmeetApi.Tests;
public class RestaurantSelfPayTests
{
    private static RestaurantSelfPayController C(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    private static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    [Fact]
    public async Task NewCustomerCanSkipPhoneAndPayMultipleTablesOnce()
    {
        await using var f = await CoachFixture.Create();
        Assert.Equal(0, R(await C(f).Create(new(), "session-1")).code);
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code }, "session-new")).code);
        Assert.Equal(1, R(await C(f).Scan(new() { code = s.code }, "session-3")).code);
        Assert.Equal(0, R(await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅1", amount = 12 }, new() { tableNo = "卡2" } } }, "session-1")).code);
        var body = new RestaurantSelfPayController.SubmitBody { code = s.code, amounts = new() { 12.5m, 20m } };
        Assert.Equal(0, R(await C(f).Submit(body, "session-new")).code);
        Assert.Equal(0, R(await C(f).Submit(body, "session-new")).code);
        var db = f.NewContext(); s = await db.restaurantSelfPaySession.SingleAsync();
        var order = await db.order.SingleAsync(o => o.id == s.order_id);
        Assert.NotNull(order.member_id); Assert.Equal(s.member_id, order.member_id);
        var member = await db.memberSocialAccount.Where(x => x.member_id == order.member_id).ToListAsync();
        Assert.Contains(member, x => x.type == "wechat_mini_openid" && x.num == "mini-new");
        Assert.DoesNotContain(member, x => x.type == "cell" && x.valid == 1);
        var lines = await db.restaurantOrder.Where(x => x.order_id == order.id).OrderBy(x => x.id).ToListAsync();
        Assert.Equal(2, lines.Count); Assert.Equal(12.5m, lines[0].amount); Assert.Equal(20m, lines[1].amount);
        var payment = Assert.Single(await db.orderPayment.Where(x => x.order_id == order.id).ToListAsync());
        Assert.Equal(32.5, payment.amount); Assert.Equal(15, payment.mch_id); Assert.Equal(order.member_id, payment.member_id);
        Assert.True((await RestaurantSelfPayAccess.Check(f.NewContext(), payment.id, "session-new")).allowed);
        Assert.False((await RestaurantSelfPayAccess.Check(f.NewContext(), payment.id, "session-3")).allowed);
        var identity = new PaymentIdentityController(f.NewContext(), f.Config);
        var denied = await identity.CheckPayerIdentity(payment.id, "wechat", "mini-new", "session-3");
        Assert.Equal(1, ((ApiResult<PaymentIdentityController.CheckPayerIdentityResult>)((OkObjectResult)denied.Result!).Value!).code);
        body.amounts = new() { 1m, 20m }; Assert.Equal(1, R(await C(f).Submit(body, "session-new")).code);
        Assert.Equal(1, R(await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅3" } } }, "session-1")).code);
    }
    [Fact]
    public async Task ExistingOpenIdUsesExistingMemberAndOnlyIssuingStaffCanSelect()
    {
        await using var f = await CoachFixture.Create(); await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync(); await C(f).Scan(new() { code = s.code }, "session-3");
        var tables = new RestaurantSelfPayController.TablesBody { id = s.id, tables = new() { new() { tableNo = "包1" } } };
        Assert.Equal(1, R(await C(f).SelectTables(tables, "session-7")).code);
        Assert.Equal(0, R(await C(f).SelectTables(tables, "session-1")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 8m } }, "session-3")).code);
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync()).member_id);
    }
    [Fact]
    public async Task VerifiedPhoneFindsExistingMemberBeforeCreatingOrder()
    {
        await using var f = await CoachFixture.Create();
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var iv = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var sessionKey = Convert.ToBase64String(key);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"phoneNumber\":\"13800001003\"}");
        using var aes = System.Security.Cryptography.Aes.Create(); aes.Key = key; aes.IV = iv;
        var cipher = Convert.ToBase64String(aes.CreateEncryptor().TransformFinalBlock(bytes, 0, bytes.Length));
        f.Db.miniSession.Add(new MiniSession { session_key = sessionKey, session_type = "wechat_mini_openid", wechat_openid = "mini-phone-new", valid = 1, expire_date = DateTime.Now.AddHours(1) });
        await f.Db.SaveChangesAsync();
        await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code }, sessionKey);
        Assert.Equal(0, R(await C(f).VerifyPhone(new() { code = s.code, encData = cipher, iv = Convert.ToBase64String(iv) }, sessionKey)).code);
        await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "包1" } } }, "session-1");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 5m } }, sessionKey)).code);
        var db = f.NewContext();
        Assert.Equal(CoachFixture.StudentA, (await db.order.SingleAsync()).member_id);
        Assert.True(await db.memberSocialAccount.AnyAsync(x => x.member_id == CoachFixture.StudentA && x.num == "mini-phone-new" && x.valid == 1));
    }
    [Fact]
    public async Task SessionMemberResolvedByExistingLoginIsReusedWhenOpenIdHasNoBinding()
    {
        await using var f = await CoachFixture.Create();
        f.Db.miniSession.Add(new MiniSession { session_key = "session-union", session_type = "wechat_mini_openid", wechat_openid = "mini-union-only", member_id = CoachFixture.StudentA, valid = 1, expire_date = DateTime.Now.AddHours(1) });
        await f.Db.SaveChangesAsync();
        await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        var scan = R(await C(f).Scan(new() { code = s.code }, "session-union"));
        Assert.True(System.Text.Json.JsonSerializer.SerializeToElement(scan.data).GetProperty("hasPhone").GetBoolean());
        await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅1" } } }, "session-1");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 9m } }, "session-union")).code);
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync()).member_id);
    }
    [Fact]
    public async Task ExistingRestaurantPaymentStillWorksWithoutSelfPayTable()
    {
        await using var f = await CoachFixture.Create();
        var order = await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest {
            requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 30, memberId = CoachFixture.StudentA
        }, 9);
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, member_id = CoachFixture.StudentA,
            open_id = "mini-3", amount = 30, pay_method = "微信支付", status = "待支付", valid = 1 });
        await f.Db.SaveChangesAsync();
        var paymentId = await f.NewContext().orderPayment.Select(p => p.id).SingleAsync();
        await f.Db.Database.ExecuteSqlRawAsync("DROP TABLE restaurant_self_pay_session");
        var identity = await new PaymentIdentityController(f.NewContext(), f.Config)
            .CheckPayerIdentity(paymentId, "wechat", "mini-3", "session-3");
        var identityResult = (ApiResult<PaymentIdentityController.CheckPayerIdentityResult>)((OkObjectResult)identity.Result!).Value!;
        Assert.Equal(0, identityResult.code);
        Assert.Equal("direct", identityResult.data.status);
        var orderResult = await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .GetOrderFromPaymentByCustomer(paymentId, "session-3");
        Assert.Equal(0, ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)orderResult.Result!).Value!).code);
    }
}
