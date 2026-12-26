using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services;

public static class RestaurantSelfPayAccess
{
    // Existing payments keep their established behavior; self-pay WeChat can be paid by another logged-in user.
    public static async Task<(bool allowed, string? scanner, bool isProxy)> Check(ApplicationDBContext db, int paymentId, string sessionKey)
    {
        var source = await db.orderPayment.AsNoTracking().Where(p => p.id == paymentId)
            .Select(p => new { orderId = p.order!.id, p.order.order_source, p.order.source_order_no, p.order.pay_option }).FirstOrDefaultAsync();
        if (source == null || (source.pay_option ?? "").Trim() == "挂账") return (true, null, false);
        if (source.order_source != Models.RestaurantOrder.OrderSource || source.source_order_no == null
            || !source.source_order_no.StartsWith("rs_", StringComparison.Ordinal)) return (true, null, false);
        // 同一单可以有几个码同时有效：按付款单找它自己的码，不能看最新的那个
        var handoff = await db.restaurantSelfPaySession.AsNoTracking().FirstOrDefaultAsync(s => s.payment_id == paymentId)
            ?? await db.restaurantSelfPaySession.AsNoTracking().Where(s => s.order_id == source.orderId)
            .OrderByDescending(s => s.id).FirstOrDefaultAsync();
        if (handoff == null) return (false, null, false);
        if (handoff.payment_id != paymentId && handoff.stopped) return (true, null, false);
        var key = Util.UrlDecode(sessionKey ?? "").Trim();
        if (handoff.code.StartsWith("rs_a", StringComparison.Ordinal))
        {
            var aliSession = await db.miniSession.AsNoTracking().Where(s => s.session_key.Trim() == key
                && s.session_type.Trim() == "alipay_payerid" && s.valid == 1 && s.expire_date >= DateTime.Now)
                .OrderByDescending(s => s.expire_date).FirstOrDefaultAsync();
            var aliOpenId = aliSession?.alipay_openid?.Trim();
            return (!string.IsNullOrEmpty(aliOpenId) && aliOpenId == handoff.open_id, aliOpenId, false);
        }
        var session = await db.miniSession.AsNoTracking().Where(s => s.session_key.Trim() == key
            && s.session_type.Trim() == "wechat_mini_openid" && s.valid == 1 && s.expire_date >= DateTime.Now)
            .OrderByDescending(s => s.expire_date).FirstOrDefaultAsync();
        var openId = session?.wechat_openid?.Trim();
        return (!string.IsNullOrEmpty(openId), openId,
            !string.IsNullOrEmpty(openId) && openId != handoff.open_id);
    }
}
