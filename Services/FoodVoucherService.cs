using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>餐券符合订单条件时按会员限赠一次。处理记录与发券在同一事务内写入，失败可重试。</summary>
public sealed class FoodVoucherService(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http)
{
    private const string MarkerTable = "food_voucher_event";
    private const string ActivationField = "activation";
    private const string DepositActivationField = "deposit_activation";
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<bool> TryGrantForRefundAsync(int refundId, DateTime eventTime)
    {
        var since = await ActivateAsync(eventTime);
        return await ProcessAsync("refund", refundId, since);
    }

    // 即时触发时事件刚刚发生，不按时间筛（传 NoTimeFilter）。不能把事件自己的时间读出来再传回去比较：
    // SQL Server 的 datetime 读出来会四舍五入到毫秒，约三分之一的记录会「早于自己」而被漏掉。
    private static readonly DateTime NoTimeFilter = DateTime.MinValue;

    public async Task<bool> TryGrantForCareAsync(int orderId)
    {
        var evt = await db.coreDataModLog.AsNoTracking()
            .Where(x => x.table_name == "food_voucher_care_payment" && x.field_name == "ready" && x.key_value == orderId)
            .OrderByDescending(x => x.id).Select(x => (int?)x.id).FirstOrDefaultAsync();
        return evt.HasValue && await ProcessAsync("care_paid", evt.Value, NoTimeFilter, reevaluateIneligible: true);
    }

    public Task<bool> TryGrantForDepositAsync(int paymentId) => ProcessAsync("deposit", paymentId, NoTimeFilter);

