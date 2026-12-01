using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Newtonsoft.Json.Linq;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Services;
using static SnowmeetApi.Tests.BrandTestData;
using Order = SnowmeetApi.Models.Order;

namespace SnowmeetApi.Tests;

/// <summary>
/// 直接在库里按品牌文字查、或只取部分字段的 7 处（设计五之 4）。只存编号以后库里的文字是空的，
/// 这些地方要改成按编号查，或者查出编号后自己换名字。数据一律「只有编号」。
/// </summary>
public class BrandQuerySitesTests
{
    private const string Wanlong = "万龙服务中心";
    private const string Clerk = "session-7";
    private static readonly DateTime Now = DateTime.Now;

    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static OrderController OrderCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    private static T Data<T>(ActionResult<ApiResult<T>> result)
    {
        var api = (ApiResult<T>)((OkObjectResult)result.Result!).Value!;
        Assert.Equal(0, api.code);
        return api.data!;
    }

    private static async Task<int> AddOrderAsync(CoachFixture f, params Care[] cares)
    {
        var db = f.NewContext();
        var order = new Order
        {
            type = "养护", shop = Wanlong, valid = 1, is_test = 0, member_id = CoachFixture.StudentA,
            biz_date = Now.AddHours(-1), create_date = Now.AddHours(-1), pay_option = "普通",
            code = "WF_YH_261201_00001"   // 订单生效时按订单号拼任务编号
        };
        order.cares.AddRange(cares);
        db.order.Add(order);
        await db.SaveChangesAsync();
        return order.id;
    }

    private static Care NewTicket(bool pending, string scale = "178")
    {
        var care = new Care { equipment = "双板", scale = scale, valid = 1, create_date = Now.AddHours(-1), task_flow_code = "F", biz_type = "雪季养护" };
        care.tasks.Add(new CareTask { task_name = "安全检查", status = "已完成", sort = 10, create_date = Now.AddHours(-1) });
        care.tasks.Add(new CareTask { task_name = "修刃", status = pending ? null : "已完成", sort = 20, create_date = Now.AddHours(-1) });
        care.tasks.Add(new CareTask { task_name = "发板", sort = 60, create_date = Now.AddHours(-1) });
        return care;
    }

    // 四件装备：只有编号的 Atomic、回填过但旧文字对不上的（编号是 Atomic）、没有编号的老文字、另一个品牌
    private static async Task<(int linked, int backfilled, int textOnly, int other, int atomic)> SeedFourAsync(CoachFixture f, bool pending)
    {
        var (atomic, head, _) = await SeedAsync(f);
        await AddAliasAsync(f, "双板", "Atomik", atomic);
        var cares = new[] { NewTicket(pending), NewTicket(pending), NewTicket(pending), NewTicket(pending) };
        await AddOrderAsync(f, cares);
        await SetStoredCareAsync(f, cares[0].id, null, atomic);
        await SetStoredCareAsync(f, cares[1].id, "阿童木旧写法", atomic);
        await SetStoredCareAsync(f, cares[2].id, "Atomic 老单", null);
        await SetStoredCareAsync(f, cares[3].id, null, head);
        return (cares[0].id, cares[1].id, cares[2].id, cares[3].id, atomic);
    }

    private static async Task<int[]> UnpickedIds(CoachFixture f, string brand)
        => Data(await CareCtl(f).GetUnpickedCareItemsByStaff(null, null, brand, null, Clerk, pageIndex: 1, pageSize: 50))
            .items.Select(c => c.id).OrderBy(id => id).ToArray();

    private static async Task<int[]> IncompleteIds(CoachFixture f, string brand)
        => Data(await CareCtl(f).GetIncompleteCareItemsByStaff(null, null, brand, null, Clerk, pageIndex: 1, pageSize: 50))
            .items.Select(c => c.id).OrderBy(id => id).ToArray();

