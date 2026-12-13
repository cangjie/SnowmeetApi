import asyncio
import json
import sys
import tempfile
import unittest
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tests.test_orders_from_14 import FakeCollector, _item
from meituan_collector.trigger import TriggerServer


class OffHoursTriggerTest(unittest.IsolatedAsyncioTestCase):
    async def test_full_day_captures_early_orders_and_ignores_before_04(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("yesterday-late", datetime(2026, 12, 13, 3, 50)),
                _item("early-1315", datetime(2026, 12, 13, 13, 15)),
                _item("early-1345", datetime(2026, 12, 13, 13, 45)),
                _item("regular-1520", datetime(2026, 12, 13, 15, 20)),
            ]})
            await f.collector.run_once(
                today_only=True,
                instore_only=True,
                full_day=True,
                now=datetime(2026, 12, 13, 16, 0),
            )
            self.assertEqual([p[1] for p in f.processed], ["early-1315", "early-1345", "regular-1520"])

    async def test_off_hours_full_day_at_1350_uses_0400_window(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("yesterday-late", datetime(2026, 12, 13, 3, 50)),
                _item("early-1330", datetime(2026, 12, 13, 13, 30)),
            ]})
            await f.collector.run_once(
                today_only=True,
                instore_only=True,
                full_day=True,
                now=datetime(2026, 12, 13, 13, 50),
            )
            self.assertEqual([p[1] for p in f.processed], ["early-1330"])

    async def test_trigger_server_queues_full_day(self):
        srv = TriggerServer("127.0.0.1", 0)
        await srv.start()
        try:
            reader, writer = await asyncio.open_connection("127.0.0.1", srv.bound_port)
            writer.write(b"POST /trigger/today?wait=0&full_day=1 HTTP/1.1\r\nHost: localhost\r\n\r\n")
            await writer.drain()
            raw = await reader.read()
            writer.close()
            body = json.loads(raw.split(b"\r\n\r\n", 1)[1].decode("utf-8"))
            self.assertTrue(body["ok"])
            self.assertTrue(body["full_day"])
            has_trig, force, waiters = srv.pop_pending()
            self.assertTrue(has_trig)
            self.assertFalse(force)
            self.assertTrue(srv.last_popped_full_day)
            srv.finish(waiters, {"ok": True})
        finally:
            await srv.stop()


if __name__ == "__main__":
    unittest.main()
