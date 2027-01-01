"""抓一轮订单。

检查范围（用户 2026-12-11 定，12-12 改成 14:00 起）：按下单时间，抓「最近一个营业时段（15:00 开始）」的单，
14:00～15:00 下的也算——没过零点抓今天 14:00 起的，过了零点抓昨天 14:00 起的。列表按日期查（过了零点一次查
昨天到今天，店内列表这时把开始时间框设成昨天 14:00），拿回来再按 orderTime 筛到 14:00 起。
每天进入抓取时段的第一轮（定时轮次）先把前一晚（昨天 15:00～今天 04:00）完整复查一遍、详情全部重抓，
接住夜里和上午才发生的退款、改单；复查过的窗口记在 out/night_recheck.json。不再有近 N 天兜底和停机补抓。

每次检查：
1. 打开报表里的订单列表页（店内、外卖平台、外卖自营），切到「全部订单」，需要时再选日期范围；
2. 列表指纹（状态、金额、退款）有变化的单、新单，打开订单详情（菜品明细在详情里），有退款的再打开退款单详情；
3. 打开「退款单明细」列表：有新退款、本地还没记录的原订单，重新打开详情和退款单详情
   （店内部分退款后原订单的状态、金额都不变，只能靠退款单列表发现）；
4. 每隔 full_refresh_minutes 不看指纹，把窗口内所有订单的详情重抓一遍兜底。
内容和上次保存的不同，就标记为变化：版本号 +1、写明变化内容、旧版本移到 history/，并记入当天的变化日志。

程序只截获页面自己发出的请求的返回结果。接口与字段说明见
snowmeet_ai_doc/docs/fnb/2026-10-03-meituan-pos-order-api.md。
"""

from __future__ import annotations

import asyncio
import json
import re
import time
from dataclasses import dataclass, field
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from playwright.async_api import Error as PlaywrightError

from . import changes
from .browser import BrowserSession, Captured, NeedLogin
from .log import log
from .storage import read_json, write_csv, write_json

ORIGIN = "https://pos.meituan.com"
DETAIL_PAGE = ORIGIN + "/web/fe.rms-portal/rms-report.html#/rms-report/orderDetail?orderId="
REFUND_DETAIL_PAGE = ORIGIN + "/web/fe.rms-portal/rms-report.html#/rms-report/refundOrderDetail?refundId="
REFUND_LIST_PAGE = ORIGIN + "/web/report/refundOrderList#/rms-report/refundOrderList"
REFUND_LIST_API = "/reports/refund-order/list"
# 列表页默认只查「已结账」（店内）或「有效订单」（外卖），切到「全部订单」才包含取消、退单。
ALL_ORDERS_TAB = "全部订单"
# 店内列表页的查询时间类型按钮：默认「营业日期」（queryTimeType=4），未结账的单还没有营业日期，按它查不出来；
# 切到「下单时间」（queryTimeType=1）才查得到。页面不会记住这个选择（2026-12-11 采集机实测）。
ORDER_TIME_BUTTON = "下单时间"
ORDER_TIME_TYPE = "1"
NEXT_PAGE = ("li.saas-pagination-next:not(.saas-pagination-disabled), "
             "li[title='下一页']:not([class*=disabled]), "
             ".ant-pagination-next:not(.ant-pagination-disabled)")
DATE_PICKER = "input.ant-calendar-picker-input"
CALENDAR_POPUP = ".ant-calendar-picker-container"
# 按「下单时间」查时，日期框旁边各有一个时间框（默认 00:00、23:59），点开是「时」「分」两列。
# 选完弹层不会自己收起，开着时点「查询」不发请求；按 Esc、Tab、点「至」、点搜索框都收不起，
# 点日期框会收起它，而且时间不变。所以先设时间、再选日期（2026-12-12 采集机实测）。
TIME_PICKER = "input.ant-time-picker-input"
TIME_PANEL = ".ant-time-picker-panel"
TIME_COLUMN = ".ant-time-picker-panel-select"
# 按下单时间从几点起算（时, 分）：营业时段 10:00 开始。
# 店内列表要从前一天查起时（过了零点、10:00 复查前一晚），开始时间框也设成前一天的这个时刻，
# 不从 0:00 起把前一天凌晨的单全查回来。
ORDERS_FROM = (10, 0)
OFF_HOURS_FROM = (4, 0)

# 列表页地址与它发出的列表接口（2026-10-03 勘察所得）。
LIST_PAGES = [
    ("店内", ORIGIN + "/web/report/orderList#/rms-report/orderList", "/reports/order-detail-instore/list"),
    ("外卖", ORIGIN + "/web/report/orderListWM#/rms-report/orderListWM", "/reports/order-detail-platform/list"),
    ("外卖自营", ORIGIN + "/web/report/orderListWMSelf#/rms-report/orderListWMSelf", "/reports/order-detail-self/list"),
]
INSTORE_KIND = "店内"
INSTORE_TERMINAL_STATUSES = {30, 300, 500, 600}
PLATFORM_SOURCES = ("美团外卖", "饿了么", "淘宝闪购")

SUMMARY_HEADER = ["营业日", "类型", "来源", "订单号", "下单时间", "状态", "订单金额", "实付", "收入",
                  "菜品行数", "菜品", "退款金额", "退款菜品", "版本", "最后变化", "备注"]
CHANGES_HEADER = ["发现时间", "营业日", "类型", "订单号", "版本", "变化内容"]

BEIJING = timezone(timedelta(hours=8))


@dataclass
class RoundResult:
    orders: int = 0
    details_fetched: int = 0
    details_skipped: int = 0
    changed: int = 0
    refunds_seen: int = 0
    unfinished_checked: int = 0
    unfinished_failed: int = 0
    checked_instore: set[str] = field(default_factory=set, repr=False)
    days: list[str] = field(default_factory=list)
    backfill_days: list[str] = field(default_factory=list)
    backfill_pending: int = 0
    warnings: list[str] = field(default_factory=list)
    # 触发那一轮抓到的订单明细（见 order_brief），定时轮次不收集
    order_details: list[dict] = field(default_factory=list)


def _status(base: dict) -> int | None:
    value = base.get("status")
    if isinstance(value, int) and not isinstance(value, bool):
        return value
    if isinstance(value, str) and value.strip().isdecimal():
        return int(value)
    return None


def _saved_order_base(doc: dict) -> dict:
    listed = (doc.get("list") or {}).get("orderBase") or {}
    detail = (doc.get("detail") or {}).get("orderBase") or {}
    return {**listed, **{key: value for key, value in detail.items() if value is not None}}


def _code(body: Any) -> int | None:
    return body.get("code") if isinstance(body, dict) else None


