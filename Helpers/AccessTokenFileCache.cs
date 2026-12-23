using System;
using System.Globalization;
using System.IO;

namespace SnowmeetApi.Helpers
{
    /// <summary>
    /// 微信 access_token 的本地文件缓存（<c>MiniAppHelperController.GetAccessToken</c> 用）。
    /// 文件格式不变：两行，第一行 token，第二行取到它时的毫秒时间戳（同 <c>Util.GetLongTimeStamp(DateTime.Now)</c>，本机时间）。
    ///
    /// 2026-12-23 查明：12-15 14:24 有两个请求同时发现缓存过期，各自向微信取了新 token，并用「追加」方式写文件，
    /// 文件被写成三行、第二行是「时间戳 + 另一个 token」。旧代码读到这个文件就在 <c>long.Parse</c> 抛 FormatException，
    /// 而且抛在「过期就删掉重取」之前，文件永远不会自愈：小程序码（分享二维码等）、订阅消息、每天 11:30 的多呆餐券提醒
    /// 连续失败 8 天，直到人工删掉文件。
    ///
    /// 这里的做法：
    /// 1. 进程内加锁，并发的调用只会有一个去取 token，其余读到刚写好的缓存；
    /// 2. 覆盖写（先写临时文件再替换），不再追加；
    /// 3. 读到任何不符合格式的内容（行数不对、时间戳不是数字、token 为空、时间在未来、超过一小时）一律当缓存失效，
    ///    删掉重取，不抛异常，错误信息里也不会带出 token。
    /// </summary>
    public static class AccessTokenFileCache
    {
        /// <summary>缓存新鲜度：拿到超过这么多秒就重新取（微信 token 有效期 2 小时）。</summary>
        public const int MaxAgeSeconds = 3600;

        private static readonly object Gate = new object();

        /// <summary>
        /// 读缓存；没有、过期或损坏就调用 <paramref name="fetch"/> 取新的并写回缓存。取不到返回空字符串，不写缓存。
        /// </summary>
        /// <param name="path">缓存文件路径。</param>
        /// <param name="forceRefresh">丢掉本地缓存、重新取（调用方遇到 token 类错误时用）。</param>
        /// <param name="fetch">向微信要新 token，失败返回空字符串。</param>
        /// <param name="now">当前时间，测试用，默认 <see cref="DateTime.Now"/>。</param>
        public static string GetOrFetch(string path, bool forceRefresh, Func<string> fetch, DateTime? now = null)
        {
            lock (Gate)
            {
                if (forceRefresh) TryDelete(path);
                long nowMs = ToMillis(now ?? DateTime.Now);
                string cached = TryReadFresh(path, nowMs);
                if (cached.Length > 0) return cached;

                // 到这里：没有文件，或文件过期 / 损坏，先清掉再取
                TryDelete(path);
                string token = (fetch() ?? "").Trim();
                if (token.Length == 0) return "";
                TryWrite(path, token, nowMs);
                return token;
            }
        }

        /// <summary>和 <c>Util.GetLongTimeStamp</c> 同一算法（本机时间减 1970-01-01 的毫秒数），保证新旧写入的文件互相读得懂。</summary>
        public static long ToMillis(DateTime time)
        {
            return Convert.ToInt64((time - new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalMilliseconds);
        }

        private static string TryReadFresh(string path, long nowMs)
        {
            try
            {
                if (!File.Exists(path)) return "";
                string[] lines = File.ReadAllText(path).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length != 2) return "";
                string token = lines[0].Trim();
                if (token.Length == 0) return "";
                if (!long.TryParse(lines[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long savedMs)) return "";
                long ageMs = nowMs - savedMs;
                if (ageMs < 0 || ageMs > MaxAgeSeconds * 1000L) return "";
                return token;
            }
            catch
            {
                return "";
            }
        }

        private static void TryWrite(string path, string token, long nowMs)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, token + "\r\n" + nowMs.ToString(CultureInfo.InvariantCulture));
                File.Move(temp, path, true);
            }
            catch
            {
                // 缓存写不进去不影响本次使用（token 已经拿到了），下次再取
                try { File.Delete(temp); } catch { }
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
