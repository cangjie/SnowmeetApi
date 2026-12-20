"""桌台名单：打开「运营中心 → 桌台管理」，由页面自己请求桌台列表，逐页翻完。每天抓一次，小程序选桌用。"""

from __future__ import annotations

import time
from datetime import datetime
from pathlib import Path
from typing import Any

from playwright.async_api import Error as PlaywrightError

from .browser import BrowserSession
from .log import log
from .orders import click_next_page
from .storage import read_json, write_json

TABLES_PAGE = "https://pos.meituan.com/web/operation/rms-merchant-table/table-table#/rms-merchant-table/table"
LIST_API = "/api/v1/tables/query-v2"
RETRY_COOLDOWN_SECONDS = 30 * 60  # 没抓成时隔半小时再试，免得每一轮都多花时间

_last_attempt: float | None = None


def today_file(out_dir: Path) -> Path:
    return out_dir / "tables" / f"tables_{datetime.now():%Y-%m-%d}.json"


def is_due(out_dir: Path) -> bool:
    if today_file(out_dir).exists():
        return False
    return _last_attempt is None or time.monotonic() - _last_attempt >= RETRY_COOLDOWN_SECONDS


def parse_page(body: Any) -> tuple[list[dict[str, Any]], int, int]:
    """返回 (这一页的桌台, 总桌数, 总页数)。"""
    data = (body or {}).get("data") or {}
    page = data.get("page") or {}
    raw = next((v for v in data.values() if isinstance(v, list)), [])
    rows = [{"id": t.get("id"), "name": str(t.get("name") or "").strip(), "area": t.get("areaName"),
             "pinyin": t.get("pinyin"), "seats": t.get("seats")} for t in raw if isinstance(t, dict)]
    return rows, int(page.get("totalCount") or len(rows)), int(page.get("totalPageSize") or 1)


def load_latest(out_dir: Path | None) -> dict[str, Any] | None:
    """最近一份桌台名单；没有就返回 None。"""
    if out_dir is None:
        return None
    for path in sorted((out_dir / "tables").glob("tables_*.json"), reverse=True)[:5]:
        try:
            doc = read_json(path)
        except Exception as e:
            log.warning("读取桌台名单失败 %s：%s", path, e)
            continue
        if isinstance(doc, dict) and doc.get("tables"):
            return doc
    return None


class TableCollector:
    def __init__(self, session: BrowserSession):
        self.session = session

    async def run(self) -> tuple[int, list[str]]:
        """抓全了才写文件；没抓全就沿用上一份，返回提醒。"""
        global _last_attempt
        _last_attempt = time.monotonic()
        rows: dict[Any, dict[str, Any]] = {}
        total = 0
        try:
            await self.session.page.goto("about:blank")
            page = await self.session.capture_during(
                lambda: self.session.page.goto(TABLES_PAGE, wait_until="domcontentloaded", timeout=60_000), LIST_API, 60)
            page_no = 1
            while True:
                items, total, pages = parse_page(page.body)
                rows.update({t["id"]: t for t in items if t["name"]})
                if page_no >= pages:
                    break
                nxt = await click_next_page(self.session, LIST_API)
                if nxt is None:
                    break
                page, page_no = nxt, page_no + 1
        except (TimeoutError, PlaywrightError) as e:
            reason = str(e).splitlines()[0] if str(e) else "超时"
            return 0, [f"桌台名单：没等到数据（{reason}），沿用上一份"]
        if not rows or len(rows) != total:
            return 0, [f"桌台名单：抓到 {len(rows)} 张，页面显示共 {total} 张，沿用上一份"]
        path = today_file(self.session.config.out)
        write_json(path, {"capturedAt": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "tables": list(rows.values())})
        return len(rows), []
