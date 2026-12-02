const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function page() {
    const html = fs.readFileSync(path.join(__dirname, '../wwwroot/background/rent/rent_report_new.html'), 'utf8');
    assert.match(html, /id="dailyTotals"/);
    const script = [...html.matchAll(/<script type="text\/javascript">([\s\S]*?)<\/script>/g)]
        .map(match => match[1]).find(body => body.includes('function download()'));
    const elements = {};
    function element() {
        return { innerText: '', children: [], disabled: false,
            set innerHTML(value) { this.children = []; },
            attributes: { setNamedItem() {} }, appendChild(child) { this.children.push(child); }, click() {} };
    }
    const body = { lastChild: null, appendChild(child) { this.lastChild = child; }, removeChild() {} };
    const document = { body, getElementById(id) { return elements[id] ||= element(); }, createElement: element,
        createAttribute() { return {}; } };
    let request;
    const context = { document, console: { log() {} }, sessionKey: 'test', startDate: '2026-10-28', endDate: '2026-10-30',
        formatDate(value) {
            if (Object.prototype.toString.call(value) === '[object Date]')
                return `${value.getFullYear()}-${String(value.getMonth() + 1).padStart(2, '0')}-${String(value.getDate()).padStart(2, '0')}`;
            return String(value).slice(0, 10);
        }, formatTime(value) { return String(value).slice(11, 19); },
        $: { ajax(options) { request = options; context.lastRequestUrl = options.url; } } };
    vm.createContext(context);
    vm.runInContext(script, context);
    return { context, elements, body, start() { context.getData(); return request; },
        query(orders) { context.getData(); request.success({ data: orders, reportDateMode: 'refund', reportCardRefundStatusMode: 'confirmed' }, 'success'); } };
}

function normal(date, amounts, extra = {}) {
    return { code: 'WT', biz_date: date + 'T10:00:00', close_date: date + 'T20:00:00',
        reportSettlementAt: date + 'T20:00:00', reportSettlementSource: 'closed',
        rentals: amounts.map(amount => ({ entertain: 0, name: '装备', realStartDate: date, realEndDate: date,
            totalRentalAmount: amount, totalDiscountAmount: 0 })), ...extra };
}

test('赔偿、超时费、减免及混合支付方式显示在明细和 CSV 中', () => {
    const p = page();
    const order = normal('2026-10-28', [100, 0], { availablePayments: [
        { pay_method: '微信支付', reportMerchantNumber: '1604236346', amount: 50 },
        { pay_method: '微信支付', reportMerchantNumber: '1234567890', amount: 40 },
        { pay_method: '微信支付', reportMerchantNumber: null, amount: 10 },
        { pay_method: '现金', amount: 20 }
    ] });
    Object.assign(order.rentals[0], { totalRepairationAmount: 30, totalOvertimeAmount: 10, totalDiscountAmount: 5 });
    Object.assign(order.rentals[1], { totalRepairationAmount: 20, totalOvertimeAmount: 0, totalDiscountAmount: 0 });
    p.query([order]);
    const h = [...p.context.tHead], rows = p.context.tData;
    const value = (row, title) => row[h.indexOf(title)];
    assert.equal(rows.length, 2);
    assert.equal(value(rows[0], '赔偿'), '30.00');
    assert.equal(value(rows[0], '超时费'), '10.00');
    assert.equal(value(rows[0], '减免'), '5.00');
    assert.equal(value(rows[0], '租金'), '100.00');
    assert.equal(value(rows[1], '赔偿'), '20.00');
    assert.equal(value(rows[0], '支付方式'), '微信旧、微信新、微信（商户未知）、现金');
    assert.equal(value(rows[1], '支付方式'), value(rows[0], '支付方式'));
    assert.match(p.context.lastRequestUrl, /includePaymentMerchant=true/);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /微信旧、微信新、微信（商户未知）、现金/);
});

test('租金全额减免的装备仍能显示减免金额', () => {
    const p = page();
    const order = normal('2026-10-28', [40]);
    order.rentals[0].totalDiscountAmount = 40;
    p.query([order]);
    assert.equal(p.context.tData.length, 1);
    assert.equal(p.context.tData[0][p.context.tHead.indexOf('减免')], '40.00');
});

