# 账本：验收样例

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [待裁定](open-questions.md) · [进度](progress.md)

| 编号 | 对应场景与规则 | 验收标准 | 校验方式 |
| --- | --- | --- | --- |
| A-1 | S-1，R-1、R-2、R-5 | 从案头首次打开看到空账本与「已保存」，能点击「载入示例数据」或直接选分类记一笔；新增支出后总览转鼓、影青釉池、账户余额与流水明细立即同步重算；整页刷新后新增记录与余额仍在。 | `tests/browser/ledger.test.mjs`、`tests/ledger-model.test.mjs` |
| A-2 | S-2，R-1 | 切换「净结余 / 支出 / 收入」三态时，影青釉池分别展示储蓄率与 30% 健康线、预算占用与预算线、较半年均值与均值线；点击超支月份进入琥珀橙告警态并显示「超预算」金额；基准线标签不压盖数据点。 | `tests/browser/ledger.test.mjs`、`tests/ledger-model.test.mjs` |
| A-3 | S-3，R-1、R-6 | 账户页切换叠卡、翻转背面查看月度汇总、校准余额补记差额、内部划转同步增减两卡且不计入月度支出、新建账户与调整提醒线滑块均持久生效；界面中无冻结银行卡、CVV 等伪金融控件。 | `tests/browser/ledger.test.mjs`、`tests/ledger-model.test.mjs` |
| A-4 | S-4，R-7 | 明细页筛选、搜索与删除回滚余额正确；粘贴或导入含引号、BOM 与坏行的 CSV 文本先显示预览，确认后批量入账并跳过坏行；导出 CSV 对公式前缀字符转义，后台私有目录同步写出可读 `transactions.csv` 与 `ledger-summary.md`。 | `tests/ledger-model.test.mjs`、`LedgerTests`、`tests/browser/ledger.test.mjs` |
| A-5 | S-5，R-1 | 预算页拖动月度预算上限滑块后，总览影青釉池的预算线与告警状态同步重算并落盘，刷新后保持新上限。 | `tests/browser/ledger.test.mjs` |
| A-6 | S-6，R-2、R-3、R-4、R-5 | 超 100 KiB 中文账本分段读写跨进程往返逐字节一致；旧修订保存返回 `conflict` 不覆盖磁盘；坏 JSON 返回 `unreadable`、高版本 `schema` 返回 `newer`；每日副本能恢复；真宿主双窗冲突与断写重试正常。 | `LedgerTests`、`tests/browser/ledger.test.mjs` |
| A-7 | S-7，R-8 | 经 `longe.resource.read@1` 可列出 `ledger-main` 容器与各月明细，按码点分段读与游标检索完整准确，密级为 `secret`，坏文件返回失败而非空结果。 | `LedgerTests` |
| A-8 | [DESIGN.md](../../DESIGN.md)、[随附应用](../../apps/README.md) | CSS 通过字体令牌校验，签名包与后台程序通过 `PrepareBundledApp` 核对，深浅色跟随 Longe 宿主切换且全程零外部网络请求、零控制台报错。 | `build/check-typography.py`、`dotnet run --project build/PrepareBundledApp`、`tests/browser/ledger.test.mjs`（含 `ledger-light.png` / `ledger-dark.png` 人工核图） |
| A-9 | S-8、S-9，R-9、R-10 | 新增一笔周期 AI 订阅（含美元离线折算与多节点提醒组）后落盘并在无需打开日历窗口时同步生成日历生效提醒（含每季周期、31 日月末吸附及提前天数倒推与 `.ics` 导出）；修改订阅后同步更新；点击「取消订阅」后未来续费提醒立即停止、过往流水保留、可选一次性到期备忘正常生效，「重新订阅」可恢复提醒。 | `tests/ledger-model.test.mjs`、`LedgerTests`、`CalendarHostTests`、`tests/browser/ledger.test.mjs` |
| A-10 | S-10，R-9、R-10 | 到期点击「记本期账」以整数分写入支出流水并扣减账户余额（同周期防重复）；日历停用或撤回 `longe.calendar.reminder@1` 接线时账本保存不受阻塞并提示未联动，恢复接线后幂等对齐；恢复账本每日副本后日历托管提醒同步重对齐；非随附账本页或直接调用 `longe.calendar.reminder@1` 写接口被宿主拒绝；`STORAGE_PAUSED` 时两边一致拒写。 | `LedgerTests`、`CalendarHostTests`、`RouteContractTests`、`tests/browser/ledger.test.mjs` |
