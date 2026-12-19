"""把美团本地抓取并满足条件/有变更的订单同步到 SnowmeetApi（匹配微信餐饮单并入库），回填本地 sync 标记。"""

from __future__ import annotations

import json
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable

from . import categories, changes, heartbeat
from .config import Config
from .log import log
from .storage import read_json, write_json

BEIJING = timezone(timedelta(hours=8))


def _ts_str(ms: Any) -> str | None:
    if not isinstance(ms, (int, float)) or ms <= 0:
        return None
    return datetime.fromtimestamp(ms / 1000, BEIJING).strftime("%Y-%m-%d %H:%M:%S")


def _yuan(fen: Any) -> float:
    return round(float(fen) / 100.0, 2) if isinstance(fen, (int, float)) else 0.0


def _pay_type_names(doc: dict) -> str:
    det = doc.get("detail") or {}
    pays = det.get("payList") or (doc.get("list") or {}).get("payList") or []
    names: list[str] = []
    for p in pays:
        name = (p or {}).get("payTypeName")
        if name and name not in names:
            names.append(str(name))
    return "、".join(names)


def _content_hash(doc: dict) -> str:
    if doc.get("fullDigest"):
        return str(doc["fullDigest"])
    det = doc.get("detail")
    refunds = doc.get("refunds") or []
    return changes.full_digest(det, refunds)


def _on_account_amount(doc: dict) -> float:
    det = doc.get("detail") or {}
    pays = det.get("payList") or (doc.get("list") or {}).get("payList") or []
    total_fen = 0.0
    for p in pays:
        if not isinstance(p, dict):
            continue
        if p.get("status", 1) != 1:
            continue
        pay_type = p.get("payType")
        pay_name = str(p.get("payTypeName") or "")
        if pay_type == 21 or "挂账" in pay_name:
            payed = p.get("payed")
            if isinstance(payed, (int, float)):
                total_fen += float(payed)
    return round(total_fen / 100.0, 2)


def is_eligible_for_matching(doc: dict) -> bool:
    if doc.get("kind") != "店内":
        return False
    det = doc.get("detail") or {}
    ob = det.get("orderBase") or (doc.get("list") or {}).get("orderBase") or {}
    status = ob.get("status")
    if status == 200:
        return True
    if status == 300:
        pay_names = _pay_type_names(doc)
        if "小程序" in pay_names or "挂账" in pay_names or _on_account_amount(doc) > 0:
            return True
    return False


def is_sync_candidate(doc: dict) -> bool:
    sync = doc.get("sync") or {}
    if sync.get("linked"):
        cur_ver = int(doc.get("version") or 1)
        synced_ver = int(sync.get("syncedVersion") or 0)
        cur_hash = _content_hash(doc)
        return cur_ver > synced_ver or cur_hash != (sync.get("syncedHash") or "")
    return is_eligible_for_matching(doc)


def build_sync_item(doc: dict, business_date_fallback: str, category_names: dict[str, str] | None = None) -> dict[str, Any] | None:
    det = doc.get("detail") or {}
    ob = det.get("orderBase") or (doc.get("list") or {}).get("orderBase") or {}
    order_no = str(ob.get("orderNo") or "").strip()
    if not order_no:
        return None
    biz = str(ob.get("businessTime") or business_date_fallback).replace("/", "-")
    on_acc = det.get("onAccount") or (doc.get("list") or {}).get("onAccount") or {}
    if category_names and det.get("itemList"):
        det = {**det, "itemList": categories.with_names(det["itemList"], category_names)}
    latest_payload = json.dumps({"detail": det, "refunds": doc.get("refunds") or []}, ensure_ascii=False)
    return {
        "order_no": order_no,
        "meituan_order_id": str(ob.get("id") or ""),
        "business_date": biz,
        "kind": doc.get("kind") or "店内",
        "source_name": ob.get("sourceName"),
        "status": int(ob.get("status") or 0),
        "status_name": ob.get("statusName"),
        "raw_table_name": ob.get("tableName"),
        "amount": _yuan(ob.get("amount")),
        "receivable": _yuan(ob.get("receivable") if ob.get("receivable") is not None else ob.get("amount")),
        "payed": _yuan(ob.get("payed")),
        "income": _yuan(ob.get("income")),
        "discount": _yuan(ob.get("discount")),
        "pay_type_names": _pay_type_names(doc),
        "on_account_name": on_acc.get("name"),
        "on_account_amount": _on_account_amount(doc),
        "comment": ob.get("comment"),
        "order_time": _ts_str(ob.get("orderTime")),
        "checkout_time": _ts_str(ob.get("checkoutTime")),
        "version": int(doc.get("version") or 1),
        "content_hash": _content_hash(doc),
        "latest_json": latest_payload,
        "changes": doc.get("changes") or [],
    }


