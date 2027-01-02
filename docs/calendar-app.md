# Longe 日历应用设计（D-121）

[全局规划](global-plan.md) · [随附应用](../apps/README.md) · [统一记忆系统设计](memory-system.md) · [视觉系统](../DESIGN.md) · [日历语义包](../semantics/calendar/02-scenarios.md) · [裁定记录](../semantics/decisions.md)

## 1. 定位与边界

日历（`ai.longe.rili`）是 Longe 的第四款随附应用，定位为**离线岁时日志本 + 记忆素材站 + 轻量提醒收件箱**：

- **日历本身零外网直连、按需经宿主查 GitHub**：公历/农历/干支/24 节气/2026–2028 法定节假日与调休、24 节气及 9 大节日的山水画景全部本机离线计算与绘制；「Vibe Coding 痕迹」视图（D-138）的 GitHub 查询仅在用户进入或刷新时由宿主进程调用本机 `gh` CLI 执行，页面与后台工作进程仍保持 `network` 为空。
- **独立进程与私有目录**：`Longe.Calendar.Worker.dll` 运行在隔离工作进程中，数据存于 `bundled-ai.longe.rili-v1/private/`，升级换签保留，卸载后可通过 R-43 一键导出可读的 `journal.txt`、`reminders.txt` 与 `calendar.ics`。
- **与工作台协同而不破坏红线**：守住 D-102 防投毒、无痕零痕迹、单日仅本机密级锁以及 Agent 写提醒必经人确认的边界。

## 2. 数据与持久化结构

私有目录文件结构：

- `index.json`：全局递增 `revision`、按日索引摘要（是否含正文、闪念数、情绪、标签、密级、已入记忆条数）与提醒统计。
- `days/<YYYY-MM>.json`：按自然月分文件存放每日日志（`date`、`title`、`mood`、`tags`、`sensitivity`、`body`、`moments`、`memoryLinks`、`digest`）。
- `reminders.json`：全部提醒条目，区分 `pending`（Agent 待收收件箱，上限 50 条）、`active`（已生效）、`done`（已完成）。预留 `source`、`sourceLabel`、`sessionPointer`、`externalId`、`dedupeKey` 与农历年重复字段（`lunarMonth`、`lunarDay`、`lunarLeap`）。
- `vibe-config.json`：Vibe Coding 痕迹的人物分组配置（将多个 GitHub 账号归并到同一命名如 `yiqi -> [EanCuznaivy, Yiqi]`、默认筛选人物与合并提交偏好），随私有目录换签保留。
- `journal.txt`、`reminders.txt`、`calendar.ics`：每次写盘原子刷新的可读导出物（Vibe Coding 流水账与宿主缓存不混入导出物）。

## 3. 接口与跨应用接线

日历随工作台默认建立三条接线（Host R-35）：

1. **`longe.resource.read@1`**：按月暴露日志容器（`month_YYYY-MM`）与 `reminders` 容器，支持 `search` 与码点分段 `readItem`，每篇按当日 `sensitivity`（默认 `public`，开启「仅本机」为 `secret`）返回密级。
2. **`longe.resource.write@1`**：支持标准差异确认写入日志草稿。
3. **`longe.calendar.reminder@1`**（新增正式接口）：
   - `proposeReminder`（写）：默认以 `status="pending"` 落入日历「待收提醒」收件箱；仅宿主受信确认路径（`callerTrustedProxy=true`）允许直接置为 `active` 或由用户确认待收项转正。
   - `syncManagedReminders`（写，D-150）：供已接线并经宿主受信代理转发的随附应用（如账本 `ai.longe.zhangben`）按调用方作用域幂等同步周期托管提醒（支持 `quarterly` 与 `advanceDays` 提前回算），直接生效并标注来源，支持单期完成勾选，整条修改与删除交回源应用管理。
   - `listUpcoming`（读）：返回近期到期与待收统计，供宿主顶栏轻提示与工作台确认卡状态同步。

## 4. 日志接入记忆（双轨并进）

