# 日历：进度

## 主线

| 主线 | 阶段 | 备注 |
| --- | --- | --- |
| F-1 | 验收通过 | D-121 随附默认安装一次（卸载/停用不重装）、零常驻进程与 2000–2050 离线历法/24 节气/72 候/2026–2028 法定节假日及昼夜 Canvas 画景，已在 macOS arm64 通过 `calendar-almanac.test.mjs`、`CalendarHostTests`、`bundled.test.mjs`、`desk.test.mjs`、`calendar.test.mjs` 及 2027 元旦（浅色）/春节（深色）截图目检；Linux/Windows 实机未验证。 |
| F-2 | 验收通过 | D-121 每日日志（120,000 字分段存取、乐观锁、站内搜索）、闪念流、那年今日、今日 Longe 非无痕足迹只读聚合与本地草稿拼接及 `STORAGE_PAUSED` 保护，已在 macOS arm64 通过 `CalendarHostTests`、`CalendarAgentTests` 与 `calendar.test.mjs` 验收；Linux/Windows 实机未验证。 |
| F-3 | 验收通过 | D-121 日志双轨接入桌面记忆（手选日志经宿主受信弹窗按日志日期锚定直存 `DesktopSqliteMemoryStore` 并盖「已入记忆」、一键带入工作台草稿由 Agent 提炼进 `PendingCandidate`、`search_calendar_journal` 按需只读回查与单日「仅本机 (`secret`)」锁），已在 macOS arm64 通过 `CalendarHostTests`、`CalendarAgentTests` 与 `calendar.test.mjs` 验收；真实外部云模型对话实测与 Linux/Windows 实机未验证。 |
| F-4 | 验收通过 | D-121 本地提醒、农历年重复（含 2027/2028 春节跨年验证）、RFC 5545 `.ics` 导出、零拉起顶栏提醒徽章，以及 `longe.calendar.reminder@1` / `propose_calendar_reminder` 对话轻量确认卡与 50 条待收收件箱防冒充边界，已在 macOS arm64 通过 `CalendarHostTests`、`CalendarAgentTests` 与 `calendar.test.mjs` 验收；真实外部云模型触发对话卡片实测与 Linux/Windows 实机未验证。 |
| F-5 | 已实现 | D-138 Vibe Coding 痕迹全链路（宿主 `gh` 双通道采集、两级缓存、SingleFlight、`vibe-config.json` 多账号人物分组、外壳桥接与柔雕白瓷第四页「Vibe 痕迹」含 24 小时脉搏、全部人物对比、六维本地筛选与填入当日日志草稿），已在 macOS arm64 通过 `CalendarVibeTests`、`CalendarHostTests`、`RouteContractTests`、`calendar-almanac.test.mjs`、`calendar.test.mjs`（含亮/暗双主题及 780px 窄屏渲染图目检）与 `check-typography.py`；合并前评审修复后，在 Linux x64 通过 `CalendarVibeTests` 与 `calendar.test.mjs`（失败日、慢响应换日、分批查询及渲染图目检），并用真实 `gh` 读取五个高产日核对采集；浏览器端到端使用确定性本地 `gh` 桩，Windows 实机未验证。 GitHub 应用快照作第二来源见 S-11（D-144 Q4、#441），该场景完成前本主线按「已实现」计。 |
| F-6 | 验收通过 | D-150 外部应用（账本）周期订阅托管提醒联动（`syncManagedReminders` 仅允许宿主受信代理按调用方作用域幂等同步、支持 `quarterly` 周期与 `advanceDays` 提前天数倒推、31 日月末平闰年夹紧、`.ics` 导出、`ReadCalendarSummaryNoSpawn` 零拉起计数、托管防误删与单期完成勾选、回跳账本订阅）；已在 macOS arm64 通过 `CalendarHostTests`、`LedgerTests`、`calendar.test.mjs`、`ledger.test.mjs`（含真机托管提醒截图目检）、`check-typography.py` 与 `check-workspace.sh`。合并前评审修复后，在 Linux x64 通过 `CalendarHostTests` 与 `ledger.test.mjs`（托管提醒、双向定位及截图目检）；修复后的 macOS、Windows 与桌面版 WKWebView 未验证。 |

PR #382 评审后补齐草稿保留、同日冲突、按天完成提醒、「仅本机」即时生效与资源读写口径（A-11）。改动后在 Linux x64 通过 `CalendarHostTests`、`CalendarAgentTests`、`calendar-almanac.test.mjs` 与 `calendar.test.mjs`；上表 macOS 结果取自评审改动之前，改动后的 macOS/Windows 与真实云模型未验证。

评审 #386 时在 macOS arm64 回放了保存冲突后点「记入记忆」和「请 Agent 提炼」、切日时输入标签、上一条提醒还在保存时修改时刻和重复方式、清空搜索后打开菜单、周历跨周与农历小月。日历单测和真实宿主浏览器用例共 9 项通过。使用旧版写入的「仅本机」日志、状态、标签、闪念和每周提醒，换签重启后仍可读取，详见[复盘 386](../../docs/postmortems/386-calendar-interactions.md)。

