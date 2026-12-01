using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Services;
using static SnowmeetApi.Tests.BrandTestData;
using Sync = SnowmeetApi.Tests.CareDetailEquipmentSyncTests;

namespace SnowmeetApi.Tests;

/// <summary>
/// 选品牌的接口：隐藏品牌不出现在列表里，但手动输入名字能用上；手动输入旧名字得到现在的品牌。
/// 线上旧版小程序仍调 UpdateBrandByStaff，新页面调 AddBrandByStaff。
/// </summary>
public class BrandPickerApiTests
{
    private const string Clerk = "session-7";

    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    private static T Value<T>(IActionResult? result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);

    private static async Task<List<Brand>> OldAddAsync(CoachFixture f, string type, string? name, string? chinese)
    {
        var api = Value<ApiResult<List<Brand>>>((await CareCtl(f).UpdateBrandByStaff(type, name!, chinese!, Clerk)).Result);
        Assert.Equal(0, api.code);
        return api.data!;
    }

    private static async Task<BrandAddResult> NewAddAsync(CoachFixture f, string type, string name, string? chinese)
    {
        var api = Value<ApiResult<BrandAddResult>>((await CareCtl(f).AddBrandByStaff(type, name, chinese!, Clerk)).Result);
        Assert.Equal((0, ""), (api.code, api.message));
        return api.data!;
    }

    private static async Task<List<Brand>> PickListAsync(CoachFixture f, string type)
    {
        var api = Value<ApiResult<List<Brand>>>((await CareCtl(f).GetBrands(type)).Result);
        Assert.Equal(0, api.code);
        return api.data!;
    }

    private static Task<int> BrandCount(CoachFixture f) => f.NewContext().brand.CountAsync();

    private static Task HideAsync(CoachFixture f, int brandId)
        => f.NewContext().brand.Where(b => b.id == brandId).ExecuteUpdateAsync(s => s.SetProperty(b => b.hidden, true));

    private static Task<bool> IsHiddenAsync(CoachFixture f, int brandId)
        => f.NewContext().brand.Where(b => b.id == brandId).Select(b => b.hidden).SingleAsync();

    [Fact]
    public async Task 选品牌接口不返回隐藏品牌()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        await AddBrandAsync(f, "双板", "ABBA", hidden: true);

        Assert.Equal(new[] { atomic, head }, (await PickListAsync(f, "双板")).Select(b => b.id));

