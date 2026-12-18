"""14:00～15:00 下的单也算（用户 2026-12-12 定）：

营业时段（定时抓取）仍是 15:00～04:00，但按下单时间筛单从 14:00 起：
- 没过零点：今天 14:00 起下的单；过了零点：昨天 14:00 起；15:00 复查前一晚：昨天 14:00～今天 04:00；
- 未结账的单（还没有美团的营业日期）14:00 起下的归当天，不再按「15:00 起算」归到前一天——
  否则 14:30 开台、过了零点还没结账的单会落在前天的目录，按桌查未结账（只看今天、昨天两个目录）就查不到了。
"""

import tempfile
import unittest
from datetime import date, datetime

from meituan_collector.orders import ORDERS_FROM, RoundResult, orders_from
from tests.test_window import FakeCollector, _item


class OrdersFromTest(unittest.TestCase):
    def test_orders_count_from_10_of_the_opening_day(self):
        self.assertEqual(ORDERS_FROM, (10, 0))
        self.assertEqual(orders_from(datetime(2026, 12, 11, 10, 0)), datetime(2026, 12, 11, 10, 0))

    def test_never_later_than_the_window_start(self):
        # 万一营业开始改到 10:00 以前，就从营业开始算
        self.assertEqual(orders_from(datetime(2026, 12, 11, 9, 0)), datetime(2026, 12, 11, 9, 0))


class CheckWindowFrom14Test(unittest.IsolatedAsyncioTestCase):
    async def test_evening_keeps_orders_placed_since_10(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("early_morning", datetime(2026, 12, 11, 9, 59)),
                _item("lunch", datetime(2026, 12, 11, 10, 30)),
                _item("dinner", datetime(2026, 12, 11, 18, 5)),
            ]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 10, 0), None, False, r,
                                            now=datetime(2026, 12, 11, 20, 0))
            self.assertEqual([p[1] for p in f.processed], ["lunch", "dinner"])

    async def test_after_midnight_keeps_yesterday_from_10(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("morning", datetime(2026, 12, 11, 9, 0)),
                _item("early", datetime(2026, 12, 11, 10, 0)),
                _item("night", datetime(2026, 12, 12, 0, 40), business="2026/12/12"),
            ]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 10, 0), None, False, r, instore_only=True,
                                            now=datetime(2026, 12, 12, 1, 30))
            self.assertEqual(f.list_calls, [("店内", date(2026, 12, 11), date(2026, 12, 12))])
            self.assertEqual([p[1] for p in f.processed], ["early", "night"])

    async def test_night_recheck_window_also_from_10(self):
        with tempfile.TemporaryDirectory() as d:
            f = FakeCollector(d, {"店内": [
                _item("early", datetime(2026, 12, 11, 10, 20)),
                _item("night", datetime(2026, 12, 12, 3, 30)),
                _item("today-early", datetime(2026, 12, 12, 10, 10)),
            ]})
            r = RoundResult()
            await f.collector._check_window(datetime(2026, 12, 11, 10, 0), datetime(2026, 12, 12, 4, 0), True, r,
                                            now=datetime(2026, 12, 12, 10, 5))
            self.assertEqual([p[1] for p in f.processed], ["early", "night"])


class UnpaidOpeningDayTest(unittest.TestCase):
    def _day(self, placed: datetime) -> str:
        with tempfile.TemporaryDirectory() as d:
            c = FakeCollector(d).collector
            return c._business_date(_item("x", placed, business=None, status=200)["orderBase"], date(2000, 1, 1))

    def test_placed_from_10_files_under_that_day(self):
        self.assertEqual(self._day(datetime(2026, 12, 12, 10, 0)), "2026-12-12")
        self.assertEqual(self._day(datetime(2026, 12, 12, 14, 30)), "2026-12-12")
        self.assertEqual(self._day(datetime(2026, 12, 12, 21, 0)), "2026-12-12")

    def test_after_midnight_still_files_under_previous_day(self):
        self.assertEqual(self._day(datetime(2026, 12, 13, 0, 30)), "2026-12-12")
        self.assertEqual(self._day(datetime(2026, 12, 13, 3, 59)), "2026-12-12")

    def test_before_10_files_under_previous_day(self):
        self.assertEqual(self._day(datetime(2026, 12, 12, 9, 59)), "2026-12-11")

    def test_meituan_business_date_wins(self):
        with tempfile.TemporaryDirectory() as d:
            c = FakeCollector(d).collector
            ob = _item("x", datetime(2026, 12, 12, 14, 30), business="2026/12/12")["orderBase"]
            self.assertEqual(c._business_date(ob, date(2000, 1, 1)), "2026-12-12")


if __name__ == "__main__":
    unittest.main()
