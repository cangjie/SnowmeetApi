using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class WanlongTriggerCompatibilityTests
{
    [Fact]
    public void SqlServer_writes_are_compatible_with_visibility_protection_triggers()
    {
        var options = new DbContextOptionsBuilder<ApplicationDBContext>()
            .UseSqlServer("Server=localhost;Database=unused;User Id=unused;Password=unused;TrustServerCertificate=True")
            .Options;
        using var db = new ApplicationDBContext(options);
        Assert.Equal("order", db.Model.FindEntityType(typeof(Order))!.GetTableName());
        Assert.Equal("order_share", db.Model.FindEntityType(typeof(OrderShare))!.GetTableName());
        Assert.Equal("payment_share", db.Model.FindEntityType(typeof(PaymentShare))!.GetTableName());
        Assert.False(db.Model.FindEntityType(typeof(Order))!.IsSqlOutputClauseUsed());
        Assert.False(db.Model.FindEntityType(typeof(OrderShare))!.IsSqlOutputClauseUsed());
        Assert.False(db.Model.FindEntityType(typeof(PaymentShare))!.IsSqlOutputClauseUsed());
    }
}
