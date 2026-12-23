"""按菜品查本地订单文件：这道菜哪张单、哪一桌点过。给盘点页的「变化历史」查没有关联小程序订单的桌号。"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

import json

BEIJING = timezone(timedelta(hours=8))
MAX_DAYS = 62
_ITEM_KEYS = ("spuId", "count", "status", "createdTime", "modifyTime")


def find(out_dir: Path, dish_code: str, days: int, now: datetime | None = None) -> list[dict[str, Any]]:
    code = str(dish_code or "").strip()
    root = Path(out_dir) / "orders"
    if not code.isdigit() or not root.exists():
        return []
    # 跨营业日的单多往前看两天
    days = max(1, min(int(days), MAX_DAYS))
    since = ((now or datetime.now(BEIJING)) - timedelta(days=days + 2)).strftime("%Y-%m-%d")
    result: list[dict[str, Any]] = []
    for day_dir in sorted(p for p in root.iterdir() if p.is_dir() and p.name >= since):
        for file in sorted(day_dir.glob("*.json")):
            try:
                text = file.read_text(encoding="utf-8")
                if code not in text:
                    continue
                doc = json.loads(text)
            except (OSError, ValueError):
                continue
            det = doc.get("detail") or {}
            items = [{k: it.get(k) for k in _ITEM_KEYS} for it in det.get("itemList") or [] if str(it.get("spuId") or "") == code]
            if not items:
                continue
            base = det.get("orderBase") or (doc.get("list") or {}).get("orderBase") or {}
            result.append({
                "order_no": str(base.get("orderNo") or ""),
                "table": str(base.get("tableName") or "") or str(doc.get("kind") or ""),
                "items": items,
            })
    return result
