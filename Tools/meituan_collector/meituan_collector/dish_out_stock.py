"""菜品沽清统计（按菜品名称）：每天早上 09:00 抓取前 24 小时（前一天 09:00:00 ～ 当天 08:59:59）的数据并同步入库。

页面：https://pos.meituan.com/web/report/dishOutStock#/rms-report/dishOutStock
注意：新版 DPaas 报表渲染在 0x0 占位的 iframe（page.frames[1]）里，Playwright locator.click() 会因
actionability 检查超时，因此 frame 内所有交互均使用 frame.evaluate(...) 派发事件。
"""

from __future__ import annotations

import asyncio
import json
import re
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable

from playwright.async_api import Error as PlaywrightError, Frame

from . import heartbeat
from .browser import BrowserSession, Captured, NeedLogin
from .config import Config
from .log import log
from .storage import read_json, write_json

BEIJING = timezone(timedelta(hours=8))
PAGE_URL = "https://pos.meituan.com/web/report/dishOutStock#/rms-report/dishOutStock"
QUERY_API = "/bi/runtime/query/graph"
MODEL_NAME = "querySpuNameStockOut"
OP_MODEL_NAME = "queryDishStockOutDetail"
SCHEDULE_HOUR = 9
# 盘点按营业日统计，每天 06:00 起算新的一天（和后端 BizStartHour 一致），实时切片在这一刻切开
BIZ_DAY_HOUR = 6
RETRY_COOLDOWN_SECONDS = 600
REALTIME_ACTIVE_INTERVAL = 300
REALTIME_PAUSE_INTERVAL = 900
REALTIME_RETRY_COOLDOWN = 120


def window_for_date(stat_date: date) -> tuple[datetime, datetime]:
    """返回 stat_date 当天 09:00 对应抓取窗口：(前一天 09:00:00, 当天 08:59:59)（北京时间）。"""
    start = datetime(stat_date.year, stat_date.month, stat_date.day, 9, 0, 0, tzinfo=BEIJING) - timedelta(days=1)
    end = datetime(stat_date.year, stat_date.month, stat_date.day, 8, 59, 59, tzinfo=BEIJING)
    return start, end


def default_stat_date(now: datetime | None = None) -> date:
    """北京时间 09:00 及之后取今天，否则取昨天（最近一个完整 24 小时窗口）。"""
    cur = now.astimezone(BEIJING) if now and now.tzinfo else (now.replace(tzinfo=BEIJING) if now else datetime.now(BEIJING))
    return cur.date() if cur.hour >= SCHEDULE_HOUR else (cur.date() - timedelta(days=1))


def state_file(out_dir: Path) -> Path:
    return out_dir / "dish_out_stock" / "state.json"


def data_file(out_dir: Path, stat_date: date) -> Path:
    return out_dir / "dish_out_stock" / f"{stat_date.isoformat()}.json"


def is_due(out_dir: Path, now: datetime | None = None) -> date | None:
    """若今天 >= 09:00（北京时间）且今天尚未同步成功（且不在失败冷却期），返回今天 date；否则返回 None。"""
    cur = now.astimezone(BEIJING) if now and now.tzinfo else (now.replace(tzinfo=BEIJING) if now else datetime.now(BEIJING))
    if cur.hour < SCHEDULE_HOUR:
        return None
    today_str = cur.date().isoformat()
    st = read_json(state_file(out_dir), default={}) or {}
    if st.get("last_synced_date") == today_str:
        return None
    last_attempt_at = st.get("last_attempt_at")
    last_attempt_date = st.get("last_attempt_date")
    if last_attempt_date == today_str and last_attempt_at and st.get("last_error"):
        try:
            prev = datetime.fromisoformat(last_attempt_at)
            if prev.tzinfo is None:
                prev = prev.replace(tzinfo=BEIJING)
            if (cur - prev).total_seconds() < RETRY_COOLDOWN_SECONDS:
                return None
        except ValueError:
            pass
    return cur.date()


