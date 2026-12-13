using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SnowmeetApi.Models;

/// <summary>
/// 管理员给分销商释放的优惠券额度批次（用户 2026-12-13）：
/// 释放时不提前生成券；分销商每次发一张时在 coach_coupon_share 占 1 个名额（issued_count + 1），
/// 顾客点开领取时才真正生成 ticket/card（claimed_count + 1）。
/// 表由 snowmeet_ai_doc/sql/2026-12-13_distributor_coupon_quota.sql 建，列名、长度必须和脚本一一对应。
/// </summary>
[Table("coach_coupon_quota_batch")]
public class CoachCouponQuotaBatch
{
    public const string StatusActive = "active";
    public const string StatusRevoked = "revoked";

    [Key]
    public int id { get; set; }
    public int coach_id { get; set; }
    public int template_id { get; set; }
    public int total_count { get; set; }
    public int issued_count { get; set; } = 0;
    public int claimed_count { get; set; } = 0;
    public string request_id { get; set; } = "";
    public int staff_id { get; set; }
    public string memo { get; set; } = "";
    public string status { get; set; } = StatusActive;
    public DateTime create_date { get; set; } = DateTime.Now;
    public DateTime? update_date { get; set; } = null;
    public DateTime? revoked_at { get; set; } = null;
    public int? revoked_by_staff_id { get; set; } = null;
}

/// <summary>
/// 分销商从管理员释放批次里发出的一张待领取分享（小程序卡片或二维码）。
/// 发出时 status='issued'（不生成 ticket），顾客领取时原子变为 'claimed' 并生成真实优惠券；
/// 没人领取时分销商可撤回（status='revoked'），名额退回批次；管理员停用批次后未领取的分享一并失效。
/// </summary>
[Table("coach_coupon_share")]
public class CoachCouponShare
{
    public const string StatusIssued = "issued";
    public const string StatusClaimed = "claimed";
    public const string StatusRevoked = "revoked";

    public const string ChannelCard = "card";
    public const string ChannelQr = "qr";

    [Key]
    public int id { get; set; }
    public int quota_batch_id { get; set; }
    public int coach_id { get; set; }
    public int template_id { get; set; }
    public string token { get; set; } = "";
    public string channel { get; set; } = ChannelCard;
    public string status { get; set; } = StatusIssued;
    public int? member_id { get; set; } = null;
    public string open_id { get; set; } = "";
    public string? ticket_code { get; set; } = null;
    public DateTime create_date { get; set; } = DateTime.Now;
    public DateTime? claimed_at { get; set; } = null;
    public DateTime? revoked_at { get; set; } = null;
    public DateTime? update_date { get; set; } = null;
}
