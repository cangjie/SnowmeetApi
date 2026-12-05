using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using static SnowmeetApi.Tests.BrandTestData;
using Order = SnowmeetApi.Models.Order;

namespace SnowmeetApi.Tests;

/// <summary>品牌列表页的接口：查看、改名、隐藏。看列表要职级 100，改名和隐藏要 300。</summary>
public class BrandAdminTests
{
    private const string Admin = "session-1";   // 职级 300
    private const string Clerk = "session-7";   // 职级 100
    private const string Nobody = "session-3";  // 不是员工

    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private static BrandController Ctl(CoachFixture f) => new(f.NewContext());
    private static OrderController OrderCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    private static ApiResult<T> Api<T>(ActionResult<ApiResult<T>> result)
        => Assert.IsType<ApiResult<T>>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static T Ok<T>(ActionResult<ApiResult<T>> result)
    {
        var api = Api(result);
        Assert.Equal((0, ""), (api.code, api.message));
        return api.data!;
    }

    private static async Task<BrandAdminList> ListAsync(CoachFixture f, string type, string session)
        => Ok(await Ctl(f).GetBrandAdminList(type, session));

    private static async Task<ApiResult<BrandAdminRow>> RenameAsync(CoachFixture f, int id, string? name, string? chinese, string session = Admin)
        => Api(await Ctl(f).RenameBrand(new RenameBrandRequest { id = id, brandName = name!, chineseName = chinese! }, session));

    private static async Task<ApiResult<BrandAdminRow>> HideAsync(CoachFixture f, int id, bool hidden, string session = Admin)
        => Api(await Ctl(f).SetBrandHidden(new SetBrandHiddenRequest { id = id, hidden = hidden }, session));

    private static async Task<int> AddSeriesAsync(CoachFixture f, string type, string brandName, string serial)
    {
        var db = f.NewContext();
        var series = new Series { type = type, brand_name = brandName, serial_name = serial };
        db.series.Add(series);
        await db.SaveChangesAsync();
        return series.id;
    }

    private static async Task<List<string>> SeriesAsync(CoachFixture f)
        => (await f.NewContext().series.OrderBy(s => s.serial_name).ToListAsync())
            .Select(s => s.type + "|" + s.brand_name + "|" + s.serial_name).ToList();

    private static Task<List<CoreDataModLog>> LogsAsync(CoachFixture f)
        => f.NewContext().coreDataModLog
            .Where(l => l.table_name == "brand_list" || l.table_name == "brand_alias" || l.table_name == "brand_series")
            .OrderBy(l => l.id).ToListAsync();

    // 品牌、旧名字、型号系列三张表的全部内容
    private static async Task<string> SnapshotAsync(CoachFixture f)
    {
        var db = f.NewContext();
        var brands = await db.brand.OrderBy(b => b.id)
            .Select(b => new { b.id, b.brand_type, b.brand_name, b.chinese_name, b.origin, b.staff_id, b.create_date, b.hidden })
            .ToListAsync();
        var aliases = await db.brandAlias.OrderBy(a => a.id).ToListAsync();
        var series = await db.series.OrderBy(s => s.id).ToListAsync();
        return JsonSerializer.Serialize(new { brands, aliases, series });
    }

    [Fact]
    public async Task 列表_类型排序旧名字引用数和隐藏()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        int blizzard = await AddBrandAsync(f, "双板", "blizzard");
        int abba = await AddBrandAsync(f, "双板", "ABBA", hidden: true);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        await AddAliasAsync(f, "双板", "Atomicc", atomic);

