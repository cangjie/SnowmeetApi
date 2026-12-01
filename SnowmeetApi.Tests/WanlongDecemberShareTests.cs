using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Share;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using wechat_miniapp_base.Models;

namespace SnowmeetApi.Tests;

public class WanlongDecemberShareTests
{
    private static readonly DateTime ClosedAt = new(2026, 12, 2, 22, 0, 0);

    private static async Task<ApplicationDBContext> SetupAsync(string shop = "万龙体验中心")
    {
        var db = await ShareFixture.ClosedWanlongOrderAsync("支付宝", 500, 0, 100);
        var order = await db.order.SingleAsync();
        order.shop = shop;
        order.hide = true;
        order.create_date = new DateTime(2026, 12, 1);
        order.close_date = new DateTime(2026, 12, 1, 10, 0, 0);
        db.order.Update(order);
        db.orderShareRelation.Add(new OrderShareRelation { id = 4, type = "公司", name = "万龙租赁分账", valid = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }

    private static async Task ProcessAsync(ApplicationDBContext db)
    {
        var order = await new OrderController(db, ShareFixture.Config, ShareFixture.Http).GetOrder(1);
        await new WanlongDecemberShareService(db).ProcessAtCloseAsync(order, ClosedAt);
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Single_payment_creates_separate_30_percent_auto_and_20_percent_manual()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        Assert.False((await db.order.SingleAsync()).hide);
        Assert.Single(await db.coreDataModLog.AsNoTracking().Where(l => l.key_value == 1 && l.field_name == "hide").ToListAsync());
        var shares = await db.orderShare.AsNoTracking().Where(s => s.valid).ToListAsync();
        var automatic = Assert.Single(shares.Where(s => s.share_method == WanlongDecemberShareService.AutoMethod));
        var manual = Assert.Single(shares.Where(s => s.share_method == WanlongDecemberShareService.ManualMethod));
        Assert.Equal(30, automatic.amount, 2);
        Assert.Equal(20, manual.amount, 2);
        Assert.Equal(ClosedAt.Date.AddDays(1), automatic.plan_date);
        Assert.False(manual.auto_share);
        var paymentShare = Assert.Single(await db.paymentShare.AsNoTracking().ToListAsync());
        Assert.Equal(automatic.id, paymentShare.share_id);
        Assert.Equal(30, paymentShare.amount, 2);
        Assert.False(paymentShare.can_not_share);
    }

    [Fact]
    public async Task Multiple_payments_create_only_50_percent_manual()
    {
        await using var db = await SetupAsync();
        await ShareFixture.AddPaymentAsync(db, 7, 200, "支付宝");
        await ProcessAsync(db);
        var s = Assert.Single(await db.orderShare.AsNoTracking().Where(s => s.valid).ToListAsync());
        Assert.Equal(WanlongDecemberShareService.ManualMethod, s.share_method);
        Assert.Equal(50, s.amount, 2);
        Assert.Empty(await db.paymentShare.ToListAsync());
    }

    [Theory]
    [InlineData("discount")]
    [InlineData("stored")]
    [InlineData("card")]
    [InlineData("damage")]
    [InlineData("overtime")]
    [InlineData("oldrefund")]
    [InlineData("pending")]
    [InlineData("entertain")]
    [InlineData("order_entertain")]
    [InlineData("pay_option_entertain")]
    [InlineData("test")]
    [InlineData("season_card")]
    [InlineData("coach_card")]
    [InlineData("coupon")]
    [InlineData("rental_use_card")]
    [InlineData("rental_coach_card")]
    public async Task Disqualified_order_remains_hidden_and_has_no_wanlong_shares(string reason)
    {
        await using var db = await SetupAsync();
        switch (reason)
        {
            case "discount": db.discount.Add(new Discount { order_id = 1, biz_type = "租赁", biz_id = 2, amount = 5, valid = 1 }); break;
            case "stored": db.orderPayment.Add(new OrderPayment { id = 7, order_id = 1, amount = 10, pay_method = "储值支付", status = "支付成功", valid = 1 }); break;
            case "card": db.punchCardUsed.Add(new PunchCardUsed { id = 9, card_id = 1, order_id = 1, biz_id = 2, biz_type = "租赁", punch_count = 1, valid = true }); break;
            case "damage": db.rentalDetail.Add(new RentalDetail { id = 8, rental_id = 2, charge_type = "赔偿金", amount = 5, valid = 1 }); break;
            case "overtime": db.rentalDetail.Add(new RentalDetail { id = 8, rental_id = 2, charge_type = "超时费", amount = 5, valid = 1 }); break;
            case "oldrefund": db.orderPaymentRefund.Add(new OrderPaymentRefund { id = 8, order_id = 1, payment_id = 4, amount = 10, state = 1, create_date = ClosedAt.AddDays(-1) }); break;
            case "pending": db.orderPaymentRefund.Add(new OrderPaymentRefund { id = 8, order_id = 1, payment_id = 4, amount = 10, state = 0, create_date = ClosedAt }); break;
            case "entertain": var rental = await db.rental.SingleAsync(); rental.entertain = true; db.rental.Update(rental); break;
            case "order_entertain": var entertainingOrder = await db.order.SingleAsync(); entertainingOrder.entertain = 1; db.order.Update(entertainingOrder); break;
            case "pay_option_entertain": var treatingOrder = await db.order.SingleAsync(); treatingOrder.pay_option = "招待"; db.order.Update(treatingOrder); break;
            case "test": var order = await db.order.SingleAsync(); order.is_test = 1; db.order.Update(order); break;
            case "season_card": db.rentalSeasonCardUse.Add(new RentalSeasonCardUse { order_id = 1, card_id = 3, rental_detail_id = 3, valid = true }); break;
            case "coach_card": db.coachCardUse.Add(new CoachCardUse { order_id = 1, biz_id = 2, biz_type = "租赁", status = CoachCardUse.StatusEffective }); break;
            case "coupon": db.rentalBenefitSettlement.Add(new RentalBenefitSettlement { order_id = 1, coupon_code = "coupon" }); break;
            case "rental_use_card": var used = await db.rental.SingleAsync(); used.use_card = true; db.rental.Update(used); break;
            case "rental_coach_card": var withCoach = await db.rental.SingleAsync(); withCoach.coach_card_id = 7; db.rental.Update(withCoach); break;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await ProcessAsync(db);
        Assert.True((await db.order.SingleAsync()).hide);
        Assert.Empty(await db.orderShare.AsNoTracking().Where(s => s.valid).ToListAsync());
    }

    [Fact]
    public async Task Same_day_estimated_refund_is_eligible()
    {
        await using var db = await SetupAsync();
        db.orderPaymentRefund.Add(new OrderPaymentRefund { id = 8, order_id = 1, payment_id = 4, amount = 10, state = 1, create_date = ClosedAt.AddHours(-1) });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ProcessAsync(db);
        Assert.False((await db.order.SingleAsync()).hide);
    }

    [Fact]
    public async Task The_last_successful_refund_controls_the_date_not_the_first()
    {
        await using var db = await SetupAsync();
        db.orderPaymentRefund.AddRange(
            new OrderPaymentRefund { id = 8, order_id = 1, payment_id = 4, amount = 10, state = 1, create_date = ClosedAt.AddDays(-1) },
            new OrderPaymentRefund { id = 9, order_id = 1, payment_id = 4, amount = 10, state = 1, create_date = ClosedAt.AddHours(-1) });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ProcessAsync(db);
        Assert.False((await db.order.SingleAsync()).hide);
    }

    [Fact]
    public async Task Channel_bill_can_confirm_refund_before_system_state_is_updated()
    {
        await using var db = await SetupAsync();
        var payment = await db.orderPayment.SingleAsync();
        payment.pay_method = "微信支付"; payment.mch_id = 8; payment.need_share = 1; payment.wepay_trans_id = "TEST";
        db.orderPayment.Update(payment);
        db.wepayKeys.Add(new WepayKey { id = 8, mch_id = "merchant", mch_name = "test", key_serial = "", private_key = "", api_key = "" });
        db.orderPaymentRefund.Add(new OrderPaymentRefund { id = 8, order_id = 1, payment_id = 4, amount = 10,
            state = 0, refund_id = "refund-test", create_date = ClosedAt.AddDays(-1) });
        db.wepayBalance.Add(new WepayBalance { mch_id = "merchant", refund_no = "refund-test", trans_date = ClosedAt,
            pay_status = "REFUND", refund_status = "SUCCESS" });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ProcessAsync(db);
        Assert.False((await db.order.SingleAsync()).hide);
    }

    [Fact]
    public async Task Retrying_does_not_duplicate_shares()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        await ProcessAsync(db);
        Assert.Equal(2, await db.orderShare.CountAsync(s => s.valid));
        Assert.Equal(1, await db.paymentShare.CountAsync(s => s.valid));
    }

    [Fact]
    public async Task Channel_amount_exceeding_cap_is_recorded_but_not_automatically_submitted()
    {
        await using var db = await SetupAsync();
        var payment = await db.orderPayment.SingleAsync();
        payment.amount = 50; db.orderPayment.Update(payment);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ProcessAsync(db);
        var paymentShare = Assert.Single(await db.paymentShare.ToListAsync());
        Assert.True(paymentShare.can_not_share);
        Assert.False(string.IsNullOrWhiteSpace(paymentShare.memo));
    }

    [Fact]
    public async Task Rounded_automatic_share_does_not_exceed_channel_cap_by_a_fraction_of_a_cent()
    {
        await using var db = await SetupAsync();
        var payment = await db.orderPayment.SingleAsync(); payment.amount = 1.05; db.orderPayment.Update(payment);
        var rent = await db.rentalDetail.SingleAsync(); rent.amount = 1.05; db.rentalDetail.Update(rent);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ProcessAsync(db);
        var paymentShare = Assert.Single(await db.paymentShare.ToListAsync());
        Assert.Equal(0.32, paymentShare.amount, 2);
        Assert.True(paymentShare.can_not_share);
    }

    [Fact]
    public async Task Auto_share_only_becomes_due_on_the_calendar_day_after_actual_close()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var controller = new OrderShareController(db, ShareFixture.Config, ShareFixture.Http);
        Assert.Empty(await controller.GetDueWanlongShares(ClosedAt.Date.AddDays(-1)));
        Assert.Single(await controller.GetDueWanlongShares(ClosedAt.Date));
    }

    [Fact]
    public async Task Nightly_close_applies_the_new_rule_to_an_eligible_hidden_order()
    {
        await using var db = await ShareFixture.ClosedWanlongOrderAsync("支付宝", 100, 0, 100);
        var order = await db.order.SingleAsync();
        order.create_date = new DateTime(2026, 12, 1);
        order.closed = 0; order.close_date = null; order.hide = true;
        db.order.Update(order);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await new RentController(db, ShareFixture.Config, ShareFixture.Http).CloseOrder();
        order = await db.order.SingleAsync();
        Assert.Equal(1, order.closed);
        Assert.False(order.hide);
        Assert.Equal(2, await db.orderShare.CountAsync(s => s.valid));
    }

    [Theory]
    [InlineData("万龙体验中心", true)]
    [InlineData("万龙服务中心", true)]
    [InlineData("崇礼旗舰店", false)]
    public async Task New_rental_draft_is_hidden_only_at_wanlong(string shop, bool hidden)
    {
        await using var f = await CoachFixture.Create();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var order = new Order { shop = shop, type = "租赁", rentals = new List<Rental> { new() { name = "租赁" } } };
        var action = await new RentController(f.NewContext(), f.Config, http).SaveRentRecept(order, "session-1");
        var result = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>(action.Result).Value);
        Assert.Equal(0, result.code);
        Assert.Equal(hidden, result.data!.hide);
        Assert.Equal(hidden, (await f.NewContext().order.AsNoTracking().SingleAsync(o => o.id == result.data.id)).hide);
    }

