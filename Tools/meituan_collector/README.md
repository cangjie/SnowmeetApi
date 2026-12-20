# 美团管家采集程序（Python）

用一个**保留登录状态的真实浏览器窗口**打开美团管家（pos.meituan.com），由页面自己请求数据。程序只截获返回结果，存成本地文件。

能抓到的内容：
- 店内、外卖平台、外卖自营的当天全部订单（含取消、退单）
- 每张单的菜品明细和退款明细
- 每天一份菜品档案（221 道菜的规格、价格、套餐组成、分类）

接口与字段说明见 `snowmeet_ai_doc/docs/fnb/2026-10-03-meituan-pos-order-api.md`。

- **适用电脑：** 有桌面、能弹出浏览器窗口的 Windows 或 macOS。
- **登录：** 验证码、滑块都由人在窗口里自己完成，程序不代填、不破解。
- **出口 IP：** 登录时需要中国大陆 IP。

## 安装

需要 **Python 3.11 及以上**（3.10 的 asyncio 超时异常和内置 `TimeoutError` 不是同一个，常驻会报错退出），电脑上装有 Edge 或 Chrome。

Windows：

```bash
py -m venv .venv
```

```bash
.venv\Scripts\python -m pip install -r requirements.txt
```

macOS：

```bash
python3 -m venv .venv
```

```bash
.venv/bin/python -m pip install -r requirements.txt
```

不需要执行 `playwright install`，程序直接用电脑上已有的 Edge 或 Chrome。

## 配置

把 `collector.example.json` 复制成 `collector.json`，再按需修改：

| 配置项 | 说明 |
|---|---|
| `phone` | 登录页预填的手机号 |
| `browser_channel` | `msedge` 或 `chrome` |
| `direct_interface` | **只在电脑开着全局 VPN 时才填**，填本地宽带网卡的名字（Windows 如 `Wi-Fi`，macOS 如 `en0`），让浏览器绕开 VPN、用国内 IP 出网。门店电脑不开 VPN，保持 `null` 即可 |
| `interval_minutes`、`active_hours` | 只在抓取时段（如 `15:00-04:00`）内每几分钟抓一轮，其余时间不抓（见「检查范围」） |
| `server_url`、`server_token` | 心跳上报，见下文「企业微信提醒」。`server_token` 找管理员要，留空就没有提醒 |

`collector.json`、`profile/`（登录状态）、`out/`（抓到的数据）、`.venv/` 都不进 git。

## 运行

```bash
.venv\Scripts\python -m meituan_collector serve
```

- **常驻运行（部署就用这条）：**
  - 浏览器窗口一直开着；
  - 只在抓取时段（`active_hours`，门店用 `15:00-04:00`）内每 `interval_minutes` 分钟抓一轮，其余时间不抓，只每小时看一眼登录还在不在；
  - 服务器触发（`POST /trigger/today`）随时立即抓一轮，只抓店内；
  - 菜品档案、桌台名单每天各抓一次（桌台没抓全时沿用上一份，半小时后再试）。
- **第一次运行：** 窗口停在登录页，手机号已经填好。自己获取并输入验证码；出现滑块也请手动完成。之后登录状态一直保存，重启电脑也不用再登。
- **不要关这个浏览器窗口。**关掉后程序会退出（退出码非 0），由下面配置的自动启动把它重新拉起来。

其它命令（在常驻进程开着时，它们都连到同一个浏览器，不会另开窗口）：

| 命令 | 用途 |
|---|---|
| `python -m meituan_collector once` | 立即抓一轮；加 `--dishes` 强制重抓菜品档案 |
| `python -m meituan_collector probe` | 自检：网络、出口 IP、心跳服务器、浏览器出口 IP、登录状态。结果是一段文字，发给开发人员即可 |
| `python -m meituan_collector cmd pages` | 列出浏览器标签页。还有 goto、click、click-css、fill-css、press、text、shot、eval、frames 等命令，用来勘察页面 |
| `python -m meituan_collector login` | 只打开窗口等人登录 |
| `python -m meituan_collector record` | 录制：把页面发出的所有接口返回存到 `out/record/`，用于勘察新页面 |

## 企业微信提醒（登录失效、电脑停机）

企业微信接口有 IP 白名单，门店电脑发不了消息。所以常驻程序只**每 5 分钟向服务器（SnowmeetApi）上报一次心跳**，状态一变（比如登录失效）就立即上报；提醒由服务器发。心跳只含运行状态（ok / 等登录 / 出错、距上一轮多久、待补抓几天、机器名），不含订单和顾客信息。

| 情况 | 服务器怎么提醒 |
|---|---|
| 美团管家登录失效，程序在等人登录 | 立即提醒；没恢复每 2 小时再提醒一次；重新登录后发「已恢复」 |
| 超过 20 分钟收不到心跳（关机、断网、程序退出） | 提醒一次；没恢复每 6 小时再提醒；恢复上报后发「已恢复」，说明中断了多久 |
| 心跳正常，但超过 2 小时没完成一轮抓取（程序卡住） | 提醒；没恢复每 6 小时再提醒 |

