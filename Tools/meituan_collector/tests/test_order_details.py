"""触发那一轮返回抓到的订单明细（用户 2026-12-11 要求：计时接口抓完要返回抓取到的明细）。

只在触发轮次收集；明细只含订单本身（桌号、时间、状态、金额、菜品、支付方式），
不含会员、挂账人、收银员等人员信息（服务器上的计时接口不鉴权）。
"""

import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector.orders import OrderCollector, RoundResult, order_brief
from meituan_collector.trigger import _round_summary

BEIJING = timezone(timedelta(hours=8))


def ms(dt: datetime) -> int:
    return int(dt.replace(tzinfo=BEIJING).timestamp() * 1000)


def _detail() -> dict:
    return {
        "orderBase": {
            "id": "id-1", "orderNo": "170549072612110001", "tableName": "卡3", "areaName": "大厅",
            "status": 200, "statusName": "未结账", "orderTime": ms(datetime(2026, 12, 11, 18, 5)),
            "checkoutTime": None, "customerCount": 2,
            "amount": 18100, "receivable": 16400, "payed": 0, "discount": 1700,
            "comment": "少辣", "cashierName": "某收银员", "businessTime": "2026/12/11",
        },
        "itemList": [
            {"name": "玛格丽特", "specs": "", "count": 2, "price": 4900, "totalPrice": 9800, "present": 0,
             "retreat": 0, "comment": "去冰"},
            {"name": "薯条", "count": 1, "price": 3800, "totalPrice": 3800, "present": 1, "retreat": 0},
        ],
        "payList": [{"payTypeName": "扫码支付-微信", "payed": 16400}],
        "member": {"name": "会员甲", "mobile": "***"},
        "vip": {"name": "会员甲"},
        "onAccount": {"name": "挂账人乙"},
    }


class OrderBriefTest(unittest.TestCase):
    def test_brief_has_order_content_in_yuan_and_no_people(self):
        d = _detail()
        b = order_brief("店内", {"orderNo": "x"}, d)

        self.assertEqual(b["order_no"], "170549072612110001")
        self.assertEqual(b["table"], "卡3")
        self.assertEqual(b["status_name"], "未结账")
        self.assertEqual(b["order_time"], "2026-12-11 18:05:00")
        self.assertIsNone(b["checkout_time"])
        self.assertEqual((b["amount"], b["receivable"], b["payed"], b["discount"]), (181.0, 164.0, 0.0, 17.0))
        self.assertEqual(b["comment"], "少辣")
        self.assertEqual(b["items"][0], {"name": "玛格丽特", "specs": None, "count": 2, "price": 49.0, "total": 98.0,
                                         "present": 0, "retreat": 0, "comment": "去冰"})
        self.assertEqual(b["items"][1]["present"], 1)
        self.assertEqual(b["payments"], [{"type": "扫码支付-微信", "amount": 164.0}])
        self.assertTrue(b["has_detail"])
        text = repr(b)
        for name in ("会员甲", "挂账人乙", "某收银员"):
            self.assertNotIn(name, text)

    def test_brief_without_detail_falls_back_to_list_row(self):
        b = order_brief("店内", {"orderNo": "88001", "tableName": "吧2", "amount": -4900, "statusName": "退款完成"}, None)
        self.assertEqual((b["order_no"], b["table"], b["amount"], b["status_name"]), ("88001", "吧2", -49.0, "退款完成"))
        self.assertEqual(b["items"], [])
        self.assertFalse(b["has_detail"])


class TriggerRoundCollectsDetailsTest(unittest.IsolatedAsyncioTestCase):
    def _collector(self, tmp: str) -> OrderCollector:
        cfg = config_mod.Config(output_dir="out", active_hours="15:00-04:00")
        cfg.config_dir = Path(tmp)
        c = OrderCollector(SimpleNamespace(config=cfg, listeners=[]))
        d = _detail()

        async def fake_fetch_list(kind, page_url, list_api, day, warnings, end_day=None):
            return ([{"orderBase": dict(d["orderBase"])}] if kind == "店内" else []), True

        async def fake_fetch_refund_list(day, warnings):
            return [], True

        async def fake_process_order(kind, order_id, order_no, business_date, item, force, result):
            return {"detail": d, "refunds": []}

        c._fetch_list = fake_fetch_list  # type: ignore[method-assign]
        c._fetch_refund_list = fake_fetch_refund_list  # type: ignore[method-assign]
        c._process_order = fake_process_order  # type: ignore[method-assign]
        c.last_full_refresh = 10**12
        return c

    async def test_trigger_round_returns_details_scheduled_round_does_not(self):
        with tempfile.TemporaryDirectory() as tmp:
            c = self._collector(tmp)
            now = datetime(2026, 12, 11, 20, 0)
            (c.out).mkdir(parents=True, exist_ok=True)
            (c.out / "night_recheck.json").write_text('{"window_start": "2026-12-11 15:00"}', encoding="utf-8")

            trig = await c.run_once(today_only=True, instore_only=True, now=now)
            sched = await c.run_once(now=now)

            self.assertEqual([o["order_no"] for o in trig.order_details], ["170549072612110001"])
            self.assertEqual(trig.order_details[0]["items"][0]["name"], "玛格丽特")
            self.assertEqual(sched.order_details, [])

    def test_round_summary_includes_details_only_when_present(self):
        r = RoundResult(orders=1)
        self.assertNotIn("order_details", _round_summary(r, []))
        r.order_details.append({"order_no": "1"})
        self.assertEqual(_round_summary(r, [])["order_details"], [{"order_no": "1"}])


if __name__ == "__main__":
    unittest.main()
