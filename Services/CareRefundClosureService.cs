using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.CoachPlatform;

namespace SnowmeetApi.Services;

/// <summary>仅在退款全部确认成功且所有装备没有开始养护时关单、退权益并保留发板。</summary>
public sealed class CareRefundClosureService(ApplicationDBContext db)
{
    public const string Scene = "养护全额退款自动关单";

    public static bool HasOnlySafetyWork(IEnumerable<CareTask> tasks) => !tasks.Any(t =>
        (t.task_name ?? "").Trim() != "安全检查" && (t.task_name ?? "").Trim() != "发板"
        && ((t.status ?? "").Trim() != "未开始" || t.start_time != null || t.end_time != null));

    public static Task<bool> IsRefundClosedAsync(ApplicationDBContext db, int orderId) =>
        db.coreDataModLog.AsNoTracking().AnyAsync(l => l.table_name == OrderCloseHistoryRules.TABLE
            && l.field_name == OrderCloseHistoryRules.FIELD && l.key_value == orderId
            && l.current_value == "1" && l.scene == Scene);

    public async Task<bool> TryApplyAsync(int orderId, int? staffId = null)
    {
        if (!await db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.type == "养护" && o.valid == 1)) return false;
        await using var tx = db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable) : null;
        try
        {
            await CareCardSaleService.LockAsync(db, "care-card-order:" + orderId);
            var order = await db.order.AsTracking().FirstOrDefaultAsync(o => o.id == orderId && o.type == "养护" && o.valid == 1);
            if (order == null) return false;
            await db.Entry(order).ReloadAsync();
            if (order.valid != 1 || order.type != "养护" || order.closed == 1) return false;
            var payments = await db.orderPayment.AsNoTracking().Where(p => p.order_id == orderId && p.status == "支付成功"
                && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝")).ToListAsync();
            if (payments.Count == 0 || payments.Any(p => p.amount <= 0 || p.is_debt != 0)
                || await db.orderPayment.AsNoTracking().AnyAsync(p => p.order_id == orderId && p.valid == 1 && p.is_debt == 1)) return false;
            int[] paymentIds = payments.Select(p => p.id).ToArray();
            var refunds = await db.orderPaymentRefund.AsNoTracking().Where(r => paymentIds.Contains(r.payment_id) && r.state == 1).ToListAsync();
            if (payments.Any(p => Math.Round((decimal)p.amount, 2) > refunds.Where(r => r.payment_id == p.id)
                .Sum(r => Math.Round((decimal)r.amount, 2)))) return false;
            var batchIds = refunds.Where(r => r.card_refund_batch_id != null).Select(r => r.card_refund_batch_id!.Value).Distinct().ToArray();
            if (batchIds.Length > 0 && await db.cardOrderRefundBatch.AsNoTracking().AnyAsync(b => batchIds.Contains(b.id) && b.status != "succeeded")) return false;

            var cares = await db.care.AsTracking().Where(c => c.order_id == orderId && c.valid == 1).OrderBy(c => c.id).ToListAsync();
            if (cares.Count == 0 || cares.Any(c => c.is_cancel)) return false;
            int[] careIds = cares.Select(c => c.id).ToArray();
            var history = await db.careTask.AsTracking().Where(t => careIds.Contains(t.care_id)).ToListAsync();
            if (!HasOnlySafetyWork(history)) return false;
            var tasks = history.Where(t => t.valid == 1).ToList();
            var now = DateTime.Now;
            foreach (var care in cares)
            {
                await CareCardSaleService.ReverseCareUseAsync(db, care, staffId, Scene);
                await CareController.ReverseCareTicketsAsync(db, care, staffId, Scene, Scene);
                await new CoachPricingService(db).ReverseUseAsync("养护", care.id, 0, Scene, now);
                // 同一张次卡可能用于多件装备；先写入本次返次再为下一件重新加载卡。
                await db.SaveChangesAsync();
                if (!tasks.Any(t => t.care_id == care.id && (t.task_name ?? "").Trim() == "发板"))
                    db.careTask.Add(new CareTask { care_id = care.id, task_name = "发板", status = "未开始", sort = 60, create_date = now });
            }
            foreach (var task in tasks.Where(t => (t.task_name ?? "").Trim() != "发板"))
            {
                task.valid = 0; task.update_date = now;
                var taskLog = CoreDataModLog.CreateManualLog("care_task", "valid", task.id, Scene,
                    null, staffId, "1", "0", "全额退款后仅保留发板");
                taskLog.is_manual = 0;
                db.coreDataModLog.Add(taskLog);
            }
            order.closed = 1;
            order.close_date = null;
            order.update_date = now;
            var closeLog = CoreDataModLog.CreateManualLog(OrderCloseHistoryRules.TABLE, OrderCloseHistoryRules.FIELD,
                order.id, Scene, null, staffId, "0", "1", "全额退款且未开始养护，等待发板");
            closeLog.is_manual = 0;
            db.coreDataModLog.Add(closeLog);
            await db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            return true;
        }
        catch
        {
            if (tx != null) { await tx.RollbackAsync(); db.ChangeTracker.Clear(); }
            throw;
        }
    }
}
