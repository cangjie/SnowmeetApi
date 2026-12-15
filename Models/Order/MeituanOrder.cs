using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models
{
    [Table("meituan_order")]
    public class MeituanOrder
    {
        [Key]
        public int id { get; set; }
        [MaxLength(64)]
        public string order_no { get; set; } = "";
        [MaxLength(64)]
        public string meituan_order_id { get; set; } = "";
        public DateTime business_date { get; set; }
        [MaxLength(16)]
        public string kind { get; set; } = "店内";
        [MaxLength(64)]
        public string? source_name { get; set; }
        public int status { get; set; }
        [MaxLength(32)]
        public string? status_name { get; set; }
        [MaxLength(64)]
        public string? raw_table_name { get; set; }
        [MaxLength(32)]
        public string? table_no { get; set; }
        public decimal amount { get; set; }
        public decimal receivable { get; set; }
        public decimal payed { get; set; }
        public decimal income { get; set; }
        public decimal discount { get; set; }
        [MaxLength(255)]
        public string? pay_type_names { get; set; }
        [MaxLength(64)]
        public string? on_account_name { get; set; }
        public decimal? on_account_amount { get; set; }
        [MaxLength(500)]
        public string? comment { get; set; }
        public DateTime? order_time { get; set; }
        public DateTime? checkout_time { get; set; }
        public int current_version { get; set; } = 1;
        [MaxLength(64)]
        public string content_hash { get; set; } = "";
        public string latest_json { get; set; } = "{}";
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime update_date { get; set; } = DateTime.Now;
        public List<MeituanOrderLink> links { get; set; } = new();
        public List<MeituanOrderModLog> modLogs { get; set; } = new();
    }

    [Table("meituan_order_link")]
    public class MeituanOrderLink
    {
        [Key]
        public int id { get; set; }
        public int meituan_order_id { get; set; }
        [MaxLength(64)]
        public string meituan_order_no { get; set; } = "";
        public int order_id { get; set; }
        public int restaurant_order_id { get; set; }
        [MaxLength(16)]
        public string match_tier { get; set; } = "";
        [MaxLength(500)]
        public string match_reason { get; set; } = "";
        public decimal amount_diff { get; set; }
        public bool active { get; set; } = true;
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("meituan_order_id")]
        public MeituanOrder? meituanOrder { get; set; }
    }

    [Table("meituan_order_mod_log")]
    public class MeituanOrderModLog
    {
        [Key]
        public int id { get; set; }
        public int meituan_order_id { get; set; }
        [MaxLength(64)]
        public string order_no { get; set; } = "";
        public int version { get; set; }
        [MaxLength(255)]
        public string field_name { get; set; } = "";
        public string? prev_value { get; set; }
        public string? current_value { get; set; }
        [MaxLength(500)]
        public string scene { get; set; } = "";
        public DateTime changed_at { get; set; } = DateTime.Now;
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("meituan_order_id")]
        public MeituanOrder? meituanOrder { get; set; }
    }

    public sealed class MeituanOrderListSummary
    {
        public int linkedCount { get; set; }
        public List<string> orderNos { get; set; } = new();
        public string firstStatusName { get; set; } = "";
        public decimal totalAmount { get; set; }
        public decimal totalReceivable { get; set; }
        public decimal totalPayed { get; set; }
        public decimal totalDiscount { get; set; }
        public decimal totalAmountDiff { get; set; }
        public bool hasAmountDiff { get; set; }
        public bool hasGift { get; set; }
        public List<string> matchTiers { get; set; } = new();
        public string? onAccountName { get; set; }
        public decimal? onAccountAmount { get; set; }
    }
}
