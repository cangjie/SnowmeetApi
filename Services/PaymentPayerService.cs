using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>给成功的付款记录填上付款人「姓名 186****7897」，订单详情显示用。</summary>
public static class PaymentPayerService
{
    public static async Task FillAsync(ApplicationDBContext db, IEnumerable<OrderPayment>? payments)
    {
        var paid = (payments ?? Enumerable.Empty<OrderPayment>())
            .Where(p => p.member_id != null && p.status?.Trim() == OrderPayment.PaymentStatus.支付成功.ToString()).ToList();
        if (paid.Count == 0) return;
        var ids = paid.Select(p => p.member_id!.Value).Distinct().ToList();
        var names = await db.member.AsNoTracking().Where(m => ids.Contains(m.id)).ToDictionaryAsync(m => m.id, m => m.real_name);
        var cells = await db.memberSocialAccount.AsNoTracking()
            .Where(a => ids.Contains(a.member_id) && a.valid == 1 && a.type.Trim() == MemberSocialAccount.TYPE_CELL)
            .OrderByDescending(a => a.id).Select(a => new { a.member_id, a.num }).ToListAsync();
        foreach (var p in paid)
        {
            var id = p.member_id!.Value;
            var name = names.GetValueOrDefault(id)?.Trim() ?? "";
            var cell = cells.FirstOrDefault(c => c.member_id == id && !string.IsNullOrWhiteSpace(c.num))?.num.Trim() ?? "";
            if (cell.Length >= 7) cell = cell[..3] + "****" + cell[^4..];
            var text = (name + " " + cell).Trim();
            p.payer_text = text.Length > 0 ? text : "会员 " + id;
        }
    }
}
