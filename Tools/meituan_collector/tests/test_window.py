"""按下单时间的抓取窗口（用户 2026-12-11 定）：

- 窗口从最近一个营业开始时刻（15:00）到现在：没过零点抓今天 15:00 起下的单，过了零点抓昨天 15:00 起下的单；
- 定时只在 15:00～04:00 每分钟抓一轮，04:00 后停；服务器 API 触发随时立即抓（同一窗口，只抓店内）；
- 每天进入抓取时段的第一轮（定时轮次），先把前一晚（昨天 15:00～今天 04:00）完整复查一遍，
  接住夜里和上午才发生的退款、改单（用户选的方案）。
"""

import tempfile
import unittest
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector.heartbeat import RoundState, build_payload
from meituan_collector.orders import OrderCollector, RoundResult

BEIJING = timezone(timedelta(hours=8))


def ms(dt: datetime) -> int:
    return int(dt.replace(tzinfo=BEIJING).timestamp() * 1000)


def biz() -> config_mod.Config:
    return config_mod.Config(active_hours="15:00-04:00")


class WindowMathTest(unittest.TestCase):
    def test_window_start_is_latest_opening(self):
        cfg = biz()
        self.assertEqual(cfg.window_start(datetime(2026, 12, 11, 15, 0)), datetime(2026, 12, 11, 15, 0))
        self.assertEqual(cfg.window_start(datetime(2026, 12, 11, 20, 0)), datetime(2026, 12, 11, 15, 0))
        self.assertEqual(cfg.window_start(datetime(2026, 12, 11, 23, 59)), datetime(2026, 12, 11, 15, 0))
        # 过了零点：从昨天 15:00 起
        self.assertEqual(cfg.window_start(datetime(2026, 12, 12, 0, 0)), datetime(2026, 12, 11, 15, 0))
        self.assertEqual(cfg.window_start(datetime(2026, 12, 12, 3, 59)), datetime(2026, 12, 11, 15, 0))
        # 白天（04:00～15:00）触发：仍是昨天 15:00 起
        self.assertEqual(cfg.window_start(datetime(2026, 12, 12, 10, 0)), datetime(2026, 12, 11, 15, 0))
        self.assertEqual(cfg.window_start(datetime(2026, 12, 12, 14, 59)), datetime(2026, 12, 11, 15, 0))

    def test_window_end_for_cross_midnight_and_same_day(self):
        self.assertEqual(biz().window_end_for(datetime(2026, 12, 11, 15, 0)), datetime(2026, 12, 12, 4, 0))
        day = config_mod.Config(active_hours="08:00-22:00")
        self.assertEqual(day.window_end_for(datetime(2026, 12, 11, 8, 0)), datetime(2026, 12, 11, 22, 0))
        till_midnight = config_mod.Config(active_hours="06:00-24:00")
        self.assertEqual(till_midnight.window_end_for(datetime(2026, 12, 11, 6, 0)), datetime(2026, 12, 12, 0, 0))

    def test_active_hours_still_stop_at_four(self):
        cfg = biz()
        self.assertTrue(cfg.is_active_now(datetime(2026, 12, 12, 3, 59)))
        self.assertFalse(cfg.is_active_now(datetime(2026, 12, 12, 4, 0)))
        self.assertFalse(cfg.is_active_now(datetime(2026, 12, 12, 14, 59)))
        self.assertTrue(cfg.is_active_now(datetime(2026, 12, 12, 15, 0)))


def _item(order_no: str, at: datetime | None, business: str = "2026/12/11", status: int = 300) -> dict:
    ob = {"id": f"id-{order_no}", "orderNo": order_no, "businessTime": business, "status": status}
    if at is not None:
        ob["orderTime"] = ms(at)
    return {"orderBase": ob}


