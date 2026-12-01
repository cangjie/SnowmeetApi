using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;

namespace SnowmeetApi.Tests;

/// <summary>
/// 会写数据的真库测试只许连临时还原出来的库。临时库和正式库在同一台服务器、用同一个账号，库名是唯一的区别：
/// 连接串里的库名、连上以后服务器报的库名，两道都要是同一个以 _rt 结尾的名字。报错里不带连接串（里面有密码）。
/// </summary>
internal static class BrandCopyDatabase
{
    internal const string EnvironmentVariable = "BRAND_SQLSERVER_COPY";
    private const string Suffix = "_rt";

    /// <summary>返回连接串实际会连的库名；不是临时库就抛异常。</summary>
    internal static string CheckName(string? connectionString)
    {
        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connectionString ?? ""); }
        catch (Exception e) when (e is ArgumentException or FormatException or KeyNotFoundException)
        {
            // 原异常不带出来：里面可能引用连接串的内容
            throw new InvalidOperationException("拒绝运行：临时库连接串格式不对");
        }
        // 附加数据文件能让一个临时库名指到别的库文件上
        if (!string.IsNullOrEmpty(builder.AttachDBFilename))
            throw new InvalidOperationException("拒绝运行：临时库连接串不能带 AttachDbFilename");
        if (!IsCopyName(builder.InitialCatalog))
            throw new InvalidOperationException($"拒绝运行：库名「{builder.InitialCatalog}」不是以 {Suffix} 结尾的临时库");
        return builder.InitialCatalog;
    }

    internal static void CheckServerName(string expected, string actual)
    {
        if (!IsCopyName(actual) || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"拒绝运行：要连临时库「{expected}」，服务器报的是「{actual}」");
    }

    /// <summary>配置和生产一致（见 Startup）：默认不跟踪；超时短一些，被锁住时尽快失败。</summary>
    internal static ApplicationDBContext NewContext(string connectionString)
    {
        CheckName(connectionString);
        return new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlServer(connectionString, o => o.CommandTimeout(60))
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
    }

    private static bool IsCopyName(string name) => name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);
}
