using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Controllers;

[Route("api/[controller]/[action]")]
[ApiController]
public class RestaurantOrderController(ApplicationDBContext db) : ControllerBase
{
    public sealed class UpdateMemoRequest
    {
        public string? memo { get; set; }
        public string? expectedMemo { get; set; }
    }

    public sealed class RedeemVoucherRequest
    {
        public int lineId { get; set; }
        public string? code { get; set; }
        public string? memo { get; set; }
    }

    public sealed class RevokeVoucherRequest
    {
        public int redemptionId { get; set; }
    }

    [HttpGet("{orderId}")]
    public Task<ActionResult<ApiResult<object?>>> GetVouchers(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
        => Voucher(sessionKey, sessionType, async (service, _) => await service.GetStateAsync(orderId));

    [HttpGet("{orderId}")]
    public Task<ActionResult<ApiResult<object?>>> CheckVoucher(int orderId, int lineId, string code, string sessionKey, string sessionType = "wechat_mini_openid")
        => Voucher(sessionKey, sessionType, async (service, _) => await service.CheckAsync(orderId, lineId, code));

    [HttpPost("{orderId}")]
    public Task<ActionResult<ApiResult<object?>>> RedeemVoucher(int orderId, [FromBody] RedeemVoucherRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
        => Voucher(sessionKey, sessionType, async (service, staffId) => await service.RedeemAsync(orderId, request?.lineId ?? 0, request?.code, request?.memo, staffId));

    [HttpPost("{orderId}")]
    public Task<ActionResult<ApiResult<object?>>> RevokeVoucher(int orderId, [FromBody] RevokeVoucherRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
        => Voucher(sessionKey, sessionType, async (service, staffId) => await service.RevokeAsync(orderId, request?.redemptionId ?? 0, staffId));

    private async Task<ActionResult<ApiResult<object?>>> Voucher(string sessionKey, string sessionType,
        Func<RestaurantVoucherService, int, Task<object>> action)
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object?> { code = 1, message = "没有权限" });
        try { return Ok(new ApiResult<object?> { code = 0, message = "", data = await action(new RestaurantVoucherService(db), staff.id) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<object?> { code = 1, message = ex.Message }); }
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<Models.Order?>>> Create([FromBody] RestaurantOrderRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<Models.Order?> { code = 1, message = "没有权限" });
        try
        {
            var order = await new RestaurantOrderService(db).CreateAsync(request, staff.id);
            return Ok(new ApiResult<Models.Order?> { code = 0, message = "", data = order });
        }
        catch (InvalidOperationException ex)
        {
            return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message });
        }
    }

