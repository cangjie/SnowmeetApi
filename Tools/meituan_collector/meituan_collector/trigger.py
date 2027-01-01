"""本地/内网 HTTP 触发接口：让外部命令或服务立刻触发一轮「仅抓今天」的订单采集。"""

from __future__ import annotations

import asyncio
import hmac
import json
import re
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timedelta, timezone
from http import HTTPStatus
from pathlib import Path
from typing import Any

from . import categories, dish_orders, tables
from .config import Config
from .log import log
from .storage import read_json

BEIJING = timezone(timedelta(hours=8))
LOOPBACK_HOSTS = {"127.0.0.1", "::1", "localhost"}
DEFAULT_WAIT_TIMEOUT = 240.0
MAX_HEADER_BYTES = 64 * 1024
MAX_BODY_BYTES = 64 * 1024
_TABLE_CLEAN_RE = re.compile(r"[\s【】\[\]\(\)（）]+")


def _normalize_table(raw: str | None) -> str:
    return _TABLE_CLEAN_RE.sub("", (raw or "").strip())


def _compact_unpaid(doc: Any, day: str, category_names: dict[str, str]) -> tuple[int, dict[str, Any]] | None:
    """店内待结账的单整理成接口返回的样子，附带排序用的下单时间；别的单返回 None。"""
    if not isinstance(doc, dict) or doc.get("kind") != "店内":
        return None
    det = doc.get("detail") or {}
    ob = det.get("orderBase") or (doc.get("list") or {}).get("orderBase") or {}
    order_no = str(ob.get("orderNo") or "").strip()
    if ob.get("status") != 200 or not order_no:
        return None
    raw_table = ob.get("tableName")
    order_time = ob.get("orderTime")
    return (int(order_time) if isinstance(order_time, (int, float)) else 0), {
        "order_no": order_no,
        "business_date": str(ob.get("businessTime") or day).replace("/", "-"),
        "raw_table_name": raw_table,
        "table_no": _normalize_table(raw_table if isinstance(raw_table, str) else ""),
        "updated_at": doc.get("updatedAt"),
        "captured_at": doc.get("requestedAt") or doc.get("capturedAt"),
        "version": int(doc.get("version") or 1),
        "detail": {
            "orderBase": ob,
            "itemList": categories.with_names(det.get("itemList"), category_names),
            "discountList": det.get("discountList") or [],
            "payList": det.get("payList") or [],
            "onAccount": det.get("onAccount"),
        },
    }


def _read_unpaid(path: Path, category_names: dict[str, str]) -> tuple[int, dict[str, Any]] | None:
    try:
        return _compact_unpaid(read_json(path), path.parent.name, category_names)
    except Exception as e:
        log.warning("读取订单缓存失败 %s：%s", path, e)
        return None


def _newest_first(found: Any, table_filter: str) -> list[dict[str, Any]]:
    norm_filter = _normalize_table(table_filter)
    ordered = sorted(found, key=lambda x: (x[0], x[1]["order_no"]), reverse=True)
    return [item for _, item in ordered if not norm_filter or item["table_no"] == norm_filter]


def _recent_days() -> list[str]:
    today = datetime.now(BEIJING).date()
    return [today.isoformat(), (today - timedelta(days=1)).isoformat()]


def _load_unpaid_orders(out_dir: Path | None, table_filter: str) -> list[dict[str, Any]]:
    """今天、昨天的未结单。KDS 也读这份，不能混进更早的单（见 _load_older_unpaid_orders）。"""
    if out_dir is None or not (out_dir / "orders").exists():
        return []
    seen: dict[str, tuple[int, dict[str, Any]]] = {}
    category_names = categories.load_names(out_dir)
    for day in _recent_days():
        for path in sorted((out_dir / "orders" / day).glob("店内_*.json")):
            found = _read_unpaid(path, category_names)
            if found is not None:
                seen.setdefault(found[1]["order_no"], found)
    return _newest_first(seen.values(), table_filter)