def mark_state(
    out_dir: Path,
    stat_date: date,
    *,
    captured: bool,
    synced: bool,
    error: str | None = None,
    count: int | None = None,
    now: datetime | None = None,
) -> dict[str, Any]:
    cur = now.astimezone(BEIJING) if now and now.tzinfo else (now.replace(tzinfo=BEIJING) if now else datetime.now(BEIJING))
    path = state_file(out_dir)
    st = read_json(path, default={}) or {}
    st["last_attempt_date"] = stat_date.isoformat()
    st["last_attempt_at"] = cur.isoformat(timespec="seconds")
    if captured:
        st["last_captured_date"] = stat_date.isoformat()
        st["last_captured_at"] = cur.isoformat(timespec="seconds")
    if count is not None:
        st["last_count"] = count
    if synced:
        st["last_synced_date"] = stat_date.isoformat()
        st["last_synced_at"] = cur.isoformat(timespec="seconds")
        st["last_error"] = None
    elif error:
        st["last_error"] = str(error)[:500]
    write_json(path, st)
    return st


def matches_query_response(captured: Captured, start_ts: int, end_ts: int, page_no: int) -> bool:
    if QUERY_API not in captured.url or not captured.post_data:
        return False
    try:
        payload = json.loads(captured.post_data)
    except ValueError:
        return False
    if payload.get("modelName") != MODEL_NAME or payload.get("onlyFieldMap"):
        return False
    if int(payload.get("pageNo") or 0) != page_no:
        return False
    for gf in payload.get("globalFilterList") or []:
        if (gf or {}).get("fieldName") != "stockOutTime":
            continue
        raw_val = (gf or {}).get("value")
        try:
            val = json.loads(raw_val) if isinstance(raw_val, str) else (raw_val or {})
        except ValueError:
            return False
        if int(val.get("startDate") or -1) == start_ts and int(val.get("endDate") or -1) == end_ts:
            return True
    return False


def extract_metric_num(val: Any) -> float:
    if isinstance(val, dict):
        num = val.get("targetNum")
        if isinstance(num, (int, float)):
            return float(num)
        s = val.get("targetStr")
        if isinstance(s, str):
            try:
                return float(s.replace(",", ""))
            except ValueError:
                return 0.0
        return 0.0
    if isinstance(val, (int, float)):
        return float(val)
    if isinstance(val, str):
        try:
            return float(val.replace(",", ""))
        except ValueError:
            return 0.0
    return 0.0


def normalize_items(items: list[dict[str, Any]]) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    for it in items or []:
        if not isinstance(it, dict):
            continue
        code = str(it.get("spuId") or "").strip()
        if not code:
            continue
        rows.append({
            "dish_code": code,
            "dish_name": str(it.get("spuName") or "").strip(),
            "dish_tag": str(it.get("channelName") or "").strip(),
            "category_name": (str(it.get("firstCategoryName")).strip() if it.get("firstCategoryName") is not None else None),
            "deduct_qty": round(extract_metric_num(it.get("stockOutDeductCnt")), 3),
            "return_qty": round(extract_metric_num(it.get("stockOutRefundCnt")), 3),
            "out_stock_count": int(round(extract_metric_num(it.get("stockOutCnt")))),
            "raw_json": json.dumps(it, ensure_ascii=False),
        })
    return rows


def sync_dish_out_stock(
    config: Config,
    payload: dict[str, Any],
    request_fn: Callable[..., tuple[int, str]] | None = None,
) -> dict[str, Any]:
    if not config.server_url or not config.server_token:
        return {"skipped": True, "reason": "no_server_token"}
    req = request_fn or heartbeat.request
    status, text = req(config, "POST", "SyncDishOutStock", payload, timeout=30)
    if status != 200:
        raise RuntimeError(f"SyncDishOutStock 返回 HTTP {status}：{text[:300]}")
    resp = json.loads(text)
    if resp.get("code") != 0:
        raise RuntimeError(f"SyncDishOutStock 失败：{resp.get('message') or text[:300]}")
    return resp.get("data") or {}


