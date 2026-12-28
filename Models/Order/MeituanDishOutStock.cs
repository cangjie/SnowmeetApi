using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models
{
    [Table("meituan_dish_out_stock")]
    public class MeituanDishOutStock
    {
        [Key]
        public int id { get; set; }
        public DateTime stat_date { get; set; }
        public DateTime window_start { get; set; }
        public DateTime window_end { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(200)]
        public string dish_name { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(128)]
        public string? category_name { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal deduct_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal return_qty { get; set; }
        public int out_stock_count { get; set; }
        public string? raw_json { get; set; }
        public DateTime captured_at { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    [Table("meituan_dish_out_stock_op")]
    public class MeituanDishOutStockOp
    {
        [Key]
        public int id { get; set; }
        public DateTime op_time { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(200)]
        public string dish_name { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(128)]
        public string? category_name { get; set; }
        [MaxLength(64)]
        public string? spec_name { get; set; }
        [MaxLength(32)]
        public string? unit_name { get; set; }
        [MaxLength(64)]
        public string plan_type { get; set; } = "";
        [Column(TypeName = "decimal(18,3)")]
        public decimal? set_qty { get; set; }
        [MaxLength(64)]
        public string? operator_name { get; set; }
        public string? raw_json { get; set; }
        public DateTime captured_at { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    [Table("meituan_dish_out_stock_delta")]
    public class MeituanDishOutStockDelta
    {
        [Key]
        public int id { get; set; }
        public DateTime window_start { get; set; }
        public DateTime window_end { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(200)]
        public string dish_name { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(128)]
        public string? category_name { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal deduct_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal return_qty { get; set; }
        public int out_stock_count { get; set; }
        public bool is_anchor_split { get; set; }
        public string? raw_json { get; set; }
        public DateTime captured_at { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    [Table("meituan_dish_stocktake")]
    public class MeituanDishStocktake
    {
        [Key]
        public int id { get; set; }
        public DateTime stocktake_date { get; set; }
        public DateTime as_of_time { get; set; }
        [MaxLength(200)]
        public string categories { get; set; } = "饮料,酒水";
        public int staff_id { get; set; }
        [MaxLength(64)]
        public string staff_name { get; set; } = "";
        [MaxLength(500)]
        public string? remark { get; set; }
        public int total_items { get; set; }
        public int diff_items { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
        public List<MeituanDishStocktakeLine> lines { get; set; } = new();
    }

    [Table("meituan_dish_stocktake_line")]
    public class MeituanDishStocktakeLine
    {
        [Key]
        public int id { get; set; }
        public int stocktake_id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(200)]
        public string dish_name { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(128)]
        public string? category_name { get; set; }
        [MaxLength(32)]
        public string? unit_name { get; set; }
        public DateTime? anchor_time { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal? anchor_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal deduct_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal return_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal? theoretical_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal? actual_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal? diff_qty { get; set; }
        [MaxLength(255)]
        public string? note { get; set; }
        /// <summary>这个商品是几点盘的，之后卖的从盘到的数里再扣；为空（旧小程序存的）按整张单的 as_of_time 算</summary>
        public DateTime? count_time { get; set; }
        [NotMapped]
        public DateTime CountedAt => count_time ?? stocktake!.as_of_time;
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("stocktake_id")]
        public MeituanDishStocktake? stocktake { get; set; }
        /// <summary>各存放位置清点了多少，加起来等于 actual_qty；没有就是没分位置，算全在默认位置</summary>
        public List<MeituanDishStocktakeLinePlace> places { get; set; } = new();
    }

    [Table("meituan_dish_stocktake_line_place")]
    public class MeituanDishStocktakeLinePlace
    {
        [Key]
        public int id { get; set; }
        public int line_id { get; set; }
        public int place_id { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal qty { get; set; }
        [ForeignKey("line_id")]
        public MeituanDishStocktakeLine? line { get; set; }
    }

    /// <summary>还没保存生效的盘点草稿：每人每天每张盘点单一条，保存后删掉</summary>
    [Table("meituan_dish_stocktake_draft")]
    public class MeituanDishStocktakeDraft
    {
        [Key]
        public int id { get; set; }
        public int staff_id { get; set; }
        public DateTime stocktake_date { get; set; }
        /// <summary>在哪张已保存的盘点单上接着改；0 是还没保存过的新盘点</summary>
        public int stocktake_id { get; set; }
        /// <summary>第一个商品的盘点时间，保存成新盘点单时用它</summary>
        public DateTime as_of_time { get; set; }
        [MaxLength(200)]
        public string categories { get; set; } = "";
        /// <summary>没改过备注为 null</summary>
        [MaxLength(500)]
        public string? remark { get; set; }
        /// <summary>各商品填的数和盘点时间，List&lt;StocktakeDraftItem&gt;</summary>
        public string items_json { get; set; } = "[]";
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    /// <summary>盘点异常记录：保存盘点时总数的实际值和理论值对不上的商品，一个商品一条</summary>
    [Table("meituan_dish_stocktake_diff")]
    public class MeituanDishStocktakeDiff
    {
        [Key]
        public int id { get; set; }
        public int stocktake_id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(200)]
        public string dish_name { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        public DateTime stocktake_date { get; set; }
        public DateTime as_of_time { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal theoretical_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal actual_qty { get; set; }
        public int staff_id { get; set; }
        [MaxLength(64)]
        public string staff_name { get; set; } = "";
        /// <summary>0 = 同一商品同一盘点时刻又盘了一次，以后一次为准</summary>
        public int valid { get; set; } = 1;
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("stocktake_id")]
        public MeituanDishStocktake? stocktake { get; set; }
        public List<MeituanDishStocktakeDiffPlace> places { get; set; } = new();
    }

    [Table("meituan_dish_stocktake_diff_place")]
    public class MeituanDishStocktakeDiffPlace
    {
        [Key]
        public int id { get; set; }
        public int diff_id { get; set; }
        public int place_id { get; set; }
        /// <summary>当时的仓位名，以后改名、删除不影响</summary>
        [MaxLength(10)]
        public string place_name { get; set; } = "";
        [Column(TypeName = "decimal(18,3)")]
        public decimal? theoretical_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal actual_qty { get; set; }
        [ForeignKey("diff_id")]
        public MeituanDishStocktakeDiff? diff { get; set; }
    }

    /// <summary>商品存放位置，店里自己增减。排第一的是默认位置；删除只是 valid = 0，以前的盘点单还要用</summary>
    [Table("meituan_dish_place")]
    public class MeituanDishPlace
    {
        [Key]
        public int id { get; set; }
        [MaxLength(10)]
        public string name { get; set; } = "";
        public int sort_order { get; set; }
        public int valid { get; set; } = 1;
        public int? updated_staff_id { get; set; }
        [MaxLength(64)]
        public string? updated_staff_name { get; set; }
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    // 盘点页「调整排序」：通用的一套，全店共用
    [Table("meituan_dish_stock_sort")]
    public class MeituanDishStockSort : MeituanDishSortRow
    {
    }

    // 各存放位置自己的一套，没设过的位置用通用的
    [Table("meituan_dish_place_sort")]
    public class MeituanDishPlaceSort : MeituanDishSortRow
    {
        public int place_id { get; set; }
    }

    public abstract class MeituanDishSortRow
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        public int sort_order { get; set; }
        public int? updated_staff_id { get; set; }
        [MaxLength(64)]
        public string? updated_staff_name { get; set; }
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    // 盘点页「设置规格」：单瓶容量和整件数量，两项都可以不填
    [Table("meituan_dish_spec")]
    public class MeituanDishSpec
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        public int? bottle_ml { get; set; }
        public int? bottles_per_case { get; set; }
        public int? updated_staff_id { get; set; }
        [MaxLength(64)]
        public string? updated_staff_name { get; set; }
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    [Table("meituan_dish_short_name")]
    public class MeituanDishShortName
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(20)]
        public string short_name { get; set; } = "";
        public int? updated_staff_id { get; set; }
        [MaxLength(64)]
        public string? updated_staff_name { get; set; }
        public DateTime update_date { get; set; } = DateTime.Now;
    }
}
