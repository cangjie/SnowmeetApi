using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using SKIT.FlurlHttpClient.Wechat.TenpayV3;
using SKIT.FlurlHttpClient.Wechat.TenpayV3.Models;
using SKIT.FlurlHttpClient.Wechat.TenpayV3.Settings;
using SnowmeetApi.Controllers;
using SnowmeetApi.Data;
using SnowmeetApi.Services.Payments;
using wechat_miniapp_base.Models;

namespace SnowmeetApi.Tests;

// 主动调微信时敏感字段的加密。1006012310（wepay_key 1018）只有微信支付公钥、没有平台证书，
// 2026-12 起万龙自动分账登记收款方时加密对方名称就抛 WechatTenpayException，一笔都没分出去。
public class WepayRequestEncryptionTests : IDisposable
{
    private const string PubKeyId = "PUB_KEY_ID_0000000000000000000000000000000001";
    private const string ReceiverName = "测试收款方有限公司";
    private readonly RSA publicKeyRsa = RSA.Create(2048);
    private readonly RSA certificateRsa = RSA.Create(2048);
    private readonly RSA merchantRsa = RSA.Create(2048);
    private readonly SqliteConnection connection = new("DataSource=:memory:");

    public WepayRequestEncryptionTests() { connection.Open(); }

    private string CertificateJson(out string serial)
    {
        using var cert = new CertificateRequest("CN=platform", certificateRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        serial = cert.SerialNumber;
        return JsonConvert.SerializeObject(new[] { new { serial_no = cert.SerialNumber, certificate = cert.ExportCertificatePem() } });
    }

    private WepayKey Merchant(bool publicKey, string certificates = null) => new()
    {
        id = 1018,
        mch_id = "1006012310",
        mch_name = "test",
        key_serial = "ABCDEF",
        private_key = merchantRsa.ExportPkcs8PrivateKeyPem(),
        api_key = "",
        pub_key_id = publicKey ? PubKeyId : null,
        pub_key = publicKey ? publicKeyRsa.ExportSubjectPublicKeyInfoPem() : null,
        platform_certificates = certificates
    };

    // 走真实的 TenpayController.GetClient（分账、解冻、退款都从这里拿客户端）
    private async Task<AddProfitSharingReceiverRequest> EncryptThroughGetClient(WepayKey key)
    {
        using var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.wepayKeys.Add(key);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Settings:AppId"] = "local-test"
        }).Build();
        var tenpay = new TenpayController(db, config, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var client = await tenpay.GetClient(key.id);
        return client.EncryptRequestSensitiveProperty(new AddProfitSharingReceiverRequest
        {
            AppId = "local-test",
            Type = "MERCHANT_ID",
            Account = "1604236346",
            RelationType = "USER",
            Name = ReceiverName
        });
    }

    private static string Decrypt(RSA rsa, string cipher)
        => Encoding.UTF8.GetString(rsa.Decrypt(Convert.FromBase64String(cipher), RSAEncryptionPadding.OaepSHA1));

    [Fact]
    public async Task PublicKeyOnlyMerchantEncryptsTheReceiverNameWithThePublicKey()
    {
        var req = await EncryptThroughGetClient(Merchant(publicKey: true));
        Assert.Equal(ReceiverName, Decrypt(publicKeyRsa, req.Name));
        Assert.Equal(PubKeyId, req.WechatpaySerialNumber);   // 微信靠这个头判断用哪把私钥解密
        Assert.Equal("1604236346", req.Account);
    }

    [Fact]
    public async Task CertificateMerchantStillEncryptsWithThePlatformCertificate()
    {
        var req = await EncryptThroughGetClient(Merchant(publicKey: false, CertificateJson(out string serial)));
        Assert.Equal(ReceiverName, Decrypt(certificateRsa, req.Name));
        Assert.Equal(serial, req.WechatpaySerialNumber, ignoreCase: true);
    }

    [Fact]
    public async Task MerchantWithBothUsesThePublicKey()
    {
        var req = await EncryptThroughGetClient(Merchant(publicKey: true, CertificateJson(out _)));
        Assert.Equal(ReceiverName, Decrypt(publicKeyRsa, req.Name));
        Assert.Equal(PubKeyId, req.WechatpaySerialNumber);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void HalfConfiguredPublicKeyFallsBackToCertificates(bool hasId, bool hasKey)
    {
        var key = Merchant(publicKey: true, CertificateJson(out string serial));
        if (!hasId) key.pub_key_id = null;
        if (!hasKey) key.pub_key = null;
        var options = new WechatTenpayClientOptions();
        WepayPlatformCertificates.ApplyRequestAuth(options, key);
        Assert.Equal(PlatformAuthScheme.Certificate, options.PlatformAuthScheme);
        Assert.NotNull(options.PlatformCertificateManager.GetEntry(serial));
    }

    public void Dispose()
    {
        publicKeyRsa.Dispose();
        certificateRsa.Dispose();
        merchantRsa.Dispose();
        connection.Dispose();
    }
}
