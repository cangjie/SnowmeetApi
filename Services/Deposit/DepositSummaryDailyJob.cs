using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services.Deposit
{
    // 按北京时间每天 01:00 运行。失败每 5 分钟重试；应用停机时不补跑。
    public sealed class DepositSummaryDailyJob : BackgroundService
    {
        private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        private readonly IServiceScopeFactory _scopes;
        public DepositSummaryDailyJob(IServiceScopeFactory scopes) => _scopes = scopes;

        public static TimeSpan DelayUntilNextRun(DateTime utcNow)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), Shanghai);
            var target = local.Date.AddHours(1);
            if (local >= target) target = target.AddDays(1);
            return TimeZoneInfo.ConvertTimeToUtc(target, Shanghai) - DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await Task.Delay(DelayUntilNextRun(DateTime.UtcNow), stoppingToken); }
                catch (OperationCanceledException) { break; }
                var businessDay = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Shanghai).Date;
                while (!stoppingToken.IsCancellationRequested && TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Shanghai).Date == businessDay)
                {
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                        var result = await new DepositSummaryService(db).RecalculateAllAsync(stoppingToken);
                        Console.WriteLine($"储值每日流水汇总完成：{result.members} 位会员，{result.changed} 个账户有变化");
                        break;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception ex) { Console.WriteLine("储值每日流水汇总失败，5 分钟后重试：" + ex.Message); }
                    try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
    }
}
