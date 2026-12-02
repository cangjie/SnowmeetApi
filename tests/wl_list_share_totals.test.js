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
    assert.deepEqual(summary.slice(8, 12), ['0.00', '430.00', '430.00', '0.00']);
    assert.match(p.elements.total.innerText, /应分：430\.00 已分：430\.00/);
    assert.equal(rows.length, 3);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /860\.00,0\.00,430\.00,430\.00,0\.00/);
});

test('万龙人工和自动分账的未完成金额只按万龙有效记录计算', () => {
    const p = page();
    p.query([{ code: 'MIXED', close_date: '2026-11-01', totalRentalSummaryAmount: 100,
        totalShareAmount: 125, totalShareSuccessAmount: 95,
        rentals: [{ entertain: 0, name: '装备', totalRentalAmount: 100, totalDiscountAmount: 0 }],
        orderShares: [share(4, 30, 15, { share_method: 'wl_auto' }),
            share(4, 20, 5, { share_method: 'wl_manual' }), share(22, 75, 75)] }]);
    const summary = Array.from(p.context.tData).find(row => row[6] === '总计');
    assert.deepEqual(Array.from(summary.slice(8, 12)), ['20.00', '30.00', '20.00', '30.00']);
    assert.match(p.elements.total.innerText, /应分：50\.00 已分：20\.00/);
});

test('临时订单有分账记录时也只统计给万龙的金额', () => {
    const p = page();
    p.query([{ code: 'TEMP', biz_date: '2026-11-01', rentals: [], paidAmount: 200, refundAmount: 0,
        rentRefund: 0, availableRefunds: [], totalShareAmount: 130, totalShareSuccessAmount: 110,
        orderShares: [share(4, 80, 60), share(22, 50, 50)] }]);
    const row = p.context.tData[0];
    assert.deepEqual(Array.from(row.slice(8, 12)), ['0.00', '80.00', '60.00', '20.00']);
    assert.match(p.elements.total.innerText, /应分：80\.00 已分：60\.00/);
});
