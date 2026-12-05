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
    /// 员工查看养护订单时，给和顾客装备列表对不上的装备填上差异（只读，比较口径见 Helpers/CareEquipmentDiffRules）。
    /// 装备要带着 member_equipment_id，且这条档案还有效、属于订单会员，否则什么都不填，
    /// 不按品牌、长度另找一件来比（用户 2026-11-28）。
    /// 关联的那条类型、品牌、长度对不上，而列表里另有一条三项都一样时，改和那一条比（用户 2026-11-29），
    /// 见 CareEquipmentDiffRules.Counterpart。
    /// </summary>
    public static class CareEquipmentDiffService
    {
        public static async Task FillAsync(ApplicationDBContext db, SnowmeetApi.Models.Order order)
        {
            if (order.member_id == null || order.cares == null)
            {
                return;
            }
            try
            {
                // 源装备已合并时，先替换为目标装备展示信息（保持原 care.member_equipment_id 不变），再与未合并有效装备比对。
                await CareEquipmentMergeService.ApplyAsync(db, order.cares);

                List<Care> linked = order.cares.Where(c => !c.is_cancel && c.member_equipment_id > 0).ToList();
                if (linked.Count == 0)
                {
                    return;
                }
                int memberId = order.member_id.Value;
                List<MemberEquipment> records = await db.memberEquipment.AsNoTracking()
                    .Where(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null)
                    .ToListAsync();
                foreach (Care care in linked)
                {
                    if (care.mergedEquipment != null)
                    {
                        care.equipmentDiffs = null;
                        continue;
                    }
                    MemberEquipment? record = records.FirstOrDefault(e => e.id == care.member_equipment_id);
                    if (record != null)
                    {
                        MemberEquipment counterpart = CareEquipmentDiffRules.Counterpart(care, record, records);
                        List<CareEquipmentDiff> diffs = CareEquipmentDiffRules.Compare(care, counterpart);
                        care.equipmentDiffs = diffs.Count > 0 ? diffs : null;
                    }
                }
            }
            catch (Exception ex)
            {
                // 标注只是提示，读不到装备列表不能让订单打不开
                Console.WriteLine("养护订单装备比对失败 order=" + order.id + "：" + ex.Message);
            }
        }
    }
}
