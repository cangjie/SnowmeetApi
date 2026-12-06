using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Controllers;

[Route("api/[controller]/[action]")]
[ApiController]
public class RestaurantSelfPayController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http) : ControllerBase
{
    private static readonly SemaphoreSlim MemberGate = new(1, 1);
    private const int ScanMinutes = 2;
    private const int ActiveMinutes = 60;
    public class TableInput { public string tableNo { get; set; } = ""; public decimal? amount { get; set; } }
    public class TablesBody { public int id { get; set; } public List<TableInput>? tables { get; set; } }
    public class PhoneBody { public string code { get; set; } = ""; public string encData { get; set; } = ""; public string iv { get; set; } = ""; }
    public class SubmitBody { public string code { get; set; } = ""; public List<decimal>? amounts { get; set; } }
    public class ScanBody { public string code { get; set; } = ""; }
    private static ApiResult<object?> Error(string message) => new() { code = 1, message = message };
    private static ApiResult<object?> OkData(object? data) => new() { code = 0, message = "", data = data };
    private static bool IsLive(RestaurantSelfPaySession s) => !s.stopped && (s.scan_date.HasValue
        ? DateTime.Now < s.scan_date.Value.AddMinutes(ActiveMinutes) : DateTime.Now < s.expire_date);
    private async Task<MiniSession?> CustomerSession(string sessionKey)
    {
        var (_, _, session) = await new PaymentIdentityController(db, config).LoadSessionContext(sessionKey);
        return session != null && (session.session_type ?? "").Trim() == "wechat_mini_openid"
            && !string.IsNullOrWhiteSpace(session.wechat_openid) ? session : null;
    }
    private async Task<Member?> MemberFor(string openId, int? sessionMemberId)
    {
        var helper = new MemberController(db, config);
        var member = await helper.GetWholeMemberByNum(openId, MemberSocialAccount.TYPE_WECHAT_MINI_OPENID);
        if (member == null && sessionMemberId != null) member = await helper.GetWholeMemberById(sessionMemberId.Value);
        return member?.valid == 1 && member.merge_id == null ? member : null;
    }
    private static TableInput[] Tables(RestaurantSelfPaySession s) => string.IsNullOrEmpty(s.tables_json)
        ? Array.Empty<TableInput>() : JsonSerializer.Deserialize<TableInput[]>(s.tables_json) ?? Array.Empty<TableInput>();
    private async Task<object> View(RestaurantSelfPaySession s, bool customer)
    {
        var member = customer && s.open_id != null ? await MemberFor(s.open_id, s.member_id) : null;
        var payment = s.payment_id.HasValue ? await db.orderPayment.AsNoTracking().FirstOrDefaultAsync(p => p.id == s.payment_id) : null;
        return new { id = s.id, code = customer ? null : s.code,
            qrText = customer ? null : ReceptCheckinRules.QR_URL_PREFIX + s.code,
            stage = !IsLive(s) && s.order_id == null ? "expired" : s.scan_date == null ? "waiting_scan"
                : s.order_id != null && payment?.status == "支付成功" ? "paid" : s.payment_id != null ? "payment"
                : s.tables_json == null ? "waiting_tables" : "ready",
            tables = Tables(s), hasPhone = member != null && !string.IsNullOrWhiteSpace(member.cell),
            amounts = s.submission_json == null ? null : JsonSerializer.Deserialize<decimal[]>(s.submission_json),
            orderId = s.order_id, paymentId = s.payment_id };
    }
    private async Task<RestaurantSelfPaySession?> FindCode(string code) => await db.restaurantSelfPaySession.AsNoTracking()
        .FirstOrDefaultAsync(s => s.code == (code ?? "").Trim());
    private static string? CustomerError(RestaurantSelfPaySession? s, MiniSession? customer) =>
        customer == null ? "登录信息失效，请重新扫码" : s == null || !IsLive(s) ? "二维码已失效，请让店员重新出码"
        : s.open_id != null && s.open_id != customer.wechat_openid.Trim() ? "二维码已被其他顾客使用" : null;
    private async Task<Staff?> StaffFor(string sessionKey) => await Util.GetStaffBySessionKey(db, sessionKey, "wechat_mini_openid");

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Create([FromBody] ScanBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        var s = new RestaurantSelfPaySession { code = "rs_" + Guid.NewGuid().ToString("N"), staff_id = staff.id,
            create_date = DateTime.Now, expire_date = DateTime.Now.AddMinutes(ScanMinutes) };
        db.restaurantSelfPaySession.Add(s); await db.SaveChangesAsync();
        return Ok(OkData(await View(s, false)));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Scan([FromBody] ScanBody body, string sessionKey)
    {
        var customer = await CustomerSession(sessionKey);
        var found = await FindCode(body?.code ?? "");
        var error = CustomerError(found, customer);
        if (error != null) return Ok(Error(error));
        return await RentAppendOrderLock.Run(db, found!.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
            var e = CustomerError(s, customer);
            if (e != null) return Ok(Error(e));
            if (s.open_id == null) { s.open_id = customer!.wechat_openid.Trim(); s.scan_date = DateTime.Now; s.member_id = customer.member_id; await db.SaveChangesAsync(); }
            return Ok(OkData(await View(s, true)));
        });
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> CustomerStatus(string code, string sessionKey)
    {
        var customer = await CustomerSession(sessionKey); var s = await FindCode(code);
        if (customer == null || s?.open_id == null || s.open_id != customer.wechat_openid.Trim()) return Ok(Error("请重新扫码"));
        return Ok(OkData(await View(s!, true)));
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> StaffStatus(int id, string sessionKey)
    {
        var staff = await StaffFor(sessionKey); var s = await db.restaurantSelfPaySession.AsNoTracking().FirstOrDefaultAsync(x => x.id == id);
        if (staff == null || staff.title_level < 100 || s == null || s.staff_id != staff.id) return Ok(Error("没有权限"));
        return Ok(OkData(await View(s, false)));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> SelectTables([FromBody] TablesBody body, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null || staff.title_level < 100) return Ok(Error("没有权限"));
        return await RentAppendOrderLock.Run(db, body.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(x => x.id == body.id);
            if (s == null || s.staff_id != staff.id) return Ok(Error("没有权限"));
            if (!IsLive(s) || s.scan_date == null) return Ok(Error("扫码已失效"));
            var tables = (body.tables ?? new()).Select(x => new TableInput { tableNo = (x?.tableNo ?? "").Trim(), amount = x?.amount }).ToArray();
            if (tables.Length == 0 || tables.Length > 20 || tables.Any(x => x.tableNo.Length == 0 || x.tableNo.Length > 30
                    || (x.amount.HasValue && (x.amount < 0 || x.amount > 10000000m || decimal.Round(x.amount.Value, 2) != x.amount)))
                || tables.Select(x => x.tableNo).Distinct().Count() != tables.Length) return Ok(Error("请选择有效且不重复的桌号，并填写正确金额"));
            if (s.submission_json != null) return Ok(Error("顾客已确认金额，不能修改桌号"));
            var selection = JsonSerializer.Serialize(tables);
            if (s.tables_json != null && s.tables_json != selection) return Ok(Error("桌号已确认，不能修改"));
            s.tables_json = selection; await db.SaveChangesAsync();
            return Ok(OkData(await View(s, false)));
        });
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> VerifyPhone([FromBody] PhoneBody body, string sessionKey)
    {
        var customer = await CustomerSession(sessionKey); var found = await FindCode(body?.code ?? "");
        var error = CustomerError(found, customer);
        if (error != null || found?.open_id == null) return Ok(Error(error ?? "请重新扫码"));
        return await RentAppendOrderLock.Run(db, found.id, async () => {
            var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
            var e = CustomerError(s, customer); if (e != null) return Ok(Error(e));
            if (s.submission_json != null) return Ok(Error("订单已提交"));
            string phone;
            try { phone = WechatPhoneHelper.Decrypt(body.encData, body.iv, customer!.session_key); }
            catch { return Ok(Error("手机号验证失败，请重试或跳过")); }
            if (string.IsNullOrWhiteSpace(phone)) return Ok(Error("手机号验证失败，请重试或跳过"));
            var id = await WithMemberLock(customer!, async () => {
                var memberId = await new PaymentIdentityController(db, config).ResolveMemberByVerifiedPhone(phone, customer!.wechat_openid.Trim(), "wechat", customer.wechat_unionid, "餐饮自助支付", customer.member_id);
                if (memberId == null) throw new InvalidOperationException("会员信息处理失败，请重试");
                customer.member_id = memberId; db.miniSession.Entry(customer).State = EntityState.Modified;
                s.member_id = memberId; await db.SaveChangesAsync(); return memberId.Value;
            });
            return Ok(OkData(await View(s, true)));
        });
    }

    private static Guid LineId(string code, int index)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code + ":" + index));
        return new Guid(hash.AsSpan(0, 16));
    }
    private async Task<T> WithMemberLock<T>(MiniSession customer, Func<Task<T>> action)
    {
        await MemberGate.WaitAsync();
        try {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var resource = "restaurant-self-member:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(customer.wechat_openid.Trim())));
            if (db.Database.IsSqlServer()) await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
EXEC @r = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=15000;
IF @r < 0 THROW 51010, N'会员操作繁忙，请重试', 1;");
            var result = await action();
            await tx.CommitAsync(); return result;
        } finally { MemberGate.Release(); }
    }
    private Task<int> EnsureMember(MiniSession customer) => WithMemberLock(customer, async () => {
        var id = await new PaymentIdentityController(db, config).GetOrCreateWechatMember(customer.wechat_openid.Trim(), customer.wechat_unionid, customer.member_id);
        customer.member_id = id; db.miniSession.Entry(customer).State = EntityState.Modified;
        await db.SaveChangesAsync(); return id;
    });

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Submit([FromBody] SubmitBody body, string sessionKey)
    {
        var customer = await CustomerSession(sessionKey); var found = await FindCode(body?.code ?? "");
        var error = CustomerError(found, customer);
        if (error != null || found?.open_id == null) return Ok(Error(error ?? "请重新扫码"));
        try {
            return await RentAppendOrderLock.Run(db, found.id, async () => {
                var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == found.id);
                var e = CustomerError(s, customer); if (e != null) return Ok(Error(e));
                var tables = Tables(s); var amounts = body.amounts ?? new();
                if (tables.Length == 0 || amounts.Count != tables.Length || amounts.Any(a => a < 0 || a > 10000000m || decimal.Round(a, 2) != a)
                    || amounts.Sum() <= 0) return Ok(Error("请为每桌填写正确金额，总额须大于零"));
                var submission = JsonSerializer.Serialize(amounts);
                if (s.submission_json != null && s.submission_json != submission) return Ok(Error("订单金额已确认，请联系店员处理"));
                if (s.submission_json == null) { s.submission_json = submission; await db.SaveChangesAsync(); }
                var memberId = await EnsureMember(customer!);
                s.member_id = memberId; await db.SaveChangesAsync();
                var request = new RestaurantOrderRequest { requestId = LineId(s.code, 0).ToString(), tableNo = tables[0].tableNo, amount = amounts[0], memberId = memberId,
                    additionalLines = tables.Skip(1).Select((table, i) => new RestaurantAppendRequest { requestId = LineId(s.code, i + 1).ToString(), tableNo = table.tableNo, amount = amounts[i + 1] }).ToList() };
                var order = await new RestaurantOrderService(db).CreateAsync(request, s.staff_id);
                if (s.order_id != null && s.order_id != order.id) return Ok(Error("订单状态异常，请联系店员"));
                s.order_id = order.id;
                if (s.payment_id == null) {
                    await using var paymentTx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                    if (await db.orderPayment.AnyAsync(p => p.order_id == order.id && p.valid == 1))
                        return Ok(Error("订单已有付款记录，请联系店员核查"));
                    order.source_order_no = s.code;
                    db.order.Entry(order).Property(x => x.source_order_no).IsModified = true;
                    var payment = new OrderPayment { order_id = order.id, amount = (double)amounts.Sum(), staff_id = s.staff_id,
                        pay_method = "微信支付", mch_id = new TenpayController(db, config, http).GetMchId(order),
                        member_id = memberId, open_id = customer!.wechat_openid.Trim(), create_date = DateTime.Now };
                    db.orderPayment.Add(payment); await db.SaveChangesAsync(); s.payment_id = payment.id;
                    await db.SaveChangesAsync(); await paymentTx.CommitAsync();
                }
                await db.SaveChangesAsync(); return Ok(OkData(await View(s, true)));
            });
        } catch (InvalidOperationException ex) { return Ok(Error(ex.Message)); }
    }
}