        var db = f.NewContext();
        Order NewOrder(int valid, int isTest, params Care[] cares)
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", valid = valid, is_test = isTest, create_date = DateTime.Now, biz_date = DateTime.Now };
            order.cares.AddRange(cares);
            return order;
        }
        Care NewCare(int valid = 1, bool cancel = false) => new() { equipment = "双板", valid = valid, is_cancel = cancel, create_date = DateTime.Now };
        // 算进引用数的两条：没有订单的、订单有效且非测试的
        Care noOrder = NewCare(), real = NewCare();
        // 不算的四条：测试订单、没生效的订单、记录作废、记录取消
        Care test = NewCare(), draft = NewCare(), invalid = NewCare(valid: 0), cancelled = NewCare(cancel: true);
        Care headCare = NewCare();
        db.care.AddRange(noOrder, invalid, cancelled);
        db.order.AddRange(NewOrder(1, 0, real, headCare), NewOrder(1, 1, test), NewOrder(0, 0, draft));
        var usable = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", scale = "178" };
        var removed = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", scale = "180", valid = 0 };
        db.memberEquipment.AddRange(usable, removed);
        await db.SaveChangesAsync();
        foreach (var care in new[] { noOrder, real, test, draft, invalid, cancelled })
            await SetStoredCareAsync(f, care.id, null, atomic);
        await SetStoredCareAsync(f, headCare.id, null, head);
        await SetStoredEquipmentAsync(f, usable.id, null, atomic);
        await SetStoredEquipmentAsync(f, removed.id, null, atomic);

        var admin = await ListAsync(f, "双板", Admin);
        Assert.True(admin.canManage);
        Assert.Equal(new[] { abba, atomic, blizzard, head }, admin.brands.Select(b => b.id));
        var row = admin.brands.Single(b => b.id == atomic);
        Assert.Equal(("双板", "Atomic", "阿托米克", "Atomic/阿托米克", false),
            (row.brand_type, row.brand_name, row.chinese_name, row.displayedName, row.hidden));
        Assert.Equal(new[] { "Atomik", "Atomicc" }, row.aliases);
        Assert.Equal((2, 1), (row.careCount, row.equipmentCount));
        var headRow = admin.brands.Single(b => b.id == head);
        Assert.Equal((1, 0), (headRow.careCount, headRow.equipmentCount));
        Assert.Empty(headRow.aliases);
        Assert.True(admin.brands.Single(b => b.id == abba).hidden);

        var clerk = await ListAsync(f, "双板", Clerk);
        Assert.False(clerk.canManage);
        Assert.Equal(new[] { atomic, blizzard, head }, clerk.brands.Select(b => b.id));

        var nobody = Api(await Ctl(f).GetBrandAdminList("双板", Nobody));
        Assert.Equal((1, "没有权限"), (nobody.code, nobody.message));
        Assert.Null(nobody.data);
    }

    [Theory]
    [InlineData(Clerk)]
    [InlineData(Nobody)]
    public async Task 改名和隐藏要职级300(string session)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);
        string before = await SnapshotAsync(f);

        var renamed = await RenameAsync(f, atomic, "Atomic2", "", session);
        var hidden = await HideAsync(f, atomic, true, session);

        Assert.Equal((1, "没有权限"), (renamed.code, renamed.message));
        Assert.Equal((1, "没有权限"), (hidden.code, hidden.message));
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Empty(await LogsAsync(f));
    }

    [Theory]
    [InlineData("", "阿托米克", "请填写英文名")]
    [InlineData("   ", "", "请填写英文名")]
    [InlineData(null, "", "请填写英文名")]
    [InlineData("Ato/mic", "", "英文名和中文名里不能有“/”")]
    [InlineData("Atomic2", "阿/托", "英文名和中文名里不能有“/”")]
    // 26 个汉字是 52 字节
    [InlineData("超长超长超长超长超长超长超长超长超长超长超长超长超长", "", "名字太长（不超过 50 字节）")]
    [InlineData("Atomic2", "超长超长超长超长超长超长超长超长超长超长超长超长超长", "名字太长（不超过 50 字节）")]
    [InlineData("未知", "", "英文名不能是占位文字")]
    [InlineData(" HEAD ", "", "同类型里已经有这个英文名，请用合并")]
    [InlineData("hedd", "", "这是「Head/海德」用过的名字，不能改成它")]
    public async Task 改名拒绝(string? name, string chinese, string message)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Hedd", head);
        await AddSeriesAsync(f, "双板", "Atomic", "S9");
        string before = await SnapshotAsync(f);

        var result = await RenameAsync(f, atomic, name, chinese);

        Assert.Equal((1, message), (result.code, result.message));
        Assert.Null(result.data);
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Empty(await LogsAsync(f));
    }

    [Fact]
    public async Task 改名或隐藏不存在的品牌()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await SeedAsync(f);

        var renamed = await RenameAsync(f, 999999, "Whatever", "");
        var hidden = await HideAsync(f, 999999, true);

        Assert.Equal((1, "品牌不存在，请刷新列表"), (renamed.code, renamed.message));
        Assert.Equal((1, "品牌不存在，请刷新列表"), (hidden.code, hidden.message));
        Assert.Empty(await LogsAsync(f));
    }

    [Fact]
    public async Task 改名成功()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);
        Assert.Equal(0, (await HideAsync(f, atomic, true)).code);
        await AddSeriesAsync(f, "双板", "Atomic", "S1");
        await AddSeriesAsync(f, "双板", "atomic ", "S2");
        await AddSeriesAsync(f, "单板", "Atomic", "S3");
        await AddSeriesAsync(f, "双板", "Head", "S4");
        int careId = await AddCareAsync(f, "双板", null);
        await SetStoredCareAsync(f, careId, null, atomic);
        await f.NewContext().care.Where(c => c.id == careId).ExecuteUpdateAsync(s => s.SetProperty(c => c.valid, 1));
        var db = f.NewContext();
        var record = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", scale = "178" };
        db.memberEquipment.Add(record);
        await db.SaveChangesAsync();
        await SetStoredEquipmentAsync(f, record.id, null, atomic);
        int logsBefore = (await LogsAsync(f)).Count;

        var row = Assert.IsType<BrandAdminRow>((await RenameAsync(f, atomic, "  Atomic Ski ", "  ")).data);

        Assert.Equal(("Atomic Ski", "", "Atomic Ski", true), (row.brand_name, row.chinese_name, row.displayedName, row.hidden));
        Assert.Equal(new[] { "Atomic" }, row.aliases);
        Assert.Equal((1, 1), (row.careCount, row.equipmentCount));
        var brand = await f.NewContext().brand.SingleAsync(b => b.id == atomic);
        Assert.Equal(("Atomic Ski", "", true), (brand.brand_name, brand.chinese_name, brand.hidden));
        Assert.Equal(new[] { "双板|Atomic Ski|S1", "双板|Atomic Ski|S2", "单板|Atomic|S3", "双板|Head|S4" }, await SeriesAsync(f));
        // 只存编号的记录，下一次读就是新名字
        Assert.Equal("Atomic Ski", (await f.NewContext().care.SingleAsync(c => c.id == careId)).brand);
        Assert.Equal("Atomic Ski", (await f.NewContext().memberEquipment.SingleAsync(e => e.id == record.id)).brand);

        var logs = (await LogsAsync(f)).Skip(logsBefore).ToList();
        Assert.All(logs, l => Assert.Equal(("品牌改名", (int?)9, 1), (l.scene, l.staff_id, l.is_manual)));
        Assert.True(Assert.Single(logs.Select(l => l.trace_id).Distinct()) > 20260000000000000);
        Assert.Equal(new[] { "brand_name|Atomic|Atomic Ski", "chinese_name|阿托米克|" },
            logs.Where(l => l.table_name == "brand_list").Select(l => l.field_name + "|" + l.prev_value + "|" + l.current_value).OrderBy(s => s));
        Assert.All(logs.Where(l => l.table_name == "brand_list"), l => Assert.Equal(atomic, l.key_value));
        Assert.Single(logs, l => l.table_name == "brand_alias" && l.field_name == "create");
        Assert.Equal(2, logs.Count(l => l.table_name == "brand_series" && l.field_name == "brand_name" && l.current_value == "Atomic Ski"));

        // 只改大小写：不进旧名字，型号系列跟着改
        row = (await RenameAsync(f, atomic, "ATOMIC SKI", "")).data!;
        Assert.Equal("ATOMIC SKI", row.brand_name);
        Assert.Equal(new[] { "Atomic" }, row.aliases);
        Assert.Equal(new[] { "双板|ATOMIC SKI|S1", "双板|ATOMIC SKI|S2", "单板|Atomic|S3", "双板|Head|S4" }, await SeriesAsync(f));

        // 改回自己的旧名字：允许，那条旧名字删掉，当前名进旧名字
        row = (await RenameAsync(f, atomic, "atomic", "阿托米克")).data!;
        Assert.Equal(("atomic", "阿托米克"), (row.brand_name, row.chinese_name));
        Assert.Equal(new[] { "ATOMIC SKI" }, row.aliases);

        // 什么都没改：不记日志
        int count = (await LogsAsync(f)).Count;
        Assert.Equal(0, (await RenameAsync(f, atomic, " atomic", "阿托米克 ")).code);
        Assert.Equal(count, (await LogsAsync(f)).Count);

        // 别的类型里有同名的不算重名
        Assert.Equal(0, (await RenameAsync(f, atomic, "Burton", "")).code);
    }

    // 不一致的旧数据：Head 把 Atomic 现在的名字记成了自己的旧名字。认品牌时现在的名字优先，改名要顺着这条规则
    [Fact]
    public async Task 现在的名字被别人记成旧名字()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "atomic", head);
        int aliasId = await f.NewContext().brandAlias.Select(a => a.id).SingleAsync();

        // 只改中文名、大小写：不因为这条旧名字被拦
        Assert.Equal(0, (await RenameAsync(f, atomic, "ATOMIC", "阿")).code);
        Assert.Equal(head, await f.NewContext().brandAlias.Select(a => a.brand_id).SingleAsync());

        // 换英文名：原名要记成自己的旧名字，同一类型只能有一行，所以把那一行改归自己
        var row = Assert.IsType<BrandAdminRow>((await RenameAsync(f, atomic, "Atomik", "阿")).data);

        Assert.Equal(new[] { "atomic" }, row.aliases);
        var alias = await f.NewContext().brandAlias.SingleAsync();
        Assert.Equal((aliasId, atomic), (alias.id, alias.brand_id));
        var log = Assert.Single(await LogsAsync(f), l => l.table_name == "brand_alias");
        Assert.Equal(("brand_id", aliasId, head.ToString(), atomic.ToString()),
            (log.field_name, log.key_value, log.prev_value, log.current_value));
    }

    [Fact]
    public async Task 隐藏和取消隐藏()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);

        Assert.True((await HideAsync(f, atomic, true)).data!.hidden);
        Assert.True((await HideAsync(f, atomic, true)).data!.hidden);
        Assert.False((await HideAsync(f, atomic, false)).data!.hidden);

        Assert.False((await f.NewContext().brand.SingleAsync(b => b.id == atomic)).hidden);
        var logs = await LogsAsync(f);
        Assert.Equal(new[] { "False>True", "True>False" }, logs.Select(l => l.prev_value + ">" + l.current_value));
        Assert.All(logs, l => Assert.Equal(("brand_list", "hidden", atomic, "品牌隐藏设置", (int?)9, 1),
            (l.table_name, l.field_name, l.key_value, l.scene, l.staff_id, l.is_manual)));
    }

    [Fact]
    public async Task 改名中途失败全部回退()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        await AddSeriesAsync(f, "双板", "Atomic", "S9");
        await f.NewContext().Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER block_series BEFORE UPDATE ON brand_series BEGIN SELECT RAISE(ABORT, 'blocked'); END;");
        string before = await SnapshotAsync(f);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RenameAsync(f, atomic, "Atomik", "新中文"));

        Assert.Contains("blocked", error.GetBaseException().Message);
        Assert.Equal(before, await SnapshotAsync(f));
        Assert.Empty(await LogsAsync(f));
    }

    [Fact]
    public async Task 改名日志足够撤销()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        await AddSeriesAsync(f, "双板", "Atomic", "S1");
        await AddSeriesAsync(f, "双板", "atomic ", "S2");
        string before = await SnapshotAsync(f);

        Assert.Equal(0, (await RenameAsync(f, atomic, "Atomik", "新中文")).code);
        Assert.NotEqual(before, await SnapshotAsync(f));

        // 只看日志，倒着写回去
        var db = f.NewContext();
        foreach (var log in (await LogsAsync(f)).AsEnumerable().Reverse())
        {
            switch (log.table_name, log.field_name)
            {
                case ("brand_list", "brand_name"):
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE brand_list SET brand_name = {log.prev_value} WHERE id = {log.key_value}");
                    break;
                case ("brand_list", "chinese_name"):
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE brand_list SET chinese_name = {log.prev_value} WHERE id = {log.key_value}");
                    break;
                case ("brand_alias", "create"):
                    await db.brandAlias.Where(a => a.id == log.key_value).ExecuteDeleteAsync();
                    break;
                case ("brand_alias", "delete"):
                    var alias = JsonSerializer.Deserialize<BrandAlias>(log.prev_value!)!;
                    Assert.Equal(log.key_value, alias.id);
                    var restore = f.NewContext();
                    restore.brandAlias.Add(alias);
                    await restore.SaveChangesAsync();
                    break;
                case ("brand_series", "brand_name"):
                    await db.series.Where(s => s.id == log.key_value).ExecuteUpdateAsync(s => s.SetProperty(x => x.brand_name, log.prev_value!));
                    break;
                default:
                    Assert.Fail("日志里有撤销步骤认不得的一条：" + log.table_name + "." + log.field_name);
                    break;
            }
        }

        Assert.Equal(before, await SnapshotAsync(f));
    }

    [Fact]
    public async Task 品牌养护订单_按时间倒序过滤分页与合并装备展示()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, head, _) = await SeedAsync(f);
        int abba = await AddBrandAsync(f, "双板", "ABBA", hidden: true);

        var db = f.NewContext();
        var srcEq = new MemberEquipment
        {
            member_id = CoachFixture.StudentA,
            equipment = "双板",
            scale = "165",
            valid = 1
        };
        var dstEq = new MemberEquipment
        {
            member_id = CoachFixture.StudentA,
            equipment = "双板",
            scale = "175",
            serials = "DST-75",
            valid = 1
        };
        db.memberEquipment.AddRange(srcEq, dstEq);
        await db.SaveChangesAsync();
        await SetStoredEquipmentAsync(f, srcEq.id, null, atomic);
        await SetStoredEquipmentAsync(f, dstEq.id, null, head);

        srcEq.is_merge = 1;
        srcEq.merge_id = dstEq.id;
        db.memberEquipment.Entry(srcEq).State = EntityState.Modified;

        DateTime t1 = new DateTime(2026, 12, 1, 10, 0, 0);
        DateTime t2 = new DateTime(2026, 12, 3, 15, 0, 0);
        DateTime t3 = new DateTime(2026, 12, 4, 9, 0, 0);

        Order MakeOrder(string code, DateTime bizDate, string type = "养护", int valid = 1, int isTest = 0, params Care[] cares)
        {
            var o = new Order
            {
                code = code,
                type = type,
                shop = "万龙服务中心",
                member_id = type == "内部养护" ? null : CoachFixture.StudentA,
                contact_name = type == "内部养护" ? null : "张三",
                contact_num = type == "内部养护" ? null : "13800001111",
                biz_date = bizDate,
                create_date = bizDate,
                dealed = 1,
                valid = valid,
                is_test = isTest
            };
            o.cares.AddRange(cares);
            return o;
        }

        Care olderCare = new() { equipment = "双板", scale = "165", member_equipment_id = srcEq.id, need_wax = 1, valid = 1, create_date = t1 };
        Care midCare1 = new() { equipment = "双板", scale = "168", need_edge = 1, edge_degree = "88", valid = 1, create_date = t2 };
        Care midCare2 = new() { equipment = "双板", scale = "172", need_wax = 1, valid = 1, create_date = t2 };
        Care cancelledCare = new() { equipment = "双板", scale = "160", is_cancel = true, valid = 1, create_date = t2 };
        Care otherBrandCare = new() { equipment = "双板", scale = "170", valid = 1, create_date = t2 };
        Care newestInternalCare = new() { equipment = "双板", scale = "174", need_wax = 1, valid = 1, create_date = t3 };
        Care testOrderCare = new() { equipment = "双板", scale = "170", valid = 1, create_date = t3 };
        Care invalidOrderCare = new() { equipment = "双板", scale = "170", valid = 1, create_date = t3 };
        Care hiddenBrandCare = new() { equipment = "双板", scale = "162", valid = 1, create_date = t3 };

        Order o1 = MakeOrder("YH_OLD", t1, "养护", 1, 0, olderCare);
        Order o2 = MakeOrder("YH_MID", t2, "养护", 1, 0, midCare1, midCare2, cancelledCare, otherBrandCare);
        Order o3 = MakeOrder("NB_NEW", t3, "内部养护", 1, 0, newestInternalCare);
        Order oTest = MakeOrder("YH_TEST", t3, "养护", 1, 1, testOrderCare);
        Order oInvalid = MakeOrder("YH_INV", t3, "养护", 0, 0, invalidOrderCare);
        Order oHidden = MakeOrder("YH_HID", t3, "养护", 1, 0, hiddenBrandCare);

        db.order.AddRange(o1, o2, o3, oTest, oInvalid, oHidden);
        await db.SaveChangesAsync();

        foreach (var c in new[] { olderCare, midCare1, midCare2, cancelledCare, newestInternalCare, testOrderCare, invalidOrderCare })
            await SetStoredCareAsync(f, c.id, null, atomic);
        await SetStoredCareAsync(f, otherBrandCare.id, null, head);
        await SetStoredCareAsync(f, hiddenBrandCare.id, null, abba);

        // 非员工拒绝
        var unauth = Api(await OrderCtl(f).GetOrdersByStaffPaged(
            null, null, "养护", null, null, null, Nobody, null, isTest: false, pageIndex: 1, pageSize: 50, brandId: atomic));
        Assert.Equal(1, unauth.code);

        // 普通店员不能查看隐藏品牌，但可查看正常品牌
        var clerkHidden = Api(await OrderCtl(f).GetOrdersByStaffPaged(
            null, null, "养护", null, null, null, Clerk, null, isTest: false, pageIndex: 1, pageSize: 50, brandId: abba));
        Assert.Equal(1, clerkHidden.code);
        var adminHidden = Ok(await OrderCtl(f).GetOrdersByStaffPaged(
            null, null, "养护", null, null, null, Admin, null, isTest: false, pageIndex: 1, pageSize: 50, brandId: abba));
        Assert.Equal(1, adminHidden.total);

        // 第 1 页每页 2 单：倒序应先返回 NB_NEW (t3)，再返回 YH_MID (t2)
        var page1 = Ok(await OrderCtl(f).GetOrdersByStaffPaged(
            null, null, "养护", null, null, null, Clerk, null, isTest: false, pageIndex: 1, pageSize: 2, brandId: atomic));
        Assert.Equal(3, page1.total);
        Assert.Equal(new[] { "NB_NEW", "YH_MID" }, page1.items.Select(i => i.code));
        Assert.Equal(4, page1.items[1].cares!.Count); // 保留整单格式

        // 第 2 页：返回 YH_OLD (t1)；已合并源装备保留原 member_equipment_id 并显示目标 Head/海德 175
        var page2 = Ok(await OrderCtl(f).GetOrdersByStaffPaged(
            null, null, "养护", null, null, null, Clerk, null, isTest: false, pageIndex: 2, pageSize: 2, brandId: atomic));
        var oldRow = Assert.Single(page2.items);
        Assert.Equal("YH_OLD", oldRow.code);
        var mergedItem = Assert.Single(oldRow.cares!);
        Assert.Equal(srcEq.id, mergedItem.member_equipment_id);
        Assert.NotNull(mergedItem.mergedEquipment);
        Assert.Equal(("Head/海德", "175", "DST-75"), (mergedItem.brand, mergedItem.scale, mergedItem.serials));
    }
}
