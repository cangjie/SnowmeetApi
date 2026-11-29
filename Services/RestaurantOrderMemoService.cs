using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services;

public sealed class RestaurantOrderMemoService(ApplicationDBContext db)
{
    public sealed record MemoHistory(int id, string previous, string current, int? staffId, string staffName, DateTime time);

    public async Task<string> UpdateAsync(int orderId, string memo, string expectedMemo, int staffId)
    {
        if (memo == null || expectedMemo == null) throw new InvalidOperationException("备注内容无效");
        memo = memo.Trim();
        if (memo.Length > 200) throw new InvalidOperationException("备注不能超过200字");
        return await RentAppendOrderLock.Run(db, orderId, async () =>
        {
            var order = await db.order.AsTracking().SingleOrDefaultAsync(o => o.id == orderId && o.valid == 1 && o.type == "餐饮");
            if (order == null) throw new InvalidOperationException("餐饮订单不存在或已失效");
            var previous = order.memo ?? "";
            if (previous != expectedMemo) throw new InvalidOperationException("备注已被修改，请刷新订单后重试");
            if (previous == memo) return memo;
            order.memo = memo;
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "memo", orderId, "餐饮订单详情修改备注", null, staffId, previous, memo, null));
            await db.SaveChangesAsync();
            return memo;
        });
    }

    public async Task<List<MemoHistory>> GetHistoryAsync(int orderId)
    {
        if (!await db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1 && o.type == "餐饮"))
            throw new InvalidOperationException("餐饮订单不存在或已失效");
        var logs = await db.coreDataModLog.AsNoTracking().Include(l => l.staff)
            .Where(l => (l.table_name == "Order" || l.table_name == "order") && l.field_name == "memo" && l.key_value == orderId)
            .OrderByDescending(l => l.create_date).ThenByDescending(l => l.id).ToListAsync();
        return logs.Select(l => new MemoHistory(l.id, l.prev_value ?? "", l.current_value ?? "", l.staff_id,
            !string.IsNullOrWhiteSpace(l.staff?.name) ? l.staff.name.Trim() : l.staff_id.HasValue ? "员工#" + l.staff_id : "系统", l.create_date)).ToList();
    }
}
