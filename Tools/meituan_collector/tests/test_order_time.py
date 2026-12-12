"""店内订单列表要按「下单时间」查（用户 2026-12-11 指出、采集机实测）：

页面默认按「营业日期」查（queryTimeType=4），未结账的单还没有营业日期，「全部订单」里也查不出来；
切到「下单时间」（queryTimeType=1）才有未结账的单。页面不会记住这个选择，每次打开都要切。

未结账的单没有营业日期：先按营业时段归日（15:00 起算，过了零点归前一天）；
结账后美团给的营业日期如果不同，订单文件搬到新目录、版本接着记，旧目录里那份删掉，
免得留下一份永远「未结账」的旧档（自助收款页、同步都会误用它）。
"""

import json
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector.browser import Captured
from meituan_collector.orders import ORDER_TIME_TYPE, OrderCollector, RoundResult, query_time_type
from meituan_collector.storage import read_json

BEIJING = timezone(timedelta(hours=8))


def ms(dt: datetime) -> int:
    return int(dt.replace(tzinfo=BEIJING).timestamp() * 1000)


def _cap(body: dict | None) -> Captured:
    return Captured(at=datetime.now(), method="POST", url="https://pos.meituan.com/x", status=200, body={},
                    post_data=json.dumps(body) if body is not None else None)


class QueryTimeTypeTest(unittest.TestCase):
    def test_reads_query_time_type(self):
        self.assertEqual(ORDER_TIME_TYPE, "1")
        self.assertEqual(query_time_type(_cap({"queryTimeType": "1", "startDate": 1})), "1")
        self.assertEqual(query_time_type(_cap({"queryTimeType": "4"})), "4")
        self.assertEqual(query_time_type(_cap({"queryTimeType": 1})), "1")
        self.assertIsNone(query_time_type(_cap({"startDate": 1})))
        self.assertIsNone(query_time_type(_cap(None)))


def _collector(tmp: str) -> OrderCollector:
    cfg = config_mod.Config(output_dir="out", active_hours="15:00-04:00")
    cfg.config_dir = Path(tmp)
    return OrderCollector(SimpleNamespace(config=cfg, listeners=[]))


def _ob(order_no: str, at: datetime, status: int, business: str | None) -> dict:
    ob = {"id": f"id-{order_no}", "orderNo": order_no, "orderTime": ms(at), "status": status,
          "statusName": "待结账" if status == 200 else "已结账", "tableName": "【厅2】", "amount": 13500, "payed": 0}
    if business:
        ob["businessTime"] = business
    return ob


class UnpaidBusinessDateTest(unittest.IsolatedAsyncioTestCase):
    async def test_unpaid_order_filed_under_opening_day(self):
        with tempfile.TemporaryDirectory() as d:
            c = _collector(d)
            items = [
                {"orderBase": _ob("A", datetime(2026, 12, 11, 18, 29), 200, None)},
                {"orderBase": _ob("B", datetime(2026, 12, 12, 0, 30), 200, None)},   # 过了零点：归前一天
                {"orderBase": _ob("C", datetime(2026, 12, 11, 21, 0), 300, "2026/12/11")},
            ]
            seen: dict[str, str] = {}

            async def fake_fetch_list(kind, page_url, list_api, day, warnings, end_day=None):
                return (items if kind == "店内" else []), True

            async def fake_fetch_refund_list(day, warnings):
                return [], True

            async def fake_process_order(kind, order_id, order_no, business_date, item, force, result):
                seen[order_no] = business_date
                return {}

            c._fetch_list = fake_fetch_list  # type: ignore[method-assign]
            c._fetch_refund_list = fake_fetch_refund_list  # type: ignore[method-assign]
            c._process_order = fake_process_order  # type: ignore[method-assign]

            await c._check_window(datetime(2026, 12, 11, 15, 0), None, False, RoundResult(),
                                  now=datetime(2026, 12, 12, 1, 0))

            self.assertEqual(seen, {"A": "2026-12-11", "B": "2026-12-11", "C": "2026-12-11"})


class MoveOrderFileTest(unittest.IsolatedAsyncioTestCase):
    async def test_paid_with_new_business_date_moves_file_and_keeps_history(self):
        with tempfile.TemporaryDirectory() as d:
            c = _collector(d)
            unpaid = {"orderBase": _ob("170549072612120001", datetime(2026, 12, 12, 0, 30), 200, None)}
            paid_ob = _ob("170549072612120001", datetime(2026, 12, 12, 0, 30), 300, "2026/12/12")
            paid_ob["payed"] = 13500
            paid = {"orderBase": paid_ob}
            details = iter([
                {"orderBase": dict(unpaid["orderBase"]), "itemList": [{"name": "炭烤羊肉串", "count": 4}]},
                {"orderBase": dict(paid_ob), "itemList": [{"name": "炭烤羊肉串", "count": 4}]},
            ])

            async def fake_fetch_detail(order_id, warnings):
                return next(details)

            c._fetch_detail = fake_fetch_detail  # type: ignore[method-assign]
            r = RoundResult()
            await c._process_order("店内", "id-1", "170549072612120001", "2026-12-11", unpaid, False, r)
            old_file = c._order_file("2026-12-11", "店内", "170549072612120001")
            self.assertTrue(old_file.exists())

            await c._process_order("店内", "id-1", "170549072612120001", "2026-12-12", paid, False, r)

            new_file = c._order_file("2026-12-12", "店内", "170549072612120001")
            self.assertTrue(new_file.exists())
            self.assertFalse(old_file.exists())  # 不留「未结账」的旧档
            doc = read_json(new_file)
            self.assertEqual(doc["version"], 2)  # 版本接着记
            self.assertEqual(doc["detail"]["orderBase"]["status"], 300)

    async def test_unchanged_order_found_in_other_dir_is_still_moved(self):
        with tempfile.TemporaryDirectory() as d:
            c = _collector(d)
            ob = _ob("X1", datetime(2026, 12, 11, 22, 0), 300, "2026/12/12")
            item = {"orderBase": ob}

            async def fake_fetch_detail(order_id, warnings):
                return {"orderBase": dict(ob), "itemList": []}

            c._fetch_detail = fake_fetch_detail  # type: ignore[method-assign]
            r = RoundResult()
            # 先存在旧目录（模拟以前按别的日期归过档），指纹也已记下
            await c._process_order("店内", "id", "X1", "2026-12-11", item, False, r)
            self.assertTrue(c._order_file("2026-12-11", "店内", "X1").exists())

            await c._process_order("店内", "id", "X1", "2026-12-12", item, False, r)

            self.assertTrue(c._order_file("2026-12-12", "店内", "X1").exists())
            self.assertFalse(c._order_file("2026-12-11", "店内", "X1").exists())


if __name__ == "__main__":
    unittest.main()
