using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using Xunit;

namespace SnowmeetApi.Tests;

/// <summary>
/// 养护订单详情页修改装备信息（类型、品牌、长度、序列号）时，当前订单与顾客装备列表同步更新；
/// 仅修改备注 / 鞋长 / 雪包雪杖 / 照片等订单信息时不改动装备列表。
/// </summary>
public class CareDetailEquipmentSyncTests
{
    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    internal const string Clerk = "session-7"; // 店员（职级 100，staff 10）
    private static readonly JsonSerializerOptions MvcJson = new(JsonSerializerDefaults.Web) { ReferenceHandler = ReferenceHandler.IgnoreCycles };

    private static MemberEquipmentController EquipCtl(CoachFixture f) => new(f.NewContext(), f.Config);
    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static OrderController OrderCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());

    internal static Care NewCare(string equipment, string brand, string scale, string serials, int? uploadId = null)
    {
        var c = new Care
        {
            member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
            equipment = equipment,
            brand = brand,
            scale = scale,
            serials = serials,
            need_wax = 1,
            need_unwax = 1
        };
        if (uploadId != null)
        {
            c.careImages.Add(new CareImage { image_id = uploadId.Value, valid = true });
        }
        return c;
    }

    private static async Task<int> AddUploadAsync(CoachFixture f, string path = "/upload/20261129/equip.jpg")
    {
        var db = f.NewContext();
        var uf = new UploadFile { file_path_name = path, thumb = path, purpose = "养护开单", is_web = 1, create_date = DateTime.Now };
        db.UploadFile.Add(uf);
        await db.SaveChangesAsync();
        return uf.id;
    }

    internal static async Task<SnowmeetApi.Models.Order> SaveAndPlaceAsync(CoachFixture f, int? memberId, params Care[] cares)
    {
        var draft = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = memberId,
            type = "养护",
            cares = cares.ToList()
        };
        var saved = await SaveDraftAsync(f, draft);
        return ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved.id, Clerk)).Result!).Value!).data!;
    }

    internal static async Task<SnowmeetApi.Models.Order> SaveDraftAsync(CoachFixture f, SnowmeetApi.Models.Order draft)
        => ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft, Clerk)).Result!).Value!).data!;

    internal static async Task<Care> LoadOrderCareAsync(CoachFixture f, int orderId, int? careId = null)
    {
        var res = (ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).GetOrderByStaff(orderId, Clerk)).Result!).Value!;
        Assert.Equal(0, res.code);
        return careId == null ? res.data!.cares!.Single() : res.data!.cares!.Single(c => c.id == careId.Value);
    }

    internal static Care StripNavsForPost(Care care)
    {
        string json = JsonSerializer.Serialize(care, MvcJson);
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("order");
        node.Remove("pickImage");
        if (node["careImages"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                item.Remove("care");
                item.Remove("image");
            }
        }
        return JsonSerializer.Deserialize<Care>(node.ToJsonString(), MvcJson)!;
    }

    internal static Task<Care> SaveEditByStaffAsync(CoachFixture f, Care editedCare)
        => SaveByStaffAsync(f, editedCare, "养护订单详情页修改装备信息");

    private static async Task<Care> SaveByStaffAsync(CoachFixture f, Care care, string scene)
    {
        var res = (ApiResult<Care>)((OkObjectResult)(await CareCtl(f).UpdateCareByStaff(care, scene, Clerk)).Result!).Value!;
        Assert.Equal(0, res.code);
        return res.data!;
    }

    private static async Task<int> DetailSyncLogCountAsync(CoachFixture f)
        => await f.NewContext().coreDataModLog.CountAsync(l => l.scene == "养护订单详情修改装备");

    private static async Task<List<MemberEquipment>> ValidRecordsAsync(CoachFixture f, int memberId)
        => await f.NewContext().memberEquipment.AsNoTracking().Where(e => e.member_id == memberId && e.valid == 1).OrderBy(e => e.id).ToListAsync();

    [Fact]
    public async Task 详情修改品牌长度序列号_订单与顾客装备列表同步更新并记历史()
    {
        await using var f = await CoachFixture.Create();
        var placed = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-1"));
        Care loaded = await LoadOrderCareAsync(f, placed.id);
        int equipId = loaded.member_equipment_id!.Value;

        Care posted = StripNavsForPost(loaded);
        posted.brand = "Atomic";
        posted.scale = "180";
        posted.serials = "L-9|R-9";
        await SaveEditByStaffAsync(f, posted);

        Care reloaded = await LoadOrderCareAsync(f, placed.id, loaded.id);
        Assert.Equal(("Atomic", "180", "L-9|R-9"), (reloaded.brand, reloaded.scale, reloaded.serials));
        Assert.Null(reloaded.equipmentDiffs);

        MemberEquipment archive = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        Assert.Equal(("双板", "Atomic", "180", "L-9|R-9"), (archive.equipment, archive.brand, archive.scale, archive.serials));

        var histRes = (ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(equipId, Clerk)).Result!).Value!;
        var updates = histRes.data!.Where(h => h.kind == "update").ToList();
        Assert.Equal(3, updates.Count);
        Assert.All(updates, h =>
        {
            Assert.Equal("养护订单详情修改装备", h.scene);
            Assert.Equal(10, h.staffId);
            Assert.Contains("关联养护单", h.memo);
        });
        Assert.Contains(updates, h => h.field == "brand" && h.from == "APO" && h.to == "Atomic");
        Assert.Contains(updates, h => h.field == "scale" && h.from == "178cm" && h.to == "180cm");
        Assert.Contains(updates, h => h.field == "serials" && h.from == "S-1" && h.to == "左:L-9 / 右:R-9");
    }

    [Fact]
    public async Task 只修改备注鞋长雪包等订单信息_不动装备列表_改单个装备字段也不被旧值回盖()
    {
        await using var f = await CoachFixture.Create();
        var placed = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-1"));
        int equipId = (await LoadOrderCareAsync(f, placed.id)).member_equipment_id!.Value;

        // 装备列表先单独把长度改成 180（使旧单长度与列表不一致）
        MemberEquipment cur = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        await EquipCtl(f).UpdateByStaff(new MemberEquipmentController.SaveMemberEquipmentRequest
        {
            id = cur.id, memberId = cur.member_id, equipment = cur.equipment, brand = cur.brand,
            scale = "180", serials = cur.serials, imageId = cur.image_id
        }, Clerk);
        int logsBefore = await f.NewContext().coreDataModLog.CountAsync(l => l.table_name == MemberEquipmentHistoryRules.TABLE_NAME && l.key_value == equipId);

        // 在订单详情只改备注、鞋长、雪包、附件（装备四项没改）→ 装备列表纹丝不动
        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, placed.id));
        posted.memo = "客人明天取";
        posted.boot_length = "295";
        posted.with_bag = true;
        posted.others_associates = "护具";
        await SaveEditByStaffAsync(f, posted);

        Care afterOrderEdit = await LoadOrderCareAsync(f, placed.id);
        Assert.Equal(("客人明天取", "295", true, "护具"), (afterOrderEdit.memo, afterOrderEdit.boot_length, afterOrderEdit.with_bag, afterOrderEdit.others_associates));
        MemberEquipment archiveAfterOrderEdit = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        Assert.Equal("180", archiveAfterOrderEdit.scale);
        Assert.Equal(logsBefore, await f.NewContext().coreDataModLog.CountAsync(l => l.table_name == MemberEquipmentHistoryRules.TABLE_NAME && l.key_value == equipId));

        // 接着只改序列号为 S-2（没动旧单上的长度 178）→ 序列号同步到 S-2，列表原本的新长度 180 不会被旧值 178 覆盖
        Care postedSerialOnly = StripNavsForPost(afterOrderEdit);
        postedSerialOnly.serials = "S-2";
        await SaveEditByStaffAsync(f, postedSerialOnly);

        MemberEquipment archiveAfterSerial = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        Assert.Equal("S-2", archiveAfterSerial.serials);
        Assert.Equal("180", archiveAfterSerial.scale);
    }

    [Fact]
    public async Task 同一装备多张订单_在后单详情改长度_当前订单与列表同步_早先订单保留旧值并显示不一致()
    {
        await using var f = await CoachFixture.Create();
        var o1 = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-1"));
        int equipId = (await LoadOrderCareAsync(f, o1.id)).member_equipment_id!.Value;
        var o2 = await SaveAndPlaceAsync(f, CoachFixture.StudentA, new Care
        {
            member_equipment_id = equipId,
            equipment = "双板",
            brand = "APO",
            scale = "178",
            serials = "S-1",
            need_wax = 1,
            need_unwax = 1
        });

        Care editO2 = StripNavsForPost(await LoadOrderCareAsync(f, o2.id));
        editO2.scale = "182";
        await SaveEditByStaffAsync(f, editO2);

        Care reloadO2 = await LoadOrderCareAsync(f, o2.id);
        Care reloadO1 = await LoadOrderCareAsync(f, o1.id);
        MemberEquipment archive = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        Assert.Equal("182", reloadO2.scale);
        Assert.Null(reloadO2.equipmentDiffs);
        Assert.Equal("182", archive.scale);
        Assert.Equal("178", reloadO1.scale);
        var diff = Assert.Single(reloadO1.equipmentDiffs!);
        Assert.Equal(("scale", "178", "182"), (diff.field, diff.orderValue, diff.listValue));
    }

    [Fact]
    public async Task 未关联装备的老订单在详情修改装备_同规格已有档案直接匹配关联并同步序列号()
    {
        await using var f = await CoachFixture.Create();
        var placedExisting = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", ""));
        int equipId = (await LoadOrderCareAsync(f, placedExisting.id)).member_equipment_id!.Value;

        // 构造早期未补号的历史订单（member_equipment_id = null）
        var db = f.NewContext();
        var legacyOrder = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            type = "养护",
            member_id = CoachFixture.StudentA,
            valid = 1,
            biz_date = DateTime.Now,
            create_date = DateTime.Now
        };
        legacyOrder.cares.Add(new Care
        {
            equipment = "双板",
            brand = "APO",
            scale = "176",
            serials = "",
            member_equipment_id = null,
            valid = 1,
            create_date = DateTime.Now
        });
        db.order.Add(legacyOrder);
        await db.SaveChangesAsync();

        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, legacyOrder.id));
        posted.scale = "178";
        posted.serials = "NEW-88";
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(equipId, updated.member_equipment_id);
        var archives = await ValidRecordsAsync(f, CoachFixture.StudentA);
        Assert.Single(archives);
        Assert.Equal("NEW-88", archives[0].serials);
    }

    [Fact]
    public async Task 未关联或原关联已删除的订单修改装备_列表无匹配时按开单规则新建档案含首张照片并关联()
    {
        await using var f = await CoachFixture.Create();
        int photoId = await AddUploadAsync(f);
        var placed = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-1", photoId));
        Care loaded = await LoadOrderCareAsync(f, placed.id);
        int deletedEquipId = loaded.member_equipment_id!.Value;

        // 工作人员先把列表里这件装备删除了
        await EquipCtl(f).DeleteByStaff(new MemberEquipmentController.DeleteMemberEquipmentRequest { id = deletedEquipId }, Clerk);
        Assert.Empty(await ValidRecordsAsync(f, CoachFixture.StudentA));

        Care posted = StripNavsForPost(loaded);
        posted.brand = "Head";
        posted.scale = "170";
        posted.serials = "H-77";
        Care updated = await SaveEditByStaffAsync(f, posted);

        MemberEquipment created = Assert.Single(await ValidRecordsAsync(f, CoachFixture.StudentA));
        Assert.NotEqual(deletedEquipId, created.id);
        Assert.Equal(created.id, updated.member_equipment_id);
        Assert.Equal(("双板", "Head", "170", "H-77", photoId, loaded.id),
            (created.equipment, created.brand, created.scale, created.serials, created.image_id, created.source_care_id));
        MemberEquipment deletedRow = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == deletedEquipId);
        Assert.Equal(0, deletedRow.valid);

        var histRes = (ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(created.id, Clerk)).Result!).Value!;
        Assert.Contains(histRes.data!, h => h.kind == "create" && h.scene == "养护订单详情新增装备");
    }

    // ---------- 改成的内容在列表里已经有另一条：换关联，不覆盖原档案（用户 2026-11-29） ----------

    /// <summary>StudentA 列表里先后有「Atomic 165」「Head 160」两件，最后一单开单时挂的是 Head 160。</summary>
    private static async Task<(int orderId, int careId, int headId, int atomicId)> PlaceOnHeadWithAtomicInListAsync(
        CoachFixture f, string headSerials = "", string atomicSerials = "")
    {
        var atomicOrder = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "Atomic", "165", atomicSerials));
        int atomicId = (await LoadOrderCareAsync(f, atomicOrder.id)).member_equipment_id!.Value;
        var headOrder = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "Head", "160", headSerials));
        Care headCare = await LoadOrderCareAsync(f, headOrder.id);
        return (headOrder.id, headCare.id, headCare.member_equipment_id!.Value, atomicId);
    }

    private static async Task<MemberEquipment> RecordAsync(CoachFixture f, int id)
        => await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == id);

    private static async Task<int> RecordLogCountAsync(CoachFixture f)
        => await f.NewContext().coreDataModLog.CountAsync(l => l.table_name == MemberEquipmentHistoryRules.TABLE_NAME);

    [Fact]
    public async Task 详情改成列表里另一件_关联换过去_两条档案都不改()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, headId, atomicId) = await PlaceOnHeadWithAtomicInListAsync(f);
        int recordLogsBefore = await RecordLogCountAsync(f);

        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, orderId));
        posted.brand = "Atomic";
        posted.scale = "165";
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(atomicId, updated.member_equipment_id);
        Assert.Equal(atomicId, (await f.NewContext().care.AsNoTracking().SingleAsync(c => c.id == careId)).member_equipment_id);
        Assert.Equal(2, (await ValidRecordsAsync(f, CoachFixture.StudentA)).Count);
        MemberEquipment head = await RecordAsync(f, headId);
        Assert.Equal(("Head", "160"), (head.brand, head.scale));
        Assert.Equal(recordLogsBefore, await RecordLogCountAsync(f));
        Assert.Null((await LoadOrderCareAsync(f, orderId)).equipmentDiffs);
        CoreDataModLog linkLog = await f.NewContext().coreDataModLog.AsNoTracking()
            .SingleAsync(l => l.table_name == "care" && l.field_name == "member_equipment_id"
                && l.key_value == careId && l.scene == "养护订单详情修改装备");
        Assert.Equal((headId.ToString(), atomicId.ToString(), 10, CoachFixture.StudentA),
            (linkLog.prev_value, linkLog.current_value, linkLog.staff_id ?? 0, linkLog.member_id ?? 0));
    }

    [Fact]
    public async Task 换到另一件的同时填了序列号_记到换过去的那条上()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _, headId, atomicId) = await PlaceOnHeadWithAtomicInListAsync(f);

        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, orderId));
        posted.brand = "Atomic";
        posted.scale = "165";
        posted.serials = "AT-1";
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(atomicId, updated.member_equipment_id);
        Assert.Equal("AT-1", (await RecordAsync(f, atomicId)).serials);
        MemberEquipment head = await RecordAsync(f, headId);
        Assert.Equal(("Head", "160"), (head.brand, head.scale));
        Assert.True(string.IsNullOrEmpty(head.serials));
    }

    [Theory]
    [InlineData("H-1", "A-7", "", "A-7")]      // 清掉订单上原来那件的序列号：不清掉换过去那条自己的
    [InlineData("H-1", "", "H-1", "")]         // 序列号没动：不把原来那件的序列号填到换过去那条上
    public async Task 换到另一件时_不用原来那件的序列号去改换过去的那条(
        string headSerials, string atomicSerials, string postedSerials, string expectedAtomicSerials)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _, headId, atomicId) = await PlaceOnHeadWithAtomicInListAsync(f, headSerials, atomicSerials);

        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, orderId));
        posted.brand = "Atomic";
        posted.scale = "165";
        posted.serials = postedSerials;
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(atomicId, updated.member_equipment_id);
        Assert.Equal(expectedAtomicSerials, (await RecordAsync(f, atomicId)).serials ?? "");
        Assert.Equal(headSerials, (await RecordAsync(f, headId)).serials);
    }

    [Fact]
    public async Task 早先已经挂错的订单_只改序列号_也换到一样的那条()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, careId, headId, atomicId) = await PlaceOnHeadWithAtomicInListAsync(f);
        // 旧后端只改订单、不换关联
        var db = f.NewContext();
        var stored = await db.care.AsTracking().SingleAsync(c => c.id == careId);
        stored.brand = "Atomic";
        stored.scale = "165";
        await db.SaveChangesAsync();

        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, orderId));
        posted.serials = "AT-2";
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(atomicId, updated.member_equipment_id);
        Assert.Equal("AT-2", (await RecordAsync(f, atomicId)).serials);
        MemberEquipment head = await RecordAsync(f, headId);
        Assert.Equal(("Head", "160"), (head.brand, head.scale));
        Assert.True(string.IsNullOrEmpty(head.serials));
    }

    [Fact]
    public async Task 关联的那条三项对得上_只改序列号仍记到它上面_不跳到另一条一样的()
    {
        await using var f = await CoachFixture.Create();
        var first = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-1"));
        int firstId = (await LoadOrderCareAsync(f, first.id)).member_equipment_id!.Value;
        var second = await SaveAndPlaceAsync(f, CoachFixture.StudentA, NewCare("双板", "APO", "178", "S-2"));
        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, second.id));
        int secondId = posted.member_equipment_id!.Value;

        posted.serials = "S-1";
        Care updated = await SaveEditByStaffAsync(f, posted);

        Assert.Equal(secondId, updated.member_equipment_id);
        Assert.Equal("S-1", (await RecordAsync(f, secondId)).serials);
        Assert.Equal("S-1", (await RecordAsync(f, firstId)).serials);
        Assert.Equal(2, (await ValidRecordsAsync(f, CoachFixture.StudentA)).Count);
    }

    [Fact]
    public async Task 散客单改装备不建档案_旧版客户端回传缺member_equipment_id仍保留原关联并同步档案()
    {
        await using var f = await CoachFixture.Create();

        // 1. 散客单（member_id = null）：改品牌/长度只改 care，不进 member_equipment
        var walkin = await SaveAndPlaceAsync(f, null, NewCare("单板", "Burton", "156", "W-1"));
        Care walkinCare = StripNavsForPost(await LoadOrderCareAsync(f, walkin.id));
        walkinCare.brand = "Nitro";
        walkinCare.scale = "158";
        Care walkinUpdated = await SaveEditByStaffAsync(f, walkinCare);
        Assert.Equal(("Nitro", "158"), (walkinUpdated.brand, walkinUpdated.scale));
        Assert.Equal(0, await f.NewContext().memberEquipment.CountAsync());

        // 2. 会员单 + 旧客户端 JSON 去掉 member_equipment_id 回传：保留原关联且装备列表同步更新
        var memberOrder = await SaveAndPlaceAsync(f, CoachFixture.StudentB, NewCare("单板", "Burton", "156", "M-1"));
        Care loaded = await LoadOrderCareAsync(f, memberOrder.id);
        int equipId = loaded.member_equipment_id!.Value;

        string json = JsonSerializer.Serialize(StripNavsForPost(loaded), MvcJson);
        var obj = JsonNode.Parse(json)!.AsObject();
        obj.Remove("member_equipment_id");
        Care oldClientPayload = JsonSerializer.Deserialize<Care>(obj.ToJsonString(), MvcJson)!;
        oldClientPayload.scale = "160";
        Care synced = await SaveEditByStaffAsync(f, oldClientPayload);

        Assert.Equal(equipId, synced.member_equipment_id);
        MemberEquipment archive = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == equipId);
        Assert.Equal("160", archive.scale);
    }

    // 安检、补传照片、维修留证也走同一个保存接口，回传的是页面上读到的整件装备
    [Theory]
    [InlineData("安全检查")]
    [InlineData("安全检查补传照片")]
    [InlineData("养护维修前上传")]
    [InlineData("养护维修留证删除")]
    public async Task 不是修改装备信息的保存_没刷新的页面不把装备列表写回旧值(string scene)
    {
        await using var f = await CoachFixture.Create();
        var order = await SaveAndPlaceAsync(f, CoachFixture.StudentB, NewCare("双板", "Atomic", "178", "S-1"));
        // 第一个页面先打开订单
        Care stale = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        int equipId = stale.member_equipment_id!.Value;
        // 另一个页面把长度改成 180
        Care edited = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        edited.scale = "180";
        await SaveEditByStaffAsync(f, edited);
        int logsBefore = await DetailSyncLogCountAsync(f);

        // 第一个页面没刷新就保存
        stale.height = "175";
        await SaveByStaffAsync(f, stale, scene);

        MemberEquipment record = Assert.Single(await ValidRecordsAsync(f, CoachFixture.StudentB));
        Assert.Equal((equipId, "180"), (record.id, record.scale));
        Assert.Equal(logsBefore, await DetailSyncLogCountAsync(f));
        // 订单整份被旧值覆盖是原有行为；装备列表没跟着改，订单详情能看出两边不一样
        Care after = await LoadOrderCareAsync(f, order.id);
        Assert.Equal(("178", "175"), (after.scale, after.height));
        var diff = Assert.Single(after.equipmentDiffs!);
        Assert.Equal(("scale", "178", "180"), (diff.field, diff.orderValue, diff.listValue));
    }

    // 编辑面板里填了长度或序列号、没点保存就点了「确认安全」：第一次写进订单的是安检这次保存
    [Theory]
    [InlineData("安全检查", "", "S-1", "146", "S-1")]       // 长度原来没填
    [InlineData("安全检查", "178", "", "178", "S-9")]       // 序列号原来没填
    [InlineData("安全检查", "178", "无", "178", "S-9")]     // 「无」也算没填
    [InlineData("安全检查补传照片", "", "S-1", "146", "S-1")]
    public async Task 不是修改装备信息的保存_补上原来没填的项_同步到装备列表(
        string scene, string scale, string serials, string filledScale, string filledSerials)
    {
        await using var f = await CoachFixture.Create();
        var order = await SaveAndPlaceAsync(f, CoachFixture.StudentB, NewCare("双板", "Atomic", scale, serials));
        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        int equipId = posted.member_equipment_id!.Value;

        posted.scale = filledScale;
        posted.serials = filledSerials;
        await SaveByStaffAsync(f, posted, scene);

        MemberEquipment record = Assert.Single(await ValidRecordsAsync(f, CoachFixture.StudentB));
        Assert.Equal((equipId, filledScale, filledSerials), (record.id, record.scale, record.serials));
        Assert.Null((await LoadOrderCareAsync(f, order.id)).equipmentDiffs);
    }

    [Fact]
    public async Task 不是修改装备信息的保存_清掉了别处刚填上的值_装备列表不跟着清()
    {
        await using var f = await CoachFixture.Create();
        var order = await SaveAndPlaceAsync(f, CoachFixture.StudentB, NewCare("双板", "Atomic", "", "S-1"));
        // 第一个页面打开时长度还没填
        Care stale = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        int equipId = stale.member_equipment_id!.Value;
        Care edited = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        edited.scale = "180";
        await SaveEditByStaffAsync(f, edited);
        int logsBefore = await DetailSyncLogCountAsync(f);

        stale.height = "175";
        await SaveByStaffAsync(f, stale, "安全检查");

        MemberEquipment record = Assert.Single(await ValidRecordsAsync(f, CoachFixture.StudentB));
        Assert.Equal((equipId, "180"), (record.id, record.scale));
        Assert.Equal(logsBefore, await DetailSyncLogCountAsync(f));
    }

    [Fact]
    public async Task 不是修改装备信息的保存_补空项的同时改了已填的值_整件不同步()
    {
        await using var f = await CoachFixture.Create();
        var order = await SaveAndPlaceAsync(f, CoachFixture.StudentB, NewCare("双板", "Atomic", "", "S-1"));
        Care posted = StripNavsForPost(await LoadOrderCareAsync(f, order.id));
        int equipId = posted.member_equipment_id!.Value;

        posted.scale = "146";
        posted.brand = "Head";
        await SaveByStaffAsync(f, posted, "安全检查");

        MemberEquipment record = Assert.Single(await ValidRecordsAsync(f, CoachFixture.StudentB));
        Assert.Equal((equipId, "Atomic", ""), (record.id, record.brand, record.scale ?? ""));
        Assert.Equal(0, await DetailSyncLogCountAsync(f));
    }
}
