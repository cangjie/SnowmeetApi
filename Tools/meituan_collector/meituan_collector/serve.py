"""常驻：浏览器一直开着并保持登录，按间隔自动抓订单，菜品档案每天抓一次。

部署时只需要让 `python -m meituan_collector serve` 随电脑登录自动启动（见 README）。
"""

from __future__ import annotations

import asyncio
import time

from . import locks, sync
from .browser import BrowserSession, NeedLogin
from .config import Config
from .dishes import DishCatalogCollector
from .heartbeat import HeartbeatClient, RoundState, build_payload
from .log import log
from .orders import OrderCollector, RoundResult
from .recorder import Recorder
from .sanitizer import Sanitizer
from .trigger import TriggerServer, _round_summary


async def run_round(session: BrowserSession, orders: OrderCollector, force_dishes: bool = False,
                    dishes_only: bool = False, today_only: bool = False,
                    force: bool = False, instore_only: bool = False) -> tuple[list[str], RoundResult | None]:
    """在当前 session.page 上抓一轮：订单（含详情、退款）+ 当天还没抓过的菜品档案。"""
    warnings: list[str] = []
    round_result: RoundResult | None = None
    if not dishes_only:
        r = await orders.run_once(today_only=today_only, force=force, instore_only=instore_only)
        round_result = r
        log.info("订单完成（%s）：列表共 %d 单，抓详情 %d 张，未变化跳过 %d 张，内容有变化 %d 张，退款单 %d 笔。%s",
                 "、".join(r.days + [f"补抓 {d}" for d in r.backfill_days]), r.orders, r.details_fetched,
                 r.details_skipped, r.changed, r.refunds_seen,
                 f"还有 {r.backfill_pending} 天待补抓。" if r.backfill_pending else "")
        warnings += r.warnings
    if not today_only:
        catalog = DishCatalogCollector(session)
        if force_dishes or dishes_only or not catalog.today_file.exists():
            n_dishes, n_combos, w = await catalog.run()
            log.info("菜品档案完成：%d 道菜，%d 个套餐。", n_dishes, n_combos)
            warnings += w
    for w in warnings:
        log.warning(w)
    return warnings, round_result


async def _wait_or_trigger(closed: asyncio.Event, trigger: TriggerServer | None, timeout: float = 5.0) -> None:
    if trigger is None:
        try:
            await asyncio.wait_for(closed.wait(), timeout)
        except TimeoutError:
            pass
        return
    if closed.is_set() or trigger.has_pending():
        return
    closed_task = asyncio.create_task(closed.wait())
    wake_task = asyncio.create_task(trigger.wakeup.wait())
    try:
        _, pending = await asyncio.wait({closed_task, wake_task}, timeout=timeout, return_when=asyncio.FIRST_COMPLETED)
        for task in pending:
            task.cancel()
    except asyncio.CancelledError:
        closed_task.cancel()
        wake_task.cancel()
        raise


def _sync_trigger_status(trigger: TriggerServer | None, session: BrowserSession, orders: OrderCollector) -> None:
    if trigger is None:
        return
    trigger.waiting_login = session.waiting_login
    trigger.backfill_pending = orders.backfill_pending


