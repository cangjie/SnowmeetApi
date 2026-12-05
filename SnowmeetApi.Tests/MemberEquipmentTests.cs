using System;
using System.Collections.Generic;
using System.Linq;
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

public class MemberEquipmentTests
{
    private sealed class Http : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    private const string Clerk = "session-7";      // 店员（职级 100，staff 10）
    private const string Admin = "session-1";      // 管理员（职级 300，staff 9）
    private const string Customer = "session-3";   // 普通顾客

    private static MemberEquipmentController EquipCtl(CoachFixture f) => new(f.NewContext(), f.Config);
    private static CareController CareCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static OrderController OrderCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static MemberAdminController MemberAdminCtl(CoachFixture f) => new(f.NewContext(), f.Config, new Http());
    private static MemberController MemberCtl(CoachFixture f) => new(f.NewContext(), f.Config);

    private static async Task<int> AddUploadAsync(CoachFixture f, string path = "/upload/20261127/board1.jpg", string? thumb = "/upload/20261127/board1_t.jpg")
    {
        var db = f.NewContext();
        var uf = new UploadFile
        {
            file_path_name = path,
            thumb = thumb,
            purpose = "养护开单",
            is_web = 1,
            create_date = DateTime.Now
        };
        db.UploadFile.Add(uf);
        await db.SaveChangesAsync();
        return uf.id;
    }

    // ---------- 1. 历史纯规则 ----------

    [Fact]
    public void HistoryRules_FormatsCreateUpdateDeleteMerge_NewestFirst()
    {
        DateTime t0 = new DateTime(2026, 11, 27, 9, 0, 0);
        Staff clerk = new Staff { id = 10, name = "王店员" };
        var logs = new List<CoreDataModLog>
        {
            new() { id = 1, table_name = "member_equipment", field_name = "create", key_value = 5, current_value = "双板 · Atomic 165cm", staff_id = 10, staff = clerk, scene = "养护开单新增装备", create_date = t0 },
            new() { id = 2, table_name = "member_equipment", field_name = "scale", key_value = 5, prev_value = "165", current_value = "168", staff_id = 10, staff = clerk, scene = "养护开单修改装备", manual_memo = "关联养护单 CL_YH_001", create_date = t0.AddMinutes(5) },
            new() { id = 3, table_name = "member_equipment", field_name = "serials", key_value = 5, prev_value = null, current_value = "L01|R02", staff_id = 10, staff = clerk, scene = "养护开单修改装备", create_date = t0.AddMinutes(5) },
            new() { id = 4, table_name = "member_equipment", field_name = "image_id", key_value = 5, prev_value = "11", current_value = "22", staff_id = 10, staff = clerk, scene = "会员装备管理修改", create_date = t0.AddMinutes(10) },
            new() { id = 5, table_name = "member_equipment", field_name = "valid", key_value = 5, prev_value = "1", current_value = "0", staff_id = null, scene = "会员装备管理删除", create_date = t0.AddMinutes(20) },
        };

        var photos = new Dictionary<int, string>
        {
            [11] = "https://img.snowmeet.top/upload/old.jpg",
            [22] = "https://img.snowmeet.top/upload/new.jpg",
        };

        var items = MemberEquipmentHistoryRules.Build(logs, photos);
        Assert.Equal(5, items.Count);

        Assert.Equal(("delete", "删除装备", "未记录"), (items[0].kind, items[0].fieldLabel, items[0].staffName));
        Assert.Equal(("update", "image_id", "https://img.snowmeet.top/upload/old.jpg", "https://img.snowmeet.top/upload/new.jpg"),
            (items[1].kind, items[1].field, items[1].fromPhotoUrl, items[1].toPhotoUrl));
        // 同一时间 t0+5m，id=3 在 id=2 之前
        Assert.Equal(("serials", "未填", "左:L01 / 右:R02"), (items[2].field, items[2].from, items[2].to));
        Assert.Equal(("scale", "165cm", "168cm", "关联养护单 CL_YH_001"), (items[3].field, items[3].from, items[3].to, items[3].memo));
        Assert.Equal(("create", "新建装备", "双板 · Atomic 165cm"), (items[4].kind, items[4].fieldLabel, items[4].to));
    }

    // ---------- 2. 管理接口权限与增删改查 ----------

