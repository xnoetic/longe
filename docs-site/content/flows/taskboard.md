---
title: 宿主任务看板、催一次问一次与系统通知
description: 任务看板迁入宿主受信分区，按三态归属隔离派发，以纯规则执行催一次问一次并受每日三次无标题系统通知预算约束。
category: Longe Host
order: 85
---

## 这条主线解决什么

原先任务看板依附工作台，工作台停用或卸载时看不见卡片，也无法记录用户自己办或等外部配合的事项。把看板迁到宿主受信分区后，用户随时可看可改可催。宿主按纯规则执行到点催问与低打扰系统通知，日常不产生模型费用。

## 流转图

![宿主任务看板与系统通知主线：看板数据迁入宿主分区并独立于工作台运行，区分用户、Agent 与外部三态归属，按纯规则执行每期限至多催一次问一次，并受每日三次无标题系统通知预算约束。](assets/diagrams/host-taskboard.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 宿主挂载与旧档迁移 | Longe 宿主 | 启动时挂载 `<home>/taskboard-v1.json`；若宿主无档而旧工作台有档，原子迁移并标为 Agent 卡。 | 旧文件原样保留并同受存储保护；预授权不搬迁并在顶部提示重新确认，确认前零开工。 | 旧文件损坏时不覆盖并提示隔离；退回旧版新增卡后再升级提示一次按需并入。 |
| 2. 三态归属建卡与开工门禁 | 本机用户与宿主 | 新卡默认归属用户，可选 Agent 或外部，可填期限、项目与「凭什么算完」并登记 `task_card` 指针。 | 仅 Agent 卡拖进进行中会派发、占并发配额并进兄弟标题围栏；工作台页只读件数，写请求硬拒。 | 卡片项目与预授权项目不符时不派发；用户卡改 Agent 卡先确认外发；工作台停用时仅开工灰置。 |
| 3. 完成凭据核验与作废恢复 | 本机用户与宿主 | 移入完成时记录完成时间与凭据；不需要办的卡可作废或恢复。 | Agent 附凭据仅认指针或宿主命令结果，且硬拒 Agent 自行推入完成列。 | 作废卡退出待决与催问，恢复后重新回到可见列。 |
| 4. 四类期限纯规则催问 | Longe 宿主 | 定时按本地时区检查仅日期、带钟点、不足两天与建卡已过期四类期限，全程零模型请求。 | 每期限至多催一次、问一次，问过不回沉清单底部 7 天；单卡可按需开「每天问」。 | 时钟回拨、换时区或休眠不重催不漏问；关机错过合并一条提示；待验收过期并入待验收单条。 |
| 5. 系统通知预算与双端派发 | 宿主与桌面外壳 | 默认关闭、默认无标题无批准按钮；用户主动发送等批准随时弹，其余催问与呈报共用每日 3 次上限。 | 同刻合并一条、催问先占，夜间 22:00 至 09:00 暂存到次晨；桌面走 `notify.send`，网页多页签去重。 | 系统拒授通知权限时写明系统设置路径不再反复弹窗；清单页照常保留全部条目。 |

## 对应的规则

宿主 R-99 与协作 CR-25 至 CR-29（D-122，#380）规定了宿主看板与通知规则。内容涵盖看板迁入宿主、旧档只读留存与一次性迁移、归属三态与项目门禁、完成凭据核对，以及四种期限纯规则催问和每日三次无标题系统通知预算。

## 实现入口

形式化模型在 `formal/Formal/TaskBoard.lean` 与 `formal/Formal/ReminderPolicy.lean`。已证明建卡已过期无催点（`sym:expired_at_create_has_no_remind`），督办永不调模型或自动派发作废（`sym:step_reminder_never_calls_model_or_autodispatches`）。另证同期限至多催一次（`sym:reminded_once_never_reminds_again_same_deadline`），不开每天问至多问一次（`sym:asked_once_without_daily_never_asks_again_same_deadline`），预算耗尽拦截计额通知（`sym:budget_exhausted_blocks_budgeted_notifications`），默认隐藏标题（`sym:default_hides_titles`）。

宿主实现在 `sym:ReminderPolicyDecisions`、`sym:NotificationPolicyDecisions`（`host/Longe.Core/ReminderEngine.cs`）与 `sym:HostTaskBoard`（`host/Longe.Host/HostTaskBoard.cs`）；前端在 `web/taskboard.js` 与 `web/notifications.js`；macOS 外壳在 `desktop/macos/Sources/LongeShellCore/ControlPipeClient.swift`。
