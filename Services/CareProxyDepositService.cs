using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services
{
    /// <summary>
    /// 养护单「他人储值支付」的共用规则（2026-12-26 用户定）：
    /// 选了之后视同支付成功、可以开工；付清前不能取板；没动工才能取消；一个人的储值不够，别人可以接着用储值付（2026-12-27 用户定），差额也可以由订单会员自己付；餐券付清后才发。
    /// </summary>
    public static class CareProxyDepositService
    {
        public const string Scene = "他人储值支付";
        public const string PendingStatus = "待他人支付";
        public const string UnpaidPickMessage = "订单还没付清，不能取板";

        public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        public static Task<bool> ExistsAsync(ApplicationDBContext db, int orderId)
            => db.careProxyDeposit.AsNoTracking().AnyAsync(p => p.order_id == orderId);

        /// <summary>选了他人储值支付、还没付清。</summary>
        public static Task<bool> IsPendingAsync(ApplicationDBContext db, int orderId)
            => (from p in db.careProxyDeposit.AsNoTracking()
                join o in db.order.AsNoTracking() on p.order_id equals o.id
                where p.order_id == orderId && o.dealed != 1
                select p.id).AnyAsync();

        /// <summary>给养护单填 careProxyDeposit。调用前订单的 payments 要已加载。</summary>
        public static async Task FillAsync(ApplicationDBContext db, IEnumerable<Models.Order> orders)
        {
            var cares = orders.Where(o => o.type == "养护").ToList();
            if (cares.Count == 0) return;
            var ids = cares.Select(o => o.id).ToList();
            var rows = await db.careProxyDeposit.AsNoTracking().Where(p => ids.Contains(p.order_id)).ToDictionaryAsync(p => p.order_id);
            if (rows.Count == 0) return;
            var deposits = cares.Where(o => rows.ContainsKey(o.id)).ToDictionary(o => o.id, o => (o.payments ?? new List<OrderPayment>())
                .Where(p => p.is_proxy_pay && p.valid == 1 && p.status == "支付成功" && p.pay_method == CareDepositPartService.DepositPayMethod)
                .OrderBy(p => p.id).ToList());
            var payerIds = deposits.Values.SelectMany(d => d).Where(p => p.member_id != null).Select(p => p.member_id!.Value).Distinct().ToList();
            var payers = await db.member.AsNoTracking().Include(m => m.memberSocialAccounts)
                .Where(m => payerIds.Contains(m.id)).ToDictionaryAsync(m => m.id);
            foreach (var order in cares)
            {
                if (!rows.TryGetValue(order.id, out var row)) continue;
                var paid = deposits[order.id];
                order.careProxyDeposit = new CareProxyDepositInfo
                {
                    token = row.token,
                    settled = order.dealed == 1,
                    depositPaid = Math.Round(paid.Sum(p => p.amount), 2, MidpointRounding.AwayFromZero),
                    remaining = order.dealed == 1 ? 0 : Math.Round(order.paying_amount ?? 0, 2, MidpointRounding.AwayFromZero),
                    payers = paid.Select(p => new CareProxyPayer { memberId = p.member_id, amount = p.amount,
                        text = p.member_id != null && payers.TryGetValue(p.member_id.Value, out var m) ? MemberText(m) : "" }).ToList(),
                };
            }
        }

        /// <summary>「姓名 186****7897」；都没有时返回空串。</summary>
        public static string MemberText(Member? member)
        {
            if (member == null) return "";
            string cell = (member.cell ?? "").Trim();
            if (cell.Length >= 7) cell = cell[..3] + "****" + cell[^4..];
            return ((member.real_name ?? "").Trim() + " " + cell).Trim();
        }

        /// <summary>
        /// 没付清时拦住会让装备离店的操作，返回提示；不拦返回 null。
        /// 发板、寄快递一律拦；取消养护只允许这件装备还没动工（安全检查不算）。
        /// </summary>
        public static async Task<string?> TaskBlockedMessageAsync(ApplicationDBContext db, int orderId, CareTask task,
            string status, string? dealMethod, bool isCancel)
        {
            string name = (task.task_name ?? "").Trim();
            bool release = name == "发板" && (status == "已完成" || status == "强行中止");
            bool express = name == "寄存或快递" && status == "已完成" && (dealMethod ?? "").Contains("快递");
            if (!release && !express) return null;
            if (!await IsPendingAsync(db, orderId)) return null;
            if (express) return "订单还没付清，不能寄出";
            if (!isCancel) return UnpaidPickMessage;
            var tasks = await db.careTask.AsNoTracking().Where(t => t.care_id == task.care_id && t.valid == 1).ToListAsync();
            return CareRefundClosureService.HasOnlySafetyWork(tasks) ? null : "已经开始养护，付清后才能取消";
        }
    }
}