class DishOutStockCollector:
    def __init__(self, session: BrowserSession):
        self.session = session

    async def _find_dpaas_frame(self) -> Frame:
        page = self.session.page
        for _ in range(25):
            if self.session.on_login_page:
                raise NeedLogin()
            # 若停留在旧版，先点「升级新版」
            try:
                upgraded = await page.evaluate("""() => {
                    const b = Array.from(document.querySelectorAll('button')).find(b => (b.innerText||'').includes('升级新版'));
                    if (b) { b.click(); return true; }
                    return false;
                }""")
                if upgraded:
                    await page.wait_for_timeout(3000)
            except PlaywrightError:
                pass
            for f in page.frames:
                try:
                    ready = await f.evaluate("""() => {
                        const txt = document.body ? document.body.innerText : '';
                        return txt.includes('统计方式') && document.querySelectorAll('.saas-select-selector').length > 0;
                    }""")
                    if ready:
                        return f
                except PlaywrightError:
                    pass
            await page.wait_for_timeout(1000)
        raise TimeoutError("菜品沽清统计页面加载超时，未找到报表区域")

    async def _ensure_dish_name_mode(self, frame: Frame) -> None:
        current = await frame.evaluate("""() => {
            const sels = Array.from(document.querySelectorAll('.saas-select-selector'));
            for (const s of sels) {
                const t = (s.innerText || '').trim();
                if (['沽清售罄', '操作时间', '菜品名称'].includes(t)) return t;
            }
            return '';
        }""")
        if current != "菜品名称":
            opened = await frame.evaluate("""() => {
                const sels = Array.from(document.querySelectorAll('.saas-select-selector'));
                const target = sels.find(s => ['沽清售罄', '操作时间', '菜品名称'].includes((s.innerText || '').trim()));
                if (!target) return false;
                target.dispatchEvent(new MouseEvent('mousedown', {bubbles: true}));
                target.click();
                return true;
            }""")
            if not opened:
                raise RuntimeError("未找到「统计方式」下拉框")
            await self.session.page.wait_for_timeout(800)
            picked = await frame.evaluate("""() => {
                const els = Array.from(document.querySelectorAll('.saas-select-tree-node-content-wrapper, .saas-select-item-option, [class*=tree-title]'));
                const opt = els.find(e => (e.innerText || '').trim() === '菜品名称');
                if (!opt) return false;
                opt.click();
                return true;
            }""")
            if not picked:
                raise RuntimeError("「统计方式」下拉框中未找到「菜品名称」")
            await self.session.page.wait_for_timeout(2000)

        await frame.evaluate("""() => {
            const el = Array.from(document.querySelectorAll('button,span,a')).find(e => (e.innerText || '').trim() === '展开筛选');
            if (el) el.click();
        }""")
        await self.session.page.wait_for_timeout(500)

    async def _pick_one_datetime(self, frame: Frame, target_dt: datetime) -> None:
        target_ym = target_dt.year * 12 + target_dt.month
        for _ in range(24):
            ym_text = await frame.evaluate("""() => {
                const popup = Array.from(document.querySelectorAll('.saas-picker-dropdown')).find(p => !p.className.includes('hidden'));
                if (!popup) return null;
                const y = popup.querySelector('.saas-picker-year-btn')?.innerText || '';
                const m = popup.querySelector('.saas-picker-month-btn')?.innerText || '';
                return y + ' ' + m;
            }""")
            if not ym_text:
                raise RuntimeError("日期选择弹层未打开")
            m = re.search(r"(\d{4})\D+(\d{1,2})", ym_text)
            if not m:
                raise RuntimeError(f"无法解析日历年月：{ym_text}")
            cur_ym = int(m.group(1)) * 12 + int(m.group(2))
            if cur_ym == target_ym:
                break
            btn_sel = ".saas-picker-header-prev-btn" if cur_ym > target_ym else ".saas-picker-header-next-btn"
            await frame.evaluate(f"""() => {{
                const popup = Array.from(document.querySelectorAll('.saas-picker-dropdown')).find(p => !p.className.includes('hidden'));
                const btn = popup && popup.querySelector('{btn_sel}');
                if (btn) btn.click();
            }}""")
            await self.session.page.wait_for_timeout(200)

        res = await frame.evaluate("""([dayIso, hh, mm, ss]) => {
            const popup = Array.from(document.querySelectorAll('.saas-picker-dropdown')).find(p => !p.className.includes('hidden'));
            if (!popup) return {ok: false, err: 'no popup'};
            const td = popup.querySelector(`td[title="${dayIso}"]`);
            if (!td) return {ok: false, err: 'no td ' + dayIso};
            td.click();
            const cols = popup.querySelectorAll('.saas-picker-time-panel-column');
            if (cols.length < 3) return {ok: false, err: 'cols=' + cols.length};
            const vals = [hh, mm, ss];
            for (let i = 0; i < 3; i++) {
                const cell = Array.from(cols[i].querySelectorAll('.saas-picker-time-panel-cell-inner')).find(c => c.innerText.trim() === vals[i]);
                if (!cell) return {ok: false, err: `no time col ${i}=${vals[i]}`};
                cell.click();
            }
            const okBtn = Array.from(popup.querySelectorAll('button')).find(b => (b.innerText || '').replace(/\\s+/g, '') === '确定');
            if (!okBtn) return {ok: false, err: 'no ok btn'};
            okBtn.click();
            return {ok: true};
        }""", [target_dt.strftime("%Y-%m-%d"), f"{target_dt.hour:02d}", f"{target_dt.minute:02d}", f"{target_dt.second:02d}"])
        if not res or not res.get("ok"):
            raise RuntimeError(f"选择日期时间失败：{res}")
        await self.session.page.wait_for_timeout(400)

    async def _set_date_range(self, frame: Frame, start_dt: datetime, end_dt: datetime) -> None:
        opened = await frame.evaluate("""() => {
            const startIn = document.querySelector('input[placeholder="开始日期"]');
            if (!startIn) return false;
            startIn.dispatchEvent(new MouseEvent('mousedown', {bubbles: true}));
            startIn.click();
            return true;
        }""")
        if not opened:
            raise RuntimeError("未找到「开始日期」输入框")
        await self.session.page.wait_for_timeout(500)
        await self._pick_one_datetime(frame, start_dt)
        await self._pick_one_datetime(frame, end_dt)

        vals = await frame.evaluate("""() => ({
            start: document.querySelector('input[placeholder="开始日期"]')?.value || '',
            end: document.querySelector('input[placeholder="结束日期"]')?.value || '',
        })""")
        exp_start = start_dt.strftime("%Y/%m/%d %H:%M:%S")
        exp_end = end_dt.strftime("%Y/%m/%d %H:%M:%S")
        if vals["start"] != exp_start and vals["end"] == exp_end:
            # 旧的结束时间早于新开始时间时，RangePicker 会夹紧开始时间；此时结束时间已更新，重选一次开始时间即可
            await frame.evaluate("""() => {
                const startIn = document.querySelector('input[placeholder="开始日期"]');
                if (startIn) { startIn.dispatchEvent(new MouseEvent('mousedown', {bubbles: true})); startIn.click(); }
            }""")
            await self.session.page.wait_for_timeout(400)
            await self._pick_one_datetime(frame, start_dt)
            await frame.evaluate("""() => {
                const okBtn = Array.from(document.querySelectorAll('.saas-picker-dropdown button')).find(b => (b.innerText || '').replace(/\\s+/g, '') === '确定');
                if (okBtn && okBtn.offsetParent !== null) okBtn.click();
            }""")
            await self.session.page.wait_for_timeout(300)
            vals = await frame.evaluate("""() => ({
                start: document.querySelector('input[placeholder="开始日期"]')?.value || '',
                end: document.querySelector('input[placeholder="结束日期"]')?.value || '',
            })""")
        if vals["start"] != exp_start or vals["end"] != exp_end:
            raise RuntimeError(f"日期框回显不一致：期望 {exp_start} ~ {exp_end}，实际 {vals['start']} ~ {vals['end']}")

    async def run(self, stat_date: date, sync_to_server: bool = True, force: bool = False) -> dict[str, Any]:
        cfg = self.session.config
        start_dt, end_dt = window_for_date(stat_date)
        start_ts, end_ts = int(start_dt.timestamp()), int(end_dt.timestamp())
        local_path = data_file(cfg.out, stat_date)

        # 若本地已抓且仅上次同步失败，直接重传本地文件即可，避免重复操作页面
        if not force and local_path.exists():
            cached = read_json(local_path, default={}) or {}
            if cached.get("stat_date") == stat_date.isoformat() and not cached.get("synced") and sync_to_server:
                sync_payload = {
                    "stat_date": cached["stat_date"],
                    "window_start": cached["window_start"],
                    "window_end": cached["window_end"],
                    "captured_at": cached["captured_at"],
                    "items": cached.get("items") or [],
                }
                sync_res = await asyncio.to_thread(sync_dish_out_stock, cfg, sync_payload)
                if not sync_res.get("skipped"):
                    cached["synced"] = True
                    cached["sync_result"] = sync_res
                    write_json(local_path, cached)
                    mark_state(cfg.out, stat_date, captured=False, synced=True, count=len(sync_payload["items"]))
                return {"stat_date": stat_date.isoformat(), "count": len(sync_payload["items"]), "sync": sync_res, "from_cache": True}

        await self.session.page.goto("about:blank")
        await self.session.page.goto(PAGE_URL, wait_until="domcontentloaded", timeout=60_000)
        frame = await self._find_dpaas_frame()
        await self._ensure_dish_name_mode(frame)
        await self._set_date_range(frame, start_dt, end_dt)

        all_raw: list[dict[str, Any]] = []
        summary: dict[str, Any] | None = None
        total_count = 0

        async def _click_query() -> None:
            clicked = await frame.evaluate("""() => {
                const btn = Array.from(document.querySelectorAll('button')).find(b => (b.innerText || '').replace(/\\s+/g, '') === '查询');
                if (!btn) return false;
                btn.click();
                return true;
            }""")
            if not clicked:
                raise RuntimeError("未找到「查询」按钮")

        page1 = await self.session.capture_during(
            _click_query, QUERY_API, 60,
            match=lambda c: matches_query_response(c, start_ts, end_ts, 1),
        )
        data1 = (page1.body or {}).get("data") or {}
        all_raw.extend(data1.get("items") or [])
        summary = data1.get("summary")
        page_info = data1.get("pageInfo") or {}
        total_count = int(page_info.get("totalCount") or len(all_raw))
        total_pages = int(page_info.get("totalPageSize") or 1)
        log.info("菜品沽清（%s）：第 1/%d 页，%d/%d 条。", stat_date.isoformat(), total_pages, len(all_raw), total_count)

        for page_no in range(2, total_pages + 1):
            async def _click_next() -> None:
                clicked = await frame.evaluate("""() => {
                    const nxt = document.querySelector('li.saas-pagination-next:not(.saas-pagination-disabled)');
                    if (!nxt) return false;
                    nxt.click();
                    return true;
                }""")
                if not clicked:
                    raise RuntimeError(f"第 {page_no} 页翻页按钮不可用")

            nxt_cap = await self.session.capture_during(
                _click_next, QUERY_API, 60,
                match=lambda c, pno=page_no: matches_query_response(c, start_ts, end_ts, pno),
            )
            ndata = (nxt_cap.body or {}).get("data") or {}
            all_raw.extend(ndata.get("items") or [])
            log.info("菜品沽清（%s）：第 %d/%d 页，累计 %d/%d 条。", stat_date.isoformat(), page_no, total_pages, len(all_raw), total_count)

        items = normalize_items(all_raw)
        captured_at = datetime.now(BEIJING).strftime("%Y-%m-%d %H:%M:%S")
        doc = {
            "stat_date": stat_date.isoformat(),
            "window_start": start_dt.strftime("%Y-%m-%d %H:%M:%S"),
            "window_end": end_dt.strftime("%Y-%m-%d %H:%M:%S"),
            "captured_at": captured_at,
            "total_count": total_count,
            "summary": summary,
            "items": items,
            "synced": False,
        }
        write_json(local_path, doc)
        mark_state(cfg.out, stat_date, captured=True, synced=False, count=len(items))

        sync_res: dict[str, Any] = {"skipped": True}
        if sync_to_server and cfg.server_token:
            sync_payload = {
                "stat_date": doc["stat_date"],
                "window_start": doc["window_start"],
                "window_end": doc["window_end"],
                "captured_at": doc["captured_at"],
                "items": items,
            }
            sync_res = await asyncio.to_thread(sync_dish_out_stock, cfg, sync_payload)
            if not sync_res.get("skipped"):
                doc["synced"] = True
                doc["sync_result"] = sync_res
                write_json(local_path, doc)
                mark_state(cfg.out, stat_date, captured=True, synced=True, count=len(items))
                log.info("菜品沽清已同步入库（%s）：共 %d 条（新增 %d，更新 %d，删除 %d）。",
                         stat_date.isoformat(), sync_res.get("total_saved", len(items)),
                         sync_res.get("inserted", 0), sync_res.get("updated", 0), sync_res.get("deleted", 0))

        return {"stat_date": stat_date.isoformat(), "count": len(items), "total_count": total_count, "sync": sync_res}


