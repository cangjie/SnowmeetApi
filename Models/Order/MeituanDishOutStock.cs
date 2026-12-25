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
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("stocktake_id")]
        public MeituanDishStocktake? stocktake { get; set; }
    }

    [Table("meituan_dish_stock_sort")]
    public class MeituanDishStockSort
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
