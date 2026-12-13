using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

public class CareFullRefundAutoCloseTests
{
    [Theory]
    [InlineData("partial")]
    [InlineData("pending")]
    [InlineData("started")]
    [InlineData("invalid-started")]
    [InlineData("done")]
    public async Task OnlyFullyRefundedOrdersWithNoWorkOnAnyEquipmentAreClosed(string scenario)
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            cares = new List<Care> { new() { equipment = "双板", valid = 1 }, new() { equipment = "单板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        foreach (var care in order.cares)
            f.Db.careTask.AddRange(new CareTask { care_id = care.id, task_name = "安全检查", status = "已完成" },
                new CareTask { care_id = care.id, task_name = "修刃", valid = care == order.cares[1] && scenario == "invalid-started" ? 0 : 1,
                    status = care == order.cares[1] && (scenario == "started" || scenario == "invalid-started") ? "已开始"
                    : care == order.cares[1] && scenario == "done" ? "已完成" : "未开始" },
                new CareTask { care_id = care.id, task_name = "发板", status = care == order.cares[1] && scenario == "returned" ? "已完成" : "未开始" });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        f.Db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id,
            amount = scenario == "partial" ? 99 : 100, state = scenario == "pending" ? 0 : 1 });
        await f.Db.SaveChangesAsync();
        if (scenario == "invalid-started")
        {
            var historical = await f.Db.careTask.AsNoTracking().SingleAsync(t => t.care_id == order.cares[1].id && t.task_name == "修刃");
            Assert.Equal(0, historical.valid);
            Assert.Equal("已开始", historical.status);
        }
        await using var db = f.NewContext();
        var service = new CareRefundClosureService(db);
        Assert.False(await service.TryApplyAsync(order.id));
        await using var read = f.NewContext();
        Assert.Equal(0, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.Equal(scenario == "invalid-started" ? 5 : 6, await read.careTask.CountAsync(t => order.cares.Select(c => c.id).Contains(t.care_id) && t.valid == 1));
    }