1. **手选直存**：日历内选中片段或点「记入记忆」→ 宿主受信弹窗确认分类、密级与置顶 → `POST /api/calendar/memory` 写入 `DesktopSqliteMemoryStore`，相对时间词按该日志自然日（而非当天）锚定 → 回写 `recordMemoryLink` 盖上「已入记忆」印记。
2. **Agent 提炼**：日历点击「请 Agent 提炼记忆」→ 宿主受信弹窗确认日期范围 → 在工作台预填草稿不自动发送 → 模型审阅后用 `propose_memory` 送入「建议记住」队列待用户确认。
3. **按需回查**：非无痕会话中模型可按需调用只读工具 `search_calendar_journal`，结果置于 `<calendar_journal authoritative="false">` 围栏（单条 ≤ 1 KiB、总计 ≤ 8 KiB），按模型出域级别自动跳过 `secret` 仅本机日志并报告跳过计数。

## 5. 界面与岁时画景（D-129）

界面用柔雕白瓷，颜色、高度和部件规则见 [DESIGN.md](../DESIGN.md)「日历」。字号、字重、行高和动效曲线仍与全局一致。

![日历页，浅色：左边月历，中间当天的日志，右边提醒和闪念](assets/calendar-1440.webp)

![同一天的深色](assets/calendar-dark-1440.webp)

图里的日志、提醒和闪念都是演示用的样例。

| 视图 | 内容 |
| --- | --- |
| 日历 | 左边是月历，中间是当天的画景、题款和日志，右边是当天的提醒、闪念、那年今日和 Longe 足迹；没有内容的那一段不出现 |
| 提醒 | 左边新建提醒、收下或忽略待收提醒，右边按「之前未完成、今天、接下来、重复提醒、已完成」分组。重复提醒写明起始日，农历三十遇小月在廿九提醒 |
| 岁时足迹 | 一年的日志深浅图，和二十四节气各一幅小图；点哪一天就回到哪一天。年份旁边是这一年写了几天，右边是历年累计 |
| Vibe 痕迹 | 柔雕白瓷第四页（D-138）：左栏落台面选日期、查看本机 `gh` 账号状态、管理追踪人物（支持把多个 GitHub 账号统一命名，如 `yiqi -> [EanCuznaivy, Yiqi]`）与点击筛选涉及仓库；右侧单块瓷面展示四项统计、24 小时活跃脉搏、全部人物产出对比、六维本地即时筛选（类型、账号、可见性、隐藏合并、仓库、关键词）、局部失败提示、可点击跳 GitHub 的流水账与「填入当日日志」草稿按钮 |

- **平时只露内容，操作收起来**：

  | 要做的事 | 在哪里 |
  | --- | --- |
  | 记这一天的状态 | 标题下面的小圆珠 |
  | 生成今日草稿、请 Agent 提炼、记入记忆 | 日志右下角的「⋯」 |
  | 加提醒、记闪念 | 右栏的「＋」那一行，点进去才有时刻、重复和按钮；写了一半离开也不会收起 |
  | 换年份 | 点月份，再翻年 |
  | 搜索 | 右上角的图标 |
  | 导出 `.ics` | 「提醒」的右上角 |
  | 看提醒的来源和备注 | 指到标题（触屏点一下），或者去「提醒」 |

- **月历**：不在今天时，月份旁边有「今天」。指到有记号的日子，写出当天的标题和提醒。窗口够高（`780px` 起）时，下面列出这一周写过日志或有提醒的日子，选中的那天始终露在外面。两头露出来的邻月日子也打记号，跨年也一样。每天重复的提醒不打记号，否则每一格都一样。
- **待收提醒**：月历下面只提示一行，点开到「提醒」里收下或忽略。
- **Longe 足迹**：换日期和回到窗口时自己重新读。
- **保存**：没存下来的原因写在保存按钮旁边。再保存一次就会盖掉别处的改动时，按钮改写成「覆盖保存」。标签写了没按回车，保存或换日期时一并存在原来那一天。「记入记忆」和「请 Agent 提炼」都不会替你确认覆盖。
- **放不下时先收起来**：当天提醒超过 6 条先列 5 条，其余点开再看；标签只露一行，多的写成「+3」；提醒标题最多两行，指到时写全。
- **画景**：山石逐像素算出墨色，树、船、花枝用笔画，画在透明画布上，底下的瓷面就是留白。覆盖 24 节气与元旦、春节、元宵、清明、端午、七夕、中秋、重阳、冬至，日夜各一套。同一节气里换哪天都是同一幅，题款底下不落笔，印只在交节那天和节日盖。只在换节气或节日、换深浅色、换尺寸时重画；24 幅小图分到几帧里画，不挡点按。没有提醒时，「提醒」里画当季的一幅。
- **时刻**：可以点选，也可以直接打字，认得 `930`、`9点半`、`下午三点一刻`。读不懂的会说明，不会存成别的时间；「晚上 12 点」说不准是哪一天，也算读不懂。
- **窄窗口**：窄于 `1080px` 时右栏接到日志下面，正文随内容长高，正文露出两行以后，保存栏贴在窗口底边；窄于 `820px` 时改成一列，月历先收成一周，点「展开整月」打开。用上下方向键可以跨周移动焦点。窗口太矮时，左栏整列滚动。