test('租赁报表请求隐匿订单并将其计入汇总和下载', () => {
    const p = page();
    const order = normal('2026-10-28', [180], { code: 'HIDDEN', hide: true,
        availablePayments: [{ pay_method: '微信支付', amount: 5000, refundedAmount: 4820 }] });
    p.query([order]);
    assert.match(p.context.lastRequestUrl, /[?&]includeHidden=true(?:&|$)/);
    assert.match(p.context.lastRequestUrl, /[?&]includePackageOrders=true(?:&|$)/);
    assert.match(p.elements.total.innerText, /微信支付结余：180\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-28[^\n]*微信支付结余：180\.00/);
    p.context.download();
    assert.match(decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(',')), /HIDDEN/);
});

test('零租金次卡订单仍显示，并且收款、退款和结余计入页面与导出', () => {
    const p = page();
    const order = normal('2026-10-28', [0], {
        code: 'WT_ZL_261122_00002',
        availablePayments: [{ pay_method: '微信支付', reportMerchantNumber: '1604236346', amount: 5000, refundedAmount: 3500 }]
    });
    p.query([order]);
    const head = [...p.context.tHead];
    const row = p.context.tData[0];
    assert.equal(p.context.tData.length, 1);
    assert.equal(row[head.indexOf('租金')], '0.00');
    assert.equal(row[head.indexOf('微信支付收款')], '5000.00');
    assert.equal(row[head.indexOf('微信支付退款')], '3500.00');
    assert.equal(row[head.indexOf('微信支付结余')], '1500.00');
    assert.match(p.elements.total.innerText, /总计：0\.00.*微信支付结余：1500\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-28[^\n]*微信支付结余：1500\.00/);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /WT_ZL_261122_00002/);
    assert.match(csv, /5000\.00,3500\.00,1500\.00/);
});

test('售卡按订单累计一次，业务收款包含租金、费用、售卡并仅扣一次减免', () => {
    const p = page();
    const order = normal('2026-10-28', [100, 50], { code: 'CARD', retails: [
        { valid: 1, retail_type: '租赁卡类', deal_price: 1500 },
        { valid: 1, retail_type: '租赁卡类', deal_price: 600, reportCardRefunded: true },
        { valid: 0, retail_type: '租赁卡类', deal_price: 3000 },
        { valid: 1, retail_type: '普通零售', deal_price: 999 }
    ] });
    Object.assign(order.rentals[0], { totalDiscountAmount: 10, totalRepairationAmount: 30, totalOvertimeAmount: 20 });
    p.query([order]);
    const head = [...p.context.tHead], rows = Array.from(p.context.tData, row => [...row]);
    const at = (row, title) => row[head.indexOf(title)];
    assert.ok(head.includes('卡类销售'));
    assert.ok(head.includes('业务收款'));
    assert.equal(at(rows[0], '卡类销售'), '1500.00');
    assert.equal(at(rows[1], '卡类销售'), '');
    assert.equal(at(rows[0], '业务收款'), '1640.00');
    assert.equal(at(rows[1], '业务收款'), '50.00');
    assert.match(p.elements.total.innerText, /卡类销售：1500\.00/);
    assert.match(p.elements.total.innerText, /业务收款：1690\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-28[^\n]*卡类销售[：:]\s*1500\.00[^\n]*业务收款[：:]\s*1690\.00/);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /卡类销售,业务收款/);
    assert.match(csv, /1500\.00,1640\.00/);
});

test('零租金的次卡订单计入卡款与业务收款', () => {
    const p = page();
    p.query([normal('2026-10-28', [0], { code: 'WT_ZL_261122_00002',
        retails: [{ valid: 1, retail_type: '租赁卡类', deal_price: 1500 }],
        availablePayments: [{ pay_method: '微信支付', amount: 5000, refundedAmount: 3500 }] })]);
    const head = [...p.context.tHead], row = p.context.tData[0];
    assert.equal(row[head.indexOf('卡类销售')], '1500.00');
    assert.equal(row[head.indexOf('业务收款')], '1500.00');
    assert.match(p.elements.total.innerText, /业务收款：1500\.00/);
});