class FakeCollector:
    """把浏览器操作换成假数据：记录查了哪些列表、哪些退款日、处理了哪些单。"""

    def __init__(self, tmp: str, lists: dict[str, list[dict]] | None = None):
        cfg = biz()
        cfg.output_dir = "out"
        cfg.config_dir = Path(tmp)
        self.collector = OrderCollector(SimpleNamespace(config=cfg, listeners=[]))
        self.lists = lists or {}
        self.list_calls: list[tuple[str, date, date]] = []
        self.refund_days: list[date] = []
        self.processed: list[tuple[str, str, bool]] = []
        c = self.collector

        async def fake_fetch_list(kind, page_url, list_api, day, warnings, end_day=None):
            self.list_calls.append((kind, day, end_day or day))
            return list(self.lists.get(kind, [])), True

        async def fake_fetch_refund_list(day, warnings):
            self.refund_days.append(day)
            return [], True

        async def fake_process_order(kind, order_id, order_no, business_date, item, force, result):
            self.processed.append((kind, order_no, force))
            return {}

        c._fetch_list = fake_fetch_list  # type: ignore[method-assign]
        c._fetch_refund_list = fake_fetch_refund_list  # type: ignore[method-assign]
        c._process_order = fake_process_order  # type: ignore[method-assign]


class CheckWindowTest(unittest.IsolatedAsyncioTestCase):
    async def test_evening_queries_today_and_keeps_orders_placed_since_15(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("lunch", datetime(2026, 12, 11, 13, 30)),
                _item("dinner", datetime(2026, 12, 11, 18, 5)),
            ]})
            now = datetime(2026, 12, 11, 20, 0)
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 15, 0), None, False, r, now=now)

            day = date(2026, 12, 11)
            self.assertEqual(f.list_calls, [("店内", day, day), ("外卖", day, day), ("外卖自营", day, day)])
            self.assertEqual([p[1] for p in f.processed], ["dinner"])
            self.assertEqual(r.orders, 1)
            self.assertEqual(f.refund_days, [day])
            self.assertIn("2026-12-11", r.days)

    async def test_after_midnight_queries_yesterday_to_today_in_one_range(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("noon-yesterday", datetime(2026, 12, 11, 13, 0)),
                _item("evening", datetime(2026, 12, 11, 21, 0)),
                _item("after-midnight", datetime(2026, 12, 12, 0, 40), business="2026/12/12"),
            ]})
            now = datetime(2026, 12, 12, 1, 30)
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 15, 0), None, False, r, now=now)

            y, t = date(2026, 12, 11), date(2026, 12, 12)
            self.assertEqual(f.list_calls, [("店内", y, t), ("外卖", y, t), ("外卖自营", y, t)])
            self.assertEqual([p[1] for p in f.processed], ["evening", "after-midnight"])
            self.assertEqual(f.refund_days, [y, t])
            # 同步到服务器按营业日目录，两天都要带上
            self.assertEqual(r.days, ["2026-12-11", "2026-12-12"])

    async def test_instore_only_after_midnight_skips_takeaway_and_refunds(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [_item("evening", datetime(2026, 12, 11, 21, 0))]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 15, 0), None, False, r,
                                            instore_only=True, now=datetime(2026, 12, 12, 1, 0))

            self.assertEqual(f.list_calls, [("店内", date(2026, 12, 11), date(2026, 12, 12))])
            self.assertEqual(f.refund_days, [])
            self.assertEqual([p[1] for p in f.processed], ["evening"])

    async def test_upper_bound_applies_when_window_has_an_end(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("night", datetime(2026, 12, 12, 3, 30)),
                _item("morning", datetime(2026, 12, 12, 5, 0)),
            ]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 15, 0), datetime(2026, 12, 12, 4, 0), True, r,
                                            now=datetime(2026, 12, 12, 15, 5))

            self.assertEqual(f.processed, [("店内", "night", True)])

    async def test_rows_without_order_time_are_kept(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [_item("88refund", None)]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 15, 0), None, False, r,
                                            now=datetime(2026, 12, 11, 20, 0))

            self.assertEqual([p[1] for p in f.processed], ["88refund"])

    async def test_summary_written_for_full_round_but_not_instore_only(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d)
            start = datetime(2026, 12, 11, 15, 0)
            summary = f.collector.out / "summary_2026-12-11.csv"
            await f.collector._check_window(start, None, False, RoundResult(), instore_only=True,
                                            now=datetime(2026, 12, 11, 20, 0))
            self.assertFalse(summary.exists())
            await f.collector._check_window(start, None, False, RoundResult(), now=datetime(2026, 12, 11, 20, 0))
            self.assertTrue(summary.exists())


