using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SnowmeetApi.Data;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models.Users;
using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
//using Microsoft.AspNetCore.Mvc.NewtonsoftJson;
using Newtonsoft.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.Infrastructure;
using SnowmeetApi.Services.AdminAssistant;
using SnowmeetApi.Services.Storage;

namespace SnowmeetApi
{
    public class Startup
    {
        public ApplicationDBContext? _db = null;
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {

            string conStr = Util.GetSqlServerConnectionString();
            // 本地调试：SNOWMEET_DISABLE_BACKGROUND_JOBS=1 时不启动后台定时任务（本地连的是生产库，不能和服务器上那份同时跑）；服务器不设这个变量
            bool backgroundJobsOff = SnowmeetApi.Helpers.BackgroundJobSwitch.Disabled();


            // 2026-07-21：mat_expire H5（企微内浏览器，托管于 mini.snowmeet.top）改为把图片上传到
            // snowmeet.wanlonghuaxue.com（与养护开单/小程序端一致），这是浏览器场景下的真跨域请求，
            // 需要服务端放行 CORS 才能读到 JSON 响应。只给这一个上传接口开（[EnableCors] 精确打标），
            // 不设默认策略，其余接口不受影响。
            services.AddCors(options =>
            {
                options.AddPolicy("MatExpireUpload", policy =>
                {
                    policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
                });
            });
            services.AddControllers();
            services.AddDbContext<ApplicationDBContext>(
                options => options.UseSqlServer(conStr, o => o.CommandTimeout(3600))
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            );
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v2", new OpenApiInfo { Title = "SnowmeetApi", Version = "v2" });
            });
            services.ConfigureSwaggerGen(options => 
            {
                options.CustomSchemaIds(x => x.FullName);
            });
            services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
            services.AddHttpClient("Reqai", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(Configuration.GetValue<int?>("Reqai:TimeoutSeconds") ?? 90);
            });
            // 每个业务域一个执行器；AdminAssistantService 按 action type 索引它们。
            // 注册表里加了域却漏了这里，解析阶段会明确报「缺少执行器」，而不是去查错一张表。
            services.AddScoped<IAdminAssistantQueryExecutor, RentalOrderQueryExecutor>();
            services.AddScoped<IAdminAssistantQueryExecutor, CareOrderQueryExecutor>();
            services.AddScoped<IAdminAssistantQueryExecutor, RetailOrderQueryExecutor>();
            services.AddScoped<IAdminAssistantQueryExecutor, SkiPassQueryExecutor>();
            services.AddScoped<IReqaiAdminAssistantClient, ReqaiAdminAssistantClient>();
            services.AddScoped<IAdminAssistantService, AdminAssistantService>();
            // 七色米只读 API：会话头暂存，按当前用户要求尚不鉴权；不运行建表或导入。
            services.AddScoped<SnowmeetApi.Services.Qisemi.QisemiSessionContext>();
            services.AddScoped<SnowmeetApi.Controllers.QisemiSessionFilter>();
            services.AddScoped<SnowmeetApi.Services.Qisemi.IQisemiConnectionFactory, SnowmeetApi.Services.Qisemi.QisemiConnectionFactory>();
            services.AddScoped<SnowmeetApi.Services.Qisemi.IQisemiReadService, SnowmeetApi.Services.Qisemi.QisemiReadService>();
            services.AddSingleton<SnowmeetApi.Services.Qisemi.QisemiInventoryCache>();
            services.AddSingleton<SnowmeetApi.Services.Qisemi.IQisemiFileReader, SnowmeetApi.Services.Qisemi.QisemiS3FileReader>();
            services.ConfigureSwaggerGen(options => options.OperationFilter<SnowmeetApi.Controllers.QisemiSessionSwagger>());
            // 美团管家采集程序的心跳看护与内网触发客户端
            services.AddSingleton(sp => SnowmeetApi.Services.Fnb.MeituanCollectorMonitor.Create(
                sp.GetRequiredService<IServiceScopeFactory>()));
            services.AddSingleton<SnowmeetApi.Services.Fnb.MeituanCollectorTriggerClient>();
            services.AddSingleton<SnowmeetApi.Services.Fnb.Kds.KdsSnapshotSource>();
            services.AddSingleton<SnowmeetApi.Services.Fnb.Kds.IKdsStateStore>(
                _ => new SnowmeetApi.Services.Fnb.Kds.SqlServerKdsStateStore(conStr));
            services.AddSingleton<SnowmeetApi.Services.Fnb.Kds.KdsBoardService>();
            services.AddScoped<SnowmeetApi.Services.Fnb.MeituanOrderSyncService>();
            services.AddScoped<SnowmeetApi.Services.Fnb.MeituanDishOutStockSyncService>();
            services.AddScoped<SnowmeetApi.Services.Fnb.MeituanDishStockService>();
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.Fnb.MeituanCollectorWatchdog>();
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.Fnb.MeituanOffHoursSyncJob>();
            // 数据库备份脚本（Tools/db_backup）出问题时，由服务器发企业微信提醒
            services.AddSingleton(sp => SnowmeetApi.Services.Ops.BackupAlertService.Create(
                sp.GetRequiredService<IServiceScopeFactory>()));
            // 雪票取消后自动退款的轮询：自我游确认取消可能要几分钟，每分钟查一次（30 分钟后放缓），24 小时没确认标成取消失败
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.SkipassJobs.SkipassCancelPoller>();
            // 微信退款成功回调没有更新退款状态，每 5 分钟主动向微信查一次处理中的退款
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.SkipassJobs.RefundStateSyncPoller>();
            // 日养护工作列表：每天晚上 22:00 把当天的统计存成快照（今天的数据直接现算；直接用库，不走 crontab 和公网域名）
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.CareWorkloadSnapshotJob>();
            // 每天 20:00 用企业微信「报表」应用把大好河山账户余额发给苍杰、布乖
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.Ops.SupplierBalanceDailyReportJob>();
            // 每天 07:00 检查今天在售的雪票明天是否依然可售，有缺失时用企业微信「报表」应用发预警给苍杰、布乖
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.Ops.SkipassNextDaySaleAlertJob>();
            // 每天北京时间 11:30 提醒昨日发放且当天未核销的多呆餐券
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.FoodVoucherReminderJob>();
            // 每天北京时间 01:00 汇总所有会员有效储值账户的流水
            if (!backgroundJobsOff) services.AddHostedService<SnowmeetApi.Services.Deposit.DepositSummaryDailyJob>();
            services.AddScoped<SnowmeetApi.Services.Tickets.IMiniTicketTokenProvider, SnowmeetApi.Services.Tickets.MiniTicketTokenProvider>();
            services.AddHttpClient<SnowmeetApi.Services.Tickets.IMiniTicketQrService, SnowmeetApi.Services.Tickets.MiniTicketQrService>(client => client.Timeout = TimeSpan.FromSeconds(30));
            services.AddHttpClient<SnowmeetApi.Services.Tickets.MiniStaffBookingQrService>(client => client.Timeout = TimeSpan.FromSeconds(30));
            services.AddSingleton(FileStorageOptions.From(Configuration));
            services.AddSingleton<IFileStorage>(sp => FileStorageFactory.Create(sp.GetRequiredService<FileStorageOptions>()));
            services.AddControllers().AddJsonOptions(options =>{
                options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
            });
        }
        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            IConfiguration config = app.ApplicationServices.GetService<IConfiguration>();
            IHttpContextAccessor http = app.ApplicationServices.GetService<IHttpContextAccessor>();
            // 雪票供应商（大好河山）预存款低于 2000 时给企业微信发预警；SkiPassController 在好几处是 new 出来的，所以用全局共用的一个
            SnowmeetApi.Services.Ops.SupplierBalanceAlertService.UseShared(
                SnowmeetApi.Services.Ops.SupplierBalanceAlertService.Create(app.ApplicationServices.GetRequiredService<IServiceScopeFactory>()));
            app.UseStaticFiles();
            // 上传文件已改存 S3：本机磁盘没有的 /upload/... 一律 302 到图片域名。旧版小程序、库里写死
            // mini.snowmeet.top/upload/ 的完整地址都靠这条继续能打开；磁盘上还在的老文件仍由上面的静态文件直接返回
            app.UseUploadRedirect(app.ApplicationServices.GetRequiredService<FileStorageOptions>());
            app.UseDeveloperExceptionPage();
            app.UseSwagger();
            app.UseSwaggerUI(c => 
            {
                c.SwaggerEndpoint("/swagger/v2/swagger.json", "SnowmeetApi v2");
            });
            app.UseRouting();
            app.UseCors(); // 不带默认策略名——只有标了 [EnableCors("...")] 的接口会应用对应策略
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
            });
            app.UseWebSockets();
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/ws")
                {
                    if (context.WebSockets.IsWebSocketRequest)
                    {
                        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                        await Echo(webSocket, config, http);
                        Console.WriteLine(webSocket);
                    }
                    else
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    }
                }
                else
                {
                    await next(context);
                }
            });
        }
        private static async Task Echo(WebSocket webSocket, IConfiguration config, IHttpContextAccessor http)
        {
            var buffer = new byte[1024 * 1024 * 10];
            var receiveResult = await webSocket.ReceiveAsync(
                new ArraySegment<byte>(buffer), CancellationToken.None);
            while (!receiveResult.CloseStatus.HasValue)
            {
                string receiveMessage = System.Text.Encoding.UTF8.GetString(buffer).Trim();
                receiveMessage = receiveMessage.Replace("\0", "");
                string ret = await Util.DealWebSocketMessage(receiveMessage, config, http);
                var retBuff =System.Text.Encoding.UTF8.GetBytes(ret);
                await webSocket.SendAsync(
                    new ArraySegment<byte>(retBuff, 0, retBuff.Length),
                    receiveResult.MessageType,
                    receiveResult.EndOfMessage,
                    CancellationToken.None);
                receiveResult = await webSocket.ReceiveAsync(
                new ArraySegment<byte>(buffer), CancellationToken.None);
            }
            await webSocket.CloseAsync(
                receiveResult.CloseStatus.Value,
                receiveResult.CloseStatusDescription,
                CancellationToken.None);
        }
    }
}
