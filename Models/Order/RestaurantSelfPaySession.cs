using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models;

// Independent handshake; the resulting order and payments use the existing restaurant schema.
[Table("restaurant_self_pay_session")]
public class RestaurantSelfPaySession
{
    [Key] public int id { get; set; }
    [MaxLength(35)] public string code { get; set; } = "";
    public int staff_id { get; set; }
    [MaxLength(128)] public string? open_id { get; set; }
    public int? member_id { get; set; }
    public string? tables_json { get; set; }
    public string? submission_json { get; set; }
    public int? order_id { get; set; }
    public int? payment_id { get; set; }
    public DateTime create_date { get; set; } = DateTime.Now;
    public DateTime expire_date { get; set; }
    public DateTime? scan_date { get; set; }
    public bool stopped { get; set; }
    // 店员出码时照美团账单填的金额，只做记录（以后和美团订单对应），不参与收款。
    public decimal? bill_amount { get; set; }
}