# ---------- 实时增量（操作时间 + 按锚点切段扣减/退库） ----------

def realtime_state_file(out_dir: Path) -> Path:
    return out_dir / "dish_out_stock" / "realtime_state.json"


def _to_bj(dt: datetime | None = None) -> datetime:
    if dt is None:
        return datetime.now(BEIJING)
    return dt.astimezone(BEIJING) if dt.tzinfo else dt.replace(tzinfo=BEIJING)


def is_realtime_due(out_dir: Path, active: bool, now: datetime | None = None) -> bool:
    cur = _to_bj(now)
    st = read_json(realtime_state_file(out_dir), default={}) or {}
    last_attempt = st.get("last_attempt_at")
    if last_attempt and st.get("last_error"):
        try:
            prev_att = _to_bj(datetime.fromisoformat(last_attempt))
            if (cur - prev_att).total_seconds() < REALTIME_RETRY_COOLDOWN:
                return False
        except ValueError:
            pass
    last_end = st.get("last_window_end")
    if not last_end:
        return True
    try:
        prev = _to_bj(datetime.fromisoformat(last_end))
    except ValueError:
        return True
    # 跨越每天 06:00:00 立即补同步
    boundary = cur.replace(hour=BIZ_DAY_HOUR, minute=0, second=0, microsecond=0)
    if prev < boundary <= cur:
        return True
    interval = REALTIME_ACTIVE_INTERVAL if active else REALTIME_PAUSE_INTERVAL
    return (cur - prev).total_seconds() >= interval


