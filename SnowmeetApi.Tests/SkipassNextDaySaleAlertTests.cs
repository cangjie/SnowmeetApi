using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Ops;
using Xunit;

namespace SnowmeetApi.Tests;

// 每天 07:00 检查今天在售的雪票明天是否依然可售，缺失时通过企业微信应用 1000008「报表」给苍杰和布乖发预警。
public sealed class SkipassNextDaySaleAlertTests
{
    private const string Both = "Snowmeet-CangJie_1|Snowmeet-Buguai";
    private const string Accepted = "{\"errcode\":0,\"errmsg\":\"ok\",\"msgid\":\"m1\"}";

    private sealed class Fake
    {
        public List<MissingSkipass> Missing = new();
        public Func<DateTime, IReadOnlyList<MissingSkipass>>? Query;
        public Func<bool> SendResult = () => true;
        public Func<bool> Already = () => false;
        public string? Receivers = Both;
        public int Queries, LogChecks;
        public readonly List<(string text, string to)> Sent = new();

        public SkipassNextDaySaleAlert Alert() => new(
            day => { Queries++; return Task.FromResult<IReadOnlyList<MissingSkipass>>(Query != null ? Query(day) : Missing); },
            (text, to) => { Sent.Add((text, to)); return Task.FromResult(SendResult()); },
            _ => { LogChecks++; return Task.FromResult(Already()); },
            () => Receivers);
    }

    private static DateTime At(int hour, int minute, int second = 0, int day = 7) => new(2026, 12, day, hour, minute, second);

    // ---------- 触发时间与静默规则 ----------

