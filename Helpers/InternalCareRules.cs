using System.Collections.Generic;
using System;
using System.Globalization;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    public static class InternalCareRules
    {
        public const string OrderType = "内部养护";

        public static string BatchPrefix(string shopCode, DateTime date) => shopCode.Trim().ToUpperInvariant()
            + "_NB_" + date.ToString("yyMMdd", CultureInfo.InvariantCulture) + "_";

        // 已作废记录也占号；不补空号，避免历史批次号被重新使用。
        public static string? NextBatchCode(string prefix, IEnumerable<string?> existingCodes)
        {
            int max = 0;
            foreach (var code in existingCodes)
            {
                if (code == null || !code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = code.Substring(prefix.Length);
                if (suffix.Length == 2 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    max = Math.Max(max, value);
            }
            return max >= 99 ? null : prefix + (max + 1).ToString("D2", CultureInfo.InvariantCulture);
        }

        public static string TaskPrefix(DateTime date) => "NB-" + date.ToString("yyMMdd", CultureInfo.InvariantCulture) + "-";

        // 任务码没有门店前缀：所有门店按日期共用序号，一次开单为每块板预留一个。
        public static int? NextTaskSequence(string prefix, IEnumerable<string?> existingCodes, int count)
        {
            if (count <= 0) return null;
            int max = 0;
            foreach (var code in existingCodes)
            {
                if (code == null || !code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = code.Substring(prefix.Length);
                if (suffix.Length == 3 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    max = Math.Max(max, value);
            }
            return count > 999 - max ? null : max + 1;
        }

        public static string Status(IEnumerable<CareTask>? tasks)
        {
            var valid = (tasks ?? Enumerable.Empty<CareTask>()).Where(t => t.valid == 1).ToList();
            if (valid.Count == 0 || valid.All(t => t.status == "未开始")) return "未开始";
            if (valid.All(t => t.status == "已完成")) return "已完成";
            return "进行中";
        }
    }
}
