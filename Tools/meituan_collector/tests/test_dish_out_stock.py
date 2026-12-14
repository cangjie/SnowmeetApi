import asyncio
import json
import sys
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import AsyncMock
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from meituan_collector import dish_out_stock
from meituan_collector.browser import Captured
from meituan_collector.config import Config
from meituan_collector.trigger import TriggerServer

BEIJING = timezone(timedelta(hours=8))


class DishOutStockTest(unittest.TestCase):
    def test_range_picker_retries_clamped_start_after_end_is_updated(self):
        start = datetime(2026, 12, 14, 9, 0, 0, tzinfo=BEIJING)
        end = datetime(2026, 12, 14, 10, 0, 0, tzinfo=BEIJING)
        frame = SimpleNamespace(evaluate=AsyncMock(side_effect=[
            True,
            {"start": "2026/12/13 08:59:59", "end": "2026/12/14 10:00:00"},
            None,
            None,
            {"start": "2026/12/14 09:00:00", "end": "2026/12/14 10:00:00"},
        ]))
        session = SimpleNamespace(page=SimpleNamespace(wait_for_timeout=AsyncMock()))
        collector = dish_out_stock.DishOutStockCollector(session)
        collector._pick_one_datetime = AsyncMock()
        asyncio.run(collector._set_date_range(frame, start, end))
        self.assertEqual([call.args[1] for call in collector._pick_one_datetime.await_args_list], [start, end, start])

    def test_window_for_date_cross_month_and_year(self):
        s1, e1 = dish_out_stock.window_for_date(date(2026, 3, 1))
        self.assertEqual(s1.strftime("%Y-%m-%d %H:%M:%S"), "2026-02-28 09:00:00")
        self.assertEqual(e1.strftime("%Y-%m-%d %H:%M:%S"), "2026-03-01 08:59:59")

        s2, e2 = dish_out_stock.window_for_date(date(2027, 1, 1))
        self.assertEqual(s2.strftime("%Y-%m-%d %H:%M:%S"), "2026-12-31 09:00:00")
        self.assertEqual(e2.strftime("%Y-%m-%d %H:%M:%S"), "2027-01-01 08:59:59")

    def test_default_stat_date_boundary(self):
        self.assertEqual(
            dish_out_stock.default_stat_date(datetime(2026, 12, 14, 8, 59, 59, tzinfo=BEIJING)),
            date(2026, 12, 13),
        )
        self.assertEqual(
            dish_out_stock.default_stat_date(datetime(2026, 12, 14, 9, 0, 0, tzinfo=BEIJING)),
            date(2026, 12, 14),
        )

    def test_is_due_schedule_and_cooldown(self):
        with tempfile.TemporaryDirectory() as d:
            out = Path(d)
            # Before 09:00 -> not due
            self.assertIsNone(dish_out_stock.is_due(out, datetime(2026, 12, 14, 8, 59, tzinfo=BEIJING)))
            # At 09:00 -> due
            self.assertEqual(
                dish_out_stock.is_due(out, datetime(2026, 12, 14, 9, 0, tzinfo=BEIJING)),
                date(2026, 12, 14),
            )
            # Failed attempt -> cooldown 600s
            dish_out_stock.mark_state(
                out, date(2026, 12, 14), captured=False, synced=False, error="net_err",
                now=datetime(2026, 12, 14, 9, 1, 0, tzinfo=BEIJING),
            )
            self.assertIsNone(dish_out_stock.is_due(out, datetime(2026, 12, 14, 9, 5, 0, tzinfo=BEIJING)))
            self.assertEqual(
                dish_out_stock.is_due(out, datetime(2026, 12, 14, 9, 12, 0, tzinfo=BEIJING)),
                date(2026, 12, 14),
            )
            # Synced -> not due again today
            dish_out_stock.mark_state(
                out, date(2026, 12, 14), captured=True, synced=True, count=22,
                now=datetime(2026, 12, 14, 9, 12, 30, tzinfo=BEIJING),
            )
            self.assertIsNone(dish_out_stock.is_due(out, datetime(2026, 12, 14, 15, 0, 0, tzinfo=BEIJING)))

    def test_matches_query_response_filters_only_field_map_and_time(self):
        s, e = dish_out_stock.window_for_date(date(2026, 12, 14))
        s_ts, e_ts = int(s.timestamp()), int(e.timestamp())

        def mk(post_dict):
            return Captured(
                datetime.now(), "POST",
                "https://pos.meituan.com/web/api/v2/bi/runtime/query/graph",
                json.dumps(post_dict), 200, {},
            )

        base = {
            "modelName": "querySpuNameStockOut",
            "pageNo": 1,
            "globalFilterList": [{
                "type": "date",
                "fieldName": "stockOutTime",
                "value": json.dumps({"startDate": s_ts, "endDate": e_ts}),
            }],
        }
        self.assertTrue(dish_out_stock.matches_query_response(mk(base), s_ts, e_ts, 1))
        self.assertFalse(dish_out_stock.matches_query_response(mk({**base, "onlyFieldMap": True}), s_ts, e_ts, 1))
        self.assertFalse(dish_out_stock.matches_query_response(mk(base), s_ts, e_ts, 2))
        self.assertFalse(dish_out_stock.matches_query_response(mk({**base, "modelName": "other"}), s_ts, e_ts, 1))

    def test_normalize_items_and_sync(self):
        items = dish_out_stock.normalize_items([
            {
                "spuId": "11037050172",
                "spuName": "朝日听",
                "channelName": "收银点餐/店内菜品",
                "firstCategoryName": "酒水",
                "stockOutDeductCnt": {"targetNum": 7, "targetStr": "7"},
                "stockOutRefundCnt": {"targetNum": 4, "targetStr": "4"},
                "stockOutCnt": {"targetNum": 0, "targetStr": "0"},
            },
            {"spuId": "", "spuName": "invalid"},
        ])
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0]["dish_code"], "11037050172")
        self.assertEqual(items[0]["deduct_qty"], 7.0)
        self.assertEqual(items[0]["return_qty"], 4.0)
        self.assertEqual(items[0]["out_stock_count"], 0)

        cfg = Config(server_url="https://mini.snowmeet.top", server_token="tok")
        res = dish_out_stock.sync_dish_out_stock(
            cfg, {"stat_date": "2026-12-14", "items": items},
            request_fn=lambda c, m, a, b, timeout=30: (200, json.dumps({"code": 0, "data": {"inserted": 1, "total_saved": 1}})),
        )
        self.assertEqual(res["inserted"], 1)

        with self.assertRaises(RuntimeError):
            dish_out_stock.sync_dish_out_stock(
                cfg, {"stat_date": "2026-12-14", "items": items},
                request_fn=lambda c, m, a, b, timeout=30: (500, "err"),
            )


