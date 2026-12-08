using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class PrinterControllerTests
{
    private static async Task<(SqliteConnection Connection, ApplicationDBContext Db)> SeedAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ApplicationDBContext(options);
        await db.Database.EnsureCreatedAsync();
        db.printer.AddRange(
            new Printer { id = 1, name = "Printer_B_Repair", shop = "万龙服务中心", owner = "u1", color = "white", sort = 200, region = "维修区", valid = true },
            new Printer { id = 2, name = "Printer_A_Repair", shop = "万龙服务中心", owner = "u1", color = "red", sort = 100, region = "维修区", valid = true },
            new Printer { id = 3, name = "Printer_Care", shop = "万龙服务中心", owner = "u1", color = "white", sort = 50, region = "养护区", valid = true },
            new Printer { id = 4, name = "Printer_Invalid", shop = "万龙服务中心", owner = "u1", color = "white", sort = 10, region = "维修区", valid = false },
            new Printer { id = 5, name = "Printer_NoRegion", shop = "万龙服务中心", owner = "u1", color = "white", sort = 10, region = null, valid = true },
            new Printer { id = 6, name = "Printer_Chongli", shop = "崇礼旗舰店", owner = "u2", color = "white", sort = 10, region = "维修区", valid = true }
        );
        await db.SaveChangesAsync();
        return (connection, db);
    }

    private static List<Printer> Unwrap(ActionResult<ApiResult<List<Printer>>> result)
    {
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var api = Assert.IsType<ApiResult<List<Printer>>>(ok.Value);
        Assert.Equal(0, api.code);
        return api.data!;
    }

    [Theory]
    [InlineData("万龙体验中心")]
    [InlineData("%E4%B8%87%E9%BE%99%E4%BD%93%E9%AA%8C%E4%B8%AD%E5%BF%83")]
    [InlineData("万龙服务中心")]
    public async Task GetPrinterByScene_万龙体验中心与万龙服务中心共用服务中心打印机(string shop)
    {
        var (connection, db) = await SeedAsync();
        await using var _ = db;
        using var __ = connection;
        var ctl = new PrinterController(db);

        var list = Unwrap(await ctl.GetPrinterByScene(shop));

        Assert.Equal(new[] { "Printer_Care", "Printer_A_Repair", "Printer_B_Repair" }, list.Select(p => p.name).ToArray());
    }

    [Fact]
    public async Task GetPrinterByScene_其他门店仅返回本店有效且配置区域打印机()
    {
        var (connection, db) = await SeedAsync();
        await using var _ = db;
        using var __ = connection;
        var ctl = new PrinterController(db);

        var list = Unwrap(await ctl.GetPrinterByScene("崇礼旗舰店"));

        var printer = Assert.Single(list);
        Assert.Equal("Printer_Chongli", printer.name);
        Assert.Equal("崇礼旗舰店", printer.shop);
    }
}