页面源码在 `apps/calendar/`：`almanac.js` 是历法，`scenes.js` 是画景，`controls.js` 是控件（下拉、菜单、日期、月份、时刻、浮层、图标说明），`vibe.js` 是 Vibe Coding 痕迹页逻辑，`calendar.js` 是页面和数据，`calendar.css` 是样式。

## 6. Vibe Coding 痕迹与人物分组（D-138）

为展示指定 GitHub 账号在某一自然日内的开发流水账，整体按职责拆分为四层：

1. **宿主采集与缓存层（`Longe.Host`）**：
   - `GET /api/calendar/vibe/status`：只读探测本机 `gh` CLI 安装与登录状态，返回当前激活账号 `activeLogin` 与已登录账号元数据（不含令牌）。
   - `POST /api/calendar/vibe/query`：按本机自然日（`YYYY-MM-DD` 与时区偏移）和人物/账号列表执行双通道采集——GraphQL `search(type: ISSUE)` 拉取当日新建 Issue/PR、关闭 Issue、合并 PR 与活跃 PR 分支 commits（含当日之后又更新过的 PR），REST `search/commits` 补齐默认分支 commits，按 `(repo, sha)` 去重并合并同对象同日多动作；提供按人物/账号/类型/仓库/可见性/合并提交/关键词筛选与汇总统计（总计、按人物、按仓库、24 小时活跃分布）。
   - `POST /api/calendar/vibe/open`：校验 `https://github.com/...` 白名单后由宿主打开系统默认浏览器查看对应 PR/Issue/Commit。
   - **缓存与保护**：按 `(date, login)` 提供 SingleFlight 去重与「内存 + 宿主私有磁盘目录 `<home>/cache/calendar-vibe/`」两级缓存（5 分钟 TTL；该日结束满 10 分钟后取得的完整结果才长期保留供离线回看，不完整的结果不缓存，`forceRefresh=true` 强制重拉；`STORAGE_PAUSED` 时不写盘）；单账号不存在或限流局部标出，绝不将失败伪装为 0 条记录。
2. **日历 Worker 配置层（`Longe.Calendar.Worker`）**：
   - 新增 `getVibeConfig` 与 `saveVibeConfig` 两个私有操作，以 `vibe-config.json` 原子保存追踪人物与 GitHub 账号绑定关系（上限 30 人物 × 10 账号，login 忽略大小写全局唯一，乐观锁 `revision` 校验与 `STORAGE_PAUSED` 保护）。
3. **宿主外壳桥接（`web/shell.js`）**：
   - 仅向活跃随附日历页面开放 `window.Longe.calendarVibeStatus()`、`window.Longe.calendarVibeQuery(payload)` 与需真实用户点击的 `window.Longe.calendarOpenGithubUrl(url)`。
4. **柔雕白瓷前端视图（`apps/calendar/vibe.js`）**：
   - 沿用 D-129「一页一块瓷、左栏落台面、平时只露内容」设计；仅在用户切入「Vibe 痕迹」页时按需探测 `gh` 与拉取数据，筛选全部本地即时完成不重打接口，点「填入当日日志」切回日历并将当前筛选流水账追加到草稿区（不自动保存）。