def _yuan(fen: Any) -> str:
    return f"{fen / 100:.2f}" if isinstance(fen, (int, float)) else ""


def _now() -> str:
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def day_start_ms(day: date) -> int:
    return int(datetime(day.year, day.month, day.day, tzinfo=BEIJING).timestamp() * 1000)


def window_ms(dt: datetime) -> int:
    """窗口端点（北京时间的本地时刻）→ 毫秒时间戳，和列表里的 orderTime 比。"""
    return int(dt.replace(tzinfo=BEIJING).timestamp() * 1000)


def query_start_time(kind: str, by_order_time: bool, day: date, today: date) -> tuple[int, int] | None:
    """列表开始时间要设成几点：店内按「下单时间」查、又要从前一天查起时是 ORDERS_FROM；
    其余（只查今天、外卖列表、没切成「下单时间」——这两种页面上没有时间框）不动，返回 None。"""
    if kind == INSTORE_KIND and by_order_time and day < today:
        return ORDERS_FROM
    return None


def orders_from(window_start: datetime) -> datetime:
    """以 window_start（营业开始，如 15:00）开始的营业时段，从几点下的单算起：当天 ORDERS_FROM（14:00），
    营业开始比它还早就从营业开始算。"""
    lead = window_start.replace(hour=ORDERS_FROM[0], minute=ORDERS_FROM[1], second=0, microsecond=0)
    return min(lead, window_start)


def off_hours_start(now: datetime) -> datetime:
    """非营业时段或 full_day 触发时，从最近一个 04:00 起算（当天 04:00 起；00:00～03:59 为昨天 04:00 起）。"""
    if now.hour >= OFF_HOURS_FROM[0]:
        return now.replace(hour=OFF_HOURS_FROM[0], minute=OFF_HOURS_FROM[1], second=0, microsecond=0)
    return (now - timedelta(days=1)).replace(hour=OFF_HOURS_FROM[0], minute=OFF_HOURS_FROM[1], second=0, microsecond=0)


def range_start_ms(day: date, start_time: tuple[int, int] | None) -> int:
    """列表请求里应有的开始时刻：day 的 0:00，给了开始时间就加上。"""
    if start_time is None:
        return day_start_ms(day)
    hour, minute = start_time
    return day_start_ms(day) + (hour * 60 + minute) * 60_000


def in_window(item: dict, start_ms: int, end_ms: int | None) -> bool:
    """按下单时间筛：start ≤ orderTime（≤ end）。没有 orderTime 的行（个别退款行）保留，免得漏掉。"""
    t = (item.get("orderBase") or {}).get("orderTime")
    if not isinstance(t, (int, float)):
        return True
    return t >= start_ms and (end_ms is None or t <= end_ms)


def _fen_to_yuan(v: Any) -> float | None:
    return round(v / 100, 2) if isinstance(v, (int, float)) else None


def _ms_to_text(v: Any) -> str | None:
    if not isinstance(v, (int, float)):
        return None
    return datetime.fromtimestamp(v / 1000, BEIJING).strftime("%Y-%m-%d %H:%M:%S")


def order_brief(kind: str, ob: dict, detail: dict | None) -> dict:
    """触发接口返回用的订单明细：桌号、时间、状态、金额（元）、菜品、支付方式。
    服务器上的计时接口不鉴权，所以不带会员、挂账人、收银员等人员信息。"""
    det = detail or {}
    base = det.get("orderBase") or ob or {}
    items = [{
        "name": it.get("name") or it.get("spuName"),
        "specs": it.get("specs") or None,
        "count": it.get("count"),
        "price": _fen_to_yuan(it.get("price")),
        "total": _fen_to_yuan(it.get("totalPrice")),
        "present": it.get("present"),
        "retreat": it.get("retreat"),
        "comment": it.get("comment") or None,
    } for it in det.get("itemList") or []]
    payments = [{"type": p.get("payTypeName"), "amount": _fen_to_yuan(p.get("payed"))}
                for p in det.get("payList") or []]
    return {
        "kind": kind,
        "order_no": str(base.get("orderNo") or ""),
        "table": base.get("tableName"),
        "area": base.get("areaName"),
        "status": base.get("status"),
        "status_name": base.get("statusName"),
        "order_time": _ms_to_text(base.get("orderTime")),
        "checkout_time": _ms_to_text(base.get("checkoutTime")),
        "customer_count": base.get("customerCount"),
        "amount": _fen_to_yuan(base.get("amount")),
        "receivable": _fen_to_yuan(base.get("receivable")),
        "payed": _fen_to_yuan(base.get("payed")),
        "discount": _fen_to_yuan(base.get("discount")),
        "comment": base.get("comment") or None,
        "items": items,
        "payments": payments,
        "has_detail": bool(det),
    }


def query_time_type(c: Captured) -> str | None:
    """列表请求按哪种时间查：1 下单时间、4 营业日期……（退款单列表包在 reqJson 里）。"""
    try:
        post = json.loads(c.post_data or "{}")
        if isinstance(post.get("reqJson"), str):
            post = json.loads(post["reqJson"])
        v = post.get("queryTimeType")
        return str(v) if v is not None else None
    except (ValueError, TypeError):
        return None


def request_start_ms(c: Captured) -> int | None:
    """列表请求里的开始日期：订单列表在顶层，退款单列表包在 reqJson 字符串里。"""
    try:
        post = json.loads(c.post_data or "{}")
        if isinstance(post.get("reqJson"), str):
            post = json.loads(post["reqJson"])
        v = post.get("startDate") or post.get("beginTime")
        return int(v) if v is not None else None
    except (ValueError, TypeError):
        return None


def request_end_ms(c: Captured) -> int | None:
    try:
        post = json.loads(c.post_data or "{}")
        if isinstance(post.get("reqJson"), str):
            post = json.loads(post["reqJson"])
        v = post.get("endDate") or post.get("endTime")
        return int(v) if v is not None else None
    except (ValueError, TypeError):
        return None


def all_orders_ok(kind: str, c: Captured) -> bool:
    """确认请求查的是「全部订单」：店内不带 statusList；外卖 tabType=1。"""
    try:
        post = json.loads(c.post_data or "{}")
    except ValueError:
        return False
    if kind == "店内":
        return not post.get("statusList")
    return str(post.get("tabType")) == "1"


def is_refund_row(ob: dict) -> bool:
    """「全部订单」列表里单独出现的退款单行（单号 88 开头、状态 30「退款完成」、金额为负）。
    它没有订单详情（打开会提示「查询结果为空」），要按退款单详情去取。"""
    amount = ob.get("amount")
    return ob.get("status") == 30 or (isinstance(amount, (int, float)) and amount < 0)


