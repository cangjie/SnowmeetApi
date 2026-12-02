// 仅汇总万龙的有效分账；没有任何分账记录时沿用历史估算口径。
function wlShareAmounts(order) {
    var shares = order.orderShares || [];
    if (shares.length === 0) return { manual: Number(order.totalRentalSummaryAmount || 0) * 0.5, system: 0, success: 0, remaining: 0 };
    var wanlong = shares.filter(function (s) { return s.valid && s.relation_id === 4; });
    var manual = 0, system = 0, success = 0;
    wanlong.forEach(function (share) {
        var amount = Math.round(Number(share.amount || 0) * 100);
        if (share.share_method === 'wl_manual') manual += amount;
        else system += amount;
        success += Math.round(Number(share.successSharedAmount || 0) * 100);
    });
    return { manual: manual / 100, system: system / 100, success: success / 100,
        remaining: (manual + system - success) / 100 };
}
function wlShareBreakdown(order) {
    var amounts = wlShareAmounts(order);
    return { manual: amounts.manual, system: amounts.system };
}
function wlShareTradeLabel(share, paymentShare) {
    var label = paymentShare.out_trade_no || '';
    return share.share_method === 'wl_auto' && paymentShare.memo ? label + '（' + paymentShare.memo + '）' : label;
}
if (typeof module !== 'undefined' && module.exports) module.exports = { wlShareAmounts: wlShareAmounts, wlShareBreakdown: wlShareBreakdown, wlShareTradeLabel: wlShareTradeLabel };