    [Fact]
    public async Task Resaving_a_wanlong_draft_cannot_clear_its_hidden_status()
    {
        await using var f = await CoachFixture.Create();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var controller = new RentController(f.NewContext(), f.Config, http);
        var draft = new Order { shop = "万龙服务中心", type = "租赁", rentals = new List<Rental> { new() { name = "租赁" } } };
        var created = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>((await controller.SaveRentRecept(draft, "session-1")).Result).Value).data!;
        created.hide = false;
        var saved = Assert.IsType<ApiResult<Order?>>(Assert.IsType<OkObjectResult>((await new RentController(f.NewContext(), f.Config, http).SaveRentRecept(created, "session-1")).Result).Value);
        Assert.Equal(0, saved.code);
        Assert.True((await f.NewContext().order.AsNoTracking().SingleAsync(o => o.id == created.id)).hide);
    }

    [Fact]
    public async Task Submit_rechecks_order_hiding_and_channel_cap()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var helper = new WanlongDecemberShareService(db);
        var share = await db.orderShare.AsNoTracking().SingleAsync(s => s.share_method == WanlongDecemberShareService.AutoMethod);
        var row = await db.paymentShare.AsNoTracking().SingleAsync();
        var order = await new OrderController(db, ShareFixture.Config, ShareFixture.Http).GetOrder(1);
        Assert.Null(await helper.AutoProblemAsync(order, share, row));
        order.hide = true;
        Assert.NotNull(await helper.AutoProblemAsync(order, share, row));
        order.hide = false;
        order.payments[0].amount = 50;
        Assert.NotNull(await helper.AutoProblemAsync(order, share, row));
    }

    [Fact]
    public async Task Recalculating_other_shares_does_not_apply_the_old_wanlong_no_auto_rule()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        await new OrderShareService(db, ShareFixture.Config, ShareFixture.Http).ReevaluateAsync(1);
        Assert.False((await db.paymentShare.AsNoTracking().SingleAsync()).can_not_share);
    }

    [Fact]
    public async Task Submit_blocks_an_order_hidden_after_the_share_was_created()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var order = await db.order.SingleAsync(); order.hide = true; db.order.Update(order);
        var share = await db.orderShare.SingleAsync(s => s.share_method == WanlongDecemberShareService.AutoMethod);
        share.plan_date = DateTime.Today; db.orderShare.Update(share);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var row = await db.paymentShare.AsNoTracking().SingleAsync();
        await new OrderShareController(db, ShareFixture.Config, ShareFixture.Http).SharePayment(row);
        db.ChangeTracker.Clear();
        var result = await db.paymentShare.AsNoTracking().SingleAsync();
        Assert.True(result.can_not_share);
        Assert.Null(result.submit_time);
    }

    [Fact]
    public async Task Marking_a_closed_rental_as_entertainment_hides_its_order()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        await ShareFixture.AddStaffSessionAsync(db, 30, 300, "manager-session");
        var response = await new RentController(db, ShareFixture.Config, ShareFixture.Http)
            .SetRentalEntertainByStaff(2, true, "设为招待", "manager-session");
        var result = Assert.IsType<ApiResult<Rental?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        db.ChangeTracker.Clear();
        Assert.True((await db.order.AsNoTracking().SingleAsync(o => o.id == 1)).hide);
    }

    [Fact]
    public async Task Updating_a_december_order_as_test_cannot_leave_it_visible()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var controller = new OrderController(db, ShareFixture.Config, ShareFixture.Http);
        var order = await controller.GetOrder(1);
        order.is_test = 1;
        order.hide = false;
        await controller.UpdateOrder(order, null, 1, "设为测试");
        db.ChangeTracker.Clear();
        Assert.True((await db.order.AsNoTracking().SingleAsync(o => o.id == 1)).hide);
    }

    [Fact]
    public async Task A_successful_automatic_share_overrides_test_hide_in_order_updates()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var row = await db.paymentShare.SingleAsync(); row.success = true; row.submit_time = ClosedAt; db.paymentShare.Update(row);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var controller = new OrderController(db, ShareFixture.Config, ShareFixture.Http);
        var order = await controller.GetOrder(1); order.is_test = 1; order.hide = true;
        await controller.UpdateOrder(order, null, 1, "设为测试");
        db.ChangeTracker.Clear();
        Assert.False((await db.order.AsNoTracking().SingleAsync()).hide);
    }

    [Fact]
    public async Task A_successful_automatic_share_overrides_entertainment_hide()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var row = await db.paymentShare.SingleAsync(); row.success = true; row.submit_time = ClosedAt; db.paymentShare.Update(row);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await ShareFixture.AddStaffSessionAsync(db, 30, 300, "manager-session");
        var response = await new RentController(db, ShareFixture.Config, ShareFixture.Http)
            .SetRentalEntertainByStaff(2, true, "设为招待", "manager-session");
        var result = Assert.IsType<ApiResult<Rental?>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(0, result.code);
        db.ChangeTracker.Clear();
        Assert.False((await db.order.AsNoTracking().SingleAsync()).hide);
    }

    [Fact]
    public async Task Successful_manual_share_does_not_prevent_hiding()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var share = await db.orderShare.SingleAsync(s => s.share_method == WanlongDecemberShareService.AutoMethod);
        share.auto_share = false; share.share_method = "manual"; db.orderShare.Update(share);
        var row = await db.paymentShare.SingleAsync(); row.success = true; db.paymentShare.Update(row);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var controller = new OrderController(db, ShareFixture.Config, ShareFixture.Http);
        var order = await controller.GetOrder(1); order.is_test = 1; order.hide = true;
        await controller.UpdateOrder(order, null, 1, "设为测试");
        db.ChangeTracker.Clear();
        Assert.True((await db.order.AsNoTracking().SingleAsync()).hide);
    }

    [Fact]
    public async Task Old_successful_automatic_share_still_prevents_hiding_even_if_records_are_invalid()
    {
        await using var db = await SetupAsync();
        await ProcessAsync(db);
        var share = await db.orderShare.SingleAsync(s => s.share_method == WanlongDecemberShareService.AutoMethod);
        share.valid = false; db.orderShare.Update(share);
        var row = await db.paymentShare.SingleAsync(); row.valid = false; row.success = true; db.paymentShare.Update(row);
        var stored = await db.order.SingleAsync(); stored.create_date = new DateTime(2026, 11, 1); db.order.Update(stored);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var controller = new OrderController(db, ShareFixture.Config, ShareFixture.Http);
        var order = await controller.GetOrder(1); order.hide = true;
        await controller.UpdateOrder(order, null, 1, "隐匿");
        db.ChangeTracker.Clear();
        Assert.False((await db.order.AsNoTracking().SingleAsync()).hide);
    }
}
