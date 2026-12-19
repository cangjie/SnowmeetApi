using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SnowmeetApi.Helpers;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class FoodVoucherTests
{
    private static FoodVoucherService Service(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor());
    private static async Task Template(CoachFixture f)
    {
        f.Db.ticketTemplate.Add(new TicketTemplate { id = 24, name = "多呆一会儿吧餐券", type = "餐券", biz_type = "餐饮",
            memo = "指定菜品或饮品", miniapp_recept_path = "", valid = 1, expire_date = DateTime.Today.AddDays(90) });
        await f.Db.SaveChangesAsync();
    }
    private static async Task<(int orderId, int eventId)> CareEvent(CoachFixture f, DateTime when, int edge = 1, double repair = 0,
        string shop = "万龙服务中心", int isTest = 0, bool cancelled = false, int? orderId = null, int memberId = CoachFixture.StudentA, bool legacy = false)
    {
        await using var db = f.NewContext();
        int id;
        if (orderId == null)
        {
            var o = new Order { type = "养护", shop = shop, member_id = memberId, valid = 1, dealed = 1, is_test = isTest };
            db.order.Add(o); await db.SaveChangesAsync(); id = o.id;
            db.orderPayment.Add(new OrderPayment { order_id = id, status = "支付成功", amount = 100, valid = 1 });
            await db.SaveChangesAsync();
        }
        else id = orderId.Value;
        var c = new Care { order_id = id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = edge,
            need_repair = repair > 0 ? 1 : 0, repair_charge = repair, is_cancel = cancelled };
        db.care.Add(c); await db.SaveChangesAsync();
        var t = new CareTask { care_id = c.id, task_name = "发板", status = "已完成", end_time = when, valid = 1 };
        db.careTask.Add(t); await db.SaveChangesAsync();
        var log = legacy
            ? CoreDataModLog.CreateManualLog("care_task", "status", t.id, "发板", null, 9, "未开始", "已完成", null)
            : CoreDataModLog.CreateManualLog("food_voucher_care_payment", "ready", id, "养护支付", null, 9, null, null, null);
        log.create_date = when; db.coreDataModLog.Add(log); await db.SaveChangesAsync();
        return (id, log.id);
    }

    [Theory]
    [InlineData(100, 0, 1)]
    [InlineData(0, 0, 0)]
    [InlineData(100, 1, 0)]
    public async Task PaidCareEventRequiresRealNonDebtPayment(double amount, int isDebt, int expected)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await using (var db = f.NewContext())
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1 };
            db.order.Add(order); await db.SaveChangesAsync();
            db.care.Add(new Care { order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = 1 });
            db.orderPayment.Add(new OrderPayment { order_id = order.id, status = "支付成功", amount = amount, valid = 1, is_debt = isDebt });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("food_voucher_care_payment", "ready", order.id, "养护支付", null, null, null, null, null));
            await db.SaveChangesAsync();
        }
        Assert.Equal(expected, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Equal(expected, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(false, 120, 1)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 120, 1)]
    public async Task CareCardSaleRequiresActualCareCharge(bool singleOrder, double careAmount, int expected)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await using (var db = f.NewContext())
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA,
                valid = 1, dealed = 1, total_amount = singleOrder ? 500 + careAmount : 0,
                order_source = singleOrder ? CareCardSaleService.SingleOrderSource : null };
            db.order.Add(order); await db.SaveChangesAsync();
            var retail = order;
            if (!singleOrder)
            {
                retail = new Order { type = "零售", shop = order.shop, member_id = order.member_id, valid = 1, dealed = 1,
                    order_source = CareCardSaleService.OrderSource, source_order_no = order.id.ToString(), total_amount = 500 + careAmount };
                db.order.Add(retail); await db.SaveChangesAsync();
            }
            db.care.Add(new Care { order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = 1 });
            db.orderPayment.Add(new OrderPayment { order_id = retail.id, status = "支付成功", amount = 500 + careAmount, valid = 1 });
            db.retail.Add(new Retail { order_id = retail.id, retail_type = "养护卡", deal_price = 500, valid = 1 });
            if (!singleOrder && careAmount > 0)
                db.retail.Add(new Retail { order_id = retail.id, retail_type = CareCardSaleService.CareChargeRetailType, deal_price = careAmount, valid = 1 });
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("food_voucher_care_payment", "ready", order.id, "养护支付", null, null, null, null, null));
            await db.SaveChangesAsync();
        }
        Assert.Equal(expected, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Equal(expected, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Fact]
    public async Task PickupOfOldOrderDoesNotIssueFoodVoucher()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await CareEvent(f, DateTime.Now, legacy: true);
        Assert.Equal(0, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Theory]
    [InlineData(120, 1)]
    [InlineData(0, 0)]
    public async Task RealCareActivationProducesPaymentEventBeforePickup(double amount, int expected)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId;
        await using (var db = f.NewContext())
        {
            var order = new Order { code = "WL_YH_261212_00001", type = "养护", shop = "万龙服务中心",
                member_id = CoachFixture.StudentA, valid = 1, dealed = 1, biz_date = DateTime.Today };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            db.care.Add(new Care { order_id = order.id, equipment = "单板", biz_type = "雪季养护", valid = 1, need_edge = 1 });
            if (amount > 0) db.orderPayment.Add(new OrderPayment { order_id = order.id, status = "支付成功", amount = amount, valid = 1 });
            await db.SaveChangesAsync();
        }
        var ctl = new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await ctl.EffectCareOrder(orderId);
        await ctl.EffectCareOrder(orderId); // 支付回调重试不能重复发券。
        Assert.Equal(1, await f.NewContext().coreDataModLog.CountAsync(l => l.table_name == "food_voucher_care_payment" && l.key_value == orderId));
        Assert.Equal(expected, await f.NewContext().ticket.CountAsync(t => t.order_id == orderId && t.template_id == 24));
        Assert.Equal(0, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Equal(0, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Equal(expected, await f.NewContext().ticket.CountAsync(t => t.order_id == orderId && t.template_id == 24));
        Assert.DoesNotContain(await f.NewContext().careTask.Where(t => t.care.order_id == orderId).ToListAsync(), t => t.task_name == "发板" && t.status == "已完成");
    }

    [Fact]
    public async Task RolledBackCareActivationDoesNotLeaveVoucherEvent()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId;
        await using (var db = f.NewContext())
        {
            var order = new Order { code = "WL_YH_261212_00002", type = "养护", shop = "万龙服务中心",
                member_id = CoachFixture.StudentA, valid = 1, dealed = 1, biz_date = DateTime.Today };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            db.care.Add(new Care { order_id = order.id, equipment = "单板", biz_type = "雪季养护", valid = 1, need_edge = 1 });
            db.orderPayment.Add(new OrderPayment { order_id = order.id, status = "支付成功", amount = 120, valid = 1 });
            await db.SaveChangesAsync();
        }
        await using (var db = f.NewContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new CareController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).EffectCareOrder(orderId);
            await tx.RollbackAsync();
        }
        Assert.Empty(await f.NewContext().coreDataModLog.Where(l => l.table_name == "food_voucher_care_payment" && l.key_value == orderId).ToListAsync());
        Assert.Equal(0, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
    }

    [Fact]
    public async Task CarePaymentAfterEarlierUnpaidActivationRechecksEligibility()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await using var db = f.NewContext();
        var order = new Order { code = "WL_YH_261212_00003", type = "养护", shop = "万龙服务中心",
            member_id = CoachFixture.StudentA, valid = 1, biz_date = DateTime.Today };
        db.order.Add(order); await db.SaveChangesAsync();
        db.care.Add(new Care { order_id = order.id, equipment = "单板", biz_type = "雪季养护", valid = 1, need_edge = 1 });
        await db.SaveChangesAsync();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        await new CareController(db, f.Config, http).EffectCareOrder(order.id);
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
        var payment = new OrderPayment { order_id = order.id, status = "支付成功", pay_method = "现金", amount = 120, valid = 1, paid_date = DateTime.Now };
        db.orderPayment.Add(payment); await db.SaveChangesAsync();
        await new OrderController(f.NewContext(), f.Config, http).DealSuccessPaidOrder(order.id, payment.id);
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == order.id && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task CareEventsGrantOncePerOrderAndDoNotBackfillEarlierEvents()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1);
        await CareEvent(f, since.AddSeconds(-1));
        var first = await CareEvent(f, since.AddSeconds(1));
        await CareEvent(f, since.AddSeconds(2), orderId: first.orderId);
        var testOrder = await CareEvent(f, since.AddSeconds(3), isTest: 1, memberId: CoachFixture.StudentB);
        await CareEvent(f, since.AddSeconds(4), cancelled: true);
        Assert.Equal(2, await Service(f).SweepAsync(since));
        Assert.Equal(0, await Service(f).SweepAsync(since));
        var tickets = await f.NewContext().ticket.Where(t => t.template_id == 24).OrderBy(t => t.order_id).ToListAsync();
        Assert.Equal(2, tickets.Count);
        Assert.Contains(tickets, t => t.order_id == first.orderId);
        Assert.Contains(tickets, t => t.order_id == testOrder.orderId);
        var ticket = tickets.First(t => t.order_id == first.orderId);
        Assert.Equal(CoachFixture.StudentA, ticket.member_id);
        Assert.Equal("餐饮", ticket.biz_type); Assert.Equal(1, ticket.valid); Assert.Equal(1, ticket.is_active);
        Assert.Equal(DateTime.Today.AddDays(90), ticket.expire_date!.Value);
    }

    [Fact]
    public async Task RealCareFinishDoesNotGrantFoodVoucher()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId, taskId;
        await using (var db = f.NewContext())
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1 };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            var care = new Care { order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = 1 };
            db.care.Add(care); await db.SaveChangesAsync();
            var task = new CareTask { care_id = care.id, task_name = "发板", status = "未开始", valid = 1 };
            db.careTask.Add(task); await db.SaveChangesAsync(); taskId = task.id;
        }
        var since = DateTime.Now.AddSeconds(-1);
        var res = await new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .SetTaskStatus(taskId, "已完成", "发板测试", "session-1");
        var ok = Assert.IsType<OkObjectResult>(res.Result);
        var apiRes = Assert.IsType<ApiResult<Care>>(ok.Value);
        Assert.Null(apiRes.data?.foodVoucher);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.order_id == orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task CareFinishCollectsAllGiftedCouponsForStaffReminderAndExcludesConsumed()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId, taskId;
        await using (var db = f.NewContext())
        {
            db.ticketTemplate.Add(new TicketTemplate
            {
                id = CareSealRules.SealTicketTemplateId, name = "开板刮蜡券", type = "养护券", biz_type = "养护",
                memo = "封板赠券", miniapp_recept_path = "", valid = 1, expire_date = DateTime.Today.AddDays(180)
            });
            db.ticket.Add(new Ticket
            {
                code = "CONSUMED-16", template_id = 16, name = "已用老顾客券", biz_type = "养护",
                member_id = CoachFixture.StudentA, open_id = "mini-3", valid = 1, is_active = 1, used = 1
            });
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1 };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            db.ticket.Add(new Ticket { code = "FOOD-PAID", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮", member_id = CoachFixture.StudentA, order_id = order.id, valid = 1, is_active = 1 });
            var care = new Care
            {
                order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1,
                need_edge = 1, need_wax = 1, seal_board = 1, ticket_code = "CONSUMED-16"
            };
            db.care.Add(care); await db.SaveChangesAsync();
            var task = new CareTask { care_id = care.id, task_name = "发板", status = "未开始", valid = 1 };
            db.careTask.Add(task); await db.SaveChangesAsync(); taskId = task.id;
        }
        var res = await new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .SetTaskStatus(taskId, "已完成", "扫码取板", "session-1");
        var ok = Assert.IsType<OkObjectResult>(res.Result);
        var apiRes = Assert.IsType<ApiResult<Care>>(ok.Value);
        var careCoupons = apiRes.data!.grantedCoupons;
        Assert.Equal(3, careCoupons.Count);
        Assert.Equal(24, careCoupons[0].templateId); // 餐券排第一
        Assert.Contains(careCoupons, c => c.templateId == 16);
        Assert.Contains(careCoupons, c => c.templateId == CareSealRules.SealTicketTemplateId);
        Assert.DoesNotContain(careCoupons, c => c.code == "CONSUMED-16");

        var loadedOrder = await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .GetOrder(orderId);
        Assert.Equal(3, loadedOrder.grantedCoupons.Count);
        Assert.Equal(3, loadedOrder.foodVoucher!.coupons.Count);
    }

    [Fact]
    public async Task OrderListMarksAndFiltersGrantedCouponsForCareAndRent()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var now = DateTime.Now;
        int careWithFoodVoucher, careWithOldTicket, careWithoutGift, rentWithGift, rentWithoutGift;
        await using (var db = f.NewContext())
        {
            var c1 = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1, biz_date = now, create_date = now };
            var c2 = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1, biz_date = now, create_date = now };
            var c3 = new Order { type = "养护", shop = "崇礼旗舰店", member_id = CoachFixture.StudentB, valid = 1, dealed = 1, biz_date = now, create_date = now };
            var r1 = new Order { type = "租赁", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1, biz_date = now, create_date = now };
            var r2 = new Order { type = "租赁", shop = "万龙服务中心", member_id = CoachFixture.StudentB, valid = 1, dealed = 1, biz_date = now, create_date = now };
            db.order.AddRange(c1, c2, c3, r1, r2);
            await db.SaveChangesAsync();
            careWithFoodVoucher = c1.id;
            careWithOldTicket = c2.id;
            careWithoutGift = c3.id;
            rentWithGift = r1.id;
            rentWithoutGift = r2.id;

            var care1 = new Care { order_id = c1.id, equipment = "单板", biz_type = "养护", valid = 1 };
            var care2 = new Care { order_id = c2.id, equipment = "单板", biz_type = "养护", valid = 1 };
            var care3 = new Care { order_id = c3.id, equipment = "单板", biz_type = "养护", valid = 1, ticket_code = "USED_TKT" };
            db.care.AddRange(care1, care2, care3);
            await db.SaveChangesAsync();

            db.ticket.Add(new Ticket
            {
                code = "CARE_FV_1", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = c1.id, valid = 1, is_active = 1
            });
            db.ticket.Add(new Ticket
            {
                code = "CARE_OLD_2", template_id = 16, name = "老顾客优惠券", biz_type = "养护", biz_id = care2.id,
                member_id = CoachFixture.StudentA, create_memo = "养护完成赠送", valid = 1, is_active = 1
            });
            db.ticket.Add(new Ticket
            {
                code = "USED_TKT", template_id = 16, name = "老顾客优惠券", biz_type = "养护",
                member_id = CoachFixture.StudentB, order_id = c3.id, valid = 1, is_active = 1, used = 1
            });
            db.ticket.Add(new Ticket
            {
                code = "RENT_FV_1", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮",
                member_id = CoachFixture.StudentA, order_id = r1.id, valid = 1, is_active = 1
            });
            await db.SaveChangesAsync();
        }

        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        async Task<OrderController.PagedOrderResult> Query(string orderType, bool? hasGrantedCoupon)
        {
            var res = await ctl.GetOrdersByStaffPaged(null, null, orderType, null, now.Date, now.Date,
                "session-7", null, pageIndex: 1, pageSize: 50, hasGrantedCoupon: hasGrantedCoupon);
            var ok = Assert.IsType<OkObjectResult>(res.Result);
            var api = Assert.IsType<ApiResult<OrderController.PagedOrderResult>>(ok.Value);
            return api.data!;
        }

        var careAll = await Query("养护", null);
        Assert.Equal(3, careAll.total);
        Assert.True(careAll.items.Single(o => o.id == careWithFoodVoucher).hasGrantedCoupon);
        Assert.True(careAll.items.Single(o => o.id == careWithOldTicket).hasGrantedCoupon);
        Assert.False(careAll.items.Single(o => o.id == careWithoutGift).hasGrantedCoupon);

        var careOnlyGift = await Query("养护", true);
        Assert.Equal(2, careOnlyGift.total);
        Assert.All(careOnlyGift.items, o => Assert.True(o.hasGrantedCoupon));

        var careNoGift = await Query("养护", false);
        Assert.Single(careNoGift.items);
        Assert.Equal(careWithoutGift, careNoGift.items[0].id);

        var rentAll = await Query("租赁", null);
        Assert.Equal(2, rentAll.total);
        Assert.True(rentAll.items.Single(o => o.id == rentWithGift).hasGrantedCoupon);
        Assert.False(rentAll.items.Single(o => o.id == rentWithoutGift).hasGrantedCoupon);

        var rentOnlyGift = await Query("租赁", true);
        Assert.Single(rentOnlyGift.items);
        Assert.Equal(rentWithGift, rentOnlyGift.items[0].id);

        var rentNoGift = await Query("租赁", false);
        Assert.Single(rentNoGift.items);
        Assert.Equal(rentWithoutGift, rentNoGift.items[0].id);
    }

    [Fact]
    public async Task CancelCareFinishDoesNotGrantFoodVoucher()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId, taskId;
        await using (var db = f.NewContext())
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1 };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            var care = new Care { order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = 1 };
            db.care.Add(care); await db.SaveChangesAsync();
            var task = new CareTask { care_id = care.id, task_name = "发板", status = "未开始", valid = 1 };
            db.careTask.Add(task); await db.SaveChangesAsync(); taskId = task.id;
        }
        var res = await new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .SetTaskStatus(taskId, "已完成", "取消", "session-1", "wechat_mini_openid", null, null, null, true, "顾客取消");
        var ok = Assert.IsType<OkObjectResult>(res.Result);
        var apiRes = Assert.IsType<ApiResult<Care>>(ok.Value);
        Assert.Null(apiRes.data?.foodVoucher);
        Assert.Empty(await f.NewContext().ticket.Where(t => t.order_id == orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task VerifyCarePickAndPollShowVoucherAlreadyGrantedAfterPayment()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        int orderId, careId, taskId;
        string code;
        await using (var db = f.NewContext())
        {
            var order = new Order { type = "养护", shop = "万龙服务中心", member_id = CoachFixture.StudentA, valid = 1, dealed = 1 };
            db.order.Add(order); await db.SaveChangesAsync(); orderId = order.id;
            var care = new Care { order_id = order.id, equipment = "单板", biz_type = "养护", valid = 1, need_edge = 1 };
            db.care.Add(care); await db.SaveChangesAsync(); careId = care.id;
            var task = new CareTask { care_id = care.id, task_name = "发板", status = "未开始", valid = 1 };
            db.careTask.Add(task); await db.SaveChangesAsync(); taskId = task.id;
            code = CarePickRules.BuildCode(ReceptCheckinRules.NewToken(), careId, 501);
            db.scanQrCode.Add(new ScanQrCode
            {
                id = 501, code = code, platform = "wechat_mini", staff_id = 9, scene = "养护取板",
                purpose = "顾客扫码验证本人", expire_time = DateTime.Now.AddMinutes(5)
            });
            await db.SaveChangesAsync();
        }
        var qrController = new QrCodeController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var verifyOk = Assert.IsType<OkObjectResult>((await qrController.VerifyCarePick(code, "session-" + CoachFixture.StudentA)).Result);
        var verifyView = Assert.IsType<ApiResult<QrCodeController.CarePickView>>(verifyOk.Value).data!;
        Assert.Equal(CarePickRules.MATCHED, verifyView.stage);
        Assert.False(verifyView.foodVoucherCheckPending);
        Assert.False(verifyView.careFinished);
        Assert.Null(verifyView.foodVoucher);
        await using (var db = f.NewContext())
        {
            db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("food_voucher_care_payment", "ready", orderId, "养护支付", null, null, null, null, null));
            await db.SaveChangesAsync();
        }
        var waitingOk = Assert.IsType<OkObjectResult>((await qrController.GetCarePickFoodVoucher(code, "session-" + CoachFixture.StudentA)).Result);
        Assert.True(Assert.IsType<ApiResult<QrCodeController.CarePickView>>(waitingOk.Value).data!.foodVoucherCheckPending);
        await using (var db = f.NewContext())
        {
            db.ticket.Add(new Ticket { code = "FOOD-BEFORE-PICK", template_id = 24, name = "多呆一会儿吧餐券", biz_type = "餐饮", member_id = CoachFixture.StudentA, order_id = orderId, valid = 1, is_active = 1 });
            await db.SaveChangesAsync();
        }

        await new CareController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .SetTaskStatus(taskId, "已完成", "扫码取板", "session-1");

        var pollOk = Assert.IsType<OkObjectResult>((await qrController.GetCarePickFoodVoucher(code, "session-" + CoachFixture.StudentA)).Result);
        var pollView = Assert.IsType<ApiResult<QrCodeController.CarePickView>>(pollOk.Value).data!;
        Assert.True(pollView.careFinished);
        Assert.False(pollView.foodVoucherCheckPending);
        Assert.NotNull(pollView.foodVoucher);
        Assert.True(pollView.foodVoucher!.granted);
        Assert.False(string.IsNullOrEmpty(pollView.foodVoucher.code));
    }

    [Fact]
    public async Task RentalInstantRefundGrantsImmediatelyAndPendingWechatRefundGrantsOnCallback()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        // 1. 线下现金退款（state=1 即时完成）→ 退押金返回即含 granted=true
        var offlineIds = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == offlineIds.paymentId);
            payment.pay_method = "现金";
            await db.SaveChangesAsync();
        }
        var staff = await f.NewContext().staff.AsNoTracking().SingleAsync(s => s.id == 9);
        var orderCtrl = new OrderController(f.NewContext(), f.Config, http);
        var loadedOffline = await orderCtrl.GetOrder(offlineIds.orderId);
        var offlineRes = await orderCtrl.RefundCore(loadedOffline, staff, new List<OrderPaymentRefund>
        {
            new() { payment_id = offlineIds.paymentId, amount = 250, reason = "租赁退押金" }
        });
        Assert.Equal(0, offlineRes.code);
        Assert.NotNull(offlineRes.data?.foodVoucher);
        Assert.True(offlineRes.data!.foodVoucher!.granted);
        Assert.False(offlineRes.data.foodVoucher.pending);

        // 已获赠会员再次退押金时，不应提示还在等待餐券。
        var repeatIds = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = repeatIds.orderId,
                payment_id = repeatIds.paymentId, reason = "租赁退押金", amount = 250,
                state = 0, refund_id = "wx-ref-repeat", create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        var repeatOrder = await new OrderController(f.NewContext(), f.Config, http).GetOrder(repeatIds.orderId);
        Assert.False(repeatOrder.foodVoucher!.granted);
        Assert.False(repeatOrder.foodVoucher.pending);

        // 2. 微信处理中退款（state=0 && refund_id 非空）→ GetOrder 返回 pending=true，回调 Confirm 后立刻发券
        var wxIds = await SeedRental(f, 500, 250);
        int pendingRefundId;
        await using (var db = f.NewContext())
        {
            var wxOrder = await db.order.AsTracking().SingleAsync(o => o.id == wxIds.orderId);
            wxOrder.member_id = CoachFixture.StudentB;
            var r = new OrderPaymentRefund
            {
                order_id = wxIds.orderId, payment_id = wxIds.paymentId, reason = "租赁退押金",
                amount = 250, state = 0, refund_id = "wx-ref-001", create_date = DateTime.Now
            };
            db.orderPaymentRefund.Add(r);
            await db.SaveChangesAsync();
            pendingRefundId = r.id;
        }
        var loadedWx = await new OrderController(f.NewContext(), f.Config, http).GetOrder(wxIds.orderId);
        Assert.NotNull(loadedWx.foodVoucher);
        Assert.False(loadedWx.foodVoucher!.granted);
        Assert.True(loadedWx.foodVoucher.pending);

        await using (var db = f.NewContext())
        {
            var r = await db.orderPaymentRefund.AsTracking().SingleAsync(x => x.id == pendingRefundId);
            r.state = 1;
            r.update_date = DateTime.Now;
            await db.SaveChangesAsync();
        }
        await new OrderPaymentController(f.NewContext(), f.Config, http).SetPaymentRefundSuccess(wxIds.paymentId, pendingRefundId);
        var afterCallback = await new OrderController(f.NewContext(), f.Config, http).GetOrder(wxIds.orderId);
        Assert.NotNull(afterCallback.foodVoucher);
        Assert.True(afterCallback.foodVoucher!.granted);
        Assert.False(afterCallback.foodVoucher.pending);
        Assert.False(string.IsNullOrEmpty(afterCallback.foodVoucher.code));
    }

    [Fact]
    public async Task CompletedRepairsAcrossSameOrderMustExceed200()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1);
        var first = await CareEvent(f, since.AddSeconds(1), edge: 0, repair: 100);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        await CareEvent(f, since.AddSeconds(2), edge: 0, repair: 100, orderId: first.orderId);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        await CareEvent(f, since.AddSeconds(3), edge: 0, repair: .01, orderId: first.orderId);
        Assert.Equal(1, await Service(f).SweepAsync(since));
    }

    [Fact]
    public async Task SameMemberGetsOnlyOneCouponAcrossEligibleOrders()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1);
        var first = await CareEvent(f, DateTime.Now);
        var second = await CareEvent(f, DateTime.Now);
        await CareEvent(f, DateTime.Now, shop: "崇礼旗舰店");
        Assert.Equal(1, await Service(f).SweepAsync(since));
        var ids = await f.NewContext().ticket.Where(t => t.template_id == 24).Select(t => t.order_id).ToListAsync();
        Assert.Contains(first.orderId, ids); Assert.DoesNotContain(second.orderId, ids); Assert.Single(ids);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task HistoricalUsedOrInvalidVoucherPreventsAnotherGrant(int used, int valid)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        f.Db.ticket.Add(new Ticket { code = "OLD-FOOD", template_id = 24, name = "多呆一会儿吧餐券",
            member_id = CoachFixture.StudentA, valid = valid, used = used, expire_date = DateTime.Today.AddDays(-1) });
        await f.Db.SaveChangesAsync();
        var since = DateTime.Now.AddMinutes(-1);
        var ev = await CareEvent(f, DateTime.Now);
        Assert.False(await Service(f).ProcessAsync("care_paid", ev.eventId, since));
        Assert.Equal(1, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Fact]
    public async Task ConcurrentEligibleOrdersForSameMemberGrantOnlyOneCoupon()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1);
        var a = await CareEvent(f, DateTime.Now);
        var b = await CareEvent(f, DateTime.Now);
        var results = await Task.WhenAll(Service(f).ProcessAsync("care_paid", a.eventId, since),
            Service(f).ProcessAsync("care_paid", b.eventId, since));
        Assert.Single(results.Where(x => x));
        Assert.Equal(1, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Fact]
    public async Task CareGrantPreventsAnotherGrantForRentalOfSameMember()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1);
        var care = await CareEvent(f, DateTime.Now);
        Assert.True(await Service(f).ProcessAsync("care_paid", care.eventId, since));
        var rental = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = rental.orderId,
                payment_id = rental.paymentId, reason = "租赁退押金", amount = 250, state = 1 });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        var tickets = await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync();
        Assert.Equal(care.orderId, Assert.Single(tickets).order_id);
    }

    [Fact]
    public async Task DistributorFoodVoucherAlsoPreventsAnotherGrant()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        f.Db.ticket.Add(new Ticket
        {
            code = "DIST-FOOD-1", template_id = 24, name = "多呆一会儿吧餐券",
            member_id = CoachFixture.StudentA, valid = 1, is_active = 1, used = 0,
            channel = SnowmeetApi.Services.CoachPlatform.CoachCouponQuotaService.Channel,
            expire_date = DateTime.Today.AddDays(30)
        });
        await f.Db.SaveChangesAsync();

        var since = DateTime.Now.AddMinutes(-1);
        var first = await CareEvent(f, DateTime.Now);
        var second = await CareEvent(f, DateTime.Now);
        Assert.False(await Service(f).ProcessAsync("care_paid", first.eventId, since));
        Assert.False(await Service(f).ProcessAsync("care_paid", second.eventId, since));
        var autoGranted = await f.NewContext().ticket
            .Where(t => t.template_id == 24 && t.channel == "订单赠券")
            .ToListAsync();
        Assert.Empty(autoGranted);
    }

    [Fact]
    public async Task PreviouslyTransferredVoucherPreventsAnotherGrant()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        f.Db.ticket.Add(new Ticket { code = "TRANSFERRED-FOOD", template_id = 24, name = "多呆一会儿吧餐券",
            member_id = CoachFixture.StudentB, valid = 1, channel = "教练赠券" });
        f.Db.ticketLog.Add(new TicketLog { code = "TRANSFERRED-FOOD", sender_open_id = "mini-3",
            accepter_open_id = "mini-4", memo = "", transact_time = DateTime.Now });
        await f.Db.SaveChangesAsync();
        var evt = await CareEvent(f, DateTime.Now);
        Assert.False(await Service(f).TryGrantForCareAsync(evt.orderId));
        Assert.Equal(1, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    private static Order Rental(string shop, double rent, double discount, double deposit = 500, double confirmedRefund = 0)
    {
        var payment = new OrderPayment { id = 10, status = "支付成功", pay_method = "微信支付", amount = deposit, valid = 1 };
        var rental = new Rental { id = 20, valid = 1, settled = 1,
            details = new() { new RentalDetail { id = 30, rental_id = 20, valid = 1, charge_type = "租金", amount = rent },
                new RentalDetail { id = 31, rental_id = 20, valid = 1, charge_type = "赔偿金", amount = 20 } },
            discounts = new() { new Discount { id = 40, biz_id = 20, sub_biz_id = 30, amount = discount, valid = 1 },
                new Discount { id = 41, biz_id = 20, sub_biz_id = 31, amount = 20, valid = 1 } } };
        return new Order { type = "租赁", shop = shop, valid = 1, member_id = CoachFixture.StudentA,
            rentals = new() { rental }, payments = new() { payment },
            guarantys = new() { new Guaranty { valid = 1, amount = deposit, biz_type = "租赁", guarantyPayments = new() { new GuarantyPayment { payment = payment } } } } };
    }

    [Theory]
    [InlineData("万龙服务中心", 200, false)]
    [InlineData("万龙服务中心", 200.01, true)]
    [InlineData("万龙体验中心", 200.01, true)]
    [InlineData("崇礼旗舰店", 150, false)]
    [InlineData("崇礼旗舰店", 150.01, true)]
    [InlineData("其他门店", 500, false)]
    public void RentalThresholdUsesNetRentAndAllRefunds(string shop, double netRent, bool expected)
    {
        var order = Rental(shop, netRent + 20, 20, deposit: 1000);
        var refund = (decimal)(1000 - netRent);
        Assert.Equal((decimal)netRent, FoodVoucherRules.NetRent(order));
        Assert.Equal(expected, FoodVoucherRules.IsEligibleRent(order, refund));
        Assert.False(FoodVoucherRules.IsEligibleRent(order, refund - .01m));
    }

    [Fact]
    public void RentalCanQualifyWithNoRefundWhenFullySettledAndPaid()
    {
        var order = Rental("万龙服务中心", 250, 0, deposit: 250);
        Assert.True(FoodVoucherRules.IsEligibleRent(order, 0));
        order.paying_amount = 1;
        Assert.False(FoodVoucherRules.IsEligibleRent(order, 0));
    }

    [Fact]
    public void DebtPaymentDoesNotCountAsPaidRent()
    {
        var order = Rental("万龙服务中心", 250, 0, deposit: 250);
        order.payments[0].is_debt = 1;
        Assert.False(FoodVoucherRules.IsEligibleRent(order, 0));
    }

    [Fact]
    public void MissingGuarantyRecordCannotMakeUnreturnedDepositLookSettled()
    {
        var order = Rental("万龙服务中心", 250, 0, deposit: 500);
        order.guarantys.Clear();
        Assert.False(FoodVoucherRules.IsEligibleRent(order, 0));
        Assert.True(FoodVoucherRules.IsEligibleRent(order, 250));
    }

    [Fact]
    public void PartiallyReturnedRentalOrderDoesNotQualify()
    {
        var order = Rental("万龙服务中心", 250, 0, deposit: 500);
        order.rentals.Add(new Rental { valid = 1, settled = 0 });
        Assert.False(FoodVoucherRules.IsEligibleRent(order, 250));
    }

    [Fact]
    public void RentalTestOrderAlsoIssuesCoupon()
    {
        var order = Rental("万龙服务中心", 250, 0, deposit: 250);
        order.is_test = 1;
        Assert.True(FoodVoucherRules.IsEligibleRent(order, 0));
    }

    [Fact]
    public void ComplimentaryCareRetainsItsProductCategoryForEligibility()
    {
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, member_id = CoachFixture.StudentA };
        var care = new Care { equipment = "单板", valid = 1, need_edge = 1, entertain = true };
        Assert.True(FoodVoucherRules.IsEligibleCare(order, care, new[] { care }));
    }

    [Fact]
    public async Task InvalidTemplateDoesNotMarkEventAndCanBeRetried()
    {
        await using var f = await CoachFixture.Create();
        var since = DateTime.Now.AddMinutes(-1); var e = await CareEvent(f, since.AddSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(f).ProcessAsync("care_paid", e.eventId, since));
        Assert.Empty(await f.NewContext().coreDataModLog.Where(l => l.table_name == "food_voucher_event").ToListAsync());
        await Template(f);
        Assert.True(await Service(f).ProcessAsync("care_paid", e.eventId, since));
    }

    [Fact]
    public async Task FailedImmediateCareGrantCanBeRetriedByStaff()
    {
        await using var f = await CoachFixture.Create();
        var evt = await CareEvent(f, DateTime.Now);
        await Service(f).DispatchAsync("care_paid", evt.orderId);
        Assert.Empty(await f.NewContext().coreDataModLog.Where(x => x.table_name == "food_voucher_event" && x.field_name == "care_paid").ToListAsync());
        await Template(f);
        var controller = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var denied = Assert.IsType<OkObjectResult>((await controller.RetryFoodVoucher("care_paid", evt.orderId, "session-3")).Result);
        Assert.Equal(1, Assert.IsType<ApiResult<bool>>(denied.Value).code);
        var result = Assert.IsType<OkObjectResult>((await controller.RetryFoodVoucher("care_paid", evt.orderId, "session-1")).Result);
        Assert.True(Assert.IsType<ApiResult<bool>>(result.Value).data);
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == evt.orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task IndependentGrantIsIdempotentAcrossOrdersForMember()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var first = await CareEvent(f, DateTime.Now);
        var second = await CareEvent(f, DateTime.Now);
        Assert.True(await Service(f).GrantForOrderAsync(first.orderId));
        Assert.False(await Service(f).GrantForOrderAsync(second.orderId));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    // SQL Server 的 datetime 精度约 3.3 毫秒：库里的 .0166667 读出来是 .017，再作为 datetime2 参数传回去
    // 会比库里的原值大，「>= 自己」不成立（2026-12-19 约三分之一的付款因此漏发餐券）。
    // SQLite 没有这个误差，这里把查询里的时间参数略微调大来模拟。
    private sealed class RoundedUpDateTimeParameters : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                foreach (System.Data.Common.DbParameter p in command.Parameters)
                    if (p.Value is DateTime d) p.Value = d.AddTicks(3334);
            return ValueTask.FromResult(result);
        }
    }

    private static FoodVoucherService RoundedUpService(CoachFixture f) => new(new ApplicationDBContext(
        new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(f.Connection.ConnectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .AddInterceptors(new RoundedUpDateTimeParameters()).Options), f.Config, new HttpContextAccessor());

    [Fact]
    public async Task DatabaseTimeRoundingDoesNotSkipDepositGrant()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var ids = await SeedRental(f, 500, 490);
        Assert.True(await RoundedUpService(f).TryGrantForDepositAsync(ids.paymentId));
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == ids.orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task DatabaseTimeRoundingDoesNotSkipCareGrant()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var evt = await CareEvent(f, DateTime.Now);
        Assert.True(await RoundedUpService(f).TryGrantForCareAsync(evt.orderId));
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == evt.orderId && t.template_id == 24).ToListAsync());
    }

    private static async Task<(int orderId, int paymentId, int rentalId)> SeedRental(CoachFixture f, double deposit, double rent)
    {
        await using var db = f.NewContext();
        var order = new Order { type = "租赁", shop = "万龙服务中心", valid = 1, member_id = CoachFixture.StudentA, dealed = 1 };
        db.order.Add(order); await db.SaveChangesAsync();
        var payment = new OrderPayment { order_id = order.id, status = "支付成功", pay_method = "微信支付", amount = deposit, valid = 1, paid_date = DateTime.Now.AddHours(-1) };
        db.orderPayment.Add(payment); await db.SaveChangesAsync();
        var guaranty = new Guaranty { order_id = order.id, valid = 1, amount = deposit, biz_type = "租赁" };
        db.guaranty.Add(guaranty); await db.SaveChangesAsync();
        db.guarantyPayment.Add(new GuarantyPayment { guaranty_id = guaranty.id, payment_id = payment.id, create_date = payment.paid_date ?? DateTime.Now });
        var rental = new Rental { order_id = order.id, valid = 1, settled = 1, start_date = DateTime.Now.AddDays(-1) };
        db.rental.Add(rental); await db.SaveChangesAsync();
        db.rentalDetail.Add(new RentalDetail { rental_id = rental.id, charge_type = "租金", amount = rent, valid = 1, rental_date = DateTime.Today });
        await db.SaveChangesAsync();
        return (order.id, payment.id, rental.id);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200.01, true)]
    public async Task DepositPaymentEventGrantsImmediatelyAtRentThreshold(double rent, bool expected)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var ids = await SeedRental(f, 500, rent);
        Assert.Equal(expected, await Service(f).TryGrantForDepositAsync(ids.paymentId));
        Assert.False(await Service(f).TryGrantForDepositAsync(ids.paymentId));
        Assert.Equal(expected ? 1 : 0, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Fact]
    public async Task RentalPaymentCompletionTriggersDepositGrant()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var ids = await SeedRental(f, 500, 250);
        var controller = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await controller.DealSuccessPaidOrder(ids.orderId, ids.paymentId);
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == ids.orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task CashDepositRefundTriggersGrantWithoutSweep()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var ids = await SeedRental(f, 500, 250);
        await using var db = f.NewContext();
        var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == ids.paymentId);
        payment.pay_method = "现金";
        payment.out_trade_no = "CASH-REFUND";
        await db.SaveChangesAsync();
        var controller = new OrderPaymentController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var refund = await controller.RefundCore(payment, 250, "租赁退押金", 9, "");
        Assert.Equal(1, refund?.state);
        Assert.Single(await f.NewContext().ticket.Where(t => t.order_id == ids.orderId && t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task SplitRefundGrantsOnlyAfterLastConfirmedRefundAndNeverTwice()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var now = DateTime.Now; var since = now.AddMinutes(-1);
        var ids = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 100, state = 1, create_date = now });
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 150, state = 0, refund_id = "processing-id", create_date = now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        await using (var db = f.NewContext())
        {
            var pending = await db.orderPaymentRefund.AsTracking().SingleAsync(r => r.order_id == ids.orderId && r.state == 0);
            pending.state = 1; pending.update_date = DateTime.Now; await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Equal(0, await Service(f).SweepAsync(since));
        var ticket = Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
        Assert.Equal(ids.orderId, ticket.order_id);
    }

    [Fact]
    public async Task NoRefundSettlementEventGrantsCoupon()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 250, 250);
        await using (var db = f.NewContext())
        {
            var log = CoreDataModLog.CreateManualLog("Rental", "settled", ids.rentalId, "归还租赁物", null, 9, "0", "1", null);
            db.coreDataModLog.Add(log); await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24 && t.order_id == ids.orderId).ToListAsync());
    }

    [Fact]
    public async Task RefundCompletedBeforeActivationIsNotBackfilled()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 250, state = 1, create_date = since.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task HistoricalFullyRefundedOrderIsNotGrantedWhenClosedLater()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            var order = await db.order.AsTracking().SingleAsync(o => o.id == ids.orderId);
            order.closed = 1; order.close_date = DateTime.Now;
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 250, state = 1, create_date = since.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task RepeatedReturnDoesNotBackfillAnAlreadySettledZeroRefundOrder()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 250, 250);
        await using (var db = f.NewContext())
        {
            var oldReturn = CoreDataModLog.CreateManualLog("Rental", "settled", ids.rentalId, "归还租赁物", null, 9, "0", "1", null);
            oldReturn.create_date = since.AddMinutes(-1);
            var repeat = CoreDataModLog.CreateManualLog("Rental", "settled", ids.rentalId, "归还租赁物", null, 9, "0", "1", null);
            repeat.create_date = DateTime.Now;
            db.coreDataModLog.AddRange(oldReturn, repeat); await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task OldReturnWithNewPaymentCanCompleteSettlementAfterActivation()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 250, 250);
        await using (var db = f.NewContext())
        {
            var oldReturn = CoreDataModLog.CreateManualLog("Rental", "settled", ids.rentalId, "归还租赁物", null, 9, "0", "1", null);
            oldReturn.create_date = since.AddMinutes(-1); db.coreDataModLog.Add(oldReturn);
            var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == ids.paymentId);
            payment.paid_date = DateTime.Now;
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24 && t.order_id == ids.orderId).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterRefundDoesNotBackfillAnOrderAlreadyRefundedBeforeActivation(bool missingGuaranty)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            if (missingGuaranty)
            {
                var guaranty = await db.guaranty.AsTracking().SingleAsync(g => g.order_id == ids.orderId);
                guaranty.valid = 0;
            }
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 250, state = 1, create_date = since.AddMinutes(-1) });
            var laterPayment = new OrderPayment { order_id = ids.orderId, status = "支付成功", pay_method = "微信支付",
                amount = 250, valid = 1, paid_date = DateTime.Now };
            db.orderPayment.Add(laterPayment); await db.SaveChangesAsync();
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = laterPayment.id,
                reason = "租赁退押金", amount = 250, state = 1, create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task RentalCouponsAreLimitedToOneAcrossOrdersOfSameMember()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var a = await SeedRental(f, 500, 250); var b = await SeedRental(f, 500, 250);
        await using (var db = f.NewContext())
        {
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = a.orderId, payment_id = a.paymentId, reason = "租赁退押金", amount = 250, state = 1 });
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = b.orderId, payment_id = b.paymentId, reason = "租赁退押金", amount = 250, state = 1 });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Equal(1, await f.NewContext().ticket.CountAsync(t => t.template_id == 24));
    }

    [Fact]
    public async Task ActivationTimePersistsAcrossRestart()
    {
        await using var f = await CoachFixture.Create();
        var first = DateTime.Now.AddMinutes(-5);
        Assert.Equal(first, await Service(f).ActivateAsync(first));
        Assert.Equal(first, await Service(f).ActivateAsync(DateTime.Now));
    }

    [Fact]
    public async Task ConcurrentFinishesOnSameOrderCreateOnlyOneTicket()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var first = await CareEvent(f, DateTime.Now);
        var second = await CareEvent(f, DateTime.Now, orderId: first.orderId);
        var results = await Task.WhenAll(Service(f).ProcessAsync("care_paid", first.eventId, since),
            Service(f).ProcessAsync("care_paid", second.eventId, since));
        Assert.Single(results.Where(x => x));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24 && t.order_id == first.orderId).ToListAsync());
    }

    [Fact]
    public async Task BenefitSettlementCanCompleteAZeroRefundOrderAfterReturn()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 250, 250);
        await using (var db = f.NewContext())
        {
            db.rentalBenefitSettlement.Add(new RentalBenefitSettlement { order_id = ids.orderId, staff_id = 9, rent_payable = 250, create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24 && t.order_id == ids.orderId).ToListAsync());
    }

    [Fact]
    public async Task FinalizedCardSaleCanCompleteAZeroRefundOrder()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedRental(f, 350, 250);
        await using (var db = f.NewContext())
        {
            db.retail.Add(new Retail { order_id = ids.orderId, order_type = "租赁附加", product_id = 200,
                punch_card_id = 999, deal_price = 100, valid = 1, create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24 && t.order_id == ids.orderId).ToListAsync());
    }
    // ───────── 押金支付后按「预计第一天租金」立即发券（2026-12-18 用户定）─────────

    private static Order DepositOrder(string shop, double presetPrice, double presetDiscount = 0, bool entertain = false,
        bool experience = false, string paymentStatus = "支付成功", int isDebt = 0, int? memberId = CoachFixture.StudentA, bool paidDeposit = true)
    {
        var payment = new OrderPayment { id = 10, status = paymentStatus, pay_method = "微信支付", amount = 500, valid = 1, is_debt = isDebt };
        var rental = new Rental { id = 20, valid = 1, entertain = entertain, experience = experience,
            pricePresets = new() { new RentalPricePreset { rental_id = 20, rent_date = DateTime.Today, price = presetPrice, discount = presetDiscount } } };
        return new Order { type = "租赁", shop = shop, valid = 1, member_id = memberId, rentals = new() { rental },
            guarantys = paidDeposit
                ? new() { new Guaranty { valid = 1, amount = 500, biz_type = "租赁", guarantyPayments = new() { new GuarantyPayment { payment = payment } } } }
                : new() };
    }

    [Theory]
    [InlineData("万龙服务中心", 200, 0, false)]
    [InlineData("万龙服务中心", 200.01, 0, true)]
    [InlineData("万龙体验中心", 250, 40, true)]
    [InlineData("万龙体验中心", 250, 60, false)]
    [InlineData("崇礼旗舰店", 150, 0, false)]
    [InlineData("崇礼旗舰店", 150.01, 0, true)]
    [InlineData("南山", 900, 0, false)]
    public void DepositRuleUsesFirstDayPresetRentAfterPresetDiscount(string shop, double price, double discount, bool expected)
    {
        var order = DepositOrder(shop, price, discount);
        Assert.Equal(expected, FoodVoucherRules.IsEligibleRentOnDeposit(order));
        Assert.Equal(decimal.Round((decimal)(price - discount), 2), FoodVoucherRules.ExpectedFirstDayRent(order));
    }

    [Fact]
    public void DepositRuleSumsEveryRentalButOnlyItsFirstDayAndSkipsEntertainAndExperience()
    {
        var order = DepositOrder("万龙服务中心", 120);
        var first = order.rentals[0];
        first.pricePresets.Add(new RentalPricePreset { rental_id = 20, rent_date = DateTime.Today.AddDays(1), price = 900 });
        order.rentals.Add(new Rental { id = 21, valid = 1, pricePresets = new() { new RentalPricePreset { rental_id = 21, rent_date = DateTime.Today, price = 100 } } });
        order.rentals.Add(new Rental { id = 22, valid = 1, entertain = true, pricePresets = new() { new RentalPricePreset { rental_id = 22, rent_date = DateTime.Today, price = 500 } } });
        order.rentals.Add(new Rental { id = 23, valid = 1, experience = true, pricePresets = new() { new RentalPricePreset { rental_id = 23, rent_date = DateTime.Today, price = 500 } } });
        Assert.Equal(220m, FoodVoucherRules.ExpectedFirstDayRent(order));
        Assert.True(FoodVoucherRules.IsEligibleRentOnDeposit(order));
    }

    [Fact]
    public void DepositRulePrefersFirstDayRentRowsAndOnlyDeductsTheirOwnDiscounts()
    {
        var order = DepositOrder("万龙服务中心", 999);
        var rental = order.rentals[0];
        rental.details = new()
        {
            new RentalDetail { id = 30, rental_id = 20, valid = 1, charge_type = "租金", amount = 250, rental_date = DateTime.Today },
            new RentalDetail { id = 31, rental_id = 20, valid = 1, charge_type = "租金", amount = 250, rental_date = DateTime.Today.AddDays(1) },
            new RentalDetail { id = 32, rental_id = 20, valid = 1, charge_type = "赔偿金", amount = 80, rental_date = DateTime.Today }
        };
        rental.discounts = new()
        {
            new Discount { id = 40, biz_id = 20, sub_biz_id = 31, amount = 200, valid = 1 },
            new Discount { id = 41, biz_id = 20, sub_biz_id = 32, amount = 80, valid = 1 }
        };
        Assert.Equal(250m, FoodVoucherRules.ExpectedFirstDayRent(order));
        Assert.True(FoodVoucherRules.IsEligibleRentOnDeposit(order));
        rental.discounts.Add(new Discount { id = 42, biz_id = 20, sub_biz_id = 30, amount = 60, valid = 1 });
        Assert.Equal(190m, FoodVoucherRules.ExpectedFirstDayRent(order));
        Assert.False(FoodVoucherRules.IsEligibleRentOnDeposit(order));
    }

    [Fact]
    public void DepositRuleIgnoresPresetWhenEveryRentRowWasVoidedByACard()
    {
        var order = DepositOrder("万龙服务中心", 300);
        Assert.True(FoodVoucherRules.IsEligibleRentOnDeposit(order));
        Assert.False(FoodVoucherRules.IsEligibleRentOnDeposit(order, new HashSet<int> { 20 }));
        Assert.Equal(0m, FoodVoucherRules.ExpectedFirstDayRent(order, new HashSet<int> { 20 }));
    }

    [Theory]
    [InlineData("支付成功", 0, 1, true)]
    [InlineData("未支付", 0, 1, true)]
    [InlineData("支付成功", 1, 1, true)]
    [InlineData("支付成功", 0, 0, true)]
    [InlineData("支付成功", 0, 1, false)]
    public void DepositRuleNeedsARealPaidNonDebtDepositAndAMember(string status, int isDebt, int hasMember, bool paidDeposit)
    {
        var order = DepositOrder("万龙服务中心", 300, paymentStatus: status, isDebt: isDebt,
            memberId: hasMember == 1 ? CoachFixture.StudentA : null, paidDeposit: paidDeposit);
        Assert.Equal(status == "支付成功" && isDebt == 0 && hasMember == 1 && paidDeposit, FoodVoucherRules.IsEligibleRentOnDeposit(order));
    }

    private static async Task<(int orderId, int paymentId, int rentalId)> SeedDeposit(CoachFixture f, double presetPrice, double deposit = 500,
        double presetDiscount = 0, string shop = "万龙服务中心", int memberId = CoachFixture.StudentA, string status = "支付成功", DateTime? paidAt = null)
    {
        await using var db = f.NewContext();
        var paid = paidAt ?? DateTime.Now;
        var order = new Order { type = "租赁", shop = shop, valid = 1, member_id = memberId, dealed = 1 };
        db.order.Add(order); await db.SaveChangesAsync();
        var payment = new OrderPayment { order_id = order.id, status = status, pay_method = "微信支付", amount = deposit, valid = 1, paid_date = paid };
        db.orderPayment.Add(payment); await db.SaveChangesAsync();
        var guaranty = new Guaranty { order_id = order.id, valid = 1, amount = deposit, biz_type = "租赁" };
        db.guaranty.Add(guaranty); await db.SaveChangesAsync();
        db.guarantyPayment.Add(new GuarantyPayment { guaranty_id = guaranty.id, payment_id = payment.id, create_date = paid });
        var rental = new Rental { order_id = order.id, valid = 1, settled = 0, start_date = paid };
        db.rental.Add(rental); await db.SaveChangesAsync();
        db.rentalPricePreset.Add(new RentalPricePreset { rental_id = rental.id, rent_date = paid.Date, price = presetPrice, discount = presetDiscount });
        await db.SaveChangesAsync();
        return (order.id, payment.id, rental.id);
    }

    [Fact]
    public async Task PaidDepositWithEnoughFirstDayRentGrantsRightAwayAndOnlyOnce()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedDeposit(f, 250);
        Assert.Equal(1, await Service(f).SweepAsync(since));
        var ticket = Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
        Assert.Equal(ids.orderId, ticket.order_id);
        Assert.Equal(CoachFixture.StudentA, ticket.member_id);
        Assert.Equal("订单赠券", ticket.channel);
        Assert.Equal(1, ticket.is_active);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        // 之后归还、退押金不再补发第二张。
        await using (var db = f.NewContext())
        {
            var rental = await db.rental.AsTracking().SingleAsync(r => r.id == ids.rentalId);
            rental.settled = 1;
            db.rentalDetail.Add(new RentalDetail { rental_id = rental.id, charge_type = "租金", amount = 250, valid = 1, rental_date = DateTime.Today });
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 250, state = 1, create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task DepositBelowThresholdWaitsAndReturnBackfillsWhenActualRentQualifies()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); var ids = await SeedDeposit(f, 150);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
        await using (var db = f.NewContext())
        {
            var rental = await db.rental.AsTracking().SingleAsync(r => r.id == ids.rentalId);
            rental.settled = 1;
            db.rentalDetail.Add(new RentalDetail { rental_id = rental.id, charge_type = "租金", amount = 150, valid = 1, rental_date = DateTime.Today });
            db.rentalDetail.Add(new RentalDetail { rental_id = rental.id, charge_type = "租金", amount = 150, valid = 1, rental_date = DateTime.Today.AddDays(1) });
            db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = ids.orderId, payment_id = ids.paymentId,
                reason = "租赁退押金", amount = 200, state = 1, create_date = DateTime.Now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Service(f).SweepAsync(since));
        var ticket = Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
        Assert.Equal(ids.orderId, ticket.order_id);
    }

    [Fact]
    public async Task DepositPaidBeforeDepositActivationIsNotBackfilled()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var since = DateTime.Now.AddMinutes(-1); await SeedDeposit(f, 250);
        Assert.Equal(0, await Service(f).SweepAsync(since, DateTime.Now.AddMinutes(1)));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task MemberWhoAlreadyHasTheVoucherGetsNoSecondOneAtDeposit()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await using (var db = f.NewContext())
        {
            db.ticket.Add(new Ticket { code = "OLD000001", template_id = 24, name = "多呆一会儿吧餐券", member_id = CoachFixture.StudentA,
                biz_type = "餐饮", channel = "订单赠券", create_date = DateTime.Now.AddDays(-3), valid = 1, is_active = 1, used = 0 });
            await db.SaveChangesAsync();
        }
        var since = DateTime.Now.AddMinutes(-1); await SeedDeposit(f, 250);
        Assert.Equal(0, await Service(f).SweepAsync(since));
        Assert.Single(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Theory]
    [InlineData("未支付")]
    [InlineData("支付失败")]
    public async Task UnpaidDepositDoesNotGrant(string status)
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        await SeedDeposit(f, 250, status: status);
        Assert.Equal(0, await Service(f).SweepAsync(DateTime.Now.AddMinutes(-1)));
        Assert.Empty(await f.NewContext().ticket.Where(t => t.template_id == 24).ToListAsync());
    }

    [Fact]
    public async Task DepositActivationMarkerKeepsItsFirstTimeAndIsSeparateFromTheSettlementOne()
    {
        await using var f = await CoachFixture.Create(); await Template(f);
        var first = new DateTime(2026, 12, 18, 12, 0, 0);
        Assert.Equal(first, await Service(f).ActivateDepositAsync(first));
        Assert.Equal(first, await Service(f).ActivateDepositAsync(first.AddHours(5)));
        var settlement = first.AddDays(-10);
        Assert.Equal(settlement, await Service(f).ActivateAsync(settlement));
        Assert.Equal(first, await Service(f).ActivateDepositAsync(first.AddDays(1)));
    }
}
