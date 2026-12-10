using System;
using System.Collections.Generic;
using System.Text.Json;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    /// <summary>
    /// 多呆一会儿吧餐券（模板 24）次日未核销服务消息提醒的纯规则与定时调度计算。
    /// 无副作用，供 FoodVoucherReminderService 与单元测试共用。
    /// </summary>
    public static class FoodVoucherReminderRules
    {
        // 复用现有小程序订阅消息模板 38451「优惠券领取成功提醒」（thing1 / time2 / thing3）
        public const string SubscribeTemplateId = "TsWgivHWG5TT8OVI5hN7n56yCWJ5K8THFBtmmACfek4";
        public const string MarkerTable = "food_voucher_reminder";
        public const string MarkerField = "next_day";
        public const int SendHour = 11;
        public const int SendMinute = 30;
        private const string ReminderRemark = "您还有1张餐券未核销，点击出示使用";

        private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

        /// <summary>
        /// 计算距离下一次北京时间 11:30 的等待间隔。若当前已过或正好 11:30，则排到次日 11:30。
        /// </summary>
        public static TimeSpan DelayUntilNextRun(DateTime utcNow)
        {
            var utc = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, Shanghai);
            var target = local.Date.AddHours(SendHour).AddMinutes(SendMinute);
            if (local >= target)
            {
                target = target.AddDays(1);
            }
            return TimeZoneInfo.ConvertTimeToUtc(target, Shanghai) - utc;
        }

        public static DateTime LocalNow(DateTime utcNow)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), Shanghai);
        }

        /// <summary>
        /// 次日提醒资格：模板 24 有效且未分享、未核销、未过期、无餐饮券核销记录、昨天发券、尚未发过次日提醒。
        /// </summary>
        public static bool IsEligibleForNextDayReminder(Ticket? ticket, DateTime localToday,
            bool hasRedeemedDiscount, bool alreadyReminded)
        {
            if (ticket == null || ticket.template_id != FoodVoucherRules.TemplateId)
            {
                return false;
            }
            if (ticket.valid != 1 || ticket.is_active != 1 || ticket.used != 0 || ticket.shared == 1)
            {
                return false;
            }
            if (hasRedeemedDiscount || alreadyReminded)
            {
                return false;
            }
            var yesterday = localToday.Date.AddDays(-1);
            if (ticket.create_date.Date != yesterday)
            {
                return false;
            }
            if (ticket.expire_date != null && ticket.expire_date.Value.Date < localToday.Date)
            {
                return false;
            }
            return true;
        }

        public static Dictionary<string, string> BuildPayloadData(Ticket ticket)
        {
            string name = string.IsNullOrWhiteSpace(ticket.name) ? "多呆一会儿吧餐券" : ticket.name.Trim();
            DateTime start = ticket.start_date ?? ticket.create_date;
            DateTime expire = ticket.expire_date ?? ticket.create_date.Date.AddDays(30);
            return new Dictionary<string, string>
            {
                ["thing1"] = TicketTransferRules.TruncateThing(name),
                ["time2"] = TicketTransferRules.FormatValidityRange(start, expire),
                ["thing3"] = TicketTransferRules.TruncateThing(ReminderRemark)
            };
        }

        public static string BuildPagePath(string? code)
        {
            return "pages/mine/ticket/ticket_detail?code=" + (code ?? "").Trim();
        }

        /// <summary>
        /// 解析微信 subscribeMessage.send 响应，判断本次是否应落标记以避免重复发送。
        /// </summary>
        public static (string status, bool shouldMark, int? errCode) ClassifyWechatResponse(string? responseJson)
        {
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                return ("异常", false, null);
            }
            try
            {
                JsonElement root = JsonDocument.Parse(responseJson).RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errcode", out JsonElement codeEl)
                    || codeEl.ValueKind != JsonValueKind.Number)
                {
                    return ("异常", false, null);
                }
                int errcode = codeEl.GetInt32();
                if (errcode == 0)
                {
                    return ("已发送", true, 0);
                }
                if (errcode == 43101)
                {
                    return ("未订阅", true, 43101);
                }
                return ($"失败:{errcode}", true, errcode);
            }
            catch
            {
                return ("异常", false, null);
            }
        }
    }
}
