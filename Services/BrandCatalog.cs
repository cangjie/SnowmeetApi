using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>
/// 一次读到的品牌表和旧名字。认品牌、按编号取名字都走它（规则见 <see cref="BrandMatchRules"/>）。
/// 不跨请求缓存：改名、合并后的下一次查询就要读到新名字。
/// </summary>
public class BrandCatalog
{
    private readonly Dictionary<int, Brand> _byId = new();
    private readonly Dictionary<string, Brand> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _byAlias = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BrandAlias> _aliases;

    public BrandCatalog(IEnumerable<Brand> brands, IEnumerable<BrandAlias> aliases)
    {
        foreach (var brand in brands) Add(brand);
        _aliases = aliases.OrderBy(a => a.id).ToList();
        foreach (var alias in _aliases) _byAlias.TryAdd(Key(alias.brand_type, alias.alias_name), alias.brand_id);
    }

    public void Add(Brand brand)
    {
        _byId[brand.id] = brand;
        // 去掉首尾空格后重名的，认编号小的那个
        string key = Key(brand.brand_type, brand.brand_name);
        if (!_byName.TryGetValue(key, out var current) || brand.id <= current.id) _byName[key] = brand;
    }

    public Brand? Find(int? id) => id != null && _byId.TryGetValue(id.Value, out var brand) ? brand : null;

    /// <summary>按装备类型和品牌文字认品牌：先对现在的英文名，再对旧名字；认不出返回 null。</summary>
    public Brand? Resolve(string? equipment, string? brandText)
    {
        if (!BrandMatchRules.IsSkiType(equipment)) return null;
        string? english = BrandMatchRules.EnglishName(brandText);
        if (english == null) return null;
        string key = Key(equipment, english);
        if (_byName.TryGetValue(key, out var brand)) return brand;
        return _byAlias.TryGetValue(key, out int id) ? Find(id) : null;
    }

    /// <summary>有认得的编号就用品牌现在的名字，否则用原来的文字。</summary>
    public string? Display(int? brandId, string? text) => Find(brandId)?.displayedName ?? text;

    /// <summary>两段品牌文字是不是同一个品牌：写法相同（不计首尾空格、大小写），或认出同一个品牌。</summary>
    public bool SameBrand(string? equipment, string? a, string? b)
    {
        if (string.Equals((a ?? "").Trim(' '), (b ?? "").Trim(' '), StringComparison.OrdinalIgnoreCase)) return true;
        var first = Resolve(equipment, a);
        return first != null && first.id == Resolve(equipment, b)?.id;
    }

    /// <summary>保存前把传来的品牌文字归一：没换品牌就保持原文字；换了且认得出就用该品牌现在的名字；认不出照传来的。</summary>
    public string? Canonical(string? equipment, string? originalEquipment, string? originalText, string? incomingText)
    {
        bool sameType = (equipment ?? "").Trim(' ') == (originalEquipment ?? "").Trim(' ');
        if (sameType && SameBrand(equipment, originalText, incomingText)) return originalText;
        return Resolve(equipment, incomingText)?.displayedName ?? incomingText;
    }

    /// <summary>按文字搜品牌：现在的名字或任一旧名字包含它。</summary>
    public List<int> SearchIds(string query)
        => _byId.Values.Where(b => Contains(b.displayedName, query)).Select(b => b.id)
            .Concat(_aliases.Where(a => Contains(a.alias_name, query) && _byId.ContainsKey(a.brand_id)).Select(a => a.brand_id))
            .Distinct().OrderBy(id => id).ToList();

    // ---------- 读库。认品牌要读品牌表的地方都走这里 ----------

    // 支付、内部开单跑在可串行化事务里：生产上读这两张表要降到读已提交，否则整张表被锁到事务结束，两单同时建品牌就死锁
    private static string BrandSql(bool sqlServer) =>
        "SELECT id, brand_type, brand_name, chinese_name, origin, staff_id, create_date, hidden FROM brand_list" + Hint(sqlServer);
    private static string AliasSql(bool sqlServer) =>
        "SELECT id, brand_type, alias_name, brand_id FROM brand_alias" + Hint(sqlServer);
    private static string Hint(bool sqlServer) => sqlServer ? " WITH (READCOMMITTED)" : "";

    public static async Task<BrandCatalog> LoadAsync(DbConnection connection, DbTransaction? transaction, bool sqlServer, CancellationToken ct = default)
    {
        var brands = new List<Brand>();
        var aliases = new List<BrandAlias>();
        await using (var command = Command(connection, transaction, BrandSql(sqlServer)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) brands.Add(ReadBrand(reader));
        await using (var command = Command(connection, transaction, AliasSql(sqlServer)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) aliases.Add(ReadAlias(reader));
        return new BrandCatalog(brands, aliases);
    }

    internal static BrandCatalog Load(DbConnection connection, DbTransaction? transaction, bool sqlServer)
    {
        var brands = new List<Brand>();
        var aliases = new List<BrandAlias>();
        using (var command = Command(connection, transaction, BrandSql(sqlServer)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) brands.Add(ReadBrand(reader));
        using (var command = Command(connection, transaction, AliasSql(sqlServer)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) aliases.Add(ReadAlias(reader));
        return new BrandCatalog(brands, aliases);
    }

    /// <summary>用这个上下文的连接和事务读。</summary>
    public static async Task<BrandCatalog> LoadAsync(ApplicationDBContext db, CancellationToken ct = default)
    {
        db.CatalogLoads++;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            return await LoadAsync(db.Database.GetDbConnection(), db.Database.CurrentTransaction?.GetDbTransaction(),
                db.Database.IsSqlServer(), ct);
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public static BrandCatalog Load(ApplicationDBContext db)
    {
        db.CatalogLoads++;
        db.Database.OpenConnection();
        try
        {
            return Load(db.Database.GetDbConnection(), db.Database.CurrentTransaction?.GetDbTransaction(), db.Database.IsSqlServer());
        }
        finally { db.Database.CloseConnection(); }
    }

    /// <summary>按配置里的连接串另开一条（还没打开的）连接，不参与调用方的事务；配置里没有连接串返回 null。</summary>
    internal static DbConnection? NewConnection(ApplicationDBContext db)
    {
        // 用配置里的连接串：打开过的 SQL Server 连接，连接串里的密码会被去掉
        string? connectionString = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>()).ConnectionString;
        if (string.IsNullOrEmpty(connectionString)) return null;
        var connection = DbProviderFactories.GetFactory(db.Database.GetDbConnection())!.CreateConnection()!;
        connection.ConnectionString = connectionString;
        return connection;
    }

    internal static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static Brand ReadBrand(DbDataReader r) => new()
    {
        id = r.GetInt32(0),
        brand_type = Text(r, 1),
        brand_name = Text(r, 2),
        chinese_name = Text(r, 3),
        origin = Text(r, 4),
        staff_id = r.IsDBNull(5) ? null : r.GetInt32(5),
        create_date = r.IsDBNull(6) ? default : r.GetDateTime(6),
        hidden = !r.IsDBNull(7) && r.GetBoolean(7)
    };

    private static BrandAlias ReadAlias(DbDataReader r)
        => new() { id = r.GetInt32(0), brand_type = Text(r, 1), alias_name = Text(r, 2), brand_id = r.GetInt32(3) };

    private static string Text(DbDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static string Key(string? type, string? name) => (type ?? "").Trim(' ') + "\n" + (name ?? "").Trim(' ');
    private static bool Contains(string? value, string query) => value != null && value.Contains(query, StringComparison.OrdinalIgnoreCase);
}
