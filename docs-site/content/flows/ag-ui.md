---
title: 用 AG-UI 1.0 接入业务页面与外部 Agent
description: 业务页面保留自有界面并通过可选的 AG-UI 1.0 接口调用 Longe Worker；工作台可按逐次确认受限消费外部 AG-UI 服务、校验受信白瓷卡片并隔离多 Agent 迟到事件。
category: Agent 工作台
order: 84
---

## 这条主线解决什么

业务系统已有详情页和审批流，只想在页面旁接入 Longe Agent 做只读核对和追问，不想迁走原有界面。Worker 在数据面提供默认关闭的 `POST /v1/ag-ui` 入口，复用原有鉴权、租户隔离、幂等回执与只读工具范围，原有嵌入工作台继续可用。

桌面工作台也可以接入明确登记的外部 AG-UI 1.0 服务。每次外发前都由本机用户在受信界面确认目标地址和选中文本，回答只用于展示，不触发本机写文件、执行命令或审批动作。

## 流转图

![AG-UI 接入主线时序：业务宿主建只读专用会话并经标准客户端调用 Worker AG-UI 接口，经逐次鉴权与访谈单次续答交付可读结果，断线可按回执核对，停用入口后原入口仍可查回。](assets/diagrams/worker-ag-ui.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 建专用会话 | 业务宿主 | 沿用数据面令牌调用 `POST /v1/sessions` 并设置 `agUiReadOnly: true`，取得 `sessionId` 作为 `threadId`。 | 会话记入统一账本，只开放企业只读工具与 `ask_user`，并拒绝业务写入和确认卡批准。 | 入口未开启时返回 `503 AGUI_DISABLED`；使用非专用会话返回 `403 AGUI_SESSION_NOT_DEDICATED`。 |
| 2. 发起运行与流式展示 | 业务页面与 Worker | 发送带 `X-AG-UI-Protocol-Version: 1.0` 和唯一 `runId` 的 `POST /v1/ag-ui` 请求。 | 按 SSE 依次返回 `RUN_STARTED`、持久化工具摘要活动、去重文本增量与终态事件。 | 历史前缀不符报 `409 AGUI_HISTORY_MISMATCH`；同 `runId` 异内容报 `409 AGUI_IDEMPOTENCY_CONFLICT`；策略阻断或重启未知发 `RUN_ERROR`。 |
| 3. 访谈追问与单次续答 | 用户与 Worker | 收到 `outcome.type = interrupt` 后，用户在原界面点选或补充输入，以新 `runId` 发送 `resume`。 | 选项记为访谈选项、手输记为补充文本；中断至多消费一次，绝不进入写确认卡。 | 并发双答仅放行一次；已消费、取消或过期返回 `409`/`410`，不启动额外模型调用。 |
| 4. 断线核对与按任务停止 | 业务宿主与 Worker | 刷新或断网后查 `GET /v1/ag-ui/runs/{threadId}/{runId}`；需要终止时调用对应 `/stop`。 | 找回原运行终态或待答问题；停止只作用于绑定的 `taskId`，不误停后续任务。 | 断连不取消后台任务，不自动重发；撤权或停用后逐帧停流。 |
| 5. 工作台外部消费与白瓷 | 桌面工作台 | 用户在工作台逐次确认交给本机外部服务的文字。获准的业务页面还可显示白瓷卡片，协作进度归属到各次调用。 | 仅外发选中文本；仅受信 Longe 源已完成且过白名单的白瓷卡片可挂载，按钮只填草稿。 | 拒绝、撤权或改字发送 0 次；伪造事件零本机副作用；白瓷校验失败退回纯文字；旧运行迟到事件不覆写新运行。 |
| 6. 安全停用与原入口查回 | 维护者 | 将 `LongeWorker:AgUi:Enabled` 设为 `false` 并重启 Worker。 | 新 AG-UI 请求一律返回 `503 AGUI_DISABLED`，原嵌入页与会话账本仍可查回旧回执。 | 重新开启后不自动重放旧动作；可用 `./lg why agui` 核对边界。 |

## 对应的规则

Worker `R-15` 至 `R-19` 约束可选入口开关、专用只读会话、幂等受理、流式与回执恢复、访谈单次消费、白瓷卡片校验和多 Agent 归属。工作台 `R-69` 至 `R-71` 约束外部 AG-UI 逐次确认与零本机副作用、受信白瓷回退及多 Agent 迟到事件隔离。

## 实现入口

形式化模型在 `formal/Formal/AgUiProtocol.lean`，已证明受理判断（`sym:evaluateAdmission`）、同号重放零重复执行（`sym:same_run_same_content_replays_zero_exec`）、只读工具恒禁副作用（`sym:readonly_session_never_allows_side_effects`）与迟到停止不误停他任务（`sym:stale_stop_never_stops_other_task`），并经 329 条向量与 `runtime/workbench/Longe.Agent.Core/AgUi/AgUiProtocolDecisions.cs` 回放对拍。

Worker 适配入口在 `runtime/worker/Longe.Worker/AgUi/WorkerAgUiService.cs`，独立客户端在 `runtime/workbench/Longe.Agent.Core/AgUi/AgUiHttpSseClient.cs`，工作台受限消费在 `runtime/workbench/Longe.Agent/ExternalAgUiService.cs`，白瓷校验与多 Agent 进度投影分别在 `runtime/workbench/Longe.Agent.Core/AgUi/AgUiBaiciContract.cs` 与 `runtime/workbench/Longe.Agent.Core/AgUi/AgUiSubagentProgress.cs`。