- 收到登录失效提醒后，到采集电脑上，在美团管家窗口里用验证码登录（验证码自己输，滑块自己拖）。
- 等登录期间（只要还在同一个抓取窗口里）的订单，登录后下一轮会抓到；停机跨过的夜晚不会自动补回（见下一节）。
- 不在抓取时段（04:00～15:00）时，心跳照常每 5 分钟上报，「距上一轮多久」报 0，服务器不会误报「卡住」。
- 服务器上的两份配置（工作目录下，不进 git）：
  - `config.meituanCollectorToken`：一行随机字符串，与本机 `collector.json` 的 `server_token` 相同；
  - `config.meituanCollectorNotify`：接收人的企业微信 UserId，多人用 `|` 分隔。
- 检查是否通：运行 `probe`，看「心跳服务器」那一行。
- 电脑开着全局 VPN 时，心跳也从 `direct_interface` 指定的网卡发出。

## 不再补抓（2026-12-11 起）

原来的「开始日期 `start_date`、完整的日子、停机补抓、近 N 天兜底」都去掉了，`collector.json` 里这些项（`start_date`、`backfill_details_per_round`、`previous_day_check_minutes`、`recent_days_count`、`recent_days_per_active_round`、`idle_interval_minutes`）填了也不起作用。
- 电脑停机期间的订单不会自动补回来；只有停机结束后那个抓取时段的第一轮会复查「前一晚」。
- 旧的 `out/coverage.json` 不再读写，可以留着。

## 检查范围与重复抓取

**检查范围（按下单时间，用户 2026-12-11 定）**
- 每轮抓「最近一个营业时段（`active_hours` 的开始，如 15:00）」的单，下单时间从当天 14:00 起算（14:00～15:00 下的也算，用户 2026-12-12 定）：没过零点抓今天 14:00 起的，过了零点抓昨天 14:00 起的。定时抓取仍只在 `active_hours` 内。
- 列表按日期查（过了零点一次查昨天～今天），拿回来按 `orderTime` 筛到窗口里；没有下单时间的行（个别退款行）保留。
- 店内列表要从前一天查起时（过了零点、15:00 复查前一晚），开始时间框设成前一天 14:00，不从 0:00 起；只查今天时不动时间框，外卖列表没有时间框。时间弹层选完不会收起，所以先设时间、再选日期（点日期框会把它收起）。
- 每天进入抓取时段的第一轮，先把前一晚（昨天 14:00～今天 04:00 下的单）完整复查一遍、详情全部重抓，接住夜里和上午才发生的退款、改单；复查过的窗口记在 `out/night_recheck.json`，重启也不重复。
- 窗口所跨各天的「退款单明细」每轮都查；里面出现更早订单的退款，也会把那张原订单补抓下来。
- 服务器触发的那一轮：同一个窗口，只查店内列表和详情，不查外卖、退款单，不复查前一晚。

**每轮做的事**
1. 订单列表切到「全部订单」，取消单、退单都会出现；店内列表还要先切到「下单时间」（`queryTimeType=1`）。
   - 页面默认按「营业日期」（`queryTimeType=4`）查，未结账的单还没有营业日期，「全部订单」里也查不出来；页面不会记住这个选择，每次打开都要切（2026-12-11 实测）。
   - 未结账的单先按营业时段归日（14:00 起下的归当天，过了零点归前一天）；结账后美团给的营业日期不同，订单文件会搬到新目录、版本接着记，旧目录那份删掉。
   - 列表里单独出现的退款单行（单号 88 开头、金额为负）没有订单详情，程序按退款单详情去取，汇总表备注写「退款单」。
2. 判断要不要打开详情：
   - 列表上的状态、金额、退款字段没变 → 不重新打开详情；
   - 新单或这些字段有变化 → 打开订单详情，有退款再打开退款单详情；
   - 每 2 小时（`full_refresh_minutes`）不管变没变都重抓一遍，兜底。
3. 打开「退款单明细」：凡是有新退款、但本地订单里还没有这笔的，重新抓那张原订单。
   - 店内部分退款后，原订单的状态和金额都不变，只能靠这一步发现。

**同一张单只有一个文件**
- 文件名是「类型_完整订单号」，重复抓到就覆盖，不会产生重复。
- 汇总表每轮整张重写，一张单一行。

**变化标志**
内容和上次保存的不一样时（状态、金额、菜品、支付、优惠、退款），程序会：
- 在订单文件里写入 `changed: true`、`version`（第几版）和 `changes`（每次变化的时间和内容，例如「状态 已结账→已撤单」「新增退款 7.00（乌苏 红×1.0），原因：错点」「加菜 拿铁×1.0」）；
- 把旧版本保存到 `orders/营业日/history/类型_订单号_v1.json`；
- 在 `changes_YYYY-MM-DD.csv` 里记一行，日期是发现变化的那天；
- 在汇总表里显示「版本」和「最后变化」。