test('储值支付按订单扣除净额，明细、每日汇总和导出一致', () => {
    const p = page();
    const order = normal('2026-10-28', [100, 80], { code: 'STORED', availablePayments: [
        { pay_method: '储值支付', amount: 90, refundedAmount: 10 },
        { pay_method: '微信支付', amount: 100, refundedAmount: 0 }
    ] });
    p.query([order, normal('2026-10-29', [30], { code: 'NO_STORED', availablePayments: [
        { pay_method: '支付宝', amount: 30, refundedAmount: 0 }
    ] })]);
    const head = [...p.context.tHead], rows = Array.from(p.context.tData, row => [...row]);
    const at = (row, title) => row[head.indexOf(title)];
    assert.deepEqual(rows.map(row => at(row, '储值支付')), ['80.00', '0.00', '0.00']);
    assert.deepEqual(rows.map(row => at(row, '业务收款')), ['20.00', '80.00', '30.00']);
    assert.match(p.elements.total.innerText, /业务收款：130\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-28[^\n]*业务收款：100\.00/);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /业务收款,储值支付/);
    assert.match(csv, /20\.00,80\.00/);
});

test('全额储值支付和临时订单的业务收款不含储值', () => {
    const p = page();
    p.query([normal('2026-10-28', [150], { availablePayments: [
        { pay_method: '储值支付', amount: 150, refundedAmount: 0 }
    ] }), { code: 'TEMP', biz_date: '2026-10-28T09:00:00',
        reportSettlementAt: '2026-10-28T18:00:00', reportSettlementSource: 'closed',
        rentals: [], paidAmount: 200, refundAmount: 0,
        availablePayments: [{ pay_method: '储值支付', amount: 50, refundedAmount: 0 },
            { pay_method: '支付宝', amount: 150, refundedAmount: 0 }] }]);
    const head = [...p.context.tHead], rows = Array.from(p.context.tData, row => [...row]);
    assert.deepEqual(rows.map(row => row[head.indexOf('储值支付')]), ['150.00', '50.00']);
    assert.deepEqual(rows.map(row => row[head.indexOf('业务收款')]), ['0.00', '150.00']);
});

test('券类减免明细只扣一次，赔偿减免也计入业务收款', () => {
    const p = page();
    const order = normal('2026-10-28', [100]);
    Object.assign(order.rentals[0], { totalDiscountAmount: 50, totalRepairationAmount: 20,
        availableDiscounts: [{ amount: 20, ticket_code: 'voucher' }, { amount: 10, ticket_code: null }] });
    p.query([order]);
    const head = [...p.context.tHead], row = p.context.tData[0];
    assert.equal(row[head.indexOf('减免')], '30.00');
    assert.equal(row[head.indexOf('业务收款')], '90.00');
});

test('只有招待装备的订单仍显示卡类销售收入', () => {
    const p = page();
    const order = normal('2026-10-28', [0], { code: 'ENTERTAIN_CARD',
        retails: [{ valid: 1, retail_type: '租赁卡类', deal_price: 1500 }],
        availablePayments: [{ pay_method: '微信支付', amount: 1500, refundedAmount: 0 }] });
    order.rentals[0].entertain = 1;
    p.query([order]);
    const head = [...p.context.tHead], row = p.context.tData[0];
    assert.equal(p.context.tData.length, 1);
    assert.equal(row[head.indexOf('卡类销售')], '1500.00');
    assert.equal(row[head.indexOf('业务收款')], '1500.00');
});

test('没有装备明细的售卡订单不重复把卡款算作租金', () => {
    const p = page();
    p.query([{ code: 'TEMP_CARD', biz_date: '2026-10-28T09:00:00',
        reportSettlementAt: '2026-10-28T18:00:00', reportSettlementSource: 'closed',
        rentals: [], paidAmount: 1500, refundAmount: 0,
        retails: [{ valid: 1, retail_type: '租赁卡类', deal_price: 1500 }] }]);
    const head = [...p.context.tHead], row = p.context.tData[0];
    assert.equal(row[head.indexOf('租金')], '0.00');
    assert.equal(row[head.indexOf('卡类销售')], '1500.00');
    assert.equal(row[head.indexOf('业务收款')], '1500.00');
});

test('零租金多件装备不重复统计支付，全额退款订单也显示', () => {
    const p = page();
    p.query([
        normal('2026-10-28', [0, 0], { code: 'MULTI', availablePayments: [{ pay_method: '微信支付', amount: 100, refundedAmount: 60 }] }),
        normal('2026-10-28', [0], { code: 'REFUNDED', availablePayments: [{ pay_method: '微信支付', amount: 30, refundedAmount: 30 }] })
    ]);
    const head = [...p.context.tHead], rows = Array.from(p.context.tData, row => [...row]);
    assert.deepEqual(rows.map(r => r[head.indexOf('订单号')]), ['MULTI', 'MULTI', 'REFUNDED']);
    assert.deepEqual(rows.map(r => r[head.indexOf('微信支付结余')]), ['40.00', '', '0.00']);
    assert.match(p.elements.total.innerText, /微信支付结余：40\.00/);
});

