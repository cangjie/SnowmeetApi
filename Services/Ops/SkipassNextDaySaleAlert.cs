using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;

namespace SnowmeetApi.Services.Ops
{
    public sealed record MissingSkipass(string Resort, string DisplayName, int SampleProductId);

    /// <summary>
    /// 雪票明日可售每日巡检预警：每天早上 07:00 检查今天在售的雪票明天是否依然有有效价格可售，
    /// 若存在缺失，则通过企业微信应用「报表」（1000008）发预警消息给苍杰、布乖。
    ///
    /// 常驻任务每分钟调一次 TickAsync：
    ///   - 每天 07:00（北京时间）后执行一次；当天全天有可售价格则静默完成，不发消息。
    ///   - 若查库异常，间隔 1 分钟重试，连续失败 3 次后发「请手动看一下」提醒。
    ///   - 发送失败 5 分钟后重新检查并重试。
    ///   - 通过 web_api_log 去重，服务重启不会重复发，不另建表。
    /// </summary>
    public sealed class SkipassNextDaySaleAlert
    {
        public const string Purpose = "雪票明日可售预警";

        static readonly TimeSpan SendAt = TimeSpan.FromHours(7);
        static readonly TimeSpan QueryRetryDelay = TimeSpan.FromMinutes(1);
        static readonly TimeSpan SendRetryDelay = TimeSpan.FromMinutes(5);
        const int QueryFailuresBeforeNotice = 3;
        const int SoftUtf8ByteLimit = 1900;

        static readonly string[] ResortOrder = { "万龙", "富龙", "云顶", "太舞" };
        static readonly Regex StandaloneDayTypeRegex = new(@"(?<!限)(?:平日|周末)(?!使用)", RegexOptions.Compiled);
        static readonly Regex LeadingBracketRegex = new(@"^【[^】]*】\s*", RegexOptions.Compiled);
        static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

        readonly Func<DateTime, Task<IReadOnlyList<MissingSkipass>>> _findMissing;
        readonly Func<string, string, Task<bool>> _send;
        readonly Func<DateTime, Task<bool>> _alreadySent;
        readonly Func<string?> _receivers;

        DateTime _day;
        bool _done;
        bool _checkedLog;
        int _queryFailures;
        DateTime _notBefore;

        public SkipassNextDaySaleAlert(
            Func<DateTime, Task<IReadOnlyList<MissingSkipass>>> findMissing,
            Func<string, string, Task<bool>> send,
            Func<DateTime, Task<bool>> alreadySent,
            Func<string?>? receivers = null)
        {
            _findMissing = findMissing;
            _send = send;
            _alreadySent = alreadySent;
            _receivers = receivers ?? SupplierBalanceAlertService.ReadReceivers;
        }

        public static string NormalizeTicketKey(string resort, string productName)
        {
            string r = (resort ?? "").Trim();
            string cleaned = StandaloneDayTypeRegex.Replace((productName ?? "").Trim(), "");
            cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();
            return r + "|" + cleaned;
        }

        public static string FormatDisplayName(string productName)
        {
            string original = (productName ?? "").Trim();
            string cleaned = LeadingBracketRegex.Replace(original, "");
            cleaned = StandaloneDayTypeRegex.Replace(cleaned, "");
            cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();
            return cleaned.Length > 0 ? cleaned : original;
        }

        static int ResortSortRank(string resort)
        {
            int idx = Array.IndexOf(ResortOrder, resort);
            return idx >= 0 ? idx : ResortOrder.Length;
        }

