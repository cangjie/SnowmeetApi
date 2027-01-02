using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Fnb;
namespace SnowmeetApi.Tests;

// 用户 2026-12-23：厅5 先出过码没人扫，店员再选这桌手动填金额又出码，同一笔账建了两张单。同桌有未付款的原单时要沿用
public class RestaurantTableReuseTests
{
    static RestaurantSelfPayController C(CoachFixture f) => new(f.NewContext(), f.Config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    static ApiResult<object?> R(ActionResult<ApiResult<object?>> r) => (ApiResult<object?>)((OkObjectResult)r.Result!).Value!;
    static async Task<JsonElement> Issue(CoachFixture f, decimal bill, string? mtNo = null, string table = "厅5", params SelfPayDiscountItem[] discounts)
    {
        var r = R(await C(f).Create(new() { flowVersion = 2, allocationMode = "first", billAmount = bill, meituanOrderNo = mtNo,
            discounts = discounts.ToList(), tables = new() { new() { tableNo = table } } }, "session-1"));
        Assert.True(r.code == 0, r.message);
        return JsonSerializer.SerializeToElement(r.data);
    }
    // 第一次出码：匹配上美团单并建好小程序订单
    static async Task<(string mtNo, int orderId)> First(CoachFixture f, decimal receivable = 100m, params SelfPayDiscountItem[] discounts)
    {
        var no = "REUSE" + Guid.NewGuid().ToString("N");
        MeituanUnpaidSnapshotCache.PutRange(new[] { new MeituanOrderSyncService.SyncOrderItem { order_no = no, meituan_order_id = no, kind = "店内", status = 200,
            business_date = DateTime.Today.ToString("yyyy-MM-dd"), status_name = "待结账", raw_table_name = "【厅5】", amount = receivable, receivable = receivable, content_hash = "h" } });
        await Issue(f, receivable - discounts.Sum(d => d.Amount), no, "厅5", discounts);
        var link = await f.NewContext().meituanOrderLink.SingleAsync(l => l.meituan_order_no == no && l.active);
        return (no, link.order_id);
    }
    static Task<int> Orders(CoachFixture f) => f.NewContext().order.CountAsync(o => o.type == "餐饮");
    static async Task<string> Scan(CoachFixture f)
    {
        var s = await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync();
        Assert.Equal(0, R(await C(f).Scan(new() { code = s.code, flowVersion = 2 }, "session-3")).code);
        return s.code;
    }

    // 用户 2027-01-02 后门冷柜：同一张美团单既有测试单又有营业单。一张美团单只对应一张小程序订单，测试单也算
    [Theory]
    [InlineData(0, true, true)]
    [InlineData(0, true, false)]   // 手动填金额也绕不过去
    [InlineData(0, false, true)]   // 还没关联上、只记在收款码上的也算
    [InlineData(1, true, true)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    public async Task OneMeituanBillNeverGetsBothATestAndABusinessOrder(int firstIsBusiness, bool linked, bool withNo)
    {
        await using var f = await CoachFixture.Create();
        f.Db.staff.Add(new Staff { id = 28, name = "测试店员", title_level = 300, valid = 1 });
        await f.Db.SaveChangesAsync();
        async Task ActAs(bool tester) => await f.NewContext().staffSocialAccount.Where(x => x.staff_id == (tester ? 9 : 28))
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.staff_id, tester ? 28 : 9));
        bool business = firstIsBusiness == 1;
        if (!business) await ActAs(true);
        var (no, orderId) = await First(f);
        if (!linked) await f.NewContext().meituanOrderLink.ExecuteDeleteAsync();
        var first = await f.NewContext().order.SingleAsync(o => o.id == orderId);
        Assert.Equal(business ? 0 : 1, first.is_test);
        await ActAs(business);

        var body = new RestaurantSelfPayController.CreateBody { flowVersion = 2, allocationMode = "first", billAmount = 100m,
            meituanOrderNo = withNo ? no : null, tables = new() { new() { tableNo = "厅5" } } };
        var r = R(await C(f).Create(body, "session-1"));
        Assert.Equal(1, r.code);
        Assert.Equal(business ? $"这张美团单已有营业订单 {first.code}，不能再建测试订单" : $"这张美团单已有测试订单 {first.code}，请先关闭或删除", r.message);
        Assert.Equal(1, await Orders(f));

        // 原来那张关掉以后可以重新建，新单正常关联、跟着美团改价
        await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(x => x.SetProperty(o => o.closed, 1));
        body.meituanOrderNo = no;
        r = R(await C(f).Create(body, "session-1"));
        Assert.True(r.code == 0, r.message);
        Assert.Equal(2, await Orders(f));
        var next = await f.NewContext().order.OrderByDescending(o => o.id).FirstAsync(o => o.type == "餐饮");
        Assert.Equal(business ? 1 : 0, next.is_test);
        Assert.True(await f.NewContext().meituanOrderLink.AnyAsync(l => l.active && l.order_id == next.id && l.meituan_order_no == no));
        var mt = await f.NewContext().meituanOrder.SingleAsync(m => m.order_no == no);
        mt.receivable = mt.amount = 120m;
        Assert.True(await new RestaurantMeituanFollowService(f.NewContext()).FollowAsync(mt, new(200, 100m, 100m)));
    }

