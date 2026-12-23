using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnowmeetApi.Helpers;
using Xunit;

namespace SnowmeetApi.Tests;

// 微信 access_token 文件缓存（2026-12-23）。起因：12-15 14:24 两个请求同时发现缓存过期、都用「追加」写文件，
// 文件被写成三行（第二行是「时间戳 + 另一个 token」），旧代码读它时 long.Parse 抛 FormatException，
// 而且抛在「过期就删掉重取」之前——文件不会自愈，小程序码、订阅消息、多呆餐券提醒连续失败 8 天。
public sealed class AccessTokenFileCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "token-cache-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private static readonly DateTime Now = new DateTime(2026, 12, 23, 21, 0, 0);

    public AccessTokenFileCacheTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "access_token.official_account");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Line(string token, DateTime savedAt) => token + "\r\n" + AccessTokenFileCache.ToMillis(savedAt);

    private string[] Lines() => File.ReadAllText(_path).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

    private sealed class Counter
    {
        public int Calls;
        public string Token = "NEW_TOKEN";
        public string Fetch() { Interlocked.Increment(ref Calls); return Token; }
    }

    [Fact]
    public void A_fresh_cache_is_returned_without_calling_wechat()
    {
        File.WriteAllText(_path, Line("CACHED", Now.AddMinutes(-30)));
        var c = new Counter();

        Assert.Equal("CACHED", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.Equal(0, c.Calls);
    }

    [Fact]
    public void A_missing_cache_fetches_once_and_writes_two_clean_lines()
    {
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));

        Assert.Equal(1, c.Calls);
        Assert.Equal(new[] { "NEW_TOKEN", AccessTokenFileCache.ToMillis(Now).ToString() }, Lines());
        // 写出来的缓存下一次直接命中
        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now.AddMinutes(10)));
        Assert.Equal(1, c.Calls);
    }

    [Fact]
    public void An_expired_cache_is_replaced()
    {
        File.WriteAllText(_path, Line("OLD", Now.AddSeconds(-AccessTokenFileCache.MaxAgeSeconds - 1)));
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));

        Assert.Equal(1, c.Calls);
        Assert.Equal("NEW_TOKEN", Lines()[0]);
        Assert.Equal(2, Lines().Length);
    }

    [Fact]
    public void The_exact_file_shape_that_broke_production_heals_itself()
    {
        // 线上 12-15 14:24:56 写坏的形状：第一行 token1；第二行 = 时间戳 + token2（粘在一起）；第三行 = 时间戳
        long ts = AccessTokenFileCache.ToMillis(Now.AddMinutes(-5));
        File.WriteAllText(_path, "110_aaaaaaaaaaaaaaaaaaaaaaaa\r\n" + ts + "110_bbbbbbbbbbbbbbbbbbbbbbbb\r\n" + ts);
        Assert.False(long.TryParse(Lines()[1], out _)); // 旧代码就是在这里 long.Parse 抛 FormatException
        var c = new Counter();

        string token = null!;
        var ex = Record.Exception(() => token = AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));

        Assert.Null(ex);
        Assert.Equal("NEW_TOKEN", token);
        Assert.Equal(1, c.Calls);
        Assert.Equal(new[] { "NEW_TOKEN", AccessTokenFileCache.ToMillis(Now).ToString() }, Lines());
    }

    [Theory]
    [InlineData("")]
    [InlineData("only-a-token-no-time")]
    [InlineData("TOKEN\r\nnot-a-number")]
    [InlineData("TOKEN\r\n-5")]
    [InlineData("\r\n123456")]
    [InlineData("TOKEN\r\n123456\r\nextra")]
    [InlineData("TOKEN\r\n99999999999999999999999")]
    public void Any_malformed_file_is_discarded_and_refetched_without_throwing(string content)
    {
        File.WriteAllText(_path, content);
        var c = new Counter();

        string token = null!;
        var ex = Record.Exception(() => token = AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));

        Assert.Null(ex);
        Assert.Equal("NEW_TOKEN", token);
        Assert.Equal(1, c.Calls);
        Assert.Equal(2, Lines().Length);
    }

    [Fact]
    public void A_file_with_a_fresh_timestamp_but_extra_lines_is_still_treated_as_corrupt()
    {
        // 并发追加写出的文件，第一对 token + 时间戳可能恰好是新的，但多出来的行说明文件已经不可信
        File.WriteAllText(_path, Line("FIRST", Now.AddMinutes(-1)) + "\r\n" + "SECOND\r\n" + AccessTokenFileCache.ToMillis(Now));
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.Equal(1, c.Calls);
        Assert.Equal(2, Lines().Length);
    }

    [Fact]
    public void A_timestamp_in_the_future_is_not_trusted()
    {
        File.WriteAllText(_path, Line("FROM_THE_FUTURE", Now.AddHours(3)));
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.Equal(1, c.Calls);
    }

    [Fact]
    public void A_cache_older_than_about_25_days_is_expired_not_wrapped_around()
    {
        // 旧代码把毫秒差强转 int，超过约 24.8 天会溢出，可能把很旧的缓存当成新的
        File.WriteAllText(_path, Line("ANCIENT", Now.AddDays(-30)));
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.Equal(1, c.Calls);
    }

    [Fact]
    public void Force_refresh_drops_a_fresh_cache()
    {
        File.WriteAllText(_path, Line("CACHED", Now.AddMinutes(-1)));
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(_path, true, c.Fetch, Now));

        Assert.Equal(1, c.Calls);
        Assert.Equal("NEW_TOKEN", Lines()[0]);
    }

    [Fact]
    public void When_wechat_gives_nothing_the_result_is_empty_and_no_cache_is_written()
    {
        var c = new Counter { Token = "" };

        Assert.Equal("", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.False(File.Exists(_path));

        Assert.Equal("", AccessTokenFileCache.GetOrFetch(_path, false, () => null!, Now));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void A_failed_fetch_does_not_leave_a_corrupt_file_behind()
    {
        File.WriteAllText(_path, "garbage\r\nmore garbage\r\n1");
        var c = new Counter { Token = "" };

        Assert.Equal("", AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now));
        Assert.False(File.Exists(_path)); // 坏文件已清掉，下次调用重新取
    }

    [Fact]
    public void An_unwritable_cache_location_still_returns_the_token()
    {
        string bad = Path.Combine(_dir, "no-such-dir", "access_token.official_account");
        var c = new Counter();

        Assert.Equal("NEW_TOKEN", AccessTokenFileCache.GetOrFetch(bad, false, c.Fetch, Now));
        Assert.Equal(1, c.Calls);
    }

    [Fact]
    public void Concurrent_callers_fetch_once_and_leave_a_valid_file()
    {
        // 复现 12-15 的并发：很多线程同时遇到「没有缓存」。旧代码每个线程各取一次、各追加一次。
        var c = new Counter();
        var gate = new ManualResetEventSlim(false);
        var results = new List<string>();
        var tasks = Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            string t = AccessTokenFileCache.GetOrFetch(_path, false, () => { Thread.Sleep(30); return c.Fetch(); }, Now);
            lock (results) results.Add(t);
        })).ToArray();

        gate.Set();
        Task.WaitAll(tasks);

        Assert.Equal(1, c.Calls);
        Assert.Equal(24, results.Count);
        Assert.All(results, t => Assert.Equal("NEW_TOKEN", t));
        Assert.Equal(new[] { "NEW_TOKEN", AccessTokenFileCache.ToMillis(Now).ToString() }, Lines());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void The_written_file_keeps_the_legacy_two_line_format_with_crlf()
    {
        var c = new Counter();
        AccessTokenFileCache.GetOrFetch(_path, false, c.Fetch, Now);

        Assert.Equal("NEW_TOKEN\r\n" + AccessTokenFileCache.ToMillis(Now), File.ReadAllText(_path));
    }

    [Fact]
    public void The_timestamp_uses_the_same_algorithm_as_Util()
    {
        DateTime t = new DateTime(2026, 12, 15, 14, 24, 56, 849);
        Assert.Equal(Util.GetLongTimeStamp(t), AccessTokenFileCache.ToMillis(t).ToString());
    }
}
