using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services;

public sealed class RestaurantOrderAppendService(ApplicationDBContext db)
{
    public const string EntertainDiscountType = "餐饮招待";

    public async Task<List<RestaurantOrder>> GetLinesAsync(int orderId)
    {
        var order = await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.type == "餐饮" && o.valid == 1 && o.order_source == RestaurantOrder.OrderSource);
        if (order == null) throw new InvalidOperationException("餐饮订单不存在或已失效");
        var lines = await db.restaurantOrder.AsNoTracking().Where(x => x.order_id == orderId && !x.deleted)
            .OrderByDescending(x => x.is_original).ThenBy(x => x.id).ToListAsync();
        var original = lines.SingleOrDefault(x => x.is_original);
        // 旧后端在迁移之后仍可能创建空的新列；在首次追加前按主订单展示。
        if (original != null)
        {
            original.amount ??= decimal.Round((decimal)order.total_amount - lines.Where(x => !x.is_original).Sum(x => x.amount ?? 0), 2);
            original.entertain ??= order.entertain == 1;
            original.memo ??= order.memo ?? "";
            original.staff_id ??= order.staff_id;
        }
        var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.status == "支付成功" && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝")).ToListAsync();
        var paymentIds = payments.Select(p => p.id).ToHashSet();
        var refunds = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == orderId && paymentIds.Contains(r.payment_id)).ToListAsync();
        await ApplyPaymentHistoryWithEditProtectionAsync(lines, payments, refunds);
        return lines;
    }

    public async Task<Order> AppendAsync(int orderId, RestaurantAppendRequest request, int staffId)
    {
        if (!Guid.TryParse(request.requestId, out var token)) throw new InvalidOperationException("追加请求标识无效");
        var requestId = token.ToString();
        var table = (request.tableNo ?? "").Trim();
        var memo = (request.memo ?? "").Trim();
        if (table.Length == 0 || table.Length > 30) throw new InvalidOperationException("请输入正确桌号");
        if (memo.Length > 200) throw new InvalidOperationException("备注不能超过200字");
        var requestAmount = request.amount ?? throw new InvalidOperationException("请输入正确金额");
        if (requestAmount < 0 || requestAmount > 10000000m || decimal.Round(requestAmount, 2) != requestAmount)
            throw new InvalidOperationException("请输入正确金额");
        if (request.discount < 0 || request.discount > requestAmount || decimal.Round(request.discount, 2) != request.discount)
            throw new InvalidOperationException("请输入正确的减免金额");
        DateTime? checkout = null;
        if (request.checkoutTime != null)
        {
            if (!DateTime.TryParseExact(request.checkoutTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                throw new InvalidOperationException("请输入正确的结账时间");
            checkout = value;
        }
        return await RentAppendOrderLock.Run(db, orderId, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(db, "restaurant-request:" + requestId);
            var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == orderId && o.type == "餐饮" && o.valid == 1 && o.order_source == RestaurantOrder.OrderSource);
            if (order == null) throw new InvalidOperationException("餐饮订单不存在或已失效");
            var existing = await db.restaurantOrder.AsNoTracking().FirstOrDefaultAsync(x => x.request_id == requestId);
            if (existing != null)
            {
                if (existing.order_id != orderId || existing.is_original || existing.table_no != table || existing.amount != request.amount
                    || existing.discount_amount != request.discount || existing.entertain != request.entertain || (existing.memo ?? "") != memo
                    || existing.staff_id != staffId || (checkout != null && existing.checkout_time != checkout))
                    throw new InvalidOperationException("追加内容已变化，请重新操作");
                await tx.CommitAsync();
                return order;
            }
            if (order.closed != 0) throw new InvalidOperationException("订单已关闭，无法追加");
            if (await db.orderPayment.AnyAsync(p => p.order_id == orderId && p.valid == 1 && p.status == "待支付"))
                throw new InvalidOperationException("当前收款尚未结束，请先完成或取消收款");
            var info = await db.restaurantOrder.AsTracking().SingleAsync(x => x.order_id == orderId && x.is_original);
            var discounts = await db.discount.AsNoTracking().Where(x => x.order_id == orderId && x.valid == 1).ToListAsync();
            var payments = await db.orderPayment.AsNoTracking().Where(x => x.order_id == orderId).ToListAsync();
            order.discounts = discounts;
            order.payments = payments;
            var eligiblePaymentIds = payments.Where(p => p.status == "支付成功" && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝")).Select(p => p.id).ToHashSet();
            var refunds = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == orderId && eligiblePaymentIds.Contains(r.payment_id)).ToListAsync();
            if (refunds.Any(r => r.state != 1)) throw new InvalidOperationException("退款正在处理，请稍后重试");
            var paid = decimal.Round((decimal)(order.paidAmount - refunds.Sum(r => r.amount)), 2);
            var priorDue = decimal.Round((decimal)order.totalCharge, 2);
            if (order.paying_amount > 0 && paid > 0 && paid >= priorDue)
                throw new InvalidOperationException("收款结果正在处理，请稍后重试");
            var now = DateTime.Now;
            info.amount ??= (decimal)order.total_amount;
            info.entertain ??= order.entertain == 1;
            info.memo ??= order.memo ?? "";
            info.staff_id ??= order.staff_id;
            if (!info.deleted && info.entertain == true && !discounts.Any(d => d.biz_type == EntertainDiscountType))
                AddDiscount(Math.Max(0m, info.amount.Value - info.discount_amount), EntertainDiscountType, "原餐饮明细招待", now);
            db.restaurantOrder.Add(new RestaurantOrder { order_id = orderId, is_original = false, table_no = table,
                amount = request.amount, discount_amount = request.discount, entertain = request.entertain,
                checkout_time = checkout ?? new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0),
                memo = memo, request_id = requestId, staff_id = staffId, create_date = now });
            if (request.discount > 0) AddDiscount(request.discount, "餐饮", "餐饮追加减免", now);
            if (request.entertain) AddDiscount(requestAmount - request.discount, EntertainDiscountType, "餐饮追加招待", now);
            order.total_amount = (double)((decimal)order.total_amount + requestAmount);
            if (request.entertain) order.entertain = 1;
            await db.SaveChangesAsync();
            var newDiscount = await db.discount.AsNoTracking().Where(x => x.order_id == orderId && x.valid == 1).SumAsync(x => (double?)x.amount) ?? 0;
            var due = Math.Max(0m, decimal.Round((decimal)order.total_amount - (decimal)newDiscount - paid, 2));
            order.paying_amount = (double)due;
            order.dealed = due > 0 ? 0 : 1;
            order.pay_flow_status = null;
            order.update_date = now;
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "restaurant_append", orderId, "餐饮追加", null, staffId, null, table, null));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return order;

            void AddDiscount(decimal amount, string type, string description, DateTime time) => db.discount.Add(new Discount {
                order_id = orderId, biz_type = type, biz_id = null, amount = (double)amount, staff_id = staffId,
                valid = 1, memo = description, create_date = time });
        });
    }

    public Task<Order> UpdateLineAsync(int orderId, int lineId, RestaurantAppendRequest request, int staffId)
        => ChangeLineAsync(orderId, lineId, request, false, staffId);

    public Task<Order> DeleteLineAsync(int orderId, int lineId, int staffId, RestaurantLineExpected? expected = null)
        => ChangeLineAsync(orderId, lineId, new RestaurantAppendRequest { expected = expected }, true, staffId);

    private async Task<Order> ChangeLineAsync(int orderId, int lineId, RestaurantAppendRequest? request, bool remove, int staffId)
    {
        if (!remove)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.tableNo) || request.tableNo.Trim().Length > 30)
                throw new InvalidOperationException("请输入正确桌号");
            var requestAmount = request.amount ?? throw new InvalidOperationException("请输入正确金额");
            if (requestAmount < 0 || requestAmount > 10000000m || decimal.Round(requestAmount, 2) != requestAmount)
                throw new InvalidOperationException("请输入正确金额");
            if (request.discount < 0 || request.discount > requestAmount || decimal.Round(request.discount, 2) != request.discount)
                throw new InvalidOperationException("请输入正确的减免金额");
            if ((request.memo ?? "").Trim().Length > 200) throw new InvalidOperationException("备注不能超过200字");
            if (!DateTime.TryParseExact(request.checkoutTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new InvalidOperationException("请输入正确的结账时间");
        }
        return await RentAppendOrderLock.Run(db, orderId, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == orderId && o.type == "餐饮" && o.valid == 1 && o.order_source == RestaurantOrder.OrderSource);
            if (order == null || order.closed != 0) throw new InvalidOperationException("订单不存在或已关闭");
            var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId).ToListAsync();
            if (payments.Any(p => p.valid == 1 && p.status == "待支付")) throw new InvalidOperationException("当前收款尚未结束，请先完成或取消收款");
            var eligiblePayments = payments.Where(p => p.status == "支付成功" && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝")).ToList();
            var eligiblePaymentIds = eligiblePayments.Select(p => p.id).ToHashSet();
            var refunds = await db.orderPaymentRefund.AsNoTracking().Where(r => r.order_id == orderId && eligiblePaymentIds.Contains(r.payment_id)).ToListAsync();
            if (refunds.Any(r => r.state != 1))
                throw new InvalidOperationException("退款结果尚未确认，请先核查");
            var lines = await db.restaurantOrder.AsTracking().Where(x => x.order_id == orderId && !x.deleted)
                .OrderByDescending(x => x.is_original).ThenBy(x => x.id).ToListAsync();
            var original = lines.FirstOrDefault(x => x.is_original);
            if (original != null)
            {
                original.amount ??= decimal.Round((decimal)order.total_amount - lines.Where(x => !x.is_original).Sum(x => x.amount ?? 0), 2);
                original.entertain ??= order.entertain == 1;
                original.memo ??= order.memo ?? "";
                original.staff_id ??= order.staff_id;
            }
            var line = lines.SingleOrDefault(x => x.id == lineId);
            if (line == null) throw new InvalidOperationException("餐饮明细不存在或已删除");
            var expected = request?.expected;
            if (expected != null && (line.table_no != expected.tableNo || line.amount != expected.amount
                || line.discount_amount != expected.discount || (line.entertain == true) != expected.entertain
                || line.checkout_time?.ToString("yyyy-MM-dd HH:mm") != expected.checkoutTime || (line.memo ?? "") != (expected.memo ?? "")))
                throw new InvalidOperationException("餐饮明细已修改，请刷新后重试");
            await ApplyPaymentHistoryWithEditProtectionAsync(lines, eligiblePayments, refunds);
            if (remove && !line.can_delete) throw new InvalidOperationException("该明细已有付款或退款记录，无法删除");
            if (remove && await RestaurantVoucherService.HasRedemptionAsync(db, orderId, lineId))
                throw new InvalidOperationException("这条明细核销过餐券，请先撤销核销再删除");
            var paid = decimal.Round((decimal)eligiblePayments.Sum(p => p.amount), 2);
            var netPaid = Math.Max(0m, paid - decimal.Round((decimal)refunds.Where(r => r.state == 1).Sum(r => r.amount), 2));
            var before = System.Text.Json.JsonSerializer.Serialize(new { line.table_no, line.amount, line.discount_amount, line.entertain, line.checkout_time, line.memo });
            if (remove) line.deleted = true;
            else
            {
                line.table_no = request!.tableNo.Trim();
                line.amount = request.amount;
                line.discount_amount = request.discount;
                line.entertain = request.entertain;
                line.checkout_time = DateTime.ParseExact(request.checkoutTime!, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                line.memo = (request.memo ?? "").Trim();
            }
            var active = lines.Where(x => !x.deleted).ToList();
            var discounts = await db.discount.AsTracking().Where(d => d.order_id == orderId && d.valid == 1).ToListAsync();
            var restaurantMemos = new[] { "餐饮开单减免", "餐饮追加减免", "餐饮追加招待", "原餐饮明细招待", "餐饮明细减免", "餐饮明细招待" };
            foreach (var discount in discounts.Where(d => (d.biz_type == "餐饮" || d.biz_type == EntertainDiscountType) && restaurantMemos.Contains(d.memo)))
                discount.valid = 0;
            var now = DateTime.Now;
            var manual = active.Sum(x => x.discount_amount);
            var entertain = active.Where(x => x.entertain == true).Sum(x => Math.Max(0m, (x.amount ?? 0m) - x.discount_amount));
            if (manual > 0) db.discount.Add(new Discount { order_id = orderId, biz_type = "餐饮", amount = (double)manual, staff_id = staffId, valid = 1, memo = "餐饮明细减免", create_date = now });
            if (active.Any(x => x.entertain == true)) db.discount.Add(new Discount { order_id = orderId, biz_type = EntertainDiscountType, amount = (double)entertain, staff_id = staffId, valid = 1, memo = "餐饮明细招待", create_date = now });
            // 自助收款、美团同步的优惠已经从明细金额里扣过，原价要加回来，否则会重复扣
            var onTop = discounts.Where(d => d.valid == 1 && Fnb.RestaurantDiscountService.IsOnTopOfLines(d)).ToList();
            order.total_amount = (double)(active.Sum(x => x.amount ?? 0m) + onTop.Sum(d => decimal.Round((decimal)d.amount, 2)));
            order.entertain = active.Any(x => x.entertain == true) || onTop.Any(d => d.biz_type == EntertainDiscountType) ? 1 : 0;
            await db.SaveChangesAsync();
            var totalDiscount = await db.discount.AsNoTracking().Where(d => d.order_id == orderId && d.valid == 1).SumAsync(d => (double?)d.amount) ?? 0;
            var dueTotal = decimal.Round((decimal)order.total_amount - (decimal)totalDiscount, 2);
            if (dueTotal < 0) throw new InvalidOperationException("其他优惠金额超过修改后的订单金额，请先核查");
            order.paying_amount = (double)Math.Max(0m, dueTotal - netPaid);
            order.dealed = order.paying_amount > 0 ? 0 : 1;
            order.pay_flow_status = null;
            order.update_date = now;
            var after = remove ? "已删除" : System.Text.Json.JsonSerializer.Serialize(new { line.table_no, line.amount, line.discount_amount, line.entertain, line.checkout_time, line.memo });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("restaurant_order", "detail", line.id, remove ? "删除餐饮明细" : "修改餐饮明细", null, staffId, before, after, null));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return order;
        });
    }

    // 只按付款和当时有效的子单金额推算支付状态；退款仅属于主订单。
    private async Task ApplyPaymentHistoryWithEditProtectionAsync(List<RestaurantOrder> lines, List<OrderPayment> payments, List<OrderPaymentRefund> refunds)
    {
        var changes = new List<LineChange>();
        if (payments.Count > 0 && lines.Count > 0)
        {
            var ids = lines.Select(line => line.id).ToHashSet();
            var edits = await db.coreDataModLog.AsNoTracking()
                .Where(log => log.table_name == "restaurant_order" && log.field_name == "detail"
                    && log.scene == "修改餐饮明细" && ids.Contains(log.key_value))
                .OrderBy(log => log.create_date).ThenBy(log => log.id).ToListAsync();
            try
            {
                foreach (var edit in edits)
                {
                    if (edit.prev_value == null || edit.current_value == null) throw new InvalidOperationException("明细历史不完整");
                    changes.Add(new LineChange(edit.key_value, edit.id, edit.create_date, ReadDue(edit.prev_value), ReadDue(edit.current_value)));
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                foreach (var line in lines)
                {
                    line.can_delete = false;
                    line.payment_state = "支付状态待确认";
                }
                return;
            }
        }
        ApplyPaymentHistory(lines, payments, refunds.Any(refund => refund.state != 1), changes);
    }

    private static decimal ReadDue(string snapshot)
    {
        using var json = System.Text.Json.JsonDocument.Parse(snapshot);
        var value = json.RootElement;
        var amount = value.GetProperty("amount");
        if (amount.ValueKind == System.Text.Json.JsonValueKind.Null) throw new InvalidOperationException("明细金额缺失");
        var discount = value.GetProperty("discount_amount").GetDecimal();
        var entertain = value.GetProperty("entertain");
        return entertain.ValueKind == System.Text.Json.JsonValueKind.True ? 0m : Math.Max(0m, amount.GetDecimal() - discount);
    }

    private sealed record LineChange(int LineId, int Id, DateTime Time, decimal Before, decimal After);

    private sealed class LineAllocation(RestaurantOrder line, decimal initialDue)
    {
        public RestaurantOrder Line { get; } = line;
        public decimal Due { get; set; } = initialDue;
        public decimal Current { get; set; }
        public decimal PaidEver { get; set; }
        public bool Active { get; set; }
    }

    private sealed class PaymentAllocation
    {
        public decimal Unallocated { get; set; }
        public List<PaymentChunk> Chunks { get; } = new();
    }

    private sealed class PaymentChunk(LineAllocation line, decimal amount)
    {
        public LineAllocation Line { get; } = line;
        public decimal Remaining { get; set; } = amount;
    }

    private static void ApplyPaymentHistory(List<RestaurantOrder> lines, List<OrderPayment> payments, bool refundUnconfirmed, List<LineChange> changes)
    {
        var states = lines.Select(line => new LineAllocation(line,
            changes.FirstOrDefault(change => change.LineId == line.id)?.Before
                ?? (line.entertain == true ? 0m : Math.Max(0m, (line.amount ?? 0m) - line.discount_amount)))).ToList();
        var records = new List<PaymentAllocation>();
        var events = new List<(DateTime Time, int Kind, int Index, OrderPayment? Payment, LineChange? Change)>();
        for (var i = 0; i < states.Count; i++) events.Add((states[i].Line.create_date, 0, i, null, null));
        foreach (var change in changes)
        {
            var state = states.First(item => item.Line.id == change.LineId);
            var time = change.Time < state.Line.create_date ? state.Line.create_date : change.Time;
            events.Add((time, 1, change.Id, null, change));
        }
        foreach (var payment in payments) events.Add((payment.paid_date ?? payment.create_date, 2, payment.id, payment, null));

        void Distribute(PaymentAllocation record)
        {
            foreach (var state in states)
            {
                if (!state.Active || record.Unallocated <= 0) continue;
                var amount = Math.Min(Math.Max(0m, state.Due - state.Current), record.Unallocated);
                if (amount <= 0) continue;
                state.Current += amount;
                state.PaidEver += amount;
                record.Unallocated -= amount;
                record.Chunks.Add(new PaymentChunk(state, amount));
            }
        }

        foreach (var entry in events.OrderBy(e => e.Time).ThenBy(e => e.Kind).ThenBy(e => e.Index))
        {
            if (entry.Kind == 0)
            {
                states[entry.Index].Active = true;
                foreach (var record in records) Distribute(record);
            }
            else if (entry.Change != null)
            {
                var state = states.First(item => item.Line.id == entry.Change.LineId);
                state.Due = entry.Change.After;
                var excess = Math.Max(0m, state.Current - state.Due);
                for (var i = records.Count - 1; i >= 0 && excess > 0; i--)
                {
                    var record = records[i];
                    for (var j = record.Chunks.Count - 1; j >= 0 && excess > 0; j--)
                    {
                        var chunk = record.Chunks[j];
                        if (chunk.Line != state) continue;
                        var amount = Math.Min(excess, chunk.Remaining);
                        chunk.Remaining -= amount;
                        state.Current -= amount;
                        record.Unallocated += amount;
                        excess -= amount;
                    }
                }
                foreach (var record in records) Distribute(record);
            }
            else if (entry.Payment != null)
            {
                var record = new PaymentAllocation { Unallocated = Math.Max(0m, decimal.Round((decimal)entry.Payment.amount, 2)) };
                records.Add(record);
                Distribute(record);
            }
        }
        foreach (var state in states)
        {
            state.Line.allocated_paid = state.Current;
            state.Line.payment_state = state.PaidEver == 0 ? (state.Due == 0 ? "无需支付" : "未支付")
                : state.Due > 0 && state.Current < state.Due ? "部分支付" : "已支付";
            state.Line.can_delete = !refundUnconfirmed && state.PaidEver == 0;
        }
    }
}
