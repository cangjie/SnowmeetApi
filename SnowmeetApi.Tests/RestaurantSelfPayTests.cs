using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Controllers.Order;
namespace SnowmeetApi.Tests;
public class RestaurantSelfPayTests
{
    private static RestaurantSelfPayController C(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    private static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    private static System.Text.Json.JsonElement View(ApiResult<object?> result) => System.Text.Json.JsonSerializer.SerializeToElement(result.data);
    private static async Task MarkPaid(CoachFixture f, int orderId, int paymentId)
    {
        var db = f.NewContext();
        var payment = await db.orderPayment.AsTracking().SingleAsync(p => p.id == paymentId);
        payment.status = "支付成功"; payment.valid = 1; payment.paid_date = DateTime.Now;
        await db.SaveChangesAsync();
        await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).DealSuccessPaidOrder(orderId, paymentId);
    }
    [Fact]
    public async Task TablesChosenBeforeTheQrCodeAreAppliedWhenTheCustomerPays()
    {
        await using var f = await CoachFixture.Create();
        var created = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 88m, tables = new() {
            new() { tableNo = "散台" }, new() { tableNo = " A12 ", amount = 9m } } }, "session-1")));
        Assert.Equal(88m, created.GetProperty("billAmount").GetDecimal());
        Assert.Equal("waiting_scan", created.GetProperty("stage").GetString());
        Assert.True(created.GetProperty("tablesSelected").GetBoolean());
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        var scanned = View(R(await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3")));
        Assert.Equal("ready", scanned.GetProperty("stage").GetString());
        // 账单金额只给店员记录用：顾客看不到，也不影响他付多少
        Assert.Equal(System.Text.Json.JsonValueKind.Null, scanned.GetProperty("billAmount").ValueKind);
        // 店员端此后什么都不点：顾客提交金额时桌号就记进订单
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 66.5m }, "session-3")).code);
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        var lines = await f.NewContext().restaurantOrder.Where(x => x.order_id == s.order_id).OrderByDescending(x => x.is_original).ToListAsync();
        Assert.Equal(new[] { "散台", "A12" }, lines.Select(x => x.table_no).ToArray());
        Assert.Equal(new decimal?[] { 66.5m, 0m }, lines.Select(x => (decimal?)x.amount).ToArray());
        await MarkPaid(f, s.order_id!.Value, s.payment_id!.Value);
        var done = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.True(done.GetProperty("paymentSucceeded").GetBoolean());
        Assert.True(done.GetProperty("tablesApplied").GetBoolean());
        Assert.True(done.GetProperty("orderReady").GetBoolean());
        Assert.Equal(88m, done.GetProperty("billAmount").GetDecimal());
        Assert.Equal(66.5, (await f.NewContext().order.SingleAsync(o => o.id == s.order_id)).total_amount, 2);
        Assert.Equal(66.5, (await f.NewContext().orderPayment.SingleAsync(x => x.id == s.payment_id)).amount, 2);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("-1")]
    [InlineData("1.234")]
    [InlineData("10000000.01")]
    public async Task ChoosingTablesBeforeTheQrCodeNeedsAValidBillAmount(string? text)
    {
        await using var f = await CoachFixture.Create();
        var result = R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first",
            billAmount = text == null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
            tables = new() { new() { tableNo = "厅1" } } }, "session-1"));
        Assert.Equal(1, result.code);
        Assert.Equal("请填写正确的美团账单金额", result.message);
        Assert.Equal(0, await f.NewContext().restaurantSelfPaySession.CountAsync());
    }
    [Fact]
    public async Task CreatingAQrCodeRejectsBadTablesAndKeepsTheOldRequestWorking()
    {
        await using var f = await CoachFixture.Create();
        Assert.Equal(1, R(await C(f).Create(new() { flowVersion = 2, tables = new() }, "session-1")).code);
        Assert.Equal(1, R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", tables = new() {
            new() { tableNo = "厅1" }, new() { tableNo = "厅1" } } }, "session-1")).code);
        Assert.Equal(1, R(await C(f).Create(new() { flowVersion = 2, tables = new() {
            new() { tableNo = "厅1" }, new() { tableNo = "厅2" } } }, "session-1")).code);
        Assert.Equal(1, R(await C(f).Create(new() { flowVersion = 2, allocationMode = "x", tables = new() { new() { tableNo = "厅1" } } }, "session-1")).code);
        Assert.Equal(0, await f.NewContext().restaurantSelfPaySession.CountAsync());
        var old = View(R(await C(f).Create(new() { flowVersion = 2 }, "session-1")));
        Assert.False(old.GetProperty("tablesSelected").GetBoolean());
        Assert.Null((await f.NewContext().restaurantSelfPaySession.SingleAsync()).bill_amount);
    }
    [Fact]
    public async Task SharedQrCodeLastsADayAndTheCustomerCanPayLateWithoutTheStaffPage()
    {
        await using var f = await CoachFixture.Create();
        async Task<(int id, string code)> New()
        {
            var v = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 88m, tables = new() { new() { tableNo = "外送" } } }, "session-1")));
            return (v.GetProperty("id").GetInt32(), v.GetProperty("code").GetString()!);
        }
        // 相当于时间过去了这么久
        async Task Pass(int id, TimeSpan t)
        {
            var db = f.NewContext();
            var s = await db.restaurantSelfPaySession.AsTracking().SingleAsync(x => x.id == id);
            s.expire_date -= t; s.create_date -= t; s.scan_date -= t;
            await db.SaveChangesAsync();
        }
        var plain = await New();
        await Pass(plain.id, TimeSpan.FromMinutes(3));
        Assert.Contains("已失效", R(await C(f).Scan(new() { code = plain.code, flowVersion = 2 }, "session-3")).message);
        Assert.Contains("已失效", R(await C(f).Share(new() { id = plain.id }, "session-1")).message);

        var shared = await New();
        Assert.Equal("没有权限", R(await C(f).Share(new() { id = shared.id }, "session-3")).message);
        Assert.Equal("waiting_scan", View(R(await C(f).Share(new() { id = shared.id }, "session-1"))).GetProperty("stage").GetString());
        await Pass(shared.id, TimeSpan.FromHours(10));
        Assert.Equal(0, R(await C(f).Scan(new() { code = shared.code, flowVersion = 2 }, "session-3")).code);
        // 打开后隔了 3 小时才付（没分享的码扫码后 60 分钟失效）
        await Pass(shared.id, TimeSpan.FromHours(3));
        Assert.Equal(0, R(await C(f).Submit(new() { code = shared.code, totalAmount = 88m }, "session-3")).code);
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync(x => x.id == shared.id);
        Assert.Equal("外送", (await f.NewContext().restaurantOrder.SingleAsync(x => x.order_id == s.order_id)).table_no);

        var late = await New();
        await C(f).Share(new() { id = late.id }, "session-1");
        await Pass(late.id, TimeSpan.FromHours(25));
        Assert.Contains("已失效", R(await C(f).Scan(new() { code = late.code, flowVersion = 2 }, "session-3")).message);
    }
    [Fact]
    public async Task TablesChosenBeforeTheQrCodeStillWorkForAZeroBillAndTheTestFlag()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 0m, tables = new() { new() { tableNo = "散台" } } }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        var flagged = View(R(await C(f).SetTestOrder(new() { id = s.id, isTest = true }, "session-1")));
        Assert.Equal("散台", flagged.GetProperty("tables")[0].GetProperty("tableNo").GetString());
        var free = View(R(await C(f).Free(new() { id = s.id }, "session-1")));
        Assert.True(free.GetProperty("tablesApplied").GetBoolean());
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(o => o.id == s.order_id)).is_test);
        Assert.Equal("散台", (await f.NewContext().restaurantOrder.SingleAsync(x => x.order_id == s.order_id)).table_no);
        Assert.Equal(0m, s.bill_amount);
    }
    [Theory]
    [InlineData(28)]
    [InlineData(31)]
    [InlineData(34)]
    public async Task DesignatedStaffDefaultToTestButCanOptOutBeforeCustomerSubmits(int staffId)
    {
        await using var f = await CoachFixture.Create();
        f.Db.staff.Add(new Staff { id = staffId, name = "测试店员", title_level = 300, valid = 1 });
        (await f.Db.staffSocialAccount.AsTracking().SingleAsync(x => x.staff_id == 9)).staff_id = staffId;
        await f.Db.SaveChangesAsync();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        var initial = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.True(initial.GetProperty("isTest").GetBoolean()); Assert.False(initial.GetProperty("testLocked").GetBoolean());
        Assert.Equal(0, R(await C(f).SetTestOrder(new() { id = s.id, isTest = false }, "session-1")).code);
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, allocationMode = "first", tables = new() {
            new() { tableNo = "厅1" }, new() { tableNo = "厅2", amount = 0m } } };
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        Assert.False(View(R(await C(f).StaffStatus(s.id, "session-1"))).GetProperty("isTest").GetBoolean());
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 50m }, "session-3")).code);
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(0, (await f.NewContext().order.SingleAsync(x => x.id == s.order_id)).is_test);
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
    }
    [Fact]
    public async Task DesignatedStaffCanUncheckAfterOrderIsCreatedAndToggleBack()
    {
        await using var f = await CoachFixture.Create();
        f.Db.staff.Add(new Staff { id = 28, name = "测试店员", title_level = 300, valid = 1 });
        (await f.Db.staffSocialAccount.AsTracking().SingleAsync(x => x.staff_id == 9)).staff_id = 28;
        await f.Db.SaveChangesAsync();
        await C(f).Create(new() { flowVersion = 2 }, "session-1"); var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 20m }, "session-3")).code);
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(x => x.id == s.order_id)).is_test);
        await MarkPaid(f, s.order_id!.Value, s.payment_id!.Value);
        Assert.Equal(0, R(await C(f).SetTestOrder(new() { id = s.id, isTest = false }, "session-1")).code);
        Assert.Equal(0, (await f.NewContext().order.SingleAsync(x => x.id == s.order_id)).is_test);
        Assert.Equal(0, R(await C(f).SetTestOrder(new() { id = s.id, isTest = true }, "session-1")).code);
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(x => x.id == s.order_id)).is_test);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestFlagIsSavedBeforeOrAfterCustomerPays(bool markBeforePayment)
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        var flag = new RestaurantSelfPayController.TestBody { id = s.id, isTest = true };
        Assert.Equal(1, R(await C(f).SetTestOrder(flag, "session-3")).code);
        if (markBeforePayment)
        {
            var result = View(R(await C(f).SetTestOrder(flag, "session-1")));
            Assert.True(result.GetProperty("isTest").GetBoolean());
            Assert.False(result.GetProperty("tablesSelected").GetBoolean());
        }
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 12m }, "session-3")).code);
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        if (!markBeforePayment)
        {
            await MarkPaid(f, s.order_id!.Value, s.payment_id!.Value);
            Assert.Equal(0, R(await C(f).SetTestOrder(flag, "session-1")).code);
        }
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(o => o.id == s.order_id)).is_test);
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, allocationMode = "first", tables = new() {
            new() { tableNo = "厅1" }, new() { tableNo = "厅2", amount = 0m } } };
        var selected = View(R(await C(f).SelectTables(selection, "session-1")));
        Assert.True(selected.GetProperty("isTest").GetBoolean());
        Assert.True(selected.GetProperty("tablesApplied").GetBoolean());
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        flag.isTest = false;
        Assert.Equal(0, R(await C(f).SetTestOrder(flag, "session-1")).code);
        Assert.Equal(0, (await f.NewContext().order.SingleAsync(o => o.id == s.order_id)).is_test);
        Assert.False(View(R(await C(f).StaffStatus(s.id, "session-1"))).GetProperty("isTest").GetBoolean());
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
    }
    [Fact]
    public async Task ConcurrentTestFlagAndCustomerSubmissionLeaveOrderMarked()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        var mark = C(f).SetTestOrder(new() { id = s.id, isTest = true }, "session-1");
        var submit = C(f).Submit(new() { code = s.code, totalAmount = 12m }, "session-3");
        await Task.WhenAll(mark, submit);
        Assert.Equal(0, R(await mark).code); Assert.Equal(0, R(await submit).code);
        var read = f.NewContext();
        s = await read.restaurantSelfPaySession.SingleAsync();
        Assert.Equal(1, (await read.order.SingleAsync(o => o.id == s.order_id)).is_test);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultAllocationUsesFirstTableRegardlessOfWhoActsFirst(bool selectFirst)
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, allocationMode = "first", tables = new() {
            new() { tableNo = "厅1" }, new() { tableNo = "厅2", amount = 0m }, new() { tableNo = "包1", amount = 0m } } };
        var submit = new RestaurantSelfPayController.SubmitBody { code = s.code, totalAmount = 123.45m };
        if (selectFirst)
        {
            var before = View(R(await C(f).SelectTables(selection, "session-1")));
            Assert.Equal(System.Text.Json.JsonValueKind.Null, before.GetProperty("tables")[0].GetProperty("amount").ValueKind);
            Assert.Equal(0m, before.GetProperty("tables")[1].GetProperty("amount").GetDecimal());
            Assert.Equal(0, R(await C(f).Submit(submit, "session-3")).code);
        }
        else
        {
            Assert.Equal(0, R(await C(f).Submit(submit, "session-3")).code);
            Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        }
        var result = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.Equal("first", result.GetProperty("allocationMode").GetString());
        Assert.True(result.GetProperty("tablesApplied").GetBoolean());
        Assert.Equal(new[] { 123.45m, 0m, 0m }, result.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("amount").GetDecimal()).ToArray());
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        var read = f.NewContext();
        var lines = await read.restaurantOrder.Where(x => x.order_id == result.GetProperty("orderId").GetInt32() && !x.deleted).OrderBy(x => x.id).ToListAsync();
        Assert.Equal(new[] { 123.45m, 0m, 0m }, lines.Select(x => x.amount!.Value).ToArray());
        Assert.Single(await read.orderPayment.ToListAsync());
    }
    [Fact]
    public async Task MixedSelfPayVersionsAreRejectedBeforeClaimingTheQrCode()
    {
        await using var f = await CoachFixture.Create();
        Assert.Equal(0, R(await C(f).Create(new() { flowVersion = 2 }, "session-1")).code);
        var parallel = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.StartsWith("rs_v", parallel.code);
        var oldCustomer = R(await C(f).Scan(new() { code = parallel.code }, "session-3"));
        Assert.Equal(1, oldCustomer.code); Assert.Contains("版本不一致", oldCustomer.message);
        Assert.Null((await f.NewContext().restaurantSelfPaySession.SingleAsync()).open_id);
        Assert.Equal(0, R(await C(f).Scan(new() { code = parallel.code, flowVersion = 2 }, "session-3")).code);

        Assert.Equal(0, R(await C(f).Create(new(), "session-1")).code);
        var legacy = await f.NewContext().restaurantSelfPaySession.SingleAsync(x => x.id != parallel.id);
        Assert.False(legacy.code.StartsWith("rs_v"));
        var newCustomer = R(await C(f).Scan(new() { code = legacy.code, flowVersion = 2 }, "session-3"));
        Assert.Equal(1, newCustomer.code); Assert.Contains("版本不一致", newCustomer.message);
        Assert.Equal(0, R(await C(f).Scan(new() { code = legacy.code }, "session-3")).code);
    }
    [Fact]
    public async Task CustomerCanPayBeforeTablesAndStaffAllocatesAfterSuccess()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-new")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 100m }, "session-new")).code);
        var db = f.NewContext(); s = await db.restaurantSelfPaySession.SingleAsync();
        var placeholder = await db.restaurantOrder.SingleAsync(x => x.order_id == s.order_id);
        Assert.Equal("待确认桌号", placeholder.table_no);
        Assert.Equal(100m, placeholder.amount);
        await MarkPaid(f, s.order_id!.Value, s.payment_id!.Value);
        var beforeSelection = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.True(beforeSelection.GetProperty("paymentSucceeded").GetBoolean());
        Assert.False(beforeSelection.GetProperty("tablesApplied").GetBoolean());
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, tables = new() {
            new() { tableNo = "厅1", amount = 30m }, new() { tableNo = "卡2", amount = 70m } } };
        var confirmed = R(await C(f).SelectTables(selection, "session-1"));
        Assert.Equal(0, confirmed.code);
        var view = View(confirmed);
        Assert.True(view.GetProperty("paymentSucceeded").GetBoolean());
        Assert.True(view.GetProperty("orderReady").GetBoolean());
        Assert.True(view.GetProperty("tablesApplied").GetBoolean());
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        var read = f.NewContext();
        var lines = await read.restaurantOrder.Where(x => x.order_id == s.order_id).OrderByDescending(x => x.is_original).ToListAsync();
        Assert.Equal(2, lines.Count); Assert.Equal("厅1", lines[0].table_no); Assert.Equal(30m, lines[0].amount);
        Assert.Equal("卡2", lines[1].table_no); Assert.Equal(70m, lines[1].amount);
        Assert.Equal(100, (await read.order.SingleAsync(x => x.id == s.order_id)).total_amount);
        Assert.Single(await read.orderPayment.Where(x => x.order_id == s.order_id).ToListAsync());
        var displayed = await new RestaurantOrderAppendService(f.NewContext()).GetLinesAsync(s.order_id!.Value);
        Assert.Equal(new[] { "已支付", "已支付" }, displayed.Select(x => x.payment_state).ToArray());
        Assert.Equal(new[] { 30m, 70m }, displayed.Select(x => x.allocated_paid).ToArray());
        Assert.All(displayed, line => Assert.False(line.can_delete));
    }
    [Fact]
    public async Task StaffCanSelectBeforePaymentAndCorrectMismatchedAllocationWithoutBlockingCustomer()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new(), "session-1"); var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code }, "session-3");
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, tables = new() {
            new() { tableNo = "厅1", amount = 30m }, new() { tableNo = "厅2", amount = 50m } } };
        Assert.Equal(0, R(await C(f).SelectTables(selection, "session-1")).code);
        var submitted = R(await C(f).Submit(new() { code = s.code, totalAmount = 100m }, "session-3"));
        Assert.Equal(0, submitted.code);
        var view = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.False(view.GetProperty("tablesApplied").GetBoolean());
        Assert.Contains("不一致", view.GetProperty("allocationError").GetString());
        var state = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.NotNull(state.payment_id);
        selection.tables![1].amount = 70m;
        Assert.True(View(R(await C(f).SelectTables(selection, "session-1"))).GetProperty("tablesApplied").GetBoolean());
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 100m }, "session-3")).code);
        var edited = View(R(await C(f).Submit(new() { code = s.code, totalAmount = 99m }, "session-3")));
        var newPayId = edited.GetProperty("paymentId").GetInt32();
        Assert.NotEqual(state.payment_id!.Value, newPayId);
        Assert.Single(await f.NewContext().orderPayment.Where(p => p.valid == 1).ToListAsync());
        await MarkPaid(f, state.order_id!.Value, newPayId);
        view = View(R(await C(f).StaffStatus(s.id, "session-1")));
        Assert.True(view.GetProperty("paymentSucceeded").GetBoolean());
        Assert.True(view.GetProperty("orderReady").GetBoolean());
    }
    [Fact]
    public async Task SimultaneousSelectionAndSubmissionCreateOneOrderWithCorrectTables()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new(), "session-1"); var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code }, "session-3");
        var selection = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, tables = new() {
            new() { tableNo = "厅1", amount = 40m }, new() { tableNo = "厅2", amount = 60m } } };
        var submit = C(f).Submit(new() { code = s.code, totalAmount = 100m }, "session-3");
        var select = C(f).SelectTables(selection, "session-1");
        await Task.WhenAll(submit, select);
        Assert.Equal(0, R(await submit).code); Assert.Equal(0, R(await select).code);
        var read = f.NewContext();
        s = await read.restaurantSelfPaySession.SingleAsync();
        Assert.Equal(2, await read.restaurantOrder.CountAsync(x => x.order_id == s.order_id));
        Assert.Equal(1, await read.orderPayment.CountAsync(x => x.order_id == s.order_id));
        Assert.True(View(R(await C(f).StaffStatus(s.id, "session-1"))).GetProperty("tablesApplied").GetBoolean());
        selection.tables![0].tableNo = "厅3";
        Assert.Equal(1, R(await C(f).SelectTables(selection, "session-1")).code);
    }
    [Fact]
    public async Task SingleTableWithoutAmountUsesCustomerTotal()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new(), "session-1"); var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code }, "session-3");
        Assert.Equal(0, R(await C(f).SelectTables(new() { id = s.id, independent = true, tables = new() { new() { tableNo = "包1" } } }, "session-1")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 38.5m }, "session-3")).code);
        var line = await f.NewContext().restaurantOrder.SingleAsync();
        Assert.Equal("包1", line.table_no); Assert.Equal(38.5m, line.amount);
    }
    [Fact]
    public async Task NewCustomerCanSkipPhoneAndPayMultipleTablesOnce()
    {
        await using var f = await CoachFixture.Create();
        Assert.Equal(0, R(await C(f).Create(new(), "session-1")).code);
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code }, "session-new")).code);
        // 还没人提交：转发给别人也能打开，谁提交算谁付（用户 2026-12-27 定）
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code }, "session-3")).code);
        Assert.Equal(0, R(await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅1", amount = 12 }, new() { tableNo = "卡2" } } }, "session-1")).code);
        var body = new RestaurantSelfPayController.SubmitBody { code = s.code, amounts = new() { 12.5m, 20m } };
        Assert.Equal(0, R(await C(f).Submit(body, "session-new")).code);
        Assert.Equal(0, R(await C(f).Submit(body, "session-new")).code);
        var db = f.NewContext(); s = await db.restaurantSelfPaySession.SingleAsync();
        var order = await db.order.SingleAsync(o => o.id == s.order_id);
        Assert.NotNull(order.member_id); Assert.Equal(s.member_id, order.member_id);
        var member = await db.memberSocialAccount.Where(x => x.member_id == order.member_id).ToListAsync();
        Assert.Contains(member, x => x.type == "wechat_mini_openid" && x.num == "mini-new");
        Assert.DoesNotContain(member, x => x.type == "cell" && x.valid == 1);
        var lines = await db.restaurantOrder.Where(x => x.order_id == order.id).OrderBy(x => x.id).ToListAsync();
        Assert.Equal(2, lines.Count); Assert.Equal(12.5m, lines[0].amount); Assert.Equal(20m, lines[1].amount);
        var payment = Assert.Single(await db.orderPayment.Where(x => x.order_id == order.id).ToListAsync());
        Assert.Equal(32.5, payment.amount); Assert.Equal(15, payment.mch_id); Assert.Equal(order.member_id, payment.member_id);
        var ownerAccess = await RestaurantSelfPayAccess.Check(f.NewContext(), payment.id, "session-new");
        Assert.True(ownerAccess.allowed);
        Assert.False(ownerAccess.isProxy);
        var replacement = new OrderPayment { order_id = order.id, amount = payment.amount, pay_method = "微信支付",
            status = "待支付", valid = 1, create_date = DateTime.Now };
        db.orderPayment.Add(replacement); await db.SaveChangesAsync();
        var proxyAccess = await RestaurantSelfPayAccess.Check(f.NewContext(), replacement.id, "session-3");
        Assert.True(proxyAccess.allowed);
        Assert.True(proxyAccess.isProxy);
        var identity = new PaymentIdentityController(f.NewContext(), f.Config);
        var checkedProxy = await identity.CheckPayerIdentity(replacement.id, "wechat", "mini-new", "session-3");
        Assert.Equal(0, ((ApiResult<PaymentIdentityController.CheckPayerIdentityResult>)((OkObjectResult)checkedProxy.Result!).Value!).code);
        body.amounts = new() { 1m, 20m }; Assert.Equal(1, R(await C(f).Submit(body, "session-new")).code);
        Assert.Equal(1, R(await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅3" } } }, "session-1")).code);
    }
    [Fact]
    public async Task ExistingOpenIdUsesExistingMemberAndOnlyStaffCanSelect()
    {
        await using var f = await CoachFixture.Create(); await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync(); await C(f).Scan(new() { code = s.code }, "session-3");
        var tables = new RestaurantSelfPayController.TablesBody { id = s.id, tables = new() { new() { tableNo = "包1" } } };
        Assert.Equal(1, R(await C(f).SelectTables(tables, "session-3")).code);
        Assert.Equal(0, R(await C(f).SelectTables(tables, "session-7")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 8m } }, "session-3")).code);
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync()).member_id);
    }
    [Fact]
    public async Task VerifiedPhoneFindsExistingMemberBeforeCreatingOrder()
    {
        await using var f = await CoachFixture.Create();
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var iv = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var sessionKey = Convert.ToBase64String(key);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"phoneNumber\":\"13800001003\"}");
        using var aes = System.Security.Cryptography.Aes.Create(); aes.Key = key; aes.IV = iv;
        var cipher = Convert.ToBase64String(aes.CreateEncryptor().TransformFinalBlock(bytes, 0, bytes.Length));
        f.Db.miniSession.Add(new MiniSession { session_key = sessionKey, session_type = "wechat_mini_openid", wechat_openid = "mini-phone-new", valid = 1, expire_date = DateTime.Now.AddHours(1) });
        await f.Db.SaveChangesAsync();
        await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        await C(f).Scan(new() { code = s.code }, sessionKey);
        Assert.Equal(0, R(await C(f).VerifyPhone(new() { code = s.code, encData = cipher, iv = Convert.ToBase64String(iv) }, sessionKey)).code);
        await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "包1" } } }, "session-1");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 5m } }, sessionKey)).code);
        var db = f.NewContext();
        Assert.Equal(CoachFixture.StudentA, (await db.order.SingleAsync()).member_id);
        Assert.True(await db.memberSocialAccount.AnyAsync(x => x.member_id == CoachFixture.StudentA && x.num == "mini-phone-new" && x.valid == 1));
    }
    [Fact]
    public async Task SessionMemberResolvedByExistingLoginIsReusedWhenOpenIdHasNoBinding()
    {
        await using var f = await CoachFixture.Create();
        f.Db.miniSession.Add(new MiniSession { session_key = "session-union", session_type = "wechat_mini_openid", wechat_openid = "mini-union-only", member_id = CoachFixture.StudentA, valid = 1, expire_date = DateTime.Now.AddHours(1) });
        await f.Db.SaveChangesAsync();
        await C(f).Create(new(), "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        var scan = R(await C(f).Scan(new() { code = s.code }, "session-union"));
        Assert.True(System.Text.Json.JsonSerializer.SerializeToElement(scan.data).GetProperty("hasPhone").GetBoolean());
        await C(f).SelectTables(new() { id = s.id, tables = new() { new() { tableNo = "厅1" } } }, "session-1");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, amounts = new() { 9m } }, "session-union")).code);
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync()).member_id);
    }
    [Fact]
    public async Task ExistingRestaurantPaymentStillWorksWithoutSelfPayTable()
    {
        await using var f = await CoachFixture.Create();
        var order = await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest {
            requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 30, memberId = CoachFixture.StudentA
        }, 9);
        f.Db.orderPayment.Add(new OrderPayment { order_id = order.id, member_id = CoachFixture.StudentA,
            open_id = "mini-3", amount = 30, pay_method = "微信支付", status = "待支付", valid = 1 });
        await f.Db.SaveChangesAsync();
        var paymentId = await f.NewContext().orderPayment.Select(p => p.id).SingleAsync();
        await f.Db.Database.ExecuteSqlRawAsync("DROP TABLE restaurant_self_pay_session");
        var identity = await new PaymentIdentityController(f.NewContext(), f.Config)
            .CheckPayerIdentity(paymentId, "wechat", "mini-3", "session-3");
        var identityResult = (ApiResult<PaymentIdentityController.CheckPayerIdentityResult>)((OkObjectResult)identity.Result!).Value!;
        Assert.Equal(0, identityResult.code);
        Assert.Equal("direct", identityResult.data.status);
        var orderResult = await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            .GetOrderFromPaymentByCustomer(paymentId, "session-3");
        Assert.Equal(0, ((ApiResult<SnowmeetApi.Models.Order?>)((OkObjectResult)orderResult.Result!).Value!).code);
    }

    private static async Task<RestaurantSelfPaySession> Scanned(CoachFixture f, string customer = "session-3")
    {
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var s = await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code, flowVersion = 2 }, customer)).code);
        return s;
    }
    private static RestaurantSelfPayController.TablesBody Pick(int id, params string[] tables) => new() {
        id = id, independent = true, allocationMode = "first", tables = tables.Select(t => new RestaurantSelfPayController.TableInput { tableNo = t, amount = 0m }).ToList() };

    [Fact]
    public async Task StaffCanCloseAScannedBillAtZeroWithoutAPayment()
    {
        await using var f = await CoachFixture.Create();
        var s = await Scanned(f, "session-new");
        Assert.Equal("请先确认桌号", R(await C(f).Free(new() { id = s.id }, "session-1")).message);
        Assert.Equal(0, R(await C(f).SelectTables(Pick(s.id, "厅1", "卡2"), "session-1")).code);

        var result = R(await C(f).Free(new() { id = s.id }, "session-1"));
        Assert.Equal(0, result.code);
        var view = View(result);
        Assert.True(view.GetProperty("free").GetBoolean());
        Assert.True(view.GetProperty("orderReady").GetBoolean());
        Assert.True(view.GetProperty("tablesApplied").GetBoolean());
        Assert.False(view.GetProperty("paymentSucceeded").GetBoolean());
        Assert.Equal("free", view.GetProperty("stage").GetString());
        Assert.Equal(0, R(await C(f).Free(new() { id = s.id }, "session-1")).code); // 重复点不会多开单

        var db = f.NewContext();
        s = await db.restaurantSelfPaySession.SingleAsync();
        var order = await db.order.Include(o => o.discounts).Include(o => o.payments).SingleAsync();
        Assert.Equal(s.order_id, order.id);
        Assert.Null(s.payment_id);
        Assert.Empty(order.payments);
        Assert.Equal(0, order.total_amount);
        Assert.Equal(1, order.dealed);
        Assert.Equal(0, order.entertain);
        Assert.Equal("已下单", order.orderStatus);
        Assert.Equal("无需支付", order.payType);
        Assert.Equal(s.code, order.source_order_no);
        // 扫码顾客记到订单上，他名下的券才能核销
        Assert.NotNull(order.member_id);
        Assert.Contains(await db.memberSocialAccount.Where(x => x.member_id == order.member_id).ToListAsync(),
            x => x.type == "wechat_mini_openid" && x.num == "mini-new");
        var lines = await db.restaurantOrder.OrderBy(x => x.id).ToListAsync();
        Assert.Equal(new[] { "厅1", "卡2" }, lines.Select(x => x.table_no).ToArray());
        Assert.All(lines, x => Assert.Equal(0m, x.amount));

        var customer = View(R(await C(f).CustomerStatus(s.code, "session-new")));
        Assert.True(customer.GetProperty("free").GetBoolean());
        var pay = R(await C(f).Submit(new() { code = s.code, totalAmount = 20m }, "session-new"));
        Assert.Equal("订单金额已确认，请联系店员处理", pay.message);
        Assert.Empty(await f.NewContext().orderPayment.ToListAsync());
    }

    [Fact]
    public async Task ZeroIsOnlyForStaffAndCustomerStillCannotTypeIt()
    {
        await using var f = await CoachFixture.Create();
        var s = await Scanned(f);
        Assert.Equal(0, R(await C(f).SelectTables(Pick(s.id, "厅1"), "session-1")).code);
        Assert.Equal("没有权限", R(await C(f).Free(new() { id = s.id }, "session-3")).message);
        Assert.Equal("请输入正确的付款金额", R(await C(f).Submit(new() { code = s.code, totalAmount = 0m }, "session-3")).message);
        Assert.Empty(await f.NewContext().order.ToListAsync());
        Assert.False(View(R(await C(f).StaffStatus(s.id, "session-1"))).GetProperty("free").GetBoolean());
    }

    [Fact]
    public async Task ZeroNeedsAScannedCustomerAndAllTablesAtZero()
    {
        await using var f = await CoachFixture.Create();
        await C(f).Create(new() { flowVersion = 2 }, "session-1");
        var waiting = await f.NewContext().restaurantSelfPaySession.SingleAsync();
        Assert.StartsWith("请顾客先扫码", R(await C(f).Free(new() { id = waiting.id }, "session-1")).message);

        var s = await Scanned(f);
        var manual = new RestaurantSelfPayController.TablesBody { id = s.id, independent = true, allocationMode = "manual",
            tables = new() { new() { tableNo = "厅1", amount = 30m }, new() { tableNo = "厅2", amount = 0m } } };
        Assert.Equal(0, R(await C(f).SelectTables(manual, "session-1")).code);
        Assert.Equal("0 元单的各桌金额须为 0", R(await C(f).Free(new() { id = s.id }, "session-1")).message);
        Assert.Empty(await f.NewContext().order.ToListAsync());
    }

    [Fact]
    public async Task ZeroIsRefusedOnceTheCustomerSubmittedAnAmount()
    {
        await using var f = await CoachFixture.Create();
        var s = await Scanned(f);
        Assert.Equal(0, R(await C(f).SelectTables(Pick(s.id, "厅1"), "session-1")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 30m }, "session-3")).code);
        Assert.Equal("顾客已提交付款金额，不能改为 0 元", R(await C(f).Free(new() { id = s.id }, "session-1")).message);
        var order = Assert.Single(await f.NewContext().order.ToListAsync());
        Assert.Equal(30, order.total_amount);
    }

    [Fact]
    public async Task ZeroBillFollowsTheTestFlagAndItsVoucherCanBeRedeemed()
    {
        await using var f = await CoachFixture.Create();
        var s = await Scanned(f);
        Assert.Equal(0, R(await C(f).SetTestOrder(new() { id = s.id, isTest = true }, "session-1")).code);
        Assert.Equal(0, R(await C(f).SelectTables(Pick(s.id, "厅1"), "session-1")).code);
        Assert.Equal(0, R(await C(f).Free(new() { id = s.id }, "session-1")).code);
        var order = await f.NewContext().order.SingleAsync();
        Assert.Equal(1, order.is_test);
        Assert.Equal(CoachFixture.StudentA, order.member_id);
        f.Db.ticket.Add(new Ticket { code = "100000001", name = "多呆一会儿吧餐券", template_id = 24, member_id = CoachFixture.StudentA,
            open_id = "mini-3", valid = 1, is_active = 1, create_date = DateTime.Now, expire_date = DateTime.Today.AddDays(3) });
        await f.Db.SaveChangesAsync();
        var state = await new RestaurantVoucherService(f.NewContext()).GetStateAsync(order.id);
        Assert.True(state.canRedeem);
        Assert.Single(state.memberVouchers);
    }

    [Fact]
    public async Task AlipayQrCreationAndMatchedMemberSkipsPhoneAndPaysDirectly()
    {
        await using var f = await CoachFixture.Create();
        f.Db.memberSocialAccount.Add(new MemberSocialAccount { member_id = CoachFixture.StudentA, type = "alipay_payerid", num = "ali-open-3", valid = 1 });
        f.Db.miniSession.Add(new MiniSession { session_key = "ali-sess-3", session_type = "alipay_payerid", member_id = null,
            alipay_openid = "ali-open-3", alipay_payerid = "20880003", valid = 1, expire_date = DateTime.Now.AddHours(2) });
        await f.Db.SaveChangesAsync();

        var created = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 50m, payChannel = "alipay",
            tables = new() { new() { tableNo = "厅2" } } }, "session-1")));
        var code = created.GetProperty("code").GetString()!;
        Assert.StartsWith("rs_a", code);
        Assert.Equal("alipay", created.GetProperty("payChannel").GetString());
        Assert.Contains("alipays://platformapi/startapp?appId=2021006157624571&page=", created.GetProperty("qrText").GetString());
        Assert.Contains(Uri.EscapeDataString("pages/restaurant_self_pay/index?code=" + code), created.GetProperty("qrText").GetString());

        var scanned = View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "ali-sess-3")));
        Assert.True(scanned.GetProperty("hasMember").GetBoolean());

        var submitted = View(R(await C(f).Submit(new() { code = code, totalAmount = 50m }, "ali-sess-3")));
        var orderId = submitted.GetProperty("orderId").GetInt32();
        var paymentId = submitted.GetProperty("paymentId").GetInt32();
        var order = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId);
        Assert.Equal(CoachFixture.StudentA, order.member_id);
        Assert.Equal(CoachFixture.StudentA, payment.member_id);
        Assert.Equal("支付宝", payment.pay_method);
        Assert.Equal("ali-open-3", payment.ali_buyer_id);

        Assert.True((await RestaurantSelfPayAccess.Check(f.NewContext(), paymentId, "ali-sess-3")).allowed);
        Assert.False((await RestaurantSelfPayAccess.Check(f.NewContext(), paymentId, "session-3")).allowed);
    }

    [Fact]
    public async Task CustomerCanEditAmountBeforePayingOnBothWeChatAndAlipayAndRejectedAfterPaid()
    {
        await using var f = await CoachFixture.Create();

        // 1) 微信：先提交 25.5，未支付前改为 36.8 → 旧 payment 作废、新建 payment、订单及明细更新
        var wxCreated = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 50m,
            tables = new() { new() { tableNo = "厅1" }, new() { tableNo = "厅2", amount = 0m } } }, "session-1")));
        var wxCode = wxCreated.GetProperty("code").GetString()!;
        await C(f).Scan(new() { code = wxCode, flowVersion = 2 }, "session-3");
        var wxFirst = View(R(await C(f).Submit(new() { code = wxCode, totalAmount = 25.5m }, "session-3")));
        var wxPay1 = wxFirst.GetProperty("paymentId").GetInt32();
        var wxOrderId = wxFirst.GetProperty("orderId").GetInt32();

        var wxEdited = View(R(await C(f).Submit(new() { code = wxCode, totalAmount = 36.8m }, "session-3")));
        var wxPay2 = wxEdited.GetProperty("paymentId").GetInt32();
        Assert.NotEqual(wxPay1, wxPay2);
        Assert.Equal(36.8m, wxEdited.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(0, (await f.NewContext().orderPayment.SingleAsync(p => p.id == wxPay1)).valid);
        var wxNewPay = await f.NewContext().orderPayment.SingleAsync(p => p.id == wxPay2);
        Assert.Equal(1, wxNewPay.valid);
        Assert.Equal(36.8, wxNewPay.amount, 2);
        var wxOrder = await f.NewContext().order.SingleAsync(o => o.id == wxOrderId);
        Assert.Equal(36.8, wxOrder.total_amount, 2);
        Assert.Equal(36.8, wxOrder.paying_amount!.Value, 2);
        var wxLines = await f.NewContext().restaurantOrder.Where(x => x.order_id == wxOrderId).OrderByDescending(x => x.is_original).ToListAsync();
        Assert.Equal(new decimal?[] { 36.8m, 0m }, wxLines.Select(x => x.amount).ToArray());

        // 支付成功后禁止再修改金额
        await MarkPaid(f, wxOrderId, wxPay2);
        var afterPaid = R(await C(f).Submit(new() { code = wxCode, totalAmount = 40m }, "session-3"));
        Assert.Equal(1, afterPaid.code);

        // 2) 支付宝：散客先提交 12，未支付前改为 18.5 → 旧 payment 作废、新建支付宝 payment、散客 member_id 仍为 null
        f.Db.miniSession.Add(new MiniSession { session_key = "ali-sess-edit", session_type = "alipay_payerid", member_id = null,
            alipay_openid = "ali-open-edit", alipay_payerid = "20887777", valid = 1, expire_date = DateTime.Now.AddHours(2) });
        await f.Db.SaveChangesAsync();
        var aliCode = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 20m, payChannel = "alipay",
            tables = new() { new() { tableNo = "散台" } } }, "session-1"))).GetProperty("code").GetString()!;
        await C(f).Scan(new() { code = aliCode, flowVersion = 2 }, "ali-sess-edit");
        var aliFirst = View(R(await C(f).Submit(new() { code = aliCode, totalAmount = 12m }, "ali-sess-edit")));
        var aliPay1 = aliFirst.GetProperty("paymentId").GetInt32();
        var aliEdited = View(R(await C(f).Submit(new() { code = aliCode, totalAmount = 18.5m }, "ali-sess-edit")));
        var aliPay2 = aliEdited.GetProperty("paymentId").GetInt32();
        Assert.NotEqual(aliPay1, aliPay2);
        Assert.Equal(0, (await f.NewContext().orderPayment.SingleAsync(p => p.id == aliPay1)).valid);
        var aliNewPay = await f.NewContext().orderPayment.SingleAsync(p => p.id == aliPay2);
        Assert.Equal("支付宝", aliNewPay.pay_method);
        Assert.Equal(18.5, aliNewPay.amount, 2);
        Assert.Null(aliNewPay.member_id);
    }

    [Fact]
    public async Task AlipayUnmatchedGuestSkipsPhoneAndCreatesGuestOrder()
    {
        await using var f = await CoachFixture.Create();
        f.Db.miniSession.Add(new MiniSession { session_key = "ali-sess-guest", session_type = "alipay_payerid", member_id = null,
            alipay_openid = "ali-open-guest", alipay_payerid = "20889999", valid = 1, expire_date = DateTime.Now.AddHours(2) });
        await f.Db.SaveChangesAsync();
        int membersBefore = await f.NewContext().member.CountAsync();

        var created = View(R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 20m, payChannel = "alipay",
            tables = new() { new() { tableNo = "散台" } } }, "session-1")));
        var code = created.GetProperty("code").GetString()!;

        var scanned = View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "ali-sess-guest")));
        Assert.False(scanned.GetProperty("hasMember").GetBoolean());

        var submitted = View(R(await C(f).Submit(new() { code = code, totalAmount = 20m }, "ali-sess-guest")));
        var orderId = submitted.GetProperty("orderId").GetInt32();
        var paymentId = submitted.GetProperty("paymentId").GetInt32();
        var order = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId);
        Assert.Null(order.member_id);
        Assert.Null(payment.member_id);
        Assert.Equal(membersBefore, await f.NewContext().member.CountAsync());
    }

    [Fact]
    public async Task AlipayUnmatchedCustomerAuthorizesPhoneMatchingExistingMemberOrCreatingNewMember()
    {
        await using var f = await CoachFixture.Create();
        f.Db.miniSession.Add(new MiniSession { session_key = "ali-sess-existing", session_type = "alipay_payerid", member_id = null,
            alipay_openid = "ali-open-ex", alipay_payerid = "20881111", valid = 1, expire_date = DateTime.Now.AddHours(2) });
        f.Db.miniSession.Add(new MiniSession { session_key = "ali-sess-brandnew", session_type = "alipay_payerid", member_id = null,
            alipay_openid = "ali-open-new", alipay_payerid = "20882222", valid = 1, expire_date = DateTime.Now.AddHours(2) });
        await f.Db.SaveChangesAsync();

        // 1) 手机号匹配已有会员 StudentB (13800001004)
        var c1 = C(f);
        c1.AlipayPhoneDecryptor = _ => "13800001004";
        var code1 = View(R(await c1.Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 30m, payChannel = "alipay",
            tables = new() { new() { tableNo = "厅1" } } }, "session-1"))).GetProperty("code").GetString()!;
        await c1.Scan(new() { code = code1, flowVersion = 2 }, "ali-sess-existing");
        var verified1 = View(R(await c1.VerifyPhone(new() { code = code1, encData = "enc" }, "ali-sess-existing")));
        Assert.True(verified1.GetProperty("hasMember").GetBoolean());
        var sub1 = View(R(await c1.Submit(new() { code = code1, totalAmount = 30m }, "ali-sess-existing")));
        var order1 = await f.NewContext().order.SingleAsync(o => o.id == sub1.GetProperty("orderId").GetInt32());
        Assert.Equal(CoachFixture.StudentB, order1.member_id);
        Assert.True(await f.NewContext().memberSocialAccount.AnyAsync(m => m.member_id == CoachFixture.StudentB && m.type == "alipay_payerid" && m.num == "ali-open-ex" && m.valid == 1));

        // 2) 手机号未匹配任何会员 → 建新会员 + cell + alipay_payerid
        var c2 = C(f);
        c2.AlipayPhoneDecryptor = _ => "13999990001";
        var code2 = View(R(await c2.Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 40m, payChannel = "alipay",
            tables = new() { new() { tableNo = "厅3" } } }, "session-1"))).GetProperty("code").GetString()!;
        await c2.Scan(new() { code = code2, flowVersion = 2 }, "ali-sess-brandnew");
        var verified2 = View(R(await c2.VerifyPhone(new() { code = code2, encData = "enc" }, "ali-sess-brandnew")));
        Assert.True(verified2.GetProperty("hasMember").GetBoolean());
        var sub2 = View(R(await c2.Submit(new() { code = code2, totalAmount = 40m }, "ali-sess-brandnew")));
        var order2 = await f.NewContext().order.SingleAsync(o => o.id == sub2.GetProperty("orderId").GetInt32());
        Assert.NotNull(order2.member_id);
        Assert.True(order2.member_id > CoachFixture.Clerk);
        Assert.True(await f.NewContext().memberSocialAccount.AnyAsync(m => m.member_id == order2.member_id && m.type == "cell" && m.num == "13999990001" && m.valid == 1));
        Assert.True(await f.NewContext().memberSocialAccount.AnyAsync(m => m.member_id == order2.member_id && m.type == "alipay_payerid" && m.num == "ali-open-new" && m.valid == 1));
    }
    // 2026-12-19：旧后端建的单没有美团关联，重新出码续用旧单时要补上，否则再选这桌不会提示“已关联”
    // 2026-12-31 散1：别的店员点同一桌，沿用了前一位出的码，手机上却一直提示「没有权限」，付完款也不跳转
    [Fact]
    public async Task AnotherStaffMemberCanWatchAndUseACodeIssuedByAColleague()
    {
        await using var f = await CoachFixture.Create();
        var body = new RestaurantSelfPayController.CreateBody { flowVersion = 2, allocationMode = "first", billAmount = 500m,
            meituanOrderNo = "SHARED" + Guid.NewGuid().ToString("N"), meituanReceivable = 500m, tables = new() { new() { tableNo = "散1" } } };
        var id = View(R(await C(f).Create(body, "session-1"))).GetProperty("id").GetInt32();
        Assert.Equal(id, View(R(await C(f).Create(body, "session-7"))).GetProperty("id").GetInt32());
        Assert.Equal("waiting_scan", View(R(await C(f).StaffStatus(id, "session-7"))).GetProperty("stage").GetString());
        Assert.Equal(0, R(await C(f).Share(new() { id = id }, "session-7")).code);
        Assert.Equal("没有权限", R(await C(f).StaffStatus(id, "session-3")).message); // 顾客不行
        Assert.Equal("收款码不存在，请重新生成", R(await C(f).StaffStatus(999999, "session-7")).message);

        var s = await f.NewContext().restaurantSelfPaySession.SingleAsync(x => x.id == id);
        await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3");
        Assert.Equal(0, R(await C(f).Submit(new() { code = s.code, totalAmount = 500m }, "session-3")).code);
        s = await f.NewContext().restaurantSelfPaySession.SingleAsync(x => x.id == id);
        await MarkPaid(f, s.order_id!.Value, s.payment_id!.Value);
        var seen = R(await C(f).StaffStatus(id, "session-7"));
        Assert.Equal(0, seen.code);
        Assert.Equal(View(R(await C(f).StaffStatus(id, "session-1"))).GetProperty("stage").GetString(), View(seen).GetProperty("stage").GetString());
        Assert.NotEqual("waiting_scan", View(seen).GetProperty("stage").GetString());
    }

    [Theory]
    [InlineData(28, 1, false)]
    [InlineData(28, 1, true)]
    [InlineData(9, 0, false)]
    public async Task ReissuingTheCodeLinksAnExistingOrderThatWasNeverLinked(int staffId, int isTest, bool amountChanged)
    {
        await using var f = await CoachFixture.Create();
        if (staffId != 9)
        {
            f.Db.staff.Add(new Staff { id = staffId, name = "测试店员", title_level = 300, valid = 1 });
            (await f.Db.staffSocialAccount.AsTracking().SingleAsync(x => x.staff_id == 9)).staff_id = staffId;
            await f.Db.SaveChangesAsync();
        }
        var mtNo = "RELINK" + Guid.NewGuid().ToString("N");
        RestaurantSelfPayController.CreateBody Body(decimal bill) => new() { flowVersion = 2, allocationMode = "first", billAmount = bill,
            meituanOrderNo = mtNo, meituanReceivable = 13m, tables = new() { new() { tableNo = "后门冷柜" } } };
        Assert.Equal(0, R(await C(f).Create(Body(13m), "session-1")).code);
        Assert.Empty(await f.NewContext().meituanOrderLink.ToListAsync());
        var order = await f.NewContext().order.SingleAsync(o => o.type == "餐饮");
        Assert.Equal(isTest, order.is_test);

        SnowmeetApi.Services.Fnb.MeituanUnpaidSnapshotCache.PutRange(new[] { new SnowmeetApi.Services.Fnb.MeituanOrderSyncService.SyncOrderItem {
            order_no = mtNo, meituan_order_id = "1", business_date = DateTime.Today.ToString("yyyy-MM-dd"), kind = "店内", status = 200,
            status_name = "待结账", raw_table_name = "【后门冷柜】", amount = 13m, receivable = 13m, content_hash = "h" } });
        for (var i = 0; i < 2; i++)
            Assert.Equal(0, R(await C(f).Create(Body(amountChanged ? 11m : 13m), "session-1")).code);

        Assert.Equal(1, await f.NewContext().order.CountAsync(o => o.type == "餐饮"));
        var link = await f.NewContext().meituanOrderLink.SingleAsync();
        Assert.Equal(order.id, link.order_id);
        Assert.Equal(mtNo, link.meituan_order_no);
        Assert.True(link.active);
    }
    private static RestaurantOrderController D(CoachFixture f) => new(f.NewContext());
    private static async Task<(int orderId, int lineId)> PreCreated(CoachFixture f, params SnowmeetApi.Services.Fnb.SelfPayDiscountItem[] discounts)
    {
        var bill = 100m - discounts.Sum(d => d.Amount);
        Assert.Equal(0, R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = bill, meituanOrderNo = "DISC" + Guid.NewGuid().ToString("N"),
            meituanReceivable = 100m, discounts = discounts.ToList(), tables = new() { new() { tableNo = "厅1" } } }, "session-1")).code);
        var line = await f.NewContext().restaurantOrder.SingleAsync();
        return (line.order_id, line.id);
    }
    private static async Task<ApiResult<object?>> Set(CoachFixture f, int orderId, int lineId, decimal expected, params SnowmeetApi.Services.Fnb.SelfPayDiscountItem[] discounts)
        => R(await D(f).SetDiscounts(orderId, lineId, new() { expectedAmount = expected, discounts = discounts.ToList() }, "session-1"));
    private static async Task AssertMoney(CoachFixture f, int orderId, decimal total, decimal due)
    {
        var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == orderId);
        Assert.Equal(total, Math.Round((decimal)o.total_amount, 2));
        Assert.Equal(due, Math.Round((decimal)o.totalCharge, 2));
        Assert.Equal(due, Math.Round((decimal)o.paying_amount!.Value, 2));
        Assert.Equal(due > 0 ? 0 : 1, o.dealed);
        Assert.Equal(due, (await f.NewContext().restaurantOrder.Where(r => r.order_id == orderId && !r.deleted).ToListAsync()).Sum(r => r.amount!.Value));
    }
    [Fact]
    public async Task OrderDetailCanChangeDiscountsUntilPaidAndOldQrStops()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, lineId) = await PreCreated(f, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 20m, "8折"));
        await AssertMoney(f, orderId, 100m, 80m);
        Assert.Equal(0, (await Set(f, orderId, lineId, 80m, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 20m, "8折"), new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮赠菜", 8m, "长寿面"))).code);
        await AssertMoney(f, orderId, 100m, 72m);
        Assert.True((await f.NewContext().restaurantSelfPaySession.SingleAsync()).stopped);
        // 金额已变、优惠超额、类型不对都不改
        Assert.Equal(1, (await Set(f, orderId, lineId, 80m)).code);
        Assert.Equal(1, (await Set(f, orderId, lineId, 72m, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 100.01m, null))).code);
        Assert.Equal(1, (await Set(f, orderId, lineId, 72m, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮券", 1m, null))).code);
        await AssertMoney(f, orderId, 100m, 72m);
        // 整单招待变 0 元，撤掉后恢复原价
        Assert.Equal(0, (await Set(f, orderId, lineId, 72m, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮招待", 100m, "整单招待"))).code);
        await AssertMoney(f, orderId, 100m, 0m);
        Assert.Equal(0, (await Set(f, orderId, lineId, 0m)).code);
        await AssertMoney(f, orderId, 100m, 100m);
        Assert.Equal(0, (await f.NewContext().order.SingleAsync(x => x.id == orderId)).entertain);
        Assert.Equal(3, await f.NewContext().coreDataModLog.CountAsync(l => l.table_name == "restaurant_order" && l.key_value == lineId && l.scene == "修改餐饮明细"));
        // 待支付、已支付都不能改
        f.Db.orderPayment.Add(new OrderPayment { order_id = orderId, pay_method = "微信支付", amount = 100, status = "待支付", valid = 1 });
        await f.Db.SaveChangesAsync();
        Assert.Contains("尚未结束", (await Set(f, orderId, lineId, 100m)).message);
        var pay = await f.Db.orderPayment.AsTracking().SingleAsync(); pay.status = "支付成功"; await f.Db.SaveChangesAsync();
        Assert.Contains("已收款", (await Set(f, orderId, lineId, 100m)).message);
    }
    [Fact]
    public async Task OrderDetailDiscountReplacesMeituanSyncedDiscountWithoutChangingWhatIsDueTwice()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, lineId) = await PreCreated(f);
        var o = await f.Db.order.AsTracking().SingleAsync(x => x.id == orderId); o.total_amount = 115;
        f.Db.discount.Add(new Discount { order_id = orderId, biz_type = "餐饮赠菜", sub_biz_type = "meituan_sync", amount = 15, valid = 1, memo = "" });
        await f.Db.SaveChangesAsync();
        Assert.Equal(0, (await Set(f, orderId, lineId, 100m, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮抹零", 5m, "手动抹零"))).code);
        await AssertMoney(f, orderId, 100m, 95m);
    }
    [Fact]
    public async Task EditingALineDoesNotDeductSelfPayDiscountsTwice()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, lineId) = await PreCreated(f, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 20m, "8折"));
        await new RestaurantOrderAppendService(f.NewContext()).UpdateLineAsync(orderId, lineId,
            new RestaurantAppendRequest { tableNo = "厅2", amount = 80m, checkoutTime = "2026-12-19 19:00" }, 9);
        await AssertMoney(f, orderId, 100m, 80m);
    }
    [Fact]
    public async Task OrderDetailCanMarkUnpaidOrderOnAccountOnce()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, lineId) = await PreCreated(f, new SnowmeetApi.Services.Fnb.SelfPayDiscountItem("餐饮减免", 20m, "8折"));
        Assert.Equal(0, R(await C(f).MarkOrderOnAccount(new() { orderId = orderId, onAccountName = "张三" }, "session-1")).code);
        var o = await f.NewContext().order.SingleAsync(x => x.id == orderId);
        Assert.Equal("挂账", o.pay_option); Assert.Equal(80, o.paying_amount!.Value, 2);
        Assert.Equal("张三", (await f.NewContext().restaurantOrder.SingleAsync()).on_account_name);
        Assert.Equal(1, R(await C(f).MarkOrderOnAccount(new() { orderId = orderId }, "session-1")).code);
        Assert.Equal(1, (await Set(f, orderId, lineId, 80m)).code);
    }
    // 2026-12-22：订单详情页「去支付」和自助收款用同一种码、同一个顾客页面，挂账也一样，多付少付都行
    [Theory]
    [InlineData(false, 100, 0)]
    [InlineData(false, 130, 0)]
    [InlineData(false, 60, 40)]
    [InlineData(true, 130, 0)]
    [InlineData(true, 60, 40)]
    public async Task OrderDetailCodeUsesTheSelfPayPageAndCustomerChoosesTheAmount(bool onAccount, int amount, int remaining)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PreCreated(f);
        if (onAccount) Assert.Equal(0, R(await C(f).MarkOrderOnAccount(new() { orderId = orderId }, "session-1")).code);
        // 挂账单的会员是 B，扫码付款的是 A
        await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.member_id, onAccount ? CoachFixture.StudentB : (int?)null));
        var before = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        var oldSession = await f.NewContext().restaurantSelfPaySession.SingleAsync();

        var issued = View(R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1")));
        var code = issued.GetProperty("code").GetString()!;
        Assert.StartsWith("rs_v", code); Assert.NotEqual(oldSession.code, code);
        Assert.Equal(100m, issued.GetProperty("billAmount").GetDecimal());
        Assert.Equal("waiting_scan", issued.GetProperty("stage").GetString());
        Assert.StartsWith("DISC", issued.GetProperty("meituanOrderNo").GetString());
        // 金额没变，自助收款那个码继续有效；转挂账时旧码已经作废
        Assert.Equal(onAccount, (await f.NewContext().restaurantSelfPaySession.SingleAsync(s => s.id == oldSession.id)).stopped);
        // 没扫过的码再点一次还是同一个
        Assert.Equal(code, View(R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1"))).GetProperty("code").GetString());

        Assert.Equal("ready", View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3"))).GetProperty("stage").GetString());
        // 先填别的金额再改
        Assert.Equal(0, R(await C(f).Submit(new() { code = code, totalAmount = 11m }, "session-3")).code);
        var submitted = R(await C(f).Submit(new() { code = code, totalAmount = amount }, "session-3"));
        Assert.True(submitted.code == 0, submitted.message);
        var paymentId = View(submitted).GetProperty("paymentId").GetInt32();
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == orderId && p.valid == 1);
        Assert.Equal(paymentId, payment.id); Assert.Equal(amount, payment.amount); Assert.Equal(onAccount, payment.is_proxy_pay);

        await MarkPaid(f, orderId, paymentId);
        var staffView = View(R(await C(f).StaffStatus(issued.GetProperty("id").GetInt32(), "session-1")));
        Assert.Equal("paid", staffView.GetProperty("stage").GetString());
        Assert.True(staffView.GetProperty("orderReady").GetBoolean());
        var after = await new OrderController(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetOrder(orderId);
        Assert.Equal(remaining, after.paying_amount ?? 0, 2);
        Assert.Equal(remaining > 0 ? 0 : 1, after.dealed);
        Assert.Equal(before.total_amount, after.total_amount); Assert.Equal(before.source_order_no, after.source_order_no);
        Assert.Equal(onAccount ? CoachFixture.StudentB : CoachFixture.StudentA, after.member_id);
        if (onAccount) Assert.Equal(remaining > 0 ? "挂账部分结" : "挂账已结", after.orderStatus);

        var again = R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1"));
        if (remaining == 0) { Assert.Equal("本单无需在线支付", again.message); return; }
        // 付了一部分的，剩下的还能再出码收
        Assert.Equal((decimal)remaining, View(again).GetProperty("billAmount").GetDecimal());
        var code2 = View(again).GetProperty("code").GetString()!;
        await C(f).Scan(new() { code = code2, flowVersion = 2 }, "session-3");
        var second = R(await C(f).Submit(new() { code = code2, totalAmount = remaining }, "session-3"));
        Assert.True(second.code == 0, second.message);
        await MarkPaid(f, orderId, View(second).GetProperty("paymentId").GetInt32());
        Assert.Equal(1, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).dealed);
    }
    // 店员代付：付款的是 A（扫码的店员），订单归输入的手机号；手机号没有会员就新建，付款成功前不动订单会员
    [Theory]
    [InlineData("new", false)]     // 自助收款新订单（手填金额）
    [InlineData("meituan", true)]  // 自助收款，匹配了美团单
    [InlineData("detail", false)]  // 订单详情「去支付」
    [InlineData("detail", true)]
    [InlineData("account", true)]  // 挂账平账，单上原来是别的会员
    public async Task StaffPaysAndTheOrderBelongsToTheEnteredPhone(string way, bool existing)
    {
        const string phone = "13712340001";
        await using var f = await CoachFixture.Create();
        if (existing)
        {
            f.Db.memberSocialAccount.Add(new MemberSocialAccount { member_id = CoachFixture.StudentB, type = "cell", num = phone, valid = 1 });
            await f.Db.SaveChangesAsync();
        }
        var members = await f.NewContext().member.CountAsync();
        Assert.Equal(1, R(await C(f).FindPayFor(new() { phone = "1371234" }, "session-1")).code);
        Assert.Equal("没有权限", R(await C(f).FindPayFor(new() { phone = phone }, "session-3")).message);
        var lookup = View(R(await C(f).FindPayFor(new() { phone = " " + phone }, "session-1")));
        Assert.Equal(existing ? CoachFixture.StudentB.ToString() : "", lookup.GetProperty("memberId").ToString());

        int orderId = 0;
        async Task<ApiResult<object?>> Issue(string? payFor)
        {
            if (way == "new" || way == "meituan")
                return R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = 88m, payForPhone = payFor, tables = new() { new() { tableNo = "厅1" } },
                    meituanOrderNo = way == "meituan" ? "PAYFOR1" : null, meituanReceivable = way == "meituan" ? 88m : null }, "session-1"));
            return R(await C(f).CreateForOrder(new() { orderId = orderId, payForPhone = payFor }, "session-1"));
        }
        if (way == "detail" || way == "account")
        {
            orderId = (await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 88m }, 9)).id;
            if (way == "account")
            {
                Assert.Equal(0, R(await C(f).MarkOrderOnAccount(new() { orderId = orderId }, "session-1")).code);
                await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.member_id, CoachFixture.StudentA));
            }
        }
        Assert.Equal("请输入正确的手机号", (await Issue("123")).message);
        var plain = View(await Issue(null));
        var issued = View(await Issue(phone));
        Assert.Equal(phone, issued.GetProperty("payForPhone").GetString());
        // 换成代付要出新码；同样的手机号再来一次，已建单的还是原来那个码
        Assert.NotEqual(plain.GetProperty("code").GetString(), issued.GetProperty("code").GetString());
        if (way != "new")
        {
            Assert.Contains("已失效", R(await C(f).Scan(new() { code = plain.GetProperty("code").GetString()!, flowVersion = 2 }, "session-3")).message);
            Assert.Equal(issued.GetProperty("code").GetString(), View(await Issue(phone)).GetProperty("code").GetString());
        }
        var code = issued.GetProperty("code").GetString()!;
        var scanned = View(R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3")));
        Assert.Equal("137****0001", scanned.GetProperty("payForPhone").GetString());
        Assert.Equal(88m, scanned.GetProperty("billAmount").GetDecimal());
        Assert.True(scanned.GetProperty("hasPhone").GetBoolean());
        Assert.Equal(members, await f.NewContext().member.CountAsync());

        // 先填错金额再改，代付信息不丢
        Assert.Equal(0, R(await C(f).Submit(new() { code = code, totalAmount = 80m }, "session-3")).code);
        var paidView = R(await C(f).Submit(new() { code = code, totalAmount = 88m }, "session-3"));
        Assert.Equal(0, paidView.code);
        var paymentId = View(paidView).GetProperty("paymentId").GetInt32();
        orderId = View(paidView).GetProperty("orderId").GetInt32();
        Assert.Equal(way == "account" ? CoachFixture.StudentA : (int?)null, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).member_id);
        await MarkPaid(f, orderId, paymentId);

        var order = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        var owner = await f.NewContext().memberSocialAccount.SingleAsync(m => m.type == "cell" && m.num == phone && m.valid == 1);
        Assert.Equal(owner.member_id, order.member_id);
        Assert.Equal(members + (existing ? 0 : 1), await f.NewContext().member.CountAsync());
        if (!existing) Assert.Equal("餐饮店员代付", (await f.NewContext().member.SingleAsync(m => m.id == owner.member_id)).source);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId);
        Assert.True(payment.is_proxy_pay);
        Assert.NotEqual(order.member_id, payment.member_id);
        Assert.False(order.wechat_unverified);
    }
    [Fact]
    public async Task PayerTextShowsNameAndMaskedPhoneOnlyForPaidRecords()
    {
        await using var f = await CoachFixture.Create();
        var named = new Member { real_name = "苍杰(私)", valid = 1 }; var phoneOnly = new Member { valid = 1 }; var empty = new Member { valid = 1 };
        f.Db.member.AddRange(named, phoneOnly, empty); await f.Db.SaveChangesAsync();
        f.Db.memberSocialAccount.AddRange(
            new MemberSocialAccount { member_id = named.id, type = "cell", num = "18600007897", valid = 1 },
            new MemberSocialAccount { member_id = named.id, type = "cell", num = "13000000000", valid = 0 },
            new MemberSocialAccount { member_id = phoneOnly.id, type = "cell", num = "18900001412", valid = 1 });
        await f.Db.SaveChangesAsync();
        OrderPayment P(int? member, string status = "支付成功") => new() { member_id = member, status = status };
        var list = new List<OrderPayment> { P(named.id), P(phoneOnly.id), P(empty.id), P(null), P(named.id, "待支付") };
        await PaymentPayerService.FillAsync(f.NewContext(), list);
        Assert.Equal(new[] { "苍杰(私) 186****7897", "189****1412", "会员 " + empty.id, null, null }, list.Select(p => p.payer_text).ToArray());
        await PaymentPayerService.FillAsync(f.NewContext(), null);
    }
    [Fact]
    public async Task CancellingStaffPaymentReturnsTheOrderToThePayer()
    {
        await using var f = await CoachFixture.Create();
        var id = (await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest { requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 50m }, 9)).id;
        await C(f).CreateForOrder(new() { orderId = id, payForPhone = "13712340002" }, "session-1");
        var view = View(R(await C(f).CreateForOrder(new() { orderId = id }, "session-1")));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, view.GetProperty("payForPhone").ValueKind);
        var code = view.GetProperty("code").GetString()!;
        await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3");
        var paymentId = View(R(await C(f).Submit(new() { code = code, totalAmount = 50m }, "session-3"))).GetProperty("paymentId").GetInt32();
        await MarkPaid(f, id, paymentId);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.id == paymentId);
        Assert.False(payment.is_proxy_pay);
        Assert.Equal(payment.member_id, (await f.NewContext().order.SingleAsync(o => o.id == id)).member_id);
        Assert.False(await f.NewContext().memberSocialAccount.AnyAsync(m => m.num == "13712340002"));
    }
    [Fact]
    public async Task OrderDetailCodeStopsWhenAmountChangesAndSupportsAlipay()
    {
        await using var f = await CoachFixture.Create();
        var order = await new RestaurantOrderService(f.NewContext()).CreateAsync(new RestaurantOrderRequest {
            requestId = Guid.NewGuid().ToString(), tableNo = "厅1", amount = 100m }, 9);
        Assert.Equal("没有权限", R(await C(f).CreateForOrder(new() { orderId = order.id }, "session-3")).message);
        Assert.Equal("订单不存在或已关闭", R(await C(f).CreateForOrder(new() { orderId = 999999 }, "session-1")).message);
        var wechat = View(R(await C(f).CreateForOrder(new() { orderId = order.id }, "session-1")));
        var alipay = View(R(await C(f).CreateForOrder(new() { orderId = order.id, payChannel = "alipay" }, "session-1")));
        Assert.StartsWith("rs_a", alipay.GetProperty("code").GetString());
        Assert.Contains("restaurant_self_pay", alipay.GetProperty("qrText").GetString());
        // 换成支付宝后，微信那个码仍然有效；再切回微信还是同一个码
        Assert.Equal(wechat.GetProperty("code").GetString(), View(R(await C(f).CreateForOrder(new() { orderId = order.id }, "session-1"))).GetProperty("code").GetString());
        Assert.Equal(0, R(await C(f).Scan(new() { code = wechat.GetProperty("code").GetString()!, flowVersion = 2 }, "session-3")).code);
        Assert.Contains("订单详情", R(await C(f).SelectTables(new() { id = alipay.GetProperty("id").GetInt32(), independent = true, tables = new() { new() { tableNo = "厅2" } } }, "session-1")).message);
        await f.NewContext().order.Where(o => o.id == order.id).ExecuteUpdateAsync(s => s.SetProperty(o => o.total_amount, 120d));
        Assert.Equal("expired", View(R(await C(f).StaffStatus(alipay.GetProperty("id").GetInt32(), "session-1"))).GetProperty("stage").GetString());
        Assert.Contains("已失效", R(await C(f).Submit(new() { code = wechat.GetProperty("code").GetString()!, totalAmount = 100m }, "session-3")).message);
    }

    // 用户 2026-12-26：金额没变时，之前出的码继续有效，直到有人付款；只能收到一次钱
    [Theory]
    [InlineData(false, 100)]  // 旧码来自自助收款
    [InlineData(true, 100)]   // 旧码来自订单详情「去支付」
    [InlineData(true, 60)]    // 付了一部分，另一个码的应付已经不对
    public async Task AnOlderCodeStillCollectsAndTheOrderIsPaidOnlyOnce(bool fromOrderDetail, int paid)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PreCreated(f);
        async Task<System.Text.Json.JsonElement> Issue(string session) => View(R(await C(f).CreateForOrder(new() { orderId = orderId }, session)));
        async Task<ApiResult<object?>> Submit(string code, decimal amount, string session) => R(await C(f).Submit(new() { code = code, totalAmount = amount }, session));
        var older = fromOrderDetail ? (await Issue("session-1")).GetProperty("code").GetString()! : (await f.NewContext().restaurantSelfPaySession.SingleAsync()).code;
        Assert.Equal(0, R(await C(f).Scan(new() { code = older, flowVersion = 2 }, "session-3")).code);
        // 旧码被顾客扫过后，店员又出了新码，另一位顾客扫新码、点了付款又取消
        var shown = await Issue("session-1");
        var newer = shown.GetProperty("code").GetString()!;
        Assert.NotEqual(older, newer);
        Assert.Equal(0, R(await C(f).Scan(new() { code = newer, flowVersion = 2 }, "session-new")).code);
        var abandoned = View(await Submit(newer, 100m, "session-new")).GetProperty("paymentId").GetInt32();

        var result = await Submit(older, paid, "session-3");
        Assert.True(result.code == 0, result.message);
        var paymentId = View(result).GetProperty("paymentId").GetInt32();
        Assert.Equal(paymentId, (await f.NewContext().orderPayment.SingleAsync(p => p.order_id == orderId && p.valid == 1)).id);
        Assert.NotEqual(abandoned, paymentId);
        Assert.True((await SnowmeetApi.Services.RestaurantSelfPayAccess.Check(f.NewContext(), paymentId, "session-3")).allowed);
        // 新码那位的支付单被顶掉，页面回到可以重新付款
        var other = View(R(await C(f).CustomerStatus(newer, "session-new")));
        Assert.Equal("ready", other.GetProperty("stage").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, other.GetProperty("paymentId").ValueKind);

        await MarkPaid(f, orderId, paymentId);
        // 店员屏幕上是新码，也要看到顾客已经用旧码付了
        var staff = View(R(await C(f).StaffStatus(shown.GetProperty("id").GetInt32(), "session-1")));
        Assert.Equal(shown.GetProperty("id").GetInt32(), staff.GetProperty("id").GetInt32());
        Assert.True(staff.GetProperty("paymentSucceeded").GetBoolean()); Assert.True(staff.GetProperty("orderReady").GetBoolean());
        Assert.Equal(paid, staff.GetProperty("totalAmount").GetDecimal());
        // 新码不能再付一次
        Assert.Contains("已失效", (await Submit(newer, 100m, "session-new")).message);
        Assert.Equal(paid, (await f.NewContext().orderPayment.Where(p => p.order_id == orderId && p.valid == 1).ToListAsync()).Sum(p => p.amount));
        Assert.Equal(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).member_id);
    }

    // 微信收款发的是小程序卡片：没付成功之前可以转发给别人付，付成功后不再换人
    [Fact]
    public async Task ForwardedCardCanBePaidBySomeoneElseUntilItIsPaid()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PreCreated(f);
        string code = View(R(await C(f).CreateForOrder(new() { orderId = orderId, payChannel = "wechat" }, "session-1"))).GetProperty("code").GetString()!;
        Assert.Equal(0, R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3")).code);
        var first = R(await C(f).Submit(new() { code = code, totalAmount = 20m }, "session-3"));
        Assert.True(first.code == 0, first.message);
        int firstPayment = View(first).GetProperty("paymentId").GetInt32();

        // 朋友打开看看，不影响原来那笔
        Assert.Equal(0, R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-4")).code);
        Assert.Equal(1, (await f.NewContext().orderPayment.SingleAsync(p => p.id == firstPayment)).valid);
        // 朋友提交：原来那笔作废，换成朋友付
        var second = R(await C(f).Submit(new() { code = code, totalAmount = 20m }, "session-4"));
        Assert.True(second.code == 0, second.message);
        int secondPayment = View(second).GetProperty("paymentId").GetInt32();
        Assert.NotEqual(firstPayment, secondPayment);
        Assert.Equal(0, (await f.NewContext().orderPayment.SingleAsync(p => p.id == firstPayment)).valid);
        Assert.Equal(4, (await f.NewContext().orderPayment.SingleAsync(p => p.id == secondPayment)).member_id);

        await MarkPaid(f, orderId, secondPayment);
        Assert.Equal(1, R(await C(f).Submit(new() { code = code, totalAmount = 20m }, "session-3")).code);
        Assert.Equal(1, await f.NewContext().orderPayment.CountAsync(p => p.order_id == orderId && p.valid == 1));
    }

    // 换人付款要先关掉前一个人的微信交易；关不掉（可能正在付）就不让第二个人付，付完的更不行
    [Theory]
    [InlineData("餐饮")]
    [InlineData("零售")]
    [InlineData("租赁")]
    public async Task ASecondPayerIsRefusedWhenTheFirstTradeCannotBeClosedOrIsPaid(string type)
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PreCreated(f);
        var db = f.NewContext();
        var order = await db.order.AsTracking().SingleAsync(o => o.id == orderId);
        order.type = type; if (type != "餐饮") order.order_source = null;
        var payment = new OrderPayment { order_id = orderId, amount = order.paying_amount ?? order.total_amount, pay_method = "微信支付", mch_id = 15, status = "待支付", valid = 1,
            member_id = 3, open_id = "someone-else", out_trade_no = "T_ZF_01", prepay_id = "p1", create_date = DateTime.Now };
        db.orderPayment.Add(payment); await db.SaveChangesAsync();
        var closed = new List<string?>();
        OrderController Pay() => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
            { WepayCloser = p => { closed.Add(p.out_trade_no); return Task.FromResult(false); } };
        async Task<ApiResult<OrderPayment?>> Try() => (ApiResult<OrderPayment?>)((OkObjectResult)(await Pay().WechatPayByOrderPayment(payment.id, "session-4")).Result!).Value!;
        var busy = await Try();
        Assert.Equal((1, "别人正在付款，请稍后再试"), (busy.code, busy.message));
        Assert.Equal(new[] { "T_ZF_01" }, closed);
        var kept = await f.NewContext().orderPayment.SingleAsync(p => p.id == payment.id);
        Assert.Equal(("someone-else", "T_ZF_01", "p1"), (kept.open_id, kept.out_trade_no, kept.prepay_id));

        // 第二个人先过身份核验，也要认得出换了人
        if (type == "租赁")
        {
            var confirmed = await new PaymentIdentityController(f.NewContext(), f.Config).ConfirmPayIdentity(
                new() { paymentId = payment.id, payerType = "wechat", action = "choose", choice = "proxy", scannerId = "" }, "session-4");
            var identity = (ApiResult<PaymentIdentityController.CheckPayerIdentityResult>)((OkObjectResult)confirmed.Result!).Value!;
            Assert.True(identity.code == 0, identity.message);
            Assert.Equal("someone-else", (await f.NewContext().orderPayment.SingleAsync(p => p.id == payment.id)).open_id);
            Assert.Equal("别人正在付款，请稍后再试", (await Try()).message);
            closed.RemoveAt(1);
        }

        payment.status = "支付成功"; await db.SaveChangesAsync();
        var paid = await Try();
        Assert.Equal((1, "支付单已完成或已取消"), (paid.code, paid.message));
        Assert.Single(closed);
    }

    [Fact]
    public async Task ReplacedCustomerCanPayAgainAndTheUnusedSelfPayCodeStopsAfterwards()
    {
        await using var f = await CoachFixture.Create();
        var (orderId, _) = await PreCreated(f);
        var first = (await f.NewContext().restaurantSelfPaySession.SingleAsync()).code;
        var second = View(R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1"))).GetProperty("code").GetString()!;
        await C(f).Scan(new() { code = first, flowVersion = 2 }, "session-3");
        await C(f).Scan(new() { code = second, flowVersion = 2 }, "session-new");
        Assert.Equal(0, R(await C(f).Submit(new() { code = first, totalAmount = 100m }, "session-3")).code);
        Assert.Equal(0, R(await C(f).Submit(new() { code = second, totalAmount = 100m }, "session-new")).code);
        var again = R(await C(f).Submit(new() { code = first, totalAmount = 100m }, "session-3"));
        Assert.True(again.code == 0, again.message);
        var payment = await f.NewContext().orderPayment.SingleAsync(p => p.order_id == orderId && p.valid == 1);
        Assert.Equal(payment.id, View(again).GetProperty("paymentId").GetInt32());
        // 改由第二位付清：自助收款出的第一个码也不能再收
        var last = R(await C(f).Submit(new() { code = second, totalAmount = 100m }, "session-new"));
        await MarkPaid(f, orderId, View(last).GetProperty("paymentId").GetInt32());
        Assert.Contains("已失效", R(await C(f).Submit(new() { code = first, totalAmount = 100m }, "session-3")).message);
        Assert.NotEqual(CoachFixture.StudentA, (await f.NewContext().order.SingleAsync(o => o.id == orderId)).member_id);
    }
}
