using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Controllers.Fnb;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using Xunit;

namespace SnowmeetApi.Tests;

public class MeituanCollectorTriggerTests
{
    sealed class StubHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }

    static MeituanCollectorTriggerClient.TriggerConfig Cfg() => new()
    {
        url = "http://172.31.40.36:9223",
        token = "tok-secret-123"
    };

    [Fact]
    public async Task MissingConfig_ReturnsFriendlyError()
    {
        var client = new MeituanCollectorTriggerClient(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), () => null);
        var res = await client.TriggerTodayAsync();
        Assert.False(res.Ok);
        Assert.Contains("未配置", res.Error);
    }

    [Fact]
    public async Task TriggerToday_SendsPostWithTokenAndQuery()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent("{\"ok\":true,\"status\":\"queued\",\"force\":true}", Encoding.UTF8, "application/json")
        });
        var client = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);

        var res = await client.TriggerTodayAsync(force: true, wait: false);

        Assert.True(res.Ok);
        Assert.Equal(202, res.StatusCode);
        var json = JsonSerializer.Serialize(new ApiResult<object?> { code = 0, message = "", data = res.Data });
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"status\":\"queued\"", json);
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("http://172.31.40.36:9223/trigger/today?wait=0&force=1", req.RequestUri!.ToString());
        Assert.Equal("tok-secret-123", Assert.Single(req.Headers.GetValues("X-Trigger-Token")));
    }

    [Fact]
    public async Task GetStatus_SendsGetWithToken()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true,\"round_running\":false,\"backfill_pending\":10}", Encoding.UTF8, "application/json")
        });
        var client = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);

        var res = await client.GetStatusAsync();

        Assert.True(res.Ok);
        Assert.Equal(200, res.StatusCode);
        var json = JsonSerializer.Serialize(new ApiResult<object?> { code = 0, message = "", data = res.Data });
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"backfill_pending\":10", json);
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("http://172.31.40.36:9223/status", req.RequestUri!.ToString());
        Assert.Equal("tok-secret-123", Assert.Single(req.Headers.GetValues("X-Trigger-Token")));
    }

    [Fact]
    public async Task Upstream503_AndNetworkException_ReturnFriendlyError()
    {
        var handler503 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{\"ok\":false,\"error\":\"waiting_login\",\"message\":\"美团管家未登录，正在等待人工登录。\"}", Encoding.UTF8, "application/json")
        });
        var client503 = new MeituanCollectorTriggerClient(new HttpClient(handler503), Cfg);
        var res503 = await client503.TriggerTodayAsync();
        Assert.False(res503.Ok);
        Assert.Equal(503, res503.StatusCode);
        Assert.Contains("未登录", res503.Error);

        var handlerErr = new StubHandler(_ => throw new HttpRequestException("Connection refused"));
        var clientErr = new MeituanCollectorTriggerClient(new HttpClient(handlerErr), Cfg);
        var resErr = await clientErr.GetStatusAsync();
        Assert.False(resErr.Ok);
        Assert.Contains("无法连接采集机", resErr.Error);
    }

    [Fact]
    public async Task DishStockHistory_没关联的美团单带桌号_已关联的不重复_采集机连不上时为空()
    {
        await using var f = await CoachFixture.Create();
        var at = DateTime.Today.AddDays(-1).AddHours(18);
        long ms = new DateTimeOffset(at, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        string item = $$"""{"spuId":101,"count":2,"status":3,"createdTime":{{ms}},"modifyTime":{{ms + 60000}}}""";
        var linked = new MeituanOrder { order_no = "N1", raw_table_name = "【卡2】", order_time = at, latest_json = $$$"""{"detail":{"itemList":[{{{item}}}]}}""" };
        var mini = new Order { code = "QJ_A", valid = 1, shop = "x", type = "餐饮" };
        f.Db.AddRange(linked, mini);
        await f.Db.SaveChangesAsync();
        f.Db.meituanOrderLink.Add(new MeituanOrderLink { meituan_order_id = linked.id, meituan_order_no = "N1", order_id = mini.id, active = true });
        await f.Db.SaveChangesAsync();

        bool online = true;
        var handler = new StubHandler(_ => online
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"ok":true,"orders":[{"order_no":"N1","table":"【卡2】","items":[{{item}}]},{"order_no":"N2","table":"【厅6】","items":[{{item}}]}]}""", Encoding.UTF8, "application/json")
            }
            : throw new HttpRequestException("refused"));
        var ctrl = new MeituanCollectorController(new MeituanCollectorMonitor(_ => Task.FromResult(true)), new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg), f.NewContext())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        async Task<MeituanDishStockService.DishStockHistoryResponse> Get() =>
            Assert.IsType<ApiResult<MeituanDishStockService.DishStockHistoryResponse?>>(Assert.IsType<OkObjectResult>((await ctrl.DishStockHistory("101", sessionKey: "session-7")).Result).Value).data!;

        var res = await Get();
        Assert.Equal("/dish-orders?code=101&days=30", handler.Requests.Single().RequestUri!.PathAndQuery);
        Assert.Equal("N1", Assert.Single(res.order_lines).meituan_order_no);
        var line = Assert.Single(res.unlinked_lines!);
        Assert.Equal(("N2", "厅6", 2m, at.ToString("yyyy-MM-dd HH:mm:ss"), at.AddMinutes(1).ToString("yyyy-MM-dd HH:mm:ss")),
            (line.meituan_order_no, line.table_name, line.qty, line.item_time, line.return_time));

        online = false;
        res = await Get();
        Assert.Null(res.unlinked_lines);
        Assert.Single(res.order_lines);
    }

    [Fact]
    public async Task Tables_去掉书名括号_缓存_采集机连不上时沿用上一次()
    {
        await using var f = await CoachFixture.Create();
        bool online = false;
        var handler = new StubHandler(_ => online
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"captured_at":"2026-12-20 15:00:00","tables":[{"name":"【厅1】","pinyin":"【T1】"},{"name":"后门冷柜","pinyin":"HMLG"},{"name":"【厅1】"},{"name":""},{"name":null}]}""", Encoding.UTF8, "application/json")
            }
            : throw new HttpRequestException("refused"));
        var client = new MeituanCollectorTriggerClient(new HttpClient(handler), Cfg);
        var ctrl = new MeituanCollectorController(new MeituanCollectorMonitor(_ => Task.FromResult(true)), client, f.NewContext())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Assert.IsType<UnauthorizedResult>((await ctrl.Tables("invalid-session")).Result);
        async Task<ApiResult<MeituanCollectorTriggerClient.TableList?>> Get() =>
            Assert.IsType<ApiResult<MeituanCollectorTriggerClient.TableList?>>(Assert.IsType<OkObjectResult>((await ctrl.Tables("session-7")).Result).Value);

        Assert.Equal(1, (await Get()).code);
        online = true;
        var ok = await Get();
        Assert.Equal(0, ok.code);
        Assert.Equal(new[] { "厅1", "后门冷柜" }, ok.data!.tables.Select(t => t.name));
        Assert.Equal("HMLG", ok.data.tables[1].pinyin);
        int sent = handler.Requests.Count;
        online = false;
        Assert.Equal(2, (await Get()).data!.tables.Count);
        Assert.Equal(sent, handler.Requests.Count);
    }

    [Fact]
    public async Task Controller_RejectsUnauthenticatedRequests()
    {
        await using var f = await CoachFixture.Create();
        var monitor = new MeituanCollectorMonitor(_ => Task.FromResult(true));
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), () => null);
        var ctrl = new MeituanCollectorController(monitor, trigger, f.NewContext())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        Assert.IsType<UnauthorizedResult>((await ctrl.TriggerToday(sessionKey: null)).Result);
        Assert.IsType<UnauthorizedResult>((await ctrl.TriggerToday(sessionKey: "invalid-session")).Result);
        Assert.IsType<UnauthorizedResult>((await ctrl.TriggerStatus(sessionKey: "")).Result);
    }
}