class DishOutStockTriggerTest(unittest.IsolatedAsyncioTestCase):
    async def test_trigger_server_dish_out_stock_endpoint(self):
        srv = TriggerServer("127.0.0.1", 0)
        await srv.start()
        try:
            reader, writer = await asyncio.open_connection("127.0.0.1", srv.bound_port)
            writer.write(b"POST /trigger/dish-out-stock?wait=0&date=2026-12-14&force=1 HTTP/1.1\r\nHost: localhost\r\n\r\n")
            await writer.drain()
            raw = await reader.read()
            writer.close()
            body = json.loads(raw.split(b"\r\n\r\n", 1)[1].decode("utf-8"))
            self.assertTrue(body["ok"])
            self.assertEqual(body["date"], "2026-12-14")
            self.assertTrue(body["force"])
            has_dish, d_str, force, waiters = srv.pop_pending_dish_out_stock()
            self.assertTrue(has_dish)
            self.assertEqual(d_str, "2026-12-14")
            self.assertTrue(force)
            srv.finish_dish_out_stock(waiters, {"ok": True, "count": 22})

            reader2, writer2 = await asyncio.open_connection("127.0.0.1", srv.bound_port)
            writer2.write(b"POST /trigger/dish-out-stock-sync?wait=0&days=14 HTTP/1.1\r\nHost: localhost\r\n\r\n")
            await writer2.drain()
            raw2 = await reader2.read()
            writer2.close()
            body2 = json.loads(raw2.split(b"\r\n\r\n", 1)[1].decode("utf-8"))
            self.assertTrue(body2["ok"])
            self.assertEqual(body2["days"], 14)
            has_rt, rt_days, rt_waiters = srv.pop_pending_dish_out_stock_realtime()
            self.assertTrue(has_rt)
            self.assertEqual(rt_days, 14)
            srv.finish_dish_out_stock_realtime(rt_waiters, {"ok": True})
        finally:
            await srv.stop()


