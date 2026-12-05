using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Storage;

namespace SnowmeetApi.Services
{
    public class MemberEquipmentView
    {
        public int id { get; set; }
        public int member_id { get; set; }
        public string equipment { get; set; } = "";
        public string? brand { get; set; }
        public int? brand_id { get; set; }
        public string? scale { get; set; }
        public string? serials { get; set; }
        public int? image_id { get; set; }
        public string? photoUrl { get; set; }
        public string? photoFullUrl { get; set; }
        public string? seasonPhotoUrl { get; set; }
        public string? seasonPhotoFullUrl { get; set; }
        public DateTime? last_care_date { get; set; }
        public DateTime create_date { get; set; }
        public DateTime? update_date { get; set; }
    }

    public class MemberEquipmentService
    {
        public const int ExplicitNewSentinel = -1;

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "mp4", "mov", "m4v", "avi", "3gp", "webm", "mpeg", "mpg"
        };

        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;

        public MemberEquipmentService(ApplicationDBContext db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        private string BaseUrl => FileStorageOptions.From(_config).PublicBaseUrl;

        public static string? NormalizeEquipmentType(string? raw)
        {
            string s = (raw ?? "").Trim();
            return s == "双板" || s == "单板" ? s : null;
        }

        public static string? NormalizeText(string? raw)
        {
            string s = (raw ?? "").Trim();
            return s.Length == 0 ? null : s;
        }

        public static string? NormalizeSerials(string? raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0 || s == "|") return null;
            if (s.Contains('|'))
            {
                string[] parts = s.Split('|', 2);
                string left = parts[0].Trim();
                string right = parts.Length > 1 ? parts[1].Trim() : "";
                if (left.Length == 0 && right.Length == 0) return null;
                return left + "|" + right;
            }
            return s;
        }

        public static bool IsRepairStage(string? title)
        {
            string t = (title ?? "").Trim();
            return t == "维修前" || t == "维修后";
        }

        public static bool IsVideoFile(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            string ext = UploadPaths.SafeExtension(filePath.Split('?')[0]);
            return VideoExtensions.Contains(ext);
        }

        public static string SummaryText(MemberEquipment e)
        {
            List<string> parts = new List<string> { e.equipment };
            if (!string.IsNullOrWhiteSpace(e.brand)) parts.Add(e.brand.Trim());
            if (!string.IsNullOrWhiteSpace(e.scale)) parts.Add(e.scale.Trim() + "cm");
            if (!string.IsNullOrWhiteSpace(e.serials)) parts.Add("序列号 " + e.serials.Trim());
            return string.Join(" · ", parts);
        }

        public async Task<int> CountActiveAsync(int memberId)
        {
            return await _db.memberEquipment.AsNoTracking()
                .CountAsync(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null);
        }

