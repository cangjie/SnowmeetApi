using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using static SnowmeetApi.Tests.BrandTestData;

namespace SnowmeetApi.Tests;

/// <summary>
/// 读取时按编号填名字（设计五之 4）：从库里读出的养护记录、顾客装备、季卡，有品牌编号就带上品牌现在的名字，
/// 没有编号保持原文字。库里的两个字段不因为读而改变。
/// </summary>
public class BrandReadFillTests
{
    private static async Task<(CoachFixture f, int atomic, int careId)> OneCare(string? text = null, bool linked = true)
    {
        var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        int careId = await AddCareAsync(f, "双板", null);
        await SetStoredCareAsync(f, careId, text, linked ? atomic : null);
        return (f, atomic, careId);
    }

    private static Task<Care> ReadCare(ApplicationDBContext db, int id) => db.care.SingleAsync(c => c.id == id);

    [Fact]
    public async Task 只有编号的记录读出来带名字()
    {
        var (f, atomic, careId) = await OneCare();
        await using var _ = f;
        var care = await ReadCare(f.NewContext(), careId);
        Assert.Equal(("Atomic/阿托米克", (int?)atomic), (care.brand, care.brand_id));
        Assert.Equal(((string?)null, (int?)atomic), await StoredCareAsync(f, careId));
    }

    [Fact]
    public async Task 没有编号保持原文字()
    {
        var (f, _, careId) = await OneCare("老牌子", linked: false);
        await using var __ = f;
        Assert.Equal("老牌子", (await ReadCare(f.NewContext(), careId)).brand);
    }

    [Fact]
    public async Task 回填过的记录显示品牌表里的名字()
    {
        await using var f = await CoachFixture.Create();
        int ak = await AddBrandAsync(f, "双板", "Ak");
        int careId = await AddCareAsync(f, "双板", null);
        await SetStoredCareAsync(f, careId, "AK/阿卡", ak);
        Assert.Equal("Ak", (await ReadCare(f.NewContext(), careId)).brand);
    }

    [Fact]
    public async Task 关联读出和三张表一样()
    {
        var (f, atomic, careId) = await OneCare();
        await using var _ = f;
        var db = f.NewContext();
        var order = new SnowmeetApi.Models.Order { type = "养护", shop = "万龙服务中心" };
        db.order.Add(order);
        var equipment = new MemberEquipment { member_id = 3, equipment = "双板" };
        db.memberEquipment.Add(equipment);
        var card = new PunchCard { biz_type = "养护", card_name = "季卡", member_id = 3, equip_type = "双板" };
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        await f.NewContext().care.Where(c => c.id == careId).ExecuteUpdateAsync(s => s.SetProperty(c => c.order_id, (int?)order.id));
        await SetStoredEquipmentAsync(f, equipment.id, null, atomic);
        await SetStoredCardAsync(f, card.id, null, atomic);

        var loaded = await f.NewContext().order.Where(o => o.id == order.id).Include(o => o.cares).AsSplitQuery().SingleAsync();
        Assert.Equal("Atomic/阿托米克", Assert.Single(loaded.cares).brand);
        Assert.Equal("Atomic/阿托米克", (await f.NewContext().memberEquipment.SingleAsync(e => e.id == equipment.id)).brand);
        Assert.Equal("Atomic/阿托米克", (await f.NewContext().punchCard.SingleAsync(c => c.id == card.id)).equip_brand);
    }

    [Fact]
    public async Task 事务里读也一样()
    {
        var (f, _, careId) = await OneCare();
        await using var __ = f;
        var db = f.NewContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.Equal("Atomic/阿托米克", (await ReadCare(db, careId)).brand);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task 改名后下一次查询读到新名字()
    {
        var (f, atomic, careId) = await OneCare();
        await using var _ = f;
        var db = f.NewContext();
        Assert.Equal("Atomic/阿托米克", (await ReadCare(db, careId)).brand);
        await f.NewContext().brand.Where(b => b.id == atomic).ExecuteUpdateAsync(s => s.SetProperty(b => b.chinese_name, "原子"));
        Assert.Equal("Atomic/原子", (await ReadCare(db, careId)).brand);
    }

    [Fact]
    public async Task 跟踪查询读出只改备注_不把名字写进库()
    {
        var (f, atomic, careId) = await OneCare();
        await using var _ = f;
        var db = f.NewContext();
        var care = await db.care.AsTracking().SingleAsync(c => c.id == careId);
        Assert.Equal("Atomic/阿托米克", care.brand);
        care.memo = "改备注";
        await db.SaveChangesAsync();
        Assert.Equal(((string?)null, (int?)atomic), await StoredCareAsync(f, careId));
    }

    [Fact]
    public async Task 清单里没有的编号用另一条连接补读()
    {
        var (f, _, careId) = await OneCare();
        await using var __ = f;
        // SQL 里没有 brand_id，不会预读品牌清单；不能再接别的查询条件，否则外层查询又带上了列名
        var rows = await f.NewContext().care.FromSqlRaw("SELECT * FROM care WHERE id = {0}", careId).ToListAsync();
        Assert.Equal("Atomic/阿托米克", Assert.Single(rows).brand);
    }

    [Fact]
    public async Task 品牌读取次数跟查询次数走()
    {
        var (f, atomic, careId) = await OneCare();
        await using var _ = f;
        var one = f.NewContext();
        Assert.Single(await one.care.Where(c => c.brand_id == atomic).ToListAsync());
        for (int i = 0; i < 4; i++) await SetStoredCareAsync(f, await AddCareAsync(f, "双板", null), null, atomic);
        var five = f.NewContext();
        var rows = await five.care.Where(c => c.brand_id == atomic).ToListAsync();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, c => Assert.Equal("Atomic/阿托米克", c.brand));
        Assert.True(one.CatalogLoads > 0);
        Assert.Equal(one.CatalogLoads, five.CatalogLoads);
    }
}
