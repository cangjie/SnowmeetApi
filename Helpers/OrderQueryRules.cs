using System;
using System.Collections.Generic;
using System.Linq;
using SnowmeetApi.Models;

namespace SnowmeetApi.Helpers
{
    public static class OrderQueryRules
    {
        public static List<Order> FilterByCustomerCellSuffix(IEnumerable<Order> orders, string? cellSuffix)
        {
            string? normalized = string.IsNullOrWhiteSpace(cellSuffix) ? null : cellSuffix.Trim();
            if (normalized == null)
            {
                return orders.ToList();
            }
            return orders.Where(order => order.customerCell.EndsWith(normalized, StringComparison.Ordinal)).ToList();
        }

        // 按顾客手机尾号先在数据库里缩小范围（租赁、零售、养护列表）。条件直接写进主查询：试过先查订单号再 Contains，
        // 匹配几百单的尾号要十几秒。
        // 条件只能比 Order.customerCell 宽或相等，最终结果仍由 FilterByCustomerCellSuffix 决定：
        // 订单有联系电话只看联系电话；没有才看会员的手机号、联系号码。
        public static IQueryable<Order> WhereCustomerCellMayEndWith(this IQueryable<Order> orders, string? cellSuffix)
        {
            string? tail = string.IsNullOrWhiteSpace(cellSuffix) ? null : cellSuffix.Trim();
            if (tail == null)
            {
                return orders;
            }
            return orders.Where(o => (o.contact_num != null && o.contact_num.EndsWith(tail))
                || (o.contact_num == null && o.member.memberSocialAccounts.Any(a => a.valid == 1
                    && (a.type.Trim() == "cell" || a.type.Trim() == "contact") && a.num.Trim().EndsWith(tail))));
        }

        // 用半开区间 [start, end + 1d) 替代 CONVERT(date, biz_date) >= ...，让 SQL Server 走索引范围扫描。
        public static IQueryable<Order> WhereBizDateInRange(this IQueryable<Order> orders, DateTime? startDate, DateTime? endDate)
        {
            if (startDate != null)
            {
                DateTime start = startDate.Value.Date;
                orders = orders.Where(o => o.biz_date >= start);
            }
            if (endDate != null && endDate.Value.Date < DateTime.MaxValue.Date)
            {
                DateTime endExclusive = endDate.Value.Date.AddDays(1);
                orders = orders.Where(o => o.biz_date < endExclusive);
            }
            return orders;
        }

        // 同上：close_date 半开区间。
        public static IQueryable<Order> WhereCloseDateInRange(this IQueryable<Order> orders, DateTime? closeStartDate, DateTime? closeEndDate)
        {
            if (closeStartDate != null)
            {
                DateTime start = closeStartDate.Value.Date;
                orders = orders.Where(o => o.close_date != null && o.close_date >= start);
            }
            if (closeEndDate != null)
            {
                if (closeEndDate.Value.Date < DateTime.MaxValue.Date)
                {
                    DateTime endExclusive = closeEndDate.Value.Date.AddDays(1);
                    orders = orders.Where(o => o.close_date != null && o.close_date < endExclusive);
                }
                else
                {
                    orders = orders.Where(o => o.close_date != null);
                }
            }
            return orders;
        }