def _load_older_unpaid_orders(out_dir: Path | None, table_filter: str,
                              settled: dict[Path, int]) -> list[dict[str, Any]]:
    """前天及更早、到现在还没结账的单。每轮抓取都会复查这些单，结了账就不再出现。
    settled 记着已看过、不是未结的文件和它的修改时间：文件没变就不再读，历史单再多也不会变慢。"""
    if out_dir is None or not (out_dir / "orders").exists():
        return []
    recent = set(_recent_days())
    # 同一张单换营业日时会搬目录，万一旧目录那份没删掉，以最后写入的为准
    latest: dict[str, tuple[int, Path]] = {}
    for path in (out_dir / "orders").glob("*/店内_*.json"):
        try:
            mtime = path.stat().st_mtime_ns
        except FileNotFoundError:
            continue
        if path.name not in latest or mtime > latest[path.name][0]:
            latest[path.name] = (mtime, path)
    category_names = categories.load_names(out_dir)
    found: list[tuple[int, dict[str, Any]]] = []
    for mtime, path in latest.values():
        if path.parent.name in recent or settled.get(path) == mtime:
            continue
        item = _read_unpaid(path, category_names)
        if item is None:
            settled[path] = mtime
        else:
            found.append(item)
    return _newest_first(found, table_filter)


def _truthy(value: str | None) -> bool:
    return (value or "").strip().lower() in {"1", "true", "yes", "on"}