        public async Task<List<MemberEquipmentView>> ListAsync(int memberId, string? equipment = null, DateTime? asOf = null)
        {
            string? equipType = string.IsNullOrWhiteSpace(equipment) ? null : NormalizeEquipmentType(equipment);
            if (!string.IsNullOrWhiteSpace(equipment) && equipType == null)
            {
                return new List<MemberEquipmentView>();
            }

            IQueryable<MemberEquipment> q = _db.memberEquipment.AsNoTracking()
                .Include(e => e.image)
                .Where(e => e.member_id == memberId);

            List<MemberEquipment> allRows = await q.OrderByDescending(e => e.id).ToListAsync();
            List<MemberEquipment> activeRows = allRows.Where(CareEquipmentMergeService.IsActiveUnmerged).ToList();
            List<MemberEquipment> rows = activeRows.Where(e => equipType == null || e.equipment == equipType).ToList();
            if (rows.Count == 0) return new List<MemberEquipmentView>();

            Dictionary<int, MemberEquipment> validById = allRows.Where(e => e.valid == 1).ToDictionary(e => e.id);
            Dictionary<int, HashSet<int>> equipmentIdsByTarget = new Dictionary<int, HashSet<int>>();
            foreach (MemberEquipment eq in validById.Values)
            {
                MemberEquipment resolved = CareEquipmentMergeService.IsMerged(eq)
                    ? (CareEquipmentMergeService.ResolveTarget(eq, validById) ?? eq)
                    : eq;
                int ownerId = CareEquipmentMergeService.IsActiveUnmerged(resolved) ? resolved.id : eq.id;
                if (!equipmentIdsByTarget.TryGetValue(ownerId, out HashSet<int>? set))
                {
                    set = new HashSet<int>();
                    equipmentIdsByTarget[ownerId] = set;
                }
                set.Add(eq.id);
            }

            // 关联查询该会员历次有效非取消养护单时间，兼容回填前的历史单（按类型+品牌+长度匹配）与新单（按 member_equipment_id 匹配）
            var careRows = await (
                from c in _db.care.AsNoTracking()
                join o in _db.order.AsNoTracking() on c.order_id equals o.id
                where o.member_id == memberId && o.valid == 1 && c.valid == 1 && !c.is_cancel
                select new
                {
                    c.id,
                    c.member_equipment_id,
                    c.equipment,
                    c.brand,
                    c.brand_id,
                    c.scale,
                    c.create_date,
                    orderType = o.type,
                    o.is_test
                }
            ).ToListAsync();
            // 只取部分字段的查询不会按编号填名字，自己换：下面要和装备档案上显示的品牌比
            BrandCatalog brandNames = await BrandCatalog.LoadAsync(_db);
            var careDates = careRows.Select(c => c with { brand = brandNames.Display(c.brand_id, c.brand) }).ToList();

            string baseUrl = BaseUrl;
            DateTime now = asOf ?? DateTime.Now;
            DateTime seasonStart = new DateTime(now.Month >= 10 ? now.Year : now.Year - 1, 10, 1);
            DateTime seasonEnd = seasonStart.AddYears(1);
            var seasonCares = careDates.Where(c => c.orderType == "养护" && c.is_test == 0
                && c.create_date >= seasonStart && c.create_date < seasonEnd && c.create_date <= now).ToList();
            var legacyCounts = allRows.Where(r => r.is_merge == 0 && r.merge_id == null && !string.IsNullOrWhiteSpace(r.brand))
                .GroupBy(r => ((r.equipment ?? "").Trim(), r.brand!.Trim(), (r.scale ?? "").Trim()))
                .ToDictionary(g => g.Key, g => g.Count());
            var sourceOwners = allRows.Where(r => r.source_care_id != null)
                .GroupBy(r => r.source_care_id!.Value)
                .ToDictionary(g => g.Key, g => g.Select(r =>
                {
                    if (r.valid == 1 && CareEquipmentMergeService.IsMerged(r))
                    {
                        MemberEquipment? resolved = CareEquipmentMergeService.ResolveTarget(r, validById);
                        if (resolved != null && CareEquipmentMergeService.IsActiveUnmerged(resolved))
                        {
                            return resolved.id;
                        }
                    }
                    return r.id;
                }).Distinct().ToArray());
            var firstCareByEquipment = new Dictionary<int, int>();
            foreach (var row in rows)
            {
                HashSet<int> matchEquipIds = equipmentIdsByTarget.TryGetValue(row.id, out HashSet<int>? set)
                    ? set
                    : new HashSet<int> { row.id };
                var key = ((row.equipment ?? "").Trim(), (row.brand ?? "").Trim(), (row.scale ?? "").Trim());
                bool uniqueLegacy = key.Item2.Length > 0 && legacyCounts.TryGetValue(key, out int count) && count == 1;
                var first = seasonCares.Where(c => (c.member_equipment_id != null && matchEquipIds.Contains(c.member_equipment_id.Value))
                    || (c.member_equipment_id == null &&
                        ((sourceOwners.TryGetValue(c.id, out var owners) && owners.Length == 1 && owners[0] == row.id)
                        || (!sourceOwners.ContainsKey(c.id) && uniqueLegacy
                            && (c.equipment ?? "").Trim() == key.Item1 && (c.brand ?? "").Trim() == key.Item2
                            && (c.scale ?? "").Trim() == key.Item3))))
                    .OrderBy(c => c.create_date).ThenBy(c => c.id).FirstOrDefault();
                if (first != null) firstCareByEquipment[row.id] = first.id;
            }
            int[] firstCareIds = firstCareByEquipment.Values.Distinct().ToArray();
            var seasonPhotos = firstCareIds.Length == 0 ? new List<CareImage>() : await _db.careImage.AsNoTracking()
                .Include(ci => ci.image).Where(ci => firstCareIds.Contains(ci.care_id) && ci.valid)
                .OrderBy(ci => ci.id).ToListAsync();
            var firstPhotoByCare = seasonPhotos.Where(ci => ci.image != null && !IsRepairStage(ci.title)
                    && !string.IsNullOrWhiteSpace(ci.image.file_path_name) && !IsVideoFile(ci.image.file_path_name))
                .GroupBy(ci => ci.care_id).ToDictionary(g => g.Key, g => g.First().image);
            List<MemberEquipmentView> views = rows.Select(r =>
            {
                HashSet<int> matchEquipIds = equipmentIdsByTarget.TryGetValue(r.id, out HashSet<int>? set)
                    ? set
                    : new HashSet<int> { r.id };
                DateTime? byId = careDates
                    .Where(c => c.member_equipment_id != null && matchEquipIds.Contains(c.member_equipment_id.Value))
                    .Select(c => (DateTime?)c.create_date)
                    .Max();

                DateTime? byLegacyMatch = null;
                if (!string.IsNullOrWhiteSpace(r.brand))
                {
                    string rBrand = r.brand.Trim();
                    string rScale = (r.scale ?? "").Trim();
                    byLegacyMatch = careDates
                        .Where(c => c.member_equipment_id == null
                            && (c.equipment ?? "").Trim() == r.equipment
                            && (c.brand ?? "").Trim() == rBrand
                            && (c.scale ?? "").Trim() == rScale)
                        .Select(c => (DateTime?)c.create_date)
                        .Max();
                }

                DateTime? lastCare = byId != null && byLegacyMatch != null
                    ? (byId > byLegacyMatch ? byId : byLegacyMatch)
                    : (byId ?? byLegacyMatch);

                var view = ToView(r, baseUrl, lastCare);
                if (firstCareByEquipment.TryGetValue(r.id, out int careId) && firstPhotoByCare.TryGetValue(careId, out var image))
                {
                    view.seasonPhotoUrl = UploadPaths.PublicUrl(baseUrl,
                        !string.IsNullOrWhiteSpace(image.thumbUrl) ? image.thumbUrl : image.file_path_name.Trim());
                    view.seasonPhotoFullUrl = UploadPaths.PublicUrl(baseUrl, image.file_path_name.Trim());
                }
                return view;
            })
            .OrderByDescending(v => v.last_care_date ?? v.create_date)
            .ThenByDescending(v => v.id)
            .ToList();

            return views;
        }

