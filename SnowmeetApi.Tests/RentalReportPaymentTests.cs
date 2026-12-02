using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using wechat_miniapp_base.Models;

namespace SnowmeetApi.Tests;

public class RentalReportPaymentTests
{
    [Fact]
    public async Task Refund_report_uses_last_confirmed_bill_time_and_keeps_legacy_close_date_query()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        using var server = new TestServer(new WebHostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Settings:AppId"] = "local-test" }).Build());
            services.AddHttpContextAccessor();
            services.AddDbContext<ApplicationDBContext>(o => o.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
            services.AddControllers().AddApplicationPart(typeof(RentController).Assembly)
                .AddJsonOptions(o => o.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles);
        }).Configure(app => { app.UseRouting(); app.UseEndpoints(e => e.MapControllers()); }));
        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Staff { id = 7, valid = 1, title_level = 200 }, new Member { id = 8 },
                new SocialAccountForJob { id = 9, member_id = 8, wechat_mini_openid = "test" },
                new StaffSocialAccount { id = 10, staff_id = 7, social_account_id = 9, valid = 1, start_date = DateTime.Today.AddDays(-1) },
                new MiniSession { session_key = "test", session_type = "wechat_mini_openid", member_id = 8, valid = 1, expire_date = DateTime.Now.AddHours(1) });
            db.wepayKeys.Add(new WepayKey { id = 3, mch_id = "1604236346", mch_name = "old", key_serial = "", private_key = "", api_key = "" });
            db.order.AddRange(
                new Order { id = 1, code = "CROSS", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, is_package = 1, close_date = new DateTime(2026, 11, 22, 12, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 2, code = "NOREFUND", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 21, 15, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 3, code = "LATER", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 21, 16, 0, 0), biz_date = new DateTime(2026, 11, 20) },
                new Order { id = 4, code = "ESTIMATED", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 22, 12, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 5, code = "PENDING", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 21, 18, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 6, code = "PACKAGE_NONZERO", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, is_package = 1, close_date = new DateTime(2026, 11, 21, 19, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 7, code = "HIDDEN", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, hide = true, close_date = new DateTime(2026, 11, 21, 18, 0, 0), biz_date = new DateTime(2026, 11, 21) },
                new Order { id = 8, code = "TEST", type = "租赁", shop = "万龙体验中心", valid = 1, closed = 1, is_test = 1, hide = true, close_date = new DateTime(2026, 11, 21, 18, 0, 0), biz_date = new DateTime(2026, 11, 21) });
            db.rental.AddRange(new Rental { id = 41, order_id = 1, valid = 1, name = "次卡装备" },
                new Rental { id = 42, order_id = 6, valid = 1, name = "有租金装备" });
            db.rentalDetail.Add(new RentalDetail { id = 43, rental_id = 42, valid = 1, charge_type = "租金", amount = 80 });
            db.orderPayment.AddRange(
                new OrderPayment { id = 11, order_id = 1, pay_method = "微信支付", status = "支付成功", amount = 2000, valid = 1, mch_id = 3 },
                new OrderPayment { id = 12, order_id = 2, pay_method = "现金", status = "支付成功", amount = 100, valid = 1 },
                new OrderPayment { id = 13, order_id = 3, pay_method = "微信支付", status = "支付成功", amount = 200, valid = 1, mch_id = 3 },
                new OrderPayment { id = 14, order_id = 4, pay_method = "支付宝", status = "支付成功", amount = 200, valid = 1 },
                new OrderPayment { id = 15, order_id = 5, pay_method = "微信支付", status = "支付成功", amount = 200, valid = 1, mch_id = 3 },
                new OrderPayment { id = 16, order_id = 6, pay_method = "微信支付", status = "支付成功", amount = 200, valid = 1, mch_id = 3 },
                new OrderPayment { id = 17, order_id = 7, pay_method = "微信支付", status = "支付成功", amount = 500, valid = 1, mch_id = 3 },
                new OrderPayment { id = 18, order_id = 8, pay_method = "微信支付", status = "支付成功", amount = 1, valid = 1, mch_id = 3 });
            db.punchCard.AddRange(
                new PunchCard { id = 51, biz_type = "租赁", card_name = "已退卡", is_refund = true },
                new PunchCard { id = 52, biz_type = "租赁", card_name = "正常卡", is_refund = false },
                new PunchCard { id = 56, biz_type = "租赁", card_name = "已退旧卡", source_retail_id = 55, is_refund = true });
            db.retail.AddRange(
                new Retail { id = 53, order_id = 7, punch_card_id = 51, retail_type = "租赁卡类", order_type = "租赁附加", deal_price = 600, valid = 1 },
                new Retail { id = 54, order_id = 7, punch_card_id = 52, retail_type = "租赁卡类", order_type = "租赁附加", deal_price = 1500, valid = 1 },
                new Retail { id = 55, order_id = 7, retail_type = "租赁卡类", order_type = "租赁附加", deal_price = 400, valid = 1 });
            db.orderPaymentRefund.AddRange(
                new OrderPaymentRefund { id = 21, order_id = 1, payment_id = 11, amount = 1890, refund_id = "R1", state = 0, create_date = new DateTime(2026,11,21,22,17,3), update_date = new DateTime(2026,11,23) },
                new OrderPaymentRefund { id = 22, order_id = 3, payment_id = 13, amount = 30, refund_id = "R2", state = 1, create_date = new DateTime(2026,11,21,9,0,0), update_date = new DateTime(2026,11,21,9,0,0) },
                new OrderPaymentRefund { id = 23, order_id = 3, payment_id = 13, amount = 40, refund_id = "R3", state = 1, create_date = new DateTime(2026,11,22,9,0,0), update_date = new DateTime(2026,11,22,9,0,0) },
                new OrderPaymentRefund { id = 24, order_id = 4, payment_id = 14, amount = 40, refund_id = "ALI", state = 1, create_date = new DateTime(2026,11,21,11,20,0), update_date = null },
                new OrderPaymentRefund { id = 25, order_id = 5, payment_id = 15, amount = 40, refund_id = "ACCEPTED", state = 0, create_date = new DateTime(2026,11,21,11,0,0), update_date = null });
            db.wepayBalance.AddRange(
                new WepayBalance { id = 31, mch_id = "1604236346", refund_no = "R1", pay_status = "REFUND", refund_status = "SUCCESS", trans_date = new DateTime(2026,11,21,22,17,4) },
                new WepayBalance { id = 32, mch_id = "1604236346", refund_no = "R2", pay_status = "REFUND", refund_status = "SUCCESS", trans_date = new DateTime(2026,11,21,9,0,0) },
                new WepayBalance { id = 33, mch_id = "1604236346", refund_no = "R3", pay_status = "REFUND", refund_status = "SUCCESS", trans_date = new DateTime(2026,11,22,9,0,0) });
            await db.SaveChangesAsync();
        }
        using var client = server.CreateClient();
        const string url = "/api/Rent/GetConfirmedRentOrder?sessionKey=test&startDate=2026-11-21&endDate=2026-11-21&includeOtherPaymentMethods=true";
        using var oldResult = JsonDocument.Parse(await client.GetStringAsync(url));
        Assert.False(oldResult.RootElement.TryGetProperty("reportDateMode", out _));
        Assert.Equal(new[] { "LATER", "NOREFUND", "PENDING" }, oldResult.RootElement.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("code").GetString()).OrderBy(x => x).ToArray());
        using var oldNextDay = JsonDocument.Parse(await client.GetStringAsync("/api/Rent/GetConfirmedRentOrder?sessionKey=test&startDate=2026-11-22&endDate=2026-11-22&includeOtherPaymentMethods=true"));
        Assert.DoesNotContain(oldNextDay.RootElement.GetProperty("data").EnumerateArray(), o => o.GetProperty("code").GetString() == "CROSS");
        using var report = JsonDocument.Parse(await client.GetStringAsync(url + "&reportByRefundTime=true"));
        Assert.Equal("refund", report.RootElement.GetProperty("reportDateMode").GetString());
        var rows = report.RootElement.GetProperty("data").EnumerateArray().ToDictionary(x => x.GetProperty("code").GetString()!);
        Assert.Equal(new[] { "CROSS", "ESTIMATED", "NOREFUND", "PENDING" }, rows.Keys.OrderBy(x => x).ToArray());
        Assert.Equal(new DateTime(2026,11,21,22,17,4), rows["CROSS"].GetProperty("reportSettlementAt").GetDateTime());
        Assert.Equal("wechat_bill", rows["CROSS"].GetProperty("reportSettlementSource").GetString());
        Assert.Equal(new DateTime(2026,11,21,15,0,0), rows["NOREFUND"].GetProperty("reportSettlementAt").GetDateTime());
        Assert.Equal("closed", rows["NOREFUND"].GetProperty("reportSettlementSource").GetString());
        Assert.Equal(new DateTime(2026,11,21,11,20,0), rows["ESTIMATED"].GetProperty("reportSettlementAt").GetDateTime());
        Assert.Equal("estimated", rows["ESTIMATED"].GetProperty("reportSettlementSource").GetString());
        Assert.Equal(new DateTime(2026,11,21,18,0,0), rows["PENDING"].GetProperty("reportSettlementAt").GetDateTime());
        Assert.Equal("closed", rows["PENDING"].GetProperty("reportSettlementSource").GetString());
        using var withHidden = JsonDocument.Parse(await client.GetStringAsync(url + "&reportByRefundTime=true&includeHidden=true&includePackageOrders=true"));
        Assert.Equal("confirmed", withHidden.RootElement.GetProperty("reportCardRefundStatusMode").GetString());
        var hiddenRows = withHidden.RootElement.GetProperty("data").EnumerateArray().ToDictionary(x => x.GetProperty("code").GetString()!);
        Assert.Equal(new[] { "CROSS", "ESTIMATED", "HIDDEN", "NOREFUND", "PACKAGE_NONZERO", "PENDING" }, hiddenRows.Keys.OrderBy(x => x).ToArray());
        Assert.Equal(500, hiddenRows["HIDDEN"].GetProperty("availablePayments")[0].GetProperty("amount").GetDouble());
        var cardRows = hiddenRows["HIDDEN"].GetProperty("retails").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetInt32());
        Assert.True(cardRows[53].GetProperty("reportCardRefunded").GetBoolean());
        Assert.False(cardRows[54].GetProperty("reportCardRefunded").GetBoolean());
        Assert.True(cardRows[55].GetProperty("reportCardRefunded").GetBoolean());
    }

    [Fact]
    public async Task Report_opt_in_includes_other_payments_without_changing_existing_callers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        using var server = new TestServer(new WebHostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Settings:AppId"] = "local-test" }).Build());
            services.AddHttpContextAccessor();
            services.AddDbContext<ApplicationDBContext>(o => o.UseSqlite(connection)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
            services.AddControllers().AddApplicationPart(typeof(RentController).Assembly)
                .AddJsonOptions(o => o.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles);
        }).Configure(app => { app.UseRouting(); app.UseEndpoints(e => e.MapControllers()); }));
        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Staff { id = 7, valid = 1, title_level = 200 }, new Member { id = 8 },
                new SocialAccountForJob { id = 9, member_id = 8, wechat_mini_openid = "test" },
                new StaffSocialAccount { id = 10, staff_id = 7, social_account_id = 9, valid = 1, start_date = DateTime.Today.AddDays(-1) },
                new MiniSession { session_key = "test", session_type = "wechat_mini_openid", member_id = 8, valid = 1, expire_date = DateTime.Now.AddHours(1) });
            db.order.AddRange(
                new Order { id = 1, code = "WECHAT", type = "租赁", shop = "测试店", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 4), biz_date = new DateTime(2026, 11, 4) },
                new Order { id = 2, code = "CASH", type = "租赁", shop = "测试店", valid = 1, closed = 1, close_date = new DateTime(2026, 11, 4), biz_date = new DateTime(2026, 11, 4) });
            db.orderPayment.AddRange(
                new OrderPayment { id = 11, order_id = 1, pay_method = "微信支付", status = "支付成功", amount = 100, valid = 1, mch_id = 3 },
                new OrderPayment { id = 12, order_id = 2, pay_method = "现金", status = "支付成功", amount = 200, valid = 1 });
            db.wepayKeys.Add(new WepayKey { id = 3, mch_id = "1604236346", mch_name = "old", key_serial = "", private_key = "secret", api_key = "secret" });
            db.Set<OrderPaymentRefund>().AddRange(
                new OrderPaymentRefund { id = 13, order_id = 2, payment_id = 12, amount = 40, state = 1, refund_id = "" },
                new OrderPaymentRefund { id = 14, order_id = 2, payment_id = 12, amount = 30, state = 0, refund_id = "accepted" },
                new OrderPaymentRefund { id = 15, order_id = 2, payment_id = 12, amount = 90, state = 0, refund_id = "" });
            await db.SaveChangesAsync();
        }
        using var client = server.CreateClient();
        const string url = "/api/Rent/GetConfirmedRentOrder?sessionKey=test&startDate=2026-11-04&endDate=2026-11-04";
        using var oldResult = JsonDocument.Parse(await client.GetStringAsync(url));
        Assert.Equal(new[] { "WECHAT" }, oldResult.RootElement.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("code").GetString()).ToArray());
        Assert.False(oldResult.RootElement.GetProperty("data")[0].GetProperty("availablePayments")[0].TryGetProperty("reportMerchantNumber", out _));
        using var reportResult = JsonDocument.Parse(await client.GetStringAsync(url + "&includeOtherPaymentMethods=true"));
        var orders = reportResult.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(2, orders.Length);
        var cash = orders.Single(x => x.GetProperty("code").GetString() == "CASH");
        var payment = cash.GetProperty("availablePayments")[0];
        Assert.Equal("现金", payment.GetProperty("pay_method").GetString());
        Assert.Equal(200, payment.GetProperty("amount").GetDouble());
        Assert.Equal(70, payment.GetProperty("refundedAmount").GetDouble());
        using var merchantResult = JsonDocument.Parse(await client.GetStringAsync(url + "&includeOtherPaymentMethods=true&includePaymentMerchant=true"));
        var wechat = merchantResult.RootElement.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "WECHAT");
        Assert.Equal("1604236346", wechat.GetProperty("availablePayments")[0].GetProperty("reportMerchantNumber").GetString());
        Assert.DoesNotContain("secret", merchantResult.RootElement.ToString());
    }
}
