using System;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>店员代付：付款的是店员，订单归输入的手机号对应的会员。目前只有餐饮在用，查会员、建会员与订单类型无关。</summary>
public static class PayForMemberService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>空串表示不代付；格式不对时抛 InvalidOperationException</summary>
    public static string? NormalizePhone(string? phone)
    {
        var value = (phone ?? "").Trim();
        if (value.Length == 0) return null;
        if (!Regex.IsMatch(value, @"^1[3-9][0-9]{9}$")) throw new InvalidOperationException("请输入正确的手机号");
        return value;
    }

    public static async Task<Member?> FindAsync(ApplicationDBContext db, string phone) => await (
        from a in db.memberSocialAccount.AsNoTracking()
        join m in db.member.AsNoTracking() on a.member_id equals m.id
        where a.valid == 1 && a.type.Trim() == MemberSocialAccount.TYPE_CELL && a.num.Trim() == phone
            && m.valid == 1 && m.merge_id == null
        orderby a.id descending
        select m).FirstOrDefaultAsync();

    /// <summary>找到手机号对应的会员，没有就新建一个。同一手机号同时来两次也只建一个</summary>
    public static async Task<int> EnsureAsync(ApplicationDBContext db, string phone, string source)
    {
        await Gate.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            if (db.Database.IsSqlServer())
            {
                var resource = "pay-for-member:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(phone)));
                await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
EXEC @r = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=15000;
IF @r < 0 THROW 51010, N'会员操作繁忙，请重试', 1;");
            }
            var found = await FindAsync(db, phone);
            if (found == null)
            {
                found = new Member { real_name = "", gender = "", source = source, valid = 1 };
                db.member.Add(found);
                await db.SaveChangesAsync();
                db.memberSocialAccount.Add(new MemberSocialAccount { member_id = found.id, type = MemberSocialAccount.TYPE_CELL, num = phone, valid = 1 });
                await db.SaveChangesAsync();
            }
            await tx.CommitAsync();
            return found.id;
        }
        finally { Gate.Release(); }
    }
}
