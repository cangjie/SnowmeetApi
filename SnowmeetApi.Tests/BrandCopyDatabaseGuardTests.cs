namespace SnowmeetApi.Tests;

/// <summary>
/// 会写数据的真库测试连的临时库和正式库在同一台服务器、用同一个账号，库名是唯一的区别。
/// 这里核对挡住连错库的那道检查。
/// </summary>
public class BrandCopyDatabaseGuardTests
{
    private const string Rest = ";Server=db.example;User Id=sa;Password=Secret-123";

    [Theory]
    [InlineData("Database=snowmeet_brandtest_rt", "snowmeet_brandtest_rt")]
    [InlineData("Initial Catalog=SNOWMEET_BRANDTEST_RT", "SNOWMEET_BRANDTEST_RT")]
    // 库名写了两次时，SqlClient 用后写的那个
    [InlineData("Database=snowmeet_new;Initial Catalog=snowmeet_brandtest_rt", "snowmeet_brandtest_rt")]
    public void 库名以rt结尾才放行(string part, string expected)
        => Assert.Equal(expected, BrandCopyDatabase.CheckName(part + Rest));

    [Theory]
    [InlineData("Database=snowmeet_new")]
    [InlineData("Database=snowmeet_new_rt_old")]
    [InlineData("Database=snowmeet_rtx")]
    [InlineData("Database=snowmeet_brandtest_rt;Initial Catalog=snowmeet_new")]
    // 没写库名会连到账号的默认库
    [InlineData("Connect Timeout=5")]
    [InlineData("Database=snowmeet_brandtest_rt;AttachDbFilename=/var/opt/mssql/data/snowmeet_new.mdf")]
    public void 不是临时库就拒绝_报错里没有密码(string part)
    {
        var error = Assert.Throws<InvalidOperationException>(() => BrandCopyDatabase.CheckName(part + Rest));
        Assert.DoesNotContain("Secret-123", error.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("这不是连接串 Password=Secret-123")]
    public void 空的或写坏的连接串也拒绝(string? connectionString)
    {
        var error = Assert.Throws<InvalidOperationException>(() => BrandCopyDatabase.CheckName(connectionString));
        Assert.DoesNotContain("Secret-123", error.ToString());
    }

    [Fact]
    public void 建上下文也过这道检查()
        => Assert.Throws<InvalidOperationException>(() => BrandCopyDatabase.NewContext("Database=snowmeet_new" + Rest));

    [Theory]
    [InlineData("snowmeet_brandtest_rt", "snowmeet_new")]
    [InlineData("snowmeet_brandtest_rt", "master")]
    [InlineData("snowmeet_brandtest_rt", "snowmeet_other_rt")]
    [InlineData("snowmeet_new", "snowmeet_new")]
    public void 服务器报的库名对不上就拒绝(string expected, string actual)
        => Assert.Throws<InvalidOperationException>(() => BrandCopyDatabase.CheckServerName(expected, actual));

    [Fact]
    public void 服务器报的库名一致才放行_不分大小写()
        => BrandCopyDatabase.CheckServerName("snowmeet_brandtest_rt", "Snowmeet_BrandTest_RT");
}