def matches_op_response(captured: Captured, start_ts: int, end_ts: int, page_no: int) -> bool:
    if QUERY_API not in captured.url or not captured.post_data:
        return False
    try:
        payload = json.loads(captured.post_data)
    except ValueError:
        return False
    if payload.get("modelName") != OP_MODEL_NAME or payload.get("onlyFieldMap"):
        return False
    if int(payload.get("pageNo") or 0) != page_no:
        return False
    for gf in payload.get("globalFilterList") or []:
        if (gf or {}).get("fieldName") != "stockOutTime":
            continue
        raw_val = (gf or {}).get("value")
        try:
            val = json.loads(raw_val) if isinstance(raw_val, str) else (raw_val or {})
        except ValueError:
            return False
        if int(val.get("startDate") or -1) == start_ts and int(val.get("endDate") or -1) == end_ts:
            return True
    return False


def normalize_ops(items: list[dict[str, Any]]) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    for it in items or []:
        if not isinstance(it, dict):
            continue
        code = str(it.get("spuId") or "").strip()
        op_time = str(it.get("stockOutTime") or "").strip()
        plan_type = str(it.get("planTypeNameShow") or "").strip()
        if not code or not op_time or not plan_type:
            continue
        raw_num = it.get("stockOutNum")
        set_qty = None
        if raw_num is not None and not plan_type.startswith("取消"):
            set_qty = round(extract_metric_num(raw_num), 3)
        rows.append({
            "op_time": op_time,
            "dish_code": code,
            "dish_name": str(it.get("spuName") or "").strip(),
            "dish_tag": str(it.get("channelName") or "").strip(),
            "category_name": (str(it.get("firstCategoryName")).strip() if it.get("firstCategoryName") is not None else None),
            "spec_name": (str(it.get("specName")).strip() if it.get("specName") is not None else None),
            "unit_name": (str(it.get("unitName")).strip() if it.get("unitName") is not None else None),
            "plan_type": plan_type,
            "set_qty": set_qty,
            "operator_name": (str(it.get("stockOutName")).strip() if it.get("stockOutName") is not None else None),
            "raw_json": json.dumps(it, ensure_ascii=False),
        })
    return rows


