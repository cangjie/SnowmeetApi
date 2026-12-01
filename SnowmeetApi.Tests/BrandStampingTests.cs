using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using static SnowmeetApi.Tests.BrandTestData;

namespace SnowmeetApi.Tests;

/// <summary>
/// 保存时按名字认品牌（设计五之 3）：改过装备类型、品牌文字或品牌编号的记录，保存时按传来的品牌名定编号，
/// 客户端带来的编号不看；认得出就只存编号，认不出先建品牌。库里的两个字段用 Stored…Async 直接看。
/// 没写类型的装备都是双板。
/// </summary>
public class BrandStampingTests
{
    private static (string? brand, int? brandId) Linked(int brandId) => (null, brandId);
    private static (string? brand, int? brandId) TextOnly(string? text) => (text, null);

    private static Task<int> BrandCount(CoachFixture f) => f.NewContext().brand.CountAsync();
    private static Task<Brand> BrandById(CoachFixture f, int? id) => f.NewContext().brand.SingleAsync(b => b.id == id);
    private static Task<Care> ReadCare(CoachFixture f, int id) => f.NewContext().care.SingleAsync(c => c.id == id);

    private static async Task<int> StoredCareWith(CoachFixture f, string? brand, int? brandId, string equipment = "双板")
    {
        int id = await AddCareAsync(f, equipment, null);
        await SetStoredCareAsync(f, id, brand, brandId);
        return id;
    }

    // 「整份存回」：像详情页那样读出整个对象，改几处，再整个存回去
    private static async Task SaveBackCare(CoachFixture f, int id, Action<Care> edit)
    {
        var care = await ReadCare(f, id);
        edit(care);
        var db = f.NewContext();
        db.care.Update(care);
        await db.SaveChangesAsync();
    }

    private static async Task SaveBackEquipment(CoachFixture f, int id, Action<MemberEquipment> edit)
    {
        var equipment = await f.NewContext().memberEquipment.SingleAsync(e => e.id == id);
        edit(equipment);
        var db = f.NewContext();
        db.memberEquipment.Update(equipment);
        await db.SaveChangesAsync();
    }

    private static ApplicationDBContext ContextWith(CoachFixture f, IInterceptor interceptor)
        => new(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(f.Connection.ConnectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .AddInterceptors(interceptor).Options);

    [Fact]
    public async Task 原样整份存回_库里两个字段都不动()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        int ak = await AddBrandAsync(f, "双板", "Ak");
        int linked = await StoredCareWith(f, null, atomic);
        int backfilled = await StoredCareWith(f, "AK/阿卡", ak);
        int old = await StoredCareWith(f, "老牌子 ", null);
        int brands = await BrandCount(f);

        await SaveBackCare(f, linked, c => c.memo = "改备注");
        await SaveBackCare(f, backfilled, c => c.memo = "改备注");
        await SaveBackCare(f, old, c => { c.memo = "改备注"; c.brand = "老牌子"; });

        Assert.Equal(Linked(atomic), await StoredCareAsync(f, linked));
        Assert.Equal(("AK/阿卡", (int?)ak), await StoredCareAsync(f, backfilled));
        Assert.Equal(TextOnly("老牌子 "), await StoredCareAsync(f, old));
        foreach (int id in new[] { linked, backfilled, old }) Assert.Equal("改备注", (await ReadCare(f, id)).memo);
        Assert.Equal(brands, await BrandCount(f));
    }

