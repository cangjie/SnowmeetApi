using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services;

/// <summary>
/// 多呆餐券（模板 24）在餐饮订单上的核销。券换的是指定菜品或饮品，不抵现金。
/// 核销跟着餐饮明细走：一条明细可以核销多张，核销环节不限同一持券人在本单核销张数（限领仅在租赁/养护自动发券环节控制）。
/// 关联记在 discount 表：amount = 0、ticket_code、order_id、biz_type =「餐饮券」、sub_biz_type =「餐饮明细」、
/// sub_biz_id = 明细编号、member_id = 持券人、staff_id = 经办人、memo = 兑换的菜品。
/// biz_id 必须留空：租赁等业务按 biz_id 取减免，填了会串到别的单上。
/// 改餐饮明细时只作废「餐饮」「餐饮招待」两类减免，这条不受影响。
/// 不改 ticket.order_id：它记的是触发发券的养护/租赁订单，发券靠它防重复。
/// </summary>
public sealed class RestaurantVoucherService(ApplicationDBContext db)
{
    public const string DiscountType = "餐饮券";
    public const string LineType = "餐饮明细";
    private const string Scene = "餐饮订单核销餐券";
    private const string AuditField = "restaurant_voucher";

    public sealed class Voucher
    {
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public string holderName { get; set; } = "";
        public string holderCellTail { get; set; } = "";
        public DateTime? expireDate { get; set; }
    }

    public sealed class Redemption
    {
        public int id { get; set; }
        public int lineId { get; set; }
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public string holderName { get; set; } = "";
        public string holderCellTail { get; set; } = "";
        public string staffName { get; set; } = "";
        public DateTime time { get; set; }
        public string memo { get; set; } = "";
    }

    public sealed class State
    {
        public bool canRedeem { get; set; }
        public string blockReason { get; set; } = "";
        public List<Redemption> redeemed { get; set; } = new();
        public List<Voucher> memberVouchers { get; set; } = new();
    }

    private sealed record Holder(string Name, string CellTail);

    public async Task<State> GetStateAsync(int orderId)
    {
        var order = await FindOrderAsync(orderId);
        var rows = await db.discount.AsNoTracking()
            .Where(d => d.order_id == orderId && d.biz_type == DiscountType && d.valid == 1)
            .OrderBy(d => d.id).ToListAsync();
        var state = new State { blockReason = BlockReason(order) };
        state.canRedeem = state.blockReason.Length == 0;

        // 本单会员自己名下还能用的餐饮券；核销环节不限张数，剩余可用券全部列出。
        var available = new List<Ticket>();
        if (state.canRedeem && order.member_id != null)
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var foodTemplateIds = await db.ticketTemplate.AsNoTracking()
                .Where(tpl => tpl.biz_type == "餐饮")
                .Select(tpl => tpl.id)
                .ToListAsync();
            if (!foodTemplateIds.Contains(FoodVoucherRules.TemplateId))
                foodTemplateIds.Add(FoodVoucherRules.TemplateId);
            available = await db.ticket.AsNoTracking()
                .Where(t => t.member_id == order.member_id && foodTemplateIds.Contains(t.template_id)
                    && t.valid == 1 && t.is_active == 1 && t.used == 0 && t.shared != 1
                    && (t.expire_date == null || t.expire_date >= today)
                    && (t.start_date == null || t.start_date < tomorrow))
                .OrderBy(t => t.expire_date).ThenBy(t => t.code).ToListAsync();
        }

        var codes = rows.Select(r => r.ticket_code!).Distinct().ToList();
        var names = (await db.ticket.AsNoTracking().Where(t => codes.Contains(t.code))
            .Select(t => new { t.code, t.name }).ToListAsync()).ToDictionary(t => t.code.Trim(), t => t.name);
        var staffIds = rows.Where(r => r.staff_id != null).Select(r => r.staff_id!.Value).Distinct().ToList();
        var staffNames = (await db.staff.AsNoTracking().Where(s => staffIds.Contains(s.id))
            .Select(s => new { s.id, s.name }).ToListAsync()).ToDictionary(s => s.id, s => s.name);
        var holders = await HoldersAsync(rows.Select(r => r.member_id).Concat(available.Select(t => t.member_id)));

