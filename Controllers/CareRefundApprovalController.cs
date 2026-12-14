using System;
using System.Data;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Controllers;

[Route("api/[controller]/[action]")]
[ApiController]
public class CareRefundApprovalController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http) : ControllerBase
{
    [HttpGet("{orderId}")]
    public async Task<ActionResult<ApiResult<object?>>> Required(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object?> { code = 1, message = "没有权限" });
        if (!await db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1 && o.type == "养护"))
            return Ok(new ApiResult<object?> { code = 1, message = "养护订单不存在" });
        bool required = await CareRefundApprovalService.RequiresApprovalAsync(db, orderId, staff.title_level);
        return Ok(new ApiResult<object?> { code = 0, data = new { required } });
    }

    [HttpPost("{orderId}")]
    public async Task<ActionResult<ApiResult<object?>>> Request(int orderId, [FromBody] List<OrderPaymentRefund> refunds,
        string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100 || staff.title_level >= 200)
            return Ok(new ApiResult<object?> { code = 1, message = "仅普通员工可提交退款申请" });
        if (refunds == null || refunds.Count == 0 || refunds.Any(r => r == null || !double.IsFinite(r.amount)
                || r.amount <= 0 || r.amount > 10000000 || Math.Abs(r.amount * 100 - Math.Round(r.amount * 100)) > 0.000001
                || string.IsNullOrWhiteSpace(r.reason) || r.reason.Trim().Length > 100)
            || refunds.Select(r => r.payment_id).Distinct().Count() != refunds.Count)
            return Ok(new ApiResult<object?> { code = 1, message = "退款金额或备注无效" });

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await CareCardSaleService.LockAsync(db, "care-card-order:" + orderId);
        var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1 && o.type == "养护");
        if (order == null) return Ok(new ApiResult<object?> { code = 1, message = "养护订单不存在" });
        if (!await CareRefundApprovalService.RequiresApprovalAsync(db, orderId, staff.title_level))
            return Ok(new ApiResult<object?> { code = 1, message = "养护尚未开始，请直接退款" });
        if (await db.careRefundApproval.AsNoTracking().AnyAsync(a => a.order_id == orderId
                && (a.status == "pending" || a.status == "processing" || a.status == "unknown")))
            return Ok(new ApiResult<object?> { code = 1, message = "该订单已有待处理的退款申请，请勿重复提交" });
        var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.status == "支付成功"
                && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝"))
            .Include(p => p.refunds).ToListAsync();
        foreach (var refund in refunds)
        {
            var payment = payments.FirstOrDefault(p => p.id == refund.payment_id);
            if (payment == null || payment.is_debt != 0 || Math.Round(refund.amount, 2) > Math.Round(payment.unRefundedAmount, 2))
                return Ok(new ApiResult<object?> { code = 1, message = "可退款金额已变化，请刷新订单" });
        }
        var clean = refunds.Select(r => new OrderPaymentRefund { payment_id = r.payment_id,
            amount = Math.Round(r.amount, 2), reason = r.reason.Trim() }).ToList();
        var application = new CareRefundApproval { order_id = orderId, applicant_staff_id = staff.id,
            amount = clean.Sum(r => (decimal)r.amount), reason = clean[0].reason,
            request_json = JsonConvert.SerializeObject(clean), create_date = DateTime.Now, update_date = DateTime.Now };
        db.careRefundApproval.Add(application);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new ApiResult<object?> { code = 0, message = "退款申请已提交", data = new { id = application.id } });
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> List(string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 200) return Ok(new ApiResult<object?> { code = 1, message = "没有权限" });
        var today = DateTime.Now.Date;
        var items = await (from a in db.careRefundApproval.AsNoTracking()
                           join o in db.order.AsNoTracking() on a.order_id equals o.id
                           join s in db.staff.AsNoTracking() on a.applicant_staff_id equals s.id
                           where a.status == "pending" || a.status == "processing" || a.status == "unknown" || a.create_date >= today
                           orderby a.status == "pending" ? 0 : a.status == "processing" || a.status == "unknown" ? 1 : 2,
                               a.create_date descending
                           select new { a.id, a.order_id, orderCode = o.code, o.shop, applicant = s.name,
                               a.amount, a.reason, a.status, a.result_message, a.create_date, a.update_date, a.request_json }).ToListAsync();
        var decoded = items.Select(a => new { item = a,
            legs = JsonConvert.DeserializeObject<List<OrderPaymentRefund>>(a.request_json) ?? new() }).ToList();
        int[] paymentIds = decoded.SelectMany(a => a.legs.Select(r => r.payment_id)).Distinct().ToArray();
        var payments = await db.orderPayment.AsNoTracking().Where(p => paymentIds.Contains(p.id))
            .Select(p => new { p.id, p.pay_method }).ToListAsync();
        var result = decoded.Select(x => new { x.item.id, x.item.order_id, x.item.orderCode, x.item.shop,
            x.item.applicant, x.item.amount, x.item.reason, x.item.status, x.item.result_message,
            x.item.create_date, x.item.update_date,
            payments = x.legs.Select(r => new { r.amount, method = payments.FirstOrDefault(p => p.id == r.payment_id)?.pay_method ?? "未知" }) });
        return Ok(new ApiResult<object?> { code = 0, data = result });
    }

    [HttpPost("{id}")]
    public async Task<ActionResult<ApiResult<object?>>> Reject(int id, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 200) return Ok(new ApiResult<object?> { code = 1, message = "只有店长及以上可以处理申请" });
        int changed = await db.careRefundApproval.Where(a => a.id == id && a.status == "pending")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.status, "rejected").SetProperty(a => a.approver_staff_id, staff.id)
                .SetProperty(a => a.result_message, "店长未同意退款").SetProperty(a => a.update_date, DateTime.Now));
        return Ok(new ApiResult<object?> { code = changed == 1 ? 0 : 1,
            message = changed == 1 ? "已拒绝退款申请" : "申请已处理或正在处理，请刷新" });
    }

    [HttpPost("{id}")]
    public async Task<ActionResult<ApiResult<object?>>> Approve(int id, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 200) return Ok(new ApiResult<object?> { code = 1, message = "只有店长及以上可以授权" });
        var application = await db.careRefundApproval.AsNoTracking().FirstOrDefaultAsync(a => a.id == id);
        if (application == null) return Ok(new ApiResult<object?> { code = 1, message = "退款申请不存在" });
        int claimed = await db.careRefundApproval.Where(a => a.id == id && a.status == "pending")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.status, "processing").SetProperty(a => a.approver_staff_id, staff.id)
                .SetProperty(a => a.update_date, DateTime.Now));
        if (claimed != 1) return Ok(new ApiResult<object?> { code = 1, message = "申请已处理或正在处理，请刷新" });
        try
        {
            var refunds = JsonConvert.DeserializeObject<List<OrderPaymentRefund>>(application.request_json);
            int beforeId = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == application.order_id)
                .Select(r => (int?)r.id).MaxAsync() ?? 0;
            var action = await new OrderController(db, config, http).RefundInternal(application.order_id, refunds!, sessionKey, sessionType, true);
            var result = action.Result is OkObjectResult ok ? ok.Value as ApiResult<Models.Order?> : action.Value;
            bool accepted = result != null && result.code == 0;
            var newRefunds = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == application.order_id && r.id > beforeId).ToListAsync();
            bool allSubmitted = accepted && refunds != null && refunds.All(leg => newRefunds.Any(r => r.payment_id == leg.payment_id
                && Math.Round(r.amount, 2) == Math.Round(leg.amount, 2) && (r.state == 1 || !string.IsNullOrWhiteSpace(r.refund_id))));
            string finalStatus = !accepted ? "failed" : allSubmitted ? "submitted" : "unknown";
            string message = !accepted ? (result?.message ?? "退款未发起，请核对订单") : allSubmitted
                ? "退款已发起，请查看订单退款结果" : "退款状态待核对，请先查看订单，勿重复退款";
            await db.careRefundApproval.Where(a => a.id == id && a.status == "processing")
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.status, finalStatus)
                    .SetProperty(a => a.result_message, message).SetProperty(a => a.update_date, DateTime.Now));
            return Ok(new ApiResult<object?> { code = allSubmitted ? 0 : 1, message = message });
        }
        catch
        {
            // 渠道调用可能已经发出，不能自动重试，避免重复退款。
            db.ChangeTracker.Clear();
            await db.careRefundApproval.Where(a => a.id == id && a.status == "processing")
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.status, "unknown")
                    .SetProperty(a => a.result_message, "退款结果未知，请核对订单后处理").SetProperty(a => a.update_date, DateTime.Now));
            return Ok(new ApiResult<object?> { code = 1, message = "退款结果未知，请先核对订单，勿重复退款" });
        }
    }
}
