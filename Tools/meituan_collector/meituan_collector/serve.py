"""常驻：浏览器一直开着并保持登录。只在抓取时段（active_hours，如 15:00-04:00）内每 interval_minutes 分钟
自动抓一轮「最近一个营业时段（15:00 开始）的单，14:00～15:00 下的也算」，其余时间不抓、每小时只看一眼登录还在不在；服务器触发随时立即抓。
菜品档案每天抓一次。

部署时只需要让 `python -m meituan_collector serve` 随电脑登录自动启动（见 README）。
"""

from __future__ import annotations

import asyncio
from datetime import date, datetime, timedelta
import time

from playwright.async_api import Error as PlaywrightError

from . import dish_out_stock, locks, sync, tables
from .browser import BrowserSession, NeedLogin
from .config import Config
from .dish_out_stock import DishOutStockCollector
from .dishes import DishCatalogCollector
from .heartbeat import HeartbeatClient, RoundState, build_payload
from .log import log
from .orders import ORDERS_FROM, OrderCollector, RoundResult
from .recorder import Recorder
from .sanitizer import Sanitizer
from .trigger import TriggerServer, _round_summary

# 休息时段（不抓订单）每隔多久回首页看一眼登录状态：失效了白天就报出来，免得到 15:00 开抓才发现
PAUSE_LOGIN_CHECK_SECONDS = 60 * 60


async def run_round(session: BrowserSession, orders: OrderCollector, force_dishes: bool = False,
                    dishes_only: bool = False, today_only: bool = False,
                    force: bool = False, instore_only: bool = False,
                    full_day: bool = False) -> tuple[list[str], RoundResult | None]:
    """在当前 session.page 上抓一轮：订单（含详情、退款）+ 当天还没抓过的菜品档案、桌台名单。"""
    warnings: list[str] = []
    round_result: RoundResult | None = None
    if not dishes_only:
        kwargs = {"today_only": today_only, "force": force, "instore_only": instore_only}
        if full_day:
            kwargs["full_day"] = True
        r = await orders.run_once(**kwargs)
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
        if not dishes_only and tables.is_due(session.config.out):
            n_tables, w = await tables.TableCollector(session).run()
            if n_tables:
                log.info("桌台名单完成：%d 张桌。", n_tables)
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
        log.info("常驻浏览器已就绪（调试端口 127.0.0.1:%d）。只在 %s 内每 %d 分钟抓一轮最近一个 %s 开始的营业时段的单"
                 "（%02d:%02d 起下的都算），"
                 "其余时间不抓；服务器触发随时立即抓。",
                 config.debug_port, config.active_hours, config.interval_minutes, config.active_hours.split("-")[0],
                 *ORDERS_FROM)

        loop = asyncio.get_running_loop()
        next_run = loop.time()
        next_login_check = loop.time() + PAUSE_LOGIN_CHECK_SECONDS
        was_active: bool | None = None
        while not closed.is_set():
            if trigger is not None:
                has_trig, trig_force, trig_waiters = trigger.pop_pending()
                if has_trig:
                    trig_full_day = trigger.last_popped_full_day
                    if trig_full_day:
                        log.info("收到全天补抓触发请求（force=%s），抓最近一个 04:00 起下的店内订单。", trig_force)
                    else:
                        log.info("收到立即抓取的触发请求（force=%s），抓最近一个 %s 开始的营业时段（%02d:%02d 起下的）店内订单。",
                                 trig_force, config.active_hours.split("-")[0], *ORDERS_FROM)
                    trigger.round_running = True
                    try:
                        async with locks.holding_round(config.out):
                            # 触发那一轮只抓店内（用户 2026-12-11 定：外卖不需要）
                            summary = await _one_round(
                                session, main, orders, state, today_only=True, force=trig_force, trigger=trigger,
                                instore_only=True, full_day=trig_full_day)
                    finally:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                    trigger.finish(trig_waiters, summary)
                    continue

                has_dish, dish_date_str, dish_force, dish_waiters = trigger.pop_pending_dish_out_stock()
                if has_dish:
                    target_date = (date.fromisoformat(dish_date_str)
                                   if dish_date_str else dish_out_stock.default_stat_date())
                    log.info("收到菜品沽清抓取触发请求（date=%s, force=%s）。", target_date.isoformat(), dish_force)
                    trigger.round_running = True
                    try:
                        async with locks.holding_round(config.out):
                            summary = await _run_dish_out_stock_round(
                                session, main, target_date, trigger=trigger, force=dish_force)
                    finally:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                    trigger.finish_dish_out_stock(dish_waiters, summary)
                    continue

                has_rt, rt_days, rt_waiters = trigger.pop_pending_dish_out_stock_realtime()
                if has_rt:
                    since_dt = (datetime.now(dish_out_stock.BEIJING) - timedelta(days=rt_days)).replace(microsecond=0) if rt_days else None
                    log.info("收到菜品沽清实时同步触发请求（days=%s）。", rt_days)
                    trigger.round_running = True
                    try:
                        async with locks.holding_round(config.out):
                            summary = await _run_dish_out_stock_realtime_round(
                                session, main, since_dt=since_dt, trigger=trigger)
                    finally:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                    trigger.finish_dish_out_stock_realtime(rt_waiters, summary)
                    continue

            due_dish_date = dish_out_stock.is_due(config.out)
            if due_dish_date is not None and not locks.cmd_recent(config.out):
                log.info("到达每日 09:00 菜品沽清抓取窗口（%s），开始抓取前 24 小时数据。", due_dish_date.isoformat())
                if trigger is not None:
                    trigger.round_running = True
                try:
                    async with locks.holding_round(config.out):
                        await _run_dish_out_stock_round(session, main, due_dish_date, trigger=trigger)
                finally:
                    if trigger is not None:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)

            active_now = config.is_active_now()
            if dish_out_stock.is_realtime_due(config.out, active_now) and not locks.cmd_recent(config.out):
                if trigger is not None:
                    trigger.round_running = True
                try:
                    async with locks.holding_round(config.out):
                        await _run_dish_out_stock_realtime_round(session, main, trigger=trigger)
                finally:
                    if trigger is not None:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)

            active = config.is_active_now()
            state.set_active(active)
            if active != was_active:
                if active:
                    log.info("进入抓取时段（%s），每 %d 分钟抓一轮。", config.active_hours, config.interval_minutes)
                else:
                    log.info("不在抓取时段（%s），停止自动抓取，到 %s 再开始；期间服务器触发仍会立即抓。",
                             config.active_hours, config.active_hours.split("-")[0])
                was_active = active
            if not active:
                next_run = loop.time()  # 一进入抓取时段就立刻抓第一轮（含前一晚复查）
                if loop.time() >= next_login_check and not locks.cmd_recent(config.out):
                    next_login_check = loop.time() + PAUSE_LOGIN_CHECK_SECONDS
                    await _pause_login_check(session, main, trigger)
                    _sync_trigger_status(trigger, session, orders)
                await _wait_or_trigger(closed, trigger, 5.0)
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

            active_now = config.is_active_now()
            if dish_out_stock.is_realtime_due(config.out, active_now) and not locks.cmd_recent(config.out):
                if trigger is not None:
                    trigger.round_running = True
                try:
                    async with locks.holding_round(config.out):
                        await _run_dish_out_stock_realtime_round(session, main, trigger=trigger)
                finally:
                    if trigger is not None:
                        trigger.round_running = False
                        _sync_trigger_status(trigger, session, orders)
                next_run = max(loop.time() + 5.0, round_start + config.interval_minutes * 60)
            await _wait_or_trigger(closed, trigger, 5.0)
        log.warning("浏览器窗口被关闭，常驻结束。")
        return 1  # 非 0 退出，让计划任务/启动项把它重新拉起来
    finally:
        if trigger is not None:
            await trigger.stop()
        beat_task.cancel()
        await session.close()


