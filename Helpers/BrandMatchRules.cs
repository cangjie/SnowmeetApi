using System;
using System.Linq;
using System.Text;

namespace SnowmeetApi.Helpers;

/// <summary>
/// 认品牌的文字规则（设计五之 2）。回填脚本 snowmeet_ai_doc/sql/2026-11-30_brand_id_backfill.sql 用同一套，改一处要同步另一处。
/// 去首尾空格一律只去半角空格，和 SQL 的 LTRIM / RTRIM 一致。所有方法对任何输入都不抛异常。
/// </summary>
public static class BrandMatchRules
{
    // brand_list 的英文名、中文名都是 varchar(50)
    private const int NameBytes = 50;
    private static readonly string[] Placeholders = { "未知", "未知品牌", "新增品牌", "无" };

    public static bool IsSkiType(string? equipment)
    {
        string type = (equipment ?? "").Trim(' ');
        return type == "单板" || type == "双板";
    }

    /// <summary>占位文字（只看第一个「/」之前）。没填不算占位。</summary>
    public static bool IsPlaceholder(string? brandText)
    {
        string head = Head(brandText);
        return head.StartsWith("请选择", StringComparison.Ordinal) || Placeholders.Contains(head);
    }

    /// <summary>认品牌用的英文部分；没填、占位、没有这一部分时为 null。</summary>
    public static string? EnglishName(string? brandText)
    {
        string head = Head(brandText);
        return head.Length == 0 || IsPlaceholder(brandText) ? null : head;
    }

    /// <summary>把认不出的品牌文字拆成新品牌的英文名、中文名；放不进品牌表或没有可用的英文名时为 null。</summary>
    public static (string English, string Chinese)? SplitForCreate(string? brandText)
    {
        string? english = EnglishName(brandText);
        if (english == null) return null;
        var parts = brandText!.Split('/');
        string chinese = parts.Length > 1 ? parts[1].Trim(' ') : "";
        // 旧前端拼接时留下的空值字样
        if (chinese.Equals("null", StringComparison.OrdinalIgnoreCase) || chinese.Equals("undefined", StringComparison.OrdinalIgnoreCase))
            chinese = "";
        if (ByteLength(english) > NameBytes || ByteLength(chinese) > NameBytes) return null;
        return (english, chinese);
    }

    /// <summary>按生产库 varchar 的占用算长度：英文数字 1 字节，其他 2 字节。</summary>
    public static int ByteLength(string value) => value.Sum(c => c <= 0x7F ? 1 : 2);

    /// <summary>截到不超过 maxBytes 字节，不切开一个字。</summary>
    public static string? Truncate(string? value, int maxBytes)
    {
        if (value == null) return null;
        var kept = new StringBuilder();
        int used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            // 超出基本平面的字符在 UTF-16 里占两个单元，按两个单元算
            used += rune.IsAscii ? 1 : 2 * rune.Utf16SequenceLength;
            if (used > maxBytes) break;
            kept.Append(rune.ToString());
        }
        return kept.ToString();
    }

    private static string Head(string? brandText) => (brandText ?? "").Split('/')[0].Trim(' ');
}
