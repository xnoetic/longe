# 账本：进度

[场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md)

## 主线

| 主线 | 阶段 | 备注 |
| --- | --- | --- |
| F-1 | 验收通过 | D-143。纯桌面白瓷 UI「账本」、影青釉池半年趋势仪、翻页结余、预算进度、分类环图、明暗宿主主题同步及清琉双墨图标；已在 macOS arm64 通过 `ledger-model.test.mjs`、`ledger.test.mjs`（含明暗真机截图目检）、`bundled.test.mjs`、`desk.test.mjs`、`check-typography.py` 与 `check-workspace.sh`。Linux、Windows 实机与桌面版 WKWebView 实测未验证。 |
| F-2 | 验收通过 | D-143。三叠账户卡、余额校准、内部划转、明细筛选删除、CSV 导入导出（含公式注入中和）与总预算/分项预算联动；已在 macOS arm64 通过 `ledger-model.test.mjs` 与 `ledger.test.mjs`。Linux、Windows 未验证。 |
| F-3 | 验收通过 | D-143。后台工作进程分片原子持久化（45 KiB 分片 / 8 MiB 上限）、修订乐观锁与幂等重试、7 天每日副本恢复、`export/` 导出汇总及 `longe.resource.read@1`（`secret` 密级）只读投影；已在 macOS arm64 通过 `LedgerTests`、`A91_` 与 `ledger.test.mjs`。真实外部模型调用 `longe.resource.read@1` 与 Linux、Windows 未验证。 |
| F-4 | 验收通过 | D-150。周期 AI 订阅管理（第五页签「订阅」+总览「即将续费」卡片、纯白瓷自研控件、外币整数分离线折算、到期窗口一键「记本期账」）、账本 Worker 严格校验与导出/资源可读扩展，以及经宿主默认接线 `ai.longe.zhangben -> ai.longe.rili` (`longe.calendar.reminder@1`) 向日历自动同步托管续费提醒、取消订阅即时停止未来提醒；已在 macOS arm64 通过 `ledger-model.test.mjs`、`LedgerTests`、`RouteContractTests`、`ledger.test.mjs`（含双向跨应用跳转与明暗真机截图目检）、`check-typography.py` 与 `check-workspace.sh`。合并前评审修复（同步途中再改、离线后重开、重新订阅锚定日、超限拒绝、双向定位，见[复盘 491](../../docs/postmortems/491-ledger-subscriptions-review.md)）后，在 Linux x64 通过 `ledger-model.test.mjs`、`LedgerTests`、`CalendarHostTests`、`RouteContractTests` 与 `ledger.test.mjs`（含明暗截图目检）；修复后的 macOS、Windows 与桌面版 WKWebView 未验证。 |

## 场景

| 场景 | 状态 | 备注 |
| --- | --- | --- |
| S-1 | 完成 | A-1。随附安装一次、卸/停不重装、空账本开局、重置为示例与纯离线零外网（`LedgerTests`、`A91_`、`bundled.test.mjs`、`desk.test.mjs`、`ledger.test.mjs` 通过）。 |
| S-2 | 完成 | A-2。影青釉池趋势仪（净结余/支出/收入三态切换与 6 个月趋势）、翻页结余、月度预算进度与分类环图（`ledger-model.test.mjs`、`ledger.test.mjs` 与明暗截图目检通过）。 |
| S-3 | 完成 | A-3。账户叠卡、新建账户、余额校准（空输入不当作 0，不计当月收支）与内部划转（`ledger-model.test.mjs`、`ledger.test.mjs` 通过）。 |
| S-4 | 完成 | A-4。明细筛选/搜索/删除回滚、CSV 导入（说明行、GB18030、收/支方向、坏行计数）与导出（公式注入中和、金额为数字、可导回）（`ledger-model.test.mjs`、`ledger.test.mjs`、`LedgerTests` 通过）。微信、支付宝的真实账单文件未验证，测试用的是按其格式编写的样例。 |
| S-5 | 完成 | A-5。总预算与分项预算联动并落盘（`ledger.test.mjs`、`LedgerTests` 通过）。 |
| S-6 | 完成 | A-6。分片大账本逐字节往返、修订乐观锁冲突刷新、暂不可写显式重试、损坏/更高版本拒绝覆盖与每日副本恢复（`LedgerTests`、`ledger.test.mjs` 通过）。 |
| S-7 | 完成 | A-7。宿主 R-43 压缩包导出含 `export/transactions.csv` 与 `export/ledger-summary.md`，`longe.resource.read@1` 以 `secret` 密级提供只读投影、按码点分片与游标搜索（`LedgerTests` 通过；真实外部模型未实测）。 |
| S-8 | 完成 | A-9、D-150。周期 AI 订阅录入、多节点续费提醒组与日历自动同步（`ledger-model.test.mjs`、`LedgerTests`、`ledger.test.mjs` 与明暗真机截图目检通过）。 |
| S-9 | 完成 | A-9、D-150。取消订阅自动停止日历未来提醒、可选保留当期到期备忘、保留历史与重新订阅（`ledger-model.test.mjs`、`LedgerTests`、`ledger.test.mjs` 通过）。 |
| S-10 | 完成 | A-10、D-150。到期窗口一键确认入账（扣减余额写入明细）与日历停用/撤销接线显式降级、恢复后自动幂等对齐（`LedgerTests`、`ledger.test.mjs` 通过）。 |
