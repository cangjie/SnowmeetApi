using System;

namespace SnowmeetApi.Services.Fnb
{
    /// <summary>
    /// 临时计时接口 MeituanCollector/TriggerTimingTest 的防刷闸门：该接口无需鉴权，
    /// 为免被人反复调用让采集机连续抓美团，同一时间只放行一个请求，结束后再冷却一段时间。
    /// </summary>
    public sealed class MeituanTriggerTimingGate
    {
        public static readonly MeituanTriggerTimingGate Shared = new(TimeSpan.FromSeconds(10));

        readonly object _lock = new();
        readonly TimeSpan _cooldown;
        readonly Func<DateTime> _utcNow;
        bool _running;
        DateTime? _lastFinishedUtc;

        public MeituanTriggerTimingGate(TimeSpan cooldown, Func<DateTime>? utcNow = null)
        {
            _cooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>可以开始时返回 null 并占住闸门；否则返回拒绝原因（不占闸门）。</summary>
        public string? TryEnter()
        {
            lock (_lock)
            {
                if (_running) return "已有一个计时测试在进行，请等它结束后再试";
                if (_lastFinishedUtc.HasValue)
                {
                    var wait = _lastFinishedUtc.Value + _cooldown - _utcNow();
                    if (wait > TimeSpan.Zero)
                        return $"刚测完一次，请 {Math.Ceiling(wait.TotalSeconds)} 秒后再试";
                }
                _running = true;
                return null;
            }
        }

        public void Exit()
        {
            lock (_lock)
            {
                _running = false;
                _lastFinishedUtc = _utcNow();
            }
        }
    }
}