        public async Task<MemberEquipmentView> CreateByStaffAsync(
            int memberId, string? equipment, string? brand, string? scale, string? serials, int? imageId,
            int staffId, string scene = "会员装备管理新增", string? memo = null)
        {
            Member? member = await _db.member.AsNoTracking()
                .FirstOrDefaultAsync(m => m.id == memberId && m.valid == 1);
            if (member == null) throw new InvalidOperationException("会员不存在");
            if (member.is_merge == 1 || member.merge_id != null)
                throw new InvalidOperationException("该会员已被合并，请到合并后的会员名下操作");

            string? equipType = NormalizeEquipmentType(equipment);
            if (equipType == null) throw new InvalidOperationException("请选择装备类型（双板或单板）");

            string? normBrand = NormalizeText(brand);
            string? normScale = NormalizeText(scale);
            string? normSerials = NormalizeSerials(serials);
            int? validImageId = await ValidateImageIdAsync(imageId);

            _db.BrandStaffId = staffId;
            DateTime now = DateTime.Now;
            MemberEquipment row = new MemberEquipment
            {
                member_id = memberId,
                equipment = equipType,
                brand = normBrand,
                scale = normScale,
                serials = normSerials,
                image_id = validImageId,
                source_care_id = null,
                valid = 1,
                create_date = now,
                update_date = null
            };

            await _db.memberEquipment.AddAsync(row);
            await _db.SaveChangesAsync();

            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog(
                MemberEquipmentHistoryRules.TABLE_NAME,
                "create",
                row.id,
                scene,
                memberId,
                staffId,
                null,
                SummaryText(row),
                memo));
            await _db.SaveChangesAsync();

