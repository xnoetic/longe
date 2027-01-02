# 在业务页面接入 Longe Worker 的 AG-UI 1.0 接口

[能力表](ag-ui-capabilities.md) · [双端互通报告](ag-ui-dual-client-report.md) · [Worker 规则](../semantics/worker/03-rules.md) · [工作台规则](../semantics/workbench/03-rules.md) · [合成合同](../semantics/worker/ag-ui-contract-fixtures.json)

用自己的业务页面展示 Longe Agent 的回答、工具摘要与追问时，可在本地开发或受控测试环境启用此接口。已使用嵌入式工作台的应用可以沿用原入口。此处只说明接入和本机演练，公开部署及发行另需授权。

## 1. 版本与边界

| 项目 | 要求 |
| --- | --- |
| AG-UI | 每次运行都在 JSON 顶层传 `"protocolVersion": "1.0"`，初次提问和续答都要传。无需额外请求头。单独设置 `X-AG-UI-Protocol-Version` 无法替代该字段 |
| 官方客户端 | `@ag-ui/client@1.0.9`、`@ag-ui/core@1.0.9`，详见 [npm 锁文件](../tests/browser/package-lock.json)。`HttpAgent.runAgent` 会填写协议版本 |
| 独立客户端 | [.NET AgUiHttpSseClient](../runtime/workbench/Longe.Agent.Core/AgUi/AgUiHttpSseClient.cs) 直接解析 SSE |
| 会话 | 使用本端当前账户创建的专用只读会话。账户、租户、客户端和授权代次由服务端核对 |
| 操作 | 支持经授权的只读业务工具及单个 `ask_user` 追问。禁止写业务数据、批准确认卡、运行个人 MCP 或前端工具、写个人记忆、收附件及触发例行任务 |
| 页面数据 | 仅提交当前消息或对已有问题的回答。不要发送共享状态、额外上下文、未提交的表单或工具结果 |

## 2. 开启接口并建会话

接口默认关闭。配置 `LongeWorker:AgUi:Enabled=true` 或环境变量 `LongeWorker__AgUi__Enabled=true` 后重启 Worker。首次联调可保持 `LongeWorker:AgUi:AllowBaiciActivity=false`，纯文字及访谈不依赖卡片。

业务宿主负责取得并更新数据面令牌。以下 HTTP 示例里的占位符仅用于说明。每次调用都由宿主设置 `Authorization: Bearer <data-jwt>`。不要把真实令牌写进页面源码或提交到仓库。

```http
POST /v1/sessions HTTP/1.1
Authorization: Bearer <data-jwt>
Content-Type: application/json

{
  "title": "合同付款条件比对",
  "agUiReadOnly": true
}
```

取响应的 `sessionId` 作为后续 `threadId`，每次新运行分配唯一 `runId`。业务宿主保留两者，便于在断线后查询原回执。

## 3. 提问与续答

下例使用刚创建的空会话，所以 `expectedSeq` 为 0。后续从已提交回执的 `finalSeq` 或最新会话快照取得条目序号。SSE 的事件游标只表示读取位置，不能填入 `expectedSeq`。

```http
POST /v1/ag-ui HTTP/1.1
Authorization: Bearer <data-jwt>
Content-Type: application/json
Accept: text/event-stream

{
  "protocolVersion": "1.0",
  "threadId": "<sessionId>",
  "runId": "contract-cmp-r1",
  "messages": [
    { "id": "u1", "role": "user", "content": "两版付款条件有什么变化" }
  ],
  "forwardedProps": { "longe": { "expectedSeq": 0 } }
}
```

受理前拒绝返回 HTTP 错误和 JSON 错误码。受理后，读取 `text/event-stream` 中的以下事件。

| 事件 | 页面操作 |
| --- | --- |
| `RUN_STARTED` | 核对 `threadId`、`runId` 和顶层 `protocolVersion`。按需保存 `metadata.longe` 中的任务号等信息 |
| `TEXT_MESSAGE_START`、`TEXT_MESSAGE_CONTENT`、`TEXT_MESSAGE_END` | 按 `messageId` 合并增量，只显示一次答复 |
| `ACTIVITY_SNAPSHOT`、`ACTIVITY_DELTA` | `longe.tool.summary.v1` 显示已记录的工具摘要。缺少基线或补丁无效时保留上一份有效内容。未知活动不执行，保留文字 |
| `RUN_FINISHED` | 区分 `outcome.type` 的 `success`、`interrupt` 和 `cancelled`。访谈等用户回答，取消不记为完成 |
| `RUN_ERROR` | 提示原因，区分策略阻断、重新认证、执行失败及重启后结果未知 |

收到 `interrupt` 后读取 `outcome.interrupts[0]`，展示 `message` 和 `metadata.options`。同一会话使用新运行号向 `POST /v1/ag-ui` 发送续答。选项和本人手输分开传入，不同时发送新的用户消息。

```json
{
  "protocolVersion": "1.0",
  "threadId": "<sessionId>",
  "runId": "contract-cmp-r2",
  "messages": [],
  "resume": [
    {
      "interruptId": "<outcome.interrupts[0].id>",
      "status": "resolved",
      "payload": { "selectedOptions": ["按日期"], "freeText": "只看第二期" }
    }
  ]
}
```

官方 SDK 可直接调用 `runAgent({ runId, resume })`，无需自行拆分 SSE。取消追问使用 `status: "cancelled"`，不触发后续模型调用。回答、取消与白瓷按钮都不能批准业务写入。

## 4. 断线恢复与停止

