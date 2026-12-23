from __future__ import annotations

import asyncio
import json
import tempfile
import unittest
from datetime import datetime
from pathlib import Path

from meituan_collector import dish_orders
from meituan_collector.trigger import TriggerServer

from .test_tables import _http

NOW = datetime(2026, 12, 23, 19, 45, tzinfo=dish_orders.BEIJING)


class DishOrdersTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.out = Path(tmp.name)

    def write(self, day, no, items, table="【卡2】", sub=""):
        path = self.out / "orders" / day / sub / f"店内_{no}.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps({"kind": "店内", "detail": {"orderBase": {"orderNo": no, "tableName": table}, "itemList": items}}), encoding="utf-8")

    def test_find(self):
        item = {"spuId": 101, "count": 2, "status": 2, "createdTime": 1, "modifyTime": 2, "name": "椰子水"}
        self.write("2026-12-23", "A", [item, {**item, "spuId": 1012}])
        self.write("2026-12-23", "A_v1", [item], sub="history")
        self.write("2026-12-22", "B", [{**item, "spuId": 1012}])
        self.write("2026-10-01", "C", [item])
        (self.out / "orders" / "2026-12-23" / "坏.json").write_text("101 {", encoding="utf-8")
        self.assertEqual(dish_orders.find(self.out, "101", 30, NOW), [
            {"order_no": "A", "table": "【卡2】", "items": [{"spuId": 101, "count": 2, "status": 2, "createdTime": 1, "modifyTime": 2}]}])
        self.assertEqual(dish_orders.find(self.out, "", 30, NOW), [])
        self.assertEqual(dish_orders.find(self.out / "none", "101", 30, NOW), [])

    async def test_endpoint(self):
        self.write(datetime.now(dish_orders.BEIJING).strftime("%Y-%m-%d"), "A", [{"spuId": 101, "count": 1}])
        srv = TriggerServer("127.0.0.1", 0, token="t", out_dir=self.out)
        await srv.start()
        try:
            url = f"http://127.0.0.1:{srv.bound_port}/dish-orders?code=101&days=30"
            self.assertEqual((await asyncio.to_thread(_http, url))[0], 401)
            code, body = await asyncio.to_thread(_http, url, headers={"X-Trigger-Token": "t"})
            self.assertEqual((code, [o["order_no"] for o in body["orders"]]), (200, ["A"]))
        finally:
            await srv.stop()


if __name__ == "__main__":
    unittest.main()