        state.redeemed = rows.Select(r =>
        {
            var holder = HolderOf(holders, r.member_id);
            return new Redemption
            {
                id = r.id,
                lineId = r.sub_biz_id ?? 0,
                code = r.ticket_code!.Trim(),
                name = names.GetValueOrDefault(r.ticket_code!.Trim()) ?? "多呆一会儿吧餐券",
                holderName = holder.Name,
                holderCellTail = holder.CellTail,
                staffName = r.staff_id != null ? staffNames.GetValueOrDefault(r.staff_id.Value) ?? "" : "",
                time = r.create_date,
                memo = r.memo ?? ""
            };
        }).ToList();
        state.memberVouchers = available.Select(t => ToVoucher(t, HolderOf(holders, t.member_id))).ToList();
        return state;
    }

    /// <summary>扫码后、确认前：查这张券能不能在本单核销，并带出持券人给店员核对。不写任何数据。</summary>
    public async Task<Voucher> CheckAsync(int orderId, int lineId, string? code)
    {
        var order = await FindOrderAsync(orderId);
        Require(BlockReason(order));
        Require(await LineRefuseReasonAsync(orderId, lineId));
        var ticket = await FindTicketAsync(code);
        Require(await RefuseReasonAsync(orderId, ticket));
        var holders = await HoldersAsync(new[] { ticket.member_id });
        return ToVoucher(ticket, HolderOf(holders, ticket.member_id));
    }

    public async Task<State> RedeemAsync(int orderId, int lineId, string? code, string? memo, int staffId)
    {
        var note = (memo ?? "").Trim();
        if (note.Length > 100) throw new InvalidOperationException("兑换内容不能超过100字");
        // 按订单排队（和改、删明细同一把锁）：「明细还在」和券状态检查与写入之间不能插进别的操作。
        await RentAppendOrderLock.Run(db, orderId, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var order = await FindOrderAsync(orderId);
            var ticket = await FindTicketAsync(code);
            // 重复点击或网络重试：这张券已经核销在这条明细上，直接按成功返回。
            if (await db.discount.AnyAsync(d => d.order_id == orderId && d.biz_type == DiscountType && d.valid == 1
                && d.sub_biz_id == lineId && d.ticket_code == ticket.code)) return true;
            Require(BlockReason(order));
            Require(await LineRefuseReasonAsync(orderId, lineId));
            Require(await RefuseReasonAsync(orderId, ticket));

            var now = DateTime.Now;
            var useMemo = "餐饮订单 " + order.code;
            // 带条件更新：同一张券在两张订单上同时核销，只有一边能改到行。
            var changed = await db.ticket
                .Where(t => t.code == ticket.code && t.used == 0 && t.valid == 1 && t.shared != 1)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.used, 1)
                    .SetProperty(t => t.used_time, now)
                    .SetProperty(t => t.use_memo, useMemo));
            if (changed != 1) throw new InvalidOperationException("这张券的状态刚刚变化了，请刷新后重试");

            db.discount.Add(new Discount
            {
                order_id = orderId, ticket_code = ticket.code, amount = 0, biz_type = DiscountType,
                sub_biz_type = LineType, sub_biz_id = lineId,
                member_id = ticket.member_id, staff_id = staffId, memo = note, valid = 1, create_date = now
            });
            db.ticketLog.Add(new TicketLog
            {
                code = ticket.code, sender_open_id = (ticket.open_id ?? "").Trim(), accepter_open_id = "",
                memo = "核销", transact_time = now
            });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", AuditField, orderId, Scene,
                ticket.member_id, staffId, null, ticket.code.Trim(), "核销"));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        });
        return await GetStateAsync(orderId);
    }

    /// <summary>撤销核销：券恢复为未使用。订单作废、改过明细后也允许撤销。</summary>
    public async Task<State> RevokeAsync(int orderId, int redemptionId, int staffId)
    {
        await RentAppendOrderLock.Run(db, orderId, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await FindOrderAsync(orderId);
            var row = await db.discount.AsNoTracking()
                .SingleOrDefaultAsync(d => d.id == redemptionId && d.order_id == orderId && d.biz_type == DiscountType);
            if (row == null) throw new InvalidOperationException("没有找到这条核销记录");
            var now = DateTime.Now;
            var changed = await db.discount.Where(d => d.id == row.id && d.valid == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.valid, 0).SetProperty(d => d.update_date, (DateTime?)now));
            if (changed != 1) return true; // 已经撤销过

            await db.ticket.Where(t => t.code == row.ticket_code && t.used == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.used, 0)
                    .SetProperty(t => t.used_time, (DateTime?)null)
                    .SetProperty(t => t.use_memo, ""));
            var openId = await db.ticket.AsNoTracking().Where(t => t.code == row.ticket_code)
                .Select(t => t.open_id).FirstOrDefaultAsync();
            db.ticketLog.Add(new TicketLog
            {
                code = row.ticket_code!, sender_open_id = (openId ?? "").Trim(), accepter_open_id = "",
                memo = "撤销核销", transact_time = now
            });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", AuditField, orderId, Scene,
                row.member_id, staffId, row.ticket_code!.Trim(), null, "撤销核销"));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        });
        return await GetStateAsync(orderId);
    }

    private async Task<Order> FindOrderAsync(int orderId)
        => await db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.type == "餐饮"
            && o.order_source == RestaurantOrder.OrderSource)
            ?? throw new InvalidOperationException("餐饮订单不存在");

    // 付款完成（或 0 元单已生效）以后才能核销，免得没成交的订单把券用掉。
    private static string BlockReason(Order order)
        => order.valid != 1 ? "订单已失效，不能核销"
            : order.dealed != 1 ? "订单完成收款后才能核销" : "";

    private async Task<Ticket> FindTicketAsync(string? code)
    {
        var value = (code ?? "").Trim();
        if (value.Length == 0 || value.Length > 50) throw new InvalidOperationException("没有识别到券码");
        return await db.ticket.AsNoTracking().FirstOrDefaultAsync(t => t.code == value)
            ?? throw new InvalidOperationException("没有找到这张券");
    }

    private async Task<string> LineRefuseReasonAsync(int orderId, int lineId)
        => await db.restaurantOrder.AnyAsync(x => x.id == lineId && x.order_id == orderId && !x.deleted)
            ? "" : "餐饮明细不存在或已删除";

    /// <summary>这条明细上有没有未撤销的核销；删明细前也要查。</summary>
    public static Task<bool> HasRedemptionAsync(ApplicationDBContext db, int orderId, int lineId)
        => db.discount.AnyAsync(d => d.order_id == orderId && d.biz_type == DiscountType && d.valid == 1
            && d.sub_biz_id == lineId);

    private async Task<string> RefuseReasonAsync(int orderId, Ticket ticket)
    {
        bool isFoodVoucher = ticket.template_id == FoodVoucherRules.TemplateId
            || await db.ticketTemplate.AsNoTracking().AnyAsync(tpl => tpl.id == ticket.template_id && tpl.biz_type == "餐饮");
        if (!isFoodVoucher) return "这不是多呆餐券";
        if (ticket.valid != 1) return "这张券已作废";
        if (ticket.used != 0) return "这张券已经使用过";
        if (ticket.is_active != 1) return "这张券还没有激活";
        if (ticket.shared == 1) return "这张券正在转赠中，请持券人先撤回";
        if (ticket.expire_date != null && ticket.expire_date.Value.Date < DateTime.Today) return "这张券已过期";
        if (ticket.start_date != null && ticket.start_date.Value.Date > DateTime.Today) return "这张券还没到可用日期";
        if (ticket.member_id == null) return "这张券没有持有人，不能核销";
        return "";
    }

    private static void Require(string refuseReason)
    {
        if (refuseReason.Length > 0) throw new InvalidOperationException(refuseReason);
    }

    private async Task<Dictionary<int, Holder>> HoldersAsync(IEnumerable<int?> memberIds)
    {
        var ids = memberIds.Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0) return new();
        var realNames = (await db.member.AsNoTracking().Where(m => ids.Contains(m.id))
            .Select(m => new { m.id, m.real_name }).ToListAsync()).ToDictionary(m => m.id, m => m.real_name);
        var nickNames = (await db.memberProfile.AsNoTracking().Where(m => ids.Contains(m.member_id))
            .Select(m => new { m.member_id, m.nick_name }).ToListAsync()).ToDictionary(m => m.member_id, m => m.nick_name);
        var cells = await db.memberSocialAccount.AsNoTracking()
            .Where(s => ids.Contains(s.member_id) && s.valid == 1 && s.type == MemberSocialAccount.TYPE_CELL && s.num != "")
            .OrderByDescending(s => s.id).Select(s => new { s.member_id, s.num }).ToListAsync();
        return ids.ToDictionary(id => id, id =>
        {
            var name = (nickNames.GetValueOrDefault(id) ?? "").Trim();
            if (name.Length == 0) name = (realNames.GetValueOrDefault(id) ?? "").Trim();
            var cell = (cells.FirstOrDefault(c => c.member_id == id)?.num ?? "").Trim();
            return new Holder(name, cell.Length > 4 ? cell[^4..] : cell);
        });
    }

    private static Holder HolderOf(Dictionary<int, Holder> holders, int? memberId)
        => memberId != null && holders.TryGetValue(memberId.Value, out var holder) ? holder : new Holder("", "");

    private static Voucher ToVoucher(Ticket ticket, Holder holder) => new()
    {
        code = ticket.code.Trim(), name = ticket.name, holderName = holder.Name,
        holderCellTail = holder.CellTail, expireDate = ticket.expire_date
    };
}
