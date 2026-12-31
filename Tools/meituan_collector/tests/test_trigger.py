"""触发接口与仅抓今天模式的单元测试。"""

import asyncio
import json
import tempfile
import unittest
import urllib.error
import urllib.request
from datetime import date, timedelta
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector.orders import OrderCollector, RoundResult
from meituan_collector.trigger import TriggerServer, send_trigger


def _http(url: str, method: str = "GET", headers: dict[str, str] | None = None) -> tuple[int, dict]:
    req = urllib.request.Request(url, data=b"" if method == "POST" else None, headers=headers or {}, method=method)
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read().decode("utf-8"))


class TriggerServerTest(unittest.IsolatedAsyncioTestCase):
    def test_non_loopback_requires_token(self):
        with self.assertRaises(ValueError):
            TriggerServer("0.0.0.0", 0, token=None)

    async def test_auth_status_async_and_sync_trigger(self):
        srv = TriggerServer("127.0.0.1", 0, token="secret-123", wait_timeout=5.0)
        await srv.start()
        try:
            base = f"http://127.0.0.1:{srv.bound_port}"

            # 1. Missing / wrong token -> 401
            code, body = await asyncio.to_thread(_http, f"{base}/status")
            self.assertEqual(code, 401)
            self.assertEqual(body["error"], "unauthorized")

            code, body = await asyncio.to_thread(_http, f"{base}/status", headers={"X-Trigger-Token": "wrong"})
            self.assertEqual(code, 401)

            # 2. Valid GET /status -> 200 (also tests Bearer auth)
            code, body = await asyncio.to_thread(
                _http, f"{base}/status", headers={"Authorization": "Bearer secret-123"})
            self.assertEqual(code, 200)
            self.assertTrue(body["ok"])
            self.assertFalse(body["pending_trigger"])

            # 3. Async POST /trigger/today -> 202 and coalescing
            code, body = await asyncio.to_thread(
                _http, f"{base}/trigger/today", method="POST", headers={"X-Trigger-Token": "secret-123"})
            self.assertEqual(code, 202)
            self.assertEqual(body["status"], "queued")
            self.assertFalse(body["force"])

            code, body = await asyncio.to_thread(
                _http, f"{base}/trigger/today?force=1", method="POST", headers={"X-Trigger-Token": "secret-123"})
            self.assertEqual(code, 202)
            self.assertTrue(body["force"])

            has_trig, trig_force, waiters = srv.pop_pending()
            self.assertTrue(has_trig)
            self.assertTrue(trig_force)
            self.assertEqual(len(waiters), 2)
            srv.finish(waiters, {"ok": True, "orders": 4})

            # 4. Sync wait=1 via send_trigger helper -> 200 with summary
            cfg = config_mod.Config(trigger_host="127.0.0.1", trigger_port=srv.bound_port, trigger_token="secret-123")
            client_task = asyncio.create_task(asyncio.to_thread(send_trigger, cfg, True, True, False, 5.0))
            await asyncio.wait_for(srv.wakeup.wait(), timeout=2.0)

            has_trig, trig_force, waiters2 = srv.pop_pending()
            self.assertTrue(has_trig)
            self.assertTrue(trig_force)
            self.assertEqual(len(waiters2), 1)

            # Queue another request while in-flight; must NOT be resolved by waiters2 finish
            extra_fut = srv.queue(force=False)
            srv.finish(waiters2, {"ok": True, "days": ["2026-12-09"], "orders": 5})

            code, payload = await client_task
            self.assertEqual(code, 200)
            self.assertEqual(payload["orders"], 5)
            self.assertFalse(extra_fut.done())

            has_trig3, _, waiters3 = srv.pop_pending()
            self.assertTrue(has_trig3)
            srv.finish(waiters3, {"ok": True, "orders": 6})
            self.assertEqual((await extra_fut)["orders"], 6)
        finally:
            await srv.stop()

    async def test_older_scope_lists_only_orders_open_since_before_yesterday(self):
        import os
        from datetime import datetime
        from meituan_collector.trigger import BEIJING
        with tempfile.TemporaryDirectory() as d:
            root = Path(d) / "orders"
            day = lambda n: (datetime.now(BEIJING).date() - timedelta(days=n)).isoformat()

            def write(days_ago: int, no: str, status: int = 200, table: str = "【散1】", at: int = 0, mtime: int = 1000):
                f = root / day(days_ago) / f"店内_{no}.json"
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_text(json.dumps({"kind": "店内", "detail": {"orderBase": {
                    "orderNo": no, "status": status, "tableName": table, "orderTime": at}}}, ensure_ascii=False), encoding="utf-8")
                os.utime(f, (mtime, mtime))

            write(0, "TODAY"); write(1, "YESTERDAY")
            write(2, "OLD2", at=2); write(9, "OLD9", at=1)
            write(3, "PAID", status=300); write(3, "OTHER", table="【厅4】")
            write(5, "MOVED"); write(4, "MOVED", status=300, mtime=2000)  # 旧目录那份没删掉

            srv = TriggerServer("127.0.0.1", 0, out_dir=Path(d))
            await srv.start()
            try:
                async def ask(extra: str) -> tuple[str, list[str]]:
                    q = urllib.parse.urlencode({"table": "散1"})
                    _, body = await asyncio.to_thread(_http, f"http://127.0.0.1:{srv.bound_port}/unpaid?{q}{extra}")
                    return body["scope"], [o["order_no"] for o in body["orders"]]

                self.assertEqual(await ask("&scope=older"), ("older", ["OLD2", "OLD9"]))
                self.assertEqual(sorted((await ask(""))[1]), ["TODAY", "YESTERDAY"])  # KDS 用的这份不能混进旧单
                write(2, "OLD2", status=300, mtime=3000)
                write(3, "PAID", at=5, mtime=3000)  # 反结账后又成了未结
                self.assertEqual((await ask("&scope=older"))[1], ["PAID", "OLD9"])
            finally:
                await srv.stop()

    async def test_unpaid_endpoint_filters_and_normalizes_table(self):
        from datetime import datetime
        from meituan_collector.trigger import BEIJING
        with tempfile.TemporaryDirectory() as d:
            out_dir = Path(d)
            today_str = datetime.now(BEIJING).date().isoformat()
            yest_str = (datetime.now(BEIJING).date() - timedelta(days=1)).isoformat()
            old_str = (datetime.now(BEIJING).date() - timedelta(days=3)).isoformat()
            (out_dir / "orders" / today_str).mkdir(parents=True)
            (out_dir / "orders" / yest_str).mkdir(parents=True)
            (out_dir / "orders" / old_str).mkdir(parents=True)

            def write_doc(day: str, fname: str, kind: str, status: int, table: str, order_no: str, order_time: int):
                doc = {
                    "kind": kind,
                    "version": 2,
                    "updatedAt": f"{day} 20:00:00",
                    "detail": {
                        "orderBase": {
                            "orderNo": order_no,
                            "status": status,
                            "statusName": "未结账" if status == 200 else "已结账",
                            "tableName": table,
                            "businessTime": day,
                            "orderTime": order_time,
                            "amount": 12000,
                            "receivable": 10000,
                            "discount": 2000,
                            "payed": 0,
                        },
                        "itemList": [{"name": "锅包肉", "count": 1.0, "price": 6500, "actualPrice": 6500, "totalPrice": 6500, "status": 2}],
                        "discountList": [],
                        "payList": [],
                    },
                }
                (out_dir / "orders" / day / fname).write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")

            write_doc(today_str, "店内_001.json", "店内", 200, "【厅2】", "MT001", 2000)
            write_doc(today_str, "店内_002.json", "店内", 300, "【厅2】", "MT002", 3000)
            write_doc(today_str, "外卖_003.json", "外卖", 200, "【厅2】", "MT003", 4000)
            write_doc(yest_str, "店内_004.json", "店内", 200, "厅 2", "MT004", 1000)
            write_doc(old_str, "店内_005.json", "店内", 200, "【厅2】", "MT005", 5000)

            srv = TriggerServer("127.0.0.1", 0, token="secret-123", out_dir=out_dir)
            srv.last_round = {"ok": True, "at": f"{today_str} 20:01:00"}
            srv.last_successful_round_at = f"{today_str}T20:01:00+08:00"
            await srv.start()
            try:
                base = f"http://127.0.0.1:{srv.bound_port}"
                q = urllib.parse.urlencode({"table": "厅2"})
                code, _ = await asyncio.to_thread(_http, f"{base}/unpaid?{q}")
                self.assertEqual(code, 401)

                code, body = await asyncio.to_thread(
                    _http, f"{base}/unpaid?{q}", headers={"X-Trigger-Token": "secret-123"})
                self.assertEqual(code, 200)
                self.assertTrue(body["ok"])
                self.assertEqual(body["normalized_table"], "厅2")
                self.assertEqual(body["last_round_at"], f"{today_str} 20:01:00")
                self.assertEqual([o["order_no"] for o in body["orders"]], ["MT001", "MT004"])
                self.assertEqual(body["orders"][0]["detail"]["itemList"][0]["name"], "锅包肉")
                self.assertTrue(body["last_round_ok"])
                self.assertEqual(body["last_successful_round_at"], f"{today_str}T20:01:00+08:00")

                srv.last_round = {"ok": False, "at": f"{today_str} 20:02:00"}
                code, body = await asyncio.to_thread(
                    _http, f"{base}/unpaid?{q}", headers={"X-Trigger-Token": "secret-123"})
                self.assertEqual(code, 200)
                self.assertFalse(body["last_round_ok"])
                self.assertEqual(body["last_successful_round_at"], f"{today_str}T20:01:00+08:00")
            finally:
                await srv.stop()