def fingerprint(ob: dict) -> str:
    """订单有变化（状态、金额、实收、桌号、备注、退款等）才重新打开详情。"""
    return "|".join(str(ob.get(k)) for k in (
        "status", "amount", "receivable", "payed", "income", "discount",
        "refundStatus", "isPartRefund", "partRefundCnt", "tableName", "comment", "checkoutTime", "customerCount",
    ))


def kind_from_detail(detail: dict) -> str:
    ob = detail.get("orderBase") or {}
    if ob.get("typeName") == "外卖" or detail.get("wm"):
        return "外卖" if any(s in (ob.get("sourceName") or "") for s in PLATFORM_SOURCES) else "外卖自营"
    return "店内"


def summary_row(kind: str, ob: dict, detail: dict | None, refunds: list[dict], saved: dict | None = None) -> list[str]:
    items = (detail or {}).get("itemList") or []
    dishes = "；".join(
        f"{i.get('name')}{'(' + i['specs'] + ')' if i.get('specs') else ''}×{i.get('count')}" for i in items)
    refund_fen = 0
    refund_dishes = []
    for r in refunds:
        amount = (r.get("refundOrderBase") or {}).get("refundedAmount")
        if isinstance(amount, (int, float)):
            refund_fen += amount
        for it in r.get("refundItemList") or []:
            refund_dishes.append(f"{it.get('spuName') or it.get('name')}×{it.get('count')}")
    ordered = ob.get("orderTime")
    order_time = (datetime.fromtimestamp(ordered / 1000, BEIJING).strftime("%Y-%m-%d %H:%M:%S")
                  if isinstance(ordered, (int, float)) and ordered > 0 else "")
    saved = saved or {}
    last = (saved.get("changes") or [None])[-1]
    return [
        ob.get("businessTime") or "", kind, ob.get("sourceName") or "", str(ob.get("orderNo") or ""),
        order_time, ob.get("statusName") or "", _yuan(ob.get("amount")), _yuan(ob.get("payed")),
        _yuan(ob.get("income")), str(len(items)), dishes,
        _yuan(refund_fen) if refunds else "", "；".join(refund_dishes),
        str(saved.get("version") or ""), f"{last['at']} {'；'.join(last['items'])}" if last else "",
        "" if detail is not None else ("退款单（明细见原订单）" if is_refund_row(ob) and refunds else "详情未取到"),
    ]


async def click_text(session: BrowserSession, text: str) -> bool:
    """页面上（含 iframe）显示这段文字的可见元素，完全匹配，点第一个。"""
    for frame in session.page.frames:
        loc = frame.get_by_text(text, exact=True)
        for i in range(await loc.count()):
            if await loc.nth(i).is_visible():
                await loc.nth(i).click(timeout=10_000)
                return True
    return False


async def click_css(session: BrowserSession, selector: str, wait_ms: int = 5000) -> bool:
    """在页面（含 iframe）里找到可见的元素并点击；弹层有动画，最多等 wait_ms。"""
    deadline = time.monotonic() + wait_ms / 1000
    while True:
        for frame in session.page.frames:
            loc = frame.locator(selector)
            for i in range(await loc.count()):
                if await loc.nth(i).is_visible():
                    await loc.nth(i).click(timeout=10_000)
                    return True
        if time.monotonic() >= deadline:
            return False
        await asyncio.sleep(0.3)


async def click_next_page(session: BrowserSession, list_api: str, match=None) -> Captured | None:
    """分页组件：报表页和菜品库都是 saas-pagination。"""
    for frame in session.page.frames:
        nxt = frame.locator(NEXT_PAGE)
        if await nxt.count() == 0:
            continue
        try:
            return await session.capture_during(lambda: nxt.first.click(), list_api, 30, match)
        except (TimeoutError, PlaywrightError):
            return None
    return None