def split_intervals_for_ops(
    start_dt: datetime,
    end_dt: datetime,
    set_op_times: list[datetime],
    daily_hour: int = BIZ_DAY_HOUR,
) -> list[tuple[datetime, datetime, bool]]:
    """将 [start_dt, end_dt] 在所有 06:00:00 边界与按总数设置时刻处切分为不重叠、左闭右闭的秒级切片。"""
    s = _to_bj(start_dt).replace(microsecond=0)
    e = _to_bj(end_dt).replace(microsecond=0)
    if s > e:
        return []

    anchor_points: set[datetime] = set()
    for t in set_op_times:
        tb = _to_bj(t).replace(microsecond=0)
        if s < tb <= e:
            anchor_points.add(tb)

    split_points: set[datetime] = set(anchor_points)
    cur_day = s.date()
    while cur_day <= e.date():
        b = datetime(cur_day.year, cur_day.month, cur_day.day, daily_hour, 0, 0, tzinfo=BEIJING)
        if s < b <= e:
            split_points.add(b)
        cur_day += timedelta(days=1)

    ordered = sorted(split_points)
    slices: list[tuple[datetime, datetime, bool]] = []
    cur = s
    for pt in ordered:
        if cur <= pt - timedelta(seconds=1):
            slices.append((cur, pt - timedelta(seconds=1), cur in anchor_points))
        cur = pt
    if cur <= e:
        slices.append((cur, e, cur in anchor_points))
    return slices


