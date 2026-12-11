"""触发（POST /trigger/today）那一轮只抓店内订单：外卖平台、外卖自营、退款单列表都跳过。

用户 2026-12-11 定：「这个自动触发，只抓取店内的即可。外卖不需要抓。」
定时的轮次和 once 命令不受影响，照旧抓全部。
"""

import tempfile
import unittest
from datetime import date
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector import serve
from meituan_collector.orders import OrderCollector, RoundResult


def _collector(tmp: str) -> tuple[OrderCollector, list[str], list[date]]:
    cfg = config_mod.Config(output_dir="out", start_date=date.today().isoformat())
    cfg.config_dir = Path(tmp)
    collector = OrderCollector(SimpleNamespace(config=cfg, listeners=[]))
    kinds: list[str] = []
    refund_days: list[date] = []

    async def fake_fetch_list(kind, page_url, list_api, day, warnings):
        kinds.append(kind)
        return [], True

    async def fake_fetch_refund_list(day, warnings):
        refund_days.append(day)
        return [], True

    collector._fetch_list = fake_fetch_list  # type: ignore[method-assign]
    collector._fetch_refund_list = fake_fetch_refund_list  # type: ignore[method-assign]
    collector._load_coverage(date.today())
    return collector, kinds, refund_days


class CheckDayInstoreOnlyTest(unittest.IsolatedAsyncioTestCase):
    async def test_default_fetches_all_three_lists_and_refunds(self):
        with tempfile.TemporaryDirectory() as d:
            collector, kinds, refund_days = _collector(d)
            day = date.today()

            await collector._check_day(day, False, None, RoundResult())

            self.assertEqual(kinds, ["店内", "外卖", "外卖自营"])
            self.assertEqual(refund_days, [day])
            self.assertTrue((collector.out / f"summary_{day.isoformat()}.csv").exists())

    async def test_instore_only_skips_takeaway_lists_and_refunds(self):
        with tempfile.TemporaryDirectory() as d:
            collector, kinds, refund_days = _collector(d)
            day = date.today()

            complete, remaining = await collector._check_day(day, False, None, RoundResult(), instore_only=True)

            self.assertEqual(kinds, ["店内"])
            self.assertEqual(refund_days, [])
            self.assertFalse(complete)
            self.assertEqual(remaining, 0)
            # 只抓了店内，不能用残缺的结果覆盖当天汇总表（外卖行会丢）
            self.assertFalse((collector.out / f"summary_{day.isoformat()}.csv").exists())

    async def test_instore_only_never_marks_a_past_day_complete(self):
        with tempfile.TemporaryDirectory() as d:
            collector, _, _ = _collector(d)
            past = date(2026, 12, 1)

            complete, _ = await collector._check_day(past, False, None, RoundResult(), instore_only=True)

            self.assertFalse(complete)


class RunOnceInstoreOnlyTest(unittest.IsolatedAsyncioTestCase):
    async def test_run_once_passes_instore_only_to_check_day(self):
        with tempfile.TemporaryDirectory() as d:
            collector, _, _ = _collector(d)
            calls: list[tuple[date, bool]] = []

            async def fake_check_day(day, force, budget, result, instore_only=False):
                calls.append((day, instore_only))
                return False, 0

            collector._check_day = fake_check_day  # type: ignore[method-assign]

            await collector.run_once(today_only=True, instore_only=True)
            await collector.run_once(today_only=True)

            self.assertEqual(calls, [(date.today(), True), (date.today(), False)])


class RunRoundInstoreOnlyTest(unittest.IsolatedAsyncioTestCase):
    async def test_run_round_forwards_instore_only(self):
        seen: list[dict] = []

        class FakeOrders:
            async def run_once(self, **kwargs):
                seen.append(kwargs)
                return RoundResult(days=[date.today().isoformat()])

        await serve.run_round(SimpleNamespace(), FakeOrders(), today_only=True, instore_only=True)  # type: ignore[arg-type]

        self.assertEqual(seen, [{"today_only": True, "force": False, "instore_only": True}])


class TriggerRoundUsesInstoreOnlyTest(unittest.IsolatedAsyncioTestCase):
    async def test_one_round_forwards_instore_only_to_run_round(self):
        seen: list[dict] = []

        async def fake_run_round(session, orders, **kwargs):
            seen.append(kwargs)
            return [], None

        class FakePage:
            async def close(self):
                pass

        async def new_page():
            return FakePage()

        session = SimpleNamespace(
            config=SimpleNamespace(trace_rounds=False, server_token=None),
            context=SimpleNamespace(new_page=new_page),
            page=None,
        )
        state = SimpleNamespace(round_done=lambda *a, **k: None)
        original = serve.run_round
        serve.run_round = fake_run_round  # type: ignore[assignment]
        try:
            await serve._one_round(session, object(), SimpleNamespace(backfill_pending=0), state,  # type: ignore[arg-type]
                                   today_only=True, instore_only=True)
        finally:
            serve.run_round = original  # type: ignore[assignment]

        self.assertEqual(seen, [{"today_only": True, "force": False, "instore_only": True}])


if __name__ == "__main__":
    unittest.main()
