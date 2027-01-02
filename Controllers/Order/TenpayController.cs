using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HttpHandlerDemo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using SKIT.FlurlHttpClient.Wechat.TenpayV3;
using SKIT.FlurlHttpClient.Wechat.TenpayV3.Models;
using SKIT.FlurlHttpClient.Wechat.TenpayV3.Settings;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Models.Users;
using wechat_miniapp_base.Models;
using SnowmeetApi.Controllers.User;
using Microsoft.VisualStudio.Web.CodeGenerators.Mvc.Templates.Blazor;
using AlipaySDKNet.OpenAPI.Model;
using SnowmeetApi.Services.Payments;

namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class TenpayController : ControllerBase
    {
        private struct DownloadUrl
        {
            public string download_url { get; set; }
        }


        public ApplicationDBContext _db;
        public IConfiguration _oriConfig;
        public IHttpContextAccessor _http;
        public OrderPaymentController _orderPaymentHelper;
        public RentController _rentHelper;
        public string _appId = "";

        public string _domain = "";

        public MemberController _memberHelper;
        public TenpayController(ApplicationDBContext context, IConfiguration config, IHttpContextAccessor httpContextAccessor)
        {

            _db = context;
            _oriConfig = config;
            _http = httpContextAccessor;
            _domain = _http.HttpContext.Request.Host.ToString();
            _orderPaymentHelper = new OrderPaymentController(context, config, httpContextAccessor);
            _appId = _oriConfig.GetSection("Settings").GetSection("AppId").Value.Trim();
            _rentHelper = new RentController(_db, _oriConfig, _http);
            _memberHelper = new MemberController(context, config);

        }
        [NonAction]
        public async Task<OrderPayment> TenpayRequest(OrderPayment payment, Models.Order order, bool needProfitShare = false)
        {
            payment.mch_id = GetMchId(order);
            if (payment == null || payment.mch_id == null
            || payment.status != OrderPayment.PaymentStatus.待支付.ToString())
            {
                return null;
            }
            // 2026-11-17 用户定：万龙租赁商户（1604236346）下的租赁订单是「非分账订单」：不带 profit_sharing 标识、need_share = 0
            // （不管调用方传了什么；以后不再冻结这些资金）。
            // 2026-11-25 用户定：新账号 1006012310（1018）反过来，凡是支付给它的一律是分账订单：带 profit_sharing、need_share = 1，
            // 资金冻结在「待分账」里防止自动提现，分账成功后第三天自动解冻（12-27 改）。
            if (SnowmeetApi.Helpers.WanlongShareRules.IsNoShareOrder(order.type, payment.mch_id))
            {
                payment.need_share = 0;
            }
            else if (SnowmeetApi.Helpers.WanlongShareRules.FreezeAllPayments(payment.mch_id))
            {
                payment.need_share = 1;
            }
            needProfitShare = SnowmeetApi.Helpers.WanlongShareRules.ResolveProfitSharing(order.type, payment.mch_id, needProfitShare);
            //List<PaymentShare> shares = await _db.paymentShare.Where(s => s.valid == 1 && s.submit_date == null)
            //    .AsNoTracking().ToListAsync();
            CreatePayTransactionJsapiRequest.Types.Detail detail = new CreatePayTransactionJsapiRequest.Types.Detail();
            detail.CostPrice = (int)Math.Round(order.totalCharge * 100, 0);
            List<CreatePayTransactionAppRequest.Types.Detail.Types.GoodsDetail> details = new List<CreatePayTransactionAppRequest.Types.Detail.Types.GoodsDetail>();
            for (int i = 0; i < order.fdOrders.Count; i++)
            {
                CreatePayTransactionAppRequest.Types.Detail.Types.GoodsDetail item = new CreatePayTransactionAppRequest.Types.Detail.Types.GoodsDetail()
                {
                    MerchantGoodsId = order.fdOrders[i].product_id.ToString(),
                    WechatpayGoodsId = null,
                    GoodsName = order.fdOrders[i].product_name,
                    Quantity = order.fdOrders[i].count,
                    UnitPrice = (int)Math.Round(order.fdOrders[i].unit_price * 100, 2)
                };
                details.Add(item);
            }
            detail.GoodsList = details;
            string notifyUrl = "https://" + SnowmeetApi.Helpers.PaymentNotifyRules.Host(_http.HttpContext.Request.Host) + "/api/Tenpay/TenpayPaymentCallBack/" + payment.mch_id.ToString();
            payment.notify = notifyUrl;
            _db.orderPayment.Entry(payment).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            //bool needProfitShare = !(shares == null || shares.Count == 0);
            string goodsName = order.description.Trim();
            switch (order.type.Trim())
            {
                case "零售":
                    goodsName = order.code.Trim();
                    break;
                default:
                    if (goodsName == "")
                    {
                        goodsName = order.type + " 临时订单";
                    }
                    break;
            }
            var client = await GetClient((int)payment.mch_id);
            var request = new CreatePayTransactionJsapiRequest()
            {
                OutTradeNumber = payment.out_trade_no.Trim(),
                AppId = _appId,
                Description = goodsName,
                ExpireTime = DateTimeOffset.Now.AddMinutes(60),
                NotifyUrl = notifyUrl,
                Amount = new CreatePayTransactionJsapiRequest.Types.Amount()
                {
                    Total = (int)Math.Round(payment.amount * 100, 0)
                },
                Payer = new CreatePayTransactionJsapiRequest.Types.Payer()
                {
                    OpenId = payment.open_id
                },
                Settlement = new CreatePayTransactionJsapiRequest.Types.Settlement()
                {
                    IsProfitSharing = needProfitShare
                },
                Detail = details.Count == 0 ? null : detail
            };
            var response = await client.ExecuteCreatePayTransactionJsapiAsync(request);
            // 2026-05-29: 把 GenerateParameters 移到 PrepayId 检查后,避免微信返 PrepayId=null 时
            // 抛 ArgumentNullException(latent bug)。失败时把响应序列化到日志便于排查微信侧拒绝原因。
            if (response == null || response.PrepayId == null || response.PrepayId.Trim().Equals(""))
            {
                Console.WriteLine($"TenpayRequest: PrepayId null/empty for payment {payment.id}, out_trade_no={payment.out_trade_no}, open_id={payment.open_id}, response={JsonConvert.SerializeObject(response)}");
                return null;
            }
            var paraMap = client.GenerateParametersForJsapiPayRequest(request.AppId, response.PrepayId);
            if (response != null && response.PrepayId != null && !response.PrepayId.Trim().Equals(""))
            {
                TenpaySet set = new TenpaySet()
                {
                    prepay_id = response.PrepayId.Trim(),
                    timeStamp = paraMap["timeStamp"].Trim(),
                    nonce = paraMap["nonceStr"].Trim(),
                    sign = paraMap["paySign"].Trim()

                };
                payment.app_id = _appId;
                payment.notify = notifyUrl.Trim();
                payment.nonce = set.nonce.Trim();
                payment.sign = set.sign.Trim();
                payment.out_trade_no = payment.out_trade_no;
                payment.prepay_id = set.prepay_id.Trim();
                payment.timestamp = set.timeStamp.Trim();
                payment.submit_time = DateTime.Now;
                //order.waiting_for_pay = 1;
                _db.Entry(payment).State = EntityState.Modified;
                _db.Entry(order).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                return payment;
            }
            return null;
        }
        [NonAction]
        public async Task<OrderPayment> TenpayRequest(int paymentId, string sessionKey, bool profitShare = false)
        {
            sessionKey = Util.UrlDecode(sessionKey.Trim());
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (user == null)
            {
                return null;
            }
            OrderPayment payment = await _db.OrderPayment.FindAsync(paymentId);
            if (payment == null)
            {
                return null;
            }
            OrderOnline order = await _db.OrderOnlines.FindAsync(payment.order_id);
            if (order == null)
            {
                return null;
            }
            if (!payment.pay_method.Trim().Equals("微信支付") || !payment.status.Trim().Equals("待支付"))
            {
                return null;
            }
            if (order.status.Trim().Equals("支付完成") || order.status.Trim().Equals("订单关闭"))
            {
                return null;
            }
            string timeStamp = Util.getTime13().ToString();
            int mchid = _orderPaymentHelper.GetMchId(order);


            string desc = "未知商品";

            if (order.type.Trim().StartsWith("店销"))
            {
                /*
                desc = order.shop.Trim() + order.type.Trim();
                var mi7Orders = await _db.mi7Order
                    .Where(o => o.order_id == order.id).ToArrayAsync();
                string mi7Nos = "";
                for (int i = 0; i < mi7Orders.Length; i++)
                {
                    mi7Nos = mi7Nos.Trim() + " " + ((mi7Orders[i].mi7_order_id == null) ? "紧急开单" : mi7Orders[i].mi7_order_id.Trim());
                }
                desc = desc + mi7Nos.Trim();
                */
                desc = "零售商品";
            }
            else if (order.type.Trim().StartsWith("服务"))
            {
                desc = "养护";
            }
            else
            {
                desc = "租赁";
            }
            if (order.type.Trim().Equals("服务"))
            {
                string name = "";
                var details = await _db.OrderOnlineDetails
                    .Where(d => d.OrderOnlineId == order.id).ToListAsync();
                for (int i = 0; i < details.Count; i++)
                {
                    Models.Product p = await _db.product.FindAsync(details[i].product_id);
                    if (p != null)
                    {
                        name = name + " " + p.name.Trim();
                    }
                }
                name = name.Trim();
                if (!name.Equals(""))
                {
                    desc = name;
                }
            }

            order.open_id = user.miniAppOpenId.Trim();
            _db.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();

            string notifyUrl = "https://" + _domain.Trim() + "/core/Tenpay/TenpayPaymentCallBack/" + mchid.ToString();
            string? outTradeNo = payment.out_trade_no;
            if (outTradeNo == null)
            {
                outTradeNo = order.id.ToString().PadLeft(6, '0') + payment.id.ToString().PadLeft(2, '0') + timeStamp.Substring(3, 10);
            }
            var client = await GetClient(mchid);
            var request = new CreatePayTransactionJsapiRequest()
            {
                OutTradeNumber = outTradeNo,
                AppId = _appId,
                Description = desc,
                ExpireTime = DateTimeOffset.Now.AddMinutes(30),
                NotifyUrl = notifyUrl,//wepayOrder.notify.Trim() + "/" + mchid.ToString(),
                Amount = new CreatePayTransactionJsapiRequest.Types.Amount()
                {
                    Total = (int)Math.Round(payment.amount * 100, 0)
                },
                Payer = new CreatePayTransactionJsapiRequest.Types.Payer()
                {
                    OpenId = user.miniAppOpenId.Trim()
                },
                Settlement = new CreatePayTransactionJsapiRequest.Types.Settlement()
                {
                    IsProfitSharing = profitShare
                }

            };


            var response = await client.ExecuteCreatePayTransactionJsapiAsync(request);
            // 2026-05-29: 把 GenerateParameters 移到 PrepayId 检查后,避免微信返 PrepayId=null 时
            // 抛 ArgumentNullException(latent bug)。失败时把响应序列化到日志便于排查微信侧拒绝原因。
            if (response == null || response.PrepayId == null || response.PrepayId.Trim().Equals(""))
            {
                Console.WriteLine($"TenpayRequest: PrepayId null/empty for payment {payment.id}, out_trade_no={payment.out_trade_no}, open_id={payment.open_id}, response={JsonConvert.SerializeObject(response)}");
                return null;
            }
            var paraMap = client.GenerateParametersForJsapiPayRequest(request.AppId, response.PrepayId);
            if (response != null && response.PrepayId != null && !response.PrepayId.Trim().Equals(""))
            {
                TenpaySet set = new TenpaySet()
                {
                    prepay_id = response.PrepayId.Trim(),
                    timeStamp = paraMap["timeStamp"].Trim(),
                    nonce = paraMap["nonceStr"].Trim(),
                    sign = paraMap["paySign"].Trim()

                };
                payment.mch_id = mchid;
                payment.open_id = user.miniAppOpenId.Trim();
                payment.app_id = _appId;
                payment.notify = notifyUrl.Trim();
                payment.nonce = set.nonce.Trim();
                payment.sign = set.sign.Trim();
                payment.out_trade_no = outTradeNo;
                payment.prepay_id = set.prepay_id.Trim();
                payment.timestamp = set.timeStamp.Trim();
                _db.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                return payment;
            }
            return null;
        }
        [HttpPost("{mchid}")]
        public async Task<ActionResult<string>> TenpayPaymentCallback(int mchid,
            [FromHeader(Name = "Wechatpay-Timestamp")] string timeStamp,
            [FromHeader(Name = "Wechatpay-Nonce")] string nonce,
            [FromHeader(Name = "Wechatpay-Signature")] string paySign,
            [FromHeader(Name = "Wechatpay-Serial")] string serial)
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            string postJson = await reader.ReadToEndAsync();
            string apiKey = "";
            WepayKey key = _db.wepayKeys.Find(mchid);
            if (key == null)
            {
                return NotFound();
            }
            apiKey = key.api_key.Trim();
            if (apiKey == null || apiKey.Trim().Equals(""))
            {
                return NotFound();
            }
            string path = $"{Environment.CurrentDirectory}";
            if (path.StartsWith("/"))
            {
                path = path + "/WepayCertificate/";
            }
            else
            {
                path = path + "\\WepayCertificate\\";
            }
            string dateStr = DateTime.Now.Year.ToString() + DateTime.Now.Month.ToString().PadLeft(2, '0')
                + DateTime.Now.Day.ToString().PadLeft(2, '0');
            using (StreamWriter fw = new StreamWriter(path + "callback_origin_" + dateStr + ".txt", true))
            {
                fw.WriteLine(DateTimeOffset.Now.ToString());
                fw.WriteLine(serial);
                fw.WriteLine(timeStamp);
                fw.WriteLine(nonce);
                fw.WriteLine(paySign);
                fw.WriteLine(postJson);
                fw.WriteLine("");
                fw.WriteLine("--------------------------------------------------------");
                fw.WriteLine("");
                fw.Close();
            }

            bool valid = false;
            try
            {
                var options = new WechatTenpayClientOptions()
                {
                    MerchantId = key.mch_id.Trim(),
                    MerchantV3Secret = apiKey,
                    MerchantCertificateSerialNumber = key.key_serial,
                    MerchantCertificatePrivateKey = key.private_key
                };
                // 回调头 Wechatpay-Serial 是平台证书序列号（老商户）或微信支付公钥 ID（PUB_KEY_ID_…，公钥模式商户）
                WepayPlatformCertificates.ApplyCallbackAuth(options, key, serial, path);

                var client = new WechatTenpayClient(options);
                valid = client.VerifyEventSignature(timeStamp, nonce, postJson, paySign, serial);

                if (valid)
                {
                    var callbackModel = client.DeserializeEvent(postJson);
                    if ("TRANSACTION.SUCCESS".Equals(callbackModel.EventType))
                    {
                        /* 根据事件类型，解密得到支付通知敏感数据 */

                        var callbackResource = client.DecryptEventResource<SKIT.FlurlHttpClient.Wechat.TenpayV3.Events.TransactionResource>(callbackModel);
                        string outTradeNumber = callbackResource.OutTradeNumber;
                        string transactionId = callbackResource.TransactionId;
                        string callbackStr = Newtonsoft.Json.JsonConvert.SerializeObject(callbackResource);
                        try
                        {
                            using (StreamWriter sw = new StreamWriter(path + "callback_decrypt_" + dateStr + ".txt", true))
                            {
                                sw.WriteLine(DateTimeOffset.Now.ToString());
                                sw.WriteLine(callbackStr);
                                sw.WriteLine("");
                                sw.Close();
                            }
                        }
                        catch
                        {

                        }
                        OrderPayment sucPay = await _db.OrderPayment.Where(p => (p.out_trade_no.Trim().Equals(outTradeNumber.Trim())
                            && p.status.Trim().Equals(OrderPayment.PaymentStatus.待支付.ToString()) && p.pay_method.Trim().Equals("微信支付")))
                            .OrderByDescending(p => p.id).AsNoTracking().FirstOrDefaultAsync();
                        if (sucPay != null)
                        {
                            sucPay.wepay_trans_id = transactionId.Trim();
                            sucPay.status = OrderPayment.PaymentStatus.支付成功.ToString();
                            sucPay.paid_date = DateTime.Now;
                            sucPay.update_date = DateTime.Now;
                            sucPay.valid = 1;
                            _db.OrderPayment.Entry(sucPay).State = EntityState.Modified;
                            CoreDataModLog log = new CoreDataModLog()
                            {
                                table_name = "Order",
                                field_name = "OrderState",
                                key_value = sucPay.order_id,
                                prev_value = null,
                                current_value = Models.Order.OrderStatus.支付成功.ToString(),
                                staff_id = null,
                                is_manual = 1,
                                scene = "微信支付成功",
                                create_date = (DateTime)sucPay.update_date
                            };
                            await _db.coreDataModLog.AddAsync(log);
                            CoreDataModLog logPayment = new CoreDataModLog()
                            {
                                table_name = "order_payment",
                                field_name = "status",
                                key_value = sucPay.id,
                                prev_value = OrderPayment.PaymentStatus.待支付.ToString(),
                                current_value = OrderPayment.PaymentStatus.支付成功.ToString(),
                                staff_id = null,
                                is_manual = 1,
                                scene = "微信支付成功",
                                create_date = (DateTime)sucPay.update_date
                            };
                            await _db.coreDataModLog.AddAsync(logPayment);
                            await _db.SaveChangesAsync();

                            OrderController _orderHelper = new OrderController(_db, _oriConfig, _http);
                            try
                            {
                                await _orderHelper.DealSuccessPaidOrder(sucPay.order_id, sucPay.id);
                            }
                            catch(Exception err)
                            {
                                CoreDataModLog callBackLog = CoreDataModLog.CreateManualLog("Order", "Exception", sucPay.order_id, "支付回调", null, null, null, err.ToString(), "");
                                await _db.coreDataModLog.AddAsync(callBackLog);
                                await _db.SaveChangesAsync();

                            }
                        }
                    }
                }

            }
            catch (Exception err)
            {
                Console.WriteLine(err.ToString());
            }
            // 验签不过，或者连验签都做不了（比如证书序列号不认识）
            if (!valid)
            {
                return RejectCallbackSignature("支付", mchid, serial);
            }
            return "{ \r\n \"code\": \"SUCCESS\", \r\n \"message\": \"成功\" \r\n}";
        }

        // 微信要求回调验签不过时回 4xx / 5xx，它会带正确签名重发；回 SUCCESS 它就当送到了。
        // 微信不定期发的签名探测（Wechatpay-Signature 以 WECHATPAY/SIGNTEST/ 开头）也按验签不过处理。
        private ActionResult<string> RejectCallbackSignature(string kind, int mchid, string serial)
        {
            Console.WriteLine("[微信" + kind + "回调] 验签失败 mch=" + mchid + " serial=" + serial);
            return StatusCode(401, "{ \r\n \"code\": \"FAIL\", \r\n \"message\": \"验签失败\" \r\n}");
        }
        [NonAction]
        public async Task<OrderPaymentRefund> Refund(int refundId, bool approvedRentalCardDeposit = false)
        {
            OrderPaymentRefund refund = await _db.orderPaymentRefund.FindAsync(refundId);
            OrderPayment payment = await _db.OrderPayment.FindAsync(refund.payment_id);
            if (refund.card_refund_batch_id != null && refund.state == 1) return refund;
            if (await SnowmeetApi.Services.CareCardSaleService.ContainsCardSaleAsync(_db, payment.order_id)
                && !approvedRentalCardDeposit
                && !await SnowmeetApi.Services.CardOrderRefundService.IsApprovedChannelRequestAsync(_db, refund.id))
            {
                refund.memo = "含卡订单不允许退款，取消养护只返还次数";
                refund.state = 0;
                await _db.SaveChangesAsync();
                return refund;
            }
            var refunds = await _db.orderPaymentRefund
                .Where(r => r.payment_id == payment.id)
                .AsNoTracking().ToListAsync();
            string notifyUrl = payment.notify.Trim().Replace("https://", "").Split('/')[0].Trim();
            // 本控制器的路由是 api/[controller]/[action]，线上 /core/Tenpay/RefundCallback/* 返回 404（/api/... 才是 POST 路由），
            // 通知地址写成 /core 微信永远回调不到；支付回调（TenpayPaymentCallBack）用的就是 /api
            notifyUrl = "https://" + notifyUrl + "/api/Tenpay/RefundCallback/" + payment.mch_id.ToString();
            refund.notify_url = notifyUrl.Trim();
            if (refund.card_refund_batch_id != null)
                await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.notify_url, notifyUrl));
            else
            {
                _db.orderPaymentRefund.Entry(refund).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            var client = await GetClient((int)payment.mch_id);
            var request = new CreateRefundDomesticRefundRequest()
            {
                OutTradeNumber = payment.out_trade_no.Trim(),
                OutRefundNumber = refund.out_refund_no.Trim(),
                Amount = new CreateRefundDomesticRefundRequest.Types.Amount()
                {
                    Total = (int)Math.Round(payment.amount * 100, 0),
                    Refund = (int)(Math.Round(refund.amount * 100))
                },
                Reason = refund.reason,
                NotifyUrl = refund.notify_url.Trim(),

            };
            var response = await client.ExecuteCreateRefundDomesticRefundAsync(request);
            try
            {
                string refundStrId = (response.RefundId ?? "").Trim();
                if (refundStrId == "")
                {
                    if (refund.card_refund_batch_id != null)
                    {
                        // 渠道错误可能是系统超时或结果不明，不能据此解冻卡。
                        refund.card_refund_state = "unknown";
                        refund.memo = response.ErrorMessage ?? "";
                        await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                            .ExecuteUpdateAsync(s => s.SetProperty(r => r.card_refund_state, "unknown")
                                .SetProperty(r => r.memo, refund.memo));
                    }
                    return refund;
                }
                refund.refund_id = refundStrId;
                if (refund.card_refund_batch_id != null)
                    await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.refund_id, refundStrId)
                            .SetProperty(r => r.card_refund_state, "pending"));
                else
                {
                    _db.Entry<OrderPaymentRefund>(refund).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                return refund;
            }
            catch
            {
                refund.memo = (response.ErrorMessage ?? "").Trim();
                if (refund.card_refund_batch_id != null)
                    await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.memo, refund.memo)
                            .SetProperty(r => r.card_refund_state, "unknown"));
                else
                {
                    _db.Entry<OrderPaymentRefund>(refund).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                return refund;
            }
        }
        // 退款成功后的落库：回调和主动查询共用。sideEffects 控制是否执行订单类型相关的后续（雪票会记退款金额、取消赠券），
        // 补很久以前的历史状态时不要重放这些后续。
        // 回调和主动查询可能同时到，已经落成成功的不再重复执行后续（雪票退款后续会取消赠券、记退款金额）
        static readonly SemaphoreSlim RefundApplyLock = new SemaphoreSlim(1, 1);

        [NonAction]
        public async Task ApplyRefundSuccess(OrderPaymentRefund refund, OrderPayment payment, string? transactionId, bool sideEffects)
        {
            await RefundApplyLock.WaitAsync();
            try
            {
                if (refund.card_refund_batch_id != null)
                {
                    string channelTransactionId = (transactionId ?? "").Trim();
                    int updated = await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.state, 1)
                            .SetProperty(r => r.card_refund_state, "success")
                            .SetProperty(r => r.memo, transactionId ?? "")
                            .SetProperty(r => r.TransactionId, channelTransactionId)
                            .SetProperty(r => r.update_date, DateTime.Now));
                    await new SnowmeetApi.Services.CardOrderRefundService(_db).ReconcileAsync(refund.card_refund_batch_id.Value);
                    if (updated == 1 && sideEffects)
                        await _orderPaymentHelper.SetPaymentRefundSuccess(payment.id, refund.id);
                    return;
                }
                // 养护退款成功状态与自动关单、退券返次同一事务；失败时状态回滚，微信回调或主动查询可重试。
                if (sideEffects && await _db.order.AsNoTracking().AnyAsync(o => o.id == payment.order_id && o.type == "养护"))
                {
                    await using var careTx = _db.Database.CurrentTransaction == null
                        ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
                    try
                    {
                        await SnowmeetApi.Services.CareCardSaleService.LockAsync(_db, "care-card-order:" + payment.order_id);
                        await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0)
                            .ExecuteUpdateAsync(s => s.SetProperty(r => r.state, 1)
                                .SetProperty(r => r.memo, transactionId ?? "")
                                .SetProperty(r => r.TransactionId, (transactionId ?? "").Trim())
                                .SetProperty(r => r.update_date, DateTime.Now));
                        await new SnowmeetApi.Services.CareRefundClosureService(_db).TryApplyAsync(payment.order_id);
                        if (careTx != null) await careTx.CommitAsync();
                    }
                    catch
                    {
                        if (careTx != null) { await careTx.RollbackAsync(); _db.ChangeTracker.Clear(); }
                        throw;
                    }
                    return;
                }
                int currentState = await _db.orderPaymentRefund.AsNoTracking()
                    .Where(r => r.id == refund.id).Select(r => r.state).FirstOrDefaultAsync();
                if (currentState == 1)
                {
                    if (refund.card_refund_batch_id != null)
                        await new SnowmeetApi.Services.CardOrderRefundService(_db).ReconcileAsync(refund.card_refund_batch_id.Value);
                    return;
                }
                refund.state = 1;
                if (refund.card_refund_batch_id != null) refund.card_refund_state = "success";
                refund.memo = transactionId ?? "";
                refund.TransactionId = (transactionId ?? "").Trim();
                refund.update_date = DateTime.Now;
                _db.Entry(refund).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                if (refund.card_refund_batch_id != null)
                    await new SnowmeetApi.Services.CardOrderRefundService(_db).ReconcileAsync(refund.card_refund_batch_id.Value);
                if (sideEffects)
                {
                    await _orderPaymentHelper.SetPaymentRefundSuccess(payment.id, refund.id);
                }
            }
            finally
            {
                RefundApplyLock.Release();
            }
        }

        static readonly SemaphoreSlim RefundSyncLock = new SemaphoreSlim(1, 1);

        // 主动向微信查退款结果，把还是「处理中」(state=0) 的退款落成成功。
        // 微信的退款成功回调从 2026-07 中旬起没有更新过库里的状态（原因要看服务器回调日志），不能只靠回调。
        // days：只查最近这么多天创建的退款；sideEffects=0 只改状态、不重放雪票退款后续（补历史数据用）。
        // 查到的状态以微信为准，幂等：已经是成功的不会再查，重复调用不会重复执行后续。
        [HttpGet]
        public async Task<ActionResult<object>> SyncPendingRefunds(int days = 3, int sideEffects = 1)
        {
            await RefundSyncLock.WaitAsync();
            try
            {
                DateTime from = DateTime.Now.AddDays(-Math.Max(days, 1));
                List<OrderPaymentRefund> pending = await _db.orderPaymentRefund
                    .Where(r => r.state == 0 && ((r.refund_id != null && r.refund_id != "" && r.create_date > from)
                        || (r.card_refund_batch_id != null && (r.card_refund_state == "pending"
                            || r.card_refund_state == "unknown" || r.card_refund_state == "sending" || r.card_refund_state == "retryable"))))
                    .OrderBy(r => r.id).ToListAsync();
                int succeeded = 0, other = 0, failed = 0;
                foreach (OrderPaymentRefund refund in pending)
                {
                    try
                    {
                        OrderPayment payment = await _db.OrderPayment.AsNoTracking().FirstOrDefaultAsync(p => p.id == refund.payment_id);
                        if (payment == null || payment.mch_id == null || !payment.pay_method.Trim().Equals("微信支付"))
                        {
                            continue;
                        }
                        var client = await GetClient((int)payment.mch_id);
                        var response = await client.ExecuteGetRefundDomesticRefundByOutRefundNumberAsync(
                            new GetRefundDomesticRefundByOutRefundNumberRequest() { OutRefundNumber = refund.out_refund_no.Trim() });
                        if (!response.IsSuccessful())
                        {
                            if (refund.card_refund_batch_id != null && response.ErrorCode == "RESOURCE_NOT_EXISTS"
                                && refund.create_date <= DateTime.Now.AddSeconds(-10))
                            {
                                // 查询确认暂无退款单，可按原退款单号重试；保持冻结且继续查询。
                                await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0
                                        && (r.card_refund_state == "sending" || r.card_refund_state == "unknown" || r.card_refund_state == "retryable"))
                                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.card_refund_state, "retryable"));
                            }
                            failed++;
                            Console.WriteLine("[微信退款查询] 失败 refund=" + refund.id + " " + response.ErrorMessage);
                            continue;
                        }
                        if ("SUCCESS".Equals(response.Status))
                        {
                            await ApplyRefundSuccess(refund, payment, response.TransactionId, sideEffects == 1);
                            succeeded++;
                        }
                        else if (refund.card_refund_batch_id != null && "CLOSED".Equals(response.Status))
                        {
                            await _db.orderPaymentRefund.Where(r => r.id == refund.id && r.state == 0 && r.card_refund_state != "success")
                                .ExecuteUpdateAsync(s => s.SetProperty(r => r.card_refund_state, "failed")
                                    .SetProperty(r => r.memo, "微信确认退款已关闭").SetProperty(r => r.refund_id, ""));
                            await new SnowmeetApi.Services.CardOrderRefundService(_db).ReconcileAsync(refund.card_refund_batch_id.Value);
                            other++;
                        }
                        else
                        {
                            other++;
                        }
                    }
                    catch (Exception err)
                    {
                        failed++;
                        Console.WriteLine("[微信退款查询] 出错 refund=" + refund.id + " " + err.Message);
                    }
                }
                if (await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.card_refund_batch_id != null
                    && r.state == 0 && (r.card_refund_state == "sending" || r.card_refund_state == "unknown")
                    && _db.orderPayment.Any(p => p.id == r.payment_id && p.pay_method == "支付宝")))
                {
                    try { await new AliController(_db, _oriConfig, _http).SyncUnknownCardRefunds(); }
                    catch (Exception ex) { Console.WriteLine("[支付宝含卡退款查询] 无法查询 " + ex.GetType().Name); }
                }
                var openBatches = await _db.cardOrderRefundBatch.AsNoTracking()
                    .Where(b => b.status == "processing").Select(b => b.id).ToListAsync();
                foreach (int batchId in openBatches)
                {
                    try { await new SnowmeetApi.Services.CardOrderRefundService(_db).ReconcileAsync(batchId); }
                    catch (Exception ex) { Console.WriteLine("[含卡整单退款] 状态核对失败 batch=" + batchId + " " + ex.GetType().Name); }
                }
                return Ok(new { total = pending.Count, succeeded, notYet = other, failed });
            }
            finally
            {
                RefundSyncLock.Release();
            }
        }

        [HttpPost("{mchid}")]
        public async Task<ActionResult<string>> RefundCallback(int mchid, [FromBody] object postData)
        {
            string paySign = _http.HttpContext.Request.Headers["Wechatpay-Signature"].ToString();
            string nonce = _http.HttpContext.Request.Headers["Wechatpay-Nonce"].ToString();
            string serial = _http.HttpContext.Request.Headers["Wechatpay-Serial"].ToString();
            string timeStamp = _http.HttpContext.Request.Headers["Wechatpay-Timestamp"].ToString();


            string path = $"{Environment.CurrentDirectory}";
            if (path.StartsWith("/"))
            {
                path = path + "/WepayCertificate/";
            }
            else
            {
                path = path + "\\WepayCertificate\\";
            }
            string dateStr = DateTime.Now.Year.ToString() + DateTime.Now.Month.ToString().PadLeft(2, '0')
                + DateTime.Now.Day.ToString().PadLeft(2, '0');
            //string postJson = Newtonsoft.Json.JsonConvert.SerializeObject(postData);
            //path = path + "callback_" +  + ".txt";
            // 此文本只添加到文件一次。
            using (StreamWriter fw = new StreamWriter(path + "callback_origin_refund_" + dateStr + ".txt", true))
            {
                await fw.WriteLineAsync(DateTimeOffset.Now.ToString());


                await fw.WriteLineAsync(paySign);
                await fw.WriteLineAsync(nonce);
                await fw.WriteLineAsync(serial);
                await fw.WriteLineAsync(timeStamp);
                await fw.WriteLineAsync(postData.ToString());
                await fw.WriteLineAsync("--------------------------------------------------------");
                await fw.WriteLineAsync("");
                fw.Close();
            }




            string apiKey = "";
            WepayKey key = _db.wepayKeys.Find(mchid);

            if (key == null)
            {
                return NotFound();
            }

            apiKey = key.api_key.Trim();

            var options = new WechatTenpayClientOptions()
            {
                MerchantV3Secret = apiKey
            };
            WepayPlatformCertificates.ApplyCallbackAuth(options, key, serial, path);

            var client = new WechatTenpayClient(options);
            bool valid = client.VerifyEventSignature(timeStamp, nonce, postData.ToString(), paySign, serial);

            if (valid)
            {
                var callbackModel = client.DeserializeEvent(postData.ToString());
                if ("REFUND.SUCCESS".Equals(callbackModel.EventType))
                {
                    try
                    {
                        var callbackResource = client.DecryptEventResource<SKIT.FlurlHttpClient.Wechat.TenpayV3.Events.RefundResource>(callbackModel);
                        OrderPayment payment = await _db.OrderPayment
                            .Where(p => p.out_trade_no.Trim().Equals(callbackResource.OutTradeNumber)
                            && p.pay_method.Trim().Equals("微信支付") && p.status.Trim().Equals("支付成功"))
                            .OrderByDescending(p => p.id).FirstAsync();


                        double refundAmount = Math.Round(((double)callbackResource.Amount.Total) / 100, 2);
                        OrderPaymentRefund refund = await _db.orderPaymentRefund
                            .Where(r => (r.refund_id.Trim().Equals(callbackResource.RefundId.Trim()))).FirstAsync();

                        await ApplyRefundSuccess(refund, payment, callbackResource.TransactionId, true);
                    }
                    catch (Exception err)
                    {
                        // 以前这里什么都不记，回调处理失败了没人知道；SyncPendingRefunds 会兜底，但要留下线索
                        Console.WriteLine("[微信退款回调] 处理失败 mch=" + mchid + " " + err.Message);
                    }
                }

            }
            else
            {
                return RejectCallbackSignature("退款", mchid, serial);
            }
            return "{ \r\n \"code\": \"SUCCESS\", \r\n \"message\": \"成功\" \r\n}";
        }

        [HttpGet("{mchId}")]
        public async Task<string> BindKol(int mchId, int kolId)
        {
            string ret = "";

            Kol kol = await _db.kol.FindAsync(kolId);

            var req = new AddProfitSharingReceiverRequest()
            {
                AppId = _appId,
                Type = "PERSONAL_OPENID",
                Account = kol.wechat_open_id.Trim(),
                RelationType = "USER"
            };
            var client = await GetClient(mchId);
            var res = await client.ExecuteAddProfitSharingReceiverAsync(req);
            ret = res.IsSuccessful().ToString().ToLower();
            if (ret.Equals("true"))
            {
                kol.wechat_bind = 1;
                _db.kol.Entry(kol).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            return ret;
        }
        /*
        [HttpGet]
        public async Task AddShareReceiver(int mid, string mchId, string type)
        {
            var client = await GetClient(mid);
            WepayKey key = await _db.WepayKeys.Where(k => k.id == mid).AsNoTracking().FirstOrDefaultAsync();
            //string cer = 
            var req = new AddProfitSharingReceiverRequest()
            {
                AppId = _appId,
                Type = type,
                Account = mchId,
                RelationType = "USER",
                //WechatpaySerialNumber = key.key_serial,
                Name = "崇礼区司诺密特餐吧"
            };
            var newReq = client.EncryptRequestSensitiveProperty(req);
            var res = await client.ExecuteAddProfitSharingReceiverAsync(newReq);
            string ret = res.IsSuccessful().ToString().ToLower();
            Console.WriteLine(ret);
        }
        */
        [HttpGet("{relationId}")]
        public async Task AddShareReciverTest(int relationId, int paymentMchId)
        {
            OrderShareRelation relation = await _db.orderShareRelation.Where(r => r.id == relationId)
                .AsNoTracking().FirstOrDefaultAsync();
            bool ret = await AddShareReciver(paymentMchId, relation);
        }
        [NonAction]
        public async Task<bool> AddShareReciver(int paymentMchId, OrderShareRelation relation)
        {
            var client = await GetClient(paymentMchId);
            string type = relation.type == "公司" ? "MERCHANT_ID" : "PERSONAL_OPENID";
            var req = new AddProfitSharingReceiverRequest()
            {
                AppId = _appId,
                Type = type,
                Account = relation.wepay_account_num,
                RelationType = "USER"
            };
            if (type == "MERCHANT_ID")
            {
                req.Name = relation.wepay_account_name;
                req = client.EncryptRequestSensitiveProperty(req);
            }
            var res = await client.ExecuteAddProfitSharingReceiverAsync(req);
            return res.IsSuccessful();
        }
        
        [HttpGet]
        public async Task UnFreezeAll(int mchId)
        {
            DateTime startDate = DateTime.Parse("2024-10-15");
            List<OrderPayment> pList = await _db.OrderPayment
                .Where(p => p.create_date > startDate && p.status.Trim().Equals("支付成功") && p.mch_id == mchId)
                .OrderByDescending(p => p.id).AsNoTracking().ToListAsync();
            for (int i = 0; i < pList.Count; i++)
            {
                try
                {
                    await ShareFinish(pList[i].id, "雪季结束");
                }
                catch
                {

                }
            }
        }
        
        [HttpGet]
        public async Task ShareFinish(int paymentId, string description)
        {
            OrderPayment payment = await _db.OrderPayment.FindAsync(paymentId);
            WechatTenpayClient client = await GetClient((int)payment.mch_id);
            WepayKey key = await _db.wepayKeys.FindAsync(payment.mch_id);
            //var req = CreateProfitSharingReturnOrderRequest
            var req = new SetProfitSharingOrderUnfrozenRequest()
            {
                TransactionId = payment.wepay_trans_id,
                OutOrderNumber = payment.out_trade_no.Trim(),
                Description = description
            };
            var res = await client.ExecuteSetProfitSharingOrderUnfrozenAsync(req);
        }
        
        [NonAction]
        public async Task<PaymentShare> Settle(PaymentShare share)
        {
            if (!share.valid && share.submit_time != null)
            {
                return null;
            }
            if (share.orderShare == null)
            {
                share.orderShare = await _db.orderShare.Where(s => s.id == share.share_id).Include(s => s.relation)
                    .AsNoTracking().FirstOrDefaultAsync();
            }
            if (share.orderShare.relation == null)
            {
                share.orderShare.relation = await _db.orderShareRelation.Where(r => r.id == share.orderShare.relation_id)
                    .AsNoTracking().FirstOrDefaultAsync();
            }
            share.submit_time = DateTime.Now;
            share.update_date = DateTime.Now;
            _db.paymentShare.Entry(share).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            WechatTenpayClient client = await GetClient((int)share.payment.mch_id);
            CreateProfitSharingOrderRequest.Types.Receiver r = new CreateProfitSharingOrderRequest.Types.Receiver()
            {
                Type = share.orderShare.relation.wepay_account_type,
                Account = share.orderShare.relation.wepay_account_num,
                Amount = (int)Math.Round(share.amount * 100),
                Description = share.out_trade_no
            };
            List<CreateProfitSharingOrderRequest.Types.Receiver> rl = new List<CreateProfitSharingOrderRequest.Types.Receiver>();
            rl.Add(r);
            var req = new CreateProfitSharingOrderRequest()
            {
                AppId = _appId,
                TransactionId = (string)share.payment.wepay_trans_id,
                OutOrderNumber = share.out_trade_no,
                ReceiverList = rl
            };
            var res = await client.ExecuteCreateProfitSharingOrderAsync(req);
            if (res.IsSuccessful())
            {
                share.success = true;
                share.response_content = res.OrderId;
            }
            else
            {
                share.response_content = res.ErrorCode + ":" + res.ErrorMessage.Trim();
            }
            share.response_time = DateTime.Now;
            share.update_date = DateTime.Now;
            _db.paymentShare.Entry(share).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return share;
        }
        /*
        [HttpGet]
        public async Task ShareToMerchantTest(int paymentId)
        {
            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId)
                .Include(p => p.refunds.Where(r => r.state == 1 || r.refund_id != ""))
                .AsNoTracking().FirstOrDefaultAsync();
            double shareAmount = (payment.amount - payment.refundedAmount)/2;
            WechatTenpayClient client = await GetClient((int)payment.mch_id);
            CreateProfitSharingOrderRequest.Types.Receiver r = new CreateProfitSharingOrderRequest.Types.Receiver()
            {
                Type = "MERCHANT_ID",
                Account = "1604236346",
                Amount = (int)Math.Round(shareAmount * 100),
                Description = "分账测试"
            };
            List<CreateProfitSharingOrderRequest.Types.Receiver> rl = new List<CreateProfitSharingOrderRequest.Types.Receiver>();
            rl.Add(r);
            WepayKey key = await _db.WepayKeys.FindAsync(payment.mch_id);
            var req = new CreateProfitSharingOrderRequest()
            {
                AppId = _appId,
                TransactionId = (string)payment.wepay_trans_id,
                OutOrderNumber = payment.out_trade_no + "_FZ_01",
                ReceiverList = rl
            };
            var res = await client.ExecuteCreateProfitSharingOrderAsync(req);
            Console.WriteLine(res);
        }
        */
        /*
        [HttpGet("{paymentId}")]
        public async Task QueryShareableAmouont(int paymentId)
        {
            OrderPayment payment = await _db.orderPayment.Where(p => p.id == paymentId)
                .AsNoTracking().FirstOrDefaultAsync();
            var client = await GetClient((int)payment.mch_id);
            var req = new GetProfitSharingTransactionAmountsRequest()
            {
                TransactionId = payment.wepay_trans_id
            };
            var res = await client.ExecuteGetProfitSharingTransactionAmountsAsync(req);
            Console.WriteLine(res);
        }
        */


        /*
        [NonAction]
        public async Task<PaymentShare> Share(int paymentShareId)
        {
            PaymentShare share = await _db.paymentShare.FindAsync(paymentShareId);
            if (share == null)
            {
                return null;
            }
            Kol kol = await _db.kol.FindAsync(share.kol_id);
            OrderPayment payment = await _db.OrderPayment.FindAsync(share.payment_id);
            string bindRet = await BindKol((int)payment.mch_id, share.kol_id);
            if (!bindRet.Trim().Equals("true"))
            {
                return null;
            }
            WechatTenpayClient client = await GetClient((int)payment.mch_id);
            List<CreateProfitSharingOrderRequest.Types.Receiver> rl = new List<CreateProfitSharingOrderRequest.Types.Receiver>();
            CreateProfitSharingOrderRequest.Types.Receiver r = new CreateProfitSharingOrderRequest.Types.Receiver()
            {
                Type = "PERSONAL_OPENID",
                Account = kol.wechat_open_id,
                Amount = (int)Math.Round(share.amount * 100),
                Description = share.memo.Trim()
            };
            rl.Add(r);
            WepayKey key = await _db.WepayKeys.FindAsync(payment.mch_id);
            var req = new CreateProfitSharingOrderRequest()
            {
                AppId = _appId,
                TransactionId = (string)payment.wepay_trans_id,
                OutOrderNumber = share.out_trade_no.Trim(),
                ReceiverList = rl
                // WechatpayCertificateSerialNumber = key.key_serial.Trim()
            };
            share.submit_date = DateTime.Now;
            var res = await client.ExecuteCreateProfitSharingOrderAsync(req);
            if (res.IsSuccessful())
            {
                share.state = 1;
            }
            else
            {
                share.state = -1;
                share.ret_msg = res.ErrorMessage.Trim();
            }
            _db.paymentShare.Entry(share).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return share;
        }
        */
        [NonAction]
        public async Task<WechatTenpayClient> GetClient(int mchId)
        {
            WepayKey key = await _db.wepayKeys.Where(k => k.id == mchId)
                .AsNoTracking().FirstOrDefaultAsync();
            var options = new WechatTenpayClientOptions()
            {
                MerchantId = key.mch_id.Trim(),
                MerchantV3Secret = "",
                MerchantCertificateSerialNumber = key.key_serial.Trim(),
                MerchantCertificatePrivateKey = key.private_key.Trim()
            };
            WepayPlatformCertificates.ApplyRequestAuth(options, key);
            return new WechatTenpayClient(options);
        }
        [HttpGet]
        public async Task DownloadToday()
        {
            // 1018 = 万龙租赁新商户（2026-11-22），放最后：它出问题不拖累前面的账号
            int[] mchId = new int[] { 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 15, 17, 1018 };
            for (int j = 0; j < mchId.Length; j++)
            {
                await RequestTradeBill(mchId[j], DateTime.Now.Date.AddDays(-1));
                await RequestFlowBill(mchId[j], DateTime.Now.Date.AddDays(-1));
            }

        }

        [HttpGet]
        public async Task DownloadHistoryData(DateTime date)
        {
            int[] mchId = new int[] { 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 15, 17, 1018 };
            for (int j = 0; j < mchId.Length; j++)
            {
                await RequestTradeBill(mchId[j], date);
                await RequestFlowBill(mchId[j], date);
            }

        }

        [HttpGet]
        public async Task<ActionResult<int>> ImportTrans(string path = "/Users/cangjie/Desktop/trans.csv")
        {
            System.IO.StreamReader sr = new StreamReader(path);
            string content = sr.ReadToEnd().Trim();
            sr.Close();
            string[] lineArr = content.Split('\n');
            string[] summaryFields = lineArr[lineArr.Length - 1].Split(',');
            int count = 0;
            for (int i = 1; i < lineArr.Length - 1; i++)
            {
                string[] fieldArr = lineArr[i].Split(',');
                string transDateStr = fieldArr[1].Trim().Replace("`", "");
                if (transDateStr.Equals(""))
                {
                    continue;
                }
                try
                {
                    DateTime transDate = DateTime.Parse(transDateStr);


                }
                catch
                {
                    continue;
                }
                WepayBalance b = new WepayBalance();
                for (int j = 0; j < fieldArr.Length - 1; j++)
                {

                    string v = fieldArr[j + 1].Trim().Replace("`", "");

                    switch (j)
                    {
                        case 0:
                            b.trans_date = DateTime.Parse(v);
                            break;
                        case 1:
                            b.app_id = v.Trim();
                            break;
                        case 2:
                            b.mch_id = v.Trim();
                            break;
                        case 3:
                            b.spc_mch_id = v.Trim();
                            break;
                        case 4:
                            b.device_id = v.Trim();
                            break;
                        case 5:
                            b.wepay_order_num = v.Trim();
                            break;
                        case 6:
                            b.out_trade_no = v.Trim();
                            break;
                        case 7:
                            b.open_id = v.Trim();
                            break;
                        case 8:
                            b.trans_type = v.Trim();
                            break;
                        case 9:
                            b.pay_status = v.Trim();
                            break;
                        case 10:
                            b.bank = v.Trim();
                            break;
                        case 11:
                            b.currency = v.Trim();
                            break;
                        case 12:
                            b.settle_amount = double.Parse(v.Trim());
                            break;
                        case 13:
                            b.coupon_amount = double.Parse(v.Trim());
                            break;
                        case 14:
                            b.refund_no = v.Trim();
                            break;
                        case 15:
                            b.out_refund_no = v.Trim();
                            break;
                        case 16:
                            b.refund_amount = double.Parse(v.Trim());
                            break;
                        case 17:
                            b.coupon_refund_amount = double.Parse(v.Trim());
                            break;
                        case 18:
                            b.refund_type = v.Trim();
                            break;
                        case 19:
                            b.refund_status = v.Trim();
                            break;
                        case 20:
                            b.product_name = v.Trim();
                            break;
                        case 21:
                            b.product_package = v.Trim();
                            break;
                        case 22:
                            b.fee = double.Parse(v.Trim());
                            break;
                        case 23:
                            b.fee_rate = v.Trim();
                            break;
                        case 24:
                            b.order_amount = double.Parse(v.Trim());
                            break;
                        case 25:
                            try
                            {
                                if (v.Trim().Equals(""))
                                {
                                    b.request_refund_amount = 0;
                                }
                                else
                                {
                                    b.request_refund_amount = double.Parse(v.Trim());
                                }
                            }
                            catch (Exception err)
                            {
                                Console.WriteLine(err.ToString());
                            }
                            break;
                        case 26:
                            b.fee_rate_memo = v.Trim();
                            break;
                        default:
                            break;
                    }

                    //count += await _db.SaveChangesAsync();
                }
                await _db.wepayBalance.AddAsync(b);
                count++;

            }
            int rowsCount = await _db.SaveChangesAsync();

            return Ok(count);
        }

        [HttpGet("{mchId}")]
        public async Task RequestTradeBill(int mchId, DateTime billDate)
        {
            Console.WriteLine(mchId.ToString() + "\t" + billDate.ToShortDateString());
            var summaryList = await _db.wepaySummary.Where(s => s.trans_date.Date == billDate.Date && s.mch_id == mchId)
                .AsNoTracking().ToListAsync();
            if (summaryList != null && summaryList.Count > 0)
            {
                return;
            }

            WepayKey k = await _db.wepayKeys.FindAsync(mchId);

            string getUrl = "https://api.mch.weixin.qq.com/v3/bill/tradebill?bill_date=" + billDate.ToString("yyyy-MM-dd");

            HttpHandler handle = new HttpHandler(k.mch_id.Trim(), k.key_serial.Trim(), k.private_key.Trim());

            HttpRequestMessage req = new HttpRequestMessage();
            req.RequestUri = new Uri(getUrl);
            CancellationToken cancel = new CancellationToken();
            HttpResponseMessage res = await handle.GetWebContent(req, cancel);
            StreamReader sr = new StreamReader(await res.Content.ReadAsStreamAsync());
            string str = await sr.ReadToEndAsync();
            sr.Close();
            DownloadUrl downloadUrl = Newtonsoft.Json.JsonConvert.DeserializeObject<DownloadUrl>(str);

            if (downloadUrl.download_url == null)
            {
                return;
            }
            Console.WriteLine(downloadUrl.download_url.Trim());
            handle = new HttpHandler(k.mch_id.Trim(), k.key_serial.Trim(), k.private_key.Trim());
            req = new HttpRequestMessage();
            req.RequestUri = new Uri(downloadUrl.download_url.Trim());
            res = await handle.GetWebContent(req, cancel);
            sr = new StreamReader(await res.Content.ReadAsStreamAsync());
            str = (await sr.ReadToEndAsync()).Trim();
            sr.Close();
            Console.WriteLine(str);
            string[] lineArr = str.Split('\n');
            string[] summaryFields = lineArr[lineArr.Length - 1].Split(',');
            WepaySummary summary = new WepaySummary()
            {
                id = 0,
                mch_id = mchId,
                trans_date = billDate.Date,
                trans_num = int.Parse(summaryFields[0].Replace("`", "")),
                total_settle_amount = double.Parse(summaryFields[1].Replace("`", "")),
                total_refund_amount = double.Parse(summaryFields[2].Replace("`", "")),
                coupon_refund_amount = double.Parse(summaryFields[3].Replace("`", "")),
                total_fee = double.Parse(summaryFields[4].Replace("`", "")),
                total_order_amount = double.Parse(summaryFields[5].Replace("`", "")),
                total_request_refund_amount = double.Parse(summaryFields[6].Replace("`", ""))
            };
            WepayBalance[] balanceArr = new WepayBalance[lineArr.Length - 3];
            for (int i = 1; i < lineArr.Length - 2; i++)
            {
                WepayBalance b = new WepayBalance();
                string[] fieldArr = lineArr[i].Split(',');
                for (int j = 0; j < fieldArr.Length; j++)
                {
                    string v = fieldArr[j].Trim().Replace("`", "");
                    switch (j)
                    {
                        case 0:
                            b.trans_date = DateTime.Parse(v);
                            break;
                        case 1:
                            b.app_id = v.Trim();
                            break;
                        case 2:
                            b.mch_id = v.Trim();
                            break;
                        case 3:
                            b.spc_mch_id = v.Trim();
                            break;
                        case 4:
                            b.device_id = v.Trim();
                            break;
                        case 5:
                            b.wepay_order_num = v.Trim();
                            break;
                        case 6:
                            b.out_trade_no = v.Trim();
                            break;
                        case 7:
                            b.open_id = v.Trim();
                            break;
                        case 8:
                            b.trans_type = v.Trim();
                            break;
                        case 9:
                            b.pay_status = v.Trim();
                            break;
                        case 10:
                            b.bank = v.Trim();
                            break;
                        case 11:
                            b.currency = v.Trim();
                            break;
                        case 12:
                            b.settle_amount = double.Parse(v.Trim());
                            break;
                        case 13:
                            b.coupon_amount = double.Parse(v.Trim());
                            break;
                        case 14:
                            b.refund_no = v.Trim();
                            break;
                        case 15:
                            b.out_refund_no = v.Trim();
                            break;
                        case 16:
                            b.refund_amount = double.Parse(v.Trim());
                            break;
                        case 17:
                            b.coupon_refund_amount = double.Parse(v.Trim());
                            break;
                        case 18:
                            b.refund_type = v.Trim();
                            break;
                        case 19:
                            b.refund_status = v.Trim();
                            break;
                        case 20:
                            b.product_name = v.Trim();
                            break;
                        case 21:
                            b.product_package = v.Trim();
                            break;
                        case 22:
                            b.fee = double.Parse(v.Trim());
                            break;
                        case 23:
                            b.fee_rate = v.Trim();
                            break;
                        case 24:
                            b.order_amount = double.Parse(v.Trim());
                            break;
                        case 25:
                            b.request_refund_amount = double.Parse(v.Trim());
                            break;
                        case 26:
                            b.fee_rate_memo = v.Trim();
                            break;
                        default:
                            break;
                    }
                }
                balanceArr[i - 1] = b;
            }

            if (summary.trans_num == balanceArr.Length)
            {
                await _db.wepaySummary.AddAsync(summary);
                await _db.SaveChangesAsync();
                if (summary.id > 0)
                {
                    try
                    {
                        for (int i = 0; i < balanceArr.Length; i++)
                        {
                            balanceArr[i].summary_id = summary.id;
                            await _db.wepayBalance.AddAsync(balanceArr[i]);
                        }
                        await _db.SaveChangesAsync();
                    }
                    catch
                    {
                        _db.wepaySummary.Remove(summary);
                        await _db.SaveChangesAsync();
                    }
                }

            }
        }

        [HttpGet]
        public async Task<ActionResult<int>> ImportFlow(string mchId = "1636404775", string path = "/Users/cangjie/Desktop/flow.csv")
        {
            System.IO.StreamReader sr = new StreamReader(path);
            string content = sr.ReadToEnd().Trim();
            sr.Close();
            string[] lineArr = content.Split('\r');
            int count = 0;
            for (int i = 1; i < lineArr.Length - 1; i++)
            {
                string[] fields = lineArr[i].Trim().Split(',');
                string billDateStr = fields[1].Trim().Replace("`", "");
                if (billDateStr.Equals(""))
                {
                    continue;
                }
                try
                {
                    DateTime.Parse(billDateStr);
                }
                catch
                {
                    continue;
                }
                //string[] fields = lineArr[i].Trim().Split(',');
                for (int j = 0; j < fields.Length; j++)
                {
                    fields[j] = fields[j].Replace("`", "");
                }
                WepayFlowBill bill = new WepayFlowBill()
                {
                    mch_id = mchId,
                    bill_date_time = DateTime.Parse(fields[1]),
                    biz_no = fields[2].Trim(),
                    flow_no = fields[3].Trim(),
                    biz_name = fields[4].Trim(),
                    biz_type = fields[5].Trim(),
                    bill_type = fields[6].Trim(),
                    amount = double.Parse(fields[7].Trim()),
                    surplus = double.Parse(fields[8].Trim()),
                    oper = fields[9].Trim(),
                    memo = fields[10].Trim(),
                    invoice_id = fields[11].Trim()
                };
                await _db.wepayFlowBill.AddAsync(bill);
                count++;
            }
            count = await _db.SaveChangesAsync();
            return Ok(count);
        }

        [HttpGet("{mchId}")]
        public async Task RequestFlowBill(int mchId, DateTime billDate)
        {
            WepayKey k = await _db.wepayKeys.FindAsync(mchId);

            string getUrl = "https://api.mch.weixin.qq.com/v3/bill/fundflowbill?bill_date=" + billDate.ToString("yyyy-MM-dd");

            HttpHandler handle = new HttpHandler(k.mch_id.Trim(), k.key_serial.Trim(), k.private_key.Trim());

            HttpRequestMessage req = new HttpRequestMessage();
            req.RequestUri = new Uri(getUrl);
            CancellationToken cancel = new CancellationToken();
            HttpResponseMessage res = await handle.GetWebContent(req, cancel);
            StreamReader sr = new StreamReader(await res.Content.ReadAsStreamAsync());
            string str = await sr.ReadToEndAsync();
            sr.Close();
            DownloadUrl downloadUrl = Newtonsoft.Json.JsonConvert.DeserializeObject<DownloadUrl>(str);

            if (downloadUrl.download_url == null)
            {
                return;
            }
            Console.WriteLine(downloadUrl.download_url.Trim());
            handle = new HttpHandler(k.mch_id.Trim(), k.key_serial.Trim(), k.private_key.Trim());
            req = new HttpRequestMessage();
            req.RequestUri = new Uri(downloadUrl.download_url.Trim());
            res = await handle.GetWebContent(req, cancel);
            sr = new StreamReader(await res.Content.ReadAsStreamAsync());
            str = (await sr.ReadToEndAsync()).Trim();
            sr.Close();
            Console.WriteLine(str);
            string[] lineArr = str.Split('\r');
            for (int i = 1; i < lineArr.Length - 2; i++)
            {
                Console.WriteLine(lineArr[i].Trim());
                string[] fields = lineArr[i].Trim().Split(',');
                for (int j = 0; j < fields.Length; j++)
                {
                    fields[j] = fields[j].Replace("`", "");
                }
                WepayFlowBill bill = new WepayFlowBill()
                {
                    mch_id = k.mch_id,
                    bill_date_time = DateTime.Parse(fields[0]),
                    biz_no = fields[1].Trim(),
                    flow_no = fields[2].Trim(),
                    biz_name = fields[3].Trim(),
                    biz_type = fields[4].Trim(),
                    bill_type = fields[5].Trim(),
                    amount = double.Parse(fields[6].Trim()),
                    surplus = double.Parse(fields[7].Trim()),
                    oper = fields[8].Trim(),
                    memo = fields[9].Trim(),
                    invoice_id = fields[10].Trim()
                };
                try
                {
                    await _db.wepayFlowBill.AddAsync(bill);
                }
                catch
                {

                }
            }
            try
            {
                await _db.SaveChangesAsync();
            }
            catch
            {

            }
        }

        [HttpGet]
        public async Task<ActionResult<WepayReport>> GetWepayBalance(DateTime startDate, DateTime endDate, string sessionKey, string mchId = "")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            mchId = Util.UrlDecode(mchId);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (user.member.is_admin != 1 && user.member.is_manager != 1)
            {
                return NoContent();
            }
            if (user == null || !user.isAdmin)
            {
                return NotFound();
            }

            var paidArr = await _db.wepayBalance.Where(b => b.trans_date.Date >= startDate.Date
                && b.trans_date.Date <= endDate.Date && b.pay_status.Trim().Equals("SUCCESS")
                && (mchId.Equals("") || b.mch_id.Trim().Equals(mchId)))
                .OrderByDescending(b => b.trans_date).AsNoTracking().ToListAsync();




            var wepayKeyList = await _db.wepayKeys.ToListAsync();

            List<WepayBalance> retList = new List<WepayBalance>();
            int maxLen = 0;
            for (int i = 0; i < paidArr.Count; i++)
            {
                WepayBalance b = paidArr[i];
                string orderId = "";
                int orderOnlineId = 0;
                string shop = "";
                string orderType = "";
                string mchName = "";
                string cell = "";
                string realName = "";
                string gender = "";

                var pList = await _db.OrderPayment.Where(p => p.status.Equals("支付成功")
                    && p.out_trade_no.Trim().Equals(b.out_trade_no.Trim())).ToListAsync();
                if (pList != null && pList.Count > 0)
                {
                    orderOnlineId = pList[0].order_id;
                }

                OrderOnline? orderOnline = await _db.OrderOnlines.FindAsync(orderOnlineId);
                if (orderOnline != null)
                {
                    shop = orderOnline.shop.Trim();
                    switch (orderOnline.type.Trim())
                    {
                        case "服务":
                            orderType = "养护";
                            var maintailList = await _db.MaintainLives.Where(m => m.order_id == orderOnlineId)
                                .AsNoTracking().ToListAsync();
                            for (int j = 0; j < maintailList.Count; j++)
                            {
                                orderId = orderId + (j == 0 ? "" : ",") + maintailList[j].task_flow_num.Trim();
                            }
                            break;
                        case "押金":
                            orderType = "租赁";
                            var rentOrderList = await _db.RentOrder.Where(r => r.order_id == orderOnlineId)
                                .AsNoTracking().ToListAsync();
                            if (rentOrderList != null && rentOrderList.Count > 0)
                            {
                                orderId = rentOrderList[0].id.ToString();

                            }
                            break;
                        case "店销现货":
                            orderType = "店销现货";
                            orderId = orderOnlineId.ToString();
                            break;
                        case "雪票":
                            orderType = "雪票";
                            var skiPassList = await _db.OrderOnlineDetails
                                .Where(d => d.OrderOnlineId == orderOnlineId)
                                .AsNoTracking().ToListAsync();
                            for (int j = 0; skiPassList != null && j < skiPassList.Count; j++)
                            {
                                orderId = orderId + (j == 0 ? "" : ",") + skiPassList[j].product_name
                                    + "x" + skiPassList[j].count.ToString();
                            }
                            break;
                        default:
                            break;
                    }
                    //MiniAppUser mUser = await _db.MiniAppUsers.FindAsync(orderOnline.open_id);
                    Member? mUser = await _memberHelper.GetWholeMemberByNum(orderOnline.open_id, "wechat_mini_openid");
                    if (mUser != null)
                    {
                        try
                        {
                            cell = mUser.cell == null ? "" : mUser.cell.Trim();
                            realName = mUser.real_name == null ? "" : mUser.real_name.Trim();
                            gender = mUser.gender == null ? "" : mUser.gender.Trim();
                        }
                        catch (Exception err)
                        {
                            Console.WriteLine(err.ToString());
                        }
                    }
                }

                for (int j = 0; j < wepayKeyList.Count; j++)
                {
                    if (wepayKeyList[j].mch_id.Trim().Equals(b.mch_id))
                    {
                        mchName = wepayKeyList[j].mch_name.Trim();
                        break;
                    }
                }
                b.orderId = orderId.Trim();
                b.refunds = await _db.wepayBalance.Where(c => c.pay_status.Trim().Equals("REFUND")
                    && c.out_trade_no.Trim().Equals(b.out_trade_no)
                    && c.refund_status.Trim().Equals("SUCCESS"))
                    .OrderBy(b => b.id).AsNoTracking().ToListAsync();
                maxLen = Math.Max(maxLen, b.refunds.Count);
                for (int j = 0; j < b.refunds.Count; j++)
                {
                    b.totalRefundAmount += b.refunds[j].refund_amount;
                    b.totalRefundAmountReal += b.refunds[j].real_refund_amount;
                    b.totalRefundFee += Math.Abs(b.refunds[j].fee);
                }
                b.netAmount = b.receiveable_amount - b.totalRefundAmountReal;
                b.shop = shop;
                b.orderType = orderType;
                b.real_name = realName;
                b.cell = cell;
                b.gender = gender;
                b.mchName = mchName;
                b.dayOfWeek = Util.GetDayOfWeek(b.trans_date.Date);
                //b.fee = Math.Abs(b.fee);
                //b.receiveable_amount = b.settle_amount - b.fee;
                retList.Add(b);

            }
            var withDraw = await _db.wepayFlowBill.Where(b => (b.bill_date_time.Date >= startDate.Date
                && b.bill_date_time.Date <= endDate.Date && b.biz_type.Trim().Equals("提现")
                && b.bill_type.Trim().Equals("支出")
                && (mchId.Trim().Equals("") || b.mch_id.Trim().Equals(mchId))))
                .AsNoTracking().ToListAsync();

            for (int i = 0; withDraw != null && i < withDraw.Count; i++)
            {
                WepayBalance b = new WepayBalance();
                b.trans_date = withDraw[i].bill_date_time;
                b.orderType = "提现";
                b.mch_id = withDraw[i].mch_id;
                b.mchName = "";
                for (int j = 0; j < wepayKeyList.Count; j++)
                {
                    if (wepayKeyList[j].mch_id.Trim().Equals(b.mch_id))
                    {
                        b.mchName = wepayKeyList[j].mch_name.Trim();
                        break;
                    }
                }
                b.drawAmount = withDraw[i].amount;
                b.dayOfWeek = Util.GetDayOfWeek(b.trans_date);
                retList.Add(b);

            }
            List<WepayBalance> ret = retList.OrderByDescending(b => b.trans_date).ToList();
            WepayReport report = new WepayReport();
            report.maxRefundLength = maxLen;
            report.items = ret;
            return Ok(report);
        }