def sync_dish_out_stock_realtime(
    config: Config,
    payload: dict[str, Any],
    request_fn: Callable[..., tuple[int, str]] | None = None,
) -> dict[str, Any]:
    if not config.server_url or not config.server_token:
        return {"skipped": True, "reason": "no_server_token"}
    req = request_fn or heartbeat.request
    status, text = req(config, "POST", "SyncDishOutStockRealtime", payload, timeout=45)
    if status != 200:
        raise RuntimeError(f"SyncDishOutStockRealtime 返回 HTTP {status}：{text[:300]}")
    resp = json.loads(text)
    if resp.get("code") != 0:
        raise RuntimeError(f"SyncDishOutStockRealtime 失败：{resp.get('message') or text[:300]}")
    return resp.get("data") or {}


def mark_realtime_state(
    out_dir: Path,
    *,
    last_window_end: datetime | None = None,
    error: str | None = None,
    now: datetime | None = None,
) -> dict[str, Any]:
    cur = _to_bj(now)
    path = realtime_state_file(out_dir)
    st = read_json(path, default={}) or {}
    st["last_attempt_at"] = cur.isoformat(timespec="seconds")
    if last_window_end is not None:
        st["last_window_end"] = _to_bj(last_window_end).replace(microsecond=0).isoformat(timespec="seconds")
        st["last_error"] = None
    elif error:
        st["last_error"] = str(error)[:500]
    write_json(path, st)
    return st


async def _query_mode_all_pages(
    session: BrowserSession,
    frame: Frame,
    start_dt: datetime,
    end_dt: datetime,
    match_fn: Callable[[Captured, int, int, int], bool],
) -> list[dict[str, Any]]:
    start_ts, end_ts = int(start_dt.timestamp()), int(end_dt.timestamp())
    all_raw: list[dict[str, Any]] = []

    async def _click_query() -> None:
        clicked = await frame.evaluate("""() => {
            const btn = Array.from(document.querySelectorAll('button')).find(b => (b.innerText || '').replace(/\\s+/g, '') === '查询');
            if (!btn) return false;
            btn.click();
            return true;
        }""")
        if not clicked:
            raise RuntimeError("未找到「查询」按钮")

    page1 = await session.capture_during(
        _click_query, QUERY_API, 60,
        match=lambda c: match_fn(c, start_ts, end_ts, 1),
    )
    data1 = (page1.body or {}).get("data") or {}
    all_raw.extend(data1.get("items") or [])
    total_pages = int((data1.get("pageInfo") or {}).get("totalPageSize") or 1)

    for page_no in range(2, total_pages + 1):
        async def _click_next() -> None:
            clicked = await frame.evaluate("""() => {
                const nxt = document.querySelector('li.saas-pagination-next:not(.saas-pagination-disabled)');
                if (!nxt) return false;
                nxt.click();
                return true;
            }""")
            if not clicked:
                raise RuntimeError(f"第 {page_no} 页翻页按钮不可用")

        nxt_cap = await session.capture_during(
            _click_next, QUERY_API, 60,
            match=lambda c, pno=page_no: match_fn(c, start_ts, end_ts, pno),
        )
        all_raw.extend(((nxt_cap.body or {}).get("data") or {}).get("items") or [])
    return all_raw


async def _switch_stat_mode(session: BrowserSession, frame: Frame, mode_name: str) -> None:
    current = await frame.evaluate("""() => {
        const sels = Array.from(document.querySelectorAll('.saas-select-selector'));
        for (const s of sels) {
            const t = (s.innerText || '').trim();
            if (['沽清售罄', '操作时间', '菜品名称'].includes(t)) return t;
        }
        return '';
    }""")
    if current != mode_name:
        opened = await frame.evaluate("""() => {
            const sels = Array.from(document.querySelectorAll('.saas-select-selector'));
            const target = sels.find(s => ['沽清售罄', '操作时间', '菜品名称'].includes((s.innerText || '').trim()));
            if (!target) return false;
            target.dispatchEvent(new MouseEvent('mousedown', {bubbles: true}));
            target.click();
            return true;
        }""")
        if not opened:
            raise RuntimeError("未找到「统计方式」下拉框")
        await session.page.wait_for_timeout(800)
        picked = await frame.evaluate("""(targetMode) => {
            const els = Array.from(document.querySelectorAll('.saas-select-tree-node-content-wrapper, .saas-select-item-option, [class*=tree-title]'));
            const opt = els.find(e => (e.innerText || '').trim() === targetMode);
            if (!opt) return false;
            opt.click();
            return true;
        }""", mode_name)
        if not picked:
            raise RuntimeError(f"「统计方式」下拉框中未找到「{mode_name}」")
        await session.page.wait_for_timeout(2000)

    await frame.evaluate("""() => {
        const el = Array.from(document.querySelectorAll('button,span,a')).find(e => (e.innerText || '').trim() === '展开筛选');
        if (el) el.click();
    }""")
    await session.page.wait_for_timeout(500)


