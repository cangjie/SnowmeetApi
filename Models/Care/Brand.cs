using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace SnowmeetApi.Models
{
    [Table("brand_list")]
    public class Brand
    {
        public string brand_type { get; set; }
        public string brand_name { get; set; }
        public string chinese_name { get; set; } = "";
        [NotMapped]
        public string displayedName
        {
            get
            {
                if (chinese_name == "")
                {
                    return brand_name;
                }
                else
                {
                    return brand_name + "/" + chinese_name;
                }
            }
        }
        public string origin { get; set; } = "";
        // 品牌编号（2026-11-30 起按编号管理品牌）：数据库给，见 Data/BrandIdSchemaConfiguration；主键仍是 英文名 + 类型
        public int id { get; set; }
        // 隐藏后选品牌的列表里不再出现；已经用着它的订单和装备照常显示
        public bool hidden { get; set; }
        public int? staff_id { get; set; }
        public DateTime create_date {get; set;} = DateTime.Now;
    }
}