def _round_summary(result: Any, warnings: list[str], ok: bool = True, error: str | None = None) -> dict[str, Any]:
    data: dict[str, Any] = {
        "ok": ok,
        "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    }
    if result is not None:
        data.update({
            "days": list(result.days),
            "backfill_days": list(result.backfill_days),
            "orders": result.orders,
            "details_fetched": result.details_fetched,
            "details_skipped": result.details_skipped,
            "unfinished_checked": result.unfinished_checked,
            "unfinished_failed": result.unfinished_failed,
            "changed": result.changed,
            "refunds_seen": result.refunds_seen,
            "backfill_pending": result.backfill_pending,
        })
        if getattr(result, "order_details", None):
            data["order_details"] = list(result.order_details)
    if warnings:
        data["warnings"] = list(warnings)
    if error:
        data["error"] = error
    return data


class TriggerServer:
    """轻量 asyncio HTTP 服务，支持 GET /status、GET /tables 与 POST /trigger/today。"""

    def __init__(self, host: str, port: int, token: str | None = None,
                 wait_timeout: float = DEFAULT_WAIT_TIMEOUT, out_dir: Path | None = None):
        if host not in LOOPBACK_HOSTS and not token:
            raise ValueError(f"非本机监听地址（{host}）必须配置 trigger_token。")
        self.host = host
        self.port = port
        self.token = token or ""
        self.wait_timeout = wait_timeout
        self.out_dir = out_dir
        self.wakeup = asyncio.Event()
        self.round_running = False
        self.waiting_login = False
        self.backfill_pending = 0
        self.last_round: dict[str, Any] | None = None
        self.last_successful_round_at: str | None = None
        self.last_trigger: dict[str, Any] | None = None
        self.last_dish_out_stock: dict[str, Any] | None = None
        self.last_dish_out_stock_realtime: dict[str, Any] | None = None
        self._pending = False
        self._pending_force = False
        self._pending_full_day = False
        self.last_popped_full_day = False
        self._waiters: list[asyncio.Future[dict[str, Any]]] = []
        self._dish_pending = False
        self._dish_force = False
        self._dish_date: str | None = None
        self._dish_waiters: list[asyncio.Future[dict[str, Any]]] = []
        self._dish_rt_pending = False
        self._dish_rt_days: int | None = None
        self._dish_rt_waiters: list[asyncio.Future[dict[str, Any]]] = []
        self._server: asyncio.base_events.Server | None = None
        self._unpaid_cache: tuple[float, str | None, list[dict[str, Any]]] | None = None
        self._older_settled: dict[Path, int] = {}

    @property
    def bound_port(self) -> int:
        if self._server and self._server.sockets:
            return int(self._server.sockets[0].getsockname()[1])
        return self.port

    def has_pending(self) -> bool:
        return self._pending or self._dish_pending or self._dish_rt_pending

    def queue(self, force: bool = False, full_day: bool = False) -> asyncio.Future[dict[str, Any]]:
        loop = asyncio.get_running_loop()
        fut: asyncio.Future[dict[str, Any]] = loop.create_future()
        self._pending = True
        self._pending_force = self._pending_force or force
        self._pending_full_day = self._pending_full_day or full_day
        self._waiters.append(fut)
        self.wakeup.set()
        return fut

    def pop_pending(self) -> tuple[bool, bool, list[asyncio.Future[dict[str, Any]]]]:
        self.wakeup.clear()
        if not self._pending:
            self.last_popped_full_day = False
            return False, False, []
        force = self._pending_force
        self.last_popped_full_day = self._pending_full_day
        waiters = list(self._waiters)
        self._pending = False
        self._pending_force = False
        self._pending_full_day = False
        self._waiters.clear()
        return True, force, waiters

    async def _get_unpaid_orders_cached(self, table_filter: str) -> list[dict[str, Any]]:
        cur_round_at = (self.last_round or {}).get("at")
        now = time.monotonic()
        cached = self._unpaid_cache
        if cached is not None and (now - cached[0]) < 5.0 and cached[1] == cur_round_at:
            all_orders = cached[2]
        else:
            all_orders = await asyncio.to_thread(_load_unpaid_orders, self.out_dir, "")
            self._unpaid_cache = (time.monotonic(), cur_round_at, all_orders)
        norm_filter = _normalize_table(table_filter)
        if not norm_filter:
            return list(all_orders)
        return [o for o in all_orders if _normalize_table(o.get("table_no") or "") == norm_filter]

    def finish(self, waiters: list[asyncio.Future[dict[str, Any]]], summary: dict[str, Any]) -> None:
        self._unpaid_cache = None
        self.last_trigger = summary
        for fut in waiters:
            if not fut.done():
                fut.set_result(summary)

    def queue_dish_out_stock(self, stat_date: str | None = None, force: bool = False) -> asyncio.Future[dict[str, Any]]:
        loop = asyncio.get_running_loop()
        fut: asyncio.Future[dict[str, Any]] = loop.create_future()
        self._dish_pending = True
        self._dish_force = self._dish_force or force
        if stat_date:
            self._dish_date = stat_date
        self._dish_waiters.append(fut)
        self.wakeup.set()
        return fut

    def pop_pending_dish_out_stock(self) -> tuple[bool, str | None, bool, list[asyncio.Future[dict[str, Any]]]]:
        if not self._dish_pending:
            return False, None, False, []
        self.wakeup.clear()
        stat_date = self._dish_date
        force = self._dish_force
        waiters = list(self._dish_waiters)
        self._dish_pending = False
        self._dish_force = False
        self._dish_date = None
        self._dish_waiters.clear()
        return True, stat_date, force, waiters

    def finish_dish_out_stock(self, waiters: list[asyncio.Future[dict[str, Any]]], summary: dict[str, Any]) -> None:
        self.last_dish_out_stock = summary
        for fut in waiters:
            if not fut.done():
                fut.set_result(summary)

    def queue_dish_out_stock_realtime(self, days: int | None = None) -> asyncio.Future[dict[str, Any]]:
        loop = asyncio.get_running_loop()
        fut: asyncio.Future[dict[str, Any]] = loop.create_future()
        self._dish_rt_pending = True
        if days is not None:
            self._dish_rt_days = days
        self._dish_rt_waiters.append(fut)
        self.wakeup.set()
        return fut

    def pop_pending_dish_out_stock_realtime(self) -> tuple[bool, int | None, list[asyncio.Future[dict[str, Any]]]]:
        if not self._dish_rt_pending:
            return False, None, []
        self.wakeup.clear()
        days = self._dish_rt_days
        waiters = list(self._dish_rt_waiters)
        self._dish_rt_pending = False
        self._dish_rt_days = None
        self._dish_rt_waiters.clear()
        return True, days, waiters

    def finish_dish_out_stock_realtime(self, waiters: list[asyncio.Future[dict[str, Any]]], summary: dict[str, Any]) -> None:
        self.last_dish_out_stock_realtime = summary
        for fut in waiters:
            if not fut.done():
                fut.set_result(summary)

    async def start(self) -> None:
        self._server = await asyncio.start_server(self._handle, self.host, self.port)
        log.info("触发接口已监听 http://%s:%d（POST /trigger/today、GET /status）。", self.host, self.bound_port)

    async def stop(self) -> None:
        for fut in self._waiters:
            if not fut.done():
                fut.set_result({"ok": False, "error": "server_stopped"})
        self._waiters.clear()
        for fut in self._dish_waiters:
            if not fut.done():
                fut.set_result({"ok": False, "error": "server_stopped"})
        self._dish_waiters.clear()
        for fut in self._dish_rt_waiters:
            if not fut.done():
                fut.set_result({"ok": False, "error": "server_stopped"})
        self._dish_rt_waiters.clear()
        if self._server:
            self._server.close()
            await self._server.wait_closed()
            self._server = None

    def _authorized(self, headers: dict[str, str]) -> bool:
        if not self.token:
            return True
        given = headers.get("x-trigger-token", "")
        if not given:
            auth = headers.get("authorization", "")
            if auth.lower().startswith("bearer "):
                given = auth[7:].strip()
        if not given:
            return False
        return hmac.compare_digest(self.token.encode("utf-8"), given.encode("utf-8"))

    async def _handle(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            try:
                raw_head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=10)
            except (asyncio.IncompleteReadError, asyncio.LimitOverrunError, TimeoutError, ConnectionError):
                return
            if len(raw_head) > MAX_HEADER_BYTES:
                await self._send_json(writer, 431, {"ok": False, "error": "headers_too_large"})
                return
            lines = raw_head.decode("latin-1").split("\r\n")
            request_line = lines[0].split(" ")
            if len(request_line) < 2:
                await self._send_json(writer, 400, {"ok": False, "error": "bad_request"})
                return
            method, target = request_line[0].upper(), request_line[1]
            headers: dict[str, str] = {}
            for line in lines[1:]:
                if ":" in line:
                    k, v = line.split(":", 1)
                    headers[k.strip().lower()] = v.strip()
            content_len = int(headers.get("content-length") or "0") if headers.get("content-length", "").isdigit() else 0
            if content_len > MAX_BODY_BYTES:
                await self._send_json(writer, 413, {"ok": False, "error": "body_too_large"})
                return
            if content_len > 0:
                await asyncio.wait_for(reader.readexactly(content_len), timeout=10)

            if not self._authorized(headers):
                await self._send_json(writer, 401, {"ok": False, "error": "unauthorized"})
                return

            parsed = urllib.parse.urlsplit(target)
            path = parsed.path
            query = urllib.parse.parse_qs(parsed.query)

            if path == "/status":
                if method != "GET":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                await self._send_json(writer, 200, {
                    "ok": True,
                    "round_running": self.round_running,
                    "waiting_login": self.waiting_login,
                    "pending_trigger": self._pending,
                    "backfill_pending": self.backfill_pending,
                    "last_round": self.last_round,
                    "last_trigger": self.last_trigger,
                    "last_dish_out_stock": self.last_dish_out_stock,
                    "last_dish_out_stock_realtime": self.last_dish_out_stock_realtime,
                })
                return

            if path == "/unpaid":
                if method != "GET":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                table_raw = (query.get("table", [""])[0] or "").strip()
                older = (query.get("scope", [""])[0] or "").strip() == "older"
                if older:
                    orders = await asyncio.to_thread(
                        _load_older_unpaid_orders, self.out_dir, table_raw, self._older_settled)
                else:
                    orders = await self._get_unpaid_orders_cached(table_raw)
                await self._send_json(writer, 200, {
                    "ok": True,
                    "scope": "older" if older else "recent",
                    "table": table_raw,
                    "normalized_table": _normalize_table(table_raw),
                    "fetched_at": datetime.now(BEIJING).strftime("%Y-%m-%d %H:%M:%S"),
                    "last_round_at": (self.last_round or {}).get("at"),
                    "last_round_ok": (self.last_round or {}).get("ok", False),
                    "last_successful_round_at": self.last_successful_round_at,
                    "round_running": self.round_running,
                    "waiting_login": self.waiting_login,
                    "orders": orders,
                })
                return

            if path == "/tables":
                if method != "GET":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                doc = await asyncio.to_thread(tables.load_latest, self.out_dir)
                await self._send_json(writer, 200, {
                    "ok": True,
                    "captured_at": (doc or {}).get("capturedAt"),
                    "tables": (doc or {}).get("tables") or [],
                })
                return

            if path == "/dish-orders":
                if method != "GET":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                code = (query.get("code", [""])[0] or "").strip()
                days_raw = query.get("days", ["30"])[0]
                orders = await asyncio.to_thread(dish_orders.find, self.out_dir, code, int(days_raw) if days_raw.isdigit() else 30)
                await self._send_json(writer, 200, {"ok": True, "orders": orders})
                return

            if path == "/trigger/today":
                if method != "POST":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                if self.waiting_login:
                    await self._send_json(writer, 503, {
                        "ok": False,
                        "error": "waiting_login",
                        "message": "美团管家未登录，正在等待人工登录。",
                    })
                    return
                wait = _truthy(query.get("wait", ["0"])[0])
                force = _truthy(query.get("force", ["0"])[0])
                full_day = _truthy(query.get("full_day", ["0"])[0])
                fut = self.queue(force=force, full_day=full_day)
                if not wait:
                    await self._send_json(writer, 202, {
                        "ok": True,
                        "status": "queued",
                        "force": force,
                        "full_day": full_day,
                        "round_running": self.round_running,
                    })
                    return
                try:
                    summary = await asyncio.wait_for(asyncio.shield(fut), timeout=self.wait_timeout)
                except TimeoutError:
                    await self._send_json(writer, 504, {
                        "ok": False,
                        "error": "timeout",
                        "message": "触发已入队或正在执行，等待结果超时。",
                    })
                    return
                status = 503 if summary.get("error") == "need_login" else 200
                await self._send_json(writer, status, summary)
                return

            if path == "/trigger/dish-out-stock-sync":
                if method != "POST":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                if self.waiting_login:
                    await self._send_json(writer, 503, {
                        "ok": False,
                        "error": "waiting_login",
                        "message": "美团管家未登录，正在等待人工登录。",
                    })
                    return
                wait = _truthy(query.get("wait", ["0"])[0])
                days_raw = (query.get("days", [""])[0] or "").strip()
                days_val = int(days_raw) if days_raw.isdigit() and int(days_raw) > 0 else None
                fut = self.queue_dish_out_stock_realtime(days=days_val)
                if not wait:
                    await self._send_json(writer, 202, {
                        "ok": True,
                        "status": "queued",
                        "days": days_val,
                        "round_running": self.round_running,
                    })
                    return
                try:
                    summary = await asyncio.wait_for(asyncio.shield(fut), timeout=self.wait_timeout)
                except TimeoutError:
                    await self._send_json(writer, 504, {
                        "ok": False,
                        "error": "timeout",
                        "message": "菜品沽清实时同步已入队或正在执行，等待结果超时。",
                    })
                    return
                status = 503 if summary.get("error") == "need_login" else 200
                await self._send_json(writer, status, summary)
                return

            if path == "/trigger/dish-out-stock":
                if method != "POST":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                if self.waiting_login:
                    await self._send_json(writer, 503, {
                        "ok": False,
                        "error": "waiting_login",
                        "message": "美团管家未登录，正在等待人工登录。",
                    })
                    return
                wait = _truthy(query.get("wait", ["0"])[0])
                force = _truthy(query.get("force", ["0"])[0])
                stat_date = (query.get("date", [""])[0] or "").strip() or None
                fut = self.queue_dish_out_stock(stat_date=stat_date, force=force)
                if not wait:
                    await self._send_json(writer, 202, {
                        "ok": True,
                        "status": "queued",
                        "date": stat_date,
                        "force": force,
                        "round_running": self.round_running,
                    })
                    return
                try:
                    summary = await asyncio.wait_for(asyncio.shield(fut), timeout=self.wait_timeout)
                except TimeoutError:
                    await self._send_json(writer, 504, {
                        "ok": False,
                        "error": "timeout",
                        "message": "菜品沽清抓取已入队或正在执行，等待结果超时。",
                    })
                    return
                status = 503 if summary.get("error") == "need_login" else 200
                await self._send_json(writer, status, summary)
                return

            if path == "/trigger/dish-out-stock-sync":
                if method != "POST":
                    await self._send_json(writer, 405, {"ok": False, "error": "method_not_allowed"})
                    return
                if self.waiting_login:
                    await self._send_json(writer, 503, {
                        "ok": False,
                        "error": "waiting_login",
                        "message": "美团管家未登录，正在等待人工登录。",
                    })
                    return
                wait = _truthy(query.get("wait", ["0"])[0])
                days_raw = (query.get("days", [""])[0] or "").strip()
                days_val = int(days_raw) if days_raw.isdigit() and int(days_raw) > 0 else None
                fut = self.queue_dish_out_stock_realtime(days=days_val)
                if not wait:
                    await self._send_json(writer, 202, {
                        "ok": True,
                        "status": "queued",
                        "days": days_val,
                        "round_running": self.round_running,
                    })
                    return
                try:
                    summary = await asyncio.wait_for(asyncio.shield(fut), timeout=self.wait_timeout)
                except TimeoutError:
                    await self._send_json(writer, 504, {
                        "ok": False,
                        "error": "timeout",
                        "message": "菜品沽清实时同步已入队或正在执行，等待结果超时。",
                    })
                    return
                status = 503 if summary.get("error") == "need_login" else 200
                await self._send_json(writer, status, summary)
                return

            await self._send_json(writer, 404, {"ok": False, "error": "not_found"})
        except Exception as e:
            log.warning("处理触发请求出错：%r", e)
        finally:
            try:
                writer.close()
                await writer.wait_closed()
            except Exception:
                pass

    @staticmethod
    async def _send_json(writer: asyncio.StreamWriter, status_code: int, payload: dict[str, Any]) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        phrase = HTTPStatus(status_code).phrase
        head = (
            f"HTTP/1.1 {status_code} {phrase}\r\n"
            "Content-Type: application/json; charset=utf-8\r\n"
            f"Content-Length: {len(body)}\r\n"
            "Connection: close\r\n"
            "\r\n"
        ).encode("ascii")
        writer.write(head + body)
        await writer.drain()


def send_trigger(config: Config, force: bool = False, wait: bool = True,
                 status_only: bool = False, timeout: float = DEFAULT_WAIT_TIMEOUT + 10) -> tuple[int, dict[str, Any]]:
    """命令行向常驻服务的 trigger_port 发送请求，返回 (HTTP 状态码, JSON 字典)。"""
    if not config.trigger_port:
        raise RuntimeError("配置里没有开启 trigger_port，请先在 collector.json 设置 trigger_port（如 9223）。")
    host = "127.0.0.1" if config.trigger_host in ("0.0.0.0", "::", "") else config.trigger_host
    if status_only:
        url = f"http://{host}:{config.trigger_port}/status"
        method = "GET"
    else:
        qs = urllib.parse.urlencode({"wait": "1" if wait else "0", "force": "1" if force else "0"})
        url = f"http://{host}:{config.trigger_port}/trigger/today?{qs}"
        method = "POST"
    headers = {}
    if config.trigger_token:
        headers["X-Trigger-Token"] = config.trigger_token
    req = urllib.request.Request(url, data=b"" if method == "POST" else None, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            return e.code, json.loads(raw)
        except ValueError:
            return e.code, {"ok": False, "error": f"http_{e.code}", "body": raw}