    [Fact]
    public async Task Nothing_happens_before_seven()
    {
        var f = new Fake
        {
            Missing = new() { new MissingSkipass("万龙", "全雪区日场4小时雪票-11.6", 641) }
        };
        var alert = f.Alert();
        Assert.Equal("not_yet", await alert.TickAsync(At(0, 0)));
        Assert.Equal("not_yet", await alert.TickAsync(At(6, 59, 59)));
        Assert.Equal(0, f.Queries);
        Assert.Equal(0, f.LogChecks);
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task At_seven_when_nothing_missing_it_stays_silent_and_marks_done()
    {
        var f = new Fake();
        var alert = f.Alert();
        Assert.Equal("ok_no_missing", await alert.TickAsync(At(7, 0)));
        Assert.Equal("done", await alert.TickAsync(At(7, 1)));
        Assert.Equal("done", await alert.TickAsync(At(23, 59)));
        Assert.Empty(f.Sent);
        Assert.Equal(1, f.Queries);
        Assert.Equal(1, f.LogChecks);
    }

    [Fact]
    public async Task At_seven_missing_passes_send_one_alert_to_both_receivers()
    {
        var f = new Fake
        {
            Missing = new()
            {
                new MissingSkipass("万龙", "全雪区日场4小时雪票-11.6", 641),
                new MissingSkipass("太舞", "日场1天自带板雪票", 831)
            }
        };
        var alert = f.Alert();
        Assert.Equal("sent", await alert.TickAsync(At(7, 0)));
        var sent = Assert.Single(f.Sent);
        Assert.Equal(Both, sent.to);
        Assert.Equal(
            "【雪票明日可售预警】\n"
            + "今天（12-07）在售，但明天（12-08）无价不可售：\n"
            + "【万龙】\n"
            + "- 全雪区日场4小时雪票-11.6\n\n"
            + "【太舞】\n"
            + "- 日场1天自带板雪票\n"
            + "请及时核对并补充明日价格。\n"
            + "12-07 07:00",
            sent.text);
        Assert.Equal("done", await alert.TickAsync(At(7, 1)));
        Assert.Single(f.Sent);
        Assert.Equal(1, f.Queries);
        Assert.Equal(1, f.LogChecks);
    }

    // ---------- 跨天、补查、重启幂等 ----------

    [Fact]
    public async Task Next_day_resets_state_and_runs_again_at_seven()
    {
        var f = new Fake();
        var alert = f.Alert();
        Assert.Equal("ok_no_missing", await alert.TickAsync(At(7, 0, day: 7)));
        Assert.Equal("not_yet", await alert.TickAsync(At(6, 59, day: 8)));
        f.Missing = new() { new MissingSkipass("万龙", "夜场滑雪票-11.8", 737) };
        Assert.Equal("sent", await alert.TickAsync(At(7, 0, day: 8)));
        var sent = Assert.Single(f.Sent);
        Assert.Contains("今天（12-08）在售，但明天（12-09）", sent.text);
        Assert.Contains("12-08 07:00", sent.text);
    }

    [Fact]
    public async Task Service_starting_later_same_day_still_checks_and_alerts()
    {
        var f = new Fake
        {
            Missing = new() { new MissingSkipass("万龙", "全雪区日场1天雪票-11.6", 639) }
        };
        Assert.Equal("sent", await f.Alert().TickAsync(At(10, 30)));
        Assert.Contains("12-07 10:30", Assert.Single(f.Sent).text);
    }

    [Fact]
    public async Task After_restart_it_does_not_send_twice()
    {
        var f = new Fake
        {
            Already = () => true,
            Missing = new() { new MissingSkipass("万龙", "全雪区日场1天雪票-11.6", 639) }
        };
        var alert = f.Alert();
        Assert.Equal("done", await alert.TickAsync(At(7, 30)));
        Assert.Equal("done", await alert.TickAsync(At(7, 31)));
        Assert.Equal(0, f.Queries);
        Assert.Empty(f.Sent);
        Assert.Equal(1, f.LogChecks);
    }

    [Fact]
    public async Task When_log_cannot_be_read_nothing_is_sent_and_next_tick_recovers()
    {
        var f = new Fake
        {
            Already = () => throw new InvalidOperationException("数据库连不上"),
            Missing = new() { new MissingSkipass("万龙", "全雪区日场1天雪票-11.6", 639) }
        };
        var alert = f.Alert();
        await Assert.ThrowsAsync<InvalidOperationException>(() => alert.TickAsync(At(7, 0)));
        Assert.Empty(f.Sent);
        f.Already = () => false;
        Assert.Equal("sent", await alert.TickAsync(At(7, 1)));
        Assert.Single(f.Sent);
    }

    [Fact]
    public async Task Without_receivers_nothing_is_queried()
    {
        var f = new Fake { Receivers = "  " };
        Assert.Equal("no_receivers", await f.Alert().TickAsync(At(7, 0)));
        Assert.Equal(0, f.Queries);
        Assert.Empty(f.Sent);
    }

    // ---------- 查库异常与发送失败重试 ----------

    [Fact]
    public async Task After_three_query_failures_a_manual_check_notice_is_sent()
    {
        var f = new Fake { Query = _ => throw new InvalidOperationException("DB timeout") };
        var alert = f.Alert();
        Assert.Equal("query_retry", await alert.TickAsync(At(7, 0)));
        Assert.Equal("waiting", await alert.TickAsync(At(7, 0, 30)));
        Assert.Equal("query_retry", await alert.TickAsync(At(7, 1)));
        Assert.Empty(f.Sent);
        Assert.Equal("sent_error_notice", await alert.TickAsync(At(7, 2)));
        var sent = Assert.Single(f.Sent);
        Assert.Equal("【雪票明日可售预警】\n今天检查明日雪票可售状态失败，请手动看一下。\n12-07 07:02", sent.text);
        Assert.Equal("done", await alert.TickAsync(At(7, 3)));
    }

    [Fact]
    public async Task Query_that_recovers_on_second_try_runs_normally()
    {
        int calls = 0;
        var f = new Fake
        {
            Query = _ =>
            {
                calls++;
                if (calls == 1) throw new InvalidOperationException("transient");
                return new List<MissingSkipass> { new MissingSkipass("万龙", "夜场滑雪票-11.8", 737) };
            }
        };
        var alert = f.Alert();
        Assert.Equal("query_retry", await alert.TickAsync(At(7, 0)));
        Assert.Equal("sent", await alert.TickAsync(At(7, 1)));
        Assert.Single(f.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_send_retries_five_minutes_later_with_fresh_query(bool throws)
    {
        var f = new Fake
        {
            Missing = new() { new MissingSkipass("万龙", "夜场滑雪票-11.8", 737) },
            SendResult = throws ? () => throw new InvalidOperationException("企微不可用") : () => false
        };
        var alert = f.Alert();
        Assert.Equal("send_failed", await alert.TickAsync(At(7, 0)));
        Assert.Equal("waiting", await alert.TickAsync(At(7, 4)));
        f.SendResult = () => true;
        Assert.Equal("sent", await alert.TickAsync(At(7, 5)));
        Assert.Equal(2, f.Queries);
        Assert.Equal("done", await alert.TickAsync(At(7, 6)));
    }

    // ---------- web_api_log 去重查询 ----------

    private static WebApiLog Log(DateTime at, string reply, string memo = "下发文本消息", string purpose = SkipassNextDaySaleAlert.Purpose) => new()
    {
        source = "企业微信",
        purpose = purpose,
        memo = memo,
        method = "POST",
        request_url = "https://example.invalid/send",
        header = "",
        payload = "",
        response = reply,
        deal = 1,
        create_date = at
    };

    private static async Task<bool> AlreadySentWith(WebApiLog row, DateTime now)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.webApiLog.Add(row);
        await db.SaveChangesAsync();
        return await SkipassNextDaySaleAlert.AlreadySentAsync(db, now);
    }

    [Fact]
    public async Task Todays_accepted_alert_counts_as_already_sent()
    {
        Assert.True(await AlreadySentWith(Log(At(7, 0, 5), Accepted), At(7, 30)));
    }

    [Theory]
    [InlineData("token")]
    [InlineData("rejected")]
    [InlineData("yesterday")]
    [InlineData("other_purpose")]
    [InlineData("empty")]
    public async Task Other_log_rows_do_not_count_as_already_sent(string kind)
    {
        WebApiLog row = kind switch
        {
            "token" => Log(At(7, 0), Accepted, memo: "获取Token"),
            "rejected" => Log(At(7, 0), "{\"errcode\":81013,\"errmsg\":\"invalid\"}"),
            "yesterday" => Log(At(7, 0, 0, day: 6), Accepted),
            "other_purpose" => Log(At(7, 0), Accepted, purpose: SupplierBalanceDailyReport.Purpose),
            _ => Log(At(7, 0), "")
        };
        Assert.False(await AlreadySentWith(row, At(7, 30)));
    }

    // ---------- SQLite 实体查库逻辑（平日/周末配对、模板 valid=0、南山/隐藏/无效价过滤） ----------

    private static async Task<ApplicationDBContext> CreateSqliteContextAsync(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static void AddPass(
        ApplicationDBContext db,
        int id,
        string resort,
        string name,
        params (DateTime date, double price, int valid)[] prices)
    {
        AddPassWithFlags(db, id, resort, name, type: "雪票", valid: 0, hidden: 0, source: SkipassSaleRules.SOURCE_DHHS, thirdPartyNo: "tp-" + id, prices: prices);
    }

    private static void AddPassWithFlags(
        ApplicationDBContext db,
        int id,
        string resort,
        string name,
        string? type,
        int valid,
        int hidden,
        string? source,
        string? thirdPartyNo,
        params (DateTime date, double price, int valid)[] prices)
    {
        db.product.Add(new Product
        {
            id = id,
            name = name,
            type = type,
            valid = valid,
            hidden = hidden,
            sale_price = 100
        });
        db.skiPassProduct.Add(new SkiPassProduct
        {
            product_id = id,
            resort = resort,
            end_sale_time = new TimeSpan(14, 0, 0),
            rules = "",
            available_days = "",
            unavailable_days = "",
            tags = "",
            source = source,
            third_party_no = thirdPartyNo
        });
        foreach (var (date, price, pValid) in prices)
        {
            db.skipassDailyPrice.Add(new SkipassDailyPrice
            {
                product_id = id,
                third_party_id = "tp-" + id,
                reserve_date = date,
                day_type = "",
                deal_price = price,
                valid = pValid,
                settlementPrice = price,
                salePrice = price,
                marketPrice = price
            });
        }
    }

    [Fact]
    public async Task Single_sku_with_product_valid_zero_detects_missing_tomorrow_and_ignores_available()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await using var db = await CreateSqliteContextAsync(conn);
        var dToday = new DateTime(2026, 12, 7);
        var dTomorrow = new DateTime(2026, 12, 8);

        // product.valid = 0（线上克隆模板 656 就是 0），必须照常检查
        AddPass(db, 641, "万龙", "【万龙】全雪区日场4小时雪票-11.6", (dToday, 379, 1));
        AddPass(db, 639, "万龙", "【万龙】全雪区日场1天雪票-11.6", (dToday, 489, 1), (dTomorrow, 489, 1));
        await db.SaveChangesAsync();

        var missing = await SkipassNextDaySaleAlert.FindMissingTomorrowAsync(db, dToday);
        var m = Assert.Single(missing);
        Assert.Equal("万龙", m.Resort);
        Assert.Equal("全雪区日场4小时雪票-11.6", m.DisplayName);
        Assert.Equal(641, m.SampleProductId);
    }

    [Fact]
    public async Task Weekday_and_weekend_split_skus_do_not_false_positive_across_fri_sat_and_sun_mon()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await using var db = await CreateSqliteContextAsync(conn);

        var fri = new DateTime(2026, 12, 11);
        var sat = new DateTime(2026, 12, 12);
        var sun = new DateTime(2026, 12, 13);
        var mon = new DateTime(2026, 12, 14);

        // 富龙平日/周末（周日->周一、周五->周六都配对齐全）
        AddPass(db, 795, "富龙", "【富龙】平日日场1天自带板雪票", (fri, 505, 1), (mon, 505, 1));
        AddPass(db, 796, "富龙", "【富龙】周末日场1天自带板雪票", (sat, 617, 1), (sun, 617, 1));

        // 太舞平日有周五，周末缺周六 -> 真正缺失，周五应预警
        AddPass(db, 831, "太舞", "【太舞】平日日场1天自带板雪票", (fri, 286, 1), (mon, 286, 1));
        AddPass(db, 834, "太舞", "【太舞】周末日场1天自带板雪票", (sun, 378, 1));
        await db.SaveChangesAsync();

        // 周五检查周六：富龙不误报，太舞报错（太舞周末1天周六无价）
        var friMissing = await SkipassNextDaySaleAlert.FindMissingTomorrowAsync(db, fri);
        var fm = Assert.Single(friMissing);
        Assert.Equal("太舞", fm.Resort);
        Assert.Equal("日场1天自带板雪票", fm.DisplayName);

        // 周日检查周一：富龙、太舞都由平日 SKU 接续，零误报
        var sunMissing = await SkipassNextDaySaleAlert.FindMissingTomorrowAsync(db, sun);
        Assert.Empty(sunMissing);
    }

    [Fact]
    public async Task Season_pass_variants_like_xian_pingri_shiyong_are_not_collapsed()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await using var db = await CreateSqliteContextAsync(conn);
        var dToday = new DateTime(2026, 12, 7);
        var dTomorrow = new DateTime(2026, 12, 8);

        AddPass(db, 732, "万龙", "【万龙预售2026-27】夜场3次卡(不含雪具)限平日使用", (dToday, 600, 1));
        AddPass(db, 733, "万龙", "【万龙预售2026-27】夜场3次卡(不含雪具)全雪季通用", (dToday, 700, 1), (dTomorrow, 700, 1));
        await db.SaveChangesAsync();

        var missing = await SkipassNextDaySaleAlert.FindMissingTomorrowAsync(db, dToday);
        var m = Assert.Single(missing);
        Assert.Equal(732, m.SampleProductId);
        Assert.Contains("限平日使用", m.DisplayName);
    }

