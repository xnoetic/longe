---
title: 应用事件目录、工作进程叫醒与呈报防转圈
description: 随附工作进程应用经用户逐项同意订阅封闭八种无正文事件，按节拍叫醒并提交经七项校验的呈报，落入封闭五选一受信落点且防两轮转圈。
category: Longe Host
order: 86
---

## 这条主线解决什么

后台督办类应用需要知道项目改了、验证跑完了或看板卡变了，才能及时提醒用户。但应用绝不能看到对话原文，也不能越权替人操作。宿主建立封闭的八种无正文事件目录与严格的呈报审查链。应用只靠状态与指针工作，所有对外落点仍由人在受信界面逐件拍板。

## 流转图

![事件目录与呈报防转圈主线：仅随附工作进程应用可声明封闭八种无正文事件，经用户逐项同意后按节拍批投递，应用答复中的呈报须过七项校验并落入封闭五选一受信落点，最多衍生两轮。](assets/diagrams/host-events-proposals.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 清单声明与逐项同意 | 本机用户与宿主 | 仅随附工作进程应用可在清单 `events` 声明八种封闭事件子集；启用时逐种列给用户勾选并可排除项目。 | 同意与重启用先送一份无正文现态快照；非随附或无工作进程声明硬拒 `EVENTS_NOT_ALLOWED`。 | 升级新增事件种类停在 `EVENTS_RECONFIRM`，确认前新种类不送；撤回即刻停发并作废待发队列。 |
| 2. 无正文批投递与到点再叫 | Longe 宿主与工作进程 | 从原始记录构造无正文事件信封，攒批 1 分钟、每 5 分钟至多叫醒一次，单批不超过 100 件与 64 KiB。 | 扫描发送字节不含标题、路径、命令与正文；无痕会话零事件；答复可预约 5 分钟至 30 天到点再叫。 | 离线最多留 7 天或 1000 件，超限丢最旧并附漏件数与快照；崩溃重启按同号重发由应用认重。 |
| 3. 呈报七项核验与五选一落点 | Longe 宿主 | 对应用答复里的呈报核对身份键、题目、1 至 8 个已见或归属指针、草稿、不理会后果、作废日与五选一落点。 | 通过后进入「等你拍板」清单并冠应用名，呈报内写「用户已批准」仅当普通文字零效力。 | 缺项、超长或引用未见指针一律拒收 `PROPOSAL_INVALID` 且不透露对象存在性，计入退回统计。 |
| 4. 原子审批、静默降级与撤回 | 本机用户与宿主 | 用户点「准」走原子 CAS 进入五选一受信落点（建卡、预填新会话、冷复核、复验或跳指针）；点「不准」记同键。 | 双窗并发点「准」只办一次；同规则连续两次不准自动降静默；用户自办掉后应用可随答复撤回。 | 应用管理可查看近 7 天叫醒、呈报、退回计数与放开静默；`./lg why event` 只读解释未叫醒原因。 |
| 5. 两轮防转圈拦截 | Longe 宿主 | 由呈报引出的卡片、会话与改动不可篡改地标上原呈报编号与轮次，沿后续派生事件继承。 | 同一原件最多再报两轮，确保规则链不会无限循环打扰。 | 到达第三轮时硬拒 `PROPOSAL_LOOP_LIMIT`，并在清单留下「这件事转了两轮还没完」告警。 |

## 对应的规则

宿主 R-100 与 R-101（D-122，#381）规定了事件目录与呈报边界。R-100 约束清单 `events` 准入、八种封闭无正文事件、逐项同意、升级重确认、批投递与到点再叫。R-101 约束呈报七项硬校验、封闭五选一受信落点、两轮防转圈与双拒静默降级。

## 实现入口

形式化模型在 `formal/Formal/EventCatalog.lean` 与 `formal/Formal/Admission.lean`。已证明撤回后零投递（`sym:revoked_delivers_nothing`），无痕会话零事件（`sym:incognito_never_emitted`），升级待重确认阻断投递（`sym:reconfirm_blocks_delivery`），同编号认重幂等（`sym:duplicate_event_id_idempotent`）。另证越权指针拒收不泄存在性（`sym:unseen_pointer_rejected_without_oracle`），第三轮硬拒并留告警（`sym:third_round_loop_rejected_with_alert`），连续两次不准静默（`sym:two_rejections_mute_rule`）。

宿主核心与路由在 `sym:EventCatalogDecisions`、`sym:EventCatalogCenter`（`host/Longe.Core/EventCatalogCenter.cs`）与 `sym:EventCatalogRoutes`（`host/Longe.Host/EventCatalogRoutes.cs`）；前端在 `web/events.js`；拾页对象变化上报在 `runtime/app-worker/Longe.Shiye.Worker/ShiyeStore.cs`。
