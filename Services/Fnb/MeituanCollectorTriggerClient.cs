using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SnowmeetApi.Services.Fnb
{
    /// <summary>
    /// 向美团管家采集机内网触发接口发送指令（POST /trigger/today、GET /status）。
    /// 配置文件：工作目录下 config.meituanCollectorTrigger（不进 git），格式 {"url":"http://172.31.40.36:9223","token":"..."}。
    /// </summary>
    public sealed class MeituanCollectorTriggerClient
    {
        public sealed class TriggerConfig
        {
            public string? url { get; set; }
            public string? token { get; set; }
        }

        public sealed class TriggerResult
        {
            public bool Ok { get; set; }
            public int StatusCode { get; set; }
            public string? Error { get; set; }
            /// <summary>等满时限还没结果：多半是采集机正抓着上一轮、这次在排队，不等于连不上。</summary>
            public bool TimedOut { get; set; }
            public object? Data { get; set; }
        }

        static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
        readonly HttpClient _http;
        readonly Func<TriggerConfig?> _configProvider;
        readonly SemaphoreSlim _unpaidCacheLock = new(1, 1);
        TriggerResult? _cachedAllUnpaid;
        DateTime _cachedAllUnpaidUtc = DateTime.MinValue;
        static readonly TimeSpan UnpaidCacheTtl = TimeSpan.FromSeconds(8);

        public MeituanCollectorTriggerClient() : this(SharedHttp, ReadConfig) { }

        public MeituanCollectorTriggerClient(HttpClient http, Func<TriggerConfig?> configProvider)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        }

        static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

        public static TriggerConfig? ReadConfig()
        {
            try
            {
                string path = Path.Combine(Util.workingPath, "config.meituanCollectorTrigger");
                if (!File.Exists(path)) return null;
                string raw = File.ReadAllText(path).Trim();
                if (raw.Length == 0) return null;
                return JsonSerializer.Deserialize<TriggerConfig>(raw, JsonOpts);
            }
            catch
            {
                return null;
            }
        }

        public async Task<TriggerResult> TriggerTodayAsync(bool force = false, bool wait = false, CancellationToken ct = default, TimeSpan? timeout = null, bool fullDay = false)
        {
            string qs = $"wait={(wait ? "1" : "0")}&force={(force ? "1" : "0")}" + (fullDay ? "&full_day=1" : "");
            TimeSpan actualTimeout = timeout ?? (wait ? TimeSpan.FromSeconds(250) : TimeSpan.FromSeconds(15));
            var res = await SendAsync(HttpMethod.Post, $"/trigger/today?{qs}", actualTimeout, ct);
            if (wait) InvalidateUnpaidCache();
            return res;
        }

        public Task<TriggerResult> GetStatusAsync(CancellationToken ct = default)
        {
            return SendAsync(HttpMethod.Get, "/status", TimeSpan.FromSeconds(10), ct);
        }

        public Task<TriggerResult> GetUnpaidOrdersAsync(string tableNo, CancellationToken ct = default)
        {
            string qs = Uri.EscapeDataString(tableNo ?? "");
            return SendAsync(HttpMethod.Get, $"/unpaid?table={qs}", TimeSpan.FromSeconds(8), ct);
        }

        /// <summary>这桌前天及更早、到现在还没结账的单。采集机版本旧、不认 scope 时会返回今天昨天的单，用 IsOlderScope 认出来。</summary>
        public Task<TriggerResult> GetOlderUnpaidOrdersAsync(string tableNo, CancellationToken ct = default) =>
            SendAsync(HttpMethod.Get, $"/unpaid?table={Uri.EscapeDataString(tableNo ?? "")}&scope=older", TimeSpan.FromSeconds(8), ct);

        public static bool IsOlderScope(JsonElement root) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty("scope", out var scope)
            && scope.ValueKind == JsonValueKind.String && scope.GetString() == "older";

        public sealed record TableItem(string name, string pinyin);
        public sealed record TableList(string? capturedAt, List<TableItem> tables);

        TableList? _tables;
        DateTime _tablesUtc = DateTime.MinValue;

        /// <summary>美团桌台名单（采集机每天抓一次），按美团里的顺序，桌名已去掉【】。缓存 10 分钟；采集机连不上时用上一次的，从没拿到过返回 null。</summary>
        public async Task<TableList?> GetTablesAsync(CancellationToken ct = default)
        {
            if (_tables != null && DateTime.UtcNow - _tablesUtc < TimeSpan.FromMinutes(10)) return _tables;
            var res = await SendAsync(HttpMethod.Get, "/tables", TimeSpan.FromSeconds(5), ct);
            if (res.Ok && res.Data is JsonElement root && ParseTables(root) is { tables.Count: > 0 } list)
            {
                _tables = list;
                _tablesUtc = DateTime.UtcNow;
            }
            return _tables;
        }

        /// <summary>采集机上全部订单里这道菜的每一笔（含没关联小程序订单的）。采集机连不上或版本旧时返回 null。</summary>
        public async Task<List<MeituanDishStockService.DishOrderLine>?> GetDishOrderLinesAsync(string dishCode, int days, CancellationToken ct = default)
        {
            string code = dishCode.Trim();
            var res = await SendAsync(HttpMethod.Get, $"/dish-orders?code={Uri.EscapeDataString(code)}&days={days}", TimeSpan.FromSeconds(6), ct);
            if (!res.Ok || res.Data is not JsonElement root || root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array)
                return null;
            static string Text(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var lines = new List<MeituanDishStockService.DishOrderLine>();
            foreach (var order in orders.EnumerateArray())
            {
                if (order.ValueKind != JsonValueKind.Object || !order.TryGetProperty("items", out var items)) continue;
                foreach (var line in MeituanOrderViewService.ReadDishTimeLines($"{{\"detail\":{{\"itemList\":{items.GetRawText()}}}}}", code))
                    lines.Add(new MeituanDishStockService.DishOrderLine
                    {
                        meituan_order_no = Text(order, "order_no"),
                        table_name = MeituanOrderSyncService.NormalizeTableNo(Text(order, "table")),
                        qty = line.Qty,
                        item_time = line.ItemTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        return_time = line.ReturnTime?.ToString("yyyy-MM-dd HH:mm:ss")
                    });
            }
            return lines;
        }

        static TableList? ParseTables(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tables", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
            static string Text(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var tables = rows.EnumerateArray()
                .Select(t => new TableItem(MeituanOrderSyncService.NormalizeTableNo(Text(t, "name")), MeituanOrderSyncService.NormalizeTableNo(Text(t, "pinyin"))))
                .Where(t => t.name.Length is > 0 and <= 30)
                .DistinctBy(t => t.name)
                .ToList();
            return new TableList(Text(root, "captured_at"), tables);
        }

        public void InvalidateUnpaidCache()
        {
            _cachedAllUnpaid = null;
            _cachedAllUnpaidUtc = DateTime.MinValue;
        }

        public async Task<TriggerResult> GetAllUnpaidOrdersCachedAsync(bool bypassCache = false, CancellationToken ct = default)
        {
            if (!bypassCache && _cachedAllUnpaid is { Ok: true } fastCached &&
                (DateTime.UtcNow - _cachedAllUnpaidUtc) < UnpaidCacheTtl)
            {
                return fastCached;
            }

            await _unpaidCacheLock.WaitAsync(ct);
            try
            {
                if (!bypassCache && _cachedAllUnpaid is { Ok: true } cached &&
                    (DateTime.UtcNow - _cachedAllUnpaidUtc) < UnpaidCacheTtl)
                {
                    return cached;
                }

                var res = await GetUnpaidOrdersAsync("", ct);
                if (res.Ok)
                {
                    _cachedAllUnpaid = res;
                    _cachedAllUnpaidUtc = DateTime.UtcNow;
                }
                return res;
            }
            finally
            {
                _unpaidCacheLock.Release();
            }
        }

        public Task<TriggerResult> TriggerDishOutStockSyncAsync(bool wait = true, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            string qs = $"wait={(wait ? "1" : "0")}";
            TimeSpan actualTimeout = timeout ?? (wait ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(15));
            return SendAsync(HttpMethod.Post, $"/trigger/dish-out-stock-sync?{qs}", actualTimeout, ct);
        }

        async Task<TriggerResult> SendAsync(HttpMethod method, string pathAndQuery, TimeSpan timeout, CancellationToken ct)
        {
            var cfg = _configProvider();
            string? baseUrl = cfg?.url?.Trim();
            string? token = cfg?.token?.Trim();
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                return new TriggerResult
                {
                    Ok = false,
                    StatusCode = 0,
                    Error = "未配置采集机触发地址或令牌（config.meituanCollectorTrigger）"
                };
            }

            if (!Uri.TryCreate(baseUrl.TrimEnd('/') + pathAndQuery, UriKind.Absolute, out var uri))
            {
                return new TriggerResult
                {
                    Ok = false,
                    StatusCode = 0,
                    Error = "采集机触发地址格式无效"
                };
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var req = new HttpRequestMessage(method, uri);
            req.Headers.TryAddWithoutValidation("X-Trigger-Token", token);

            try
            {
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                object? parsed = TryParseBody(body, out var errorFromJson);
                if (resp.IsSuccessStatusCode)
                {
                    return new TriggerResult
                    {
                        Ok = true,
                        StatusCode = (int)resp.StatusCode,
                        Data = parsed
                    };
                }
                return new TriggerResult
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = errorFromJson ?? $"采集机返回异常（HTTP {(int)resp.StatusCode}）",
                    Data = parsed
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new TriggerResult
                {
                    Ok = false,
                    StatusCode = 0,
                    TimedOut = true,
                    Error = "连接采集机超时，请检查内网连通性和安全组 9223 端口"
                };
            }
            catch (HttpRequestException ex)
            {
                return new TriggerResult
                {
                    Ok = false,
                    StatusCode = 0,
                    Error = $"无法连接采集机：{ex.Message}"
                };
            }
        }

        static object? TryParseBody(string body, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement.Clone();
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                        error = msg.GetString();
                    else if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                        error = err.GetString();
                }
                return root;
            }
            catch
            {
                return body;
            }
        }
    }
}
