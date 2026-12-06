using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

public class InternalCareRulesTests
{
    [Fact]
    public void TaskCodesAreDailyAndReserveContiguousThreeDigitNumbers()
    {
        var day = new DateTime(2026, 12, 6);
        var prefix = InternalCareRules.TaskPrefix(day);
        Assert.Equal("NB-261206-", prefix);
        Assert.Equal(1, InternalCareRules.NextTaskSequence(prefix, Array.Empty<string>(), 2));
        Assert.Equal(5, InternalCareRules.NextTaskSequence(prefix,
            new[] { "NB-261206-001", "NB-261206-004", "NB-261206-26940", "NB-261205-999", "NB-261206-xxx" }, 2));
        Assert.Equal(999, InternalCareRules.NextTaskSequence(prefix, new[] { "NB-261206-998" }, 1));
        Assert.Null(InternalCareRules.NextTaskSequence(prefix, new[] { "NB-261206-998" }, 2));
        Assert.Equal(1, InternalCareRules.NextTaskSequence(InternalCareRules.TaskPrefix(day.AddDays(1)), new[] { "NB-261206-999" }, 1));
    }

    [Fact]
    public void BatchNumberUsesShopDateAndMonotonicTwoDigitSequence()
    {
        var date = new DateTime(2026, 12, 6);
        var prefix = InternalCareRules.BatchPrefix(" wf ", date);
        Assert.Equal("WF_NB_261206_", prefix);
        Assert.Equal("WF_NB_261206_01", InternalCareRules.NextBatchCode(prefix, Array.Empty<string>()));
        Assert.Equal("WF_NB_261206_04", InternalCareRules.NextBatchCode(prefix,
            new[] { "WF_NB_261206_01", "WF_NB_261206_03", "WT_NB_261206_08", "WF_NB_261205_99", "NB_261206_123", "WF_NB_261206_xx" }));
        Assert.Null(InternalCareRules.NextBatchCode(prefix, new[] { "WF_NB_261206_99" }));
        Assert.Equal("WT_NB_261206_01", InternalCareRules.NextBatchCode(InternalCareRules.BatchPrefix("WT", date), new[] { "WF_NB_261206_99" }));
        Assert.Equal("WF_NB_261207_01", InternalCareRules.NextBatchCode(InternalCareRules.BatchPrefix("WF", date.AddDays(1)), new[] { "WF_NB_261206_99" }));
    }
    private static CareTask Step(string name, string status, int valid = 1) =>
        new() { task_name = name, status = status, valid = valid };

    [Fact]
    public void CompleteOnlyWhenAllValidStepsAreComplete()
    {
        Assert.Equal("未开始", InternalCareRules.Status(new[] { Step("安全检查", "未开始"), Step("修刃", "未开始") }));
        Assert.Equal("进行中", InternalCareRules.Status(new[] { Step("安全检查", "已完成"), Step("修刃", "未开始") }));
        Assert.Equal("已完成", InternalCareRules.Status(new[] { Step("安全检查", "已完成"), Step("修刃", "已完成"), Step("维修", "未开始", 0) }));
        Assert.Equal("未开始", InternalCareRules.Status(Array.Empty<CareTask>()));
    }

    [Fact]
    public void TerminatedStepDoesNotSilentlyCompleteEquipment()
    {
        Assert.Equal("进行中", InternalCareRules.Status(new[] { Step("安全检查", "已完成"), Step("修刃", "强行中止") }));
    }

    [Fact]
    public void InternalCareCompletesWithoutPickupButCustomerCareStillNeedsPickup()
    {
        var steps = new List<CareTask> { Step("安全检查", "已完成"), Step("修刃", "已完成") };
        Assert.Equal("已完成", new Care { equipment = "单板", biz_type = InternalCareRules.OrderType, tasks = steps }.status);
        Assert.Equal("进行中", new Care { equipment = "单板", biz_type = "养护", tasks = steps }.status);
    }
}
