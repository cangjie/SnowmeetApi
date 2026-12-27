using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models
{
    /// <summary>
    /// 养护单「他人储值支付」：店员选了之后养护先生效、可以开工，钱由收到小程序卡片的人用储值付。
    /// 一张订单最多一条。订单付清与否看 order.dealed（1 = 已付清），没付清不能取板。
    /// </summary>
    [Table("care_proxy_deposit")]
    public class CareProxyDeposit
    {
        [Key]
        public int id { get; set; }
        public int order_id { get; set; }
        public string token { get; set; } = "";          // 小程序卡片口令
        public int staff_id { get; set; }                // 选「他人储值支付」的店员
        // 可以几个人先后出储值（2026-12-27 用户定），每笔看 order_payment；下面三个只记最近一次
        public int? payer_member_id { get; set; }
        public int? payment_id { get; set; }
        public DateTime? paid_date { get; set; }
        public DateTime create_date { get; set; } = DateTime.Now;
    }

    /// <summary>随订单返回给小程序的「他人储值支付」状态，不映射数据库。</summary>
    public class CareProxyDepositInfo
    {
        public string token { get; set; } = "";
        public bool settled { get; set; }                // 订单已付清
        public double depositPaid { get; set; }          // 已用他人储值付了多少
        public double remaining { get; set; }            // 还差多少
        public List<CareProxyPayer> payers { get; set; } = new();   // 每笔储值是谁付的，按付款先后
    }

    public class CareProxyPayer
    {
        public int? memberId { get; set; }
        public string text { get; set; } = "";
        public double amount { get; set; }
    }
}
