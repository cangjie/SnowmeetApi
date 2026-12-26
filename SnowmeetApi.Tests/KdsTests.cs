using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Services.Fnb;
using SnowmeetApi.Services.Fnb.Kds;
using Xunit;

public sealed class KdsTests : IDisposable
{
    readonly string _directory = Path.Combine(Path.GetTempPath(), "snowmeet-kds-" + Guid.NewGuid());
    readonly DateTimeOffset _captured = DateTimeOffset.UtcNow;
    readonly KdsBoardService _board;
    readonly TestClock _clock = new();

    sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    public KdsTests() => _board = new KdsBoardService(new KdsStateStore(Path.Combine(_directory, "state.sqlite")), _clock);

    [Fact]
    public void BatchPreservesTablesAndBlocksHotUntilColdDishIsServed()
    {
        var snapshot = Snapshot(Order("cold", "A", Dish("cold-dish", "cold")),
            Order("first", "A", Dish("rice-a")), Order("second", "B", Dish("rice-b", quantity: 2)));
        Move(snapshot, "rice-a", "prepare");
        Move(snapshot, "rice-b", "prepare", 2);
        var first = Portion(snapshot, "rice-a");
        var second = Portion(snapshot, "rice-b");
        var start = new KdsBatchCommand(Guid.NewGuid(), [first, second]);
        Assert.Null(_board.Batch(snapshot, start));
        Assert.Null(_board.Batch(snapshot, start));
        Assert.Single(_board.View(snapshot).Batches);
        Assert.Equal(1, Line(snapshot, "rice-b").Prepared);

        Assert.Null(_board.Batch(snapshot, new(Guid.NewGuid(), BatchId: start.RequestId)));
        Assert.NotNull(_board.Move(snapshot, new(Guid.NewGuid(), "serve", Portion(snapshot, "rice-a"))));
        Move(snapshot, "rice-b", "serve");
        Move(snapshot, "cold-dish", "prepare");
        Move(snapshot, "cold-dish", "ready");
        Assert.False(Line(snapshot, "rice-a").CanServe);
        Move(snapshot, "cold-dish", "serve");
        Move(snapshot, "rice-a", "serve");
        Assert.Equal(1, Line(snapshot, "rice-a").Served);
    }

    [Fact]
    public void HotCanServeOnceAnyColdDishOnTheTableIsServed()
    {
        var snapshot = Snapshot(Order("a", "A", Dish("cold-1", "cold"), Dish("hot")),
            Order("b", "A", Dish("cold-2", "cold")), Order("c", "B", Dish("hot-b")));
        Assert.False(Line(snapshot, "hot").CanServe);
        Assert.True(Line(snapshot, "hot-b").CanServe);
        Move(snapshot, "cold-2", "prepare");
        Move(snapshot, "cold-2", "ready");
        Assert.False(Line(snapshot, "hot").CanServe);
        Move(snapshot, "cold-2", "serve");
        Assert.True(Line(snapshot, "hot").CanServe);
        Assert.Equal(0, Line(snapshot, "cold-1").Served);
    }

    [Fact]
    public void AdditionAndReturnReconcileByPortionAndRestartRetainsProgress()
    {
        var original = Snapshot(Order("a", "A", Dish("rice", quantity: 2)));
        Move(original, "rice", "prepare", 2);
        var oldPortion = Portion(original, "rice");
        var extra = original with { Orders = [Order("a", "A", Dish("rice", quantity: 3))] };
        Assert.Equal(1, Line(extra, "rice").Pending);
        Assert.Equal(2, Line(extra, "rice").Prepared);
        Assert.NotNull(_board.Batch(extra, new(Guid.NewGuid(), [oldPortion])));
        var returned = original with { Orders = [Order("a", "A", Dish("rice", quantity: 1))] };
        Assert.Equal(1, Line(returned, "rice").Prepared);

        var restarted = new KdsBoardService(new KdsStateStore(Path.Combine(_directory, "state.sqlite")));
        Assert.Equal(1, Assert.Single(Assert.Single(restarted.View(returned).Orders).Dishes).Prepared);
        Assert.NotNull(restarted.Move(returned with { State = "stale" },
            new(Guid.NewGuid(), "prepare", Portion(returned, "rice"))));
    }