    public async Task<bool> GrantForOrderAsync(int orderId)
    {
        var memberId = await db.order.AsNoTracking().Where(o => o.id == orderId && o.valid == 1)
            .Select(o => o.member_id).FirstOrDefaultAsync();
        if (memberId == null) return false;
        var gate = Gates[(int)((uint)memberId.Value % (uint)Gates.Length)];
        await gate.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, "food-voucher:order:" + orderId);
            var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1);
            if (order == null || order.member_id != memberId)
                throw new InvalidOperationException("订单会员已变更，请重试餐券发放");
            await CareCardSaleService.LockAsync(db, "food-voucher:member:" + memberId.Value);
            bool granted = await GrantToMemberAsync(order);
            if (granted)
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(MarkerTable, "manual_grant", orderId,
                    "多呆餐券发放", memberId, null, null, "已发券", "订单 " + orderId));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return granted;
        }
        finally { gate.Release(); }
    }

    // Payment has already completed; voucher errors must not make it appear to have failed.
    public async Task DispatchAsync(string kind, int id)
    {
        if (kind != "care_paid" && kind != "deposit" && kind != "refund")
            throw new ArgumentOutOfRangeException(nameof(kind));
        try
        {
            switch (kind)
            {
                case "care_paid": await TryGrantForCareAsync(id); break;
                case "deposit": await TryGrantForDepositAsync(id); break;
                case "refund":
                    var refund = await db.orderPaymentRefund.AsNoTracking().FirstOrDefaultAsync(r => r.id == id);
                    if (refund == null) throw new InvalidOperationException("未找到退款记录");
                    await TryGrantForRefundAsync(id, refund.create_date);
                    break;
            }
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            Console.Error.WriteLine($"餐券即时发放失败 kind={kind} id={id}：{ex}");
        }
    }

    public async Task<FoodVoucherSummary?> GetOrderFoodVoucherAsync(int orderId)
    {
        var ticket = await db.ticket.AsNoTracking()
            .Where(t => t.template_id == FoodVoucherRules.TemplateId && t.order_id == orderId && t.valid == 1)
            .OrderByDescending(t => t.create_date)
            .FirstOrDefaultAsync();
        if (ticket == null)
        {
            return null;
        }
        return new FoodVoucherSummary
        {
            granted = true,
            pending = false,
            code = (ticket.code ?? "").Trim(),
            name = (ticket.name ?? "").Trim(),
            expireDate = ticket.expire_date
        };
    }

    /// <summary>
    /// 查询本订单实际赠送给顾客的全部有效优惠券（含餐券 24、养护完成赠送 16、开板刮蜡券 20 等）。
    /// 不包含本单核销抵扣掉的券（consumedTicketCodes）。
    /// </summary>
    public async Task<List<GrantedCouponSummary>> GetOrderGrantedCouponsAsync(int orderId,
        IEnumerable<int>? careIds = null, IEnumerable<string>? consumedTicketCodes = null)
    {
        List<int> careIdList;
        if (careIds != null)
        {
            careIdList = careIds.Where(id => id > 0).Distinct().ToList();
        }
        else
        {
            careIdList = await db.care.AsNoTracking()
                .Where(c => c.order_id == orderId && c.valid == 1)
                .Select(c => c.id)
                .ToListAsync();
        }

        var consumed = (consumedTicketCodes ?? Array.Empty<string>())
            .Select(c => (c ?? "").Trim())
            .Where(c => c != "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orderTickets = await db.ticket.AsNoTracking()
            .Where(t => t.valid == 1 && t.order_id == orderId
                && (t.template_id == FoodVoucherRules.TemplateId || t.channel == "订单赠券"))
            .ToListAsync();

        var careTickets = careIdList.Count == 0
            ? new System.Collections.Generic.List<Ticket>()
            : await db.ticket.AsNoTracking()
                .Where(t => t.valid == 1 && t.biz_type == "养护" && t.biz_id != null
                    && careIdList.Contains(t.biz_id.Value)
                    && ((t.template_id == 16 && t.create_memo == "养护完成赠送")
                        || t.template_id == CareSealRules.SealTicketTemplateId))
                .ToListAsync();

        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return orderTickets.Concat(careTickets)
            .Where(t =>
            {
                var code = (t.code ?? "").Trim();
                return code != "" && !consumed.Contains(code) && seen.Add(code);
            })
            .OrderBy(t => t.template_id == FoodVoucherRules.TemplateId ? 0 : 1)
            .ThenBy(t => t.create_date)
            .Select(t => new GrantedCouponSummary
            {
                templateId = t.template_id,
                code = (t.code ?? "").Trim(),
                name = (t.name ?? "").Trim(),
                bizType = (t.biz_type ?? "").Trim(),
                hint = t.template_id switch
                {
                    FoodVoucherRules.TemplateId => "可在多呆一会儿吧消费核销",
                    CareSealRules.SealTicketTemplateId => "下雪季开板刮蜡使用",
                    16 => "下次养护抵扣或转赠好友",
                    _ => "在「我的 → 优惠券」中查看使用"
                },
                expireDate = t.expire_date
            })
            .ToList();
    }

    /// <summary>
    /// 批量判定订单列表中哪些订单实际赠送过有效优惠券（用于养护 / 租赁订单列表的「赠」标签与筛选）。
    /// 口径与 GetOrderGrantedCouponsAsync 一致，分片查询避免超过 SQL Server 2100 参数上限。
    /// </summary>
    public Task<HashSet<int>> GetOrderIdsWithGrantedCouponsAsync(IEnumerable<Models.Order> orders) =>
        GetOrderIdsWithGrantedCouponsAsync(db, orders);

    public static async Task<HashSet<int>> GetOrderIdsWithGrantedCouponsAsync(ApplicationDBContext db, IEnumerable<Models.Order> orders)
    {
        var result = new HashSet<int>();
        var orderList = (orders ?? Array.Empty<Models.Order>()).Where(o => o != null && o.id > 0).ToList();
        if (orderList.Count == 0)
        {
            return result;
        }

        var orderIds = orderList.Select(o => o.id).Distinct().ToList();
        var consumedByOrder = new Dictionary<int, HashSet<string>>();
        var careToOrder = new Dictionary<int, int>();
        var needLoadCareOrderIds = new List<int>();

        foreach (var order in orderList)
        {
            if (order.cares != null && order.cares.Count > 0)
            {
                foreach (var care in order.cares)
                {
                    if (care.valid == 1 && care.id > 0)
                    {
                        careToOrder[care.id] = order.id;
                    }
                    var usedCode = (care.ticket_code ?? "").Trim();
                    if (usedCode != "")
                    {
                        if (!consumedByOrder.TryGetValue(order.id, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            consumedByOrder[order.id] = set;
                        }
                        set.Add(usedCode);
                    }
                }
            }
            else if (order.type == "养护")
            {
                needLoadCareOrderIds.Add(order.id);
            }
        }

        const int ChunkSize = 500;
        for (int i = 0; i < needLoadCareOrderIds.Count; i += ChunkSize)
        {
            var chunk = needLoadCareOrderIds.Skip(i).Take(ChunkSize).ToList();
            var rows = await db.care.AsNoTracking()
                .Where(c => c.valid == 1 && c.order_id != null && chunk.Contains(c.order_id.Value))
                .Select(c => new { c.id, OrderId = c.order_id!.Value, c.ticket_code })
                .ToListAsync();
            foreach (var row in rows)
            {
                careToOrder[row.id] = row.OrderId;
                var usedCode = (row.ticket_code ?? "").Trim();
                if (usedCode != "")
                {
                    if (!consumedByOrder.TryGetValue(row.OrderId, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        consumedByOrder[row.OrderId] = set;
                    }
                    set.Add(usedCode);
                }
            }
        }

        for (int i = 0; i < orderIds.Count; i += ChunkSize)
        {
            var chunk = orderIds.Skip(i).Take(ChunkSize).ToList();
            var rows = await db.ticket.AsNoTracking()
                .Where(t => t.valid == 1 && t.order_id != null && chunk.Contains(t.order_id.Value)
                    && (t.template_id == FoodVoucherRules.TemplateId || t.channel == "订单赠券"))
                .Select(t => new { OrderId = t.order_id!.Value, t.code })
                .ToListAsync();
            foreach (var row in rows)
            {
                var code = (row.code ?? "").Trim();
                if (code == "") continue;
                if (consumedByOrder.TryGetValue(row.OrderId, out var consumed) && consumed.Contains(code)) continue;
                result.Add(row.OrderId);
            }
        }

        var careIds = careToOrder.Keys.ToList();
        for (int i = 0; i < careIds.Count; i += ChunkSize)
        {
            var chunk = careIds.Skip(i).Take(ChunkSize).ToList();
            var rows = await db.ticket.AsNoTracking()
                .Where(t => t.valid == 1 && t.biz_type == "养护" && t.biz_id != null && chunk.Contains(t.biz_id.Value)
                    && ((t.template_id == 16 && t.create_memo == "养护完成赠送")
                        || t.template_id == CareSealRules.SealTicketTemplateId))
                .Select(t => new { CareId = t.biz_id!.Value, t.code })
                .ToListAsync();
            foreach (var row in rows)
            {
                if (!careToOrder.TryGetValue(row.CareId, out int orderId)) continue;
                var code = (row.code ?? "").Trim();
                if (code == "") continue;
                if (consumedByOrder.TryGetValue(orderId, out var consumed) && consumed.Contains(code)) continue;
                result.Add(orderId);
            }
        }

        return result;
    }

    /// <summary>
    /// 基于已加载的订单实例计算餐券发放状态；禁止在此内部再调 OrderController.GetOrder，避免递归。
    /// </summary>
    public async Task<FoodVoucherSummary> GetOrderFoodVoucherStatusAsync(Models.Order order)
    {
        if (order == null)
        {
            return new FoodVoucherSummary();
        }
        int[]? careIds = order.type == "养护"
            ? (order.cares ?? new()).Where(c => c.valid == 1).Select(c => c.id).ToArray()
            : Array.Empty<int>();
        string[] consumed = (order.cares ?? new())
            .Select(c => (c.ticket_code ?? "").Trim())
            .Where(c => c != "")
            .ToArray();
        var coupons = await GetOrderGrantedCouponsAsync(order.id, careIds, consumed);
        var granted = await GetOrderFoodVoucherAsync(order.id);
        if (granted != null)
        {
            granted.coupons = coupons;
            return granted;
        }
        if (order.type == "租赁" && order.valid == 1 && order.member_id != null)
        {
            var paidIds = order.availablePayments.Select(p => p.id).ToArray();
            if (paidIds.Length > 0)
            {
                var refunds = await db.orderPaymentRefund.AsNoTracking()
                    .Where(r => paidIds.Contains(r.payment_id))
                    .Select(r => new { r.state, r.refund_id, r.amount, r.create_date, r.update_date })
                    .ToListAsync();
                var pendingSubmitted = refunds.Where(r => r.state == 0 && !string.IsNullOrWhiteSpace(r.refund_id))
                    .Sum(r => (decimal)r.amount);
                if (pendingSubmitted > 0m)
                {
                    if (await HasReceivedVoucherAsync(order.member_id.Value))
                        return new FoodVoucherSummary { granted = false, pending = false, coupons = coupons };
                    var since = await db.coreDataModLog.AsNoTracking()
                        .Where(x => x.table_name == MarkerTable && x.field_name == ActivationField && x.key_value == FoodVoucherRules.TemplateId)
                        .OrderBy(x => x.id)
                        .Select(x => (DateTime?)x.create_date)
                        .FirstOrDefaultAsync();
                    var confirmed = refunds.Where(r => r.state == 1).ToList();
                    decimal prior = since.HasValue
                        ? confirmed.Where(r => (r.update_date ?? r.create_date) < since.Value).Sum(r => (decimal)r.amount)
                        : 0m;
                    decimal priorPaid = since.HasValue
                        ? order.availablePayments.Where(p => p.is_debt == 0 && (p.paid_date ?? p.create_date) < since.Value).Sum(p => (decimal)p.amount)
                        : 0m;
                    bool allReturnedBefore = false;
                    if (since.HasValue)
                    {
                        var rentals = (order.rentals ?? new()).Where(r => r.valid == 1).ToArray();
                        var rentalIds = rentals.Select(r => r.id).ToArray();
                        var returnedBefore = await db.coreDataModLog.AsNoTracking()
                            .Where(l => l.table_name == "Rental" && l.field_name == "settled"
                                && l.current_value == "1" && l.create_date < since.Value && rentalIds.Contains(l.key_value))
                            .Select(l => l.key_value)
                            .Distinct()
                            .ToListAsync();
                        allReturnedBefore = rentals.Length > 0 && rentals.All(r => r.settled == 1
                            && (returnedBefore.Contains(r.id) || (r.update_date ?? r.create_date) < since.Value));
                    }
                    var confirmedSum = confirmed.Sum(r => (decimal)r.amount);
                    if (FoodVoucherRules.IsEligibleRent(order, confirmedSum + pendingSubmitted, prior, priorPaid, allReturnedBefore))
                    {
                        return new FoodVoucherSummary { granted = false, pending = true, coupons = coupons };
                    }
                }
            }
        }
        return new FoodVoucherSummary { granted = false, pending = false, coupons = coupons };
    }

    public Task<DateTime> ActivateAsync(DateTime startedAt)
        => ActivateMarkerAsync(ActivationField, "多呆餐券自动发放启用", "不补发启用前完成的业务", startedAt);

    /// <summary>「押金支付后立即发券」的启用时间：只处理它之后付成功的押金，不回溯正在租的订单（那些仍在归还、退押金时判断）。</summary>
    public Task<DateTime> ActivateDepositAsync(DateTime startedAt)
        => ActivateMarkerAsync(DepositActivationField, "多呆餐券押金后发放启用", "不补发启用前已支付的押金", startedAt);

    private async Task<DateTime> ActivateMarkerAsync(string field, string scene, string memo, DateTime startedAt)
    {
        await Gates[0].WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, field == ActivationField ? "food-voucher:activation" : "food-voucher:" + field);
            var marker = await db.coreDataModLog.AsNoTracking().Where(x => x.table_name == MarkerTable
                && x.field_name == field && x.key_value == FoodVoucherRules.TemplateId).OrderBy(x => x.id).FirstOrDefaultAsync();
            if (marker == null)
            {
                marker = CoreDataModLog.CreateManualLog(MarkerTable, field, FoodVoucherRules.TemplateId,
                    scene, null, null, null, null, memo);
                marker.create_date = startedAt;
                db.coreDataModLog.Add(marker); await db.SaveChangesAsync();
            }
            await tx.CommitAsync();
            return marker.create_date;
        }
        finally { Gates[0].Release(); }
    }

    public async Task<int> SweepAsync(DateTime since, DateTime? depositSince = null)
    {
        // 每种来源独立记录处理结果；下一轮只重试失败的事件。
        // 只处理新版养护生效事务写入的事件，不回溯旧订单或发板记录。
        var care = await db.coreDataModLog.AsNoTracking()
            .Where(log => log.table_name == "food_voucher_care_payment" && log.field_name == "ready"
                && log.create_date >= since
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "care_paid" && m.key_value == log.id))
            .OrderBy(log => log.id).Select(log => log.id).Take(100).ToListAsync();
        var refunds = await (from r in db.orderPaymentRefund.AsNoTracking() join o in db.order.AsNoTracking() on r.order_id equals o.id
            where (r.reason == "租赁退押金" || r.reason == "购买次卡多退") && r.state == 1 && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "refund" && m.key_value == r.id)
            orderby r.id select r.id).Take(100).ToListAsync();
        var returns = await (from log in db.coreDataModLog.AsNoTracking()
            join rental in db.rental.AsNoTracking() on log.key_value equals rental.id
            join o in db.order.AsNoTracking() on rental.order_id equals o.id
            where log.table_name == "Rental" && log.field_name == "settled" && log.current_value == "1" && log.prev_value != "1"
                && log.create_date >= since && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "return" && m.key_value == log.id)
            orderby log.id select log.id).Take(100).ToListAsync();
        // 押金支付成功后立即判断（预计第一天租金）。事件按付款号记，一笔付款只处理一次；每笔付款可能对应多条押金，用 Distinct 去重。
        var depositFrom = depositSince ?? since;
        var deposits = await (from gp in db.guarantyPayment.AsNoTracking()
            join g in db.guaranty.AsNoTracking() on gp.guaranty_id equals g.id
            join p in db.orderPayment.AsNoTracking() on gp.payment_id equals p.id
            join o in db.order.AsNoTracking() on g.order_id equals (int?)o.id
            where gp.create_date >= depositFrom && g.valid == 1 && g.biz_type == "租赁"
                && p.status == "支付成功" && p.valid == 1 && p.is_debt == 0
                && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "deposit" && m.key_value == p.id)
            select p.id).Distinct().OrderBy(id => id).Take(100).ToListAsync();
        var payments = await (from p in db.orderPayment.AsNoTracking() join o in db.order.AsNoTracking() on p.order_id equals o.id
            where o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店") && p.status == "支付成功" && p.paid_date >= since
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "payment" && m.key_value == p.id)
            orderby p.id select p.id).Take(100).ToListAsync();
        var benefits = await (from b in db.rentalBenefitSettlement.AsNoTracking() join o in db.order.AsNoTracking() on b.order_id equals o.id
            where b.create_date >= since && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "benefit" && m.key_value == b.order_id)
            orderby b.order_id select b.order_id).Take(100).ToListAsync();
        var punches = await (from p in db.punchCardUsed.AsNoTracking() join o in db.order.AsNoTracking() on p.order_id equals o.id
            where p.valid && p.biz_type == "租赁" && p.create_date >= since && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "punch" && m.key_value == p.id)
            orderby p.id select p.id).Take(100).ToListAsync();
        var seasons = await (from s in db.rentalSeasonCardUse.AsNoTracking() join o in db.order.AsNoTracking() on s.order_id equals o.id
            where s.valid && s.create_date >= since && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "season" && m.key_value == s.id)
            orderby s.id select s.id).Take(100).ToListAsync();
        var cardSales = await (from r in db.retail.AsNoTracking() join o in db.order.AsNoTracking() on r.order_id equals o.id
            where r.valid == 1 && r.order_type == "租赁附加" && r.punch_card_id != null
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))
                && o.type == "租赁" && o.valid == 1
                && (o.shop == "万龙服务中心" || o.shop == "万龙体验中心" || o.shop == "崇礼旗舰店")
                && !db.coreDataModLog.Any(m => m.table_name == MarkerTable && m.field_name == "card_sale" && m.key_value == r.id)
            orderby r.id select r.id).Take(100).ToListAsync();
        int granted = 0;
        foreach (var (kind, id) in care.Select(id => ("care_paid", id)).Concat(deposits.Select(id => ("deposit", id)))
            .Concat(refunds.Select(id => ("refund", id)))
            .Concat(returns.Select(id => ("return", id)))
            .Concat(payments.Select(id => ("payment", id))).Concat(benefits.Select(id => ("benefit", id)))
            .Concat(punches.Select(id => ("punch", id))).Concat(seasons.Select(id => ("season", id))).Concat(cardSales.Select(id => ("card_sale", id))))
        {
            try { if (await ProcessAsync(kind, id, kind == "deposit" ? depositFrom : since)) granted++; }
            catch (Exception ex) { db.ChangeTracker.Clear(); Console.Error.WriteLine($"多呆餐券处理失败 {kind}={id}：{ex.Message}"); }
        }
        return granted;
    }

    public async Task<bool> ProcessAsync(string kind, int eventId, DateTime since, bool reevaluateIneligible = false)
    {
        int? orderId = kind switch {
            "care_paid" => await db.coreDataModLog.AsNoTracking()
                .Where(log => log.id == eventId && log.table_name == "food_voucher_care_payment"
                    && log.field_name == "ready" && log.create_date >= since)
                .Select(log => (int?)log.key_value).FirstOrDefaultAsync(),
            "refund" => await db.orderPaymentRefund.AsNoTracking().Where(r => r.id == eventId
                && (r.reason == "租赁退押金" || r.reason == "购买次卡多退") && r.state == 1
                && (r.create_date >= since || (r.update_date != null && r.update_date >= since))).Select(r => (int?)r.order_id).FirstOrDefaultAsync(),
            "deposit" => await (from gp in db.guarantyPayment.AsNoTracking()
                join g in db.guaranty.AsNoTracking() on gp.guaranty_id equals g.id
                join p in db.orderPayment.AsNoTracking() on gp.payment_id equals p.id
                where p.id == eventId && gp.create_date >= since && g.valid == 1 && g.biz_type == "租赁"
                    && p.status == "支付成功" && p.valid == 1 && p.is_debt == 0
                select g.order_id).FirstOrDefaultAsync(),
            "payment" => await db.orderPayment.AsNoTracking().Where(p => p.id == eventId && p.status == "支付成功" && p.paid_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "punch" => await db.punchCardUsed.AsNoTracking().Where(p => p.id == eventId && p.valid && p.biz_type == "租赁" && p.create_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "season" => await db.rentalSeasonCardUse.AsNoTracking().Where(p => p.id == eventId && p.valid && p.create_date >= since)
                .Select(p => (int?)p.order_id).FirstOrDefaultAsync(),
            "card_sale" => await db.retail.AsNoTracking().Where(r => r.id == eventId && r.valid == 1 && r.order_type == "租赁附加"
                && r.punch_card_id != null && (r.create_date >= since || (r.update_date != null && r.update_date >= since)))
                .Select(r => (int?)r.order_id).FirstOrDefaultAsync(),
            "return" => await (from log in db.coreDataModLog.AsNoTracking() join r in db.rental.AsNoTracking() on log.key_value equals r.id
                where log.id == eventId && log.table_name == "Rental" && log.field_name == "settled" && log.current_value == "1"
                    && log.prev_value != "1" && log.create_date >= since select r.order_id).FirstOrDefaultAsync(),
            "benefit" => await db.rentalBenefitSettlement.AsNoTracking().Where(b => b.order_id == eventId && b.create_date >= since)
                .Select(b => (int?)b.order_id).FirstOrDefaultAsync(),
            _ => null
        };
        if (orderId == null) return false;
        var memberId = await db.order.AsNoTracking().Where(o => o.id == orderId)
            .Select(o => o.member_id).FirstOrDefaultAsync();
        // 同会员的不同订单也必须串行；SQL Server 另用事务级应用锁保护跨进程并发。
        var gate = Gates[(int)((uint)(memberId ?? orderId.Value) % (uint)Gates.Length)];
        await gate.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, "food-voucher:order:" + orderId.Value);
            var marker = await db.coreDataModLog.AsTracking().FirstOrDefaultAsync(m =>
                m.table_name == MarkerTable && m.field_name == kind && m.key_value == eventId);
            if (marker != null && !(reevaluateIneligible && kind == "care_paid" && marker.current_value == "未达到条件"))
            { await tx.CommitAsync(); return false; }
            var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId);
            if (order != null && order.member_id != memberId)
                throw new InvalidOperationException("订单会员已变更，请重试餐券发放");
            if (memberId != null)
                await CareCardSaleService.LockAsync(db, "food-voucher:member:" + memberId.Value);
            bool eligible = false;
            if (order != null && kind == "care_paid")
            {
                // 关联购卡老订单的收款在零售单；普通养护、合并单和储值扣款都在养护单。
                var retail = await CareCardSaleService.GetLinkedRetailAsync(db, order.id);
                int paymentOrderId = retail?.id ?? order.id;
                bool paid = await db.orderPayment.AsNoTracking().AnyAsync(p => p.order_id == paymentOrderId
                    && p.valid == 1 && p.status == "支付成功" && p.is_debt == 0 && p.amount > 0);
                // 购卡款不能当成养护实付：卡已覆盖全部养护费用时不赠券。
                if (paid && retail != null)
                {
                    var charges = await db.retail.AsNoTracking().Where(r => r.order_id == retail.id && r.valid == 1)
                        .Select(r => new { r.retail_type, r.deal_price }).ToListAsync();
                    decimal careAmount = CareCardSaleService.IsSingleOrder(retail)
                        ? Math.Round((decimal)retail.total_amount, 2) - charges.Where(r => r.retail_type != CareCardSaleService.CareChargeRetailType).Sum(r => Math.Round((decimal)r.deal_price, 2))
                        : charges.Where(r => r.retail_type == CareCardSaleService.CareChargeRetailType).Sum(r => Math.Round((decimal)r.deal_price, 2));
                    paid = careAmount > 0m;
                }
                if (paid)
                {
                    var cares = await db.care.AsNoTracking().Where(c => c.order_id == orderId && c.valid == 1 && !c.is_cancel).ToArrayAsync();
                    eligible = cares.Any(c => FoodVoucherRules.IsEligibleCare(order, c, cares));
                }
            }
            else if (order != null && order.type == "租赁")
            {
                var loaded = await new OrderController(db, config, http).GetOrder(orderId.Value);
                if (kind == "deposit")
                {
                    // 租金明细曾经生成、现在全部作废的租赁（次卡、季卡抵掉或人工免收），预计租金按 0，不退回按预设价。
                    var loadedRentalIds = loaded.rentals.Where(r => r.valid == 1).Select(r => r.id).ToArray();
                    var withRentRows = (await db.rentalDetail.AsNoTracking()
                        .Where(d => loadedRentalIds.Contains(d.rental_id) && d.charge_type == "租金")
                        .Select(d => d.rental_id).Distinct().ToListAsync()).ToHashSet();
                    eligible = FoodVoucherRules.IsEligibleRentOnDeposit(loaded, withRentRows);
                }
                else
                {
                    var paidIds = loaded.availablePayments.Select(p => p.id).ToArray();
                    var confirmed = await db.orderPaymentRefund.AsNoTracking().Where(r => paidIds.Contains(r.payment_id) && r.state == 1)
                        .Select(r => new { r.amount, r.create_date, r.update_date }).ToListAsync();
                    var prior = confirmed.Where(r => (r.update_date ?? r.create_date) < since).Sum(r => (decimal)r.amount);
                    var priorPaid = loaded.availablePayments.Where(p => p.is_debt == 0 && (p.paid_date ?? p.create_date) < since)
                        .Sum(p => (decimal)p.amount);
                    var rentals = loaded.rentals.Where(r => r.valid == 1).ToArray();
                    var rentalIds = rentals.Select(r => r.id).ToArray();
                    var returnedBefore = await db.coreDataModLog.AsNoTracking().Where(l => l.table_name == "Rental" && l.field_name == "settled"
                        && l.current_value == "1" && l.create_date < since && rentalIds.Contains(l.key_value))
                        .Select(l => l.key_value).Distinct().ToListAsync();
                    bool allReturnedBefore = rentals.Length > 0 && rentals.All(r => r.settled == 1
                        && (returnedBefore.Contains(r.id) || (r.update_date ?? r.create_date) < since));
                    eligible = FoodVoucherRules.IsEligibleRent(loaded, confirmed.Sum(x => (decimal)x.amount), prior, priorPaid, allReturnedBefore);
                }
            }
            bool granted = eligible && order != null && await GrantToMemberAsync(order);
            string result = granted ? "已发券" : eligible ? "已有券或无有效会员" : "未达到条件";
            if (marker == null)
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(MarkerTable, kind, eventId, "多呆餐券自动发放",
                    order?.member_id, null, null, result, "订单 " + orderId));
            else
                marker.current_value = result;
            await db.SaveChangesAsync(); await tx.CommitAsync(); return granted;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> GrantToMemberAsync(Models.Order order)
    {
        if (order.member_id == null || !await db.member.AnyAsync(m => m.id == order.member_id && m.valid == 1 && m.merge_id == null)
            || await db.ticket.AnyAsync(t => t.template_id == FoodVoucherRules.TemplateId && t.order_id == order.id)
            || await HasReceivedVoucherAsync(order.member_id.Value))
            return false;

        var template = await db.ticketTemplate.AsNoTracking().SingleOrDefaultAsync(t => t.id == FoodVoucherRules.TemplateId && t.valid == 1);
        if (template == null || template.name.Trim() != "多呆一会儿吧餐券" || (template.biz_type ?? "").Trim() != "餐饮")
            throw new InvalidOperationException("餐券模板不可用");
        var now = DateTime.Now;
        var expiry = TicketTemplateRules.ResolveTicketExpireDate(template, now);
        if (expiry.Date < now.Date) throw new InvalidOperationException("餐券模板已过期");
        string? code = null;
        for (int i = 0; i < 100; i++)
        {
            var candidate = Util.GetRandomCode(9);
            if (!await db.ticket.AnyAsync(t => t.code == candidate) && !await db.card.AnyAsync(c => c.card_no == candidate)) { code = candidate; break; }
        }
        if (code == null) throw new InvalidOperationException("券码生成失败");
        var openId = await db.memberSocialAccount.AsNoTracking().Where(m => m.member_id == order.member_id && m.valid == 1
            && m.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID).OrderByDescending(m => m.id).Select(m => m.num).FirstOrDefaultAsync();
        db.ticket.Add(new Ticket { code = code, template_id = template.id, name = template.name.Trim(), memo = (template.memo ?? "").Trim(),
            member_id = order.member_id, order_id = order.id, open_id = (openId ?? "").Trim(), biz_type = "餐饮", channel = "订单赠券",
            create_memo = "多呆餐券自动赠送", miniapp_recept_path = (template.miniapp_recept_path ?? "").Trim(),
            create_date = now, accepted_time = now, start_date = now, expire_date = expiry, valid = 1, is_active = 1, used = 0, shared = 0 });
        return true;
    }

    private async Task<bool> HasReceivedVoucherAsync(int memberId)
    {
        if (await db.ticket.AsNoTracking().AnyAsync(t => t.template_id == FoodVoucherRules.TemplateId && t.member_id == memberId)
            || await db.coreDataModLog.AsNoTracking().AnyAsync(m => m.table_name == MarkerTable
                && m.member_id == memberId && m.current_value == "已发券"))
            return true;
        var openIds = await db.memberSocialAccount.AsNoTracking()
            .Where(a => a.member_id == memberId && a.type == MemberSocialAccount.TYPE_WECHAT_MINI_OPENID
                && a.num != null && a.num != "")
            .Select(a => a.num.Trim()).Distinct().ToListAsync();
        return openIds.Count > 0 && await (from log in db.ticketLog.AsNoTracking()
            join ticket in db.ticket.AsNoTracking() on log.code equals ticket.code
            where ticket.template_id == FoodVoucherRules.TemplateId && openIds.Contains(log.sender_open_id)
                && log.accepter_open_id != null && log.accepter_open_id != ""
            select log.id).AnyAsync();
    }
}
