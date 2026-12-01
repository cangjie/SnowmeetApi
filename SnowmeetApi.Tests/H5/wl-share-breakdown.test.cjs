const assert = require('node:assert/strict');
const { wlShareBreakdown, wlShareTradeLabel } = require('../../wwwroot/background/rent/wl_share_breakdown.js');
assert.deepEqual(wlShareBreakdown({ totalRentalSummaryAmount: 100, totalShareAmount: 50, orderShares: [
  { valid: true, relation_id: 4, share_method: 'wl_auto', amount: 30 },
  { valid: true, relation_id: 4, share_method: 'wl_manual', amount: 20 }
]}), { manual: 20, system: 30 });
assert.deepEqual(wlShareBreakdown({ totalRentalSummaryAmount: 100, totalShareAmount: 50, orderShares: [
  { valid: true, relation_id: 4, share_method: 'wl_manual', amount: 50 }
]}), { manual: 50, system: 0 });
assert.deepEqual(wlShareBreakdown({ totalRentalSummaryAmount: 100, totalShareAmount: 50, orderShares: [
  { valid: true, relation_id: 4, share_method: null, amount: 50 }
]}), { manual: 0, system: 50 });
assert.deepEqual(wlShareBreakdown({ totalRentalSummaryAmount: 100, totalShareAmount: 0, orderShares: [] }),
  { manual: 50, system: 0 });
assert.equal(wlShareTradeLabel({ share_method: 'wl_auto' }, { out_trade_no: 'PAY01', memo: '超过渠道可分额度，待人工处理' }), 'PAY01（超过渠道可分额度，待人工处理）');
assert.equal(wlShareTradeLabel({ share_method: null }, { out_trade_no: 'OLD01', memo: '旧原因' }), 'OLD01');
console.log('wanlong report share breakdown: 6 passed');
