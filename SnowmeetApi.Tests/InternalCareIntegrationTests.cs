using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowmeetApi.Tests;

public class InternalCareIntegrationTests
{
    [Fact]
    public async Task CreatedBatchesNumberIndependentlyByShopAndNeverReuseVoidedNumbers()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var day = DateTime.Now.ToString("yyMMdd");
        await using (var db = f.NewContext())
        {
            db.UploadFile.Add(new UploadFile { id = 701, staff_id = 9, purpose = "内部养护开单", file_path_name = "/board.jpg" });
            db.order.AddRange(new Order { code = "CL_NB_" + day + "_03", type = InternalCareRules.OrderType, shop = "崇礼旗舰店", valid = 0 },
                new Order { code = "NB_" + day + "_500", type = InternalCareRules.OrderType, shop = "崇礼旗舰店", valid = 1 });
            await db.SaveChangesAsync();
        }
        InternalCareController.CreateRequest Input(string shop) => new() { requestId = Guid.NewGuid().ToString(), shop = shop, equipment = new()
        { new() { equipment = "单板", serials = "A", brand = "Burton", scale = "150", edge = true, imageIds = new() { 701 } } } };
        async Task<ApiResult<object>> Create(InternalCareController.CreateRequest input)
        {
            await using var db = f.NewContext();
            var response = await new InternalCareController(db).Create(input, "session-1");
            return Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        }
        var cl = Input("崇礼旗舰店");
        var wl = Input("万龙服务中心");
        var first = await Create(cl);
        Assert.Equal(0, first.code);
        Assert.Equal(0, (await Create(cl)).code);
        Assert.Equal(0, (await Create(Input("崇礼旗舰店"))).code);
        Assert.Equal(0, (await Create(wl)).code);
        await using (var db = f.NewContext())
        {
            var created = await db.order.Where(o => o.order_source == "internal_care").OrderBy(o => o.id).Select(o => o.code).ToListAsync();
            Assert.Equal(new[] { "CL_NB_" + day + "_04", "CL_NB_" + day + "_05", "WL_NB_" + day + "_01" }, created);
            var tasks = await db.care.Where(c => c.order != null && c.order.order_source == "internal_care")
                .OrderBy(c => c.id).Select(c => c.task_flow_code).ToListAsync();
            Assert.Equal(new[] { "NB-" + day + "-001", "NB-" + day + "-002", "NB-" + day + "-003" }, tasks);
            Assert.True(await db.order.AnyAsync(o => o.code == "NB_" + day + "_500"));
            db.order.Add(new Order { code = "CL_NB_" + day + "_99", type = InternalCareRules.OrderType, shop = "崇礼旗舰店", valid = 0 });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, (await Create(Input("崇礼旗舰店"))).code);
        Assert.Equal(0, (await Create(Input("万龙服务中心"))).code);
        await using var verify = f.NewContext();
        Assert.True(await verify.care.AnyAsync(c => c.task_flow_code == "NB-" + day + "-004"));
    }

    [Fact]
    public async Task TaskCodeCapacityIsCheckedForEntireBatchBeforeCreatingAnyBoard()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        var prefix = InternalCareRules.TaskPrefix(DateTime.Now);
        await using (var db = f.NewContext())
        {
            db.UploadFile.AddRange(new UploadFile { id = 801, staff_id = 9, purpose = "内部养护开单", file_path_name = "/1.jpg" },
                new UploadFile { id = 802, staff_id = 9, purpose = "内部养护开单", file_path_name = "/2.jpg" });
            db.care.Add(new Care { equipment = "单板", task_flow_code = prefix + "998", valid = 0 });
            await db.SaveChangesAsync();
        }
        var input = new InternalCareController.CreateRequest { requestId = Guid.NewGuid().ToString(), shop = "崇礼旗舰店", equipment = new()
        {
            new() { equipment = "单板", serials = "A", brand = "Burton", scale = "150", edge = true, imageIds = new() { 801 } },
            new() { equipment = "双板", serials = "B", brand = "Head", scale = "160", wax = true, imageIds = new() { 802 } }
        } };
        await using (var db = f.NewContext())
        {
            var failed = await new InternalCareController(db).Create(input, "session-1");
            Assert.Equal(1, Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(failed.Result).Value).code);
            Assert.False(await db.order.AnyAsync(o => o.order_source == "internal_care"));
        }
        input.equipment.RemoveAt(1);
        await using var final = f.NewContext();
        var success = await new InternalCareController(final).Create(input, "session-1");
        Assert.Equal(0, Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(success.Result).Value).code);
        Assert.True(await final.care.AnyAsync(c => c.task_flow_code == prefix + "999"));
    }

    [Fact]
    public async Task FiltersWholeBatchesByDateShopAndStatusBeforePagingAndStats()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await using (var db = f.NewContext())
        {
            var day = new DateTime(2026, 12, 5);
            for (int i = 1; i <= 6; i++)
                db.order.Add(new Order { id = 4000 + i, code = "B" + i, type = InternalCareRules.OrderType, valid = 1,
                    shop = i == 6 ? "万龙服务中心" : "崇礼旗舰店", create_date = i == 5 ? day.AddDays(-1) : day.AddHours(i) });
            void Board(int id, int batch, bool cancelled, params string[] statuses)
            {
                db.care.Add(new Care { id = id, order_id = 4000 + batch, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "双板", is_cancel = cancelled });
                foreach (var s in statuses) db.careTask.Add(new CareTask { care_id = id, task_name = "修刃", status = s, staff_id = 9 });
            }
            Board(5001, 1, false, "未开始");
            Board(5002, 2, false, "已完成", "未开始");
            Board(5003, 3, false, "已完成");
            Board(5004, 4, true, "未开始");
            Board(5005, 5, false, "已完成"); Board(5015, 5, true, "未开始");
            Board(5006, 6, false, "未开始"); Board(5016, 6, true, "未开始");
            await db.SaveChangesAsync();
        }
        async Task<JsonElement> Read(string status, string? shop = null, string? start = null, string? end = null)
        {
            await using var db = f.NewContext();
            var response = await new InternalCareController(db).ListBatches("session-1", status: status, shop: shop, startDate: start, endDate: end);
            var result = Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            Assert.Equal(0, result.code);
            return JsonSerializer.SerializeToElement(result.data);
        }
        async Task<string[]> Codes(string status) => (await Read(status)).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(new[] { "B1" }, await Codes("未开始"));
        Assert.Equal(new[] { "B6", "B2" }, await Codes("进行中"));
        Assert.Equal(new[] { "B5", "B3" }, await Codes("已完成"));
        Assert.Equal(new[] { "B4" }, await Codes("已取消"));
        var filtered = await Read("进行中", "崇礼旗舰店", "2026-12-05", "2026-12-05");
        Assert.Equal(1, filtered.GetProperty("batchTotal").GetInt32());
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        Assert.Equal("B2", filtered.GetProperty("items")[0].GetProperty("code").GetString());
        Assert.Equal(1, filtered.GetProperty("staffStats")[0].GetProperty("count").GetInt32());
        var complete = await Read("已完成");
        Assert.Equal(3, complete.GetProperty("total").GetInt32());
        Assert.Equal(2, complete.GetProperty("completed").GetInt32());
        Assert.Equal(1, complete.GetProperty("cancelled").GetInt32());
        await using var read = f.NewContext();
        var invalid = await new InternalCareController(read).ListBatches("session-1", startDate: "2026-12-06", endDate: "2026-12-05");
        Assert.Equal(1, Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(invalid.Result).Value).code);
    }

    [Fact]
    public async Task CancelOneBoardKeepsOtherBoardsAndHistoryAndBlocksFurtherSteps()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await using (var db = f.NewContext())
        {
            db.order.Add(new Order { id = 1100, code = "NB_TEST", type = InternalCareRules.OrderType, shop = "崇礼旗舰店", valid = 1 });
            db.care.AddRange(new Care { id = 2100, order_id = 1100, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "单板" },
                new Care { id = 2101, order_id = 1100, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "双板" },
                new Care { id = 2102, order_id = 1100, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "双板" });
            db.careTask.AddRange(new CareTask { id = 3100, care_id = 2100, task_name = "安全检查", status = "已完成", staff_id = 9 },
                new CareTask { id = 3101, care_id = 2100, task_name = "修刃", status = "已开始", staff_id = 9 },
                new CareTask { id = 3102, care_id = 2101, task_name = "安全检查", status = "未开始" },
                new CareTask { id = 3103, care_id = 2102, task_name = "安全检查", status = "已完成", staff_id = 9 });
            await db.SaveChangesAsync();
        }
        async Task<ApiResult<object>> Cancel(int id, string reason, string session = "session-1")
        {
            await using var db = f.NewContext();
            var response = await new InternalCareController(db).Cancel(new() { careId = id, reason = reason }, session);
            return Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        }
        Assert.Equal(1, (await Cancel(2100, "")).code);
        Assert.Equal(1, (await Cancel(2100, "测试", "session-3")).code);
        Assert.Equal(1, (await Cancel(2102, "已完成不能取消")).code);
        Assert.Equal(0, (await Cancel(2100, "  装备不需养护  ")).code);
        Assert.Equal(0, (await Cancel(2100, "重复请求")).code);
        await using var read = f.NewContext();
        var cancelledCare = await read.care.Include(c => c.tasks).SingleAsync(c => c.id == 2100);
        Assert.True(cancelledCare.is_cancel);
        Assert.Equal("装备不需养护", cancelledCare.cancel_reason);
        Assert.Equal("已取消", cancelledCare.status);
        Assert.Equal("已开始", cancelledCare.tasks.Single(t => t.id == 3101).status);
        Assert.False((await read.care.SingleAsync(c => c.id == 2101)).is_cancel);
        Assert.Single(await read.coreDataModLog.Where(l => l.table_name == "care" && l.field_name == "is_cancel" && l.key_value == 2100).ToListAsync());
        var update = await new CareController(read, f.Config, new HttpContextAccessor()).SetTaskStatus(3101, "已完成", "测试", "session-1");
        Assert.Equal(1, Assert.IsType<ApiResult<Care>>(Assert.IsType<OkObjectResult>(update.Result).Value).code);
        var list = await new InternalCareController(read).ListBatches("session-1");
        var result = Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(list.Result).Value);
        var json = JsonSerializer.SerializeToElement(result.data);
        Assert.Equal(3, json.GetProperty("total").GetInt32());
        Assert.Equal(1, json.GetProperty("completed").GetInt32());
        Assert.Equal(1, json.GetProperty("cancelled").GetInt32());
        Assert.Contains(json.GetProperty("items")[0].GetProperty("cares").EnumerateArray(), c => c.GetProperty("status").GetString() == "已取消");
    }

    [Fact]
    public async Task BatchListPagesWholeOrdersAndIncludesEachBoardsPhotosAndStats()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await using (var db = f.NewContext())
        {
            for (int i = 1; i <= 31; i++)
            {
                db.order.Add(new Order { id = 1000 + i, code = "NB_TEST_" + i, type = InternalCareRules.OrderType, shop = "崇礼旗舰店", valid = 1 });
                db.care.Add(new Care { id = 2000 + i, order_id = 1000 + i, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "单板", serials = "S" + i });
            }
            db.care.Add(new Care { id = 3000, order_id = 1031, biz_type = InternalCareRules.OrderType, valid = 1, equipment = "双板", serials = "S-extra" });
            db.UploadFile.AddRange(new UploadFile { id = 1101, file_path_name = "/a.jpg" }, new UploadFile { id = 1102, file_path_name = "/b.jpg" });
            db.careImage.AddRange(new CareImage { care_id = 2031, image_id = 1101, title = "开单照片" },
                new CareImage { care_id = 3000, image_id = 1102, title = "开单照片" },
                new CareImage { care_id = 3000, image_id = 1101, title = "已删除", valid = false });
            db.careTask.Add(new CareTask { care_id = 2031, task_name = "修刃", status = "已完成", staff_id = 9 });
            db.careTask.Add(new CareTask { care_id = 3000, task_name = "热蜡", status = "未开始" });
            await db.SaveChangesAsync();
        }
        async Task<JsonElement> Read(int page)
        {
            await using var db = f.NewContext();
            var response = await new InternalCareController(db).ListBatches("session-1", page, shop: "崇礼旗舰店", status: "全部");
            var result = Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            Assert.Equal(0, result.code);
            return JsonSerializer.SerializeToElement(result.data);
        }
        var first = await Read(1);
        Assert.Equal(32, first.GetProperty("total").GetInt32());
        Assert.Equal(31, first.GetProperty("batchTotal").GetInt32());
        Assert.Equal(1, first.GetProperty("completed").GetInt32());
        Assert.Equal(30, first.GetProperty("items").GetArrayLength());
        var batch = first.GetProperty("items")[0];
        Assert.Equal("NB_TEST_31", batch.GetProperty("code").GetString());
        var boards = batch.GetProperty("cares");
        Assert.Equal(2, boards.GetArrayLength());
        Assert.Equal("/b.jpg", boards[0].GetProperty("careImages")[0].GetProperty("image").GetProperty("file_path_name").GetString());
        Assert.Single(boards[0].GetProperty("careImages").EnumerateArray());
        Assert.Equal("/a.jpg", boards[1].GetProperty("careImages")[0].GetProperty("image").GetProperty("file_path_name").GetString());
        Assert.Equal("已完成", boards[1].GetProperty("status").GetString());
        var second = await Read(2);
        Assert.Single(second.GetProperty("items").EnumerateArray());
        Assert.Equal("NB_TEST_1", second.GetProperty("items")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task TwoBoardsCreateIndependentTasksWithoutCustomerOrPickupAndRetryIsIdempotent()
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await using (var db = f.NewContext())
        {
            db.UploadFile.AddRange(new UploadFile { id = 101, staff_id = 9, purpose = "内部养护开单", file_path_name = "/a.jpg" },
                new UploadFile { id = 102, staff_id = 9, purpose = "内部养护开单", file_path_name = "/b.jpg" });
            await db.SaveChangesAsync();
        }
        var input = new InternalCareController.CreateRequest { requestId = Guid.NewGuid().ToString(), shop = "崇礼旗舰店", equipment = new()
        {
            new() { equipment = "单板", serials = "A", brand = "Burton", scale = "150", edge = true, edgeDegree = "89", imageIds = new() { 101 } },
            new() { equipment = "双板", serials = "B", brand = "Head", scale = "160", wax = true, unwax = true, imageIds = new() { 102 } }
        } };
        async Task<ApiResult<object>> Create()
        {
            await using var db = f.NewContext();
            var response = await new InternalCareController(db).Create(input, "session-1");
            return Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(response.Result).Value);
        }
        Assert.Equal(0, (await Create()).code);
        Assert.Equal(0, (await Create()).code);
        await using var read = f.NewContext();
        var order = await read.order.SingleAsync(o => o.type == InternalCareRules.OrderType);
        Assert.Null(order.member_id);
        Assert.Equal(0, order.total_amount);
        var cares = await read.care.Where(c => c.order_id == order.id).Include(c => c.tasks).Include(c => c.careImages).ToListAsync();
        Assert.Equal(2, cares.Count);
        Assert.Equal(2, cares.Select(c => c.task_flow_code).Distinct().Count());
        Assert.Equal(new[] { InternalCareRules.TaskPrefix(order.create_date) + "001", InternalCareRules.TaskPrefix(order.create_date) + "002" },
            cares.OrderBy(c => c.id).Select(c => c.task_flow_code).ToArray());
        // 品牌表原来是空的：两个品牌是在内部开单的可串行化事务里建的，两件装备各指向自己的
        var brands = await read.brand.ToListAsync();
        Assert.Equal(new[] { "A:单板 Burton", "B:双板 Head" }, cares.OrderBy(c => c.serials)
            .Select(c => c.serials + ":" + string.Join("", brands.Where(b => b.id == c.brand_id).Select(b => b.brand_type + " " + b.brand_name))).ToArray());
        Assert.All(cares, c => { Assert.Single(c.careImages); Assert.DoesNotContain(c.tasks, t => t.task_name == "发板"); });
        Assert.Contains(cares.Single(c => c.serials == "A").tasks, t => t.task_name == "修刃");
        Assert.Contains(cares.Single(c => c.serials == "B").tasks, t => t.task_name == "刮蜡");
        var detail = await new OrderController(read, f.Config, new HttpContextAccessor()).GetOrder(order.id);
        Assert.Equal(2, detail.cares.Count);
        var detailJson = JsonSerializer.SerializeToElement(detail, new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.IgnoreCycles });
        Assert.Equal("内部养护", detailJson.GetProperty("type").GetString());
        Assert.Equal(2, detailJson.GetProperty("cares").GetArrayLength());
        Assert.Empty(await new CareWorkloadService(read).ComputeByShopAsync(DateTime.Today, DateTime.Now));

        var one = cares.Single(c => c.serials == "A");
        foreach (var task in one.tasks.OrderBy(t => t.sort))
        {
            await using var updateDb = f.NewContext();
            var controller = new CareController(updateDb, f.Config, new HttpContextAccessor());
            if (task.task_name == "修刃")
            {
                await controller.SetTaskStatus(task.id, "强行中止", "测试", "session-1");
                await controller.SetTaskStatus(task.id, "已开始", "测试", "session-1");
                var restarted = await updateDb.careTask.AsNoTracking().SingleAsync(t => t.id == task.id);
                Assert.Null(restarted.end_time);
                Assert.Null(restarted.terminate_staff_id);
            }
            var response = await controller.SetTaskStatus(task.id, "已完成", "测试", "session-1");
            var result = Assert.IsType<ApiResult<Care>>(Assert.IsType<OkObjectResult>(response.Result).Value);
            Assert.Equal(0, result.code);
        }
        await using var listDb = f.NewContext();
        var listResponse = await new InternalCareController(listDb).List("session-1");
        var listResult = Assert.IsType<ApiResult<object>>(Assert.IsType<OkObjectResult>(listResponse.Result).Value);
        var json = JsonSerializer.SerializeToElement(listResult.data);
        Assert.Equal(2, json.GetProperty("total").GetInt32());
        Assert.Equal(1, json.GetProperty("completed").GetInt32());
        Assert.Equal(1, json.GetProperty("staffStats").GetArrayLength());
        Assert.Equal("修刃", json.GetProperty("staffStats")[0].GetProperty("task").GetString());
        Assert.False(await listDb.ticket.AnyAsync(t => t.biz_type == "养护"));
    }
}
