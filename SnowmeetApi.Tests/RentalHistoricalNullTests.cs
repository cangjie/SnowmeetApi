using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class RentalHistoricalNullTests
{
    [Fact]
    public async Task Rental_order_query_loads_historical_null_expected_days()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);

        // Production's historical rental.expectDays column permits NULL even in the old model.
        var schema = db.Database.GenerateCreateScript().Replace("\"expectDays\" INTEGER NOT NULL", "\"expectDays\" INTEGER");
        await db.Database.ExecuteSqlRawAsync(schema);
        db.order.Add(new Order { id = 1, code = "HISTORICAL", type = "租赁", shop = "万龙体验中心",
            valid = 1, biz_date = new DateTime(2025, 1, 5) });
        db.rental.Add(new Rental { id = 1, order_id = 1, valid = 1, name = "历史租赁" });
        db.rental.Add(new Rental { id = 2, order_id = 1, valid = 1, name = "有预计天数", expectDays = 3 });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE rental SET expectDays = NULL WHERE id = 1");
        db.ChangeTracker.Clear();

        var controller = new OrderController(db, new ConfigurationBuilder().Build(), new HttpContextAccessor());
        var orders = await controller.GetCommonOrders(null, null, null, null, "租赁",
            new DateTime(2025, 1, 5), new DateTime(2025, 1, 5), null, false, false);

        var rentals = Assert.Single(orders).rentals;
        Assert.Equal(2, rentals.Count);
        Assert.Null(rentals.Single(r => r.id == 1).expectDays);
        Assert.Equal(3, rentals.Single(r => r.id == 2).expectDays);
        Assert.Equal(0, new Rental().expectDays);
    }
}
