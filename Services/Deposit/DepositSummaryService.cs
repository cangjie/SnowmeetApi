using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services.Deposit
{
    // 调用方在同一事务中先锁会员，再写流水并调用 RecalculateLockedAsync。
    // 用会员锁覆盖多账户扣款、充值新建账户及后台重算；SQL Server 锁跨进程生效。
    public sealed class DepositSummaryService
    {
        private readonly ApplicationDBContext _db;
        public DepositSummaryService(ApplicationDBContext db) => _db = db;

        public static Task LockMemberAsync(ApplicationDBContext db, int memberId) =>
            CareCardSaleService.LockAsync(db, "deposit-member:" + memberId);

        public async Task<int> RecalculateMemberAsync(int memberId, string scene, int? staffId = null, CancellationToken ct = default)
        {
            await using var tx = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            await LockMemberAsync(_db, memberId);
            int changed = await RecalculateLockedAsync(memberId, scene, staffId, ct);
            if (tx != null) await tx.CommitAsync(ct);
            return changed;
        }

        public async Task<int> RecalculateLockedAsync(int memberId, string scene, int? staffId = null, CancellationToken ct = default)
        {
            if (_db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("储值汇总必须在持有会员锁的事务中执行");
            var accounts = await _db.depositAccount.AsTracking()
                .Where(a => a.member_id == memberId && a.valid == 1).OrderBy(a => a.id).ToListAsync(ct);
            int changed = 0;
            foreach (var account in accounts)
            {
                var rows = await _db.depositBalance.AsNoTracking()
                    .Where(b => b.deposit_id == account.id && b.valid == 1)
                    .Select(b => b.amount).ToListAsync(ct);
                double income = Math.Round(rows.Where(x => x > 0).Sum(), 2);
                double consume = Math.Round(-rows.Where(x => x < 0).Sum(), 2);
                bool different = false;
                if (Math.Abs(account.income_amount - income) > 0.001)
                {
                    Log(account, "income_amount", account.income_amount, income, scene, staffId);
                    account.income_amount = income;
                    different = true;
                }
                if (Math.Abs(account.consume_amount - consume) > 0.001)
                {
                    Log(account, "consume_amount", account.consume_amount, consume, scene, staffId);
                    account.consume_amount = consume;
                    different = true;
                }
                if (different) { account.update_date = DateTime.Now; changed++; }
            }
            await _db.SaveChangesAsync(ct);
            return changed;
        }

        private void Log(DepositAccount account, string field, double before, double after, string scene, int? staffId)
        {
            _db.coreDataModLog.Add(new CoreDataModLog {
                table_name = "deposit_account", field_name = field, key_value = account.id,
                member_id = account.member_id, staff_id = staffId, scene = scene,
                prev_value = before.ToString("0.00", CultureInfo.InvariantCulture),
                current_value = after.ToString("0.00", CultureInfo.InvariantCulture), create_date = DateTime.Now
            });
        }

        public async Task<(int members, int changed)> RecalculateAllAsync(CancellationToken ct = default)
        {
            var ids = await _db.depositAccount.AsNoTracking().Where(a => a.valid == 1)
                .Select(a => a.member_id).Distinct().OrderBy(id => id).ToListAsync(ct);
            int changed = 0;
            foreach (int id in ids)
                changed += await RecalculateMemberAsync(id, "储值每日流水汇总", null, ct);
            return (ids.Count, changed);
        }
    }
}