def sync_orders(
    config: Config,
    since: str | None = None,
    days: list[str] | None = None,
    request_fn: Callable[..., tuple[int, str]] | None = None,
) -> dict[str, int]:
    if not config.server_url or not config.server_token:
        return {"received": 0, "matched_new": 0, "updated": 0, "unchanged": 0, "unmatched": 0}

    orders_root = config.out / "orders"
    if not orders_root.exists():
        return {"received": 0, "matched_new": 0, "updated": 0, "unchanged": 0, "unmatched": 0}

    day_filter = set(days) if days else None
    category_names = categories.load_names(config.out)
    candidates: list[tuple[Path, dict, dict[str, Any]]] = []
    for day_dir in sorted(p for p in orders_root.iterdir() if p.is_dir()):
        d_name = day_dir.name
        if day_filter is not None and d_name not in day_filter:
            continue
        if since and d_name < since:
            continue
        for file in sorted(day_dir.glob("*.json")):
            doc = read_json(file)
            if not isinstance(doc, dict) or not is_sync_candidate(doc):
                continue
            item = build_sync_item(doc, d_name, category_names)
            if item is not None:
                candidates.append((file, doc, item))

    totals = {"received": 0, "matched_new": 0, "updated": 0, "unchanged": 0, "unmatched": 0}
    if not candidates:
        return totals

    req = request_fn or heartbeat.request
    by_order_no = {item["order_no"]: (file, doc) for file, doc, item in candidates}
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    for i in range(0, len(candidates), 50):
        chunk = [item for _, _, item in candidates[i:i + 50]]
        status, text = req(config, "POST", "MatchAndSync", {"orders": chunk}, timeout=30)
        if status != 200:
            raise RuntimeError(f"MatchAndSync 返回 HTTP {status}：{text[:300]}")
        resp = json.loads(text)
        if resp.get("code") != 0:
            raise RuntimeError(f"MatchAndSync 失败：{resp.get('message') or text[:300]}")
        data = resp.get("data") or {}
        for k in totals:
            totals[k] += int(data.get(k) or 0)
        for res in data.get("results") or []:
            if not res.get("linked"):
                continue
            pair = by_order_no.get(res.get("order_no"))
            if not pair:
                continue
            file, doc = pair
            prev_sync = doc.get("sync") or {}
            doc["sync"] = {
                "linked": True,
                "dbId": res.get("db_id"),
                "syncedVersion": res.get("synced_version"),
                "syncedHash": res.get("synced_hash"),
                "matchTier": res.get("match_tier"),
                "matchReason": res.get("match_reason"),
                "amountDiff": res.get("amount_diff", 0),
                "orderIds": res.get("order_ids") or [],
                "restaurantOrderIds": res.get("restaurant_order_ids") or [],
                "linkedAt": prev_sync.get("linkedAt") or now_str,
                "lastSyncedAt": now_str,
            }
            write_json(file, doc)

    if totals["matched_new"] or totals["updated"]:
        log.info("已同步至服务器：新匹配 %d 单，更新 %d 单（未匹配 %d 单）。",
                 totals["matched_new"], totals["updated"], totals["unmatched"])
    return totals
