"""桌台名单：翻页抓全、没抓全沿用上一份、每天一次、触发服务返回最近一份。"""

import asyncio
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from meituan_collector import serve, tables
from meituan_collector.storage import write_json
from meituan_collector.trigger import TriggerServer
from tests.test_trigger import _http


def _body(names, total, pages):
    return {"code": 0, "data": {"page": {"totalCount": total, "totalPageSize": pages},
                                "tables": [{"id": n, "name": n, "areaName": "【大厅】", "pinyin": "T", "seats": 4} for n in names]}}


class FakeSession:
    def __init__(self, out, body):
        async def goto(*_, **__):
            return None
        self.config = SimpleNamespace(out=out)
        self.page = SimpleNamespace(goto=goto)
        self.body = body

    async def capture_during(self, action, *_):
        await action()
        return SimpleNamespace(body=self.body)


class TablesTest(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.out = Path(self._tmp.name)
        tables._last_attempt = None

    async def _run(self, next_page):
        async def click(*_):
            return next_page
        with mock.patch.object(tables, "click_next_page", click):
            return await tables.TableCollector(FakeSession(self.out, _body(["【厅1】", "【厅2】"], 3, 2))).run()

    async def test_reads_all_pages_once_a_day(self):
        self.assertTrue(tables.is_due(self.out))
        n, warnings = await self._run(SimpleNamespace(body=_body(["前门冷柜"], 3, 2)))
        self.assertEqual((n, warnings), (3, []))
        self.assertEqual([t["name"] for t in tables.load_latest(self.out)["tables"]], ["【厅1】", "【厅2】", "前门冷柜"])
        self.assertFalse(tables.is_due(self.out))

    async def test_incomplete_keeps_previous_and_cools_down(self):
        write_json(self.out / "tables" / "tables_2026-01-01.json", {"capturedAt": "x", "tables": [{"id": 1, "name": "旧"}]})
        n, warnings = await self._run(None)
        self.assertEqual(n, 0)
        self.assertIn("沿用上一份", warnings[0])
        self.assertEqual(tables.load_latest(self.out)["tables"][0]["name"], "旧")
        self.assertFalse(tables.is_due(self.out))  # 半小时内不重试
        tables._last_attempt -= tables.RETRY_COOLDOWN_SECONDS
        self.assertTrue(tables.is_due(self.out))

    async def test_only_scheduled_rounds_capture(self):
        calls = []

        class FakeTables:
            def __init__(self, _): pass
            async def run(self):
                calls.append(1)
                return 0, []

        class FakeCatalog:
            def __init__(self, _): self.today_file = SimpleNamespace(exists=lambda: True)

        class FakeOrders:
            async def run_once(self, **_):
                return SimpleNamespace(days=[], backfill_days=[], orders=0, details_fetched=0, details_skipped=0,
                                       changed=0, refunds_seen=0, backfill_pending=0, warnings=[])
        session = SimpleNamespace(config=SimpleNamespace(out=self.out))
        with mock.patch.object(tables, "TableCollector", FakeTables), mock.patch.object(serve, "DishCatalogCollector", FakeCatalog):
            await serve.run_round(session, FakeOrders(), today_only=True)
            self.assertEqual(len(calls), 0)
            await serve.run_round(session, FakeOrders())
            self.assertEqual(len(calls), 1)

    async def test_endpoint(self):
        srv = TriggerServer("127.0.0.1", 0, token="t", out_dir=self.out)
        await srv.start()
        try:
            url = f"http://127.0.0.1:{srv.bound_port}/tables"
            self.assertEqual((await asyncio.to_thread(_http, url))[0], 401)
            get = lambda: asyncio.to_thread(_http, url, headers={"X-Trigger-Token": "t"})
            self.assertEqual((await get())[1]["tables"], [])
            write_json(tables.today_file(self.out), {"capturedAt": "2026-12-20 15:00:00", "tables": [{"id": 1, "name": "【厅1】"}]})
            code, body = await get()
            self.assertEqual((code, body["captured_at"], body["tables"][0]["name"]), (200, "2026-12-20 15:00:00", "【厅1】"))
        finally:
            await srv.stop()


if __name__ == "__main__":
    unittest.main()