    private static async Task AssertBrandSearch(Func<string, Task<int[]>> search, (int linked, int backfilled, int textOnly, int other, int atomic) ids)
    {
        // 现在的名字：两条有编号的，加上没编号、文字里带它的
        Assert.Equal(new[] { ids.linked, ids.backfilled, ids.textOnly }, await search("Atomic"));
        // 旧名字：只认到有编号的两条
        Assert.Equal(new[] { ids.linked, ids.backfilled }, await search("Atomik"));
        // 回填过的记录库里留着的旧文字，已经不属于这个品牌，不能再搜到它
        Assert.Empty(await search("阿童木旧写法"));
        Assert.Equal(new[] { ids.textOnly }, await search("老单"));
    }

    [Fact]
    public async Task 上次养护_只有编号的记录出得来()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var (atomic, _, _) = await SeedAsync(f);
        var care = new Care { equipment = "双板", scale = "178", valid = 1, create_date = Now.AddDays(-3), biz_type = "雪季养护" };
        await AddOrderAsync(f, care);
        await SetStoredCareAsync(f, care.id, null, atomic);

        var data = Data(await CareCtl(f).GetMemberCaredEquipments(CoachFixture.StudentA, "双板", Clerk));

        var row = Assert.Single(JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(data)));
        Assert.Equal("Atomic/阿托米克", (string?)row["brand"]);
    }

    [Fact]
    public async Task 未发板按品牌搜()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var ids = await SeedFourAsync(f, pending: false);
        await AssertBrandSearch(q => UnpickedIds(f, q), ids);
    }

    [Fact]
    public async Task 未完成按品牌搜()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var ids = await SeedFourAsync(f, pending: true);
        await AssertBrandSearch(q => IncompleteIds(f, q), ids);
    }

    private sealed class SqlLog : DbCommandInterceptor
    {
        public List<string> Texts { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    // 编号列表当一个参数传时，数据库要在语句里把它拆开（SQL Server 用 OPENJSON，SQLite 用 json_each）。
    // 临时库上量过：读任务的拆分子查询因此多读近一倍数据页。所以编号要直接写进语句。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 按品牌搜_品牌编号直接写进语句(bool incomplete)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var ids = await SeedFourAsync(f, pending: incomplete);
        var log = new SqlLog();
        var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(f.Connection.ConnectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .AddInterceptors(log).Options);
        var ctl = new CareController(db, f.Config, new Http());

        // "a" 同时认到 Atomic 和 Head。只认到一个时 EF 写成 =，看不出是不是列表
        int head = await f.NewContext().brand.Where(b => b.brand_name == "Head").Select(b => b.id).SingleAsync();
        string expected = string.Join(", ", new[] { ids.atomic, head }.Order());
        if (incomplete) Data(await ctl.GetIncompleteCareItemsByStaff(null, null, "a", null, Clerk, pageIndex: 1, pageSize: 50));
        else Data(await ctl.GetUnpickedCareItemsByStaff(null, null, "a", null, Clerk, pageIndex: 1, pageSize: 50));

        var filtered = log.Texts.Where(sql => sql.Contains("\"brand_id\" IN (")).ToList();
        // 只取括号里的内容来比，失败时能直接看到编号是怎么传的
        Assert.All(filtered, sql => Assert.Equal(expected,
            Regex.Match(sql, "\"brand_id\" IN \\(([^)]*)").Groups[1].Value.Trim()));
        // 读任务的拆分子查询带着同样的过滤条件，慢的就是它
        Assert.Contains(filtered, sql => sql.Contains("\"care_task\""));
    }

    [Fact]
    public async Task 开单对号_不重复建档()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var seed = f.NewContext();
        var record = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", brand = "atomic", scale = "178" };
        seed.memberEquipment.Add(record);
        await seed.SaveChangesAsync();
        await SetStoredEquipmentAsync(f, record.id, null, atomic);

        // 旧版小程序开单：品牌只写英文、没带装备号
        var incoming = CareDetailEquipmentSyncTests.NewCare("双板", "atomic", "178", "S-1");
        incoming.member_equipment_id = null;
        var draft = new Order { shop = "崇礼旗舰店", type = "养护", member_id = CoachFixture.StudentA, cares = new() { incoming } };
        var saved = await CareDetailEquipmentSyncTests.SaveDraftAsync(f, draft);
        var placed = Data(await OrderCtl(f).PlaceCareOrder(saved.id, Clerk));

        var care = await f.NewContext().care.SingleAsync(c => c.order_id == placed.id);
        Assert.Equal(record.id, care.member_equipment_id);
        Assert.Equal(1, await f.NewContext().memberEquipment.CountAsync(e => e.member_id == CoachFixture.StudentA && e.valid == 1));
    }

    [Fact]
    public async Task 装备列表_最近日期和首养照片对得上()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var asOf = new DateTime(2026, 12, 1, 12, 0, 0);
        var careDate = new DateTime(2026, 11, 20, 10, 0, 0);
        var seed = f.NewContext();
        var record = new MemberEquipment { member_id = CoachFixture.StudentA, equipment = "双板", scale = "178" };
        var upload = new UploadFile { file_path_name = "/upload/first.jpg", thumb = "/upload/first-thumb.jpg", create_date = careDate };
        seed.memberEquipment.Add(record);
        seed.UploadFile.Add(upload);
        await seed.SaveChangesAsync();
        var care = new Care { equipment = "双板", scale = "178", valid = 1, create_date = careDate, biz_type = "雪季养护" };
        await AddOrderAsync(f, care);
        var photo = f.NewContext();
        photo.careImage.Add(new CareImage { care_id = care.id, image_id = upload.id, title = "装备照片", valid = true });
        await photo.SaveChangesAsync();
        await SetStoredCareAsync(f, care.id, null, atomic);
        await SetStoredEquipmentAsync(f, record.id, null, atomic);

        var view = Assert.Single(await new MemberEquipmentService(f.NewContext(), f.Config).ListAsync(CoachFixture.StudentA, "双板", asOf));

        Assert.Equal("Atomic/阿托米克", view.brand);
        Assert.Equal((int?)atomic, view.brand_id);
        Assert.Equal(careDate, view.last_care_date);
        Assert.EndsWith("/upload/first-thumb.jpg", view.seasonPhotoUrl);
    }

    [Fact]
    public async Task 工作量明细带品牌名()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var day = new DateTime(2026, 11, 10);
        var care = new Care { equipment = "双板", scale = "160", valid = 1, biz_type = "", create_date = day.AddHours(10), task_flow_code = "F" };
        care.tasks.Add(new CareTask { task_name = "安全检查", create_date = day.AddHours(10), sort = 10 });
        care.tasks.Add(new CareTask { task_name = "发板", create_date = day.AddHours(10), sort = 60 });
        var db = f.NewContext();
        var order = new Order { type = "养护", shop = Wanlong, valid = 1, is_test = 0, biz_date = day.AddHours(10), create_date = day.AddHours(10), pay_option = "普通" };
        order.cares.Add(care);
        db.order.Add(order);
        await db.SaveChangesAsync();
        await SetStoredCareAsync(f, care.id, null, atomic);

        var items = await new CareWorkloadService(f.NewContext())
            .GetItemsAsync(day, day.AddHours(23), Wanlong, CareWorkloadRules.MetricPending);

        Assert.Equal("Atomic/阿托米克", Assert.Single(items.items).brand);
    }

    [Fact]
    public async Task 选卡列表_只有编号的季卡算已绑定且带名字()
    {
        await using var f = await CoachFixture.Create();
        var (_, _, burton) = await SeedAsync(f);
        var db = f.NewContext();
        var card = new PunchCard
        {
            biz_type = "养护", card_name = "机打蜡季卡", member_id = CoachFixture.StudentA,
            equip_type = "单板", equip_scale = "156"
        };
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        await SetStoredCardAsync(f, card.id, null, burton);

        var data = Data(await new MemberAdminController(f.NewContext(), f.Config, new Http())
            .GetMemberCardsByStaff(CoachFixture.StudentA, "养护", Clerk));

        var row = Assert.Single(JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(data)));
        Assert.Equal("Burton/伯顿", (string?)row["equip_brand"]);
        Assert.Equal(burton, (int?)row["equip_brand_id"]);
        Assert.True((bool)row["equipBound"]!);
    }

    // ───────────── 读实体的几处（按编号填名字已经覆盖，防回归） ─────────────

    [Fact]
    public async Task 季卡开卡绑定_复制过去的是编号()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var db = f.NewContext();
        var card = new PunchCard { biz_type = "养护", card_name = "机打蜡季卡", member_id = CoachFixture.StudentA };
        db.punchCard.Add(card);
        await db.SaveChangesAsync();
        var care = new Care
        {
            equipment = "双板", scale = "178", valid = 1, create_date = Now.AddMinutes(-5), biz_type = "雪季养护",
            use_card = true, card_id = card.id, card_name = card.card_name, need_wax = 1
        };
        int orderId = await AddOrderAsync(f, care);
        await SetStoredCareAsync(f, care.id, null, atomic);

        await CareCtl(f).EffectCareOrder(orderId);

        Assert.Equal(((string?)null, (int?)atomic), await StoredCardAsync(f, card.id));
        var bound = await f.NewContext().punchCard.SingleAsync(c => c.id == card.id);
        Assert.Equal(("双板", "Atomic/阿托米克", "178"), (bound.equip_type, bound.equip_brand, bound.equip_scale));
    }

    private static async Task<(int orderId, int careId)> PlaceLinkedOnlyById(CoachFixture f, int atomic)
    {
        var draft = new Order
        {
            shop = "崇礼旗舰店", type = "养护", member_id = CoachFixture.StudentA,
            cares = new() { CareDetailEquipmentSyncTests.NewCare("双板", "atomic", "178", "S-1") }
        };
        var saved = await CareDetailEquipmentSyncTests.SaveDraftAsync(f, draft);
        var placed = Data(await OrderCtl(f).PlaceCareOrder(saved.id, Clerk));
        var care = await f.NewContext().care.SingleAsync(c => c.order_id == placed.id);
        await SetStoredCareAsync(f, care.id, null, atomic);
        await SetStoredEquipmentAsync(f, care.member_equipment_id!.Value, null, atomic);
        return (placed.id, care.id);
    }

    [Fact]
    public async Task 装备不一致标注_只有编号不误报()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var (orderId, careId) = await PlaceLinkedOnlyById(f, atomic);

        var order = Data(await OrderCtl(f).GetOrderByStaff(orderId, Clerk));

        var care = order.cares.Single(c => c.id == careId);
        Assert.Empty(care.equipmentDiffs ?? new());
    }

    [Fact]
    public async Task 订单详情接口带名字()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var (orderId, careId) = await PlaceLinkedOnlyById(f, atomic);

        var care = Data(await OrderCtl(f).GetOrderByStaff(orderId, Clerk)).cares.Single(c => c.id == careId);

        Assert.Equal(("Atomic/阿托米克", (int?)atomic), (care.brand, care.brand_id));
    }

    [Fact]
    public async Task 养护订单列表接口带名字()
    {
        await using var f = await CoachFixture.Create();
        var (atomic, _, _) = await SeedAsync(f);
        var care = new Care { equipment = "双板", scale = "178", valid = 1, create_date = Now.AddHours(-1), biz_type = "雪季养护" };
        int orderId = await AddOrderAsync(f, care);
        await SetStoredCareAsync(f, care.id, null, atomic);

        var page = Data(await OrderCtl(f).GetOrdersByStaffPaged(null, null, "养护", null,
            Now.AddDays(-30).Date, Now.Date, Clerk, null, pageIndex: 1, pageSize: 50));

        var listed = page.items.Single(o => o.id == orderId).cares.Single();
        Assert.Equal(("Atomic/阿托米克", (int?)atomic), (listed.brand, listed.brand_id));
    }
}
