using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using static SnowmeetApi.Tests.BrandTestData;
using Order = SnowmeetApi.Models.Order;

namespace SnowmeetApi.Tests;

/// <summary>
/// 把写错的品牌 B 合并到正确的品牌 A：养护记录、顾客装备、季卡都改指 A，B 从品牌表消失，文字栏不动。
/// 只靠修改日志要能撤销回去。
/// </summary>
public class BrandMergeTests
{
    private const string Admin = "session-1";   // 职级 300
    private const string Clerk = "session-7";   // 职级 100
    private const string Scene = "品牌合并";

    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private static BrandController Ctl(CoachFixture f) => new(f.NewContext());
    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    private static ApiResult<T> Api<T>(ActionResult<ApiResult<T>> result)
        => Assert.IsType<ApiResult<T>>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static T Ok<T>(ActionResult<ApiResult<T>> result)
    {
        var api = Api(result);
        Assert.Equal((0, ""), (api.code, api.message));
        return api.data!;
    }

    private static async Task<ApiResult<BrandMergePreview>> PreviewAsync(CoachFixture f, int fromId, int toId, string session = Admin)
        => Api(await Ctl(f).PreviewMerge(fromId, toId, session));

    private static async Task<ApiResult<BrandMergeResult>> MergeAsync(CoachFixture f, int fromId, int toId, string session = Admin)
        => Api(await Ctl(f).MergeBrand(new MergeBrandRequest { fromId = fromId, toId = toId }, session));

    private static async Task<int> AddSeriesAsync(CoachFixture f, string type, string brandName, string serial)
    {
        var db = f.NewContext();
        var series = new Series { type = type, brand_name = brandName, serial_name = serial };
        db.series.Add(series);
        await db.SaveChangesAsync();
        return series.id;
    }

    private static async Task<List<string>> SeriesAsync(CoachFixture f)
        => (await f.NewContext().series.ToListAsync())
            .Select(s => s.type + "|" + s.brand_name + "|" + s.serial_name).OrderBy(s => s, StringComparer.Ordinal).ToList();

    private static async Task<List<string>> AliasesAsync(CoachFixture f)
        => (await f.NewContext().brandAlias.ToListAsync())
            .Select(a => a.brand_type + "|" + a.alias_name + "|" + a.brand_id).OrderBy(a => a, StringComparer.Ordinal).ToList();

    // 品牌、旧名字、型号系列、三张记录表里和品牌有关的全部内容（记录读库里原样的文字，不经过按编号填名字）
    private static async Task<string> SnapshotAsync(CoachFixture f)
    {
        var db = f.NewContext();
        var brands = await db.brand.OrderBy(b => b.id)
            .Select(b => new { b.id, b.brand_type, b.brand_name, b.chinese_name, b.origin, b.staff_id, b.create_date, b.hidden })
            .ToListAsync();
        var aliases = await db.brandAlias.OrderBy(a => a.id).ToListAsync();
        var series = await db.series.OrderBy(s => s.id).ToListAsync();
        var cares = await db.care.OrderBy(c => c.id).Select(c => new { c.id, c.brand, c.brand_id, c.update_date }).ToListAsync();
        var equipments = await db.memberEquipment.OrderBy(e => e.id).Select(e => new { e.id, e.brand, e.brand_id, e.update_date }).ToListAsync();
        var cards = await db.punchCard.OrderBy(c => c.id).Select(c => new { c.id, c.equip_brand, c.equip_brand_id, c.update_date }).ToListAsync();
        return JsonSerializer.Serialize(new { brands, aliases, series, cares, equipments, cards });
    }

    private static Task<List<CoreDataModLog>> LogsAsync(CoachFixture f)
        => f.NewContext().coreDataModLog.Where(l => l.scene == Scene).OrderBy(l => l.id).ToListAsync();

    private static Task<int> AllLogCountAsync(CoachFixture f) => f.NewContext().coreDataModLog.CountAsync();

    private sealed record World(int A, int B, int Head,
        // 要改过去的记录
        int[] Cares, int[] Equipments, int[] Cards,
        // 其中原来就有 B 编号的
        int[] CaresWithId, int[] EquipmentsWithId, int[] CardsWithId,
        // 不该动的记录
        int CareSameTextSnowboard, int CareResolvesToA, int CareAlreadyA, int EquipmentSnowboard, int CardWithoutType,
        int OldAlias, int CaseAlias, int SeriesMoved, int SeriesDuplicate);