    [Fact]
    public async Task Controller_RejectsNonStaff()
    {
        await using var f = await CoachFixture.Create();
        var listRes = (ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, null, Customer)).Result!).Value!;
        Assert.Equal(1, listRes.code);
        Assert.Equal("没有权限", listRes.message);
    }

    [Fact]
    public async Task Controller_CreateUpdateDeleteAndHistory_WorksEndToEnd()
    {
        await using var f = await CoachFixture.Create();
        int img1 = await AddUploadAsync(f, "/upload/20261127/first.jpg", "/upload/20261127/first_t.jpg");
        int img2 = await AddUploadAsync(f, "/upload/20261127/second.jpg", "/upload/20261127/second_t.jpg");

        var createRes = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                memberId = CoachFixture.StudentA,
                equipment = "单板",
                brand = "Burton/伯顿",
                scale = "156",
                serials = "BT-001",
                imageId = img1
            }, Clerk)).Result!).Value!;
        Assert.Equal(0, createRes.code);
        int equipId = createRes.data!.id;
        Assert.Contains("/upload/20261127/first_t.jpg", createRes.data.photoUrl);

        // 会员详情返回 equipmentCount = 1
        var detailObj = (ApiResult<object>)((OkObjectResult)(await MemberAdminCtl(f).GetMemberDetailByStaff(CoachFixture.StudentA, Clerk)).Result!).Value!;
        Assert.Equal(0, detailObj.code);
        var countProp = detailObj.data!.GetType().GetProperty("equipmentCount")!;
        Assert.Equal(1, (int)countProp.GetValue(detailObj.data)!);

        // 按类型过滤：单板有 1 件，双板 0 件
        var boardList = (ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, "单板", Clerk)).Result!).Value!;
        var skiList = (ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, "双板", Clerk)).Result!).Value!;
        Assert.Single(boardList.data!);
        Assert.Empty(skiList.data!);

        // 编辑长度和照片
        var updateRes = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).UpdateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                id = equipId,
                memberId = CoachFixture.StudentA,
                equipment = "单板",
                brand = "Burton/伯顿",
                scale = "158",
                serials = "BT-001",
                imageId = img2
            }, Clerk)).Result!).Value!;
        Assert.Equal(0, updateRes.code);
        Assert.Equal("158", updateRes.data!.scale);

        // 删除后列表为空，但历史记录完整保留 create + 2 项 update + delete
        var delRes = (ApiResult<object?>)((OkObjectResult)(await EquipCtl(f).DeleteByStaff(
            new MemberEquipmentController.DeleteMemberEquipmentRequest { id = equipId }, Clerk)).Result!).Value!;
        Assert.Equal(0, delRes.code);

        var afterDelList = (ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, null, Clerk)).Result!).Value!;
        Assert.Empty(afterDelList.data!);

        var histRes = (ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(equipId, Clerk)).Result!).Value!;
        Assert.Equal(0, histRes.code);
        Assert.Equal(4, histRes.data!.Count); // delete + scale/image_id + create
        Assert.Equal("delete", histRes.data[0].kind);
        Assert.Equal("create", histRes.data[^1].kind);
    }

    // ---------- 3. 养护开单联动（新增入库、首次照片保留、修改写历史、旧客户端防重） ----------

    [Fact]
    public async Task PlaceCareOrder_NewEquipment_CreatesRecordWithFirstOrdinaryPhoto_AndSubsequentOrderKeepsFirstPhoto()
    {
        await using var f = await CoachFixture.Create();
        int repairVideoId = await AddUploadAsync(f, "/upload/20261127/repair.mp4", "/upload/20261127/repair.jpg");
        int repairBeforeImgId = await AddUploadAsync(f, "/upload/20261127/before.jpg", "/upload/20261127/before_t.jpg");
        int firstEquipPhotoId = await AddUploadAsync(f, "/upload/20261127/equip_first.jpg", "/upload/20261127/equip_first_t.jpg");
        int secondOrderPhotoId = await AddUploadAsync(f, "/upload/20261127/equip_second.jpg", "/upload/20261127/equip_second_t.jpg");

        // 第 1 单：新装备（member_equipment_id = -1），同时含维修前图片与视频，应只取普通装备照片 firstEquipPhotoId
        var draft1 = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
                    equipment = "双板",
                    brand = "Atomic/阿托米克",
                    scale = "165",
                    serials = "AT-165",
                    need_edge = 1,
                    edge_degree = "89",
                    careImages = new List<CareImage>
                    {
                        new() { image_id = repairVideoId, valid = true },
                        new() { image_id = repairBeforeImgId, title = "维修前", valid = true },
                        new() { image_id = firstEquipPhotoId, valid = true }
                    }
                }
            }
        };
        var saved1 = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft1, Clerk)).Result!).Value!).data!;
        var placed1 = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved1.id, Clerk)).Result!).Value!).data!;

        int createdEquipId = placed1.cares![0].member_equipment_id ?? 0;
        Assert.True(createdEquipId > 0);

        var dbEquip = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == createdEquipId);
        Assert.Equal(firstEquipPhotoId, dbEquip.image_id);
        Assert.Equal("AT-165", dbEquip.serials);

        // 第 2 单：选中该已有装备（member_equipment_id = createdEquipId），拍了新板况照 secondOrderPhotoId，并把长度改为 168
        var draft2 = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = createdEquipId,
                    equipment = "双板",
                    brand = "Atomic/阿托米克",
                    scale = "168",
                    serials = "AT-165",
                    need_wax = 1,
                    need_unwax = 1,
                    careImages = new List<CareImage>
                    {
                        new() { image_id = secondOrderPhotoId, valid = true }
                    }
                }
            }
        };
        var saved2 = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft2, Clerk)).Result!).Value!).data!;
        var placed2 = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved2.id, Clerk)).Result!).Value!).data!;
        Assert.Equal(createdEquipId, placed2.cares![0].member_equipment_id);

        // 验证：长度已更新为 168，但装备档案照片仍保持第一次开单时的 firstEquipPhotoId，且生成了修改历史
        var dbEquipAfter = await f.NewContext().memberEquipment.AsNoTracking().SingleAsync(e => e.id == createdEquipId);
        Assert.Equal("168", dbEquipAfter.scale);
        Assert.Equal(firstEquipPhotoId, dbEquipAfter.image_id);

        var hist = ((ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(createdEquipId, Clerk)).Result!).Value!).data!;
        Assert.Equal(2, hist.Count);
        Assert.Equal(("update", "scale", "165cm", "168cm"), (hist[0].kind, hist[0].field, hist[0].from, hist[0].to));
        Assert.Equal("养护开单修改装备", hist[0].scene);
        Assert.Equal("create", hist[1].kind);
    }

    [Fact]
    public async Task PlaceCareOrder_OldClientWithoutId_ReusesMatchingEquipment_WhileExplicitNewAddsSecondBoard()
    {
        await using var f = await CoachFixture.Create();
        int photoId = await AddUploadAsync(f);

        await EquipCtl(f).CreateByStaff(new MemberEquipmentController.SaveMemberEquipmentRequest
        {
            memberId = CoachFixture.StudentA,
            equipment = "单板",
            brand = "Salomon/萨洛蒙",
            scale = "155",
            imageId = photoId
        }, Clerk);

        // 旧版小程序未传 member_equipment_id（null）：自动复用同品牌同长度装备，不重复新建
        var oldClientDraft = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = null,
                    equipment = "单板",
                    brand = "Salomon/萨洛蒙",
                    scale = "155",
                    need_wax = 1,
                    need_unwax = 1,
                    careImages = new List<CareImage> { new() { image_id = photoId, valid = true } }
                }
            }
        };
        var savedOld = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(oldClientDraft, Clerk)).Result!).Value!).data!;
        await OrderCtl(f).PlaceCareOrder(savedOld.id, Clerk);
        Assert.Equal(1, await f.NewContext().memberEquipment.CountAsync(e => e.member_id == CoachFixture.StudentA && e.valid == 1));

        // 新版小程序明确录入第二块同款新板（member_equipment_id = -1）：正常新增第二条记录
        var newClientDraft = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
                    equipment = "单板",
                    brand = "Salomon/萨洛蒙",
                    scale = "155",
                    serials = "SECOND-BOARD",
                    need_wax = 1,
                    need_unwax = 1,
                    careImages = new List<CareImage> { new() { image_id = photoId, valid = true } }
                }
            }
        };
        var savedNew = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(newClientDraft, Clerk)).Result!).Value!).data!;
        await OrderCtl(f).PlaceCareOrder(savedNew.id, Clerk);
        Assert.Equal(2, await f.NewContext().memberEquipment.CountAsync(e => e.member_id == CoachFixture.StudentA && e.valid == 1));
    }

    // ---------- 4. 会员合并迁移装备 ----------

    [Fact]
    public async Task MergeMember_MigratesEquipmentsAndLogsHistory()
    {
        await using var f = await CoachFixture.Create();
        int photoId = await AddUploadAsync(f);
        var created = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                memberId = CoachFixture.StudentB,
                equipment = "双板",
                brand = "Head/海德",
                scale = "170",
                imageId = photoId
            }, Clerk)).Result!).Value!).data!;

        await MemberCtl(f).MergeMember(CoachFixture.StudentB, CoachFixture.StudentA);

        var targetList = ((ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, null, Clerk)).Result!).Value!).data!;
        Assert.Contains(targetList, e => e.id == created.id);

        var hist = ((ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(created.id, Admin)).Result!).Value!).data!;
        Assert.Contains(hist, h => h.kind == "merge" && h.to == "会员#" + CoachFixture.StudentA);
    }

    // ---------- 5. 会员装备合并 ----------

    [Fact]
    public async Task MergeByStaff_ValidatesInputAndPermissions()
    {
        await using var f = await CoachFixture.Create();

        var eq1 = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                memberId = CoachFixture.StudentA, equipment = "双板", brand = "Atomic/阿托米克", scale = "165"
            }, Clerk)).Result!).Value!).data!;
        var eq2 = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                memberId = CoachFixture.StudentA, equipment = "双板", brand = "Head/海德", scale = "170"
            }, Clerk)).Result!).Value!).data!;
        var otherMemberEq = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest
            {
                memberId = CoachFixture.StudentB, equipment = "单板", brand = "Burton/伯顿", scale = "156"
            }, Clerk)).Result!).Value!).data!;

        // 非员工拒绝
        var unauth = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eq1.id, targetId = eq2.id }, Customer)).Result!).Value!;
        Assert.Equal(1, unauth.code);

        // 不能合并到自己
        var selfErr = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eq1.id, targetId = eq1.id }, Clerk)).Result!).Value!;
        Assert.Equal(1, selfErr.code);
        Assert.Equal("不能合并到自己", selfErr.message);

        // 不能跨会员合并
        var crossErr = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eq1.id, targetId = otherMemberEq.id }, Clerk)).Result!).Value!;
        Assert.Equal(1, crossErr.code);
        Assert.Equal("只能合并同一会员名下的装备", crossErr.message);

        // 已删除装备不能合并
        await EquipCtl(f).DeleteByStaff(new MemberEquipmentController.DeleteMemberEquipmentRequest { id = eq2.id }, Clerk);
        var deletedErr = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eq1.id, targetId = eq2.id }, Clerk)).Result!).Value!;
        Assert.Equal(1, deletedErr.code);
    }

    [Fact]
    public async Task MergeByStaff_HidesSource_KeepsOriginalIdOnOrder_AndShowsTargetInfoWithMergeNotice()
    {
        await using var f = await CoachFixture.Create();
        int imgSource = await AddUploadAsync(f, "/upload/20261205/src.jpg", "/upload/20261205/src_t.jpg");
        int imgTarget = await AddUploadAsync(f, "/upload/20261205/dst.jpg", "/upload/20261205/dst_t.jpg");

        var brandService = new BrandAdminService(f.NewContext());

        // 为会员 A 建两套装备并各自下一单养护
        var draft1 = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
                    equipment = "双板",
                    brand = "Atomic/阿托米克",
                    scale = "165",
                    serials = "SRC-01",
                    need_wax = 1,
                    need_unwax = 1,
                    careImages = new List<CareImage> { new() { image_id = imgSource, valid = true } }
                }
            }
        };
        var saved1 = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft1, Clerk)).Result!).Value!).data!;
        var placed1 = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved1.id, Clerk)).Result!).Value!).data!;
        int sourceCareId = placed1.cares![0].id;
        int sourceEquipId = placed1.cares[0].member_equipment_id!.Value;

        var draft2 = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new()
                {
                    member_equipment_id = MemberEquipmentService.ExplicitNewSentinel,
                    equipment = "双板",
                    brand = "Head/海德",
                    scale = "172",
                    serials = "DST-02",
                    need_edge = 1,
                    edge_degree = "89",
                    careImages = new List<CareImage> { new() { image_id = imgTarget, valid = true } }
                }
            }
        };
        var saved2 = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft2, Clerk)).Result!).Value!).data!;
        var placed2 = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved2.id, Clerk)).Result!).Value!).data!;
        int targetEquipId = placed2.cares![0].member_equipment_id!.Value;

        // 合并前品牌计数：Atomic = 1，Head = 1
        var beforeBrands = await brandService.ListAsync("双板", includeHidden: true);
        Assert.Equal(1, beforeBrands.Single(b => b.brand_name == "Atomic").equipmentCount);
        Assert.Equal(1, beforeBrands.Single(b => b.brand_name == "Head").equipmentCount);

        // 将源装备合并到目标装备
        var mergeRes = (ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = sourceEquipId, targetId = targetEquipId }, Clerk)).Result!).Value!;
        Assert.Equal(0, mergeRes.code);
        Assert.Equal(targetEquipId, mergeRes.data!.id);

        // 验证数据库标志：源装备 is_merge=1, merge_id=targetEquipId, valid=1；目标装备 is_merge=0, merge_id=null
        var checkDb = f.NewContext();
        var sourceRow = await checkDb.memberEquipment.AsNoTracking().SingleAsync(e => e.id == sourceEquipId);
        var targetRow = await checkDb.memberEquipment.AsNoTracking().SingleAsync(e => e.id == targetEquipId);
        Assert.Equal((1, targetEquipId, 1), (sourceRow.is_merge, sourceRow.merge_id, sourceRow.valid));
        Assert.Equal((0, (int?)null, 1), (targetRow.is_merge, targetRow.merge_id, targetRow.valid));
        // 数据库 care 行仍然保留原 member_equipment_id 和历史字段
        var dbCare = await checkDb.care.AsNoTracking().SingleAsync(c => c.id == sourceCareId);
        Assert.Equal(sourceEquipId, dbCare.member_equipment_id);
        Assert.Equal("165", dbCare.scale);

        // 顾客装备列表仅显示目标装备（不显示源装备），会员详情 equipmentCount 与品牌 equipmentCount 均为未合并数
        var listRes = ((ApiResult<List<MemberEquipmentView>?>)((OkObjectResult)(await EquipCtl(f).ListByStaff(CoachFixture.StudentA, null, Clerk)).Result!).Value!).data!;
        Assert.Single(listRes);
        Assert.Equal(targetEquipId, listRes[0].id);

        var memberDetail = (ApiResult<object>)((OkObjectResult)(await MemberAdminCtl(f).GetMemberDetailByStaff(CoachFixture.StudentA, Clerk)).Result!).Value!;
        Assert.Equal(1, (int)memberDetail.data!.GetType().GetProperty("equipmentCount")!.GetValue(memberDetail.data)!);

        var afterBrands = await brandService.ListAsync("双板", includeHidden: true);
        Assert.Equal(0, afterBrands.Single(b => b.brand_name == "Atomic").equipmentCount);
        Assert.Equal(1, afterBrands.Single(b => b.brand_name == "Head").equipmentCount);

        // 不能再次合并、编辑或删除已合并的源装备；也不能合并到已合并的源装备
        Assert.Equal(1, ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = sourceEquipId, targetId = targetEquipId }, Clerk)).Result!).Value!).code);
        Assert.Equal(1, ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).MergeByStaff(
            new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = targetEquipId, targetId = sourceEquipId }, Clerk)).Result!).Value!).code);
        Assert.Equal(1, ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).UpdateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest { id = sourceEquipId, equipment = "双板", brand = "Atomic/阿托米克", scale = "166" }, Clerk)).Result!).Value!).code);
        Assert.Equal(1, ((ApiResult<object?>)((OkObjectResult)(await EquipCtl(f).DeleteByStaff(
            new MemberEquipmentController.DeleteMemberEquipmentRequest { id = sourceEquipId }, Clerk)).Result!).Value!).code);

        // 修改历史：源与目标均记录了合并历史
        var srcHist = ((ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(sourceEquipId, Clerk)).Result!).Value!).data!;
        var dstHist = ((ApiResult<List<MemberEquipmentHistoryItem>?>)((OkObjectResult)(await EquipCtl(f).GetHistoryByStaff(targetEquipId, Clerk)).Result!).Value!).data!;
        Assert.Contains(srcHist, h => h.kind == "merge" && h.field == "merge_id" && h.to == "装备#" + targetEquipId);
        Assert.Contains(dstHist, h => h.kind == "merge" && h.field == "merge_from" && h.from.Contains("装备#" + sourceEquipId));

        // 历史订单（GetOrderByStaff / GetOrderByCustomer / GetCareByStaff / GetOrdersByStaffPaged / GetIncompleteCareItemsByStaff）：
        //   · 保留原 member_equipment_id = sourceEquipId
        //   · 显示目标装备信息（Head / 172 / DST-02）
        //   · 带 mergedEquipment 合并提示、equipmentDiffs 为 null
        var staffOrder = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await OrderCtl(f).GetOrderByStaff(placed1.id, Clerk)).Result!).Value!).data!;
        var staffCare = staffOrder.cares![0];
        Assert.Equal(sourceEquipId, staffCare.member_equipment_id);
        Assert.Equal("Head/海德", staffCare.brand);
        Assert.Equal("172", staffCare.scale);
        Assert.Equal("DST-02", staffCare.serials);
        Assert.Null(staffCare.equipmentDiffs);
        Assert.NotNull(staffCare.mergedEquipment);
        Assert.Equal(sourceEquipId, staffCare.mergedEquipment!.sourceEquipmentId);
        Assert.Equal(targetEquipId, staffCare.mergedEquipment.targetEquipmentId);
        Assert.Contains("Atomic", staffCare.mergedEquipment.sourceSummary);

        var custOrder = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).GetOrderByCustomer(placed1.id, Customer)).Result!).Value!).data!;
        Assert.Equal(sourceEquipId, custOrder.cares![0].member_equipment_id);
        Assert.Equal("Head/海德", custOrder.cares[0].brand);
        Assert.Equal("172", custOrder.cares[0].scale);
        Assert.NotNull(custOrder.cares[0].mergedEquipment);

        var pagedOrders = ((ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)(await OrderCtl(f).GetOrdersByStaffPaged(
            placed1.id, null, "养护", null, null, null, Clerk, null)).Result!).Value!).data!;
        Assert.Equal(sourceEquipId, pagedOrders.items[0].cares![0].member_equipment_id);
        Assert.Equal("172", pagedOrders.items[0].cares[0].scale);
        Assert.NotNull(pagedOrders.items[0].cares[0].mergedEquipment);

        var singleCare = ((ApiResult<Care?>)((OkObjectResult)(await CareCtl(f).GetCareByStaff(sourceCareId, Clerk)).Result!).Value!).data!;
        Assert.Equal(sourceEquipId, singleCare.member_equipment_id);
        Assert.Equal("172", singleCare.scale);
        Assert.NotNull(singleCare.mergedEquipment);

        // 编辑目标装备（改长度 175）：历史源订单立即反映新值 175
        await EquipCtl(f).UpdateByStaff(new MemberEquipmentController.SaveMemberEquipmentRequest
        {
            id = targetEquipId, equipment = "双板", brand = "Head/海德", scale = "175", serials = "DST-NEW", imageId = imgTarget
        }, Clerk);
        var refreshedOrder = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await OrderCtl(f).GetOrderByStaff(placed1.id, Clerk)).Result!).Value!).data!;
        Assert.Equal(sourceEquipId, refreshedOrder.cares![0].member_equipment_id);
        Assert.Equal("175", refreshedOrder.cares[0].scale);
        Assert.Equal("DST-NEW", refreshedOrder.cares[0].serials);

        // 旧版客户端新开同原参数双板单：不会匹配回已合并的 sourceEquipId
        var oldDraftAfterMerge = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new() { member_equipment_id = null, equipment = "双板", brand = "Atomic/阿托米克", scale = "165", need_wax = 1, need_unwax = 1 }
            }
        };
        var saved3 = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(oldDraftAfterMerge, Clerk)).Result!).Value!).data!;
        var placed3 = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved3.id, Clerk)).Result!).Value!).data!;
        Assert.NotEqual(sourceEquipId, placed3.cares![0].member_equipment_id);
    }

    [Fact]
    public async Task MergedOrder_ChainResolutionAndRoundTripUpdateCare_PreservesOriginalIdAndTargetData()
    {
        await using var f = await CoachFixture.Create();

        // 造 A、B、C 三套装备，链式合并 A -> B -> C，同时给 A 建一张养护订单
        var eqA = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest { memberId = CoachFixture.StudentA, equipment = "单板", brand = "Burton/伯顿", scale = "150", serials = "SN-A" }, Clerk)).Result!).Value!).data!;
        var eqB = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest { memberId = CoachFixture.StudentA, equipment = "单板", brand = "Nitro/尼卓", scale = "154", serials = "SN-B" }, Clerk)).Result!).Value!).data!;
        var eqC = ((ApiResult<MemberEquipmentView?>)((OkObjectResult)(await EquipCtl(f).CreateByStaff(
            new MemberEquipmentController.SaveMemberEquipmentRequest { memberId = CoachFixture.StudentA, equipment = "单板", brand = "Jones/琼斯", scale = "158", serials = "SN-C" }, Clerk)).Result!).Value!).data!;

        var draft = new SnowmeetApi.Models.Order
        {
            shop = "崇礼旗舰店",
            member_id = CoachFixture.StudentA,
            type = "养护",
            cares = new List<Care>
            {
                new() { member_equipment_id = eqA.id, equipment = "单板", brand = "Burton/伯顿", scale = "150", serials = "SN-A", need_wax = 1, need_unwax = 1 }
            }
        };
        var saved = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await CareCtl(f).SaveCareRecept(draft, Clerk)).Result!).Value!).data!;
        var placed = ((ApiResult<SnowmeetApi.Models.Order>)((OkObjectResult)(await OrderCtl(f).PlaceCareOrder(saved.id, Clerk)).Result!).Value!).data!;
        int careId = placed.cares![0].id;

        await EquipCtl(f).MergeByStaff(new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eqA.id, targetId = eqB.id }, Clerk);
        await EquipCtl(f).MergeByStaff(new MemberEquipmentController.MergeMemberEquipmentRequest { sourceId = eqB.id, targetId = eqC.id }, Clerk);

        // 读订单：member_equipment_id 仍为 eqA.id，展示信息为 C，合并提示源=A、目标=C
        var loaded = ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)(await OrderCtl(f).GetOrderByStaff(placed.id, Clerk)).Result!).Value!).data!.cares![0];
        Assert.Equal(eqA.id, loaded.member_equipment_id);
        Assert.Equal("Jones/琼斯", loaded.brand);
        Assert.Equal("158", loaded.scale);
        Assert.Equal("SN-C", loaded.serials);
        Assert.NotNull(loaded.mergedEquipment);
        Assert.Equal((eqA.id, eqC.id), (loaded.mergedEquipment!.sourceEquipmentId, loaded.mergedEquipment.targetEquipmentId));

        // JSON 往返：mergedEquipment 携带输出、回传时忽略；非编辑装备场景只改安检不写伪装备日志
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
        };
        string json = System.Text.Json.JsonSerializer.Serialize(loaded, options);
        Assert.Contains("\"mergedEquipment\"", json);
        Care posted = System.Text.Json.JsonSerializer.Deserialize<Care>(json, options)!;
        Assert.Null(posted.mergedEquipment);
        posted.order = null;
        posted.pickImage = null;
        posted.height = "175";

        await CareCtl(f).UpdateCare(posted, CoachFixture.StudentA, 10, "安全检查");
        var checkDb = f.NewContext();
        var storedCareAfterSafe = await checkDb.care.AsNoTracking().SingleAsync(c => c.id == careId);
        Assert.Equal(eqA.id, storedCareAfterSafe.member_equipment_id);
        Assert.Equal("150", storedCareAfterSafe.scale);
        Assert.Equal(0, await checkDb.coreDataModLog.CountAsync(l => l.table_name == "care" && l.key_value == careId && l.field_name == "scale"));

        // 详情页「修改装备信息」保存：把长度从 158 改到 160 -> 目标 C 更新为 160，原 care.member_equipment_id 仍为 A、care.scale 仍为 150
        posted.scale = "160";
        posted.memo = "已确认长度";
        var updatedCare = await CareCtl(f).UpdateCare(posted, CoachFixture.StudentA, 10, "养护订单详情页修改装备信息");
        Assert.Equal(eqA.id, updatedCare.member_equipment_id);
        Assert.Equal("160", updatedCare.scale);
        Assert.NotNull(updatedCare.mergedEquipment);

        var verifyDb = f.NewContext();
        var storedC = await verifyDb.memberEquipment.AsNoTracking().SingleAsync(e => e.id == eqC.id);
        Assert.Equal("160", storedC.scale);
        var storedCare = await verifyDb.care.AsNoTracking().SingleAsync(c => c.id == careId);
        Assert.Equal(eqA.id, storedCare.member_equipment_id);
        Assert.Equal("150", storedCare.scale);
        Assert.Equal("已确认长度", storedCare.memo);
    }
}
