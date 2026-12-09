using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;

namespace SnowmeetApi.Controllers.Fnb
{
    /// <summary>
    /// 美团管家采集程序（Tools/meituan_collector）心跳接收、内网触发及订单匹配入库入口。
    /// 鉴权：请求头 X-Collector-Token，与服务器工作目录 config.meituanCollectorToken 的内容一致才接受；
    /// TriggerToday / TriggerStatus / LinkedOrders / OrderModLogs 也支持职级 >= 100 的员工 sessionKey 调用。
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

        public MeituanCollectorController(
            MeituanCollectorMonitor monitor,
            MeituanCollectorTriggerClient trigger,
            ApplicationDBContext db,
            MeituanOrderSyncService? sync = null)
        {
            _monitor = monitor;
            _trigger = trigger;
            _db = db;
            _sync = sync ?? new MeituanOrderSyncService(db);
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

        async Task<bool> AuthorizedStaffOrToken(string? sessionKey)
        {
            if (Authorized()) return true;
            if (string.IsNullOrWhiteSpace(sessionKey)) return false;
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, "wechat_mini_openid");
            return staff != null && staff.title_level >= 100;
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
        public async Task<ActionResult<ApiResult<object?>>> TriggerToday(string? sessionKey = null, bool force = false, bool wait = false)
        {
            if (!await AuthorizedStaffOrToken(sessionKey)) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _trigger.TriggerTodayAsync(force: force, wait: wait, ct: ct);
            return Ok(new ApiResult<object?> { code = res.Ok ? 0 : 1, message = res.Error ?? "", data = res.Data });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> TriggerStatus(string? sessionKey = null)
        {
            if (!await AuthorizedStaffOrToken(sessionKey)) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _trigger.GetStatusAsync(ct);
            return Ok(new ApiResult<object?> { code = res.Ok ? 0 : 1, message = res.Error ?? "", data = res.Data });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>>> TableUnpaidOrders(
            string? tableNo = null,
            string? sessionKey = null,
            bool refresh = false)
        {
            if (!await AuthorizedStaffOrToken(sessionKey)) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            string normalizedTable = MeituanOrderSyncService.NormalizeTableNo(tableNo);
            if (string.IsNullOrEmpty(normalizedTable))
            {
                return Ok(new ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>
                {
                    code = 0,
                    message = "",
                    data = new MeituanOrderViewService.TableUnpaidMeituanResponse { collectorOnline = true }
                });
            }

            string? refreshWarning = null;
            if (refresh)
            {
                var trig = await _trigger.TriggerTodayAsync(force: false, wait: true, ct: ct, timeout: TimeSpan.FromSeconds(25));
                if (!trig.Ok)
                    refreshWarning = trig.Error ?? "即时刷新未完成，已展示最近缓存";
            }

            var res = await _trigger.GetUnpaidOrdersAsync(normalizedTable, ct);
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
            return Ok(new ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>
            {
                code = 0,
                message = "",
                data = parsed
            });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<MeituanOrderSyncService.SyncBatchResult>>> MatchAndSync([FromBody] MeituanOrderSyncService.SyncBatchRequest body)
        {
            if (!Authorized()) return Unauthorized();
            var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
            var res = await _sync.MatchAndSyncAsync(body, ct);
            return Ok(new ApiResult<MeituanOrderSyncService.SyncBatchResult> { code = 0, message = "", data = res });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object?>>> LinkedOrders(string? date = null, string? sessionKey = null)
        {
            if (!await AuthorizedStaffOrToken(sessionKey)) return Unauthorized();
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
            if (!await AuthorizedStaffOrToken(sessionKey)) return Unauthorized();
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