            if (validImageId != null)
            {
                row.image = await _db.UploadFile.AsNoTracking().FirstOrDefaultAsync(u => u.id == validImageId.Value);
            }
            return ToView(row, BaseUrl, null);
        }

        public async Task<MemberEquipmentView> UpdateByStaffAsync(
            int id, string? equipment, string? brand, string? scale, string? serials, int? imageId,
            int staffId, string scene = "会员装备管理修改", string? memo = null)
        {
            MemberEquipment? row = await _db.memberEquipment.AsTracking()
                .FirstOrDefaultAsync(e => e.id == id && e.valid == 1);
            if (row == null) throw new InvalidOperationException("未找到该装备或已删除");
            if (CareEquipmentMergeService.IsMerged(row))
                throw new InvalidOperationException("该装备已被合并，请到合并后的装备下修改");

            string? equipType = NormalizeEquipmentType(equipment);
            if (equipType == null) throw new InvalidOperationException("请选择装备类型（双板或单板）");

            string? normBrand = NormalizeText(brand);
            string? normScale = NormalizeText(scale);
            string? normSerials = NormalizeSerials(serials);
            int? validImageId = await ValidateImageIdAsync(imageId);
            normBrand = (await BrandCatalog.LoadAsync(_db)).Canonical(equipType, row.equipment, row.brand, normBrand);
            _db.BrandStaffId = staffId;

            DateTime now = DateTime.Now;
            List<CoreDataModLog> logs = BuildUpdateLogs(
                row, equipType, normBrand, normScale, normSerials, validImageId,
                includeImage: true, staffId: staffId, scene: scene, memo: memo, now: now);

            if (logs.Count > 0)
            {
                row.equipment = equipType;
                row.brand = normBrand;
                row.scale = normScale;
                row.serials = normSerials;
                row.image_id = validImageId;
                row.update_date = now;
                _db.memberEquipment.Entry(row).State = EntityState.Modified;
                await _db.coreDataModLog.AddRangeAsync(logs);
                await _db.SaveChangesAsync();
            }

            if (row.image_id != null)
            {
                row.image = await _db.UploadFile.AsNoTracking().FirstOrDefaultAsync(u => u.id == row.image_id.Value);
            }
            return ToView(row, BaseUrl, null);
        }

        public async Task DeleteByStaffAsync(int id, int staffId, string scene = "会员装备管理删除")
        {
            MemberEquipment? row = await _db.memberEquipment.AsTracking()
                .FirstOrDefaultAsync(e => e.id == id && e.valid == 1);
            if (row == null) throw new InvalidOperationException("未找到该装备或已删除");
            if (CareEquipmentMergeService.IsMerged(row))
                throw new InvalidOperationException("该装备已被合并，不能删除");

            DateTime now = DateTime.Now;
            row.valid = 0;
            row.update_date = now;
            _db.memberEquipment.Entry(row).State = EntityState.Modified;

            CoreDataModLog log = CoreDataModLog.CreateManualLog(
                MemberEquipmentHistoryRules.TABLE_NAME,
                "valid",
                row.id,
                scene,
                row.member_id,
                staffId,
                "1",
                "0",
                SummaryText(row));
            log.create_date = now;
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
        }

        /// <summary>
        /// 会员装备合并（sourceId → targetId）：
        ///   · 源装备置 is_merge = 1、merge_id = target.id（valid 保持 1），在装备列表隐藏；
        ///   · 目标装备保持正常（is_merge = 0、merge_id = null），自身信息不改动；
        ///   · 不改写任何历史 care.member_equipment_id（保留原装备 ID），历史订单读取时再叠加目标装备信息。
        /// </summary>
        public async Task<MemberEquipmentView> MergeByStaffAsync(
            int sourceId, int targetId, int staffId, string scene = "会员装备合并")
        {
            if (sourceId <= 0 || targetId <= 0)
            {
                throw new InvalidOperationException("参数为空");
            }
            if (sourceId == targetId)
            {
                throw new InvalidOperationException("不能合并到自己");
            }

            MemberEquipment? source = await _db.memberEquipment.AsTracking()
                .FirstOrDefaultAsync(e => e.id == sourceId && e.valid == 1);
            MemberEquipment? target = await _db.memberEquipment.AsTracking()
                .FirstOrDefaultAsync(e => e.id == targetId && e.valid == 1);
            if (source == null || target == null)
            {
                throw new InvalidOperationException("未找到该装备或已删除");
            }
            if (source.member_id != target.member_id)
            {
                throw new InvalidOperationException("只能合并同一会员名下的装备");
            }
            if (CareEquipmentMergeService.IsMerged(source))
            {
                throw new InvalidOperationException("源装备已被合并");
            }
            if (CareEquipmentMergeService.IsMerged(target))
            {
                throw new InvalidOperationException("目标装备已被合并，不能作为合并目标");
            }

            DateTime now = DateTime.Now;
            string sourceSummary = SummaryText(source);
            string targetSummary = SummaryText(target);

            source.is_merge = 1;
            source.merge_id = target.id;
            source.update_date = now;
            _db.memberEquipment.Entry(source).State = EntityState.Modified;

            CoreDataModLog sourceLog = CoreDataModLog.CreateManualLog(
                MemberEquipmentHistoryRules.TABLE_NAME,
                "merge_id",
                source.id,
                scene,
                source.member_id,
                staffId,
                null,
                target.id.ToString(),
                sourceSummary + " → " + targetSummary);
            sourceLog.create_date = now;

            CoreDataModLog targetLog = CoreDataModLog.CreateManualLog(
                MemberEquipmentHistoryRules.TABLE_NAME,
                "merge_from",
                target.id,
                scene,
                target.member_id,
                staffId,
                source.id.ToString(),
                sourceSummary,
                "合并自装备 #" + source.id);
            targetLog.create_date = now;

            await _db.coreDataModLog.AddRangeAsync(sourceLog, targetLog);
            await _db.SaveChangesAsync();

            if (target.image_id != null)
            {
                target.image = await _db.UploadFile.AsNoTracking().FirstOrDefaultAsync(u => u.id == target.image_id.Value);
            }
            return ToView(target, BaseUrl, null);
        }

        public async Task<List<MemberEquipmentHistoryItem>> GetHistoryAsync(int id)
        {
            bool exists = await _db.memberEquipment.AsNoTracking().AnyAsync(e => e.id == id);
            if (!exists) throw new InvalidOperationException("未找到该装备");

            List<CoreDataModLog> logs = await _db.coreDataModLog.AsNoTracking()
                .Include(l => l.staff)
                .Where(l => l.key_value == id && l.table_name == MemberEquipmentHistoryRules.TABLE_NAME)
                .ToListAsync();

            HashSet<int> imageIds = new HashSet<int>();
            foreach (CoreDataModLog log in logs.Where(l => l.field_name == "image_id"))
            {
                if (int.TryParse((log.prev_value ?? "").Trim(), out int pId) && pId > 0) imageIds.Add(pId);
                if (int.TryParse((log.current_value ?? "").Trim(), out int cId) && cId > 0) imageIds.Add(cId);
            }

            Dictionary<int, string> photoUrlById = new Dictionary<int, string>();
            if (imageIds.Count > 0)
            {
                string baseUrl = BaseUrl;
                var files = await _db.UploadFile.AsNoTracking()
                    .Where(u => imageIds.Contains(u.id))
                    .ToListAsync();
                foreach (UploadFile f in files)
                {
                    string rel = !string.IsNullOrWhiteSpace(f.thumbUrl) ? f.thumbUrl : (f.file_path_name ?? "");
                    if (!string.IsNullOrWhiteSpace(rel))
                    {
                        photoUrlById[f.id] = UploadPaths.PublicUrl(baseUrl, rel);
                    }
                }
            }

            return MemberEquipmentHistoryRules.Build(logs, photoUrlById);
        }

        /// <summary>
        /// 养护下单（PlaceCareOrder / CareCardSale.Submit / 散客后绑会员 EffectCareOrder）同步会员装备列表：
        ///   · care.member_equipment_id &gt; 0：关联已有装备；若品牌/长度/序列号/类型发生变更，更新该装备并写逐字段审计历史（不覆盖首次照片）；
        ///   · care.member_equipment_id == -1（新版开单明确录入新装备）：取本次开单首张普通装备照片新建装备并回填 care.member_equipment_id；
        ///   · care.member_equipment_id == null（旧版小程序兼容或散客后绑会员）：若该会员已有同类型+同品牌+同长度装备则直接关联，否则新建并关联。
        /// </summary>
        public async Task SyncOrderEquipmentsAsync(
            Models.Order? order, IList<Care>? cares, int? staffId, string scenePrefix = "养护开单")
        {
            if (order == null || order.member_id == null || cares == null || cares.Count == 0)
            {
                return;
            }

            int memberId = order.member_id.Value;
            List<Care> activeCares = cares.Where(c => c != null && !c.is_cancel).ToList();
            if (activeCares.Count == 0) return;

            List<int> careIds = activeCares.Where(c => c.id > 0).Select(c => c.id).ToList();
            Dictionary<int, int?> firstPhotoByCareId = await LoadFirstEquipmentPhotoIdsAsync(careIds);

            string orderMemo = !string.IsNullOrWhiteSpace(order.code)
                ? ("关联养护单 " + order.code.Trim())
                : (order.id > 0 ? ("关联养护单 #" + order.id) : null) ?? "";
            string? memoOrNull = orderMemo == "" ? null : orderMemo;

            foreach (Care care in activeCares)
            {
                string? equipType = NormalizeEquipmentType(care.equipment);
                if (equipType == null) continue;

                string? normBrand = NormalizeText(care.brand);
                string? normScale = NormalizeText(care.scale);
                string? normSerials = NormalizeSerials(care.serials);
                int? firstPhotoId = ResolveFirstPhotoId(care, firstPhotoByCareId);

                int? refId = care.member_equipment_id;
                if (refId != null && refId > 0)
                {
                    MemberEquipment? existing = await _db.memberEquipment.AsTracking()
                        .FirstOrDefaultAsync(e => e.id == refId.Value && e.member_id == memberId && e.valid == 1);

                    if (existing != null && CareEquipmentMergeService.IsMerged(existing))
                    {
                        MemberEquipment? resolved = await CareEquipmentMergeService.ResolveMergedTargetAsync(_db, existing.id);
                        existing = resolved != null && resolved.member_id == memberId && CareEquipmentMergeService.IsActiveUnmerged(resolved)
                            ? await _db.memberEquipment.AsTracking()
                                .FirstOrDefaultAsync(e => e.id == resolved.id && e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null)
                            : null;
                        if (existing != null)
                        {
                            await UpdateCareEquipmentLinkAsync(care, existing.id);
                        }
                    }

                    if (existing != null)
                    {
                        await ApplyEquipmentUpdateAsync(existing, equipType, normBrand, normScale, normSerials,
                            staffId, scenePrefix + "修改装备", memoOrNull);
                        continue;
                    }
                    // 原选装备已被删除或不属于当前会员（如中途换了会员残留）：降级按新装备入库
                }
                else if (refId == null && normBrand != null)
                {
                    // 旧版客户端未传 member_equipment_id（或散客单付款后绑定会员）：同类型+品牌+长度已有记录则直接关联，避免重复建档
                    // 品牌可能只存了编号，不能在库里按文字比：库里按会员、类型取候选，品牌按是不是同一个在内存里认
                    string scaleKey = (normScale ?? "").TrimEnd(' ');
                    List<MemberEquipment> sameType = await _db.memberEquipment.AsNoTracking()
                        .Where(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null && e.equipment == equipType)
                        .OrderByDescending(e => e.id)
                        .ToListAsync();
                    BrandCatalog brands = await BrandCatalog.LoadAsync(_db);
                    // 长度照旧按生产库的比法：不分大小写、不计末尾空格
                    MemberEquipment? matched = sameType.FirstOrDefault(e => brands.SameBrand(equipType, e.brand, normBrand)
                        && string.Equals((e.scale ?? "").TrimEnd(' '), scaleKey, StringComparison.OrdinalIgnoreCase));

                    if (matched != null)
                    {
                        await UpdateCareEquipmentLinkAsync(care, matched.id);
                        continue;
                    }
                }

                // 新建装备（首次开单时的照片作为装备照片）
                await CreateAndLinkEquipmentAsync(
                    memberId, care, equipType, normBrand, normScale, normSerials,
                    ResolveFirstPhotoId(care, firstPhotoByCareId),
                    staffId, scenePrefix + "新增装备", memoOrNull);
            }
        }

        /// <summary>
        /// 订单上原来填了的装备信息（类型、品牌、长度、序列号），这次保存一项都没改、没清掉。
        /// 没填 = 空、只有分隔竖线、「无」。
        /// </summary>
        public static bool KeepsFilledEquipmentInfo(Care before, Care after)
        {
            static bool Keeps(string? was, string? now) => was == null || was == "无" || was == now;
            return Keeps(NormalizeEquipmentType(before.equipment), NormalizeEquipmentType(after.equipment))
                && Keeps(NormalizeText(before.brand), NormalizeText(after.brand))
                && Keeps(NormalizeText(before.scale), NormalizeText(after.scale))
                && Keeps(NormalizeSerials(before.serials), NormalizeSerials(after.serials));
        }

        /// <summary>
        /// 养护订单详情页修改装备信息（仅类型、品牌、长度、序列号）时同步顾客装备列表：
        ///   · 只改备注/鞋长/雪包雪杖等订单信息时不动装备列表；
        ///   · 已关联有效档案，但订单上的类型+品牌+长度和它对不上、列表里另有一条三项都一样（例如开单时选错了板，后来改过来）：
        ///     把关联换到那一条，原档案不动；这次填了序列号才记到那一条上（用户 2026-11-29，认哪一条和查看时的标注同一口径）；
        ///   · 其余已关联有效档案的情况：仅把本次修改的装备字段同步过去（同时顺手补填档案里原本为空的字段），避免旧单未改字段覆盖新档案；
        ///   · 尚未关联、或原关联档案已在列表删除：按开单规则自动匹配同类型+品牌+长度的有效档案或新建档案并关联。
        /// </summary>
        public async Task SyncCareDetailEditAsync(Care? oriCare, Care? care, int? staffId)
        {
            if (oriCare == null || care == null || care.is_cancel)
            {
                return;
            }

            string? oriEquip = NormalizeEquipmentType(oriCare.equipment);
            string? newEquip = NormalizeEquipmentType(care.equipment);
            string? oriBrand = NormalizeText(oriCare.brand);
            string? newBrand = NormalizeText(care.brand);
            string? oriScale = NormalizeText(oriCare.scale);
            string? newScale = NormalizeText(care.scale);
            string? oriSerials = NormalizeSerials(oriCare.serials);
            string? newSerials = NormalizeSerials(care.serials);

            bool equipChanged = !string.Equals(oriEquip, newEquip, StringComparison.Ordinal);
            bool brandChanged = !string.Equals(oriBrand, newBrand, StringComparison.Ordinal);
            bool scaleChanged = !string.Equals(oriScale, newScale, StringComparison.Ordinal);
            bool serialsChanged = !string.Equals(oriSerials, newSerials, StringComparison.Ordinal);

            if (!equipChanged && !brandChanged && !scaleChanged && !serialsChanged)
            {
                return;
            }
            if (newEquip == null)
            {
                return;
            }

            int? orderId = care.order_id ?? oriCare.order_id;
            if (orderId == null || orderId <= 0)
            {
                return;
            }

            Models.Order? order = await _db.order.AsNoTracking()
                .FirstOrDefaultAsync(o => o.id == orderId.Value && o.valid == 1);
            if (order == null || order.type != "养护" || order.member_id == null)
            {
                return;
            }

            int memberId = order.member_id.Value;
            // 订单上的品牌这次没改、存完还是没有编号（认不出）：下面往装备列表照抄这段文字时不替店员建品牌
            string? carriedUnknownBrand = !brandChanged && care.brand_id == null ? newBrand : null;
            string orderMemo = !string.IsNullOrWhiteSpace(order.code)
                ? ("关联养护单 " + order.code.Trim())
                : ("关联养护单 #" + order.id);

            int? refId = care.member_equipment_id;
            if (refId != null && refId > 0)
            {
                MemberEquipment? existing = await _db.memberEquipment.AsTracking()
                    .FirstOrDefaultAsync(e => e.id == refId.Value && e.member_id == memberId && e.valid == 1);
                if (existing != null && CareEquipmentMergeService.IsMerged(existing))
                {
                    MemberEquipment? resolved = await CareEquipmentMergeService.ResolveMergedTargetAsync(_db, existing.id);
                    if (resolved != null && resolved.member_id == memberId && CareEquipmentMergeService.IsActiveUnmerged(resolved))
                    {
                        MemberEquipment? trackedTarget = await _db.memberEquipment.AsTracking()
                            .FirstOrDefaultAsync(e => e.id == resolved.id && e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null);
                        if (trackedTarget != null)
                        {
                            // 仅同步改动到目标装备档案，不改写历史 care.member_equipment_id
                            string targetEquip = equipChanged ? newEquip : (NormalizeEquipmentType(trackedTarget.equipment) ?? newEquip);
                            string? targetBrand = brandChanged ? newBrand : (NormalizeText(trackedTarget.brand) ?? newBrand);
                            string? targetScale = scaleChanged ? newScale : (NormalizeText(trackedTarget.scale) ?? newScale);
                            string? targetSerials = serialsChanged ? newSerials : (NormalizeSerials(trackedTarget.serials) ?? newSerials);
                            trackedTarget.carriedUnknownBrand = carriedUnknownBrand;
                            await ApplyEquipmentUpdateAsync(trackedTarget, targetEquip, targetBrand, targetScale, targetSerials,
                                staffId, "养护订单详情修改装备", orderMemo);
                            return;
                        }
                    }
                    existing = null;
                }
                if (existing != null)
                {
                    List<MemberEquipment> records = await _db.memberEquipment.AsTracking()
                        .Where(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null)
                        .ToListAsync();
                    MemberEquipment counterpart = CareEquipmentDiffRules.Counterpart(care, existing, records);
                    if (counterpart.id != existing.id)
                    {
                        await UpdateCareEquipmentLinkAsync(care, counterpart.id);
                        await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("care", "member_equipment_id", care.id,
                            "养护订单详情修改装备", memberId, staffId, existing.id.ToString(), counterpart.id.ToString(), orderMemo));
                        await _db.SaveChangesAsync();
                        // 只带过去这次填的序列号：原来那件的序列号不拿来填它，订单上清空了也不清掉它自己的
                        if (serialsChanged && newSerials != null)
                        {
                            await ApplyEquipmentUpdateAsync(counterpart,
                                NormalizeEquipmentType(counterpart.equipment) ?? newEquip,
                                NormalizeText(counterpart.brand), NormalizeText(counterpart.scale), newSerials,
                                staffId, "养护订单详情修改装备", orderMemo);
                        }
                        return;
                    }
                    string targetEquip = equipChanged ? newEquip : (NormalizeEquipmentType(existing.equipment) ?? newEquip);
                    string? targetBrand = brandChanged ? newBrand : (NormalizeText(existing.brand) ?? newBrand);
                    string? targetScale = scaleChanged ? newScale : (NormalizeText(existing.scale) ?? newScale);
                    string? targetSerials = serialsChanged ? newSerials : (NormalizeSerials(existing.serials) ?? newSerials);
                    existing.carriedUnknownBrand = carriedUnknownBrand;
                    await ApplyEquipmentUpdateAsync(existing, targetEquip, targetBrand, targetScale, targetSerials,
                        staffId, "养护订单详情修改装备", orderMemo);
                    return;
                }
            }

            // 未关联或原关联档案已删除：按开单规则匹配同类型+品牌+长度有效档案或新建并关联
            if (newBrand != null)
            {
                List<MemberEquipment> candidates = await _db.memberEquipment.AsTracking()
                    .Where(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null && e.equipment == newEquip)
                    .OrderByDescending(e => e.id)
                    .ToListAsync();
                string scaleKey = newScale ?? "";
                BrandCatalog brands = await BrandCatalog.LoadAsync(_db);
                MemberEquipment? matched = candidates.FirstOrDefault(e =>
                    brands.SameBrand(newEquip, e.brand, newBrand)
                    && string.Equals(NormalizeText(e.scale) ?? "", scaleKey, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    await UpdateCareEquipmentLinkAsync(care, matched.id);
                    string? targetSerials = serialsChanged ? newSerials : (NormalizeSerials(matched.serials) ?? newSerials);
                    await ApplyEquipmentUpdateAsync(
                        matched,
                        newEquip,
                        NormalizeText(matched.brand) ?? newBrand,
                        NormalizeText(matched.scale) ?? newScale,
                        targetSerials,
                        staffId,
                        "养护订单详情修改装备",
                        orderMemo);
                    return;
                }
            }

            Dictionary<int, int?> firstPhotoByCareId = care.id > 0
                ? await LoadFirstEquipmentPhotoIdsAsync(new List<int> { care.id })
                : new Dictionary<int, int?>();
            await CreateAndLinkEquipmentAsync(
                memberId, care, newEquip, newBrand, newScale, newSerials,
                ResolveFirstPhotoId(care, firstPhotoByCareId),
                staffId, "养护订单详情新增装备", orderMemo, carriedUnknownBrand);
        }

        /// <summary>
        /// 已合并装备的养护订单详情页编辑时，保持原 care 表与 member_equipment_id 不动，
        /// 仅把发生实质变更的装备字段同步更新到合并后的目标装备档案。
        /// </summary>
        public async Task SyncMergedCareDetailEditAsync(
            Care oriCare,
            MemberEquipment targetSnapshot,
            string? postedEquip,
            string? postedBrand,
            string? postedScale,
            string? postedSerials,
            int? staffId)
        {
            if (oriCare == null || oriCare.is_cancel || targetSnapshot == null)
            {
                return;
            }

            MemberEquipment? trackedTarget = await _db.memberEquipment.AsTracking()
                .FirstOrDefaultAsync(e => e.id == targetSnapshot.id && e.valid == 1 && e.is_merge == 0 && e.merge_id == null);
            if (trackedTarget == null)
            {
                return;
            }

            string targetEquip = NormalizeEquipmentType(postedEquip)
                ?? NormalizeEquipmentType(trackedTarget.equipment)
                ?? NormalizeEquipmentType(oriCare.equipment)
                ?? "";
            if (targetEquip == "")
            {
                return;
            }

            string? normPostedBrand = NormalizeText(postedBrand);
            string? normTargetBrand = NormalizeText(targetSnapshot.brand);
            string canonicalBrand = (await BrandCatalog.LoadAsync(_db))
                .Canonical(targetEquip, targetSnapshot.equipment, normTargetBrand, normPostedBrand) ?? "";
            string? resolvedBrand = canonicalBrand == "" ? null : canonicalBrand;
            bool brandUnchanged = string.Equals(normTargetBrand, resolvedBrand, StringComparison.Ordinal);
            if (brandUnchanged && trackedTarget.brand_id == null)
            {
                trackedTarget.carriedUnknownBrand = resolvedBrand;
            }

            string? normPostedScale = NormalizeText(postedScale);
            string? normPostedSerials = NormalizeSerials(postedSerials);
            string orderMemo = oriCare.order_id != null && oriCare.order_id.Value > 0
                ? ("关联养护单 #" + oriCare.order_id.Value)
                : "养护订单详情修改装备";
            if (oriCare.order_id != null && oriCare.order_id.Value > 0)
            {
                string? orderCode = await _db.order.AsNoTracking()
                    .Where(o => o.id == oriCare.order_id.Value)
                    .Select(o => o.code)
                    .FirstOrDefaultAsync();
                if (!string.IsNullOrWhiteSpace(orderCode))
                {
                    orderMemo = "关联养护单 " + orderCode.Trim();
                }
            }

            await ApplyEquipmentUpdateAsync(
                trackedTarget,
                targetEquip,
                resolvedBrand,
                normPostedScale,
                normPostedSerials,
                staffId,
                "养护订单详情修改装备",
                orderMemo);
        }

        private async Task ApplyEquipmentUpdateAsync(
            MemberEquipment target,
            string equipType,
            string? normBrand,
            string? normScale,
            string? normSerials,
            int? staffId,
            string scene,
            string? memo)
        {
            // 同一个品牌换种写法不算改（以档案现在显示的名字为原值）
            normBrand = (await BrandCatalog.LoadAsync(_db)).Canonical(equipType, target.equipment, target.brand, normBrand);
            DateTime now = DateTime.Now;
            List<CoreDataModLog> logs = BuildUpdateLogs(
                target, equipType, normBrand, normScale, normSerials, target.image_id,
                includeImage: false, staffId: staffId, scene: scene, memo: memo, now: now);
            if (logs.Count == 0)
            {
                return;
            }
            target.equipment = equipType;
            target.brand = normBrand;
            target.scale = normScale;
            target.serials = normSerials;
            target.update_date = now;
            _db.memberEquipment.Entry(target).State = EntityState.Modified;
            await _db.coreDataModLog.AddRangeAsync(logs);
            await _db.SaveChangesAsync();
        }

        private async Task CreateAndLinkEquipmentAsync(
            int memberId,
            Care care,
            string equipType,
            string? normBrand,
            string? normScale,
            string? normSerials,
            int? firstPhotoId,
            int? staffId,
            string scene,
            string? memo,
            string? carriedUnknownBrand = null)
        {
            DateTime createdNow = DateTime.Now;
            MemberEquipment created = new MemberEquipment
            {
                carriedUnknownBrand = carriedUnknownBrand,
                member_id = memberId,
                equipment = equipType,
                brand = normBrand,
                scale = normScale,
                serials = normSerials,
                image_id = firstPhotoId,
                source_care_id = care.id > 0 ? care.id : null,
                valid = 1,
                create_date = createdNow,
                update_date = null
            };
            await _db.memberEquipment.AddAsync(created);
            await _db.SaveChangesAsync();

            CoreDataModLog createLog = CoreDataModLog.CreateManualLog(
                MemberEquipmentHistoryRules.TABLE_NAME,
                "create",
                created.id,
                scene,
                memberId,
                staffId,
                null,
                SummaryText(created),
                memo);
            createLog.create_date = createdNow;
            await _db.coreDataModLog.AddAsync(createLog);
            await _db.SaveChangesAsync();

            await UpdateCareEquipmentLinkAsync(care, created.id);
        }

        private async Task UpdateCareEquipmentLinkAsync(Care care, int equipmentId)
        {
            care.member_equipment_id = equipmentId;
            if (care.id <= 0) return;

            Care? tracked = _db.care.Local.FirstOrDefault(c => c.id == care.id);
            if (tracked != null)
            {
                tracked.member_equipment_id = equipmentId;
                if (_db.Entry(tracked).State == EntityState.Unchanged)
                {
                    _db.Entry(tracked).State = EntityState.Modified;
                }
                await _db.SaveChangesAsync();
                return;
            }

            Care? dbCare = await _db.care.AsTracking().FirstOrDefaultAsync(c => c.id == care.id);
            if (dbCare != null)
            {
                dbCare.member_equipment_id = equipmentId;
                _db.care.Entry(dbCare).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                _db.Entry(dbCare).State = EntityState.Detached;
            }
        }

        private async Task<Dictionary<int, int?>> LoadFirstEquipmentPhotoIdsAsync(List<int> careIds)
        {
            Dictionary<int, int?> result = new Dictionary<int, int?>();
            if (careIds.Count == 0) return result;

            var images = await _db.careImage.AsNoTracking()
                .Include(ci => ci.image)
                .Where(ci => careIds.Contains(ci.care_id) && ci.valid)
                .OrderBy(ci => ci.id)
                .ToListAsync();

            foreach (var group in images.GroupBy(ci => ci.care_id))
            {
                var hit = group.FirstOrDefault(ci =>
                    ci.image_id > 0
                    && !IsRepairStage(ci.title)
                    && (ci.image == null || (!string.IsNullOrWhiteSpace(ci.image.file_path_name) && !IsVideoFile(ci.image.file_path_name))));
                result[group.Key] = hit?.image_id;
            }
            return result;
        }

        private static int? ResolveFirstPhotoId(Care care, Dictionary<int, int?> firstPhotoByCareId)
        {
            if (care.id > 0 && firstPhotoByCareId.TryGetValue(care.id, out int? dbPhotoId) && dbPhotoId != null)
            {
                return dbPhotoId;
            }
            if (care.careImages != null)
            {
                var memHit = care.careImages.FirstOrDefault(ci =>
                    ci != null && ci.valid && ci.image_id > 0 && !IsRepairStage(ci.title)
                    && (ci.image == null || !IsVideoFile(ci.image.file_path_name)));
                if (memHit != null) return memHit.image_id;
            }
            return null;
        }

        private async Task<int?> ValidateImageIdAsync(int? imageId)
        {
            if (imageId == null || imageId <= 0) return null;
            bool exists = await _db.UploadFile.AsNoTracking().AnyAsync(u => u.id == imageId.Value);
            if (!exists) throw new InvalidOperationException("所选照片不存在，请重新上传");
            return imageId.Value;
        }

        private static List<CoreDataModLog> BuildUpdateLogs(
            MemberEquipment current,
            string newEquipment,
            string? newBrand,
            string? newScale,
            string? newSerials,
            int? newImageId,
            bool includeImage,
            int? staffId,
            string scene,
            string? memo,
            DateTime now)
        {
            List<CoreDataModLog> logs = new List<CoreDataModLog>();

            void CheckField(string field, string? prev, string? next)
            {
                string p = prev ?? "";
                string n = next ?? "";
                if (p == n) return;
                CoreDataModLog log = CoreDataModLog.CreateManualLog(
                    MemberEquipmentHistoryRules.TABLE_NAME,
                    field,
                    current.id,
                    scene,
                    current.member_id,
                    staffId,
                    prev,
                    next,
                    memo);
                log.create_date = now;
                logs.Add(log);
            }

            CheckField("equipment", NormalizeEquipmentType(current.equipment) ?? current.equipment.Trim(), newEquipment);
            CheckField("brand", NormalizeText(current.brand), newBrand);
            CheckField("scale", NormalizeText(current.scale), newScale);
            CheckField("serials", NormalizeSerials(current.serials), newSerials);
            if (includeImage)
            {
                CheckField("image_id", current.image_id?.ToString(), newImageId?.ToString());
            }

            return logs;
        }

        private static MemberEquipmentView ToView(MemberEquipment e, string baseUrl, DateTime? lastCareDate)
        {
            string? photoUrl = null;
            string? photoFullUrl = null;
            if (e.image != null && !string.IsNullOrWhiteSpace(e.image.file_path_name))
            {
                string thumbRel = !string.IsNullOrWhiteSpace(e.image.thumbUrl) ? e.image.thumbUrl : e.image.file_path_name.Trim();
                photoUrl = UploadPaths.PublicUrl(baseUrl, thumbRel);
                photoFullUrl = UploadPaths.PublicUrl(baseUrl, e.image.file_path_name.Trim());
            }

            return new MemberEquipmentView
            {
                id = e.id,
                member_id = e.member_id,
                equipment = e.equipment,
                brand = e.brand,
                brand_id = e.brand_id,
                scale = e.scale,
                serials = e.serials,
                image_id = e.image_id,
                photoUrl = photoUrl,
                photoFullUrl = photoFullUrl,
                last_care_date = lastCareDate,
                create_date = e.create_date,
                update_date = e.update_date
            };
        }
    }
}
