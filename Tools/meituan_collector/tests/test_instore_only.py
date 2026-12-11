"""触发（POST /trigger/today）那一轮只抓店内订单：外卖平台、外卖自营、退款单列表都跳过。

用户 2026-12-11 定：「这个自动触发，只抓取店内的即可。外卖不需要抓。」
定时的轮次和 once 命令不受影响，照旧抓全部。
"""

import tempfile
import unittest
from datetime import date, datetime
from pathlib import Path
from types import SimpleNamespace

from meituan_collector import config as config_mod
from meituan_collector import serve
from meituan_collector.orders import OrderCollector, RoundResult


def _collector(tmp: str) -> tuple[OrderCollector, list[str], list[date]]:
    cfg = config_mod.Config(output_dir="out", active_hours="15:00-04:00")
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
    return collector, kinds, refund_days


class RunOnceInstoreOnlyTest(unittest.IsolatedAsyncioTestCase):
    async def test_run_once_passes_instore_only_to_check_day(self):
        with tempfile.TemporaryDirectory() as d:
            collector, _, _ = _collector(d)
            calls: list[tuple[datetime, bool]] = []

            async def fake_check_window(start, end, force, result, instore_only=False, now=None, collect_details=False):
                calls.append((start, instore_only))

            collector._check_window = fake_check_window  # type: ignore[method-assign]
            now = datetime(2026, 12, 11, 20, 0)

            await collector.run_once(today_only=True, instore_only=True, now=now)
            await collector.run_once(today_only=True, now=now)

            start = datetime(2026, 12, 11, 15, 0)
            self.assertEqual(calls, [(start, True), (start, False)])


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
