using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Threading.Tasks;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Models.Users;

namespace SnowmeetApi.Models
{
    [Table("order_payment")]
    public class OrderPayment
    {
        public enum PaymentStatus
        {
            待支付,
            支付成功,
            取消
        }
        public string staffRealName = "";
        [Key]
        public int id { get; set; }
        public int order_id { get; set; }
        public string? pay_method { get; set; } = null;
        public int is_debt { get; set; } = 0;
        public int? reference_debt_id { get; set; } = null;
        public double amount { get; set; }
        public string? status { get; set; } = "待支付";
        public string? out_trade_no { get; set; }
        public int? mch_id { get; set; }
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? reportMerchantNumber { get; set; }
        public string? open_id { get; set; }
        public string? open_id_type {get; set;}
        public int? member_id {get; set;}
        public bool is_proxy_pay { get; set; } = false;
        public string? app_id { get; set; }
        public string? notify { get; set; }
        public string? nonce { get; set; }
        public string? sign { get; set; }
        public string? timestamp { get; set; }
        public string? prepay_id { get; set; }
        public string? ssyn { get; set; }
        public string? staff_open_id { get; set; }
        public string? response_data { get; set; } = null;
        public string? ali_buyer_id { get; set; } = null;
        public string? cell { get; set; } = null;   // 代付人手机号（is_proxy_pay=1 时写入），对齐 DB order_payment.cell varchar(16)
        // 付款人「姓名 186****7897」，只有餐饮订单详情会填
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? payer_text { get; set; }
        public int need_share { get; set; } = 0;
        public int queryed { get; set; } = 0;
        public int? staff_id { get; set; }
        [ForeignKey("staff_id")]
        public Staff? staff {get; set;}
        [ForeignKey("member_id")]
        public Member? member {get; set;}
        public int? is_staff_paid {get; set;}   // 1 = 餐饮「店员代付」：店员用自己的微信付的
        public DateTime? update_date {get; set;}
        public DateTime create_date { get; set; } = DateTime.Now;
        public DateTime? paid_date {get; set;} = null;
        public string? ali_qr_code { get; set; }
        public string? ali_trade_no {get; set;}
        public string? wepay_trans_id {get; set;}
        public int valid {get; set;} = 1;
        public int request_failed { get; set; } = 0;
        public string? notify_id { get; set; } = null;
        public DateTime? share_close_date {get; set;} = null;
        public List<Models.OrderPaymentRefund> refunds { get; set; } = new List<OrderPaymentRefund>();
        //public List<Models.PaymentShare> shares {get;set;}
        public string? deposit_type { get; set; } = null;
        public string? deposit_sub_type {get; set; } = null;
        public DateTime? submit_time { get; set; } = null;
        // 顾客扫码打开支付落地页的时间（GetOrderFromPaymentByCustomer 首次命中时落戳）。
        // 供收银端实时显示「顾客已扫码」状态。null = 尚未打开。
        public DateTime? customer_open_date { get; set; } = null;
        [ForeignKey(nameof(PaymentShare.payment_id))]
        public List<PaymentShare> paymentShares { get; set; } = new List<PaymentShare>();
        public string shop
        {
            get
            {
                string shop = "";
                if (out_trade_no != null)
                {
                    if (out_trade_no.StartsWith("WT"))
                    {
                        shop = "万龙体验中心";
                    }
                    else if (out_trade_no.StartsWith("WF"))
                    {
                        shop = "万龙服务中心";
                    }
                    else if (out_trade_no.StartsWith("NS"))
                    {
                        shop = "南山";
                    }
                    else if (out_trade_no.StartsWith("YY"))
                    {
                        shop = "渔阳";
                    }
                    else if (out_trade_no.StartsWith("HB"))
                    {
                        shop = "怀北";
                    }
                }
                return shop;
            }
        }
        [NotMapped]
        public double refundedAmount
        {
            get
            {
                double amount = 0;
                for (int i = 0; refunds != null && i < refunds.Count; i++)
                {
                    if ( refunds[i] != null && refunds[i].refund_id != null && (refunds[i].state == 1 || !refunds[i].refund_id.Trim().Equals("")) )
                    {
                        amount += refunds[i].amount;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double unRefundedAmount
        {
            get
            {
                return amount - refundedAmount;
            }
        }
        [ForeignKey("order_id")]
        public Order? order {get; set;}
        [NotMapped]
        public MemberSocialAccount? msa {get; set;} = null;
        [NotMapped]
        public string staffName
        {
            get
            {
                return staffRealName.Trim();
            }
        }
        public List<DepositBalance>? depositBalances {get; set;}
    }
}

