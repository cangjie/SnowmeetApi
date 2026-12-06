using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using System.Security.Cryptography;
using System.Text;

namespace SnowmeetApi.Tests;

public class ReceptOldCustomerCouponTests
{
    private const int MemberId = CoachFixture.StudentA;

    private static ScanQrCode Scan(int id, bool verified = true) => new() {
        id = id, code = ReceptCheckinRules.BuildCode("abcdefghij", id), platform = "wechat_mini", scene = "店铺接待",
        purpose = "顾客扫码进小程序", staff_id = 9, scaned = verified ? 1 : 0,
        scaner_member_id = verified ? MemberId : null, scaner_openid = verified ? "mini-3" : null,
        cell = verified ? "13800001003" : null, scan_time = verified ? DateTime.Now : null,
        expire_time = DateTime.Now.AddMinutes(2)
    };

    private static async Task Configure(CoachFixture f, bool paid = true)
    {
        await using var db = f.NewContext();
        var template = await db.ticketTemplate.AsTracking().SingleAsync(t => t.id == 16);
        template.biz_type = "养护"; template.available_days = 30;
        if (paid)
        {
            var order = new Order { member_id = MemberId, type = "零售", shop = "崇礼旗舰店", valid = 1, is_test = 0 };
            db.order.Add(order);
            await db.SaveChangesAsync();
            db.orderPayment.Add(new OrderPayment { order_id = order.id, status = "支付成功", is_debt = 0, amount = 50, valid = 1 });
        }
        await db.SaveChangesAsync();
    }

    private static QrCodeController Controller(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor());
    private static ApiResult<QrCodeController.ReceptCheckinView> Result(ActionResult<ApiResult<QrCodeController.ReceptCheckinView>> result) =>
        Assert.IsType<ApiResult<QrCodeController.ReceptCheckinView>>(Assert.IsType<OkObjectResult>(result.Result).Value);

