using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services;

/// <summary>定期补试养护支付及租赁结算事件，重启后仍从首次启用时间处理。</summary>
public sealed class FoodVoucherJob(IServiceScopeFactory scopes, IConfiguration config, IHttpContextAccessor http) : BackgroundService
{
    private readonly DateTime _startedAt = DateTime.Now;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var service = new FoodVoucherService(scope.ServiceProvider.GetRequiredService<ApplicationDBContext>(), config, http);
                var since = await service.ActivateAsync(_startedAt);
                await service.SweepAsync(since);
            }
            catch (Exception ex) { Console.Error.WriteLine("多呆餐券任务失败：" + ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
