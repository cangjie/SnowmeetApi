using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SnowmeetApi.Controllers.Fnb;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

/// <summary>
/// 临时计时接口 MeituanCollector/TriggerTimingTest：无需鉴权，GET 即触发采集机立即抓一轮并返回各段耗时，
/// 以及这一轮抓到的订单明细（采集机已去掉人员信息，用户 2026-12-11 要求）；同一时间只允许一个请求、结束后冷却。
/// </summary>
public class MeituanTriggerTimingTests
{
    sealed class AsyncStubHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;
        public List<string> Urls { get; } = new();

        public AsyncStubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add($"{request.Method} {request.RequestUri}");
            return _responder(request);
        }
    }

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    static MeituanCollectorTriggerClient.TriggerConfig Cfg() => new()
    {
        url = "http://172.31.40.36:9223",
        token = "tok-secret-123"
    };

    static AsyncStubHandler CollectorStub(int triggerDelayMs = 0) => new(async req =>
    {
        string path = req.RequestUri!.AbsolutePath;
        if (path == "/status")
            return Json(HttpStatusCode.OK, "{\"ok\":true,\"round_running\":true,\"pending_trigger\":false,\"waiting_login\":false,\"last_round\":{\"at\":\"2026-12-11 15:00:30\"}}");
        if (path == "/trigger/today")
        {
            if (triggerDelayMs > 0) await Task.Delay(triggerDelayMs);
            return Json(HttpStatusCode.OK, "{\"ok\":true,\"at\":\"2026-12-11 15:01:02\",\"days\":[\"2026-12-11\"],\"orders\":12,\"details_fetched\":1,\"details_skipped\":11,\"changed\":1,\"refunds_seen\":0,\"backfill_pending\":0," +
                "\"order_details\":[{\"order_no\":\"170549072612110001\",\"table\":\"卡3\",\"status_name\":\"未结账\",\"amount\":181.0,\"items\":[{\"name\":\"玛格丽特\",\"count\":2,\"price\":49.0}]}]}");
        }
        if (path == "/unpaid")
            return Json(HttpStatusCode.OK, "{\"ok\":true,\"table\":\"卡3\",\"orders\":[{\"order_no\":\"MT-UNPAID-001\",\"detail\":{\"itemList\":[{\"name\":\"牛肉面\"}],\"onAccount\":{\"name\":\"挂账人乙\"}}}]}");
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    static async Task<(MeituanCollectorController ctrl, CoachFixture f)> NewController(AsyncStubHandler handler, MeituanTriggerTimingGate gate)
    {
        var f = await CoachFixture.Create();
        var monitor = new MeituanCollectorMonitor(_ => Task.FromResult(true));
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);
        var ctrl = new MeituanCollectorController(monitor, trigger, f.NewContext(), timingGate: gate)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (ctrl, f);
    }

    static (ApiResult<object?> body, string json) Unwrap(ActionResult<ApiResult<object?>> res)
    {
        var ok = Assert.IsType<OkObjectResult>(res.Result);
        var body = Assert.IsType<ApiResult<object?>>(ok.Value);
        // 不转义中文，否则「不含菜品名」的断言会因 \uXXXX 转义而失效
        var opts = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return (body, JsonSerializer.Serialize(body, opts));
    }

    [Fact]
    public async Task NoAuth_TriggersAndReportsElapsedSummaryAndFetchedOrderDetails()
    {
        var handler = CollectorStub(triggerDelayMs: 150);
        var (ctrl, f) = await NewController(handler, new MeituanTriggerTimingGate(TimeSpan.Zero));
        await using var _ = f;

        var (body, json) = Unwrap(await ctrl.TriggerTimingTest(table: " 卡3 "));

        Assert.Equal(0, body.code);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("totalMs").GetInt64() >= 150);
        Assert.Equal(55, data.GetProperty("timeoutSeconds").GetInt32());

        var before = data.GetProperty("statusBefore");
        Assert.True(before.GetProperty("roundRunning").GetBoolean());
        Assert.Equal("2026-12-11 15:00:30", before.GetProperty("lastRoundAt").GetString());

        var trig = data.GetProperty("trigger");
        Assert.True(trig.GetProperty("ok").GetBoolean());
        Assert.True(trig.GetProperty("ms").GetInt64() >= 150);
        Assert.False(trig.GetProperty("timedOut").GetBoolean());
        Assert.Equal("2026-12-11 15:01:02", trig.GetProperty("at").GetString());
        Assert.Equal(12, trig.GetProperty("orders").GetInt64());
        Assert.Equal(1, trig.GetProperty("detailsFetched").GetInt64());
        Assert.Equal(1, trig.GetProperty("changed").GetInt64());

        var unpaid = data.GetProperty("unpaid");
        Assert.Equal("卡3", unpaid.GetProperty("table").GetString());
        Assert.Equal(1, unpaid.GetProperty("count").GetInt32());

        // 这一轮抓到的订单明细原样带回（采集机整理好的，已不含人员信息）
        Assert.Equal(1, data.GetProperty("orderCount").GetInt32());
        var order = Assert.Single(data.GetProperty("orders").EnumerateArray());
        Assert.Equal("170549072612110001", order.GetProperty("order_no").GetString());
        Assert.Equal("卡3", order.GetProperty("table").GetString());
        Assert.Equal("玛格丽特", order.GetProperty("items")[0].GetProperty("name").GetString());

        // 按桌查的未结账单仍只给数量，不把那份原始数据（含挂账人等）带出来
        Assert.DoesNotContain("MT-UNPAID-001", json);
        Assert.DoesNotContain("挂账人乙", json);

        Assert.Equal(new[]
        {
            "GET http://172.31.40.36:9223/status",
            "POST http://172.31.40.36:9223/trigger/today?wait=1&force=0",
            "GET http://172.31.40.36:9223/unpaid?table=卡3" // Uri.ToString() 显示未转义形式
        }, handler.Urls);
    }

    [Fact]
    public async Task WithoutTable_SkipsUnpaidLookup()
    {
        var handler = CollectorStub();
        var (ctrl, f) = await NewController(handler, new MeituanTriggerTimingGate(TimeSpan.Zero));
        await using var _ = f;

        var (body, json) = Unwrap(await ctrl.TriggerTimingTest());

        Assert.Equal(0, body.code);
        Assert.Contains("\"unpaid\":null", json);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task TimeoutSeconds_IsClampedTo5To240()
    {
        var gate = new MeituanTriggerTimingGate(TimeSpan.Zero);
        var (ctrl, f) = await NewController(CollectorStub(), gate);
        await using var _ = f;

        var (_, high) = Unwrap(await ctrl.TriggerTimingTest(timeoutSeconds: 1000));
        Assert.Contains("\"timeoutSeconds\":240", high);
        var (_, low) = Unwrap(await ctrl.TriggerTimingTest(timeoutSeconds: 1));
        Assert.Contains("\"timeoutSeconds\":5", low);
    }

    [Fact]
    public async Task SecondRequestWhileRunning_IsRejected_AndCollectorNotCalled()
    {
        var gate = new MeituanTriggerTimingGate(TimeSpan.Zero);
        Assert.Null(gate.TryEnter()); // 模拟已有一个测试在跑
        var handler = CollectorStub();
        var (ctrl, f) = await NewController(handler, gate);
        await using var _ = f;

        var (body, _) = Unwrap(await ctrl.TriggerTimingTest());

        Assert.Equal(1, body.code);
        Assert.Contains("进行", body.message);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task Cooldown_RejectsImmediateRetry_ThenAllowsAfterwards()
    {
        var now = new DateTime(2026, 12, 11, 7, 0, 0, DateTimeKind.Utc);
        var gate = new MeituanTriggerTimingGate(TimeSpan.FromSeconds(10), () => now);
        var handler = CollectorStub();
        var (ctrl, f) = await NewController(handler, gate);
        await using var _ = f;

        Assert.Equal(0, Unwrap(await ctrl.TriggerTimingTest()).body.code);

        now = now.AddSeconds(3);
        var (retry, _) = Unwrap(await ctrl.TriggerTimingTest());
        Assert.Equal(1, retry.code);
        Assert.Contains("7 秒后", retry.message);

        now = now.AddSeconds(8);
        Assert.Equal(0, Unwrap(await ctrl.TriggerTimingTest()).body.code);
    }

    [Fact]
    public async Task Controller_CanBeActivatedByDi_WithoutRegisteringTheGate()
    {
        // ASP.NET Core 用 ActivatorUtilities.CreateFactory 创建控制器；闸门不注册时应走默认值 Shared
        await using var f = await CoachFixture.Create();
        var services = new ServiceCollection();
        services.AddSingleton(new MeituanCollectorMonitor(_ => Task.FromResult(true)));
        services.AddSingleton(new MeituanCollectorTriggerClient(new HttpClient(CollectorStub()), Cfg));
        services.AddSingleton(f.NewContext());
        using var sp = services.BuildServiceProvider();

        var factory = ActivatorUtilities.CreateFactory(typeof(MeituanCollectorController), Type.EmptyTypes);
        var ctrl = Assert.IsType<MeituanCollectorController>(factory(sp, null));
        Assert.NotNull(ctrl);
    }

    [Fact]
    public async Task TriggerFailure_ReportsErrorAndReleasesGate()
    {
        var handler = new AsyncStubHandler(req => Task.FromResult(req.RequestUri!.AbsolutePath == "/trigger/today"
            ? Json(HttpStatusCode.ServiceUnavailable, "{\"ok\":false,\"error\":\"waiting_login\",\"message\":\"美团管家未登录，正在等待人工登录。\"}")
            : Json(HttpStatusCode.OK, "{\"ok\":true,\"round_running\":false}")));
        var gate = new MeituanTriggerTimingGate(TimeSpan.Zero);
        var (ctrl, f) = await NewController(handler, gate);
        await using var _ = f;

        var (body, json) = Unwrap(await ctrl.TriggerTimingTest());

        Assert.Equal(1, body.code);
        Assert.Contains("未登录", body.message);
        Assert.Contains("\"httpStatus\":503", json);
        Assert.Null(gate.TryEnter()); // 失败后闸门已释放
    }
}
