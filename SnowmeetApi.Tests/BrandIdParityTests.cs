using System.Text;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using Xunit.Abstractions;

namespace SnowmeetApi.Tests;

public sealed class BrandParityFactAttribute : FactAttribute
{
    public BrandParityFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BRAND_PARITY_FILE")))
            Skip = "给了数据库导出文件（环境变量 BRAND_PARITY_FILE）时才核对";
    }
}

/// <summary>
/// 回填脚本在数据库里认品牌，后端用 BrandCatalog.Resolve 认：两边对同一批写法必须认出同一个品牌。
/// 导出文件一行一条，列用 | 分开。名字是 UTF-16LE 的十六进制（避开导出时的字符集转换），空值是空串。
///   B|品牌ID|类型|英文名
///   A|品牌ID|类型|旧名字
///   P|类型|品牌文字|数据库认出的ID或空|N（靠现名认出）、A（靠旧名字认出）或空
///   N|前面的行数        末行；对不上说明输出被截断了
/// </summary>
public class BrandIdParityTests
{
    private readonly ITestOutputHelper _output;

    public BrandIdParityTests(ITestOutputHelper output) { _output = output; }

    [BrandParityFact]
    public void 数据库脚本和后端认出同一个品牌()
    {
        var lines = File.ReadAllLines(Environment.GetEnvironmentVariable("BRAND_PARITY_FILE")!)
            .Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        Assert.NotEmpty(lines);
        Assert.True(lines[^1] == "N|" + (lines.Count - 1),
            $"末行应该是 N|{lines.Count - 1}，实际是「{lines[^1]}」：输出被截断，或者混进了别的内容");

        var brands = new List<Brand>();
        var aliases = new List<BrandAlias>();
        var records = new List<(string Type, string Text, int? SqlId, string Via, int Line)>();
        for (int i = 0; i < lines.Count - 1; i++)
        {
            string[] part = lines[i].Split('|');
            try
            {
                switch (part[0])
                {
                    case "B" when part.Length == 4:
                        brands.Add(new Brand { id = int.Parse(part[1]), brand_type = Text(part[2]), brand_name = Text(part[3]) });
                        break;
                    case "A" when part.Length == 4:
                        aliases.Add(new BrandAlias { id = i + 1, brand_id = int.Parse(part[1]), brand_type = Text(part[2]), alias_name = Text(part[3]) });
                        break;
                    case "P" when part.Length == 5 && part[4] is "N" or "A" or "" && (part[3] == "") == (part[4] == ""):
                        records.Add((Text(part[1]), Text(part[2]), part[3] == "" ? null : int.Parse(part[3]), part[4], i + 1));
                        break;
                    default:
                        Assert.Fail($"第 {i + 1} 行格式不对：{lines[i]}");
                        break;
                }
            }
            catch (FormatException ex)
            {
                Assert.Fail($"第 {i + 1} 行读不出来（{ex.Message}）：{lines[i]}");
            }
        }

        Assert.NotEmpty(brands);
        Assert.NotEmpty(records);
        Assert.True(records.Any(r => r.Via == "A"), "没有一条是靠旧名字认出的：旧名字这条路没被核对到");

        var catalog = new BrandCatalog(brands, aliases);
        var different = records
            .Select(r => (r, Api: catalog.Resolve(r.Type, r.Text)?.id))
            .Where(x => x.Api != x.r.SqlId)
            .Select(x => $"第 {x.r.Line} 行 类型「{x.r.Type}」写法「{x.r.Text}」：数据库={x.r.SqlId?.ToString() ?? "认不出"}，后端={x.Api?.ToString() ?? "认不出"}")
            .ToList();
        _output.WriteLine($"品牌 {brands.Count}，旧名字 {aliases.Count}，核对的写法组合 {records.Count}：" +
            $"现名认出 {records.Count(r => r.Via == "N")}，旧名字认出 {records.Count(r => r.Via == "A")}，认不出 {records.Count(r => r.Via == "")}；不一致 {different.Count}");
        Assert.True(different.Count == 0, $"{different.Count} 处不一致：\n" + string.Join("\n", different.Take(200)));
    }

    private static string Text(string hex) => Encoding.Unicode.GetString(Convert.FromHexString(hex));
}
