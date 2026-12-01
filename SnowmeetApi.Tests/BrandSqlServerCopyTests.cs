using System.Data;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using Xunit.Abstractions;
using Order = SnowmeetApi.Models.Order;

namespace SnowmeetApi.Tests;

public sealed class BrandSqlServerCopyFactAttribute : FactAttribute
{
    public BrandSqlServerCopyFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrandCopyDatabase.EnvironmentVariable)))
            Skip = "只对临时还原出来、加好列的 SQL Server 库跑（库名以 _rt 结尾）";
    }
}

/// <summary>
/// 在真 SQL Server 上核对 SQLite 测不出来的部分：查询翻译、没开 MARS 时按编号填名字、事务里新建品牌的锁、
/// 并发写同一个新品牌、合并和改名。会写数据，只对临时还原出来的库跑（见 <see cref="BrandCopyDatabase"/>）。
/// 数据拿库里的真实记录做底子（真库的必填列、默认值都照实际来），新品牌名一律 ZZT 开头。临时库用完整个删掉，这里不清理。
/// </summary>
public class BrandSqlServerCopyTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _out;

    public BrandSqlServerCopyTests(ITestOutputHelper output) => _out = output;

    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["Settings:AppId"] = "test-app", ["Settings:AppSecret"] = "test-secret" }).Build();

    private static string ConnectionString => Environment.GetEnvironmentVariable(BrandCopyDatabase.EnvironmentVariable)!;

    private static ApplicationDBContext Db() => BrandCopyDatabase.NewContext(ConnectionString);

    /// <summary>每个用例开头先问服务器：连上的确实是那个临时库。</summary>
    public async Task InitializeAsync()
    {
        string expected = BrandCopyDatabase.CheckName(ConnectionString);
        await using var db = Db();
        string actual = (await db.Database.SqlQueryRaw<string>("SELECT DB_NAME() AS Value").ToListAsync()).Single();
        BrandCopyDatabase.CheckServerName(expected, actual);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ───────────── 保存和读取 ─────────────

    [BrandSqlServerCopyFact]
    public async Task 保存时认品牌_库里只存编号_读出来是现在的名字_整条存回不改()
    {
        string known = NewName("K");
        int knownId = await AddBrandAsync("双板", known, "真库中文");

        // 认得出：大小写不同、中文部分对不上也认
        int careId = await SaveCareAsync(Db(), await CareDraftAsync(known.ToLowerInvariant() + "/随便"));
        Assert.Equal(((string?)null, (int?)knownId), await StoredCareAsync(Db(), careId));
        var read = await Db().care.SingleAsync(c => c.id == careId);
        Assert.Equal((known + "/真库中文", (int?)knownId), (read.brand, read.brand_id));

        // 详情页的做法：整条读出来改备注再整条存回
        read.memo = "真库测试改备注";
        var again = Db();
        again.care.Update(read);
        await again.SaveChangesAsync();
        Assert.Equal(((string?)null, (int?)knownId), await StoredCareAsync(Db(), careId));

        // 认不出：先建品牌；中文写进 varchar 列再读出来不能走样
        string fresh = NewName("N");
        int freshCare = await SaveCareAsync(Db(), await CareDraftAsync(fresh + "/测试中文"));
        var (text, freshId) = await StoredCareAsync(Db(), freshCare);
        Assert.Null(text);
        Assert.NotNull(freshId);
        var created = (await Db().brand.Where(b => b.id == freshId).ToListAsync()).Single();
        Assert.Equal(("双板", fresh, "测试中文"), (created.brand_type.Trim(), created.brand_name, created.chinese_name));

        // 顾客装备、季卡走同一套
        var equipmentDb = Db();
        var equipment = await equipmentDb.memberEquipment.Where(e => e.valid == 1 && e.equipment == "双板")
            .OrderByDescending(e => e.id).FirstAsync();
        equipment.id = 0;
        equipment.brand = known;
        equipment.brand_id = null;
        equipmentDb.memberEquipment.Add(equipment);
        await equipmentDb.SaveChangesAsync();
        Assert.Equal(((string?)null, (int?)knownId), await StoredEquipmentAsync(equipment.id));
        Assert.Equal(known + "/真库中文", (await Db().memberEquipment.SingleAsync(e => e.id == equipment.id)).brand);

        var cardDb = Db();
        var card = await cardDb.punchCard.Where(c => c.biz_type == "养护").OrderByDescending(c => c.id).FirstAsync();
        card.id = 0;
        card.equip_type = "双板";
        card.equip_brand = known;
        card.equip_brand_id = null;
        card.source_retail_id = null;
        card.mi7_code = null;
        cardDb.punchCard.Add(card);
        await cardDb.SaveChangesAsync();
        Assert.Equal(((string?)null, (int?)knownId), await StoredCardAsync(card.id));
        Assert.Equal(known + "/真库中文", (await Db().punchCard.SingleAsync(c => c.id == card.id)).equip_brand);
    }

    [BrandSqlServerCopyFact]
    public async Task 主查询读取器开着时按编号补读名字_另开的连接带得上密码()
    {
        string name = NewName("R");
        await AddBrandAsync("双板", name, "补读");
        int careId = await SaveCareAsync(Db(), await CareDraftAsync(name));

        var db = Db();
        // 这句 SQL 里没有 brand_id 字样，不会预读品牌清单，名字只能靠另开一条连接补读
        var care = (await db.care.FromSqlRaw("SELECT * FROM care WHERE id = {0}", careId).ToListAsync()).Single();

        Assert.Equal(0, db.CatalogLoads);
        Assert.Equal(name + "/补读", care.brand);
    }

    // ───────────── 按品牌查的 7 处和订单接口 ─────────────

    [BrandSqlServerCopyFact]
    public async Task 未发板和未完成按品牌搜_订单详情和列表带名字()
    {
        var (session, _) = await StaffSessionAsync();
        var db = Db();

        var unpicked = await (
            from c in db.care
            join o in db.order on c.order_id equals o.id
            where c.valid == 1 && c.task_flow_code != null && o.valid == 1 && o.is_test == 0 && o.type == "养护"
                && (c.equipment == "单板" || c.equipment == "双板")
                && db.careTask.Any(t => t.care_id == c.id && t.valid == 1 && t.task_name == "发板"
                    && t.status != "已完成" && t.status != "强行中止")
                && !db.careTask.Any(t => t.care_id == c.id && t.valid == 1 && t.task_name != "发板"
                    && t.status != "已完成" && t.status != "强行中止")
            orderby c.id descending
            select new { c.id, c.equipment, orderId = o.id, o.biz_date }).FirstOrDefaultAsync();
        Assert.True(unpicked != null, "临时库里没有「只差发板」的单板 / 双板，这一项没测到");
        var linked = await LinkCareToNewBrandAsync(unpicked!.id, unpicked.equipment.Trim());

        foreach (string query in new[] { linked.Name, linked.Alias })
        {
            var found = Data(await CareCtl().GetUnpickedCareItemsByStaff(null, null, query, null, session, pageIndex: 1, pageSize: 50));
            Assert.Equal((linked.Display, (int?)linked.BrandId),
                found.items.Where(c => c.id == unpicked.id).Select(c => (c.brand, c.brand_id)).Single());
        }

        var detail = Data(await OrderCtl().GetOrderByStaff(unpicked.orderId, session));
        Assert.Equal(linked.Display, detail!.cares.Single(c => c.id == unpicked.id).brand);

        var page = Data(await OrderCtl().GetOrdersByStaffPaged(unpicked.orderId, null, "养护", null,
            unpicked.biz_date.Date, unpicked.biz_date.Date, session, null, pageIndex: 1, pageSize: 50));
        var listed = page.items.Single(o => o.id == unpicked.orderId);
        Assert.Equal(linked.Display, listed.cares.Single(c => c.id == unpicked.id).brand);

        var incomplete = await (
            from c in db.care
            join o in db.order on c.order_id equals o.id
            where c.valid == 1 && c.task_flow_code != null && c.is_cancel != true && o.valid == 1 && o.type == "养护"
                && (c.equipment == "单板" || c.equipment == "双板")
                && db.careTask.Any(t => t.care_id == c.id && t.valid == 1 && t.task_name == "修刃"
                    && t.status != "已完成" && t.status != "强行中止")
            orderby c.id descending
            select new { c.id, c.equipment }).FirstOrDefaultAsync();
        Assert.True(incomplete != null, "临时库里没有修刃没做完的单板 / 双板，这一项没测到");
        var pending = await LinkCareToNewBrandAsync(incomplete!.id, incomplete.equipment.Trim());

        foreach (string query in new[] { pending.Name, pending.Alias })
        {
            var found = Data(await CareCtl().GetIncompleteCareItemsByStaff(null, null, query, null, session, pageIndex: 1, pageSize: 50));
            Assert.Equal(pending.Display, found.items.Where(c => c.id == incomplete.id).Select(c => c.brand).Single());
        }
    }

    [BrandSqlServerCopyFact]
    public async Task 上次养护_装备列表_开单对号_选卡列表在真库上能跑()
    {
        var (session, staffId) = await StaffSessionAsync();

        // 上次养护的回退查询：会员名下没有装备档案时才走
        var db = Db();
        var last = await (
            from c in db.care
            join o in db.order on c.order_id equals o.id
            where c.valid == 1 && c.equipment == "双板" && o.member_id != null
            orderby c.id descending
            select new { c.id, memberId = o.member_id!.Value }).FirstAsync();
        await Db().memberEquipment.Where(e => e.member_id == last.memberId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.valid, 0));
        var cared = await LinkCareToNewBrandAsync(last.id, "双板");
        var history = Data(await CareCtl().GetMemberCaredEquipments(last.memberId, "双板", session));
        Assert.Contains(JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(history)),
            row => (string?)row["brand"] == cared.Display);

        // 装备列表（带最近养护日期的查询）。避开上面刚把装备全设成无效的那位会员
        var equipment = await Db().memberEquipment
            .Where(e => e.valid == 1 && e.equipment == "双板" && e.member_id != last.memberId)
            .OrderByDescending(e => e.id).Select(e => new { e.id, e.member_id, e.scale }).FirstAsync();
        var owned = await NewQueryBrandAsync("双板");
        await Db().memberEquipment.Where(e => e.id == equipment.id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.brand, (string?)null).SetProperty(e => e.brand_id, owned.BrandId));
        var view = (await new MemberEquipmentService(Db(), Config).ListAsync(equipment.member_id, "双板"))
            .Single(v => v.id == equipment.id);
        Assert.Equal((owned.Display, (int?)owned.BrandId), (view.brand, view.brand_id));

        // 开单对号：档案只有编号，新单只写英文品牌、不带装备号 → 关联到它，不另建
        var draft = await CareDraftAsync(owned.Name);
        draft.scale = equipment.scale;
        int syncId = await SaveCareAsync(Db(), draft);
        var care = (await Db().care.Where(c => c.id == syncId).ToListAsync()).Single();
        care.member_equipment_id = null;
        int before = await Db().memberEquipment.CountAsync(e => e.member_id == equipment.member_id && e.valid == 1);
        await new MemberEquipmentService(Db(), Config).SyncOrderEquipmentsAsync(
            new Order { member_id = equipment.member_id, code = "ZZT" }, new List<Care> { care }, staffId);
        Assert.Equal((int?)equipment.id, await Db().care.Where(c => c.id == syncId).Select(c => c.member_equipment_id).SingleAsync());
        Assert.Equal(before, await Db().memberEquipment.CountAsync(e => e.member_id == equipment.member_id && e.valid == 1));

        // 选卡列表：只存编号的季卡算已绑定装备
        var card = await Db().punchCard.Where(c => c.biz_type == "养护" && !c.is_refund && !c.refund_pending)
            .OrderByDescending(c => c.id).Select(c => new { c.id, c.member_id }).FirstAsync();
        var bound = await NewQueryBrandAsync("双板");
        await Db().punchCard.Where(c => c.id == card.id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.card_name, "ZZT机打蜡季卡").SetProperty(c => c.total, (int?)null)
            .SetProperty(c => c.equip_type, "双板").SetProperty(c => c.equip_scale, "178")
            .SetProperty(c => c.equip_brand, (string?)null).SetProperty(c => c.equip_brand_id, bound.BrandId));
        var cards = Data(await new MemberAdminController(Db(), Config, new Http())
            .GetMemberCardsByStaff(card.member_id, "养护", session));
        var row = JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(cards)).Single(r => (int)r["id"]! == card.id);
        Assert.Equal((bound.Display, bound.BrandId, true), ((string?)row["equip_brand"], (int)row["equip_brand_id"]!, (bool)row["equipBound"]!));
    }

    [BrandSqlServerCopyFact]
    public async Task 工作量明细带品牌名()
    {
        var db = Db();
        var latest = await (
            from c in db.care
            join o in db.order on c.order_id equals o.id
            where c.valid == 1 && o.valid == 1 && o.is_test == 0 && o.type == "养护"
            orderby o.biz_date descending
            select o.biz_date).FirstAsync();
        DateTime now = DateTime.Now;
        var tries = new[] { now.Date, latest.Date }.Distinct().SelectMany(day => new[]
        {
            (day, SnowmeetApi.Helpers.CareWorkloadRules.MetricPending),
            (day, SnowmeetApi.Helpers.CareWorkloadRules.MetricAdded)
        });

        foreach (var (day, metric) in tries)
        {
            var items = await new CareWorkloadService(Db()).GetItemsAsync(day, now, null, metric);
            var target = items.items.FirstOrDefault(i => i.equipment.Trim() is "单板" or "双板");
            if (target == null) continue;
            var linked = await LinkCareToNewBrandAsync(target.careId, target.equipment.Trim());

            var after = await new CareWorkloadService(Db()).GetItemsAsync(day, now, null, metric);

            Assert.Equal(linked.Display, after.items.Single(i => i.careId == target.careId).brand);
            _out.WriteLine($"工作量明细：{day:yyyy-MM-dd} {metric} 共 {after.items.Count} 条");
            return;
        }
        Assert.Fail("临时库里今天和最近一个开单日都没有养护工作量，这一项没测到");
    }

    // ───────────── 事务和并发 ─────────────

    [BrandSqlServerCopyFact]
    public async Task 可串行化事务里新建品牌_不被自己挡住_别的连接读品牌表不排队_回滚后品牌还在()
    {
        // 事务里先引用编号最大的品牌（外键检查会碰到它），再新建品牌：自己挡住自己最可能发生在这里
        string newest = NewName("H");
        await AddBrandAsync("双板", newest, "");
        string fresh = NewName("T");
        var referencing = await CareDraftAsync(newest);
        var creating = await CareDraftAsync(fresh + "/事务里");

        var db = Db();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        // 开单、支付的事务里本来就先读订单数据，会顺带读一次品牌清单
        await db.care.Include(c => c.order).OrderByDescending(c => c.id).Take(5).ToListAsync();
        await SaveCareAsync(db, referencing);
        _out.WriteLine("新建品牌之前本事务在品牌表上的锁：" + await BrandLocksAsync(db));

        var watch = Stopwatch.StartNew();
        int second = await SaveCareAsync(db, creating);
        watch.Stop();
        _out.WriteLine($"事务里新建品牌并保存用时 {watch.ElapsedMilliseconds} 毫秒");
        var (text, brandId) = await StoredCareAsync(db, second);
        // 单开的连接要是被本事务挡住，5 秒超时后会退回按文字保存
        Assert.Null(text);
        Assert.NotNull(brandId);

        // 事务还开着：别的请求读品牌表、旧名字表都不排队
        Assert.Equal(1, await CountWithoutWaitingAsync("SELECT COUNT(*) FROM dbo.brand_list WHERE brand_name = @name", fresh));
        Assert.True(await CountWithoutWaitingAsync("SELECT COUNT(*) FROM dbo.brand_list") > 0);
        await CountWithoutWaitingAsync("SELECT COUNT(*) FROM dbo.brand_alias");

        await transaction.RollbackAsync();
        Assert.True(await Db().brand.AnyAsync(b => b.brand_name == fresh));
        Assert.False(await Db().care.AnyAsync(c => c.id == second));
    }

    [BrandSqlServerCopyFact]
    public async Task 两个可串行化事务交错各建品牌_互不等待_都能提交()
    {
        string[] names = { NewName("X1"), NewName("X2"), NewName("X3"), NewName("X4") };
        // 底子要在开事务之前取好：开了事务再查最新的养护记录，会等对方没提交的那几行
        var drafts = new List<Care>();
        foreach (string name in new[] { names[0], names[1], names[2], names[3], names[1] }) drafts.Add(await CareDraftAsync(name));

        var a = Db();
        var b = Db();
        a.Database.SetCommandTimeout(20);
        b.Database.SetCommandTimeout(20);
        await using var first = await a.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await using var second = await b.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var watch = Stopwatch.StartNew();
        int a1 = await SaveCareAsync(a, drafts[0]);
        int b1 = await SaveCareAsync(b, drafts[1]);
        int a2 = await SaveCareAsync(a, drafts[2]);
        int b2 = await SaveCareAsync(b, drafts[3]);
        int a3 = await SaveCareAsync(a, drafts[4]);   // 用对方事务里刚建的那个
        await second.CommitAsync();
        await first.CommitAsync();
        watch.Stop();
        _out.WriteLine($"两个事务交错写 5 条、建 4 个品牌共用时 {watch.ElapsedMilliseconds} 毫秒");

        var stored = new List<(string? Text, int? BrandId)>();
        foreach (int id in new[] { a1, b1, a2, b2, a3 }) stored.Add(await StoredCareAsync(Db(), id));
        Assert.All(stored, row => { Assert.Null(row.Text); Assert.NotNull(row.BrandId); });
        Assert.Equal(stored[1].BrandId, stored[4].BrandId);
        Assert.Equal(4, stored.Select(row => row.BrandId).Distinct().Count());
    }

    [BrandSqlServerCopyFact]
    public async Task 同时几张单写同一个新牌子_品牌只建一次_都认到它()
    {
        foreach (bool inTransaction in new[] { false, true })
        {
            string name = NewName(inTransaction ? "CT" : "C");
            var drafts = new List<Care>();
            for (int i = 0; i < 6; i++) drafts.Add(await CareDraftAsync(name));

            var ids = await Task.WhenAll(drafts.Select(draft => Task.Run(async () =>
            {
                var db = Db();
                await using var transaction = inTransaction
                    ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable) : null;
                int id = await SaveCareAsync(db, draft);
                if (transaction != null) await transaction.CommitAsync();
                return id;
            })));

            var brand = (await Db().brand.Where(b => b.brand_name == name).ToListAsync()).Single();
            foreach (int id in ids) Assert.Equal(((string?)null, (int?)brand.id), await StoredCareAsync(Db(), id));
        }
    }

    // ───────────── 品牌列表页的操作 ─────────────

    [BrandSqlServerCopyFact]
    public async Task 合并_改名_隐藏在真库上跑通_记录改指_日志齐全()
    {
        var (_, staffId) = await StaffSessionAsync();
        string keep = NewName("To");
        string wrong = NewName("From");
        int to = await AddBrandAsync("双板", keep, "留下的");
        int from = await AddBrandAsync("双板", wrong, "写错的");

        var seriesDb = Db();
        seriesDb.series.Add(new Series { type = "双板", brand_name = wrong, serial_name = "ZZT系列甲" });
        seriesDb.series.Add(new Series { type = "双板", brand_name = wrong, serial_name = "ZZT系列乙" });
        seriesDb.series.Add(new Series { type = "双板", brand_name = keep, serial_name = "ZZT系列乙" });
        await seriesDb.SaveChangesAsync();

        int careId = await SaveCareAsync(Db(), await CareDraftAsync(wrong));
        // 一条还没有编号、只有文字的老记录
        int textCareId = await SaveCareAsync(Db(), await CareDraftAsync("无"));
        string oldText = wrong + "/旧写法";
        await Db().care.Where(c => c.id == textCareId).ExecuteUpdateAsync(s => s.SetProperty(c => c.brand, oldText));
        var equipmentDb = Db();
        var equipment = await equipmentDb.memberEquipment.Where(e => e.valid == 1 && e.equipment == "双板")
            .OrderByDescending(e => e.id).FirstAsync();
        equipment.id = 0;
        equipment.brand = wrong;
        equipment.brand_id = null;
        equipmentDb.memberEquipment.Add(equipment);
        await equipmentDb.SaveChangesAsync();
        var cardDb = Db();
        var card = await cardDb.punchCard.Where(c => c.biz_type == "养护").OrderByDescending(c => c.id).FirstAsync();
        card.id = 0;
        card.equip_type = "双板";
        card.equip_brand = wrong;
        card.equip_brand_id = null;
        card.source_retail_id = null;
        card.mi7_code = null;
        cardDb.punchCard.Add(card);
        await cardDb.SaveChangesAsync();

        var watch = Stopwatch.StartNew();
        var preview = await new BrandAdminService(Db()).PreviewMergeAsync(from, to);
        _out.WriteLine($"合并预览用时 {watch.ElapsedMilliseconds} 毫秒");
        Assert.Equal((2, 1, 1), (preview.careCount, preview.equipmentCount, preview.cardCount));

        watch.Restart();
        var result = await new BrandAdminService(Db()).MergeAsync(from, to, staffId);
        _out.WriteLine($"合并用时 {watch.ElapsedMilliseconds} 毫秒");

        Assert.Equal((2, 1, 1), (result.careCount, result.equipmentCount, result.cardCount));
        Assert.Equal(((string?)null, (int?)to), await StoredCareAsync(Db(), careId));
        Assert.Equal(((string?)oldText, (int?)to), await StoredCareAsync(Db(), textCareId));
        Assert.Equal(((string?)null, (int?)to), await StoredEquipmentAsync(equipment.id));
        Assert.Equal(((string?)null, (int?)to), await StoredCardAsync(card.id));
        Assert.False(await Db().brand.AnyAsync(b => b.id == from));
        Assert.Equal(to, (await BrandCatalog.LoadAsync(Db())).Resolve("双板", wrong)?.id);
        var series = (await Db().series.Where(s => s.brand_name == keep || s.brand_name == wrong).ToListAsync())
            .Select(s => (s.brand_name, s.serial_name)).OrderBy(s => s.serial_name, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { (keep, "ZZT系列乙"), (keep, "ZZT系列甲") }.OrderBy(s => s.Item2, StringComparer.Ordinal), series);
        var logs = (await Db().coreDataModLog.Where(l => l.trace_id == result.batch).ToListAsync())
            .Select(l => l.table_name + "." + l.field_name).OrderBy(l => l, StringComparer.Ordinal).ToList();
        Assert.Equal(new[]
        {
            "brand_alias.create", "brand_list.delete", "brand_series.brand_name", "brand_series.delete",
            "care.brand_id", "care.brand_id", "member_equipment.brand", "member_equipment.brand_id", "punch_card.equip_brand_id"
        }.OrderBy(l => l, StringComparer.Ordinal), logs);

        // 合并以后用写错的旧名字开单，记到留下的品牌上
        int afterMerge = await SaveCareAsync(Db(), await CareDraftAsync(wrong));
        Assert.Equal(((string?)null, (int?)to), await StoredCareAsync(Db(), afterMerge));

        string renamed = NewName("Re");
        await new BrandAdminService(Db()).RenameAsync(to, renamed, "改过名", staffId);
        Assert.Equal(renamed + "/改过名", (await Db().care.SingleAsync(c => c.id == careId)).brand);
        await new BrandAdminService(Db()).SetHiddenAsync(to, true, staffId);
        watch.Restart();
        var rows = await new BrandAdminService(Db()).ListAsync("双板", true);
        _out.WriteLine($"双板品牌列表 {rows.Count} 个品牌，用时 {watch.ElapsedMilliseconds} 毫秒");
        var listed = rows.Single(r => r.id == to);
        Assert.True(listed.hidden);
        Assert.Equal(1, listed.equipmentCount);
        Assert.Contains(wrong, listed.aliases);
        Assert.Contains(keep, listed.aliases);
        Assert.DoesNotContain(await new BrandAdminService(Db()).ListAsync("双板", false), r => r.id == to);
    }

    // ───────────── 辅助 ─────────────

    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private static CareController CareCtl() => new(Db(), Config, new Http());
    private static OrderController OrderCtl() => new(Db(), Config, new Http());

    private static T Data<T>(ActionResult<ApiResult<T>> result)
    {
        var api = (ApiResult<T>)((OkObjectResult)result.Result!).Value!;
        Assert.True(api.code == 0, "接口返回失败：" + api.message);
        return api.data!;
    }

    private static string NewName(string tag) => "ZZT" + tag + Guid.NewGuid().ToString("N")[..8];

    private static async Task<int> AddBrandAsync(string type, string name, string chinese)
    {
        var brand = await BrandWriter.FindOrCreateAsync(Db(), type, name, chinese, null);
        Assert.True(brand != null, "新建品牌失败：" + name);
        return brand!.id;
    }

    private static async Task<(int BrandId, string Name, string Alias, string Display)> NewQueryBrandAsync(string type)
    {
        string name = NewName("Q");
        string alias = NewName("QA");
        int id = await AddBrandAsync(type, name, "查询");
        var db = Db();
        db.brandAlias.Add(new BrandAlias { brand_type = type, alias_name = alias, brand_id = id });
        await db.SaveChangesAsync();
        return (id, name, alias, name + "/查询");
    }

    /// <summary>把一条现成的养护记录改成「只存编号」，指着一个新建的、带一个旧名字的品牌。</summary>
    private static async Task<(int BrandId, string Name, string Alias, string Display)> LinkCareToNewBrandAsync(int careId, string type)
    {
        var brand = await NewQueryBrandAsync(type);
        await Db().care.Where(c => c.id == careId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.brand, (string?)null).SetProperty(c => c.brand_id, brand.BrandId));
        return brand;
    }

    private static async Task<Care> CareDraftAsync(string brand)
    {
        var care = await Db().care.Where(c => c.valid == 1 && c.equipment == "双板" && c.order_id != null)
            .OrderByDescending(c => c.id).FirstAsync();
        care.id = 0;
        care.brand = brand;
        care.brand_id = null;
        care.member_equipment_id = null;
        return care;
    }

    private static async Task<int> SaveCareAsync(ApplicationDBContext db, Care care)
    {
        db.care.Add(care);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return care.id;
    }

    // 只取部分字段的查询不经过按编号填名字，读到的是库里原样的两个值
    private static async Task<(string? Text, int? BrandId)> StoredCareAsync(ApplicationDBContext db, int id)
    {
        var row = await db.care.TagWith(BrandNameFillInterceptor.RawReadTag).Where(c => c.id == id)
            .Select(c => new { c.brand, c.brand_id }).SingleAsync();
        return (row.brand, row.brand_id);
    }

    private static async Task<(string? Text, int? BrandId)> StoredEquipmentAsync(int id)
    {
        var row = await Db().memberEquipment.TagWith(BrandNameFillInterceptor.RawReadTag).Where(e => e.id == id)
            .Select(e => new { e.brand, e.brand_id }).SingleAsync();
        return (row.brand, row.brand_id);
    }

    private static async Task<(string? Text, int? BrandId)> StoredCardAsync(int id)
    {
        var row = await Db().punchCard.TagWith(BrandNameFillInterceptor.RawReadTag).Where(c => c.id == id)
            .Select(c => new { c.equip_brand, c.equip_brand_id }).SingleAsync();
        return (row.equip_brand, row.equip_brand_id);
    }

    private static async Task<(string Key, int StaffId)> StaffSessionAsync()
    {
        var db = Db();
        var now = DateTime.Now;
        var admin = await (
            from link in db.staffSocialAccount
            join staff in db.staff on link.staff_id equals staff.id
            join account in db.socialAccountForJob on link.social_account_id equals account.id
            where link.valid == 1 && (link.end_date == null || link.end_date >= now) && staff.valid == 1
                && staff.title_level >= 300 && account.wechat_mini_openid != null && account.wechat_mini_openid != ""
            orderby staff.id
            select new { staffId = staff.id, account.member_id, account.wechat_mini_openid }).FirstAsync();
        string key = Guid.NewGuid().ToString("N");
        db.miniSession.Add(new MiniSession
        {
            session_key = key, session_type = "wechat_mini_openid", member_id = admin.member_id,
            wechat_openid = admin.wechat_mini_openid, valid = 1, expire_date = now.AddHours(2)
        });
        await db.SaveChangesAsync();
        return (key, admin.staffId);
    }

    /// <summary>另开一条和测试事务无关的连接数行数；等锁超过 2 秒就报错。</summary>
    private static async Task<int> CountWithoutWaitingAsync(string select, string? name = null)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SET LOCK_TIMEOUT 2000; " + select, connection) { CommandTimeout = 10 };
        if (name != null) command.Parameters.AddWithValue("@name", name);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> BrandLocksAsync(ApplicationDBContext db)
    {
        var locks = await db.Database.SqlQueryRaw<string>(
            "SELECT CONCAT(OBJECT_NAME(ISNULL(p.object_id, CASE WHEN l.resource_type = 'OBJECT' THEN l.resource_associated_entity_id END)), " +
            "' ', l.resource_type, ' ', l.request_mode) AS Value FROM sys.dm_tran_locks l " +
            "LEFT JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id " +
            "WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID() AND (" +
            "(l.resource_type = 'OBJECT' AND l.resource_associated_entity_id IN (OBJECT_ID(N'dbo.brand_list'), OBJECT_ID(N'dbo.brand_alias'))) " +
            "OR p.object_id IN (OBJECT_ID(N'dbo.brand_list'), OBJECT_ID(N'dbo.brand_alias')))").ToListAsync();
        return locks.Count == 0 ? "无" : string.Join("；", locks.OrderBy(l => l, StringComparer.Ordinal));
    }
}
