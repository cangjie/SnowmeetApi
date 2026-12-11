"""本机配置 collector.json（不进 git）。相对路径一律相对于配置文件所在目录。"""

from __future__ import annotations

import json
from dataclasses import dataclass, field, fields
from datetime import datetime, time, timedelta
from pathlib import Path

PROJECT_DIR = Path(__file__).resolve().parent.parent


@dataclass
class Config:
    # 美团管家入口；登录后会跳回这里。
    base_url: str = "https://pos.meituan.com/web"
    # 只用于在登录页预填手机号；验证码必须由人在浏览器窗口里输入。
    phone: str | None = None
    output_dir: str = "out"
    # 浏览器独立配置目录，保存美团的登录状态。不要和平时用的浏览器共用。
    profile_dir: str = "profile"
    # 用电脑上已装的浏览器：msedge 或 chrome。
    browser_channel: str = "msedge"
    # 可选代理，例如 socks5://127.0.0.1:1080。和 direct_interface 二选一。
    proxy: str | None = None
    # 可选：让浏览器从这块网卡直接出网（例如 Wi-Fi、en0），绕开电脑上开着的全局 VPN。
    direct_interface: str | None = None
    # 常驻时只在 active_hours（如 15:00-04:00）内每 interval_minutes 分钟抓一轮，其余时间不抓（触发仍可立即抓）。
    # 每轮只抓「最近一个营业开始时刻到现在」下单的订单（见 window_start）。
    interval_minutes: int = 3
    active_hours: str = "06:00-24:00"
    # 每隔多久不管指纹变没变，把窗口内所有订单的详情重抓一遍（兜底：指纹覆盖不到的变化）。
    full_refresh_minutes: int = 120
    # 以下是旧的「空闲间隔、近 N 天兜底、停机补抓」参数，2026-12-11 起不再使用（改为每天开抓第一轮复查前一晚）；
    # 留着只为兼容已有的 collector.json，填了也不起作用。
    idle_interval_minutes: int = 60
    previous_day_check_minutes: int = 60
    recent_days_count: int = 1
    recent_days_per_active_round: int = 1
    start_date: str | None = None
    backfill_details_per_round: int = 20
    # 只记录这些地址片段命中的接口返回（页面自己发的请求）。
    capture_url_contains: list[str] = field(default_factory=lambda: ["pos.meituan.com/"])
    # 命中这些片段的接口不记录（轮询、埋点、AI 助手等与业务数据无关的请求）。
    capture_url_excludes: list[str] = field(default_factory=lambda: [
        "/messages/get-num", "/aiassistant/", "/abtest/", "/access-customer-service", "/pushes/bind-token",
        "/support/resources/", "/cms/", "/market/", "/apaas/api/rmspartner/compactBO/checkAccountAuth",
    ])
    # 除内置规则外，额外要打码的字段名（不区分大小写，整名匹配）。
    extra_mask_keys: list[str] = field(default_factory=list)
    # 单次运行（login / record / once）等人登录的最长时间；常驻时会一直等。
    login_wait_minutes: int = 10
    # 常驻浏览器的调试端口（只监听本机）。常驻进程开着时，once、cmd 都连到同一个浏览器。
    debug_port: int = 9222
    # 常驻时每轮都录 Playwright trace，出错时存进诊断包（较占磁盘，排查问题时再开）。
    trace_rounds: bool = False
    # 心跳上报到 SnowmeetApi 服务器，登录失效、采集电脑停机时由服务器发企业微信提醒。
    # server_token 与服务器工作目录 config.meituanCollectorToken 的内容一致；留空则不上报。
    server_url: str = "https://mini.snowmeet.top"
    server_token: str | None = None
    # 本地/内网触发服务（POST /trigger/today、GET /status）；trigger_port 为空时不启用。
    trigger_host: str = "127.0.0.1"
    trigger_port: int | None = None
    trigger_token: str | None = None

    config_dir: Path = field(default=Path.cwd(), repr=False)

    def resolve(self, path: str) -> Path:
        p = Path(path)
        return p if p.is_absolute() else (self.config_dir / p).resolve()

    @property
    def out(self) -> Path:
        return self.resolve(self.output_dir)

    def is_active_now(self, now: datetime | None = None) -> bool:
        now = now or datetime.now()
        start_s, end_s = self.active_hours.split("-")
        start, end = _parse_hm(start_s), _parse_hm(end_s)
        t = now.time()
        if end == time(0, 0) or end_s.strip() == "24:00":
            return t >= start
        return start <= t < end if start <= end else (t >= start or t < end)

    def window_start(self, now: datetime | None = None) -> datetime:
        """抓取窗口的开始：最近一个营业开始时刻（active_hours 的开始，如 15:00）。
        15:00 之后取今天 15:00；没到 15:00（过了零点、白天）取昨天 15:00。窗口一直到现在。"""
        now = now or datetime.now()
        opening = datetime.combine(now.date(), _parse_hm(self.active_hours.split("-")[0]))
        return opening if now >= opening else opening - timedelta(days=1)

    def window_end_for(self, start: datetime) -> datetime:
        """以 start 开始的那个营业时段在什么时候结束：跨零点（如 15:00-04:00）是次日 04:00，否则当天；24:00 即次日 0 点。"""
        start_s, end_s = self.active_hours.split("-")
        begin, end = _parse_hm(start_s), _parse_hm(end_s)
        crosses = end_s.strip() == "24:00" or end <= begin
        return datetime.combine(start.date() + timedelta(days=1 if crosses else 0), end)

    def is_cross_midnight_active(self, now: datetime | None = None) -> bool:
        """营业时段跨零点（如 15:00-04:00）且当前处于零点后的营业尾段（00:00~04:00）时返回 True。"""
        now = now or datetime.now()
        start_s, end_s = self.active_hours.split("-")
        start, end = _parse_hm(start_s), _parse_hm(end_s)
        if end == time(0, 0) or end_s.strip() == "24:00" or start <= end:
            return False
        return now.time() < end


def _parse_hm(s: str) -> time:
    s = s.strip()
    if s == "24:00":
        return time(0, 0)
    h, m = s.split(":")
    return time(int(h), int(m))


def _strip_comments(text: str) -> str:
    # 允许整行 // 注释，方便在配置里写说明。
    return "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("//"))


def load(explicit: str | None = None) -> Config:
    candidates = [Path(explicit)] if explicit else [Path.cwd() / "collector.json", PROJECT_DIR / "collector.json"]
    for path in candidates:
        if not path.exists():
            continue
        raw = json.loads(_strip_comments(path.read_text(encoding="utf-8")))
        known = {f.name for f in fields(Config)} - {"config_dir"}
        unknown = set(raw) - known
        if unknown:
            raise ValueError(f"配置里有不认识的项：{', '.join(sorted(unknown))}")
        cfg = Config(**raw)
        cfg.config_dir = path.resolve().parent
        return cfg
    if explicit:
        raise FileNotFoundError(f"找不到配置文件：{explicit}")
    cfg = Config()
    cfg.config_dir = PROJECT_DIR
    return cfg
