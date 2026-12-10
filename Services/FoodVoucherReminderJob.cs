using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;

namespace SnowmeetApi.Services
{
    /// <summary>
    /// 每天北京时间 11:30 为昨日发放且仍未核销的「多呆一会儿吧餐券」发送小程序订阅消息提醒。
    /// </summary>
    public sealed class FoodVoucherReminderJob(IServiceScopeFactory scopes, IConfiguration config) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(FoodVoucherReminderRules.DelayUntilNextRun(DateTime.UtcNow), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var businessDay = FoodVoucherReminderRules.LocalNow(DateTime.UtcNow).Date;
                while (!stoppingToken.IsCancellationRequested
                    && FoodVoucherReminderRules.LocalNow(DateTime.UtcNow).Date == businessDay)
                {
                    try
                    {
                        using var scope = scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                        var service = new FoodVoucherReminderService(db, config);
                        var res = await service.SendNextDayRemindersAsync(FoodVoucherReminderRules.LocalNow(DateTime.UtcNow), stoppingToken);
                        Console.WriteLine($"多呆餐券次日提醒完成：候选 {res.Candidates}，发送成功 {res.Sent}，未订阅 {res.NotSubscribed}，跳过 {res.Skipped}，失败 {res.Failed}");
                        break;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("多呆餐券次日提醒失败，5 分钟后重试：" + ex.Message);
                    }
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
    }
}
