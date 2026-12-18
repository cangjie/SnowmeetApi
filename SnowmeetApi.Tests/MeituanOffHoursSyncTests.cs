using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanOffHoursSyncTests
{
    sealed class StubHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("{\"ok\":true,\"status\":\"queued\",\"full_day\":true}", Encoding.UTF8, "application/json")
            });
        }
    }

    static MeituanCollectorTriggerClient.TriggerConfig Cfg() => new()
    {
        url = "http://172.31.40.36:9223",
        token = "tok-secret-123"
    };

    [Fact]
    public async Task TriggerTodayAsync_FullDayFlagAppendsQueryParam()
    {
        var handler = new StubHandler();
        var client = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);

        await client.TriggerTodayAsync(force: false, wait: false, fullDay: true);
        Assert.Equal("http://172.31.40.36:9223/trigger/today?wait=0&force=0&full_day=1",
            Assert.Single(handler.Requests).RequestUri!.ToString());

        handler.Requests.Clear();
        await client.TriggerTodayAsync(force: false, wait: false);
        Assert.Equal("http://172.31.40.36:9223/trigger/today?wait=0&force=0",
            Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    static async Task<(int orderId, int roId)> SeedPaidRestaurantOrderAsync(
        CoachFixture f, DateTime paidBeijing, string tableNo = "厅4", int isTest = 0)
    {
        var db = f.NewContext();
        var order = new Order
        {
            type = "餐饮",
            order_source = RestaurantOrder.OrderSource,
            shop = "多呆一会儿吧",
            code = "QJ_CY_" + Guid.NewGuid().ToString("N")[..8],
            total_amount = 100,
            valid = 1,
            is_test = isTest,
            biz_date = paidBeijing,
            create_date = paidBeijing
        };
        db.order.Add(order);
        await db.SaveChangesAsync();

        var ro = new RestaurantOrder
        {
            order_id = order.id,
            is_original = true,
            table_no = tableNo,
            amount = 100,
            entertain = false,
            deleted = false,
            request_id = Guid.NewGuid().ToString(),
            checkout_time = paidBeijing,
            create_date = paidBeijing
        };
        db.restaurantOrder.Add(ro);
        db.orderPayment.Add(new OrderPayment
        {
            order_id = order.id,
            amount = 100,
            status = "支付成功",
            valid = 1,
            pay_method = "微信支付",
            paid_date = paidBeijing,
            create_date = paidBeijing
        });
        await db.SaveChangesAsync();
        return (order.id, ro.id);
    }

    [Fact]
    public async Task Coordinator_TriggersOnlyForUnlinkedOffHoursNonTestOrdersWithBackoff()
    {
        await using var f = await CoachFixture.Create();
        var coord = new MeituanOffHoursSyncCoordinator();
        int triggers = 0;
        Task<MeituanCollectorTriggerClient.TriggerResult> Trigger(CancellationToken _)
        {
            triggers++;
            return Task.FromResult(new MeituanCollectorTriggerClient.TriggerResult { Ok = true, StatusCode = 202 });
        }

        // 1. No orders -> 0 triggers
        var utc0805 = new DateTime(2026, 12, 13, 0, 5, 0, DateTimeKind.Utc); // 08:05 Beijing (off-hours: 04:00-10:00)
        Assert.False(await coord.TickAsync(f.NewContext(), Trigger, utc0805));
        Assert.Equal(0, triggers);

        // 2. Test order or business-hours order (18:30) -> 0 triggers
        await SeedPaidRestaurantOrderAsync(f, new DateTime(2026, 12, 13, 8, 1, 0), isTest: 1);
        await SeedPaidRestaurantOrderAsync(f, new DateTime(2026, 12, 13, 18, 30, 0), isTest: 0);
        Assert.False(await coord.TickAsync(f.NewContext(), Trigger, utc0805));
        Assert.Equal(0, triggers);

        // 3. Real off-hours order at 08:01 -> triggers on 1st tick
        var (orderId, roId) = await SeedPaidRestaurantOrderAsync(f, new DateTime(2026, 12, 13, 8, 1, 0));
        Assert.True(await coord.TickAsync(f.NewContext(), Trigger, utc0805));
        Assert.Equal(1, triggers);

        // 4. Within 90s cooldown -> skipped
        Assert.False(await coord.TickAsync(f.NewContext(), Trigger, utc0805.AddSeconds(30)));
        Assert.Equal(1, triggers);

        // 5. After 90s cooldown but before 2m backoff -> skipped; at +2m -> triggers 2nd time
        Assert.False(await coord.TickAsync(f.NewContext(), Trigger, utc0805.AddSeconds(95)));
        Assert.True(await coord.TickAsync(f.NewContext(), Trigger, utc0805.AddMinutes(2)));
        Assert.Equal(2, triggers);

        // 6. Once linked in meituan_order_link -> stops immediately
        var db = f.NewContext();
        var mt = new MeituanOrder
        {
            order_no = "MT_TEST_1",
            meituan_order_id = "1",
            business_date = new DateTime(2026, 12, 13),
            kind = "店内",
            status = 300,
            content_hash = "h",
            latest_json = "{}"
        };
        db.meituanOrder.Add(mt);
        await db.SaveChangesAsync();
        db.meituanOrderLink.Add(new MeituanOrderLink
        {
            meituan_order_id = mt.id,
            meituan_order_no = mt.order_no,
            order_id = orderId,
            restaurant_order_id = roId,
            match_tier = "L1",
            match_reason = "test",
            active = true
        });
        await db.SaveChangesAsync();

        Assert.False(await coord.TickAsync(f.NewContext(), Trigger, utc0805.AddMinutes(10)));
        Assert.Equal(2, triggers);
    }
}