    // 以前已经同时有两张的：各自沿用自己那张，不受影响
    [Fact]
    public async Task OrdersThatWereAlreadyDoubledKeepWorking()
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        f.Db.staff.Add(new Staff { id = 28, name = "测试店员", title_level = 300, valid = 1 });
        await f.Db.SaveChangesAsync();
        var test = await new SnowmeetApi.Services.RestaurantOrderService(f.NewContext()).CreateAsync(new() { requestId = Guid.NewGuid().ToString(), tableNo = "厅5", amount = 100m, isTest = true }, 28, true);
        var old = await f.NewContext().meituanOrderLink.SingleAsync();
        f.Db.meituanOrderLink.Add(new MeituanOrderLink { meituan_order_id = old.meituan_order_id, meituan_order_no = no, order_id = test.id,
            restaurant_order_id = (await f.NewContext().restaurantOrder.SingleAsync(r => r.order_id == test.id)).id, match_tier = "PRE_MATCH", match_reason = "", active = true, create_date = DateTime.Now });
        await f.Db.SaveChangesAsync();
        Assert.Equal(orderId, (await Issue(f, 100m, no)).GetProperty("orderId").GetInt32());
        Assert.Equal(orderId, (await Issue(f, 100m)).GetProperty("orderId").GetInt32());
        Assert.Equal(2, await Orders(f));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(90)]
    public async Task TypingTheAmountAgainReusesTheUnpaidOrderOfTheTable(int bill)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        var view = await Issue(f, bill);
        Assert.Equal(orderId, view.GetProperty("orderId").GetInt32());
        Assert.Equal(1, await Orders(f));
        var code = await Scan(f);
        var paid = R(await C(f).Submit(new() { code = code, totalAmount = bill }, "session-3"));
        Assert.True(paid.code == 0, paid.message);
        Assert.Equal(orderId, (await f.NewContext().orderPayment.SingleAsync()).order_id);
        Assert.Equal(1, await Orders(f));
        var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == orderId);
        Assert.Equal(bill, Math.Round((decimal)o.totalCharge, 2));
        Assert.Contains(no, (await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).tables_json);
    }

    // 用户 2026-12-26：自助收款的码和订单详情「去支付」的码，顾客扫了要看到同样的订单明细
    [Fact]
    public async Task BothCodesShowTheCustomerTheSameBill()
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f, 100m, new SelfPayDiscountItem("餐饮减免", 20m, "上菜慢"));
        await f.NewContext().meituanOrder.Where(m => m.order_no == no).ExecuteUpdateAsync(s => s.SetProperty(m => m.latest_json,
            @"{""detail"":{""itemList"":[{""name"":""长寿面"",""specs"":""大份"",""count"":2,""price"":800,""actualPrice"":800,""totalPrice"":1600,""status"":2},
              {""name"":""披萨"",""count"":1,""price"":8400,""actualPrice"":8400,""totalPrice"":8400,""status"":2},
              {""name"":""退掉的菜"",""count"":1,""price"":500,""actualPrice"":500,""totalPrice"":500,""status"":3}]}}"));
        async Task<JsonElement> Bill(string session)
        {
            var code = (await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).code;
            var r = R(await C(f).Scan(new() { code = code, flowVersion = 2 }, session));
            Assert.True(r.code == 0, r.message);
            return JsonSerializer.SerializeToElement(r.data).GetProperty("bill");
        }
        var selfPay = await Bill("session-3");
        Assert.Equal(0, R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1")).code);
        var fromOrder = await Bill("session-3");

        Assert.Equal(selfPay.GetRawText(), fromOrder.GetRawText());
        Assert.Equal("厅5", selfPay.GetProperty("TablesText").GetString());
        Assert.Equal(new[] { "长寿面|大份|×2|¥16.00", "披萨||×1|¥84.00" }, selfPay.GetProperty("Dishes").EnumerateArray().Select(d =>
            $"{d.GetProperty("Name")}|{d.GetProperty("Meta")}|{d.GetProperty("QtyStr")}|{d.GetProperty("AmountStr")}"));
        Assert.Equal("¥100.00", selfPay.GetProperty("TotalStr").GetString());
        Assert.Equal("¥80.00", selfPay.GetProperty("DueStr").GetString());
        Assert.Equal("-¥20.00", Assert.Single(selfPay.GetProperty("Discounts").EnumerateArray()).GetProperty("AmountStr").GetString());
        Assert.DoesNotContain("上菜慢", JsonSerializer.Serialize(selfPay, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    // 2026-12-27 后门冷柜：美团整单撤掉，菜全变成已退，小程序订单还在收款，顾客只看到金额看不到菜
    [Theory]
    [InlineData(600, "长寿面,米饭")]
    [InlineData(200, "")] // 没撤单、只是一个个退掉的，照旧不列
    public async Task DishesStayOnTheCustomerBillWhenMeituanCancelsTheWholeOrder(int status, string expected)
    {
        await using var f = await CoachFixture.Create();
        var (no, _) = await First(f, 13m);
        await f.NewContext().meituanOrder.Where(m => m.order_no == no).ExecuteUpdateAsync(s => s.SetProperty(m => m.status, status).SetProperty(m => m.latest_json,
            @"{""detail"":{""orderBase"":{""status"":" + status + @",""cancelTime"":1798374553288},""itemList"":[
              {""name"":""长寿面"",""count"":1,""price"":800,""actualPrice"":800,""totalPrice"":800,""status"":3,""modifyTime"":1798374553288},
              {""name"":""米饭"",""count"":1,""price"":500,""actualPrice"":500,""totalPrice"":500,""status"":3,""modifyTime"":1798374553289},
              {""name"":""之前退掉的菜"",""count"":1,""price"":500,""actualPrice"":500,""totalPrice"":500,""status"":3,""modifyTime"":1798350250710}]}}"));
        var code = (await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).code;
        var r = R(await C(f).Scan(new() { code = code, flowVersion = 2 }, "session-3"));
        Assert.True(r.code == 0, r.message);
        var bill = JsonSerializer.SerializeToElement(r.data).GetProperty("bill");
        Assert.Equal(expected, string.Join(",", bill.GetProperty("Dishes").EnumerateArray().Select(d => d.GetProperty("Name").GetString())));
        Assert.Equal("¥13.00", bill.GetProperty("DueStr").GetString());
    }

    // 2026-12-26 卡3：美团加菜后从 486 变 491，「去支付」出的码还记着 486，别人在自助收款页点开这桌就把码误停了
    [Fact]
    public async Task OpeningTheTableDoesNotStopACodeIssuedAfterTheBillChanged()
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f, 486m);
        await f.NewContext().meituanOrder.Where(m => m.order_no == no).ExecuteUpdateAsync(s => s.SetProperty(m => m.amount, 491m).SetProperty(m => m.receivable, 491m));
        await f.NewContext().restaurantOrder.Where(l => l.order_id == orderId).ExecuteUpdateAsync(s => s.SetProperty(l => l.amount, 491m));
        await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.total_amount, 491d).SetProperty(o => o.paying_amount, 491d));
        Assert.Equal(0, R(await C(f).CreateForOrder(new() { orderId = orderId }, "session-1")).code);
        var id = await f.NewContext().restaurantSelfPaySession.MaxAsync(s => s.id);

        async Task<bool> StoppedAfterOpeningTable(int receivable)
        {
            var body = JsonSerializer.Serialize(new { ok = true, orders = new[] { new { order_no = no, raw_table_name = "【厅5】", table_no = "厅5",
                detail = new { orderBase = new { orderNo = no, status = 200, amount = receivable * 100, receivable = receivable * 100 } } } } });
            var trigger = new MeituanCollectorTriggerClient(new HttpClient(new Answer(body)), () => new MeituanCollectorTriggerClient.TriggerConfig { url = "http://172.31.40.36:9223", token = "tok-secret-123" });
            var ctrl = new SnowmeetApi.Controllers.Fnb.MeituanCollectorController(null!, trigger, f.NewContext())
                { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            var data = ((ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>)((OkObjectResult)(await ctrl.TableUnpaidOrders("厅5", "session-7", true)).Result!).Value!).data;
            Assert.Single(data!.linkedOrders);
            return (await f.NewContext().restaurantSelfPaySession.SingleAsync(s => s.id == id)).stopped;
        }
        Assert.False(await StoppedAfterOpeningTable(491));
        Assert.True(await StoppedAfterOpeningTable(500)); // 金额真的又变了，照旧作废
    }

    // 用户 2027-01-02：收银机结了账、小程序还没收到钱的桌，翻台前一直要看得到
    [Theory]
    [InlineData("none", 1)]
    [InlineData("paid", 0)]
    [InlineData("onAccount", 0)]
    [InlineData("closed", 0)]
    [InlineData("meituanOpen", 0)]   // 还没结账的走原来的未收款
    [InlineData("nextUnpaid", 0)]    // 翻台：美团又开了新单
    [InlineData("otherTable", 1)]
    [InlineData("nextLinked", 0)]    // 翻台：新单已经结完
    [InlineData("nextMini", 0)]      // 翻台：小程序新建了单
    [InlineData("stillListed", 0)]   // 采集机名单还没更新
    public async Task TablesSettledInMeituanButUnpaidStayUntilTurnedOver(string change, int expected)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        var opened = DateTime.Now.AddHours(-2);
        await f.NewContext().meituanOrder.Where(m => m.order_no == no).ExecuteUpdateAsync(s => s.SetProperty(m => m.status, change == "meituanOpen" ? 200 : 300)
            .SetProperty(m => m.status_name, "已结账").SetProperty(m => m.order_time, opened).SetProperty(m => m.checkout_time, DateTime.Now.AddMinutes(-30)));
        await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.create_date, DateTime.Now.AddHours(-1)));
        if (change == "paid") { f.Db.orderPayment.Add(new OrderPayment { order_id = orderId, amount = 100, pay_method = "现金", status = "支付成功", valid = 1 }); await f.Db.SaveChangesAsync(); }
        if (change == "onAccount") await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.pay_option, "挂账"));
        if (change == "closed") await f.NewContext().order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.closed, 1));
        if (change == "nextLinked") { f.Db.meituanOrder.Add(new MeituanOrder { order_no = "NEXT", meituan_order_id = "NEXT", kind = "店内", status = 300, status_name = "已结账", table_no = "厅5",
            order_time = DateTime.Now.AddMinutes(-10), business_date = DateTime.Today, content_hash = "h", latest_json = "{}" }); await f.Db.SaveChangesAsync(); }
        if (change == "nextMini") await new SnowmeetApi.Services.RestaurantOrderService(f.NewContext()).CreateAsync(new() { requestId = Guid.NewGuid().ToString(), tableNo = "厅5", amount = 30m }, 9);

        var listed = change == "stillListed" ? no : "NEXT";
        var table = change == "otherTable" ? "厅6" : "厅5";
        var body = JsonSerializer.Serialize(new { ok = true, orders = change is "nextUnpaid" or "otherTable" or "stillListed" ? new[] { new { order_no = listed, raw_table_name = $"【{table}】", table_no = table,
            detail = new { orderBase = new { orderNo = listed, status = 200, amount = 5000, receivable = 5000, orderTime = new DateTimeOffset(DateTime.Now.AddMinutes(-5)).ToUnixTimeMilliseconds() } } } } : [] });
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(new Answer(body)), () => new MeituanCollectorTriggerClient.TriggerConfig { url = "http://172.31.40.36:9223", token = "tok-secret-123" });
        var ctrl = new SnowmeetApi.Controllers.Fnb.MeituanCollectorController(null!, trigger, f.NewContext())
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var data = ((ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>)((OkObjectResult)(await ctrl.TableUnpaidOrders(null, "session-7", false, true)).Result!).Value!).data!;
        Assert.Equal(expected, data.settledUnpaidOrders.Count);
        if (expected == 0) return;
        var row = data.settledUnpaidOrders[0];
        Assert.Equal((no, "厅5", 100m, (int?)orderId, "未支付"), (row.orderNo, row.tableNo, row.receivable, row.orderId, row.orderState));
    }

    // 用户 2026-12-31：散1 有张 12-28 的单一直没结，自助收款查不到。更早的单独列出来，新版小程序才查
    [Theory]
    [InlineData(true, "older", 1, 1)]
    [InlineData(true, "recent", 0, 1)] // 采集机还是旧版，不认 scope，返回的是今天昨天的单
    [InlineData(false, "older", 0, 0)] // 旧版小程序
    public async Task OlderUnpaidOrdersAreListedApart(bool includeOlder, string scope, int olderCount, int olderCalls)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        string Body(string s, string orderNo) => JsonSerializer.Serialize(new { ok = true, scope = s, orders = new[] { new { order_no = orderNo, raw_table_name = "【厅5】", table_no = "厅5",
            detail = new { orderBase = new { orderNo, status = 200, amount = 10000, receivable = 10000 } } } } });
        var handler = new ByQuery(q => q.Contains("scope=older") ? Body(scope, no) : Body("recent", "TODAY"));
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(handler), () => new MeituanCollectorTriggerClient.TriggerConfig { url = "http://172.31.40.36:9223", token = "tok-secret-123" });
        var ctrl = new SnowmeetApi.Controllers.Fnb.MeituanCollectorController(null!, trigger, f.NewContext())
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var data = ((ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>)((OkObjectResult)(await ctrl.TableUnpaidOrders("厅5", "session-7", includeOlder: includeOlder)).Result!).Value!).data!;

        Assert.Equal("TODAY", Assert.Single(data.orders).orderNo);
        Assert.Equal("TODAY", data.matchedOrder!.orderNo);
        Assert.Empty(data.linkedOrders);
        Assert.Equal(olderCount, data.olderOrders.Count);
        Assert.Equal(olderCalls, handler.Queries.Count(q => q.Contains("scope=older")));
        if (olderCount == 0) return;
        Assert.Equal(orderId, data.olderOrders[0].orderId);
        Assert.True(data.olderOrders[0].isPreCreatedUnpaid);
    }

    // 用户 2026-12-31：收款页列出全部未结桌台，已在小程序收过钱的要认得出来
    [Fact]
    public async Task ListingAllTablesIncludesOlderOrdersAndWhatWasPaid()
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        using (var db = f.NewContext())
        {
            db.orderPayment.AddRange(
                new OrderPayment { order_id = orderId, amount = 60, pay_method = "微信支付", status = "支付成功", valid = 1, create_date = DateTime.Now },
                new OrderPayment { order_id = orderId, amount = 40, pay_method = "微信支付", status = "支付成功", valid = 1, create_date = DateTime.Now },
                new OrderPayment { order_id = orderId, amount = 7, pay_method = "微信支付", status = "待支付", valid = 1, create_date = DateTime.Now });
            await db.SaveChangesAsync();
            await db.order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.dealed, 1));
        }
        string Body(string s, string orderNo, string table) => JsonSerializer.Serialize(new { ok = true, scope = s, orders = new[] { new { order_no = orderNo, table_no = table,
            detail = new { orderBase = new { orderNo, status = 200, amount = 10000, receivable = 10000 } } } } });
        var handler = new ByQuery(q => q.Contains("scope=older") ? Body("older", no, "厅5") : Body("recent", "TODAY", "厅6"));
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(handler), () => new MeituanCollectorTriggerClient.TriggerConfig { url = "http://172.31.40.36:9223", token = "tok-secret-123" });
        var ctrl = new SnowmeetApi.Controllers.Fnb.MeituanCollectorController(null!, trigger, f.NewContext())
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var data = ((ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>)((OkObjectResult)(await ctrl.TableUnpaidOrders(null, "session-7", all: true, includeOlder: true)).Result!).Value!).data!;

        Assert.Equal("厅6", Assert.Single(data.orders).tableNo);
        var older = Assert.Single(data.olderOrders);
        Assert.Equal("已支付", older.orderState);
        Assert.Equal(100m, older.orderPaid);
        Assert.Contains("?table=&scope=older", handler.Queries);
    }
    // 用户 2026-12-31：采集机正抓着上一轮，刷新排队等不到，页面却说「连接采集机超时，请检查 9223 端口」
    [Fact]
    public async Task RefreshThatIsStillRunningIsNotReportedAsUnreachable()
    {
        await using var f = await CoachFixture.Create();
        var handler = new ByQuery(q => q.Contains("wait=1") ? throw new OperationCanceledException()
            : JsonSerializer.Serialize(new { ok = true, last_round_at = "2026-12-31 15:50:32", orders = Array.Empty<object>() }));
        var trigger = new MeituanCollectorTriggerClient(new HttpClient(handler), () => new MeituanCollectorTriggerClient.TriggerConfig { url = "http://172.31.40.36:9223", token = "tok-secret-123" });
        var ctrl = new SnowmeetApi.Controllers.Fnb.MeituanCollectorController(null!, trigger, f.NewContext())
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var data = ((ApiResult<MeituanOrderViewService.TableUnpaidMeituanResponse>)((OkObjectResult)(await ctrl.TableUnpaidOrders(null, "session-7", refresh: true, all: true)).Result!).Value!).data!;
        Assert.True(data.collectorOnline);
        Assert.True(data.refreshPending);
        Assert.DoesNotContain("9223", data.refreshWarning);
    }
    sealed class ByQuery(Func<string, string> body) : HttpMessageHandler
    {
        public List<string> Queries { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Queries.Add(r.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body(r.RequestUri.Query), System.Text.Encoding.UTF8, "application/json") });
        }
    }
    sealed class Answer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task ReusingWithTheSameDueKeepsTheDiscountsAlreadyOnTheOrder()
    {
        await using var f = await CoachFixture.Create();
        var (_, orderId) = await First(f, 100m, new SelfPayDiscountItem("餐饮减免", 20m, "上菜慢"));
        await Issue(f, 80m);
        var o = await f.NewContext().order.Include(x => x.discounts).SingleAsync(x => x.id == orderId);
        Assert.Equal(100, o.total_amount);
        Assert.Equal(80, Math.Round((decimal)o.totalCharge, 2));
        Assert.Equal("上菜慢", Assert.Single(o.discounts!, d => d.valid == 1).memo);
        Assert.Equal(1, await Orders(f));
    }

    // 用户 2026-12-26：重复出码时金额没变，之前的码继续有效；金额变了才作废
    [Theory]
    [InlineData(100, true)]
    [InlineData(120, false)]
    public async Task IssuingAgainKeepsTheOlderCodeOnlyWhileTheAmountIsTheSame(int next, bool works)
    {
        await using var f = await CoachFixture.Create();
        var (_, orderId) = await First(f);
        var old = await Scan(f);
        await Issue(f, next);
        var r = R(await C(f).Submit(new() { code = old, totalAmount = 100m }, "session-3"));
        Assert.True((r.code == 0) == works, r.message);
        Assert.Equal(works ? 1 : 0, await f.NewContext().orderPayment.CountAsync(p => p.order_id == orderId && p.valid == 1));
    }

    [Fact]
    public async Task AnAbandonedPendingPaymentDoesNotBlockTheNextCustomer()
    {
        await using var f = await CoachFixture.Create();
        var (_, orderId) = await First(f);
        var old = await Scan(f);
        Assert.Equal(0, R(await C(f).Submit(new() { code = old, totalAmount = 100m }, "session-3")).code);
        await Issue(f, 100m);
        var code = await Scan(f);
        Assert.NotEqual(old, code);
        var r = R(await C(f).Submit(new() { code = code, totalAmount = 100m }, "session-3"));
        Assert.True(r.code == 0, r.message);
        Assert.Equal(orderId, (await f.NewContext().orderPayment.SingleAsync(p => p.valid == 1)).order_id);
    }

    [Theory]
    [InlineData("otherTable")]
    [InlineData("meituanSettled")]
    [InlineData("closed")]
    [InlineData("onAccount")]
    [InlineData("paid")]
    [InlineData("oldOrder")]
    [InlineData("unlinked")]
    public async Task OtherSituationsStillGetTheirOwnOrder(string situation)
    {
        await using var f = await CoachFixture.Create();
        var (no, orderId) = await First(f);
        var db = f.NewContext();
        var o = await db.order.AsTracking().SingleAsync(x => x.id == orderId);
        if (situation == "meituanSettled") (await db.meituanOrder.AsTracking().SingleAsync(m => m.order_no == no)).status = 300;
        if (situation == "closed") o.closed = 1;
        if (situation == "onAccount") o.pay_option = "挂账";
        if (situation == "oldOrder") o.create_date = DateTime.Now.AddDays(-2);
        if (situation == "unlinked") (await db.meituanOrderLink.AsTracking().SingleAsync()).active = false;
        if (situation == "paid") db.orderPayment.Add(new OrderPayment { order_id = orderId, amount = 100, pay_method = "微信支付", status = "支付成功", valid = 1, create_date = DateTime.Now });
        await db.SaveChangesAsync();
        await Issue(f, 100m, null, situation == "otherTable" ? "厅6" : "厅5");
        Assert.Null((await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).order_id);
    }

    [Fact]
    public async Task ANewMeituanBillOnTheSameTableGetsItsOwnOrderAndTwoOpenOnesAreNotGuessed()
    {
        await using var f = await CoachFixture.Create();
        var a = await First(f);
        var b = await First(f, 60m);
        Assert.NotEqual(a.orderId, b.orderId);
        await Issue(f, 60m);
        Assert.Null((await f.NewContext().restaurantSelfPaySession.OrderByDescending(x => x.id).FirstAsync()).order_id);
    }
}
