using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

/// <summary>
/// 调用方开着事务时，新品牌要在单独的连接上写完就提交：生产库没开快照读，写在调用方事务里的话，
/// 新品牌那一行要到事务提交才放开，期间读品牌表的请求全部排队，两个可串行化事务各建一个品牌还会死锁。
/// </summary>
public class BrandWriterConnectionTests
{
    // 可延迟开始的 SQLite 事务，另一条连接才写得进去
    private const IsolationLevel Deferred = IsolationLevel.ReadUncommitted;

    private static async Task<int?> Committed(CoachFixture f, string name)
        => (await BrandCatalog.LoadAsync(f.NewContext())).Resolve("单板", name)?.id;

    [Fact]
    public async Task 开着事务时新品牌单独提交_调用方回滚品牌仍在()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        db.BrandConnectionFactory = () => new SqliteConnection(f.Connection.ConnectionString);
        await using var tx = await db.Database.BeginTransactionAsync(Deferred);

        var created = await BrandWriter.FindOrCreateAsync(db, "单板", "SeparateAsync", "单独", 9);
        var createdSync = BrandWriter.FindOrCreate(db, "单板", "SeparateSync", null, null);
        await tx.RollbackAsync();

        Assert.NotNull(created);
        Assert.NotNull(createdSync);
        Assert.Equal(created!.id, await Committed(f, "SeparateAsync"));
        Assert.Equal(createdSync!.id, await Committed(f, "SeparateSync"));
        var row = await f.NewContext().brand.SingleAsync(b => b.id == created.id);
        Assert.Equal(("单板", "SeparateAsync", "单独", (int?)9), (row.brand_type, row.brand_name, row.chinese_name, row.staff_id));
        Assert.Null((await f.NewContext().brand.SingleAsync(b => b.id == createdSync.id)).staff_id);
    }

    [Fact]
    public async Task 单独连接写不进去_很快放弃_不改在调用方事务里插_调用方照常提交()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        db.BrandConnectionFactory = () => new SqliteConnection(f.Connection.ConnectionString);
        // 默认的可串行化事务在 SQLite 里一开始就占住写锁，另一条连接写不进去
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var watch = Stopwatch.StartNew();
        var created = await BrandWriter.FindOrCreateAsync(db, "单板", "Blocked", null, 9);
        watch.Stop();
        await tx.CommitAsync();

        Assert.Null(created);
        Assert.Null(await Committed(f, "Blocked"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "等锁超过 15 秒：" + watch.Elapsed);
    }

    private static ApplicationDBContext SqlServerContext() => new(new DbContextOptionsBuilder<ApplicationDBContext>()
        .UseSqlServer("Server=unused;Database=unused;Integrated Security=true").Options);

    [Fact]
    public async Task SqlServer开着事务_另开一条用同一连接串的连接()
    {
        await using var db = SqlServerContext();
        await using var separate = BrandWriter.SeparateConnection(db, inTransaction: true);
        var sqlConnection = Assert.IsType<SqlConnection>(separate);
        Assert.NotSame(db.Database.GetDbConnection(), sqlConnection);
        Assert.Equal(db.Database.GetConnectionString(), sqlConnection.ConnectionString);
    }

    [Fact]
    public async Task 没开事务_或没有钩子的SQLite_就用调用方的连接()
    {
        await using var db = SqlServerContext();
        Assert.Null(BrandWriter.SeparateConnection(db, inTransaction: false));
        await using var f = await CoachFixture.Create();
        Assert.Null(BrandWriter.SeparateConnection(f.NewContext(), inTransaction: true));
    }
}
