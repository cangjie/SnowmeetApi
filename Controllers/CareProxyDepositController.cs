using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.Deposit;

namespace SnowmeetApi.Controllers
{
    /// <summary>养护单「他人储值支付」。规则见 CareProxyDepositService。</summary>
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class CareProxyDepositController : ControllerBase
    {
        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;
        private readonly IHttpContextAccessor _http;

        public CareProxyDepositController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http)
        {
            _db = db;
            _config = config;
            _http = http;
        }

        public class CareLine
        {
            public string equipment { get; set; } = "";
            public string services { get; set; } = "";
        }

        public class CardView
        {
            public string shop { get; set; } = "";
            public string code { get; set; } = "";
            public DateTime bizDate { get; set; }
            public string customerText { get; set; } = "";
            public List<CareLine> cares { get; set; } = new();
            public double totalAmount { get; set; }
            public double depositPaid { get; set; }
            public string payerText { get; set; } = "";
            public double remaining { get; set; }
            public bool settled { get; set; }
            public bool closed { get; set; }
            public bool isOrderMember { get; set; }     // 打开卡片的是送板顾客本人
            public bool isPayer { get; set; }           // 打开卡片的是已经出过储值的人
            public double depositBalance { get; set; }  // 打开卡片的人可用的储值
            public double depositToPay { get; set; }    // 这次会从 TA 的储值里扣多少；0 = 不能付
        }

        public class PayRequest
        {
            public string token { get; set; } = "";
            public double amount { get; set; }          // 页面上显示的扣款金额，和后端算的不一致就不扣
        }

        public class RemainderRequest
        {
            public string token { get; set; } = "";
        }

        private OrderController Orders => new(_db, _config, _http);

        private ActionResult<ApiResult<T?>> Success<T>(T data) => Ok(new ApiResult<T?> { code = 0, message = "", data = data });
        private ActionResult<ApiResult<T?>> Fail<T>(string message) => Ok(new ApiResult<T?> { code = 1, message = message, data = default });

