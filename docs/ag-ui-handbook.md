# Longe AG-UI 1.0 接入手册与停用演练指南

[实施提案](ag-ui.md) · [能力矩阵](ag-ui-capabilities.md) · [双端互通报告](ag-ui-dual-client-report.md) · [Worker 规则](../semantics/worker/03-rules.md) · [工作台规则](../semantics/workbench/03-rules.md) · [任务索引 #397](https://github.com/xnoetic/longe/issues/397)

本手册面向在自有页面中接入 Longe Worker AG-UI 1.0 接口的业务宿主，以及需要验证安全停用和工作台外部接入的维护者。本手册对应当前本机候选实现，不构成生产部署或对外发布授权（遵循 D-21）。

## 1. 协议与依赖版本表

| 组件 / 契约 | 锁定版本 / 提交 | 说明 |
| --- | --- | --- |
| AG-UI 协议版本 | `1.0`（请求头 `X-AG-UI-Protocol-Version: 1.0`） | 仅接受 `1.0`；其他版本返回 `400 AGUI_UNSUPPORTED_VERSION` |
| 官方客户端（Client 1） | `@ag-ui/client@1.0.9`、`@ag-ui/core@1.0.9` | 离线锁定于 `tests/browser/package.json`，零 Zod 校验告警 |
| 独立 .NET 客户端（Client 2） | `Longe.Agent.Core.AgUi.AgUiHttpSseClient` | 独立 SSE 帧解析与事件折叠器，不依赖官方 JS SDK |
| Worker AG-UI 端点 | `POST /v1/ag-ui`、`GET /v1/ag-ui/runs/{threadId}/{runId}`、`POST /v1/ag-ui/runs/{threadId}/{runId}/stop` | 默认关闭（`LongeWorker:AgUi:Enabled=false`） |
| 工具摘要活动类型 | `longe.tool.summary.v1` | 仅在 `turn.tool` 持久化后发出获准结果摘要 |
| 白瓷卡片活动类型（可选） | `longe.baici.v1`（`xnoetic/longe-ui@992aaaf6b4542a2bcf3d6b24891e268548a151b3`） | 需显式开启 `LongeWorker:AgUi:AllowBaiciActivity=true`，限受信 Longe 源、已完成回答、27 组件白名单、≤ 32 KB |
| 多 Agent 进度活动类型 | `longe.subagent.progress.v1` | 按 `(threadId, runId, subagentRunId)` 归属，已授权摘要 ≤ 600 Unicode 标量 |

## 2. 首批支持范围与硬边界

- **允许**：企业只读工具（逐次经租户/账户/Profile/MCP 网关鉴权）与单个 `ask_user` 访谈追问；SSE 流式文本、工具结果摘要、回执查询与按任务显式停止。
- **禁止（服务端入口与工具目录双侧收紧）**：业务写工具、确认卡批准（`/decisions/{id}` 同样拒绝）、个人 MCP、保存/提议个人记忆、跨会话检索、例行任务、前端工具执行（`tools`）、共享状态写入（`state`）、外部 `context` 注入与非纯文本附件。
- **专用会话约束**：须先由业务宿主通过原有认证和 `POST /v1/sessions` 创建 `agUiReadOnly: true` 专用会话；非专用会话（或未标记只读的旧会话）在 `POST /v1/ag-ui` 返回 `403 AGUI_SESSION_NOT_DEDICATED`。
- **待裁定项（暂按更保守路径执行）**：会话范围、业务写入、工作台外部交接范围（待裁定 #36）与第三方白瓷来源（待裁定 #37）均记在 `semantics/worker/open-questions.md` 与 `semantics/workbench/open-questions.md`，未获负责人裁定前不放开。

## 3. 首次调用流程（登录 → 建会话 → SSE 运行）

### 3.1 开启配置

在本地开发或受控测试环境中显式开启（生产默认关闭）：

```json
{
  "LongeWorker": {
    "AgUi": {
      "Enabled": true,
      "AllowBaiciActivity": false
    }
  }
}
```

对应环境变量：`LongeWorker__AgUi__Enabled=true`、`LongeWorker__AgUi__AllowBaiciActivity=false`。

### 3.2 建立本端专用会话

业务宿主沿用既有数据面 Bearer Token，调用原生建会话接口并声明 `agUiReadOnly: true`：

```http
POST /v1/sessions HTTP/1.1
Authorization: Bearer <data-jwt>
Content-Type: application/json

{
  "title": "合同付款条件比对",
  "agUiReadOnly": true
}
```

从响应中取 `sessionId`，将其作为后续 AG-UI 请求的 `threadId`。

### 3.3 发起首轮运行

```http
POST /v1/ag-ui HTTP/1.1
Authorization: Bearer <data-jwt>
Content-Type: application/json
Accept: text/event-stream
X-AG-UI-Protocol-Version: 1.0

{
  "threadId": "<sessionId>",
  "runId": "contract-cmp-r1",
  "messages": [
    { "id": "u1", "role": "user", "content": "比较两版合同的付款条件变化" }
  ],
  "forwardedProps": {
    "longe": {
      "expectedSeq": 0
    }
  }
}
```

响应为标准 `text/event-stream`：

- `RUN_STARTED`（携带 `metadata.longe.protocolVersion = "1.0"`、`taskId`、`acceptedSeq`、`wasIdempotentReplay`）
- `ACTIVITY_SNAPSHOT` / `ACTIVITY_DELTA`（`activityType = "longe.tool.summary.v1"`）
- `TEXT_MESSAGE_START` → `TEXT_MESSAGE_CONTENT` → `TEXT_MESSAGE_END`
- `RUN_FINISHED`：
  - 成功：`outcome: { "type": "success" }`
  - 访谈追问：`outcome: { "type": "interrupt", "interrupts": [{ "id": "iv_...", "reason": "ask_user", "message": "...", "metadata": { ... } }] }`
  - 显式停止：`outcome: { "type": "cancelled" }`
- 或 `RUN_ERROR`（策略阻断 `POLICY_BLOCKED`、重认证 `REAUTH_REQUIRED`、重启后结果未知 `OUTCOME_UNKNOWN`）。

## 4. 访谈续答、断线恢复与按任务停止

### 4.1 访谈单次续答（`resume`）

收到 `RUN_FINISHED`（`outcome.type = "interrupt"`）后，用新 `runId` 在同一 `threadId` 提交 `resume`（不得同时混入新用户消息）：

```json
{
  "threadId": "<sessionId>",
  "runId": "contract-cmp-r2",
  "messages": [],
  "resume": [
    {
      "interruptId": "iv_...",
      "status": "resolved",
      "payload": {
        "selectedOptions": ["按日期"],
        "freeText": "只看第二期"
      }
    }
  ]
}
```

服务端将选项记为 `InterviewAnswer`、手输补充记为 `InterviewFreeText`；同 `runId` 同内容重放返回原回执且新增执行数为 0；已消费、取消或过期的 `interruptId` 拒绝再次执行。

### 4.2 断线 / 刷新核对（不自动重发）

AG-UI 断连不等于取消后台任务。页面刷新或网络中断后，先查询原运行回执：

```http
GET /v1/ag-ui/runs/{threadId}/{runId}
Authorization: Bearer <data-jwt>
```

- 返回当前状态（`running` / `completed` / `waiting_interview` / `cancelled` / `blocked` / `reauth_required` / `unknown_after_restart`）、`taskId`、`finalSeq`、文本回答或待答中断。
- 如状态仍为 `running`，可直接用**相同的 `runId` 和请求内容**重新调用 `POST /v1/ag-ui`，服务端按幂等回执续接流或重放结果，绝不开启第二次模型执行。
- 切勿用事件流 `afterSeq` 替代事务 `finalSeq` 填入 `expectedSeq`。

### 4.3 按任务停止

```http
POST /v1/ag-ui/runs/{threadId}/{runId}/stop
Authorization: Bearer <data-jwt>
```

仅当该 `runId` 绑定的 `taskId` 仍处于运行态时停止对应任务；迟到的旧停止请求绝不会停掉同会话中已新启动的后续任务。

## 5. 常见错误码与恢复动作

| HTTP / 事件 | 错误码 | 含义 | 建议恢复动作 |
| --- | --- | --- | --- |
| `503` | `AGUI_DISABLED` | AG-UI 入口处于关闭状态 | 检查配置；如需核对旧任务请改用原入口或嵌入工作台查询回执 |
| `400` | `AGUI_UNSUPPORTED_VERSION` | 请求声明的协议版本非 `1.0` | 发送 `X-AG-UI-Protocol-Version: 1.0` |
| `400` | `AGUI_UNSUPPORTED_INPUT` | 携带了 `tools`/`state`/`context` 或非文本部件 | 删去未支持字段；表单值留在浏览器本地，勿同步到共享 `state` |
| `403` | `AGUI_SESSION_NOT_DEDICATED` | 目标会话未标记 `agUiReadOnly=true` | 通过 `POST /v1/sessions` 新建 `agUiReadOnly: true` 会话 |
| `404` / `403` | `NOT_FOUND` / `FORBIDDEN` | 跨租户、跨账号或跨客户端访问无权会话 | 核对登录令牌与原客户端归属；只读跨端不可续写或停止 |
| `409` | `AGUI_IDEMPOTENCY_CONFLICT` | 同 `runId` 重提交但内容指纹不同 | 保留原 `runId` 仅用于原样重试；新请求须分配全新 `runId` |
| `409` | `TURN_IN_PROGRESS` | 同一会话已有运行中回合 | 等待原回合结束或调用 `/stop` 后再发起新 `runId` |
| `409` | `AGUI_HISTORY_MISMATCH` | 客户端 `messages` 前缀与服务端账本不一致 | 刷新拉取权威历史并保留用户草稿，不信任客户端改写 |
| `409` / `410` | `AGUI_INTERRUPT_ALREADY_CONSUMED` / `EXPIRED` | 追问已消费、取消或过期 | 查回执确认已有结果，或发起新运行 |
| `RUN_ERROR` | `POLICY_BLOCKED` / `REAUTH_REQUIRED` / `OUTCOME_UNKNOWN` | 策略阻断 / 需重登 / 重启后结果未知 | 禁止客户端自动重试；向用户明确展示原因并由用户决定是否重发 |

## 6. 关闭入口与重新启用演练步骤

### 6.1 紧急关闭入口

1. 将 `LongeWorker:AgUi:Enabled`（或环境变量 `LongeWorker__AgUi__Enabled`）设为 `false` 并重启 Worker 实例。
2. 核对新请求：`POST /v1/ag-ui`、`GET /v1/ag-ui/runs/{threadId}/{runId}`、`POST /v1/ag-ui/runs/{threadId}/{runId}/stop` 均立即返回 `503 AGUI_DISABLED`，新增模型调用数为 0。
3. 核对原入口与既有回执：同一数据库上的原有会话、权限、已提交回执与原生接口（`GET /v1/sessions/{id}` 快照、`GET /v1/sessions/{id}/events` 事件流、非 AG-UI 会话的 `/v1/sessions/{id}/turns` 及嵌入式工作台）继续正常工作，不丢失已受理记录，无需重发。
4. 在本机可通过 `./lg why agui` 只读核对入口约束与关闭检查项。

### 6.2 重新启用核对

1. 将 `LongeWorker:AgUi:Enabled` 恢复为 `true` 并重启 Worker。
2. 核对重启后自动模型调用数为 **0**（绝不自动重放关闭前的任何旧请求或访谈）。
3. 调用 `GET /v1/ag-ui/runs/{threadId}/{runId}` 可继续查回关闭前已提交的原回执；原样重放已完成的 `runId` 返回幂等回执且新增模型调用数为 0。

## 7. 本机合成验收与未验证范围对照

本机合成夹具可通过 `./lg data seed agui --write`（先用 `./lg data seed agui` 预览）导出到临时目录，不安装、不启动、不发外网请求。

| 范围 | 本机验证状态 | 证据 / 说明 |
| --- | --- | --- |
| Lean 4 模型与 329 条向量对拍 | 已验证（macOS arm64） | `formal/Formal/AgUiProtocol.lean` + `bash formal/gate/formal-gate.sh` |
| Worker AG-UI 入口、只读收窄、流式、断线核对、访谈续答、关闭演练 | 已验证（macOS arm64 + SQLite 回环） | `Longe.Worker.Tests`（`AgUi*Tests`），重复执行/越权/写入/未发送字段泄露均为 0 |
| 双独立客户端互通（`@ag-ui/client@1.0.9` + `AgUiHttpSseClient`） | 已验证（macOS arm64 + 回环 Worker） | `tests/browser/ag-ui-dual-clients.test.mjs`、`AgUiDualClientInteropTests`、[双端报告](ag-ui-dual-client-report.md) |
| 工作台受限消费外部 AG-UI + 受信白瓷回退与 6 字段零回传 + 多 Agent 进度归属 | 已验证（macOS arm64 + 回环服务 / 真实 `LeadCoordinatorService`） | `ExternalAgUiConsumerTests`、`AgUiBaici*Tests`、`AgUiSubagentProgressTests`、`LeadAgUiProgressTests`、`tests/browser/ag-ui-*.test.mjs` |
| 真实企业 ERP/SSO/MCP、外部 PostgreSQL 生产库、公开部署、发版与生产回滚 | **未验证**（不在本票授权内） | 依赖真实外部系统或按 D-21 另行授权 |
| 第 6 节四项待裁定问题（会话范围、业务写入、外部交接范围 #36、第三方白瓷来源 #37） | **待负责人裁定** | 保留在 `semantics/worker/open-questions.md` 与 `semantics/workbench/open-questions.md`，当前按最保守范围执行 |
