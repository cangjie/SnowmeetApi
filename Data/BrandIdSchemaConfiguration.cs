using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SnowmeetApi.Models;

namespace SnowmeetApi.Data;

// 品牌按 ID 管理的列和表，和 snowmeet_ai_doc/sql/2026-11-30_brand_id_schema.sql 保持一致：
// 生产库的结构由那份脚本建，这里声明是为了让 SQLite 测试（EnsureCreated）建出行为一样的表。
// care / member_equipment / punch_card 到 brand_list 的关系在 EF 里不声明成外键、不加导航属性
// （回传整个对象时，导航属性的校验出过两次保存 500）。
internal static class BrandIdSchemaConfiguration
{
    internal static void Configure(ModelBuilder m, bool isSqlite)
    {
        var brand = m.Entity<Brand>();
        // 先声明主键：不然默认规则会把叫 id 的属性当主键，下面对它的设置就报错
        brand.HasKey(x => new { x.brand_name, x.brand_type });
        var id = brand.Property(x => x.id);
        // SQLite 只有整型主键能自增，这里用随机数模拟「插入时由数据库给编号」
        if (isSqlite) id.HasDefaultValueSql("(abs(random() % 2000000000) + 1)");
        else id.UseIdentityColumn();
        // 生产是自增列，整条更新品牌时不能带上它
        id.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        brand.HasIndex(x => x.id).IsUnique().HasDatabaseName("UQ_brand_list_id");
        brand.Property(x => x.hidden).HasDefaultValue(false);

        var alias = m.Entity<BrandAlias>();
        alias.HasIndex(x => new { x.brand_type, x.alias_name }).IsUnique().HasDatabaseName("UQ_brand_alias_type_name");

        // 生产的排序规则不分大小写，SQLite 默认分：不声明的话，只差大小写的重名在测试里查不出来
        if (isSqlite)
        {
            brand.Property(x => x.brand_name).UseCollation("NOCASE");
            alias.Property(x => x.alias_name).UseCollation("NOCASE");
        }
    }
}
