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

    // 盘点页「商品设置」：商品名、单瓶容量，都可以不填。每件数量可以有几种，在 meituan_dish_product；
    // bottles_per_case 只给旧小程序用，新的保存时写最小的那种
    [Table("meituan_dish_spec")]
    public class MeituanDishSpec
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        // 人工填的，不同商品可以一样，相当于标签
        [MaxLength(30)]
        public string? product_name { get; set; }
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

    // 一个盘点商品的每件数量（units_per_pack），一种一行，去掉的 valid 置 0。
    // name 是必填列，写美团菜名，不是「商品名」；bottle_ml、sort_order 不再用，容量看 MeituanDishSpec
    [Table("meituan_dish_product")]
    public class MeituanDishProduct
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(30)]
        public string name { get; set; } = "";
        public int? bottle_ml { get; set; }
        public int? units_per_pack { get; set; }
        public int sort_order { get; set; }
        public int valid { get; set; } = 1;
        public int? updated_staff_id { get; set; }
        [MaxLength(64)]
        public string? updated_staff_name { get; set; }
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    // 到期日登记：某次入库里到期日相同的一批。source_key 指明是哪次入库，写法见 MeituanDishStockService.Expiry.cs
    [Table("meituan_dish_batch")]
    public class MeituanDishBatch
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string dish_code { get; set; } = "";
        [MaxLength(128)]
        public string dish_tag { get; set; } = "";
        [MaxLength(40)]
        public string source_key { get; set; } = "";
        // 1 表示店员说这次不是进货，数量为 0
        public int ignored { get; set; }
        public int? product_id { get; set; }
        // 哪家送来的，没选为 null
        public int? supplier_id { get; set; }
        public int pack_count { get; set; }
        public int? units_per_pack { get; set; }
        public int loose_qty { get; set; }
        [Column(TypeName = "decimal(18,3)")]
        public decimal qty { get; set; }
        [Column(TypeName = "date")]
        public DateTime? production_date { get; set; }
        public int? shelf_months { get; set; }
        [Column(TypeName = "date")]
        public DateTime? expire_date { get; set; }
        public int valid { get; set; } = 1;
        public int? staff_id { get; set; }
        [MaxLength(64)]
        public string? staff_name { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }

    // 入库登记用的供应商名单，按商品分类分开，店员登记时自己加
    [Table("meituan_dish_supplier")]
    public class MeituanDishSupplier
    {
        [Key]
        public int id { get; set; }
        // 酒水、饮料各有各的名单
        [MaxLength(128)]
        public string category_name { get; set; } = "";
        [MaxLength(30)]
        public string name { get; set; } = "";
        // 0 表示不再出现在可选名单里，以前登记的照常显示
        public int valid { get; set; } = 1;
        public int? staff_id { get; set; }
        [MaxLength(64)]
        public string? staff_name { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
    }
}