    // A = Korua，B = koyua（写错的）。B 有一个旧名字 koyuaa，另有一条和 A 现名只差大小写的旧名字行。
    private static async Task<World> WorldAsync(CoachFixture f, bool hideA = false, bool hideB = false)
    {
        var (_, head, _) = await SeedAsync(f);
        int a = await AddBrandAsync(f, "双板", "Korua", "科鲁亚", hidden: hideA);
        int b = await AddBrandAsync(f, "双板", "koyua", "", hidden: hideB);
        await AddAliasAsync(f, "双板", "koyuaa", b);
        await AddAliasAsync(f, "双板", "KORUA", b);
        int oldAlias = await f.NewContext().brandAlias.Where(x => x.alias_name == "koyuaa").Select(x => x.id).SingleAsync();
        int caseAlias = await f.NewContext().brandAlias.Where(x => x.alias_name == "KORUA").Select(x => x.id).SingleAsync();
        await AddSeriesAsync(f, "双板", "Korua", "Otto");
        int seriesDuplicate = await AddSeriesAsync(f, "双板", "koyua", " otto ");
        int seriesMoved = await AddSeriesAsync(f, "双板", " KOYUA", "Puzzle");
        await AddSeriesAsync(f, "单板", "koyua", "Board");

        var db = f.NewContext();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, is_test = 0, create_date = DateTime.Now, biz_date = DateTime.Now };
        var testOrder = new Order { type = "养护", shop = "万龙服务中心", valid = 1, is_test = 1, create_date = DateTime.Now, biz_date = DateTime.Now };
        Care NewCare(string type, int valid = 1) => new() { equipment = type, valid = valid, create_date = DateTime.Now };
        Care cValid = NewCare("双板"), cInvalid = NewCare("双板", 0), cTest = NewCare("双板"), cText = NewCare("双板"),
            cOldName = NewCare("双板"), cSnowboard = NewCare("单板"), cToA = NewCare("双板"), cA = NewCare("双板");
        order.cares.Add(cValid);
        testOrder.cares.Add(cTest);
        db.order.AddRange(order, testOrder);
        db.care.AddRange(cInvalid, cText, cOldName, cSnowboard, cToA, cA);
        MemberEquipment NewEquipment(string type, string scale, int valid = 1)
            => new() { member_id = CoachFixture.StudentA, equipment = type, scale = scale, valid = valid };
        MemberEquipment eId = NewEquipment("双板", "170"), eText = NewEquipment("双板", "171"), eInvalid = NewEquipment("双板", "172", 0),
            eSnowboard = NewEquipment("单板", "156");
        db.memberEquipment.AddRange(eId, eText, eInvalid, eSnowboard);
        PunchCard NewCard(string? type) => new() { biz_type = "养护", card_name = "机打蜡季卡", member_id = CoachFixture.StudentA, equip_type = type, equip_scale = "178" };
        PunchCard kId = NewCard("双板"), kText = NewCard("双板"), kNoType = NewCard(null);
        db.punchCard.AddRange(kId, kText, kNoType);
        await db.SaveChangesAsync();

        await SetStoredCareAsync(f, cValid.id, "koyua", b);
        await SetStoredCareAsync(f, cInvalid.id, null, b);
        await SetStoredCareAsync(f, cTest.id, "老文字", b);
        await SetStoredCareAsync(f, cText.id, "Koyua/别名", null);
        await SetStoredCareAsync(f, cOldName.id, "koyuaa", null);
        await SetStoredCareAsync(f, cSnowboard.id, "koyua", null);
        await SetStoredCareAsync(f, cToA.id, "korua", null);
        await SetStoredCareAsync(f, cA.id, null, a);
        await SetStoredEquipmentAsync(f, eId.id, null, b);
        await SetStoredEquipmentAsync(f, eText.id, " koyua ", null);
        await SetStoredEquipmentAsync(f, eInvalid.id, "koyua", b);
        await SetStoredEquipmentAsync(f, eSnowboard.id, "koyua", null);
        await SetStoredCardAsync(f, kId.id, null, b);
        await SetStoredCardAsync(f, kText.id, "KOYUA", null);
        await SetStoredCardAsync(f, kNoType.id, "koyua", null);

