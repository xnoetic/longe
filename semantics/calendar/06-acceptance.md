# 日历：验收样例

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [待裁定](open-questions.md) · [进度](progress.md)

| 编号 | 对应场景与规则 | 验收标准 | 校验方式 |
| --- | --- | --- | --- |
| A-1 | S-1，R-1 | 全新启动打开工作台后，随附日历自动安装一次并默认接通 `longe.resource.read@1`、`longe.resource.write@1`、`longe.calendar.reminder@1`；卸载后重启三次不再自动装回；导出包含 `journal.txt`、`reminders.txt`、`calendar.ics`。 | `Longe.Host.Tests`（`CalendarHostTests`）+ `BundledScenarios` |
| A-2 | S-2，R-2 | 离线算法准确核对 2026-12-31（农历冬月廿三 · 丙午年 庚子月 己卯日）、2027-01-01（农历冬月廿四 · 丙午年 庚子月 庚辰日 · 元旦）、2027-02-04（立春 · 丁未年 壬寅月 甲寅日）、2027-02-06（农历正月初一 · 丁未年 壬寅月 丙辰日 · 春节）、2027-03-21（春分）与法定节假日/调休表，并验证 2000–2050 年全区间干支年月日连续与交节不变量；24 节气与 9 大节日均渲染对应昼夜画幅且零外网请求。周历用方向键跨周，焦点跟着日期走，不能选中范围外的日期。样式过 `build/check-typography.py`。 | `tests/calendar-almanac.test.mjs` + `tests/browser/calendar.test.mjs` + `build/check-typography.py` |
| A-3 | S-3，R-3 | 写入当日日志、多条闪念、情绪标签与 120,000 字长日志分段保存后重开完全一致；「那年今日」命中他年同月日；站内搜索命中日志与闪念，清空或离开搜索后旧结果不再弹出。并发过期 `revision` 返 `STALE` 不覆盖。 | `Longe.Host.Tests`（`CalendarHostTests`）+ `tests/browser/calendar.test.mjs` |
| A-4 | S-4，R-6 | 当日同时存在普通会话与无痕会话时，`/api/calendar/footprint` 与日历足迹区仅显示普通会话和当日记忆，无痕会话零泄露；点「生成今日草稿」只用当天的内容，本地填入编辑区且不自动保存或发模型。 | `CalendarHostTests` + `tests/browser/calendar.test.mjs` |
| A-5 | S-5，R-4 | 在 2027-01-01 日志中点击「记入记忆」，经宿主受信弹窗确认后写入桌面统一记忆库，相对时间「明天」锚定为 `2027-01-02`，日历对应条目展示「已入记忆」印记；拒绝非随附或未点击伪造请求。 | `CalendarHostTests` + `tests/browser/calendar.test.mjs` |
| A-6 | S-6，R-4 | 点击「请 Agent 提炼记忆」经受信弹窗确认后仅在工作台预填草稿不自动发送；模型调用 `propose_memory` 落入待确认队列，未经人点确认不参与召回。 | `tests/browser/calendar.test.mjs` |
| A-7 | S-7，R-4 | 非无痕会话调用 `search_calendar_journal` 命中普通日志并返回 `<calendar_journal authoritative="false">` 围栏；单日开启「仅本机」锁（`secret`）后，外部云模型检索确定性跳过该日且只返回跳过计数、零正文泄露；无痕会话与停用/撤接线后拒收。按 D-130，切为仅单次授权后不再自动回查。关闭某月后，该月不占搜索名额，也不计作已用。 | `CalendarHostTests` + `Longe.Agent.Tests` |
| A-8 | S-8，R-3 | 新建单次、每周、农历年重复提醒。重复提醒显示起始日，农历三十遇小月在廿九标记。时刻有歧义时保留输入，不写入。连续添加时，上一条的回执不会清掉新填的时刻或重复方式。切换完成状态与删除正常，导出 `.ics` 含有效 `VCALENDAR`/`VEVENT`；顶栏正确呈现今日到期与待收计数徽标。 | `CalendarHostTests` + `tests/browser/calendar.test.mjs` |
| A-9 | S-9，R-5 | 非无痕会话中模型调用 `propose_calendar_reminder` 后落入日历「待收提醒」收件箱（`pending`）且工作台展示轻量确认卡；点「放进日历」或在日历点「收下」转为 `active`，点「忽略」物理删除；同 `dedupeKey` 幂等不重复；满 50 条返 `INBOX_FULL`；沙箱伪造 `autoAccept=true` 被拒；无痕会话禁用工具。 | `CalendarHostTests` + `tests/browser/calendar.test.mjs` |
| A-10 | R-1、R-7 | 随附签名验证 `dotnet run --project build/PrepareBundledApp` 通过，包体 ≤ 512 KiB；存储暂停时写入类操作返 `STORAGE_PAUSED`，读取与忽略待收照常。 | `PrepareBundledApp` + `CalendarHostTests` |
| A-11 | S-3、S-8，R-3、R-4 | 写到一半记闪念、加提醒，草稿不丢。切日或放弃草稿时，读完之前不可改写标签和正文。别处改了同一天时先提示、再次显式保存才覆盖，记入记忆和请 Agent 提炼都不能代为确认。保存失败时切换日期仍留在原日；「仅本机」点一下即落盘；每日提醒完成一天后次日照常出现；资源写入后再读逐字一致且闪念保留。 | `CalendarHostTests` + `tests/browser/calendar.test.mjs` |
| A-12 | S-10，R-1、R-7、R-8 | 本机 `gh` 状态探测仅返回账号元数据、零令牌字段，且未切入「Vibe 痕迹」前绝不触发调用；多账号双通道采集正确去重默认分支与活跃 PR 分支 commits、合并同日 PR 多动作并输出按人物/仓库/24 小时汇总；人物别名配置（如 `yiqi -> [EanCuznaivy, Yiqi]`）持久化至 `vibe-config.json` 并校验跨人物账号唯一与 `revision` 冲突、重载保留；柔雕白瓷「Vibe 痕迹」页支持 4 标签键盘游走、全部人物对比、六维本地即时筛选（零额外 `gh` 调用）、单账号失败局部标注不连累他人、点击条目经宿主白名单打开 `https://github.com/...` 与「填入当日日志」仅写草稿不自动保存；5 分钟缓存与已定稿历史日期落盘缓存命中、当日半天数据次日重取、不完整结果给出警告且不缓存、次日再更新的 PR 不丢历史提交、换日竞态与查询失败不显示他日结果、超过 20 个账号分批查询、SingleFlight 合并并发且 `STORAGE_PAUSED` 不写盘；非 UI 请求与非 `https://github.com/...` 跳转一律被拒。 | `CalendarVibeTests` + `CalendarHostTests` + `RouteContractTests` + `tests/browser/calendar.test.mjs` |
| A-13 | S-11，R-8 | 本机无 `gh` 可执行文件时，关闭白瓷 GitHub 窗口后日历仍经 `ai.longe.github.activity@1` 展示当日与历史缓存活动并标注「只含已授权仓库」与 `fetchedAt`；`gh` 与 GitHub 应用同开同一账号时优先 `gh` 且双源结果按 `(host, repo, sha)` 与 `(host, repo, number)` 严格去重；接线授权页显式告知日历可见私有仓名与标题。 | `CalendarVibeTests` + `GitHubAppHostTests` + `tests/browser/github.test.mjs` |
