using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models
{
    /// <summary>品牌用过的旧名字（改名、合并时留下）。按旧名字输入时认到现在的品牌。</summary>
    [Table("brand_alias")]
    public class BrandAlias
    {
        [Key]
        public int id { get; set; }
        public string brand_type { get; set; }
        public string alias_name { get; set; }
        public int brand_id { get; set; }
        public int? staff_id { get; set; }
        // 生产列是 datetime：不给默认值会写 0001-01-01，写不进去
        public DateTime create_date { get; set; } = DateTime.Now;
    }
}