    [Fact]
    public async Task EquipmentAlreadyReturnedCanBeClosedAndItsReturnRemainsCompleted()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            cares = new List<Care> { new() { equipment = "双板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.careTask.AddRange(new CareTask { care_id = order.cares[0].id, task_name = "安全检查", status = "已完成" },
            new CareTask { care_id = order.cares[0].id, task_name = "修刃", status = "未开始" },
            new CareTask { care_id = order.cares[0].id, task_name = "发板", status = "已完成" });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        f.Db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 100, state = 1 });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var history = await db.careTask.AsNoTracking().Where(t => t.care_id == order.cares[0].id).ToListAsync();
        Assert.True(CareRefundClosureService.HasOnlySafetyWork(history), string.Join(";", history.Select(t => $"{t.task_name}/{t.status}/{t.valid}/{t.start_time}/{t.end_time}")));
        Assert.Equal(1, await db.care.AsNoTracking().CountAsync(c => c.order_id == order.id && c.valid == 1));
        Assert.Equal(1, await db.orderPaymentRefund.AsNoTracking().CountAsync(r => r.payment_id == payment.id && r.state == 1));
        Assert.True(await new CareRefundClosureService(db).TryApplyAsync(order.id));
        await using var read = f.NewContext();
        var finish = await read.careTask.SingleAsync(t => t.care_id == order.cares[0].id && t.valid == 1);
        Assert.Equal("发板", finish.task_name);
        Assert.Equal("已完成", finish.status);
    }

    [Fact]
    public async Task FullRefundClosesOrderKeepsOnlyReturnTasksAndRestoresBenefitsOnce()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            member_id = CoachFixture.StudentA, cares = new List<Care> { new() { equipment = "双板", ticket_code = "OLD", valid = 1 },
                new() { equipment = "单板", use_card = true, card_id = 501, valid = 1 },
                new() { equipment = "双板", use_card = true, card_id = 501, valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        foreach (var care in order.cares)
            f.Db.careTask.AddRange(new CareTask { care_id = care.id, task_name = "安全检查", status = care == order.cares[0] ? "已完成" : "未开始" },
                new CareTask { care_id = care.id, task_name = "修刃", status = "未开始" },
                new CareTask { care_id = care.id, task_name = "发板", status = "未开始" });
        f.Db.ticket.Add(new Ticket { code = "OLD", name = "券", open_id = "mini-3", member_id = CoachFixture.StudentA,
            template_id = 16, valid = 1, used = 1, biz_type = "养护", biz_id = order.cares[0].id });
        f.Db.punchCard.Add(new PunchCard { id = 501, member_id = CoachFixture.StudentA, biz_type = "养护", card_name = "单项次卡", total = 5, punches = 2 });
        f.Db.punchCardUsed.Add(new PunchCardUsed { card_id = 501, order_id = order.id, biz_type = "养护", biz_id = order.cares[1].id, valid = true, punch_count = 1 });
        f.Db.punchCardUsed.Add(new PunchCardUsed { card_id = 501, order_id = order.id, biz_type = "养护", biz_id = order.cares[2].id, valid = true, punch_count = 1 });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        f.Db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 100, state = 1 });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var service = new CareRefundClosureService(db);
        Assert.True(await service.TryApplyAsync(order.id));
        Assert.False(await service.TryApplyAsync(order.id));
        await using var read = f.NewContext();
        var saved = await read.order.Include(o => o.payments).ThenInclude(p => p.refunds).SingleAsync(o => o.id == order.id);
        Assert.Equal(1, saved.closed);
        Assert.Equal("订单关闭", saved.orderStatus);
        Assert.Equal(0, (await read.ticket.SingleAsync(t => t.code == "OLD")).used);
        Assert.Equal(0, (await read.punchCard.SingleAsync(c => c.id == 501)).punches);
        Assert.All(await read.punchCardUsed.Where(u => u.card_id == 501).ToListAsync(), usage => Assert.False(usage.valid));
        Assert.All(await read.careTask.Where(t => order.cares.Select(c => c.id).Contains(t.care_id) && t.valid == 1).ToListAsync(),
            task => Assert.Equal("发板", task.task_name));
    }

    [Fact]
    public async Task CashRefundClosesOnlyAfterLastPaymentIsFullyRefundedAndReturnDoesNotIssueCompletionVoucher()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { code = "WF_YH_261213_00001", type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1,
            total_amount = 100, member_id = CoachFixture.StudentA, cares = new List<Care> { new() { equipment = "双板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.careTask.AddRange(new CareTask { care_id = order.cares[0].id, task_name = "安全检查" },
            new CareTask { care_id = order.cares[0].id, task_name = "修刃" }, new CareTask { care_id = order.cares[0].id, task_name = "发板", sort = 60 });
        var p1 = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 60 };
        var p2 = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 40 };
        f.Db.orderPayment.AddRange(p1, p2); await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var ctl = new OrderController(db, f.Config, http);
        var first = await ctl.Refund(order.id, new() { new() { payment_id = p1.id, amount = 60, reason = "退款" } }, "session-7");
        Assert.Equal(0, ((ApiResult<Order?>)((OkObjectResult)first.Result!).Value!).code);
        Assert.Equal(0, (await db.order.AsNoTracking().SingleAsync(o => o.id == order.id)).closed);
        var second = await ctl.Refund(order.id, new() { new() { payment_id = p2.id, amount = 40, reason = "退款" } }, "session-7");
        Assert.Equal(0, ((ApiResult<Order?>)((OkObjectResult)second.Result!).Value!).code);
        Assert.Equal(1, (await db.order.AsNoTracking().SingleAsync(o => o.id == order.id)).closed);
        var finish = await db.careTask.AsNoTracking().SingleAsync(t => t.care_id == order.cares[0].id && t.valid == 1);
        Assert.Equal("发板", finish.task_name);
        int before = await db.ticket.CountAsync();
        var delivered = await new CareController(db, f.Config, http).SetTaskStatus(finish.id, "已完成", "发板", "session-7");
        Assert.Equal(0, ((ApiResult<Care?>)((OkObjectResult)delivered.Result!).Value!).code);
        Assert.Equal(before, await db.ticket.CountAsync());
    }

    [Fact]
    public async Task WechatRefundCallbackClosesAfterConfirmationAndCanRetryIdempotently()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            cares = new List<Care> { new() { equipment = "双板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.careTask.Add(new CareTask { care_id = order.cares[0].id, task_name = "发板" });
        var payment = new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        var refund = new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 100, state = 0, refund_id = "pending" };
        f.Db.orderPaymentRefund.Add(refund); await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var tenpay = new TenpayController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await tenpay.ApplyRefundSuccess(refund, payment, "refund-transaction", true);
        await tenpay.ApplyRefundSuccess(refund, payment, "refund-transaction", true);
        await using var read = f.NewContext();
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.Single(await read.coreDataModLog.Where(l => l.key_value == order.id && l.scene == CareRefundClosureService.Scene
            && l.table_name == "Order" && l.field_name == "closed").ToListAsync());
    }

    [Fact]
    public async Task WechatRefundCallbackRollsBackSuccessWhenCardRestorationFailsAndCanRetry()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            cares = new List<Care> { new() { equipment = "双板", valid = 1, use_card = true, card_id = 501 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.careTask.Add(new CareTask { care_id = order.cares[0].id, task_name = "发板" });
        f.Db.punchCard.Add(new PunchCard { id = 501, member_id = CoachFixture.StudentA, biz_type = "养护", card_name = "单项次卡", total = 5, punches = 0 });
        f.Db.punchCardUsed.Add(new PunchCardUsed { card_id = 501, order_id = order.id, biz_type = "养护", biz_id = order.cares[0].id, valid = true, punch_count = 1 });
        var payment = new OrderPayment { order_id = order.id, pay_method = "微信支付", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        var refund = new OrderPaymentRefund { order_id = order.id, payment_id = payment.id, amount = 100, state = 0, refund_id = "pending" };
        f.Db.orderPaymentRefund.Add(refund); await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var tenpay = new TenpayController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => tenpay.ApplyRefundSuccess(refund, payment, "refund-transaction", true));
        Assert.Equal(0, (await db.orderPaymentRefund.AsNoTracking().SingleAsync(r => r.id == refund.id)).state);
        Assert.Equal(0, (await db.order.AsNoTracking().SingleAsync(o => o.id == order.id)).closed);
        await db.punchCard.Where(c => c.id == 501).ExecuteUpdateAsync(s => s.SetProperty(c => c.punches, 1));
        await tenpay.ApplyRefundSuccess(refund, payment, "refund-transaction", true);
        Assert.Equal(1, (await db.orderPaymentRefund.AsNoTracking().SingleAsync(r => r.id == refund.id)).state);
        Assert.Equal(1, (await db.order.AsNoTracking().SingleAsync(o => o.id == order.id)).closed);
    }

    [Fact]
    public async Task CompletedCardRefundBatchClosesEligibleCareOrderInSameTransaction()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            cares = new List<Care> { new() { equipment = "双板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        f.Db.careTask.AddRange(new CareTask { care_id = order.cares[0].id, task_name = "安全检查" },
            new CareTask { care_id = order.cares[0].id, task_name = "发板" });
        f.Db.punchCard.Add(new PunchCard { id = 501, member_id = CoachFixture.StudentA, biz_type = "养护",
            card_name = "次卡", total = 5, punches = 0, refund_pending = true });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 100 };
        var batch = new CardOrderRefundBatch { order_id = order.id, amount = 100, status = "processing" };
        f.Db.orderPayment.Add(payment); f.Db.cardOrderRefundBatch.Add(batch); await f.Db.SaveChangesAsync();
        f.Db.cardOrderRefundCard.Add(new CardOrderRefundCard { batch_id = batch.id, card_id = 501 });
        f.Db.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = order.id, payment_id = payment.id,
            amount = 100, state = 1, card_refund_batch_id = batch.id, card_refund_state = "success" });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        await new CardOrderRefundService(db).ReconcileAsync(batch.id);
        await using var read = f.NewContext();
        Assert.Equal("succeeded", (await read.cardOrderRefundBatch.SingleAsync(b => b.id == batch.id)).status);
        Assert.True((await read.punchCard.SingleAsync(c => c.id == 501)).is_refund);
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.Equal("发板", (await read.careTask.SingleAsync(t => t.care_id == order.cares[0].id && t.valid == 1)).task_name);
    }

    [Fact]
    public async Task PurchasedCardUsedOnlyForUnworkedEquipmentCanBeRefundedAndTasksAreFrozenWhilePending()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1, total_amount = 100,
            order_source = CareCardSaleService.SingleOrderSource, source_order_no = "0", member_id = CoachFixture.StudentA,
            cares = new List<Care> { new() { equipment = "双板", valid = 1, use_card = true, card_id = 501,
                veri_code = "1234", veri_code_time = DateTime.Now } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        order.source_order_no = order.id.ToString();
        var sale = new Retail { order_id = order.id, valid = 1 };
        f.Db.retail.Add(sale); await f.Db.SaveChangesAsync();
        f.Db.punchCard.Add(new PunchCard { id = 501, member_id = CoachFixture.StudentA, source_retail_id = sale.id,
            biz_type = "养护", card_name = "次卡", total = 5, punches = 1 });
        sale.punch_card_id = 501;
        f.Db.punchCardUsed.Add(new PunchCardUsed { order_id = order.id, card_id = 501, biz_type = "养护",
            biz_id = order.cares[0].id, punch_count = 1, valid = true });
        var edge = new CareTask { care_id = order.cares[0].id, task_name = "修刃" };
        f.Db.careTask.AddRange(new CareTask { care_id = order.cares[0].id, task_name = "安全检查", status = "已完成" }, edge,
            new CareTask { care_id = order.cares[0].id, task_name = "发板" });
        var payment = new OrderPayment { order_id = order.id, pay_method = "现金", status = "支付成功", valid = 1, amount = 100 };
        f.Db.orderPayment.Add(payment); await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var refundService = new CardOrderRefundService(db);
        var prepared = await refundService.PrepareAsync(order.id, 10, "退款", new() { new() { payment_id = payment.id, amount = 100 } });
        int batchId = Assert.IsType<int>(prepared.BatchId);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var started = await new CareController(db, f.Config, http).SetTaskStatus(edge.id, "已开始", "修刃", "session-7");
        var result = (ApiResult<Care?>)((OkObjectResult)started.Result!).Value!;
        Assert.NotEqual(0, result.code);
        Assert.Contains("退款处理中", result.message);
        var verified = await new CareController(db, f.Config, http).VeriCareFinishCode(order.cares[0].id, "1234", "session-7");
        var verifiedResult = (ApiResult<Care?>)((OkObjectResult)verified.Result!).Value!;
        Assert.NotEqual(0, verifiedResult.code);
        Assert.Contains("退款处理中", verifiedResult.message);
        Assert.Equal("succeeded", await refundService.SubmitPreparedAsync(batchId, f.Config, http));
        await using var read = f.NewContext();
        var card = await read.punchCard.SingleAsync(c => c.id == 501);
        Assert.True(card.is_refund);
        Assert.Equal(0, card.punches);
        Assert.False((await read.punchCardUsed.SingleAsync(u => u.card_id == 501)).valid);
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == order.id)).closed);
        Assert.Equal("发板", (await read.careTask.SingleAsync(t => t.care_id == order.cares[0].id && t.valid == 1)).task_name);
    }

    [Fact]
    public async Task PendingCardRefundDoesNotBlockAlreadyStartedCareWork()
    {
        await using var f = await CoachFixture.Create();
        var order = new Order { type = "养护", shop = "万龙服务中心", valid = 1, dealed = 1,
            cares = new List<Care> { new() { equipment = "双板", valid = 1 } } };
        f.Db.order.Add(order); await f.Db.SaveChangesAsync();
        var edge = new CareTask { care_id = order.cares[0].id, task_name = "修刃", status = "已开始", start_time = DateTime.Now };
        f.Db.careTask.Add(edge);
        f.Db.cardOrderRefundBatch.Add(new CardOrderRefundBatch { order_id = order.id, status = "processing", amount = 100 });
        await f.Db.SaveChangesAsync();
        await using var db = f.NewContext();
        var ctl = new CareController(db, f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var response = await ctl.SetTaskStatus(edge.id, "已完成", "修刃", "session-7");
        Assert.Equal(0, ((ApiResult<Care?>)((OkObjectResult)response.Result!).Value!).code);
        Assert.Equal("已完成", (await db.careTask.AsNoTracking().SingleAsync(t => t.id == edge.id)).status);
    }
}
