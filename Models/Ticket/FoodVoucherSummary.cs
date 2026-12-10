using System;

namespace SnowmeetApi.Models
{
    /// <summary>
    /// 多呆一会儿吧餐券（模板 24）在订单/取板接口上的轻量状态视图。
    /// 只用于前端即时告知顾客或提醒店员口头告知顾客，不入库。
    /// </summary>
    public class FoodVoucherSummary
    {
        public bool granted { get; set; }
        public bool pending { get; set; }
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public DateTime? expireDate { get; set; }
    }
}
