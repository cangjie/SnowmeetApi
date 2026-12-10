using System;
using System.Collections.Generic;

namespace SnowmeetApi.Models
{
    /// <summary>
    /// 订单关联赠送给顾客的优惠券摘要（供退押金 / 取板后提示店员当面提醒顾客）。
    /// 只用于接口透传展示，不入库。
    /// </summary>
    public class GrantedCouponSummary
    {
        public int templateId { get; set; }
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public string bizType { get; set; } = "";
        public string hint { get; set; } = "";
        public DateTime? expireDate { get; set; }
    }

    /// <summary>
    /// 多呆一会儿吧餐券（模板 24）在订单/取板接口上的轻量状态视图。
    /// coupons 字段一并汇总本单赠送给顾客的全部优惠券（餐券优先排前）。
    /// 只用于前端即时告知顾客或提醒店员口头告知顾客，不入库。
    /// </summary>
    public class FoodVoucherSummary
    {
        public bool granted { get; set; }
        public bool pending { get; set; }
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public DateTime? expireDate { get; set; }
        public List<GrantedCouponSummary> coupons { get; set; } = new();
    }
}
