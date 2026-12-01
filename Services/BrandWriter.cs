using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>
/// 新建品牌只走这里（开单、装备管理、手动新增、旧系统入口）：先认现名和旧名字（含隐藏），认到用现成的，认不到才插入。
/// 用 SQL 直接插入，跟踪器里不留品牌对象；建不了返回 null，不让调用方的保存失败。
/// 调用方没开事务时用它的连接；开着事务时另开连接单独提交（见 SeparateConnection）。
/// </summary>
public static class BrandWriter
{
    // brand_list 的英文名、中文名都是 varchar(50)
    private const int NameBytes = 50;
    // 单开的连接等锁最多这么久；超时就按文字保存，不拖住开单和支付
    private const int SeparateTimeoutSeconds = 5;

    /// <summary>英文名、中文名按传入原样插入。装备不是单双板、英文名没填 / 是占位 / 带「/」、超长或写库失败时返回 null。</summary>
    public static async Task<Brand?> FindOrCreateAsync(ApplicationDBContext db, string? equipment, string? english, string? chinese,
        int? staffId, CancellationToken ct = default)
        => Acceptable(equipment, english, chinese)
            ? await FindOrCreateAsync(db, await BrandCatalog.LoadAsync(db, ct), equipment!, english!, chinese, staffId, ct)
            : null;

    public static Brand? FindOrCreate(ApplicationDBContext db, string? equipment, string? english, string? chinese, int? staffId)
        => Acceptable(equipment, english, chinese)
            ? FindOrCreate(db, BrandCatalog.Load(db), equipment!, english!, chinese, staffId)
            : null;

    /// <summary>调用方手上已经有品牌清单时用：新建的品牌会加进这份清单。</summary>
    internal static async Task<Brand?> FindOrCreateAsync(ApplicationDBContext db, BrandCatalog catalog, string equipment,
        string english, string? chinese, int? staffId, CancellationToken ct)
    {
        if (!Acceptable(equipment, english, chinese)) return null;
        if (catalog.Resolve(equipment, english) is { } known) return known;
        // InvalidOperationException：单开连接时连接池取不到连接
        try { await InsertAsync(db, Insert(equipment, english, chinese, staffId), ct); }
        catch (Exception ex) when (ex is DbException or InvalidOperationException) { Log(equipment, english, ex); }
        // 插入成功要取新编号；插入失败多半是别人刚建了同一个，同样重读一次
        try { return Remember(catalog, (await BrandCatalog.LoadAsync(db, ct)).Resolve(equipment, english)); }
        catch (DbException ex) { Log(equipment, english, ex); return null; }
    }

    internal static Brand? FindOrCreate(ApplicationDBContext db, BrandCatalog catalog, string equipment,
        string english, string? chinese, int? staffId)
    {
        if (!Acceptable(equipment, english, chinese)) return null;
        if (catalog.Resolve(equipment, english) is { } known) return known;
        try { InsertNow(db, Insert(equipment, english, chinese, staffId)); }
        catch (Exception ex) when (ex is DbException or InvalidOperationException) { Log(equipment, english, ex); }
        try { return Remember(catalog, BrandCatalog.Load(db).Resolve(equipment, english)); }
        catch (DbException ex) { Log(equipment, english, ex); return null; }
    }

    /// <summary>调用方开着事务时，写品牌另开的连接；返回 null 表示就用调用方的连接。</summary>
    internal static DbConnection? SeparateConnection(ApplicationDBContext db, bool inTransaction)
    {
        if (!inTransaction) return null;
        if (db.BrandConnectionFactory != null) return db.BrandConnectionFactory();
        // SQLite 同一时间只能有一个写入方，另开连接会和调用方互相挡住
        return db.Database.IsSqlServer() ? BrandCatalog.NewConnection(db) : null;
    }

    // 写在调用方事务里的话，新品牌那一行要到事务提交才放开：生产库没开快照读，期间读品牌表的请求全部排队，
    // 两个可串行化事务各建一个品牌还会死锁。所以单开连接、写完就提交（调用方回滚，品牌会留着）。
    // 单开的连接写不进去也不退回事务里写：重读不到就返回 null，这条记录按文字保存。
    private static async Task InsertAsync(ApplicationDBContext db, FormattableString insert, CancellationToken ct)
    {
        await using var separate = SeparateConnection(db, db.Database.CurrentTransaction != null);
        if (separate == null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(insert, ct);
            return;
        }
        await separate.OpenAsync(ct);
        await using var command = InsertCommand(separate, insert);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void InsertNow(ApplicationDBContext db, FormattableString insert)
    {
        using var separate = SeparateConnection(db, db.Database.CurrentTransaction != null);
        if (separate == null)
        {
            db.Database.ExecuteSqlInterpolated(insert);
            return;
        }
        separate.Open();
        using var command = InsertCommand(separate, insert);
        command.ExecuteNonQuery();
    }

    private static DbCommand InsertCommand(DbConnection connection, FormattableString insert)
    {
        var names = new object[insert.ArgumentCount];
        for (int i = 0; i < names.Length; i++) names[i] = "@p" + i;
        var command = BrandCatalog.Command(connection, null, string.Format(insert.Format, names));
        command.CommandTimeout = SeparateTimeoutSeconds;
        for (int i = 0; i < names.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p" + i;
            object? value = insert.GetArgument(i);
            // 只有 staff_id 会是空
            if (value == null) parameter.DbType = DbType.Int32;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    private static bool Acceptable(string? equipment, string? english, string? chinese)
    {
        string name = (english ?? "").Trim(' ');
        return BrandMatchRules.IsSkiType(equipment) && name.Length > 0 && !name.Contains('/') && !BrandMatchRules.IsPlaceholder(name)
            && BrandMatchRules.ByteLength(english!) <= NameBytes && BrandMatchRules.ByteLength(chinese ?? "") <= NameBytes;
    }

    // id 是自增列、hidden 有默认值，都不写；origin 和 create_date 没有可靠的默认值，要写
    private static FormattableString Insert(string equipment, string english, string? chinese, int? staffId)
        => $"INSERT INTO brand_list (brand_type, brand_name, chinese_name, origin, staff_id, create_date) VALUES ({equipment.Trim(' ')}, {english}, {chinese ?? ""}, {""}, {staffId}, {DateTime.Now})";

    private static Brand? Remember(BrandCatalog catalog, Brand? brand)
    {
        if (brand != null) catalog.Add(brand);
        return brand;
    }

    private static void Log(string equipment, string english, Exception ex)
        => Console.WriteLine("新建品牌失败 " + equipment + " " + english + " " + ex.Message);
}