D-129 换了三个页面的界面：柔雕白瓷，一页只浮起一块瓷面，少用的操作平时收起，数据和确认门槛不变。改动后在 macOS arm64 通过 `calendar-almanac.test.mjs`、`calendar.test.mjs`、`bundled.test.mjs`、`desk.test.mjs` 与宿主日历测试，旧版写下的日志、闪念和提醒换上新版后原样还在；顺带补上三处会丢字或记错日期的情形，见[复盘 382](../../docs/postmortems/382-calendar-draft-loss.md)；键盘走查、360–1900px 各档宽度、文字对比度和触屏布局在 Chrome 里另外查过，系统 WebKit 里核对过排版和打字时的光标。Linux、Windows 实机与真实云模型未验证。

## 场景

| 场景 | 状态 | 备注 |
| --- | --- | --- |
| S-1 | 完成 | 随附包签名、首次随工作台自动安装一次、卸载/停用不重装、R-43 压缩包导出与私有目录保留（`CalendarHostTests`、`bundled.test.mjs`、`desk.test.mjs` 通过）。 |
| S-2 | 完成 | 2000–2050 离线农历/干支历法（立春换年、十二节配五虎遁换月、连续六十甲子纪日）/24 节气/72 候、2026–2028 法定休班与昼夜 33 景 Canvas 画景。D-129 起直接画在瓷面上，题款下不落笔、同一节气换哪天都是同一幅；当天题款依次呈现农历、干支年月日与节气物候（macOS arm64 通过 `calendar-almanac.test.mjs` 10/10、`CalendarHostTests` 10/10、`check-typography.py`、`PrepareBundledApp` 与 `calendar.test.mjs` 亮/暗双截图目检；Linux/Windows 未验证）。 |
| S-3 | 完成 | 每日日志（120,000 字分段保存、`STALE` 乐观锁、`STORAGE_PAUSED` 只读保护）、闪念流、那年今日、年度热力图与站内搜索。D-129 起没存下来的原因写在保存按钮旁边，会盖掉别处改动时按钮写作「覆盖保存」（`CalendarHostTests` 与 `calendar.test.mjs` 通过）。 |
| S-4 | 完成 | 今日 Longe 足迹只读聚合（严格排除无痕/空白/教程会话）与本地零模型草稿拼接（`CalendarAgentTests` 与 `CalendarHostTests` 通过）。 |
| S-5 | 完成 | 手选日志或闪念经宿主受信弹窗按日志日期锚定相对日期直存 `DesktopSqliteMemoryStore` 并盖「已入记忆」（`CalendarHostTests`、`CalendarAgentTests` 与 `calendar.test.mjs` 通过）。 |
| S-6 | 完成 | 「请 Agent 提炼」经宿主确认后预填工作台草稿（绝不自动发送），引导 Agent 经 `propose_memory` 进待确认队列（宿主弹窗与草稿桥接已实现并过单测；真实云模型在线提炼未实测）。 |
| S-7 | 完成 | `search_calendar_journal` 按需只读检索与单日「仅本机 (`secret`)」锁对云模型零泄露跳过（`CalendarHostTests`、`CalendarAgentTests` 通过；真实云模型在线调用未实测）。 |
| S-8 | 完成 | 本地提醒、公历/农历每年重复、RFC 5545 `.ics` 受信下载导出与零拉起顶栏提醒徽章（`CalendarHostTests` 与 `calendar.test.mjs` 通过）。 |
| S-9 | 完成 | `longe.calendar.reminder@1` 与 `propose_calendar_reminder` 待收收件箱（上限 50、幂等去重、防 `autoAccept` 冒充、磁盘满仍允许忽略清理）及工作台轻量确认卡（`CalendarHostTests` 与 `CalendarAgentTests` 通过；真实云模型触发对话卡片未实测）。 |
| S-10 | 完成 | D-138 宿主 `gh` CLI 按需采集、双通道去重、人物别名配置（`vibe-config.json`）、两级缓存与柔雕白瓷「Vibe 痕迹」视图已贯通（`CalendarVibeTests`、`CalendarHostTests`、`RouteContractTests` 与 `calendar.test.mjs` 亮/暗/窄屏目检通过；Linux x64 已验证，采集另用真实 `gh` 核对；端到端用本地 `gh` 桩，Windows 未验证）。 |
| S-11 | 进行中 | D-144 Q4、#435、#441、#443　没有 `gh` 时逐账号改用 GitHub 应用留下的快照，跳过待擦除分区并说明只含已授权仓库，快照范围外不当作没有活动；有 `gh` 时按提交与编号去重。已在 Linux x64 通过 `GitHubEcosystemTests` 与 `CalendarVibeTests`；线上真账号未验证。 |
| S-12 | 完成 | A-14、D-150。托管周期提醒 `syncManagedReminders`、每季重复、`advanceDays` 提前天数倒推、单期勾选、禁止误删与回跳账本（`CalendarHostTests`、`LedgerTests`、`ledger.test.mjs` 与真机截图目检通过）。 |
