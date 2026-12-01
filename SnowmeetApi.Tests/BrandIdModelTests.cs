using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 品牌按 ID 管理的数据模型（结构见 snowmeet_ai_doc/sql/2026-11-30_brand_id_schema.sql）。
/// </summary>
public class BrandIdModelTests
{
    [Fact]
    public async Task 测试库新增品牌能拿到数据库生成的编号_默认不隐藏()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        var a = new Brand { brand_type = "单板", brand_name = "Burton", chinese_name = "伯顿" };
        var b = new Brand { brand_type = "单板", brand_name = "Ride", hidden = true };
        db.brand.AddRange(a, b);
        await db.SaveChangesAsync();
        Assert.True(a.id > 0 && b.id > 0 && a.id != b.id);
        var stored = await f.NewContext().brand.OrderBy(x => x.brand_name).ToListAsync();
        Assert.Equal(new[] { (a.id, false), (b.id, true) }, stored.Select(x => (x.id, x.hidden)));
    }

    [Fact]
    public void 生产库模型里品牌编号是数据库自增列_主键不变()
    {
        // 只看模型，不连库
        using var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlServer("Server=unused;Database=unused").Options);
        var brand = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Brand))!;
        var id = brand.FindProperty(nameof(Brand.id))!;
        Assert.Equal(ValueGenerated.OnAdd, id.ValueGenerated);
        Assert.Equal(SqlServerValueGenerationStrategy.IdentityColumn, id.GetValueGenerationStrategy());
        // 自增列不能被 UPDATE：整条更新品牌时也不能带上它
        Assert.Equal(PropertySaveBehavior.Ignore, id.GetAfterSaveBehavior());
        Assert.Equal(new[] { "brand_name", "brand_type" }, brand.FindPrimaryKey()!.Properties.Select(p => p.Name));
    }

    [Fact]
    public async Task 旧名字在同一类型里唯一()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        db.brandAlias.Add(new BrandAlias { brand_type = "单板", alias_name = "Kobua", brand_id = 1 });
        db.brandAlias.Add(new BrandAlias { brand_type = "双板", alias_name = "Kobua", brand_id = 2 });
        await db.SaveChangesAsync();

        var again = f.NewContext();
        again.brandAlias.Add(new BrandAlias { brand_type = "单板", alias_name = "Kobua", brand_id = 3 });
        await Assert.ThrowsAsync<DbUpdateException>(() => again.SaveChangesAsync());
    }

    [Fact]
    public void 新建的旧名字默认带当前时间()
    {
        // 生产的 create_date 是 datetime：留着默认的公元 1 年写不进去，测试库看不出来
        var before = DateTime.Now.AddMinutes(-1);
        Assert.InRange(new BrandAlias().create_date, before, DateTime.Now.AddMinutes(1));
    }
}
