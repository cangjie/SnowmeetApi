// 新万龙规则将自动、手动应分拆为两条；历史订单沿用原报表口径。
function wlShareBreakdown(order) {
    var shares = order.orderShares || [];
    if (shares.length === 0) return { manual: Number(order.totalRentalSummaryAmount || 0) * 0.5, system: 0 };
    var manual = shares.filter(function (s) { return s.valid && s.relation_id === 4 && s.share_method === 'wl_manual'; })
        .reduce(function (sum, s) { return sum + Number(s.amount || 0); }, 0);
    return { manual: manual, system: Number(order.totalShareAmount || 0) - manual };
}
function wlShareTradeLabel(share, paymentShare) {
    var label = paymentShare.out_trade_no || '';
    return share.share_method === 'wl_auto' && paymentShare.memo ? label + '（' + paymentShare.memo + '）' : label;
}
if (typeof module !== 'undefined' && module.exports) module.exports = { wlShareBreakdown: wlShareBreakdown, wlShareTradeLabel: wlShareTradeLabel };