class RunOnceWindowTest(unittest.IsolatedAsyncioTestCase):
    def _record_windows(self, collector: OrderCollector) -> list[tuple[datetime, datetime | None, bool, bool]]:
        calls: list[tuple[datetime, datetime | None, bool, bool]] = []

        async def fake_check_window(start, end, force, result, instore_only=False, now=None, collect_details=False):
            calls.append((start, end, force, instore_only))

        collector._check_window = fake_check_window  # type: ignore[method-assign]
        return calls

    async def test_first_scheduled_round_rechecks_previous_night_once(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d)
            calls = self._record_windows(f.collector)
            f.collector.last_full_refresh = 10**12  # 不让「定时全量刷新」干扰

            await f.collector.run_once(now=datetime(2026, 12, 12, 15, 1))
            await f.collector.run_once(now=datetime(2026, 12, 12, 15, 2))

            prev = (datetime(2026, 12, 11, 15, 0), datetime(2026, 12, 12, 4, 0), True, False)
            cur = (datetime(2026, 12, 12, 15, 0), None, False, False)
            self.assertEqual(calls, [prev, cur, cur])

            # 记在文件里：重启后同一天不再复查
            again = FakeCollector(d)
            again_calls = self._record_windows(again.collector)
            again.collector.last_full_refresh = 10**12
            await again.collector.run_once(now=datetime(2026, 12, 12, 16, 0))
            self.assertEqual(again_calls, [cur])

    async def test_trigger_round_never_rechecks_and_is_instore_only(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d)
            calls = self._record_windows(f.collector)

            await f.collector.run_once(today_only=True, instore_only=True, now=datetime(2026, 12, 12, 15, 1))
            await f.collector.run_once(today_only=True, instore_only=True, now=datetime(2026, 12, 13, 1, 0))
            await f.collector.run_once(today_only=True, instore_only=True, now=datetime(2026, 12, 13, 10, 0))

            self.assertEqual(calls, [
                (datetime(2026, 12, 12, 15, 0), None, False, True),
                (datetime(2026, 12, 12, 15, 0), None, False, True),  # 过了零点仍从前一天 15:00 抓
                (datetime(2026, 12, 12, 15, 0), None, False, True),  # 白天触发也一样
            ])

    async def test_no_backfill_or_seven_day_checks(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d)
            f.collector.last_full_refresh = 10**12
            res = await f.collector.run_once(now=datetime(2026, 12, 11, 20, 0))
            self.assertEqual(res.backfill_days, [])
            self.assertEqual(res.backfill_pending, 0)


class HeartbeatPauseTest(unittest.TestCase):
    def test_paused_reports_no_stale_round(self):
        state = RoundState(started_at=0.0)
        state.round_done(True, None, 0, now=100.0)
        state.set_active(False, now=200.0)
        p = build_payload(state, False, None, lambda s: s, now=100_000.0)
        self.assertEqual(p["status"], "ok")
        self.assertEqual(p["seconds_since_last_round"], 0)

    def test_resume_counts_from_window_opening_not_last_night(self):
        state = RoundState(started_at=0.0)
        state.round_done(True, None, 0, now=100.0)
        state.set_active(False, now=200.0)
        state.set_active(True, now=40_000.0)
        p = build_payload(state, False, None, lambda s: s, now=40_030.0)
        self.assertEqual(p["seconds_since_last_round"], 30)
        # 一直在抓取时段里：照常按上一轮算
        state.round_done(True, None, 0, now=40_050.0)
        state.set_active(True, now=40_060.0)
        p = build_payload(state, False, None, lambda s: s, now=40_100.0)
        self.assertEqual(p["seconds_since_last_round"], 50)


if __name__ == "__main__":
    unittest.main()
