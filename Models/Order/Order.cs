using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text.Json.Serialization;
using System.Runtime.ConstrainedExecution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using NPOI.SS.Formula.PTG;
using Org.BouncyCastle.Bcpg.Sig;

namespace SnowmeetApi.Models
{
    [Table("order")]
    public class Order
    {
        public sealed class RemovedCareCoupon
        {
            public int careId { get; set; }
            public string? ticketCode { get; set; }
        }
        [NotMapped]
        public List<RemovedCareCoupon>? removedCareCoupons { get; set; }
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? reportSettlementAt { get; set; }
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? reportSettlementSource { get; set; }
        public enum OrderStatus { 待生成, 待支付, 部分支付, 支付成功, 挂账, 全额退款, 部分退款, 退款失败, 订单关闭, 已下单, 已完成, 已招待 }
        public enum PayFlowStatus { 待生成, 已生成, 待支付, 支付中, 已支付, 已关闭, 部分退款, 全额退款 }
        public enum PayType { 整单支付, 分付, 无需支付, 未支付, 招待 }
        public enum RentStatus { 未支付, 未开始, 租赁中, 部分归还, 全部归还, 部分退押金, 全额退押金, 了结关闭 };
        public class RentPropertySet
        {
            public string? rentStatus { get; set; } = null;
            public DateTime? startDate { get; set; } = null;
            public DateTime? endDate { get; set; } = null;
            public int totalPaidGuarantyCount { get; set; } = 0;
            public int relieveGuarantyCount { get; set; } = 0;
            public double relieveGuarantyAmount {get; set; } = 0;
            public double? totalPaidGuarantyAmount { get; set; } = null;
            public double? currentRentalAmount { get; set; } = null;
            public int totalRentalsCount { get; set; } = 0;
            public int packageCount { get; set; } = 0;
            public int categoryCount { get; set; } = 0;
            public double? totalChargeSummaryAmount { get; set; } = null;
        }
        public class CarePropertySet
        {
            public string orderStatus { get; set; } = "临时订单";
            public string services { get; set; } = "";
            public bool isSummerTask {get; set; } = false;
        }
        public static void RendOrder(SnowmeetApi.Models.Order order)
        {
            string txtColor = "";
            string backColor = "";
            if (order.paidAmount < order.totalCharge && order.closed == 0)
            {
                txtColor = "red";
            }
            else if (order.retails == null || (order.retails != null
                && order.retails.Any(r => (r.mi7_code == null || !r.mi7_code.StartsWith("XSD") || r.mi7_code.Length != 15 || (!r.mi7_code.ToUpper().EndsWith("A") && !r.mi7_code.ToUpper().EndsWith("I"))))))
            {
                txtColor = "orange";
            }
            if (order.paidAmount == 0 && order.pay_option.Trim().Equals("招待"))
            {
                backColor = "yellow";
            }
            if (order.valid == 0)
            {
                txtColor = "grey";
            }
            order.textColor = txtColor;
            order.backgroundColor = backColor;
        }
        public static void RendOrderList(List<SnowmeetApi.Models.Order> orderList)
        {
            for (int i = 0; i < orderList.Count; i++)
            {
                RendOrder(orderList[i]);
            }
        }
        [Key]
        public int id { get; set; }
        public string? code { get; set; } = null;
        public string? order_source { get; set; } = null;
        public string? source_order_no { get; set; } = null;
        public string shop { get; set; }
        public string type { get; set; }
        public string? contact_num { get; set; } = null;
        public string? contact_name { get; set; } = null;
        public string? contact_gender { get; set; } = null;
        public string sub_type { get; set; } = "";
        public int is_package { get; set; } = 0;
        public string pay_option { get; set; } = "普通";
        // 店员开单时勾选「使用储值支付」的意向标记（本期仅记录，实际扣款/身份核验后续专门规划）
        public bool pay_with_deposit { get; set; } = false;
        public int? member_id { get; set; }
        public string? name { get; set; }
        public string? gender { get; set; }
        public string? cell { get; set; }
        public double total_amount { get; set; }
        public string memo { get; set; } = "";
        public DateTime biz_date { get; set; } = DateTime.Now;
        public int? staff_id { get; set; }
        public int closed { get; set; } = 0;
        public int queryed { get; set; } = 0;
        public int valid { get; set; } = 1;
        public DateTime? close_date { get; set; } = null;
        public int supplement { get; set; } = 0;
        //public int single_payment { get; set; } = 1;
        public int dealed { get; set; } = 0;
        public int entertain { get; set; } = 0;
        public string? pay_flow_status { get; set; } = null;
        public int is_test { get; set; } = 0;
        public string? current_pay_method { get; set; } = null;
        public string? customer_type { get; set; } = null;
        public int recepting { get; set; } = 0;
        public double? paying_amount { get; set; } = null;
        public DateTime? update_date { get; set; } = null;
        public bool hide {get; set;} = false;
        public bool wechat_unverified { get; set; } = false;
        // 餐饮挂账：点挂账的店员和时间，只在店员查订单详情时填
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? onAccountStaff { get; set; }
        [NotMapped]
        public string textColor { get; set; } = "";
        [NotMapped]
        public string backgroundColor { get; set; } = "";
        // 该订单是否使用过次卡（punch_card_used 有有效记录）—— 列表「卡」标签用，由查询接口填充
        [NotMapped]
        public bool usePunchCard { get; set; } = false;
        // 这是不是该顾客第一次下的有效养护订单 —— 养护订单列表「新」标识用，由 GetOrdersByStaffPaged 填充（规则见 CareNewCustomerRules）
        [NotMapped]
        public bool isNewCareCustomer { get; set; } = false;
        [NotMapped]
        // 元素判空：页面把 GetRental 取回的租赁（rental.order.rentals 因循环引用被序列化成 [null]）原样 POST 回来时，
        // 模型验证会读这个属性，不判空会 NullReferenceException → 500（租赁订单详情页改商品备注「保存失败」）
        public bool hasCrossShopRent => rentals != null && rentals.Any(r => r != null && r.valid == 1 && r.rentItems != null
            && r.rentItems.Any(i => i != null && i.valid == 1 && !i.noNeed && !string.IsNullOrWhiteSpace(i.pickup_shop)));
        public DateTime create_date { get; set; } = DateTime.Now;
        [ForeignKey("staff_id")]
        public Staff staff { get; set; } = null;
        [ForeignKey("member_id")]
        public Member member { get; set; } = null;
        public List<SkiPass> skipasses {get; set;} = new List<SkiPass>();
        public List<Retail> retails { get; set; } = new List<Retail>();
        [NotMapped]
        public CareCardSaleInfo? careCardSale { get; set; }
        // 养护订单列表用：这张养护订单里卖出的卡的金额（养护购卡单、已生效；不含「养护附加费用」）。
        // 只有列表接口 GetOrdersByStaffPaged（type=养护）会填；普通养护单和别处都是 null。不映射数据库。
        [NotMapped]
        public double? careCardAmount { get; set; }
        // 养护单选了「他人储值支付」才有（CareProxyDepositService.FillAsync 填）。不映射数据库。
        [NotMapped]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CareProxyDepositInfo? careProxyDeposit { get; set; }