    [Fact]
    public void TableStatusCountsServedPortionsAfterTheyFadeAndUsesOldestUnservedOrder()
    {
        var firstOpened = _clock.UtcNow.AddMinutes(-22);
        var secondOpened = _clock.UtcNow.AddMinutes(-11);
        var thirdOpened = _clock.UtcNow.AddMinutes(-4);
        var snapshot = Snapshot(
            Order("first", "A", Dish("a-first", "cold")) with { OpenedAt = firstOpened },
            Order("second", "A", Dish("a-second", "cold")) with { OpenedAt = secondOpened },
            Order("third", "A", Dish("a-third", "cold")) with { OpenedAt = thirdOpened },
            Order("other", "B", Dish("b", "cold")) with { OpenedAt = firstOpened });

        Assert.Equal(new KdsTableStatus("A", "waiting", firstOpened), Table(snapshot, "A"));
        Serve("a-first");

        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        Assert.DoesNotContain(_board.View(snapshot).Orders, order => order.Key == "first");
        Assert.Equal(new KdsTableStatus("A", "partial", secondOpened), Table(snapshot, "A"));
        Assert.Equal(new KdsTableStatus("B", "waiting", firstOpened), Table(snapshot, "B"));

        Serve("a-second");
        Assert.Equal(new KdsTableStatus("A", "partial", thirdOpened), Table(snapshot, "A"));
        Serve("a-third");
        Assert.Equal(new KdsTableStatus("A", "served", null), Table(snapshot, "A"));

        void Serve(string key)
        {
            Move(snapshot, key, "prepare");
            Move(snapshot, key, "ready");
            Move(snapshot, key, "serve");
        }
    }

    [Fact]
    public void ServedAndReturnedPortionsExpireIndependentlyAfterFiveMinutes()
    {
        var original = Snapshot(Order("a", "A", Dish("cold", "cold", 3)));
        Move(original, "cold", "prepare");
        Move(original, "cold", "ready");
        Move(original, "cold", "serve");
        var served = Assert.Single(Line(original, "cold").Completions);
        Assert.Equal("served", served.Status);
        Assert.Equal(_clock.UtcNow.AddMinutes(5), served.ExpiresAt);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        var partialReturn = Snapshot(Order("a", "A", Dish("cold", "cold", 2)));
        Assert.Equal(1, Line(partialReturn, "cold").Pending);
        var returned = Assert.Single(Line(partialReturn, "cold").Completions, item => item.Status == "returned");
        Assert.Equal(1, returned.Quantity);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(3);
        Assert.Equal(returned, Assert.Single(Line(partialReturn, "cold").Completions));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        Assert.Empty(Line(partialReturn, "cold").Completions);
        Assert.Equal(1, Line(partialReturn, "cold").Served);
    }

    [Fact]
    public void ReturnedLineRemainsBrieflyWithoutBlockingHotAndSettlementDoesNotCreateReturns()
    {
        var original = Snapshot(Order("a", "A", Dish("cold", "cold"), Dish("hot")));
        Assert.False(Line(original, "hot").CanServe);
        var returned = Snapshot(Order("a", "A", Dish("hot")));
        Assert.True(Line(returned, "hot").CanServe);
        Assert.Equal("returned", Assert.Single(Line(returned, "cold").Completions).Status);
        var settled = Snapshot();
        Assert.Equal("returned", Assert.Single(Line(settled, "cold").Completions).Status);
        Assert.DoesNotContain(_board.View(settled).Orders.SelectMany(order => order.Dishes), line => line.Dish.Key == "hot");

        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        Assert.Empty(_board.View(returned).Orders.SelectMany(order => order.Dishes).Where(line => line.Dish.Key == "cold"));
    }

    [Fact]
    public void SingleTapAndRollbackMoveOneHotPortionWithoutMovingTheRestOfItsBatch()
    {
        var snapshot = Snapshot(Order("a", "A", Dish("a", quantity: 2)), Order("b", "B", Dish("b")));
        Assert.Null(Step(snapshot, "a", "pending"));
        Assert.Equal(1, Line(snapshot, "a").Pending);
        Assert.Equal(1, Line(snapshot, "a").Prepared);
        Assert.Null(Step(snapshot, "b", "pending"));
        Assert.Null(_board.Batch(snapshot, new(Guid.NewGuid(), [Portion(snapshot, "a"), Portion(snapshot, "b")])));
        Assert.Null(Step(snapshot, "a", "cooking"));
        Assert.Equal(1, Line(snapshot, "a").Ready);
        Assert.Equal(1, Line(snapshot, "b").Cooking);

        Assert.Null(Step(snapshot, "a", "ready"));
        Assert.Single(Line(snapshot, "a").Completions);
        Assert.Null(Step(snapshot, "a", "served", reverse: true));
        Assert.Empty(Line(snapshot, "a").Completions);
        Assert.Equal(1, Line(snapshot, "a").Ready);
        Assert.Null(Step(snapshot, "a", "ready", reverse: true));
        Assert.Null(Step(snapshot, "a", "cooking", reverse: true));
        Assert.Null(Step(snapshot, "a", "prepared", reverse: true));
        Assert.Equal(2, Line(snapshot, "a").Pending);
        Assert.Equal(1, Assert.Single(_board.View(snapshot).Batches).Portions.Count);
        Assert.NotNull(Step(snapshot, "a", "pending", reverse: true));
    }

