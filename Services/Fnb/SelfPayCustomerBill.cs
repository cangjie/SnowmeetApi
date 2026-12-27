using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
namespace SnowmeetApi.Services.Fnb;

// 顾客扫收款码后看到的订单明细。自助收款的码和订单详情「去支付」的码都用这一份，两边看到的一样（用户 2026-12-26 定）。
// 金额都是排好的文字，微信、支付宝小程序直接显示。只放顾客该看的：没有会员、店员、美团单号，优惠也不带店员写的原因。
public sealed record SelfPayCustomerBill(string TablesText, List<SelfPayCustomerBill.Dish> Dishes, List<SelfPayCustomerBill.Row> Lines,
    string TotalStr, List<SelfPayCustomerBill.Row> Discounts, string PaidStr, string DueStr)
{
    public sealed record Dish(string Name, string Meta, string QtyStr, string AmountStr, bool IsGift);
    public sealed record Row(string Name, string AmountStr);

    public static async Task<SelfPayCustomerBill?> LoadAsync(ApplicationDBContext db, int orderId)
    {
        var order = await db.order.AsNoTracking().Include(o => o.discounts).FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1);
        if (order == null) return null;
        var lines = await db.restaurantOrder.AsNoTracking().Where(r => r.order_id == orderId && !r.deleted)
            .OrderByDescending(r => r.is_original).ThenBy(r => r.id).ToListAsync();
        // 一张美团单可能关联到几条桌号明细，只列一次；退掉的菜不给顾客看。
        // 美团整单撤掉但小程序订单还在收款时，撤单那一刻的菜照样列出来，不然顾客只看到金额（用户 2026-12-27 定）
        var dishes = (await new MeituanOrderViewService(db).GetByOrderIdAsync(orderId))
            .GroupBy(m => m.meituanId).SelectMany(g => g.First().dishes).Where(d => !d.isReturned || d.CanceledWithOrder)
            .Select(d => new Dish(d.name, string.Join(" · ", new[] { d.specs, d.attrsText }.Where(x => x.Length > 0)),
                "×" + d.count.ToString("0.##", CultureInfo.InvariantCulture), Money(d.totalPrice), d.isGift)).ToList();
        var discounts = order.discounts!.Where(d => d.valid == 1 && d.amount > 0)
            .GroupBy(d => DiscountName(d.biz_type)).Select(g => new Row(g.Key, "-" + Money(g.Sum(d => (decimal)d.amount)))).ToList();
        var paid = await RestaurantMeituanFollowService.NetPaidAsync(db, orderId);
        return new SelfPayCustomerBill(
            string.Join("、", lines.Select(l => (l.table_no ?? "").Trim()).Where(t => t.Length > 0).Distinct()),
            dishes,
            // 只有一条明细时它就是订单金额，不重复列
            lines.Count > 1 ? lines.Select(l => new Row(l.table_no, Money(l.amount ?? 0m))).ToList() : new(),
            Money((decimal)order.total_amount), discounts, paid > 0m ? Money(paid) : "",
            Money(Math.Max(0m, (decimal)order.totalCharge - paid)));
    }

    static string Money(decimal value) => "¥" + Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    static string DiscountName(string? type) => (type ?? "").Trim() switch
    {
        RestaurantDiscountService.GiftBizType => "赠菜",
        RestaurantDiscountService.EntertainBizType => "招待",
        RestaurantDiscountService.OddmentBizType => "抹零",
        RestaurantDiscountService.CouponBizType => "餐饮券",
        _ => "优惠"
    };
}
