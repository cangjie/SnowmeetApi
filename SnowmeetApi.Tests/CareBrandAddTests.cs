using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

// 养护开单「＋ 新增品牌」：页面只强制填英文名，中文名选填。
// 小程序拿返回的品牌列表按 brand_name === 刚输入的英文名 找新品牌；找不到就自己拼成「英文名/」写进订单。
public class CareBrandAddTests
{
    // 中文名没填时，请求里是 chineseName=，模型绑定后是 null；直接传空串也要一样处理。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AddingABrandWithoutChineseName_PutsItInTheList(string? chineseName)
    {
        await using var f = await Fixture.Create();

        var list = await f.Add("单板", "cloud", chineseName);

        Brand added = Assert.Single(list, b => b.brand_name == "cloud");
        Assert.Equal("cloud", added.displayedName);
        Brand saved = Assert.Single(await f.Db.brand.AsNoTracking().ToListAsync());
        Assert.Equal(("单板", "cloud", "", (int?)28), (saved.brand_type, saved.brand_name, saved.chinese_name, saved.staff_id));
    }

    // 开单页不去首尾空格就发请求，并按原样比对；后端替它去掉空格的话页面又会认不出来。
    [Fact]
    public async Task EnglishNameIsStoredAsTyped_SoThePageCanFindIt()
    {
        await using var f = await Fixture.Create();

        var list = await f.Add("单板", "fly on ", null);

        Assert.Equal("fly on ", Assert.Single(list).displayedName);
    }

    [Fact]
    public async Task AddingABrandWithChineseName_IsUnchanged()
    {
        await using var f = await Fixture.Create();

        var list = await f.Add("双板", "Ogasaka", "小贺");

        Assert.Equal("Ogasaka/小贺", Assert.Single(list).displayedName);
    }

    [Fact]
    public async Task AddingAnExistingBrandWithoutChineseName_DoesNotDuplicateIt()
    {
        await using var f = await Fixture.Create();
        f.Db.brand.Add(new Brand { brand_type = "双板", brand_name = "Atomic", chinese_name = "阿托米克" });
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();

        var list = await f.Add("双板", "Atomic", null);

        Assert.Equal("Atomic/阿托米克", Assert.Single(list).displayedName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("未知")]
    [InlineData("/cloud")]
    [InlineData("cloud/")]
    [InlineData("Atomic/阿托米克")]
    public async Task UnusableEnglishNames_AreStillRejected(string? brandName)
    {
        await using var f = await Fixture.Create();

        var list = await f.Add("单板", brandName, null);

        Assert.Empty(list);
        Assert.Empty(await f.Db.brand.AsNoTracking().ToListAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        public ApplicationDBContext Db { get; }
        public CareController Controller { get; }

        private Fixture(SqliteConnection connection, ApplicationDBContext db)
        {
            this.connection = connection;
            Db = db;
            Controller = new CareController(db, new ConfigurationBuilder().Build(), new HttpContextAccessor());
        }

        public async Task<List<Brand>> Add(string type, string? brandName, string? chineseName)
        {
            var response = await Controller.UpdateBrandByStaff(type, brandName!, chineseName!, "staff-session");
            var envelope = Assert.IsType<ApiResult<List<Brand>>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            Assert.Equal(0, envelope.code);
            return envelope.data!;
        }

        public static async Task<Fixture> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
            await connection.OpenAsync();
            var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            db.member.Add(new Member { id = 10, real_name = "店员" });
            db.Set<Staff>().Add(new Staff { id = 28, title_level = 300, valid = 1 });
            db.Set<SocialAccountForJob>().Add(new SocialAccountForJob { id = 1, member_id = 10, wechat_mini_openid = "staff-openid" });
            db.Set<StaffSocialAccount>().Add(new StaffSocialAccount { staff_id = 28, social_account_id = 1, valid = 1 });
            db.miniSession.Add(new MiniSession { session_key = "staff-session", session_type = "wechat_mini_openid", member_id = 10,
                wechat_openid = "staff-openid", valid = 1, expire_date = DateTime.Now.AddHours(1) });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
