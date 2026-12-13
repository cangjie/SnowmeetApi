using System;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

public sealed class RestaurantOrderService(ApplicationDBContext db)
{
    public async Task<Order> CreateAsync(RestaurantOrderRequest request, int staffId, bool? isTestOverride = null)
    {
        var isTest = isTestOverride ?? (request.isTest || staffId == 28 || staffId == 31 || staffId == 34);
        if (!Guid.TryParse(request.requestId, out var requestGuid)) throw new InvalidOperationException("下单请求标识无效");
        var requestId = requestGuid.ToString();
        var table = (request.tableNo ?? "").Trim();
        if (table.Length == 0 || table.Length > 30) throw new InvalidOperationException("请输入正确桌号");
        var requestAmount = request.amount ?? throw new InvalidOperationException("请输入正确金额");
        if (requestAmount < 0 || requestAmount > 10000000m || decimal.Round(requestAmount, 2) != requestAmount)
            throw new InvalidOperationException("请输入正确金额");
        if (request.discount < 0 || request.discount > requestAmount || decimal.Round(request.discount, 2) != request.discount)
            throw new InvalidOperationException("请输入正确的减免金额");
        DateTime? requestedCheckout = null;
        if (request.checkoutTime != null)
        {
            if (!DateTime.TryParseExact(request.checkoutTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsedCheckout)) throw new InvalidOperationException("请输入正确的结账时间");
            requestedCheckout = parsedCheckout;
        }
        var additional = request.additionalLines ?? new();
        if (additional.Count > 99) throw new InvalidOperationException("餐饮明细不能超过100桌");
        var ids = new System.Collections.Generic.HashSet<string> { requestId };
        foreach (var line in additional)
        {
            if (line == null || !Guid.TryParse(line.requestId, out var lineGuid) || !ids.Add(lineGuid.ToString()))
                throw new InvalidOperationException("餐饮明细请求标识无效");
            line.requestId = lineGuid.ToString();
            line.tableNo = (line.tableNo ?? "").Trim();
            line.memo = (line.memo ?? "").Trim();
            if (line.tableNo.Length == 0 || line.tableNo.Length > 30) throw new InvalidOperationException("请输入正确桌号");
            var lineAmount = line.amount ?? throw new InvalidOperationException("请输入正确金额");
            if (lineAmount < 0 || lineAmount > 10000000m || decimal.Round(lineAmount, 2) != lineAmount)
                throw new InvalidOperationException("请输入正确金额");
            if (line.discount < 0 || line.discount > lineAmount || decimal.Round(line.discount, 2) != line.discount)
                throw new InvalidOperationException("请输入正确的减免金额");
            if (line.memo.Length > 200) throw new InvalidOperationException("备注不能超过200字");
            if (line.checkoutTime != null && !DateTime.TryParseExact(line.checkoutTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new InvalidOperationException("请输入正确的结账时间");
        }
        var gross = requestAmount + additional.Sum(x => x.amount!.Value);
        var due = (request.entertain ? 0m : requestAmount - request.discount)
            + additional.Sum(x => x.entertain ? 0m : x.amount!.Value - x.discount);
        var hasEntertain = request.entertain || additional.Any(x => x.entertain);
        var name = (request.customerName ?? "").Trim();
        var cell = (request.customerCell ?? "").Trim();
        var gender = (request.gender ?? "").Trim();
        var memo = (request.memo ?? "").Trim();
        if (memo.Length > 200) throw new InvalidOperationException("备注不能超过200字");
        if (name.Length > 20 || cell.Length > 20 || (gender != "" && gender != "男" && gender != "女"))
            throw new InvalidOperationException("顾客信息不正确");

        var batchText = System.Text.Json.JsonSerializer.Serialize(new {
            first = new { requestId, tableNo = table, amount = request.amount, discount = request.discount, request.entertain, request.checkoutTime, memo },
            additional = additional.Select(x => new { x.requestId, x.tableNo, x.amount, x.discount, x.entertain, x.checkoutTime, x.memo }).ToList()
        });
        var batchHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(batchText)));

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await CareCardSaleService.LockAsync(db, "restaurant-request:" + requestId);
        var now = DateTime.Now;
        var prefix = "QJ_CY_" + now.ToString("yyMMdd") + "_";
        // 先取得当日编号锁再查缺失的 request_id，避免并发建单各自持有范围锁后互相等待。
        await CareCardSaleService.LockAsync(db, "restaurant-code:" + prefix);
        var existing = await db.restaurantOrder.AsNoTracking().FirstOrDefaultAsync(x => x.request_id == requestId);
        if (existing != null)
        {
            var saved = await db.order.AsNoTracking().SingleAsync(x => x.id == existing.order_id);
            saved.discounts = await db.discount.AsNoTracking().Where(d => d.order_id == saved.id && d.valid == 1).ToListAsync();
            if (!existing.is_original || saved.staff_id != staffId || saved.type != "餐饮" || saved.valid != 1 || existing.table_no != table
                || (existing.amount ?? (decimal)saved.total_amount) != request.amount || saved.is_test != (isTest ? 1 : 0)
                || existing.discount_amount != request.discount
                || (existing.entertain ?? (saved.entertain == 1)) != request.entertain
                || (requestedCheckout != null && existing.checkout_time != requestedCheckout)
                || (saved.contact_name ?? "") != name || (saved.contact_num ?? "") != cell || (saved.contact_gender ?? "") != gender
                || (existing.memo ?? saved.memo ?? "") != memo
                || (request.memberId != null && saved.member_id != request.memberId))
                throw new InvalidOperationException("下单内容已变化，请重新开单");
            var previousBatchHash = await db.coreDataModLog.AsNoTracking()
                .Where(x => x.table_name == "Order" && x.key_value == saved.id && x.field_name == "restaurant_create_batch")
                .Select(x => x.current_value).FirstOrDefaultAsync();
            if ((previousBatchHash != null && previousBatchHash != batchHash) || (previousBatchHash == null && additional.Count > 0))
                throw new InvalidOperationException("下单内容已变化，请重新开单");
            if (additional.Count > 0)
            {
                var extraIds = additional.Select(x => x.requestId).ToList();
                var savedLines = await db.restaurantOrder.AsNoTracking().Where(x => extraIds.Contains(x.request_id)).ToListAsync();
                foreach (var line in additional)
                {
                    var found = savedLines.SingleOrDefault(x => x.request_id == line.requestId);
                    if (found == null || found.order_id != saved.id || found.is_original || found.deleted || found.staff_id != staffId
                        || found.table_no != line.tableNo || found.amount != line.amount || found.discount_amount != line.discount
                        || found.entertain != line.entertain || (found.memo ?? "") != line.memo
                        || (line.checkoutTime != null && found.checkout_time?.ToString("yyyy-MM-dd HH:mm") != line.checkoutTime))
                        throw new InvalidOperationException("下单内容已变化，请重新开单");
                }
            }
            saved.restaurantInfo = existing;
            if (additional.Count > 0)
                saved.restaurantLines = await db.restaurantOrder.AsNoTracking().Where(x => x.order_id == saved.id && ids.Contains(x.request_id)).OrderByDescending(x => x.is_original).ThenBy(x => x.id).ToListAsync();
            await tx.CommitAsync();
            Fnb.MeituanOffHoursSyncJob.Notify();
            return saved;
        }
        if (additional.Count > 0 && await db.restaurantOrder.AnyAsync(x => ids.Contains(x.request_id)))
            throw new InvalidOperationException("餐饮明细请求标识已使用");
        if (request.memberId != null && !await db.member.AnyAsync(m => m.id == request.memberId && m.valid == 1 && m.merge_id == null))
            throw new InvalidOperationException("会员不存在或已失效");

        var codes = await db.order.AsNoTracking().Where(o => o.code != null && o.code.StartsWith(prefix)).Select(o => o.code).ToListAsync();
        var sequence = codes.Select(c => int.TryParse(c!.Substring(prefix.Length), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        if (sequence > 99999) throw new InvalidOperationException("当日餐饮订单编号已用完");
        var order = new Order {
            shop = "多呆一会儿吧", type = "餐饮", code = prefix + sequence.ToString("D5"),
            order_source = RestaurantOrder.OrderSource, source_order_no = requestId,
            member_id = request.memberId, staff_id = staffId, contact_name = name, contact_num = cell,
            memo = memo,
            contact_gender = gender, total_amount = (double)gross, paying_amount = (double)due,
            // 应收为 0（招待，或减免到 0、金额本身为 0）没有钱要收，开单即生效。
            entertain = hasEntertain ? 1 : 0, dealed = due == 0 ? 1 : 0,
            create_date = now, biz_date = now, valid = 1, recepting = 0,
            is_test = isTest ? 1 : 0
        };
        var linked = await new ReceptOrderMemberService(db).PrepareAsync(order, staffId, request.receptCheckinId);
        db.order.Add(order);
        await db.SaveChangesAsync();
        var checkoutTime = requestedCheckout ?? new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        var info = new RestaurantOrder { order_id = order.id, is_original = true, table_no = table, amount = request.amount,
            discount_amount = request.discount, entertain = request.entertain, memo = memo, staff_id = staffId,
            checkout_time = checkoutTime, request_id = requestId, create_date = now };
        db.restaurantOrder.Add(info);
        await db.SaveChangesAsync();
        if (request.discount > 0)
        {
            // 整单减免不使用 biz_id：该字段被旧餐饮菜品明细 fd_order 的 id 占用。
            var discount = new Discount { order_id = order.id, biz_type = "餐饮", biz_id = null,
                amount = (double)request.discount, staff_id = staffId, valid = 1, memo = "餐饮开单减免", create_date = now };
            db.discount.Add(discount);
        }
        if (additional.Count > 0)
        {
            foreach (var line in additional)
            {
                db.restaurantOrder.Add(new RestaurantOrder { order_id = order.id, is_original = false, table_no = line.tableNo,
                    amount = line.amount, discount_amount = line.discount, entertain = line.entertain, memo = line.memo,
                    staff_id = staffId, request_id = line.requestId, create_date = now,
                    checkout_time = line.checkoutTime == null ? checkoutTime : DateTime.ParseExact(line.checkoutTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) });
                if (line.discount > 0) db.discount.Add(new Discount { order_id = order.id, biz_type = "餐饮", amount = (double)line.discount,
                    staff_id = staffId, valid = 1, memo = "餐饮追加减免", create_date = now });
            }
            var waived = (request.entertain ? requestAmount - request.discount : 0m)
                + additional.Where(x => x.entertain).Sum(x => x.amount!.Value - x.discount);
            if (hasEntertain) db.discount.Add(new Discount { order_id = order.id, biz_type = RestaurantOrderAppendService.EntertainDiscountType,
                amount = (double)waived, staff_id = staffId, valid = 1, memo = "餐饮明细招待", create_date = now });
        }
        if (additional.Count > 0)
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "restaurant_create_batch", order.id, "餐饮多桌开单", null, staffId, null, batchHash, null));
        db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "OrderState", order.id, "餐饮开单", null, staffId, null, due == 0 ? "已下单" : "待支付", "桌号 " + table));
        if (linked) db.coreDataModLog.Add(ReceptOrderMemberService.ChangeLog(order.id, order.member_id!.Value, staffId, request.receptCheckinId!.Value));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        order.restaurantInfo = info;
        if (additional.Count > 0)
            order.restaurantLines = await db.restaurantOrder.AsNoTracking().Where(x => x.order_id == order.id && ids.Contains(x.request_id)).OrderByDescending(x => x.is_original).ThenBy(x => x.id).ToListAsync();
        return order;
    }
}
