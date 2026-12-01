using System.Data;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public sealed class BrandSqlServerSmokeFactAttribute : FactAttribute
{
    public BrandSqlServerSmokeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BRAND_SQLSERVER_SMOKE")))
            Skip = "只在上线步骤 1b、给了连接串时，对已经加好列的 SQL Server 做只读核对";
    }
}

/// <summary>
/// SQLite 测不出来的两件事，在真库上核对（只读，全程不保存）：没开 MARS 时读品牌名不报错；
/// 可串行化事务里读完，本会话在品牌表和旧名字表上不留锁。
/// </summary>
public class BrandSqlServerSmokeTests
{
    [BrandSqlServerSmokeFact]
    public async Task 真库上读品牌名不报错_事务里读完不在品牌表上留锁()
    {
        var options = new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable("BRAND_SQLSERVER_SMOKE")!)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
        await using var db = new ApplicationDBContext(options);

        async Task ReadOrderData()
        {
            await db.care.Include(c => c.order).OrderByDescending(c => c.id).Take(20).ToListAsync();
            await db.order.Where(o => o.type == "养护").Include(o => o.cares).AsSplitQuery().OrderByDescending(o => o.id).Take(5).ToListAsync();
        }

        await ReadOrderData();
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            await ReadOrderData();
            var locks = await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM sys.dm_tran_locks l LEFT JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id " +
                "WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID() AND (" +
                "(l.resource_type = 'OBJECT' AND l.resource_associated_entity_id IN (OBJECT_ID(N'dbo.brand_list'), OBJECT_ID(N'dbo.brand_alias'))) " +
                "OR p.object_id IN (OBJECT_ID(N'dbo.brand_list'), OBJECT_ID(N'dbo.brand_alias')))").ToListAsync();
            Assert.Equal(0, locks.Single());
            await tx.RollbackAsync();
        }
        await db.memberEquipment.OrderByDescending(e => e.id).Take(20).ToListAsync();
        await db.punchCard.OrderByDescending(c => c.id).Take(20).ToListAsync();
        Assert.True(db.CatalogLoads > 0);
    }
}
