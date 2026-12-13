using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 分销商优惠券额度批次与单张分享两张表（coach_coupon_quota_batch / coach_coupon_share）：
/// 建表脚本和 EF 模型必须一一对应（列、长度、唯一索引、回滚脚本）。
/// </summary>
public sealed class CoachCouponQuotaSchemaTests
{
    private static string ReadScript(string fileName)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "snowmeet_ai_doc", "sql", fileName);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        Assert.Fail("需要相邻 snowmeet_ai_doc 仓库里的 sql/" + fileName);
        return "";
    }

    private static ApplicationDBContext ModelOnly() =>
        new(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite("Data Source=:memory:").Options);

    private static Dictionary<string, string> ScriptColumns(string sql, string table)
    {
        var block = Regex.Match(sql, @"CREATE TABLE dbo\." + table + @" \((?<body>.*?)\n\s+\);", RegexOptions.Singleline);
        Assert.True(block.Success, "脚本里没有 " + table + " 的建表语句");
        return Regex.Matches(block.Groups["body"].Value, @"^\s+(?<col>[a-z_]+)\s+(?<type>VARCHAR\(\d+\)|(?:INT|DATETIME|DATE)\b)", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups["col"].Value, m => m.Groups["type"].Value);
    }

    [Theory]
    [InlineData(typeof(CoachCouponQuotaBatch), "coach_coupon_quota_batch")]
    [InlineData(typeof(CoachCouponShare), "coach_coupon_share")]
    public void The_script_creates_exactly_the_columns_the_model_maps(Type clr, string table)
    {
        string sql = ReadScript("2026-12-13_distributor_coupon_quota.sql");
        using var db = ModelOnly();
        var entity = db.Model.FindEntityType(clr)!;
        Assert.Equal(table, entity.GetTableName());
        var script = ScriptColumns(sql, table);
        Assert.Equal(entity.GetProperties().Select(p => p.GetColumnName()).OrderBy(c => c), script.Keys.OrderBy(c => c));
        foreach (var p in entity.GetProperties().Where(p => p.GetMaxLength() != null))
            Assert.Equal("VARCHAR(" + p.GetMaxLength() + ")", script[p.GetColumnName()]);
    }

    [Fact]
    public void The_indexes_and_constraints_in_the_script_match_model_and_are_rerunnable()
    {
        string sql = ReadScript("2026-12-13_distributor_coupon_quota.sql");
        using var db = ModelOnly();
        foreach (var clr in new[] { typeof(CoachCouponQuotaBatch), typeof(CoachCouponShare) })
            foreach (var index in db.Model.FindEntityType(clr)!.GetIndexes())
            {
                string name = index.GetDatabaseName()!;
                Assert.Contains(name, sql);
                Assert.Contains((index.IsUnique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ") + name, sql);
            }
        Assert.Contains("IF OBJECT_ID(N'dbo.coach_coupon_quota_batch', N'U') IS NULL", sql);
        Assert.Contains("IF OBJECT_ID(N'dbo.coach_coupon_share', N'U') IS NULL", sql);
        Assert.Contains("claimed_count <= issued_count AND issued_count <= total_count", sql);
    }

    [Fact]
    public void The_rollback_script_drops_both_tables()
    {
        string sql = ReadScript("2026-12-13_distributor_coupon_quota_rollback.sql");
        Assert.Contains("IF OBJECT_ID(N'dbo.coach_coupon_share', N'U') IS NOT NULL DROP TABLE dbo.coach_coupon_share;", sql);
        Assert.Contains("IF OBJECT_ID(N'dbo.coach_coupon_quota_batch', N'U') IS NOT NULL DROP TABLE dbo.coach_coupon_quota_batch;", sql);
    }
}