async def _pause_login_check(session: BrowserSession, main, trigger: TriggerServer | None) -> None:
    """休息时段不抓订单，只回首页看一眼登录还在不在；失效了就等人登录（心跳会报「需要登录」，服务器发企业微信提醒）。"""
    session.page = main
    try:
        async with locks.holding_round(session.config.out):  # 和触发、cmd 操作互斥
            await session.goto_home()
            if not session.on_login_page:
                return
            log.warning("休息时段检查发现美团管家登录已失效，等人在浏览器窗口里重新登录。")
            if trigger is not None:
                trigger.waiting_login = True
            try:
                await session.ensure_logged_in(wait_forever=True)
            finally:
                if trigger is not None:
                    trigger.waiting_login = False
    except PlaywrightError as e:
        log.warning("休息时段检查登录状态出错（下个小时再看）：%s", str(e).splitlines()[0] if str(e) else e)


async def _one_round(session: BrowserSession, main, orders: OrderCollector, state: RoundState,
                     today_only: bool = False, force: bool = False,
                     trigger: TriggerServer | None = None, instore_only: bool = False,
                     full_day: bool = False) -> dict:
    # 每轮在新标签页里抓，抓完关掉；主标签页留给人看和登录。
    tracing = session.config.trace_rounds
    work = await session.context.new_page()
    session.page = work
    try:
        if tracing:
            await session.context.tracing.start(screenshots=True, snapshots=True)
        rw_kwargs = {"today_only": today_only, "force": force, "instore_only": instore_only}
        if full_day:
            rw_kwargs["full_day"] = True
        warnings, round_result = await run_round(session, orders, **rw_kwargs)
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
            if summary.get("ok") and round_result is not None:
                trigger.last_successful_round_at = datetime.now(dish_out_stock.BEIJING).isoformat(timespec="seconds")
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


