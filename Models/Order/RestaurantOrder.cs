using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models;

[Table("restaurant_order")]
public class RestaurantOrder
{
    public const string OrderSource = "restaurant_reception";
    [Key] public int id { get; set; }
    public int order_id { get; set; }
    [MaxLength(30)] public string table_no { get; set; } = "";
    public decimal discount_amount { get; set; } = 0;
    public decimal? amount { get; set; }
    public bool? entertain { get; set; }
    [MaxLength(1000)] public string? memo { get; set; }
    public int? staff_id { get; set; }
    public bool is_original { get; set; } = true;
    public bool deleted { get; set; } = false;
    [NotMapped] public bool can_delete { get; set; }
    [NotMapped] public decimal allocated_paid { get; set; }
    [NotMapped] public string payment_state { get; set; } = "";
    public DateTime? checkout_time { get; set; }
    [MaxLength(36)] public string request_id { get; set; } = "";
    public bool is_on_account { get; set; } = false;
    [MaxLength(16)] public string? on_account_confirm_status { get; set; }
    [MaxLength(64)] public string? on_account_name { get; set; }
    public DateTime? on_account_confirmed_at { get; set; }
    public int? on_account_confirmed_member_id { get; set; }
    public int? on_account_confirmed_staff_id { get; set; }
    public DateTime create_date { get; set; } = DateTime.Now;
}

[Table("restaurant_on_account_confirm")]
public class RestaurantOnAccountConfirm
{
    [Key] public int id { get; set; }
    [MaxLength(64)] public string code { get; set; } = "";
    public int order_id { get; set; }
    public int staff_id { get; set; }
    [MaxLength(16)] public string status { get; set; } = "pending";
    public int? confirmed_member_id { get; set; }
    public DateTime? confirmed_at { get; set; }
    public DateTime expire_at { get; set; }
    public DateTime create_date { get; set; } = DateTime.Now;
}

public class RestaurantAppendRequest
{
    public string requestId { get; set; } = "";
    public string tableNo { get; set; } = "";
    public decimal? amount { get; set; }
    public decimal discount { get; set; }
    public bool entertain { get; set; }
    public string? checkoutTime { get; set; }
    public string? memo { get; set; }
    public RestaurantLineExpected? expected { get; set; }
}

public class RestaurantLineExpected
{
    public string? tableNo { get; set; }
    public decimal? amount { get; set; }
    public decimal discount { get; set; }
    public bool entertain { get; set; }
    public string? checkoutTime { get; set; }
    public string? memo { get; set; }
}

public class RestaurantOrderRequest
{
    public string requestId { get; set; } = "";
    public List<RestaurantAppendRequest>? additionalLines { get; set; }
    public string tableNo { get; set; } = "";
    public decimal? amount { get; set; }
    public decimal discount { get; set; } = 0;
    public string? checkoutTime { get; set; }
    public string? memo { get; set; }
    public int? memberId { get; set; }
    public string? customerName { get; set; }
    public string? customerCell { get; set; }
    public string? gender { get; set; }
    public int? receptCheckinId { get; set; }
    public bool isTest { get; set; }
    public bool entertain { get; set; }
}
