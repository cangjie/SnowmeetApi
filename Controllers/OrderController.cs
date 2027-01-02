using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.Share;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Threading;
using NPOI.SS.Formula.Functions;
using Humanizer;
using Aop.Api;
using Aop.Api.Request;
using Aop.Api.Response;
using Aop.Api.Util;
// 故意不 using Aop.Api.Domain — 该命名空间下的 Member/Shop/Product 与 SnowmeetApi.Models 撞名,
// 引入会让本 controller 里大量已有的 Member 引用变成歧义编译错误。
// AlipayPayByOrderPayment 里用到的 AlipayTradeCreateModel / ExtendParams 都加完全限定名 Aop.Api.Domain.xxx
namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class OrderController : ControllerBase
    {
        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;
        private readonly IHttpContextAccessor _http;
        public OrderController(ApplicationDBContext context, IConfiguration config, IHttpContextAccessor httpContextAccessor)
        {
            _db = context;
            _config = config;
            _http = httpContextAccessor;
        }
        [NonAction]
        public async Task<SnowmeetApi.Models.Order> GetOrder(int orderId)
        {
            SnowmeetApi.Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            if (order == null)
            {
                return null;
            }

            if (order.type == "零售" || CareCardSaleService.IsSingleOrder(order))
            {
                order.retails = await _db.order.Entry(order).Collection(o => o.retails).Query().Where(r => r.valid == 1)
                    .Include(r => r.product).Include(r => r.punchCard).AsNoTracking().ToListAsync();
                // 待付购卡安排是内部临时数据，普通订单详情仍只返回面向顾客的备注。
                if (order.order_source == CareCardSaleService.OrderSource || CareCardSaleService.IsSingleOrder(order))
                    foreach (var retail in order.retails) retail.memo = "";
                order.retailImages = await _db.retailImage.Include(i => i.image).Where(i => i.order_id == orderId && i.valid).AsNoTracking().ToListAsync();
            }
            if (order.type == "养护" || order.type == InternalCareRules.OrderType)
            {
                order.cares = await _db.order.Entry(order).Collection(o => o.cares).Query()
                    .Include(c => c.tasks.Where(t => t.valid == 1).OrderBy(t => t.sort)).ThenInclude(t => t.staff)
                    .Include(c => c.tasks.Where(t => t.valid == 1).OrderBy(t => t.sort)).ThenInclude(t => t.terminateStaff)
                    .Include(c => c.pickImage)
                    .Include(c => c.careImages).ThenInclude(i => i.image).AsSplitQuery().AsNoTracking().ToListAsync();
            }
            if (order.type == "餐饮")
            {
                order.restaurantInfo = await _db.restaurantOrder.AsNoTracking().Where(r => r.order_id == order.id && !r.deleted)
                    .OrderByDescending(r => r.is_original).ThenBy(r => r.id).FirstOrDefaultAsync();
                if (order.order_source == RestaurantOrder.OrderSource && order.valid == 1)
                    order.restaurantLines = await new RestaurantOrderAppendService(_db).GetLinesAsync(order.id);
                order.fdOrders = await _db.order.Entry(order).Collection(o => o.fdOrders).Query()
                    .Where(r => r.valid == 1).AsNoTracking()
                    .Include(f => f.product).ThenInclude(p => p.category)
                    .Include(f => f.discounts.Where(d => d.valid == 1 && d.biz_type.Trim().Equals("餐饮"))).AsSplitQuery().AsNoTracking().ToListAsync();
            }
            if (order.type == "租赁")
            {
                // 一个租赁订单也可能挂零售明细（如购买次卡的销售记录，见 FinalizePunchCardSale），一并加载。
                // 带上 product/punchCard 导航属性，前端展示"次卡销售"时才能读到商品名/卡信息。
                order.retails = await _db.order.Entry(order).Collection(o => o.retails).Query().Where(r => r.valid == 1)
                    .Include(r => r.product).Include(r => r.punchCard).AsNoTracking().ToListAsync();
                // 订单退款余额依赖订单级押金及其付款状态；租赁明细中的押金不会自动填充该集合。
                order.guarantys = await _db.order.Entry(order).Collection(o => o.guarantys).Query()
                    .Where(g => g.valid == 1)
                    .Include(g => g.guarantyPayments).ThenInclude(gp => gp.payment)
                    .AsSplitQuery().AsNoTracking().ToListAsync();
                order.rentals = await _db.order.Entry(order).Collection(o => o.rentals).Query().AsNoTracking()
                    .Include(r => r.discounts.Where(d => d.valid == 1 && d.biz_type.Trim().Equals("租赁"))).AsNoTracking()
                    .Include(r => r.details.Where(d => d.valid == 1)).AsNoTracking()
                    .Include(r => r.rentItems.Where(i => i.valid == 1))
                        //.ThenInclude(i => i.logs.OrderByDescending(o => o.id))
                        //    .ThenInclude(l => l.staff)
                    .Include(r => r.pricePresets)
                    .Include(r => r.guaranties.Where(g => g.valid == 1 && g.biz_type.Trim().Equals("租赁"))).ThenInclude(g => g.guarantyPayments).ThenInclude(g => g.payment)
                    .Where(r => r.valid == 1 && (r.appending == null || (r.appending == false && r.append_commit_time != null))).AsSplitQuery().AsNoTracking().ToListAsync();
                order.appendingRentals = await _db.order.Entry(order).Collection(o => o.rentals).Query().AsNoTracking()
                    .Include(r => r.discounts.Where(d => d.valid == 1 && d.biz_type.Trim().Equals("租赁"))).AsNoTracking()
                    .Include(r => r.details.Where(d => d.valid == 1)).AsNoTracking()
                    .Include(r => r.rentItems.Where(i => i.valid == 1))
                        .ThenInclude(i => i.logs.OrderByDescending(o => o.id))
                            .ThenInclude(l => l.staff)
                    .Include(r => r.pricePresets)
                    .Include(r => r.rentItems.Where(i => i.valid == 1)).ThenInclude(r => r.category)
                    .Include(r => r.guaranties.Where(g => g.valid == 1 && g.biz_type.Trim().Equals("租赁"))).ThenInclude(g => g.guarantyPayments).ThenInclude(g => g.payment)
                    .Where(r => r.valid == 1 && r.appending != null && r.append_commit_time == null).AsSplitQuery().AsNoTracking().ToListAsync();
                if (order.appendingRentals != null && order.appendingRentals.Count > 0)
                {
                    Shop shop = await _db.shop.Where(s => s.name == order.shop).AsNoTracking().FirstOrDefaultAsync();
                    for (int i = 0; order.appendingRentals != null && i < order.appendingRentals.Count; i++)
                    {
                        Rental appendingRental = order.appendingRentals[i];
                        if (appendingRental.category_id == null)
                        {
                            appendingRental.priceList = await _db.rentPrice
                                .Where(p => p.shop_id == shop.id && p.valid == 1 && p.package_id == appendingRental.package_id)
                                .AsNoTracking().ToListAsync();
                        }
                        else
                        {
                            appendingRental.priceList = await _db.rentPrice
                                .Where(p => p.shop_id == shop.id && p.valid == 1 && p.category_id == appendingRental.category_id)
                                .AsNoTracking().ToListAsync();
                        }
                    }
                }
            }
            if (order.type == "雪票")
            {
                order.skipasses = await _db.order.Entry(order).Collection(o => o.skipasses).Query()
                    .Where(s => s.valid == 1).Include(s => s.skiPassProduct).ThenInclude(p => p.dailyPrice).AsNoTracking().ToListAsync();
            }
            order.discounts = await _db.order.Entry(order).Collection(o => o.discounts).Query().Where(d => d.valid == 1).AsSplitQuery().ToListAsync();
            await _db.order.Entry(order).Reference(o => o.staff).LoadAsync();
            await _db.order.Entry(order).Reference(o => o.member).LoadAsync();
            if (order.member_id != null && order.member != null)
            {
                await _db.member.Entry(order.member).Collection(m => m.memberSocialAccounts).LoadAsync();
            }
            bool restaurantOrder = order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource;
            order.payments = await _db.order.Entry(order).Collection(o => o.payments).Query().Where(p => p.valid == 1 ||
                    (restaurantOrder && p.status == "支付成功" && (p.pay_method == "微信支付" || p.pay_method == "支付宝")))
                .Include(p => p.member).ThenInclude(m => m.memberSocialAccounts)
                .Include(p => p.staff)
                .Include(p => p.refunds).ThenInclude(r => r.member)
                .AsSplitQuery().AsNoTracking().ToListAsync();
            RecalculateRestaurantOutstanding(order);
            if (order.type == "零售" || order.type == "养护")
            {
                order.careCardSale = await CareCardSaleService.GetInfoAsync(_db, order);
            }
            await CareProxyDepositService.FillAsync(_db, new[] { order });
            if (order.type == "养护" || order.type == "租赁")
            {
                order.foodVoucher = await new FoodVoucherService(_db, _config, _http).GetOrderFoodVoucherStatusAsync(order);
                order.grantedCoupons = order.foodVoucher?.coupons ?? new List<GrantedCouponSummary>();
            }
            return order;
        }

        // 出过收款码就算「待支付」，不管码后来有没有作废（用户 2026-12-31 定）
        private async Task FillCollectCodeIssuedAsync(IEnumerable<Models.Order> orders)
        {
            var unpaid = orders.Where(o => o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource && o.dealed == 0 && o.paidAmount == 0).ToList();
            if (unpaid.Count == 0) return;
            var ids = unpaid.Select(o => o.id).ToList();
            var issued = (await _db.restaurantSelfPaySession.AsNoTracking().Where(s => s.order_id != null && ids.Contains(s.order_id.Value))
                .Select(s => s.order_id!.Value).Distinct().ToListAsync()).ToHashSet();
            foreach (var order in unpaid) order.collectCodeIssued = issued.Contains(order.id);
        }

        private static void RecalculateRestaurantOutstanding(Models.Order order)
        {
            if (order.type != "餐饮" || order.order_source != RestaurantOrder.OrderSource || order.valid != 1 || order.closed != 0) return;
            var confirmedRefund = (order.availableRefunds ?? new List<OrderPaymentRefund>()).Where(r => r.state == 1).Sum(r => r.amount);
            var remaining = Math.Max(0, Math.Round(order.totalCharge - (order.paidAmount - confirmedRefund), 2, MidpointRounding.AwayFromZero));
            order.paying_amount = remaining;
            if (remaining > 0) order.dealed = 0;
        }
        [NonAction]
        public async Task<List<SnowmeetApi.Models.Order>> GetRetailOrders(int? orderId, DateTime? startDate = null, DateTime? endDate = null,
            string? shop = null, string? mi7Num = null, string? cell = null, string? mi7OrderId = null)
        {
            startDate = startDate == null ? DateTime.MinValue : startDate;
            endDate = endDate == null ? DateTime.MaxValue : endDate;
            List<SnowmeetApi.Models.Order> orderList = await _db.order
                .Include(o => o.retails)
                .Include(o => o.payments).ThenInclude(p => p.staff)
                .Include(o => o.payments).ThenInclude(o => o.refunds)
                .Include(o => o.discounts)
                .Include(o => o.staff)
                .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                .Where(o => o.valid == 1 && (o.type == "零售"
                    || (o.type == "养护" && o.order_source == CareCardSaleService.SingleOrderSource))
                    && o.biz_date.Date >= ((DateTime)startDate).Date && o.biz_date.Date <= ((DateTime)endDate).Date
                    && (shop == null || o.shop.Equals(shop.Trim()))
                    //&& (status == null || o.paymentStatus.Equals(status.Trim()))
                    && (mi7Num == null || (mi7Num.Trim().Equals("已填") && !o.retails.Any(r => r.mi7_code == null)) || (mi7Num.Trim().Equals("未填") && o.retails.Any(r => r.mi7_code == null)))
                    && (cell == null || (cell.Length >= 4 && o.cell.EndsWith(cell.Trim())) || o.member.memberSocialAccounts.Any(m => cell.Length >= 4 && m.type.Trim().Equals("cell") && m.num.EndsWith(cell)))
                    && (orderId == null || o.id == orderId)
                    && (mi7OrderId == null || o.retails.Any(r => r.mi7_code.IndexOf(mi7OrderId.Trim()) >= 0))
                ).OrderByDescending(o => o.id).AsNoTracking().ToListAsync();
            return orderList;
        }
        [NonAction]
        public async Task<List<SnowmeetApi.Models.Order>> GetCommonOrders(int? orderId, string? shop, int? memberId,
            int? staffId, string? type, DateTime? startDate, DateTime? endDate, string? payOption = null,
            bool? isTest = null, bool? isEntertain = null, bool? isPackage = null, bool? isOnCredit = null,
            bool? haveDiscount = null, string? status = null, DateTime? closeStartDate = null, DateTime? closeEndDate = null,
            bool? haveWarranty = null, string? retailType = null, string? keyword = null, bool? isSummerCare = null,
            int? rentCategoryId = null, string? rentItemName = null, bool? useCard = null, string? cell = null, string? rentStatus = null,
            bool? hasRetail = null, bool crossShopOnly = false, bool includeCareTaskStaff = false,
            List<int>? reportOrderIds = null, int? brandId = null, bool? hasDeposit = null)
        {
            DateTime? rawStartDate = startDate;
            DateTime? rawEndDate = endDate;
            startDate = startDate == null ? DateTime.MinValue : startDate;
            endDate = endDate == null ? DateTime.MaxValue : endDate;
            // shop 可以是逗号分隔的多个店名（万龙体验中心,万龙服务中心 = 联合查询）；单个店名或不带时和以前一样
            var (allShops, shopList) = SnowmeetApi.Helpers.ShopFilter.ForQuery(shop);
            List<SnowmeetApi.Models.Order> orderList = new List<Models.Order>();
            switch (type)
            {
                case "租赁":
                    RentCategory father = null;
                    if (rentCategoryId != null)
                    {
                        father = await _db.rentCategory.Where(r => r.id == rentCategoryId).AsNoTracking().FirstOrDefaultAsync();
                    }
                    IQueryable<SnowmeetApi.Models.Order> rentOrders = _db.order
                        .WhereCustomerCellMayEndWith(cell)
                        .Where(o => o.valid == 1 && o.type == "租赁")
                        .WhereBizDateInRange(rawStartDate, rawEndDate)
                        .WhereCloseDateInRange(closeStartDate, closeEndDate);
                    if (memberId != null) rentOrders = rentOrders.Where(o => o.member_id == memberId);
                    if (staffId != null) rentOrders = rentOrders.Where(o => o.staff_id == staffId);
                    if (orderId != null) rentOrders = rentOrders.Where(o => o.id == orderId);
                    if (payOption != null)
                    {
                        string payOpt = payOption.Trim();
                        rentOrders = rentOrders.Where(o => o.pay_option == payOpt);
                    }
                    if (crossShopOnly)
                    {
                        rentOrders = rentOrders.Where(o => o.rentals.Any(r => r.valid == 1
                            && (r.appending == null || (r.appending == false && r.append_commit_time != null))
                            && r.rentItems.Any(i => i.valid == 1 && !i.noNeed
                                && i.pickup_shop != null && i.pickup_shop != ""
                                && (allShops || shopList.Contains(o.shop) || shopList.Contains(i.pickup_shop.Trim())))));
                    }
                    else if (!allShops)
                    {
                        rentOrders = rentOrders.Where(o => shopList.Contains(o.shop));
                    }
                    if (reportOrderIds != null) rentOrders = rentOrders.Where(o => reportOrderIds.Contains(o.id));
                    if (rentCategoryId != null && rentItemName != null)
                    {
                        rentOrders = rentOrders.Where(o => o.rentals.Any(r => r.order_id == o.id && r.valid == 1
                            && r.rentItems.Any(i => i.valid == 1 && i.rental_id == r.id
                                && father != null && i.category.code.IndexOf(father.code) == 0
                                && (i.name.IndexOf(rentItemName) >= 0 || i.code.IndexOf(rentItemName) >= 0))));
                    }
                    if (useCard != null)
                    {
                        bool wantCard = useCard.Value;
                        rentOrders = rentOrders.Where(o => (o.rentals.Any(r => r.valid == 1 && r.use_card == true)
                            || _db.punchCardUsed.Any(u => u.order_id == o.id && u.valid)) == wantCard);
                    }
                    if (hasRetail != null)
                    {
                        int retailFlag = hasRetail.Value ? 1 : 0;
                        rentOrders = rentOrders.Where(o => o.is_package == retailFlag);
                    }
                    rentOrders = rentOrders.WhereCommonOrderFilters("租赁", isTest, isPackage, isEntertain, haveDiscount, haveWarranty, hasDeposit, keyword);
                    orderList = await rentOrders
                    .Include(o => o.rentals.Where(r => r.valid == 1 && (r.appending == null || (r.appending == false && r.append_commit_time != null)))).ThenInclude(r => r.details.Where(d => d.valid == 1)).ThenInclude(d => d.discounts.Where(d => d.valid == 1 && d.sub_biz_type == "日租金"))
                    .Include(o => o.rentals.Where(r => r.valid == 1 && (r.appending == null || (r.appending == false && r.append_commit_time != null)))).ThenInclude(r => r.discounts.Where(d => d.valid == 1 && d.biz_type == "租赁"))
                    .Include(o => o.rentals.Where(r => r.valid == 1 && (r.appending == null || (r.appending == false && r.append_commit_time != null)))).ThenInclude(r => r.rentItems.Where(r => r.valid == 1))
                        .ThenInclude(i => i.category)//.ThenInclude(c => c.father)
                    .Include(o => o.rentals.Where(r => r.valid == 1 && (r.appending == null || (r.appending == false && r.append_commit_time != null)))).ThenInclude(r => r.rentItems.Where(r => r.valid == 1)).ThenInclude(i => i.logs)
                    // 一个租赁订单也可能挂零售明细（如购买次卡的销售记录，见 FinalizePunchCardSale），一并加载
                    .Include(o => o.retails.Where(r => r.valid == 1))
                    .Include(o => o.payments).ThenInclude(p => p.staff)
                    .Include(o => o.payments).ThenInclude(p => p.refunds)
                    .Include(o => o.refunds)
                    .Include(o => o.discounts.Where(d => d.valid == 1))
                    .Include(o => o.guarantys.Where(g => g.valid == 1)).ThenInclude(g => g.guarantyPayments)//.ThenInclude(g => g.payment)
                    .Include(o => o.staff)
                    .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                    .Include(o => o.orderShares.Where(s => s.valid)).ThenInclude(o => o.paymentShares)
                    .OrderByDescending(o => o.id).AsSplitQuery().AsNoTracking().ToListAsync();
                    break;
                case "零售":
                    orderList = await _db.order.WhereCustomerCellMayEndWith(cell).Where(o => (o.biz_date.Date >= ((DateTime)startDate).Date && o.biz_date.Date <= ((DateTime)endDate).Date)
                        && (memberId == null || o.member_id == memberId) && (staffId == null || o.staff_id == staffId)
                        && (payOption == null || o.pay_option.Trim().Equals(payOption.Trim()))
                        && (allShops || shopList.Contains(o.shop.Trim()))
                        && (o.type == "零售" || (o.type == "养护" && o.order_source == CareCardSaleService.SingleOrderSource))
                        && o.valid == 1 && (orderId == null || o.id == orderId)
                        
                        )
                    .Include(o => o.retails.Where(r => r.valid == 1))
                    .Include(o => o.payments).ThenInclude(p => p.staff)
                    .Include(o => o.payments).ThenInclude(p => p.refunds)
                    .Include(o => o.refunds)
                    .Include(o => o.discounts.Where(d => d.valid == 1))
                    .Include(o => o.guarantys.Where(g => g.valid == 1)).ThenInclude(g => g.guarantyPayments)//.ThenInclude(g => g.payment)
                    .Include(o => o.staff)
                    .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                    .Where(o => ((o.retails.Any(r => r.retail_type == retailType) || retailType == null)))
                    .OrderByDescending(o => o.id).AsSplitQuery().AsNoTracking().ToListAsync();
                    //orderList = orderList.Where(o =>  ((o.retails.Any(r => r.retail_type == retailType) || retailType == null) )).ToList();
                    break;
                case "养护":
                    IQueryable<SnowmeetApi.Models.Order> careOrders = _db.order
                        .WhereCustomerCellMayEndWith(cell)
                        .Where(o => o.valid == 1)
                        .Where(o => brandId != null ? (o.type == "养护" || o.type == InternalCareRules.OrderType) : o.type == "养护")
                        .WhereBizDateInRange(rawStartDate, rawEndDate);
                    if (memberId != null) careOrders = careOrders.Where(o => o.member_id == memberId);
                    if (staffId != null) careOrders = careOrders.Where(o => o.staff_id == staffId);
                    if (orderId != null) careOrders = careOrders.Where(o => o.id == orderId);
                    if (payOption != null)
                    {
                        string payOpt = payOption.Trim();
                        careOrders = careOrders.Where(o => o.pay_option == payOpt);
                    }
                    if (!allShops) careOrders = careOrders.Where(o => shopList.Contains(o.shop));
                    if (brandId != null)
                    {
                        int bid = brandId.Value;
                        careOrders = careOrders.Where(o => o.cares.Any(c => c.valid == 1 && !c.is_cancel && c.brand_id == bid));
                    }
                    if (isSummerCare != null)
                    {
                        bool summer = isSummerCare.Value;
                        careOrders = careOrders.Where(o => o.cares.Any(c => c.biz_type == "非雪季养护") == summer);
                    }
                    if (useCard != null)
                    {
                        bool wantCard = useCard.Value;
                        careOrders = careOrders.Where(o => (o.cares.Any(c => c.valid == 1 && c.use_card == true)
                            || _db.punchCardUsed.Any(u => u.order_id == o.id && u.valid)) == wantCard);
                    }
                    careOrders = careOrders
                        .WhereCommonOrderFilters("养护", isTest, isPackage, isEntertain, haveDiscount, haveWarranty, hasDeposit, keyword)
                        .Include(o => o.cares.Where(c => c.valid == 1)).ThenInclude(c => c.tasks.Where(t => t.valid == 1).OrderBy(t => t.sort))
                        .Include(o => o.cares.Where(c => c.valid == 1)).ThenInclude(c => c.careImages).ThenInclude(i => i.image)
                        .Include(o => o.payments).ThenInclude(p => p.staff)
                        .Include(o => o.payments).ThenInclude(p => p.refunds)
                        .Include(o => o.refunds)
                        .Include(o => o.discounts.Where(d => d.valid == 1))
                        .Include(o => o.staff)
                        .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts);
                    if (includeCareTaskStaff)
                        careOrders = careOrders.Include(o => o.cares.Where(c => c.valid == 1))
                            .ThenInclude(c => c.tasks.Where(t => t.valid == 1).OrderBy(t => t.sort))
                            .ThenInclude(t => t.staff);
                    orderList = await careOrders.OrderByDescending(o => o.id).AsSplitQuery().AsNoTracking().ToListAsync();
                    break;
                default:
                    orderList = await _db.order.Where(o => (o.biz_date.Date >= ((DateTime)startDate).Date && o.biz_date.Date <= ((DateTime)endDate).Date)
                            && (memberId == null || o.member_id == memberId) && (staffId == null || o.staff_id == staffId)
                            && (payOption == null || o.pay_option.Trim().Equals(payOption.Trim()))
                            && (allShops || shopList.Contains(o.shop.Trim())) && (type == null || o.type.Trim().Equals(type.Trim()))
                            && o.valid == 1 && (orderId == null || o.id == orderId))
                        .Include(o => o.fdOrders.Where(f => f.valid == 1)).ThenInclude(f => f.product).ThenInclude(p => p.category)
                        .Include(o => o.retails.Where(r => r.valid == 1))
                        .Include(o => o.cares.Where(c => c.valid == 1)).ThenInclude(c => c.tasks.Where(t => t.valid == 1).OrderBy(t => t.id))
                        .Include(o => o.rentals.Where(r => r.valid == 1)).ThenInclude(r => r.details.Where(d => d.valid == 1))
                        .Include(o => o.rentals.Where(r => r.valid == 1)).ThenInclude(r => r.rentItems.Where(r => r.valid == 1)).ThenInclude(i => i.logs)
                        .Include(o => o.payments).ThenInclude(p => p.staff)
                        .Include(o => o.payments).ThenInclude(p => p.refunds)
                        .Include(o => o.refunds)
                        .Include(o => o.discounts.Where(d => d.valid == 1))
                        .Include(o => o.guarantys.Where(g => g.valid == 1)).ThenInclude(g => g.guarantyPayments)//.ThenInclude(g => g.payment)
                        .Include(o => o.staff)
                        .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                        .OrderByDescending(o => o.id).AsSplitQuery().AsNoTracking().ToListAsync();

                    break;
            }

            foreach (var order in orderList) RecalculateRestaurantOutstanding(order);
            await FillCollectCodeIssuedAsync(orderList);
            if (isTest != null)
            {
                orderList = orderList.Where(o => o.is_test == ((bool)isTest ? 1 : 0)).ToList();
            }
            if (isEntertain != null)
            {
                orderList = orderList.Where(o => o.haveEntertain == isEntertain).ToList();
            }
            if (isPackage != null)
            {
                orderList = orderList.Where(o => o.is_package == ((bool)isPackage ? 1 : 0)).ToList();
            }
            if (isOnCredit != null)
            {
                orderList = orderList.Where(o => o.haveOnCredit == isOnCredit).ToList();
            }
            if (haveDiscount != null)
            {
                if (type == "餐饮")
                {
                    orderList = orderList.Where(o =>
                        ((o.discounts ?? new List<Discount>()).Any(d =>
                            d.valid == 1
                            && d.amount > 0
                            && (d.biz_type ?? "").Trim() != RestaurantOrderAppendService.EntertainDiscountType
                            && (d.biz_type ?? "").Trim() != RestaurantVoucherService.DiscountType)) == haveDiscount.Value
                    ).ToList();
                }
                else
                {
                    orderList = orderList.Where(o => o.haveDiscount == haveDiscount).ToList();
                }
            }
            if (status != null)
            {
                orderList = orderList.Where(o => o.orderStatus.Trim().Equals(status)).ToList();
            }
            if (rentStatus != null)
            {
                if (rentStatus == "临时订单")
                {
                    orderList = orderList.Where(o => o.rentProperties == null).ToList();
                }
                else
                {
                    // rentProperties.rentStatus 已内置 8 态判断（含未支付），直接匹配
                    orderList = orderList.Where(o => o.rentProperties?.rentStatus == rentStatus).ToList();
                }
            }
            if (haveWarranty != null)
            {
                orderList = orderList.Where(o => o.haveWarranty == haveWarranty).ToList();
            }
            if (keyword != null)
            {
                switch (type)
                {
                    case "租赁":
                        orderList = orderList.Where(o => (o.memo != null && o.memo.IndexOf(keyword) >= 0)
                            || o.rentals.Any(r => ((r.memo != null && r.memo.IndexOf(keyword) >= 0)
                                || r.rentItems.Any(i => i.memo != null && i.memo.IndexOf(keyword) >= 0 && i.valid == 1)
                                || r.details.Any(d => d.memo != null && d.memo.IndexOf(keyword) >= 0 && d.valid == 1)
                            )
                            )).ToList();
                        break;
                    case "养护":
                        orderList = orderList.Where(o => ((o.memo != null && o.memo.IndexOf(keyword) >= 0)
                            || o.cares.Any(c => (c.valid == 1 && c.memo != null && c.memo.IndexOf(keyword) >= 0)
                            || c.tasks.Any(t => t.valid == 1 && t.memo != null && t.memo.IndexOf(keyword) >= 0))
                        )).ToList();
                        break;
                    default:
                        break;
                }
            }
            return orderList;
        }
        [NonAction]
        public async Task<SnowmeetApi.Models.Order> UpdateOrder(SnowmeetApi.Models.Order order, int? memberId, int? staffId, string scene)
        {
            SnowmeetApi.Models.Order oriOrder = await GetOrder(order.id);
            // 万龙未关单订单、招待单和测试单不能由普通订单更新意外解除隐匿。
            if (oriOrder != null && WanlongDecemberShareService.Applies(oriOrder)
                && (oriOrder.closed == 0 || WanlongDecemberShareService.AlwaysHidden(oriOrder)
                    || WanlongDecemberShareService.AlwaysHidden(order)))
                order.hide = true;
            if (oriOrder != null && !oriOrder.hide && order.hide && WanlongDecemberShareService.IsWanlongRental(oriOrder)
                && await new WanlongDecemberShareService(_db).HasSucceededAutoShareAsync(oriOrder.id))
                order.hide = false;
            if (order.code == null && order.valid == 1)
            {
                await GenerateOrderCode(order);
            }
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Models.Order>(oriOrder, order, memberId, staffId, scene);
            foreach (CoreDataModLog log in logs)
            {
                await _db.coreDataModLog.AddAsync(log);
            }
            order.update_date = DateTime.Now;
            _db.order.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            _db.order.Entry(order).State = EntityState.Detached;
            return order;
        }
        [NonAction]
        public async Task<FdOrder> UpdateFdOrder(FdOrder fdOrder, int? memberId, int? staffId, string scene)
        {
            FdOrder oriFdOrder = await _db.fdOrder.Where(f => f.id == fdOrder.id).AsNoTracking().FirstOrDefaultAsync();
            if (oriFdOrder == null)
            {
                return null;
            }
            else
            {
                if (oriFdOrder.valid == 1 && fdOrder.valid == 0)
                {
                    List<Discount> discounts = await _db.discount.Where(d => d.biz_id == fdOrder.id && d.biz_type.Trim().Equals("餐饮")).ToListAsync();
                    for (int i = 0; i < discounts.Count; i++)
                    {
                        Discount discount = discounts[i];
                        discount.valid = 0;
                        discount.update_date = DateTime.Now;
                        _db.discount.Entry(discount).State = EntityState.Modified;
                    }
                }
            }
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<FdOrder>(oriFdOrder, fdOrder, memberId, staffId, scene);
            foreach (CoreDataModLog log in logs)
            {
                await _db.coreDataModLog.AddAsync(log);
            }
            fdOrder.update_date = DateTime.Now;
            _db.fdOrder.Entry(fdOrder).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return fdOrder;
        }
        [NonAction]
        public async Task<Retail> GetRetailDetail(int detailId)
        {
            return await _db.retail.FindAsync(detailId);
        }
        [NonAction]
        public async Task<Retail> UpdateRetail(Retail retail, int? memberId, int? staffId, string scene)
        {
            Retail oriRetail = await _db.retail.FindAsync(retail.id);
            List<CoreDataModLog> logs = Retail.GetUpdateDifferenceLog(oriRetail, retail, memberId, staffId, scene);
            foreach (CoreDataModLog log in logs)
            {
                await _db.coreDataModLog.AddAsync(log);
            }
            oriRetail.update_date = DateTime.Now;
            _db.retail.Entry(oriRetail).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return oriRetail;
        }
        [NonAction]
        public async Task GenerateOrderCode(SnowmeetApi.Models.Order order)
        {
            ApiResult<List<Models.Shop>> shopResult = (ApiResult<List<Models.Shop>>)((OkObjectResult)(await GetShops()).Result).Value;
            string shopCode = "WZ";
            for (int i = 0; i < shopResult.data.Count; i++)
            {
                if (shopResult.data[i].name.Trim().Equals(order.shop.Trim()))
                {
                    shopCode = shopResult.data[i].code.Trim();
                    break;
                }
            }
            string bizCode = "";
            switch (order.type.Trim())
            {
                case "零售":
                    bizCode = "LS";
                    break;
                case "养护":
                    bizCode = "YH";
                    break;
                case "雪票":
                    bizCode = "XP";
                    break;
                case "租赁":
                    bizCode = "ZL";
                    break;
                case "餐饮":
                    bizCode = "CY";
                    break;
                case "聚合":
                    bizCode = "JH";
                    break;
                default:
                    bizCode = "WZ";
                    break;
            }
            string dateStr = order.create_date.ToString("yyMMdd");
            string orderCode = shopCode + "_" + bizCode + "_" + dateStr + "_";
            List<SnowmeetApi.Models.Order> orders = await _db.order.Where(o => o.code.StartsWith(orderCode))
                .AsNoTracking().ToListAsync();
            orderCode += (orders.Count + 1).ToString().PadLeft(5, '0');
            order.code = orderCode;
        }
        [NonAction]
        public async Task<bool> CheckRetailMi7CodeUnique(SnowmeetApi.Models.Order order)
        {
            bool valid = true;
            for (int i = 0; order.retails != null && i < order.retails.Count; i++)
            {
                Retail retail = order.retails[i];
                if (retail.mi7_code != null)
                {
                    List<Retail> retails = await _db.retail.Include(r => r.order)
                        .Where(r => r.mi7_code.Equals(retail.mi7_code.Trim()) && r.valid == 1)
                        .AsNoTracking().ToListAsync();
                    for (int j = 0; j < retails.Count; j++)
                    {

                        if ((retails[j].order != null && retails[j].order.valid == 1) || retails[j].order == null)
                        {
                            valid = false;
                            break;
                        }
                    }
                }
            }
            return valid;
        }
        [NonAction]
        public async Task CancelOrder(SnowmeetApi.Models.Order order, int? staffId, int? memberId, string scene)
        {
            if (await CareCardSaleService.IsLinkedRetailAsync(_db, order.id)
                || await CareCardSaleService.IsLinkedCareAsync(_db, order.id))
                throw new InvalidOperationException("关联购卡订单不能单独删除，请保留购卡记录并按件取消养护");
            order.valid = 0;
            order.update_date = DateTime.Now;
            _db.order.Entry(order).State = EntityState.Modified;
            for (int i = 0; order.retails != null && i < order.retails.Count; i++)
            {
                Retail retail = order.retails[i];
                retail.valid = 0;
                retail.update_date = DateTime.Now;
                _db.retail.Entry(retail).State = EntityState.Modified;
            }
            for (int i = 0; order.payments != null && i < order.payments.Count; i++)
            {
                OrderPayment payment = order.payments[i];
                payment.valid = 0;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
            }
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "order",
                field_name = null,
                key_value = order.id,
                scene = scene,
                member_id = memberId,
                staff_id = staffId,
                trace_id = (DateTime.Now - DateTime.Parse("1970-1-1")).Ticks,
                is_manual = 1,
                manual_memo = "删除订单",
                create_date = DateTime.Now
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Shop>>>> GetShops()
        {
            List<Models.Shop> shopList = await _db.shop.OrderBy(s => s.sort).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<Models.Shop>>()
            {
                data = shopList,
                code = 0,
                message = ""
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<SnowmeetApi.Models.Order>>>> GetRetailOrders(string staffSessionKey, int? orderId,
            DateTime? startDate = null, DateTime? endDate = null, string? shop = null, string? status = null, string? mi7Num = null,
            string? cell = null, string? mi7OrderId = null, bool onlyMine = false, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, staffSessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(staffSessionKey, sessionType);
            if (mi7Num != null && mi7Num.Trim().Equals("紧急开单"))
            {
                mi7Num = "未填";
            }
            List<SnowmeetApi.Models.Order> orders = await GetRetailOrders(orderId, startDate, endDate, shop, mi7Num, cell, mi7OrderId);
            if (onlyMine)
            {
                orders = orders.Where(o => o.staff_id == staff.id).ToList();
            }
            if (status != null)
            {
                if (status.Trim().Equals("支付完成"))
                {
                    orders = orders.Where(o => o.paymentStatus.Trim().Equals(status)
                        || o.paymentStatus.Trim().Equals("无需支付")).ToList();
                }
                else
                {
                    orders = orders.Where(o => o.paymentStatus.Trim().Equals(status)).ToList();
                }
            }
            SnowmeetApi.Models.Order.RendOrderList(orders);
            return new ApiResult<List<SnowmeetApi.Models.Order>>()
            {
                code = 0,
                message = "",
                data = orders
            };
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<SnowmeetApi.Models.Order>>> GetRetailOrder(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(0, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            MemberController _memberHelper = new MemberController(_db, _config);
            Models.Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            List<SnowmeetApi.Models.Order> orderList = await GetRetailOrders(orderId, null, null, null, null, null, null);
            SnowmeetApi.Models.Order? order = (orderList != null && orderList.Count > 0) ? orderList[0] : null;
            if (order == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "订单不存在。",
                    data = null
                });
            }
            else
            {
                if (staff != null || order.member_id == member.id)
                {
                    SnowmeetApi.Models.Order.RendOrder(order);
                    return Ok(new ApiResult<object?>()
                    {
                        code = 0,
                        message = "",
                        data = order
                    });
                }
                else
                {
                    return Ok(new ApiResult<object?>()
                    {
                        code = 1,
                        message = "没有权限",
                        data = null
                    });
                }
            }
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<SnowmeetApi.Models.Order>>> UpdateOrderByStaff([FromBody] SnowmeetApi.Models.Order order,
            [FromQuery] string scene, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            if (await CareCardSaleService.IsLinkedRetailAsync(_db, order.id)
                || await CareCardSaleService.IsLinkedCareAsync(_db, order.id))
                return Ok(new ApiResult<Models.Order> { code = 1, message = "关联购卡订单已提交，不能直接覆盖金额或归属", data = null });
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            scene = Util.UrlDecode(scene);
            switch (scene)
            {
                case "餐厅下单":
                    if (order.dealed == 1 && order.valid == 1 && order.pay_flow_status == null)
                    {
                        CoreDataModLog log = new CoreDataModLog()
                        {
                            table_name = "Order",
                            field_name = "OrderState",
                            key_value = order.id,
                            prev_value = null,
                            current_value = Models.Order.OrderStatus.已下单.ToString(),
                            staff_id = null,
                            is_manual = 1,
                            scene = scene,
                            create_date = DateTime.Now
                        };
                        await _db.coreDataModLog.AddAsync(log);
                        await _db.SaveChangesAsync();
                    }
                    break;
                default:
                    break;
            }
            await KeepStoredTestFlagAsync(order);
            order = await UpdateOrder(order, null, staff.id, scene);
            return Ok(new ApiResult<SnowmeetApi.Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<FdOrder>>> UpdateFdOrderByStaff([FromBody] FdOrder fdOrder,
            [FromQuery] string scene, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            scene = Util.UrlDecode(scene);
            fdOrder = await UpdateFdOrder(fdOrder, null, staff.id, scene);
            return Ok(new ApiResult<SnowmeetApi.Models.FdOrder>()
            {
                code = 0,
                message = "",
                data = fdOrder
            });
        }
        [HttpGet("{detailId}")]
        public async Task<ActionResult<ApiResult<Retail?>>> GetRetailDetail(int detailId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(0, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Retail retail = await GetRetailDetail(detailId);
            LogController _logHelper = new LogController(_db);

            if (retail == null)
            {
                return Ok(new ApiResult<Retail?>()
                {
                    code = 1,
                    message = "记录不存在",
                    data = null
                });
            }
            else
            {
                retail.logs = await _logHelper.GetSimpleLogs("retail", retail.id);
                return Ok(new ApiResult<Retail?>()
                {
                    code = 0,
                    message = "",
                    data = retail
                });
            }
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<Retail>>> UpdateRetail([FromBody] Retail retail, string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            scene = Util.UrlDecode(scene);
            retail = await UpdateRetail(retail, null, staff.id, scene);
            return Ok(new ApiResult<SnowmeetApi.Models.Retail>()
            {
                code = 0,
                message = "",
                data = retail
            });
        }

        [HttpGet]
        public async Task<ActionResult<OrderPayment>> CreateUnipayOrder(double amount, string? sessionKey = null, string? sessionType = null)
        {
            int? memberId = null;
            string? openId = null;
            string payMethod = "支付宝";
            if (sessionKey != null)
            {
                MemberController _memberHelper = new MemberController(_db, _config);
                Models.Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
                memberId = member.id;
                openId = member.wechatMiniOpenId;
                payMethod = "微信支付";
            }
            Models.Order order = new Models.Order()
            {
                id = 0,
                shop = "崇礼旗舰店",
                type = "聚合",
                member_id = memberId,
                total_amount = amount,
                paying_amount = amount,
                valid = 1,
                biz_date = DateTime.Now
            };
            await GenerateOrderCode(order);
            OrderPayment payment = new OrderPayment()
            {
                id = 0,
                order_id = order.id,
                amount = amount,
                valid = 1,
                pay_method = payMethod,
                out_trade_no = order.code + "_ZF_01"
            };
            order.payments = new List<OrderPayment>();
            order.payments.Add(payment);
            await _db.order.AddAsync(order);
            await _db.SaveChangesAsync();
            if (payMethod == "支付宝")
            {
                AliController _aH = new AliController(_db, _config, _http);
                payment = await _aH.GetPaymentQrCodeUrl(payment, order);
            }
            else
            {
                order.member_id = memberId;
                payment.open_id = openId;

                TenpayController _tH = new TenpayController(_db, _config, _http);
                payment = await _tH.TenpayRequest(payment, order, false);

            }
            return Ok(payment);
        }
        // isTest：店员在顾客信息页勾了「这是测试订单」，订单记为测试单（is_test=1）
        [HttpPost]
        public async Task<ActionResult<ApiResult<SnowmeetApi.Models.Order?>>> PlaceOrder([FromBody] SnowmeetApi.Models.Order order,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid",
            [FromQuery] bool isTest = false, [FromQuery] int? receptCheckinId = null)
        {
            if (order.id != 0 && await CareCardSaleService.HasDraftAsync(_db, order.id))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "本单包含养护购卡，请通过购卡结算入口提交", data = null });
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            MemberController _memberHelper = new MemberController(_db, _config);
            Models.Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (staff != null && staff.title_level >= 100)
            {
                order.staff_id = staff.id;
            }
            else if (member != null && order.member_id == null)
            {
                order.member_id = member.id;
            }
            // 「已核验本人」由后端定，不采信前端带来的值：开单前扫码报到验证过本人的，订单一生成就是 1
            bool verified = false;
            int? checkinId = null;
            if (staff != null && staff.title_level >= 100)
            {
                (_, verified, checkinId) = await new QrCodeController(_db, _config, _http)
                    .ResolveReceptOrderVerified(order, staff.id);
            }
            order.wechat_unverified = verified;
            order.recepting = 0;
            order.valid = 1;
            order.biz_date = DateTime.Now;
            order.create_date = DateTime.Now;
            if (WanlongDecemberShareService.Applies(order)) order.hide = true;
            if (order.shop == null || order.shop.Trim().Equals(""))
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "店铺不能为空",
                    data = null
                });
            }

            if (order.sub_type != "雪季初临时订单")
            {
                switch (order.type)
                {
                    case "零售":
                        if (!await CheckRetailMi7CodeUnique(order))
                        {
                            return new ApiResult<SnowmeetApi.Models.Order?>()
                            {
                                code = 1,
                                message = "七色米订单号重复",
                                data = null
                            };
                        }
                        for (int i = 0; i < order.retails.Count; i++)
                        {
                            Retail retail = order.retails[i];
                            retail.valid = 1;
                            if (retail.retail_type == null)
                            {
                                retail.retail_type = "零售";
                            }
                            // 关联了商品目录（如次卡类 SKU）的行：价格由服务端从 Product.sale_price 取，
                            // 不信任客户端传来的 deal_price/sale_price——只影响带 product_id 的行，
                            // 现有"店员手输价格"的零售单（product_id 为空）行为不变。
                            if (retail.product_id != null)
                            {
                                Product product = await _db.product.Where(p => p.id == retail.product_id
                                    && p.valid == 1 && p.on_shelves == 1).AsNoTracking().FirstOrDefaultAsync();
                                if (product == null)
                                {
                                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "商品不存在或已下架", data = null });
                                }
                                retail.deal_price = product.sale_price;
                                retail.sale_price = product.sale_price;
                                if (retail.order_type == null)
                                {
                                    retail.order_type = "租赁附加";
                                }
                            }
                        }
                        break;
                    case "养护":
                        CareController _careHelper = new CareController(_db, _config, _http);
                        double total = 0;
                        for (int i = 0; i < order.cares.Count; i++)
                        {
                            order.biz_date = DateTime.Now;
                            Care care = order.cares[i];
                            Product product = await _careHelper.GetProduct(order.shop, care);

                            if (product == null || care.warranty || care.entertain )
                            {
                                care.common_charge = 0;
                            }
                            else
                            {
                                care.common_charge = product.sale_price;
                                if (care.ticket_code != null && care.ticket_code.Trim() != "")
                                {
                                    Ticket ticket = await _db.ticket.Where(t => t.code == care.ticket_code && t.valid == 1 && t.used == 0)
                                        .Include(t => t.template).ThenInclude(p => p.productTicketTemplates).ThenInclude(p => p.product)
                                        .AsNoTracking().FirstOrDefaultAsync();
                                    if (ticket != null)
                                    {
                                        ProductTicketTemplate productTicketTemplate = ticket.template.productTicketTemplates
                                            .Where(p => p.product_id == product.id || p.product_id == 0).FirstOrDefault();
                                        if (productTicketTemplate != null)
                                        {
                                            if (productTicketTemplate.fixed_price != null)
                                            {
                                                care.common_charge = (double)productTicketTemplate.fixed_price;
                                            }
                                           
                                        }
                                    }
                                    _db.ticket.Entry(ticket).State = EntityState.Detached;
                                    

                                }
                            }
                            if (care.summer != null)
                            {
                                care.biz_type = "非雪季养护";
                            }
                            total += (care.common_charge + care.repair_charge - care.discount - care.ticket_discount);
                        }

                        order.total_amount = total;
                        order.paying_amount = total;
                        if (total == 0)
                        {
                            order.dealed = 1;
                        }
                        for (int i = 0; order.cares != null && i < order.cares.Count; i++)
                        {
                            Care care = order.cares[i];
                            care.member_pick_date = care.member_pick_date.HasValue
                                ? care.member_pick_date.Value.Date
                                : (care.urgent == 1 ? DateTime.Now.Date : DateTime.Now.Date.AddDays(1));
                        }
                        break;

                    default:
                        break;
                }
            }

 
            // 店员勾了「这是测试订单」也记为测试单；顾客自己下单不认这个参数
            bool staffMarkedTest = isTest && staff != null && staff.title_level >= 100;
            if (staffMarkedTest || order.staff_id == 28 || order.staff_id == 31 || order.staff_id == 34)
            {
                order.is_test = 1;
            }
            else
            {
                order.is_test = 0;
            }

            await using var receptTransaction = staff != null && staff.title_level >= 100 && receptCheckinId != null
                && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            bool linkedReceptMember = false;
            if (staff != null && staff.title_level >= 100 && receptCheckinId != null)
            {
                try { linkedReceptMember = await new ReceptOrderMemberService(_db).PrepareAsync(order, staff.id, receptCheckinId); }
                catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
                if (linkedReceptMember)
                {
                    (_, verified, checkinId) = await new QrCodeController(_db, _config, _http)
                        .ResolveReceptOrderVerified(order, staff.id);
                    order.wechat_unverified = verified;
                }
            }
            await GenerateOrderCode(order);
            await _db.order.AddAsync(order);


            CoreDataModLog log = new CoreDataModLog()
            {
                table_name = "Order",
                field_name = "OrderState",
                key_value = order.id,
                prev_value = null,
                current_value = Models.Order.OrderStatus.待生成.ToString(),
                // 顾客自助下单（如自己买次卡）时会话里没有 staff，这里必须可空取值。
                // 写死 staff.id 会让顾客侧 PlaceOrder 直接 NRE 500——本方法开头就已经允许
                // "staff 为空、member 非空"的顾客分支了，日志这里却没跟上。
                staff_id = staff?.id,
                is_manual = 1,
                scene = "开单",
                create_date = DateTime.Now
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            if (linkedReceptMember)
            {
                await _db.coreDataModLog.AddAsync(ReceptOrderMemberService.ChangeLog(order.id, order.member_id!.Value, staff!.id, receptCheckinId!.Value));
                await _db.SaveChangesAsync();
            }
            if (verified)
            {
                await _db.coreDataModLog.AddAsync(OrderVerifiedRules.ChangeLog(order.id, true, staff.id, checkinId));
                await _db.SaveChangesAsync();
            }
            for (int i = 0; order.cares != null && i < order.cares.Count; i++)
            {
                if (order.cares[i].discount > 0)
                {
                    Discount discount = new Discount()
                    {
                        id = 0,
                        order_id = order.id,
                        biz_type = "养护",
                        biz_id = order.cares[i].id,
                        amount = order.cares[i].discount,
                        valid = 1,
                        staff_id = order.staff_id,
                        create_date = DateTime.Now
                    };
                    await _db.discount.AddAsync(discount);
                }
                if (order.cares[i].ticket_discount > 0)
                {
                    Discount discount = new Discount()
                    {
                        id = 0,
                        order_id = order.id,
                        biz_type = "养护",
                        biz_id = order.cares[i].id,
                        amount = order.cares[i].discount,
                        valid = 1,
                        staff_id = order.staff_id,
                        ticket_code = order.cares[i].ticket_code,
                        create_date = DateTime.Now
                    };
                    await _db.discount.AddAsync(discount);
                }

            }
            await _db.SaveChangesAsync();
            if (receptTransaction != null) await receptTransaction.CommitAsync();
            if (order.paying_amount == 0 && order.type == "养护")
            {
                _db.order.Entry(order).State = EntityState.Detached;
                for (int i = 0; i < order.cares.Count; i++)
                {
                    _db.care.Entry(order.cares[i]).State = EntityState.Detached;
                }
                // 0 元单没有支付回调，生效即在此处收口 → 会员空姓名/性别在这里补（见 SupplementMemberProfileFromOrder）
                await SupplementMemberProfileFromOrder(order);
                CareController _careHelper = new CareController(_db, _config, _http);
                await _careHelper.EffectCareOrder(order.id);
                order = await GetOrder(order.id);
            }

            return Ok(new ApiResult<SnowmeetApi.Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<SnowmeetApi.Models.Order?>>> CancelOrder(int orderId,
            string scene, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            if (await CareCardSaleService.IsLinkedRetailAsync(_db, orderId)
                || await CareCardSaleService.IsLinkedCareAsync(_db, orderId))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "关联购卡订单不能单独删除，请按件取消养护", data = null });
            scene = Util.UrlDecode(scene);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff.title_level < 100)
            {
                return Ok(new ApiResult<SnowmeetApi.Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            SnowmeetApi.Models.Order order = await _db.order.FindAsync(orderId);
            order.retails = await _db.order.Entry(order).Collection(o => o.retails).Query().ToListAsync();
            order.payments = await _db.order.Entry(order).Collection(o => o.payments).Query().ToListAsync();
            if (!order.canDelete)
            {
                return Ok(new ApiResult<SnowmeetApi.Models.Order?>()
                {
                    code = 1,
                    message = "订单不支持取消",
                    data = null
                });
            }
            await CancelOrder(order, staff.id, null, scene);
            SnowmeetApi.Models.Order.RendOrder(order);
            return Ok(new ApiResult<SnowmeetApi.Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<SnowmeetApi.Models.Order>>>> GetOrdersByStaff(int? orderId,
            string? shop, string? type, string? subType, DateTime? startDate, DateTime? endDate, string sessionKey,
            string? payOption, string sessionType = "wechat_mini_openid", bool? isTest = null, bool? isEntertain = null,
            bool? isPackage = null, bool? isOnCredit = null, bool? haveDiscount = null, string? status = null, string? cell = null,
            bool? haveWarranty = null, string? retailType = null, string? keyword = null, bool? isSummerCare = null,
            int? rentCategoryId = null, string? rentItemName = null, bool? useCard = null, string? rentStatus = null,
            bool includeCareTaskStaff = false)
        {
            shop = shop == null ? null : Util.UrlDecode(shop);
            type = type == null ? null : Util.UrlDecode(type);
            subType = subType == null ? null : Util.UrlDecode(subType);
            sessionKey = Util.UrlDecode(sessionKey);
            payOption = payOption == null ? null : Util.UrlDecode(payOption);
            status = status == null ? null : Util.UrlDecode(status);
            cell = cell == null ? null : Util.UrlDecode(cell);
            retailType = retailType == null ? null : Util.UrlDecode(retailType);
            keyword = keyword == null ? null : Util.UrlDecode(keyword);
            if (keyword != null && keyword.Trim() == "")
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "关键词不能为空",
                    data = null
                });
            }
            //startDate = DateTime.Parse("2025-10-27");
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "不是管理员",
                    data = null
                });
            }
            if (type == "养护" && ((DateTime)startDate).Date < DateTime.Parse("2025-11-01"))
            {
                //startDate = DateTime.Parse("2025-11-01");
            }
            List<SnowmeetApi.Models.Order> orders = await GetCommonOrders(orderId, shop, null, null, type, startDate, endDate, payOption,
            isTest, isEntertain, isPackage, isOnCredit, haveDiscount, status, null, null, haveWarranty, retailType, keyword, isSummerCare,
            rentCategoryId, rentItemName, useCard, cell, rentStatus, includeCareTaskStaff: includeCareTaskStaff);
            List<SnowmeetApi.Models.Order> newOrders = OrderQueryRules.FilterByCustomerCellSuffix(orders, cell);
            // 零售订单列表不显示「顾客自助买卡、还没付款」的单（腾讯安全检测天天下的待支付单）；已付款的照常显示。
            // 只加在员工列表接口上：GetCommonOrders 不动（会员自己查订单也走它）。
            if (type == "零售")
            {
                newOrders = OrderQueryRules.ExcludeUnpaidSelfServiceCardOrders(newOrders);
            }

            if (newOrders.Any(o => o.cares != null && o.cares.Count > 0))
            {
                await CareEquipmentMergeService.ApplyAsync(_db, newOrders.Where(o => o.cares != null).SelectMany(o => o.cares!));
            }

            SnowmeetApi.Models.Order.RendOrderList(newOrders);
            return Ok(new ApiResult<List<SnowmeetApi.Models.Order>>()
            {
                code = 0,
                message = "",
                data = newOrders
            });
        }
        public class PagedOrderResult
        {
            public List<SnowmeetApi.Models.Order> items { get; set; } = new();
            public int total { get; set; } = 0;
            public double? totalEarnAmount { get; set; }
            public double? totalDepositEarnAmount { get; set; }
            public double? totalActualEarnAmount { get; set; }
            public double? totalChargeAmount { get; set; }
            public double? totalCardAmount { get; set; }
            public double? totalDiscountAmount { get; set; }
            public double? totalRefundAmount { get; set; }
            // 退款前口径给新版养护列表；旧客户端仍使用原有跳过全额退款的字段。
            public double? careChargeBeforeRefundAmount { get; set; }
            public double? careCardBeforeRefundAmount { get; set; }
            public double? careDiscountBeforeRefundAmount { get; set; }
            public decimal? restaurantTotalAmount { get; set; }
            public decimal? restaurantDiscountAmount { get; set; }
            public decimal? restaurantEntertainAmount { get; set; }
            public decimal? restaurantEarnAmount { get; set; }
            public decimal? restaurantPaidAmount { get; set; }
            public decimal? restaurantRefundAmount { get; set; }
            public decimal? restaurantBalanceAmount { get; set; }
            public decimal? restaurantOnAccountUnsettledAmount { get; set; }
            public bool? depositFilterApplied { get; set; }

            public static PagedOrderResult Create(List<SnowmeetApi.Models.Order> filtered, int pageIndex, int pageSize, bool includeEarnTotal)
            {
                return new PagedOrderResult
                {
                    total = filtered.Count,
                    totalEarnAmount = includeEarnTotal ? filtered.Sum(o => o.totalEarnAmount) : null,
                    items = filtered.OrderByDescending(o => o.biz_date)
                        .ThenByDescending(o => o.create_date)
                        .ThenByDescending(o => o.id)
                        .Skip((pageIndex - 1) * pageSize).Take(pageSize).ToList()
                };
            }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<PagedOrderResult>>> GetOrdersByStaffPaged(int? orderId,
            string? shop, string? type, string? subType, DateTime? startDate, DateTime? endDate, string sessionKey,
            string? payOption, string sessionType = "wechat_mini_openid", bool? isTest = null, bool? isEntertain = null,
            bool? isPackage = null, bool? isOnCredit = null, bool? haveDiscount = null, string? status = null, string? cell = null,
            bool? haveWarranty = null, string? retailType = null, string? keyword = null, bool? isSummerCare = null,
            int? rentCategoryId = null, string? rentItemName = null, bool? useCard = null, string? rentStatus = null,
            string? hasRetail = null, int pageIndex = 1, int pageSize = 10, bool crossShopOnly = false, int? brandId = null,
            bool? hasDeposit = null, bool? hasMeituanGift = null, bool? hasVoucher = null, bool? hasGrantedCoupon = null, string? onAccountStatus = null)
        {
            shop = shop == null ? null : Util.UrlDecode(shop);
            if (crossShopOnly && string.IsNullOrWhiteSpace(shop)) shop = null;
            type = type == null ? null : Util.UrlDecode(type);
            subType = subType == null ? null : Util.UrlDecode(subType);
            sessionKey = Util.UrlDecode(sessionKey);
            payOption = payOption == null ? null : Util.UrlDecode(payOption);
            status = status == null ? null : Util.UrlDecode(status);
            cell = cell == null ? null : Util.UrlDecode(cell);
            retailType = retailType == null ? null : Util.UrlDecode(retailType);
            keyword = keyword == null ? null : Util.UrlDecode(keyword);
            hasRetail = hasRetail == null ? null : Util.UrlDecode(hasRetail);
            if (keyword != null && keyword.Trim() == "")
            {
                return Ok(new ApiResult<PagedOrderResult>()
                {
                    code = 1,
                    message = "关键词不能为空",
                    data = null
                });
            }
            bool? hasRetailFilter = null;
            if (!string.IsNullOrWhiteSpace(hasRetail))
            {
                string hasRetailNorm = hasRetail.Trim().ToLower();
                if (hasRetailNorm == "1")
                {
                    hasRetailFilter = true;
                }
                else if (hasRetailNorm == "0")
                {
                    hasRetailFilter = false;
                }
                else if (hasRetailNorm == "true" || hasRetailNorm == "false")
                {
                    hasRetailFilter = bool.Parse(hasRetailNorm);
                }
                else
                {
                    return Ok(new ApiResult<PagedOrderResult>()
                    {
                        code = 1,
                        message = "hasRetail 仅支持 true/false/1/0",
                        data = null
                    });
                }
            }
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<PagedOrderResult>()
                {
                    code = 1,
                    message = "不是管理员",
                    data = null
                });
            }
            if (brandId != null)
            {
                Brand? brandRow = await _db.brand.AsNoTracking().FirstOrDefaultAsync(b => b.id == brandId.Value);
                if (brandRow == null)
                {
                    return Ok(new ApiResult<PagedOrderResult>() { code = 1, message = "品牌不存在", data = null });
                }
                if (brandRow.hidden && staff.title_level < 300)
                {
                    return Ok(new ApiResult<PagedOrderResult>() { code = 1, message = "没有权限", data = null });
                }
            }
            List<SnowmeetApi.Models.Order> orders = await GetCommonOrders(orderId, shop, null, null, type, startDate, endDate, payOption,
                isTest, isEntertain, isPackage, isOnCredit, haveDiscount, status, null, null, haveWarranty, retailType, keyword, isSummerCare,
                rentCategoryId, rentItemName, useCard, cell, rentStatus, hasRetailFilter, crossShopOnly, brandId: brandId, hasDeposit: hasDeposit);
            List<SnowmeetApi.Models.Order> filtered = OrderQueryRules.FilterByCustomerCellSuffix(orders, cell);
            // 与订单列表的「储值」标签保持同一口径，并在分页及全结果汇总之前筛选。
            if (hasDeposit != null)
                filtered = filtered.Where(o => (o.payments ?? new List<OrderPayment>()).Any(p => p.valid == 1
                    && p.status == "支付成功" && p.pay_method == "储值支付") == hasDeposit.Value).ToList();
            // 同 GetOrdersByStaff：零售列表不显示「顾客自助买卡、还没付款」的单
            if (type == "零售")
            {
                filtered = OrderQueryRules.ExcludeUnpaidSelfServiceCardOrders(filtered);
            }
            if (hasVoucher != null)
            {
                filtered = filtered.Where(o => ((o.discounts ?? new List<Discount>())
                    .Any(d => d.valid == 1 && (d.biz_type ?? "").Trim() == RestaurantVoucherService.DiscountType)) == hasVoucher.Value).ToList();
            }
            Dictionary<int, MeituanOrderListSummary>? prefetchedMeituanSummaries = null;
            if (type == "餐饮" && hasMeituanGift != null && filtered.Count > 0)
            {
                prefetchedMeituanSummaries = await new SnowmeetApi.Services.Fnb.MeituanOrderViewService(_db)
                    .GetListSummariesAsync(filtered.Select(o => o.id));
                filtered = filtered.Where(o =>
                    ((prefetchedMeituanSummaries.TryGetValue(o.id, out var ms) && ms.hasGift)
                     || (o.discounts ?? new List<Discount>()).Any(d => d.valid == 1 && (d.biz_type ?? "").Trim() == SnowmeetApi.Services.Fnb.RestaurantDiscountService.GiftBizType))
                    == hasMeituanGift.Value).ToList();
            }
            HashSet<int>? prefetchedGrantedCouponOrderIds = null;
            if ((type == "养护" || type == "租赁") && hasGrantedCoupon != null && filtered.Count > 0)
            {
                prefetchedGrantedCouponOrderIds = await new FoodVoucherService(_db, _config, _http)
                    .GetOrderIdsWithGrantedCouponsAsync(filtered);
                filtered = filtered.Where(o =>
                    prefetchedGrantedCouponOrderIds.Contains(o.id) == hasGrantedCoupon.Value).ToList();
            }
            if (type == "餐饮" && !string.IsNullOrWhiteSpace(onAccountStatus))
            {
                string oaFilter = onAccountStatus.Trim().ToLowerInvariant();
                filtered = oaFilter switch
                {
                    "unsettled" => filtered.Where(o => (o.pay_option ?? "").Trim() == "挂账" && o.closed == 0 && (o.paying_amount ?? 0) > 0).ToList(),
                    "settled" => filtered.Where(o => (o.pay_option ?? "").Trim() == "挂账" && o.closed == 0 && (o.paying_amount ?? 0) <= 0).ToList(),
                    "on_account" => filtered.Where(o => (o.pay_option ?? "").Trim() == "挂账").ToList(),
                    "normal" => filtered.Where(o => (o.pay_option ?? "").Trim() != "挂账").ToList(),
                    _ => filtered
                };
            }
            PagedOrderResult result = PagedOrderResult.Create(filtered, pageIndex, pageSize, type == "养护");
            result.depositFilterApplied = hasDeposit != null ? true : null;
            if (type == "餐饮")
            {
                static decimal Money(double value) => Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);
                decimal total = 0, discount = 0, entertain = 0, paid = 0, refunded = 0, onAccountUnsettled = 0;
                foreach (var order in filtered)
                {
                    decimal orderAmount = Money(order.total_amount);
                    decimal orderDiscount = order.discounts.Where(d => d.valid == 1 && d.biz_type != RestaurantOrderAppendService.EntertainDiscountType)
                        .Sum(d => Money(d.amount));
                    total += orderAmount;
                    discount += orderDiscount;
                    paid += Money(order.paidAmount);
                    refunded += Money(order.refundAmount);
                    if ((order.pay_option ?? "").Trim() == "挂账" && order.closed == 0)
                    {
                        decimal rem = Math.Max(0m, Money(order.totalCharge) - Money(order.surplusAmount));
                        onAccountUnsettled += rem;
                    }
                    if (order.entertain == 1)
                    {
                        var waivers = order.discounts.Where(d => d.valid == 1 && d.biz_type == RestaurantOrderAppendService.EntertainDiscountType).ToList();
                        entertain += waivers.Count > 0 ? waivers.Sum(d => Money(d.amount)) : Math.Max(0m, orderAmount - orderDiscount);
                    }
                    else
                    {
                        // 旧餐饮订单的招待记在菜品上，菜品减免从已加载的订单减免记录取。
                        foreach (var fd in order.fdOrders.Where(f => f.valid == 1 && (f.order_type ?? "").Trim() == "招待"))
                        {
                            decimal itemDiscount = order.discounts.Where(d => d.valid == 1 && d.biz_type == "餐饮" && d.biz_id == fd.id)
                                .Sum(d => Money(d.amount));
                            entertain += Math.Max(0m, Money(fd.unit_price * fd.count) - itemDiscount);
                        }
                    }
                }
                result.restaurantTotalAmount = total;
                result.restaurantDiscountAmount = discount;
                result.restaurantEntertainAmount = entertain;
                result.restaurantEarnAmount = paid - refunded;
                result.restaurantPaidAmount = paid;
                result.restaurantRefundAmount = refunded;
                result.restaurantBalanceAmount = paid - refunded;
                result.restaurantOnAccountUnsettledAmount = onAccountUnsettled;
            }
            List<SnowmeetApi.Models.Order> paged = result.items;
            // 标记本页订单是否用过次卡（punch_card_used 有有效记录）→ 列表「卡」标签
            List<int> pagedIds = paged.Select(o => o.id).ToList();
            if (type == "餐饮" && pagedIds.Count > 0)
            {
                var lines = await _db.restaurantOrder.AsNoTracking().Where(r => pagedIds.Contains(r.order_id) && !r.deleted)
                    .OrderByDescending(r => r.is_original).ThenBy(r => r.id).ToListAsync();
                var linesByOrder = lines.ToLookup(r => r.order_id);
                var meituanSummaries = prefetchedMeituanSummaries
                    ?? await new SnowmeetApi.Services.Fnb.MeituanOrderViewService(_db).GetListSummariesAsync(pagedIds);
                foreach (var order in paged)
                {
                    order.restaurantLines = linesByOrder[order.id].ToList();
                    order.restaurantInfo = order.restaurantLines.FirstOrDefault();
                    if (meituanSummaries.TryGetValue(order.id, out var ms)) order.meituanSummary = ms;
                }
            }
            List<int> punchOrderIds = await _db.punchCardUsed
                .Where(u => u.valid && pagedIds.Contains(u.order_id))
                .AsNoTracking().Select(u => u.order_id).Distinct().ToListAsync();
            for (int i = 0; i < paged.Count; i++)
            {
                paged[i].usePunchCard = punchOrderIds.Contains(paged[i].id);
            }
            if ((type == "养护" || type == "租赁") && paged.Count > 0)
            {
                var grantedCouponIds = prefetchedGrantedCouponOrderIds
                    ?? await new FoodVoucherService(_db, _config, _http).GetOrderIdsWithGrantedCouponsAsync(paged);
                for (int i = 0; i < paged.Count; i++)
                {
                    paged[i].hasGrantedCoupon = grantedCouponIds.Contains(paged[i].id);
                }
            }
            // 养护订单列表「新」标识：该顾客第一次下有效养护订单的那一单
            if (type == "养护")
            {
                HashSet<int> pagedIdSet = pagedIds.ToHashSet();
                List<SnowmeetApi.Models.Order> amountOrders = filtered
                    .Where(o => pagedIdSet.Contains(o.id)
                        || ((!isEntertain.GetValueOrDefault() || o.dealed == 1) && !CareAmountRules.ShouldSkipOrderAmounts(o, includeRefundedAmounts: true)))
                    .ToList();
                await CareProxyDepositService.FillAsync(_db, paged);
                await MarkNewCareCustomersAsync(paged);
                // 每件装备的「金额」「减免」（招待 / 质保的装备也要显示：按所做项目算标准价，减免到 0 元）
                // 除了本页展示用，也给全部筛选结果里的有效单填充，用来汇总全结果集的「应收」「减免」
                await FillCareDisplayAmountsAsync(amountOrders);
                // 用次卡的装备：用的是哪张卡、还剩几次
                await FillCareCardInfoAsync(paged);
                // 用了券 / 学员卡的装备：券名、学员卡名（和次卡一起显示在装备块里）
                await FillCareTicketAndCoachCardNamesAsync(paged);
                // 养护购卡单里卖出的卡款（本页卡片展示 + 全结果集汇总行「卡类零售」）
                await FillCareCardAmountsAsync(amountOrders);
                (result.totalChargeAmount, result.totalCardAmount, result.totalDiscountAmount, result.totalRefundAmount, result.totalEarnAmount) =
                    CareAmountRules.SummarizeOrders(filtered, effectiveOnly: isEntertain == true);
                (result.totalDepositEarnAmount, result.totalActualEarnAmount) =
                    CareAmountRules.SummarizeReceiptBreakdown(filtered, effectiveOnly: isEntertain == true);
                (result.careChargeBeforeRefundAmount, result.careCardBeforeRefundAmount, result.careDiscountBeforeRefundAmount, _, _) =
                    CareAmountRules.SummarizeOrders(filtered, effectiveOnly: isEntertain == true, includeRefundedAmounts: true);
                await CareEquipmentMergeService.ApplyAsync(_db, paged.Where(o => o.cares != null).SelectMany(o => o.cares!));
            }
            SnowmeetApi.Models.Order.RendOrderList(paged);
            return Ok(new ApiResult<PagedOrderResult>()
            {
                code = 0,
                message = "",
                data = result
            });
        }

        // 给本页养护购卡单填已卖出的卡款（Order.careCardAmount，规则见 CareCardSaleService.GetCardAmountsAsync）。
        // 读不出来只是这页没有「卡类零售」数字，不能把整个列表弄坏。
        private async Task FillCareCardAmountsAsync(List<SnowmeetApi.Models.Order> pageOrders)
        {
            try
            {
                Dictionary<int, double> amounts = await CareCardSaleService.GetCardAmountsAsync(_db, pageOrders);
                foreach (SnowmeetApi.Models.Order order in pageOrders)
                {
                    if (amounts.TryGetValue(order.id, out double amount))
                    {
                        order.careCardAmount = amount;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("养护订单列表卡款读取失败：" + ex.Message);
            }
        }

        // 给本页养护订单里用次卡的装备填展示用的卡名 / 剩余次数（Care.cardDisplayName / cardRemaining / cardUnlimited，规则见 CareCardInfoRules）。
        // 本页用到的卡一次查出来；读卡失败只是这页的装备没有这些展示信息，不能把整个列表弄坏。
        private async Task FillCareCardInfoAsync(List<SnowmeetApi.Models.Order> pageOrders)
        {
            try
            {
                List<int> cardIds = pageOrders.Where(o => o.cares != null)
                    .SelectMany(o => o.cares).Where(c => c.use_card && c.card_id != null)
                    .Select(c => c.card_id!.Value).Distinct().ToList();
                Dictionary<int, PunchCard> cards = cardIds.Count == 0
                    ? new Dictionary<int, PunchCard>()
                    : await _db.punchCard.AsNoTracking().Where(c => cardIds.Contains(c.id)).ToDictionaryAsync(c => c.id);
                // 每次核销的明细：同一张卡上先后用的装备要显示「各自用完之后」的剩余次数
                Dictionary<int, List<PunchCardUsed>> usesByCard = cardIds.Count == 0
                    ? new Dictionary<int, List<PunchCardUsed>>()
                    : (await _db.punchCardUsed.AsNoTracking().Where(u => u.valid && cardIds.Contains(u.card_id)).ToListAsync())
                        .GroupBy(u => u.card_id).ToDictionary(g => g.Key, g => g.ToList());
                foreach (SnowmeetApi.Models.Order order in pageOrders)
                {
                    if (order.cares == null)
                    {
                        continue;
                    }
                    foreach (Care care in order.cares)
                    {
                        PunchCard? card = care.card_id != null && cards.TryGetValue(care.card_id.Value, out PunchCard? found) ? found : null;
                        int? usedAfter = care.card_id != null && usesByCard.TryGetValue(care.card_id.Value, out List<PunchCardUsed>? uses)
                            ? CareCardInfoRules.UsedAfter(uses, care.id) : null;
                        (care.cardDisplayName, care.cardRemaining, care.cardUnlimited) = CareCardInfoRules.Build(care, card, usedAfter);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("养护订单列表次卡信息读取失败：" + ex.Message);
            }
        }

        // 给本页养护订单里用了券 / 学员卡的装备填展示用的券名、学员卡名（Care.ticketDisplayName / coachCardDisplayName，规则见 CareCardInfoRules）。
        // 券、学员卡各自一次查出本页用到的；读不出来只是这件装备没有名字（客户端退回「优惠券」「学员卡」），不能把整个列表弄坏。
        private async Task FillCareTicketAndCoachCardNamesAsync(List<SnowmeetApi.Models.Order> pageOrders)
        {
            List<Care> cares = pageOrders.Where(o => o.cares != null).SelectMany(o => o.cares).ToList();
            try
            {
                List<string> codes = cares.Where(c => !string.IsNullOrWhiteSpace(c.ticket_code))
                    .Select(c => c.ticket_code!.Trim()).Distinct().ToList();
                if (codes.Count > 0)
                {
                    Dictionary<string, string?> names = (await _db.ticket.AsNoTracking().Where(t => codes.Contains(t.code)).Select(t => new { t.code, t.name }).ToListAsync())
                        .GroupBy(t => t.code).ToDictionary(g => g.Key, g => (string?)g.First().name);
                    foreach (Care care in cares)
                    {
                        string? name = null;
                        if (!string.IsNullOrWhiteSpace(care.ticket_code))
                        {
                            names.TryGetValue(care.ticket_code.Trim(), out name);
                        }
                        care.ticketDisplayName = CareCardInfoRules.TicketName(care, name);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("养护订单列表券名读取失败：" + ex.Message);
            }
            try
            {
                List<int> cardIds = cares.Where(c => c.coach_card_id != null).Select(c => c.coach_card_id!.Value).Distinct().ToList();
                if (cardIds.Count > 0)
                {
                    Dictionary<int, int> coachOfCard = (await _db.coachCard.AsNoTracking().Where(c => cardIds.Contains(c.id)).Select(c => new { c.id, c.coach_id }).ToListAsync())
                        .ToDictionary(c => c.id, c => c.coach_id);
                    List<int> coachIds = coachOfCard.Values.Distinct().ToList();
                    Dictionary<int, string> coachNames = (await _db.coach.AsNoTracking().Where(c => coachIds.Contains(c.id)).Select(c => new { c.id, c.display_name }).ToListAsync())
                        .ToDictionary(c => c.id, c => c.display_name);
                    foreach (Care care in cares.Where(c => c.coach_card_id != null))
                    {
                        string? coachName = null;
                        if (coachOfCard.TryGetValue(care.coach_card_id!.Value, out int coachId))
                        {
                            coachNames.TryGetValue(coachId, out coachName);
                        }
                        care.coachCardDisplayName = CareCardInfoRules.CoachCardName(care, coachName);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("养护订单列表学员卡名读取失败：" + ex.Message);
            }
        }

        // 给养护订单的每件装备填展示用的金额 / 减免（Care.displayCharge / displayDiscount，规则见 CareAmountRules）。
        // 招待 / 质保的装备库里是 0 / 0，这里把「去掉招待 / 质保标记」的副本交给开单时同一个定价（CareController.CalcCharge）算标准价，
        // 所以特价、一口价（如万龙只刮蜡）、加急、非雪季等规则只有一份。不改库。
        // 同一请求内按「门店 + 商品 + 是否单刮蜡 +（单刮蜡时的会员）」缓存标准价，大跨度查询多页汇总也不反复查库。
        // 价目读不出来只是这件装备没有展示金额（客户端退回显示库里的值），不能把整个列表弄坏。
        private async Task FillCareDisplayAmountsAsync(List<SnowmeetApi.Models.Order> orders)
        {
            CareController careHelper = new CareController(_db, _config, _http);
            var freePriceCache = new Dictionary<(string shop, string product, bool scrapeOnly, int memberKey), (bool ok, double standardCharge)>();
            foreach (SnowmeetApi.Models.Order order in orders)
            {
                if (order.cares == null)
                {
                    continue;
                }
                foreach (Care care in order.cares)
                {
                    if (!CareAmountRules.IsFreeCare(care))
                    {
                        (care.displayCharge, care.displayDiscount) = CareAmountRules.FromStored(care);
                        continue;
                    }
                    Care priced = care.ShallowCopy();
                    priced.warranty = false;
                    priced.entertain = false;
                    priced.use_card = false;
                    priced.coach_card_id = null;
                    priced.ticket_code = null;
                    string shopKey = CarePricingRules.ResolveCareShop(order.shop);
                    bool scrapeOnly = CarePricingRules.AppliesScrapeOnlyPrice(order.shop, priced);
                    string productKey = CarePricingRules.ResolveProductName(priced) ?? "";
                    int memberKey = scrapeOnly ? (order.member_id ?? 0) : 0;
                    var cacheKey = (shopKey, productKey, scrapeOnly, memberKey);
                    if (freePriceCache.TryGetValue(cacheKey, out var cached))
                    {
                        if (!cached.ok)
                        {
                            care.displayCharge = null;
                            care.displayDiscount = null;
                        }
                        else
                        {
                            (care.displayCharge, care.displayDiscount) = CareAmountRules.ForFreeCare(care, cached.standardCharge);
                        }
                        continue;
                    }
                    try
                    {
                        var (standardCharge, _) = await careHelper.CalcCharge(order.shop, priced, null, null, order.member_id);
                        freePriceCache[cacheKey] = (true, standardCharge);
                        (care.displayCharge, care.displayDiscount) = CareAmountRules.ForFreeCare(care, standardCharge);
                    }
                    catch (Exception ex)
                    {
                        freePriceCache[cacheKey] = (false, 0);
                        care.displayCharge = null;
                        care.displayDiscount = null;
                        Console.WriteLine("养护订单列表装备金额计算失败 care=" + care.id + "：" + ex.Message);
                    }
                }
            }
        }

        // 给本页的养护订单打「新」标：每个会员的养护首单读 member 表上记着的 care_first_order_id（不限日期、不限店铺；
        // 没有记录的会员在这里当场补上），本页里正好是那一张的订单 isNewCareCustomer = true。
        // 规则见 CareNewCustomerRules，首单记录的读取与维护见 CareFirstOrderService（报表也读同一份）。
        private async Task MarkNewCareCustomersAsync(List<SnowmeetApi.Models.Order> pageOrders)
        {
            List<int> memberIds = pageOrders.Where(o => o.member_id != null && CareNewCustomerRules.IsValidCareOrder(o))
                .Select(o => (int)o.member_id!).Distinct().ToList();
            if (memberIds.Count == 0)
            {
                return;
            }
            try
            {
                CareNewCustomerRules.Mark(pageOrders, await CareFirstOrderService.GetFirstOrderIdsAsync(_db, memberIds));
            }
            catch (Exception ex)
            {
                // 「新」只是列表上的一个标记，读首单记录出错（比如加列脚本还没执行）时不能把整个列表弄坏：记日志，本页不显示「新」
                Console.WriteLine("养护订单列表「新」标识读取失败：" + ex.Message);
            }
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> GetOrderByCustomer(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            MemberController _memberHelper = new MemberController(_db, _config);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            SnowmeetApi.Models.Order order = await GetOrder(orderId);
            if (order.member_id != null && order.member_id != member.id)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "该订单不属于当前顾客。",
                    data = null
                });
            }
            if (order.pay_flow_status != null && order.pay_flow_status.Trim().Equals("已生成"))
            {
                order.pay_flow_status = Models.Order.PayFlowStatus.待支付.ToString();
                await UpdateOrder(order, member.id, null, "顾客微信小程序打开待支付订单");
            }
            if (order.cares != null && order.cares.Count > 0)
            {
                await CareEquipmentMergeService.ApplyAsync(_db, order.cares);
            }
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<SnowmeetApi.Models.Order?>>> GetOrderByStaff(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<SnowmeetApi.Models.Order>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            SnowmeetApi.Models.Order order = await GetOrder(orderId);
            if (order == null)
            {
                return Ok(new ApiResult<SnowmeetApi.Models.Order>()
                {
                    code = 1,
                    message = "没有找到",
                    data = null
                });
            }
            else
            {
                await FillCollectCodeIssuedAsync(new[] { order });
                // 养护装备和顾客装备列表对不上的项带回给订单详情页做标注
                await CareEquipmentDiffService.FillAsync(_db, order);
                if (order.type?.Trim() == "餐饮") await PaymentPayerService.FillAsync(_db, order.payments);
                if (order.type?.Trim() == "餐饮" && (order.pay_option ?? "").Trim() == "挂账")
                {
                    // 哪位店员点的挂账：美团自动建的挂账单没有这条记录
                    var mark = await (from l in _db.coreDataModLog.AsNoTracking()
                        join s in _db.staff.AsNoTracking() on l.staff_id equals (int?)s.id
                        where l.table_name == "Order" && l.field_name == "pay_option" && l.key_value == order.id && l.current_value == "挂账"
                        orderby l.id descending select new { s.name, l.create_date }).FirstOrDefaultAsync();
                    if (mark != null) order.onAccountStaff = (mark.name ?? "").Trim() + " " + mark.create_date.ToString("yyyy-MM-dd HH:mm");
                }
                return Ok(new ApiResult<SnowmeetApi.Models.Order>()
                {
                    code = 0,
                    message = "",
                    data = order
                });
            }
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<List<Discount>>>> SetDiscount(int orderId, int? bizId, string? bizType,
            double discountAmount, string? ticketCode, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<SnowmeetApi.Models.Order>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            List<Discount>? discounts = await SetDiscount(orderId, bizId, bizType, discountAmount, ticketCode, staff == null ? null : staff.id, null);
            if (discounts == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "减免设置失败",
                    data = null
                });
            }
            else
            {
                return Ok(new ApiResult<List<Discount>>()
                {
                    code = 0,
                    message = "",
                    data = discounts
                });
            }
        }
        [NonAction]
        public async Task<List<Discount>> SetDiscount(int? orderId, int? bizId, string? bizType, double discountAmount,
            string? ticketCode, int? staffId, int? memberId)
        {
            List<Discount> discounts = await _db.discount
                .Where(d => d.order_id == orderId && d.biz_id == bizId && d.biz_type == bizType && d.valid == 1).ToListAsync();
            if (discounts.Count == 0)
            {
                if (discountAmount > 0)
                {
                    Discount discount = new Discount()
                    {
                        id = 0,
                        order_id = orderId,
                        biz_id = bizId,
                        biz_type = bizType,
                        amount = discountAmount,
                        ticket_code = ticketCode,
                        staff_id = staffId,
                        member_id = memberId,
                        valid = 1,
                        create_date = DateTime.Now
                    };
                    await _db.discount.AddAsync(discount);
                }
            }
            else
            {
                if (ticketCode != null)
                {
                    List<Discount> ticketDiscounts = discounts.Where(d => d.ticket_code != null).ToList();
                    if (ticketDiscounts.Count == 0)
                    {
                        Discount discount = new Discount()
                        {
                            id = 0,
                            order_id = orderId,
                            biz_id = bizId,
                            biz_type = bizType,
                            amount = discountAmount,
                            ticket_code = ticketCode,
                            staff_id = staffId,
                            member_id = memberId,
                            valid = 1,
                            create_date = DateTime.Now
                        };
                        await _db.discount.AddAsync(discount);
                    }
                    else
                    {
                        List<Discount> subList = ticketDiscounts.Where(d => d.ticket_code.Trim().Equals(ticketCode.Trim())).ToList();
                        if (subList.Count > 0)
                        {
                            Discount discount = subList[0];
                            string json = JsonConvert.SerializeObject(discount);
                            Discount oriDiscount = JsonConvert.DeserializeObject<Discount>(json);
                            discount.amount = discountAmount;
                            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Discount>(oriDiscount, discount, memberId, staffId, "修改优惠券减免金额");
                            discount.update_date = DateTime.Now;
                            for (int i = 0; i < logs.Count; i++)
                            {
                                await _db.coreDataModLog.AddAsync(logs[i]);
                            }
                            _db.discount.Entry(discount).State = EntityState.Modified;
                        }
                        else
                        {
                            return null;
                        }
                    }
                }
                else
                {
                    List<Discount> subList = discounts.Where(d => d.ticket_code == null).ToList();
                    if (subList.Count > 0)
                    {
                        Discount discount = subList[0];
                        string json = JsonConvert.SerializeObject(discount);
                        Discount oriDiscount = JsonConvert.DeserializeObject<Discount>(json);
                        discount.amount = discountAmount;
                        List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Discount>(oriDiscount, discount, memberId, staffId, "修改普通减免金额");
                        discount.update_date = DateTime.Now;
                        for (int i = 0; i < logs.Count; i++)
                        {
                            await _db.coreDataModLog.AddAsync(logs[i]);
                        }
                        _db.discount.Entry(discount).State = EntityState.Modified;
                    }
                    else
                    {
                        Discount discount = new Discount()
                        {
                            id = 0,
                            order_id = orderId,
                            biz_id = bizId,
                            biz_type = bizType,
                            amount = discountAmount,
                            ticket_code = ticketCode,
                            staff_id = staffId,
                            member_id = memberId,
                            valid = 1,
                            create_date = DateTime.Now
                        };
                        await _db.discount.AddAsync(discount);
                    }
                }
            }
            await _db.SaveChangesAsync();
            return discounts;
        }
        [NonAction]
        public async Task<bool> InvalidatePendingOrderPayments(Models.Order order, int? staffId, string scene, int? onlyPaymentId = null)
        {
            List<OrderPayment> pendings = await _db.orderPayment.AsTracking()
                .Where(p => p.order_id == order.id && p.valid == 1 && (onlyPaymentId == null || p.id == onlyPaymentId)
                    && p.status.Trim().Equals(OrderPayment.PaymentStatus.待支付.ToString()))
                .ToListAsync();
            if (pendings.Count == 0)
            {
                return true;
            }
            AliController _aliHelper = new AliController(_db, _config, _http);
            TenpayController _weHelper = new TenpayController(_db, _config, _http);
            for (int i = 0; i < pendings.Count; i++)
            {
                OrderPayment payment = pendings[i];
                bool canceled = true;
                if (payment.pay_method != null)
                {
                    string pm = payment.pay_method.Trim();
                    bool restaurant = order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource;
                    if (pm.Equals("支付宝") && restaurant && !string.IsNullOrWhiteSpace(payment.out_trade_no))
                    {
                        // 小程序 trade.create 即使超时也可能已在渠道建单，必须先按商户单号确认关闭。
                        try
                        {
                            var close = new Aop.Api.Request.AlipayTradeCloseRequest();
                            close.SetBizModel(new Aop.Api.Domain.AlipayTradeCloseModel { OutTradeNo = payment.out_trade_no });
                            var client = string.IsNullOrWhiteSpace(payment.ali_qr_code) ? _getAlipayMiniClientForOrder() : _aliHelper.client;
                            var response = client.CertificateExecute(close);
                            canceled = (!response.IsError && response.Code == "10000")
                                || string.Equals(response.SubCode, "ACQ.TRADE_NOT_EXIST", StringComparison.OrdinalIgnoreCase);
                        }
                        catch { canceled = false; }
                    }
                    else if (pm.Equals("支付宝") && payment.ali_qr_code != null)
                    {
                        canceled = await _aliHelper.ClosePayment(payment);
                    }
                    else if (pm.Equals("微信支付") && (payment.prepay_id != null || (restaurant && !string.IsNullOrWhiteSpace(payment.out_trade_no))))
                    {
                        try { canceled = await _weHelper.ClosePayment(payment); }
                        catch { canceled = false; }
                    }
                }
                if (!canceled)
                {
                    return false;
                }
                payment.valid = 0;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                CoreDataModLog log = new CoreDataModLog()
                {
                    table_name = "order_payment",
                    field_name = "valid",
                    key_value = payment.id,
                    prev_value = "1",
                    current_value = "0",
                    staff_id = staffId,
                    is_manual = 1,
                    scene = scene,
                    create_date = DateTime.Now
                };
                await _db.coreDataModLog.AddAsync(log);
            }
            return true;
        }
        [NonAction]
        public async Task<OrderPayment> GetReadyOrderPayment(Models.Order order, double? amount, string payMethod, int? memberId, string? openId, bool needShare = false)
        {
            var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, amount, payMethod);
            if (cardError != null) throw new InvalidOperationException(cardError);
            if (order == null && order.closed == 1)
            {
                return null;
            }
            double payAmount = 0;
            if (amount == null)
            {
                payAmount = (double)order.paying_amount;
            }
            else
            {
                payAmount = (double)amount;
            }
            List<OrderPayment> allPayments = await _db.orderPayment.Where(o => o.order_id == order.id).ToListAsync();
            OrderPayment lastPayment = allPayments.Where(o => o.valid == 1 && o.pay_method.Trim().Equals(payMethod.Trim())
                && o.status.Equals(OrderPayment.PaymentStatus.待支付.ToString()) && o.open_id == openId && o.member_id == memberId)
                .OrderByDescending(o => o.id).FirstOrDefault();
            OrderPayment payment;
            bool needCreateNew = false;
            if (lastPayment == null)
            {
                needCreateNew = true;
            }
            else if (lastPayment.submit_time == null)
            {
                needCreateNew = true;
            }
            else if ((DateTime.Now - (DateTime)lastPayment.submit_time).Seconds >= 3600)
            {
                needCreateNew = true;
            }
            else if (order.totalCharge != lastPayment.amount)
            {
                needCreateNew = true;
            }
            else
            {
                needCreateNew = false;
            }
            //needCreateNew = true;
            if (needCreateNew)
            {
                if (lastPayment != null)
                {
                    lastPayment.valid = 0;
                    lastPayment.update_date = DateTime.Now;
                    _db.orderPayment.Entry(lastPayment).State = EntityState.Modified;
                }
                payment = new OrderPayment()
                {
                    id = 0,
                    order_id = order.id,
                    pay_method = payMethod.Trim(),
                    amount = payAmount,
                    out_trade_no = order.code + "_ZF_" + (allPayments.Count + 1).ToString().PadLeft(2, '0'),
                    status = OrderPayment.PaymentStatus.待支付.ToString(),
                    member_id = memberId,
                    open_id = openId

                };
                await _db.orderPayment.AddAsync(payment);
                await _db.SaveChangesAsync();
                switch (payment.pay_method)
                {
                    case "支付宝":
                        AliController _aliHelper = new AliController(_db, _config, _http);
                        return await _aliHelper.GetPaymentQrCodeUrl(payment, order);
                    case "微信支付":
                        TenpayController _tenHelper = new TenpayController(_db, _config, _http);
                        return await _tenHelper.TenpayRequest(payment, order, needShare);
                    default:
                        break;
                }
                return null;
            }
            else
            {
                lastPayment.member_id = memberId;
                lastPayment.open_id = openId;
                lastPayment.update_date = DateTime.Now;
                _db.orderPayment.Entry(lastPayment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                return lastPayment;
            }
        }

        private async Task<T> WithRestaurantPaymentLock<T>(int orderId, Func<Task<T>> action)
        {
            bool restaurant = await _db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.type == "餐饮" && o.order_source == RestaurantOrder.OrderSource);
            return restaurant ? await SnowmeetApi.Services.Rent.RentAppendOrderLock.Run(_db, orderId, action) : await action();
        }

        private async Task<T> WithCarePaymentLock<T>(int orderId, Func<Task<T>> action, bool dispatchVoucher = false)
        {
            var identity = await _db.order.AsNoTracking().Where(o => o.id == orderId)
                .Select(o => new { o.type, o.order_source, o.source_order_no }).FirstOrDefaultAsync();
            int careId = identity?.type == "养护" ? orderId
                : identity?.type == "零售" && identity.order_source == CareCardSaleService.OrderSource
                    && int.TryParse(identity.source_order_no, out int linkedId) ? linkedId : 0;
            if (careId == 0) return await action();
            await using var tx = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + careId);
                var result = await action();
                if (tx != null)
                {
                    await tx.CommitAsync();
                    await tx.DisposeAsync();
                    if (dispatchVoucher && result is ActionResult<ApiResult<Models.Order?>> response
                        && response.Result is OkObjectResult { Value: ApiResult<Models.Order> outcome } && outcome.code == 0)
                        await new FoodVoucherService(_db, _config, _http).DispatchAsync("care_paid", careId);
                }
                return result;
            }
            catch
            {
                if (tx != null) { await tx.RollbackAsync(); _db.ChangeTracker.Clear(); }
                throw;
            }
        }

        private async Task<T> WithRestaurantPaymentIdLock<T>(int paymentId, Func<Task<T>> action)
        {
            int? orderId = await _db.orderPayment.AsNoTracking().Where(p => p.id == paymentId).Select(p => (int?)p.order_id).FirstOrDefaultAsync();
            return orderId.HasValue ? await WithRestaurantPaymentLock(orderId.Value,
                () => WithCarePaymentLock(orderId.Value, action)) : await action();
        }

        // 自助收款由顾客自己填付款金额，可以多付（预付）或少付，不要求等于待付金额
        private Task<bool> SelfPayChosenAmountAsync(int paymentId)
            => _db.restaurantSelfPaySession.AsNoTracking().AnyAsync(s => s.payment_id == paymentId);

        internal static string? RestaurantOnlinePaymentError(Models.Order? order, double? amount)
        {
            if (order?.type?.Trim() != "餐饮" || order.order_source != RestaurantOrder.OrderSource) return null;
            if (order.availablePayments.Any(p => p.refunds.Any(r => r.state != 1))) return "退款结果尚未确认，请先核查";
            if (order.paying_amount == null || order.paying_amount <= 0) return "本单无需在线支付";
            if ((order.pay_option ?? "").Trim() == "挂账" && amount != null)
            {
                if (!double.IsFinite(amount.Value) || amount.Value <= 0
                    || Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != amount.Value
                    || amount.Value > Math.Round(order.paying_amount.Value, 2, MidpointRounding.AwayFromZero) + 0.000001)
                    return "付款金额需大于0且不超过待还金额";
                return null;
            }
            if (amount != null && (!double.IsFinite(amount.Value) || Math.Abs(amount.Value - order.paying_amount.Value) > 0.000001))
                return "付款金额与实收金额不一致";
            return null;
        }

        private static string? CareOrderPaymentStateError(Models.Order? order)
        {
            if (order != null && order.type?.Trim() == "养护" && order.closed == 1)
                return "订单已关闭";
            if (order != null && order.type?.Trim() == "养护" && (order.valid != 1 || order.recepting != 0))
                return "订单正在修改中，请先点击去结算";
            return null;
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ActionResult<OrderPayment?>>> GetWepayPayment(int orderId, double? amount,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithRestaurantPaymentLock(orderId, () => WithCarePaymentLock(orderId, () => GetWepayPaymentCore(orderId, amount, sessionKey, sessionType)));

        private async Task<ActionResult<ActionResult<OrderPayment?>>> GetWepayPaymentCore(int orderId, double? amount,
            string sessionKey, string sessionType)
        {
            Models.Order order = await GetOrder(orderId);
            var restaurantPaymentError = RestaurantOnlinePaymentError(order, amount);
            if (restaurantPaymentError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = restaurantPaymentError });
            if (order != null)
            {
                var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, amount, "微信支付");
                if (cardError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = cardError, data = null });
                var careStateError = CareOrderPaymentStateError(order);
                if (careStateError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careStateError, data = null });
            }
            string message = "";
            if (order == null)
            {
                message = "无此订单";
            }
            else if (order.closed == 1)
            {
                message = "订单关闭";
            }
            else
            {
                StaffController _staffHelper = new StaffController(_db);
                Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);

                bool ok = await InvalidatePendingOrderPayments(order, staff?.id, "切换为微信支付");
                if (!ok)
                {
                    return Ok(new ApiResult<OrderPayment?>()
                    {
                        code = 1,
                        message = "原支付方式撤回失败,请重试",
                        data = null
                    });
                }
                TenpayController _tenHelper = new TenpayController(_db, _config, _http);
                int mchId = _tenHelper.GetMchId(order);
                OrderPayment newPayment = new OrderPayment()
                {
                    id = 0,
                    order_id = order.id,
                    amount = amount == null ? (double)order.paying_amount : (double)amount,
                    staff_id = staff.id,
                    pay_method = "微信支付",
                    mch_id = mchId,
                    create_date = DateTime.Now
                };
                await _db.orderPayment.AddAsync(newPayment);
                CoreDataModLog log = new CoreDataModLog()
                {
                    table_name = "Order",
                    field_name = "OrderState",
                    key_value = orderId,
                    prev_value = null,
                    current_value = Models.Order.OrderStatus.待支付.ToString(),
                    staff_id = staff.id,
                    is_manual = 1,
                    scene = "准备微信支付",
                    create_date = DateTime.Now
                };

                //order.current_pay_method = null;
                _db.order.Entry(order).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                return Ok(new ApiResult<OrderPayment?>()
                {
                    code = 0,
                    message = "",
                    data = newPayment
                });
            }
            return Ok(new ApiResult<OrderPayment?>()
            {
                code = 1,
                message = message,
                data = null
            });
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<OrderPayment>>> GetAlipayPaymentQrCode(int orderId, double? amount,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithRestaurantPaymentLock(orderId, () => WithCarePaymentLock(orderId, () => GetAlipayPaymentQrCodeCore(orderId, amount, sessionKey, sessionType)));

        private async Task<ActionResult<ApiResult<OrderPayment>>> GetAlipayPaymentQrCodeCore(int orderId, double? amount,
            string sessionKey, string sessionType)
        {
            Models.Order order = await GetOrder(orderId);
            var restaurantPaymentError = RestaurantOnlinePaymentError(order, amount);
            if (restaurantPaymentError != null) return Ok(new ApiResult<OrderPayment> { code = 1, message = restaurantPaymentError });
            if (order != null)
            {
                var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, amount, "支付宝");
                if (cardError != null) return Ok(new ApiResult<OrderPayment> { code = 1, message = cardError, data = null });
                var careStateError = CareOrderPaymentStateError(order);
                if (careStateError != null) return Ok(new ApiResult<OrderPayment> { code = 1, message = careStateError, data = null });
            }
            string message = "";
            if (order == null)
            {
                message = "无此订单";
            }
            else if (order.closed == 1)
            {
                message = "订单关闭";
            }
            else
            {
                StaffController _staffHelper = new StaffController(_db);
                Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
                bool ok = await InvalidatePendingOrderPayments(order, staff?.id, "切换为支付宝");
                if (!ok)
                {
                    return Ok(new ApiResult<OrderPayment>()
                    {
                        code = 1,
                        message = "原支付方式撤回失败,请重试",
                        data = null
                    });
                }
                OrderPayment payment = await GetReadyOrderPayment(order, amount, "支付宝", null, null);
                payment.staff_id = staff == null ? null : staff.id;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                if (payment == null)
                {
                    message = "获取二维码失败";
                }
                else if (payment.ali_qr_code == null || payment.ali_qr_code.Trim().Equals(""))
                {
                    message = "支付宝系统故障";
                }
                if (message.Trim().Equals(""))
                {
                    CoreDataModLog log = new CoreDataModLog()
                    {
                        table_name = "Order",
                        field_name = "OrderState",
                        key_value = orderId,
                        prev_value = null,
                        current_value = Models.Order.OrderStatus.待支付.ToString(),
                        staff_id = staff.id,
                        is_manual = 1,
                        scene = "显示支付宝二维码",
                        create_date = DateTime.Now
                    };
                    await _db.coreDataModLog.AddAsync(log);
                    await _db.SaveChangesAsync();
                    return Ok(new ApiResult<OrderPayment>()
                    {
                        code = 0,
                        message = "",
                        data = payment
                    });
                }
            }
            return Ok(new ApiResult<OrderPayment>()
            {
                code = 1,
                message = message,
                data = null
            });
        }
        [HttpGet("{paymentId}")]
        public async Task<ActionResult<ApiResult<OrderPayment?>>> WechatPayByOrderPayment(int paymentId,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithRestaurantPaymentIdLock(paymentId, () => WechatPayByOrderPaymentCore(paymentId, sessionKey, sessionType));

        // 测试时替换，不真的去微信关单
        internal Func<OrderPayment, Task<bool>>? WepayCloser { get; set; }

        private async Task<ActionResult<ApiResult<OrderPayment?>>> WechatPayByOrderPaymentCore(int paymentId,
            string sessionKey, string sessionType)
        {
            var selfPayAccess = await RestaurantSelfPayAccess.Check(_db, paymentId, sessionKey);
            if (!selfPayAccess.allowed)
                return Ok(new ApiResult<OrderPayment?> { code = 1, message = "请使用扫码的微信支付" });
            MemberController _memberHelper = new MemberController(_db, _config);
            var (member, payerOpenId) = await _memberHelper.GetWechatPayerBySessionKey(sessionKey, sessionType);
            string message = "";
            if (member == null || string.IsNullOrWhiteSpace(payerOpenId))
            {
                message = "未找到用户";
            }
            if (!message.Trim().Equals(""))
            {
                return Ok(new ApiResult<OrderPayment?>()
                {
                    code = 1,
                    message = message,
                    data = null
                });
            }
            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId && p.valid == 1).AsNoTracking().FirstOrDefaultAsync();
            if (payment == null)
            {
                return Ok(new ApiResult<OrderPayment?>()
                {
                    code = 1,
                    message = "支付单已失效",
                    data = null
                });
            }
            // 支付卡片可以转发，别人可能已经付完了：不能再换人重新下单
            if (payment.status?.Trim() == OrderPayment.PaymentStatus.支付成功.ToString())
                return Ok(new ApiResult<OrderPayment?> { code = 1, message = "支付单已完成或已取消" });
            Models.Order order = await GetOrder(payment.order_id);
            if (order?.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource && payment.status?.Trim() != OrderPayment.PaymentStatus.待支付.ToString())
                return Ok(new ApiResult<OrderPayment?> { code = 1, message = "支付单已完成或已取消" });
            var restaurantError = RestaurantOnlinePaymentError(order, await SelfPayChosenAmountAsync(payment.id) ? null : payment.amount);
            if (restaurantError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = restaurantError });
            ///////正式上线时去掉注释
            var careCardError = await CareCardSaleService.PaymentErrorAsync(_db, order, payment.amount, "微信支付", member.id, true);
            if (careCardError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careCardError, data = null });
            var careStateError = CareOrderPaymentStateError(order);
            if (careStateError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careStateError, data = null });

            int payMchId = new TenpayController(_db, _config, _http).GetMchId(order);
            if (WanlongShareRules.IsNoShareOrder(order.type, payMchId))
            {
                // 2026-11-17 用户定：万龙租赁商户（1604236346）下的租赁订单是「非分账订单」（以前万龙体验中心的租赁在这里置 need_share = 1）。
                // 可能是重新支付的旧付款记录，原来带着 1，这里改回 0 并保存。
                if (payment.need_share != 0)
                {
                    payment.need_share = 0;
                    _db.orderPayment.Entry(payment).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }
            else if (WanlongShareRules.FreezeAllPayments(payMchId))
            {
                // 2026-11-25 用户定：新账号 1006012310（1018）的付款一律是分账订单（need_share = 1，下单带 profit_sharing），防自动提现、分账成功后第三天自动解冻（12-27 改）。
                if (payment.need_share != 1)
                {
                    payment.need_share = 1;
                    _db.orderPayment.Entry(payment).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }
            else if (order.type != "雪票")
            {
                payment.need_share = 0;
            }

            // 换人付款：前一个人可能还停在微信付款界面，先关掉他那笔交易，否则两个人会各付一次
            if (payment.prepay_id != null && !string.IsNullOrWhiteSpace(payment.out_trade_no)
                && payment.open_id != null && payment.open_id.Trim() != payerOpenId)
            {
                bool closed;
                try { closed = await (WepayCloser ?? new TenpayController(_db, _config, _http).ClosePayment)(payment); }
                catch (Exception ex) { Console.WriteLine($"换人付款关闭旧交易失败 paymentId={payment.id}: {ex.Message}"); closed = false; }
                if (!closed) return Ok(new ApiResult<OrderPayment?> { code = 1, message = "别人正在付款，请稍后再试" });
            }

            List<OrderPayment> allPayments = await _db.orderPayment.Where(p => p.order_id == order.id)
                .OrderByDescending(p => p.out_trade_no).AsNoTracking().ToListAsync();
            string? outTradeNo = allPayments[0].out_trade_no;
            if (outTradeNo == null)
            {
                outTradeNo = order.code + "_ZF_" + allPayments.Count.ToString().PadLeft(2, '0');
            }
            else
            {
                string[] outTradeNoArr = outTradeNo.Split('_');
                int outNum = int.Parse(outTradeNoArr[outTradeNoArr.Length - 1].Trim()) + 1;
                outTradeNo = order.code + "_ZF_" + outNum.ToString().PadLeft(2, '0');
            }
            if (payment.member_id == null)
            {
                payment.member_id = member.id;
                payment.open_id = payerOpenId;
                payment.update_date = DateTime.Now;
                payment.out_trade_no = outTradeNo.Trim();
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            if (payment.member_id != member.id && payment.member_id != null)
            {
                //outTradeNo = payment.out_trade_no;

                CoreDataModLog log = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "order_payment",
                    field_name = "member_id",
                    key_value = payment.id,
                    scene = "支付顾客换人",
                    member_id = member.id,
                    staff_id = null,
                    prev_value = payment.member_id.ToString(),
                    current_value = member.id.ToString(),
                    trace_id = 0,
                    is_manual = 1,
                    manual_memo = ""
                };
                await _db.coreDataModLog.AddAsync(log);
                payment.member_id = member.id;
                payment.open_id = payerOpenId;
                payment.out_trade_no = outTradeNo.Trim();
                payment.prepay_id = null;
                payment.timestamp = null;
                payment.nonce = null;
                payment.sign = null;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }

            // 身份验证流程 (PaymentIdentity/ConfirmPayIdentity) 已 pre-set op.member_id = 扫码方，
            // 但 open_id 还是订单原会员的(或 null)；此处必须补写 open_id + out_trade_no 并清空 prepay 字段，
            // 否则 TenpayRequest 拿错的 openid 申请 prepay，wx.requestPayment 会因 openid 不匹配弹不出窗
            if (payment.member_id == member.id
                && (payment.open_id == null
                    || payment.open_id.Trim() != payerOpenId))
            {
                payment.open_id = payerOpenId;
                payment.out_trade_no = outTradeNo.Trim();
                payment.prepay_id = null;
                payment.timestamp = null;
                payment.nonce = null;
                payment.sign = null;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }

            if (selfPayAccess.isProxy && !payment.is_proxy_pay)
            {
                payment.is_proxy_pay = true;
                _db.orderPayment.Entry(payment).Property(p => p.is_proxy_pay).IsModified = true;
                await _db.SaveChangesAsync();
            }

            if (payment.prepay_id == null)
            {
                // 2026-05-29: 强制刷新 out_trade_no 到新算的值再申请 prepay。
                // 防止三个 if 分支(1551/1560/1595)都没命中时,用 DB 里旧的 out_trade_no 申请 → 微信判重复 → PrepayId=null → crash。
                // 例如 PaymentIdentity 已 pre-set op.member_id = scanner 且 op.open_id 已对得上时, 三个分支都跳过, 但 prepay_id 因为之前清过仍是 null,
                // 这时申请用的 out_trade_no 是上一次失败/重发的旧值, 必然撞重复。
                if (payment.out_trade_no != outTradeNo)
                {
                    payment.out_trade_no = outTradeNo;
                    payment.update_date = DateTime.Now;
                    _db.orderPayment.Entry(payment).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                TenpayController _tenHelper = new TenpayController(_db, _config, _http);
                payment = await _tenHelper.TenpayRequest(payment, order, payment.need_share == 1 ? true : false);
            }
            return Ok(new ApiResult<OrderPayment?>()
            {
                code = 0,
                message = "",
                data = payment
            });
        }

        // 支付宝小程序支付调起：对标 WechatPayByOrderPayment 的 alipay 等价。
        // 顾客在 alipay_snowmeet/pages/payment_entry 点支付按钮时调本接口，拿 trade_no 后调 my.tradePay({tradeNO}) 完成支付。
        // 下单时按本次登录账号补写付款记录；只有还没建出交易、或换了付款账号时才换单号、丢旧交易
        // 给店员小程序用：建一笔 pay_method='支付宝' 的 OrderPayment，**不**调 alipay.trade.precreate
        //（precreate 是商户扫码付的旧模式；小程序流程的 trade.create 在顾客点支付时由 AlipayPayByOrderPayment 调）
        // 返回 paymentId，店员小程序拿它编进支付宝小程序唤起 URL 做成二维码给顾客扫
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<OrderPayment?>>> GetAlipayMiniPayment(int orderId, double? amount, string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithRestaurantPaymentLock(orderId, () => WithCarePaymentLock(orderId, () => GetAlipayMiniPaymentCore(orderId, amount, sessionKey, sessionType)));

        private async Task<ActionResult<ApiResult<OrderPayment?>>> GetAlipayMiniPaymentCore(int orderId, double? amount, string sessionKey, string sessionType)
        {
            Models.Order order = await GetOrder(orderId);
            var restaurantPaymentError = RestaurantOnlinePaymentError(order, amount);
            if (restaurantPaymentError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = restaurantPaymentError });
            if (order != null)
            {
                var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, amount, "支付宝");
                if (cardError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = cardError, data = null });
                var careStateError = CareOrderPaymentStateError(order);
                if (careStateError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careStateError, data = null });
            }
            string message = "";
            if (order == null) message = "无此订单";
            else if (order.closed == 1) message = "订单关闭";
            if (!message.Trim().Equals(""))
            {
                return Ok(new ApiResult<OrderPayment?>() { code = 1, message = message, data = null });
            }

            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);

            bool ok = await InvalidatePendingOrderPayments(order, staff?.id, "切换为支付宝");
            if (!ok)
            {
                return Ok(new ApiResult<OrderPayment?>()
                {
                    code = 1,
                    message = "原支付方式撤回失败,请重试",
                    data = null
                });
            }

            double payAmount = amount == null ? (double)order.paying_amount : (double)amount;
            OrderPayment payment = new OrderPayment()
            {
                id = 0,
                order_id = order.id,
                amount = payAmount,
                staff_id = staff?.id,
                pay_method = "支付宝",
                status = OrderPayment.PaymentStatus.待支付.ToString(),
                create_date = DateTime.Now
            };
            await _db.orderPayment.AddAsync(payment);
            CoreDataModLog log = new CoreDataModLog()
            {
                table_name = "Order",
                field_name = "OrderState",
                key_value = orderId,
                prev_value = null,
                current_value = Models.Order.OrderStatus.待支付.ToString(),
                staff_id = staff?.id,
                is_manual = 1,
                scene = "准备支付宝小程序支付",
                create_date = DateTime.Now
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();

            return Ok(new ApiResult<OrderPayment?>() { code = 0, message = "", data = payment });
        }

        [HttpGet("{paymentId}")]
        public async Task<ActionResult<ApiResult<OrderPayment?>>> AlipayPayByOrderPayment(int paymentId, string sessionKey)
            => await WithRestaurantPaymentIdLock(paymentId, () => AlipayPayByOrderPaymentCore(paymentId, sessionKey));

        private async Task<ActionResult<ApiResult<OrderPayment?>>> AlipayPayByOrderPaymentCore(int paymentId, string sessionKey)
        {
            if (!(await RestaurantSelfPayAccess.Check(_db, paymentId, sessionKey)).allowed)
                return Ok(new ApiResult<OrderPayment?> { code = 1, message = "请使用扫码的支付宝支付" });
            // 2026-06-03: 用户原则 alipay 路径推迟建会员到支付成功 notify。
            // 2026-06-06: 用户要求后续下单只提交支付宝 open_id，不再依赖 payer_id。
            // 因此这里仅读取 mini_session.alipay_openid。
            // session.member_id 可空(guest 流程), 注册阶段交给 AliController.CallBack 兜底。
            string sk = Util.UrlDecode(sessionKey ?? "").Trim();
            MiniSession sess = await _db.miniSession
                .Where(s => s.session_key.Trim().Equals(sk)
                            && s.session_type.Trim().Equals("alipay_payerid")
                            && s.valid == 1
                            && s.expire_date >= DateTime.Now)
                .OrderByDescending(s => s.expire_date)
                .AsNoTracking()
                .FirstOrDefaultAsync();
            if (sess == null || string.IsNullOrEmpty(sess.alipay_openid))
            {
                return Ok(new ApiResult<OrderPayment?>()
                {
                    code = 1,
                    message = "未找到支付宝用户 open_id(session 失效)",
                    data = null
                });
            }
            string buyerId = sess.alipay_openid.Trim();
            int? sessionMemberId = sess.member_id;

            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
            if (payment == null)
            {
                return Ok(new ApiResult<OrderPayment?>() { code = 1, message = "支付记录不存在", data = null });
            }
            // 已支付、已作废的记录不能再下单：下面会改付款人和单号
            if (payment.valid != 1 || payment.status?.Trim() != OrderPayment.PaymentStatus.待支付.ToString())
            {
                return Ok(new ApiResult<OrderPayment?>() { code = 1, message = "订单已支付或已取消", data = null });
            }
            Models.Order order = await GetOrder(payment.order_id);
            var restaurantError = RestaurantOnlinePaymentError(order, await SelfPayChosenAmountAsync(payment.id) ? null : payment.amount);
            if (restaurantError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = restaurantError });
            var careStateError = CareOrderPaymentStateError(order);
            if (careStateError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careStateError });

            // 计算新 out_trade_no：用订单下所有 payment 的最大序号+1（与 wechat 版同算法）
            var careCardError = await CareCardSaleService.PaymentErrorAsync(_db, order, payment.amount, "支付宝", sessionMemberId, true);
            if (careCardError != null) return Ok(new ApiResult<OrderPayment?> { code = 1, message = careCardError, data = null });
            List<OrderPayment> allPayments = await _db.orderPayment.Where(p => p.order_id == order.id)
                .OrderByDescending(p => p.out_trade_no).AsNoTracking().ToListAsync();
            string? outTradeNo = allPayments.Count > 0 ? allPayments[0].out_trade_no : null;
            if (outTradeNo == null)
            {
                outTradeNo = order.code + "_ZF_" + allPayments.Count.ToString().PadLeft(2, '0');
            }
            else
            {
                string[] outTradeNoArr = outTradeNo.Split('_');
                int outNum = int.Parse(outTradeNoArr[outTradeNoArr.Length - 1].Trim()) + 1;
                outTradeNo = order.code + "_ZF_" + outNum.ToString().PadLeft(2, '0');
            }

            // 付款会员与代付标记。免验证订单按本次登录账号重写（认不出就留空）；其它订单认不出时沿用原值
            bool skipsVerify = await AlipayPayRules.SkipsPhoneVerifyAsync(_db, order.member_id);
            int? payerMemberId = skipsVerify ? sessionMemberId : sessionMemberId ?? payment.member_id;
            if (payment.member_id != null && payerMemberId != null && payment.member_id != payerMemberId)
            {
                CoreDataModLog log = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "order_payment",
                    field_name = "member_id",
                    key_value = payment.id,
                    scene = "支付顾客换人",
                    member_id = payerMemberId,
                    staff_id = null,
                    prev_value = payment.member_id.ToString(),
                    current_value = payerMemberId.ToString(),
                    trace_id = 0,
                    is_manual = 1,
                    manual_memo = ""
                };
                await _db.coreDataModLog.AddAsync(log);
            }
            if (skipsVerify)
            {
                // 餐饮店员代付按要归的会员比，不按订单现在的会员
                int? ownerId = await RestaurantSelfPayController.PayForMemberOfPaymentAsync(_db, payment.id) ?? order.member_id;
                payment.is_proxy_pay = payerMemberId != null && payerMemberId != ownerId
                    || await RestaurantSelfPayController.ProxyMarkedPaymentAsync(_db, payment.id);
            }
            payment.member_id = payerMemberId;
            // 付款记录上的单号必须一直是建当前这笔交易用的那个：支付回调按单号找记录。
            // 所以只有还没建出交易、或换了付款账号时，才换单号并丢掉旧交易
            if (string.IsNullOrEmpty(payment.ali_trade_no) || payment.ali_buyer_id?.Trim() != buyerId)
            {
                payment.out_trade_no = outTradeNo.Trim();
                payment.ali_trade_no = null;
                payment.response_data = null;
            }
            payment.ali_buyer_id = buyerId;
            payment.pay_method = "支付宝";
            payment.update_date = DateTime.Now;
            _db.orderPayment.Entry(payment).State = EntityState.Modified;
            await _db.SaveChangesAsync();

            // 如果 ali_trade_no 还没生成，调 alipay.trade.create（小程序 appId 的 client）
            if (string.IsNullOrEmpty(payment.ali_trade_no))
            {
                IAopClient client;
                try
                {
                    client = _getAlipayMiniClientForOrder();
                }
                catch (Exception e)
                {
                    return Ok(new ApiResult<OrderPayment?>() { code = 1, message = "支付宝证书加载失败：" + e.Message, data = null });
                }

                string notifyUrl = "https://" + SnowmeetApi.Helpers.PaymentNotifyRules.Host(_http.HttpContext.Request.Host) + "/api/Ali/CallBack";
                AlipayTradeCreateRequest req = new AlipayTradeCreateRequest();
                req.SetNotifyUrl(notifyUrl);
                Aop.Api.Domain.AlipayTradeCreateModel model = new Aop.Api.Domain.AlipayTradeCreateModel();
                model.OutTradeNo = payment.out_trade_no.Trim();
                model.ProductCode = "JSAPI_PAY";
                model.OpAppId = ALIPAY_MINI_APP_ID;
                model.Subject = order.subject?.Trim() ?? ("订单 " + order.code);
                model.Body = string.IsNullOrEmpty(order.description) ? model.Subject : order.description.Trim();
                model.TotalAmount = Math.Round(payment.amount, 2).ToString("0.00");
                model.BuyerOpenId = buyerId;
                model.ExtendParams = new Aop.Api.Domain.ExtendParams { RoyaltyFreeze = "false" };
                req.SetBizModel(model);

                AlipayTradeCreateResponse resp;
                try
                {
                    resp = client.CertificateExecute(req);
                }
                catch (Exception e)
                {
                    return Ok(new ApiResult<OrderPayment?>() { code = 1, message = "支付宝 trade.create 请求异常：" + e.Message, data = null });
                }
                payment.submit_time = DateTime.Now;
                payment.response_data = resp.Body;
                if (resp.IsError || string.IsNullOrEmpty(resp.TradeNo))
                {
                    payment.request_failed = 1;
                    _db.orderPayment.Entry(payment).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                    return Ok(new ApiResult<OrderPayment?>() { code = 1, message = "支付宝 trade.create 失败：" + (resp.SubMsg ?? resp.Msg), data = payment });
                }
                payment.ali_trade_no = resp.TradeNo.Trim();
                payment.notify = notifyUrl;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }

            return Ok(new ApiResult<OrderPayment?>()
            {
                code = 0,
                message = "",
                data = payment
            });
        }

        // 创建支付宝小程序 appId 的 IAopClient（独立证书：AlipayCertificate/2021006157624571/）
        // 与 PaymentIdentityController._getAlipayMiniClient 同构，复用证书目录但跨控制器各自维护，避免循环依赖
        private const string ALIPAY_MINI_APP_ID = "2021006157624571";
        private IAopClient _getAlipayMiniClientForOrder()
        {
            const string appId = ALIPAY_MINI_APP_ID;
            string certPath = Util.workingPath + "/AlipayCertificate/" + appId;
            string privateKey = System.IO.File.OpenText(certPath + "/private_key_" + appId + ".txt").ReadToEnd().Trim();
            CertParams certParams = new CertParams
            {
                AlipayPublicCertPath = certPath + "/alipayCertPublicKey_RSA2.crt",
                AppCertPath = certPath + "/appCertPublicKey_" + appId + ".crt",
                RootCertPath = certPath + "/alipayRootCert.crt"
            };
            return new DefaultAopClient("https://openapi.alipay.com/gateway.do", appId, privateKey, "json", "1.0", "RSA2", "utf-8", false, certParams);
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<OrderPayment>>> WechatPay(int orderId, double? amount,
            string sessionKey, string sessionType = "wechat_mini_openid", bool needShare = false)
            => await WithCarePaymentLock(orderId, () => WechatPayCore(orderId, amount, sessionKey, sessionType, needShare));

        private async Task<ActionResult<ApiResult<OrderPayment>>> WechatPayCore(int orderId, double? amount,
            string sessionKey, string sessionType, bool needShare)
        {
            string payMethod = "微信支付";
            Models.Order? order = await GetOrder(orderId);
            string message = "";
            if (order.closed == 1)
            {
                message = "订单已关闭";
            }
            double realPayAmount = (amount == null) ? 0 : (double)amount;
            realPayAmount = order.totalCharge;
            if (order.paidAmount > 0)
            {
                message = "订单已经支付过";
            }
            MemberController _memberHelper = new MemberController(_db, _config);
            var (member, payerOpenId) = await _memberHelper.GetWechatPayerBySessionKey(sessionKey, sessionType);
            if (member == null || string.IsNullOrWhiteSpace(payerOpenId))
            {
                message = "未找到用户";
            }
            if (!message.Trim().Equals(""))
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = message,
                    data = null
                });
            }
            OrderPayment payment = await GetReadyOrderPayment(order, amount, payMethod, member.id, payerOpenId, needShare);
            order.pay_flow_status = Models.Order.PayFlowStatus.支付中.ToString();
            //order.update_date = DateTime.Now;
            await UpdateOrder(order, member.id, null, "微信支付点击支付按钮");
            return Ok(new ApiResult<OrderPayment>()
            {
                code = 0,
                message = "",
                data = payment
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> EffectUnpaidOrder(int orderId,
            string? payMethod, bool payLater, string sessionKey, string sessionType = "wechat_mini_openid", double? amount = null)
            => await WithRestaurantPaymentLock(orderId, () => WithCarePaymentLock(orderId, () => EffectUnpaidOrderCore(orderId, payMethod, payLater, sessionKey, sessionType, amount), dispatchVoucher: true));

        // 餐饮现金、京东收银：店员填多少收多少，少收的剩下继续待付。due 是店员屏幕上的应付，和现在对不上就不收（防重复点、金额变了）。
        // 返回错误提示，成功返回 null
        internal Task<string?> CollectRestaurantAtCounterAsync(int orderId, string payMethod, decimal amount, decimal? due, string sessionKey)
            => WithRestaurantPaymentLock(orderId, async () =>
            {
                var order = await GetOrder(orderId);
                var error = RestaurantOnlinePaymentError(order, null);
                if (error != null) return error == "本单无需在线支付" ? "订单已收款，不用再收" : error;
                if (due != null && Math.Round((decimal)order.paying_amount!.Value, 2, MidpointRounding.AwayFromZero) != due)
                    return "应付金额有变化，请核对后重试";
                var result = await EffectUnpaidOrderCore(orderId, payMethod, false, sessionKey, "wechat_mini_openid", (double)amount, true);
                dynamic outcome = ((ObjectResult)result.Result!).Value!;
                return outcome.code == 0 ? null : (string)outcome.message;
            });

        private async Task<ActionResult<ApiResult<Models.Order?>>> EffectUnpaidOrderCore(int orderId,
            string? payMethod, bool payLater, string sessionKey, string sessionType, double? amount = null, bool counterAmount = false)
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.Order order = await GetOrder(orderId);
            if (order != null)
            {
                if (order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource
                    && order.availablePayments.Any(p => p.refunds.Any(r => r.state != 1)))
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "退款结果尚未确认，请先核查" });
                var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, order.paying_amount, payLater ? "挂账" : payMethod);
                if (cardError != null) return Ok(new ApiResult<Models.Order?> { code = 1, message = cardError, data = null });
                var careStateError = CareOrderPaymentStateError(order);
                if (careStateError != null) return Ok(new ApiResult<Models.Order?> { code = 1, message = careStateError, data = null });
            }
            /*
            if (order.paidAmount >= order.totalCharge)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "订单已支付",
                    data = null
                });
            }
            */
            if (order.dealed != 0)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "无效订单",
                    data = null
                });
            }
            if (payLater && await CareProxyDepositService.IsPendingAsync(_db, orderId))
                return Ok(new ApiResult<object?>() { code = 1, message = "他人储值支付的订单不能改为挂账", data = null });
            // 暂不允许个人微信转账：列表里已隐藏，这里挡住手工填写（规则见 PayMethodRules）
            if (!payLater && PayMethodRules.IsPersonalWechatTransfer(payMethod))
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "暂不允许个人微信转账收款",
                    data = null
                });
            }
            bool ok = await InvalidatePendingOrderPayments(order, staff.id, payLater ? "切换为挂账" : "切换为" + (payMethod ?? ""));
            if (!ok)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "原支付方式撤回失败,请重试",
                    data = null
                });
            }
            OrderPayment payment;
            if (payLater)
            {
                payment = new OrderPayment()
                {
                    id = 0,
                    order_id = orderId,
                    amount = (double)order.paying_amount,
                    pay_method = null,
                    is_debt = 1,
                    staff_id = staff.id,
                    create_date = DateTime.Now
                };

            }
            else if (payMethod != null && !payMethod.Trim().Equals("微信支付") && !payMethod.Trim().Equals("支付宝"))
            {
                double payAmount = (double)(order.paying_amount ?? 0);
                if (counterAmount) payAmount = amount!.Value;
                else if (!payLater && order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource
                    && (order.pay_option ?? "").Trim() == "挂账" && amount != null)
                {
                    if (!double.IsFinite(amount.Value) || amount.Value <= 0
                        || Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero) != amount.Value
                        || amount.Value > Math.Round(payAmount, 2, MidpointRounding.AwayFromZero) + 0.000001)
                        return Ok(new ApiResult<object?>() { code = 1, message = "付款金额需大于0且不超过待还金额", data = null });
                    payAmount = amount.Value;
                }
                payment = new OrderPayment()
                {
                    id = 0,
                    order_id = orderId,
                    amount = payAmount,
                    pay_method = payMethod,
                    is_debt = 0,
                    status = OrderPayment.PaymentStatus.支付成功.ToString(),
                    staff_id = staff.id,
                    paid_date = DateTime.Now,
                    create_date = DateTime.Now
                };
            }
            else
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "支付方式不支持",
                    data = null
                });
            }
            if (payment.amount > 0)
            {
                await _db.orderPayment.AddAsync(payment);
                await _db.SaveChangesAsync();
                await _db.order.Entry(order).Collection(o => o.payments).LoadAsync();
                CoreDataModLog log = new CoreDataModLog()
                {
                    table_name = "Order",
                    field_name = "OrderState",
                    key_value = orderId,
                    prev_value = null,
                    current_value = Models.Order.OrderStatus.支付成功.ToString(),
                    staff_id = staff.id,
                    is_manual = 1,
                    scene = "手工收款",
                    create_date = DateTime.Now
                };
                await _db.coreDataModLog.AddAsync(log);
                await _db.SaveChangesAsync();
                await UpdateOrder(order, null, staff.id, "手动确认支付");
            }

            if (order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource)
            {
                // 外层已持餐饮订单锁，不能再次进入同一个非重入锁。
                await DealSuccessPaidOrderCore(order, payment.id);
            }
            else if (order.type == "租赁" && payment.amount == 0 && !payLater)
            {
                // 0 元确认没有支付记录，不能通过支付回调查找 payment.id。
                await DealSuccessPaidOrderUnlocked(order.id, null, staff.id);
            }
            else await DealSuccessPaidOrder(order.id, payment.id);
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }

        // 订单生效后：若归属会员的姓名或性别为空，用开单时填的姓名/性别快照(contact_name/contact_gender)补上。
        // 只填空、不覆盖已有值；散客单(member_id==null)直接跳过；重复调用无副作用（幂等）。
        //
        // ⚠️ 必须挂在「所有让订单生效的路径」上，不是只挂支付成功——生效路径散落在 5 处：
        //   ① DealSuccessPaidOrder    微信/支付宝支付回调（EffectUnpaidOrder 的现金/挂账确认也转调它）
        //   ② PlaceOrder              旧版开单：0 元养护单 place 即生效
        //   ③ PlaceCareOrder          新版养护开单：无权益的 0 元单 place 即生效
        //   ④ PayWithDeposit          储值支付（租赁付租金 / 养护全额）
        //   ⑤ WriteoffCareOrder       养护 0 元核销 / 储值全覆盖单核销
        // 后三条压根不经过支付回调，2026-06-30 首版只挂了 ①，养护/储值/0 元单一律补不上（2026-07-26 补齐）。
        // 今后新增任何「订单生效」入口，都要在那里补一次调用。
        [NonAction]
        public async Task SupplementMemberProfileFromOrder(Models.Order order)
        {
            if (order == null || order.member_id == null)
            {
                return;
            }
            // 跟踪器里可能已经有同 id 的 Member 实例：调用方（如 PayWithDeposit）对 order 做过
            // Entry().State=Modified，EF 会沿导航图把 order.member 一并附加进来。这时再 attach
            // 一个新查出来的实例就会撞键（"another instance with the same key value is already
            // being tracked"）。优先复用已跟踪的那个，让 5 个调用点都不必操心各自的跟踪状态。
            Models.Member member = _db.member.Local.Where(m => m.id == order.member_id).FirstOrDefault();
            bool alreadyTracked = member != null;
            if (member == null)
            {
                member = await _db.member.Where(m => m.id == order.member_id).FirstOrDefaultAsync();
            }
            if (member == null)
            {
                return;
            }
            bool changed = false;
            if (string.IsNullOrWhiteSpace(member.real_name) && !string.IsNullOrWhiteSpace(order.contact_name))
            {
                member.real_name = order.contact_name.Trim();
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(member.gender) && !string.IsNullOrWhiteSpace(order.contact_gender))
            {
                member.gender = order.contact_gender.Trim();
                changed = true;
            }
            if (changed)
            {
                member.update_date = DateTime.Now;
                // 全局 NoTracking，未被跟踪的实例必须显式标记才会写库；
                // 已被跟踪的实例（上面复用来的）由变更跟踪自动识别，再 attach 一次反而会撞键
                if (!alreadyTracked)
                {
                    _db.member.Entry(member).State = EntityState.Modified;
                }
                CoreDataModLog log = CoreDataModLog.CreateManualLog("member", "", member.id, "订单生效补全会员资料",
                    null, null, null, member.real_name + "/" + member.gender,
                    "订单 " + (string.IsNullOrEmpty(order.code) ? ("#" + order.id) : order.code) + " 快照补全空姓名/性别");
                await _db.coreDataModLog.AddAsync(log);
                await _db.SaveChangesAsync();
            }
        }

        [HttpGet]
        public async Task DealSuccessPaidOrder(int orderId, int? paymentId = null)
        {
            await WithRestaurantPaymentLock(orderId, async () => { await DealSuccessPaidOrderUnlocked(orderId, paymentId); return true; });
        }

        private async Task DealSuccessPaidOrderUnlocked(int orderId, int? paymentId, int? zeroRentConfirmedBy = null)
        {
            if (await new CareCardSaleService(_db, _config, _http).CompletePaidAsync(orderId, paymentId)) return;
            Models.Order order = await _db.order.Where(o => o.id == orderId)
                .AsNoTracking().FirstOrDefaultAsync();
            await using var careTransaction = order.type == "养护" && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                if (order.type == "养护") await CareCardSaleService.LockAsync(_db, "care-card-order:" + order.id);
                await DealSuccessPaidOrderCore(order, paymentId, zeroRentConfirmedBy);
                if (careTransaction != null) await careTransaction.CommitAsync();
            }
            catch
            {
                if (careTransaction != null) { await careTransaction.RollbackAsync(); _db.ChangeTracker.Clear(); }
                throw;
            }
            if (careTransaction != null) await careTransaction.DisposeAsync();
            if (_db.Database.CurrentTransaction == null)
            {
                var voucherService = new FoodVoucherService(_db, _config, _http);
                if (order.type == "养护")
                    await voucherService.DispatchAsync("care_paid", order.id);
                else if (order.type == "租赁" && paymentId.HasValue)
                    await voucherService.DispatchAsync("deposit", paymentId.Value);
            }
        }

        private async Task DealSuccessPaidOrderCore(Models.Order order, int? paymentId, int? zeroRentConfirmedBy = null)
        {
            order.dealed = 1;
            order.pay_flow_status = Models.Order.PayFlowStatus.已支付.ToString();
            order.paying_amount = null;
            if (order.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource)
            {
                var current = await GetOrder(order.id);
                var outstanding = Math.Max(0, Math.Round(current.totalCharge - current.surplusAmount, 2, MidpointRounding.AwayFromZero));
                if (outstanding > 0)
                {
                    order.dealed = 0;
                    order.paying_amount = outstanding;
                    order.pay_flow_status = Models.Order.PayFlowStatus.待支付.ToString();
                }
            }
            // 养护混合支付（储值先抵扣一部分）：已付 + 挂账没达到订单总额之前不生效，应付改为还差的金额。
            // 订单没有储值抵扣时返回 null，保持原来「一次付清即生效」的行为。
            double? careOutstanding = await CareDepositPartService.OutstandingAsync(_db, order);
            if (careOutstanding > 0)
            {
                order.dealed = 0;
                order.paying_amount = careOutstanding;
                order.pay_flow_status = Models.Order.PayFlowStatus.待支付.ToString();
            }
            // PaymentIdentity 决策时机：用户在 payment_entry 选完后仅暂存到 OrderPayment（member_id/is_proxy_pay），
            // Order.member_id 与 wechat_unverified 在此处支付真正成功后才同步，避免中途放弃导致归属错乱。
            if (paymentId != null)
            {
                OrderPayment paidOp = await _db.orderPayment.Where(p => p.id == paymentId.Value)
                    .AsNoTracking().FirstOrDefaultAsync();
                if (paidOp != null)
                {
                    bool verifiedBefore = order.wechat_unverified;
                    int? memberBefore = order.member_id;
                    // 「正常支付（订单转归我）」语义:无论订单原本有无 member_id,都同步为付款方
                    // 「替人代付（订单仍归原会员）」由 is_proxy_pay==true 拦截,不会误转
                    // scanner == order 原归属 时,paidOp.member_id == order.member_id,赋值无副作用
                    // 已挂会员的养护单一律不转给付款人（别人代付时券、卡、季卡开卡、养护完成赠券都归原会员），
                    // 不论走的是哪条付款路径（OrderVerifiedRules.KeepOrderMemberOnPaid）
                    // 支付宝付免验证订单同样不转归属：付款人没验证过手机号，是谁付的只记在付款记录上（AlipayPayRules）
                    // 餐饮店员勾的「他人代付」只是记录：订单还没有会员时，照旧归付款人
                    bool proxyRecordOnly = paidOp.is_proxy_pay && order.type?.Trim() == "餐饮" && order.member_id == null
                        && await RestaurantSelfPayController.ProxyMarkedPaymentAsync(_db, paidOp.id);
                    if ((paidOp.is_proxy_pay == false || proxyRecordOnly) && paidOp.member_id != null
                        && !OrderVerifiedRules.KeepOrderMemberOnPaid(order.type, order.member_id)
                        && !(paidOp.pay_method?.Trim() == "支付宝"
                             && await AlipayPayRules.SkipsPhoneVerifyAsync(_db, order.member_id)))
                    {
                        order.member_id = paidOp.member_id;
                    }
                    // 餐饮店员代付：不管谁付的，订单都归店员输入的手机号对应的会员
                    if (order.type?.Trim() == "餐饮"
                        && await RestaurantSelfPayController.PayForMemberOfPaymentAsync(_db, paidOp.id) is int payForMemberId)
                        order.member_id = payForMemberId;
                    // wechat_unverified 语义注意：本字段 1 = 「已通过微信核验为本人」，与字面相反（历史命名）。
                    // 规则见 OrderVerifiedRules.ResolveOnPaid：订单会员本人微信付款 → 1；此前已核验
                    // （开单前扫码报到 / 扫过核验码）且这次付款没有改订单会员 → 保持 1；其余 0。
                    // 2026-10-23 前是「非本人微信付款一律 0」，会把开单前已核验的单在支付宝付款后冲回 0。
                    order.wechat_unverified = OrderVerifiedRules.ResolveOnPaid(verifiedBefore, memberBefore,
                        order.member_id, paidOp.pay_method, paidOp.is_proxy_pay, paidOp.member_id);
                }
            }
            await UpdateOrder(order, null, null, "支付成功");
            // 归属会员姓名/性别为空时，用订单快照补全（支付成功 + EffectUnpaidOrder 确认均汇聚于此）
            await SupplementMemberProfileFromOrder(order);
            CoreDataModLog orderSucLog = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁支付回调",
                null, null, null, order.type, "支付成功，检查订单类型");
            await _db.coreDataModLog.AddAsync(orderSucLog);
            await _db.SaveChangesAsync();
            OrderShareController _shareHelper = new OrderShareController(_db, _config, _http);
            switch (order.type)
            {
                case "租赁":
                    if (zeroRentConfirmedBy.HasValue)
                    {
                        // 招待项已在 PlaceRentOrder 生效；其余原始租赁按正常发放和计租规则生效。
                        var rentalIds = await _db.rental.AsNoTracking()
                            .Where(r => r.order_id == order.id && r.valid == 1 && r.appending == null && !r.entertain)
                            .Select(r => r.id).ToListAsync();
                        var rentHelper = new RentController(_db, _config, _http);
                        foreach (var rentalId in rentalIds)
                            await rentHelper.EffectRental(rentalId, zeroRentConfirmedBy.Value);
                        break;
                    }
                    CoreDataModLog orderLog = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁支付回调", null, null, null,
                        paymentId.ToString(), "支付成功，开始生效租赁订单");
                    await _db.coreDataModLog.AddAsync(orderLog);
                    await _db.SaveChangesAsync();
                    RentController _rentHelper = new RentController(_db, _config, _http);
                    await _rentHelper.EffectRentOrder(order.id, (int)paymentId);
                    break;
                case "养护":
                    if (careOutstanding > 0) break;   // 混合支付还没付清，先不生效
                    CoreDataModLog orderCareLog = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁支付回调", null, null, null,
                        paymentId.ToString(), "支付成功，开始生效养护订单");
                    await _db.coreDataModLog.AddAsync(orderCareLog);
                    await _db.SaveChangesAsync();
                    CareController _careHelper = new CareController(_db, _config, _http);
                    await _careHelper.EffectCareOrder(order.id);
                    break;
                case "零售":
                    await RetailCardService.GrantAsync(_db, order);
                    break;
                case "雪票":
                    CoreDataModLog orderSkiPassLog = CoreDataModLog.CreateManualLog("Order", "", order.id, "雪票支付回调", null, null, null,
                        paymentId.ToString(), "支付成功，开始生成雪票");
                    await _db.coreDataModLog.AddAsync(orderSkiPassLog);
                    await _db.SaveChangesAsync();
                    SkiPassController _skiPassHelper = new SkiPassController(_db, _config, _http);
                    await _skiPassHelper.CreateSkiPass(order.id);
                    List<OrderShare> shares = await _db.orderShare.Where(s => s.valid && s.order_id == order.id).AsNoTracking().ToListAsync();
                    for (int i = 0; i < shares.Count; i++)
                    {
                        await _shareHelper.CreatePaymentShare(shares[i]);
                    }
                    break;
                case "聚合":
                    try
                    {
                        TicketController _ticketHelper = new TicketController(_db, _config);
                        await _ticketHelper.CreateTicketByUnipayOrder(order);

                    }
                    catch
                    {

                    }
                    break;
                case "餐饮":
                    try
                    {
                        await new Services.Fnb.MeituanOrderSyncService(_db)
                            .SolidifyPreMatchedSelfPayAsync(order.id, new Services.Fnb.MeituanCollectorTriggerClient());
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("餐饮自助收款固化美团订单匹配失败：" + ex.Message);
                    }
                    break;
                default:
                    break;
            }
        }
        [NonAction]
        public async Task<Models.OrderPayment?> QueryPaymentPaid(int paymentId)
        {
            DateTime startTime = DateTime.Now;
            OrderPayment? payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
            while (payment != null && (payment.status ?? "").Trim() == OrderPayment.PaymentStatus.待支付.ToString()
                && payment.valid == 1 && (DateTime.Now - startTime).TotalSeconds <= 7200)
            {
                await Task.Delay(1000);
                payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
            }
            return payment;
        }
        [NonAction]
        public async Task<Models.Order?> QueryOrderPaid(int orderId)
        {
            DateTime startTime = DateTime.Now;
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            OrderPayment payment = await _db.orderPayment.Where(p => p.order_id == orderId && p.valid == 1 && p.queryed == 0
                && p.status.Trim().Equals(OrderPayment.PaymentStatus.待支付.ToString())
                && p.create_date > DateTime.Now.AddHours(-2)).AsNoTracking()
                .OrderByDescending(p => p.id).FirstOrDefaultAsync();
            int? paymentId = null;
            for (; (payment != null && order.dealed == 0 && (DateTime.Now - startTime).Seconds <= 3600);)
            {
                Thread.Sleep(1000);
                if (paymentId == null)
                {
                    paymentId = payment.id;
                }
                payment = await _db.orderPayment.Where(p => p.order_id == orderId && p.valid == 1 && p.queryed == 0
                && p.status.Trim().Equals(OrderPayment.PaymentStatus.待支付.ToString())
                && p.create_date > DateTime.Now.AddHours(-2)).AsNoTracking()
                .OrderByDescending(p => p.id).FirstOrDefaultAsync();
                order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            }


            if (paymentId != null)
            {
                payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
                payment.queryed = 1;
                payment.order = null;
                try
                {
                    _db.orderPayment.Entry(payment).State = EntityState.Modified;
                }
                catch
                {

                }
            }
            order.queryed = 1;
            order.update_date = DateTime.Now;
            try
            {
                _db.order.Entry(order).State = EntityState.Modified;
            }
            catch
            {

            }
            await _db.SaveChangesAsync();
            for (int i = 0; order.payments != null && i < order.payments.Count; i++)
            {
                order.payments[i].order = null;
            }
            //order.payments = null;
            return order;
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> CancelPaying(int orderId, string sessionKey,
        string sessionType = "wechat_mini_openid", int? paymentId = null)
            => await WithRestaurantPaymentLock(orderId, () => CancelPayingCore(orderId, sessionKey, sessionType, paymentId));

        private async Task<ActionResult<ApiResult<Models.Order>>> CancelPayingCore(int orderId, string sessionKey,
        string sessionType, int? paymentId)
        {
            bool isCareOrder = await _db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.type == "养护");
            if (!isCareOrder) return await CancelPayingUnlockedCore(orderId, sessionKey, sessionType, paymentId);
            await using var careTx = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
                var result = await CancelPayingUnlockedCore(orderId, sessionKey, sessionType, paymentId);
                if (careTx != null) await careTx.CommitAsync();
                return result;
            }
            catch
            {
                if (careTx != null) { await careTx.RollbackAsync(); _db.ChangeTracker.Clear(); }
                throw;
            }
        }

        private async Task<ActionResult<ApiResult<Models.Order>>> CancelPayingUnlockedCore(int orderId, string sessionKey,
        string sessionType, int? paymentId)
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.Order order = await GetOrder(orderId);
            if (paymentId != null && !await _db.orderPayment.AsNoTracking().AnyAsync(p => p.id == paymentId && p.order_id == orderId && p.valid == 1 && p.status == "待支付"))
                return Ok(new ApiResult<Models.Order> { code = 0, message = "", data = order });
            bool needOrderUpdate = false;
            bool isFirstSetPayMethod = true;
            if (order.current_pay_method != null)
            {
                isFirstSetPayMethod = false;
                order.current_pay_method = null;
                needOrderUpdate = true;
            }
            if (order.pay_flow_status != null)
            {
                order.pay_flow_status = null;
                needOrderUpdate = true;
            }
            bool canceled = await InvalidatePendingOrderPayments(order, staff.id, "重新选择支付方式", paymentId);
            await _db.SaveChangesAsync();
            if (canceled)
            {
                if (needOrderUpdate)
                {
                    await UpdateOrder(order, null, staff.id, "修改支付方式");
                }
                if (!isFirstSetPayMethod)
                {
                    CoreDataModLog log = new CoreDataModLog()
                    {
                        table_name = "Order",
                        field_name = "OrderState",
                        key_value = orderId,
                        prev_value = null,
                        current_value = Models.Order.OrderStatus.待生成.ToString(),
                        staff_id = staff.id,
                        is_manual = 1,
                        scene = "重新选择支付方式",
                        create_date = DateTime.Now
                    };
                    await _db.coreDataModLog.AddAsync(log);
                    await _db.SaveChangesAsync();
                }
                return Ok(new ApiResult<Models.Order>()
                {
                    code = 0,
                    message = "",
                    data = order
                });
            }
            else
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "订单无法修改",
                    data = null
                });
            }
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetUnCommonPayMethod()
        {
            var list = await _db.orderPayment.FromSqlRaw(" select distinct pay_method from order_payment where valid = 1 and status = '"
                + OrderPayment.PaymentStatus.支付成功.ToString() + "' and pay_method not in ('微信支付','支付宝','京东收银','POS机刷卡', '现金') ")
                .OrderBy(p => p.pay_method).AsNoTracking().Select(p => p.pay_method).ToListAsync();
            // 暂不允许个人微信转账：以「微信转账」结尾的不给选（规则见 PayMethodRules）
            list = list.Where(m => !PayMethodRules.IsPersonalWechatTransfer(m)).ToList();
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = list
            });
        }

        [HttpGet("{key}")]
        public async Task<ActionResult<ApiResult<List<CoreDataModLog>>>> LoadLogs(string tableName, string fieldName, int key)
        {
            List<CoreDataModLog> logs = await _db.coreDataModLog.Where(l => l.table_name.ToLower().Trim().Equals(tableName)
                && l.field_name.ToLower().Trim().Equals(fieldName) && l.key_value == key).OrderByDescending(l => l.id).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<CoreDataModLog>>()
            {
                code = 0,
                message = "",
                data = logs
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<CoreDataModLog?>>> LogShowWechatQrCode(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null && staff.title_level < 100)
            {
                return Ok(new ApiResult<CoreDataModLog?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            CoreDataModLog log = new CoreDataModLog()
            {
                table_name = "Order",
                field_name = "OrderState",
                key_value = orderId,
                prev_value = null,
                current_value = Models.Order.OrderStatus.待支付.ToString(),
                staff_id = staff.id,
                is_manual = 1,
                scene = "显示微信支付二维码",
                create_date = DateTime.Now
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<CoreDataModLog?>()
            {
                code = 0,
                message = "",
                data = log
            });
        }
        /// <summary>
        /// 开单时门店是怎么来的（自动识别 / 手动选择 / 自动兜底）和当时的 beacon 信号，写进修改日志供排查。
        /// 每单只记第一次，不改订单。
        /// </summary>
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<bool>>> LogShopSource(int orderId, [FromBody] OrderShopSource source,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<bool> { code = 1, message = "没有权限" });
            if (source == null || !OrderShopSource.Sources.Contains(source.source))
                return Ok(new ApiResult<bool> { code = 1, message = "门店来源不正确" });
            var order = await _db.order.AsNoTracking().Where(o => o.id == orderId).Select(o => new { o.shop }).FirstOrDefaultAsync();
            if (order == null)
                return Ok(new ApiResult<bool> { code = 1, message = "没有找到订单" });
            if (!await _db.coreDataModLog.AnyAsync(l => l.table_name == OrderShopSource.TABLE
                && l.field_name == OrderShopSource.FIELD && l.key_value == orderId))
            {
                await _db.coreDataModLog.AddAsync(new CoreDataModLog
                {
                    table_name = OrderShopSource.TABLE,
                    field_name = OrderShopSource.FIELD,
                    key_value = orderId,
                    scene = "开单门店来源",
                    staff_id = staff.id,
                    current_value = source.ToLogValue(order.shop),
                    create_date = DateTime.Now
                });
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<bool> { code = 0, message = "", data = true });
        }
        [HttpGet("{paymentId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> GetOrderFromPaymentByCustomer(int paymentId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            if (!(await RestaurantSelfPayAccess.Check(_db, paymentId, sessionKey)).allowed)
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "请使用扫码的微信查看" });
            MemberController _memberHelper = new MemberController(_db, _config);
            // 散客 / sessionKey 失效 / 解析失败时不应抛 500 阻塞查待支付单。下方 member==null 兜底已就位。
            Member member = null;
            try
            {
                member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GetMemberBySessionKey failed for paymentId={paymentId}: {ex.Message}");
            }

            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
            if (payment == null || payment.valid == 0)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有找到",
                    data = null
                });
            }
            // 顾客扫码打开支付页时落「已扫码」时间戳（仅首次、仅待支付），供收银端实时显示状态。
            // 只更这一个字段，不影响下方只读取单逻辑。
            if (payment.customer_open_date == null
                && payment.status.Trim() == OrderPayment.PaymentStatus.待支付.ToString())
            {
                OrderPayment trackedPayment = await _db.orderPayment.AsTracking().FirstOrDefaultAsync(p => p.id == paymentId);
                if (trackedPayment != null && trackedPayment.customer_open_date == null)
                {
                    trackedPayment.customer_open_date = DateTime.Now;
                    await _db.SaveChangesAsync();
                }
            }
            Models.Order order = await GetOrder(payment.order_id);
            // 游客(member==null)允许查看待支付订单准备付款;但已支付订单仅对相关会员开放
            if (payment.status.Trim() == OrderPayment.PaymentStatus.支付成功.ToString()
             && (member == null || (order.member_id != member.id && payment.member_id != member.id))
             && !await IsAlipayBuyerSessionAsync(sessionKey, payment))
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "订单和当前用户无关",
                    data = null
                });
            }
            if (order?.cares != null && order.cares.Count > 0)
            {
                await CareEquipmentMergeService.ApplyAsync(_db, order.cares);
            }
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        // 支付宝付款人看自己付过的单：付款账号可能认不出是哪个会员（免验证直接付款），
        // 所以另认一条：本次支付宝会话的 open_id 就是这笔付款记录上的付款账号
        private async Task<bool> IsAlipayBuyerSessionAsync(string sessionKey, OrderPayment payment)
        {
            string buyer = payment.ali_buyer_id?.Trim() ?? "";
            string sk = Util.UrlDecode(sessionKey ?? "").Trim();
            if (buyer == "" || sk == "") return false;
            return await _db.miniSession.AnyAsync(s => s.session_key.Trim() == sk
                && s.session_type.Trim() == "alipay_payerid" && s.valid == 1 && s.expire_date >= DateTime.Now
                && s.alipay_openid != null && s.alipay_openid.Trim() == buyer);
        }
        // 支付二维码实时状态：供收银端轮询。只读、店员鉴权。
        // stage：waiting(等待扫码) / scanned(顾客已扫码,打开了支付页) / paying(顾客已发起支付) / paid(已支付) / cancelled(已取消)
        [HttpGet("{paymentId}")]
        public async Task<ActionResult<ApiResult<object>>> GetPaymentLiveStatus(int paymentId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId).AsNoTracking().FirstOrDefaultAsync();
            if (payment == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有找到", data = null });
            }
            string status = (payment.status ?? "").Trim();
            string stage;
            if (status == OrderPayment.PaymentStatus.支付成功.ToString())
            {
                stage = "paid";
            }
            else if (payment.valid == 0 || status == OrderPayment.PaymentStatus.取消.ToString())
            {
                stage = "cancelled";
            }
            else if (payment.submit_time != null || payment.prepay_id != null
                || (payment.open_id != null && payment.open_id.Trim() != ""))
            {
                // 顾客已发起支付：出码时 GetWepayPayment 不会预置这些字段，
                // 它们被写上意味着顾客侧已走到 WechatPayByOrderPayment 申请预支付。
                stage = "paying";
            }
            else if (payment.customer_open_date != null)
            {
                stage = "scanned";
            }
            else
            {
                stage = "waiting";
            }
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    paymentId = payment.id,
                    stage = stage,
                    status = payment.status,
                    paid = (stage == "paid")
                }
            });
        }
        [NonAction]
        public async Task<Models.Order> UpdateOrderWithDetail(Models.Order order, int? staffId, int? memberId, string scene)
        {
            Models.Order oriOrder = await GetOrder(order.id);
            for (int i = 0; i < order.retails.Count; i++)
            {
                Retail retail = order.retails[i];
                Retail oriRetail = oriOrder.retails.Where(r => r.id == retail.id).FirstOrDefault();
                if (oriRetail != null)
                {
                    List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Retail>(oriRetail, retail, memberId, staffId, scene);
                    for (int j = 0; j < logs.Count; j++)
                    {
                        await _db.coreDataModLog.AddAsync(logs[j]);
                    }
                }
            }
            List<RetailImage> images = await _db.retailImage.Where(i => i.order_id == order.id).AsNoTracking().ToListAsync();
            for (int i = 0; i < images.Count; i++)
            {
                if (order.retailImages.Any(r => r.id == images[i].id))
                {
                    images[i].valid = true;
                }
                else
                {
                    images[i].valid = false;
                }
                _db.retailImage.Entry(images[i]).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            for (int i = 0; i < images.Count; i++)
            {
                _db.retailImage.Entry(images[i]).State = EntityState.Detached;
            }
            List<RetailImage> newImages = order.retailImages.Where(i => i.id == 0).ToList();
            for (int i = 0; i < newImages.Count; i++)
            {
                newImages[i].valid = true;
                await _db.retailImage.AddAsync(newImages[i]);
            }
            order.update_date = DateTime.Now;
            List<CoreDataModLog> orderLogs = Util.GetUpdateDifferenceLog<Models.Order>(oriOrder, order, memberId, staffId, scene);
            for (int j = 0; j < orderLogs.Count; j++)
            {
                await _db.coreDataModLog.AddAsync(orderLogs[j]);
            }
            _db.Update(order);
            await _db.SaveChangesAsync();
            return order;
        }
        [NonAction]
        public async Task<bool> CheckMi7Code(string mi7Code, int retailId)
        {
            if (!Util.IsValidMi7Code(mi7Code))
            {
                return false;
            }
            List<Retail> rList = await _db.retail.Include(r => r.order)
                .Where(r => r.valid == 1 && r.mi7_code.Trim() == mi7Code && r.id != retailId && r.order.valid == 1)
                .AsNoTracking().ToListAsync();
            if (rList == null || rList.Count == 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<Models.Order?>>> UpdateOrderWithDetailByStaff([FromBody] Models.Order order,
            [FromQuery] string scene, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            bool mi7CodeValid = true;
            for (int i = 0; order.retails != null && i < order.retails.Count; i++)
            {
                Retail retail = order.retails[i];
                if (retail.mi7_code != null)
                {
                    if (!(await CheckMi7Code(retail.mi7_code, retail.id)))
                    {
                        mi7CodeValid = false;
                        break;
                    }
                }
            }
            if (!mi7CodeValid)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "七色米重复",
                    data = null
                });
            }
            order.member = null;
            await KeepStoredTestFlagAsync(order);
            order = await UpdateOrderWithDetail(order, staff.id, null, scene);
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        // 共享：Refund 的核心逻辑（按支付记录分摊校验 + 第三方退款调用 + 全额退完后的收尾清理）。
        // 抽出来是为了让 RentController.FinalizePunchCardSale（购买次卡的"多退"结算腿）能直接复用，
        // 不用再走一遍 HTTP、也不用重复实现"按支付记录分摊+调支付宝/微信退款"这段逻辑。
        // 调用方负责准备好 order（已 GetOrder 加载）、staff、和已经算好金额的 refunds 列表。
        // staff 可为 null：顾客自助发起的退款（如「我的次卡」自助退卡）没有经手店员，
        // payment_refund.staff_id 留空即可（同 StartMyPunchCardPayment 里顾客自助支付单 staff_id=null 的先例）；
        // 这类调用方应在传入的 refunds 上预填 oper_member_id，把"谁发起的"记在会员维度。
        [NonAction]
        public async Task<ApiResult<Models.Order?>> RefundCore(Models.Order order, Staff? staff, List<OrderPaymentRefund> refunds,
            bool rentLockHeld = false, bool approvedCareApplication = false, bool approvedRentalCardDeposit = false)
        {
            if (order?.type == "租赁" && !rentLockHeld)
                return await SnowmeetApi.Services.Rent.RentAppendOrderLock.Run(_db, order.id, async () =>
                    await RefundCore(await GetOrder(order.id), staff, refunds, true, approvedCareApplication, approvedRentalCardDeposit));
            // 押金已转用于新租赁时，不能把占用中的部分再次退款；包括尚未完成的退款申请。
            if (order?.type == "租赁" && await _db.guarantyTransfer.AsNoTracking().AnyAsync(t => t.order_id == order.id && t.valid == 1))
            {
                var quote = await new SnowmeetApi.Services.Rent.GuarantyTransferService(_db)
                    .CalculateAsync(order, new List<Rental>());
                if (refunds == null || refunds.Any(r => !double.IsFinite(r.amount) || r.amount <= 0)
                    || refunds.Select(r => r.payment_id).Distinct().Count() != refunds.Count
                    || Math.Round(refunds.Sum(r => r.amount), 2) > Math.Round(quote.refundable, 2))
                    return new ApiResult<Models.Order?> { code = 1, message = "可退押金已变化，请刷新后重试" };
                foreach (var refund in refunds)
                {
                    var payment = order.availablePayments.FirstOrDefault(p => p.id == refund.payment_id);
                    var alreadyRequested = await _db.orderPaymentRefund.AsNoTracking().Where(r => r.payment_id == refund.payment_id)
                        .Where(RefundRequestRules.CountsAsRequested).SumAsync(r => (double?)r.amount) ?? 0;
                    if (payment == null || Math.Round(alreadyRequested + refund.amount, 2) > Math.Round(payment.amount, 2))
                        return new ApiResult<Models.Order?> { code = 1, message = "该笔支付的可退金额已变化，请刷新后重试" };
                }
            }
            await using var careTx = order?.type == "养护" && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            if (careTx != null) await CareCardSaleService.LockAsync(_db, "care-card-order:" + order.id);
            if (order?.type == "养护" && !approvedCareApplication && await _db.careRefundApproval.AsNoTracking().AnyAsync(a => a.order_id == order.id
                    && (a.status == "pending" || a.status == "processing" || a.status == "unknown")))
                return new ApiResult<Models.Order?> { code = 1, message = "已有待处理退款申请，请在授权页面处理" };
            if (order?.type == "养护" && staff != null
                && await CareRefundApprovalService.RequiresApprovalAsync(_db, order.id, staff.title_level))
                return new ApiResult<Models.Order?> { code = 1, message = CareRefundApprovalService.ApprovalRequired };
            if (await CareCardSaleService.ContainsCardSaleAsync(_db, order.id)
                && !(order.type == "租赁" && approvedRentalCardDeposit))
                return new ApiResult<Models.Order?> { code = 1, message = "含卡订单不允许退款，取消养护只返还次数", data = null };
            int orderId = order.id;
            string message = "";
            for (int i = 0; i < refunds.Count; i++)
            {
                OrderPaymentRefund refund = refunds[i];
                OrderPayment payment = order.availablePayments.Where(p => p.id == refund.payment_id).FirstOrDefault();
                if (payment == null)
                {
                    message = "该笔支付记录不存在";
                    break;
                }
                else if (Math.Round(payment.refundedAmount + refund.amount, 2) > Math.Round(payment.amount, 2))
                {
                    message = "退款金额超过可退款金额";
                    break;
                }
                else
                {
                    refund.out_refund_no = payment.out_trade_no + "_TK_" + (payment.refunds.Count + 1).ToString().PadLeft(2, '0');
                    refund.order_id = orderId;
                    refund.staff_id = staff?.id;
                    refund.create_date = DateTime.Now;
                    if (payment.pay_method != "微信支付" && payment.pay_method != "支付宝")
                    {
                        refund.state = 1;
                    }
                    else
                    {
                        refund.state = 0;
                    }
                    refund.refund_id = "";
                    await _db.orderPaymentRefund.AddAsync(refund);
                }
            }
            if (!message.Trim().Equals(""))
            {
                return new ApiResult<Models.Order?>() { code = 1, message = message, data = null };
            }
            await _db.SaveChangesAsync();
            // 养护混合支付订单：储值部分的退款在同一个事务里自动退回储值账户。
            if (order.type == "养护")
                await CareDepositPartService.CreditBackRefundsAsync(_db, refunds, staff?.id);
            if (careTx != null) { await careTx.CommitAsync(); await careTx.DisposeAsync(); }
            AliController? _aliHelper = null;
            TenpayController? _weHelper = null;
            for (int i = 0; i < refunds.Count; i++)
            {
                OrderPaymentRefund refund = refunds[i];
                OrderPayment payment = order.availablePayments.Where(p => p.id == refund.payment_id).FirstOrDefault();
                switch (payment.pay_method.Trim())
                {
                    case "支付宝":
                        _aliHelper ??= new AliController(_db, _config, _http);
                        refund = await _aliHelper.Refund(refund.id, approvedRentalCardDeposit);
                        break;
                    case "微信支付":
                        _weHelper ??= new TenpayController(_db, _config, _http);
                        refund = await _weHelper.Refund(refund.id, approvedRentalCardDeposit);
                        break;
                    default:
                        break;
                }
            }
            order = await GetOrder(orderId);

            // 全部退款后（确有退款且应退押金已退完）：清理订单上未确认的追加草稿（appending=true、append_commit_time=null）。
            // 草稿阶段不建 Guaranty、不影响 paying_amount，直接置 valid=0 即可。
            // 「追加」是租赁专属功能，非租赁订单（如养护）totalRentUnRefund 恒为 null，必须先判 type 短路，
            // 否则 (double) 强转 null 抛 InvalidOperationException（同下方 order.type == "租赁" 判断同理）。
            if (order.type == "租赁" && order.refundAmount > 0 && Math.Round((double)order.totalRentUnRefund, 2) == 0)
            {
                List<Rental> draftAppendings = await _db.rental
                    .Where(r => r.order_id == orderId && r.valid == 1 && r.appending == true && r.append_commit_time == null)
                    .ToListAsync();
                for (int di = 0; di < draftAppendings.Count; di++)
                {
                    draftAppendings[di].valid = 0;
                    draftAppendings[di].update_date = DateTime.Now;
                    _db.rental.Entry(draftAppendings[di]).State = EntityState.Modified;
                }
                if (draftAppendings.Count > 0)
                {
                    await _db.SaveChangesAsync();
                    order = await GetOrder(orderId);
                }
            }

            // 2026-11-02 用户定：万龙租赁的应分记录改在关单时生成（RentController.CloseOrder），不再在退押金时生成。
            if (order.type == "租赁")
            {
                var voucherService = new FoodVoucherService(_db, _config, _http);
                foreach (var r in refunds.Where(x => x.state == 1))
                {
                    try
                    {
                        await voucherService.TryGrantForRefundAsync(r.id, r.update_date ?? r.create_date);
                    }
                    catch (Exception ex)
                    {
                        _db.ChangeTracker.Clear();
                        Console.Error.WriteLine($"租赁退押金即时发放餐券失败 refund={r.id}：{ex.Message}");
                    }
                }
                order.foodVoucher = await voucherService.GetOrderFoodVoucherStatusAsync(order);
                order.grantedCoupons = order.foodVoucher?.coupons ?? new List<GrantedCouponSummary>();
            }

            if (order.type == "养护" && await new CareRefundClosureService(_db).TryApplyAsync(orderId, staff?.id))
                order = await GetOrder(orderId);
            return new ApiResult<Models.Order?>() { code = 0, message = "", data = order };
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<bool>>> RetryFoodVoucher(string kind, int id, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<bool> { code = 1, message = "没有权限", data = false });

            var service = new FoodVoucherService(_db, _config, _http);
            bool granted;
            switch (kind)
            {
                case "care_paid":
                    if (!await _db.coreDataModLog.AsNoTracking().AnyAsync(x =>
                        x.table_name == "food_voucher_care_payment" && x.field_name == "ready" && x.key_value == id))
                        return Ok(new ApiResult<bool> { code = 1, message = "未找到养护支付事件", data = false });
                    granted = await service.TryGrantForCareAsync(id);
                    break;
                case "deposit":
                    if (!await _db.guarantyPayment.AsNoTracking().AnyAsync(x => x.payment_id == id))
                        return Ok(new ApiResult<bool> { code = 1, message = "未找到押金支付记录", data = false });
                    granted = await service.TryGrantForDepositAsync(id);
                    break;
                case "refund":
                    var refund = await _db.orderPaymentRefund.AsNoTracking().FirstOrDefaultAsync(x => x.id == id);
                    if (refund == null)
                        return Ok(new ApiResult<bool> { code = 1, message = "未找到退款记录", data = false });
                    granted = await service.TryGrantForRefundAsync(id, refund.create_date);
                    break;
                default:
                    return Ok(new ApiResult<bool> { code = 1, message = "不支持的餐券事件类型", data = false });
            }
            return Ok(new ApiResult<bool> { code = 0, message = granted ? "餐券已发放" : "未发放：已处理、已有餐券或不符合条件", data = granted });
        }

        // 共享：把一笔待退款金额，按顺序贪心分摊到订单当前可退的支付记录上（排除储值支付——
        // 储值付租金不走这条退款通道）。照抄前端 rent_order_detail.js 里 _allocateRefund 的口径，
        // 服务端复刻一份供 FinalizePunchCardSale 这类"服务端权威算金额、不接受客户端分摊结果"的
        // 新流程使用；amount 不足以被现有支付记录覆盖时返回 null。
        [NonAction]
        public List<OrderPaymentRefund> AllocateRefundAcrossPayments(Models.Order order, double amount, string reason)
        {
            amount = Math.Round(amount, 2);
            if (amount <= 0) return new List<OrderPaymentRefund>();
            List<OrderPaymentRefund> refunds = new List<OrderPaymentRefund>();
            double remain = amount;
            foreach (OrderPayment p in order.availablePayments)
            {
                if (remain <= 0) break;
                if (p.status != "支付成功" || (p.pay_method != null && p.pay_method.Trim() == "储值支付")) continue;
                double payable = Math.Round(p.unRefundedAmount, 2);
                if (payable <= 0) continue;
                double take = Math.Min(payable, remain);
                refunds.Add(new OrderPaymentRefund() { payment_id = p.id, amount = take, reason = reason });
                remain = Math.Round(remain - take, 2);
            }
            if (remain > 0.001) return null;   // 现有支付记录覆盖不了这个金额
            return refunds;
        }

        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> Refund([FromRoute] int orderId,
        [FromBody] List<OrderPaymentRefund> refunds, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
            => await RefundInternal(orderId, refunds, sessionKey, sessionType, false);

        [NonAction]
        public async Task<ActionResult<ApiResult<Models.Order?>>> RefundInternal(int orderId,
            List<OrderPaymentRefund> refunds, string sessionKey, string sessionType, bool approvedApplication)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            bool isCareRefund = await _db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1 && o.type == "养护");
            if (isCareRefund && !approvedApplication && await _db.careRefundApproval.AsNoTracking().AnyAsync(a => a.order_id == orderId
                    && (a.status == "pending" || a.status == "processing" || a.status == "unknown")))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "已有待处理退款申请，请在授权页面处理" });
            if (isCareRefund && staff.title_level < 200)
            {
                if (await CareRefundApprovalService.RequiresApprovalAsync(_db, orderId, staff.title_level))
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = CareRefundApprovalService.ApprovalRequired });
            }
            var refundOrder = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId);
            bool containsCardSale = await CareCardSaleService.ContainsCardSaleAsync(_db, orderId);
            bool rentalCardSale = refundOrder?.type == "租赁" && containsCardSale;
            if (!rentalCardSale && containsCardSale)
            {
                string orderType = refundOrder?.type;
                if (orderType != "养护" && orderType != "零售")
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "此类型的含卡订单暂不支持整单退款" });
                if (refundOrder?.order_source == CareCardSaleService.OrderSource
                    || (orderType == "养护" && !CareCardSaleService.IsSingleOrder(refundOrder)
                        && await CareCardSaleService.GetLinkedRetailAsync(_db, orderId) != null))
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "历史关联订单请联系管理员核对后退款" });
                var service = new CardOrderRefundService(_db);
                string reason = refunds?.FirstOrDefault()?.reason ?? "";
                if (string.IsNullOrWhiteSpace(reason))
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "请填写退款备注" });
                if (reason.Length > 40)
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "退款备注不能超过40个字符" });
                var prepared = await service.PrepareAsync(orderId, staff.id, reason, refunds, approvedApplication);
                if (prepared.BatchId == null)
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = prepared.Error });
                string status = await service.SubmitPreparedAsync(prepared.BatchId.Value, _config, _http);
                if (status == "failed")
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "退款未成功，会员卡已恢复使用" });
                return Ok(new ApiResult<Models.Order?> { code = 0,
                    message = status == "succeeded" ? "退款成功" : "退款处理中，请稍后查询结果",
                    data = await GetOrder(orderId) });
            }
            if (rentalCardSale || await _db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == orderId))
            {
                var checkedResult = await SnowmeetApi.Services.Rent.RentalBenefitRefundLock.Run(_db, () =>
                    SnowmeetApi.Services.Rent.RentAppendOrderLock.Run(_db, orderId, async () =>
                {
                    Models.Order lockedOrder = await GetOrder(orderId);
                    if (lockedOrder == null || lockedOrder.valid != 1 || lockedOrder.type != "租赁") return new ApiResult<Models.Order?> { code = 1, message = "未找到租赁订单" };
                    if (rentalCardSale != await CareCardSaleService.ContainsCardSaleAsync(_db, orderId))
                        return new ApiResult<Models.Order?> { code = 1, message = "订单卡销售状态已变化，请刷新后重试" };
                    if (rentalCardSale && lockedOrder.closed == 1)
                        return new ApiResult<Models.Order?> { code = 1, message = "订单已关闭，无法退款" };
                    // Include pending refund requests, so a retry cannot refund them twice.
                    if (refunds == null || refunds.Count == 0 || refunds.Any(r => r == null || !double.IsFinite(r.amount) || r.amount <= 0 || Math.Abs(r.amount * 100 - Math.Round(r.amount * 100)) > 0.000001)
                        || refunds.Select(r => r.payment_id).Distinct().Count() != refunds.Count)
                        return new ApiResult<Models.Order?> { code = 1, message = "退款金额无效" };
                    if (rentalCardSale && (await _db.rental.AsNoTracking().AnyAsync(r => r.order_id == orderId && r.valid == 1 && r.settled != 1)
                        || await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == orderId && r.state != 1)))
                        return new ApiResult<Models.Order?> { code = 1, message = "租赁未全部归还或退款结果待核查" };
                    if (rentalCardSale)
                    {
                        foreach (var refund in refunds)
                        {
                            var payment = lockedOrder.availablePayments.FirstOrDefault(p => p.id == refund.payment_id && p.status == "支付成功" && p.pay_method != "储值支付");
                            double requested = await _db.orderPaymentRefund.AsNoTracking().Where(r => r.payment_id == refund.payment_id)
                                .Where(RefundRequestRules.CountsAsRequested).SumAsync(r => (double?)r.amount) ?? 0;
                            if (payment == null || Math.Round(requested + refund.amount, 2) > Math.Round(payment.amount, 2))
                                return new ApiResult<Models.Order?> { code = 1, message = "该笔支付的可退金额已变化，请刷新后重试" };
                        }
                    }
                    double sale = lockedOrder.retails.Where(r => r.valid == 1 && r.product_id != null && !(r.memo ?? "").Contains("补差价"))
                        .Sum(r => r.deal_price);
                    double alreadyRequested = await _db.orderPaymentRefund.Where(r => r.order_id == orderId)
                        .Where(RefundRequestRules.CountsAsRequested).SumAsync(r => (double?)r.amount) ?? 0;
                    double allowed = Math.Round(Math.Min(lockedOrder.totalGuarantyAmount ?? 0, lockedOrder.paidAmount)
                        - (lockedOrder.totalRentSummaryAmount ?? 0) + lockedOrder.depositPaidAmount - sale - alreadyRequested, 2);
                    if (Math.Round(refunds.Sum(r => r.amount), 2) > Math.Max(0, allowed))
                        return new ApiResult<Models.Order?> { code = 1, message = "退款金额已变化，请刷新后重试" };
                    return await RefundCore(lockedOrder, staff, refunds, rentLockHeld: true, approvedRentalCardDeposit: rentalCardSale);
                }));
                return Ok(checkedResult);
            }
            Models.Order order = await GetOrder(orderId);
            if (order?.type == "餐饮" && order.order_source == RestaurantOrder.OrderSource)
            {
                var restaurantResult = await SnowmeetApi.Services.Rent.RentAppendOrderLock.Run(_db, orderId, async () =>
                {
                    Models.Order latest = await GetOrder(orderId);
                    if (latest == null || latest.valid != 1 || latest.type != "餐饮" || latest.order_source != RestaurantOrder.OrderSource)
                        return new ApiResult<Models.Order?> { code = 1, message = "订单不存在或已失效" };
                    if (latest.availablePayments.Any(p => p.refunds.Any(r => r.state != 1)))
                        return new ApiResult<Models.Order?> { code = 1, message = "退款结果尚未确认，请先核查" };
                    if (refunds == null || refunds.Count == 0 || refunds.Any(r => r == null || !double.IsFinite(r.amount)
                        || r.amount <= 0 || r.amount > 10000000 || Math.Abs(r.amount * 100 - Math.Round(r.amount * 100)) > 0.000001
                        || string.IsNullOrWhiteSpace(r.reason) || r.reason.Trim().Length > 100)
                        || refunds.Select(r => r.payment_id).Distinct().Count() != refunds.Count)
                        return new ApiResult<Models.Order?> { code = 1, message = "退款金额或备注无效，请检查后重试" };
                    foreach (var refund in refunds)
                    {
                        var payment = latest.availablePayments.FirstOrDefault(p => p.id == refund.payment_id);
                        if (payment == null || Math.Round(refund.amount, 2) > Math.Round(payment.unRefundedAmount, 2))
                            return new ApiResult<Models.Order?> { code = 1, message = "可退款金额已变化，请刷新后重试" };
                        if (!new[] { "微信支付", "支付宝", "现金", "POS机刷卡", "京东收银" }.Contains(payment.pay_method?.Trim()))
                            return new ApiResult<Models.Order?> { code = 1, message = "该支付方式暂不支持退款" };
                    }
                    return await RefundCore(latest, staff, refunds);
                });
                return Ok(restaurantResult);
            }
            ApiResult<Models.Order?> result = await RefundCore(order, staff, refunds, approvedCareApplication: approvedApplication);
            return Ok(result);
        }
        [HttpGet("{tempOrderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> PlaceRentOrder(int tempOrderId,
            string sessionKey, string sessionType = "wechat_mini_openid", bool autoBenefit = false)
        {
            bool containsTrialBoard = await (from rental in _db.rental.AsNoTracking()
                join item in _db.rentItem.AsNoTracking() on rental.id equals item.rental_id
                where rental.order_id == tempOrderId && !item.noNeed
                select new { item.rent_product_id, item.code, item.category_id, item.noCode }).AnyAsync(x =>
                    _db.trialBoard.Any(b => b.valid == 1 &&
                        (b.rent_product_id == x.rent_product_id ||
                         (x.rent_product_id == null && !x.noCode && _db.rentProduct.Any(p => p.id == b.rent_product_id
                             && p.category_id == x.category_id && p.barcode != null && x.code != null
                             && p.barcode.Trim() == x.code.Trim())))));
            if (!containsTrialBoard)
                return await PlaceRentOrderCore(tempOrderId, sessionKey, sessionType, autoBenefit);
            return await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Run(_db,
                () => PlaceRentOrderCore(tempOrderId, sessionKey, sessionType, autoBenefit));
        }

        private async Task<ActionResult<ApiResult<Models.Order>>> PlaceRentOrderCore(int tempOrderId,
            string sessionKey, string sessionType, bool autoBenefit)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.Order order = await _db.order.Include(o => o.rentals).ThenInclude(r => r.rentItems)
                .Where(o => o.id == tempOrderId && o.valid == 0).AsNoTracking().FirstOrDefaultAsync();
            if (order == null)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "无订单数据",
                    data = null
                });
            }
            var availability = new SnowmeetApi.Services.Rent.RentProductAvailability(_db);
            foreach (var rental in order.rentals)
            foreach (var item in rental.rentItems ?? new List<Models.RentItem>())
            {
                if (!item.noNeed && (item.rent_product_id != null || !item.noCode)
                    && (await availability.IsUnavailableForNewRentalAsync(item.rent_product_id, item.code, DateTime.Now, item.category_id)
                        || await availability.IsBlockedForOpenRentalAsync(item.rent_product_id, item.code,
                            item.atOnce && rental.start_date > DateTime.Now ? DateTime.Now : rental.start_date ?? DateTime.Now, DateTime.Now, item.category_id)))
                    return Ok(new ApiResult<Models.Order> { code = 1, message = "该租赁物暂不可用" });
            }
            // 租赁按日计费；在开单时固定本单选用卡的折扣，防止后续卡种改价改变已开订单。
            var coachCardIds = order.rentals.Where(r => r.coach_card_id != null).Select(r => r.coach_card_id!.Value).Distinct().ToList();
            var selectedCards = await _db.coachCard.AsNoTracking().Where(c => coachCardIds.Contains(c.id)).ToListAsync();
            await new SnowmeetApi.Services.CoachPlatform.CoachCardBenefits(_db).ApplyCurrentAsync(selectedCards);
            foreach (var rental in order.rentals.Where(r => r.coach_card_id != null))
            {
                var selected = selectedCards.FirstOrDefault(c => c.id == rental.coach_card_id);
                if (order.member_id != null && CoachCardRules.IsEffectiveOnDate(selected, order.member_id.Value, rental.start_date ?? DateTime.Now))
                    _db.coachCardRentalQuote.Add(new CoachCardRentalQuote { rental_id = rental.id, card_id = selected!.id,
                        rental_rate = selected.rental_rate_snapshot > 0 && selected.rental_rate_snapshot <= 1 ? selected.rental_rate_snapshot : null, create_date = DateTime.Now });
            }
            if (autoBenefit)
            {
                var preference = await _db.rentalBenefitPreference.FirstOrDefaultAsync(p => p.order_id == order.id);
                if (preference == null) { preference = new RentalBenefitPreference { order_id = order.id }; _db.rentalBenefitPreference.Add(preference); }
                else _db.Entry(preference).State = EntityState.Modified;
                preference.mode = "auto"; preference.staff_id = staff.id; preference.update_date = DateTime.Now;
            }
            double paidAmount = 0;
            RentController _rentHelper = new RentController(_db, _config, _http);
            for (int i = 0; i < order.rentals.Count; i++)
            {
                Rental rental = order.rentals[i];
                double guarantyAmount = 0;
                if (!rental.noGuaranty)
                {
                    guarantyAmount = (double)rental.guaranty - (double)rental.guaranty_discount;
                }
                if (guarantyAmount > 0)
                {
                    Guaranty guaranty = new Guaranty()
                    {
                        id = 0,
                        order_id = order.id,
                        guaranty_type = "在线支付",
                        biz_type = "租赁",
                        biz_id = rental.id,
                        sub_biz_type = null,
                        sub_biz_id = null,
                        amount = guarantyAmount,
                        memo = "",
                        valid = 1,
                        relieve = 0,
                        staff_id = staff.id,
                        create_date = DateTime.Now
                    };
                    await _db.guaranty.AddAsync(guaranty);
                }
                rental.valid = 1;
                rental.staff_id = staff.id;
                rental.update_date = DateTime.Now;

                _db.rental.Entry(rental).State = EntityState.Modified;
                paidAmount += guarantyAmount;
            }
            order.valid = 1;
            order.update_date = DateTime.Now;
            order.staff_id = staff.id;
            order.paying_amount = paidAmount;
            if (WanlongDecemberShareService.Applies(order)) order.hide = true;
            await GenerateOrderCode(order);
            _db.order.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            _db.order.Entry(order).State = EntityState.Detached;
            for (int i = 0; i < order.rentals.Count; i++)
            {
                Rental rental = order.rentals[i];
                _db.rental.Entry(rental).State = EntityState.Detached;
                //await _db.SaveChangesAsync();
                if (rental.entertain)
                {
                    await _rentHelper.EffectRental(rental.id, rental.staff_id);
                }
            }
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpGet("{tempOrderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> PlaceCareOrder(int tempOrderId,
            string sessionKey, string sessionType = "wechat_mini_openid", bool useDeposit = false,
            bool allowReopen = false)
        {
            await using var placeTx = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + tempOrderId);
                var result = await PlaceCareOrderCore(tempOrderId, sessionKey, sessionType, useDeposit, allowReopen);
                if (placeTx != null) await placeTx.CommitAsync();
                return result;
            }
            catch
            {
                if (placeTx != null) { await placeTx.RollbackAsync(); _db.ChangeTracker.Clear(); }
                throw;
            }
        }

        private async Task<ActionResult<ApiResult<Models.Order>>> PlaceCareOrderCore(int tempOrderId,
            string sessionKey, string sessionType, bool useDeposit, bool allowReopen)
        {
            if (await CareCardSaleService.HasDraftAsync(_db, tempOrderId))
                return Ok(new ApiResult<Models.Order> { code = 1, message = "本单已选择购卡，请通过购卡结算入口提交", data = null });
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            _db.BrandStaffId = staff.id;
            Models.Order? order = await _db.order.Include(o => o.cares)
                .Where(o => o.id == tempOrderId && o.type == "养护")
                .AsNoTracking().FirstOrDefaultAsync();
            if (order == null || order.cares == null || order.cares.Count == 0)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "无订单数据",
                    data = null
                });
            }
            if (order.valid != 0 || order.recepting != 1)
            {
                if (!allowReopen)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = "无订单数据",
                        data = null
                    });
                }
                try
                {
                    await CareCardSaleService.ReopenUnpaidCareOrderIfNeededAsync(_db, _config, _http, tempOrderId, staff.id, "重新结算养护订单");
                }
                catch (InvalidOperationException ex)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = ex.Message,
                        data = null
                    });
                }
                order = await _db.order.Include(o => o.cares)
                    .Where(o => o.id == tempOrderId && o.valid == 0 && o.type == "养护")
                    .AsNoTracking().FirstOrDefaultAsync();
                if (order == null || order.cares == null || order.cares.Count == 0)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = "无订单数据",
                        data = null
                    });
                }
            }
            // 订单店名保持开单门店（万龙体验中心开的养护单就记体验中心，单号 WT_YH_…）：价目 / 一口价 / 开板刮蜡券 /
            // 教练卡这些规则入口都会自己按 ResolveCareShop 把体验中心当服务中心算，收款商户见 TenpayController.GetMchId
            // （万龙的养护一律进服务中心的 3 号商户）。这里不要再改写 order.shop。
            // 万龙服务中心只选了刮蜡是一口价，不该带任何券 / 会员卡 / 学员卡：开单页会给老顾客自动带上券 16，
            // 不摘掉的话生效时这张券会被核销（或卡被扣次）却一分钱没减。要在余额校验之前摘，
            // 免得一张已用完的卡把本来不需要卡的单子拦下。
            // 例外：可用的开板刮蜡券（封板取板后发的）专抵这口价，留下；抵不了的开板刮蜡券（别的门店 / 不是单刮蜡 /
            // 已用 / 过期 / 非本人）摘掉不核销。券不信前端，这里按券码重新查库判定。
            HashSet<string> boardTicketsInThisOrder = new HashSet<string>();
            foreach (Care scrapeCare in order.cares)
            {
                Ticket? scrapeTicket = string.IsNullOrWhiteSpace(scrapeCare.ticket_code) ? null
                    : await _db.ticket.Where(t => t.code == scrapeCare.ticket_code).AsNoTracking().FirstOrDefaultAsync();
                var scrapeRules = CarePricingRules.ApplyScrapeOnlyBenefitRules(order.shop, scrapeCare, scrapeTicket, order.member_id, DateTime.Now);
                // 一张券只能抵一件装备：同一张开板刮蜡券挂在本单两件装备上，后一件摘掉，免得一张券抵两笔
                if (scrapeRules.BoardTicketKept && !boardTicketsInThisOrder.Add(scrapeCare.ticket_code!))
                {
                    scrapeCare.ticket_code = null;
                }
                // 养板只认老顾客券（模板 16）：其余券 / 会员卡 / 学员卡同样要在余额校验和定价之前摘掉
                CarePricingRules.ClearBenefitsForMaintainBoard(scrapeCare, scrapeTicket);
            }
            // 非雪季养护生效时会给会员发 17/18 票券（EffectCareOrder 里 (int)member_id 强转），
            // 散客单必须先匹配会员，否则生效阶段直接抛异常
            for (int i = 0; i < order.cares.Count; i++)
            {
                if (order.cares[i].summer != null && order.member_id == null)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = "非雪季养护需要匹配会员，请先录入顾客手机号",
                        data = null
                    });
                }
            }
            CareController _careHelper = new CareController(_db, _config, _http);
            try { await _careHelper.ValidateCardBalances(order.cares, order.member_id); }
            catch (InvalidOperationException e)
            {
                return Ok(new ApiResult<Models.Order> { code = 1, message = e.Message, data = null });
            }
            double total = 0;
            var coachQuotes = new List<CoachCardOrderQuote>();
            // 本单已用掉的季卡：季卡每天限一次，同一张卡在本单多件装备上重复选也要拦
            // （下单这一刻它们都还没落 punch_card_used，只查库看不出来）
            List<int> seasonCardUsedInThisOrder = new List<int>();
            for (int i = 0; i < order.cares.Count; i++)
            {
                Care care = order.cares[i];
                if (care.summer != null)
                {
                    care.biz_type = "非雪季养护";
                }
                // 非雪季养护项目固定（与开单页 CalcCareCharge 同口径）
                CarePricingRules.NormalizeSummerServices(care);
                // 刮蜡 / 封板收敛到合法组合（与开单页 CalcCareCharge 同口径）：有热蜡二选一、默认刮蜡，不能封板的清零。
                // 封板的装备取板后才发开板刮蜡券，所以落库的 seal_board 必须是服务端认的值
                CareSealRules.Normalize(care);
                // 定价以服务端为准：与开单页 Care/CalcCareCharge 共用 CareController.CalcCharge
                Ticket ticket = null;
                if (care.ticket_code != null && care.ticket_code.Trim() != "")
                {
                    ticket = await _db.ticket.Where(t => t.code == care.ticket_code && t.valid == 1 && t.used == 0)
                        .Include(t => t.template).ThenInclude(p => p.productTicketTemplates).ThenInclude(p => p.product)
                        .AsNoTracking().FirstOrDefaultAsync();
                }
                // 所选会员卡随 care.card_id 持久化，下单重算时同样参与定价（机打蜡季卡加价规则等）
                PunchCard card = null;
                if (care.use_card && care.card_id != null)
                {
                    card = await _db.punchCard.Where(c => c.id == care.card_id).AsNoTracking().FirstOrDefaultAsync();
                    // 卡不属于该会员、或卡已退款（钱已退回顾客）→ 一律不认这张卡（与 CalcCareCharge 同口径）
                    if (card != null && ((order.member_id != null && card.member_id != order.member_id) || card.is_refund || card.refund_pending))
                    {
                        card = null;
                        // 一并清掉 care 上的卡引用，保证「定价没享卡权益的单，生效时也不会核销卡」——
                        // EffectCareOrder 已不再比对卡归属（order.member_id 支付时可能被改写），全靠这里把关
                        care.use_card = false;
                        care.card_id = null;
                        care.card_name = null;
                    }
                    // 季卡「每天限用一次」：季卡不限总次数，没有这道闸就等于无限次免费养护。
                    // 前端选卡列表已按 usedToday 禁选，这里是服务端兜底——前端能绕过。
                    // 两种冲突都要拦：① 今天已经在别的单上核销过 ② 同一张卡在本单多件装备上重复选
                    if (card != null && card.total == null)
                    {
                        bool usedToday = await _db.punchCardUsed.AnyAsync(u => u.card_id == card.id && u.valid
                            && u.create_date >= DateTime.Now.Date && u.create_date < DateTime.Now.Date.AddDays(1));
                        bool dupInThisOrder = seasonCardUsedInThisOrder.Contains(card.id);
                        if (usedToday || dupInThisOrder)
                        {
                            return Ok(new ApiResult<Models.Order>()
                            {
                                code = 1,
                                message = dupInThisOrder
                                    ? "「" + card.card_name + "」每天只能使用一次，同一订单内不能重复使用"
                                    : "「" + card.card_name + "」今天已经使用过，每天只能使用一次",
                                data = null
                            });
                        }
                        seasonCardUsedInThisOrder.Add(card.id);
                    }
                }
                double commonCharge, ticketDiscount;
                SnowmeetApi.Services.CoachPlatform.CoachCareQuote coachQuote;
                try { (commonCharge, ticketDiscount, coachQuote) = await _careHelper.CalcChargeWithCoach(order.shop, care, ticket, card, order.member_id); }
                catch (InvalidOperationException e)
                {
                    return Ok(new ApiResult<Models.Order> { code = 1, message = e.Message, data = null });
                }
                if (commonCharge == 0 && !care.use_card && !care.warranty && !care.entertain
                    && CarePricingRules.CountChargeableItems(care) > 0
                    && await _careHelper.GetProduct(order.shop, care) == null)
                {
                    return Ok(new ApiResult<Models.Order>()
                    {
                        code = 1, message = CareController.MissingPriceMessage(care), data = null
                    });
                }
                care.common_charge = commonCharge;
                if (ticketDiscount > 0 && care.discount < ticketDiscount)
                {
                    // 券16 减免取「保底」不取「覆盖」（与 CalcCareCharge 同口径）：店员手动加大的减免保留，
                    // 低于券面才补齐。曾把店员录入 229.99 无条件碾回 30 → 界面 0.01 下单后变 200（2026-07-15）
                    care.discount = ticketDiscount;
                }
                if (coachQuote != null && coachQuote.discount > 0 && care.discount < coachQuote.discount)
                {
                    // 学员卡优惠同样取「保底」（与 CalcCareCharge 同口径）：店员手动加大的减免保留，低于卡面才补齐
                    care.discount = coachQuote.discount;
                }
                if (coachQuote != null && care.coach_card_id != null)
                    coachQuotes.Add(new CoachCardOrderQuote { care_id = care.id, card_id = care.coach_card_id.Value,
                        mode = coachQuote.mode, mode_value = coachQuote.value, base_amount = coachQuote.baseAmount,
                        discount_amount = Math.Max(0, Math.Min(coachQuote.discount, care.discount)), create_date = DateTime.Now });
                care.member_pick_date = care.member_pick_date.HasValue
                    ? care.member_pick_date.Value.Date
                    : (care.urgent == 1 ? DateTime.Now.Date : DateTime.Now.Date.AddDays(1));
                care.valid = 1;
                care.update_date = DateTime.Now;
                _db.care.Entry(care).State = EntityState.Modified;
                total += (care.common_charge + care.repair_charge - care.discount - care.ticket_discount);
            }
            order.valid = 1;
            order.recepting = 0;
            order.biz_date = DateTime.Now;
            order.update_date = DateTime.Now;
            order.staff_id = staff.id;
            order.total_amount = total;
            order.paying_amount = total;
            // 记录店员开单时勾选的「使用储值支付」意向
            order.pay_with_deposit = useDeposit;
            // 用了会员权益（储值意向 / 会员卡 / 优惠券）的 0 元单：不立即生效，去结算页做「微信核验会员本人 + 核销」。
            // 纯质保/招待 0 元单（无权益消耗）照旧立即生效。
            bool usedBenefit = useDeposit
                || order.cares.Any(c => c.use_card)
                || order.cares.Any(c => !string.IsNullOrWhiteSpace(c.ticket_code))
                || order.cares.Any(c => c.coach_card_id != null);   // 学员卡也是会员权益：0 元单要核验本人后再生效
            if (total == 0 && !usedBenefit)
            {
                order.dealed = 1;
            }
            // EffectCareOrder 用 order.code.Split('_') 生成 task_flow_code，必须先生成订单号（回退重算沿用原单号）
            if (string.IsNullOrWhiteSpace(order.code))
            {
                await GenerateOrderCode(order);
            }
            var staleDiscounts = await _db.discount.AsTracking()
                .Where(d => d.order_id == order.id && d.biz_type == "养护")
                .ToListAsync();
            if (staleDiscounts.Count > 0) _db.discount.RemoveRange(staleDiscounts);
            var orderCareIds = order.cares.Select(c => c.id).ToList();
            if (orderCareIds.Count > 0)
            {
                var staleQuotes = await _db.coachCardOrderQuote.AsTracking()
                    .Where(q => orderCareIds.Contains(q.care_id))
                    .ToListAsync();
                if (staleQuotes.Count > 0) _db.coachCardOrderQuote.RemoveRange(staleQuotes);
            }
            _db.order.Entry(order).State = EntityState.Modified;
            _db.coachCardOrderQuote.AddRange(coachQuotes);
            await _db.SaveChangesAsync();
            _db.order.Entry(order).State = EntityState.Detached;
            for (int i = 0; i < order.cares.Count; i++)
            {
                _db.care.Entry(order.cares[i]).State = EntityState.Detached;
            }
            // 同步会员装备列表（新建装备入库，修改过的已有装备更新并记历史）
            await new MemberEquipmentService(_db, _config).SyncOrderEquipmentsAsync(order, order.cares, staff.id, "养护开单");
            // 订单生效这一刻就记下该会员的养护首单（读取时也会补；这里让记录不依赖有人打开列表）。出错只记日志，不影响下单
            await CareFirstOrderService.TryReconcileAsync(_db, order.member_id);
            for (int i = 0; i < order.cares.Count; i++)
            {
                Care care = order.cares[i];
                if (care.discount > 0)
                {
                    Discount discount = new Discount()
                    {
                        id = 0,
                        order_id = order.id,
                        biz_type = "养护",
                        biz_id = care.id,
                        amount = care.discount,
                        valid = 1,
                        staff_id = order.staff_id,
                        create_date = DateTime.Now
                    };
                    await _db.discount.AddAsync(discount);
                }
                if (care.ticket_discount > 0)
                {
                    Discount discount = new Discount()
                    {
                        id = 0,
                        order_id = order.id,
                        biz_type = "养护",
                        biz_id = care.id,
                        amount = care.ticket_discount,
                        valid = 1,
                        staff_id = order.staff_id,
                        ticket_code = care.ticket_code,
                        create_date = DateTime.Now
                    };
                    await _db.discount.AddAsync(discount);
                }
            }
            await _db.SaveChangesAsync();
            // 无权益的 0 元单（质保/招待/全减免）没有支付回调，place 即生效生成养护任务；
            // 用了储值/卡券的 0 元单留待结算页微信核验会员本人后再 WriteoffCareOrder 生效
            if (order.paying_amount == 0 && !usedBenefit)
            {
                // 这条路径不经过支付回调，会员空姓名/性别在这里补（见 SupplementMemberProfileFromOrder）
                await SupplementMemberProfileFromOrder(order);
                await _careHelper.EffectCareOrder(order.id);
                order = await GetOrder(order.id);
            }
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [NonAction]
        public async Task<Discount> UpdateSingleDiscount(int orderId, string bizType, int bizId, string? subBizType,
            int? subBizId, double amount, int? staffId, string scene, string memo = "", string? ticketCode = null)
        {
            Discount discount = await _db.discount.Where(d => d.order_id == orderId && d.biz_type == bizType && d.biz_id == bizId
                && d.sub_biz_type == subBizType && d.sub_biz_id == subBizId && d.ticket_code == ticketCode)
                .AsNoTracking().FirstOrDefaultAsync();
            if (amount == 0 && discount != null)
            {
                CoreDataModLog log = CoreDataModLog.CreateManualLog("discount", "valid", discount.id, scene, null, staffId,
                    discount.valid.ToString(), "0", "取消减免");
                discount.valid = 0;
                discount.staff_id = staffId;
                discount.update_date = DateTime.Now;
                await _db.coreDataModLog.AddAsync(log);
                _db.discount.Entry(discount).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            if (discount == null && amount != 0)
            {
                discount = new Discount()
                {
                    id = 0,
                    order_id = orderId,
                    biz_type = bizType,
                    biz_id = bizId,
                    sub_biz_type = subBizType,
                    sub_biz_id = subBizId,
                    amount = amount,
                    member_id = null,
                    staff_id = staffId,
                    valid = 1,
                    create_date = DateTime.Now
                };
                await _db.discount.AddAsync(discount);
                await _db.SaveChangesAsync();
            }
            else
            {
                Discount oriDiscount = await _db.discount.Where(d => d.id == discount.id).AsNoTracking().FirstOrDefaultAsync();
                discount.valid = 1;
                discount.amount = amount;
                discount.staff_id = staffId;
                discount.update_date = DateTime.Now;
                List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Discount>(oriDiscount, discount, null, staffId, scene);
                for (int i = 0; i < logs.Count; i++)
                {
                    await _db.coreDataModLog.AddAsync(logs[i]);
                }
                _db.discount.Entry(discount).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            return discount;
        }
        // amount：租赁退租时「储值付租金」这次从储值里扣多少（2026-12-19 起，混合支付：储值不够整笔租金时，
        // 储值有多少扣多少，其余租金继续从押金里扣）。只对租赁订单生效，其他订单类型忽略。
        // 不传（旧版小程序）= 原行为：整笔租金，余额不够回「储值余额不足」。规则见 RentDepositPayRules。
        // （注释放在 [HttpGet] 上面：tools/qa/api_compat.py 按「特性行紧跟 public」识别接口）
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> PayWithDeposit(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid", double? amount = null)
            => await WithCarePaymentLock(orderId, () => PayWithDepositCore(orderId, sessionKey, sessionType, amount));

        private async Task<ActionResult<ApiResult<Models.Order?>>> PayWithDepositCore(int orderId,
            string sessionKey, string sessionType, double? depositAmount = null)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            bool canNotFindMember = false;
            bool canNotFindOrder = false;
            OrderController _orderHelper = new OrderController(_db, _config, _http);
            Models.Order order = await _orderHelper.GetOrder(orderId);
            if (order != null)
            {
                var careStateError = CareOrderPaymentStateError(order);
                if (careStateError != null) return Ok(new ApiResult<Models.Order?> { code = 1, message = careStateError, data = null });
                if (order.careProxyDeposit != null)
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "订单已选他人储值支付，请用小程序卡片付款", data = null });
                var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, order.paying_amount, "储值支付");
                if (cardError != null) return Ok(new ApiResult<Models.Order?> { code = 1, message = cardError, data = null });
            }

            if ((order == null || order.paying_amount == null) && order.type != "租赁")
            {
                canNotFindOrder = true;
            }
            if (order.member_id == null)
            {
                canNotFindMember = true;
            }
            MemberController _memberHelper = new MemberController(_db, _config);
            Member member = await _memberHelper.GetWholeMemberById((int)order.member_id);
            if (member == null)
            {
                canNotFindMember = true;
            }
            if (canNotFindMember || canNotFindOrder)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = canNotFindMember ? "未找到会员信息" : (canNotFindOrder ? "未找到订单信息" : ""),
                    data = null
                });
            }
            double payingAmount = 0;
            if (order.type == "租赁")
            {
                payingAmount = (double)order.totalRentSummaryAmount;
            }
            else
            {
                payingAmount = Math.Round((double)order.paying_amount, 2);
            }
            if (order.type == "租赁" && depositAmount.HasValue)
            {
                // 混合支付：小程序按预览传来这次要扣的储值额，其余租金仍从押金里扣（应退押金公式不变）。
                // 已经有储值支付的订单直接往下走（幂等，不再扣也不报错）；否则校验后只扣这个数——
                // 余额在预览后变了就拒绝，绝不静默少扣，不然小程序按预览值退的押金会和实扣对不上。
                if (order.depositPaidAmount == 0)
                {
                    // 实际可扣 = 服务储值、未过期账户的余额，与下面 ConsumeDeposit 同一口径（member.availableDeposit 含已过期账户）
                    var usableAccounts = await new DepositController(_db, _config).GetMemberAccountAvaliable(member.id, "服务储值", "");
                    double usableAmount = Math.Round(usableAccounts.Sum(a => a.avaliableAmount), 2);
                    string? depositError = RentDepositPayRules.Validate(depositAmount.Value, payingAmount, usableAmount);
                    if (depositError != null)
                    {
                        return Ok(new ApiResult<Models.Order?>() { code = 1, message = depositError, data = null });
                    }
                    payingAmount = Math.Round(depositAmount.Value, 2);
                }
            }
            else
            {
                double availableAmount = Math.Round(member.availableDeposit, 2);
                if (payingAmount > availableAmount)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = "储值余额不足",
                        data = null
                    });
                }
            }
            if (order.paidAmount > 0 && order.type != "租赁")
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "订单已支付",
                    data = null
                });
            }
            // payingAmount<=0（如租金已免除）时不插 ¥0 储值支付记录（否则攒一堆无意义的 0 元支付单）
            if (order.depositPaidAmount == 0 && payingAmount > 0)
            {
                DepositController _depositHelper = new DepositController(_db, _config);
                OrderPayment payment = new OrderPayment()
                {
                    id = 0,
                    order_id = order.id,
                    pay_method = "储值支付",
                    staff_id = staff.id,
                    member_id = order.member_id,
                    amount = payingAmount,
                    status = OrderPayment.PaymentStatus.待支付.ToString(),
                    deposit_type = "服务储值",
                    create_date = DateTime.Now
                };
                await _db.orderPayment.AddAsync(payment);
                await _db.SaveChangesAsync();
                List<DepositBalance> balances = await _depositHelper.ConsumeDeposit(payment);
                if (balances == null)
                {
                    return Ok(new ApiResult<Models.Order?>()
                    {
                        code = 1,
                        message = "消费失败",
                        data = null
                    });
                }
            }
            member = await _memberHelper.GetWholeMemberById(member.id);
            order.member = member;
            order.paying_amount = null;
            _db.order.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            _db.order.Entry(order).State = EntityState.Detached;
            await _db.SaveChangesAsync();
            // 储值支付不经过支付回调，会员空姓名/性别在这里补（见 SupplementMemberProfileFromOrder）。
            // 放在业务生效之前、且不限业务类型：租赁「储值付租金」这条分支下面不调 Effect，
            // 挂在 EffectCareOrder 旁边会漏掉它
            await SupplementMemberProfileFromOrder(order);
            CareController _careHelper = new CareController(_db, _config, _http);

            if (order.type == "养护")
            {
                await _careHelper.EffectCareOrder(order.id);
            }
            order = await _orderHelper.GetOrder(order.id);
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        // 养护混合支付：储值先抵扣一部分（amount），剩余应付走微信/支付宝/现金等原有收款。
        // 订单会员本人核验后才能抵扣；抵扣后订单仍未生效，付清（已付 + 挂账 ≥ 订单总额）才生效。
        // 储值足够付整单时请走 PayWithDeposit。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> PayCareDepositPart(int orderId, double amount,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithCarePaymentLock(orderId, () => PayCareDepositPartCore(orderId, amount, sessionKey, sessionType));

        private ActionResult<ApiResult<Models.Order?>> CareDepositPartError(string message)
            => Ok(new ApiResult<Models.Order?> { code = 1, message = message, data = null });

        private async Task<ActionResult<ApiResult<Models.Order?>>> PayCareDepositPartCore(int orderId, double amount,
            string sessionKey, string sessionType)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return CareDepositPartError("没有权限");
            Models.Order order = await GetOrder(orderId);
            if (order == null || (order.type ?? "").Trim() != "养护" || order.paying_amount == null)
                return CareDepositPartError("未找到养护订单");
            var stateError = CareOrderPaymentStateError(order);
            if (stateError != null) return CareDepositPartError(stateError);
            var cardError = await CareCardSaleService.PaymentErrorAsync(_db, order, order.paying_amount, CareDepositPartService.DepositPayMethod);
            if (cardError != null) return CareDepositPartError(cardError);
            if (order.dealed != 0 || (order.cares ?? new List<Care>()).Any(c => c.task_flow_code != null))
                return CareDepositPartError("订单已生效");
            if (!order.wechat_unverified) return CareDepositPartError("请先完成微信身份核验");
            if (order.member_id == null) return CareDepositPartError("未找到会员，无法用储值支付");
            if (!double.IsFinite(amount) || amount <= 0 || Math.Round(amount, 2, MidpointRounding.AwayFromZero) != amount)
                return CareDepositPartError("储值抵扣金额不正确");
            double payingAmount = Math.Round(order.paying_amount.Value, 2, MidpointRounding.AwayFromZero);
            if (amount >= payingAmount) return CareDepositPartError("储值足够支付整单，请使用储值扣款");
            if (Math.Round(order.total_amount, 2, MidpointRounding.AwayFromZero) != payingAmount
                || order.paidAmount > 0 || await CareDepositPartService.HasOtherPaymentAsync(_db, order.id)
                || (await CareDepositPartService.GetDepositPaymentsAsync(_db, order.id)).Count > 0)
                return CareDepositPartError("订单已有收款或储值抵扣，请先撤销后再操作");
            MemberController memberHelper = new MemberController(_db, _config);
            Member member = await memberHelper.GetWholeMemberById(order.member_id.Value);
            if (member == null) return CareDepositPartError("未找到会员信息");
            if (amount > Math.Round(member.availableDeposit, 2)) return CareDepositPartError("储值余额不足");
            // 订单应付金额变了，之前出过的微信/支付宝收款单不能再付（否则会多收），先作废。
            if (!await InvalidatePendingOrderPayments(order, staff.id, "储值部分抵扣"))
                return CareDepositPartError("原支付方式撤回失败,请重试");
            await _db.SaveChangesAsync();
            OrderPayment payment = new OrderPayment()
            {
                id = 0,
                order_id = order.id,
                pay_method = CareDepositPartService.DepositPayMethod,
                staff_id = staff.id,
                member_id = order.member_id,
                amount = amount,
                status = OrderPayment.PaymentStatus.待支付.ToString(),
                deposit_type = "服务储值",
                create_date = DateTime.Now
            };
            await _db.orderPayment.AddAsync(payment);
            await _db.SaveChangesAsync();
            List<DepositBalance> balances = await new DepositController(_db, _config).ConsumeDeposit(payment);
            if (balances == null)
            {
                payment.valid = 0;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                return CareDepositPartError("储值扣款失败");
            }
            double remain = Math.Round(payingAmount - amount, 2, MidpointRounding.AwayFromZero);
            await _db.order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.paying_amount, (double?)remain)
                .SetProperty(o => o.pay_with_deposit, false)
                .SetProperty(o => o.update_date, (DateTime?)DateTime.Now));
            await _db.coreDataModLog.AddAsync(new CoreDataModLog
            {
                table_name = "Order", field_name = "paying_amount", key_value = order.id,
                prev_value = payingAmount.ToString("0.00"), current_value = remain.ToString("0.00"),
                staff_id = staff.id, is_manual = 1, scene = CareDepositPartService.PartScene,
                manual_memo = "储值抵扣 " + amount.ToString("0.00") + "，剩余 " + remain.ToString("0.00"),
                create_date = DateTime.Now
            });
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<Models.Order?> { code = 0, message = "", data = await GetOrder(order.id) });
        }

        // 撤销储值抵扣：订单还没生效、也没有其它收款时，把抵扣的储值退回储值账户，订单回到全额待付。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> UndoCareDepositPart(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => await WithCarePaymentLock(orderId, () => UndoCareDepositPartCore(orderId, sessionKey, sessionType));

        private async Task<ActionResult<ApiResult<Models.Order?>>> UndoCareDepositPartCore(int orderId,
            string sessionKey, string sessionType)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return CareDepositPartError("没有权限");
            Models.Order order = await GetOrder(orderId);
            if (order == null || (order.type ?? "").Trim() != "养护") return CareDepositPartError("未找到养护订单");
            if (order.closed == 1) return CareDepositPartError("订单已关闭");
            if (order.dealed != 0 || (order.cares ?? new List<Care>()).Any(c => c.task_flow_code != null))
                return CareDepositPartError("订单已生效，不能撤销储值抵扣");
            var deposits = await CareDepositPartService.GetDepositPaymentsAsync(_db, order.id);
            if (deposits.Count == 0) return CareDepositPartError("订单没有可撤销的储值抵扣");
            if (await CareDepositPartService.HasOtherPaymentAsync(_db, order.id))
                return CareDepositPartError("订单已有其它收款，不能撤销储值抵扣");
            if (!await InvalidatePendingOrderPayments(order, staff.id, "撤销储值抵扣"))
                return CareDepositPartError("原支付方式撤回失败,请重试");
            await _db.SaveChangesAsync();
            double back = 0;
            foreach (var deposit in deposits)
            {
                await CareDepositPartService.CreditBackAsync(_db, deposit, deposit.amount, CareDepositPartService.UndoBizType,
                    deposit.id.ToString(), "撤销储值抵扣退回", staff.id);
                await _db.orderPayment.Where(p => p.id == deposit.id).ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.valid, 0).SetProperty(p => p.update_date, (DateTime?)DateTime.Now));
                back += deposit.amount;
            }
            back = Math.Round(back, 2, MidpointRounding.AwayFromZero);
            double before = Math.Round(order.paying_amount ?? 0, 2, MidpointRounding.AwayFromZero);
            double full = Math.Round(before + back, 2, MidpointRounding.AwayFromZero);
            await _db.order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.paying_amount, (double?)full)
                .SetProperty(o => o.pay_with_deposit, true)
                .SetProperty(o => o.update_date, (DateTime?)DateTime.Now));
            await _db.coreDataModLog.AddAsync(new CoreDataModLog
            {
                table_name = "Order", field_name = "paying_amount", key_value = order.id,
                prev_value = before.ToString("0.00"), current_value = full.ToString("0.00"),
                staff_id = staff.id, is_manual = 1, scene = CareDepositPartService.UndoScene,
                manual_memo = "撤销储值抵扣 " + back.ToString("0.00"), create_date = DateTime.Now
            });
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<Models.Order?> { code = 0, message = "", data = await GetOrder(order.id) });
        }

        // 养护 0 元单 / 储值全额覆盖单：微信核验会员本人（wechat_unverified==1）后核销并生效。
        // 储值实扣走 PayWithDeposit（内含 EffectCareOrder）；纯券/卡 0 元单直接 EffectCareOrder（券/卡核销在其内完成）。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> WriteoffCareOrder(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            if (await CareCardSaleService.IsLinkedCareAsync(_db, orderId))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "请支付关联购卡订单，养护将自动核销", data = null });
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "没有权限", data = null });
            }
            await using var writeoffTransaction = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
                Models.Order order = await _db.order.Include(o => o.cares)
                    .Where(o => o.id == orderId && o.valid == 1 && o.recepting == 0 && o.type == "养护")
                    .AsNoTracking().FirstOrDefaultAsync();
                if (order == null || order.cares == null || order.cares.Count == 0)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未找到养护订单", data = null });
                }
                if (order.closed == 1)
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "订单已关闭", data = null });
                if (await CareProxyDepositService.IsPendingAsync(_db, orderId))
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "订单还没付清，不能核销", data = null });
                // 幂等：已生效（EffectCareOrder 生成过 task_flow_code）直接返回，避免重复扣款/重复建任务
                if (order.cares.Any(c => c.task_flow_code != null))
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 0, message = "", data = await GetOrder(orderId) });
                }
                if (!order.wechat_unverified)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "请先完成微信身份核验", data = null });
                }
                if (!order.pay_with_deposit && Math.Round(order.paying_amount ?? order.total_amount, 2) > 0)
                {
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = "订单仍有应付金额，请先完成支付", data = null });
                }
                var careHelper = new CareController(_db, _config, _http);
                await careHelper.ValidateCardBalances(order.cares, lockCards: true);
                // 储值实扣（勾选了储值支付时）—— 镜像 PayWithDeposit 的储值消费段，自控 dealed 便于失败回退
                if (order.pay_with_deposit)
                {
                    if (order.member_id == null)
                    {
                        return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未找到会员，无法用储值支付", data = null });
                    }
                    MemberController _memberHelper = new MemberController(_db, _config);
                    Member member = await _memberHelper.GetWholeMemberById((int)order.member_id);
                    if (member == null)
                    {
                        return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未找到会员信息", data = null });
                    }
                    double payingAmount = Math.Round((double)(order.paying_amount ?? 0), 2);
                    if (payingAmount > Math.Round(member.availableDeposit, 2))
                    {
                        return Ok(new ApiResult<Models.Order?>() { code = 1, message = "储值余额不足", data = null });
                    }
                    if (payingAmount > 0)
                    {
                        DepositController _depositHelper = new DepositController(_db, _config);
                        OrderPayment payment = new OrderPayment()
                        {
                            id = 0,
                            order_id = order.id,
                            pay_method = "储值支付",
                            staff_id = staff.id,
                            member_id = order.member_id,
                            amount = payingAmount,
                            status = OrderPayment.PaymentStatus.待支付.ToString(),
                            deposit_type = "服务储值",
                            create_date = DateTime.Now
                        };
                        await _db.orderPayment.AddAsync(payment);
                        await _db.SaveChangesAsync();
                        List<DepositBalance> balances = await _depositHelper.ConsumeDeposit(payment);
                        if (balances == null)
                        {
                            throw new InvalidOperationException("储值消费失败");
                        }
                    }
                }
                // 核销、任务和订单完成状态一起提交，失败不会留下“已支付但没有任务”的订单。
                await careHelper.EffectCareOrder(orderId);
                Models.Order dealOrder = await _db.order.AsTracking().FirstAsync(o => o.id == orderId);
                dealOrder.dealed = 1;
                dealOrder.pay_flow_status = Models.Order.PayFlowStatus.已支付.ToString();
                dealOrder.paying_amount = null;
                await _db.SaveChangesAsync();
                await SupplementMemberProfileFromOrder(dealOrder);
                var result = await GetOrder(orderId);
                if (writeoffTransaction != null)
                {
                    await writeoffTransaction.CommitAsync();
                    await writeoffTransaction.DisposeAsync();
                    await new FoodVoucherService(_db, _config, _http).DispatchAsync("care_paid", orderId);
                }
                return Ok(new ApiResult<Models.Order?>() { code = 0, message = "", data = result });
            }
            catch (Exception e)
            {
                if (writeoffTransaction != null) { await writeoffTransaction.RollbackAsync(); _db.ChangeTracker.Clear(); }
                if (e is InvalidOperationException)
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = e.Message, data = null });
                throw;
            }
        }

        [NonAction]
        public async Task SetReferee(int orderId, int? bizId)
        {
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            if (order == null || order.member_id == null)
            {
                return;
            }
            // 通过分销商订票二维码订的：取票成功后按「先到先得」建立顾客归属（已有归属不变）。
            // 容错版：归属记不成（新表没建等）不能让取票失败，见 DistributorCustomerService.GuardAsync。
            await new SnowmeetApi.Services.CoachPlatform.DistributorCustomerService(_db).TryEstablishForPickedUpOrderAsync(orderId, DateTime.Now);
            BizReferee referee = await _db.bizReferee
                .Where(b => b.biz_type == "雪票" && b.member_id == order.member_id && b.valid)
                .AsNoTracking().FirstOrDefaultAsync();
            if (referee == null && order.staff_id != null)
            {
                BizReferee bf = new BizReferee()
                {
                    id = 0,
                    biz_type = order.type,
                    order_id = orderId,
                    member_id = (int)order.member_id,
                    biz_id = bizId,
                    staff_id = order.staff_id,
                    valid = true,
                    create_date = DateTime.Now
                };
                await _db.bizReferee.AddAsync(bf);
                await _db.SaveChangesAsync();
            }
        }
        public class OrderBalance
        {
            public DateTime? transDate { get; set; }
            public string transType { get; set; }
            public string payMethod { get; set; }
            public double amount { get; set; }
            public Staff staff { get; set; }

        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ActionResult<List<OrderBalance>?>>> GetOrderBalance(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<OrderBalance>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.Order order = await GetOrder(orderId);
            List<OrderBalance> balances = new List<OrderBalance>();
            for (int i = 0; order.availablePayments != null && i < order.availablePayments.Count; i++)
            {
                OrderPayment payment = order.availablePayments[i];
                OrderBalance b = new OrderBalance()
                {
                    transDate = payment.paid_date,
                    transType = "支付",
                    payMethod = payment.pay_method,
                    amount = payment.amount,
                    staff = payment.staff

                };
                balances.Add(b);
                for (int j = 0; payment.refunds != null && j < payment.refunds.Count; j++)
                {
                    OrderPaymentRefund refund = payment.refunds[j];
                    if (refund.state == 1 || refund.refund_id != "")
                    {
                        OrderBalance br = new OrderBalance()
                        {
                            transDate = refund.create_date,
                            transType = "退款",
                            payMethod = payment.pay_method,
                            amount = refund.amount,
                            staff = refund.staff

                        };
                        balances.Add(br);
                    }
                }
            }
            balances = balances.OrderBy(b => b.transDate).ToList();
            return Ok(new ApiResult<List<OrderBalance>?>()
            {
                code = 0,
                message = "",
                data = balances
            });
        }
        // 未付款养护单的关闭与支付、回退修改使用同一把订单锁。线上支付单必须先在渠道关闭，
        // 支付宝使用 trade.close（不是可能退款的 trade.cancel），渠道不能确认时不关闭订单。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> CloseUnpaidCareOrder(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<Models.Order?>> Fail(string message) => Ok(new ApiResult<Models.Order?> { code = 1, message = message });
            var staff = await Util.GetStaffBySessionKey(_db, Util.UrlDecode(sessionKey), sessionType);
            if (staff == null || staff.title_level < 100) return Fail("没有权限");
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
            var order = await _db.order.AsTracking().FirstOrDefaultAsync(o => o.id == orderId);
            if (order == null || order.type != "养护") return Fail("没有找到养护订单");
            if (order.closed == 1) return Ok(new ApiResult<Models.Order?> { code = 0, data = order });
            if (order.valid != 1 || order.recepting != 0) return Fail("订单尚未提交或已失效，不能关闭");
            var (allowed, error) = await CareCardSaleService.CheckCareOrderReopenableAsync(_db, order, allowSubmittedLegacyRetail: true);
            // 他人储值支付的单一选就生效了：没付过钱、装备全部取消后也可以关（收款由下面的检查拦）
            if (!allowed && await CareProxyDepositService.IsPendingAsync(_db, orderId))
            {
                allowed = !await _db.care.AsNoTracking().AnyAsync(c => c.order_id == orderId && c.valid == 1 && !c.is_cancel);
                if (!allowed) error = "请先取消订单里的所有装备，再关闭订单";
            }
            if (!allowed) return Fail(error ?? "订单已支付或已生效，不能关闭");
            var related = await _db.order.AsTracking().Where(o => o.type == "零售" && o.order_source == CareCardSaleService.OrderSource
                && o.source_order_no == orderId.ToString() && o.valid == 1 && o.recepting == 0 && o.closed == 0).ToListAsync();
            var orderIds = related.Select(o => o.id).Append(orderId).ToList();
            if (related.Any(o => o.dealed != 0)
                || await _db.orderPayment.AsNoTracking().AnyAsync(p => orderIds.Contains(p.order_id)
                    && ((p.status == "支付成功" && (p.valid == 1 || p.pay_method == "微信支付" || p.pay_method == "支付宝"))
                        || (p.valid == 1 && p.is_debt == 1)))
                || await _db.retail.AsNoTracking().AnyAsync(r => r.order_id != null && orderIds.Contains(r.order_id.Value) && r.punch_card_id != null)
                || await _db.punchCardUsed.AsNoTracking().AnyAsync(u => orderIds.Contains(u.order_id) && u.valid)
                || await _db.cardOrderRefundBatch.AsNoTracking().AnyAsync(b => orderIds.Contains(b.order_id)))
                return Fail("订单或关联购卡单已有收款、挂账或生效记录，不能关闭");

            var pending = await _db.orderPayment.AsTracking().Where(p => orderIds.Contains(p.order_id) && p.valid == 1 && p.status == "待支付").ToListAsync();
            foreach (var payment in pending)
            {
                string method = (payment.pay_method ?? "").Trim();
                bool closed = true;
                if (method == "微信支付" || method == "支付宝")
                {
                    if (string.IsNullOrWhiteSpace(payment.out_trade_no))
                        closed = payment.submit_time == null && payment.prepay_id == null && payment.ali_qr_code == null;
                    else
                    {
                        try
                        {
                            if (method == "微信支付") closed = payment.mch_id != null
                                && await new TenpayController(_db, _config, _http).ClosePayment(payment);
                            else
                            {
                                var request = new Aop.Api.Request.AlipayTradeCloseRequest();
                                request.SetBizModel(new Aop.Api.Domain.AlipayTradeCloseModel { OutTradeNo = payment.out_trade_no });
                                var client = string.IsNullOrWhiteSpace(payment.ali_qr_code)
                                    ? _getAlipayMiniClientForOrder() : new AliController(_db, _config, _http).client;
                                var response = client.CertificateExecute(request);
                                closed = (!response.IsError && response.Code == "10000")
                                    || string.Equals(response.SubCode, "ACQ.TRADE_NOT_EXIST", StringComparison.OrdinalIgnoreCase);
                            }
                        }
                        catch { closed = false; }
                    }
                }
                if (!closed)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    return Fail("支付单未能确认关闭，请核对收款状态后重试");
                }
                payment.valid = 0;
                payment.update_date = DateTime.Now;
                _db.coreDataModLog.Add(new CoreDataModLog { table_name = "order_payment", field_name = "valid", key_value = payment.id,
                    prev_value = "1", current_value = "0", staff_id = staff.id, is_manual = 1, scene = "关闭未支付养护订单", create_date = DateTime.Now });
            }
            var now = DateTime.Now;
            foreach (var item in related.Append(order))
            {
                item.closed = 1;
                // 未支付作废单沿用 close_date 为空的约定，不能从通用重开接口绕过检查。
                item.close_date = null;
                item.current_pay_method = null;
                item.pay_flow_status = Models.Order.PayFlowStatus.已关闭.ToString();
                item.update_date = now;
                _db.coreDataModLog.Add(new CoreDataModLog { table_name = OrderCloseHistoryRules.TABLE, field_name = OrderCloseHistoryRules.FIELD,
                    key_value = item.id, prev_value = "0", current_value = "1", staff_id = staff.id, is_manual = 1,
                    manual_memo = "关闭未支付养护订单", scene = OrderCloseHistoryRules.SCENE_CLOSE, create_date = now });
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new ApiResult<Models.Order?> { code = 0, data = order });
        }

        // 订单关闭 / 重开（2026-11-22 用户要求租赁订单能重开，沿用这个老接口）。
        // 返回 null = 没有改动（订单已经是要的状态，或者没有关闭时间——未付款作废的订单 closed = 1、close_date 为空，不在此列）。
        // 关闭：closed = 1、close_date = 现在；重开：closed = 0，close_date 保留上一次的关闭时间（夜间关单只选 close_date 为空的订单，
        //       所以重开后的订单夜间不会被自动再关，满足条件后要在订单详情页点「订单关闭」）。
        // 状态和审计日志在同一个事务里，只改还处在原状态的那一行：并发点两次，只有一次生效，只记一条日志。
        // 重开时如果这张订单还没有任何关闭日志（夜间自动关单不写日志），先把那次自动关单补记成一条日志（员工为空，时间取 close_date），
        // 这样关闭 / 重开记录（GetOrderCloseHistory）以后是完整的。
        [NonAction]
        public async Task<Models.Order?> SetOrderClosedState(Models.Order order, bool closed, int staffId)
        {
            if (order.close_date == null)
            {
                return null;
            }
            bool isOpen = order.closed == 1 ? false : true;
            if (isOpen != closed)
            {
                return null;
            }
            DateTime now = DateTime.Now;
            DateTime closeDateBefore = order.close_date.Value;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                int updated = closed
                    ? await _db.order.Where(o => o.id == order.id && o.closed == 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.closed, 1)
                            .SetProperty(o => o.close_date, (DateTime?)now)
                            .SetProperty(o => o.update_date, (DateTime?)now))
                    : await _db.order.Where(o => o.id == order.id && o.closed == 1 && o.close_date != null)
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.closed, 0)
                            .SetProperty(o => o.update_date, (DateTime?)now));
                if (updated == 0)
                {
                    await tx.RollbackAsync();
                    return null;
                }
                if (!closed && !await _db.coreDataModLog.AnyAsync(l => l.table_name == OrderCloseHistoryRules.TABLE
                    && l.field_name == OrderCloseHistoryRules.FIELD && l.key_value == order.id && l.current_value == "1"))
                {
                    await _db.coreDataModLog.AddAsync(new CoreDataModLog()
                    {
                        table_name = OrderCloseHistoryRules.TABLE,
                        field_name = OrderCloseHistoryRules.FIELD,
                        key_value = order.id,
                        prev_value = "0",
                        current_value = "1",
                        staff_id = null,
                        is_manual = 0,
                        manual_memo = OrderCloseHistoryRules.AUTO_CLOSE_MEMO,
                        scene = OrderCloseHistoryRules.SCENE_CLOSE,
                        create_date = closeDateBefore
                    });
                }
                await _db.coreDataModLog.AddAsync(new CoreDataModLog()
                {
                    table_name = OrderCloseHistoryRules.TABLE,
                    field_name = OrderCloseHistoryRules.FIELD,
                    key_value = order.id,
                    prev_value = isOpen ? "0" : "1",
                    current_value = closed ? "1" : "0",
                    staff_id = staffId,
                    is_manual = 1,
                    manual_memo = closed ? "订单详情页关闭订单" : "订单详情页重开订单",
                    scene = closed ? OrderCloseHistoryRules.SCENE_CLOSE : OrderCloseHistoryRules.SCENE_REOPEN,
                    create_date = now
                });
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            order.closed = closed ? 1 : 0;
            order.close_date = closed ? now : order.close_date;
            order.update_date = now;
            return order;
        }
        // 测试标记只能走 SetOrderTestByStaff。整单回传的接口一律沿用库里的值，免得旧页面把它写回去。
        private async Task KeepStoredTestFlagAsync(Models.Order order)
        {
            int? stored = await _db.order.AsNoTracking().Where(o => o.id == order.id)
                .Select(o => (int?)o.is_test).FirstOrDefaultAsync();
            if (stored != null)
            {
                order.is_test = stored.Value;
            }
        }

        // 订单详情页「设为测试 / 设为营业」：只给系统管理员（职级 ≥300）。测试单不计入营业数据。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> SetOrderTestByStaff(int orderId, bool isTest,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 300)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            string? error = await new OrderTestFlagService(_db).SetAsync(orderId, isTest, staff.id);
            return Ok(new ApiResult<object>() { code = error == null ? 0 : 1, message = error ?? "", data = null });
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> SetOrderCloseStatus(int orderId, bool closed,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<Models.Order?>> Fail(string message) => Ok(new ApiResult<Models.Order?>()
            {
                code = 1,
                message = message,
                data = null
            });
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Fail("没有权限");
            }
            // 不跟踪：状态由 SetOrderClosedState 用带条件的 UPDATE 改，不靠实体回写
            Models.Order? order = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId);
            if (order == null)
            {
                return Fail("没有找到订单");
            }
            if (closed && order.type == "租赁")
            {
                // 租赁订单关闭要满足条件、并生成万龙应分记录，走订单详情页的「订单关闭」（Rent/CloseOrderByStaff）；
                // 重开后订单带着上次的关闭时间，不能让它从这里绕过条件直接关掉
                return Fail("租赁订单请在订单详情页点「订单关闭」");
            }
            if (!closed && order.closed != 1)
            {
                return Fail("订单没有关闭，不用重开");
            }
            if (!closed && order.close_date == null)
            {
                return Fail("这是未付款作废的订单，不能重开");
            }
            Models.Order? changed = await SetOrderClosedState(order, closed, staff.id);
            if (changed == null)
            {
                return Fail("无需重复操作");
            }
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = changed
            });
        }
        // 订单页「关闭 / 重开记录」：每次关闭、重开的时间和操作的员工（夜间自动关单显示「系统自动」）。职级 >= 100 的员工可看。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<List<OrderCloseEvent>?>>> GetOrderCloseHistory(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<List<OrderCloseEvent>?>> Fail(string message) => Ok(new ApiResult<List<OrderCloseEvent>?>()
            {
                code = 1,
                message = message,
                data = null
            });
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Fail("没有权限");
            }
            var order = await _db.order.AsNoTracking().Where(o => o.id == orderId)
                .Select(o => new { o.closed, o.close_date }).FirstOrDefaultAsync();
            if (order == null)
            {
                return Fail("没有找到订单");
            }
            List<CoreDataModLog> logs = await _db.coreDataModLog.AsNoTracking().Include(l => l.staff)
                .Where(l => l.table_name == OrderCloseHistoryRules.TABLE && l.field_name == OrderCloseHistoryRules.FIELD
                    && l.key_value == orderId).ToListAsync();
            return Ok(new ApiResult<List<OrderCloseEvent>?>()
            {
                code = 0,
                message = "",
                data = OrderCloseHistoryRules.Build(order.closed, order.close_date, logs)
            });
        }

        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<FoodVoucherSummary?>>> GetFoodVoucherStatus(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<FoodVoucherSummary?>
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            var voucherService = new FoodVoucherService(_db, _config, _http);
            var granted = await voucherService.GetOrderFoodVoucherAsync(orderId);
            if (granted != null)
            {
                granted.coupons = await voucherService.GetOrderGrantedCouponsAsync(orderId);
                return Ok(new ApiResult<FoodVoucherSummary?>
                {
                    code = 0,
                    message = "",
                    data = granted
                });
            }
            Models.Order order = await GetOrder(orderId);
            if (order == null)
            {
                return Ok(new ApiResult<FoodVoucherSummary?>
                {
                    code = 1,
                    message = "没有找到订单",
                    data = null
                });
            }
            return Ok(new ApiResult<FoodVoucherSummary?>
            {
                code = 0,
                message = "",
                data = order.foodVoucher ?? await voucherService.GetOrderFoodVoucherStatusAsync(order)
            });
        }
    }

}
