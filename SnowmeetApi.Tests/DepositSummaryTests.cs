using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Deposit;

namespace SnowmeetApi.Tests;

public class DepositSummaryTests
{
    private static DepositAccount Account(int id, int memberId, double income, double consume, int valid = 1) => new()
    {
        id = id, member_id = memberId, type = "服务储值", sub_type = "", deposit_no = "test-" + id,
        valid = valid, income_amount = income, consume_amount = consume, create_date = DateTime.Now
    };

    private static DepositBalance Flow(int accountId, double amount, int valid = 1) => new()
    {
        deposit_id = accountId, member_id = CoachFixture.StudentA, amount = amount, valid = valid, create_date = DateTime.Now
    };

    [Fact]
    public async Task Summary_UsesValidFlowsForEachValidAccount_AndRecordsChanges()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.AddRange(Account(30, CoachFixture.StudentA, 700, 650), Account(31, CoachFixture.StudentA, 80, 0), Account(32, CoachFixture.StudentA, 99, 0, 0), Account(33, CoachFixture.StudentA, 10, 0));
        f.Db.depositBalance.AddRange(Flow(30, 700), Flow(30, -350), Flow(30, -300, 0), Flow(31, 40));
        await f.Db.SaveChangesAsync();
        var service = new DepositSummaryService(f.NewContext());
        Assert.Equal(3, await service.RecalculateMemberAsync(CoachFixture.StudentA, "测试汇总", 9));
        var rows = await f.NewContext().depositAccount.AsNoTracking().OrderBy(x => x.id).ToListAsync();
        Assert.Equal((700, 350), (rows[0].income_amount, rows[0].consume_amount));
        Assert.Equal((40, 0), (rows[1].income_amount, rows[1].consume_amount));
        Assert.Equal(99, rows[2].income_amount);
        Assert.Equal(0, rows[3].income_amount);
        var logs = await f.NewContext().coreDataModLog.Where(l => l.scene == "测试汇总").ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.All(logs, l => Assert.Equal(9, l.staff_id));
        Assert.Equal(0, await service.RecalculateMemberAsync(CoachFixture.StudentA, "重复汇总", 9));
    }

    [Fact]
    public async Task LegacyConsumption_RecalculatesAndRejectsRepeatedPayment()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.Add(Account(30, CoachFixture.StudentA, 200, 0));
        f.Db.depositBalance.Add(Flow(30, 300));
        f.Db.orderPayment.Add(new OrderPayment { id = 90, order_id = 1, open_id = "mini-3", amount = 80,
            deposit_type = "服务储值", deposit_sub_type = "", status = "待支付" });
        await f.Db.SaveChangesAsync();
        var ctl = new DepositController(f.NewContext(), f.Config);
        Assert.IsType<OkObjectResult>((await ctl.DepositCosume(90, "session-1")).Result);
        var account = await f.NewContext().depositAccount.AsNoTracking().SingleAsync(a => a.id == 30);
        Assert.Equal((300, 80), (account.income_amount, account.consume_amount));
        Assert.IsType<NotFoundResult>((await ctl.DepositCosume(90, "session-1")).Result);
        Assert.Equal(1, await f.NewContext().depositBalance.CountAsync(b => b.payment_id == 90));
    }

    [Fact]
    public async Task Charge_RollsBackFlowIfSummaryCannotBeWritten()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.Add(Account(30, CoachFixture.StudentA, 100, 0));
        f.Db.depositBalance.Add(Flow(30, 100));
        await f.Db.SaveChangesAsync();
        await f.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_deposit_audit BEFORE INSERT ON core_data_mod_log BEGIN SELECT RAISE(ABORT, 'audit failed'); END;");
        var ctl = new DepositController(f.NewContext(), f.Config);
        await Assert.ThrowsAsync<DbUpdateException>(async () =>
            await ctl.DepositCharge(CoachFixture.StudentA, 30, 50, DateTime.Now.AddYears(1), "session-1", mi7OrderId: ""));
        Assert.Equal(100, (await f.NewContext().depositAccount.AsNoTracking().SingleAsync(a => a.id == 30)).income_amount);
        Assert.Single(await f.NewContext().depositBalance.Where(b => b.deposit_id == 30).ToListAsync());
    }

    [Fact]
    public async Task ChargeAndConsumption_RecalculateFromFlows_AndSplitAcrossAccounts()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.AddRange(Account(30, CoachFixture.StudentA, 400, 300), Account(31, CoachFixture.StudentA, 100, 0));
        f.Db.depositBalance.AddRange(Flow(30, 400), Flow(30, -50), Flow(31, 100));
        await f.Db.SaveChangesAsync();
        var db = f.NewContext();
        var controller = new DepositController(db, f.Config);
        var charge = await controller.DepositCharge(CoachFixture.StudentA, 30, 50, DateTime.Now.AddYears(1), "session-1", mi7OrderId: "", bizType: "其它赠送");
        Assert.IsType<OkObjectResult>(charge.Result);
        var charged = await f.NewContext().depositAccount.AsNoTracking().SingleAsync(a => a.id == 30);
        Assert.Equal((450, 50), (charged.income_amount, charged.consume_amount));

        var payment = new OrderPayment { order_id = 1, member_id = CoachFixture.StudentA, amount = 450, deposit_type = "服务储值", deposit_sub_type = "", status = "待支付" };
        db.orderPayment.Add(payment);
        await db.SaveChangesAsync();
        var paid = await controller.ConsumeDeposit(payment);
        Assert.NotNull(paid);
        Assert.Equal(450, paid!.Sum(b => -b.amount));
        var accounts = await f.NewContext().depositAccount.AsNoTracking().OrderBy(a => a.id).ToListAsync();
        Assert.Equal(50, accounts.Sum(a => a.income_amount - a.consume_amount));
        Assert.All(accounts, a => Assert.True(a.income_amount >= a.consume_amount));
    }

    [Fact]
    public async Task ManualApi_RequiresAdmin_AndUsesSameSummary()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.Add(Account(30, CoachFixture.StudentA, 500, 0));
        f.Db.depositBalance.Add(Flow(30, 200));
        await f.Db.SaveChangesAsync();
        var ctl = new MemberAdminController(f.NewContext(), f.Config, new HttpContextAccessor());
        static ApiResult<object> Unwrap(ActionResult<ApiResult<object>> x) => Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(x.Result).Value);
        Assert.Equal("没有权限", Unwrap(await ctl.RecalculateMemberDepositByStaff(CoachFixture.StudentA, "session-7")).message);
        Assert.Equal(500, (await f.NewContext().depositAccount.SingleAsync(a => a.id == 30)).income_amount);
        var result = Unwrap(await ctl.RecalculateMemberDepositByStaff(CoachFixture.StudentA, "session-1"));
        Assert.Equal(0, result.code);
        Assert.Equal(1, JsonSerializer.SerializeToElement(result.data).GetProperty("changedAccounts").GetInt32());
        Assert.Equal(200, (await f.NewContext().depositAccount.SingleAsync(a => a.id == 30)).income_amount);
    }

    [Fact]
    public async Task DailyCalculation_HandlesAllMembers_AndObeysOuterTransaction()
    {
        await using var f = await CoachFixture.Create();
        f.Db.depositAccount.AddRange(Account(30, CoachFixture.StudentA, 100, 0), Account(31, CoachFixture.StudentB, 80, 0));
        f.Db.depositBalance.AddRange(Flow(30, 30), Flow(31, 20));
        await f.Db.SaveChangesAsync();
        var db = f.NewContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var result = await new DepositSummaryService(db).RecalculateAllAsync();
            Assert.Equal((2, 2), result);
            await tx.RollbackAsync();
        }
        var accounts = await f.NewContext().depositAccount.AsNoTracking().OrderBy(a => a.id).ToListAsync();
        Assert.Equal(new double[] { 100, 80 }, accounts.Select(a => a.income_amount));
    }

    [Fact]
    public void Schedule_UsesShanghaiOneAm_RegardlessOfHostTimezone()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), DepositSummaryDailyJob.DelayUntilNextRun(new DateTime(2026, 12, 3, 16, 59, 0, DateTimeKind.Utc)));
        Assert.Equal(TimeSpan.FromHours(24), DepositSummaryDailyJob.DelayUntilNextRun(new DateTime(2026, 12, 3, 17, 0, 0, DateTimeKind.Utc)));
    }
}