        var legacy = await new MaintainLiveController(f.NewContext(), f.Config).GetBrand("双板");
        Assert.Equal(new[] { atomic, head }, legacy.Value!.Select(b => b.id));
    }

    [Fact]
    public async Task 手动输入隐藏品牌名能用上()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        int abba = await AddBrandAsync(f, "双板", "ABBA", hidden: true);
        await AddBrandAsync(f, "双板", "Zzz测试", hidden: true);
        int brands = await BrandCount(f);

        var oldList = await OldAddAsync(f, "双板", "ABBA", null);
        var added = await NewAddAsync(f, "双板", "abba", null);

        // 这次用上的隐藏品牌带在列表里（按英文名排序），别的隐藏品牌不带
        Assert.Equal(new[] { abba, atomic, head }, oldList.Select(b => b.id));
        Assert.Equal(new[] { abba, atomic, head }, added.brands.Select(b => b.id));
        Assert.Equal((abba, (string?)null), (added.used.id, added.aliasName));
        Assert.Equal(brands, await BrandCount(f));
        Assert.True(await IsHiddenAsync(f, abba));
    }

    [Fact]
    public async Task 手动输入旧名字得到现在的品牌()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        int brands = await BrandCount(f);

        var added = await NewAddAsync(f, "双板", " atomik ", "随便写的");
        Assert.Equal((atomic, "Atomic/阿托米克", "atomik"), (added.used.id, added.used.displayedName, added.aliasName));
        Assert.Equal(new[] { atomic, head }, added.brands.Select(b => b.id));

        // 输入现在的名字（换大小写）不算旧名字
        Assert.Null((await NewAddAsync(f, "双板", "ATOMIC", null)).aliasName);

        var oldList = await OldAddAsync(f, "双板", "Atomik", null);
        Assert.Equal(new[] { "Atomic", "Head" }, oldList.Select(b => b.brand_name));
        Assert.Equal(brands, await BrandCount(f));
    }

    // 隐藏的品牌被旧名字认到时，列表里同样带上它
    [Fact]
    public async Task 旧名字认到隐藏品牌_列表带上它()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        await HideAsync(f, atomic);

        var added = await NewAddAsync(f, "双板", "Atomik", null);

        Assert.Equal((atomic, "Atomik"), (added.used.id, added.aliasName));
        Assert.Equal(new[] { atomic, head }, added.brands.Select(b => b.id));
        Assert.Equal(new[] { head }, (await PickListAsync(f, "双板")).Select(b => b.id));
    }

    [Fact]
    public async Task 手动输入新品牌_英文按原样中文取斜杠前()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await SeedAsync(f);

        var added = await NewAddAsync(f, "双板", "newski ", " 新中文 /多写的");

        var saved = await f.NewContext().brand.SingleAsync(b => b.id == added.used.id);
        Assert.Equal(("双板", "newski ", "新中文", (int?)10), (saved.brand_type, saved.brand_name, saved.chinese_name, saved.staff_id));
        Assert.Null(added.aliasName);
        Assert.Contains(added.brands, b => b.id == added.used.id);

        var oldList = await OldAddAsync(f, "单板", "newboard", " 板中文 /多写的");
        Assert.Equal("板中文", Assert.Single(oldList, b => b.brand_name == "newboard").chinese_name);
    }

    [Fact]
    public async Task 隐藏品牌不影响显示和保存()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var placed = await Sync.SaveAndPlaceAsync(f, CoachFixture.StudentA, Sync.NewCare("双板", "atomic", "178", "S-1"));
        var care = await f.NewContext().care.SingleAsync(c => c.order_id == placed.id);
        int equipmentId = care.member_equipment_id!.Value;
        var db = f.NewContext();
        var card = new PunchCard { biz_type = "养护", card_name = "机打蜡季卡", member_id = CoachFixture.StudentA, equip_type = "双板", equip_scale = "178" };
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        await SetStoredCareAsync(f, care.id, null, atomic);
        await SetStoredEquipmentAsync(f, equipmentId, null, atomic);
        await SetStoredCardAsync(f, card.id, null, atomic);
        await HideAsync(f, atomic);
        int brands = await BrandCount(f);

        // 读出来带名字
        var loaded = await Sync.LoadOrderCareAsync(f, placed.id, care.id);
        Assert.Equal("Atomic/阿托米克", loaded.brand);
        Assert.Equal("Atomic/阿托米克", (await f.NewContext().memberEquipment.SingleAsync(e => e.id == equipmentId)).brand);
        Assert.Equal("Atomic/阿托米克", (await f.NewContext().punchCard.SingleAsync(c => c.id == card.id)).equip_brand);
        // 能按品牌搜到
        Assert.Contains(atomic, (await BrandCatalog.LoadAsync(f.NewContext())).SearchIds("atom"));

        // 改备注、改序列号、改长度存回后品牌不变，隐藏状态也不变
        var edit = Sync.StripNavsForPost(loaded);
        edit.memo = "隐藏品牌改备注";
        await Sync.SaveEditByStaffAsync(f, edit);
        var record = await f.NewContext().memberEquipment.SingleAsync(e => e.id == equipmentId);
        await new MemberEquipmentService(f.NewContext(), f.Config).UpdateByStaffAsync(
            equipmentId, record.equipment, record.brand, record.scale, "S-2", record.image_id, 10);
        var cardResult = await new RentController(f.NewContext(), f.Config, new Http())
            .UpdatePunchCardEquipByStaff(card.id, "双板", "Atomic/阿托米克", "180", "session-1");
        Assert.Equal(0, Value<ApiResult<object>>(cardResult.Result).code);

        Assert.Equal(((string?)null, (int?)atomic), await StoredCareAsync(f, care.id));
        Assert.Equal(((string?)null, (int?)atomic), await StoredEquipmentAsync(f, equipmentId));
        Assert.Equal(((string?)null, (int?)atomic), await StoredCardAsync(f, card.id));
        Assert.Equal(brands, await BrandCount(f));
        Assert.True(await IsHiddenAsync(f, atomic));
    }

    [Theory]
    [InlineData("session-3", "双板", "newski", "没有权限")]
    [InlineData(Clerk, "雪杖", "newski", "请先选择装备类型")]
    [InlineData(Clerk, null, "newski", "请先选择装备类型")]
    [InlineData(Clerk, "双板", null, "请填写正确的英文名称")]
    [InlineData(Clerk, "双板", "  ", "请填写正确的英文名称")]
    [InlineData(Clerk, "双板", "未知", "请填写正确的英文名称")]
    [InlineData(Clerk, "双板", "cloud/云", "请填写正确的英文名称")]
    // 26 个汉字是 52 字节，超过品牌表的 50 字节
    [InlineData(Clerk, "双板", "超长超长超长超长超长超长超长超长超长超长超长超长超长", "品牌名太长或保存失败，没有新增")]
    public async Task 新接口的拒绝(string session, string? type, string? name, string message)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await SeedAsync(f);
        int brands = await BrandCount(f);

        var api = Value<ApiResult<BrandAddResult>>((await CareCtl(f).AddBrandByStaff(type!, name!, null!, session)).Result);

        Assert.Equal((1, message), (api.code, api.message));
        Assert.Null(api.data);
        Assert.Equal(brands, await BrandCount(f));
    }
}
