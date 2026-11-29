using System;
using System.Collections.Generic;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    /// <summary>订单里的一项装备信息和顾客装备列表里对应那件不一样。</summary>
    public sealed class CareEquipmentDiff
    {
        /// <summary>equipment / brand / scale / serials</summary>
        public string field { get; set; } = "";
        public string orderValue { get; set; } = "";
        /// <summary>装备列表里没填时为 null。</summary>
        public string? listValue { get; set; }
    }

    /// <summary>
    /// 养护订单装备和顾客装备列表的比较口径（用户 2026-11-28，查看订单时只做标注）：
    ///   · 订单里没填的项（空、只有分隔竖线、「无」）不比较；
    ///   · 订单填了、装备列表里空着（含「无」），算不一致；
    ///   · 首尾空格和大小写不算差异；左右两个序列号各自整理后再比。
    /// </summary>
    public static class CareEquipmentDiffRules
    {
        public static List<CareEquipmentDiff> Compare(Care care, MemberEquipment equipment)
        {
            var diffs = new List<CareEquipmentDiff>();
            Add(diffs, "equipment", Text(care.equipment), Text(equipment.equipment));
            Add(diffs, "brand", Text(care.brand), Text(equipment.brand));
            Add(diffs, "scale", Text(care.scale), Text(equipment.scale));
            Add(diffs, "serials", Serials(care.serials), Serials(equipment.serials));
            return diffs;
        }

        /// <summary>
        /// 订单里这件装备该和装备列表里的哪一条对（用户 2026-11-29）：
        /// 关联的那条在类型、品牌、长度上和订单对不上，而列表里另有一条这三项都和订单一样，就认那一条
        /// （有多条时序列号对得上的优先，其次取最新建的）；否则仍认关联的那条。
        /// records 只能传本单会员名下的有效档案。
        /// </summary>
        public static MemberEquipment Counterpart(Care care, MemberEquipment linked, IEnumerable<MemberEquipment> records)
        {
            if (!Compare(care, linked).Any(d => d.field != "serials"))
            {
                return linked;
            }
            return records
                .Where(r => r.id != linked.id && IsSameItem(care, r))
                .OrderBy(r => Compare(care, r).Count)
                .ThenByDescending(r => r.id)
                .FirstOrDefault() ?? linked;
        }

        // 类型、品牌、长度三项都一样；订单没填类型或品牌时认不出是哪一件
        private static bool IsSameItem(Care care, MemberEquipment record)
        {
            return Text(care.equipment) != null && Text(care.brand) != null
                && Same(Text(care.equipment), Text(record.equipment))
                && Same(Text(care.brand), Text(record.brand))
                && Same(Text(care.scale), Text(record.scale));
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static void Add(List<CareEquipmentDiff> diffs, string field, string? orderValue, string? listValue)
        {
            if (orderValue == null || Same(orderValue, listValue))
            {
                return;
            }
            diffs.Add(new CareEquipmentDiff { field = field, orderValue = orderValue, listValue = listValue });
        }

        private static string? Text(string? raw)
        {
            string s = (raw ?? "").Trim();
            return s.Length == 0 || s == "无" ? null : s;
        }

        private static string? Serials(string? raw)
        {
            string s = raw ?? "";
            if (!s.Contains('|'))
            {
                return Text(s);
            }
            string[] parts = s.Split('|', 2);
            string left = Text(parts[0]) ?? "";
            string right = Text(parts[1]) ?? "";
            return left.Length == 0 && right.Length == 0 ? null : left + "|" + right;
        }
    }
}