/*
        [HttpGet]
        public async Task<ActionResult<int>> CreateStatement(string mchId = "1636404775")
        {
            var bList = await _db.wepayBalance.Where(b => (b.statement_id == 0 && b.mch_id.Trim().Equals(mchId.Trim())))
                .OrderBy(b => b.trans_date).ToListAsync();
            for (int i = 0; i < bList.Count; i++)
            {

                switch (bList[i].pay_status.Trim())
                {
                    case "SUCCESS":
                        var flowList = await _db.wepayFlowBill
                            .Where(b => b.biz_no.Trim().Equals(bList[i].wepay_order_num.Trim()))
                            .ToListAsync();
                        DateTime billDate = DateTime.MinValue;
                        string flow_no = "";
                        string opType = "";
                        string oper = "";
                        string oper_account = "";
                        double platFormRemain = 0;
                        for (int j = 0; j < flowList.Count; j++)
                        {
                            if (flowList[j].biz_name.Trim().Equals("交易") && flowList[j].biz_type.Trim().Equals("交易")
                                && flowList[j].bill_type.Trim().Equals("收入"))
                            {
                                flow_no = flowList[j].flow_no.Trim();
                                opType = "系统";
                                billDate = flowList[j].bill_date_time;
                            }
                            if (flowList[j].biz_name.Trim().Equals("交易") && flowList[j].biz_type.Trim().Equals("扣除交易手续费")
                                && flowList[j].bill_type.Trim().Equals("支出"))
                            {
                                platFormRemain = flowList[j].surplus;
                            }

                        }
                        FinancialStatement s = new FinancialStatement()
                        {
                            id = 0,
                            pay_type = "微信支付",
                            mch_id = mchId.Trim(),
                            season = Util.GetSeason(bList[i].trans_date),
                            month = bList[i].trans_date.Year.ToString() + "-" + bList[i].trans_date.Month.ToString().PadLeft(2, '0'),
                            order_type = "收款",
                            day_of_week = Util.GetDayOfWeek(bList[i].trans_date),
                            trans_date = bList[i].trans_date,
                            bill_date = billDate,
                            platform_order_no = bList[i].wepay_order_num.Trim(),
                            out_trade_no = bList[i].out_trade_no.Trim(),
                            flow_no = flow_no,
                            open_id = bList[i].open_id.Trim(),
                            op_type = opType,
                            oper = oper.Trim(),
                            oper_account = oper_account,
                            amount = bList[i].settle_amount,
                            fee = bList[i].fee,
                            settle = bList[i].settle_amount - bList[i].fee,
                            amount_sum = 0,
                            fee_sum = 0,
                            settle_sum = 0,
                            platform_remain = platFormRemain,
                            coming = 0,
                            bank_remain = 0,
                            can_withdraw = 0,
                            withdraw = null,
                            refund_amount = null,
                            refund_fee = null,
                            refund_settle = null,
                            charge = null

                        };
                        await _db.financialStatement.AddAsync(s);
                        await _db.SaveChangesAsync();
                        bList[i].statement_id = s.id;
                        _db.wepayBalance.Entry(bList[i]).State = EntityState.Modified;
                        for (int j = 0; j < flowList.Count; j++)
                        {
                            flowList[j].statement_id = s.id;
                            _db.wepayFlowBill.Entry(flowList[j]).State = EntityState.Modified;

                        }
                        await _db.SaveChangesAsync();
                        break;
                    case "REFUND":
                        var fList = await _db.wepayFlowBill
                            .Where(f => f.biz_no.Trim().Equals(bList[i].wepay_order_num))
                            .ToListAsync();
                        DateTime rBillDate = DateTime.MinValue;
                        string rFlowNo = "";
                        for (int j = 0; j < fList.Count; j++)
                        {
                            rFlowNo = fList[j].flow_no.Trim();
                            if (!rFlowNo.Trim().Equals(""))
                            {
                                break;
                            }
                        }
                        fList = await _db.wepayFlowBill
                            .Where(f => f.flow_no.Trim().Equals(rFlowNo) && f.biz_name.Equals("退款") && f.biz_type.Trim().Equals("退款") && f.bill_type.Trim().Equals("支出"))
                            .ToListAsync();
                        string rOpType = "系统";
                        string rOperName = "";
                        string rOperAccount = "";
                        double rPlatformRemain = 0;
                        double rRealRefund = 0;
                        string rPlatformNo = "";
                        for (int j = 0; j < fList.Count; j++)
                        {
                            rBillDate = fList[j].bill_date_time;
                            rFlowNo = fList[j].flow_no.Trim();
                            string rOper = fList[j].oper;
                            rPlatformRemain = fList[j].surplus;
                            rRealRefund = fList[j].amount;
                            rPlatformNo = fList[j].biz_no;
                            if (rOper.IndexOf("(") >= 0 || rOper.IndexOf("@") >= 0)
                            {
                                rOpType = "人工";
                                if (rOper.ToLower().Trim().IndexOf("kou") >= 0)
                                {
                                    rOperName = "寇芳";
                                    rOperAccount = rOper;
                                }
                                else if (rOper.ToLower().Trim().IndexOf("buguai") >= 0)
                                {
                                    rOperName = "舒娟";
                                    rOperAccount = rOper;
                                }
                                else
                                {
                                    rOperName = "管理员";
                                    rOperAccount = rOper;
                                }

                            }
                            else if (rOper.ToUpper().IndexOf("API") >= 0)
                            {
                                rOperName = "API";
                                rOperAccount = rOper.Trim();
                            }
                            else
                            {

                            }
                        }
                        FinancialStatement r = new FinancialStatement()
                        {
                            id = 0,
                            pay_type = "微信支付",
                            mch_id = mchId.Trim(),
                            season = Util.GetSeason(bList[i].trans_date),
                            month = bList[i].trans_date.Year.ToString() + "-" + bList[i].trans_date.Month.ToString().PadLeft(2, '0'),
                            order_type = "退款",
                            day_of_week = Util.GetDayOfWeek(bList[i].trans_date),
                            trans_date = bList[i].trans_date,
                            bill_date = rBillDate,
                            platform_order_no = rPlatformNo,
                            out_trade_no = bList[i].out_refund_no,
                            flow_no = rFlowNo,
                            open_id = bList[i].open_id.Trim(),
                            op_type = rOpType,
                            oper = rOperName,
                            oper_account = rOperAccount,
                            amount = null,
                            fee = null,
                            settle = null,
                            amount_sum = 0,
                            fee_sum = 0,
                            settle_sum = 0,
                            platform_remain = rPlatformRemain,
                            coming = 0,
                            bank_remain = 0,
                            can_withdraw = 0,
                            withdraw = null,
                            refund_amount = rRealRefund,
                            refund_fee = -1 * bList[i].fee,
                            refund_settle = bList[i].request_refund_amount,
                            charge = null

                        };
                        await _db.financialStatement.AddAsync(r);
                        await _db.SaveChangesAsync();
                        for (int j = 0; j < fList.Count; j++)
                        {
                            fList[j].statement_id = r.id;
                            _db.wepayFlowBill.Entry(fList[j]).State = EntityState.Modified;

                        }
                        bList[i].statement_id = r.id;
                        _db.wepayBalance.Entry(bList[i]).State = EntityState.Modified;
                        await _db.SaveChangesAsync();
                        break;
                    default:
                        break;
                }
            }
            var asFlowList = await _db.wepayFlowBill
                .Where(f => (f.biz_name.Trim().Equals("充值/提现") && f.statement_id == 0 && f.mch_id.Trim().Equals(mchId.Trim())))
                .ToListAsync();
            for (int i = 0; i < asFlowList.Count; i++)
            {
                string opName = "";
                string opAccount = asFlowList[i].oper.Trim();
                if (opAccount.ToLower().IndexOf("buguai") >= 0)
                {
                    opName = "舒娟";
                }
                else if (opAccount.ToLower().IndexOf("kou") >= 0)
                {
                    opName = "寇芳";
                }
                else
                {
                    opName = "管理员";
                }
                FinancialStatement fs = new FinancialStatement()
                {
                    id = 0,
                    pay_type = "微信支付",
                    mch_id = mchId.Trim(),
                    season = Util.GetSeason(asFlowList[i].bill_date_time),
                    month = asFlowList[i].bill_date_time.Year.ToString() + "-" + asFlowList[i].bill_date_time.Month.ToString().PadLeft(2, '0'),
                    order_type = asFlowList[i].biz_type,
                    day_of_week = Util.GetDayOfWeek(asFlowList[i].bill_date_time),
                    trans_date = asFlowList[i].bill_date_time,
                    bill_date = asFlowList[i].bill_date_time,
                    platform_order_no = asFlowList[i].biz_no,
                    out_trade_no = "",
                    flow_no = asFlowList[i].flow_no,
                    open_id = "",
                    op_type = "人工",
                    oper = opName.Trim(),
                    oper_account = asFlowList[i].oper,
                    amount = null,
                    fee = null,
                    settle = null,
                    amount_sum = 0,
                    fee_sum = 0,
                    settle_sum = 0,
                    platform_remain = asFlowList[i].surplus,
                    coming = 0,
                    bank_remain = 0,
                    can_withdraw = 0,
                    withdraw = asFlowList[i].biz_type.Trim().Equals("提现") ? asFlowList[i].amount : null,
                    refund_amount = null,
                    refund_fee = null,
                    refund_settle = null,
                    charge = asFlowList[i].biz_type.Trim().Equals("网银充值") ? asFlowList[i].amount : null
                };
                await _db.financialStatement.AddAsync(fs);
                await _db.SaveChangesAsync();
                asFlowList[i].statement_id = fs.id;
                _db.wepayFlowBill.Entry(asFlowList[i]).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }



            return Ok(0);
        }
        */
        [NonAction]
        public int GetMchId(Models.Order order)
        {
            // 多呆一会儿吧餐饮使用商户 1635960258（wepay_key 15）。
            if (order.shop.Trim() == "多呆一会儿吧" && order.type.Trim() == "餐饮")
                return 15;

            int mchId = 3;
            if (order.shop.Trim().IndexOf("南山") >= 0)
            {
                switch (order.type.Trim())
                {
                    case "零售":
                        mchId = 6;
                        break;
                    case "雪票":
                        mchId = 7;
                        break;
                    case "租赁":
                        mchId = 17;
                        break;
                    case "养护":
                        mchId = 15;
                        break;
                    default:
                        mchId = 6;
                        break;

                }
            }
            else if (order.shop.Trim().IndexOf("万龙") >= 0)
            {
                switch (order.type.Trim())
                {
                    case "养护":
                        // 万龙体验中心开的养护单也在这里：订单店名是体验中心（单号 WT_YH_…），但收款进服务中心的养护商户，
                        // 不会落到体验中心自己的租赁(5) / 零售(12)商户。
                        mchId = 3;
                        break;
                    case "租赁":
                        // 2026-11-22 万龙租赁换新微信商户 1006012310（wepay_key 1018，微信支付公钥模式）：
                        // 体验中心、服务中心的租赁订单一律走新账号（用户 11-22 说「现在就切」；试付一笔 0.01 元，支付回调的公钥验签已验证通过）。
                        // 老账号 5（1604236346）保留：已经付过款的订单，退款按付款记录里的 mch_id 走原来的账号，不受这里影响。
                        mchId = SnowmeetApi.Helpers.WanlongShareRules.WanlongRentalNewMchId;
                        break;
                    case "零售":
                        mchId = 12;
                        break;
                    default:
                        mchId = 12;
                        break;

                }
            }
            else
            {
                switch (order.type.Trim())
                {
                    case "养护":
                        mchId = 8;
                        break;
                    case "租赁":
                        mchId = 10;
                        break;
                    case "零售":
                    case "餐饮":
                    case "聚合":
                        mchId = 9;
                        break;
                    case "雪票":
                        mchId = 11;
                        break;
                    default:
                        mchId = 9;
                        break;
                }
            }
            return mchId;
        }
        // 向微信查这笔付成了没有：付成了返回微信交易号，没付成返回 null
        [NonAction]
        public async Task<string?> QueryPaidTransactionAsync(OrderPayment payment)
        {
            WepayKey key = await _db.wepayKeys.AsNoTracking().FirstAsync(k => k.id == payment.mch_id);
            var client = await GetClient(key.id);
            var res = await client.ExecuteGetPayTransactionByOutTradeNumberAsync(new GetPayTransactionByOutTradeNumberRequest
            {
                OutTradeNumber = payment.out_trade_no.Trim(),
                MerchantId = key.mch_id.Trim()
            });
            return res.TradeState == "SUCCESS" ? res.TransactionId : null;
        }
        [HttpGet("{paymentId}")]
        public async Task<bool> ClosePayment(OrderPayment payment)
        {
            //OrderPayment payment = await _db.orderPayment.FindAsync(paymentId);
            WepayKey key = await _db.wepayKeys.Where(k => k.id == payment.mch_id).AsNoTracking().FirstOrDefaultAsync();
            int mchId = (int)payment.mch_id;
            var req = new ClosePayTransactionRequest();
            req.OutTradeNumber = payment.out_trade_no.Trim();
            req.MerchantId = key.mch_id.Trim();
            WechatTenpayClient client = await GetClient(key.id);
            var res = await client.ExecuteClosePayTransactionAsync(req);
            if ((res.ErrorCode == null && res.ErrorDetail == null)
                || string.Equals(res.ErrorCode, "ORDERNOTEXIST", StringComparison.OrdinalIgnoreCase)
                || string.Equals(res.ErrorCode, "ORDER_CLOSED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            else
            {
                Console.WriteLine($"微信关单失败 paymentId={payment.id}: {res.ErrorCode} {res.ErrorMessage}");
                return false;
            }
        }
    }
}
