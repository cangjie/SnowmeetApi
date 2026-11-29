using System;
using System.Collections.Generic;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    /// <summary>订单备注或装备备注的一条修改历史（新的在前）。</summary>
    public class CareMemoHistoryItem
    {
        public DateTime time { get; set; }
        public int? staffId { get; set; }
        /// <summary>操作员工姓名；未记录操作人时为「未记录」。</summary>
        public string staffName { get; set; } = "";
        public string from { get; set; } = "";
        public string to { get; set; } = "";
        public string? scene { get; set; }
    }

    /// <summary>
    /// 提取订单备注（Order.memo）或养护装备备注（Care.memo）的修改历史：
    ///   · 按 table_name（忽略大小写，兼容 "care"/"Care"、"order"/"Order"）与 field_name = "memo" 过滤；
    ///   · 过滤空等价与空白无实质改动的记录（如 null → ""）；
    ///   · 按时间倒序（同一时刻按日志 id 倒序）。
    /// </summary>
    public static class CareMemoHistoryRules
    {
        public const string NO_STAFF_NAME = "未记录";

        public static List<CareMemoHistoryItem> Build(string expectedTable, IEnumerable<CoreDataModLog>? logs)
        {
            string table = (expectedTable ?? "").Trim();
            if (table == "" || logs == null)
            {
                return new List<CareMemoHistoryItem>();
            }

            List<CoreDataModLog> relevant = logs
                .Where(l => l != null
                    && string.Equals((l.table_name ?? "").Trim(), table, StringComparison.OrdinalIgnoreCase)
                    && string.Equals((l.field_name ?? "").Trim(), "memo", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(l => l.create_date)
                .ThenByDescending(l => l.id)
                .ToList();

            List<CareMemoHistoryItem> items = new List<CareMemoHistoryItem>();
            foreach (CoreDataModLog log in relevant)
            {
                string from = Clean(log.prev_value);
                string to = Clean(log.current_value);
                if (from == to)
                {
                    continue;
                }
                items.Add(new CareMemoHistoryItem
                {
                    time = log.create_date,
                    staffId = log.staff_id,
                    staffName = StaffName(log),
                    from = from,
                    to = to,
                    scene = string.IsNullOrWhiteSpace(log.scene) ? null : log.scene.Trim()
                });
            }
            return items;
        }

        private static string Clean(string? value)
        {
            if (value == null) return "";
            string s = value.Trim();
            return s == "null" ? "" : s;
        }

        private static string StaffName(CoreDataModLog log)
        {
            if (log.staff_id == null) return NO_STAFF_NAME;
            string name = (log.staff?.name ?? "").Trim();
            return name != "" ? name : "员工#" + log.staff_id.Value;
        }
    }
}