test('跨日订单使用退款统计时间显示退租日期、结算日期及每日汇总', () => {
    const p = page();
    const o = normal('2026-10-22', [110], {
        code: 'CROSS', close_date: '2026-10-22T12:00:00',
        reportSettlementAt: '2026-10-21T22:17:04', reportSettlementSource: 'wechat_bill',
        availablePayments: [{ pay_method: '微信支付', amount: 2000, refundedAmount: 1890 }]
    });
    p.context.startDate = '2026-10-21';
    p.context.endDate = '2026-10-22';
    p.query([o]);
    const head = [...p.context.tHead], row = p.context.tData[0];
    assert.match(p.context.lastRequestUrl, /reportByRefundTime=true/);
    assert.equal(row[head.indexOf('退租日期')], '2026-10-21 22:17:04');
    assert.equal(row[head.indexOf('结算日期')], '2026-10-21');
    assert.match(p.elements.dailyTotals.innerText, /2026-10-21[^\n]*110\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-22[^\n]*0\.00/);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /2026-10-21 22:17:04/);
});

test('估算退款时间和无退款关单时间有明确标记', () => {
    const p = page();
    p.query([
        normal('2026-10-28', [20], { reportSettlementAt: '2026-10-28T14:25:36', reportSettlementSource: 'estimated' }),
        normal('2026-10-28', [30], { reportSettlementAt: '2026-10-28T16:10:02', reportSettlementSource: 'closed' })
    ]);
    const col = p.context.tHead.indexOf('退租日期');
    assert.equal(p.context.tData[0][col], '约 2026-10-28 14:25:36');
    assert.equal(p.context.tData[1][col], '2026-10-28 16:10:02（关单）');
});

test('旧后端缺失统计时间时不展示错误汇总', () => {
    const p = page();
    p.query([normal('2026-10-28', [110], { reportSettlementAt: undefined })]);
    assert.equal(p.context.tData.length, 0);
    assert.match(p.elements.total.innerText, /服务端已更新/);
});

test('旧后端返回空结果也提示版本不兼容', () => {
    const p = page();
    const request = p.start();
    request.success({ data: [] }, 'success');
    assert.match(p.elements.total.innerText, /服务端已更新/);
});

test('后端没有退卡状态时不展示可能虚高的卡类销售', () => {
    const p = page();
    p.start().success({ reportDateMode: 'refund', data: [normal('2026-10-28', [0], {
        retails: [{ valid: 1, retail_type: '租赁卡类', deal_price: 1500 }]
    })] }, 'success');
    assert.match(p.elements.total.innerText, /服务端已更新/);
    assert.equal(p.context.tData.length, 0);
});

test('门店筛选对查询、明细、汇总和下载使用相同范围', () => {
    const orders = [
        normal('2026-10-28', [10], { code: 'WT', shop: '万龙体验中心' }),
        normal('2026-10-28', [20], { code: 'WF', shop: '万龙服务中心' }),
        normal('2026-10-28', [30], { code: 'CL', shop: '崇礼旗舰店' }),
        normal('2026-10-28', [40], { code: 'OTHER', shop: '其他门店' })
    ];
    for (const [filter, shop, expected, total] of [
        ['all', null, ['WT', 'WF', 'CL', 'OTHER'], '100.00'],
        ['wanlong', '万龙体验中心,万龙服务中心', ['WT', 'WF'], '30.00'],
        ['flagship', '崇礼旗舰店', ['CL'], '30.00']
    ]) {
        const p = page();
        p.elements.shopFilter = { value: filter };
        // 模拟接口因权限返回了超出所选门店的结果。
        p.query(orders);
        const params = new URL(p.context.lastRequestUrl, 'https://test.invalid').searchParams;
        assert.equal(params.get('shop'), shop);
        assert.deepEqual(Array.from(p.context.tData, row => row[2]), expected);
        assert.match(p.elements.total.innerText, new RegExp('^总计：' + total));
        p.context.download();
        const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
        for (const order of orders) assert.equal(csv.includes(',' + order.code + ','), expected.includes(order.code));
    }
});

