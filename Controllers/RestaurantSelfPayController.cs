using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.Fnb;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Controllers;

[Route("api/[controller]/[action]")]
[ApiController]
public class RestaurantSelfPayController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http) : ControllerBase
{
    private static readonly SemaphoreSlim MemberGate = new(1, 1);
    private const int ScanMinutes = 2;
    private const int ActiveMinutes = 60;
    private const int ShareHours = 24;
    public class ShareBody { public int id { get; set; } }
    public class TableInput { public string tableNo { get; set; } = ""; public decimal? amount { get; set; } }
    public class TablesBody { public int id { get; set; } public List<TableInput>? tables { get; set; } public bool independent { get; set; } public string? allocationMode { get; set; } }
    public class TestBody { public int id { get; set; } public bool isTest { get; set; } }
    public class FreeBody { public int id { get; set; } }
    public class PhoneBody { public string code { get; set; } = ""; public string encData { get; set; } = ""; public string iv { get; set; } = ""; }
    public class SubmitBody { public string code { get; set; } = ""; public List<decimal>? amounts { get; set; } public decimal? totalAmount { get; set; } }
    public class ScanBody { public string code { get; set; } = ""; public int flowVersion { get; set; } }
    // 先定桌号再出码时带 tables 和 billAmount；旧版小程序只带 flowVersion。
    public class CreateBody { public int flowVersion { get; set; } public List<TableInput>? tables { get; set; } public string? allocationMode { get; set; } public decimal? billAmount { get; set; } public string? payChannel { get; set; } public string? meituanOrderNo { get; set; } public decimal? meituanReceivable { get; set; } public List<SelfPayDiscountItem>? discounts { get; set; } public string? payForPhone { get; set; } }
    public class OrderCodeBody { public int orderId { get; set; } public string? payChannel { get; set; } public string? payForPhone { get; set; } }
    public class PayForBody { public string? phone { get; set; } }
    public class MarkOnAccountBody { public int id { get; set; } public string? onAccountName { get; set; } public string? memo { get; set; } public string? phone { get; set; } }
    // 店员当场收款。id 是收款码（自助收款页），orderId 是订单（订单收款页），给一个就行；due 是店员屏幕上的应付
    public class CollectBody { public int id { get; set; } public int orderId { get; set; } public string? payMethod { get; set; } public decimal amount { get; set; } public decimal? due { get; set; } public string? phone { get; set; } }
    internal Func<string, string>? AlipayPhoneDecryptor { get; set; }
    private static ApiResult<object?> Error(string message) => new() { code = 1, message = message };
    private static ApiResult<object?> OkData(object? data) => new() { code = 0, message = "", data = data };
    // 分享出去的码 expire_date 延长过，顾客打开后隔很久再付也要能用
    private static bool IsLive(RestaurantSelfPaySession s) => !s.stopped && (DateTime.Now < s.expire_date
        || (s.scan_date.HasValue && DateTime.Now < s.scan_date.Value.AddMinutes(ActiveMinutes)));
    private static bool DefaultTestForStaff(int staffId) => staffId == 28 || staffId == 31 || staffId == 34;
    private static string AttachPreCreatedMeta(string json, decimal? mtReceivable, bool preCreated)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        if (preCreated) node["preCreatedOrder"] = true;
        if (mtReceivable.HasValue) node["mtReceivable"] = Math.Round(mtReceivable.Value, 2);
        return node.ToJsonString();
    }
    internal static bool IsPreCreatedOrderSession(RestaurantSelfPaySession s)
    {
        if (string.IsNullOrWhiteSpace(s.tables_json) || !s.tables_json.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(s.tables_json);
            return doc.RootElement.TryGetProperty("preCreatedOrder", out var el) && el.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }
    // 给已有订单出的收款码（订单详情页「去支付」，含挂账还款）：订单本身不改，只收钱。返回出码时的待收金额，不是这种码返回 null
    private static decimal? CollectDue(RestaurantSelfPaySession s)
    {
        if (s.order_id == null || !IsPreCreatedOrderSession(s)) return null;
        using var doc = JsonDocument.Parse(s.tables_json!);
        return doc.RootElement.TryGetProperty("collectDue", out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDecimal() : null;
    }
    private static bool IsCollect(RestaurantSelfPaySession s) => CollectDue(s) != null;
    // 这笔付款是店员代付时，返回订单要归的会员
    internal static async Task<int?> PayForMemberOfPaymentAsync(ApplicationDBContext db, int paymentId)
    {
        var s = await db.restaurantSelfPaySession.AsNoTracking().FirstOrDefaultAsync(x => x.payment_id == paymentId);
        return s == null ? null : PayForMemberId(s);
    }
    internal static decimal? ExtractMtReceivable(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("mtReceivable", out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                return d;
        }
        catch { }
        return null;
    }
    private async Task<bool> IsLiveForOrderAsync(RestaurantSelfPaySession s)
    {
        if (s.stopped) return false;
        if (!IsPreCreatedOrderSession(s) || s.order_id == null) return IsLive(s);

        var order = await db.order.AsNoTracking()
            .Include(o => o.discounts)
            .FirstOrDefaultAsync(o => o.id == s.order_id.Value);
        if (CollectDue(s) is decimal issuedDue)
        {
            if (s.payment_id != null && await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == s.payment_id && p.valid == 1 && p.status == "支付成功")) return true;
            var due = order == null || order.valid != 1 || order.closed == 1 ? 0m
                : Math.Round((decimal)order.totalCharge - await RestaurantMeituanFollowService.NetPaidAsync(db, order.id), 2, MidpointRounding.AwayFromZero);
            // 顾客正在付的不拦；付款单已被别的码顶掉的，按没提交过算
            if (due > 0m && ((s.payment_id != null && !await PaymentReplacedAsync(s)) || due == issuedDue)) return true;
            await StopSessionAsync(s.id);
            return false;
        }
        if (order == null || order.valid != 1 || order.closed == 1 || (order.pay_option ?? "").Trim() == "挂账")
        {
            await StopSessionAsync(s.id);
            return false;
        }

        // 同一单可以有几个码同时有效：别的码付过款、或订单已经了结，这个码就不能再收
        if (!IsFree(s) && await db.orderPayment.AsNoTracking().Where(p => p.order_id == order.id && p.valid == 1 && p.status == "支付成功").ToListAsync() is var succeeded
            && !succeeded.Any(p => p.id == s.payment_id) && (succeeded.Count > 0 || order.dealed == 1))
        {
            await StopSessionAsync(s.id);
            return false;
        }

        if (s.submission_json == null && s.bill_amount.HasValue)
        {
            decimal currentDue = Math.Round((decimal)order.totalCharge, 2, MidpointRounding.AwayFromZero);
            if (currentDue != Math.Round(s.bill_amount.Value, 2, MidpointRounding.AwayFromZero))
            {
                await StopSessionAsync(s.id);
                return false;
            }
        }

        var mtNo = MatchedMeituanOrderNo(s);
        var mtRec = ExtractMtReceivable(s.tables_json);
        if (!string.IsNullOrEmpty(mtNo) && mtRec.HasValue &&
            MeituanUnpaidSnapshotCache.TryGet(mtNo, out var snap) && snap != null &&
            Math.Abs(snap.receivable - mtRec.Value) > 0.005m)
        {
            await StopSessionAsync(s.id);
            return false;
        }

        return true;
    }
    // 顾客用这个码提交过，但付款单后来作废了（顾客用同一单的另一个码付、店员改了金额）
    private async Task<bool> PaymentReplacedAsync(RestaurantSelfPaySession s) => s.payment_id != null && IsPreCreatedOrderSession(s)
        && await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == s.payment_id && p.valid != 1 && p.status != "支付成功");
    // 重新出码时，之前的码收的还是同一笔钱就继续有效，顾客手里的截图、转发的码照样能付（用户 2026-12-26 定）
    private static bool StillGood(RestaurantSelfPaySession old, decimal due, decimal? mtReceivable, string? payFor, string? tableNo)
        => IsPreCreatedOrderSession(old) && (CollectDue(old) ?? old.bill_amount) == due && PayForPhone(old) == payFor
            && (ExtractMtReceivable(old.tables_json) is not decimal mt || mtReceivable == null || Math.Abs(mt - mtReceivable.Value) <= 0.005m)
            && (tableNo == null || Tables(old).FirstOrDefault()?.tableNo == tableNo);
    private async Task StopSessionAsync(int sessionId)
    {
        var tracked = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == sessionId);
        if (tracked != null && !tracked.stopped)
        {
            tracked.stopped = true;
            await db.SaveChangesAsync();
        }
    }
    private static bool IsAlipayCode(string? code) => !string.IsNullOrEmpty(code) && code.StartsWith("rs_a", StringComparison.Ordinal);
    private static bool IsParallelCode(string? code) => !string.IsNullOrEmpty(code) && (code.StartsWith("rs_v", StringComparison.Ordinal) || code.StartsWith("rs_a", StringComparison.Ordinal));
    private static string PayChannel(RestaurantSelfPaySession s) => IsAlipayCode(s.code) ? "alipay" : "wechat";
    private static string QrTextFor(RestaurantSelfPaySession s) => IsAlipayCode(s.code)
        ? $"alipays://platformapi/startapp?appId={AliController.ALIPAY_MINI_APP_ID}&page={Uri.EscapeDataString("pages/restaurant_self_pay/index?code=" + s.code)}"
        : ReceptCheckinRules.QR_URL_PREFIX + s.code;
    private static string? CustomerIdentity(MiniSession? s, bool alipay) => alipay ? s?.alipay_openid?.Trim() : s?.wechat_openid?.Trim();
    private async Task<MiniSession?> CustomerSession(string sessionKey, bool alipay)
    {
        var (_, _, session) = await new PaymentIdentityController(db, config).LoadSessionContext(sessionKey);
        if (session == null) return null;
        return alipay
            ? ((session.session_type ?? "").Trim() == "alipay_payerid" && !string.IsNullOrWhiteSpace(session.alipay_openid) ? session : null)
            : ((session.session_type ?? "").Trim() == "wechat_mini_openid" && !string.IsNullOrWhiteSpace(session.wechat_openid) ? session : null);
    }
    private async Task<Member?> MemberFor(string? openId, int? sessionMemberId)
    {
        if (string.IsNullOrWhiteSpace(openId) && sessionMemberId == null) return null;
        var helper = new MemberController(db, config);
        var member = !string.IsNullOrWhiteSpace(openId) ? await helper.GetWholeMemberByNum(openId, MemberSocialAccount.TYPE_WECHAT_MINI_OPENID) : null;
        if (member == null && sessionMemberId != null) member = await helper.GetWholeMemberById(sessionMemberId.Value);
        return member?.valid == 1 && member.merge_id == null ? member : null;
    }
    private async Task<Member?> AlipayMemberFor(MiniSession? customer, int? sessionMemberId, string? storedOpenId = null)
    {
        var ids = new List<string>();
        void AddId(string? val) { if (!string.IsNullOrWhiteSpace(val)) { var t = val.Trim(); if (!ids.Contains(t)) ids.Add(t); } }
        AddId(customer?.alipay_openid); AddId(customer?.alipay_payerid); AddId(customer?.wechat_openid); AddId(storedOpenId);
        if (customer == null && !string.IsNullOrWhiteSpace(storedOpenId))
        {
            var stored = storedOpenId.Trim();
            var latest = await db.miniSession.AsNoTracking()
                .Where(x => x.session_type.Trim() == "alipay_payerid" && (x.alipay_openid == stored || x.alipay_payerid == stored))
                .OrderByDescending(x => x.expire_date).FirstOrDefaultAsync();
            AddId(latest?.alipay_payerid);
        }
        var helper = new MemberController(db, config);
        if (ids.Count > 0)
        {
            var msa = await db.memberSocialAccount.AsNoTracking()
                .Where(m => m.valid == 1 && m.type.Trim() == MemberSocialAccount.TYPE_ALIPAY_PAYERID && ids.Contains(m.num.Trim()))
                .OrderByDescending(m => m.id).FirstOrDefaultAsync();
            if (msa != null)
            {
                var found = await helper.GetWholeMemberById(msa.member_id);
                if (found?.valid == 1 && found.merge_id == null) return found;
            }
        }
        var fallbackId = customer?.member_id ?? sessionMemberId;
        if (fallbackId != null)
        {
            var found = await helper.GetWholeMemberById(fallbackId.Value);
            if (found?.valid == 1 && found.merge_id == null) return found;
        }
        return null;
    }
    private const string PlaceholderTable = "待确认桌号";
    private const string AllocationLogField = "restaurant_selfpay_tables";
    private const string FreeLogField = "restaurant_selfpay_free";
    private static bool IndependentSubmission(RestaurantSelfPaySession s) => !string.IsNullOrEmpty(s.submission_json) && s.submission_json.TrimStart().StartsWith("{");
    private static bool IndependentTables(RestaurantSelfPaySession s) => !string.IsNullOrEmpty(s.tables_json) && s.tables_json.TrimStart().StartsWith("{");
    private static bool DefaultTest(RestaurantSelfPaySession s) => s.staff_id == 28 || s.staff_id == 31 || s.staff_id == 34;
    private static string? MatchedMeituanOrderNo(RestaurantSelfPaySession s) => MeituanOrderSyncService.ExtractPreMatchedMeituanOrderNo(s.tables_json);
    private static string AttachMeituanOrderNo(string json, string? mtOrderNo)
    {
        var trimmed = (mtOrderNo ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return json;
        if (trimmed.Length > 64) trimmed = trimmed.Substring(0, 64);
        var node = JsonNode.Parse(json)!.AsObject();
        node["meituanOrderNo"] = trimmed;
        return node.ToJsonString();
    }
    // 店员代付：码里记着订单要归的会员手机号；付款人提交金额时查到或新建的会员号也记在这里，付款成功后订单归他
    private static string AttachPayFor(string json, string? phone, int? memberId = null)
    {
        if (phone == null) return json;
        var node = JsonNode.Parse(json)!.AsObject();
        node["payForPhone"] = phone;
        if (memberId != null) node["payForMemberId"] = memberId;
        return node.ToJsonString();
    }
    private static JsonNode? JsonField(string? json, string name) => json != null && json.TrimStart().StartsWith("{", StringComparison.Ordinal)
        ? JsonNode.Parse(json)!.AsObject()[name] : null;
    private static string? PayForPhone(RestaurantSelfPaySession? s) => (string?)JsonField(s?.tables_json, "payForPhone");
    private static int? PayForMemberId(RestaurantSelfPaySession s) => (int?)JsonField(s.tables_json, "payForMemberId");
    // 店员在自己手机上直接付的：没填顾客手机号时订单也不归店员
    private static bool IsStaffPay(RestaurantSelfPaySession s) => (bool?)JsonField(s.tables_json, "staffPay") == true;
    // 店员在收款页勾了「他人代付」（用户 2027-01-02 定）：只在付款记录 is_proxy_pay 上记一笔，以后算积分时可能不计；不改变订单归谁。
    // 所以会出现付款人就是订单会员、却标了代付的：真正的客人没有记录到，比如秘书替领导付款
    private static bool IsProxyMarked(RestaurantSelfPaySession s) => (bool?)JsonField(s.tables_json, "proxyPay") == true;
    internal static async Task<bool> ProxyMarkedPaymentAsync(ApplicationDBContext db, int paymentId)
    {
        var s = await db.restaurantSelfPaySession.AsNoTracking().FirstOrDefaultAsync(x => x.payment_id == paymentId);
        return s != null && IsProxyMarked(s);
    }
    public class ProxyPayBody { public int id { get; set; } public bool proxyPay { get; set; } }

    // 收款码出好以后勾选、取消「他人代付」：不换码。同一单还有效的码和还没付成的付款单一起改
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> SetProxyPay([FromBody] ProxyPayBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null) return Ok(Error(SessionMissing));
            if (!IndependentTables(s)) return Ok(Error("请先确认桌号"));
            if (s.payment_id != null && await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == s.payment_id && p.status == "支付成功"))
                return Ok(Error("已经付款，不能再改"));
            var sessions = s.order_id == null ? new List<RestaurantSelfPaySession> { s }
                : await db.restaurantSelfPaySession.AsTracking().Where(x => x.order_id == s.order_id && (x.id == s.id || !x.stopped)).ToListAsync();
            int? orderMember = s.order_id == null ? null : await db.order.AsNoTracking().Where(o => o.id == s.order_id).Select(o => o.member_id).FirstOrDefaultAsync();
            foreach (var x in sessions.Where(x => IndependentTables(x) && !IsStaffPay(x)))
            {
                var node = JsonNode.Parse(x.tables_json!)!.AsObject();
                if (body.proxyPay) node["proxyPay"] = true; else node.Remove("proxyPay");
                x.tables_json = node.ToJsonString();
                var payment = x.payment_id == null ? null : await db.orderPayment.AsTracking().FirstOrDefaultAsync(p => p.id == x.payment_id && p.valid == 1 && p.status == "待支付");
                if (payment != null) payment.is_proxy_pay = body.proxyPay || (PayForMemberId(x) is int owner ? owner != payment.member_id
                    : IsCollect(x) && orderMember != null && orderMember != payment.member_id);
            }
            await db.SaveChangesAsync();
            return Ok(OkData(await View(s, false)));
        });
    }
    private static string AttachDiscounts(string json, IReadOnlyList<SelfPayDiscountItem>? discounts)
    {
        if (discounts == null || discounts.Count == 0) return json;
        var node = JsonNode.Parse(json)!.AsObject();
        node["discounts"] = JsonSerializer.SerializeToNode(discounts);
        return node.ToJsonString();
    }
    private static List<SelfPayDiscountItem> ExtractDiscounts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<SelfPayDiscountItem>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("discounts", out var el) && el.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<SelfPayDiscountItem>>(el.GetRawText()) ?? new List<SelfPayDiscountItem>();
            }
        }
        catch { }
        return new List<SelfPayDiscountItem>();
    }
    private static bool? ChosenTest(RestaurantSelfPaySession s)
    {
        if (!IndependentTables(s)) return null;
        using var doc = JsonDocument.Parse(s.tables_json!);
        if (!doc.RootElement.TryGetProperty("isTest", out var value)) return null;
        return value.ValueKind == JsonValueKind.True ? true : value.ValueKind == JsonValueKind.False ? false : null;
    }
    private static bool TestOrder(RestaurantSelfPaySession s)
    {
        return ChosenTest(s) ?? DefaultTest(s);
    }
    private static bool DefaultAllocation(RestaurantSelfPaySession s)
    {
        if (!IndependentTables(s)) return false;
        using var doc = JsonDocument.Parse(s.tables_json!);
        return doc.RootElement.TryGetProperty("allocationMode", out var mode) && mode.GetString() == "first";
    }
    private static TableInput[] Tables(RestaurantSelfPaySession s)
    {
        if (string.IsNullOrEmpty(s.tables_json)) return Array.Empty<TableInput>();
        if (!IndependentTables(s)) return JsonSerializer.Deserialize<TableInput[]>(s.tables_json) ?? Array.Empty<TableInput>();
        using var doc = JsonDocument.Parse(s.tables_json);
        var tables = doc.RootElement.GetProperty("tables").Deserialize<TableInput[]>() ?? Array.Empty<TableInput>();
        if (DefaultAllocation(s) && tables.Length > 0)
            for (var i = 0; i < tables.Length; i++) tables[i].amount = i == 0 ? Total(s) : 0m;
        return tables;
    }
    private static decimal? Total(RestaurantSelfPaySession s)
    {
        if (!IndependentSubmission(s)) return null;
        using var doc = JsonDocument.Parse(s.submission_json!);
        return doc.RootElement.GetProperty("total").GetDecimal();
    }
    // 店员确认的 0 元单：有订单、金额 0、没有付款记录。顾客自己提交不了 0。
    private static bool IsFree(RestaurantSelfPaySession s) => s.order_id != null && s.payment_id == null && Total(s) == 0m;
    private static decimal[]? LegacyAmounts(RestaurantSelfPaySession s) => string.IsNullOrEmpty(s.submission_json) || IndependentSubmission(s)
        ? null : JsonSerializer.Deserialize<decimal[]>(s.submission_json);
    private async Task<bool> TablesApplied(RestaurantSelfPaySession s) => s.order_id != null && await db.coreDataModLog.AsNoTracking()
        .AnyAsync(x => x.table_name == "Order" && x.key_value == s.order_id && x.field_name == AllocationLogField);
    private static string? AllocationError(TableInput[] tables, decimal? total)
    {
        if (tables.Length == 0 || total == null) return null;
        if (tables.Length == 1 && tables[0].amount == null) return null;
        if (tables.Any(t => t.amount == null)) return "请填写每桌金额";
        return tables.Sum(t => t.amount!.Value) == total.Value ? null : "各桌金额合计与顾客付款金额不一致，请修改";
    }
    // shown：店员屏幕上的码。顾客用同一单的另一个码付款时，内容按付款的码给，编号和二维码仍是屏幕上那个
    private async Task<object> View(RestaurantSelfPaySession s, bool customer, RestaurantSelfPaySession? shown = null)
    {
        shown ??= s;
        bool alipay = IsAlipayCode(s.code);
        var member = customer && (s.open_id != null || s.member_id != null)
            ? (alipay ? await AlipayMemberFor(null, s.member_id, s.open_id) : await MemberFor(s.open_id, s.member_id))
            : null;
        var payment = s.payment_id.HasValue ? await db.orderPayment.AsNoTracking().FirstOrDefaultAsync(p => p.id == s.payment_id) : null;
        bool replaced = await PaymentReplacedAsync(s);
        int? paymentId = replaced ? null : s.payment_id;
        var tables = Tables(s);
        var total = replaced ? null : Total(s);
        var payFor = PayForPhone(s);
        bool applied = IsCollect(s) || (IndependentSubmission(s) && await TablesApplied(s));
        bool paid = payment?.valid == 1 && payment.status == "支付成功";
        bool free = IsFree(s);
        bool live = await IsLiveForOrderAsync(s);
        var orderSummary = s.order_id != null
            ? await db.order.AsNoTracking().Where(o => o.id == s.order_id).Select(o => new { o.code, o.valid, o.dealed, o.pay_flow_status }).FirstOrDefaultAsync()
            : null;
        bool orderReady = (paid || free) && orderSummary != null && orderSummary.valid == 1 && (orderSummary.dealed == 1
            // 预建单少付时订单还没结清，但这笔付款已经处理完
            || (IsPreCreatedOrderSession(s) && !string.IsNullOrWhiteSpace(orderSummary.pay_flow_status)));
        return new { id = shown.id, code = customer ? null : shown.code, payChannel = PayChannel(s),
            payForPhone = payFor == null || !customer ? payFor : payFor[..3] + "****" + payFor[^4..],
            billAmount = customer && payFor == null ? null : CollectDue(s) ?? s.bill_amount,
            qrText = customer ? null : QrTextFor(shown),
            stage = !live && (s.order_id == null || IsPreCreatedOrderSession(s)) ? "expired" : s.scan_date == null ? "waiting_scan"
                : free ? "free" : s.order_id != null && payment?.status == "支付成功" ? "paid" : paymentId != null ? "payment"
                : tables.Length == 0 ? "waiting_tables" : "ready",
            tables, hasMember = member != null, 
            // 店员代付时不问付款人要手机号，订单不归他
            hasPhone = PayForPhone(s) != null || (member != null && !string.IsNullOrWhiteSpace(member.cell)),
            amounts = LegacyAmounts(s), totalAmount = total, tablesSelected = tables.Length > 0,
            allocationMode = DefaultAllocation(s) ? "first" : "manual",
            isTest = TestOrder(s), testLocked = false,
            tablesApplied = applied, paymentSucceeded = paid, orderReady, free,
            meituanOrderNo = customer ? null : MatchedMeituanOrderNo(s), proxyPay = !customer && IsProxyMarked(s),
            discounts = customer ? null : ExtractDiscounts(s.tables_json),
            // 码对应的订单已经建好（匹配了美团单、订单详情出的）才有明细；手填金额的码付款前没有订单
            bill = customer && live && s.order_id != null && IsPreCreatedOrderSession(s) ? await SelfPayCustomerBill.LoadAsync(db, s.order_id.Value) : null,
            neverExpires = IsPreCreatedOrderSession(s),
            orderCode = customer ? null : orderSummary?.code,
            allocationError = AllocationError(tables, total),
            orderId = s.order_id, paymentId };
    }
    private async Task<RestaurantSelfPaySession?> FindCode(string code) => await db.restaurantSelfPaySession.AsNoTracking()
        .FirstOrDefaultAsync(s => s.code == (code ?? "").Trim());
    private async Task<string?> CustomerErrorAsync(RestaurantSelfPaySession? s, MiniSession? customer, bool alipay)
    {
        if (customer == null) return s != null ? (alipay ? "请使用支付宝扫码" : "登录信息失效，请重新扫码") : "登录信息失效，请重新扫码";
        if (s == null || !await IsLiveForOrderAsync(s)) return "二维码已失效，请让店员重新出码";
        var id = CustomerIdentity(customer, alipay);
        return s.open_id != null && s.open_id != id && !await CanHandOverAsync(s, alipay) ? "二维码已被其他顾客使用" : null;
    }
    // 微信收款发的是小程序卡片，顾客可以再转发给别人付（用户 2026-12-27 定）：没付成功之前，谁打开都能付。
    // 手填金额的码提交时才建订单，提交过就不能换人；支付宝的码不能转发，仍只认第一个扫的人。
    private async Task<bool> CanHandOverAsync(RestaurantSelfPaySession s, bool alipay) => !alipay && !IsFree(s)
        && (s.submission_json == null || IsPreCreatedOrderSession(s))
        && !(s.payment_id != null && await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == s.payment_id && p.status == "支付成功"));
    // 换成现在打开的人付：前一个人提交过没付的支付单先作废（正在付、已付成功的作废不了，返回原因）
    private async Task<string?> HandOverAsync(RestaurantSelfPaySession s, MiniSession customer)
    {
        if (s.payment_id is int oldPaymentId && s.order_id is int orderId)
        {
            bool canceled = await RentAppendOrderLock.Run(db, orderId, async () => {
                var order = await db.order.AsNoTracking().SingleAsync(o => o.id == orderId);
                if (!await new OrderController(db, config, http).InvalidatePendingOrderPayments(order, null, "餐饮支付卡片换人付款", oldPaymentId)) return false;
                await db.SaveChangesAsync();
                return true;
            });
            if (!canceled) return "别人正在付款，请稍后再试";
        }
        s.payment_id = null; s.submission_json = null;
        s.open_id = CustomerIdentity(customer, false); s.member_id = customer.member_id;
        await db.SaveChangesAsync();
        return null;
    }
    // 同一桌的码会被别的店员沿用（金额没变、还没人扫时不重新出码），所以店员都能查看和操作，不限定是谁出的（用户 2026-12-31）
    private const string SessionMissing = "收款码不存在，请重新生成";
    private async Task<Staff?> StaffFor(string sessionKey) => await Util.GetStaffBySessionKey(db, sessionKey, "wechat_mini_openid");

    private static (TableInput[] tables, string? error) CleanTables(List<TableInput>? input)
    {
        var tables = (input ?? new()).Select(x => new TableInput { tableNo = (x?.tableNo ?? "").Trim(), amount = x?.amount }).ToArray();
        bool invalid = tables.Length == 0 || tables.Length > 20 || tables.Any(x => x.tableNo.Length == 0 || x.tableNo.Length > 30
                || (x.amount.HasValue && (x.amount < 0 || x.amount > 10000000m || decimal.Round(x.amount.Value, 2) != x.amount)))
            || tables.Select(x => x.tableNo).Distinct().Count() != tables.Length;
        return (tables, invalid ? "请选择有效且不重复的桌号，并填写正确金额" : null);
    }
    private static (string? selection, string? error) IndependentSelection(TableInput[] tables, string? allocationMode)
    {
        if (allocationMode != null && allocationMode != "first" && allocationMode != "manual") return (null, "金额分配方式无效");
        bool useDefault = allocationMode == "first";
        if (!useDefault && tables.Length > 1 && tables.Any(x => x.amount == null)) return (null, "多桌请填写每桌金额");
        // Store the intent, not a snapshot: the customer may enter the total later.
        if (useDefault) for (var i = 0; i < tables.Length; i++) tables[i].amount = i == 0 ? null : 0m;
        return (useDefault ? JsonSerializer.Serialize(new { version = 2, tables, allocationMode = "first" })
            : JsonSerializer.Serialize(new { version = 2, tables }), null);
    }

    // 一张美团单只对应一张小程序订单，测试单也算（用户 2027-01-02 定）。作废的、关闭的不算；有同类的先认同类的。
    // 只看关联表不够：建单时没取到美团快照的还没有关联，单号只记在收款码上。
    private async Task<Models.Order?> FindMeituanHolderAsync(string mtNo, bool isTest)
    {
        var ids = await db.meituanOrderLink.AsNoTracking().Where(l => l.active && l.meituan_order_no == mtNo).Select(l => l.order_id).ToListAsync();
        var sessions = await db.restaurantSelfPaySession.AsNoTracking()
            .Where(x => x.order_id != null && x.tables_json != null && x.tables_json.Contains(mtNo)).ToListAsync();
        ids.AddRange(sessions.Where(x => MeituanOrderSyncService.ExtractPreMatchedMeituanOrderNo(x.tables_json) == mtNo).Select(x => x.order_id!.Value));
        if (ids.Count == 0) return null;
        var test = isTest ? 1 : 0;
        return await db.order.AsTracking().Where(o => ids.Contains(o.id) && o.valid == 1 && o.closed == 0)
            .OrderByDescending(o => o.is_test == test).ThenByDescending(o => o.id).FirstOrDefaultAsync();
    }

    private sealed record TableOpenOrder(string MeituanOrderNo, decimal Receivable);

    // 该桌还没付款、美团也没结账的小程序订单。出码时没带美团单号（店员手动填金额）就沿用它，免得同一笔账建两张单（用户 2026-12-23 定）。
    // 同桌不止一张时不猜，照旧按新单处理。
    private async Task<TableOpenOrder?> FindTableOpenOrderAsync(string tableNo, bool isTest)
    {
        var table = MeituanOrderSyncService.NormalizeTableNo(tableNo);
        if (table.Length == 0) return null;
        var since = DateTime.Now.AddDays(-1);
        var rows = await (
            from l in db.meituanOrderLink.AsNoTracking()
            join m in db.meituanOrder.AsNoTracking() on l.meituan_order_id equals m.id
            join o in db.order.AsNoTracking() on l.order_id equals o.id
            where l.active && m.status == 200 && m.table_no == table
                && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource && o.create_date >= since
                && o.valid == 1 && o.closed == 0 && o.dealed == 0 && (o.pay_option == null || o.pay_option != "挂账")
                && !db.orderPayment.Any(p => p.order_id == o.id && p.valid == 1 && p.status == "支付成功")
            select new { l.meituan_order_no, m.receivable, o.is_test }).Distinct().Take(10).ToListAsync();
        // 先认同类的单；只有另一类（测试 / 营业）的也要带出来，由出码那一步拦住，不然手动填金额就绕过一对一了
        var same = rows.Where(x => x.is_test == (isTest ? 1 : 0)).ToList();
        if (same.Count > 0) rows = same;
        return rows.Count == 1 ? new TableOpenOrder(rows[0].meituan_order_no, rows[0].receivable) : null;
    }

    // 店员代付：输入手机号后先看是哪位会员；没有的付款时再新建
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> FindPayFor([FromBody] PayForBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        try
        {
            var phone = PayForMemberService.NormalizePhone(body?.phone) ?? throw new InvalidOperationException("请输入正确的手机号");
            var member = await PayForMemberService.FindAsync(db, phone);
            return Ok(OkData(new { phone, memberId = member?.id, name = member?.real_name.Trim() ?? "" }));
        }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Create([FromBody] CreateBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        string? selection = null;
        TableOpenOrder? reused = null;
        string? payFor;
        try { payFor = PayForMemberService.NormalizePhone(body?.payForPhone); }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
        if (body?.tables != null)
        {
            if (body.flowVersion < 2) return Ok(Error("请更新小程序后重试"));
            var (tables, tableError) = CleanTables(body.tables);
            if (tableError != null) return Ok(Error(tableError));
            var (json, modeError) = IndependentSelection(tables, body.allocationMode);
            if (modeError != null) return Ok(Error(modeError));
            if (string.IsNullOrWhiteSpace(body.meituanOrderNo) && tables.Length == 1)
            {
                reused = await FindTableOpenOrderAsync(tables[0].tableNo, DefaultTestForStaff(staff.id));
                if (reused != null) body.meituanOrderNo = reused.MeituanOrderNo;
            }
            selection = AttachPayFor(AttachMeituanOrderNo(json!, body.meituanOrderNo), payFor);
            try
            {
                var normalizedDiscounts = RestaurantDiscountService.ValidateAndNormalize(body.discounts);
                selection = AttachDiscounts(selection, normalizedDiscounts);
            }
            catch (ArgumentException ex)
            {
                return Ok(Error(ex.Message));
            }
            if (body.billAmount is not decimal bill || bill < 0 || bill > 10000000m || decimal.Round(bill, 2) != bill)
                return Ok(Error("请填写正确的美团账单金额"));
        }
        var channel = (body?.payChannel ?? "wechat").Trim().ToLowerInvariant();
        if (channel != "wechat" && channel != "alipay") return Ok(Error("支付方式无效"));
        if (channel == "alipay" && body?.flowVersion < 2) return Ok(Error("请更新小程序后重试"));

        if (body?.tables != null && !string.IsNullOrWhiteSpace(body.meituanOrderNo) && selection != null)
        {
            var mtNo = body.meituanOrderNo.Trim();
            if (mtNo.Length > 64) mtNo = mtNo.Substring(0, 64);
            var bill = body.billAmount!.Value;
            var normalizedDiscounts = RestaurantDiscountService.ValidateAndNormalize(body.discounts);
            decimal? mtReceivable = body.meituanReceivable ??
                (MeituanUnpaidSnapshotCache.TryGet(mtNo, out var cachedSnap) && cachedSnap != null ? cachedSnap.receivable : reused?.Receivable);
            bool isTest = DefaultTestForStaff(staff.id);
            var fullSelection = AttachPreCreatedMeta(selection, mtReceivable, true);
            var (cleanTables, _) = CleanTables(body.tables);
            var primaryTable = cleanTables[0].tableNo;

            return await RestaurantSelfPaySessionLock.RunByKey(db, "mt-selfpay:" + mtNo, async () =>
            {
            Models.Order? existingOrder = null;
            if (!isTest)
            {
                existingOrder = await (
                    from l in db.meituanOrderLink.AsTracking()
                    join o in db.order.AsTracking() on l.order_id equals o.id
                    where l.active && l.meituan_order_no == mtNo && o.valid == 1 && o.is_test == 0
                    orderby l.id descending
                    select o).FirstOrDefaultAsync();
            }
            if (existingOrder == null)
            {
                var recentSessions = await db.restaurantSelfPaySession.AsNoTracking()
                    .Where(x => x.order_id != null && (!isTest || x.staff_id == staff.id))
                    .OrderByDescending(x => x.id)
                    .Take(50)
                    .ToListAsync();
                var matchedSess = recentSessions.FirstOrDefault(x => MeituanOrderSyncService.ExtractPreMatchedMeituanOrderNo(x.tables_json) == mtNo);
                if (matchedSess?.order_id != null)
                {
                    existingOrder = await db.order.AsTracking()
                        .FirstOrDefaultAsync(o => o.id == matchedSess.order_id.Value && o.valid == 1 && o.is_test == (isTest ? 1 : 0));
                }
            }

            if (existingOrder == null)
            {
                existingOrder = await FindMeituanHolderAsync(mtNo, isTest);
                if (existingOrder != null && existingOrder.is_test != (isTest ? 1 : 0))
                    return Ok(Error(isTest ? $"这张美团单已有营业订单 {existingOrder.code}，不能再建测试订单"
                        : $"这张美团单已有测试订单 {existingOrder.code}，请先关闭或删除"));
            }

            if (existingOrder != null)
            {
                bool hasPaid = await db.orderPayment.AsNoTracking()
                    .AnyAsync(p => p.order_id == existingOrder.id && p.valid == 1 && p.status == "支付成功");
                if (hasPaid || existingOrder.dealed == 1 || existingOrder.closed == 1 || (existingOrder.pay_option ?? "").Trim() == "挂账")
                {
                    return Ok(Error("该美团订单已处理，请前往订单明细查看"));
                }
                var activeSessions = await db.restaurantSelfPaySession.AsTracking()
                    .Where(x => x.order_id == existingOrder.id && !x.stopped)
                    .OrderByDescending(x => x.id)
                    .ToListAsync();
                var latestSession = activeSessions.FirstOrDefault();
                decimal? prevMtRec = latestSession != null ? ExtractMtReceivable(latestSession.tables_json) : null;
                bool amountChanged = latestSession == null
                    || latestSession.bill_amount != bill
                    || PayForPhone(latestSession) != payFor
                    || (mtReceivable.HasValue && prevMtRec.HasValue && Math.Abs(prevMtRec.Value - mtReceivable.Value) > 0.005m);
                // 金额没变时，前一位顾客没付完的支付单留着，等有人真的付款时再作废
                if (reused != null && amountChanged && !await new OrderController(db, config, http).InvalidatePendingOrderPayments(existingOrder, staff.id, "餐饮自助收款沿用原单重新出码"))
                    return Ok(Error("原收款未能取消，请先核查支付状态"));

                var primaryLine = await db.restaurantOrder.AsTracking()
                    .Where(r => r.order_id == existingOrder.id && !r.deleted)
                    .OrderByDescending(r => r.is_original)
                    .ThenBy(r => r.id)
                    .FirstOrDefaultAsync();
                if (primaryLine != null)
                {
                    primaryLine.table_no = primaryTable;
                    primaryLine.amount = bill;
                }
                existingOrder.paying_amount = (double)bill;
                existingOrder.dealed = 0;
                existingOrder.update_date = DateTime.Now;
                await db.SaveChangesAsync();

                // 手动填的金额正好是原单应付、又没另选优惠：原单上的优惠保留
                var keepDiscounts = false;
                if (reused != null && normalizedDiscounts.Count == 0)
                {
                    var current = await db.order.AsNoTracking().Include(o => o.discounts).SingleAsync(o => o.id == existingOrder.id);
                    keepDiscounts = Math.Round((decimal)current.totalCharge, 2, MidpointRounding.AwayFromZero) == bill;
                    if (keepDiscounts)
                        fullSelection = AttachDiscounts(fullSelection, current.discounts!
                            .Where(d => d.valid == 1 && d.sub_biz_type == RestaurantDiscountService.MiniSelfPaySubBizType).OrderBy(d => d.id)
                            .Select(d => new SelfPayDiscountItem(d.biz_type ?? "", (decimal)d.amount, d.memo)).ToList());
                }
                if (!keepDiscounts)
                    await new RestaurantDiscountService(db).ApplyMiniSelfPayDiscountsAsync(existingOrder.id, bill, normalizedDiscounts, staff.id);

                if (!amountChanged && latestSession != null && latestSession.scan_date == null && PayChannel(latestSession) == channel)
                {
                    latestSession.tables_json = fullSelection;
                    await db.SaveChangesAsync();
                    await LinkMeituan(existingOrder.id);
                    return Ok(OkData(await View(latestSession, false)));
                }

                foreach (var oldSess in activeSessions.Where(x => !StillGood(x, bill, mtReceivable, payFor, primaryTable))) oldSess.stopped = true;
                if (amountChanged)
                {
                    await new OrderController(db, config, http).InvalidatePendingOrderPayments(existingOrder, staff.id, "餐饮自助收款金额变更");
                }

                var newTok = Guid.NewGuid().ToString("N");
                var newCode = channel == "alipay" ? "rs_a" + newTok.Substring(0, 31) : "rs_v" + newTok.Substring(0, 31);
                var newSession = new RestaurantSelfPaySession
                {
                    code = newCode,
                    staff_id = staff.id,
                    order_id = existingOrder.id,
                    tables_json = fullSelection,
                    bill_amount = bill,
                    create_date = DateTime.Now,
                    expire_date = DateTime.Now.AddYears(10)
                };
                existingOrder.source_order_no = newCode;
                db.restaurantSelfPaySession.Add(newSession);
                await db.SaveChangesAsync();
                await LinkMeituan(existingOrder.id);
                return Ok(OkData(await View(newSession, false)));
            }

            var preTok = Guid.NewGuid().ToString("N");
            var preCode = channel == "alipay" ? "rs_a" + preTok.Substring(0, 31)
                : body.flowVersion >= 2 ? "rs_v" + preTok.Substring(0, 31) : "rs_" + preTok;
            var preReq = new RestaurantOrderRequest
            {
                requestId = LineId(preCode, 0).ToString(),
                tableNo = primaryTable,
                amount = bill,
                isTest = isTest
            };
            var createdOrder = await new RestaurantOrderService(db).CreateAsync(preReq, staff.id, isTest);
            createdOrder.source_order_no = preCode;
            createdOrder.dealed = 0;
            createdOrder.paying_amount = (double)bill;
            db.order.Entry(createdOrder).Property(x => x.source_order_no).IsModified = true;
            await db.SaveChangesAsync();

            if (normalizedDiscounts.Count > 0)
            {
                await new RestaurantDiscountService(db).ApplyMiniSelfPayDiscountsAsync(createdOrder.id, bill, normalizedDiscounts, staff.id);
            }
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", AllocationLogField, createdOrder.id,
                "餐饮自助收款开单关联桌号", null, staff.id, null, $"1桌，合计{bill:0.00}", null));

            var preSession = new RestaurantSelfPaySession
            {
                code = preCode,
                staff_id = staff.id,
                order_id = createdOrder.id,
                tables_json = fullSelection,
                bill_amount = bill,
                create_date = DateTime.Now,
                expire_date = DateTime.Now.AddYears(10)
            };
            db.restaurantSelfPaySession.Add(preSession);
            await db.SaveChangesAsync();

            await LinkMeituan(createdOrder.id);
            return Ok(OkData(await View(preSession, false)));

            // 新建和续用旧单都要关联美团单（已关联的直接返回），失败不影响出码
            async Task LinkMeituan(int orderId)
            {
                try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(orderId, new MeituanCollectorTriggerClient(), allowUnpaid: true); }
                catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款开单固化美团订单匹配失败：" + ex.Message); }
            }
            });
        }

        // Older QR codes contain only hexadecimal characters after rs_. A non-hex marker
        // identifies the parallel flow (rs_v=WeChat, rs_a=Alipay) without changing the existing database schema.
        var token = Guid.NewGuid().ToString("N");
        var code = channel == "alipay" ? "rs_a" + token.Substring(0, 31)
            : body?.flowVersion >= 2 ? "rs_v" + token.Substring(0, 31) : "rs_" + (token[0] == 'a' ? "b" + token[1..] : token); // rs_a 开头的会被当成支付宝码
        var s = new RestaurantSelfPaySession { code = code, staff_id = staff.id, tables_json = selection,
            bill_amount = selection == null ? null : body!.billAmount,
            create_date = DateTime.Now, expire_date = DateTime.Now.AddMinutes(ScanMinutes) };
        db.restaurantSelfPaySession.Add(s); await db.SaveChangesAsync();
        return Ok(OkData(await View(s, false)));
    }

    // 订单详情页「去支付」：给已有的餐饮订单出码，顾客看到的和自助收款是同一个页面，自己填金额。
    // 挂账单也一样，多付、少付都行（2026-12-22 用户定）。
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> CreateForOrder([FromBody] OrderCodeBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        await SettlePaidWepayAsync(body?.orderId ?? 0);
        return await CreateForOrderCore(body!, staff, false);
    }

    private async Task<ActionResult<ApiResult<object?>>> CreateForOrderCore(OrderCodeBody body, Staff staff, bool staffPay)
    {
        var channel = (body?.payChannel ?? "wechat").Trim().ToLowerInvariant();
        if (channel != "wechat" && channel != "alipay") return Ok(Error("支付方式无效"));
        try
        {
            var payFor = PayForMemberService.NormalizePhone(body!.payForPhone);
            return await RentAppendOrderLock.Run(db, body!.orderId, async () => {
                var orders = new OrderController(db, config, http);
                var order = await orders.GetOrder(body.orderId);
                if (order == null || order.valid != 1 || order.closed == 1 || order.type?.Trim() != "餐饮" || order.order_source != RestaurantOrder.OrderSource)
                    return Ok(Error("订单不存在或已关闭"));
                var payError = OrderController.RestaurantOnlinePaymentError(order, null);
                if (payError != null) return Ok(Error(payError));
                var due = Math.Round((decimal)order.paying_amount!.Value, 2, MidpointRounding.AwayFromZero);

                var latest = await db.restaurantSelfPaySession.AsNoTracking().Where(x => x.order_id == order.id)
                    .OrderByDescending(x => x.id).FirstOrDefaultAsync();
                // 上一个码记的美团应收可能是加菜之前的。照抄的话，别人在自助收款页点开这桌时会以为金额又变了，把新码误停
                var mtNo = latest == null ? null : MatchedMeituanOrderNo(latest);
                decimal? mtReceivable = mtNo == null ? null : await db.meituanOrder.AsNoTracking().Where(m => m.order_no == mtNo)
                    .Select(m => (decimal?)m.receivable).FirstOrDefaultAsync();
                var active = await db.restaurantSelfPaySession.AsTracking().Where(x => x.order_id == order.id && !x.stopped).OrderByDescending(x => x.id).ToListAsync();
                foreach (var old in active.Where(x => !StillGood(x, due, mtReceivable, payFor, null))) old.stopped = true;
                var pending = await db.orderPayment.AsNoTracking().Where(p => p.order_id == order.id && p.valid == 1 && p.status == "待支付").Select(p => p.id).ToListAsync();
                // 不是从仍有效的码付的支付单（店员结算页旧流程、已作废的码）先取消；其余的等有人真的付款时再作废
                if (pending.Any(id => !active.Any(x => !x.stopped && x.payment_id == id))
                    && !await orders.InvalidatePendingOrderPayments(order, staff.id, "餐饮订单重新出收款码"))
                    return Ok(Error("原收款未能取消，请先核查支付状态"));
                await db.SaveChangesAsync();
                // 来回切换微信、支付宝时，没扫过的码还用原来那个
                var reusable = staffPay ? null : active.FirstOrDefault(x => !x.stopped && !IsStaffPay(x) && x.scan_date == null && x.staff_id == staff.id && IsCollect(x) && PayChannel(x) == channel);
                if (reusable != null) return Ok(OkData(await View(reusable, false)));

                // 沿用上一个码里记的美团单号、桌号和优惠，美团匹配和同步都要用
                JsonObject node;
                if (latest != null && IndependentTables(latest)) node = JsonNode.Parse(latest.tables_json!)!.AsObject();
                else
                {
                    var tableNos = await db.restaurantOrder.AsNoTracking().Where(r => r.order_id == order.id && !r.deleted)
                        .OrderByDescending(r => r.is_original).ThenBy(r => r.id).Select(r => r.table_no).ToListAsync();
                    node = new JsonObject { ["version"] = 2, ["allocationMode"] = "first", ["tables"] = JsonSerializer.SerializeToNode(
                        tableNos.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Select(t => new TableInput { tableNo = t!.Trim() })) };
                }
                node["isTest"] = order.is_test == 1;
                node["preCreatedOrder"] = true;
                node["collectDue"] = due;
                node.Remove("payForPhone"); node.Remove("payForMemberId"); node.Remove("staffPay");
                // 「他人代付」只管这一笔：换码时沿用，已经付成的（收剩下的钱）重新勾
                if (staffPay || (latest?.payment_id != null && await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == latest.payment_id && p.status == "支付成功")))
                    node.Remove("proxyPay");
                if (staffPay) node["staffPay"] = true;
                if (mtReceivable is decimal mt) node["mtReceivable"] = Math.Round(mt, 2); else node.Remove("mtReceivable");
                var token = Guid.NewGuid().ToString("N").Substring(0, 31);
                var session = new RestaurantSelfPaySession { code = (channel == "alipay" ? "rs_a" : "rs_v") + token, staff_id = staff.id,
                    order_id = order.id, tables_json = AttachPayFor(node.ToJsonString(), payFor), bill_amount = latest?.bill_amount,
                    create_date = DateTime.Now, expire_date = DateTime.Now.AddYears(10) };
                db.restaurantSelfPaySession.Add(session);
                await db.SaveChangesAsync();
                return Ok(OkData(await View(session, false)));
            });
        }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }

    // 店员把二维码发给不在现场的顾客：手填金额的码平时 2 分钟没人扫就失效，分享时延长到 24 小时。
    // 已经建好订单的码（匹配了美团单、订单详情出的）本来就不过期，原样返回。
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Share([FromBody] ShareBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null) return Ok(Error(SessionMissing));
            if (!await IsLiveForOrderAsync(s)) return Ok(Error("二维码已失效，请重新生成后再分享"));
            var until = DateTime.Now.AddHours(ShareHours);
            if (s.expire_date < until)
            {
                s.expire_date = until;
                await db.SaveChangesAsync();
            }
            return Ok(OkData(await View(s, false)));
        });
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Scan([FromBody] ScanBody body, string sessionKey)
    {
        var found = await FindCode(body?.code ?? "");
        bool alipay = IsAlipayCode(found?.code);
        var customer = await CustomerSession(sessionKey, alipay);
        var error = await CustomerErrorAsync(found, customer, alipay);
        if (error != null) return Ok(Error(error));
        bool staffUsesParallel = IsParallelCode(found!.code);
        if (staffUsesParallel != (body?.flowVersion >= 2))
            return Ok(Error("双方小程序版本不一致，请更新后重新扫码"));
        return await RestaurantSelfPaySessionLock.Run(db, found!.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
            var e = await CustomerErrorAsync(s, customer, alipay);
            if (e != null) return Ok(Error(e));
            // 前一个打开的人还没提交，直接换成现在的人；提交过的等现在的人也提交时再换，光打开看看不影响别人付款
            if (s.open_id != null && s.open_id != CustomerIdentity(customer, alipay) && s.submission_json == null)
                await HandOverAsync(s, customer!);
            if (s.open_id == null)
            {
                s.open_id = CustomerIdentity(customer, alipay);
                s.scan_date = DateTime.Now;
                if (alipay)
                {
                    var matched = await AlipayMemberFor(customer, customer!.member_id);
                    s.member_id = matched?.id;
                    if (matched != null && customer.member_id != matched.id)
                    {
                        customer.member_id = matched.id;
                        db.miniSession.Entry(customer).State = EntityState.Modified;
                    }
                }
                else
                {
                    s.member_id = customer!.member_id;
                }
                await db.SaveChangesAsync();
            }
            return Ok(OkData(await View(s, true)));
        });
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> CustomerStatus(string code, string sessionKey)
    {
        var s = await FindCode(code);
        bool alipay = IsAlipayCode(s?.code);
        var customer = await CustomerSession(sessionKey, alipay);
        var id = CustomerIdentity(customer, alipay);
        if (customer == null || s?.open_id == null || (s.open_id != id && !await CanHandOverAsync(s, alipay)
            // 直接用前一个人的付款单付的（代付），付完要能看到结果
            && !await db.orderPayment.AsNoTracking().AnyAsync(p => p.id == s.payment_id && p.open_id == id))) return Ok(Error("请重新扫码"));
        return Ok(OkData(await View(s!, true)));
    }

    // 店员屏幕上的码没人付，但顾客用同一单的另一个码付了（或正在付），返回那个码；没有返回 null
    private async Task<RestaurantSelfPaySession?> PaidThroughAsync(RestaurantSelfPaySession s)
    {
        if (s.order_id == null || !IsPreCreatedOrderSession(s) || IsFree(s)) return null;
        var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == s.order_id && p.valid == 1).ToListAsync();
        if (payments.Any(p => p.id == s.payment_id)) return null;
        var ids = payments.Where(p => p.status == "支付成功" ? p.paid_date >= s.create_date : p.status == "待支付" && !s.stopped)
            .Select(p => (int?)p.id).ToList();
        return ids.Count == 0 ? null : await db.restaurantSelfPaySession.AsNoTracking()
            .Where(x => x.order_id == s.order_id && x.id != s.id && ids.Contains(x.payment_id)).OrderByDescending(x => x.payment_id).FirstOrDefaultAsync();
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> StaffStatus(int id, string sessionKey)
    {
        var staff = await StaffFor(sessionKey); var s = await db.restaurantSelfPaySession.AsNoTracking().FirstOrDefaultAsync(x => x.id == id);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        if (s == null) return Ok(Error(SessionMissing));
        var shown = s;
        s = await PaidThroughAsync(s) ?? s;
        if (IndependentSubmission(s) && s.tables_json != null && (s.payment_id != null || IsFree(s)) && !await TablesApplied(s))
        {
            try
            {
                await RestaurantSelfPaySessionLock.Run(db, s.id, async () => {
                    var current = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == s.id);
                    await ApplySelection(current);
                    return true;
                });
                s = await db.restaurantSelfPaySession.AsNoTracking().SingleAsync(x => x.id == s.id);
            }
            catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款桌号关联失败：" + ex.Message); }
        }
        if ((s.payment_id != null || IsFree(s)) && s.order_id != null && MatchedMeituanOrderNo(s) != null)
        {
            try
            {
                await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(s.order_id.Value, new MeituanCollectorTriggerClient());
            }
            catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message); }
        }
        return Ok(OkData(await View(s, false, shown)));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> SelectTables([FromBody] TablesBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null) return Ok(Error(SessionMissing));
            if (IsCollect(s)) return Ok(Error("请在订单详情里修改桌号"));
            if ((!await IsLiveForOrderAsync(s) && s.order_id == null) || s.scan_date == null) return Ok(Error("扫码已失效"));
            var (tables, tableError) = CleanTables(body.tables);
            if (tableError != null) return Ok(Error(tableError));
            if (!body.independent)
            {
                if (s.submission_json != null || IndependentTables(s)) return Ok(Error("顾客已确认金额，不能修改桌号"));
                var legacy = JsonSerializer.Serialize(tables);
                if (s.tables_json != null && s.tables_json != legacy) return Ok(Error("桌号已确认，不能修改"));
                s.tables_json = legacy;
            }
            else
            {
                if (s.submission_json != null && !IndependentSubmission(s)) return Ok(Error("此收款使用旧版流程，请联系店员处理"));
                var (selection, modeError) = IndependentSelection(tables, body.allocationMode);
                if (modeError != null) return Ok(Error(modeError));
                if (ChosenTest(s) is bool chosenTest)
                {
                    var node = JsonNode.Parse(selection)!.AsObject(); node["isTest"] = chosenTest; selection = node.ToJsonString();
                }
                if (MatchedMeituanOrderNo(s) is string mtNo)
                {
                    var oldFirst = Tables(s).FirstOrDefault()?.tableNo;
                    var normOld = MeituanOrderSyncService.NormalizeTableNo(oldFirst);
                    if (!string.IsNullOrEmpty(normOld) && tables.Any(t => MeituanOrderSyncService.NormalizeTableNo(t.tableNo) == normOld))
                        selection = AttachMeituanOrderNo(selection!, mtNo);
                }
                var existingDiscounts = ExtractDiscounts(s.tables_json);
                if (existingDiscounts.Count > 0)
                    selection = AttachDiscounts(selection!, existingDiscounts);
                selection = AttachPayFor(selection!, PayForPhone(s), PayForMemberId(s));
                if (await TablesApplied(s) && s.tables_json != selection) return Ok(Error("桌号已记入订单，不能重复修改"));
                s.tables_json = selection;
            }
            await db.SaveChangesAsync();
            if (body.independent) await ApplySelection(s);
            return Ok(OkData(await View(s, false)));
        });
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> SetTestOrder([FromBody] TestBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null) return Ok(Error(SessionMissing));
            if (!IsParallelCode(s.code) || (s.tables_json != null && !IndependentTables(s))) return Ok(Error("此收款使用旧版流程"));
            if ((!await IsLiveForOrderAsync(s) && s.order_id == null) || s.scan_date == null) return Ok(Error("扫码已失效"));
            async Task<bool> Save()
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                if (s.order_id != null)
                {
                    var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == s.order_id && o.valid == 1
                        && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource && (IsPreCreatedOrderSession(s) || o.source_order_no == s.code));
                    if (order == null) throw new InvalidOperationException("订单状态已变化，请核查订单");
                    var next = body.isTest ? 1 : 0;
                    if (order.is_test != next)
                    {
                        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "is_test", order.id, "餐饮自助收款测试订单设置",
                            null, s.staff_id, order.is_test.ToString(), next.ToString(), null));
                        order.is_test = next;
                    }
                }
                var node = s.tables_json == null ? new JsonObject { ["version"] = 2, ["tables"] = new JsonArray() } : JsonNode.Parse(s.tables_json)!.AsObject();
                node["isTest"] = body.isTest;
                s.tables_json = node.ToJsonString();
                await db.SaveChangesAsync(); await tx.CommitAsync(); return true;
            }
            try
            {
                if (s.order_id != null) await RentAppendOrderLock.Run(db, s.order_id.Value, Save); else await Save();
                return Ok(OkData(await View(s, false)));
            }
            catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
        });
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> VerifyPhone([FromBody] PhoneBody body, string sessionKey)
    {
        var found = await FindCode(body?.code ?? "");
        bool alipay = IsAlipayCode(found?.code);
        var customer = await CustomerSession(sessionKey, alipay);
        var error = await CustomerErrorAsync(found, customer, alipay);
        if (error != null || found?.open_id == null) return Ok(Error(error ?? "请重新扫码"));
        return await RestaurantSelfPaySessionLock.Run(db, found.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
            var e = await CustomerErrorAsync(s, customer, alipay); if (e != null) return Ok(Error(e));
            if (s.submission_json != null) return Ok(Error("订单已提交"));
            if (s.open_id != CustomerIdentity(customer, alipay)) await HandOverAsync(s, customer!);
            string phone;
            if (alipay)
            {
                try
                {
                    var decrypt = AlipayPhoneDecryptor ?? (raw => AlipayPhoneDecryptHelper.Decrypt(raw, AliController.ALIPAY_MINI_APP_ID));
                    phone = decrypt(body.encData);
                }
                catch { return Ok(Error("手机号验证失败，请重试或跳过")); }
                if (string.IsNullOrWhiteSpace(phone) || phone.Trim().Length <= 6) return Ok(Error("手机号验证失败，请重试或跳过"));
                phone = phone.Trim();
                await WithMemberLock(customer!, true, async () => {
                    customer!.cell = phone;
                    var existingAli = await AlipayMemberFor(customer, s.member_id);
                    var memberHelper = new MemberController(db, config);
                    var phoneOwner = await memberHelper.GetWholeMemberByNum(phone, MemberSocialAccount.TYPE_CELL);
                    if (phoneOwner != null && (phoneOwner.valid != 1 || phoneOwner.merge_id != null)) phoneOwner = null;
                    int memberId;
                    if (existingAli != null)
                    {
                        memberId = existingAli.id;
                        if (string.IsNullOrWhiteSpace(existingAli.cell) && phoneOwner == null)
                            await memberHelper.BindMemberMainCellNum(existingAli.id, phone, "餐饮自助支付", null);
                    }
                    else if (phoneOwner != null)
                    {
                        memberId = phoneOwner.id;
                    }
                    else
                    {
                        var created = new Member { real_name = "", gender = "", source = "餐饮自助支付", valid = 1 };
                        await db.member.AddAsync(created);
                        await db.SaveChangesAsync();
                        await db.memberSocialAccount.AddAsync(new MemberSocialAccount
                        {
                            id = 0, member_id = created.id, type = MemberSocialAccount.TYPE_CELL, num = phone, valid = 1
                        });
                        memberId = created.id;
                    }
                    await EnsureAlipayMsa(memberId, customer.alipay_openid!);
                    if (!string.IsNullOrWhiteSpace(customer.alipay_payerid) && customer.alipay_payerid.Trim() != customer.alipay_openid!.Trim())
                        await EnsureAlipayMsa(memberId, customer.alipay_payerid!);
                    customer.member_id = memberId;
                    db.miniSession.Entry(customer).State = EntityState.Modified;
                    s.member_id = memberId;
                    await db.SaveChangesAsync();
                    return memberId;
                });
                return Ok(OkData(await View(s, true)));
            }
            try { phone = WechatPhoneHelper.Decrypt(body.encData, body.iv, customer!.session_key); }
            catch { return Ok(Error("手机号验证失败，请重试或跳过")); }
            if (string.IsNullOrWhiteSpace(phone)) return Ok(Error("手机号验证失败，请重试或跳过"));
            var id = await WithMemberLock(customer!, false, async () => {
                var memberId = await new PaymentIdentityController(db, config).ResolveMemberByVerifiedPhone(phone, customer!.wechat_openid.Trim(), "wechat", customer.wechat_unionid, "餐饮自助支付", customer.member_id);
                if (memberId == null) throw new InvalidOperationException("会员信息处理失败，请重试");
                customer.member_id = memberId; db.miniSession.Entry(customer).State = EntityState.Modified;
                s.member_id = memberId; await db.SaveChangesAsync(); return memberId.Value;
            });
            return Ok(OkData(await View(s, true)));
        });
    }

    public class MarkOrderOnAccountBody { public int orderId { get; set; } public string? onAccountName { get; set; } public string? memo { get; set; } public string? phone { get; set; } }

    // 订单详情页把未收款的餐饮单转挂账（收款页走下面的 MarkOnAccount）
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> MarkOrderOnAccount([FromBody] MarkOrderOnAccountBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        try { return Ok(OkData(await MarkOrderOnAccountCore(body.orderId, body.onAccountName, body.memo, staff.id, "餐饮订单详情转挂账", body.phone))); }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }

    private async Task<object> MarkOrderOnAccountCore(int orderId, string? onAccountName, string? memo, int staffId, string scene, string? phone)
    {
        // 新版小程序必须带顾客姓名和电话；旧版不带 phone，照旧
        var contact = CheckOnAccountContact(onAccountName, phone);
        int? memberId = null;
        if (contact != null)
        {
            if (!await db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1 && o.closed == 0 && o.type == "餐饮"))
                throw new InvalidOperationException("订单不存在或已关闭");
            memberId = await PayForMemberService.EnsureAsync(db, contact, "餐饮挂账");
        }
        await SettlePaidWepayAsync(orderId);
        return await RentAppendOrderLock.Run(db, orderId, async () => {
            var order = await db.order.AsTracking().Include(o => o.discounts).FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1);
            if (order == null || order.closed == 1 || order.type != "餐饮") throw new InvalidOperationException("订单不存在或已关闭");
            if ((order.pay_option ?? "").Trim() == "挂账") throw new InvalidOperationException("订单已是挂账");
            if (await db.orderPayment.AnyAsync(p => p.order_id == orderId && p.valid == 1 && p.status == "支付成功"))
                throw new InvalidOperationException("订单已支付，不能转为挂账");
            if (!await new OrderController(db, config, http).InvalidatePendingOrderPayments(order, staffId, scene))
                throw new InvalidOperationException("原收款未能取消，请先核查支付状态");
            var prevPayOption = order.pay_option;
            var due = Math.Round((decimal)order.totalCharge, 2, MidpointRounding.AwayFromZero);
            order.pay_option = "挂账";
            order.dealed = 0;
            order.paying_amount = (double)due;
            order.source_order_no = "oa_selfpay:" + order.id;
            order.update_date = DateTime.Now;
            if (contact != null)
            {
                // 挂账归这位顾客：姓名电话记在订单上，以后还款、核对都按他
                if (order.member_id != memberId) order.wechat_unverified = false;
                order.member_id = memberId;
                order.contact_name = onAccountName!.Trim();
                order.contact_num = contact;
            }
            var nameTrimmed = string.IsNullOrWhiteSpace(onAccountName) ? null : onAccountName.Trim();
            var memoTrimmed = string.IsNullOrWhiteSpace(memo) ? null : memo.Trim();
            var lines = await db.restaurantOrder.AsTracking().Where(r => r.order_id == orderId && !r.deleted).ToListAsync();
            foreach (var line in lines)
            {
                line.is_on_account = true;
                if (nameTrimmed != null) line.on_account_name = nameTrimmed;
                if (string.IsNullOrEmpty(line.on_account_confirm_status)) line.on_account_confirm_status = "unconfirmed";
                if (memoTrimmed != null) line.memo = string.IsNullOrWhiteSpace(line.memo) ? memoTrimmed : (line.memo + "；" + memoTrimmed);
            }
            var sessions = await db.restaurantSelfPaySession.AsTracking().Where(x => x.order_id == orderId && !x.stopped).ToListAsync();
            foreach (var sess in sessions) sess.stopped = true;
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "pay_option", order.id, scene,
                order.member_id, staffId, prevPayOption, "挂账", memoTrimmed));
            await db.SaveChangesAsync();
            if (contact != null) await new OrderController(db, config, http).SupplementMemberProfileFromOrder(order);
            return new { orderId = order.id, orderCode = order.code ?? "" };
        });
    }

    private static string? CheckOnAccountContact(string? name, string? phone)
    {
        if (phone == null) return null;
        var length = (name ?? "").Trim().Length;
        if (length == 0) throw new InvalidOperationException("请填写顾客姓名");
        if (length > 50) throw new InvalidOperationException("顾客姓名太长");
        return PayForMemberService.NormalizePhone(phone) ?? throw new InvalidOperationException("请填写顾客手机号");
    }

    // 手填金额的码平时要等顾客付款才建订单；店员当场收款、挂账时先按应付金额建好。调用时已持有这个码的锁。返回错误提示，成功返回 null
    private async Task<string?> EnsureSessionOrderAsync(RestaurantSelfPaySession s)
    {
        if (s.order_id == null)
        {
            var tables = Tables(s);
            if (tables.Length == 0 || s.bill_amount == null) return "请先确认桌号和账单金额";
            var req = new RestaurantOrderRequest
            {
                requestId = LineId(s.code, 0).ToString(),
                tableNo = tables[0].tableNo,
                amount = s.bill_amount.Value,
                isTest = TestOrder(s)
            };
            var created = await new RestaurantOrderService(db).CreateAsync(req, s.staff_id, TestOrder(s));
            created.source_order_no = s.code;
            created.dealed = 0;
            created.paying_amount = (double)s.bill_amount.Value;
            s.order_id = created.id;
            await db.SaveChangesAsync();
            var preDiscounts = ExtractDiscounts(s.tables_json);
            if (preDiscounts.Count > 0)
            {
                await new RestaurantDiscountService(db).ApplyMiniSelfPayDiscountsAsync(created.id, s.bill_amount.Value, preDiscounts, s.staff_id);
            }
        }
        return null;
    }

    private static string? AmountError(decimal amount) => amount <= 0 || amount > 10000000m || decimal.Round(amount, 2) != amount ? "请填写正确的金额" : null;

    // 店员当场收款前：找到订单（手填金额的码先建单），核对应付没变。返回订单号或错误提示
    private async Task<(int orderId, string? error)> PrepareCollectAsync(CollectBody body)
    {
        if (AmountError(body.amount) is string amountError) return (0, amountError);
        var orderId = body.orderId;
        if (orderId == 0)
        {
            var (id, error) = await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
                var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
                if (s == null) return (0, SessionMissing);
                if (s.order_id == null && body.due != null && s.bill_amount != body.due) return (0, "应付金额有变化，请核对后重试");
                return await EnsureSessionOrderAsync(s) is string e ? (0, e) : (s.order_id!.Value, (string?)null);
            });
            if (error != null) return (0, error);
            orderId = id;
            // 刚建的订单还留在这个连接的跟踪里，后面收款要重新读
            db.ChangeTracker.Clear();
        }
        var order = await new OrderController(db, config, http).GetOrder(orderId);
        if (order == null || order.valid != 1 || order.closed == 1 || order.type?.Trim() != "餐饮" || order.order_source != RestaurantOrder.OrderSource)
            return (0, "订单不存在或已关闭");
        return (orderId, null);
    }

    // 测试时替换，不真的去问微信
    internal Func<OrderPayment, Task<string?>>? WepayPaidQuery { get; set; }

    // 上一笔微信其实付成了、只是通知没到：再收款之前先问微信，付成的补记上，免得取消不掉或重复收。返回补记的金额
    private async Task<decimal> SettlePaidWepayAsync(int orderId)
    {
        var pending = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.valid == 1 && p.status == "待支付"
            && p.pay_method == "微信支付" && p.prepay_id != null && p.out_trade_no != null
            && db.order.Any(o => o.id == orderId && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource)).ToListAsync();
        decimal settled = 0;
        foreach (var payment in pending)
        {
            string? transId;
            try { transId = await (WepayPaidQuery ?? new TenpayController(db, config, http).QueryPaidTransactionAsync)(payment); }
            catch (Exception ex) { Console.Error.WriteLine($"向微信核实付款失败 paymentId={payment.id}: {ex.Message}"); continue; }
            if (transId == null) continue;
            var now = DateTime.Now;
            // 通知可能同时到，只有把待支付改成功的那一边往下登记
            if (await db.orderPayment.Where(p => p.id == payment.id && p.valid == 1 && p.status == "待支付").ExecuteUpdateAsync(x => x
                .SetProperty(p => p.status, "支付成功").SetProperty(p => p.wepay_trans_id, transId)
                .SetProperty(p => p.paid_date, now).SetProperty(p => p.update_date, now)) == 1)
            {
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("order_payment", "status", payment.id, "向微信核实已支付", null, null, "待支付", "支付成功", null));
                await db.SaveChangesAsync();
                await new OrderController(db, config, http).DealSuccessPaidOrder(orderId, payment.id);
            }
            settled += (decimal)payment.amount;
        }
        db.ChangeTracker.Clear();
        return settled;
    }
    // 补记了上一笔，这次就不再收；页面提示后按最新的应付接着收
    private async Task<object> SettledView(int orderId, decimal settled)
    {
        var order = await db.order.AsNoTracking().SingleAsync(o => o.id == orderId);
        return new { orderId, settled, orderCode = order.code ?? "", remaining = Math.Round((decimal)(order.paying_amount ?? 0), 2) };
    }

    private static readonly string[] CounterMethods = { "现金", "京东收银" };

    // 现金、京东收银：店员填金额点确认就算收到。可以少收（剩下的继续待付），多收的算预付余额
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Collect([FromBody] CollectBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        var method = (body?.payMethod ?? "").Trim();
        if (!CounterMethods.Contains(method)) return Ok(Error("支付方式无效"));
        try
        {
            var (orderId, error) = await PrepareCollectAsync(body!);
            if (error != null) return Ok(Error(error));
            if (await SettlePaidWepayAsync(orderId) is var settled and > 0) return Ok(OkData(await SettledView(orderId, settled)));
            var paidError = await new OrderController(db, config, http).CollectRestaurantAtCounterAsync(orderId, method, body!.amount, body.due, sessionKey);
            if (paidError != null) return Ok(Error(paidError));
            // 应付变了，之前出的码都不能再收
            await db.restaurantSelfPaySession.Where(x => x.order_id == orderId && !x.stopped).ExecuteUpdateAsync(x => x.SetProperty(y => y.stopped, true));
            try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(orderId, new MeituanCollectorTriggerClient()); }
            catch (Exception ex) { Console.Error.WriteLine("餐饮店员收款固化美团订单匹配失败：" + ex.Message); }
            var order = await db.order.AsNoTracking().SingleAsync(o => o.id == orderId);
            return Ok(OkData(new { orderId, orderCode = order.code ?? "", remaining = Math.Round((decimal)(order.paying_amount ?? 0), 2) }));
        }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }

    // 店员代付：店员在自己手机上填金额，直接拉起微信支付。这里建好付款单，小程序接着调 Order/WechatPayByOrderPayment。
    // 填了顾客手机号，付款成功后订单归他；没填的订单会员不变，不会归到付款的店员名下
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> StaffPay([FromBody] CollectBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        try
        {
            var phone = PayForMemberService.NormalizePhone(body?.phone);
            if (await CustomerSession(sessionKey, false) == null) return Ok(Error("登录信息失效，请重新登录"));
            var (orderId, error) = await PrepareCollectAsync(body!);
            if (error != null) return Ok(Error(error));
            if (await SettlePaidWepayAsync(orderId) is var settled and > 0) return Ok(OkData(await SettledView(orderId, settled)));
            var issued = await CreateForOrderCore(new OrderCodeBody { orderId = orderId, payForPhone = phone }, staff, true);
            if (Unwrap(issued) is { code: not 0 } failed) return Ok(failed);
            var s = await db.restaurantSelfPaySession.AsNoTracking().Where(x => x.order_id == orderId && x.staff_id == staff.id).OrderByDescending(x => x.id).FirstAsync();
            if (body!.due != null && CollectDue(s) != body.due)
            {
                await StopSessionAsync(s.id);
                return Ok(Error("应付金额有变化，请核对后重试"));
            }
            var scanned = await Scan(new ScanBody { code = s.code, flowVersion = 2 }, sessionKey);
            if (Unwrap(scanned) is { code: not 0 } scanFailed) return Ok(scanFailed);
            var submitted = await Submit(new SubmitBody { code = s.code, totalAmount = body.amount }, sessionKey);
            if (Unwrap(submitted) is { code: not 0 } submitFailed) return Ok(submitFailed);
            s = await db.restaurantSelfPaySession.AsNoTracking().SingleAsync(x => x.id == s.id);
            return Ok(OkData(new { orderId, sessionId = s.id, paymentId = s.payment_id }));
        }
        catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }
    private static ApiResult<object?> Unwrap(ActionResult<ApiResult<object?>> result) => (ApiResult<object?>)((ObjectResult)result.Result!).Value!;

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> MarkOnAccount([FromBody] MarkOnAccountBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null) return Ok(Error(SessionMissing));
            try { CheckOnAccountContact(body.onAccountName, body.phone); }
            catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
            if (await EnsureSessionOrderAsync(s) is string orderError) return Ok(Error(orderError));
            var orderId = s.order_id!.Value;
            try
            {
                var result = await MarkOrderOnAccountCore(orderId, body.onAccountName, body.memo, staff.id, "餐饮自助收款转挂账", body.phone);
                if (MatchedMeituanOrderNo(s) != null)
                {
                    try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(orderId, null, allowUnpaid: true); }
                    catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款转挂账固化美团匹配失败：" + ex.Message); }
                }
                return Ok(OkData(result));
            }
            catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
        });
    }

    // 本单 0 元（不是招待）：顾客扫码后由店员确认。记下顾客身份（他名下的券可以在订单里核销），
    // 不建付款记录，订单当场生效。
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Free([FromBody] FreeBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        try {
            return await RestaurantSelfPaySessionLock.Run(db, body.id, async () => {
                var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
                if (s == null) return Ok(Error(SessionMissing));
                if (!IsFree(s))
                {
                    if (s.payment_id != null || s.order_id != null || (s.submission_json != null && Total(s) != 0m))
                        return Ok(Error("顾客已提交付款金额，不能改为 0 元"));
                    if (!await IsLiveForOrderAsync(s) || s.scan_date == null || s.open_id == null) return Ok(Error("请顾客先扫码；二维码过期请重新出码"));
                    var tables = Tables(s);
                    if (!IsParallelCode(s.code) || !IndependentTables(s) || tables.Length == 0)
                        return Ok(Error("请先确认桌号"));
                    if (tables.Any(t => t.amount > 0)) return Ok(Error("0 元单的各桌金额须为 0"));
                    bool alipay = IsAlipayCode(s.code);
                    var customer = alipay
                        ? await db.miniSession.AsNoTracking()
                            .Where(m => m.session_type == "alipay_payerid" && (m.alipay_openid == s.open_id || m.alipay_payerid == s.open_id))
                            .OrderByDescending(m => m.create_date).FirstOrDefaultAsync()
                        : await db.miniSession.AsNoTracking()
                            .Where(m => m.wechat_openid == s.open_id && m.session_type == "wechat_mini_openid")
                            .OrderByDescending(m => m.create_date).FirstOrDefaultAsync();
                    if (customer == null) return Ok(Error("顾客登录信息失效，请顾客重新扫码"));
                    customer.member_id ??= s.member_id;
                    int? memberId = alipay
                        ? (await AlipayMemberFor(customer, s.member_id))?.id
                        : await EnsureMember(customer);
                    var orderMemberId = PayForPhone(s) is string payFor ? await PayForMemberService.EnsureAsync(db, payFor, "餐饮店员代付") : memberId;
                    Models.Order order;
                    if (s.order_id != null && s.payment_id == null && IsPreCreatedOrderSession(s))
                    {
                        order = await db.order.AsTracking().SingleAsync(o => o.id == s.order_id.Value);
                        order.member_id ??= orderMemberId;
                        order.source_order_no = s.code;
                        order.dealed = 1;
                        order.paying_amount = 0;
                        order.update_date = DateTime.Now;
                        var primaryLine = await db.restaurantOrder.AsTracking()
                            .Where(r => r.order_id == order.id && !r.deleted)
                            .OrderByDescending(r => r.is_original).ThenBy(r => r.id).FirstOrDefaultAsync();
                        if (primaryLine != null) primaryLine.amount = 0m;
                    }
                    else
                    {
                        var request = new RestaurantOrderRequest { requestId = LineId(s.code, 0).ToString(),
                            tableNo = PlaceholderTable, amount = 0m, memberId = orderMemberId, isTest = TestOrder(s) };
                        order = await new RestaurantOrderService(db).CreateAsync(request, s.staff_id, TestOrder(s));
                        order.source_order_no = s.code;
                        db.order.Entry(order).Property(x => x.source_order_no).IsModified = true;
                    }
                    s.member_id = memberId; s.order_id = order.id;
                    s.submission_json = JsonSerializer.Serialize(new { total = 0m });
                    db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", FreeLogField, order.id, "餐饮自助收款 0 元确认",
                        memberId, staff.id, null, "0.00", null));
                    await db.SaveChangesAsync();
                }
                try { await ApplySelection(s); } catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款桌号关联失败：" + ex.Message); }
                if (s.order_id != null)
                {
                    var selfPayDiscounts = IsPreCreatedOrderSession(s) ? new List<SelfPayDiscountItem>() : ExtractDiscounts(s.tables_json);
                    if (selfPayDiscounts.Count > 0)
                    {
                        await new RestaurantDiscountService(db).ApplyMiniSelfPayDiscountsAsync(s.order_id.Value, 0m, selfPayDiscounts, s.staff_id);
                    }
                }
                if (s.order_id != null && !TestOrder(s) && MatchedMeituanOrderNo(s) != null)
                {
                    try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(s.order_id.Value, new MeituanCollectorTriggerClient()); }
                    catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message); }
                }
                return Ok(OkData(await View(s, false)));
            });
        } catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }

    private static Guid LineId(string code, int index)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code + ":" + index));
        return new Guid(hash.AsSpan(0, 16));
    }
    // Called with the independent session lock held. Preserve the order total and payment;
    // only replace the placeholder after the per-table amounts add up to that total.
    private async Task ApplySelection(RestaurantSelfPaySession s)
    {
        if (IsCollect(s)) return;
        var total = Total(s);
        var tables = Tables(s);
        if (s.order_id == null || total == null || (s.payment_id == null && total != 0m) || tables.Length == 0
            || AllocationError(tables, total) != null || await TablesApplied(s)) return;
        var orderId = s.order_id.Value;
        await RentAppendOrderLock.Run(db, orderId, async () => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            if (await TablesApplied(s)) { await tx.CommitAsync(); return true; }
            var order = await db.order.AsNoTracking().Include(o => o.discounts).SingleOrDefaultAsync(o => o.id == orderId && o.valid == 1
                && o.closed == 0 && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource && o.source_order_no == s.code);
            if (order == null || decimal.Round((decimal)order.totalCharge, 2) != total.Value)
                throw new InvalidOperationException("订单状态或金额已变化，请核查订单");
            var lines = await db.restaurantOrder.AsTracking().Where(x => x.order_id == orderId && !x.deleted).ToListAsync();
            var first = lines.SingleOrDefault(x => x.is_original);
            if (lines.Count != 1 || first == null || first.table_no != PlaceholderTable || first.amount != total.Value)
                throw new InvalidOperationException("订单明细已变化，请核查订单");
            first.table_no = tables[0].tableNo;
            first.amount = tables[0].amount ?? total.Value;
            for (int i = 1; i < tables.Length; i++)
                db.restaurantOrder.Add(new RestaurantOrder { order_id = orderId, is_original = false, table_no = tables[i].tableNo,
                    amount = tables[i].amount, discount_amount = 0, entertain = false, memo = "", staff_id = s.staff_id,
                    checkout_time = first.checkout_time, request_id = LineId(s.code, i).ToString(), create_date = DateTime.Now });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", AllocationLogField, orderId, "餐饮自助收款桌号确认",
                null, s.staff_id, null, $"{tables.Length}桌，合计{total.Value:0.00}", null));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        });
    }
    private async Task EnsureAlipayMsa(int memberId, string num)
    {
        var trimmed = num.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        var existing = await db.memberSocialAccount
            .Where(m => m.member_id == memberId && m.type.Trim() == MemberSocialAccount.TYPE_ALIPAY_PAYERID && m.num.Trim() == trimmed)
            .FirstOrDefaultAsync();
        if (existing != null)
        {
            if (existing.valid != 1)
            {
                existing.valid = 1;
                existing.update_date = DateTime.Now;
                db.memberSocialAccount.Entry(existing).State = EntityState.Modified;
            }
            return;
        }
        await db.memberSocialAccount.AddAsync(new MemberSocialAccount
        {
            id = 0, member_id = memberId, type = MemberSocialAccount.TYPE_ALIPAY_PAYERID, num = trimmed, valid = 1
        });
    }
    private async Task<T> WithMemberLock<T>(MiniSession customer, bool alipay, Func<Task<T>> action)
    {
        await MemberGate.WaitAsync();
        try {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var keyId = (CustomerIdentity(customer, alipay) ?? "").Trim();
            var resource = (alipay ? "restaurant-self-member-ali:" : "restaurant-self-member:") + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyId)));
            if (db.Database.IsSqlServer()) await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