class OrderCollector:
    def __init__(self, session: BrowserSession):
        self.session = session
        self.config = session.config
        self.out = session.config.out
        self.state_path = self.out / "state.json"
        # 订单号 → 指纹，用来跳过没变化的详情
        self.state: dict[str, str] = read_json(self.state_path, {})
        # 已经复查过「前一晚」的窗口（按窗口开始时刻记），每个窗口只复查一次，重启后也不重复
        self.night_recheck_path = self.out / "night_recheck.json"
        # 常驻时跨轮保留；单次运行（once）每次都会全量刷新
        self.last_full_refresh: float | None = None
        self.backfill_pending = 0  # 停机补抓已去掉，恒为 0；保留字段给心跳、触发状态用
        self._failures = 0  # 详情、退款单打开失败的次数
        # 首轮从历史快照重建，此后跟随本进程保存的订单更新。
        self._unfinished_instore: dict[str, Path] | None = None

    async def run_once(self, today_only: bool = False, force: bool = False,
                       instore_only: bool = False, now: datetime | None = None,
                       full_day: bool = False) -> RoundResult:
        """today_only：触发轮次不复查前一晚，也不做定时全量刷新；已跟踪的未完结单照常复查。
        instore_only：只抓店内订单列表和详情，跳过外卖平台、外卖自营和退款单列表（触发那一轮用）。"""
        self.session.listeners.append(self._save_dictionaries)
        try:
            return await self._run_once(today_only=today_only, force_override=force, instore_only=instore_only,
                                        now=now, full_day=full_day)
        finally:
            self.session.listeners.remove(self._save_dictionaries)

    def _due(self, last: float | None, minutes: int) -> bool:
        return last is None or time.monotonic() - last >= minutes * 60

    async def _run_once(self, today_only: bool = False, force_override: bool = False,
                        instore_only: bool = False, now: datetime | None = None,
                        full_day: bool = False) -> RoundResult:
        result = RoundResult()
        if self._unfinished_instore is None:
            self._unfinished_instore = {}
            for file in sorted((self.out / "orders").glob(f"*/{INSTORE_KIND}_*.json")):
                doc = self._read_order_archive(file)
                if doc is not None and doc.get("kind") == INSTORE_KIND:
                    self._track_unfinished(file, file.stem.split("_", 1)[1], doc)
        now = now or datetime.now()
        start = self.config.window_start(now)
        force = force_override or (not today_only
                                   and self._due(self.last_full_refresh, self.config.full_refresh_minutes))

        # 1. 每天进入抓取时段后的第一轮（定时轮次）：前一晚完整复查一遍、详情全部重抓
        if not today_only and self._night_recheck_due(start):
            prev_start = start - timedelta(days=1)
            prev_end = self.config.window_end_for(prev_start)
            log.info("复查前一晚（%s～%s）下的单，详情全部重抓……",
                     prev_start.strftime("%m-%d %H:%M"), prev_end.strftime("%m-%d %H:%M"))
            await self._check_window(prev_start, prev_end, True, result, now=now)
            self._mark_night_rechecked(start)

        # 2. 当前窗口：full_day=True 时从最近一个 04:00 起算；否则按营业时段 14:00 起算
        if full_day:
            window_begin = off_hours_start(now)
            await self._check_window(window_begin, None, force, result, instore_only=instore_only, now=now,
                                     collect_details=today_only)
        else:
            if force:
                log.info("本轮不看指纹，重抓窗口（%s 起）内所有订单的详情。", start.strftime("%m-%d %H:%M"))
            await self._check_window(start, None, force, result, instore_only=instore_only, now=now,
                                     collect_details=today_only)

        await self._poll_unfinished_instore(result)
        if force and not today_only:
            self.last_full_refresh = time.monotonic()
        result.backfill_pending = self.backfill_pending = 0
        return result

    @staticmethod
    def _read_order_archive(file: Path) -> dict | None:
        try:
            doc = read_json(file)
        except (OSError, ValueError) as exc:
            log.warning("读取订单快照 %s 失败：%s", file.name, exc)
            return None
        return doc if isinstance(doc, dict) else None

    def _track_unfinished(self, file: Path, order_no: str, doc: dict) -> None:
        index = self._unfinished_instore
        if index is None:
            return
        status = _status(_saved_order_base(doc))
        if status in INSTORE_TERMINAL_STATUSES:
            index.pop(order_no, None)
        elif status is not None:
            index[order_no] = file

    async def _poll_unfinished_instore(self, result: RoundResult) -> None:
        if self._unfinished_instore is None:
            return
        for order_no, file in list(self._unfinished_instore.items()):
            if order_no in result.checked_instore:
                continue
            if not file.exists():
                # 文件可能被移动到了另一个营业日。
                moved = self._find_order_file(order_no)
                if moved is None:
                    self._unfinished_instore.pop(order_no, None)
                    continue
                file = self._unfinished_instore[order_no] = moved
            saved = self._read_order_archive(file)
            if saved is None:
                result.unfinished_failed += 1
                continue
            if saved.get("kind") != INSTORE_KIND:
                self._unfinished_instore.pop(order_no, None)
                continue
            base = _saved_order_base(saved)
            if _status(base) in INSTORE_TERMINAL_STATUSES:
                self._unfinished_instore.pop(order_no, None)
                continue
            order_id = base.get("id")
            if not order_id:
                result.unfinished_failed += 1
                log.warning("未完结订单 %s 缺少美团详情 ID，无法复查", order_no)
                continue
            result.unfinished_checked += 1
            await self._process_order(INSTORE_KIND, str(order_id), order_no, file.parent.name,
                                      None, True, result, follow_unfinished=True)

    async def _check_window(self, start: datetime, end: datetime | None, force: bool, result: RoundResult,
                            instore_only: bool = False, now: datetime | None = None,
                            collect_details: bool = False) -> None:
        """查 start（营业开始，如 15:00）开始的那个营业时段的单，下单时间从 orders_from(start)（14:00）起，
        到 end（为空即到现在）：
        订单列表（按日期范围，一次查完跨的几天）→ 按 orderTime 筛到窗口里 → 需要的详情 → 各天退款单列表 → 汇总表。
        instore_only 时只查店内列表和详情：不查外卖、退款单，也不写汇总表（缺外卖行）。"""
        now = now or datetime.now()
        last_day = (end or now).date()
        days = [start.date() + timedelta(days=i) for i in range((last_day - start.date()).days + 1)]
        placed_from = orders_from(start)
        start_ms = window_ms(placed_from)
        end_ms = window_ms(end) if end is not None else None

        orders: list[tuple[str, dict]] = []
        pages = [p for p in LIST_PAGES if p[0] == INSTORE_KIND] if instore_only else LIST_PAGES
        for kind, page_url, list_api in pages:
            items, _ = await self._fetch_list(kind, page_url, list_api, days[0], result.warnings, end_day=days[-1])
            kept = [i for i in items if in_window(i, start_ms, end_ms)]
            if len(kept) != len(items):
                log.info("%s：列表 %d 单，其中 %d 单不在下单时间窗口（%s 起）内，跳过", kind, len(items),
                         len(items) - len(kept), placed_from.strftime("%m-%d %H:%M"))
            orders += [(kind, i) for i in kept]
        result.orders += len(orders)

        rows: list[list[str]] = []
        business_days: set[str] = {d.isoformat() for d in days}
        for kind, item in orders:
            ob = item.get("orderBase") or {}
            order_id, order_no = ob.get("id"), ob.get("orderNo")
            if not order_id or not order_no:
                log.info("%s 列表里有一张单缺少 id 或订单号，已跳过", kind)
                continue
            business_date = self._business_date(ob, days[0])
            business_days.add(business_date)
            saved = await self._process_order(kind, str(order_id), str(order_no), business_date, item, force, result)
            rows.append(summary_row(kind, ob, (saved or {}).get("detail"), (saved or {}).get("refunds") or [], saved))
            if collect_details:
                result.order_details.append(order_brief(kind, ob, (saved or {}).get("detail")))
        for d in sorted(business_days):
            if d not in result.days:
                result.days.append(d)
        result.days.sort()

        if instore_only:
            # 退款单和汇总表留给定时那一轮（营业时段每分钟一次）
            write_json(self.state_path, self.state)
            return

        # 退款单列表：接住订单字段不变的退款（店内部分退款），以及过了零点、次日上午才发生的退款
        for day in days:
            refunds, _ = await self._fetch_refund_list(day, result.warnings)
            for refund in refunds:
                result.refunds_seen += 1
                await self._process_refund(refund, result)

        write_json(self.state_path, self.state)
        write_csv(self.out / f"summary_{start.date().isoformat()}.csv", SUMMARY_HEADER, rows)

    def _business_date(self, ob: dict, default_day: date) -> str:
        """营业日期：美团给了就用；未结账的单还没有，就按营业时段归日：14:00 起下的归当天，
        过了零点（到第二天 14:00 前）归前一天。结账后美团给的营业日期如果不同，_process_order 会把文件搬过去。
        （按桌查未结账只看今天、昨天两个目录，14:30 开台的单不能归到前一天，否则过了零点就查不到。）"""
        bt = ob.get("businessTime")
        if bt:
            return str(bt).replace("/", "-")
        t = ob.get("orderTime")
        if isinstance(t, (int, float)):
            placed = datetime.fromtimestamp(t / 1000, BEIJING).replace(tzinfo=None)
            start = self.config.window_start(placed)
            upcoming = start + timedelta(days=1)  # 下一个营业时段：它的 14:00～15:00 也算它的
            return (upcoming if placed >= orders_from(upcoming) else start).date().isoformat()
        return default_day.isoformat()

    # ---------- 前一晚复查 ----------

    def _night_recheck_due(self, window_start: datetime) -> bool:
        done = (read_json(self.night_recheck_path, {}) or {}).get("window_start")
        return done != window_start.strftime("%Y-%m-%d %H:%M")

    def _mark_night_rechecked(self, window_start: datetime) -> None:
        write_json(self.night_recheck_path, {"window_start": window_start.strftime("%Y-%m-%d %H:%M"), "at": _now()})

    # ---------- 单张订单 ----------

    def _order_file(self, business_date: str, kind: str, order_no: str) -> Path:
        return self.out / "orders" / business_date / f"{kind}_{order_no}.json"

    def _find_order_file(self, order_no: str) -> Path | None:
        found = sorted((self.out / "orders").glob(f"*/*_{order_no}.json"))
        return found[-1] if found else None

    def _needs_fetch(self, kind: str, order_no: str, business_date: str, item: dict, force: bool) -> bool:
        ob = item.get("orderBase") or {}
        if force or ob.get("status") == 200 or not self._order_file(business_date, kind, order_no).exists():
            return True
        return self.state.get(order_no) != fingerprint(ob)

    async def _process_order(self, kind: str, order_id: str, order_no: str, business_date: str,
                             item: dict | None, force: bool, result: RoundResult, *,
                             follow_unfinished: bool = False) -> dict | None:
        if kind == INSTORE_KIND:
            result.checked_instore.add(order_no)
        file = self._order_file(business_date, kind, order_no)
        old = read_json(file)
        moved_from: Path | None = None
        if old is None:
            # 同一单以前按别的营业日存过（未结账时先按营业时段归日，结账后美团给的营业日期不同）：接着它的版本记
            other = self._find_order_file(order_no)
            if other is not None and other != file:
                old, moved_from = read_json(other), other
        ob = (item.get("orderBase") or {}) if item else {}
        fp = fingerprint(ob) if item else None
        status = _status(ob)
        is_unfinished = status == 200
        if kind == INSTORE_KIND:
            old_status = _status(_saved_order_base(old)) if old is not None else None
            is_unfinished = any(value is not None and value not in INSTORE_TERMINAL_STATUSES
                                for value in (status, old_status))
        if (not force and not is_unfinished and moved_from is None and old is not None and fp is not None
                and self.state.get(order_no) == fp):
            result.details_skipped += 1
            return old

        if item is not None and is_refund_row(item.get("orderBase") or {}):
            refund = await self._fetch_refund(order_id, result.warnings)
            if refund is None:
                return old
            result.details_fetched += 1
            saved = self._save(file, kind, order_no, business_date, item, None, [refund], old, result)
            if fp is not None:
                self.state[order_no] = fp
            self._drop_moved(moved_from, file, order_no)
            return saved

        warnings = [] if follow_unfinished else result.warnings
        requested_at = _now()
        detail = await self._fetch_detail(order_id, warnings)
        if follow_unfinished:
            base = (detail or {}).get("orderBase") or {}
            if str(base.get("orderNo") or "") != order_no or _status(base) is None:
                result.unfinished_failed += 1
                log.warning("未完结订单 %s 复查失败，保留上次状态：%s", order_no,
                            "；".join(warnings) or "美团详情缺少订单号或状态")
                return old
            if base.get("businessTime"):
                try:
                    recorded_day = date.fromisoformat(str(base["businessTime"]).replace("/", "-")).isoformat()
                except ValueError:
                    log.warning("未完结订单 %s 的美团营业日格式不正确，沿用已保存日期", order_no)
                else:
                    if business_date != recorded_day:
                        moved_from, business_date = file, recorded_day
                        file = self._order_file(business_date, kind, order_no)
            if business_date not in result.days:
                result.days.append(business_date)
                result.days.sort()
        if detail is None:
            return old  # 这次没取到就保留上次的
        refunds = []
        # 有退款单的，再打开退款单详情：退了哪道菜、几份、退款方式都在那里。
        for vo in detail.get("refundOrderDetailVOs") or []:
            refund_id = (vo.get("refundOrderBase") or {}).get("refundId")
            if refund_id:
                refund = await self._fetch_refund(str(refund_id), result.warnings)
                if refund is not None:
                    refunds.append(refund)
        result.details_fetched += 1
        saved = self._save(file, kind, order_no, business_date,
                           item if item is not None else (old or {}).get("list"), detail, refunds, old, result,
                           requested_at=requested_at)
        if fp is not None:
            self.state[order_no] = fp
        self._drop_moved(moved_from, file, order_no)
        await asyncio.sleep(1.5)  # 低频：逐张打开详情时稍作间隔
        return saved

    def _drop_moved(self, moved_from: Path | None, file: Path, order_no: str) -> None:
        """订单已按新的营业日存好，删掉旧目录里那份，免得留下一份永远「未结账」的旧档。"""
        if moved_from is None or moved_from == file:
            return
        try:
            moved_from.unlink()
            log.info("订单 %s 的营业日从 %s 变成 %s，文件已移到新目录。", order_no, moved_from.parent.name, file.parent.name)
        except FileNotFoundError:
            pass

    def _save(self, file: Path, kind: str, order_no: str, business_date: str, item: dict | None,
              detail: dict | None, refunds: list[dict], old: dict | None, result: RoundResult,
              requested_at: str | None = None) -> dict:
        norm = changes.normalize(detail, refunds)
        new_digest = changes.digest(norm)
        new_full_digest = changes.full_digest(detail, refunds)
        now = _now()
        doc = {
            "kind": kind, "list": item, "detail": detail, "refunds": refunds,
            "firstCapturedAt": now, "capturedAt": now,
            # 开始向美团要这张单的时间：内容至少新到这一刻，收款页刷新单桌时据此判断
            "requestedAt": requested_at or now, "version": 1, "changed": False, "changes": [],
            "digest": new_digest, "fullDigest": new_full_digest,
        }
        if old is not None:
            if isinstance(old.get("sync"), dict):
                doc["sync"] = old["sync"]
            old_norm = changes.normalize(old.get("detail"), old.get("refunds") or [])
            old_digest = old.get("digest") or changes.digest(old_norm)
            old_full_digest = old.get("fullDigest")
            old_payload = changes.canonical_payload(old.get("detail"), old.get("refunds") or [])
            new_payload = changes.canonical_payload(detail, refunds)
            full_changed = (new_full_digest != old_full_digest) if old_full_digest else bool(changes.full_diff(old_payload, new_payload))
            doc["firstCapturedAt"] = old.get("firstCapturedAt") or old.get("capturedAt") or now
            doc["version"] = old.get("version") or 1
            doc["changes"] = old.get("changes") or []
            doc["changed"] = bool(doc["changes"])
            if new_digest != old_digest or full_changed:
                described = changes.describe(old_norm, norm)
                diff = changes.full_diff(old_payload, new_payload)
                doc["version"] += 1
                doc["changed"] = True
                doc["changes"] = doc["changes"] + [{
                    "at": now, "version": doc["version"], "items": described, "diff": diff,
                }]
                # 旧版本留底
                history = file.parent / "history" / f"{file.stem}_v{doc['version'] - 1}.json"
                write_json(history, old)
                self._log_change(now, business_date, kind, order_no, doc["version"], described)
                self._log_field_changes(now, business_date, kind, order_no, doc["version"], described, diff)
                result.changed += 1
                log.info("订单 %s 有变化（第 %d 版）：%s", order_no, doc["version"], "；".join(described))
        write_json(file, doc)
        if kind == INSTORE_KIND:
            self._track_unfinished(file, order_no, doc)
        return doc

    def _log_field_changes(self, at: str, business_date: str, kind: str, order_no: str, version: int,
                           items: list[str], diff: list[dict]) -> None:
        path = self.out / f"field_changes_{at[:10]}.jsonl"
        path.parent.mkdir(parents=True, exist_ok=True)
        summary = "；".join(items)
        entries = diff if diff else [{"path": "_summary", "old": None, "new": summary}]
        lines = [
            json.dumps({
                "at": at,
                "business_date": business_date,
                "kind": kind,
                "order_no": order_no,
                "version": version,
                "path": d.get("path", ""),
                "old": d.get("old"),
                "new": d.get("new"),
                "summary": summary,
            }, ensure_ascii=False)
            for d in entries
        ]
        with path.open("a", encoding="utf-8") as f:
            for line in lines:
                f.write(line + "\n")

    def _log_change(self, at: str, business_date: str, kind: str, order_no: str, version: int,
                    items: list[str]) -> None:
        path = self.out / f"changes_{at[:10]}.csv"
        existing: list[list[str]] = []
        if path.exists():
            import csv
            with path.open(encoding="utf-8-sig", newline="") as f:
                existing = list(csv.reader(f))[1:]
        write_csv(path, CHANGES_HEADER, existing + [[at, business_date, kind, order_no, str(version), "；".join(items)]])

    async def _process_refund(self, refund: dict, result: RoundResult) -> None:
        refund_id = str(refund.get("refundOrderId") or "")
        order_id = str(refund.get("originalOrderId") or "")
        order_no = str(refund.get("originOrderNo") or "")
        if not refund_id or not order_id or not order_no:
            return
        file = self._find_order_file(order_no)
        saved = read_json(file) if file else None
        if saved is not None:
            known = {str((r.get("refundOrderBase") or {}).get("refundId")) for r in saved.get("refunds") or []}
            if refund_id in known:
                return
            kind = saved.get("kind") or file.stem.split("_", 1)[0]
            business_date = file.parent.name
            log.info("退款单 %s 对应的订单 %s 还没有这笔退款，重新抓取。", refund_id, order_no)
            await self._process_order(kind, order_id, order_no, business_date, None, True, result)
            return
        # 本地没有这张单（例如更早的订单今天才退款）：直接按详情保存
        detail = await self._fetch_detail(order_id, result.warnings)
        if detail is None:
            return
        ob = detail.get("orderBase") or {}
        kind = kind_from_detail(detail)
        business_date = (ob.get("businessTime") or "").replace("/", "-") or date.today().isoformat()
        log.info("退款单 %s 对应的订单 %s（%s）本地没有，补抓。", refund_id, order_no, business_date)
        refunds = []
        for vo in detail.get("refundOrderDetailVOs") or []:
            rid = (vo.get("refundOrderBase") or {}).get("refundId")
            if rid:
                r = await self._fetch_refund(str(rid), result.warnings)
                if r is not None:
                    refunds.append(r)
        result.details_fetched += 1
        self._save(self._order_file(business_date, kind, order_no), kind, order_no, business_date,
                   None, detail, refunds, None, result)

    # ---------- 页面操作 ----------

    async def _goto(self, url: str) -> None:
        await self.session.page.goto(url, wait_until="domcontentloaded", timeout=60_000)

    async def _date_inputs(self) -> list[str]:
        values: list[str] = []
        for frame in self.session.page.frames:
            try:
                values += await frame.eval_on_selector_all(DATE_PICKER, "els => els.map(e => e.value)")
            except PlaywrightError:
                pass
        return values

    async def _visible(self, selector: str):
        for frame in self.session.page.frames:
            loc = frame.locator(selector)
            for i in range(await loc.count()):
                if await loc.nth(i).is_visible():
                    return loc.nth(i)
        return None

    async def _pick_date(self, index: int, day: date) -> bool:
        """点开第 index 个日期框（0 开始、1 结束），在日历里翻到那个月，点那一天。出任何问题都返回 False。"""
        try:
            return await self._pick_date_once(index, day)
        except (PlaywrightError, TimeoutError) as e:
            log.info("选日期 %s 出错：%s", day.isoformat(), str(e).splitlines()[0])
            try:
                await self.session.page.keyboard.press("Escape")  # 关掉可能还开着的弹层
            except PlaywrightError:
                pass
            return False

    async def _pick_date_once(self, index: int, day: date) -> bool:
        pickers = []
        for frame in self.session.page.frames:
            loc = frame.locator(DATE_PICKER)
            for i in range(await loc.count()):
                if await loc.nth(i).is_visible():
                    pickers.append(loc.nth(i))
        if len(pickers) <= index:
            return False
        await asyncio.sleep(0.4)
        already_open = await self._visible(CALENDAR_POPUP)
        if index == 1 and already_open is not None:
            # 选完开始日期后，页面会自动弹出结束日期的日历；这时再点结束框反而会把它关掉
            pass
        else:
            if already_open is not None:
                await self.session.page.keyboard.press("Escape")  # 关掉残留的弹层再开
                await asyncio.sleep(0.4)
            await pickers[index].click(timeout=10_000)
        await asyncio.sleep(0.6)  # 弹层有展开动画，动画中点格子会「不稳定」甚至被重新渲染
        title = f"{day.year}年{day.month}月{day.day}日"
        for _ in range(60):
            popup = await self._visible(CALENDAR_POPUP)  # 每次重新找：弹层可能被重新渲染
            if popup is None:
                await asyncio.sleep(0.25)
                continue
            cell = popup.locator(f"td[title='{title}']")
            if await cell.count():
                if "disabled" in (await cell.first.get_attribute("class") or ""):
                    return False
                await cell.first.click(timeout=5_000)
                break
            m = re.search(r"(\d+)年(\d+)月", await popup.locator(".ant-calendar-ym-select").first.inner_text())
            if not m:
                return False
            current = (int(m.group(1)), int(m.group(2)))
            button = ".ant-calendar-prev-month-btn" if (day.year, day.month) < current else ".ant-calendar-next-month-btn"
            await popup.locator(button).first.click(timeout=5_000)
            await asyncio.sleep(0.3)
        else:
            return False
        shown = day.strftime("%Y/%m/%d")
        for _ in range(20):  # 点完后日期框是异步更新的
            if await pickers[index].input_value() == shown:
                return True
            await asyncio.sleep(0.25)
        return False

    async def _pick_start_time(self, start_time: tuple[int, int]) -> bool:
        """把开始时间框设成 start_time：点开第一个时间框，在「时」「分」两列里点那个数。
        弹层不在这里收起（见 TIME_PICKER 上的说明），接着选日期时点日期框会把它收起。
        时间框显示对了返回 True，出任何问题都返回 False。"""
        hour, minute = start_time
        shown = f"{hour:02d}:{minute:02d}"
        try:
            box = await self._visible(TIME_PICKER)
            if box is None:
                return False
            if await box.input_value() == shown:
                return True
            await box.click(timeout=10_000)
            await asyncio.sleep(0.6)  # 弹层有展开动画
            panel = None
            for _ in range(20):
                panel = await self._visible(TIME_PANEL)
                if panel is not None:
                    break
                await asyncio.sleep(0.25)
            if panel is None:
                return False
            columns = panel.locator(TIME_COLUMN)
            if await columns.count() < 2:
                return False
            for col, value in ((0, hour), (1, minute)):
                await columns.nth(col).locator("li", has_text=re.compile(rf"^{value:02d}$")).first.click(timeout=5_000)
                await asyncio.sleep(0.3)
            return await box.input_value() == shown
        except (PlaywrightError, TimeoutError) as e:
            log.info("设开始时间 %s 出错：%s", shown, str(e).splitlines()[0] if str(e) else "超时")
            return False

    async def _start_time_kept(self, start_time: tuple[int, int]) -> bool:
        """选完日期后：开始时间框还是 start_time，时间弹层也已收起（开着时点「查询」不发请求）。"""
        try:
            box = await self._visible(TIME_PICKER)
            return (box is not None and await box.input_value() == f"{start_time[0]:02d}:{start_time[1]:02d}"
                    and await self._visible(TIME_PANEL) is None)
        except PlaywrightError:
            return False

    async def _switch_to_day(self, api: str, day: date, label: str, warnings: list[str],
                             extra_match=None) -> Captured | None:
        """把开始、结束日期都设成 day。"""
        return await self._switch_to_range(api, day, day, label, warnings, extra_match)

    async def _switch_to_range(self, api: str, start_day: date, end_day: date, label: str, warnings: list[str],
                               extra_match=None, start_time: tuple[int, int] | None = None) -> Captured | None:
        """开始日期设成 start_day、结束日期设成 end_day（给了 start_time 再把开始时间框设成那个时刻），
        等日期框真的变了再点查询，等待开始、结束时刻都对的那次列表请求。"""
        want_start = range_start_ms(start_day, start_time)
        want_end = day_start_ms(end_day) + 86_400_000 - 1

        async def query():
            if not await click_text(self.session, "查询"):
                raise TimeoutError()

        def match(c: Captured) -> bool:
            return (request_start_ms(c) == want_start and request_end_ms(c) == want_end
                    and (extra_match is None or extra_match(c)))

        span = start_day.isoformat() if start_day == end_day else f"{start_day.isoformat()}～{end_day.isoformat()}"
        if start_time is not None:
            span = f"{start_day.isoformat()} {start_time[0]:02d}:{start_time[1]:02d}～{end_day.isoformat()}"
        for attempt in (1, 2):
            # 先设时间：时间弹层要靠接下来点日期框才收起
            if start_time is not None and not await self._pick_start_time(start_time):
                log.info("%s：第 %d 次没能把开始时间设成 %02d:%02d", label, attempt, *start_time)
                continue
            if not await self._pick_date(0, start_day) or not await self._pick_date(1, end_day):
                log.info("%s：第 %d 次没能在日历里选中 %s", label, attempt, span)
                continue
            if start_time is not None and not await self._start_time_kept(start_time):
                log.info("%s：第 %d 次选完日期后开始时间不是 %02d:%02d 或时间弹层没收起", label, attempt, *start_time)
                continue
            await asyncio.sleep(1)  # 日期框显示变了之后，页面内部状态还要一会儿才跟上
            try:
                return await self.session.capture_during(query, api, 15 if attempt == 1 else 30, match)
            except (TimeoutError, PlaywrightError):
                log.info("%s：第 %d 次查询没等到这一天的数据，%s", label, attempt, "重试" if attempt == 1 else "放弃")
        warnings.append(f"{label}：没能切到 {span} 的列表")
        return None

    async def _select_order_time(self) -> bool:
        """把查询时间类型切到「下单时间」，切成功（按钮变成选中）返回 True；页面上没有这组按钮返回 False。"""
        for frame in self.session.page.frames:
            loc = frame.locator("button.ant-btn", has_text=ORDER_TIME_BUTTON)
            for i in range(await loc.count()):
                button = loc.nth(i)
                if not await button.is_visible():
                    continue
                if "isSelected" not in (await button.get_attribute("class") or ""):
                    await button.click(timeout=10_000)
                    for _ in range(12):
                        if "isSelected" in (await button.get_attribute("class") or ""):
                            break
                        await asyncio.sleep(0.25)
                return "isSelected" in (await button.get_attribute("class") or "")
        return False

    async def _fetch_list(self, kind: str, page_url: str, list_api: str, day: date,
                          warnings: list[str], end_day: date | None = None) -> tuple[list[dict], bool]:
        """查 day～end_day（不给 end_day 就是 day 一天）的列表。页面打开默认是今天，只查今天时不用选日期。"""
        end_day = end_day or day
        label = f"{kind}（{day.isoformat()}）" if end_day == day else f"{kind}（{day.isoformat()}～{end_day.isoformat()}）"
        result: list[dict] = []
        ok = True
        try:
            await self.session.page.goto("about:blank")
            page = await self.session.capture_during(lambda: self._goto(page_url), list_api, 60)
        except (TimeoutError, PlaywrightError) as e:
            if self.session.on_login_page:
                raise NeedLogin()
            warnings.append(f"{label}：打开列表页没等到列表数据（{list_api}）：{str(e).splitlines()[0] if str(e) else '超时'}")
            return result, False

        # 店内列表先切到「下单时间」：默认按营业日期查，未结账的单（还没有营业日期）在「全部订单」里也查不出来。
        by_order_time = False
        if kind == INSTORE_KIND:
            try:
                by_order_time = await self._select_order_time()
            except PlaywrightError:
                by_order_time = False
            if not by_order_time:
                warnings.append(f"{label}：没能切到「{ORDER_TIME_BUTTON}」，未结账的单抓不到")
                ok = False

        def wanted(c: Captured) -> bool:
            return all_orders_ok(kind, c) and (not by_order_time or query_time_type(c) == ORDER_TIME_TYPE)

        # 切到「全部订单」，这样未结账、取消、退单也会出现在列表里。
        async def click_all():
            if not await click_text(self.session, ALL_ORDERS_TAB):
                raise TimeoutError()
        try:
            page = await self.session.capture_during(click_all, list_api, 30, lambda c: all_orders_ok(kind, c))
        except (TimeoutError, PlaywrightError):
            warnings.append(f"{label}：没能切到「{ALL_ORDERS_TAB}」，可能缺未结账、取消、退单的单")
            ok = False

        if (day, end_day) != (date.today(), date.today()):
            start_time = query_start_time(kind, by_order_time, day, date.today())
            switched = await self._switch_to_range(list_api, day, end_day, label, warnings, wanted, start_time)
            if switched is None:
                return result, False
            page = switched
        elif by_order_time and not wanted(page):
            # 点标签发出的请求可能还带着上一次提交的条件，再点一次「查询」让「下单时间」生效
            async def query():
                if not await click_text(self.session, "查询"):
                    raise TimeoutError()
            try:
                page = await self.session.capture_during(query, list_api, 30, wanted)
            except (TimeoutError, PlaywrightError):
                warnings.append(f"{label}：按「{ORDER_TIME_BUTTON}」查询没等到结果，未结账的单可能抓不到")
                ok = False
        if not wanted(page):
            warnings.append(f"{label}：列表请求不是「全部订单" + (f"＋{ORDER_TIME_BUTTON}" if by_order_time else "")
                            + "」，可能缺未结账、取消、退单的单")
            ok = False

        page_no = 1
        while True:
            body = page.body
            if _code(body) not in (0, None):
                warnings.append(f"{label}：列表接口返回 code={_code(body)} {body.get('message') or body.get('msg')}")
                ok = False
                break
            data = (body or {}).get("data") or {}
            result += data.get("orderList") or []
            total_pages = data.get("totalPageCount") or 1
            log.info("%s：第 %d/%d 页，累计 %d 单（共 %s 单）", label, page_no, max(total_pages, 1), len(result),
                     data.get("total"))
            if page_no >= total_pages:
                break
            nxt = await click_next_page(self.session, list_api)
            if nxt is None:
                warnings.append(f"{label}：共 {total_pages} 页，但翻到第 {page_no} 页后没能继续")
                ok = False
                break
            page, page_no = nxt, page_no + 1
        return result, ok

    async def _fetch_refund_list(self, day: date, warnings: list[str]) -> tuple[list[dict], bool]:
        label = f"退款单列表（{day.isoformat()}）"
        try:
            await self.session.page.goto("about:blank")
            page = await self.session.capture_during(lambda: self._goto(REFUND_LIST_PAGE), REFUND_LIST_API, 60)
        except (TimeoutError, PlaywrightError):
            warnings.append(f"{label}：60 秒内没等到数据")
            return [], False
        if day != date.today():
            switched = await self._switch_to_day(REFUND_LIST_API, day, label, warnings)
            if switched is None:
                return [], False
            page = switched
        items: list[dict] = []
        ok = True
        page_no = 1
        while True:
            data = (page.body or {}).get("data")
            if isinstance(data, str):  # 这个接口的 data 是 JSON 字符串
                try:
                    data = json.loads(data)
                except ValueError:
                    warnings.append(f"{label}：返回内容无法解析")
                    ok = False
                    break
            data = data or {}
            items += data.get("items") or []
            total_pages = (data.get("page") or {}).get("totalPageSize") or 1
            if page_no >= total_pages:
                break
            nxt = await click_next_page(self.session, REFUND_LIST_API)
            if nxt is None:
                warnings.append(f"{label}：共 {total_pages} 页，翻到第 {page_no} 页后没能继续")
                ok = False
                break
            page, page_no = nxt, page_no + 1
        log.info("%s：%d 笔", label, len(items))
        return items, ok

    async def _open_and_capture(self, url: str, api: str, label: str, warnings: list[str]) -> dict | None:
        try:
            # 同一个单页应用里只改 # 后面不一定重新请求，先回到空白页再打开。
            await self.session.page.goto("about:blank")
            r = await self.session.capture_during(lambda: self._goto(url), api, 60)
        except TimeoutError:
            warnings.append(f"{label}：60 秒内没等到数据")
            self._failures += 1
            return None
        except PlaywrightError as e:
            warnings.append(f"{label}：打开页面出错：{e}")
            self._failures += 1
            return None
        if _code(r.body) not in (0, None):
            warnings.append(f"{label} 返回 code={_code(r.body)}")
            self._failures += 1
            return None
        return (r.body or {}).get("data")

    async def _fetch_detail(self, order_id: str, warnings: list[str]) -> dict | None:
        return await self._open_and_capture(DETAIL_PAGE + order_id, f"/v1/orders/detail?orderId={order_id}",
                                            f"订单 {order_id} 详情", warnings)

    async def _fetch_refund(self, refund_id: str, warnings: list[str]) -> dict | None:
        data = await self._open_and_capture(REFUND_DETAIL_PAGE + refund_id,
                                            f"/v1/orders/refund/detail-pos?refundId={refund_id}",
                                            f"退款单 {refund_id} 详情", warnings)
        await asyncio.sleep(1.5)
        return data

    def _save_dictionaries(self, c: Captured) -> None:
        """报表页顺带请求的菜品分类、菜品名字典，按天保存一份。"""
        name = ("categories" if "/reports/goods/poi/categories/list" in c.url
                else "dish-names" if "/reports/dict/search-deleted-dish-list" in c.url else None)
        if name:
            write_json(self.out / "dishes" / f"{name}_{datetime.now():%Y-%m-%d}.json", c.body)