        public List<Care> cares { get; set; } = new List<Care>();
        // 不变量：rentals 里不会有 null 元素。接口（Startup 里 ReferenceHandler.IgnoreCycles）输出 rental.order 时，
        // order.rentals 里指回自己的那条租赁会被写成 null；页面再把整个 rental 原样 POST 回来，反序列化出 [null]，
        // 之后模型验证读本类各计算属性（rentalStatus/hasCrossShopRent/…）时会逐个 NullReferenceException → 500。
        // 在 setter 这一处把 null 丢掉，比给十几个读 rentals[i] 的计算属性逐个补判空稳；EF 按约定直接用 _rentals 字段装配，不受影响。
        private List<Rental> _rentals = new List<Rental>();
        public List<Rental> rentals
        {
            get => _rentals;
            set => _rentals = value == null ? null : value.Where(r => r != null).ToList();
        }
        [NotMapped]
        public List<Rental> appendingRentals { get; set; } = new List<Rental>();
        public List<FdOrder> fdOrders { get; set; } = new List<FdOrder>();
        [NotMapped]
        public RestaurantOrder? restaurantInfo { get; set; }
        [NotMapped]
        public bool isRestaurantOnAccount => type == "餐饮" && order_source == RestaurantOrder.OrderSource
            && ((pay_option ?? "").Trim() == "挂账"
                || (restaurantInfo?.is_on_account ?? false)
                || (restaurantLines?.Any(r => r != null && !r.deleted && r.is_on_account) ?? false));
        [NotMapped]
        public List<RestaurantOrder> restaurantLines { get; set; } = new();
        [NotMapped]
        public MeituanOrderListSummary? meituanSummary { get; set; }
        /// <summary>出过自助收款码。顾客付款前还没有付款记录，靠它显示「待支付」。</summary>
        [NotMapped]
        public bool collectCodeIssued { get; set; }
        [NotMapped]
        public bool hasRestaurantVoucher => (discounts ?? new List<Discount>())
            .Any(d => d.valid == 1 && (d.biz_type ?? "").Trim() == SnowmeetApi.Services.RestaurantVoucherService.DiscountType);
        public List<OrderPayment>? payments { get; set; } = new List<OrderPayment>();
        public List<OrderPaymentRefund>? refunds { get; set; } = new List<OrderPaymentRefund>();
        //public List<PaymentShare>? shares { get; set; } = new List<PaymentShare>();
        public List<Discount> discounts { get; set; } = new List<Discount>();
        public List<Guaranty> guarantys { get; set; } = new List<Guaranty>();
        [ForeignKey(nameof(OrderShare.order_id))]
        public List<OrderShare> orderShares {get; set;} = new List<OrderShare>();

