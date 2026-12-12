"""跨天查店内列表时，开始时间从前一天 14:00 起（用户 2026-12-12 定）：

过了零点、或 15:00 那一轮复查前一晚时，店内列表要从前一天查起。按「下单时间」查时页面有时间框，
默认 00:00～23:59，不改就把前一天上午、中午的单全查回来；改成前一天 14:00 起。
只查今天时不动时间框（页面默认今天 00:00）；外卖列表没有时间框，也不动。
"""

import json
import unittest
from datetime import date, datetime, timedelta, timezone

from meituan_collector.browser import Captured
from meituan_collector.orders import (INSTORE_KIND, PREVIOUS_DAY_FROM, day_start_ms, query_start_time,
                                      range_start_ms, request_start_ms)

BEIJING = timezone(timedelta(hours=8))
TODAY = date(2026, 12, 12)
YESTERDAY = TODAY - timedelta(days=1)


class QueryStartTimeTest(unittest.TestCase):
    def test_instore_from_previous_day_starts_at_14(self):
        self.assertEqual(PREVIOUS_DAY_FROM, (14, 0))
        self.assertEqual(query_start_time(INSTORE_KIND, True, YESTERDAY, TODAY), (14, 0))

    def test_today_only_keeps_page_default(self):
        self.assertIsNone(query_start_time(INSTORE_KIND, True, TODAY, TODAY))

    def test_takeaway_lists_have_no_time_box(self):
        self.assertIsNone(query_start_time("外卖", True, YESTERDAY, TODAY))
        self.assertIsNone(query_start_time("外卖自营", False, YESTERDAY, TODAY))

    def test_without_order_time_mode_there_is_no_time_box(self):
        self.assertIsNone(query_start_time(INSTORE_KIND, False, YESTERDAY, TODAY))


class RangeStartMsTest(unittest.TestCase):
    def test_start_ms_is_previous_day_14_00(self):
        want = int(datetime(2026, 12, 11, 14, 0, tzinfo=BEIJING).timestamp() * 1000)
        self.assertEqual(range_start_ms(YESTERDAY, (14, 0)), want)

    def test_without_time_is_midnight(self):
        self.assertEqual(range_start_ms(YESTERDAY, None), day_start_ms(YESTERDAY))

    def test_matches_what_the_page_sends(self):
        # 2026-12-12 采集机实测：日期 12-11～12-12、开始时间框 14:00，请求里 startDate 就是 12-11 14:00:00.000
        sent = int(datetime(2026, 12, 11, 14, 0, tzinfo=BEIJING).timestamp() * 1000)
        c = Captured(at=datetime.now(), method="POST", url="https://pos.meituan.com/x", status=200, body={},
                     post_data=json.dumps({"queryTimeType": "1", "startDate": sent, "beginTime": sent}))
        self.assertEqual(request_start_ms(c), range_start_ms(YESTERDAY, PREVIOUS_DAY_FROM))


if __name__ == "__main__":
    unittest.main()