async def _run_dish_out_stock_realtime_round(
    session: BrowserSession,
    main,
    since_dt: datetime | None = None,
    trigger: TriggerServer | None = None,
) -> dict:
    work = await session.context.new_page()
    session.page = work
    try:
        res = await dish_out_stock.run_realtime_sync(DishOutStockCollector(session), since_dt=since_dt, sync_to_server=True)
        summary = {"ok": True, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), **res}
        if trigger is not None:
            trigger.last_dish_out_stock_realtime = summary
        return summary
    except NeedLogin:
        log.warning("实时同步菜品沽清时发现美团管家登录已失效，等人在浏览器窗口里重新登录。")
        session.page = main
        if trigger is not None:
            trigger.waiting_login = True
        try:
            await session.ensure_logged_in(wait_forever=True)
        finally:
            if trigger is not None:
                trigger.waiting_login = False
        return {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": "need_login"}
    except Exception as e:
        log.error("菜品沽清实时同步出错：%r", e)
        dish_out_stock.mark_realtime_state(session.config.out, error=repr(e))
        try:
            directory = await session.save_debug_bundle(e, work, trace=session.config.trace_rounds)
            log.error("菜品沽清实时同步诊断包已保存：%s", directory)
        except Exception:
            pass
        summary = {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": repr(e)}
        if trigger is not None:
            trigger.last_dish_out_stock_realtime = summary
        return summary
    finally:
        session.page = main
        try:
            await work.close()
        except Exception:
            pass


async def _run_dish_out_stock_round(
    session: BrowserSession,
    main,
    stat_date: date,
    trigger: TriggerServer | None = None,
    force: bool = False,
) -> dict:
    work = await session.context.new_page()
    session.page = work
    try:
        res = await DishOutStockCollector(session).run(stat_date, sync_to_server=True, force=force)
        summary = {"ok": True, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), **res}
        if trigger is not None:
            trigger.last_dish_out_stock = summary
        return summary
    except NeedLogin:
        log.warning("抓取菜品沽清时发现美团管家登录已失效，等人在浏览器窗口里重新登录。")
        session.page = main
        if trigger is not None:
            trigger.waiting_login = True
        try:
            await session.ensure_logged_in(wait_forever=True)
        finally:
            if trigger is not None:
                trigger.waiting_login = False
        return {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": "need_login"}
    except Exception as e:
        log.error("菜品沽清抓取出错：%r", e)
        dish_out_stock.mark_state(session.config.out, stat_date, captured=False, synced=False, error=repr(e))
        try:
            directory = await session.save_debug_bundle(e, work, trace=session.config.trace_rounds)
            log.error("菜品沽清诊断包已保存：%s", directory)
        except Exception:
            pass
        summary = {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": repr(e)}
        if trigger is not None:
            trigger.last_dish_out_stock = summary
        return summary
    finally:
        session.page = main
        try:
            await work.close()
        except Exception:
            pass


async def _run_dish_out_stock_realtime_round(
    session: BrowserSession,
    main,
    since_dt: datetime | None = None,
    trigger: TriggerServer | None = None,
) -> dict:
    work = await session.context.new_page()
    session.page = work
    try:
        res = await dish_out_stock.run_realtime_sync(DishOutStockCollector(session), since_dt=since_dt, sync_to_server=True)
        summary = {"ok": True, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), **res}
        if trigger is not None:
            trigger.last_dish_out_stock_realtime = summary
        return summary
    except NeedLogin:
        log.warning("实时同步菜品沽清时发现美团管家登录已失效，等人在浏览器窗口里重新登录。")
        session.page = main
        if trigger is not None:
            trigger.waiting_login = True
        try:
            await session.ensure_logged_in(wait_forever=True)
        finally:
            if trigger is not None:
                trigger.waiting_login = False
        return {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": "need_login"}
    except Exception as e:
        log.error("菜品沽清实时同步出错：%r", e)
        dish_out_stock.mark_realtime_state(session.config.out, error=repr(e))
        try:
            directory = await session.save_debug_bundle(e, work, trace=session.config.trace_rounds)
            log.error("菜品沽清实时同步诊断包已保存：%s", directory)
        except Exception:
            pass
        summary = {"ok": False, "at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "error": repr(e)}
        if trigger is not None:
            trigger.last_dish_out_stock_realtime = summary
        return summary
    finally:
        session.page = main
        try:
            await work.close()
        except Exception:
            pass