        public static async Task<List<MissingSkipass>> FindMissingTomorrowAsync(ApplicationDBContext db, DateTime today)
        {
            DateTime todayDate = today.Date;
            DateTime tomorrowDate = todayDate.AddDays(1);
            DateTime endDate = todayDate.AddDays(2);

            string[] sellableSources = SkipassSaleRules.SellableSources;

            var rawProducts = await db.skiPassProduct.AsNoTracking()
                .Join(db.product.AsNoTracking(),
                    s => s.product_id,
                    p => p.id,
                    (s, p) => new
                    {
                        s.product_id,
                        s.resort,
                        s.source,
                        s.third_party_no,
                        p.name,
                        p.type,
                        p.hidden
                    })
                .Where(x => x.type != null && x.type.Trim() == "雪票"
                    && x.hidden == 0
                    && x.third_party_no != null
                    && x.source != null && sellableSources.Contains(x.source)
                    && x.resort != null)
                .ToListAsync();

            var products = rawProducts
                .Select(x => new
                {
                    x.product_id,
                    Resort = (x.resort ?? "").Trim(),
                    Name = (x.name ?? "").Trim(),
                    ThirdPartyNo = (x.third_party_no ?? "").Trim()
                })
                .Where(x => x.ThirdPartyNo.Length > 0 && x.Resort.Length > 0 && x.Resort != "南山")
                .ToList();

            if (products.Count == 0)
            {
                return new List<MissingSkipass>();
            }

            var productIds = products.Select(x => x.product_id).Distinct().ToList();

            var priceRows = await db.skipassDailyPrice.AsNoTracking()
                .Where(pr => productIds.Contains(pr.product_id)
                    && pr.valid == 1
                    && pr.deal_price > 0
                    && pr.reserve_date >= todayDate
                    && pr.reserve_date < endDate)
                .Select(pr => new { pr.product_id, pr.reserve_date })
                .ToListAsync();

            var onSaleTodayIds = new HashSet<int>();
            var onSaleTomorrowIds = new HashSet<int>();
            foreach (var row in priceRows)
            {
                DateTime d = row.reserve_date.Date;
                if (d == todayDate)
                {
                    onSaleTodayIds.Add(row.product_id);
                }
                else if (d == tomorrowDate)
                {
                    onSaleTomorrowIds.Add(row.product_id);
                }
            }

            var coveredTomorrowKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in products)
            {
                if (onSaleTomorrowIds.Contains(p.product_id))
                {
                    coveredTomorrowKeys.Add(NormalizeTicketKey(p.Resort, p.Name));
                }
            }

            var missingByKey = new Dictionary<string, MissingSkipass>(StringComparer.Ordinal);
            foreach (var p in products.OrderBy(x => ResortSortRank(x.Resort)).ThenBy(x => x.Resort, StringComparer.Ordinal).ThenBy(x => x.product_id))
            {
                if (!onSaleTodayIds.Contains(p.product_id)) continue;
                string key = NormalizeTicketKey(p.Resort, p.Name);
                if (coveredTomorrowKeys.Contains(key)) continue;
                if (!missingByKey.ContainsKey(key))
                {
                    missingByKey[key] = new MissingSkipass(p.Resort, FormatDisplayName(p.Name), p.product_id);
                }
            }

            return missingByKey.Values
                .OrderBy(m => ResortSortRank(m.Resort))
                .ThenBy(m => m.Resort, StringComparer.Ordinal)
                .ThenBy(m => m.SampleProductId)
                .ToList();
        }

        public static string Format(DateTime today, DateTime tomorrow, IReadOnlyList<MissingSkipass> missing, DateTime now)
        {
            string header = "【雪票明日可售预警】\n今天（" + today.ToString("MM-dd") + "）在售，但明天（" + tomorrow.ToString("MM-dd") + "）无价不可售：\n";
            string footer = "\n请及时核对并补充明日价格。\n" + now.ToString("MM-dd HH:mm");
            string truncationNote = "...等共 " + missing.Count + " 款未全部列出";

            var sb = new StringBuilder(header);
            int fixedTailBytes = Encoding.UTF8.GetByteCount(footer + "\n" + truncationNote);

            string? currentResort = null;
            bool truncated = false;
            var ordered = missing
                .OrderBy(m => ResortSortRank(m.Resort))
                .ThenBy(m => m.Resort, StringComparer.Ordinal)
                .ThenBy(m => m.SampleProductId)
                .ToList();

            foreach (var item in ordered)
            {
                string prefix = "";
                if (!string.Equals(currentResort, item.Resort, StringComparison.Ordinal))
                {
                    prefix = (currentResort == null ? "" : "\n") + "【" + item.Resort + "】\n";
                    currentResort = item.Resort;
                }
                string entry = prefix + "- " + item.DisplayName + "\n";
                int nextBytes = Encoding.UTF8.GetByteCount(sb.ToString() + entry);
                if (nextBytes + fixedTailBytes > SoftUtf8ByteLimit)
                {
                    truncated = true;
                    break;
                }
                sb.Append(entry);
            }

            if (truncated)
            {
                sb.Append(truncationNote).Append('\n');
            }

            return sb.ToString().TrimEnd('\n') + footer;
        }

        public static string FormatCheckFailed(DateTime now)
        {
            return "【雪票明日可售预警】\n今天检查明日雪票可售状态失败，请手动看一下。\n" + now.ToString("MM-dd HH:mm");
        }