    [Fact]
    public void ColdTapSkipsCookingAndHotTapStillWaitsForColdServing()
    {
        var snapshot = Snapshot(Order("a", "A", Dish("cold", "cold"), Dish("hot")));
        Assert.Null(Step(snapshot, "hot", "pending"));
        Assert.Null(Step(snapshot, "hot", "prepared"));
        Assert.Null(Step(snapshot, "hot", "cooking"));
        Assert.NotNull(Step(snapshot, "hot", "ready"));
        Assert.Null(Step(snapshot, "cold", "pending"));
        Assert.Null(Step(snapshot, "cold", "prepared"));
        Assert.Equal(1, Line(snapshot, "cold").Ready);
        Assert.Null(Step(snapshot, "cold", "ready", reverse: true));
        Assert.Equal(1, Line(snapshot, "cold").Prepared);
        Assert.NotNull(Step(snapshot, "cold", "returned", reverse: true));
    }

    [Fact]
    public void DrinksAreServedInOneTapAndRollBackToTheStart()
    {
        KdsDish Drink(string key, string category, decimal quantity = 1) =>
            Dish(key, "direct", quantity) with { MatchKey = "drink", Category = category };
        var snapshot = Snapshot(Order("a", "A", Drink("beer", "酒水", 3), Drink("coffee", "咖啡")), Order("b", "B", Drink("cola", "饮料", 2)));
        Assert.Null(Step(snapshot, "beer", "pending"));
        Assert.Equal((2m, 1m), (Line(snapshot, "beer").Pending, Line(snapshot, "beer").Served));
        Assert.Single(Line(snapshot, "beer").Completions);
        Assert.Null(Step(snapshot, "beer", "served", reverse: true));
        Assert.Equal((3m, 0m, 0m), (Line(snapshot, "beer").Pending, Line(snapshot, "beer").Ready, Line(snapshot, "beer").Served));
        Assert.Empty(Line(snapshot, "beer").Completions);
        Assert.NotNull(Step(snapshot, "beer", "served", reverse: true));

        Assert.Null(Step(snapshot, "coffee", "pending"));
        Assert.Equal(1, Line(snapshot, "coffee").Prepared);

        // 改版前已经点到「已配菜」「已出菜」的，也是点一下就上菜
        Move(snapshot, "beer", "prepare", 2);
        Move(snapshot, "beer", "ready");
        foreach (var stage in new[] { "pending", "prepared", "ready" }) Assert.Null(Step(snapshot, "beer", stage));
        Move(snapshot, "coffee", "ready");
        Move(snapshot, "coffee", "serve");
        // 已上菜的不影响一致
        Assert.Null(_board.AdvanceRow(snapshot, new(Guid.NewGuid(), "pending", [Portion(snapshot, "cola", 2)])));
        Assert.Equal(3, Line(snapshot, "beer").Served);
        Assert.Equal(2, Line(snapshot, "cola").Served);

        Assert.Equal("served", Table(snapshot, "B").Status);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(6);
        Assert.NotNull(_board.Move(snapshot, new(Guid.NewGuid(), "rollback", new("cola", 1, 2), "served")));
    }

