# Longe 日历应用设计（D-121）

[全局规划](global-plan.md) · [随附应用](../apps/README.md) · [统一记忆系统设计](memory-system.md) · [视觉系统](../DESIGN.md) · [日历语义包](../semantics/calendar/02-scenarios.md) · [裁定记录](../semantics/decisions.md)

## 1. 定位与边界

日历（`ai.longe.calendar`）是 Longe 的第四款随附应用，定位为**离线岁时日志本 + 记忆素材站 + 轻量提醒收件箱**：

- **零外部联网、纯本机可用**：公历/农历/干支/24 节气/2026–2028 法定节假日与调休、24 节气及 9 大节日宣纸水墨画幅全部本机离线计算与绘制。
- **独立进程与私有目录**：`Longe.Calendar.Worker.dll` 运行在隔离工作进程中，数据存于 `bundled-ai.longe.calendar-v1/private/`，升级换签保留，卸载后可通过 R-43 一键导出可读的 `journal.txt`、`reminders.txt` 与 `calendar.ics`。
- **与工作台协同而不破坏红线**：守住 D-102 防投毒、无痕零痕迹、单日仅本机密级锁以及 Agent 写提醒必经人确认的边界。

## 2. 数据与持久化结构

私有目录文件结构：

- `index.json`：全局递增 `revision`、按日索引摘要（是否含正文、闪念数、情绪、标签、密级、已入记忆条数）与提醒统计。
- `days/<YYYY-MM>.json`：按自然月分文件存放每日日志（`date`、`title`、`mood`、`tags`、`sensitivity`、`body`、`moments`、`memoryLinks`、`digest`）。
- `reminders.json`：全部提醒条目，区分 `pending`（Agent 待收收件箱，上限 50 条）、`active`（已生效）、`done`（已完成）。预留 `source`、`sourceLabel`、`sessionPointer`、`externalId`、`dedupeKey` 与农历年重复字段（`lunarMonth`、`lunarDay`、`lunarLeap`）。
- `journal.txt`、`reminders.txt`、`calendar.ics`：每次写盘原子刷新的可读导出物。

## 3. 接口与跨应用接线

日历随工作台默认建立三条接线（Host R-35）：

1. **`longe.resource.read@1`**：按月暴露日志容器（`month_YYYY-MM`）与 `reminders` 容器，支持 `search` 与码点分段 `readItem`，每篇按当日 `sensitivity`（默认 `public`，开启「仅本机」为 `secret`）返回密级。
2. **`longe.resource.write@1`**：支持标准差异确认写入日志草稿。
3. **`longe.calendar.reminder@1`**（新增正式接口）：
   - `proposeReminder`（写）：默认以 `status="pending"` 落入日历「待收提醒」收件箱；仅宿主受信确认路径（`callerTrustedProxy=true`）允许直接置为 `active` 或由用户确认待收项转正。
   - `listUpcoming`（读）：返回近期到期与待收统计，供宿主顶栏轻提示与工作台确认卡状态同步。

## 4. 日志接入记忆（双轨并进）

1. **手选直存**：日历内选中片段或点「记入记忆」→ 宿主受信弹窗确认分类、密级与置顶 → `POST /api/calendar/memory` 写入 `DesktopSqliteMemoryStore`，相对时间词按该日志自然日（而非当天）锚定 → 回写 `recordMemoryLink` 盖上「已入记忆」印记。
2. **Agent 提炼**：日历点击「请 Agent 提炼记忆」→ 宿主受信弹窗确认日期范围 → 在工作台预填草稿不自动发送 → 模型审阅后用 `propose_memory` 送入「建议记住」队列待用户确认。
3. **按需回查**：非无痕会话中模型可按需调用只读工具 `search_calendar_journal`，结果置于 `<calendar_journal authoritative="false">` 围栏（单条 ≤ 1 KiB、总计 ≤ 8 KiB），按模型出域级别自动跳过 `secret` 仅本机日志并报告跳过计数。

## 5. 视觉与岁时画景

严格遵循 [DESIGN.md](../DESIGN.md)「宣纸清琉」（浅色 `H=85`）与「月夜青墨」（深色 `H=240`）令牌及 6 档字号、3 档整百字重、零负字距规范。顶部岁时画幅采用 2x Canvas 程序水墨渲染，覆盖全部 24 节气与元旦、春节、元宵、清明、端午、七夕、中秋、重阳、冬至 9 大节假日，随所选日期实时映景。
