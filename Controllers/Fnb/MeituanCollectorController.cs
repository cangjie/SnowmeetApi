using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;

namespace SnowmeetApi.Controllers.Fnb
{
    public sealed class FlexibleBoolModelBinder : Microsoft.AspNetCore.Mvc.ModelBinding.IModelBinder
    {
        public Task BindModelAsync(Microsoft.AspNetCore.Mvc.ModelBinding.ModelBindingContext bindingContext)
        {
            var valueProviderResult = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);
            if (valueProviderResult == Microsoft.AspNetCore.Mvc.ModelBinding.ValueProviderResult.None)
                return Task.CompletedTask;

            var raw = (valueProviderResult.FirstValue ?? "").Trim().ToLowerInvariant();
            if (raw is "" or "0" or "false" or "no" or "off")
            {
                bindingContext.Result = Microsoft.AspNetCore.Mvc.ModelBinding.ModelBindingResult.Success(false);
                return Task.CompletedTask;
            }
            if (raw is "1" or "true" or "yes" or "on")
            {
                bindingContext.Result = Microsoft.AspNetCore.Mvc.ModelBinding.ModelBindingResult.Success(true);
                return Task.CompletedTask;
            }
            bindingContext.ModelState.TryAddModelError(bindingContext.ModelName, $"The value '{valueProviderResult.FirstValue}' is not valid.");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 美团管家采集程序（Tools/meituan_collector）心跳接收、内网触发及订单匹配入库入口。
    /// 鉴权：请求头 X-Collector-Token，与服务器工作目录 config.meituanCollectorToken 的内容一致才接受；
    /// TriggerToday / TriggerStatus / LinkedOrders / OrderModLogs 也支持职级 >= 100 的员工 sessionKey 调用。
    /// 例外：临时计时接口 TriggerTimingTest 无需鉴权（用户 2026-12-11 要求，测完应删除）。
    /// 企业微信提醒由 MeituanCollectorMonitor 在服务器上发出（企业微信接口有 IP 白名单）。
    /// </summary>
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class MeituanCollectorController : ControllerBase
    {
        readonly MeituanCollectorMonitor _monitor;
        readonly MeituanCollectorTriggerClient _trigger;
        readonly ApplicationDBContext _db;
        readonly MeituanOrderSyncService _sync;
        readonly MeituanDishOutStockSyncService _dishOutStockSync;
        readonly MeituanDishStockService _dishStock;
        readonly MeituanTriggerTimingGate _timingGate;

        public MeituanCollectorController(
            MeituanCollectorMonitor monitor,
            MeituanCollectorTriggerClient trigger,
            ApplicationDBContext db,
            MeituanOrderSyncService? sync = null,
            MeituanTriggerTimingGate? timingGate = null,
            MeituanDishOutStockSyncService? dishOutStockSync = null,
            MeituanDishStockService? dishStock = null)
        {
            _monitor = monitor;
            _trigger = trigger;
            _db = db;
            _sync = sync ?? new MeituanOrderSyncService(db);
            _timingGate = timingGate ?? MeituanTriggerTimingGate.Shared;
            _dishOutStockSync = dishOutStockSync ?? new MeituanDishOutStockSyncService(db);
            _dishStock = dishStock ?? new MeituanDishStockService(db);
        }

        public static bool TokenMatches(string? expected, string? given)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(given)) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));
        }

        bool Authorized()
        {
            string token = Request?.Headers["X-Collector-Token"].ToString() ?? "";
            return TokenMatches(MeituanCollectorMonitor.ReadToken(), token);
        }

        async Task<(bool ok, Staff? staff)> AuthorizedStaffContext(string? sessionKey)
        {
            if (Authorized()) return (true, null);
            if (string.IsNullOrWhiteSpace(sessionKey)) return (false, null);
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, "wechat_mini_openid");
            return (staff != null && staff.title_level >= 100, staff);
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> Heartbeat([FromBody] MeituanCollectorMonitor.Heartbeat body)
        {
            if (!Authorized()) return Unauthorized();
            var sent = await _monitor.OnHeartbeat(body);
            return Ok(new ApiResult<object> { code = 0, message = "", data = new { notified = sent.Count } });
        }

        [HttpGet]
        public ActionResult<ApiResult<object>> Status()
        {
            if (!Authorized()) return Unauthorized();
            return Ok(new ApiResult<object> { code = 0, message = "", data = _monitor.Current });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> TriggerToday(string? sessionKey = null, bool force = false, bool wait = false, bool fullDay = false)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _trigger.TriggerTodayAsync(force: force, wait: wait, ct: ct, fullDay: fullDay);
            return Ok(new ApiResult<object?> { code = res.Ok ? 0 : 1, message = res.Error ?? "", data = res.Data });
        }

        /// <summary>
        /// 临时计时测试（无需鉴权，浏览器直接打开）：触发采集机立即抓一轮（最近一个 15:00 起下的店内订单），等它抓完，
        /// 返回各段耗时和这一轮抓到的订单明细 orders（用户 2026-12-11 要求；明细由采集机整理，只含桌号、时间、状态、
        /// 金额、菜品、支付方式，不含会员、挂账人、收银员等人员信息）。
        /// table 可选：抓完再查这张桌的美团未结账单数（只给数量）。timeoutSeconds 默认 55（nginx 默认 60 秒断开），可调 5～240。
        /// 同一时间只放行一个请求，结束后冷却 10 秒。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> TriggerTimingTest(string? table = null, int timeoutSeconds = 55)
        {
            string? busy = _timingGate.TryEnter();
            if (busy != null) return Ok(new ApiResult<object?> { code = 1, message = busy, data = null });
            try
            {
                var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
                int timeout = Math.Clamp(timeoutSeconds, 5, 240);
                var startedAt = DateTime.Now;
                var total = Stopwatch.StartNew();
                var step = Stopwatch.StartNew();

                var status = await _trigger.GetStatusAsync(ct);
                long statusMs = step.ElapsedMilliseconds;

                step.Restart();
                var trig = await _trigger.TriggerTodayAsync(force: false, wait: true, ct: ct, timeout: TimeSpan.FromSeconds(timeout));
                long triggerMs = step.ElapsedMilliseconds;
                // 我们这边等满 timeout 被掐断时，客户端报的是「连接采集机超时」，这里单独标出来
                bool timedOut = !trig.Ok && trig.StatusCode == 0 && triggerMs >= timeout * 1000L - 500;

                object? unpaid = null;
                string normalizedTable = MeituanOrderSyncService.NormalizeTableNo(table);
                if (!string.IsNullOrEmpty(normalizedTable))
                {
                    step.Restart();
                    var res = await _trigger.GetUnpaidOrdersAsync(normalizedTable, ct);
                    unpaid = new
                    {
                        table = normalizedTable,
                        ms = step.ElapsedMilliseconds,
                        ok = res.Ok,
                        error = res.Error,
                        count = JsonArrayCount(res.Data, "orders")
                    };
                }
                total.Stop();

                var lastRound = JsonProp(status.Data, "last_round");
                var data = new
                {
                    startedAt = startedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    finishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    totalMs = total.ElapsedMilliseconds,
                    totalSeconds = Math.Round(total.Elapsed.TotalSeconds, 1),
                    timeoutSeconds = timeout,
                    statusBefore = new
                    {
                        ms = statusMs,
                        ok = status.Ok,
                        error = status.Error,
                        roundRunning = JsonBool(status.Data, "round_running"),
                        pendingTrigger = JsonBool(status.Data, "pending_trigger"),
                        waitingLogin = JsonBool(status.Data, "waiting_login"),
                        lastRoundAt = lastRound.HasValue ? JsonString(lastRound.Value, "at") : null
                    },
                    trigger = new
                    {
                        ms = triggerMs,
                        ok = trig.Ok,
                        timedOut,
                        httpStatus = trig.StatusCode,
                        error = timedOut ? $"等了 {timeout} 秒采集机仍未抓完" : trig.Error,
                        at = JsonString(trig.Data, "at"),
                        orders = JsonLong(trig.Data, "orders"),
                        detailsFetched = JsonLong(trig.Data, "details_fetched"),
                        detailsSkipped = JsonLong(trig.Data, "details_skipped"),
                        changed = JsonLong(trig.Data, "changed"),
                        refundsSeen = JsonLong(trig.Data, "refunds_seen")
                    },
                    unpaid,
                    orderCount = JsonArrayCount(trig.Data, "order_details") ?? 0,
                    orders = JsonProp(trig.Data, "order_details")
                };
                string message = trig.Ok ? "" : (timedOut ? $"等了 {timeout} 秒采集机仍未抓完" : trig.Error ?? "触发失败");
                return Ok(new ApiResult<object?> { code = trig.Ok ? 0 : 1, message = message, data = data });
            }
            finally
            {
                _timingGate.Exit();
            }
        }

        static JsonElement? JsonProp(object? data, string name)
        {
            if (data is JsonElement el && el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)) return v;
            return null;
        }

        static bool? JsonBool(object? data, string name) => JsonProp(data, name)?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };

        static long? JsonLong(object? data, string name)
        {
            var v = JsonProp(data, name);
            return v is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var i) ? i : null;
        }

        static string? JsonString(object? data, string name)
        {
            var v = JsonProp(data, name);
            return v is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        }

        static int? JsonArrayCount(object? data, string name)
        {
            var v = JsonProp(data, name);
            return v is { ValueKind: JsonValueKind.Array } a ? a.GetArrayLength() : null;
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> TriggerStatus(string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _trigger.GetStatusAsync(ct);
            return Ok(new ApiResult<object?> { code = res.Ok ? 0 : 1, message = res.Error ?? "", data = res.Data });
        }

        /// <summary>美团桌台名单，小程序选桌用。</summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanCollectorTriggerClient.TableList?>>> Tables(string? sessionKey = null)
        {
            if (!(await AuthorizedStaffContext(sessionKey)).ok) return Unauthorized();
            var list = await _trigger.GetTablesAsync(HttpContext?.RequestAborted ?? CancellationToken.None);
            return Ok(new ApiResult<MeituanCollectorTriggerClient.TableList?> { code = list == null ? 1 : 0, message = list == null ? "还没有桌台名单" : "", data = list });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>>> TableUnpaidOrders(
            string? tableNo = null,
            string? sessionKey = null,
            [ModelBinder(BinderType = typeof(FlexibleBoolModelBinder))] bool refresh = false,
            [ModelBinder(BinderType = typeof(FlexibleBoolModelBinder))] bool all = false,
            [ModelBinder(BinderType = typeof(FlexibleBoolModelBinder))] bool includeOlder = false)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            string normalizedTable = MeituanOrderSyncService.NormalizeTableNo(tableNo);
            if (!all && string.IsNullOrEmpty(normalizedTable))
            {
                return Ok(new ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>
                {
                    code = 0,
                    message = "",
                    data = new MeituanOrderViewService.TableUnpaidMeituanResponse { collectorOnline = true }
                });
            }

            string? refreshWarning = null;
            bool refreshPending = false;
            if (refresh)
            {
                var trig = await _trigger.TriggerTodayAsync(force: false, wait: true, ct: ct, timeout: TimeSpan.FromSeconds(25));
                refreshPending = trig.TimedOut;
                if (!trig.Ok)
                    refreshWarning = refreshPending ? "美团还在抓取，先显示上一次的数据" : trig.Error ?? "即时刷新未完成，已展示最近缓存";
            }

            var res = await _trigger.GetAllUnpaidOrdersCachedAsync(bypassCache: refresh, ct);
            if (!res.Ok || res.Data is not System.Text.Json.JsonElement el)
            {
                return Ok(new ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>
                {
                    code = 0,
                    message = "",
                    data = new MeituanOrderViewService.TableUnpaidMeituanResponse
                    {
                        collectorOnline = false,
                        message = res.Error ?? "美团采集机暂不可达",
                        refreshWarning = refreshWarning
                    }
                });
            }

            var parsed = MeituanOrderViewService.ParseCollectorUnpaid(el);
            parsed.refreshWarning = refreshWarning;
            parsed.refreshPending = refreshPending;

            var syncItems = MeituanOrderViewService.ParseCollectorUnpaidSyncItems(el);
            MeituanUnpaidSnapshotCache.PutRange(syncItems);

            if (all && _db != null) parsed.settledUnpaidOrders = await LoadSettledUnpaidAsync(parsed.orders, includeTestLinks, ct);

            if (!all)
            {
                parsed.orders = parsed.orders
                    .Where(o => MeituanOrderSyncService.NormalizeTableNo(o.tableNo) == normalizedTable)
                    .ToList();
            }
            if (includeOlder)
            {
                var older = await _trigger.GetOlderUnpaidOrdersAsync(all ? "" : normalizedTable, ct);
                if (!older.Ok || older.Data is not System.Text.Json.JsonElement olderEl)
                    parsed.refreshWarning ??= "更早的未结单没查到，请点刷新重试";
                else if (MeituanCollectorTriggerClient.IsOlderScope(olderEl))
                {
                    MeituanUnpaidSnapshotCache.PutRange(MeituanOrderViewService.ParseCollectorUnpaidSyncItems(olderEl));
                    var known = parsed.orders.Select(o => o.orderNo).ToHashSet(StringComparer.Ordinal);
                    foreach (var o in MeituanOrderViewService.ParseCollectorUnpaid(olderEl).orders)
                    {
                        if (!known.Add(o.orderNo)) continue;
                        o.IsOlder = true;
                        parsed.orders.Add(o);
                    }
                }
            }

            if (_db != null)
            {
                var orderNos = parsed.orders
                    .Select(o => o.orderNo)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct()
                    .ToList();

                if (orderNos.Count > 0)
                {
                    var activeLinks = await (
                        from l in _db.meituanOrderLink.AsNoTracking()
                        join o in _db.order.AsNoTracking() on l.order_id equals o.id
                        where l.active && o.valid == 1 && (o.is_test == 0 || (includeTestLinks && o.is_test == 1)) && orderNos.Contains(l.meituan_order_no)
                        orderby l.id descending
                        select new
                        {
                            l.meituan_order_no,
                            LinkId = l.id,
                            MeituanId = l.meituan_order_id,
                            OrderId = o.id,
                            OrderCode = o.code ?? "",
                            RestaurantOrderId = l.restaurant_order_id,
                            l.match_tier,
                            l.match_reason,
                            o.closed,
                            o.dealed,
                            o.pay_option,
                            o.entertain,
                            HasPaid = _db.orderPayment.Any(p => p.order_id == o.id && p.valid == 1 && p.status == "支付成功"),
                            Paid = _db.orderPayment.Where(p => p.order_id == o.id && p.valid == 1 && p.status == "支付成功").Sum(p => (double?)p.amount) ?? 0
                        }).ToListAsync(ct);

                    var linkMap = activeLinks
                        .GroupBy(x => x.meituan_order_no, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                    if (linkMap.Count > 0)
                    {
                        var unlinked = new List<MeituanOrderViewService.MeituanOrderDetailView>();
                        foreach (var ord in parsed.orders)
                        {
                            if (linkMap.TryGetValue(ord.orderNo, out var lk))
                            {
                                ord.linkId = lk.LinkId;
                                ord.meituanId = lk.MeituanId;
                                ord.orderId = lk.OrderId;
                                ord.orderCode = lk.OrderCode;
                                ord.orderState = MeituanOrderViewService.MiniOrderState(lk.closed, lk.dealed, lk.pay_option, lk.entertain, lk.HasPaid);
                                ord.orderPaid = decimal.Round((decimal)lk.Paid, 2);
                                ord.restaurantOrderId = lk.RestaurantOrderId;
                                ord.matchTier = lk.match_tier;
                                ord.matchReason = lk.match_reason;
                                bool isUnpaidOpen = lk.closed == 0 && lk.dealed == 0 && !lk.HasPaid && (lk.pay_option ?? "").Trim() != "挂账";
                                if (isUnpaidOpen)
                                {
                                    ord.isPreCreatedUnpaid = true;
                                    ord.miniDiscounts = await _db.discount.AsNoTracking()
                                        .Where(d => d.order_id == lk.OrderId && d.valid == 1 && d.sub_biz_type == RestaurantDiscountService.MiniSelfPaySubBizType)
                                        .OrderBy(d => d.id)
                                        .Select(d => new SelfPayDiscountItem(d.biz_type ?? "", (decimal)d.amount, d.memo))
                                        .ToListAsync(ct);

                                    var activeSessions = await _db.restaurantSelfPaySession.AsTracking()
                                        .Where(s => s.order_id == lk.OrderId && !s.stopped)
                                        .ToListAsync(ct);
                                    bool stoppedAny = false;
                                    foreach (var sess in activeSessions)
                                    {
                                        if (RestaurantSelfPayController.ExtractMtReceivable(sess.tables_json) is decimal prevRec &&
                                            Math.Abs(prevRec - ord.receivable) > 0.005m)
                                        {
                                            sess.stopped = true;
                                            stoppedAny = true;
                                        }
                                    }
                                    if (stoppedAny) await _db.SaveChangesAsync(ct);

                                    parsed.linkedOrders.Add(ord);
                                }
                                else
                                {
                                    parsed.linkedOrders.Add(ord);
                                }
                            }
                            else
                            {
                                unlinked.Add(ord);
                            }
                        }
                        parsed.orders = unlinked;
                    }
                }

                SplitOlder(parsed);
                parsed.matchedOrder = all ? null : parsed.orders.FirstOrDefault();

                if (!all && parsed.orders.Count == 0 && parsed.linkedOrders.Count == 0 && parsed.olderOrders.Count == 0)
                {
                    var sinceDate = DateTime.Today.AddDays(-1);
                    var recent = await (
                        from l in _db.meituanOrderLink.AsNoTracking()
                        join mo in _db.meituanOrder.AsNoTracking() on l.meituan_order_id equals mo.id
                        join o in _db.order.AsNoTracking() on l.order_id equals o.id
                        where l.active && o.valid == 1 && (o.is_test == 0 || (includeTestLinks && o.is_test == 1))
                              && mo.table_no == normalizedTable && mo.business_date >= sinceDate
                        orderby l.id descending
                        select new
                        {
                            mo.order_no,
                            mo.status,
                            mo.status_name,
                            mo.table_no,
                            mo.receivable,
                            mo.order_time,
                            OrderId = o.id,
                            OrderCode = o.code ?? "",
                            l.restaurant_order_id,
                            o.closed,
                            o.dealed,
                            o.pay_option,
                            o.entertain,
                            HasPaid = _db.orderPayment.Any(p => p.order_id == o.id && p.valid == 1 && p.status == "支付成功")
                        }).FirstOrDefaultAsync(ct);

                    if (recent != null)
                    {
                        parsed.recentLinkedOrder = new MeituanOrderViewService.MeituanOrderDetailView
                        {
                            orderNo = recent.order_no,
                            status = recent.status,
                            statusName = recent.status_name ?? (recent.status == 200 ? "未结账" : "已结账"),
                            tableNo = recent.table_no ?? normalizedTable,
                            receivable = decimal.Round(recent.receivable, 2),
                            orderTime = recent.order_time?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                            orderId = recent.OrderId,
                            orderCode = recent.OrderCode,
                            orderState = MeituanOrderViewService.MiniOrderState(recent.closed, recent.dealed, recent.pay_option, recent.entertain, recent.HasPaid),
                            restaurantOrderId = recent.restaurant_order_id
                        };
                    }
                }
            }
            else
            {
                SplitOlder(parsed);
                parsed.matchedOrder = all ? null : parsed.orders.FirstOrDefault();
            }

            return Ok(new ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>
            {
                code = 0,
                message = "",
                data = parsed
            });
        }

        // 收银机上结了账、小程序还没收到钱的单，翻台前一直要在桌台上看得到（用户 2027-01-02）。
        // 翻台 = 这桌后来又开了单：美团现在的未结单、库里的美团单、或者小程序新建的单，有一样就算。
        // 翻台后的单要是没用过小程序、直接在收银机结掉了，库里没有它，这里看不出来。
        async Task<List<MeituanOrderViewService.MeituanOrderDetailView>> LoadSettledUnpaidAsync(
            IReadOnlyList<MeituanOrderViewService.MeituanOrderDetailView> open, bool includeTest, System.Threading.CancellationToken ct)
        {
            var testSince = DateTime.Today.AddDays(-1); // 以前的测试单不再提
            var rows = await (
                from l in _db!.meituanOrderLink.AsNoTracking()
                join mo in _db.meituanOrder.AsNoTracking() on l.meituan_order_id equals mo.id
                join o in _db.order.AsNoTracking() on l.order_id equals o.id
                where l.active && mo.status == 300 && mo.table_no != null && mo.table_no != "" && mo.order_time != null
                      && o.valid == 1 && o.closed == 0 && o.dealed == 0 && (o.pay_option == null || o.pay_option != "挂账")
                      && (o.is_test == 0 || (includeTest && o.create_date >= testSince))
                      && !_db.orderPayment.Any(p => p.order_id == o.id && p.valid == 1 && p.status == "支付成功")
                      && !_db.meituanOrder.Any(n => n.table_no == mo.table_no && n.order_time > mo.order_time)
                orderby mo.order_time descending
                select new { l, mo, o.code, o.paying_amount, o.is_test }).ToListAsync(ct);
            if (rows.Count == 0) return new();

            var since = rows.Min(r => r.mo.checkout_time ?? r.mo.order_time!.Value);
            var later = await (
                from r in _db.restaurantOrder.AsNoTracking()
                join o in _db.order.AsNoTracking() on r.order_id equals o.id
                where !r.deleted && o.valid == 1 && o.create_date > since
                select new { r.order_id, r.table_no, o.create_date }).ToListAsync(ct);
            bool TurnedOver(string table, DateTime opened, DateTime settled, int orderId) =>
                open.Any(x => MeituanOrderSyncService.NormalizeTableNo(x.tableNo) == table && DateTime.TryParse(x.orderTime, out var at) && at > opened)
                || later.Any(x => x.order_id != orderId && x.create_date > settled && MeituanOrderSyncService.NormalizeTableNo(x.table_no) == table);

            // 刚结账、采集机的未结名单还没更新的，名单里已经有它，不重复列
            return rows.Where(r => open.All(x => x.orderNo != r.mo.order_no) && !TurnedOver(r.mo.table_no!, r.mo.order_time!.Value, r.mo.checkout_time ?? r.mo.order_time.Value, r.l.order_id))
                .Select(r => new MeituanOrderViewService.MeituanOrderDetailView
                {
                    orderNo = r.mo.order_no,
                    status = r.mo.status,
                    statusName = r.mo.status_name ?? "已结账",
                    tableNo = r.mo.table_no,
                    receivable = decimal.Round(r.paying_amount > 0 ? (decimal)r.paying_amount : r.mo.receivable, 2),
                    orderTime = r.mo.order_time!.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    orderId = r.l.order_id,
                    orderCode = r.code ?? "",
                    orderState = "未支付",
                    restaurantOrderId = r.l.restaurant_order_id
                }).ToList();
        }

        // 更早的未结单和今天、昨天的一起查完关联订单，再单独拿出来，免得被自动选中
        static void SplitOlder(MeituanOrderViewService.TableUnpaidMeituanResponse parsed)
        {
            parsed.olderOrders = parsed.orders.Concat(parsed.linkedOrders).Where(o => o.IsOlder)
                .OrderByDescending(o => o.orderTime, StringComparer.Ordinal).ToList();
            parsed.orders.RemoveAll(o => o.IsOlder);
            parsed.linkedOrders.RemoveAll(o => o.IsOlder);
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanOrderSyncService.SyncBatchResult>>> MatchAndSync([FromBody] MeituanOrderSyncService.SyncBatchRequest body)
        {
            if (!Authorized()) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _sync.MatchAndSyncAsync(body, ct);
            _trigger.InvalidateUnpaidCache();
            return Ok(new ApiResult<MeituanOrderSyncService.SyncBatchResult> { code = 0, message = "", data = res });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanDishOutStockSyncService.SyncDishOutStockResult?>>> SyncDishOutStock([FromBody] MeituanDishOutStockSyncService.SyncDishOutStockRequest body)
        {
            if (!Authorized()) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            try
            {
                var res = await _dishOutStockSync.SyncBatchAsync(body, ct);
                return Ok(new ApiResult<MeituanDishOutStockSyncService.SyncDishOutStockResult?> { code = 0, message = "", data = res });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<MeituanDishOutStockSyncService.SyncDishOutStockResult?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> DishOutStock(string? date = null, string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var q = _db.meituanDishOutStock.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(date) && DateTime.TryParse(date.Trim(), out var d))
                q = q.Where(x => x.stat_date == d.Date);
            var rows = await q
                .OrderByDescending(x => x.stat_date)
                .ThenBy(x => x.id)
                .Take(500)
                .ToListAsync(ct);
            var list = rows
                .OrderByDescending(x => x.stat_date)
                .ThenByDescending(x => x.deduct_qty)
                .ThenBy(x => x.id)
                .Select(x => new
                {
                    x.id,
                    stat_date = x.stat_date.ToString("yyyy-MM-dd"),
                    x.window_start,
                    x.window_end,
                    x.dish_code,
                    x.dish_name,
                    x.dish_tag,
                    x.category_name,
                    x.deduct_qty,
                    x.return_qty,
                    x.out_stock_count,
                    x.captured_at,
                    x.update_date
                })
                .ToList();
            return Ok(new ApiResult<object?> { code = 0, message = "", data = list });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanDishOutStockSyncService.SyncRealtimeResult?>>> SyncDishOutStockRealtime(
            [FromBody] MeituanDishOutStockSyncService.SyncRealtimeRequest body)
        {
            if (!Authorized()) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            try
            {
                var res = await _dishOutStockSync.SyncRealtimeAsync(body, ct);
                await _monitor.RecordDishStockQueryAsync(body);
                return Ok(new ApiResult<MeituanDishOutStockSyncService.SyncRealtimeResult?> { code = 0, message = "", data = res });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<MeituanDishOutStockSyncService.SyncRealtimeResult?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanDishStockService.DishStockSnapshotResponse?>>> DishStockSnapshot(
            string? date = null,
            string? time = null,
            string? categories = null,
            int? stocktakeId = null,
            bool refresh = false,
            string? sessionKey = null,
            string? startDate = null,
            bool draft = false,
            bool openDraft = false)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;

            DateTime? targetDate = null;
            if (!string.IsNullOrWhiteSpace(date) && DateTime.TryParse(date.Trim(), out var parsedDate))
                targetDate = parsedDate.Date;

            TimeSpan? targetTime = null;
            if (!string.IsNullOrWhiteSpace(time) && TimeSpan.TryParse(time.Trim(), out var parsedTime))
                targetTime = parsedTime;

            string? refreshWarning = null;
            // 带 startDate 时按时间段查（startDate 6 点 到 date 次日 6 点），旧版小程序不带
            DateTime? rangeStart = null;
            if (targetDate.HasValue && DateTime.TryParse(startDate?.Trim(), out var parsedStart))
                rangeStart = parsedStart.Date;

            bool coversNow = !targetDate.HasValue || targetDate.Value == DateTime.Today
                || (rangeStart.HasValue && targetDate.Value.AddDays(1).AddHours(MeituanDishStockService.BizStartHour) > DateTime.Now);
            if (refresh && coversNow)
            {
                var trig = await _trigger.TriggerDishOutStockSyncAsync(wait: true, ct: ct, timeout: TimeSpan.FromSeconds(40));
                if (!trig.Ok)
                    refreshWarning = trig.Error ?? "即时刷新未完成，已展示最近同步数据";
            }

            var snapshot = await _dishStock.GetSnapshotAsync(targetDate, targetTime, categories, stocktakeId, ct: ct, rangeStart: rangeStart,
                draftStaffId: draft ? callerStaff?.id : null, openDraft: openDraft);
            snapshot.refresh_warning = refreshWarning;
            // 显示最近一次成功查询美团的时间；明细表只在有扣减时才有新行，不能代表查询时间
            if (_monitor.Current.dish_stock_queried_at is DateTime queriedAt)
                snapshot.last_sync_at = queriedAt.ToString("yyyy-MM-dd HH:mm:ss");
            return Ok(new ApiResult<MeituanDishStockService.DishStockSnapshotResponse?> { code = 0, message = "", data = snapshot });
        }

        /// <summary>边盘边存草稿，各人各自的；点「保存盘点」才生效</summary>
        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanDishStockService.SaveDraftResponse?>>> SaveDishStocktakeDraft(
            [FromBody] MeituanDishStockService.SaveDraftRequest body,
            string? sessionKey = null)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return Unauthorized();
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, "wechat_mini_openid");
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                var saved = await _dishStock.SaveDraftAsync(staff.id, body, ct: HttpContext?.RequestAborted ?? CancellationToken.None);
                return Ok(new ApiResult<MeituanDishStockService.SaveDraftResponse?> { code = 0, message = "", data = saved });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<MeituanDishStockService.SaveDraftResponse?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanDishStockService.StocktakeBrief?>>> SaveDishStocktake(
            [FromBody] MeituanDishStockService.SaveStocktakeRequest body,
            string? sessionKey = null)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return Unauthorized();
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, "wechat_mini_openid");
            if (staff == null || staff.title_level < 100) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            try
            {
                var brief = await _dishStock.SaveStocktakeAsync(staff.id, staff.name ?? "", body, ct);
                return Ok(new ApiResult<MeituanDishStockService.StocktakeBrief?> { code = 0, message = "", data = brief });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<MeituanDishStockService.StocktakeBrief?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishStockSort(
            [FromBody] MeituanDishStockService.SaveDishSortRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                int saved = await _dishStock.SaveSortAsync(staff.id, staff.name ?? "", body, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishShortNames(
            [FromBody] MeituanDishStockService.SaveDishShortNameRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                int saved = await _dishStock.SaveShortNamesAsync(staff.id, staff.name ?? "", body, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishSpec(
            [FromBody] MeituanDishStockService.SaveDishSpecRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                await _dishStock.SaveSpecAsync(staff.id, staff.name ?? "", body, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved = 1 } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        /// <summary>一个商品到某个时刻，各到期日还剩多少，以及每次入库登记了什么。at 不填就是现在</summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanDishStockService.DishExpiryDetail?>>> DishExpiry(
            string? dishCode = null, string? dishTag = null, string? at = null, string? sessionKey = null)
        {
            var (authorized, _) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            try
            {
                var res = await _dishStock.GetDishExpiryAsync(dishCode, dishTag, DateTime.TryParse(at?.Trim(), out var t) ? t : null,
                    ct: HttpContext?.RequestAborted ?? CancellationToken.None);
                return Ok(new ApiResult<MeituanDishStockService.DishExpiryDetail?> { code = 0, message = "", data = res });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<MeituanDishStockService.DishExpiryDetail?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishBatches(
            [FromBody] MeituanDishStockService.SaveDishBatchesRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                await _dishStock.SaveBatchesAsync(staff.id, staff.name ?? "", body, ct: ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved = 1 } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        public sealed class RemoveDishSupplierRequest
        {
            public string? category_name { get; set; }
            public string? name { get; set; }
        }

        /// <summary>从入库登记的可选名单里去掉一个供应商，以前登记的不变</summary>
        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> RemoveDishSupplier(
            [FromBody] RemoveDishSupplierRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                await _dishStock.RemoveSupplierAsync(body?.category_name, body?.name, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved = 1 } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        public sealed class RemoveDishPackSizeRequest
        {
            public string? dish_code { get; set; }
            public string? dish_tag { get; set; }
            public int units_per_pack { get; set; }
        }

        /// <summary>入库登记里以后不再列出这个商品的某种每件数量，以前登记的不变</summary>
        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> RemoveDishPackSize(
            [FromBody] RemoveDishPackSizeRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                await _dishStock.RemovePackSizeAsync(staff.id, staff.name ?? "", body?.dish_code, body?.dish_tag, body?.units_per_pack ?? 0, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved = 1 } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishSettings(
            [FromBody] MeituanDishStockService.SaveDishSettingsRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                await _dishStock.SaveSettingsAsync(staff.id, staff.name ?? "", body, ct: ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = new { saved = 1 } });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object?>>> SaveDishPlaces(
            [FromBody] MeituanDishStockService.SaveDishPlacesRequest body,
            string? sessionKey = null,
            string sessionType = "wechat_mini_openid",
            CancellationToken ct = default)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey ?? "", sessionType);
            if (staff == null || staff.title_level < 100) return Unauthorized();
            try
            {
                var places = await _dishStock.SavePlacesAsync(staff.id, staff.name ?? "", body, ct);
                return Ok(new ApiResult<object?> { code = 0, message = "", data = places });
            }
            catch (ArgumentException ex)
            {
                return Ok(new ApiResult<object?> { code = 1, message = ex.Message, data = null });
            }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> DishStocktakeHistory(
            string? startDate = null,
            string? endDate = null,
            string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            DateTime end = DateTime.TryParse(endDate?.Trim(), out var e) ? e.Date : DateTime.Today;
            DateTime start = DateTime.TryParse(startDate?.Trim(), out var s) ? s.Date : end.AddDays(-30);
            var list = await _dishStock.GetStocktakeHistoryAsync(start, end, ct);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = list });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> DishStocktakeDiffs(
            string? startDate = null,
            string? endDate = null,
            string? sessionKey = null)
        {
            var (authorized, _) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            DateTime end = DateTime.TryParse(endDate?.Trim(), out var e) ? e.Date : DateTime.Today;
            DateTime start = DateTime.TryParse(startDate?.Trim(), out var s) ? s.Date : end.AddDays(-30);
            var list = await _dishStock.GetStocktakeDiffsAsync(start, end, ct);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = list });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanDishStockService.DishStockHistoryResponse?>>> DishStockHistory(
            string? dishCode = null,
            string? dishTag = null,
            int days = 30,
            string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            if (string.IsNullOrWhiteSpace(dishCode))
                return Ok(new ApiResult<MeituanDishStockService.DishStockHistoryResponse?> { code = 1, message = "dishCode 不能为空", data = null });
            // 没关联的美团单不入库，桌号要到采集机上查；查不到就不显示桌号
            var allLines = _trigger.GetDishOrderLinesAsync(dishCode, days, ct);
            var res = await _dishStock.GetDishHistoryAsync(dishCode, dishTag, days, includeTestLinks, ct);
            var linkedNos = res.order_lines.Select(x => x.meituan_order_no).ToHashSet();
            res.unlinked_lines = (await allLines)?.Where(x => !linkedNos.Contains(x.meituan_order_no)).ToList();
            return Ok(new ApiResult<MeituanDishStockService.DishStockHistoryResponse?> { code = 0, message = "", data = res });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> LinkedOrders(string? date = null, string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var q = _db.meituanOrder.AsNoTracking().Include(x => x.links).AsQueryable();
            if (!string.IsNullOrWhiteSpace(date) && DateTime.TryParse(date.Trim(), out var d))
                q = q.Where(x => x.business_date == d.Date);
            var list = await q.OrderByDescending(x => x.id).Take(200).Select(x => new
            {
                x.id,
                x.order_no,
                business_date = x.business_date.ToString("yyyy-MM-dd"),
                x.status,
                x.status_name,
                x.table_no,
                x.amount,
                x.receivable,
                x.payed,
                x.discount,
                x.pay_type_names,
                x.current_version,
                x.order_time,
                x.checkout_time,
                x.update_date,
                links = x.links.Where(l => l.active).Select(l => new
                {
                    l.order_id,
                    l.restaurant_order_id,
                    l.match_tier,
                    l.match_reason,
                    l.amount_diff
                })
            }).ToListAsync(ct);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = list });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> OrderModLogs(string orderNo, string? sessionKey = null)
        {
            var (authorized, callerStaff) = await AuthorizedStaffContext(sessionKey);
            if (!authorized) return Unauthorized();
            bool includeTestLinks = callerStaff != null && (callerStaff.id == 28 || callerStaff.id == 31 || callerStaff.id == 34);
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var logs = await _db.meituanOrderModLog.AsNoTracking()
                .Where(x => x.order_no == (orderNo ?? "").Trim())
                .OrderBy(x => x.version).ThenBy(x => x.id)
                .Select(x => new
                {
                    x.id,
                    x.order_no,
                    x.version,
                    x.field_name,
                    x.prev_value,
                    x.current_value,
                    x.scene,
                    x.changed_at,
                    x.create_date
                })
                .ToListAsync(ct);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = logs });
        }
    }
}