test('切换门店后清除旧结果，并忽略迟到的旧查询', () => {
    const p = page();
    p.elements.shopFilter = { value: 'wanlong' };
    p.query([normal('2026-10-28', [10], { code: 'WT', shop: '万龙体验中心' })]);
    const old = p.start();
    p.elements.shopFilter.value = 'flagship';
    const current = p.start();
    assert.equal(p.elements.tBody.children.length, 0);
    current.success({ data: [normal('2026-10-28', [30], { code: 'CL', shop: '崇礼旗舰店' })], reportDateMode: 'refund', reportCardRefundStatusMode: 'confirmed' }, 'success');
    old.success({ data: [normal('2026-10-28', [10], { code: 'WT', shop: '万龙体验中心' })], reportDateMode: 'refund', reportCardRefundStatusMode: 'confirmed' }, 'success');
    assert.deepEqual(Array.from(p.context.tData, row => row[2]), ['CL']);
    assert.match(p.elements.total.innerText, /^总计：30\.00/);
});

test('结算日期位于订单号之前，正常订单、临时订单和下载内容保持对齐', () => {
    const p = page();
    p.query([normal('2026-10-28', [70]), {
        code: 'TEMP', biz_date: '2026-10-27T09:00:00', close_date: '2026-10-30',
        reportSettlementAt: '2026-10-29T12:00:00', reportSettlementSource: 'estimated',
        rentals: [], paidAmount: 40, refundAmount: 10,
        availableRefunds: [{ create_date: '2026-10-29T12:00:00' }]
    }]);
    assert.deepEqual([...p.context.tHead].slice(0, 3), ['序号', '结算日期', '订单号']);
    assert.deepEqual([...p.context.tData[0]].slice(0, 3), ['1', '2026-10-28', 'WT']);
    assert.deepEqual([...p.context.tData[1]].slice(0, 3), ['2', '2026-10-29', 'TEMP']);
    assert.deepEqual(p.elements.tHead.children.slice(0, 3).map(td => td.innerText), ['序号', '结算日期', '订单号']);
    assert.deepEqual(p.elements.tBody.children[0].children.slice(0, 3).map(td => td.innerText), ['1', '2026-10-28', 'WT']);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /^序号,结算日期,订单号,/);
    assert.match(csv, /\r\n1,2026-10-28,WT,/);
    assert.match(csv, /\r\n2,2026-10-29,TEMP,/);
});

test('顶部导航不再显示租赁业务临时报表，其他报表链接保留', () => {
    const menu = fs.readFileSync(path.join(__dirname, '../wwwroot/background/js/menu.js'), 'utf8');
    assert.doesNotMatch(menu, /租赁业务临时报表|rent_report_temp\.html/);
    assert.match(menu, /sale_report_temp\.html/);
    assert.match(menu, /maintain_report_temp\.html/);
    assert.match(menu, /rent_report_new\.html/);
});

test('开单人始终在最后一列，覆盖多装备、临时订单、缺失人员及下载', () => {
    const p = page();
    p.query([normal('2026-10-28', [70, 20], {
        staff: { name: ' 张三 ' }, availablePayments: [{ pay_method: '现金', amount: 100, refundedAmount: 10 }]
    }), {
        code: 'TEMP', biz_date: '2026-10-27T09:00:00', close_date: '2026-10-30',
        reportSettlementAt: '2026-10-29T12:00:00', reportSettlementSource: 'estimated',
        rentals: [], paidAmount: 40, refundAmount: 10, staff: { name: '李四' },
        availableRefunds: [{ create_date: '2026-10-29T12:00:00' }]
    }, normal('2026-10-30', [20])]);
    const head = [...p.context.tHead];
    assert.equal(head[head.length - 1], '开单人');
    assert.ok(head.indexOf('现金结余') < head.indexOf('开单人'));
    assert.deepEqual(Array.from(p.context.tData, row => row[row.length - 1]), ['张三', '张三', '李四', '']);
    assert.deepEqual(p.elements.tBody.children.map(row => row.children[head.length - 1].innerText), ['张三', '张三', '李四', '']);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(',')).split('\r\n');
    assert.ok(csv[0].endsWith(',开单人'));
    assert.ok(csv[1].endsWith(',张三'));
    assert.ok(csv[2].endsWith(',张三'));
    assert.ok(csv[3].endsWith(',李四'));
    assert.ok(csv[4].endsWith(','));
});