async def run_realtime_sync(
    collector: DishOutStockCollector,
    since_dt: datetime | None = None,
    until_dt: datetime | None = None,
    sync_to_server: bool = True,
) -> dict[str, Any]:
    cfg = collector.session.config
    cur = datetime.now(BEIJING).replace(microsecond=0)
    end_dt = _to_bj(until_dt).replace(microsecond=0) if until_dt else cur

    if since_dt is not None:
        start_dt = _to_bj(since_dt).replace(microsecond=0)
    else:
        st = read_json(realtime_state_file(cfg.out), default={}) or {}
        if st.get("last_window_end"):
            start_dt = _to_bj(datetime.fromisoformat(st["last_window_end"])) + timedelta(seconds=1)
        else:
            day_start = cur.replace(hour=BIZ_DAY_HOUR, minute=0, second=0, microsecond=0)
            start_dt = day_start if cur >= day_start else (day_start - timedelta(days=1))

    if start_dt > end_dt:
        return {"skipped": True, "reason": "up_to_date"}

    await collector.session.page.goto("about:blank")
    await collector.session.page.goto(PAGE_URL, wait_until="domcontentloaded", timeout=60_000)
    frame = await collector._find_dpaas_frame()

    # 1. 抓「操作时间」流水
    await _switch_stat_mode(collector.session, frame, "操作时间")
    await collector._set_date_range(frame, start_dt, end_dt)
    raw_ops = await _query_mode_all_pages(collector.session, frame, start_dt, end_dt, matches_op_response)
    ops = normalize_ops(raw_ops)

    set_op_times: list[datetime] = []
    for op in ops:
        if op["plan_type"] == "按总数设置":
            try:
                set_op_times.append(datetime.strptime(op["op_time"], "%Y-%m-%d %H:%M:%S").replace(tzinfo=BEIJING))
            except ValueError:
                pass

    slices = split_intervals_for_ops(start_dt, end_dt, set_op_times)

    # 2. 切到「菜品名称」，逐切片抓扣减与退库
    await _switch_stat_mode(collector.session, frame, "菜品名称")
    deltas: list[dict[str, Any]] = []
    for ws, we, is_split in slices:
        await collector._set_date_range(frame, ws, we)
        raw_items = await _query_mode_all_pages(collector.session, frame, ws, we, matches_query_response)
        deltas.append({
            "window_start": ws.strftime("%Y-%m-%d %H:%M:%S"),
            "window_end": we.strftime("%Y-%m-%d %H:%M:%S"),
            "is_anchor_split": is_split,
            "items": normalize_items(raw_items),
        })

    sync_res: dict[str, Any] = {"skipped": True}
    if sync_to_server and cfg.server_token:
        captured_at = datetime.now(BEIJING).strftime("%Y-%m-%d %H:%M:%S")
        # 分批同步（每批最多 15 个切片），避免历史回溯单次请求过大
        totals = {"ops_inserted": 0, "ops_updated": 0, "slices_processed": 0, "delta_inserted": 0, "delta_updated": 0, "delta_deleted": 0}
        batch_size = 15
        for i in range(0, max(1, len(deltas)), batch_size):
            batch_payload = {
                "captured_at": captured_at,
                "ops": ops if i == 0 else [],
                "deltas": deltas[i:i + batch_size],
            }
            part = await asyncio.to_thread(sync_dish_out_stock_realtime, cfg, batch_payload)
            for k in totals:
                totals[k] += int(part.get(k) or 0)
        sync_res = totals
        mark_realtime_state(cfg.out, last_window_end=end_dt)
        log.info("菜品沽清实时同步（%s ~ %s）：操作 %d 条，切片 %d 段，入库新增 %d / 更新 %d。",
                 start_dt.strftime("%m-%d %H:%M:%S"), end_dt.strftime("%m-%d %H:%M:%S"),
                 len(ops), len(slices), totals["delta_inserted"], totals["delta_updated"])

    return {
        "window_start": start_dt.strftime("%Y-%m-%d %H:%M:%S"),
        "window_end": end_dt.strftime("%Y-%m-%d %H:%M:%S"),
        "ops_count": len(ops),
        "slices_count": len(slices),
        "sync": sync_res,
    }
