using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models;

[Table("care_refund_approval")]
public class CareRefundApproval
{
    [Key] public int id { get; set; }
    public int order_id { get; set; }
    public int applicant_staff_id { get; set; }
    public int? approver_staff_id { get; set; }
    public string status { get; set; } = "pending";
    public string request_json { get; set; } = "";
    public string reason { get; set; } = "";
    public decimal amount { get; set; }
    public string result_message { get; set; } = "";
    public DateTime create_date { get; set; } = DateTime.Now;
    public DateTime update_date { get; set; } = DateTime.Now;
}
