using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 品牌按 ID 管理的测试数据。Set…/Stored… 绕过实体直接改、直接读库里的原样两个字段：
/// 读实体时文字会被换成品牌现在的名字，保存时品牌会被重新认一遍，都看不到库里实际存了什么。
/// </summary>
internal static class BrandTestData
{
    public static async Task<int> AddBrandAsync(CoachFixture f, string type, string name, string chinese = "", bool hidden = false)
    {
        var db = f.NewContext();
        var brand = new Brand { brand_type = type, brand_name = name, chinese_name = chinese, hidden = hidden };
        db.brand.Add(brand);
        await db.SaveChangesAsync();
        return brand.id;
    }

    public static async Task AddAliasAsync(CoachFixture f, string type, string alias, int brandId)
    {
        var db = f.NewContext();
        db.brandAlias.Add(new BrandAlias { brand_type = type, alias_name = alias, brand_id = brandId });
        await db.SaveChangesAsync();
    }

    public static async Task<(int Atomic, int Head, int Burton)> SeedAsync(CoachFixture f)
        => (await AddBrandAsync(f, "双板", "Atomic", "阿托米克"),
            await AddBrandAsync(f, "双板", "Head", "海德"),
            await AddBrandAsync(f, "单板", "Burton", "伯顿"));

    public static async Task<int> AddCareAsync(CoachFixture f, string equipment, string? brand)
    {
        var db = f.NewContext();
        var care = new Care { equipment = equipment, brand = brand };
        db.care.Add(care);
        await db.SaveChangesAsync();
        return care.id;
    }

    public static Task SetStoredCareAsync(CoachFixture f, int id, string? brand, int? brandId)
        => f.NewContext().care.Where(c => c.id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.brand, brand).SetProperty(c => c.brand_id, brandId));

    public static Task SetStoredEquipmentAsync(CoachFixture f, int id, string? brand, int? brandId)
        => f.NewContext().memberEquipment.Where(e => e.id == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.brand, brand).SetProperty(e => e.brand_id, brandId));

    public static Task SetStoredCardAsync(CoachFixture f, int id, string? brand, int? brandId)
        => f.NewContext().punchCard.Where(c => c.id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.equip_brand, brand).SetProperty(c => c.equip_brand_id, brandId));

    public static async Task<(string? brand, int? brandId)> StoredCareAsync(CoachFixture f, int id)
    {
        var row = await f.NewContext().care.Where(c => c.id == id).Select(c => new { c.brand, c.brand_id }).SingleAsync();
        return (row.brand, row.brand_id);
    }

    public static async Task<(string? brand, int? brandId)> StoredEquipmentAsync(CoachFixture f, int id)
    {
        var row = await f.NewContext().memberEquipment.Where(e => e.id == id).Select(e => new { e.brand, e.brand_id }).SingleAsync();
        return (row.brand, row.brand_id);
    }

    public static async Task<(string? brand, int? brandId)> StoredCardAsync(CoachFixture f, int id)
    {
        var row = await f.NewContext().punchCard.Where(c => c.id == id).Select(c => new { c.equip_brand, c.equip_brand_id }).SingleAsync();
        return (row.equip_brand, row.equip_brand_id);
    }
}
