const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function page() {
    const base = path.join(__dirname, '../wwwroot/background/rent');
    const html = fs.readFileSync(path.join(base, 'wl_list.html'), 'utf8');
    const script = [...html.matchAll(/<script type="text\/javascript">([\s\S]*?)<\/script>/g)]
        .map(x => x[1]).find(x => x.includes('function download()'));
    const elements = {};
    function element() { return { innerText: '', children: [], disabled: false,
        set innerHTML(value) { this.children = []; }, attributes: { setNamedItem() {} },
        appendChild(child) { this.children.push(child); }, click() {} }; }
    const body = { lastChild: null, appendChild(child) { this.lastChild = child; }, removeChild() {} };
    const document = { body, getElementById(id) { return elements[id] ||= element(); },
        createElement: element, createAttribute() { return {}; } };
    let request;
    const context = { document, console: { log() {} }, sessionKey: 'test',
        startDate: '2026-11-01', endDate: '2026-11-30', formatDate(value) { return String(value).slice(0, 10); },
        $: { ajax(options) { request = options; } } };
    vm.createContext(context);
    vm.runInContext(fs.readFileSync(path.join(base, 'wl_share_breakdown.js'), 'utf8'), context);
    // The legacy page renders once before its total variables are initialized.
    vm.runInContext(script.replace('    render();\n    var totalAmount', '    var totalAmount'), context);
    return { context, elements, body, query(orders) { context.getData(); request.success({ data: orders }, 'success'); } };
}

function share(relation_id, amount, successSharedAmount, extra = {}) {
    return { relation_id, amount, successSharedAmount, valid: true, share_method: null,
        paymentShares: [{ valid: true, amount, success: true, response_time: '2026-11-03',
            payment: { pay_method: '支付宝' }, out_trade_no: 'PAY' }], ...extra };
}

test('订单和页面总计只统计有效的万龙分账，并且下载一致', () => {
    const p = page();
    p.query([{ code: 'WT_ZL_261031_00007', close_date: '2026-11-01', totalRentalSummaryAmount: 860,
        totalShareAmount: 516, totalShareSuccessAmount: 516,
        rentals: [{ entertain: 0, name: '装备', totalRentalAmount: 860, totalDiscountAmount: 0,
            realStartDate: '2026-10-31', realEndDate: '2026-11-01' }],
        orderShares: [share(4, 430, 430), share(22, 86, 86), share(4, 60, 60, { valid: false })] }]);
    const rows = Array.from(p.context.tData, row => Array.from(row));
    const summary = rows.find(row => row[6] === '总计');
    assert.deepEqual(summary.slice(8, 13), ['430.00', '0.00', '430.00', '430.00', '0.00']);
    assert.match(p.elements.total.innerText, /应分：430\.00 已分：430\.00/);
    assert.equal(rows.length, 3);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /860\.00,430\.00,0\.00,430\.00,430\.00,0\.00/);
});

test('万龙人工和自动分账的未完成金额只按万龙有效记录计算', () => {
    const p = page();
    p.query([{ code: 'MIXED', close_date: '2026-11-01', totalRentalSummaryAmount: 100,
        totalShareAmount: 125, totalShareSuccessAmount: 95,
        rentals: [{ entertain: 0, name: '装备', totalRentalAmount: 100, totalDiscountAmount: 0 }],
        orderShares: [share(4, 30, 15, { share_method: 'wl_auto' }),
            share(4, 20, 5, { share_method: 'wl_manual' }), share(22, 75, 75)] }]);
    const summary = Array.from(p.context.tData).find(row => row[6] === '总计');
    assert.deepEqual(Array.from(summary.slice(8, 13)), ['50.00', '20.00', '30.00', '20.00', '30.00']);
    assert.match(p.elements.total.innerText, /应分：50\.00 已分：20\.00/);
});

test('临时订单有分账记录时也只统计给万龙的金额', () => {
    const p = page();
    p.query([{ code: 'TEMP', biz_date: '2026-11-01', rentals: [], paidAmount: 200, refundAmount: 0,
        rentRefund: 0, availableRefunds: [], totalShareAmount: 130, totalShareSuccessAmount: 110,
        orderShares: [share(4, 80, 60), share(22, 50, 50)] }]);
    const row = p.context.tData[0];
    assert.deepEqual(Array.from(row.slice(8, 13)), ['80.00', '0.00', '80.00', '60.00', '20.00']);
    assert.match(p.elements.total.innerText, /应分：80\.00 已分：60\.00/);
});

test('分账总计列在租金后面，只有总计行有数，分账明细各列不错位', () => {
    const p = page();
    p.query([{ code: 'PENDING', close_date: '2026-12-24', totalRentalSummaryAmount: 110,
        rentals: [{ entertain: 0, name: '单板鞋', totalRentalAmount: 110, totalDiscountAmount: 0,
            realStartDate: '2026-12-24', realEndDate: '2026-12-24' }],
        orderShares: [share(4, 22, 0, { share_method: 'wl_manual', paymentShares: [] }),
            share(4, 33, 0, { share_method: 'wl_auto', paymentShares: [{ valid: true, amount: 33, success: null,
                response_time: null, payment: { pay_method: '支付宝' }, out_trade_no: 'PAY' }] })] }]);
    const head = Array.from(p.context.tHead);
    assert.equal(head.indexOf('分账总计'), head.indexOf('租金') + 1);
    const [item, summary, detail] = Array.from(p.context.tData, row => Array.from(row));
    assert.equal(item[8], '--');
    assert.deepEqual(summary, ['--', '--', '--', '--', '--', '--', '总计', '110.00', '55.00', '22.00', '33.00', '0.00', '55.00', '--']);
    assert.deepEqual(detail, ['--', '--', '--', '--', '--', '--', 'PAY', '--', '--', '--', '33.00', '0.00', '33.00', '支付宝']);
});

test('退租日期没有值或是 1970 年时显示 --，有值照常显示', () => {
    const p = page();
    const order = (realEndDate, response_time) => ({ code: 'D', close_date: '2026-12-24', totalRentalSummaryAmount: 100,
        rentals: [{ entertain: 0, name: '装备', totalRentalAmount: 100, totalDiscountAmount: 0, realStartDate: '2026-12-01', realEndDate }],
        orderShares: [share(4, 30, 0, { paymentShares: [{ valid: true, amount: 30, response_time,
            payment: { pay_method: '微信支付' }, out_trade_no: 'PAY' }] })] });
    p.query([order(null, null), order('1970-01-01T08:00:00', '1970-01-01T08:00:00'), order('2026-12-02T10:00:00', '2026-12-03T23:00:00')]);
    const dates = Array.from(p.context.tData, row => row[5]);
    assert.deepEqual(dates, ['--', '--', '--', '--', '--', '--', '2026-12-02', '--', '2026-12-03']);
});