    [Fact]
    public async Task 客户端带的编号不看()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, head, _) = await SeedAsync(f);

        int swapped = await StoredCareWith(f, null, atomic);
        await SaveBackCare(f, swapped, c => { c.brand = "Head/海德"; c.brand_id = atomic; });
        Assert.Equal(Linked(head), await StoredCareAsync(f, swapped));

        foreach (int? clientId in new int?[] { null, 999999 })
        {
            int kept = await StoredCareWith(f, null, atomic);
            await SaveBackCare(f, kept, c => c.brand_id = clientId);
            Assert.Equal(Linked(atomic), await StoredCareAsync(f, kept));
        }
    }

    [Fact]
    public async Task 改名合并后没刷新的页面再保存_不动()
    {
        await using var f = await CoachFixture.Create();
        int korua = await AddBrandAsync(f, "单板", "Korua");
        await AddAliasAsync(f, "单板", "Kobua", korua);

        foreach (string stale in new[] { "Kobua", "Korua/随便" })
        {
            int id = await StoredCareWith(f, null, korua, "单板");
            await SaveBackCare(f, id, c => c.brand = stale);
            Assert.Equal(Linked(korua), await StoredCareAsync(f, id));
        }
    }

    [Fact]
    public async Task 清空品牌_带着原编号也清()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        int id = await StoredCareWith(f, null, atomic);

        await SaveBackCare(f, id, c => { c.brand = ""; c.brand_id = atomic; });

        Assert.Equal(("", (int?)null), await StoredCareAsync(f, id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 换装备类型按新类型认(bool onlyTypeColumn)
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        int id = await StoredCareWith(f, null, atomic);
        int brands = await BrandCount(f);

        if (onlyTypeColumn)
        {
            var db = f.NewContext();
            var care = await db.care.AsTracking().SingleAsync(c => c.id == id);
            care.equipment = "单板";
            await db.SaveChangesAsync();
        }
        else await SaveBackCare(f, id, c => c.equipment = "单板");

        var (text, brandId) = await StoredCareAsync(f, id);
        Assert.Null(text);
        Assert.NotNull(brandId);
        Assert.NotEqual((int?)atomic, brandId);
        var created = await BrandById(f, brandId);
        Assert.Equal(("单板", "Atomic", "阿托米克"), (created.brand_type, created.brand_name, created.chinese_name));
        Assert.Equal(brands + 1, await BrandCount(f));
    }

    [Theory]
    [InlineData("请选择...")]
    [InlineData("未知")]
    [InlineData("未知品牌")]
    [InlineData("新增品牌")]
    [InlineData("无")]
    public async Task 占位文字照存(string text)
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int brands = await BrandCount(f);

        int id = await AddCareAsync(f, "双板", text);

        Assert.Equal(TextOnly(text), await StoredCareAsync(f, id));
        Assert.Equal(brands, await BrandCount(f));
    }

    [Fact]
    public async Task 新记录认得出只存编号()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var db = f.NewContext();
        var care = new Care { equipment = "双板", brand = "  atomic /随便", brand_id = 999999 };
        db.care.Add(care);
        await db.SaveChangesAsync();

        Assert.Equal(Linked(atomic), await StoredCareAsync(f, care.id));
    }

    [Theory]
    [InlineData("NewSki/新雪板", "NewSki", "新雪板")]
    [InlineData("cloud/null", "cloud", "")]
    [InlineData("纯名字", "纯名字", "")]
    public async Task 认不出先建品牌(string text, string english, string chinese)
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int brands = await BrandCount(f);
        var db = f.NewContext();
        db.BrandStaffId = 10;
        var care = new Care { equipment = "双板", brand = text };
        db.care.Add(care);
        await db.SaveChangesAsync();

        var (stored, brandId) = await StoredCareAsync(f, care.id);
        Assert.Null(stored);
        Assert.NotNull(brandId);
        var created = await BrandById(f, brandId);
        Assert.Equal(("双板", english, chinese, ""), (created.brand_type, created.brand_name, created.chinese_name, created.origin));
        Assert.Equal((int?)10, created.staff_id);
        Assert.False(created.hidden);
        Assert.Equal(brands + 1, await BrandCount(f));
    }

    [Fact]
    public async Task 建不了照原文存()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int brands = await BrandCount(f);

        int noEnglish = await AddCareAsync(f, "双板", "/伯顿");
        int tooLong = await AddCareAsync(f, "双板", new string('a', 51));
        int boots = await AddCareAsync(f, "雪鞋", "Burton");
        // 另外两张表按各自的字段长度截断：装备 100 个字，季卡 32 字节
        var db = f.NewContext();
        var equipment = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", brand = new string('长', 101) };
        var card = new PunchCard { biz_type = "养护", card_name = "季卡", member_id = CoachFixture.StudentA, equip_type = "双板", equip_brand = new string('长', 40) };
        db.memberEquipment.Add(equipment);
        db.punchCard.Add(card);
        await db.SaveChangesAsync();

        Assert.Equal(TextOnly("/伯顿"), await StoredCareAsync(f, noEnglish));
        Assert.Equal(TextOnly(new string('a', 50)), await StoredCareAsync(f, tooLong));
        Assert.Equal(TextOnly("Burton"), await StoredCareAsync(f, boots));
        Assert.Equal(TextOnly(new string('长', 100)), await StoredEquipmentAsync(f, equipment.id));
        Assert.Equal(TextOnly(new string('长', 16)), await StoredCardAsync(f, card.id));
        Assert.Equal(brands, await BrandCount(f));
    }

    [Fact]
    public async Task 老记录认不出的文字_改别的不建品牌()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int id = await StoredCareWith(f, "老牌子", null);
        int brands = await BrandCount(f);

        await SaveBackCare(f, id, c => c.memo = "改备注");

        Assert.Equal(TextOnly("老牌子"), await StoredCareAsync(f, id));
        Assert.Equal(brands, await BrandCount(f));
    }

    // 用户 2026-12-01：认不出品牌的老记录，店员没改品牌（比如只改装备类型）就保留原文字、不写编号，也不建品牌。
    // 不然从品牌表里删掉的名字会被这类保存又建回去
    [Theory]
    [InlineData("老牌子/老 ", "老牌子/老 ")]
    [InlineData("OldSki", "  oldski ")] // 页面回传只差大小写、首尾空格：库里原文一个字不动
    public async Task 老记录认不出的品牌_只改类型_保留原文字不建品牌(string stored, string posted)
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int careId = await StoredCareWith(f, stored, null);
        var db = f.NewContext();
        var equipment = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板" };
        var card = new PunchCard { biz_type = "养护", card_name = "季卡", member_id = CoachFixture.StudentA, equip_type = "双板" };
        db.memberEquipment.Add(equipment);
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        await SetStoredEquipmentAsync(f, equipment.id, stored, null);
        await SetStoredCardAsync(f, card.id, stored, null);
        int brands = await BrandCount(f);

        await SaveBackCare(f, careId, c => { c.equipment = "单板"; c.brand = posted; });
        await SaveBackEquipment(f, equipment.id, e => { e.equipment = "单板"; e.brand = posted; });
        var savedCard = await f.NewContext().punchCard.SingleAsync(c => c.id == card.id);
        savedCard.equip_type = "单板";
        savedCard.equip_brand = posted;
        var cardDb = f.NewContext();
        cardDb.punchCard.Update(savedCard);
        await cardDb.SaveChangesAsync();

        Assert.Equal(brands, await BrandCount(f));
        Assert.Equal(TextOnly(stored), await StoredCareAsync(f, careId));
        Assert.Equal(TextOnly(stored), await StoredEquipmentAsync(f, equipment.id));
        Assert.Equal(TextOnly(stored), await StoredCardAsync(f, card.id));
        Assert.Equal("单板", (await ReadCare(f, careId)).equipment);
        Assert.Equal("单板", (await f.NewContext().memberEquipment.SingleAsync(e => e.id == equipment.id)).equipment);
        Assert.Equal("单板", (await f.NewContext().punchCard.SingleAsync(c => c.id == card.id)).equip_type);
    }

    [Fact]
    public async Task 老记录认不出的品牌_改到认得出它的类型_写编号()
    {
        await using var f = await CoachFixture.Create();
        var (_, _, burton) = await SeedAsync(f);
        int id = await StoredCareWith(f, "Burton", null); // 双板里没有 Burton，单板里有
        int brands = await BrandCount(f);

        await SaveBackCare(f, id, c => c.equipment = "单板");

        Assert.Equal(Linked(burton), await StoredCareAsync(f, id));
        Assert.Equal(brands, await BrandCount(f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 老记录认不出的品牌_店员换成另一个认不出的_照常建品牌(bool changeType)
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int id = await StoredCareWith(f, "老牌子", null);
        int brands = await BrandCount(f);

        await SaveBackCare(f, id, c =>
        {
            c.brand = "新牌子";
            if (changeType) c.equipment = "单板";
        });

        var (text, brandId) = await StoredCareAsync(f, id);
        Assert.Null(text);
        var created = await BrandById(f, brandId);
        Assert.Equal((changeType ? "单板" : "双板", "新牌子"), (created.brand_type, created.brand_name));
        Assert.Equal(brands + 1, await BrandCount(f));
    }

    [Fact]
    public async Task 还没回填但认得出的老记录_换类型和有编号的一样处理()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int id = await StoredCareWith(f, "Atomic/阿托米克", null);
        int brands = await BrandCount(f);

        await SaveBackCare(f, id, c => c.equipment = "单板");

        var (text, brandId) = await StoredCareAsync(f, id);
        Assert.Null(text);
        var created = await BrandById(f, brandId);
        Assert.Equal(("单板", "Atomic"), (created.brand_type, created.brand_name));
        Assert.Equal(brands + 1, await BrandCount(f));
    }

    [Fact]
    public async Task 保存完内存里是显示名_再存一次不写坏()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var db = f.NewContext();
        var care = new Care { equipment = "双板", brand = "atomic" };
        db.care.Add(care);
        await db.SaveChangesAsync();

        Assert.Equal(("Atomic/阿托米克", (int?)atomic), (care.brand, care.brand_id));
        Assert.Equal(EntityState.Unchanged, db.Entry(care).State);

        db.care.Update(care);
        await db.SaveChangesAsync();
        Assert.Equal(Linked(atomic), await StoredCareAsync(f, care.id));
    }

    [Fact]
    public async Task 保存失败后重试_品牌不丢()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, head, _) = await SeedAsync(f);
        await f.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER boom_insert BEFORE INSERT ON care WHEN NEW.memo = 'boom' BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        await f.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER boom_update BEFORE UPDATE ON care WHEN NEW.memo = 'boom' BEGIN SELECT RAISE(ABORT, 'boom'); END;");

        // 新增
        var db = f.NewContext();
        var added = new Care { equipment = "双板", brand = "atomic", memo = "boom" };
        db.care.Add(added);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(("atomic", (int?)null), (added.brand, added.brand_id));
        added.memo = "好了";
        await db.SaveChangesAsync();
        Assert.Equal(Linked(atomic), await StoredCareAsync(f, added.id));

        // 修改
        int id = await StoredCareWith(f, null, atomic);
        var edited = await ReadCare(f, id);
        edited.brand = "Head/海德";
        edited.memo = "boom";
        var db2 = f.NewContext();
        db2.care.Update(edited);
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(("Head/海德", (int?)atomic), (edited.brand, edited.brand_id));
        Assert.Equal(Linked(atomic), await StoredCareAsync(f, id));
        edited.memo = "好了";
        await db2.SaveChangesAsync();
        Assert.Equal(Linked(head), await StoredCareAsync(f, id));
    }

    [Fact]
    public async Task 同一张草稿反复保存_新牌子只建一次()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int brands = await BrandCount(f);
        var draft = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            type = "养护",
            cares = new() { CareDetailEquipmentSyncTests.NewCare("双板", "草稿牌/null", "170", "S1") }
        };
        var saved = await CareDetailEquipmentSyncTests.SaveDraftAsync(f, draft);
        int careId = saved.cares!.Single().id;
        var first = await StoredCareAsync(f, careId);
        Assert.NotNull(first.brandId);

        // 页面上还是自己拼的那段文字，带着草稿返回的单号、记录号再存一次
        saved.cares!.Single().brand = "草稿牌/null";
        await CareDetailEquipmentSyncTests.SaveDraftAsync(f, saved);

        Assert.Equal(brands + 1, await BrandCount(f));
        Assert.Equal(Linked(first.brandId!.Value), await StoredCareAsync(f, careId));
    }

    [Fact]
    public async Task 建品牌写库失败_照常保存()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        int brands = await BrandCount(f);
        await f.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_brand BEFORE INSERT ON brand_list BEGIN SELECT RAISE(ABORT, 'no brand'); END;");
        var db = f.NewContext();
        var care = new Care { equipment = "双板", brand = "写不进/牌子" };
        db.care.Add(care);
        await db.SaveChangesAsync();
        Assert.Equal(TextOnly("写不进/牌子"), await StoredCareAsync(f, care.id));

        await f.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER no_brand;");
        var other = new Care { equipment = "双板", brand = "atomic" };
        db.care.Add(other);
        await db.SaveChangesAsync();
        // 刚才没建成的品牌不能留在跟踪器里，跟着这次保存冒出来
        Assert.Equal(brands, await BrandCount(f));
    }

    private sealed class SomeoneElseFirst : DbCommandInterceptor
    {
        private readonly string _connectionString;
        public bool Fired { get; private set; }
        public SomeoneElseFirst(string connectionString) => _connectionString = connectionString;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("INSERT INTO brand_list"))
            {
                Fired = true;
                await using var other = new SqliteConnection(_connectionString);
                await other.OpenAsync(cancellationToken);
                await using var insert = other.CreateCommand();
                insert.CommandText = "INSERT INTO brand_list (brand_type, brand_name, chinese_name, origin, staff_id, create_date) "
                    + "VALUES ('双板', 'Racer', '', '', NULL, CURRENT_TIMESTAMP)";
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task 别人刚建了同一个_用现成的()
    {
        await using var f = await CoachFixture.Create();
        await SeedAsync(f);
        var race = new SomeoneElseFirst(f.Connection.ConnectionString);
        await using var db = ContextWith(f, race);
        var care = new Care { equipment = "双板", brand = "Racer" };
        db.care.Add(care);
        await db.SaveChangesAsync();

        Assert.True(race.Fired);
        var racer = await f.NewContext().brand.SingleAsync(b => b.brand_name == "Racer");
        Assert.Equal(Linked(racer.id), await StoredCareAsync(f, care.id));
    }

    [Fact]
    public async Task 整张订单一起保存_各按各的规则()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, head, _) = await SeedAsync(f);
        var seed = f.NewContext();
        var order = new SnowmeetApi.Models.Order { type = "养护", shop = "万龙服务中心" };
        seed.order.Add(order);
        await seed.SaveChangesAsync();
        int untouched = await StoredCareWith(f, null, atomic);
        int switched = await StoredCareWith(f, null, atomic);
        await f.NewContext().care.Where(c => c.id == untouched || c.id == switched)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.order_id, order.id));
        int brands = await BrandCount(f);

        var posted = await f.NewContext().order.Include(o => o.cares).SingleAsync(o => o.id == order.id);
        posted.cares!.Single(c => c.id == switched).brand = "Head/海德";
        var fresh = new Care { order_id = order.id, equipment = "双板", brand = "全新牌/新牌" };
        var unknown = new Care { order_id = order.id, equipment = "双板", brand = "未知" };
        posted.cares!.Add(fresh);
        posted.cares!.Add(unknown);
        var db = f.NewContext();
        db.order.Update(posted);
        await db.SaveChangesAsync();

        Assert.Equal(Linked(atomic), await StoredCareAsync(f, untouched));
        Assert.Equal(Linked(head), await StoredCareAsync(f, switched));
        var created = await f.NewContext().brand.SingleAsync(b => b.brand_name == "全新牌");
        Assert.Equal(Linked(created.id), await StoredCareAsync(f, fresh.id));
        Assert.Equal(TextOnly("未知"), await StoredCareAsync(f, unknown.id));
        Assert.Equal(brands + 1, await BrandCount(f));
    }

    [Fact]
    public async Task 顾客装备和季卡同样处理()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, head, burton) = await SeedAsync(f);
        var db = f.NewContext();
        var equipment = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", brand = "atomic" };
        var card = new PunchCard
        {
            biz_type = "养护", card_name = "季卡", member_id = CoachFixture.StudentA,
            equip_type = "单板", equip_brand = "Burton", equip_scale = "156"
        };
        db.memberEquipment.Add(equipment);
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        Assert.Equal(Linked(atomic), await StoredEquipmentAsync(f, equipment.id));
        Assert.Equal(Linked(burton), await StoredCardAsync(f, card.id));
        Assert.Equal("Burton/伯顿", card.equip_brand);

        await SaveBackEquipment(f, equipment.id, e => e.brand = "Head");
        Assert.Equal(Linked(head), await StoredEquipmentAsync(f, equipment.id));
        await SaveBackEquipment(f, equipment.id, e => e.brand = "");
        Assert.Equal(("", (int?)null), await StoredEquipmentAsync(f, equipment.id));

        var cleared = await f.NewContext().punchCard.SingleAsync(c => c.id == card.id);
        cleared.equip_type = null;
        cleared.equip_brand = null;
        cleared.equip_scale = null;
        var db2 = f.NewContext();
        db2.punchCard.Update(cleared);
        await db2.SaveChangesAsync();
        Assert.Equal(((string?)null, (int?)null), await StoredCardAsync(f, card.id));
    }

    [Fact]
    public async Task 同步保存入口一样()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var db = f.NewContext();
        var care = new Care { equipment = "双板", brand = "atomic" };
        db.care.Add(care);
        db.SaveChanges();
        Assert.Equal(Linked(atomic), await StoredCareAsync(f, care.id));
        Assert.Equal("Atomic/阿托米克", care.brand);

        care.brand = "同步新牌";
        db.care.Update(care);
        db.SaveChanges();
        var created = await f.NewContext().brand.SingleAsync(b => b.brand_name == "同步新牌");
        Assert.Equal(Linked(created.id), await StoredCareAsync(f, care.id));
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Texts { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task 没碰品牌的保存不读品牌表()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        int id = await StoredCareWith(f, null, atomic);
        var log = new CommandLog();
        await using var db = ContextWith(f, log);
        var care = await db.care.AsTracking().SingleAsync(c => c.id == id);
        int loads = db.CatalogLoads;
        log.Texts.Clear();

        care.memo = "只改备注";
        await db.SaveChangesAsync();

        Assert.Equal(loads, db.CatalogLoads);
        // 一条查询都不多发：只有这条 UPDATE
        Assert.StartsWith("UPDATE", Assert.Single(log.Texts).TrimStart());
        Assert.Equal(Linked(atomic), await StoredCareAsync(f, id));
    }
}
