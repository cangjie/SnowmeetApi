using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Users;

namespace SnowmeetApi.Services
{
    public sealed class FoodVoucherReminderRunResult
    {
        public int Candidates { get; set; }
        public int Sent { get; set; }
        public int NotSubscribed { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
    }

    /// <summary>
    /// 前一日发放且次日仍未核销的「多呆一会儿吧餐券」发送小程序订阅消息提醒。
    /// 外部微信请求绝不放在数据库事务里；发送结果通过 core_data_mod_log 幂等留痕。
    /// </summary>
    public sealed class FoodVoucherReminderService
    {
        private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;
        private readonly Func<string, string, string, Dictionary<string, string>, Task<string>> _sendAsync;

        public FoodVoucherReminderService(ApplicationDBContext db, IConfiguration config,
            Func<string, string, string, Dictionary<string, string>, Task<string>>? sendAsync = null)
        {
            _db = db;
            _config = config;
            _sendAsync = sendAsync ?? ((openId, templateId, page, data) =>
                new SubscribeMessageHelper(_db, _config).Send(openId, templateId, page, data));
        }

        public async Task<FoodVoucherReminderRunResult> SendNextDayRemindersAsync(DateTime localNow, CancellationToken ct = default)
        {
            var result = new FoodVoucherReminderRunResult();
            var localToday = localNow.Date;
            var yesterdayStart = localToday.AddDays(-1);
            var yesterdayEnd = localToday;

            var tickets = await _db.ticket.AsNoTracking()
                .Where(t => t.template_id == FoodVoucherRules.TemplateId
                    && t.valid == 1
                    && t.is_active == 1
                    && t.used == 0
                    && t.shared != 1
                    && t.create_date >= yesterdayStart
                    && t.create_date < yesterdayEnd)
                .OrderBy(t => t.create_date)
                .ToListAsync(ct);

            result.Candidates = tickets.Count;
            if (tickets.Count == 0)
            {
                return result;
            }

            var codes = tickets.Select(t => (t.code ?? "").Trim()).Where(c => c != "").Distinct().ToList();
            var redeemedCodes = (await _db.discount.AsNoTracking()
                .Where(d => d.valid == 1
                    && d.biz_type == RestaurantVoucherService.DiscountType
                    && d.ticket_code != null
                    && codes.Contains(d.ticket_code))
                .Select(d => d.ticket_code!)
                .ToListAsync(ct))
                .Select(c => c.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var remindedCodes = (await _db.coreDataModLog.AsNoTracking()
                .Where(m => m.table_name == FoodVoucherReminderRules.MarkerTable
                    && m.field_name == FoodVoucherReminderRules.MarkerField
                    && m.prev_value != null
                    && codes.Contains(m.prev_value))
                .Select(m => m.prev_value!)
                .ToListAsync(ct))
                .Select(c => c.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var ticket in tickets)
            {
                ct.ThrowIfCancellationRequested();
                string code = (ticket.code ?? "").Trim();
                if (code == "")
                {
                    result.Skipped++;
                    continue;
                }

                var gate = Gates[(int)((uint)StringComparer.Ordinal.GetHashCode(code) % (uint)Gates.Length)];
                await gate.WaitAsync(ct);
                try
                {
                    // 门内复查一次实时状态与提醒标记，防止并发或刚核销瞬间重复发消息
                    var latestTicket = await _db.ticket.AsNoTracking().FirstOrDefaultAsync(t => t.code == code, ct);
                    bool latestRedeemed = redeemedCodes.Contains(code) || await _db.discount.AsNoTracking()
                        .AnyAsync(d => d.valid == 1 && d.biz_type == RestaurantVoucherService.DiscountType && d.ticket_code == code, ct);
                    bool latestReminded = remindedCodes.Contains(code) || await _db.coreDataModLog.AsNoTracking()
                        .AnyAsync(m => m.table_name == FoodVoucherReminderRules.MarkerTable
                            && m.field_name == FoodVoucherReminderRules.MarkerField
                            && m.prev_value == code, ct);

                    if (!FoodVoucherReminderRules.IsEligibleForNextDayReminder(latestTicket, localToday, latestRedeemed, latestReminded))
                    {
                        result.Skipped++;
                        continue;
                    }

                    string openId = (latestTicket!.open_id ?? "").Trim();
                    if (openId == "" && latestTicket.member_id != null)
                    {
                        openId = (await _db.memberSocialAccount.AsNoTracking()
                            .Where(m => m.member_id == latestTicket.member_id && m.valid == 1
                                && m.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID)
                            .OrderByDescending(m => m.id)
                            .Select(m => m.num)
                            .FirstOrDefaultAsync(ct) ?? "").Trim();
                    }

                    if (openId == "")
                    {
                        await SaveMarkerAsync(latestTicket, code, "跳过:无openid", "ticket无mini openid", ct);
                        remindedCodes.Add(code);
                        result.Skipped++;
                        continue;
                    }

                    string rawRet = "";
                    try
                    {
                        rawRet = await _sendAsync(
                            openId,
                            FoodVoucherReminderRules.SubscribeTemplateId,
                            FoodVoucherReminderRules.BuildPagePath(code),
                            FoodVoucherReminderRules.BuildPayloadData(latestTicket));
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"多呆餐券次日提醒发送异常 code={code}：{ex.Message}");
                        result.Failed++;
                        continue;
                    }

                    var (status, shouldMark, errCode) = FoodVoucherReminderRules.ClassifyWechatResponse(rawRet);
                    if (shouldMark)
                    {
                        await SaveMarkerAsync(latestTicket, code, status, rawRet, ct);
                        remindedCodes.Add(code);
                    }

                    if (errCode == 0)
                    {
                        result.Sent++;
                    }
                    else if (errCode == 43101)
                    {
                        result.NotSubscribed++;
                    }
                    else
                    {
                        result.Failed++;
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            return result;
        }

        private async Task SaveMarkerAsync(Ticket ticket, string code, string status, string? rawResponse, CancellationToken ct)
        {
            string memo = $"券 {code}；订单 {ticket.order_id?.ToString() ?? "-"}";
            if (!string.IsNullOrWhiteSpace(rawResponse))
            {
                string trimmed = rawResponse.Trim();
                memo += "；" + (trimmed.Length <= 180 ? trimmed : trimmed.Substring(0, 180));
            }
            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
                FoodVoucherReminderRules.MarkerTable,
                FoodVoucherReminderRules.MarkerField,
                ticket.order_id ?? 0,
                "多呆餐券次日提醒",
                ticket.member_id,
                null,
                code,
                status,
                memo));
            await _db.SaveChangesAsync(ct);
        }
    }
}