    [Theory]
    [InlineData("烧烤")]
    [InlineData("主食")]
    public void BarbecueAndStaplesGoFromPendingToReadyToServedAndBack(string category)
    {
        KdsDish Bbq(string key, decimal quantity = 1) => Dish(key, quantity: quantity) with { Category = category, MatchKey = "bbq" };
        var snapshot = Snapshot(Order("c", "A", Dish("cold", "cold")), Order("a", "A", Bbq("a", 3)), Order("b", "B", Bbq("b", 10)));
        (decimal, decimal, decimal, decimal, decimal) Now(string key)
        {
            var line = Line(snapshot, key);
            return (line.Pending, line.Prepared, line.Cooking, line.Ready, line.Served);
        }
        Assert.Null(Step(snapshot, "a", "pending"));
        Assert.Equal((2, 0, 0, 1, 0), Now("a"));
        Assert.Equal("请先上这桌的凉菜", Step(snapshot, "a", "ready"));
        Assert.Null(Step(snapshot, "a", "ready", reverse: true));
        Assert.Equal((3, 0, 0, 0, 0), Now("a"));
        Assert.NotNull(Step(snapshot, "a", "pending", reverse: true));

        // 改版前已经配好、下锅的，下一步都是出菜
        Move(snapshot, "a", "prepare", 2);
        Assert.Null(_board.Batch(snapshot, new(Guid.NewGuid(), [Portion(snapshot, "a")])));
        Assert.Equal((1, 1, 1, 0, 0), Now("a"));
        foreach (var stage in new[] { "pending", "prepared", "cooking" }) Assert.Null(Step(snapshot, "a", stage));
        Assert.Null(Step(snapshot, "a", "ready", reverse: true));
        Assert.Null(Step(snapshot, "a", "pending"));
        Assert.Equal("各桌状态不一致，不能整行前进", _board.AdvanceRow(snapshot, new(Guid.NewGuid(), "pending", [Portion(snapshot, "b", 10)])));
        for (var i = 0; i < 3; i++) Assert.Null(Step(snapshot, "a", "ready", reverse: true));
        Assert.Null(_board.AdvanceRow(snapshot, new(Guid.NewGuid(), "pending", [Portion(snapshot, "a", 3), Portion(snapshot, "b", 10)])));
        Assert.Equal((0, 0, 0, 3, 0), Now("a"));
        Assert.Equal((0, 0, 0, 10, 0), Now("b"));
        Assert.Empty(_board.View(snapshot).Batches);

        Assert.Null(Step(snapshot, "b", "ready"));
        Assert.Null(Step(snapshot, "b", "served", reverse: true));
        Assert.Equal((0, 0, 0, 10, 0), Now("b"));
    }

    [Fact]
    public void RowTapNeedsEveryTableInTheSameStateAndMovesAllOrNothing()
    {
        var snapshot = Snapshot(Order("c", "A", Dish("cold", "cold")), Order("a", "A", Dish("a", quantity: 2)), Order("b", "B", Dish("b")));
        string? Row(string? stage, params KdsPortion[] portions) => _board.AdvanceRow(snapshot, new(Guid.NewGuid(), stage, portions));
        KdsPortion P(string key, decimal quantity = 1) => Portion(snapshot, key, quantity);
        decimal[] Now(string key)
        {
            var line = Line(snapshot, key);
            return [line.Pending, line.Prepared, line.Cooking, line.Ready, line.Served];
        }

        Assert.NotNull(Row("pending"));
        Assert.NotNull(Row("served", P("b")));
        Assert.NotNull(Row(null, P("b")));
        Assert.NotNull(Row("pending", P("b"), P("b")));
        Assert.NotNull(Row("pending", P("b"), P("cold")));
        Assert.NotNull(Row("pending", P("b"), P("a", 3)));
        Assert.Null(Step(snapshot, "b", "pending"));
        Assert.Equal("各桌状态不一致，不能整行前进", Row("pending", P("a", 2)));
        Assert.Equal("各桌状态不一致，不能整行前进", Row("prepared", P("b")));
        Assert.Equal([2, 0, 0, 0, 0], Now("a"));
        Assert.Equal([0, 1, 0, 0, 0], Now("b"));

        Assert.Null(Step(snapshot, "b", "prepared", reverse: true));
        var command = new KdsRowCommand(Guid.NewGuid(), "pending", [P("a", 2), P("b")]);
        Assert.Null(_board.AdvanceRow(snapshot, command));
        Assert.Null(_board.AdvanceRow(snapshot, command));
        Assert.Equal([0, 2, 0, 0, 0], Now("a"));
        Assert.Equal([0, 1, 0, 0, 0], Now("b"));
        Assert.Null(Row("prepared", P("a", 2), P("b")));
        Assert.Equal(2, Assert.Single(_board.View(snapshot).Batches).Portions.Count);
        Assert.Null(Row("cooking", P("a", 2), P("b")));

        Assert.Equal("请先上这桌的凉菜", Row("ready", P("b"), P("a", 2)));
        Assert.Equal([0, 0, 0, 1, 0], Now("b"));
        foreach (var stage in new[] { "pending", "prepared", "ready" }) Assert.Null(Step(snapshot, "cold", stage));
        Assert.Null(Step(snapshot, "b", "ready")); // 已上菜的桌不影响其他桌
        Assert.Null(Row("ready", P("a", 2)));
        Assert.Equal([0, 0, 0, 0, 2], Now("a"));
    }

