using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Tickets;

namespace SnowmeetApi.Controllers;

/// <summary>
/// 餐饮订单赠券（用户 2027-01-02 定）：一桌不止一个人，店员选一种券和张数，
/// 出二维码让同桌的人各自扫（每人一张，领满为止），或者全部直接发给订单会员。
/// 沿用店员批次券的表和领取页，staff_coupon_batch.order_id 记是哪张订单赠的。
/// </summary>
[ApiController]
[Route("api/[controller]/[action]")]
public sealed class RestaurantGiftCouponController(ApplicationDBContext db, IConfiguration config) : ControllerBase
{
    public const int MaxCount = 50;
    public sealed class GiveInput
    {
        public int orderId { get; set; }
        public int templateId { get; set; }
        public int count { get; set; }
        public string way { get; set; } = ""; // qr、member
        public string requestId { get; set; } = "";
    }
    private static ApiResult<object?> Error(string message) => new() { code = 1, message = message, data = null };
    private static ApiResult<object?> Success(object data) => new() { code = 0, message = "", data = data };
    private async Task<Staff?> StaffFor(string sessionKey)
    {
        var staff = await Util.GetStaffBySessionKey(db, Util.UrlDecode(sessionKey ?? ""), "wechat_mini_openid");
        return staff != null && staff.valid == 1 && staff.title_level >= 100 ? staff : null;
    }
    private Task<Models.Order?> FindOrder(int id) => db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == id && o.type == "餐饮");
    private Task<Member?> FindMember(int? id) => db.member.AsNoTracking().Include(m => m.memberSocialAccounts.Where(a => a.valid == 1))
        .FirstOrDefaultAsync(m => m.id == id && m.valid == 1 && m.merge_id == null);
    private static bool Usable(TicketTemplate t) => TicketTemplateRules.ResolveTicketExpireDate(t, DateTime.Now).Date >= DateTime.Today;

    private async Task<object> StateOf(Models.Order order)
    {
        var member = order.member_id == null ? null : await FindMember(order.member_id);
        var cell = (member?.cell ?? "").Trim();
        var templates = (await db.ticketTemplate.AsNoTracking().Where(t => t.valid == 1 && t.hide == 0).OrderByDescending(t => t.id).ToListAsync())
            .Where(Usable).Select(t => new { t.id, name = (t.name ?? "").Trim(), type = (t.type ?? "").Trim() }).ToList();
        var rows = await (from s in db.staffCouponBatch.AsNoTracking()
            join b in db.ticketShareBatch.AsNoTracking() on s.batch_id equals b.id
            join t in db.ticketTemplate.AsNoTracking() on b.template_id equals t.id
            where s.order_id == order.id orderby b.id descending
            select new { b.id, s.mode, s.staff_id, t.name, total = b.max_claims ?? 0, claimed = b.claim_count, b.valid, b.create_date }).ToListAsync();
        var staffIds = rows.Select(r => r.staff_id).Distinct().ToList();
        var staffNames = await db.staff.AsNoTracking().Where(s => staffIds.Contains(s.id)).ToDictionaryAsync(s => s.id, s => (s.name ?? "").Trim());
        // 每张券是谁领的、用了没有。领券人看领取记录，券转赠后 ticket.member_id 会变成别人
        var batchIds = rows.Select(r => r.id).ToList();
        var tickets = await (from x in db.staffCouponBatchTicket.AsNoTracking()
            join t in db.ticket.AsNoTracking() on x.ticket_code equals t.code
            where batchIds.Contains(x.batch_id) orderby x.create_date, x.ticket_code
            select new { x.batch_id, x.member_id, x.create_date, code = t.code, holder = t.member_id, t.used, t.used_time, t.valid, t.expire_date }).ToListAsync();
        var memberIds = tickets.Select(t => (int?)t.member_id).Concat(tickets.Select(t => t.holder)).Where(i => i != null).Select(i => i!.Value).Distinct().ToList();
        var nicks = (await db.memberProfile.AsNoTracking().Where(m => memberIds.Contains(m.member_id)).Select(m => new { m.member_id, m.nick_name }).ToListAsync())
            .ToDictionary(m => m.member_id, m => (m.nick_name ?? "").Trim());
        var people = (await db.member.AsNoTracking().Include(m => m.memberSocialAccounts.Where(a => a.valid == 1)).Where(m => memberIds.Contains(m.id)).ToListAsync())
            .ToDictionary(m => m.id, m => {
                string name = (m.real_name ?? "").Trim(), num = (m.cell ?? "").Trim();
                return new { name = name.Length > 0 ? name : nicks.GetValueOrDefault(m.id) ?? "", cellTail = num.Length > 4 ? num[^4..] : num };
            });
        return new {
            canGive = order.valid == 1,
            member = member == null ? null : new { name = (member.real_name ?? "").Trim(), cellTail = cell.Length > 4 ? cell[^4..] : cell },
            templates,
            gifts = rows.Select(r => new { batchId = r.id, name = (r.name ?? "").Trim(), way = r.mode == "direct" ? "member" : "qr", r.total, r.claimed,
                open = r.mode != "direct" && r.valid == 1 && r.claimed < r.total, stopped = r.valid != 1,
                tickets = tickets.Where(t => t.batch_id == r.id).Select(t => new { t.code, name = people.GetValueOrDefault(t.member_id)?.name ?? "", cellTail = people.GetValueOrDefault(t.member_id)?.cellTail ?? "",
                    time = t.create_date.ToString("MM-dd HH:mm"),
                    status = t.valid != 1 ? "已作废" : t.used == 1 ? "已使用" : t.expire_date != null && t.expire_date.Value.Date < DateTime.Today ? "已过期" : "未使用",
                    usedTime = t.used == 1 ? t.used_time?.ToString("MM-dd HH:mm") ?? "" : "",
                    transferredTo = t.holder == null || t.holder == t.member_id ? null : people.GetValueOrDefault(t.holder.Value) }).ToList(),
                staffName = staffNames.GetValueOrDefault(r.staff_id) ?? "", time = r.create_date.ToString("yyyy-MM-dd HH:mm") }).ToList() };
    }

    [HttpGet]
    public async Task<ActionResult<ApiResult<object?>>> State(int orderId, string sessionKey)
    {
        if (await StaffFor(sessionKey) == null) return Ok(Error("没有权限"));
        var order = await FindOrder(orderId);
        return Ok(order == null ? Error("餐饮订单不存在") : Success(await StateOf(order)));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Give([FromBody] GiveInput input, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null) return Ok(Error("没有权限"));
        if (input.count < 1 || input.count > MaxCount) return Ok(Error($"张数须为 1～{MaxCount} 张"));
        if (input.way != "qr" && input.way != "member") return Ok(Error("请选择发放方式"));
        if (!Guid.TryParse(input.requestId, out var requestId)) return Ok(Error("请求编号无效"));
        string key = requestId.ToString("N"), mode = input.way == "qr" ? "multiple" : "direct";
        return Ok(await MiniTicketTransaction.Run(db, async () => {
            var order = await FindOrder(input.orderId);
            if (order == null) return Error("餐饮订单不存在");
            // 连点或网络重试：同一次操作只发一回
            var prior = await db.staffCouponBatch.AsNoTracking().FirstOrDefaultAsync(x => x.staff_id == staff.id && x.request_id == key);
            if (prior != null)
            {
                var sent = await db.ticketShareBatch.AsNoTracking().FirstAsync(b => b.id == prior.batch_id);
                return prior.order_id == order.id && prior.mode == mode && sent.template_id == input.templateId && sent.max_claims == input.count
                    ? Success(new { batchId = prior.batch_id, state = await StateOf(order) }) : Error("刚才那次已经发出，请关闭后刷新订单查看赠券记录");
            }
            if (order.valid != 1) return Error("订单已失效，不能赠券");
            var tpl = await db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(t => t.id == input.templateId && t.valid == 1 && t.hide == 0);
            if (tpl == null) return Error("这种券已停用");
            if (!Usable(tpl)) return Error("这种券已过期");
            Member? member = null;
            if (mode == "direct" && (member = order.member_id == null ? null : await FindMember(order.member_id)) == null)
                return Error("订单没有会员，请用二维码让顾客领取");
            var now = DateTime.Now;
            var batch = new TicketShareBatch { template_id = tpl.id, staff_id = staff.id, share_type = MiniTicketRules.StaffBatch,
                max_claims = input.count, claim_count = member == null ? 0 : input.count, valid = 1, create_date = now };
            db.ticketShareBatch.Add(batch);
            await db.SaveChangesAsync();
            var settings = new StaffCouponBatch { batch_id = batch.id, staff_id = staff.id, order_id = order.id, mode = mode,
                per_person_limit = member == null ? 1 : input.count, request_id = key };
            db.staffCouponBatch.Add(settings);
            if (member != null) await TicketShareController.IssueBatchTickets(db, config, batch, settings, tpl, member, input.count, now);
            await db.SaveChangesAsync();
            return Success(new { batchId = batch.id, state = await StateOf(order) });
        }));
    }

    /// <summary>停用还没领完的二维码；已经领走的券不受影响。</summary>
    [HttpPost]
    public async Task<ActionResult<ApiResult<object?>>> Stop(int batchId, string sessionKey)
    {
        var staff = await StaffFor(sessionKey);
        if (staff == null) return Ok(Error("没有权限"));
        return Ok(await MiniTicketTransaction.Run(db, async () => {
            var settings = await db.staffCouponBatch.AsNoTracking().FirstOrDefaultAsync(s => s.batch_id == batchId && s.order_id != null && s.mode == "multiple");
            var order = settings == null ? null : await FindOrder(settings.order_id!.Value);
            var batch = settings == null ? null : await db.ticketShareBatch.AsTracking().FirstOrDefaultAsync(b => b.id == batchId);
            if (order == null || batch == null) return Error("赠券二维码不存在");
            if (batch.valid == 1)
            {
                batch.valid = 0; batch.update_date = DateTime.Now;
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("ticket_share_batch", "valid", batch.id, "餐饮赠券停用二维码", null, staff.id, "1", "0", null));
                await db.SaveChangesAsync();
            }
            return Success(new { state = await StateOf(order) });
        }));
    }

    [HttpGet]
    public async Task<IActionResult> QrCode(int batchId, string sessionKey, [FromServices] IMiniTicketQrService qrService, string envVersion = "release")
    {
        if (await StaffFor(sessionKey) == null || !await db.staffCouponBatch.AsNoTracking().AnyAsync(s => s.batch_id == batchId && s.order_id != null && s.mode == "multiple"))
            return BadRequest(new { code = 1, message = "没有权限" });
        try { return File(await qrService.GetAsync(batchId, envVersion), "image/png"); }
        catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is IOException || e is HttpRequestException)
        { return BadRequest(new { code = 1, message = e.Message }); }
    }
}
