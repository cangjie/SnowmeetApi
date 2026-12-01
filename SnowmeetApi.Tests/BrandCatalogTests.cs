using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class BrandCatalogTests
{
    [Fact]
    public async Task 从库里读出清单()
    {
        await using var f = await CoachFixture.Create();
        var setup = f.NewContext();
        var korua = new Brand { brand_type = "单板", brand_name = "Korua", chinese_name = "科鲁阿" };
        setup.brand.Add(korua);
        await setup.SaveChangesAsync();
        setup.brandAlias.Add(new BrandAlias { brand_type = "单板", alias_name = "Kobua", brand_id = korua.id });
        await setup.SaveChangesAsync();

        foreach (var catalog in new[] { await BrandCatalog.LoadAsync(f.NewContext()), BrandCatalog.Load(f.NewContext()) })
        {
            Assert.Equal(korua.id, catalog.Resolve("单板", "korua")?.id);
            Assert.Equal(korua.id, catalog.Resolve("单板", "kobua")?.id);
            Assert.Equal("Korua/科鲁阿", catalog.Display(korua.id, null));
        }
    }

    [Fact]
    public async Task 开着事务时也能读_读得到本事务刚写的品牌()
    {
        await using var f = await CoachFixture.Create();
        var db = f.NewContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.brand.Add(new Brand { brand_type = "单板", brand_name = "InTx" });
        await db.SaveChangesAsync();
        Assert.NotNull((await BrandCatalog.LoadAsync(db)).Resolve("单板", "intx"));
        Assert.NotNull(BrandCatalog.Load(db).Resolve("单板", "intx"));
        await tx.RollbackAsync();
        Assert.Null(BrandCatalog.Load(db).Resolve("单板", "intx"));
    }
}