    [Fact]
    public async Task Excludes_nanshan_hidden_non_sellable_and_invalid_or_zero_prices_and_orders_resorts()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await using var db = await CreateSqliteContextAsync(conn);
        var dToday = new DateTime(2026, 12, 7);
        var dTomorrow = new DateTime(2026, 12, 8);

        AddPass(db, 101, "南山", "【南山】日场雪票", (dToday, 300, 1));
        AddPassWithFlags(db, 102, "万龙", "【万龙】已隐藏雪票", "雪票", 0, 1, SkipassSaleRules.SOURCE_DHHS, "tp-102", (dToday, 300, 1));
        AddPassWithFlags(db, 103, "万龙", "【万龙】无第三方号", "雪票", 0, 0, SkipassSaleRules.SOURCE_DHHS, "  ", (dToday, 300, 1));
        AddPassWithFlags(db, 104, "万龙", "【万龙】其他来源", "雪票", 0, 0, "未知渠道", "tp-104", (dToday, 300, 1));
        AddPass(db, 105, "万龙", "【万龙】今日有效价为0", (dToday, 0, 1));
        AddPass(db, 106, "万龙", "【万龙】今日已失效", (dToday, 300, 0));
        AddPass(db, 107, "万龙", "【万龙】明日价格失效算缺失", (dToday, 300, 1), (dTomorrow, 300, 0));
        AddPass(db, 108, "云顶", "【云顶】平日日场1天自带板雪票", (dToday, 328, 1));
        AddPass(db, 109, "富龙", "【富龙】平日夜场自带板雪票", (dToday, 277, 1));
        AddPass(db, 110, "太舞", "【太舞】平日日场4小时自带板雪票", (dToday, 196, 1));
        await db.SaveChangesAsync();