        return new World(a, b, head,
            new[] { cValid.id, cInvalid.id, cTest.id, cText.id, cOldName.id }.Order().ToArray(),
            new[] { eId.id, eText.id, eInvalid.id }.Order().ToArray(),
            new[] { kId.id, kText.id }.Order().ToArray(),
            new[] { cValid.id, cInvalid.id, cTest.id }, new[] { eId.id, eInvalid.id }, new[] { kId.id },
            cSnowboard.id, cToA.id, cA.id, eSnowboard.id, kNoType.id,
            oldAlias, caseAlias, seriesMoved, seriesDuplicate);
    }

    [Theory]
    [InlineData("self", "不能合并到它自己")]
    [InlineData("type", "只能合并同一类型的品牌")]
    [InlineData("fromMissing", "品牌不存在，请刷新列表")]
    [InlineData("toMissing", "品牌不存在，请刷新列表")]
    [InlineData("clerk", "没有权限")]
    public async Task 合并和预览的拒绝(string which, string message)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, burton) = await SeedAsync(f);
        int careId = await AddCareAsync(f, "双板", null);
        await SetStoredCareAsync(f, careId, null, atomic);
        var (from, to, session) = which switch
        {
            "self" => (atomic, atomic, Admin),
            "type" => (atomic, burton, Admin),
            "fromMissing" => (999999, head, Admin),
            "toMissing" => (atomic, 999999, Admin),
            _ => (atomic, head, Clerk)
        };
        string before = await SnapshotAsync(f);
        int logs = await AllLogCountAsync(f);

        var preview = await PreviewAsync(f, from, to, session);
        var merged = await MergeAsync(f, from, to, session);

        Assert.Equal((1, message), (preview.code, preview.message));
        Assert.Equal((1, message), (merged.code, merged.message));
        Assert.Null(preview.data);
        Assert.Null(merged.data);
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Equal(logs, await AllLogCountAsync(f));
    }

    [Fact]
    public async Task 预览条数等于实际改到的条数()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        string before = await SnapshotAsync(f);
        int logs = await AllLogCountAsync(f);

        var preview = Ok(await Ctl(f).PreviewMerge(w.B, w.A, Admin));

        Assert.Equal((w.B, "koyua", w.A, "Korua/科鲁亚"), (preview.fromId, preview.fromName, preview.toId, preview.toName));
        Assert.Equal((5, 3, 2), (preview.careCount, preview.equipmentCount, preview.cardCount));
        Assert.False(preview.hidesAfterMerge);
        // 预览不改任何东西
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Equal(logs, await AllLogCountAsync(f));

        var result = Ok(await Ctl(f).MergeBrand(new MergeBrandRequest { fromId = w.B, toId = w.A }, Admin));
        Assert.Equal((5, 3, 2), (result.careCount, result.equipmentCount, result.cardCount));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public async Task 合并到隐藏品牌要提醒_隐藏状态不变(bool hideA, bool hideB, bool warn)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f, hideA, hideB);
        var preview = Ok(await Ctl(f).PreviewMerge(w.B, w.A, Admin));
        Assert.Equal(warn, preview.hidesAfterMerge);

        Assert.Equal(0, (await MergeAsync(f, w.B, w.A)).code);
        Assert.Equal(hideA, await f.NewContext().brand.Where(x => x.id == w.A).Select(x => x.hidden).SingleAsync());
    }

    [Fact]
    public async Task 合并成功()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        var db = f.NewContext();
        var careBefore = await db.care.OrderBy(c => c.id).Select(c => new { c.id, c.brand, c.brand_id, c.update_date }).ToListAsync();
        var equipmentBefore = await db.memberEquipment.OrderBy(e => e.id).Select(e => new { e.id, e.brand, e.brand_id, e.update_date }).ToListAsync();
        var cardBefore = await db.punchCard.OrderBy(c => c.id).Select(c => new { c.id, c.equip_brand, c.equip_brand_id, c.update_date }).ToListAsync();

        var result = Ok(await Ctl(f).MergeBrand(new MergeBrandRequest { fromId = w.B, toId = w.A }, Admin));

        db = f.NewContext();
        var careAfter = await db.care.OrderBy(c => c.id).Select(c => new { c.id, c.brand, c.brand_id, c.update_date }).ToListAsync();
        var equipmentAfter = await db.memberEquipment.OrderBy(e => e.id).Select(e => new { e.id, e.brand, e.brand_id, e.update_date }).ToListAsync();
        var cardAfter = await db.punchCard.OrderBy(c => c.id).Select(c => new { c.id, c.equip_brand, c.equip_brand_id, c.update_date }).ToListAsync();

        // 该改的只改了编号，别的记录一个字没动
        Assert.Equal(careBefore.Select(c => (c.id, c.brand, w.Cares.Contains(c.id) ? w.A : c.brand_id, c.update_date)),
            careAfter.Select(c => (c.id, c.brand, c.brand_id, c.update_date)));
        Assert.Equal(equipmentBefore.Select(e => (e.id, e.brand, w.Equipments.Contains(e.id) ? w.A : e.brand_id, e.update_date)),
            equipmentAfter.Select(e => (e.id, e.brand, e.brand_id, e.update_date)));
        Assert.Equal(cardBefore.Select(c => (c.id, c.equip_brand, w.Cards.Contains(c.id) ? w.A : c.equip_brand_id, c.update_date)),
            cardAfter.Select(c => (c.id, c.equip_brand, c.equip_brand_id, c.update_date)));
        Assert.DoesNotContain(careAfter, c => c.brand_id == w.B);
        Assert.DoesNotContain(equipmentAfter, e => e.brand_id == w.B);
        Assert.DoesNotContain(cardAfter, c => c.equip_brand_id == w.B);
        Assert.Null(careAfter.Single(c => c.id == w.CareSameTextSnowboard).brand_id);
        Assert.Null(careAfter.Single(c => c.id == w.CareResolvesToA).brand_id);
        Assert.Equal(w.A, careAfter.Single(c => c.id == w.CareAlreadyA).brand_id);
        Assert.Null(equipmentAfter.Single(e => e.id == w.EquipmentSnowboard).brand_id);
        Assert.Null(cardAfter.Single(c => c.id == w.CardWithoutType).equip_brand_id);

        // B 没了；B 的旧名字改指 A，B 的名字成了 A 的旧名字，和 A 现名只差大小写的那条删掉
        Assert.False(await db.brand.AnyAsync(x => x.id == w.B));
        Assert.True(await db.brand.AnyAsync(x => x.id == w.A));
        Assert.Equal(new[] { $"双板|koyuaa|{w.A}", $"双板|koyua|{w.A}" }, await AliasesAsync(f));
        // 型号系列：B 的改到 A，A 已经有的同名系列删掉；单板的不动
        Assert.Equal(new[] { "单板|koyua|Board", "双板|Korua|Otto", "双板|Korua|Puzzle" }, await SeriesAsync(f));

        // 日志
        var logs = await LogsAsync(f);
        Assert.All(logs, l => Assert.Equal((Scene, (int?)9, 1, "brand-merge", result.batch),
            (l.scene, l.staff_id, l.is_manual, l.manual_memo, l.trace_id)));
        Assert.True(result.batch > 20260000000000000);
        string Text(CoreDataModLog l) => $"{l.table_name}.{l.field_name}|{l.key_value}|{l.prev_value}|{l.current_value}";
        void Records(string table, string field, int[] ids, int[] withId)
            => Assert.Equal(ids.Select(id => $"{table}.{field}|{id}|{(withId.Contains(id) ? w.B.ToString() : "")}|{w.A}"),
                logs.Where(l => l.table_name == table && l.field_name == field).OrderBy(l => l.key_value)
                    .Select(l => $"{l.table_name}.{l.field_name}|{l.key_value}|{l.prev_value}|{l.current_value}"));
        Records("care", "brand_id", w.Cares, w.CaresWithId);
        Records("member_equipment", "brand_id", w.Equipments, w.EquipmentsWithId);
        Records("punch_card", "equip_brand_id", w.Cards, w.CardsWithId);
        // 装备另记一条原来显示的名字，给装备修改记录看：有编号的是品牌名，没编号的是原文字
        var shown = logs.Where(l => l.table_name == "member_equipment" && l.field_name == "brand").ToDictionary(l => l.key_value);
        Assert.Equal(w.Equipments, shown.Keys.Order());
        Assert.All(shown.Values, l => Assert.Equal("Korua/科鲁亚", l.current_value));
        Assert.All(w.EquipmentsWithId, id => Assert.Equal("koyua", shown[id].prev_value));
        Assert.All(w.Equipments.Except(w.EquipmentsWithId), id => Assert.Equal(" koyua ", shown[id].prev_value));

        Assert.Contains($"brand_alias.brand_id|{w.OldAlias}|{w.B}|{w.A}", logs.Select(Text));
        var deletedAlias = Assert.Single(logs, l => l.table_name == "brand_alias" && l.field_name == "delete");
        Assert.Equal(w.CaseAlias, deletedAlias.key_value);
        Assert.Equal(("KORUA", w.B), (Json(deletedAlias.prev_value).GetProperty("alias_name").GetString(),
            Json(deletedAlias.prev_value).GetProperty("brand_id").GetInt32()));
        Assert.Null(deletedAlias.current_value);
        var createdAlias = Assert.Single(logs, l => l.table_name == "brand_alias" && l.field_name == "create");
        Assert.Equal(("koyua", w.A), (Json(createdAlias.current_value).GetProperty("alias_name").GetString(),
            Json(createdAlias.current_value).GetProperty("brand_id").GetInt32()));
        Assert.Null(createdAlias.prev_value);

        Assert.Contains($"brand_series.brand_name|{w.SeriesMoved}| KOYUA|Korua", logs.Select(Text));
        var deletedSeries = Assert.Single(logs, l => l.table_name == "brand_series" && l.field_name == "delete");
        Assert.Equal(w.SeriesDuplicate, deletedSeries.key_value);
        Assert.Equal(" otto ", Json(deletedSeries.prev_value).GetProperty("serial_name").GetString());

        var deletedBrand = Assert.Single(logs, l => l.table_name == "brand_list");
        Assert.Equal(("delete", w.B, w.A.ToString()), (deletedBrand.field_name, deletedBrand.key_value, deletedBrand.current_value));
        var row = Json(deletedBrand.prev_value);
        Assert.Equal(new[] { "brand_name", "brand_type", "chinese_name", "create_date", "hidden", "id", "origin", "staff_id" },
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal((w.B, "双板", "koyua"), (row.GetProperty("id").GetInt32(), row.GetProperty("brand_type").GetString(), row.GetProperty("brand_name").GetString()));
        // 汉字按默认编码转义，放进 varchar 列不丢字
        Assert.All(logs.SelectMany(l => new[] { l.prev_value, l.current_value }).Where(v => v != null && v.StartsWith('{')),
            v => Assert.True(v!.All(char.IsAscii)));
    }

    private static JsonElement Json(string? text) => JsonDocument.Parse(text!).RootElement;

    [Fact]
    public async Task 合并之后旧名字认到新品牌_装备修改记录看得到()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        Assert.Equal(0, (await MergeAsync(f, w.B, w.A)).code);
        int brands = await f.NewContext().brand.CountAsync();

        // 再保存写着 B 的记录
        int careId = await AddCareAsync(f, "双板", "koyua");
        Assert.Equal(((string?)null, (int?)w.A), await StoredCareAsync(f, careId));
        Assert.Equal("Korua/科鲁亚", (await f.NewContext().care.SingleAsync(c => c.id == careId)).brand);
        // 手动输入 B
        var added = Ok(await CareCtl(f).AddBrandByStaff("双板", "Koyua", null!, Clerk));
        Assert.Equal((w.A, "Koyua"), (added.used.id, added.aliasName));
        Assert.Equal(brands, await f.NewContext().brand.CountAsync());

        // 装备修改记录接口里看得到 B → A；改编号那条日志不单独出一行
        int equipmentId = w.EquipmentsWithId[0];
        var history = Ok(await new MemberEquipmentController(f.NewContext(), f.Config).GetHistoryByStaff(equipmentId, Clerk));
        var item = Assert.Single(history!, h => h.scene == Scene);
        Assert.Equal(("brand", "品牌", "koyua", "Korua/科鲁亚", (int?)9), (item.field, item.fieldLabel, item.from, item.to, item.staffId));
    }

    [Fact]
    public async Task 两个品牌英文名只差空格时_型号系列不删()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await SeedAsync(f);
        int a = await AddBrandAsync(f, "双板", "Stockli");
        int b = await AddBrandAsync(f, "双板", " stockli");
        await AddSeriesAsync(f, "双板", "Stockli", "Laser");

        Assert.Equal(0, (await MergeAsync(f, b, a)).code);

        Assert.Equal(new[] { "双板|Stockli|Laser" }, await SeriesAsync(f));
        Assert.DoesNotContain(await LogsAsync(f), l => l.table_name == "brand_series");
    }

    [Fact]
    public async Task 合并中途失败全部回退()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        await f.NewContext().Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER block_delete BEFORE DELETE ON brand_list BEGIN SELECT RAISE(ABORT, 'blocked'); END;");
        string before = await SnapshotAsync(f);
        int logs = await AllLogCountAsync(f);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => MergeAsync(f, w.B, w.A));

        Assert.Contains("blocked", error.GetBaseException().Message);
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Equal(logs, await AllLogCountAsync(f));
    }

    // 算完要改哪些记录之后、改到之前，别人动了其中一条：条数对不上就整个撤回，让人重新合并（日志才不会记错）
    [Fact]
    public async Task 合并中途记录被别人改过_整个撤回()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        // 用触发器模拟：改养护记录的当口，一件要改的装备已经被别人改指到 A
        await f.NewContext().Database.ExecuteSqlRawAsync(
            $"CREATE TRIGGER move_equipment AFTER UPDATE OF brand_id ON care BEGIN UPDATE member_equipment SET brand_id = {w.A} WHERE id = {w.EquipmentsWithId[0]}; END;");
        string before = await SnapshotAsync(f);
        int logs = await AllLogCountAsync(f);

        var result = await MergeAsync(f, w.B, w.A);

        Assert.Equal((1, "记录刚有变动，请重新合并"), (result.code, result.message));
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Equal(logs, await AllLogCountAsync(f));
    }

    [Fact]
    public async Task 合并日志足够撤销()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var w = await WorldAsync(f);
        string before = await SnapshotAsync(f);

        Assert.Equal(0, (await MergeAsync(f, w.B, w.A)).code);
        Assert.NotEqual(before, await SnapshotAsync(f));

        // 只看日志，倒着写回去。member_equipment.brand 那条只给装备修改记录看，合并没改文字栏，撤销时不写
        var db = f.NewContext();
        static int? Id(string? value) => string.IsNullOrEmpty(value) ? null : int.Parse(value);
        foreach (var log in (await LogsAsync(f)).AsEnumerable().Reverse())
        {
            int? previous = log.field_name is "brand_id" or "equip_brand_id" ? Id(log.prev_value) : null;
            switch (log.table_name, log.field_name)
            {
                case ("care", "brand_id"):
                    await db.care.Where(c => c.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(c => c.brand_id, previous));
                    break;
                case ("member_equipment", "brand_id"):
                    await db.memberEquipment.Where(e => e.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(e => e.brand_id, previous));
                    break;
                case ("member_equipment", "brand"):
                    break;
                case ("punch_card", "equip_brand_id"):
                    await db.punchCard.Where(c => c.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(c => c.equip_brand_id, previous));
                    break;
                case ("brand_alias", "brand_id"):
                    int owner = int.Parse(log.prev_value!);
                    await db.brandAlias.Where(a => a.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(a => a.brand_id, owner));
                    break;
                case ("brand_alias", "create"):
                    await db.brandAlias.Where(a => a.id == log.key_value).ExecuteDeleteAsync();
                    break;
                case ("brand_alias", "delete"):
                    var restore = f.NewContext();
                    restore.brandAlias.Add(JsonSerializer.Deserialize<BrandAlias>(log.prev_value!)!);
                    await restore.SaveChangesAsync();
                    break;
                case ("brand_series", "brand_name"):
                    await db.series.Where(s => s.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(x => x.brand_name, log.prev_value!));
                    break;
                case ("brand_series", "delete"):
                    var series = f.NewContext();
                    series.series.Add(JsonSerializer.Deserialize<Series>(log.prev_value!)!);
                    await series.SaveChangesAsync();
                    break;
                case ("brand_list", "delete"):
                    var r = Json(log.prev_value);
                    int id = r.GetProperty("id").GetInt32();
                    string type = r.GetProperty("brand_type").GetString()!;
                    string name = r.GetProperty("brand_name").GetString()!;
                    string chinese = r.GetProperty("chinese_name").GetString()!;
                    string origin = r.GetProperty("origin").GetString()!;
                    bool hidden = r.GetProperty("hidden").GetBoolean();
                    int? staff = r.GetProperty("staff_id").ValueKind == JsonValueKind.Null ? null : r.GetProperty("staff_id").GetInt32();
                    DateTime created = r.GetProperty("create_date").GetDateTime();
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO brand_list (id, brand_type, brand_name, chinese_name, origin, hidden, staff_id, create_date) VALUES ({id}, {type}, {name}, {chinese}, {origin}, {hidden}, {staff}, {created})");
                    break;
                default:
                    Assert.Fail("日志里有撤销步骤认不得的一条：" + log.table_name + "." + log.field_name);
                    break;
            }
        }

        Assert.Equal(before, await SnapshotAsync(f));
    }
}
