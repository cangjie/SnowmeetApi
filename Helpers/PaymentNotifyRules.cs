using System;
using Microsoft.AspNetCore.Http;

namespace SnowmeetApi.Helpers;

/// <summary>付款结果通知发到哪个域名。本地测试时微信、支付宝访问不到 localhost，付成了也收不到通知；本地和线上用同一个库，改发到线上登记。</summary>
public static class PaymentNotifyRules
{
    public const string OnlineHost = "mini.snowmeet.top";
    public static string Host(HostString host)
        => host.Host is "localhost" or "127.0.0.1" ? OnlineHost : host.Value ?? "";
}