EXEC @r = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=15000;
IF @r < 0 THROW 51010, N'会员操作繁忙，请重试', 1;");
            var result = await action();
            await tx.CommitAsync(); return result;
        } finally { MemberGate.Release(); }
    }
    private Task<int> EnsureMember(MiniSession customer) => WithMemberLock(customer, false, async () => {
        var id = await new PaymentIdentityController(db, config).GetOrCreateWechatMember(customer.wechat_openid.Trim(), customer.wechat_unionid, customer.member_id);
        customer.member_id = id; db.miniSession.Entry(customer).State = EntityState.Modified;
        await db.SaveChangesAsync(); return id;
    });

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Submit([FromBody] SubmitBody body, string sessionKey)
    {
        var found = await FindCode(body?.code ?? "");
        bool alipay = IsAlipayCode(found?.code);
        var customer = await CustomerSession(sessionKey, alipay);
        var error = await CustomerErrorAsync(found, customer, alipay);
        if (error != null || found?.open_id == null) return Ok(Error(error ?? "请重新扫码"));
        try {
            return await RestaurantSelfPaySessionLock.Run(db, found.id, async () => {
                var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
                var e = await CustomerErrorAsync(s, customer, alipay); if (e != null) return Ok(Error(e));
                if (s.open_id != CustomerIdentity(customer, alipay) && await HandOverAsync(s, customer!) is string busy) return Ok(Error(busy));
                bool independent = body.totalAmount != null;
                var tables = Tables(s); var amounts = body.amounts ?? new();
                decimal total;
                string submission;
                bool amountChanged = false;
                bool collect = IsCollect(s);
                // 上次提交的付款单被同一单的另一个码顶掉了，重新提交
                if (await PaymentReplacedAsync(s)) { s.payment_id = null; s.submission_json = null; }
                if (independent)
                {
                    total = body.totalAmount!.Value;
                    if (total <= 0 || total > 10000000m || decimal.Round(total, 2) != total) return Ok(Error("请输入正确的付款金额"));
                    if (s.submission_json != null)
                    {
                        if (IsFree(s) || !IndependentSubmission(s) || s.order_id == null || s.payment_id == null)
                            return Ok(Error("订单金额已确认，请联系店员处理"));
                        amountChanged = Total(s) != total;
                    }
                    submission = JsonSerializer.Serialize(new { total });
                }
                else
                {
                    if (IndependentTables(s) || tables.Length == 0 || amounts.Count != tables.Length || amounts.Any(a => a < 0 || a > 10000000m || decimal.Round(a, 2) != a)
                        || amounts.Sum() <= 0) return Ok(Error("请为每桌填写正确金额，总额须大于零"));
                    total = amounts.Sum(); submission = JsonSerializer.Serialize(amounts);
                    if (s.submission_json != null && s.submission_json != submission) return Ok(Error("订单金额已确认，请联系店员处理"));
                }
                if (s.submission_json == null) { s.submission_json = submission; await db.SaveChangesAsync(); }
                if (independent && amountChanged)
                {
                    var orderId = s.order_id!.Value;
                    var payerOpenId = CustomerIdentity(customer, alipay)!;
                    await RentAppendOrderLock.Run(db, orderId, async () => {
                        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                        var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == orderId && o.valid == 1
                            && o.closed == 0 && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource && (collect || IsPreCreatedOrderSession(s) || o.source_order_no == s.code));
                        if (order == null || order.dealed == 1)
                            throw new InvalidOperationException("订单已支付或状态已变化，请联系店员处理");
                        if (await db.orderPayment.AnyAsync(p => p.order_id == orderId && p.valid == 1 && p.status == "支付成功" && (!collect || p.id == s.payment_id)))
                            throw new InvalidOperationException("订单已支付，不能修改金额");
                        if (!IsPreCreatedOrderSession(s) && await db.discount.AnyAsync(d => d.order_id == orderId && d.valid == 1 && d.sub_biz_type != RestaurantDiscountService.MiniSelfPaySubBizType))
                            throw new InvalidOperationException("订单已有优惠或核销，请联系店员处理");
                        bool closedOld = await new OrderController(db, config, http).InvalidatePendingOrderPayments(order, null, "餐饮自助收款修改金额");
                        if (!closedOld)
                            throw new InvalidOperationException("原支付单关闭失败，请稍后重试或联系店员");
                        if (!IsPreCreatedOrderSession(s))
                        {
                        var prevTotal = (decimal)order.total_amount;
                        var miniSelfPayDiscountSum = Math.Round((decimal)(await db.discount.AsNoTracking()
                            .Where(d => d.order_id == orderId && d.valid == 1 && d.sub_biz_type == RestaurantDiscountService.MiniSelfPaySubBizType)
                            .SumAsync(d => (double?)d.amount) ?? 0.0), 2, MidpointRounding.AwayFromZero);
                        order.total_amount = (double)(total + miniSelfPayDiscountSum);
                        order.paying_amount = (double)total;
                        order.update_date = DateTime.Now;
                        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "total_amount", orderId, "餐饮自助收款修改金额",
                            s.member_id, null, prevTotal.ToString("0.00"), total.ToString("0.00"), null));
                        var lines = await db.restaurantOrder.AsTracking().Where(x => x.order_id == orderId && !x.deleted)
                            .OrderByDescending(x => x.is_original).ThenBy(x => x.id).ToListAsync();
                        if (lines.Count > 0)
                        {
                            lines[0].amount = total;
                            for (int i = 1; i < lines.Count; i++) lines[i].amount = 0m;
                        }
                        }
                        if (!DefaultAllocation(s) && IndependentTables(s) && tables.Length > 1)
                        {
                            var (normJson, _) = IndependentSelection(tables, "first");
                            if (normJson != null)
                            {
                                if (ChosenTest(s) is bool chosenTest)
                                {
                                    var node = JsonNode.Parse(normJson)!.AsObject(); node["isTest"] = chosenTest; normJson = node.ToJsonString();
                                }
                                if (MatchedMeituanOrderNo(s) is string mtNo)
                                    normJson = AttachMeituanOrderNo(normJson, mtNo);
                                var existingDiscounts = ExtractDiscounts(s.tables_json);
                                if (existingDiscounts.Count > 0)
                                    normJson = AttachDiscounts(normJson, existingDiscounts);
                                normJson = AttachPayFor(normJson, PayForPhone(s), PayForMemberId(s));
                                s.tables_json = normJson;
                            }
                        }
                        var newPayment = alipay
                            ? new OrderPayment { order_id = orderId, amount = (double)total, staff_id = s.staff_id,
                                pay_method = "支付宝", member_id = s.member_id, open_id = payerOpenId,
                                open_id_type = "alipay_openid", ali_buyer_id = payerOpenId, create_date = DateTime.Now }
                            : new OrderPayment { order_id = orderId, amount = (double)total, staff_id = s.staff_id,
                                pay_method = "微信支付", mch_id = new TenpayController(db, config, http).GetMchId(order),
                                member_id = s.member_id, open_id = payerOpenId, create_date = DateTime.Now };
                        newPayment.is_proxy_pay = IsProxyMarked(s) || (PayForMemberId(s) is int payForId ? payForId != s.member_id : IsStaffPay(s) || collect && order.member_id != null && order.member_id != s.member_id);
                        if (IsStaffPay(s)) newPayment.is_staff_paid = 1;
                        db.orderPayment.Add(newPayment);
                        await db.SaveChangesAsync();
                        s.payment_id = newPayment.id;
                        s.submission_json = submission;
                        await db.SaveChangesAsync();
                        await tx.CommitAsync();
                        return true;
                    });
                    try { await ApplySelection(s); } catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款桌号关联失败：" + ex.Message); }
                if (s.order_id != null && !TestOrder(s) && MatchedMeituanOrderNo(s) != null)
                {
                    try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(s.order_id.Value, new MeituanCollectorTriggerClient()); }
                    catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message); }
                }
                    return Ok(OkData(await View(s, true)));
                }
                if (independent && s.payment_id != null)
                {
                    try { await ApplySelection(s); } catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款桌号关联失败：" + ex.Message); }
                if (s.order_id != null && !TestOrder(s) && MatchedMeituanOrderNo(s) != null)
                {
                    try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(s.order_id.Value, new MeituanCollectorTriggerClient()); }
                    catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message); }
                }
                    return Ok(OkData(await View(s, true)));
                }
                int? memberId = alipay
                    ? (await AlipayMemberFor(customer, s.member_id))?.id
                    : await EnsureMember(customer!);
                s.member_id = memberId;
                // 店员代付：订单归输入的手机号，付款成功后才写到订单上（OrderController 付款成功处理）
                int? payForMemberId = null;
                if (PayForPhone(s) is string payFor)
                {
                    payForMemberId = await PayForMemberService.EnsureAsync(db, payFor, "餐饮店员代付");
                    s.tables_json = AttachPayFor(s.tables_json!, payFor, payForMemberId);
                }
                await db.SaveChangesAsync();
                Models.Order order;
                bool isPreCreated = s.order_id != null && s.payment_id == null && IsPreCreatedOrderSession(s);
                if (isPreCreated)
                {
                    order = await db.order.AsTracking().Include(o => o.discounts).SingleAsync(o => o.id == s.order_id!.Value);
                    // 会员等付款成功再定：同一单可以有几个码，提交过没付的人不能占住订单；订单已有会员、付款的是别人就算代付，订单仍归原会员
                    if (!collect) order.source_order_no = s.code;
                    // 订单金额跟着美团账单走，顾客填的只是这次付多少：多付是预付，少付还要补收
                    order.update_date = DateTime.Now;
                }
                else
                {
                    var request = new RestaurantOrderRequest { requestId = LineId(s.code, 0).ToString(),
                        tableNo = independent ? PlaceholderTable : tables[0].tableNo, amount = independent ? total : amounts[0], memberId = payForMemberId == null ? memberId : null, isTest = TestOrder(s),
                        additionalLines = independent ? new() : tables.Skip(1).Select((table, i) => new RestaurantAppendRequest { requestId = LineId(s.code, i + 1).ToString(), tableNo = table.tableNo, amount = amounts[i + 1] }).ToList() };
                    order = await new RestaurantOrderService(db).CreateAsync(request, s.staff_id, independent ? TestOrder(s) : null);
                }
                if (s.order_id != null && s.order_id != order.id) return Ok(Error("订单状态异常，请联系店员"));
                s.order_id = order.id;
                if (s.payment_id == null) {
                    // 作废别的码留下的支付单和新建支付单要在同一把订单锁里，否则两位顾客可能各付一次
                    await RentAppendOrderLock.Run(db, order.id, async () => {
                    if (isPreCreated && !await new OrderController(db, config, http).InvalidatePendingOrderPayments(order, null, "餐饮顾客扫码付款"))
                        throw new InvalidOperationException("原支付单关闭失败，请稍后重试或联系店员");
                    if (isPreCreated)
                    {
                        await db.SaveChangesAsync();
                        // 等锁的时候，别的码可能刚付完
                        if (!await IsLiveForOrderAsync(s)) throw new InvalidOperationException("订单已支付或金额有变化，请让店员核对");
                    }
                    await using var paymentTx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                    if (await db.orderPayment.AnyAsync(p => p.order_id == order.id && p.valid == 1 && (!collect || p.status != "支付成功")))
                        throw new InvalidOperationException("订单已有付款记录，请联系店员核查");
                    if (!collect)
                    {
                        order.source_order_no = s.code;
                        db.order.Entry(order).Property(x => x.source_order_no).IsModified = true;
                    }
                    var payerOpenId = CustomerIdentity(customer, alipay)!;
                    var payment = alipay
                        ? new OrderPayment { order_id = order.id, amount = (double)total, staff_id = s.staff_id,
                            pay_method = "支付宝", member_id = memberId, open_id = payerOpenId,
                            open_id_type = "alipay_openid", ali_buyer_id = payerOpenId, create_date = DateTime.Now }
                        : new OrderPayment { order_id = order.id, amount = (double)total, staff_id = s.staff_id,
                            pay_method = "微信支付", mch_id = new TenpayController(db, config, http).GetMchId(order),
                            member_id = memberId, open_id = payerOpenId, create_date = DateTime.Now };
                    payment.is_proxy_pay = IsProxyMarked(s) || (payForMemberId != null ? payForMemberId != memberId : IsStaffPay(s) || collect && order.member_id != null && order.member_id != memberId);
                    if (IsStaffPay(s)) payment.is_staff_paid = 1;
                    db.orderPayment.Add(payment); await db.SaveChangesAsync(); s.payment_id = payment.id;
                    await db.SaveChangesAsync(); await paymentTx.CommitAsync();
                    return true;
                    });
                }
                await db.SaveChangesAsync();
                if (independent)
                    try { await ApplySelection(s); } catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款桌号关联失败：" + ex.Message); }
                var selfPayDiscounts = isPreCreated ? new List<SelfPayDiscountItem>() : ExtractDiscounts(s.tables_json);
                if (selfPayDiscounts.Count > 0)
                {
                    await new RestaurantDiscountService(db).ApplyMiniSelfPayDiscountsAsync(order.id, total, selfPayDiscounts, s.staff_id);
                }
                if (s.order_id != null && !TestOrder(s) && MatchedMeituanOrderNo(s) != null)
                {
                    try { await new MeituanOrderSyncService(db).SolidifyPreMatchedSelfPayAsync(s.order_id.Value, new MeituanCollectorTriggerClient()); }
                    catch (Exception ex) { Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message); }
                }
                return Ok(OkData(await View(s, true)));
            });
        } catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }
}
