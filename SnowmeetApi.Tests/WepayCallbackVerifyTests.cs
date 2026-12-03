using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using wechat_miniapp_base.Models;

namespace SnowmeetApi.Tests;

// 微信支付 / 退款回调验签。微信官方要求：回调验签不通过时回 4xx / 5xx，让它带正确签名重发；
// 它还会不定期发签名以 WECHATPAY/SIGNTEST/ 开头的探测请求，检查商户是不是真的验签。
// 以前验签不过也回 SUCCESS：真通知万一验不过，微信以为送到了，不会再发。
public class WepayCallbackVerifyTests : IDisposable
{
    private const int MchId = 1018;
    private const string PubKeyId = "PUB_KEY_ID_0000000000000000000000000000000001";
    private const string ApiKey = "0123456789abcdef0123456789abcdef";
    private const string ProbeSignature = "WECHATPAY/SIGNTEST/7yXm0Qm1bC0b2n9Qm3Jp0w==";
    private readonly RSA platformRsa = RSA.Create(2048);
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=False");

    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Settings:AppId"] = "local-test-app" }).Build();

    private sealed class TestHttp : IHttpContextAccessor { public HttpContext? HttpContext { get; set; } = new DefaultHttpContext(); }

    public WepayCallbackVerifyTests()
    {
        // 回调处理会先把原始请求写进工作目录下的 WepayCertificate/
        Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "WepayCertificate"));
        connection.Open();
        using var db = Open();
        db.Database.EnsureCreated();
        db.wepayKeys.Add(new WepayKey
        {
            id = MchId, mch_id = "1900000001", mch_name = "测试商户", key_serial = "0A", api_key = ApiKey, valid = 1,
            private_key = RSA.Create(2048).ExportPkcs8PrivateKeyPem(),
            pub_key_id = PubKeyId, pub_key = platformRsa.ExportSubjectPublicKeyInfoPem()
        });
        db.order.Add(new SnowmeetApi.Models.Order { id = 500, type = "租赁", total_amount = 300, create_date = DateTime.Now, valid = 1 });
        db.SaveChanges();
    }

    public void Dispose()
    {
        connection.Dispose();
        platformRsa.Dispose();
    }

    private ApplicationDBContext Open() => new(new DbContextOptionsBuilder<ApplicationDBContext>()
        .UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);

    private void SeedRefund()
    {
        using var db = Open();
        db.OrderPayment.Add(new OrderPayment { id = 1, order_id = 500, pay_method = "微信支付", status = "支付成功", amount = 300, mch_id = MchId, out_trade_no = "WT_TEST_01_ZF_01" });
        db.orderPaymentRefund.Add(new OrderPaymentRefund { id = 1, order_id = 500, payment_id = 1, amount = 100, refund_id = "5030", out_refund_no = "WT_TEST_01_TK_01", state = 0 });
        db.SaveChanges();
    }

    private void SeedUnpaid()
    {
        using var db = Open();
        db.OrderPayment.Add(new OrderPayment { id = 1, order_id = 500, pay_method = "微信支付", status = "待支付", amount = 300, mch_id = MchId, out_trade_no = "WT_TEST_01_ZF_01" });
        db.SaveChanges();
    }

    private static string Timestamp() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

    private string Sign(string timestamp, string nonce, string body)
        => Convert.ToBase64String(platformRsa.SignData(Encoding.UTF8.GetBytes($"{timestamp}\n{nonce}\n{body}\n"),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    private static string EventBody(string eventType, string originalType, object resource)
    {
        const string nonce = "abcdef012345";
        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(resource));
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(Encoding.UTF8.GetBytes(ApiKey), tag.Length))
            aes.Encrypt(Encoding.UTF8.GetBytes(nonce), plain, cipher, tag, Encoding.UTF8.GetBytes(originalType));
        return JsonSerializer.Serialize(new
        {
            id = "evt-1",
            create_time = "2026-12-03T10:00:00+08:00",
            resource_type = "encrypt-resource",
            event_type = eventType,
            summary = "test",
            resource = new
            {
                original_type = originalType,
                algorithm = "AEAD_AES_256_GCM",
                ciphertext = Convert.ToBase64String(cipher.Concat(tag).ToArray()),
                associated_data = originalType,
                nonce
            }
        });
    }

    private static string RefundBody() => EventBody("REFUND.SUCCESS", "refund", new
    {
        mchid = "1900000001", out_trade_no = "WT_TEST_01_ZF_01", transaction_id = "4500000562",
        out_refund_no = "WT_TEST_01_TK_01", refund_id = "5030", refund_status = "SUCCESS",
        amount = new { total = 30000, refund = 10000, payer_total = 30000, payer_refund = 10000 }
    });

    private static string PaymentBody() => EventBody("TRANSACTION.SUCCESS", "transaction", new
    {
        mchid = "1900000001", out_trade_no = "WT_TEST_01_ZF_01", transaction_id = "4200000999", trade_state = "SUCCESS",
        amount = new { total = 30000, payer_total = 30000 }
    });

    private async Task<ActionResult<string>> PostRefund(ApplicationDBContext db, string body, string signature, string serial = PubKeyId)
    {
        var http = new TestHttp();
        var headers = http.HttpContext!.Request.Headers;
        headers["Wechatpay-Signature"] = signature;
        headers["Wechatpay-Nonce"] = "nonce-1";
        headers["Wechatpay-Serial"] = serial;
        headers["Wechatpay-Timestamp"] = signedAt;
        var controller = new TenpayController(db, Config, http);
        using var json = JsonDocument.Parse(body);
        return await controller.RefundCallback(MchId, json.RootElement.Clone());
    }

    private async Task<ActionResult<string>> PostPayment(ApplicationDBContext db, string body, string signature, string serial = PubKeyId)
    {
        var http = new TestHttp();
        http.HttpContext!.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var controller = new TenpayController(db, Config, http)
        {
            ControllerContext = new ControllerContext { HttpContext = http.HttpContext }
        };
        return await controller.TenpayPaymentCallback(MchId, signedAt, "nonce-1", signature, serial);
    }

    private readonly string signedAt = Timestamp();

    private static void AssertRejected(ActionResult<string> response)
    {
        var result = Assert.IsAssignableFrom<ObjectResult>(response.Result);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("FAIL", Assert.IsType<string>(result.Value));
    }

    private static void AssertAccepted(ActionResult<string> response)
    {
        Assert.Null(response.Result);
        Assert.Contains("SUCCESS", response.Value);
    }

    private OrderPaymentRefund SavedRefund()
    {
        using var db = Open();
        return db.orderPaymentRefund.Single(r => r.id == 1);
    }

    private OrderPayment SavedPayment()
    {
        using var db = Open();
        return db.OrderPayment.Single(p => p.id == 1);
    }

    [Fact]
    public async Task 退款回调_探测签名_回401_退款记录不动()
    {
        SeedRefund();
        await using var db = Open();
        AssertRejected(await PostRefund(db, RefundBody(), ProbeSignature));
        Assert.Equal(0, SavedRefund().state);
    }

    [Fact]
    public async Task 退款回调_签名对_仍回SUCCESS并记退款成功()
    {
        SeedRefund();
        await using var db = Open();
        string body = RefundBody();
        AssertAccepted(await PostRefund(db, body, Sign(signedAt, "nonce-1", body)));
        Assert.Equal(1, SavedRefund().state);
    }

    [Fact]
    public async Task 支付回调_探测签名_回401_付款记录不动()
    {
        SeedUnpaid();
        await using var db = Open();
        AssertRejected(await PostPayment(db, PaymentBody(), ProbeSignature));
        Assert.Equal("待支付", SavedPayment().status);
    }

    [Fact]
    public async Task 支付回调_验签做不了_比如证书序列号不认识_也回401()
    {
        SeedUnpaid();
        await using var db = Open();
        string body = PaymentBody();
        AssertRejected(await PostPayment(db, body, Sign(signedAt, "nonce-1", body), "ABCDEF0123456789"));
        Assert.Equal("待支付", SavedPayment().status);
    }

    [Fact]
    public async Task 支付回调_签名对_仍回SUCCESS并记支付成功()
    {
        SeedUnpaid();
        await using var db = Open();
        string body = PaymentBody();
        AssertAccepted(await PostPayment(db, body, Sign(signedAt, "nonce-1", body)));
        var saved = SavedPayment();
        Assert.Equal("支付成功", saved.status);
        Assert.Equal("4200000999", saved.wepay_trans_id);
    }
}