        [NotMapped]
        public List<Guaranty> paidGuarantys
        {
            get
            {

                List<Guaranty> paidGuarantys = new List<Guaranty>();
                for (int i = 0; i < guarantys.Count; i++)
                {
                    Guaranty g = guarantys[i];
                    if (g.payStatus.Trim().Equals("支付完成"))
                    {
                        paidGuarantys.Add(g);
                    }
                }
                return paidGuarantys;
            }
        }
        [NotMapped]
        public double discountAmount
        {
            get
            {
                if (discounts == null)
                {
                    return 0;
                }
                double amount = 0;
                foreach (Discount discount in discounts)
                {
                    if (discount.valid == 1)
                    {
                        amount += discount.amount;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double restaurantManualDiscountAmount => type == "餐饮" && order_source == RestaurantOrder.OrderSource
            ? Math.Round((discounts ?? new List<Discount>()).Where(d => d.valid == 1 && d.biz_type != SnowmeetApi.Services.RestaurantOrderAppendService.EntertainDiscountType).Sum(d => d.amount), 2)
            : discountAmount;
        [NotMapped]
        public double restaurantEntertainAmount
        {
            get
            {
                if (type != "餐饮" || order_source != RestaurantOrder.OrderSource || entertain != 1) return 0;
                var waivers = (discounts ?? new List<Discount>()).Where(d => d.valid == 1 && d.biz_type == SnowmeetApi.Services.RestaurantOrderAppendService.EntertainDiscountType).ToList();
                return waivers.Count > 0 ? Math.Round(waivers.Sum(d => d.amount), 2) : Math.Max(0, Math.Round(total_amount - restaurantManualDiscountAmount, 2));
            }
        }
        [NotMapped]
        public double totalCharge
        {
            get
            {
                if (order_source == RestaurantOrder.OrderSource && type == "餐饮" && entertain == 1
                    && !(discounts?.Any(d => d.valid == 1 && d.biz_type == SnowmeetApi.Services.RestaurantOrderAppendService.EntertainDiscountType) ?? false))
                    return 0;
                var total = total_amount - discountAmount;
                // 餐饮减免按分计价，避免浮点误差把实收相等的订单误判为部分支付。
                return order_source == RestaurantOrder.OrderSource
                    ? Math.Round(total, 2, MidpointRounding.AwayFromZero) : total;
            }
        }
        [NotMapped]
        public bool canDelete
        {
            get
            {
                bool can = true;
                for (int i = 0; availablePayments != null && i < availablePayments.Count; i++)
                {
                    if (availablePayments[i].pay_method.Trim().Equals("微信支付"))
                    {
                        can = false;
                    }
                }
                return can;
            }
        }
        [NotMapped]
        public List<OrderPayment> availablePayments
        {
            get
            {
                if (payments == null)
                {
                    return new List<OrderPayment>();
                }
                else
                {
                    return payments.Where(p => ((p.pay_method == "微信支付" || p.pay_method == "支付宝") && p.status.Equals("支付成功"))
                     || (p.valid == 1 && p.pay_method != "微信支付" && p.pay_method != "支付宝" && p.status.Equals("支付成功"))).ToList();
                }
            }
        }
        [NotMapped]
        public List<OrderPayment> debts
        {
            get
            {
                if (payments == null)
                {
                    return new List<OrderPayment>();
                }
                else
                {
                    return payments.Where(p => p.is_debt == 1 && p.valid == 1).ToList();
                }
            }
        }
        [NotMapped]
        public List<OrderPaymentRefund>? availableRefunds
        {
            get
            {
                if (availablePayments == null)
                {
                    return null;
                }
                else
                {
                    List<OrderPaymentRefund> availableRefunds = new List<OrderPaymentRefund>();
                    foreach (OrderPayment payment in availablePayments)
                    {
                        foreach (OrderPaymentRefund refund in payment.refunds)
                        {
                            if (refund.refund_id != null && (refund.state == 1 || !refund.refund_id.Trim().Equals("")))
                            {
                                availableRefunds.Add(refund);
                            }

                        }
                    }
                    return availableRefunds;
                }
            }
        }
        [NotMapped]
        public double paidAmount
        {
            get
            {
                double paid = 0;
                if (availablePayments == null)
                {
                    return 0;
                }
                foreach (OrderPayment payment in availablePayments)
                {
                    if (payment.status.Equals("支付成功"))
                    {
                        paid += payment.amount;
                    }
                }
                return paid;
            }
        }
        [NotMapped]
        public double refundAmount
        {
            get
            {
                double refundAmount = 0;
                if (availableRefunds == null)
                {
                    return 0;
                }
                foreach (OrderPaymentRefund refund in availableRefunds)
                {
                    // 含卡退款受理不等于成功；待确认的退款继续占额度，但不计入已退款金额。
                    if (refund.card_refund_batch_id != null && refund.state != 1) continue;
                    refundAmount += refund.amount;
                }
                return refundAmount;
            }
        }
        [NotMapped]
        public double surplusAmount
        {
            get
            {
                return paidAmount - refundAmount;
            }
        }
        [NotMapped]
        public string paymentStatus
        {
            get
            {
                string s = "";
                if (valid == 0)
                {
                    if (closed == 1)
                    {
                        return "订单作废";
                    }
                    else
                    {
                        if (paidAmount < totalCharge)
                        {
                            if (paidAmount == 0)
                            {
                                s = "待支付";
                            }
                            else
                            {
                                s = "部分支付";
                            }
                        }
                        else
                        {
                            s = "支付完成";
                        }
                        return s;
                    }

                }
                else
                {
                    if (pay_option.Trim().Equals("招待"))
                    {
                        return "无需支付";
                    }
                    else if (pay_option.Trim().Equals("挂账"))
                    {
                        return "暂缓支付";
                    }
                    else
                    {
                        if (paidAmount < totalCharge)
                        {
                            if (paidAmount == 0)
                            {
                                s = "待支付";
                            }
                            else
                            {
                                s = "部分支付";
                            }
                        }
                        else
                        {
                            s = "支付完成";
                        }
                        return s;
                    }
                }

            }
        }
        [NotMapped]
        public string? rentalStatus
        {
            get
            {
                //已付押金 未支付 已关闭 全部归还 已退款  已完成 免押金
                // 养护/零售等非租赁订单 rentals 可能为 null 或空（原 && 写法在 null 时仍求值 .Count 抛 NRE）
                string? s = null;
                if (rentals == null || rentals.Count <= 0)
                {
                    return null;
                }
                bool allSettled = true;
                for (int i = 0; i < rentals.Count; i++)
                {
                    if (rentals[i].settled == 0)
                    {
                        allSettled = false;
                        break;
                    }
                }
                if (allSettled)
                {
                    return "已完成";
                }
                if (closed == 1)
                {
                    return "已关闭";
                }

                if (pay_option.Trim().Equals("招待"))
                {
                    s = "免押金";
                }
                bool unPaid = true;
                foreach (Guaranty g in guarantys)
                {
                    if (!g.payStatus.Equals("未支付"))
                    {
                        unPaid = false;
                        break;
                    }
                }
                if (unPaid)
                {
                    s = "未支付";
                }
                else
                {
                    s = "已付押金";
                }
                bool allReturned = true;
                foreach (Rental rental in rentals)
                {
                    foreach (RentItem item in rental.rentItems)
                    {
                        if (item.return_time == null)
                        {
                            allReturned = false;
                            break;
                        }
                    }
                    if (!allReturned)
                    {
                        break;
                    }
                }
                if (allReturned)
                {
                    s = "全部归还";
                }
                return s;
            }
        }
        [NotMapped]
        public DateTime? rentalLastRefundDate
        {
            get
            {
                if (rentals == null || rentals.Count == 0)
                {
                    return null;
                }

                DateTime rDate = DateTime.MinValue;
                foreach (OrderPayment payment in payments)
                {
                    foreach (OrderPaymentRefund refund in payment.refunds)
                    {
                        if (refund.state == 1 || !refund.refund_id.Trim().Equals(""))
                        {
                            rDate = rDate > refund.create_date ? rDate : refund.create_date;
                        }
                    }
                }

                if (rDate == DateTime.MinValue)
                {
                    return null;
                }
                else
                {
                    return rDate;
                }
            }
        }
        [NotMapped]
        public double guarantyAmount
        {
            get
            {
                double amount = 0;
                foreach (Guaranty g in paidGuarantys)
                {
                    amount += (double)g.amount;
                }
                return amount;
            }
        }
        [NotMapped]
        public string subject
        {
            get
            {
                return type.Trim() + "订单";
            }
        }
        [NotMapped]
        public string description
        {
            get
            {
                string ret = "";
                switch (type)
                {
                    case "餐饮":
                        foreach (FdOrder fd in fdOrders)
                        {
                            ret += (fd.product_name + " x " + fd.count.ToString() + ";");
                        }
                        break;
                    default:
                        break;
                }
                return ret;
            }
        }
        [NotMapped]
        public bool haveEntertain
        {
            get
            {
                if (entertain == 1)
                {
                    return true;
                }
                bool haveEntertain = false;
                for (int i = 0; fdOrders != null && i < fdOrders.Count; i++)
                {
                    if (fdOrders[i].order_type.Trim().Equals("招待"))
                    {
                        haveEntertain = true;
                    }
                }
                for (int i = 0; retails != null && i < retails.Count; i++)
                {
                    if (retails[i].order_type.Trim().Equals("招待"))
                    {
                        haveEntertain = true;
                    }

                }
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (rentals[i].entertain)
                    {
                        haveEntertain = true;
                    }
                }
                for(int i = 0; cares != null && i < cares.Count; i++)
                {
                    if (cares[i].entertain)
                    {
                        haveEntertain = true;
                    }
                }
                return haveEntertain;
            }
        }
        [NotMapped]
        public double entrtainAmount
        {
            get
            {
                double amount = 0;
                for (int i = 0; fdOrders != null && i < fdOrders.Count; i++)
                {
                    FdOrder fd = fdOrders[i];
                    if (fd.valid == 1 && fd.order_type.Trim().Equals("招待"))
                    {
                        amount = amount + fd.summary;
                    }
                }
                for (int i = 0; retails != null && i < retails.Count; i++)
                {
                    if (retails[i].order_type.Trim().Equals("招待"))
                    {
                        amount = amount + retails[i].deal_price;
                    }
                }
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (rentals[i].entertain)
                    {
                        amount += rentals[i].totalSummary;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public bool allEntrtain
        {
            get
            {
                if (entertain == 1)
                {
                    if (type == "餐饮" && order_source == RestaurantOrder.OrderSource
                        && (discounts?.Any(d => d.valid == 1 && d.biz_type == SnowmeetApi.Services.RestaurantOrderAppendService.EntertainDiscountType) ?? false))
                        return totalCharge == 0;
                    return true;
                }
                bool allEntrtain = true;
                for (int i = 0; fdOrders != null && i < fdOrders.Count; i++)
                {
                    if (!fdOrders[i].order_type.Trim().Equals("招待"))
                    {
                        allEntrtain = false;
                    }
                }
                for (int i = 0; retails != null && i < retails.Count; i++)
                {
                    if (!retails[i].order_type.Trim().Equals("招待"))
                    {
                        allEntrtain = false;
                    }
                }
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (!rentals[i].entertain)
                    {
                        allEntrtain = false;
                    }
                }
                for(int i = 0; cares != null && i < cares.Count; i++)
                {
                    if (!cares[i].entertain)
                    {
                        allEntrtain = false;
                    }
                }
                return haveEntertain && allEntrtain;
            }
        }
        [NotMapped]
        public double itemDiscountAmount
        {
            get
            {
                double amount = 0;
                for (int i = 0; i < discounts.Count; i++)
                {
                    Discount discount = discounts[i];
                    if (discount.valid == 1 && discount.biz_id != null)
                    {
                        amount += discount.amount;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double orderDiscountAmount
        {
            get
            {
                double amount = 0;
                for (int i = 0; i < discounts.Count; i++)
                {
                    Discount discount = discounts[i];
                    if (discount.valid == 1 && discount.biz_id == null)
                    {
                        amount += discount.amount;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double creditAmount
        {
            get
            {
                return payments == null ? 0 : payments.Where(p => p.valid == 1 && p.is_debt == 1).Sum(p => p.amount);
            }
        }
        [NotMapped]
        public bool haveOnCredit
        {
            get
            {
                return creditAmount > 0;
            }
        }
        [NotMapped]
        public bool allOnCredit
        {
            get
            {
                return creditAmount >= totalCharge;
            }
        }
        [NotMapped]
        public bool haveDiscount
        {
            get
            {
                return discounts.Count > 0;
            }
        }
        // 本单是否挂着有效的零售子订单（如租赁退押金时顺带卖出的次卡，见 FinalizePunchCardSale）——
        // 列表页「零」标签 / 筛选用。is_package 就是"复合型订单（子订单跨了不同业务类型）"这个概念
        // 本来就有的字段（此前一直闲置未写），FinalizePunchCardSale 挂零售子订单时已回填它，这里
        // 直接读它即可，不需要再遍历 retails 集合（也不再依赖调用方是否 Include 了 retails）。
        [NotMapped]
        public bool hasRetail
        {
            get
            {
                return is_package == 1;
            }
        }
        [NotMapped]
        public string orderStatus
        {
            get
            {
                string status = "未定义";
                if (type == "养护" && closed == 1 && (paidAmount == 0 || (refundAmount > 0 && refundAmount >= paidAmount)))
                {
                    status = OrderStatus.订单关闭.ToString();
                }
                else if (type == "餐饮" && haveEntertain && totalCharge == 0 && paidAmount == 0 && closed == 0)
                {
                    status = OrderStatus.已招待.ToString();
                }
                else if (totalCharge == 0 && type != "租赁")
                {
                    status = OrderStatus.已下单.ToString();
                }
                else
                {
                    if (paidAmount == 0)
                    {
                        if (dealed == 1)
                        {
                            if (type == "餐饮" || type == "养护")
                            {
                                status = OrderStatus.已下单.ToString();
                            }
                        }
                        else
                        {
                            List<OrderPayment> unpaidPayments = payments
                                .Where(p => p.valid == 1 && p.status.ToString().Equals(OrderPayment.PaymentStatus.待支付.ToString())).ToList();
                            if (payments.Count == 0 || unpaidPayments.Count == 0)
                            {
                                status = (collectCodeIssued ? OrderStatus.待支付 : OrderStatus.待生成).ToString();
                            }
                            else if (unpaidPayments.Count > 0)
                            {
                                status = OrderStatus.待支付.ToString();
                            }

                        }
                        if (closed == 1)
                        {
                            status = OrderStatus.订单关闭.ToString();
                        }
                    }
                    else
                    {
                        if (paidAmount < totalCharge)
                        {
                            status = OrderStatus.部分支付.ToString();
                        }
                        else
                        {
                            status = OrderStatus.支付成功.ToString();
                        }
                        if (refundAmount > 0)
                        {
                            if (refundAmount < paidAmount)
                            {
                                status = OrderStatus.部分退款.ToString();
                            }
                            else
                            {
                                status = OrderStatus.全额退款.ToString();
                            }
                        }
                        if (debts.Count > 0)
                        {
                            status = OrderStatus.挂账.ToString();
                        }
                    }
                }
                if (isRestaurantOnAccount)
                {
                    if (closed == 1) return OrderStatus.订单关闭.ToString();
                    if (refundAmount > 0)
                        return refundAmount < paidAmount ? OrderStatus.部分退款.ToString() : OrderStatus.全额退款.ToString();
                    if ((paying_amount ?? 0) > 0)
                        return paidAmount > 0 ? "挂账部分结" : "挂账未结";
                    if (totalCharge > 0 && (paidAmount >= totalCharge || dealed == 1))
                        return "挂账已结";
                    if (totalCharge > 0 && paidAmount == 0)
                        return "挂账未结";
                }
                if (type == "餐饮" && order_source == RestaurantOrder.OrderSource && paying_amount > 0 && paidAmount > 0)
                    status = OrderStatus.部分支付.ToString();
                // 养护已开工、还没有人付款；付了一部分的照常显示「部分支付」
                if (careProxyDeposit != null && !careProxyDeposit.settled && closed == 0 && paidAmount == 0)
                    status = SnowmeetApi.Services.CareProxyDepositService.PendingStatus;
                return status;
            }
        }

        [NotMapped]
        public string payType
        {
            get
            {
                if (allEntrtain)
                {
                    return Order.PayType.无需支付.ToString();
                }
                string type = Order.PayType.未支付.ToString();
                // 0 元餐饮单开单即生效，paying_amount 记的是 0，不能当成「还没付」。
                if (paying_amount != null && paidAmount == 0
                    && !(this.type == "餐饮" && order_source == RestaurantOrder.OrderSource && dealed == 1 && totalCharge == 0))
                {
                    return type;
                }
                if (totalCharge == 0)
                {
                    if (haveEntertain)
                    {
                        type = Order.PayType.招待.ToString();
                    }
                    else
                    {
                        type = Order.PayType.无需支付.ToString();
                    }

                }
                else
                {
                    if (availablePayments.Count == 1)
                    {
                        type = Order.PayType.整单支付.ToString();
                    }
                    else if (availablePayments.Count > 1)
                    {
                        type = Order.PayType.分付.ToString();
                    }
                    else
                    {
                        type = Order.PayType.未支付.ToString();
                    }
                }
                return type;
            }
        }
        [NotMapped]
        public string? payMethod
        {
            get
            {
                string? payMethod = null;
                if (paidAmount == 0 || payType.Trim().Equals("整单支付"))
                {
                    OrderPayment currentPayment = payments
                        .Where(p => p.valid == 1 && p.status.Trim().Equals(OrderPayment.PaymentStatus.待支付.ToString()))
                        .OrderByDescending(p => p.id).FirstOrDefault();
                    if (currentPayment != null)
                    {
                        payMethod = currentPayment.pay_method.Trim();
                    }
                }
                return payMethod;
            }
        }
        [NotMapped]
        public string customerCalledName
        {
            get
            {
                string calledName = "";
                if (contact_name != null)
                {
                    calledName = contact_name;
                }
                if (contact_gender != null)
                {
                    calledName += (" " + ((contact_gender == "男") ? "先生" : (contact_gender == "女" ? "女士" : "")));
                }
                if (calledName == "" && member != null)
                {
                    if (member.real_name != null)
                    {
                        calledName = member.real_name;
                    }
                    if (member.gender != null)
                    {
                        calledName += (" " + ((member.gender == "男") ? "先生" : (member.gender == "女" ? "女士" : "")));
                    }
                }
                return calledName;
            }
        }
        [NotMapped]
        public string customerCell
        {
            get
            {
                if (contact_num != null)
                {
                    return contact_num;
                }
                else if (member != null && member.cell != null && member.cell != "")
                {
                    return member.cell;
                }
                else
                {
                    if (member != null && member.contactNum != null)
                    {
                        return member.contactNum.Trim();
                    }
                    else
                    {
                        return "";
                    }
                }
            }
        }

        [NotMapped]
        public double? totalGuarantyAmount
        {
            get
            {
                double? amount = null;
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (amount == null)
                    {
                        amount = 0;
                    }
                    Rental rental = rentals[i];
                    amount += rental.totalGuarantyAmount;
                }
                return amount;
            }
        }
        [NotMapped]
        public double? totalRentSummaryAmount
        {
            get
            {
                double? amount = null;
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (amount == null)
                    {
                        amount = 0;
                    }
                    Rental rental = rentals[i];
                    if (rental.experience == false && rental.entertain == false )
                    {
                        amount += rental.totalSummary;
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double? totalRentalSummaryAmount
        {
            get
            {
                double? amount = null;
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (amount == null)
                    {
                        amount = 0;
                    }
                    Rental rental = rentals[i];
                    if (rental.experience == false && rental.entertain == false )
                    {
                        amount += (rental.totalRentalAmount - rental.totalDiscountAmount);
                    }
                }
                return amount;
            }
        }
        [NotMapped]
        public double depositPaidAmount
        {
            get
            {
                if (availablePayments == null)
                {
                    return 0;
                }
                return availablePayments
                    .Where(p => p.pay_method == "储值支付" && p.status == OrderPayment.PaymentStatus.支付成功.ToString()).Sum(p => p.amount);
            }
        }
        [NotMapped]
        public double? totalRentNeedToRefundAmount
        {
            get
            {
                if (rentals != null && rentals.Count >= 0 && rentProperties != null
                    && rentProperties.totalPaidGuarantyAmount != null)
                {
                    double? beforeCard = rentProperties.totalPaidGuarantyAmount - totalRentSummaryAmount + depositPaidAmount;
                    return beforeCard == null ? null : RefundableAfterCardSale(beforeCard.Value);
                }
                return null;
            }
        }
        // 退押金时顺带买的租赁次卡（RentController.FinalizePunchCardSale 写的零售行：valid=1 且 product_id 非空）的卡款合计。
        [NotMapped]
        public double rentCardSaleAmount
        {
            get
            {
                if (retails == null) return 0;
                return Math.Round(retails.Where(r => r.valid == 1 && r.product_id != null).Sum(r => r.deal_price), 2);
            }
        }
        // 卡款从「押金 − 租金 + 储值付租金」里扣：应退押金 = 扣完卡款后剩下的。
        // 卡款超过可扣的部分（客人补了差价）由客人另付，不从押金里再扣，所以最多扣到 0；还欠租金（可扣为负）时不扣。
        // 订单状态、手动关单（RentOrderCloseRules）和夜间关单（totalRentUnRefund）都走这里，口径一致
        // （2026-11-25：以前三处都没扣卡款，押金 10000、卡款 1500、已退 8500 的订单被当成「还有 1500 没退」，关不掉）。
        public double RefundableAfterCardSale(double refundableBeforeCard)
        {
            double before = Math.Round(refundableBeforeCard, 2);
            double deduction = Math.Min(rentCardSaleAmount, Math.Max(0, before));
            return Math.Round(before - deduction, 2);
        }
        [NotMapped]
        public double? totalRentUnRefund
        {
            get
            {
                return totalRentNeedToRefundAmount - refundAmount;
            }
        }
        [NotMapped]
        public double? totalRentOverTimeAmount
        {
            get
            {
                double? amount = null;
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (amount == null)
                    {
                        amount = 0;
                    }
                    Rental rental = rentals[i];
                    amount += rental.totalOvertimeAmount;
                }
                return amount;
            }
        }
        [NotMapped]
        public double? totalRentRepairAmount
        {
            get
            {
                double? amount = null;
                for (int i = 0; rentals != null && i < rentals.Count; i++)
                {
                    if (amount == null)
                    {
                        amount = 0;
                    }
                    Rental rental = rentals[i];
                    amount += rental.totalRepairationAmount;
                }
                return amount;
            }
        }
        [NotMapped]
        public List<OrderShare> availableShares
        {
            get
            {
                try
                {
                    return orderShares.Where(s => s.valid).ToList();
                }
                catch
                {
                    return new List<OrderShare>();
                }
            }
        }
        [NotMapped]
        public double totalShareAmount
        {
            get
            {
                if (orderShares == null)
                {
                    return 0;
                }
                double shareAmount = 0;
                //List<OrderShare> availableShares = orderShares.Where(s => s.valid).ToList();
                for(int i = 0; i < availableShares.Count; i++)
                {
                    shareAmount += availableShares[i].amount;
                }
                return shareAmount;
            }
        }
        [NotMapped]
        public double totalShareSuccessAmount
        {
            get
            {
                try
                {

                    return availableShares.Sum(s => s.successSharedAmount);
                }
                catch
                {
                    return 0;
                }

            }
        }
        [NotMapped]
        public RentPropertySet? rentProperties
        {
            get
            {
                try
                {
                    // 状态 8：了结关闭（最高优先，覆盖一切）
                    if (closed == 1)
                    {
                        return new RentPropertySet { rentStatus = RentStatus.了结关闭.ToString() };
                    }

                    if (rentals == null || rentals.Count == 0)
                    {
                        return null;
                    }

                    // 状态 2：未支付（有押金要求但尚未收到任何款项）
                    // paying_amount 由 PlaceRentOrder 设置；paying_amount=0 或 null 表示无需支付，直接进入后续状态
                    if (paying_amount.HasValue && paying_amount.Value > 0 && paidAmount == 0)
                    {
                        return new RentPropertySet { rentStatus = RentStatus.未支付.ToString() };
                    }

                    int totalCount = 0;
                    int settledCount = 0;
                    bool allStartDatesAfterNow = true;
                    bool allItemsIssuedOrNoNeed = true;
                    DateTime? earliestStartDate = null;
                    double currentRentalAmount = 0;

                    for (int i = 0; i < rentals.Count; i++)
                    {
                        Rental rental = rentals[i];
                        if (rental.valid != 1)
                        {
                            continue;
                        }
                        totalCount++;

                        if (rental.settled == 1)
                        {
                            settledCount++;
                        }

                        // 状态 3（未开始）检查：用 rental.start_date（staff 录入的意向起租时间）
                        if (rental.start_date == null || rental.start_date.Value <= DateTime.Now)
                        {
                            allStartDatesAfterNow = false;
                        }
                        else if (earliestStartDate == null || rental.start_date.Value < earliestStartDate.Value)
                        {
                            earliestStartDate = rental.start_date;
                        }

                        // 状态 4（租赁中）检查：rentItem 级别，所有非 noNeed 物品必须已发放或暂存
                        if (allItemsIssuedOrNoNeed && rental.rentItems != null)
                        {
                            for (int j = 0; j < rental.rentItems.Count; j++)
                            {
                                var item = rental.rentItems[j];
                                if (item.valid != 1 || item.noNeed)
                                {
                                    continue;
                                }
                                string itemStatus = item.status;
                                if (itemStatus == "已更换")
                                {
                                    continue;
                                }
                                // 暂存接口写入的日志状态是「已暂存」，枚举名是「暂存」，两者都算已领出
                                if (itemStatus != "已发放" && itemStatus != "暂存" && itemStatus != "已暂存")
                                {
                                    allItemsIssuedOrNoNeed = false;
                                    break;
                                }
                            }
                        }

                        currentRentalAmount += rental.totalRentalAmount;
                    }

                    if (totalCount == 0)
                    {
                        return null;
                    }

                    // 押金退还金额：从 order 级别 guarantys 汇总（已由 GetCommonOrders Include 加载）
                    double paidGuarantyAmount = 0;
                    double relieveGuarantyAmount = 0;
                    if (guarantys != null)
                    {
                        foreach (var g in guarantys)
                        {
                            if (g.payStatus == "支付完成")
                            {
                                paidGuarantyAmount += (double)(g.amount ?? 0);
                                if (g.relieve == 1)
                                {
                                    relieveGuarantyAmount += (double)(g.amount ?? 0);
                                }
                            }
                        }
                    }

                    string status;

                    // 状态 3：未开始（已付款，所有 rental.start_date 均在当前时间之后）
                    if (allStartDatesAfterNow)
                    {
                        status = RentStatus.未开始.ToString();
                    }
                    // 状态 4：租赁中（所有租赁物已发放或标记不需要，且尚无归还）
                    else if (allItemsIssuedOrNoNeed && settledCount == 0)
                    {
                        status = RentStatus.租赁中.ToString();
                    }
                    // 状态 5：部分归还
                    else if (settledCount > 0 && settledCount < totalCount)
                    {
                        status = RentStatus.部分归还.ToString();
                    }
                    // 状态 6-8：全部归还 + 退押金状态
                    else if (settledCount == totalCount)
                    {
                        // 退押金状态以「实际退款」为准（refundAmount = payment_refund 汇总）。
                        // 不能用 relieve 标记：归还全部租赁物时 RentController 会把 guaranty.relieve 置 1
                        // （仅表示押金占用解除、可退），并不代表已退款。应退押金 = 已收押金 − 应收费用 + 储值付租金。
                        double needRefund = RefundableAfterCardSale((totalGuarantyAmount ?? 0) - (totalRentSummaryAmount ?? 0) + depositPaidAmount);
                        if (refundAmount <= 0.001)
                        {
                            status = RentStatus.全部归还.ToString();
                        }
                        else if (refundAmount + 0.001 < needRefund)
                        {
                            status = RentStatus.部分退押金.ToString();
                        }
                        else
                        {
                            status = RentStatus.全额退押金.ToString();
                        }
                    }
                    else
                    {
                        // fallback：已付款，起租时间已过，但装备尚未全部发放
                        status = RentStatus.未开始.ToString();
                    }

                    return new RentPropertySet()
                    {
                        rentStatus = status,
                        startDate = earliestStartDate,
                        totalPaidGuarantyAmount = paidGuarantyAmount,
                        relieveGuarantyAmount = relieveGuarantyAmount,
                        currentRentalAmount = currentRentalAmount
                    };
                }
                catch
                {
                    return null;
                }
            }
        }
        // 租赁订单详情页「订单关闭」按钮是否显示（也是关单接口的校验口径）：规则见 RentOrderCloseRules
        [NotMapped]
        public bool canManualClose
        {
            get
            {
                try
                {
                    return SnowmeetApi.Helpers.RentOrderCloseRules.CanManualClose(this);
                }
                catch
                {
                    return false;
                }
            }
        }
        [NotMapped]
        public CarePropertySet? careProperties
        {
            get
            {
                try
                {
                    if (type != "养护")
                    {
                        return null;
                    }
                    CarePropertySet property = new CarePropertySet();
                    if (cares == null || cares.Count == 0)
                    {
                        property.orderStatus = "临时订单";
                    }
                    else
                    {
                        property.orderStatus = "正常订单";
                    }
                    for (int i = 0; cares != null && i < cares.Count; i++)
                    {
                        Care care = cares[i];
                        if (care.valid != 1)
                        {
                            continue;
                        }
                        if (care.need_edge == 1)
                        {
                            if (property.services.IndexOf("修刃") < 0)
                            {
                                property.services += " 修刃";
                            }
                        }
                        if (care.need_wax == 1)
                        {
                            if (property.services.IndexOf("打蜡") < 0)
                            {
                                property.services += " 打蜡";
                            }
                        }
                        if (care.maintain_board == 1)
                        {
                            if (property.services.IndexOf("养板") < 0)
                            {
                                property.services += " 养板";
                            }
                        }
                        if (care.need_unwax == 1)
                        {
                            if (property.services.IndexOf("刮蜡") < 0)
                            {
                                property.services += " 刮蜡";
                            }
                        }
                        if (care.seal_board == 1)
                        {
                            if (property.services.IndexOf("封板") < 0)
                            {
                                property.services += " 封板";
                            }
                        }
                        if (care.need_repair == 1)
                        {
                            if (property.services.IndexOf("维修") < 0)
                            {
                                property.services += " 维修";
                            }
                        }
                    }
                    bool summer = false;
                    for(int i = 0; !summer && i < cares.Count; i++)
                    {
                        if (cares[i].biz_type == "非雪季养护")
                        {
                            summer = true;
                            break;
                        }
                    }
                    if (summer)
                    {
                        property.isSummerTask = true;
                    }
                    return property;
                }
                catch
                {
                    return null;
                }
            }
        }
        [NotMapped]
        public bool haveWarranty
        {
            get
            {
                bool haveWarranty = false;
                for(int i = 0; cares != null && i < cares.Count; i++)
                {
                    if (cares[i].warranty)
                    {
                        haveWarranty = true;
                        break;
                    }
                }
                return haveWarranty;
            }
        }
        [NotMapped]
        public double totalEarnAmount
        {
            get
            {
                return paidAmount - refundAmount;
            }
        }
        [NotMapped]
        public bool needRender {get; set;} = false;
        // [NotMapped]
        // public bool? needIntercom {get; set;} = true;
        // 已废弃：原先用于雪板类租赁默认追加两个对讲机的逻辑，暂时停用
        [NotMapped]
        public double? rentRefund
        {
            get
            {
                try
                {
                    return availableRefunds.Where(r => r.reason == "租赁退押金").Sum(r => r.amount);
                }
                catch
                {
                    return null;
                }
            }
        } 
        public List<RetailImage> retailImages { get; set; } = new List<RetailImage>();
        [NotMapped]
        public bool useCard
        {
            get
            {
                bool useCard = false;
                if (type == "租赁")
                {
                    useCard = rentals != null && rentals.Any(r => r.valid == 1 && r.use_card == true);
                }
                if (type == "养护")
                {
                    useCard = cares != null && cares.Any(r => r.valid == 1 && r.use_card == true);
                }
                return useCard;
            }
        }

        [NotMapped]
        public FoodVoucherSummary? foodVoucher { get; set; } = null;
        [NotMapped]
        public List<GrantedCouponSummary> grantedCoupons { get; set; } = new();
        [NotMapped]
        public bool hasGrantedCoupon { get; set; } = false;

    }
}
