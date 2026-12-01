using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Services;
using static SnowmeetApi.Tests.BrandTestData;
using Order = SnowmeetApi.Models.Order;
using Sync = SnowmeetApi.Tests.CareDetailEquipmentSyncTests;

namespace SnowmeetApi.Tests;

/// <summary>
/// 「品牌改没改」按品牌算，不按文字算（设计五之 3）：同一个品牌换种写法（旧名字、只写英文）不算改，
/// 不记修改日志、不动顾客装备列表。详情页输入新品牌、旧系统入口新建品牌都走同一套认品牌规则。
/// </summary>
public class BrandChangeRulesTests
{
    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    // 开一单一件新装备（双板 atomic 178），订单和装备列表里都只存编号；Atomic 有个旧名字 Atomik
    private static async Task<(int orderId, int careId, int equipmentId, int atomic, int head)> PlacedAsync(CoachFixture f)
    {
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        var placed = await Sync.SaveAndPlaceAsync(f, CoachFixture.StudentA, Sync.NewCare("双板", "atomic", "178", "S-1"));
        var care = await f.NewContext().care.SingleAsync(c => c.order_id == placed.id);
        await SetStoredCareAsync(f, care.id, null, atomic);
        await SetStoredEquipmentAsync(f, care.member_equipment_id!.Value, null, atomic);
        return (placed.id, care.id, care.member_equipment_id!.Value, atomic, head);
    }

    private static async Task<Care> EditAsync(CoachFixture f, int orderId, int careId, Action<Care> edit)
    {
        var care = Sync.StripNavsForPost(await Sync.LoadOrderCareAsync(f, orderId, careId));
        edit(care);
        return await Sync.SaveEditByStaffAsync(f, care);
    }

    private static Task<List<CoreDataModLog>> LogsAsync(CoachFixture f, string table, string field, int key)
        => f.NewContext().coreDataModLog
            .Where(l => l.table_name.ToLower() == table && l.field_name == field && l.key_value == key && l.scene != "新增养护装备")
            .OrderBy(l => l.id).ToListAsync();

    private static async Task<int> LogCountAsync(CoachFixture f, string table, int key)
        => await f.NewContext().coreDataModLog.CountAsync(l => l.table_name.ToLower() == table && l.key_value == key);

    private static Task<int> BrandCount(CoachFixture f) => f.NewContext().brand.CountAsync();