    [Fact]
    public void IncompatibleBatchDoesNotPartiallyStart()
    {
        var snapshot = Snapshot(Order("one", "A", Dish("a")),
            Order("two", "B", Dish("b") with { MatchKey = "different" }));
        Move(snapshot, "a", "prepare");
        Move(snapshot, "b", "prepare");
        Assert.NotNull(_board.Batch(snapshot, new(Guid.NewGuid(), [Portion(snapshot, "a"), Portion(snapshot, "b")])));
        Assert.Equal(1, Line(snapshot, "a").Prepared);
        Assert.Empty(_board.View(snapshot).Batches);
    }

    [Fact]
    public async Task SnapshotFiltersOrderAndReturnStatusesAndOmitsPaymentFields()
    {
        using var http = new HttpClient(new CollectorStub());
        var collector = new MeituanCollectorTriggerClient(http, () => new() { url = "http://collector.example", token = "fixture" });
        var source = new KdsSnapshotSource(collector, new ConfigurationBuilder().Build());
        var snapshot = await source.ReadAsync(CancellationToken.None);
        var order = Assert.Single(snapshot.Orders);
        var dishes = order.Dishes;
        Assert.Equal(1700000037456, order.OpenedAt?.ToUnixTimeMilliseconds());
        Assert.Equal("ready", snapshot.State);
        var dish = Assert.Single(dishes);
        Assert.Equal("凉菜", dish.Category);
        Assert.Equal(2, dish.Quantity);
        Assert.True(dish.IsGift);
        Assert.Equal("", dish.Note);
        var payload = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("支付", payload);
        Assert.DoesNotContain("13800000001", payload);
        Assert.DoesNotContain("internal-order", payload);
    }

    [Fact]
    public async Task AddedQuantityAndEditedKitchenNotesKeepExistingProgress()
    {
        using var first = new HttpClient(new CollectorStub("少盐", 2));
        using var later = new HttpClient(new CollectorStub("不要葱", 3));
        var original = await Read(first);
        var updated = await Read(later);
        var firstDish = Assert.Single(Assert.Single(original.Orders).Dishes);
        var changedDish = Assert.Single(Assert.Single(updated.Orders).Dishes);
        Assert.Equal(firstDish.Key, changedDish.Key);
        Assert.NotEqual(firstDish.MatchKey, changedDish.MatchKey);
        Move(original, firstDish.Key, "prepare");
        var line = Line(updated, changedDish.Key);
        Assert.Equal(2, line.Pending);
        Assert.Equal(1, line.Prepared);
        Assert.Empty(line.Completions);

        static Task<KdsSnapshot> Read(HttpClient http)
        {
            var collector = new MeituanCollectorTriggerClient(http, () => new() { url = "http://collector.example", token = "fixture" });
            return new KdsSnapshotSource(collector, new ConfigurationBuilder().Build()).ReadAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ManualRefreshWaitsForCollectorAndSharesTheRoundAcrossScreens()
    {
        var collectorReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new RefreshCollectorStub(collectorReply.Task);
        using var http = new HttpClient(handler);
        var source = RefreshSource(http);
        Assert.Equal("ready", (await source.ReadAsync(CancellationToken.None)).State);

        var first = source.StartRefresh();
        var second = source.StartRefresh();
        Assert.Equal("running", first.State);
        Assert.Equal(first, second);
        Assert.Equal(first, source.GetRefresh(first.Id));
        Assert.Null(source.GetRefresh(Guid.NewGuid()));
        Assert.Single(handler.Queries);
        Assert.Contains("wait=1", handler.Queries[0]);
        Assert.Contains("full_day=1", handler.Queries[0]);

        collectorReply.SetResult(JsonResponse(HttpStatusCode.OK, """{"ok":true}"""));
        var done = await WaitForRefresh(source, first.Id);
        Assert.Equal("completed", done.State);
        Assert.Equal(done, source.StartRefresh());
        await source.ReadAsync(CancellationToken.None);
        Assert.Equal(2, handler.SnapshotReads);
        Assert.Single(handler.Queries);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"ok\":false}", "本轮美团抓取未成功")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"ok\":false,\"error\":\"waiting_login\"}", "美团管家需要重新登录")]
    [InlineData(HttpStatusCode.GatewayTimeout, "{\"ok\":false,\"error\":\"timeout\"}", "等待美团抓取超时")]
    public async Task ManualRefreshReportsCollectorFailure(HttpStatusCode httpStatus, string json, string message)
    {
        using var handler = new RefreshCollectorStub(Task.FromResult(JsonResponse(httpStatus, json)));
        using var http = new HttpClient(handler);
        var source = RefreshSource(http);
        var status = source.StartRefresh();
        status = await WaitForRefresh(source, status.Id);
        Assert.Equal("failed", status.State);
        Assert.Contains(message, status.Message);
    }