    [HttpPost("{orderId}")]
    public async Task<ActionResult<ApiResult<object?>>> UpdateMemo(int orderId, [FromBody] UpdateMemoRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object?> { code = 1, message = "没有权限" });
        try
        {
            if (request?.memo == null || request.expectedMemo == null) throw new InvalidOperationException("备注内容无效");
            var memo = await new RestaurantOrderMemoService(db).UpdateAsync(orderId, request.memo, request.expectedMemo, staff.id);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = new { memo } });
        }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<object?> { code = 1, message = ex.Message }); }
    }

    [HttpGet("{orderId}")]
    public async Task<ActionResult<ApiResult<List<RestaurantOrderMemoService.MemoHistory>?>>> GetMemoHistory(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<List<RestaurantOrderMemoService.MemoHistory>?> { code = 1, message = "没有权限" });
        try
        {
            var history = await new RestaurantOrderMemoService(db).GetHistoryAsync(orderId);
            return Ok(new ApiResult<List<RestaurantOrderMemoService.MemoHistory>?> { code = 0, message = "", data = history });
        }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<List<RestaurantOrderMemoService.MemoHistory>?> { code = 1, message = ex.Message }); }
    }

    [HttpPost("{orderId}")]
    public async Task<ActionResult<ApiResult<Models.Order?>>> Append(int orderId, [FromBody] RestaurantAppendRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<Models.Order?> { code = 1, message = "没有权限" });
        try
        {
            var order = await new RestaurantOrderAppendService(db).AppendAsync(orderId, request, staff.id);
            return Ok(new ApiResult<Models.Order?> { code = 0, message = "", data = order });
        }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
    }

    [HttpGet("{orderId}")]
    public async Task<ActionResult<ApiResult<List<RestaurantOrder>?>>> GetLines(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<List<RestaurantOrder>?> { code = 1, message = "没有权限" });
        try { return Ok(new ApiResult<List<RestaurantOrder>?> { code = 0, message = "", data = await new RestaurantOrderAppendService(db).GetLinesAsync(orderId) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<List<RestaurantOrder>?> { code = 1, message = ex.Message }); }
    }

    [HttpGet("{orderId}")]
    public async Task<ActionResult<ApiResult<List<SnowmeetApi.Services.Fnb.MeituanOrderViewService.MeituanOrderDetailView>?>>> GetMeituanOrders(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<List<SnowmeetApi.Services.Fnb.MeituanOrderViewService.MeituanOrderDetailView>?> { code = 1, message = "没有权限" });
        var list = await new SnowmeetApi.Services.Fnb.MeituanOrderViewService(db).GetByOrderIdAsync(orderId, HttpContext?.RequestAborted ?? default, includeOperations: true);
        return Ok(new ApiResult<List<SnowmeetApi.Services.Fnb.MeituanOrderViewService.MeituanOrderDetailView>?> { code = 0, message = "", data = list });
    }

    [HttpPost("{orderId}/{lineId}")]
    public async Task<ActionResult<ApiResult<Models.Order?>>> UpdateLine(int orderId, int lineId, [FromBody] RestaurantAppendRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<Models.Order?> { code = 1, message = "没有权限" });
        if (request?.expected == null) return Ok(new ApiResult<Models.Order?> { code = 1, message = "明细版本缺失，请刷新后重试" });
        try { return Ok(new ApiResult<Models.Order?> { code = 0, data = await new RestaurantOrderAppendService(db).UpdateLineAsync(orderId, lineId, request, staff.id) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
    }

    public sealed class SetDiscountsRequest
    {
        public decimal? expectedAmount { get; set; }
        public List<SnowmeetApi.Services.Fnb.SelfPayDiscountItem>? discounts { get; set; }
    }

    [HttpPost("{orderId}/{lineId}")]
    public async Task<ActionResult<ApiResult<object?>>> SetDiscounts(int orderId, int lineId, [FromBody] SetDiscountsRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object?> { code = 1, message = "没有权限" });
        if (request?.expectedAmount == null || request.discounts == null) return Ok(new ApiResult<object?> { code = 1, message = "明细版本缺失，请刷新后重试" });
        try
        {
            var order = await new SnowmeetApi.Services.Fnb.RestaurantDiscountService(db)
                .SetOrderDiscountsAsync(orderId, lineId, request.expectedAmount.Value, request.discounts, staff.id);
            return Ok(new ApiResult<object?> { code = 0, message = "", data = new { orderId = order.id, payingAmount = order.paying_amount } });
        }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<object?> { code = 1, message = ex.Message }); }
    }

    [HttpPost("{orderId}/{lineId}")]
    public async Task<ActionResult<ApiResult<Models.Order?>>> DeleteLine(int orderId, int lineId, [FromBody] RestaurantLineExpected expected, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<Models.Order?> { code = 1, message = "没有权限" });
        if (expected == null) return Ok(new ApiResult<Models.Order?> { code = 1, message = "明细版本缺失，请刷新后重试" });
        try { return Ok(new ApiResult<Models.Order?> { code = 0, data = await new RestaurantOrderAppendService(db).DeleteLineAsync(orderId, lineId, staff.id, expected) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
    }

    [HttpPost("{orderId}")]
    public async Task<ActionResult<ApiResult<RestaurantOnAccountService.CreateConfirmResult?>>> CreateOnAccountConfirm(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<RestaurantOnAccountService.CreateConfirmResult?> { code = 1, message = "没有权限" });
        try { return Ok(new ApiResult<RestaurantOnAccountService.CreateConfirmResult?> { code = 0, data = await new RestaurantOnAccountService(db).CreateConfirmAsync(orderId, staff.id) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<RestaurantOnAccountService.CreateConfirmResult?> { code = 1, message = ex.Message }); }
    }

    [HttpGet("{orderId}")]
    public async Task<ActionResult<ApiResult<RestaurantOnAccountService.ConfirmStatusResult?>>> GetOnAccountConfirmStatus(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var staff = await Util.GetStaffBySessionKey(db, sessionKey, sessionType);
        if (staff == null || staff.title_level < 100) return Ok(new ApiResult<RestaurantOnAccountService.ConfirmStatusResult?> { code = 1, message = "没有权限" });
        try { return Ok(new ApiResult<RestaurantOnAccountService.ConfirmStatusResult?> { code = 0, data = await new RestaurantOnAccountService(db).GetStatusAsync(orderId) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<RestaurantOnAccountService.ConfirmStatusResult?> { code = 1, message = ex.Message }); }
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<RestaurantOnAccountService.CustomerConfirmView?>>> GetOnAccountConfirmByCustomer(string code, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var member = await new MemberController(db, null!).GetMemberBySessionKey(sessionKey, sessionType);
        try { return Ok(new ApiResult<RestaurantOnAccountService.CustomerConfirmView?> { code = 0, data = await new RestaurantOnAccountService(db).GetCustomerViewAsync(code, member) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<RestaurantOnAccountService.CustomerConfirmView?> { code = 1, message = ex.Message }); }
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<RestaurantOnAccountService.CustomerConfirmView?>>> ConfirmOnAccountByCustomer(string code, string sessionKey, string sessionType = "wechat_mini_openid")
    {
        var member = await new MemberController(db, null!).GetMemberBySessionKey(sessionKey, sessionType);
        if (member == null) return Ok(new ApiResult<RestaurantOnAccountService.CustomerConfirmView?> { code = 1, message = "请先登录后再确认" });
        try { return Ok(new ApiResult<RestaurantOnAccountService.CustomerConfirmView?> { code = 0, data = await new RestaurantOnAccountService(db).ConfirmByCustomerAsync(code, member) }); }
        catch (InvalidOperationException ex) { return Ok(new ApiResult<RestaurantOnAccountService.CustomerConfirmView?> { code = 1, message = ex.Message }); }
    }
}
