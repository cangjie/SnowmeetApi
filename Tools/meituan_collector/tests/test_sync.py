"""本地字段变更流水、sync 标记保留、以及服务器匹配回写标记的单元测试。"""

import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector import sync
from meituan_collector.orders import OrderCollector, RoundResult


def _sample_doc(order_no="170549072612090003", status=300, pay_name="自定义记账-易龙雪聚小程序-微信（自）", payed=25500):
    return {
        "kind": "店内",
        "list": {"orderBase": {"orderNo": order_no, "status": status}},
        "detail": {
            "orderBase": {
                "id": 2129936969371996258,
                "orderNo": order_no,
                "businessTime": "2026/12/09",
                "status": status,
                "statusName": "已结账" if status == 300 else "未结账",
                "tableName": "【厅2】",
                "amount": 26600,
                "receivable": 25500,
                "payed": payed,
                "income": payed,
                "discount": 1100,
                "orderTime": 1796812833000,
                "checkoutTime": 1796816932000,
            },
            "itemList": [{"itemNo": "a", "name": "豆腐牛腩", "count": 1.0, "price": 7800, "totalPrice": 7800, "retreat": False}],
            "payList": [{"payNo": "p1", "payTypeName": pay_name, "payed": payed, "status": 1}] if pay_name else [],
        },
        "refunds": [],
    }


class FieldLogAndSyncMarkTest(unittest.TestCase):
    def test_field_changes_jsonl_written_and_sync_preserved(self):
        with tempfile.TemporaryDirectory() as d:
            cfg = config_mod.Config(output_dir="out")
            cfg.config_dir = Path(d)
            collector = OrderCollector(SimpleNamespace(config=cfg, listeners=[]))
            file = collector._order_file("2026-12-09", "店内", "170549072612090003")
            r = RoundResult()

            s1 = _sample_doc()
            first = collector._save(file, "店内", "170549072612090003", "2026-12-09", s1["list"], s1["detail"], [], None, r)
            first["sync"] = {"linked": True, "dbId": 7, "syncedVersion": 1, "syncedHash": first["fullDigest"]}

            s2 = _sample_doc(payed=24000)
            s2["detail"]["orderBase"]["receivable"] = 24000
            second = collector._save(file, "店内", "170549072612090003", "2026-12-09", s2["list"], s2["detail"], [], first, r)

            self.assertEqual(second["sync"]["dbId"], 7)
            self.assertEqual(second["version"], 2)
            self.assertTrue(sync.is_sync_candidate(second))

            jsonl_files = list(cfg.out.glob("field_changes_*.jsonl"))
            self.assertEqual(len(jsonl_files), 1)
            lines = [json.loads(x) for x in jsonl_files[0].read_text(encoding="utf-8").splitlines() if x.strip()]
            paths = {x["path"]: x for x in lines}
            self.assertIn("detail.orderBase.receivable", paths)
            self.assertEqual((paths["detail.orderBase.receivable"]["old"], paths["detail.orderBase.receivable"]["new"]), (25500, 24000))

    def test_sync_orders_marks_matched_file_and_skips_non_mini(self):
        with tempfile.TemporaryDirectory() as d:
            cfg = config_mod.Config(output_dir="out", server_url="https://mini.snowmeet.top", server_token="tok")
            cfg.config_dir = Path(d)
            day_dir = cfg.out / "orders" / "2026-12-09"
            day_dir.mkdir(parents=True)

            mini_doc = _sample_doc(order_no="MT_MINI")
            mini_doc["version"] = 1
            mini_doc["fullDigest"] = "hash-1"
            mini_file = day_dir / "店内_MT_MINI.json"
            mini_file.write_text(json.dumps(mini_doc, ensure_ascii=False), encoding="utf-8")

            gua_doc = _sample_doc(order_no="MT_GUA", pay_name="挂账消费")
            gua_doc["version"] = 1
            gua_doc["fullDigest"] = "hash-2"
            (day_dir / "店内_MT_GUA.json").write_text(json.dumps(gua_doc, ensure_ascii=False), encoding="utf-8")

            sent_batches = []

            def fake_request(_cfg, method, action, body=None, timeout=30):
                sent_batches.append((method, action, body))
                return 200, json.dumps({
                    "code": 0,
                    "data": {
                        "received": 1,
                        "matched_new": 1,
                        "updated": 0,
                        "unchanged": 0,
                        "unmatched": 0,
                        "results": [{
                            "order_no": "MT_MINI",
                            "linked": True,
                            "updated": True,
                            "db_id": 12,
                            "synced_version": 1,
                            "synced_hash": "hash-1",
                            "match_tier": "L1",
                            "match_reason": "L1严格匹配",
                            "amount_diff": 0,
                            "order_ids": [74188],
                            "restaurant_order_ids": [36],
                        }],
                    },
                })

            summary = sync.sync_orders(cfg, request_fn=fake_request)
            self.assertEqual(summary["matched_new"], 1)
            self.assertEqual(len(sent_batches), 1)
            self.assertEqual([x["order_no"] for x in sent_batches[0][2]["orders"]], ["MT_MINI"])

            updated_doc = json.loads(mini_file.read_text(encoding="utf-8"))
            self.assertTrue(updated_doc["sync"]["linked"])
            self.assertEqual(updated_doc["sync"]["dbId"], 12)
            self.assertEqual(updated_doc["sync"]["matchTier"], "L1")
            self.assertFalse(sync.is_sync_candidate(updated_doc))

    def test_on_account_order_eligibility_and_amount(self):
        doc = {
            "kind": "店内",
            "version": 1,
            "detail": {
                "orderBase": {
                    "orderNo": "170549072612140006",
                    "status": 300,
                    "statusName": "已结账",
                    "businessTime": "2026/12/14",
                    "tableName": "【厅5】",
                    "amount": 26800,
                    "receivable": 26800,
                    "payed": 26800,
                },
                "payList": [
                    {"payType": 21, "payTypeName": "挂账消费", "payed": 26800, "status": 1},
                    {"payType": 21, "payTypeName": "挂账消费", "payed": 5000, "status": 2},
                ],
                "onAccount": {"name": "崔洋"},
            },
        }
        self.assertTrue(sync.is_eligible_for_matching(doc))
        item = sync.build_sync_item(doc, "2026-12-14")
        self.assertIsNotNone(item)
        self.assertEqual(item["on_account_name"], "崔洋")
        self.assertEqual(item["on_account_amount"], 268.0)
