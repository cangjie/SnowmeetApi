using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
using SnowmeetApi.Services.Rent;

namespace SnowmeetApi.Services;

public sealed class RestaurantOnAccountService(ApplicationDBContext db)
{
    public sealed class CreateConfirmResult
    {
        public int id { get; set; }
        public string code { get; set; } = "";
        public string qrText { get; set; } = "";
        public DateTime expireAt { get; set; }
    }

    public sealed class ConfirmStatusResult
    {
        public bool isOnAccount { get; set; }
        public string confirmStatus { get; set; } = "unconfirmed";
        public string? onAccountName { get; set; }
        public DateTime? confirmedAt { get; set; }
        public int? confirmedMemberId { get; set; }
        public string? confirmedMemberName { get; set; }
        public int? confirmedStaffId { get; set; }
        public string? confirmedStaffName { get; set; }
    }

    public sealed class CustomerConfirmView
    {
        public string status { get; set; } = "pending";
        public int orderId { get; set; }
        public string orderCode { get; set; } = "";
        public string tableNo { get; set; } = "";
        public string bizDate { get; set; } = "";
        public decimal totalAmount { get; set; }
        public decimal remainingAmount { get; set; }
        public string? onAccountName { get; set; }
        public string confirmStatus { get; set; } = "unconfirmed";
        public DateTime? confirmedAt { get; set; }
        public bool confirmedBySelf { get; set; }
        public bool customerHasCell { get; set; }
        public string customerMaskedCell { get; set; } = "";
        public List<MeituanOrderViewService.MeituanOrderDetailView> meituanOrders { get; set; } = new();
    }

    public async Task<CreateConfirmResult> CreateConfirmAsync(int orderId, int staffId, CancellationToken ct = default)
    {
        var order = await db.order.AsNoTracking()
            .FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1 && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource, ct);
        if (order == null) throw new InvalidOperationException("餐饮订单不存在");
        if (order.closed == 1) throw new InvalidOperationException("订单已关闭");

        var lines = await db.restaurantOrder.AsNoTracking()
            .Where(r => r.order_id == orderId && !r.deleted)
            .ToListAsync(ct);
        bool isOnAccount = (order.pay_option ?? "").Trim() == "挂账" || lines.Any(r => r.is_on_account);
        if (!isOnAccount) throw new InvalidOperationException("该订单不是挂账订单");
        if (lines.Any(r => r.on_account_confirm_status == "confirmed"))
            throw new InvalidOperationException("该挂账单已确认");

        var now = DateTime.Now;
        var oldPending = await db.restaurantOnAccountConfirm.AsTracking()
            .Where(x => x.order_id == orderId && x.status == "pending")
            .ToListAsync(ct);
        foreach (var old in oldPending) old.status = "expired";

        string code = "oa_" + Guid.NewGuid().ToString("N")[..16];
        var session = new RestaurantOnAccountConfirm
        {
            code = code,
            order_id = orderId,
            staff_id = staffId,
            status = "pending",
            expire_at = now.AddHours(24),
            create_date = now
        };
        db.restaurantOnAccountConfirm.Add(session);
        await db.SaveChangesAsync(ct);