    [Theory]
    [InlineData("Atomik")]
    [InlineData("atomic")]
    public async Task 详情页换成同一品牌的另一种写法_不算改(string written)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId, atomic, _) = await PlacedAsync(f);
        int equipmentLogs = await LogCountAsync(f, "member_equipment", equipmentId);
        int records = await f.NewContext().memberEquipment.CountAsync(e => e.member_id == CoachFixture.StudentA);

        await EditAsync(f, orderId, careId, c => c.brand = written);

        Assert.Empty(await LogsAsync(f, "care", "brand", careId));
        Assert.Equal(((string?)null, (int?)atomic), await StoredCareAsync(f, careId));
        Assert.Equal(((string?)null, (int?)atomic), await StoredEquipmentAsync(f, equipmentId));
        Assert.Equal(records, await f.NewContext().memberEquipment.CountAsync(e => e.member_id == CoachFixture.StudentA));
        Assert.Equal(equipmentLogs, await LogCountAsync(f, "member_equipment", equipmentId));
    }

    [Fact]
    public async Task 详情页换品牌_记改前改后的名字()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId, _, head) = await PlacedAsync(f);

        await EditAsync(f, orderId, careId, c => c.brand = "head");

        var log = Assert.Single(await LogsAsync(f, "care", "brand", careId));
        Assert.Equal(("Atomic/阿托米克", "Head/海德"), (log.prev_value, log.current_value));
        Assert.Empty(await LogsAsync(f, "care", "brand_id", careId));
        Assert.Equal(((string?)null, (int?)head), await StoredCareAsync(f, careId));
        Assert.Equal(((string?)null, (int?)head), await StoredEquipmentAsync(f, equipmentId));
        var history = await new MemberEquipmentService(f.NewContext(), f.Config).GetHistoryAsync(equipmentId);
        var change = Assert.Single(history, h => h.kind == "update" && h.field == "brand");
        Assert.Equal(("Atomic/阿托米克", "Head/海德"), (change.from, change.to));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ATOMIC/阿托米克老写法")]
    public async Task 只改备注_不记品牌变化(string? storedText)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId, atomic, _) = await PlacedAsync(f);
        await SetStoredCareAsync(f, careId, storedText, atomic);
        await SetStoredEquipmentAsync(f, equipmentId, storedText, atomic);

        await EditAsync(f, orderId, careId, c => c.memo = "只改备注");

        Assert.Empty(await LogsAsync(f, "care", "brand", careId));
        Assert.Empty(await LogsAsync(f, "care", "brand_id", careId));
        Assert.Empty(await LogsAsync(f, "member_equipment", "brand", equipmentId));
        Assert.Equal((storedText, (int?)atomic), await StoredCareAsync(f, careId));
        Assert.Equal((storedText, (int?)atomic), await StoredEquipmentAsync(f, equipmentId));
    }

    [Fact]
    public async Task 旧版页面回传不带编号_没有假日志()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId, atomic, _) = await PlacedAsync(f);

        await EditAsync(f, orderId, careId, c => { c.brand_id = null; c.memo = "旧版只改备注"; });

        Assert.Equal(((string?)null, (int?)atomic), await StoredCareAsync(f, careId));
        Assert.Empty(await LogsAsync(f, "care", "brand_id", careId));
        Assert.Empty(await LogsAsync(f, "care", "brand", careId));
    }

    // ---------- 认不出品牌的老记录：店员没改品牌，详情页保存和装备列表同步都不建品牌（用户 2026-12-01） ----------

    // 订单和装备列表里都是认不出、没有编号的原文字
    private static async Task<(int orderId, int careId, int equipmentId)> PlacedUnknownAsync(CoachFixture f, string? equipmentBrand = "老牌子")
    {
        var (orderId, careId, equipmentId, _, _) = await PlacedAsync(f);
        await SetStoredCareAsync(f, careId, "老牌子", null);
        await SetStoredEquipmentAsync(f, equipmentId, equipmentBrand, null);
        return (orderId, careId, equipmentId);
    }

    private static Task<List<MemberEquipment>> MemberRecordsAsync(CoachFixture f)
        => f.NewContext().memberEquipment.Where(e => e.member_id == CoachFixture.StudentA && e.valid == 1)
            .OrderBy(e => e.id).ToListAsync();

    [Fact]
    public async Task 认不出的老单_详情页只改装备类型_订单和档案都不建品牌()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId) = await PlacedUnknownAsync(f);
        int brands = await BrandCount(f);

        await EditAsync(f, orderId, careId, c => c.equipment = "单板");

        Assert.Equal(brands, await BrandCount(f));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredCareAsync(f, careId));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredEquipmentAsync(f, equipmentId));
        var record = Assert.Single(await MemberRecordsAsync(f));
        Assert.Equal((equipmentId, "单板"), (record.id, record.equipment));
        Assert.Empty(await LogsAsync(f, "care", "brand", careId));
        Assert.Empty(await LogsAsync(f, "member_equipment", "brand", equipmentId));
    }

    // 老单没挂装备档案：同步会新建一条档案，品牌照抄订单上的原文字，不能因为是新记录就去建品牌
    [Theory]
    [InlineData("单板", "178")]
    [InlineData("双板", "180")]
    public async Task 认不出的老单没挂档案_没改品牌_新建的档案照抄原文字不建品牌(string equipment, string scale)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId) = await PlacedUnknownAsync(f);
        await f.NewContext().care.Where(c => c.id == careId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.member_equipment_id, (int?)null));
        await f.NewContext().memberEquipment.Where(e => e.id == equipmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.valid, 0));
        int brands = await BrandCount(f);

        var saved = await EditAsync(f, orderId, careId, c => { c.equipment = equipment; c.scale = scale; });

        Assert.Equal(brands, await BrandCount(f));
        var created = Assert.Single(await MemberRecordsAsync(f));
        Assert.Equal((saved.member_equipment_id!.Value, equipment, scale), (created.id, created.equipment, created.scale));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredEquipmentAsync(f, created.id));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredCareAsync(f, careId));
    }

    // 档案上没填品牌：同步把订单上的原文字补过去，同样不建品牌
    [Fact]
    public async Task 认不出的老单_档案没填品牌_补上原文字不建品牌()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId) = await PlacedUnknownAsync(f, equipmentBrand: null);
        int brands = await BrandCount(f);

        await EditAsync(f, orderId, careId, c => c.scale = "180");

        Assert.Equal(brands, await BrandCount(f));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredEquipmentAsync(f, equipmentId));
        Assert.Equal(((string?)"老牌子", (int?)null), await StoredCareAsync(f, careId));
    }

    [Fact]
    public async Task 认不出的老单没挂档案_店员改成新品牌_照常建品牌()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId) = await PlacedUnknownAsync(f);
        await f.NewContext().care.Where(c => c.id == careId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.member_equipment_id, (int?)null));
        await f.NewContext().memberEquipment.Where(e => e.id == equipmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.valid, 0));
        int brands = await BrandCount(f);

        await EditAsync(f, orderId, careId, c => c.brand = "新牌子");

        Assert.Equal(brands + 1, await BrandCount(f));
        int brandId = (await f.NewContext().brand.SingleAsync(b => b.brand_name == "新牌子")).id;
        Assert.Equal(((string?)null, (int?)brandId), await StoredCareAsync(f, careId));
        var created = Assert.Single(await MemberRecordsAsync(f));
        Assert.Equal(((string?)null, (int?)brandId), await StoredEquipmentAsync(f, created.id));
    }

    [Fact]
    public async Task 详情页输入新品牌()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, equipmentId, _, _) = await PlacedAsync(f);
        int brands = await BrandCount(f);

        await EditAsync(f, orderId, careId, c => { c.brand = "详情新牌/新中文"; c.series = "S9"; });

        var created = await f.NewContext().brand.SingleAsync(b => b.brand_name == "详情新牌");
        Assert.Equal((int?)10, created.staff_id);
        Assert.Equal(brands + 1, await BrandCount(f));
        Assert.Equal(((string?)null, (int?)created.id), await StoredCareAsync(f, careId));
        Assert.Equal(((string?)null, (int?)created.id), await StoredEquipmentAsync(f, equipmentId));
        var series = await f.NewContext().series.SingleAsync(s => s.serial_name == "S9");
        Assert.Equal(("详情新牌", "双板"), (series.brand_name, series.type));
    }

    [Fact]
    public async Task 装备管理页改成同一品牌别的写法_不记修改()
    {
        await using var f = await CoachFixture.Create();
        var (_, _, equipmentId, atomic, _) = await PlacedAsync(f);
        var record = await f.NewContext().memberEquipment.SingleAsync(e => e.id == equipmentId);
        int logs = await LogCountAsync(f, "member_equipment", equipmentId);

        await new MemberEquipmentService(f.NewContext(), f.Config).UpdateByStaffAsync(
            equipmentId, record.equipment, "Atomik/随便写", record.scale, record.serials, record.image_id, 10);

        Assert.Equal(logs, await LogCountAsync(f, "member_equipment", equipmentId));
        Assert.Equal(((string?)null, (int?)atomic), await StoredEquipmentAsync(f, equipmentId));
    }

    [Fact]
    public async Task 季卡改装备_同一品牌不改()
    {
        await using var f = await CoachFixture.Create();
        var (_, _, burton) = await SeedAsync(f);
        await AddAliasAsync(f, "单板", "Burtan", burton);
        var db = f.NewContext();
        var card = new PunchCard { biz_type = "养护", card_name = "机打蜡季卡", member_id = CoachFixture.StudentA, equip_type = "单板", equip_scale = "156" };
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        await SetStoredCardAsync(f, card.id, null, burton);

        var result = await new RentController(f.NewContext(), f.Config, new Http())
            .UpdatePunchCardEquipByStaff(card.id, "单板", "Burtan", "156", "session-1");

        Assert.Equal(0, ((ApiResult<object>)((OkObjectResult)result.Result!).Value!).code);
        Assert.Equal(((string?)null, (int?)burton), await StoredCardAsync(f, card.id));
        var log = await f.NewContext().coreDataModLog.SingleAsync(l => l.table_name == "punch_card" && l.key_value == card.id);
        Assert.Equal(log.prev_value, log.current_value);
    }

    [Fact]
    public async Task 旧系统入口认旧名字()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        int brands = await BrandCount(f);

        await new MaintainLiveController(f.NewContext(), f.Config).UpdateBrand("Atomik/阿托米克", "双板");
        Assert.Equal(brands, await BrandCount(f));

        await new MaintainLiveController(f.NewContext(), f.Config).UpdateBrand(" 旧系统新牌 / 中文 ", "双板");
        var created = await f.NewContext().brand.SingleAsync(b => b.brand_name == "旧系统新牌");
        Assert.Equal("中文", created.chinese_name);
        Assert.Equal(brands + 1, await BrandCount(f));
    }
}
