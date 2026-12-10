using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class FoodVoucherReminderTests
{
    [Fact]
    public void DelayUntilNextRunTargetsBeijing1130()
    {
        // Beijing 11:00 = UTC 03:00 -> 30 minutes remaining
        var before = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromMinutes(30), FoodVoucherReminderRules.DelayUntilNextRun(before));

        // Exactly Beijing 11:30 = UTC 03:30 -> next day 11:30 (24h)
        var exact = new DateTime(2026, 12, 10, 3, 30, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromHours(24), FoodVoucherReminderRules.DelayUntilNextRun(exact));

        // Beijing 12:00 = UTC 04:00 -> 23h30m
        var after = new DateTime(2026, 12, 10, 4, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromHours(23.5), FoodVoucherReminderRules.DelayUntilNextRun(after));
    }

    [Fact]
    public async Task SendsNextDayReminderOnlyOnceForYesterdayUnusedFoodVouchers()
    {
        await using var f = await CoachFixture.Create();
        var localNow = new DateTime(2026, 12, 10, 11, 30, 0);
        var yesterday = localNow.Date.AddDays(-1).AddHours(15);

        await using (var db = f.NewContext())
        {
            // 1. 符合条件：昨天发放、未使用、未过期、template 24
            db.ticket.Add(new Ticket
            {
                code = "FV_ELIGIBLE", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1001, open_id = "mini-3",
                create_date = yesterday, start_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            // 2. open_id 留空，需从 memberSocialAccount 兜底找到 openId
            db.ticket.Add(new Ticket
            {
                code = "FV_FALLBACK_OPENID", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentB, order_id = 1002, open_id = "",
                create_date = yesterday, start_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            // 3. 已使用（ticket.used=1）-> 不发
            db.ticket.Add(new Ticket
            {
                code = "FV_USED", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1003, open_id = "mini-3",
                create_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 1, shared = 0
            });
            // 4. 虽 used=0 但 discount 已有餐饮券核销记录 -> 不发
            db.ticket.Add(new Ticket
            {
                code = "FV_DISCOUNT_REDEEMED", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1004, open_id = "mini-3",
                create_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            db.discount.Add(new Discount
            {
                order_id = 8888, biz_type = RestaurantVoucherService.DiscountType,
                sub_biz_type = "餐饮明细", ticket_code = "FV_DISCOUNT_REDEEMED", amount = 0, valid = 1
            });
            // 5. 今天刚发 -> 不发（明天才发）
            db.ticket.Add(new Ticket
            {
                code = "FV_TODAY", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1005, open_id = "mini-3",
                create_date = localNow.AddHours(-1), expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            // 6. 前天发 -> 不发（避免补发历史）
            db.ticket.Add(new Ticket
            {
                code = "FV_TWO_DAYS_AGO", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1006, open_id = "mini-3",
                create_date = yesterday.AddDays(-1), expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            // 7. 已过期 -> 不发
            db.ticket.Add(new Ticket
            {
                code = "FV_EXPIRED", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 1007, open_id = "mini-3",
                create_date = yesterday, expire_date = yesterday.Date,
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            // 8. 非模板 24 -> 不发
            db.ticket.Add(new Ticket
            {
                code = "OTHER_TPL", template_id = 16, name = "老顾客券", biz_type = "养护",
                member_id = CoachFixture.StudentA, order_id = 1008, open_id = "mini-3",
                create_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            await db.SaveChangesAsync();
        }

        var sent = new List<(string openId, string tmplId, string page, Dictionary<string, string> data)>();
        var service = new FoodVoucherReminderService(f.NewContext(), f.Config, (openId, tmplId, page, data) =>
        {
            sent.Add((openId, tmplId, page, data));
            return Task.FromResult("{\"errcode\":0,\"errmsg\":\"ok\"}");
        });

        var firstRun = await service.SendNextDayRemindersAsync(localNow);
        Assert.Equal(2, firstRun.Sent);
        Assert.Equal(0, firstRun.Failed);
        Assert.Equal(2, sent.Count);
        Assert.Contains(sent, x => x.openId == "mini-3" && x.page == "pages/mine/ticket/ticket_detail?code=FV_ELIGIBLE");
        Assert.Contains(sent, x => x.openId == "mini-4" && x.page == "pages/mine/ticket/ticket_detail?code=FV_FALLBACK_OPENID");
        Assert.All(sent, x =>
        {
            Assert.Equal(FoodVoucherReminderRules.SubscribeTemplateId, x.tmplId);
            Assert.Equal("多呆一会儿吧餐券", x.data["thing1"]);
            Assert.Contains("未核销", x.data["thing3"]);
            Assert.Contains("~", x.data["time2"]);
        });

        // 同一天再跑一次（比如服务重启）：幂等不重发
        var secondRun = await new FoodVoucherReminderService(f.NewContext(), f.Config, (openId, tmplId, page, data) =>
        {
            sent.Add((openId, tmplId, page, data));
            return Task.FromResult("{\"errcode\":0,\"errmsg\":\"ok\"}");
        }).SendNextDayRemindersAsync(localNow);
        Assert.Equal(0, secondRun.Sent);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task HandlesWechat43101AndTransientFailureAppropriately()
    {
        await using var f = await CoachFixture.Create();
        var localNow = new DateTime(2026, 12, 10, 11, 30, 0);
        var yesterday = localNow.Date.AddDays(-1).AddHours(16);

        await using (var db = f.NewContext())
        {
            db.ticket.Add(new Ticket
            {
                code = "FV_UNSUB", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = 2001, open_id = "mini-3",
                create_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            db.ticket.Add(new Ticket
            {
                code = "FV_RETRY", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentB, order_id = 2002, open_id = "mini-4",
                create_date = yesterday, expire_date = localNow.Date.AddDays(30),
                valid = 1, is_active = 1, used = 0, shared = 0
            });
            await db.SaveChangesAsync();
        }

        // 第一轮：FV_UNSUB 返回 43101（未订阅，应落标记）；FV_RETRY 网络返回非 JSON（应留空允许重试）
        var r1 = await new FoodVoucherReminderService(f.NewContext(), f.Config, (openId, _, _, _) =>
        {
            if (openId == "mini-3") return Task.FromResult("{\"errcode\":43101,\"errmsg\":\"user refuse\"}");
            return Task.FromResult("<html>502</html>");
        }).SendNextDayRemindersAsync(localNow);

        Assert.Equal(1, r1.NotSubscribed);
        Assert.Equal(1, r1.Failed);

        var markers = await f.NewContext().coreDataModLog.AsNoTracking()
            .Where(m => m.table_name == FoodVoucherReminderRules.MarkerTable && m.field_name == FoodVoucherReminderRules.MarkerField)
            .ToListAsync();
        var onlyMarker = Assert.Single(markers);
        Assert.Equal("FV_UNSUB", onlyMarker.prev_value);
        Assert.Equal("未订阅", onlyMarker.current_value);

        // 第二轮：只有 FV_RETRY 会被重试，FV_UNSUB 不再发
        var retriedCodes = new List<string>();
        var r2 = await new FoodVoucherReminderService(f.NewContext(), f.Config, (_, _, page, _) =>
        {
            retriedCodes.Add(page);
            return Task.FromResult("{\"errcode\":0,\"errmsg\":\"ok\"}");
        }).SendNextDayRemindersAsync(localNow);
        Assert.Equal(1, r2.Sent);
        Assert.Equal(new[] { "pages/mine/ticket/ticket_detail?code=FV_RETRY" }, retriedCodes);
    }
}