class DishOutStockRealtimeTest(unittest.TestCase):
    def test_split_intervals_for_ops_daily_and_anchor_boundaries(self):
        s = datetime(2026, 12, 13, 18, 0, 0, tzinfo=BEIJING)
        e = datetime(2026, 12, 14, 18, 30, 0, tzinfo=BEIJING)
        ops = [
            datetime(2026, 12, 14, 17, 2, 11, tzinfo=BEIJING),
            datetime(2026, 12, 14, 17, 2, 11, tzinfo=BEIJING),
            datetime(2026, 12, 14, 17, 4, 9, tzinfo=BEIJING),
        ]
        slices = dish_out_stock.split_intervals_for_ops(s, e, ops)
        self.assertEqual(len(slices), 4)
        self.assertEqual((slices[0][0].strftime("%m-%d %H:%M:%S"), slices[0][1].strftime("%m-%d %H:%M:%S"), slices[0][2]), ("12-13 18:00:00", "12-14 08:59:59", False))
        self.assertEqual((slices[1][0].strftime("%m-%d %H:%M:%S"), slices[1][1].strftime("%m-%d %H:%M:%S"), slices[1][2]), ("12-14 09:00:00", "12-14 17:02:10", False))
        self.assertEqual((slices[2][0].strftime("%m-%d %H:%M:%S"), slices[2][1].strftime("%m-%d %H:%M:%S"), slices[2][2]), ("12-14 17:02:11", "12-14 17:04:08", True))
        self.assertEqual((slices[3][0].strftime("%m-%d %H:%M:%S"), slices[3][1].strftime("%m-%d %H:%M:%S"), slices[3][2]), ("12-14 17:04:09", "12-14 18:30:00", True))

    def test_normalize_ops_and_realtime_due(self):
        ops = dish_out_stock.normalize_ops([
            {"spuId": "1", "spuName": "可乐", "channelName": "店内", "firstCategoryName": "饮料", "unitName": "听", "planTypeNameShow": "按总数设置", "stockOutNum": {"targetNum": 24}, "stockOutTime": "2026-12-14 17:02:11", "stockOutName": "收银员"},
            {"spuId": "2", "spuName": "油边", "channelName": "店内", "firstCategoryName": "烧烤", "unitName": "串", "planTypeNameShow": "取消-按总数设置", "stockOutTime": "2026-12-14 16:57:55", "stockOutName": "收银员"},
        ])
        self.assertEqual(len(ops), 2)
        self.assertEqual(ops[0]["set_qty"], 24.0)
        self.assertIsNone(ops[1]["set_qty"])

        with tempfile.TemporaryDirectory() as d:
            out = Path(d)
            self.assertTrue(dish_out_stock.is_realtime_due(out, True, datetime(2026, 12, 14, 17, 0, 0, tzinfo=BEIJING)))
            dish_out_stock.mark_realtime_state(out, last_window_end=datetime(2026, 12, 14, 17, 0, 0, tzinfo=BEIJING), now=datetime(2026, 12, 14, 17, 0, 0, tzinfo=BEIJING))
            self.assertFalse(dish_out_stock.is_realtime_due(out, True, datetime(2026, 12, 14, 17, 4, 0, tzinfo=BEIJING)))
            self.assertTrue(dish_out_stock.is_realtime_due(out, True, datetime(2026, 12, 14, 17, 5, 0, tzinfo=BEIJING)))
            self.assertFalse(dish_out_stock.is_realtime_due(out, False, datetime(2026, 12, 14, 17, 10, 0, tzinfo=BEIJING)))
            self.assertTrue(dish_out_stock.is_realtime_due(out, False, datetime(2026, 12, 14, 17, 15, 0, tzinfo=BEIJING)))


if __name__ == "__main__":
    unittest.main()