        var missing = await SkipassNextDaySaleAlert.FindMissingTomorrowAsync(db, dToday);
        Assert.Equal(new[] { "万龙", "富龙", "云顶", "太舞" }, missing.Select(x => x.Resort).ToArray());
        Assert.Equal(107, missing[0].SampleProductId);
    }

    // ---------- 字节长度上限与生产接线 ----------

    [Fact]
    public void Format_caps_utf8_bytes_below_wecom_2048_limit()
    {
        var items = Enumerable.Range(1, 60)
            .Select(i => new MissingSkipass("万龙", $"全雪区日场超长测试雪票名称第{i}款自带板含保险", 1000 + i))
            .ToList();
        string msg = SkipassNextDaySaleAlert.Format(new DateTime(2026, 12, 7), new DateTime(2026, 12, 8), items, At(7, 0));
        Assert.True(Encoding.UTF8.GetByteCount(msg) <= 2048);
        Assert.Contains("...等共 60 款未全部列出", msg);
        Assert.Contains("请及时核对并补充明日价格。", msg);
    }

    private static IConfiguration TestConfig() => new ConfigurationBuilder().AddInMemoryCollection(
        new[] { "AppId", "AppSecret", "OriginalId", "token", "TiktokDomain", "TiktokAppId", "TiktokAppSecret" }
            .ToDictionary(k => "Settings:" + k, k => (string?)("test-" + k))).Build();

    [Fact]
    public async Task Production_wiring_reads_todays_record_from_database()
    {
        string file = Path.Combine(Path.GetTempPath(), "skipass-alert-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
                .UseSqlite($"Data Source={file};Pooling=False").Options))
            {
                await db.Database.EnsureCreatedAsync();
                db.webApiLog.Add(Log(At(7, 0, 5), Accepted));
                await db.SaveChangesAsync();
            }
            var services = new ServiceCollection();
            services.AddDbContext<ApplicationDBContext>(o => o.UseSqlite($"Data Source={file};Mode=ReadOnly;Pooling=False"));
            services.AddSingleton(TestConfig());
            await using var provider = services.BuildServiceProvider();
            var alert = SkipassNextDaySaleAlert.Create(provider.GetRequiredService<IServiceScopeFactory>());
            Assert.Equal("done", await alert.TickAsync(At(7, 30)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Job_is_registered_only_when_background_jobs_are_on()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Startup.cs"))) folder = folder.Parent;
        Assert.NotNull(folder);
        string line = Assert.Single(File.ReadAllLines(Path.Combine(folder!.FullName, "Startup.cs")),
            l => l.Contains("SkipassNextDaySaleAlertJob"));
        Assert.StartsWith("if (!backgroundJobsOff) services.AddHostedService<", line.Trim());
    }
}
