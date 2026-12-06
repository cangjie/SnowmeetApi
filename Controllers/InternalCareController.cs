using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class InternalCareController : ControllerBase
    {
        private readonly ApplicationDBContext _db;
        public InternalCareController(ApplicationDBContext db) { _db = db; }

        public class EquipmentInput
        {
            public string? equipment { get; set; }
            public string? serials { get; set; }
            public string? brand { get; set; }
            public string? scale { get; set; }
            public bool edge { get; set; }
            public string? edgeDegree { get; set; }
            public bool wax { get; set; }
            public bool machineWax { get; set; }
            public bool maintainBoard { get; set; }
            public bool unwax { get; set; }
            public bool repair { get; set; }
            public string? repairMemo { get; set; }
            public List<int> imageIds { get; set; } = new();
        }
        public class CreateRequest
        {
            public string? requestId { get; set; }
            public string? shop { get; set; }
            public List<EquipmentInput> equipment { get; set; } = new();
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> List(string sessionKey, int page = 1, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object> { code = 1, message = "没有权限", data = null });
            var query = _db.care.AsNoTracking().Where(c => c.valid == 1 && !c.is_cancel && c.order != null
                    && c.order.valid == 1 && c.order.type == InternalCareRules.OrderType);
            var total = await query.CountAsync();
            var completed = await query.CountAsync(c => !c.is_cancel && c.tasks.Any(t => t.valid == 1)
                && !c.tasks.Any(t => t.valid == 1 && t.status != "已完成"));
            var staffStats = await _db.careTask.AsNoTracking().Where(t => t.valid == 1 && t.status == "已完成"
                && t.task_name != "安全检查" && t.care.valid == 1 && t.care.order != null
                && t.care.order.valid == 1 && t.care.order.type == InternalCareRules.OrderType)
                .GroupBy(t => new { t.staff_id, name = t.staff == null ? null : t.staff.name, t.task_name })
                .Select(g => new { staff = g.Key.name, task = g.Key.task_name, count = g.Count() }).ToListAsync();
            var cares = await query
                .Include(c => c.order).Include(c => c.tasks.Where(t => t.valid == 1)).ThenInclude(t => t.staff)
                .OrderByDescending(c => c.id).Skip((Math.Max(page, 1) - 1) * 30).Take(30).AsSplitQuery().ToListAsync();
            var items = cares.Select(c => new { c.id, c.order_id, c.task_flow_code, c.equipment, c.serials, c.brand,
                c.scale, c.create_date, shop = c.order?.shop, c.status,
                tasks = c.tasks.OrderBy(t => t.sort).Select(t => new { t.task_name, t.status, t.end_time, staffName = t.staff?.name }) }).ToList();
            return Ok(new ApiResult<object> { code = 0, message = "", data = new { items, total, completed, staffStats } });
        }

        // 按批次分页，确保同一次开单的装备不会被拆到不同页；保留旧 List 接口供旧版小程序使用。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> ListBatches(string sessionKey, int page = 1, string sessionType = "wechat_mini_openid",
            string? startDate = null, string? endDate = null, string? shop = null, string? status = null)
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return Ok(new ApiResult<object> { code = 1, message = "没有权限", data = null });
            ApiResult<object> Fail(string message) => new() { code = 1, message = message, data = null };
            DateTime start = default, end = default;
            if ((!string.IsNullOrWhiteSpace(startDate) && !DateTime.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
                || (!string.IsNullOrWhiteSpace(endDate) && !DateTime.TryParseExact(endDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
                || (start != default && end != default && start > end)) return Ok(Fail("请选择有效的日期范围"));
            status = status?.Trim();
            if (!string.IsNullOrEmpty(status) && status != "全部" && status != "未开始" && status != "进行中" && status != "已完成" && status != "已取消")
                return Ok(Fail("批次状态无效"));
            var orders = _db.order.AsNoTracking().Where(o => o.valid == 1 && o.type == InternalCareRules.OrderType && o.cares.Any(c => c.valid == 1));
            if (start != default) orders = orders.Where(o => o.create_date >= start);
            if (end != default && end < DateTime.MaxValue.Date) { var before = end.AddDays(1); orders = orders.Where(o => o.create_date < before); }
            shop = shop?.Trim();
            if (!string.IsNullOrEmpty(shop) && shop != "全部门店") orders = orders.Where(o => o.shop == shop);
            var cancelledOrders = orders.Where(o => !o.cares.Any(c => c.valid == 1 && !c.is_cancel));
            var completedOrders = orders.Where(o => o.cares.Any(c => c.valid == 1 && !c.is_cancel)
                && !o.cares.Any(c => c.valid == 1 && !c.is_cancel
                    && (!c.tasks.Any(t => t.valid == 1) || c.tasks.Any(t => t.valid == 1 && t.status != "已完成"))));
            var unstartedOrders = orders.Where(o => !o.cares.Any(c => c.valid == 1 && (c.is_cancel
                || c.tasks.Any(t => t.valid == 1 && t.status != "未开始"))));
            if (status == "已取消") orders = cancelledOrders;
            else if (status == "已完成") orders = completedOrders;
            else if (status == "未开始") orders = unstartedOrders;
            else if (status == "进行中") orders = orders.Where(o => !cancelledOrders.Select(x => x.id).Contains(o.id)
                && !completedOrders.Select(x => x.id).Contains(o.id) && !unstartedOrders.Select(x => x.id).Contains(o.id));
            var batchQuery = orders.Select(o => o.id);
            var query = _db.care.AsNoTracking().Where(c => c.valid == 1 && c.order_id != null && batchQuery.Contains(c.order_id.Value));
            var total = await query.CountAsync();
            var completed = await query.CountAsync(c => !c.is_cancel && c.tasks.Any(t => t.valid == 1)
                && !c.tasks.Any(t => t.valid == 1 && t.status != "已完成"));
            var cancelled = await query.CountAsync(c => c.is_cancel);
            var staffStats = await _db.careTask.AsNoTracking().Where(t => t.valid == 1 && t.status == "已完成"
                && t.task_name != "安全检查" && t.care.valid == 1 && t.care.order != null
                && t.care.order.valid == 1 && t.care.order.type == InternalCareRules.OrderType
                && t.care.order_id != null && batchQuery.Contains(t.care.order_id.Value))
                .GroupBy(t => new { t.staff_id, name = t.staff == null ? null : t.staff.name, t.task_name })
                .Select(g => new { staff = g.Key.name, task = g.Key.task_name, count = g.Count() }).ToListAsync();
            var batchTotal = await batchQuery.CountAsync();
            var batchIds = await batchQuery.OrderByDescending(id => id).Skip((Math.Max(page, 1) - 1) * 30).Take(30).ToListAsync();
            var cares = await query.Where(c => batchIds.Contains(c.order_id!.Value))
                .Include(c => c.order).Include(c => c.tasks.Where(t => t.valid == 1)).ThenInclude(t => t.staff)
                .Include(c => c.careImages.Where(i => i.valid)).ThenInclude(i => i.image)
                .OrderByDescending(c => c.id).AsSplitQuery().ToListAsync();
            var items = cares.GroupBy(c => c.order_id!.Value).OrderByDescending(g => g.Key).Select(g => new {
                id = g.Key, code = g.First().order!.code, shop = g.First().order!.shop, create_date = g.First().order!.create_date,
                cares = g.Select(c => new { c.id, c.order_id, c.task_flow_code, c.equipment, c.serials, c.brand, c.scale,
                    c.need_edge, c.edge_degree, c.need_wax, c.free_wax, c.maintain_board, c.need_unwax, c.repair_memo, c.status,
                    tasks = c.tasks.OrderBy(t => t.sort).Select(t => new { t.task_name, t.status, t.end_time, staffName = t.staff?.name }),
                    careImages = c.careImages.Select(i => new { i.title, image = i.image == null ? null : new { i.image.file_path_name, i.image.thumbUrl } })
                }).ToList()
            }).ToList();
            return Ok(new ApiResult<object> { code = 0, message = "", data = new { items, total, batchTotal, completed, cancelled, staffStats } });
        }

        public class CancelRequest
        {
            public int careId { get; set; }
            public string? reason { get; set; }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> Cancel([FromBody] CancelRequest input, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            ApiResult<object> Fail(string message) => new() { code = 1, message = message, data = null };
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return Ok(Fail("没有权限"));
            var reason = input?.reason?.Trim();
            if (input == null || input.careId <= 0 || string.IsNullOrEmpty(reason) || reason.Length > 200)
                return Ok(Fail("请填写取消原因（最多200字）"));
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(_db, "internal-care-task:" + input.careId);
            var care = await _db.care.AsTracking().Include(c => c.order).Include(c => c.tasks.Where(t => t.valid == 1))
                .FirstOrDefaultAsync(c => c.id == input.careId && c.valid == 1 && c.order != null
                    && c.order.valid == 1 && c.order.type == InternalCareRules.OrderType);
            if (care == null) return Ok(Fail("未找到内部养护任务"));
            if (care.is_cancel) { await tx.CommitAsync(); return Ok(new ApiResult<object> { code = 0, message = "", data = null }); }
            if (InternalCareRules.Status(care.tasks) == "已完成") return Ok(Fail("养护已完成，不能取消"));
            care.is_cancel = true;
            care.cancel_reason = reason;
            care.update_date = DateTime.Now;
            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("care", "is_cancel", care.id, "内部养护取消", null,
                staff.id, "0", "1", "取消原因：" + reason));
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new ApiResult<object> { code = 0, message = "", data = null });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> Create([FromBody] CreateRequest input, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            ApiResult<object> Fail(string message) => new() { code = 1, message = message, data = null };
            if (staff == null || staff.title_level < 100) return Ok(Fail("没有权限"));
            _db.BrandStaffId = staff.id;
            if (input == null || !Guid.TryParse(input.requestId, out _) || string.IsNullOrWhiteSpace(input.shop)
                || input.equipment == null || input.equipment.Count == 0 || input.equipment.Count > 50)
                return Ok(Fail("请填写门店并添加装备"));
            var shop = await _db.shop.AsNoTracking().FirstOrDefaultAsync(s => s.name == input.shop && s.care == 1);
            if (shop == null)
                return Ok(Fail("请选择支持养护的门店"));
            if (string.IsNullOrWhiteSpace(shop.code)) return Ok(Fail("门店未设置代码，无法生成批次号"));
            foreach (var e in input.equipment)
            {
                if (e == null || (e.equipment != "单板" && e.equipment != "双板") || string.IsNullOrWhiteSpace(e.serials)
                    || string.IsNullOrWhiteSpace(e.brand) || string.IsNullOrWhiteSpace(e.scale)
                    || !(e.edge || e.wax || e.machineWax || e.maintainBoard || e.unwax || e.repair) || (e.repair && string.IsNullOrWhiteSpace(e.repairMemo))
                    || e.imageIds == null || e.imageIds.Count == 0)
                    return Ok(Fail("每件装备均需填写类型、编号、品牌、长度、项目和照片"));
                if ((e.wax ? 1 : 0) + (e.machineWax ? 1 : 0) + (e.maintainBoard ? 1 : 0) > 1)
                    return Ok(Fail("热蜡、机打蜡和养板只能选择一项"));
                if (!decimal.TryParse(e.scale, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal length) || length <= 0 || length > 300)
                    return Ok(Fail("请输入有效的装备长度"));
                if (e.edge && (!decimal.TryParse(e.edgeDegree ?? "89", NumberStyles.Number, CultureInfo.InvariantCulture, out decimal degree)
                    || degree < 0 || degree > 90 || decimal.Round(degree, 1) != degree))
                    return Ok(Fail("修刃角度应为 0 到 90，最多一位小数"));
            }
            var imageIds = input.equipment.SelectMany(e => e.imageIds).Distinct().ToList();
            if (imageIds.Any(i => i <= 0) || imageIds.Count != input.equipment.Sum(e => e.imageIds.Count)
                || await _db.UploadFile.CountAsync(f => imageIds.Contains(f.id) && f.staff_id == staff.id && f.purpose == "内部养护开单") != imageIds.Count)
                return Ok(Fail("照片未上传成功，请重新上传"));
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            // 在幂等查询前取得统一锁，避免不同请求的可串行化范围锁与插入互相等待。
            await CareCardSaleService.LockAsync(_db, "internal-care-create");
            await CareCardSaleService.LockAsync(_db, "internal-care:" + input.requestId);
            var previous = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.type == InternalCareRules.OrderType && o.source_order_no == input.requestId);
            if (previous != null) { await tx.CommitAsync(); return Ok(new ApiResult<object> { code = 0, data = new { orderId = previous.id }, message = "" }); }
            var now = DateTime.Now;
            var prefix = InternalCareRules.BatchPrefix(shop.code, now);
            var codes = await _db.order.AsNoTracking().Where(o => o.code != null && o.code.StartsWith(prefix))
                .Select(o => o.code).ToListAsync();
            var batchCode = InternalCareRules.NextBatchCode(prefix, codes);
            if (batchCode == null) return Ok(Fail("该门店今天的内部养护批次号已用完"));
            var taskPrefix = InternalCareRules.TaskPrefix(now);
            var taskCodes = await _db.care.AsNoTracking().Where(c => c.task_flow_code != null && c.task_flow_code.StartsWith(taskPrefix))
                .Select(c => c.task_flow_code).ToListAsync();
            var firstTaskNumber = InternalCareRules.NextTaskSequence(taskPrefix, taskCodes, input.equipment.Count);
            if (firstTaskNumber == null) return Ok(Fail("今天的内部养护任务码不足，无法为所有装备编号"));
            int nextTaskNumber = firstTaskNumber.Value;
            var order = new Models.Order { type = InternalCareRules.OrderType, order_source = "internal_care", source_order_no = input.requestId,
                shop = input.shop.Trim(), code = batchCode, staff_id = staff.id, valid = 1, dealed = 1, biz_date = now, create_date = now };
            _db.order.Add(order);
            await _db.SaveChangesAsync();
            foreach (var e in input.equipment)
            {
                var care = new Care { order_id = order.id, biz_type = InternalCareRules.OrderType, equipment = e.equipment!,
                    serials = e.serials!.Trim(), brand = e.brand!.Trim(), scale = e.scale!.Trim(), valid = 1,
                    task_flow_code = taskPrefix + (nextTaskNumber++).ToString("D3", CultureInfo.InvariantCulture),
                    need_edge = e.edge ? 1 : 0, edge_degree = e.edge ? (string.IsNullOrWhiteSpace(e.edgeDegree) ? "89" : e.edgeDegree.Trim()) : null,
                    need_wax = e.wax ? 1 : 0, free_wax = e.machineWax ? 1 : 0, maintain_board = e.maintainBoard ? 1 : 0,
                    need_unwax = e.unwax ? 1 : 0, need_repair = e.repair ? 1 : 0,
                    repair_memo = e.repair ? e.repairMemo!.Trim() : null, create_date = now };
                _db.care.Add(care);
                await _db.SaveChangesAsync();
                foreach (int id in e.imageIds.Distinct()) _db.careImage.Add(new CareImage { care_id = care.id, image_id = id, title = "开单照片" });
                void Step(string name, int sort, string memo = "") => _db.careTask.Add(new CareTask { care_id = care.id, task_name = name, sort = sort, memo = memo, create_date = now });
                Step("安全检查", 10);
                if (e.edge) Step("修刃", 20, care.edge_degree ?? "89");
                if (e.repair) Step("维修", 30, care.repair_memo ?? "");
                if (e.wax) Step("热蜡", 40);
                if (e.machineWax) Step("机打蜡", 40);
                if (e.maintainBoard) for (int i = 0; i < CareController.CareMaintainBoardSteps.Length; i++) Step(CareController.CareMaintainBoardSteps[i], 40 + i);
                if (e.unwax) Step("刮蜡", 50);
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new ApiResult<object> { code = 0, data = new { orderId = order.id }, message = "" });
        }
    }
}