    [Fact]
    public async Task ScanningExistingMemberGrantsOneAvailableCouponAndRepeatedScanDoesNotRegrant()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext()) { db.scanQrCode.Add(Scan(100, false)); await db.SaveChangesAsync(); }
        var code = Scan(100).code;
        Assert.Equal(0, Result(await Controller(f).ScanReceptCheckin(code, "session-3")).code);
        Assert.Equal(0, Result(await Controller(f).GetReceptCheckinByStaff(100, "session-1")).code);
        await using (var db = f.NewContext())
        {
            var ticket = await db.ticket.SingleAsync(t => t.member_id == MemberId && t.template_id == 16);
            Assert.Equal(1, ticket.valid); Assert.Equal(1, ticket.is_active); Assert.Equal(0, ticket.used);
            Assert.Equal("mini-3", ticket.open_id); Assert.Equal(9, ticket.staff_id);
            Assert.Equal("扫码接待", ticket.channel); Assert.Equal("养护", ticket.biz_type);
            Assert.Equal(DateTime.Today.AddDays(30), ticket.expire_date!.Value.Date);
            var staffTickets = await new TicketController(db, f.Config).GetMemberTicketsByStaff(MemberId, "养护", true, "session-1");
            var available = Assert.IsType<ApiResult<List<Ticket>>>(Assert.IsType<OkObjectResult>(staffTickets.Result).Value);
            Assert.Contains(available.data, t => t.code == ticket.code);
            var edited = await db.ticket.AsTracking().SingleAsync(t => t.code == ticket.code);
            edited.used = 1; await db.SaveChangesAsync();
        }
        Assert.Equal(0, Result(await Controller(f).ScanReceptCheckin(code, "session-3")).code);
        await using var read = f.NewContext();
        Assert.Equal(1, await read.ticket.CountAsync(t => t.member_id == MemberId && t.template_id == 16));
        Assert.Single(await read.coreDataModLog.Where(x => x.table_name == "scan_qrcode" && x.field_name == "recept_coupon_check" && x.key_value == 100).ToListAsync());
    }

    [Theory]
    [InlineData("used")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("inactive")]
    [InlineData("shared")]
    [InlineData("invalid")]
    [InlineData("other_member")]
    public async Task UnavailableOrOtherMembersCouponDoesNotPreventGrant(string kind)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext())
        {
            db.scanQrCode.Add(Scan(101));
            db.ticket.Add(new Ticket { code = "OLD", name = "老顾客券", template_id = 16, member_id = kind == "other_member" ? CoachFixture.StudentB : MemberId,
                open_id = "mini-3", valid = kind == "invalid" ? 0 : 1, used = kind == "used" ? 1 : 0,
                is_active = kind == "inactive" ? 0 : 1, shared = kind == "shared" ? 1 : 0,
                start_date = kind == "future" ? DateTime.Today.AddDays(1) : DateTime.Today.AddDays(-1),
                expire_date = kind == "expired" ? DateTime.Today.AddTicks(-1) : DateTime.Today.AddDays(1) });
            await db.SaveChangesAsync();
        }
        await using var context = f.NewContext();
        await new ReceptOldCustomerCouponService(context).EnsureAsync(101);
        Assert.Single(await context.ticket.AsNoTracking().Where(t => t.member_id == MemberId && t.code != "OLD").ToListAsync());
    }

    [Fact]
    public async Task ExistingUsableCouponOrNoConsumptionDoesNotGrant()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext())
        {
            db.scanQrCode.Add(Scan(102));
            db.ticket.Add(new Ticket { code = "CURRENT", name = "老顾客券", template_id = 16, member_id = MemberId,
                open_id = "mini-3", valid = 1, used = 0, is_active = 1, start_date = DateTime.Today.AddHours(23),
                expire_date = DateTime.Today });
            await db.SaveChangesAsync();
        }
        await using (var db = f.NewContext()) { await new ReceptOldCustomerCouponService(db).EnsureAsync(102); }
        await using (var db = f.NewContext()) { Assert.Equal(1, await db.ticket.CountAsync(t => t.member_id == MemberId)); }
        await using var fresh = await CoachFixture.Create(withPricing: false);
        await Configure(fresh, paid: false);
        await using (var db = fresh.NewContext()) { db.scanQrCode.Add(Scan(103)); await db.SaveChangesAsync(); }
        await using (var db = fresh.NewContext()) { await new ReceptOldCustomerCouponService(db).EnsureAsync(103); Assert.Empty(await db.ticket.ToListAsync()); }
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("test")]
    [InlineData("debt")]
    [InlineData("zero")]
    [InlineData("void")]
    public async Task NonqualifyingPaymentDoesNotCountAsConsumption(string type)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f, paid: false);
        await using (var db = f.NewContext())
        {
            var order = new Order { member_id = MemberId, type = "养护", shop = "崇礼旗舰店", valid = type == "void" ? 0 : 1, is_test = type == "test" ? 1 : 0 };
            db.order.Add(order); db.scanQrCode.Add(Scan(106)); await db.SaveChangesAsync();
            db.orderPayment.Add(new OrderPayment { order_id = order.id, status = type == "pending" ? "待支付" : "支付成功",
                is_debt = type == "debt" ? 1 : 0, amount = type == "zero" ? 0 : 50, valid = 1 });
            await db.SaveChangesAsync();
        }
        await using var read = f.NewContext();
        await new ReceptOldCustomerCouponService(read).EnsureAsync(106);
        Assert.Empty(await read.ticket.ToListAsync());
    }

    [Fact]
    public async Task ANewScanAfterCouponWasUsedCanGrantAgain()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext()) { db.scanQrCode.AddRange(Scan(107), Scan(108)); await db.SaveChangesAsync(); }
        await using (var db = f.NewContext()) { await new ReceptOldCustomerCouponService(db).EnsureAsync(107); }
        await using (var db = f.NewContext()) { var ticket = await db.ticket.AsTracking().SingleAsync(); ticket.used = 1; await db.SaveChangesAsync(); }
        await using (var db = f.NewContext()) { await new ReceptOldCustomerCouponService(db).EnsureAsync(108); }
        await using var read = f.NewContext();
        Assert.Equal(2, await read.ticket.CountAsync(t => t.member_id == MemberId && t.template_id == 16));
        Assert.Equal(1, await read.ticket.CountAsync(t => t.member_id == MemberId && t.template_id == 16 && t.used == 0));
    }

    [Fact]
    public async Task NoCouponIsIssuedBeforeScanAndPhoneAreVerified()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext())
        {
            db.scanQrCode.Add(Scan(110, false));
            var noPhone = Scan(111); noPhone.cell = null; db.scanQrCode.Add(noPhone);
            await db.SaveChangesAsync();
        }
        await using var read = f.NewContext();
        var service = new ReceptOldCustomerCouponService(read);
        await service.EnsureAsync(110); await service.EnsureAsync(111);
        Assert.Empty(await read.ticket.ToListAsync());
        Assert.False(await read.coreDataModLog.AnyAsync(l => l.field_name == "recept_coupon_check"));
    }

    [Fact]
    public async Task MissingTemplateWarnsWithoutBlockingReceptionAndStaffPollingRetries()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        await using (var db = f.NewContext())
        {
            db.scanQrCode.Add(Scan(109, false));
            var template = await db.ticketTemplate.AsTracking().SingleAsync(t => t.id == 16); template.valid = 0;
            await db.SaveChangesAsync();
        }
        var scanResult = await Controller(f).ScanReceptCheckin(Scan(109).code, "session-3");
        var scanned = Result(scanResult);
        Assert.Equal(0, scanned.code);
        Assert.Contains("老顾客券检查失败", scanned.data.couponWarning);
        await using (var db = f.NewContext())
        {
            Assert.Empty(await db.ticket.ToListAsync());
            Assert.False(await db.coreDataModLog.AnyAsync(l => l.key_value == 109 && l.field_name == "recept_coupon_check"));
            var template = await db.ticketTemplate.AsTracking().SingleAsync(t => t.id == 16); template.valid = 1;
            await db.SaveChangesAsync();
        }
        var retried = Result(await Controller(f).GetReceptCheckinByStaff(109, "session-1"));
        Assert.Equal(0, retried.code);
        Assert.Equal("", retried.data.couponWarning);
        Assert.Equal(0, Result(await Controller(f).GetReceptCheckinByStaff(109, "session-1")).code);
        await using var read = f.NewContext();
        Assert.Single(await read.ticket.Where(t => t.member_id == MemberId && t.template_id == 16).ToListAsync());
    }

    [Fact]
    public async Task NewlyVerifiedPhoneGrantsAfterIdentityConfirmation()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Configure(f);
        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] iv = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        string session = Convert.ToBase64String(key), cipher;
        using (var aes = Aes.Create())
        {
            aes.Key = key; aes.IV = iv;
            cipher = Convert.ToBase64String(aes.CreateEncryptor().TransformFinalBlock(Encoding.UTF8.GetBytes("{\"phoneNumber\":\"13800001003\"}"), 0, Encoding.UTF8.GetByteCount("{\"phoneNumber\":\"13800001003\"}")));
        }
        await using (var db = f.NewContext())
        {
            db.miniSession.Add(new MiniSession { session_key = session, session_type = "wechat_mini_openid", member_id = MemberId,
                wechat_openid = "mini-3", valid = 1, expire_date = DateTime.Now.AddHours(1) });
            var scan = Scan(104); scan.scaner_member_id = null; scan.cell = null; db.scanQrCode.Add(scan);
            await db.SaveChangesAsync();
        }
        var result = await Controller(f).VerifyReceptCheckinPhone(new QrCodeController.ReceptCheckinPhoneBody
            { code = Scan(104).code, encData = Uri.EscapeDataString(cipher), iv = Uri.EscapeDataString(Convert.ToBase64String(iv)) }, Uri.EscapeDataString(session));
        Assert.Equal(0, Result(result).code);
        await using var read = f.NewContext();
        Assert.Single(await read.ticket.Where(t => t.member_id == MemberId && t.template_id == 16).ToListAsync());
    }
}