async def serve(config: Config, sanitizer: Sanitizer, record: bool) -> int:
    session = BrowserSession(config, sanitizer)
    state = RoundState(started_at=time.monotonic())
    beat = HeartbeatClient(config, lambda: build_payload(
        state, session.waiting_login, session.login_restored_at, sanitizer.sanitize_text))
    beat_task = asyncio.create_task(beat.run())
    trigger = (TriggerServer(config.trigger_host, config.trigger_port, config.trigger_token, out_dir=config.out)
               if config.trigger_port else None)
    closed = asyncio.Event()
    try:
        if trigger is not None:
            await trigger.start()
        await session.start("launch_only")
        session.context.on("close", lambda _: closed.set())
        if record:
            recorder = Recorder(config.out)
            session.listeners.append(recorder.save)
            log.info("接口返回记录在：%s", recorder.directory)
        if trigger is not None:
            trigger.waiting_login = True
        if not await session.ensure_logged_in(wait_forever=True):
            return 1
        if trigger is not None:
            trigger.waiting_login = False
        main = session.page
        orders = OrderCollector(session)
        log.info("常驻浏览器已就绪（调试端口 127.0.0.1:%d）。营业时段 %s 每 %d 分钟抓一轮，其余时间每 %d 分钟。",
                 config.debug_port, config.active_hours, config.interval_minutes, config.idle_interval_minutes)

        loop = asyncio.get_running_loop()
        next_run = loop.time()
        while not closed.is_set():
            if trigger is not None:
                has_trig, trig_force, trig_waiters = trigger.pop_pending()
                if has_trig:
                    log.info("收到立即抓取今天订单的触发请求（force=%s）。", trig_force)
                    trigger.round_running = True
                    try:
                        async with locks.holding_round(config.out):
                            # 触发那一轮只抓店内（用户 2026-12-11 定：外卖不需要）
                            summary = await _one_round(
                                session, main, orders, state, today_only=True, force=trig_force, trigger=trigger,
                                instore_only=True)
                    finally:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                    trigger.finish(trig_waiters, summary)
                    continue

            if loop.time() >= next_run:
                if locks.cmd_recent(config.out):
                    # 有人刚用 cmd 操作过浏览器，先别抓，免得两边同时操作页面
                    log.info("最近有人在手动操作浏览器，本轮推迟 1 分钟。")
                    next_run = loop.time() + 60
                    continue
                if trigger is not None:
                    trigger.round_running = True
                round_start = loop.time()
                try:
                    async with locks.holding_round(config.out):
                        await _one_round(session, main, orders, state, trigger=trigger)
                finally:
                    if trigger is not None:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                # 有待补抓的日子时，非营业时段也按短间隔跑，尽快补完
                busy = config.is_active_now() or orders.backfill_pending > 0
                minutes = config.interval_minutes if busy else config.idle_interval_minutes
                next_run = max(loop.time() + 5.0, round_start + minutes * 60)
            await _wait_or_trigger(closed, trigger, 5.0)
        log.warning("浏览器窗口被关闭，常驻结束。")
        return 1  # 非 0 退出，让计划任务/启动项把它重新拉起来
    finally:
        if trigger is not None:
            await trigger.stop()
        beat_task.cancel()
        await session.close()


async def _one_round(session: BrowserSession, main, orders: OrderCollector, state: RoundState,
                     today_only: bool = False, force: bool = False,
                     trigger: TriggerServer | None = None, instore_only: bool = False) -> dict:
    # 每轮在新标签页里抓，抓完关掉；主标签页留给人看和登录。
    tracing = session.config.trace_rounds
    work = await session.context.new_page()
    session.page = work
    try:
        if tracing:
            await session.context.tracing.start(screenshots=True, snapshots=True)
        warnings, round_result = await run_round(session, orders, today_only=today_only, force=force,
                                                 instore_only=instore_only)
        if round_result is not None and session.config.server_token:
            sync_days = sorted(set(round_result.days + round_result.backfill_days))
            if sync_days:
                try:
                    await asyncio.to_thread(sync.sync_orders, session.config, None, sync_days)
                except Exception as e:
                    log.warning("同步订单到服务器失败（不影响本地采集）：%s", e)
        state.round_done(not warnings, warnings[0] if warnings else None, orders.backfill_pending)
        if tracing:
            await session.context.tracing.stop()
        summary = _round_summary(round_result, warnings, ok=not warnings)
        if trigger is not None:
            trigger.last_round = summary
        return summary
    except NeedLogin:
        log.warning("美团管家登录已失效，等人在浏览器窗口里重新登录。")
        if tracing:
            await session.context.tracing.stop()
        session.page = main
        if trigger is not None:
            trigger.waiting_login = True
        try:
            await session.ensure_logged_in(wait_forever=True)
        finally:
            if trigger is not None:
                trigger.waiting_login = False
        return _round_summary(None, [], ok=False, error="need_login")
    except Exception as e:
        log.error("本轮出错：%r", e)
        state.round_done(False, repr(e), orders.backfill_pending)
        try:
            directory = await session.save_debug_bundle(e, work, trace=tracing)
            log.error("诊断包已保存：%s", directory)
        except Exception:
            pass
        summary = _round_summary(None, [], ok=False, error=repr(e))
        if trigger is not None:
            trigger.last_round = summary
        return summary
    finally:
        session.page = main
        try:
            await work.close()
        except Exception:
            pass