    static KdsSnapshotSource RefreshSource(HttpClient http) =>
        new(new MeituanCollectorTriggerClient(http, () => new() { url = "http://collector.example", token = "fixture" }),
            new ConfigurationBuilder().Build());

    static async Task<KdsRefreshStatus> WaitForRefresh(KdsSnapshotSource source, Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (source.GetRefresh(id) is { } status)
        {
            if (status.State != "running") return status;
            await Task.Delay(10, timeout.Token);
        }
        throw new InvalidOperationException("Missing KDS refresh.");
    }

    static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    sealed class RefreshCollectorStub(Task<HttpResponseMessage> reply) : HttpMessageHandler
    {
        public System.Collections.Generic.List<string> Queries { get; } = new();
        public int SnapshotReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                Queries.Add(request.RequestUri!.Query);
                Assert.Equal("/trigger/today", request.RequestUri.AbsolutePath);
                return reply;
            }

            SnapshotReads++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {"ok":true,"orders":[],"last_round_ok":true,"last_successful_round_at":"{{DateTimeOffset.UtcNow:O}}"}
                """));
        }
    }

    sealed class CollectorStub(string remark = "电话13800000001", int count = 2) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var payload = $$$"""
                {"ok":true,"last_round_ok":true,"last_successful_round_at":"{{{DateTimeOffset.UtcNow:O}}}","orders":[
                  {"order_no":"internal-order","table_no":"A","detail":{"orderBase":{"status":200,"orderTime":1700000037456,"comment":"支付"},
                    "itemList":[{"itemNo":"1","name":"黄瓜","cateName":"凉菜","count":{{{count}}},"comment":{{{JsonSerializer.Serialize(remark)}}},"present":1},
                    {"itemNo":"2","name":"退菜","count":1,"retreat":true}]}},
                  {"order_no":"closed","table_no":"B","detail":{"orderBase":{"status":300},
                    "itemList":[{"itemNo":"3","name":"已结账","count":1}]}}
                ]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        }
    }

    KdsSnapshot Snapshot(params KdsOrder[] orders) => new("ready", _captured, orders);
    static KdsOrder Order(string key, string table, params KdsDish[] dishes) => new(key, table, null, dishes);
    static KdsDish Dish(string key, string station = "cook", decimal quantity = 1) =>
        new(key, station == "cold" ? "cold" : "rice", key, "", "", "份", quantity, "", "", false, station);
    KdsTableStatus Table(KdsSnapshot snapshot, string key) =>
        Assert.Single(_board.View(snapshot).Tables, table => table.Key == key);
    KdsDishView Line(KdsSnapshot snapshot, string key) =>
        _board.View(snapshot).Orders.SelectMany(order => order.Dishes).Single(line => line.Dish.Key == key);
    KdsPortion Portion(KdsSnapshot snapshot, string key, decimal quantity = 1) => new(key, quantity, Line(snapshot, key).Version);
    string? Step(KdsSnapshot snapshot, string key, string stage, bool reverse = false) =>
        _board.Move(snapshot, new(Guid.NewGuid(), reverse ? "rollback" : "advance", Portion(snapshot, key), stage));
    void Move(KdsSnapshot snapshot, string key, string action, decimal quantity = 1) =>
        Assert.Null(_board.Move(snapshot, new(Guid.NewGuid(), action, Portion(snapshot, key, quantity))));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