        // 和养护的收款、改单、关单用同一把订单锁；抛 InvalidOperationException = 整体回滚并把原因告诉页面
        private async Task<ActionResult<ApiResult<T?>>> Locked<T>(int orderId, Func<Task<T>> action)
        {
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
                T result = await action();
                await tx.CommitAsync();
                return Success(result);
            }
            catch (InvalidOperationException ex)
            {
                await tx.RollbackAsync();
                _db.ChangeTracker.Clear();
                return Fail<T>(ex.Message);
            }
        }

        private static double Money(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

        /// <summary>店员选「他人储值支付」：养护先生效开工，订单仍是未付清。重复点直接返回原来的卡片。</summary>
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> Start(int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return Fail<Models.Order>("没有权限");
            return await Locked(orderId, async () =>
            {
                var order = await Orders.GetOrder(orderId);
                if (order == null || order.type != "养护") throw new InvalidOperationException("未找到养护订单");
                if (order.closed == 1) throw new InvalidOperationException("订单已关闭");
                if (order.careProxyDeposit != null) return order;
                if (order.valid != 1 || order.recepting != 0) throw new InvalidOperationException("订单正在修改中，请先点击去结算");
                if (order.careCardSale != null || await CareCardSaleService.ContainsCardSaleAsync(_db, orderId))
                    throw new InvalidOperationException("购卡订单不能用他人储值支付");
                if (order.dealed != 0 || (order.cares ?? new List<Care>()).Any(c => c.task_flow_code != null))
                    throw new InvalidOperationException("订单已生效");
                if (order.member_id == null) throw new InvalidOperationException("请先录入送板顾客的手机号");
                double due = Money(order.paying_amount ?? 0);
                if (due <= 0) throw new InvalidOperationException("订单没有应付金额");
                if (Money(order.total_amount) != due || order.paidAmount > 0 || order.debts.Count > 0)
                    throw new InvalidOperationException("订单已有收款，不能改为他人储值支付");
                // 用了券、卡的单开工时就核销，和其它付款方式一样要先核验会员本人
                if (OrderVerifiedRules.CareRequiresMemberPayer(OrderVerifiedRules.CareUsesBenefit(false,
                        (order.cares ?? new List<Care>()).Select(c => (c.ticket_code ?? (c.coach_card_id != null ? "coach-card" : null), c.use_card))),
                        order.wechat_unverified))
                    throw new InvalidOperationException("本单用了卡券，请先完成微信身份核验");
                if (!await Orders.InvalidatePendingOrderPayments(order, staff.id, CareProxyDepositService.Scene))
                    throw new InvalidOperationException("原支付方式撤回失败，请重试");
                _db.careProxyDeposit.Add(new CareProxyDeposit { order_id = orderId, token = CareProxyDepositService.NewToken(),
                    staff_id = staff.id, create_date = DateTime.Now });
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "care_proxy_deposit", orderId, CareProxyDepositService.Scene,
                    null, staff.id, null, "1", "待他人用储值支付 " + due.ToString("0.00") + "，养护先开工"));
                await _db.SaveChangesAsync();
                await _db.order.Where(o => o.id == orderId).ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.pay_with_deposit, false)
                    .SetProperty(o => o.update_date, (DateTime?)DateTime.Now));
                _db.ChangeTracker.Clear();
                await new CareController(_db, _config, _http).EffectCareOrder(orderId);
                _db.ChangeTracker.Clear();
                return await Orders.GetOrder(orderId);
            });
        }

        /// <summary>打开小程序卡片看到的内容。拿到卡片的人都能看，手机号打码。</summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<CardView?>>> GetCard(string token, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var viewer = await Viewer(sessionKey, sessionType);
            var row = await FindRow(token);
            if (row == null) return Fail<CardView>("支付卡片无效");
            return Success(await BuildCard(row, viewer));
        }

        /// <summary>打开卡片的人用自己的储值支付。不够就扣光，差额由送板顾客自己付。</summary>
        [HttpPost]
        public async Task<ActionResult<ApiResult<CardView?>>> Pay([FromBody] PayRequest body, [FromQuery] string sessionKey,
            [FromQuery] string sessionType = "wechat_mini_openid")
        {
            var payer = await Viewer(sessionKey, sessionType);
            if (payer == null) return Fail<CardView>("没有找到你的会员信息");
            var row = await FindRow(body.token);
            if (row == null) return Fail<CardView>("支付卡片无效");
            var response = await Locked(row.order_id, async () =>
            {
                var order = await PayableOrder(row.order_id);
                if (order.member_id == payer.id) throw new InvalidOperationException("请把卡片转发给要付款的人");
                if ((await CareDepositPartService.GetDepositPaymentsAsync(_db, order.id)).Count > 0)
                    throw new InvalidOperationException("已经有人用储值支付过了，剩下的由送板顾客自己支付");
                await DepositSummaryService.LockMemberAsync(_db, payer.id);
                double remaining = Money(order.paying_amount ?? 0);
                double amount = Math.Min(await UsableDeposit(payer.id), remaining);
                if (amount <= 0) throw new InvalidOperationException("你没有可用的储值");
                if (Math.Abs(amount - body.amount) > 0.001) throw new InvalidOperationException("储值余额或应付金额有变化，请刷新后再付");
                // 应付要变了，之前出过的微信、支付宝收款单先作废，免得多收
                if (!await Orders.InvalidatePendingOrderPayments(order, null, CareProxyDepositService.Scene))
                    throw new InvalidOperationException("这张订单正在用其它方式付款，请稍后再试");
                await _db.SaveChangesAsync();
                _db.ChangeTracker.Clear();
                var payment = new OrderPayment
                {
                    order_id = order.id,
                    pay_method = CareDepositPartService.DepositPayMethod,
                    member_id = payer.id,
                    is_proxy_pay = true,
                    cell = string.IsNullOrWhiteSpace(payer.cell) ? null : payer.cell.Trim(),
                    amount = amount,
                    status = OrderPayment.PaymentStatus.待支付.ToString(),
                    deposit_type = "服务储值",
                    create_date = DateTime.Now
                };
                _db.orderPayment.Add(payment);
                await _db.SaveChangesAsync();
                if (await new DepositController(_db, _config).ConsumeDeposit(payment) == null)
                    throw new InvalidOperationException("储值扣款失败，请重试");
                await _db.careProxyDeposit.Where(p => p.id == row.id).ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.payer_member_id, (int?)payer.id)
                    .SetProperty(p => p.payment_id, (int?)payment.id)
                    .SetProperty(p => p.paid_date, (DateTime?)DateTime.Now));
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "paying_amount", order.id, CareProxyDepositService.Scene,
                    payer.id, null, remaining.ToString("0.00"), Money(remaining - amount).ToString("0.00"), "他人储值支付 " + amount.ToString("0.00")));
                await _db.SaveChangesAsync();
                _db.ChangeTracker.Clear();
                // 够付整单 → 订单付清；不够 → 应付变成差额
                await Orders.DealSuccessPaidOrder(order.id, payment.id);
                _db.ChangeTracker.Clear();
                return await BuildCard((await FindRow(row.token))!, payer);
            });
            if (response.Result is OkObjectResult { Value: ApiResult<CardView?> { code: 0, data.settled: true } })
                await new FoodVoucherService(_db, _config, _http).DispatchAsync("care_paid", row.order_id);
            return response;
        }

        /// <summary>送板顾客自己用微信付剩下的钱：返回付款单号，小程序转到通用付款页。</summary>
        [HttpPost]
        public async Task<ActionResult<ApiResult<int?>>> PayRemainder([FromBody] RemainderRequest body, [FromQuery] string sessionKey,
            [FromQuery] string sessionType = "wechat_mini_openid")
        {
            var viewer = await Viewer(sessionKey, sessionType);
            var row = viewer == null ? null : await FindRow(body.token);
            if (row == null) return Fail<int?>(viewer == null ? "没有找到你的会员信息" : "支付卡片无效");
            return await Locked<int?>(row.order_id, async () =>
            {
                var order = await PayableOrder(row.order_id);
                if (order.member_id != viewer!.id) throw new InvalidOperationException("差额由送板顾客本人支付");
                if (!await Orders.InvalidatePendingOrderPayments(order, null, "他人储值支付补差额"))
                    throw new InvalidOperationException("原支付方式撤回失败，请重试");
                var payment = new OrderPayment
                {
                    order_id = order.id,
                    amount = Money(order.paying_amount ?? 0),
                    pay_method = "微信支付",
                    mch_id = new TenpayController(_db, _config, _http).GetMchId(order),
                    create_date = DateTime.Now
                };
                _db.orderPayment.Add(payment);
                await _db.SaveChangesAsync();
                return payment.id;
            });
        }

        private async Task<Member?> Viewer(string sessionKey, string sessionType)
        {
            var helper = new MemberController(_db, _config);
            var member = await helper.GetMemberBySessionKey(Util.UrlDecode(sessionKey), sessionType);
            return member == null ? null : await helper.GetWholeMemberById(member.id);
        }

        private async Task<CareProxyDeposit?> FindRow(string? token)
        {
            token = (token ?? "").Trim();
            return token.Length == 0 ? null : await _db.careProxyDeposit.AsNoTracking().FirstOrDefaultAsync(p => p.token == token);
        }

        private async Task<Models.Order> PayableOrder(int orderId)
        {
            var order = await Orders.GetOrder(orderId);
            if (order == null || order.valid != 1) throw new InvalidOperationException("订单已失效");
            if (order.closed == 1) throw new InvalidOperationException("订单已关闭");
            if (order.dealed == 1 || Money(order.paying_amount ?? 0) <= 0) throw new InvalidOperationException("订单已付清");
            return order;
        }

        // 与 ConsumeDeposit 同一口径：服务储值、未过期的账户，向下取到分
        private async Task<double> UsableDeposit(int memberId)
        {
            var accounts = await new DepositController(_db, _config).GetMemberAccountAvaliable(memberId, "服务储值", "");
            return Math.Max(0, Math.Floor(accounts.Sum(a => a.avaliableAmount) * 100 + 0.0001) / 100);
        }

        private async Task<CardView> BuildCard(CareProxyDeposit row, Member? viewer)
        {
            var order = await Orders.GetOrder(row.order_id);
            var info = order.careProxyDeposit!;
            var view = new CardView
            {
                shop = (order.shop ?? "").Trim(),
                code = order.code ?? "",
                bizDate = order.biz_date,
                customerText = CareProxyDepositService.MemberText(order.member),
                cares = (order.cares ?? new List<Care>()).Where(c => c.valid == 1 && !c.is_cancel).Select(c => new CareLine
                {
                    equipment = string.Join(" ", new[] { c.equipment, c.brand, c.scale }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim())),
                    services = string.Join("、", (c.tasks ?? new List<CareTask>()).Select(t => (t.task_name ?? "").Trim())
                        .Where(n => n != "" && n != "安全检查" && n != "发板").Distinct())
                }).ToList(),
                totalAmount = Money(order.total_amount),
                depositPaid = info.depositPaid,
                payerText = info.payerText,
                remaining = info.remaining,
                settled = info.settled,
                closed = order.closed == 1 || order.valid != 1,
                isOrderMember = viewer != null && viewer.id == order.member_id,
                isPayer = viewer != null && viewer.id == row.payer_member_id
            };
            if (viewer != null && !view.settled && !view.closed && !view.isOrderMember && row.payment_id == null)
            {
                view.depositBalance = await UsableDeposit(viewer.id);
                view.depositToPay = Math.Min(view.depositBalance, view.remaining);
            }
            return view;
        }
    }
}