        return new CreateConfirmResult
        {
            id = session.id,
            code = code,
            qrText = "https://mini.snowmeet.top/mapp/recept_checkin?code=" + code,
            expireAt = session.expire_at
        };
    }

    public async Task<ConfirmStatusResult> GetStatusAsync(int orderId, CancellationToken ct = default)
    {
        var order = await db.order.AsNoTracking()
            .FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1 && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource, ct);
        if (order == null) throw new InvalidOperationException("餐饮订单不存在");

        var lines = await db.restaurantOrder.AsNoTracking()
            .Where(r => r.order_id == orderId && !r.deleted)
            .OrderByDescending(r => r.is_original).ThenBy(r => r.id)
            .ToListAsync(ct);
        bool isOnAccount = (order.pay_option ?? "").Trim() == "挂账" || lines.Any(r => r.is_on_account);
        var confirmedLine = lines.FirstOrDefault(r => r.on_account_confirm_status == "confirmed");
        string? memberName = null;
        string? staffName = null;
        if (confirmedLine?.on_account_confirmed_member_id != null)
        {
            memberName = await db.member.AsNoTracking()
                .Where(m => m.id == confirmedLine.on_account_confirmed_member_id.Value)
                .Select(m => m.real_name ?? ("会员#" + m.id))
                .FirstOrDefaultAsync(ct);
        }
        if (confirmedLine?.on_account_confirmed_staff_id != null)
        {
            staffName = await db.staff.AsNoTracking()
                .Where(s => s.id == confirmedLine.on_account_confirmed_staff_id.Value)
                .Select(s => s.name)
                .FirstOrDefaultAsync(ct);
        }
        return new ConfirmStatusResult
        {
            isOnAccount = isOnAccount,
            confirmStatus = confirmedLine != null ? "confirmed" : "unconfirmed",
            onAccountName = lines.Select(r => r.on_account_name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
            confirmedAt = confirmedLine?.on_account_confirmed_at,
            confirmedMemberId = confirmedLine?.on_account_confirmed_member_id,
            confirmedMemberName = memberName,
            confirmedStaffId = confirmedLine?.on_account_confirmed_staff_id,
            confirmedStaffName = staffName
        };
    }

    public async Task<CustomerConfirmView> GetCustomerViewAsync(string code, Member? customer, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("确认码无效");
        var session = await db.restaurantOnAccountConfirm.AsNoTracking()
            .FirstOrDefaultAsync(x => x.code == code.Trim(), ct);
        if (session == null) throw new InvalidOperationException("确认码不存在");

        var order = await db.order.AsNoTracking()
            .FirstOrDefaultAsync(o => o.id == session.order_id && o.valid == 1, ct);
        if (order == null) throw new InvalidOperationException("关联订单不存在");

        var lines = await db.restaurantOrder.AsNoTracking()
            .Where(r => r.order_id == order.id && !r.deleted)
            .OrderByDescending(r => r.is_original).ThenBy(r => r.id)
            .ToListAsync(ct);

        bool isConfirmed = lines.Any(r => r.on_account_confirm_status == "confirmed");
        string status = isConfirmed ? "confirmed"
            : (session.status != "pending" || session.expire_at < DateTime.Now ? "expired" : "pending");

        string tableNo = string.Join("、", lines.Select(l => l.table_no).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct());
        var confirmedLine = lines.FirstOrDefault(r => r.on_account_confirm_status == "confirmed");
        var meituanOrders = await new MeituanOrderViewService(db).GetByOrderIdAsync(order.id, ct);

        string cell = (customer?.cell ?? "").Trim();
        string maskedCell = cell.Length >= 7 ? cell[..3] + "****" + cell[^4..] : cell;

        return new CustomerConfirmView
        {
            status = status,
            orderId = order.id,
            orderCode = order.code ?? ("#" + order.id),
            tableNo = string.IsNullOrWhiteSpace(tableNo) ? "--" : tableNo,
            bizDate = order.biz_date.ToString("yyyy-MM-dd HH:mm"),
            totalAmount = decimal.Round((decimal)order.total_amount, 2),
            remainingAmount = decimal.Round((decimal)(order.paying_amount ?? 0), 2),
            onAccountName = lines.Select(r => r.on_account_name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
            confirmStatus = isConfirmed ? "confirmed" : "unconfirmed",
            confirmedAt = confirmedLine?.on_account_confirmed_at,
            confirmedBySelf = customer != null && confirmedLine?.on_account_confirmed_member_id == customer.id,
            customerHasCell = !string.IsNullOrWhiteSpace(cell),
            customerMaskedCell = maskedCell,
            meituanOrders = meituanOrders
        };
    }

    public async Task<CustomerConfirmView> ConfirmByCustomerAsync(string code, Member customer, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("确认码无效");
        var sessionMeta = await db.restaurantOnAccountConfirm.AsNoTracking()
            .FirstOrDefaultAsync(x => x.code == code.Trim(), ct);
        if (sessionMeta == null) throw new InvalidOperationException("确认码不存在");

        await RentAppendOrderLock.Run(db, sessionMeta.order_id, async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var session = await db.restaurantOnAccountConfirm.AsTracking()
                .SingleAsync(x => x.id == sessionMeta.id, ct);
            var order = await db.order.AsTracking()
                .FirstOrDefaultAsync(o => o.id == session.order_id && o.valid == 1, ct);
            if (order == null || order.closed == 1) throw new InvalidOperationException("订单不存在或已关闭");

            var lines = await db.restaurantOrder.AsTracking()
                .Where(r => r.order_id == order.id && !r.deleted)
                .ToListAsync(ct);

            var alreadyConfirmed = lines.FirstOrDefault(r => r.on_account_confirm_status == "confirmed");
            if (alreadyConfirmed != null)
            {
                if (alreadyConfirmed.on_account_confirmed_member_id == customer.id)
                {
                    await tx.CommitAsync(ct);
                    return true;
                }
                throw new InvalidOperationException("该挂账单已被其他会员确认");
            }
            if (session.status != "pending" || session.expire_at < DateTime.Now)
                throw new InvalidOperationException("确认二维码已失效，请让店员重新出示");

            var now = DateTime.Now;
            order.member_id = customer.id;
            order.staff_id ??= session.staff_id;
            order.wechat_unverified = true;
            if (string.IsNullOrWhiteSpace(order.contact_name) && !string.IsNullOrWhiteSpace(customer.real_name))
                order.contact_name = customer.real_name;
            if (string.IsNullOrWhiteSpace(order.contact_num) && !string.IsNullOrWhiteSpace(customer.cell))
                order.contact_num = customer.cell;

            foreach (var line in lines)
            {
                line.is_on_account = true;
                line.on_account_confirm_status = "confirmed";
                line.on_account_confirmed_at = now;
                line.on_account_confirmed_member_id = customer.id;
                line.on_account_confirmed_staff_id = session.staff_id;
                line.staff_id ??= session.staff_id;
            }

            session.status = "confirmed";
            session.confirmed_member_id = customer.id;
            session.confirmed_at = now;

            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog(
                "Order", "on_account_confirm", order.id, "挂账顾客确认",
                customer.id, session.staff_id, "unconfirmed", "confirmed",
                $"会员#{customer.id} 扫码确认挂账"));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        });

        return await GetCustomerViewAsync(code, customer, ct);
    }
}