test('跨天查询按关单日期汇总可见行，包括空白日期与临时订单', () => {
    const p = page();
    const temporary = { code: 'TEMP', biz_date: '2026-10-27', close_date: '2026-10-30', rentals: [],
        reportSettlementAt: '2026-10-30T10:00:00', reportSettlementSource: 'closed',
        paidAmount: 40, refundAmount: 10, availableRefunds: [{ create_date: '2026-10-29' }] };
    const ignored = normal('2026-10-30', [100]);
    ignored.rentals[0].entertain = 1;
    p.query([normal('2026-10-28', [70, 20]), temporary, ignored]);
    assert.match(p.elements.total.innerText, /^总计：120\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-28[^\n]*90\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-29[^\n]*0\.00/);
    assert.match(p.elements.dailyTotals.innerText, /2026-10-30[^\n]*30\.00/);
});

test('单日查询隐藏每日汇总，重新查询清除旧汇总', () => {
    const p = page();
    p.query([normal('2026-10-28', [70])]);
    assert.match(p.elements.dailyTotals.innerText, /70\.00/);
    p.context.startDate = '2026-11-01';
    p.context.endDate = '2026-11-01';
    p.query([normal('2026-11-01', [12])]);
    assert.match(p.elements.total.innerText, /^总计：12\.00/);
    assert.equal(p.elements.dailyTotals.innerText, '');
});

test('空结果跨月查询显示每天的零金额', () => {
    const p = page();
    p.context.startDate = '2026-10-31';
    p.context.endDate = '2026-11-02';
    p.query([]);
    assert.match(p.elements.total.innerText, /^总计：0\.00/);
    assert.equal(p.elements.dailyTotals.innerText,
        '每日汇总（退租日期）：\n' +
        '2026-10-31：租金 0.00  |  卡类销售：0.00  |  业务收款：0.00  |  微信支付结余：0.00  |  支付宝结余：0.00\n' +
        '2026-11-01：租金 0.00  |  卡类销售：0.00  |  业务收款：0.00  |  微信支付结余：0.00  |  支付宝结余：0.00\n' +
        '2026-11-02：租金 0.00  |  卡类销售：0.00  |  业务收款：0.00  |  微信支付结余：0.00  |  支付宝结余：0.00');
});

test('同一订单的收款、退款与结余只出现在第一条可见明细，支持多次支付及其他方式', () => {
    const p = page();
    const first = normal('2026-10-28', [0, 70, 20], { code: 'MIX', availablePayments: [
        { pay_method: '微信支付', amount: 300, refundedAmount: 200 },
        { pay_method: '微信支付', amount: 200, refundedAmount: 100 },
        { pay_method: '支付宝', amount: 50, refundedAmount: 0 },
        { pay_method: '现金', amount: 20, refundedAmount: 5 }
    ] });
    const second = normal('2026-10-29', [60], { code: 'WX', availablePayments: [
        { pay_method: '微信支付', amount: 100, refundedAmount: 40 }
    ] });
    p.query([first, second]);
    const head = [...p.context.tHead], rows = p.context.tData.map(row => [...row]);
    const at = (row, title) => row[head.indexOf(title)];
    assert.equal(rows.length, 3);
    assert.equal(at(rows[0], '微信支付收款'), '500.00');
    assert.equal(at(rows[0], '微信支付退款'), '300.00');
    assert.equal(at(rows[0], '微信支付结余'), '200.00');
    assert.equal(at(rows[0], '支付宝收款'), '50.00');
    assert.equal(at(rows[0], '支付宝退款'), '0.00');
    assert.equal(at(rows[0], '现金结余'), '15.00');
    assert.equal(at(rows[1], '微信支付收款'), '');
    assert.equal(at(rows[1], '现金结余'), '');
    assert.equal(at(rows[2], '微信支付结余'), '60.00');
    assert.equal(at(rows[2], '支付宝收款'), '');
    assert.equal(at(rows[2], '现金收款'), '');
    assert.match(p.context.lastRequestUrl, /includeOtherPaymentMethods=true/);
});

test('再次查询时只保留本次涉及的其他付款方式', () => {
    const p = page();
    p.query([normal('2026-10-28', [10], { availablePayments: [{ pay_method: '现金', amount: 10, refundedAmount: 0 }] })]);
    assert.ok(p.context.tHead.includes('现金收款'));
    p.query([normal('2026-10-28', [20], { availablePayments: [{ pay_method: '支付宝', amount: 20, refundedAmount: 0 }] })]);
    assert.ok(!p.context.tHead.includes('现金收款'));
    assert.ok(p.context.tHead.includes('支付宝收款'));
});