        /// <summary>
        /// 跑一轮：not_yet（还没到点）/ done（今天处理完了）/ waiting（等下次重试）/ no_receivers（没有收件人）/
        /// query_retry（检查失败，稍后再试）/ ok_no_missing（今天在售雪票明天均有价格，无需预警）/
        /// sent（已发出缺失预警）/ sent_error_notice（连续查库失败，已发手动核对提醒）/ send_failed（发送失败，稍后再试）。
        /// </summary>
        public async Task<string> TickAsync(DateTime now)
        {
            if (now.Date != _day)
            {
                _day = now.Date;
                _done = false;
                _checkedLog = false;
                _queryFailures = 0;
                _notBefore = default;
            }
            if (now.TimeOfDay < SendAt) return "not_yet";
            if (_done) return "done";
            if (now < _notBefore) return "waiting";
            if (!_checkedLog)
            {
                bool sentBefore = await _alreadySent(now);
                _checkedLog = true;
                if (sentBefore)
                {
                    _done = true;
                    return "done";
                }
            }
            string? to = _receivers()?.Trim();
            if (string.IsNullOrEmpty(to)) return "no_receivers";

            IReadOnlyList<MissingSkipass>? missing = await TryFindMissingAsync(now.Date);
            if (missing == null)
            {
                _queryFailures++;
                if (_queryFailures < QueryFailuresBeforeNotice)
                {
                    _notBefore = now + QueryRetryDelay;
                    return "query_retry";
                }
                if (await TrySendAsync(FormatCheckFailed(now), to))
                {
                    _done = true;
                    return "sent_error_notice";
                }
                _notBefore = now + SendRetryDelay;
                return "send_failed";
            }

            if (missing.Count == 0)
            {
                _done = true;
                return "ok_no_missing";
            }

            string text = Format(now.Date, now.Date.AddDays(1), missing, now);
            if (await TrySendAsync(text, to))
            {
                _done = true;
                return "sent";
            }
            _notBefore = now + SendRetryDelay;
            return "send_failed";
        }

        async Task<IReadOnlyList<MissingSkipass>?> TryFindMissingAsync(DateTime today)
        {
            try
            {
                return await _findMissing(today);
            }
            catch (Exception err)
            {
                Console.WriteLine("[雪票明日可售预警] 检查异常：" + err.GetType().Name + " " + err.Message);
                return null;
            }
        }

        async Task<bool> TrySendAsync(string text, string to)
        {
            try
            {
                return await _send(text, to);
            }
            catch (Exception err)
            {
                Console.WriteLine("[雪票明日可售预警] 发送异常：" + err.GetType().Name + " " + err.Message);
                return false;
            }
        }

        public static async Task<bool> AlreadySentAsync(ApplicationDBContext db, DateTime now)
        {
            DateTime today = now.Date;
            DateTime tomorrow = today.AddDays(1);
            var replies = await db.webApiLog.AsNoTracking()
                .Where(l => l.create_date >= today && l.create_date < tomorrow
                    && l.purpose == Purpose && l.memo == "下发文本消息")
                .Select(l => l.response)
                .ToListAsync();
            return replies.Any(SupplierBalanceDailyReport.IsAccepted);
        }

        public static SkipassNextDaySaleAlert Create(IServiceScopeFactory scopes)
        {
            async Task<IReadOnlyList<MissingSkipass>> FindMissing(DateTime today)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                return await FindMissingTomorrowAsync(db, today);
            }

            async Task<bool> Send(string text, string to)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                var http = scope.ServiceProvider.GetService<IHttpContextAccessor>();
                var res = await new WeComController(db, config, http!).SendText(text, to, Purpose);
                bool accepted = res != null && res.errmsg != null && res.errcode == 0;
                if (accepted && !string.IsNullOrWhiteSpace(res!.invaliduser))
                {
                    Console.WriteLine("[雪票明日可售预警] 有收件人无效：" + res.invaliduser);
                }
                return accepted;
            }

            async Task<bool> AlreadySent(DateTime now)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDBContext>();
                return await AlreadySentAsync(db, now);
            }

            return new SkipassNextDaySaleAlert(FindMissing, Send, AlreadySent);
        }
    }

    /// <summary>
    /// 每天早上 07:00 检查今天在售的雪票明天是否依然有价可售，有缺失则通过企业微信「报表」应用发预警。
    /// 直接在应用内运行，不依赖 crontab 或公网域名。
    /// </summary>
    public sealed class SkipassNextDaySaleAlertJob : BackgroundService
    {
        static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

        private readonly SkipassNextDaySaleAlert _alert;

        public SkipassNextDaySaleAlertJob(IServiceScopeFactory scopeFactory)
        {
            _alert = SkipassNextDaySaleAlert.Create(scopeFactory);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    string result = await _alert.TickAsync(DateTime.Now);
                    if (result != "not_yet" && result != "done" && result != "waiting")
                    {
                        Console.WriteLine("[雪票明日可售预警] " + result);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[雪票明日可售预警] 本轮失败：" + ex.Message);
                }
                try
                {
                    await Task.Delay(Interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
