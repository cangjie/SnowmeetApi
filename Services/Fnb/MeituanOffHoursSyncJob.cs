using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Fnb
{
    /// <summary>
    /// 餐厅非营业时段（北京时间 04:00～15:00）下单/结账的餐饮订单，异步触发美团采集机按全天（04:00 起）抓取一次并带退避重试，
    /// 避免常态 14:00 起窗口漏掉临时午间/非营业时段开台的订单。
    /// </summary>
    public sealed class MeituanOffHoursSyncCoordinator
    {
        public static readonly TimeSpan[] RetryDelays =
        {
            TimeSpan.Zero,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(30)
        };
        public static readonly TimeSpan GlobalCooldown = TimeSpan.FromSeconds(90);
        public static readonly TimeSpan LookbackWindow = TimeSpan.FromHours(4);

        sealed class RetryState
        {
            public int Attempts { get; set; }
            public DateTime NextDueUtc { get; set; }
        }

        readonly ConcurrentDictionary<int, RetryState> _states = new();
        DateTime _lastTriggerUtc = DateTime.MinValue;

        public static bool IsOffHours(DateTime beijingNow)
        {
            int hour = beijingNow.Hour;
            return hour >= 4 && hour < 15;
        }

        public async Task<bool> TickAsync(
            ApplicationDBContext db,
            Func<CancellationToken, Task<MeituanCollectorTriggerClient.TriggerResult>> triggerFullDay,
            DateTime utcNow,
            CancellationToken ct = default)
        {
            DateTime bjNow = utcNow.AddHours(8);
            DateTime bjTodayStart = bjNow.Date.AddHours(4);
            DateTime bjTodayEnd = bjNow.Date.AddHours(15);
            DateTime bjLookback = bjNow - LookbackWindow;
            DateTime minAnchor = bjLookback > bjTodayStart ? bjLookback : bjTodayStart;

            var linkedRoIds = await db.meituanOrderLink.AsNoTracking()
                .Where(l => l.active)
                .Select(l => l.restaurant_order_id)
                .Distinct()
                .ToListAsync(ct);
            var linkedSet = new HashSet<int>(linkedRoIds);

            var roRows = await (
                from r in db.restaurantOrder.AsNoTracking()
                join o in db.order.AsNoTracking() on r.order_id equals o.id
                where !r.deleted && o.valid == 1 && o.is_test == 0 && (o.type == "餐饮" || o.shop == "多呆一会儿吧")
                select new
                {
                    RoId = r.id,
                    OrderId = o.id,
                    RoAmount = r.amount,
                    Entertain = r.entertain,
                    RoCheckout = r.checkout_time,
                    OrderCreate = o.create_date,
                    OrderTotal = o.total_amount
                }).ToListAsync(ct);

            var orderIds = roRows.Select(x => x.OrderId).Distinct().ToList();
            var paidDates = orderIds.Count == 0
                ? new Dictionary<int, DateTime>()
                : await db.orderPayment.AsNoTracking()
                    .Where(p => orderIds.Contains(p.order_id) && p.valid == 1 && p.status == "支付成功")
                    .GroupBy(p => p.order_id)
                    .Select(g => new { OrderId = g.Key, PaidDate = g.Max(p => p.paid_date ?? p.create_date) })
                    .ToDictionaryAsync(x => x.OrderId, x => x.PaidDate, ct);

            var sessionOrderIds = orderIds.Count == 0
                ? new HashSet<int>()
                : (await db.restaurantSelfPaySession.AsNoTracking()
                    .Where(s => s.order_id != null && orderIds.Contains(s.order_id.Value))
                    .Select(s => s.order_id!.Value)
                    .Distinct()
                    .ToListAsync(ct)).ToHashSet();

            var eligibleRoIds = new List<int>();
            foreach (var row in roRows)
            {
                if (linkedSet.Contains(row.RoId)) continue;
                bool hasPaid = paidDates.TryGetValue(row.OrderId, out var paidDate);
                decimal roAmt = row.RoAmount ?? (decimal)row.OrderTotal;
                bool isFreeConfirmed = !hasPaid && roAmt == 0m && row.Entertain != true && sessionOrderIds.Contains(row.OrderId);
                if (!hasPaid && !isFreeConfirmed) continue;

                DateTime anchor = hasPaid ? paidDate : (row.RoCheckout ?? row.OrderCreate);
                if (anchor < bjTodayStart || anchor >= bjTodayEnd) continue;
                if (anchor < minAnchor) continue;
                eligibleRoIds.Add(row.RoId);
            }

            var eligibleSet = eligibleRoIds.ToHashSet();
            foreach (var key in _states.Keys.ToList())
            {
                if (!eligibleSet.Contains(key))
                    _states.TryRemove(key, out _);
            }

            if (eligibleRoIds.Count == 0) return false;
            if (_lastTriggerUtc != DateTime.MinValue && utcNow - _lastTriggerUtc < GlobalCooldown)
                return false;

            var dueIds = new List<int>();
            foreach (int roId in eligibleRoIds)
            {
                var st = _states.GetOrAdd(roId, _ => new RetryState { Attempts = 0, NextDueUtc = utcNow });
                if (st.Attempts >= RetryDelays.Length) continue;
                if (utcNow >= st.NextDueUtc)
                    dueIds.Add(roId);
            }

            if (dueIds.Count == 0) return false;

            _lastTriggerUtc = utcNow;
            foreach (int roId in dueIds)
            {
                if (_states.TryGetValue(roId, out var st))
                {
                    st.Attempts++;
                    TimeSpan delay = st.Attempts < RetryDelays.Length ? RetryDelays[st.Attempts] : TimeSpan.FromHours(24);
                    st.NextDueUtc = utcNow + delay;
                }
            }

            await triggerFullDay(ct);
            return true;
        }
    }

    public sealed class MeituanOffHoursSyncJob : BackgroundService
    {
        static readonly SemaphoreSlim WakeSignal = new(0, 1);

        readonly IServiceScopeFactory _scopeFactory;
        readonly MeituanCollectorTriggerClient _trigger;
        readonly ILogger<MeituanOffHoursSyncJob> _logger;
        readonly MeituanOffHoursSyncCoordinator _coordinator = new();

        public MeituanOffHoursSyncJob(
            IServiceScopeFactory scopeFactory,
            MeituanCollectorTriggerClient trigger,
            ILogger<MeituanOffHoursSyncJob> logger)
        {
            _scopeFactory = scopeFactory;
            _trigger = trigger;
            _logger = logger;
        }

        public static void Notify()
        {
            try
            {
                if (WakeSignal.CurrentCount == 0)
                    WakeSignal.Release();
            }
            catch { }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                    await _coordinator.TickAsync(
                        db,
                        ct => _trigger.TriggerTodayAsync(force: false, wait: false, ct: ct, fullDay: true),
                        DateTime.UtcNow,
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "美团非营业时段异步触发巡检异常");
                }

                try
                {
                    await WakeSignal.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