        // 把纯数据库字段条件从内存过滤下推到 SQL WHERE，减少跨多天/本雪季查询时拉回的无效订单及子表行数。
        public static IQueryable<Order> WhereCommonOrderFilters(
            this IQueryable<Order> orders,
            string type,
            bool? isTest,
            bool? isPackage,
            bool? isEntertain,
            bool? haveDiscount,
            bool? haveWarranty,
            bool? hasDeposit,
            string? keyword)
        {
            if (isTest != null)
            {
                int flag = isTest.Value ? 1 : 0;
                orders = orders.Where(o => o.is_test == flag);
            }
            if (isPackage != null)
            {
                int flag = isPackage.Value ? 1 : 0;
                orders = orders.Where(o => o.is_package == flag);
            }
            if (haveDiscount != null)
            {
                bool want = haveDiscount.Value;
                orders = orders.Where(o => o.discounts.Any(d => d.valid == 1) == want);
            }
            if (hasDeposit != null)
            {
                bool want = hasDeposit.Value;
                orders = orders.Where(o => o.payments.Any(p => p.valid == 1 && p.status == "支付成功" && p.pay_method == "储值支付") == want);
            }
            if (type == "养护")
            {
                if (haveWarranty != null)
                {
                    bool want = haveWarranty.Value;
                    orders = orders.Where(o => o.cares.Any(c => c.valid == 1 && c.warranty) == want);
                }
                if (isEntertain != null)
                {
                    bool want = isEntertain.Value;
                    orders = orders.Where(o => (o.entertain == 1 || o.cares.Any(c => c.valid == 1 && c.entertain)) == want);
                }
                if (!string.IsNullOrEmpty(keyword))
                {
                    orders = orders.Where(o => (o.memo != null && o.memo.Contains(keyword))
                        || o.cares.Any(c => c.valid == 1 && ((c.memo != null && c.memo.Contains(keyword))
                            || c.tasks.Any(t => t.valid == 1 && t.memo != null && t.memo.Contains(keyword)))));
                }
            }
            else if (type == "租赁")
            {
                if (isEntertain != null)
                {
                    bool want = isEntertain.Value;
                    orders = orders.Where(o => (o.entertain == 1
                        || o.rentals.Any(r => r.valid == 1
                            && (r.appending == null || (r.appending == false && r.append_commit_time != null))
                            && r.entertain)
                        || o.retails.Any(r => r.valid == 1 && r.order_type != null && r.order_type.Trim() == "招待")) == want);
                }
                if (!string.IsNullOrEmpty(keyword))
                {
                    orders = orders.Where(o => (o.memo != null && o.memo.Contains(keyword))
                        || o.rentals.Any(r => r.valid == 1
                            && (r.appending == null || (r.appending == false && r.append_commit_time != null))
                            && ((r.memo != null && r.memo.Contains(keyword))
                                || r.rentItems.Any(i => i.valid == 1 && i.memo != null && i.memo.Contains(keyword))
                                || r.details.Any(d => d.valid == 1 && d.memo != null && d.memo.Contains(keyword)))));
                }
            }
            return orders;
        }

        // 顾客自助购买次卡/季卡下单时，零售明细的 retail_type = 商品类目 biz_type + "卡类"（RentController.PlaceMyPunchCardOrder）
        private static readonly string[] SelfServiceCardRetailTypes = { "租赁卡类", "养护卡类" };

        // 「顾客自助买卡、但还没付款」的订单：员工用的零售订单列表不显示它们。
        // 腾讯小程序安全检测会用固定账号反复走自助购买流程下单、从不付款，每天堆出几单待支付单，把列表淹掉；
        // 真有顾客自助买卡并付了款，那是真实收入，仍然要显示。判断口径偏保守：
        //   · 有 staff_id（店员开的单）→ 显示；
        //   · 有效明细为空，或含卡类以外的商品 → 显示；
        //   · 有任何一条支付成功的支付记录，或订单流水状态已是「已支付」→ 显示。
        public static bool IsUnpaidSelfServiceCardOrder(Order order)
        {
            if (order.staff_id != null) return false;
            List<Retail> items = (order.retails ?? new List<Retail>()).Where(r => r.valid == 1).ToList();
            if (items.Count == 0) return false;
            if (!items.All(r => r.retail_type != null && SelfServiceCardRetailTypes.Contains(r.retail_type.Trim()))) return false;
            if (string.Equals(order.pay_flow_status?.Trim(), "已支付", StringComparison.Ordinal)) return false;
            if ((order.payments ?? new List<OrderPayment>()).Any(p => p.status != null && p.status.Trim() == "支付成功")) return false;
            return true;
        }

        public static List<Order> ExcludeUnpaidSelfServiceCardOrders(IEnumerable<Order> orders)
        {
            return orders.Where(order => !IsUnpaidSelfServiceCardOrder(order)).ToList();
        }
    }
}
