using System.Collections.Generic;

namespace SnowmeetApi.Models
{
    /// <summary>品牌列表页的一行。</summary>
    public class BrandAdminRow
    {
        public int id { get; set; }
        public string brand_type { get; set; }
        public string brand_name { get; set; }
        public string chinese_name { get; set; }
        public string displayedName { get; set; }
        public bool hidden { get; set; }
        /// <summary>用过的旧名字，先记的在前。</summary>
        public List<string> aliases { get; set; } = new();
        /// <summary>指向它的养护记录数，作废、取消和测试的不算。</summary>
        public int careCount { get; set; }
        /// <summary>指向它的顾客装备数，作废的不算。</summary>
        public int equipmentCount { get; set; }
    }

    public class BrandAdminList
    {
        /// <summary>能不能改名、合并、隐藏（系统管理员）。</summary>
        public bool canManage { get; set; }
        public List<BrandAdminRow> brands { get; set; } = new();
    }

    public class RenameBrandRequest
    {
        public int id { get; set; }
        public string brandName { get; set; }
        public string chineseName { get; set; }
    }

    /// <summary>合并前给确认框看的内容：把 from 合并到 to 会改多少条。</summary>
    public class BrandMergePreview
    {
        public int fromId { get; set; }
        public string fromName { get; set; }
        public int toId { get; set; }
        public string toName { get; set; }
        public int careCount { get; set; }
        public int equipmentCount { get; set; }
        public int cardCount { get; set; }
        /// <summary>现在能选到的品牌要并到隐藏品牌上：合并后选品牌时看不到它。</summary>
        public bool hidesAfterMerge { get; set; }
    }

    public class MergeBrandRequest
    {
        public int fromId { get; set; }
        public int toId { get; set; }
    }

    public class BrandMergeResult
    {
        /// <summary>这次合并的批次号，修改日志的 trace_id；撤销时用它。</summary>
        public long batch { get; set; }
        public int careCount { get; set; }
        public int equipmentCount { get; set; }
        public int cardCount { get; set; }
    }

    public class SetBrandHiddenRequest
    {
        public int id { get; set; }
        public bool hidden { get; set; }
    }
}
