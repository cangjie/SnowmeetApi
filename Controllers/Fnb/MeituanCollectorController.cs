using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;

namespace SnowmeetApi.Controllers.Fnb
{
    /// <summary>
    /// 美团管家采集程序（Tools/meituan_collector）心跳接收与内网触发入口。
    /// 鉴权：请求头 X-Collector-Token，与服务器工作目录 config.meituanCollectorToken 的内容一致才接受；
    /// TriggerToday / TriggerStatus 也支持职级 >= 100 的员工 sessionKey 调用。
    /// 企业微信提醒由 MeituanCollectorMonitor 在服务器上发出（企业微信接口有 IP 白名单）。
    /// </summary>
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class MeituanCollectorController : ControllerBase
    {
        readonly MeituanCollectorMonitor _monitor;
        readonly MeituanCollectorTriggerClient _trigger;
        readonly ApplicationDBContext _db;

        public MeituanCollectorController(
            MeituanCollectorMonitor monitor,
            MeituanCollectorTriggerClient trigger,
            ApplicationDBContext db)
        {
            _monitor = monitor;
            _trigger = trigger;
            _db = db;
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
    }
}
