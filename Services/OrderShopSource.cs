#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowmeetApi.Services;

/// <summary>小程序开单时上报的门店来源；以 JSON 存进 core_data_mod_log.current_value。</summary>
public class OrderShopSource
{
    public const string TABLE = "order", FIELD = "shop_source";
    public static readonly string[] Sources = { "自动识别", "手动选择", "自动兜底" };

    public string? shop { get; set; }
    public string? source { get; set; }
    public string? autoShop { get; set; }
    public string? reason { get; set; }
    public string? platform { get; set; }
    public long? waitMs { get; set; }
    public List<Beacon>? beacons { get; set; }

    public class Beacon
    {
        public string? shop { get; set; }
        public double? rssi { get; set; }
        public double? max { get; set; }
        public int? count { get; set; }
        public string? match { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 中文直接可读
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // 列是 varchar(4000)，中文占 2 字节：逐项限长，保证总长装得下
    private static string? Cut(string? value, int max) => value == null || value.Length <= max ? value : value[..max];

    public string ToLogValue(string? orderShop) => JsonSerializer.Serialize(new
    {
        source,
        shop = Cut(shop, 30),
        orderShop = Cut(orderShop, 30),
        autoShop = Cut(autoShop, 30),
        reason = Cut(reason, 50),
        platform = Cut(platform, 20),
        waitMs,
        beacons = (beacons ?? new()).Where(b => b != null).Take(8)
            .Select(b => new { shop = Cut(b.shop, 30), b.rssi, b.max, b.count, match = Cut(b.match, 70) })
    }, Json);
}
