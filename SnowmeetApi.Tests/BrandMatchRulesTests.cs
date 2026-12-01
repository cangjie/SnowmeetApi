using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Tests;

/// <summary>认品牌的规则（设计三）：单双板各认各的，英文取第一个斜杠之前，现名优先于旧名字。</summary>
public class BrandMatchRulesTests
{
    private static Brand B(int id, string type, string name, string cn = "")
        => new() { id = id, brand_type = type, brand_name = name, chinese_name = cn };
    private static BrandAlias A(string type, string alias, int brandId)
        => new() { brand_type = type, alias_name = alias, brand_id = brandId };

    private static readonly BrandCatalog C = new(new[]
    {
        B(1, "单板", "Burton", "伯顿"), B(2, "双板", "Atomic", "阿托米克"), B(3, "双板", " Volkl "),
        B(4, "单板", "Korua"), B(5, "单板", "未知"), B(7, "单板", "Ride"), B(8, "单板", " Ride"),
    }, new[] { A("单板", "Kobua", 4), A("单板", "koyua", 4), A("单板", "Burton", 4) });

    [Theory]
    [InlineData("单板", "Burton/伯顿", 1)]      // 现名优先于同名旧名字
    [InlineData("单板", "  BURTON /随便什么", 1)]
    [InlineData(" 单板 ", "burton/undefined", 1)]
    [InlineData("双板", "Volkl/沃克", 3)]
    [InlineData("单板", "Ride", 7)]             // 去空格后重名取 ID 小的
    [InlineData("单板", "KOBUA/科", 4)]          // 旧名字
    public void 认得出(string equipment, string brand, int expected)
        => Assert.Equal(expected, C.Resolve(equipment, brand)?.id);

    [Theory]
    [InlineData("双板", "Burton/伯顿")]       // 不跨类型
    [InlineData("双板", "Kobua")]             // 旧名字也不跨类型
    [InlineData("单板", "Burtin")]            // 不猜相似拼写
    [InlineData("单板", "Burton／伯顿")]      // 全角斜杠不当分隔符
    [InlineData("雪鞋", "Burton")]
    [InlineData(null, "Burton")]
    [InlineData("单板", null)]
    [InlineData("单板", "   ")]
    [InlineData("单板", "/伯顿")]
    [InlineData("单板", "请选择。。。")]
    [InlineData("单板", "请选择...")]
    [InlineData("单板", "未知")]              // 品牌表里即使有同名条目也不认
    [InlineData("单板", "未知品牌")]
    [InlineData("单板", "新增品牌")]
    [InlineData("单板", "无/无")]
    public void 认不出(string? equipment, string? brand) => Assert.Null(C.Resolve(equipment, brand));

    [Theory]
    [InlineData("NewSki/新雪板", "NewSki", "新雪板")]
    [InlineData("xx/null", "xx", "")]
    [InlineData("xx/Undefined", "xx", "")]
    [InlineData("cloud/", "cloud", "")]
    [InlineData("cloud", "cloud", "")]
    [InlineData(" xx / 中 /多", "xx", "中")]
    public void 拆出新品牌的中英文(string text, string english, string chinese)
        => Assert.Equal((english, chinese), BrandMatchRules.SplitForCreate(text));

    [Fact]
    public void 拆不出新品牌()
    {
        foreach (string? text in new[] { null, "", "   ", "/中", "请选择...", "无/无", new string('a', 51), "ok/" + new string('中', 26) })
            Assert.Null(BrandMatchRules.SplitForCreate(text));
        // 刚好 50 字节可以
        Assert.NotNull(BrandMatchRules.SplitForCreate(new string('a', 50) + "/" + new string('中', 25)));
    }

    [Fact]
    public void 按字节截断不切开汉字()
    {
        Assert.Equal(4, BrandMatchRules.ByteLength("Ab阿"));
        Assert.Equal("阿阿", BrandMatchRules.Truncate("阿阿阿", 5));
        Assert.Equal("abc", BrandMatchRules.Truncate("abc", 5));
        Assert.Null(BrandMatchRules.Truncate(null, 5));
    }

    [Fact]
    public void 任何输入都不抛异常()
    {
        foreach (string? text in new[] { null, "", " ", "/", "//", "／", "'; DROP TABLE care;--", new string('x', 5000), "\0", "😀/😀" })
        {
            _ = BrandMatchRules.IsSkiType(text);
            _ = BrandMatchRules.IsPlaceholder(text);
            _ = BrandMatchRules.EnglishName(text);
            _ = BrandMatchRules.SplitForCreate(text);
            _ = BrandMatchRules.Truncate(text, 0);
            _ = BrandMatchRules.Truncate(text, 3);
            _ = C.Resolve(text, text);
            _ = C.SameBrand(text, text, null);
            _ = C.Canonical(text, null, text, null);
        }
    }

    [Theory]
    [InlineData("单板", "Burton", "burton/伯顿", true)]
    [InlineData("单板", "koyua", "Korua", true)]
    [InlineData("单板", null, "", true)]
    [InlineData("单板", "老牌子", "老牌子 ", true)]
    [InlineData("单板", "Burton", "Ride", false)]
    [InlineData("单板", "Burton", "", false)]
    [InlineData("雪鞋", "Burton", "burton/伯顿", false)]
    public void 同一个品牌(string equipment, string? a, string? b, bool expected)
    {
        Assert.Equal(expected, C.SameBrand(equipment, a, b));
        Assert.Equal(expected, C.SameBrand(equipment, b, a));
    }

    [Theory]
    // 参数顺序：现在的类型、原来的类型、原来的文字、传来的文字、期望
    [InlineData("单板", "单板", "Korua", "Kobua", "Korua")]                 // 同一个品牌的旧写法：保持原值
    [InlineData("单板", "单板", "Ride", "burton", "Burton/伯顿")]           // 换了品牌：用现在的显示名
    [InlineData("单板", "单板", null, "", null)]                            // 空对空：保持原值
    [InlineData("单板", "双板", "Burton/伯顿", "burton", "Burton/伯顿")]    // 换了类型：按新类型认
    [InlineData("双板", "单板", "Burton/伯顿", "burton", "burton")]         // 换了类型、新类型认不出：照传来的
    [InlineData("单板", "单板", "Ride", "新牌/新", "新牌/新")]               // 认不出的新牌子照传来的
    public void 改没改按品牌算(string equipment, string originalEquipment, string? originalText, string? incoming, string? expected)
        => Assert.Equal(expected, C.Canonical(equipment, originalEquipment, originalText, incoming));

    [Fact]
    public void 按品牌搜含旧名字()
    {
        Assert.Equal(new[] { 1 }, C.SearchIds("伯"));
        Assert.Equal(new[] { 4 }, C.SearchIds("koyu"));
        Assert.Equal(new[] { 4 }, C.SearchIds("ORUA"));
        Assert.Empty(C.SearchIds("没有"));
    }

    [Fact]
    public void 按编号取名字()
    {
        Assert.Equal("Burton/伯顿", C.Display(1, "旧文字"));
        Assert.Equal("旧文字", C.Display(999, "旧文字"));
        Assert.Null(C.Display(null, null));
    }

    [Fact]
    public void 新增进清单的品牌马上认得出()
    {
        var catalog = new BrandCatalog(Array.Empty<Brand>(), Array.Empty<BrandAlias>());
        catalog.Add(B(30, "双板", "NewSki", "新雪板"));
        Assert.Equal(30, catalog.Resolve("双板", "newski")?.id);
        Assert.Equal("NewSki/新雪板", catalog.Display(30, null));
    }
}