test('下载的 CSV 包含支付列，且带逗号和引号的字段不拆列', () => {
    const p = page();
    const order = normal('2026-10-28', [70], { availablePayments: [
        { pay_method: '现金', amount: 100, refundedAmount: 30 }
    ] });
    order.rentals[0].name = '头盔, "高级"';
    p.query([order]);
    p.context.download();
    const csv = decodeURIComponent(p.body.lastChild.href.split(',').slice(1).join(','));
    assert.match(csv, /现金收款,现金退款,现金结余/);
    assert.match(csv, /"头盔, ""高级"""/);
    assert.match(csv, /100\.00,30\.00,70\.00/);
});

test('每日按订单结算日期汇总各支付方式结余，不重复计算多条明细', () => {
    const p = page();
    const first = normal('2026-10-28', [70, 20], { availablePayments: [
        { pay_method: '微信支付', amount: 100, refundedAmount: 40 },
        { pay_method: '支付宝', amount: 50, refundedAmount: 20 },
        { pay_method: '现金', amount: 20, refundedAmount: 8 }
    ] });
    const second = normal('2026-10-28', [50], { availablePayments: [
        { pay_method: '微信支付', amount: 80, refundedAmount: 70 }
    ] });
    const third = normal('2026-10-30', [30], { availablePayments: [
        { pay_method: '支付宝', amount: 90, refundedAmount: 60 }
    ] });
    const excluded = normal('2026-10-29', [90], { availablePayments: [
        { pay_method: '现金', amount: 999, refundedAmount: 0 }
    ] });
    excluded.rentals[0].entertain = 1;
    p.query([first, second, third, excluded]);
    const lines = p.elements.dailyTotals.innerText.split('\n');
    assert.match(lines[1], /2026-10-28.*140\.00.*微信支付结余[：:]\s*70\.00.*支付宝结余[：:]\s*30\.00.*现金结余[：:]\s*12\.00/);
    assert.match(lines[2], /2026-10-29.*0\.00.*微信支付结余[：:]\s*0\.00.*支付宝结余[：:]\s*0\.00.*现金结余[：:]\s*0\.00/);
    assert.match(lines[3], /2026-10-30.*30\.00.*微信支付结余[：:]\s*0\.00.*支付宝结余[：:]\s*30\.00.*现金结余[：:]\s*0\.00/);
});

test('重新查询时每日支付汇总不会保留前次数据或其他支付方式', () => {
    const p = page();
    p.query([normal('2026-10-28', [10], { availablePayments: [{ pay_method: '现金', amount: 10, refundedAmount: 0 }] })]);
    assert.match(p.elements.dailyTotals.innerText, /现金结余[：:]\s*10\.00/);
    p.query([normal('2026-10-28', [20], { availablePayments: [{ pay_method: '支付宝', amount: 20, refundedAmount: 5 }] })]);
    assert.match(p.elements.dailyTotals.innerText, /支付宝结余[：:]\s*15\.00/);
    assert.doesNotMatch(p.elements.dailyTotals.innerText, /现金结余/);
});

test('总计显示各支付方式跨日结余，同订单多条明细只计一次', () => {
    const p = page();
    p.query([
        normal('2026-10-28', [70, 20], { availablePayments: [
            { pay_method: '微信支付', amount: 100, refundedAmount: 40 },
            { pay_method: '现金', amount: 30, refundedAmount: 10 }
        ] }),
        normal('2026-10-30', [50], { availablePayments: [
            { pay_method: '微信支付', amount: 10, refundedAmount: 2 },
            { pay_method: '支付宝', amount: 90, refundedAmount: 60 }
        ] })
    ]);
    assert.match(p.elements.total.innerText, /总计：140\.00.*微信支付结余[：:]\s*68\.00.*支付宝结余[：:]\s*30\.00.*现金结余[：:]\s*20\.00/);
    p.context.startDate = '2026-10-30';
    p.context.endDate = '2026-10-30';
    p.query([normal('2026-10-30', [50], { availablePayments: [
        { pay_method: '支付宝', amount: 90, refundedAmount: 60 }
    ] })]);
    assert.match(p.elements.total.innerText, /总计：50\.00.*微信支付结余[：:]\s*0\.00.*支付宝结余[：:]\s*30\.00/);
    assert.doesNotMatch(p.elements.total.innerText, /现金结余/);
});