1. HTTP 200 只表示请求被处理。若没有收到终态，先查 `GET /v1/ag-ui/runs/{threadId}/{runId}`。核对 `found`、`agUiOutcome`、`taskId`、`finalSeq` 及可用的答复或追问。查不到回执时保留草稿，核对原会话，避免自动重发。
2. 断开 SSE 或调用 SDK 的 `abortRun()` 只结束本次接收，后台任务可以继续。恢复时优先读取原回执和 `GET /v1/sessions/{id}` 快照。需要核对原样重放时，沿用原 `runId` 和原始请求内容，包括原期望序号。
3. 明确停止任务时，调用 `POST /v1/ag-ui/runs/{threadId}/{runId}/stop`。核对响应的 `stopped` 和原运行的取消终态。收到 `stopped: false` 时查原回执，不要把已停止接收显示为远端已停止。

| 响应 | 应对 |
| --- | --- |
| `503 AGUI_DISABLED` | 入口已关闭，改查原生会话快照 |
| `400 UNSUPPORTED_PROTOCOL_VERSION` | 核对请求体顶层 `protocolVersion` 是否恰为 `"1.0"` |
| `400 AGUI_FRONTEND_TOOLS_FORBIDDEN`、`AGUI_UNTRUSTED_CONTEXT_FORBIDDEN`、`AGUI_UNTRUSTED_STATE_FORBIDDEN` | 移除前端工具、外来上下文和共享状态 |
| `403 AGUI_DEDICATED_SESSION_REQUIRED` | 从当前客户端创建专用只读会话 |
| `401`、`403`、`404` | 核对账户状态和会话归属。需要重新登录时先撤下旧内容，不转发草稿 |
| `409 REQUEST_CONFLICT` | 同号内容不同。核对原回执，只有新的用户操作才分配新号 |
| `409 TURN_IN_PROGRESS` | 等待当前任务结束，或由本人显式停止 |
| `409 AGUI_HISTORY_MISMATCH`、`STALE_SEQ` | 保留草稿，重新读取会话历史和条目序号 |
| `409 AGUI_INTERRUPT_ALREADY_CONSUMED`、`AGUI_INTERRUPT_EXPIRED`、`AGUI_INTERRUPT_CANCELLED` | 旧追问已不可答，先查原运行记录 |
| `RUN_ERROR` | 例如 `POLICY_BLOCKED`、`REAUTH_REQUIRED`、`OUTCOME_UNKNOWN`。保留原请求号核对，禁止自动重试 |

## 5. 选配卡片与多 Agent 进度

- `longe.baici.v1` 只用于展示。获准的 Longe 来源、约定目录与版本、完整回答、通过本地校验的卡片缺一不可。渲染失败就显示文字。表单值留在本地，点击仅准备可改的空草稿，发送由用户决定。
- `longe.subagent.progress.v1` 的进度按 `(threadId, runId, subagentRunId)` 归属。缺少子调用号时只显示普通进度。已有完成回执的子任务在父任务停止后仍显示完成。此项另有合成事件与本地协调器测试，未核实分布式生产运行。

### 白瓷接入示例

启用 Worker 的 `AgUi:AllowBaiciActivity`。业务页要先核实连接的是获准的 Longe 来源，在 `forwardedProps.longe.clientCapabilities.baici` 填入固定目录版本 `992aaaf6b4542a2bcf3d6b24891e268548a151b3`。没有匹配的目录时照常读取文字。

模型适配器在完整 JSON 响应中把单条 A2UI 消息放在独立的 `baici` 字段，普通回答仍放在 `text` 或 `chunks`。NDJSON 只接受最后一帧上的完整描述。不要把卡片埋进文本、工具结果或 HTML 注释。服务校验通过后，活动的 `content` 带 `catalogId`、`catalogCommit`、`surface` 和 `fallbackText`。目录地址只是标识，客户端不下载远程组件。

业务页面可随应用打包 Worker 的 [白瓷渲染器](../runtime/worker/Longe.Worker/wwwroot/baici.generated.js) 和[挂载模块](../runtime/worker/Longe.Worker/wwwroot/ag-ui-baici.js)，按先后顺序加载。只在来源和完成态都已核对后挂载，换会话或撤权时销毁。宿主自己核对当前会话、草稿及附件，绝不能用远端自报的字段判定信任。见[浏览器样例](../tests/browser/ag-ui-baici.test.mjs)。

桌面工作台的「交给外部 Agent」只允许本机回环服务，逐次确认选中文字。外部回答按文字展示。网络接收已停止与远端确认停止分别显示，不能凭断线认定远端已停。

## 6. 本机关闭和重开演练

1. 保存一个已完成运行的会话号、运行号、任务号、`finalSeq` 和合成答复。保持原 SQLite 库及账户配置不变。
2. 设置 `LongeWorker:AgUi:Enabled=false` 后重启。分别核对提交、查回执和停止都返回 `503 AGUI_DISABLED`，计数模型未收到新请求。原 `GET /v1/sessions/{id}` 仍能取回答复，普通会话仍然可以通过原入口对话。
3. 恢复 `Enabled=true` 后重启。查询旧回执，核对任务号、序号和答复。确认停用时被拒绝的运行没有回执，原样重放已完成请求不增加模型调用。

用 `./lg why agui` 读取检查说明。`./lg data seed agui` 预览合成验收样例，增加 `--write` 才导出临时文件。验收范围与本机复核依据见[双端报告](ag-ui-dual-client-report.md)。会话范围和业务写入的产品决定见 [Worker 待裁定](../semantics/worker/open-questions.md)，外发范围和第三方卡片来源见[工作台待裁定](../semantics/workbench/open-questions.md)。
