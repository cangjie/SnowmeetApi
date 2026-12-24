using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services.Fnb;

/// <summary>美团账单卡片上的操作日志：收银机的操作（美团订单原文 opLogList）和小程序的出码、扫码、支付、退款按时间排在一起。</summary>
public static class RestaurantOperationLog
{
    public sealed class Entry
    {
        public string time { get; set; } = "";
        public string name { get; set; } = "";
        public string detail { get; set; } = "";
    }

    public sealed record Event(DateTime Time, string Name, string Detail = "");

    static readonly TimeSpan MergeWindow = TimeSpan.FromMinutes(1);
    static readonly Regex ReturnText = new(@"^(?<dish>.+?)（原因[:：](?<reason>.*)[)）][(（]￥(?<amount>[\d.]+)[)）](?:[(（]辅助单位.*)?$", RegexOptions.Compiled);
    static readonly Regex PaidText = new(@"支付合计[:：]￥(?<amount>-?[\d.]+)", RegexOptions.Compiled);

    /// <summary>收银机操作。下单、加菜不带菜名（用户 2026-12-25 定）；接单、打印和“取消打印”是伴随动作，不列。</summary>
    public static List<Event> FromMeituan(JsonElement detail, DateTime? orderTime, DateTime? checkoutTime)
    {
        var events = new List<Event>();
        if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("opLogList", out var logs) && logs.ValueKind == JsonValueKind.Array)
        {
            var rows = logs.EnumerateArray()
                .Where(row => row.ValueKind == JsonValueKind.Object)
                .Select(row => (Time: Millis(row), Who: Text(row, "creatorName"), Text: Text(row, "description")))
                .Where(row => row.Time > 0 && row.Text.Length > 0)
                .Reverse() // 原文是倒序，同一秒的要还原成先后顺序
                .OrderBy(row => row.Time);
            var ordered = false;
            foreach (var row in rows)
            {
                var time = DateTimeOffset.FromUnixTimeMilliseconds(row.Time).ToOffset(TimeSpan.FromHours(8)).DateTime;
                var who = row.Who.StartsWith("顾客", StringComparison.Ordinal) ? "顾客" : row.Who;
                var split = row.Text.IndexOfAny(new[] { '：', ':', '，' });
                var action = (split < 0 ? row.Text : row.Text[..split]).Trim();
                var rest = split < 0 ? "" : row.Text[(split + 1)..].Trim();
                switch (action)
                {
                    case "下单制作":
                        var name = who + (ordered ? "加菜" : "下单");
                        ordered = true;
                        // 一次点的菜会拆成好几条，不写菜名后就是重复的
                        if (events.Count > 0 && events[^1].Name == name && time - events[^1].Time < MergeWindow) break;
                        events.Add(new(time, name));
                        break;
                    case "退菜": events.Add(new(time, who + "退菜", ReturnDetail(rest))); break;
                    case "撤单": events.Add(new(time, who + "撤单", Money(rest))); break;
                    case "结账":
                        var paid = PaidText.Match(rest);
                        events.Add(new(time, "收银机结账", paid.Success ? "¥" + paid.Groups["amount"].Value : ""));
                        break;
                    case "退款": events.Add(new(time, "收银机退款", Money(rest))); break;
                    case "开台": case "转台": case "并台": case "转菜": case "反结账":
                        events.Add(new(time, action, Money(rest))); break;
                }
            }
        }
        // 个别订单没有操作日志，至少保留下单和结账
        if (orderTime is { } opened && !events.Any(item => item.Name.EndsWith("下单", StringComparison.Ordinal))) events.Add(new(opened, "下单"));
        if (checkoutTime is { } closed && !events.Any(item => item.Name == "收银机结账")) events.Add(new(closed, "收银机结账"));
        return events;
    }

    /// <summary>小程序订单：开单、出码、扫码、支付成功、退款成功。</summary>
    public static async Task<List<Event>> FromMiniOrderAsync(ApplicationDBContext db, int orderId, CancellationToken ct = default)
    {
        var events = new List<Event>();
        var created = await db.order.AsNoTracking().Where(item => item.id == orderId).Select(item => (DateTime?)item.create_date).FirstOrDefaultAsync(ct);
        var codes = await db.restaurantSelfPaySession.AsNoTracking().Where(item => item.order_id == orderId)
            .OrderBy(item => item.id).Select(item => new { item.create_date, item.scan_date }).ToListAsync(ct);
        // 出码时会同时开单，相差几秒以内的只列出码
        if (created is { } time && !codes.Any(item => Math.Abs((item.create_date - time).TotalSeconds) < 5)) events.Add(new(time, "小程序开单"));
        foreach (var code in codes)
        {
            events.Add(new(code.create_date, "店员出收款码"));
            if (code.scan_date is { } scanned) events.Add(new(scanned, "顾客扫码"));
        }
        var payments = await db.orderPayment.AsNoTracking().Where(item => item.order_id == orderId && item.status == "支付成功" && item.paid_date != null)
            .Select(item => new { item.paid_date, item.pay_method, item.amount }).ToListAsync(ct);
        events.AddRange(payments.Select(item => new Event(item.paid_date!.Value, (item.pay_method ?? "支付").Trim() + "成功", Yuan(item.amount))));
        var refunds = await db.paymentRefund.AsNoTracking().Where(item => item.order_id == orderId && item.state == 1)
            .Select(item => new { item.create_date, item.amount }).ToListAsync(ct);
        events.AddRange(refunds.Select(item => new Event(item.create_date, "小程序退款", Yuan(item.amount))));
        return events;
    }

    public static List<Entry> Merge(params IEnumerable<Event>[] sources) => sources.SelectMany(item => item).OrderBy(item => item.Time)
        .Select(item => new Entry { time = item.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), name = item.Name, detail = item.Detail })
        .ToList();

    static string ReturnDetail(string text)
    {
        var match = ReturnText.Match(text);
        if (!match.Success) return Money(text);
        var reason = match.Groups["reason"].Value.Trim();
        return match.Groups["dish"].Value.Trim() + (reason.Length > 0 ? "，" + reason : "") + "，¥" + match.Groups["amount"].Value;
    }

    static string Money(string text) => text.Replace('￥', '¥').Replace("金额：", "").Replace("金额:", "").Trim();
    static string Yuan(double amount) => "¥" + amount.ToString("0.00", CultureInfo.InvariantCulture);
    static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";
    static long Millis(JsonElement row) =>
        row.TryGetProperty("operateTime", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms is > 0 and <= 253402271999999L ? ms : 0;
}