**和手动操作互不干扰**
常驻抓取、`once`、`cmd` 共用一个浏览器，用 `out/round.lock`、`out/cmd.lock` 两个锁文件协调：
- 正在抓取时，`cmd` 会等这一轮结束再操作；
- 刚用过 `cmd` 的 3 分钟内，常驻程序不开始新的一轮。

## 抓到的文件（`out/`）

| 位置 | 内容 |
|---|---|
| `orders/营业日/{店内｜外卖｜外卖自营}_{订单号}.json` | 每张单一份：列表数据 `list`、详情 `detail`（含菜品明细 `itemList`）、退款单详情 `refunds`、版本与变化记录 |
| `orders/营业日/history/` | 内容变化前的旧版本 |
| `summary_YYYY-MM-DD.csv` | 每个营业日一张汇总表（今天每轮重写，昨天每小时重写），可直接用 Excel 打开，和管家页面对数 |
| `changes_YYYY-MM-DD.csv` | 当天发现的订单变化 |
| `night_recheck.json` | 最近一次复查「前一晚」是哪个窗口（每个窗口只复查一次） |
| `dishes/catalog_YYYY-MM-DD.json` | 菜品档案 |
| `tables/tables_YYYY-MM-DD.json` | 桌台名单（小程序选桌用，触发服务 `GET /tables` 返回最近一份） |
| `logs/` | 日志 |
| `debug/` | 出错时自动保存的截图和现场记录 |
| `probe/` | 自检报告 |

外卖收货人的姓名、电话、地址，以及文本里的手机号，保存前都已替换成 `***`。

## 开机自动启动

### Windows（计划任务）

用要运行采集的那个 Windows 账号，在 PowerShell 里执行（把路径换成实际位置）：

```powershell
$d = 'C:\meituan_collector'
$a = New-ScheduledTaskAction -Execute "$d\.venv\Scripts\pythonw.exe" -Argument '-m meituan_collector serve' -WorkingDirectory $d
$t = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$s = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit 0 -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName MeituanCollector -Action $a -Trigger $t -Settings $s
```

- 这样设置后，用户登录 Windows 时启动，异常退出 1 分钟后自动重启。
- 用 `pythonw.exe` 运行不会出现命令行窗口，日志只写进 `out/logs/`。
- 不要做成 Windows 服务：服务没有桌面，浏览器窗口出不来，登录失效时没人能处理。
- 电脑要设成开机自动登录 Windows、不睡眠。

### macOS（launchd）

在 `~/Library/LaunchAgents/com.snowmeet.meituan-collector.plist` 写入以下内容（把路径换成实际位置），然后运行 `launchctl load ~/Library/LaunchAgents/com.snowmeet.meituan-collector.plist`。

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>com.snowmeet.meituan-collector</string>
  <key>ProgramArguments</key><array>
    <string>/Users/你/meituan_collector/.venv/bin/python</string>
    <string>-m</string><string>meituan_collector</string><string>serve</string>
  </array>
  <key>WorkingDirectory</key><string>/Users/你/meituan_collector</string>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
</dict></plist>
```

- LaunchAgent 在用户登录后运行，能弹出浏览器窗口；`KeepAlive` 负责退出后自动重启。
- Mac 要设成自动登录、不睡眠。

## 升级

1. 停掉自动启动（Windows 在「任务计划程序」里结束 MeituanCollector 任务；Mac 运行 `launchctl unload`）。浏览器会随之关闭。
2. 替换代码文件。
3. 重新启动。

`collector.json`、`profile/`、`out/` 保留不动，就不用重新登录。

## 换电脑

**同一时间只能有一台电脑在跑**：两台同时跑会重复抓取，服务器收到的心跳也会混在一起。

1. 旧电脑：停掉采集程序和它的自动启动。
2. 新电脑：装 Python 3.11+ 和 Edge（或 Chrome），把整个 `meituan_collector` 文件夹拷过去，或者从 git 拉取 SnowmeetApi 的 `ai` 分支。
3. 从旧电脑拷过来：
   - `collector.json`：手机号、开始日期、`server_token` 都在里面。
   - `out/`：已抓的订单。拷过来历史就还在；不拷也行，新电脑只从当前窗口起抓，旧电脑上的数据要自己合并。
4. 不要拷：
   - `.venv/`：里面写死了旧电脑的路径，要在新电脑上重建。
   - `profile/`：浏览器把登录信息按电脑和系统用户加密，拷过去也用不了，要在新电脑上重新登录一次。
5. 改 `collector.json` 的 `direct_interface`：新电脑不开 VPN 就设为 `null`；开着 VPN 就填新电脑上本地宽带网卡的名字。名字填错的话，程序会启动失败。
6. 按「安装」一节建 `.venv` 并安装依赖。先运行 `probe --no-browser`，确认出口是中国大陆 IP、「心跳服务器」一行显示通过。
7. 运行 `serve`，在弹出的 Edge 里用验证码登录。最后按「开机自动启动」一节配置自动启动。

新电脑开始上报心跳后，服务器会发一条「已恢复上报」的提醒；停机期间的订单会自动补抓。

## 测试

```bash
.venv\Scripts\python -m unittest discover -s tests -t .
```
