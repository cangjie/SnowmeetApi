using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services
{
    /// <summary>
    /// 会员装备合并的只读解析与订单展示叠加服务：
    ///   · 源装备 is_merge = 1、merge_id = 目标装备 id（valid 保持 1），列表不显示；
    ///   · 目标装备正常，不设置合并标志；
    ///   · 历史养护订单不改数据库里的 care.member_equipment_id（仍保留原装备 id），
    ///     仅在读取订单展示时叠加目标装备信息，并填充 care.mergedEquipment 提示曾合并。
    /// </summary>
    public static class CareEquipmentMergeService
    {
        public static bool IsMerged(MemberEquipment? e)
            => e != null && (e.is_merge == 1 || e.merge_id != null);

        public static bool IsActiveUnmerged(MemberEquipment? e)
            => e != null && e.valid == 1 && e.is_merge == 0 && e.merge_id == null;

        public static string BuildSummary(string? equipment, string? brand, string? scale, string? serials)
        {
            List<string> parts = new List<string>();
            string equip = (equipment ?? "").Trim();
            if (equip.Length > 0) parts.Add(equip);
            string b = (brand ?? "").Trim();
            if (b.Length > 0) parts.Add(b);
            string sc = (scale ?? "").Trim();
            if (sc.Length > 0) parts.Add(sc + "cm");
            string sn = (serials ?? "").Trim();
            if (sn.Length > 0 && sn != "|") parts.Add("序列号 " + sn);
            return parts.Count > 0 ? string.Join(" · ", parts) : "装备";
        }

        /// <summary>
        /// 沿着 merge_id 链路解析最终未合并的目标装备（含环路保护）。
        /// 若 start 本身未合并，或链路中断 / 成环 / 落回自身，则返回 null。
        /// </summary>
        public static MemberEquipment? ResolveTarget(MemberEquipment? start, IReadOnlyDictionary<int, MemberEquipment> map)
        {
            if (start == null || !IsMerged(start) || start.merge_id == null)
            {
                return null;
            }
            HashSet<int> visited = new HashSet<int> { start.id };
            int? nextId = start.merge_id;
            MemberEquipment? current = null;
            while (nextId != null && nextId.Value > 0 && visited.Add(nextId.Value))
            {
                if (!map.TryGetValue(nextId.Value, out MemberEquipment? next))
                {
                    return null;
                }
                current = next;
                if (!IsMerged(next) || next.merge_id == null)
                {
                    return next.id != start.id ? next : null;
                }
                nextId = next.merge_id;
            }
            return null;
        }

        /// <summary>
        /// 单条异步解析某个 member_equipment_id 合并后的最终目标装备；未合并时返回 null。
        /// 查询全实体（不投影），由 BrandNameFillInterceptor 自动填入当前品牌名。
        /// </summary>
        public static async Task<MemberEquipment?> ResolveMergedTargetAsync(ApplicationDBContext db, int? memberEquipmentId)
        {
            if (memberEquipmentId == null || memberEquipmentId.Value <= 0)
            {
                return null;
            }
            MemberEquipment? start = await db.memberEquipment.AsNoTracking()
                .FirstOrDefaultAsync(e => e.id == memberEquipmentId.Value && e.valid == 1);
            if (start == null || !IsMerged(start) || start.merge_id == null)
            {
                return null;
            }

            Dictionary<int, MemberEquipment> map = new Dictionary<int, MemberEquipment> { [start.id] = start };
            HashSet<int> visited = new HashSet<int> { start.id };
            int? nextId = start.merge_id;
            while (nextId != null && nextId.Value > 0 && visited.Add(nextId.Value))
            {
                MemberEquipment? next = await db.memberEquipment.AsNoTracking()
                    .FirstOrDefaultAsync(e => e.id == nextId.Value && e.valid == 1);
                if (next == null)
                {
                    return null;
                }
                map[next.id] = next;
                if (!IsMerged(next) || next.merge_id == null)
                {
                    return next.id != start.id ? next : null;
                }
                nextId = next.merge_id;
            }
            return null;
        }

        /// <summary>
        /// 批量给订单里的 cares 叠加合并后装备展示信息（只在内存修改展示字段，不修改数据库与 member_equipment_id）。
        /// </summary>
        public static async Task ApplyAsync(ApplicationDBContext db, IEnumerable<Care>? cares)
        {
            if (cares == null)
            {
                return;
            }
            List<Care> list = cares.Where(c => c != null && c.member_equipment_id != null && c.member_equipment_id > 0).ToList();
            if (list.Count == 0)
            {
                return;
            }

            try
            {
                List<int> initialIds = list.Select(c => c.member_equipment_id!.Value).Distinct().ToList();
                List<MemberEquipment> initialRows = await db.memberEquipment.AsNoTracking()
                    .Where(e => initialIds.Contains(e.id) && e.valid == 1)
                    .ToListAsync();
                if (initialRows.Count == 0 || !initialRows.Any(IsMerged))
                {
                    return;
                }

                Dictionary<int, MemberEquipment> map = initialRows.ToDictionary(e => e.id);
                HashSet<int> fetched = new HashSet<int>(map.Keys);
                while (true)
                {
                    List<int> missingTargetIds = map.Values
                        .Where(e => IsMerged(e) && e.merge_id != null && e.merge_id.Value > 0 && !fetched.Contains(e.merge_id.Value))
                        .Select(e => e.merge_id!.Value)
                        .Distinct()
                        .ToList();
                    if (missingTargetIds.Count == 0)
                    {
                        break;
                    }
                    foreach (int id in missingTargetIds)
                    {
                        fetched.Add(id);
                    }
                    List<MemberEquipment> nextRows = await db.memberEquipment.AsNoTracking()
                        .Where(e => missingTargetIds.Contains(e.id) && e.valid == 1)
                        .ToListAsync();
                    foreach (MemberEquipment row in nextRows)
                    {
                        map[row.id] = row;
                    }
                }

                foreach (Care care in list)
                {
                    int equipId = care.member_equipment_id!.Value;
                    if (!map.TryGetValue(equipId, out MemberEquipment? source) || !IsMerged(source))
                    {
                        continue;
                    }
                    MemberEquipment? target = ResolveTarget(source, map);
                    if (target == null || target.id == source.id)
                    {
                        continue;
                    }

                    // 防止同一请求内重复叠加导致 sourceSummary 被目标字段覆盖
                    if (care.mergedEquipment == null)
                    {
                        care.mergedEquipment = new CareEquipmentMergeInfo
                        {
                            sourceEquipmentId = source.id,
                            targetEquipmentId = target.id,
                            sourceEquipment = care.equipment,
                            sourceBrand = care.brand,
                            sourceScale = care.scale,
                            sourceSerials = care.serials,
                            targetEquipment = target.equipment,
                            targetBrand = target.brand,
                            targetScale = target.scale,
                            targetSerials = target.serials,
                            sourceSummary = BuildSummary(care.equipment, care.brand, care.scale, care.serials),
                            targetSummary = MemberEquipmentService.SummaryText(target)
                        };
                    }

                    // 展示目标装备信息，同时保留 care.member_equipment_id 为原装备 id
                    care.equipment = target.equipment;
                    care.brand = target.brand;
                    care.brand_id = target.brand_id;
                    care.scale = target.scale;
                    care.serials = target.serials;
                }
            }
            catch (Exception ex)
            {
                // 只做展示叠加，读不到装备不能让订单打不开
                Console.WriteLine("养护订单合并装备叠加失败：" + ex.Message);
            }
        }
    }
}
