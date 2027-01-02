# M17 · AG-UI 1.0 协议能力表与边界对照

[AG-UI 接入方案](ag-ui.md) · [M17 任务索引 #397](https://github.com/xnoetic/longe/issues/397) · [里程碑 M17](https://github.com/xnoetic/longe/milestone/16) · [Worker 接入契约](../semantics/worker/04-protocol.md) · [Worker 规则](../semantics/worker/03-rules.md) · [合成合同样例](../semantics/worker/ag-ui-contract-fixtures.json)

本页固化 [M17 01 #398](https://github.com/xnoetic/longe/issues/398) 的协议版本、SDK 兼容范围、输入字段与事件映射矩阵、四类用户动作边界，以及待形式化规则的性质与反例清单。所有未获所有者裁定的放宽项均按更严一侧执行，记入 [Worker 待裁定](../semantics/worker/open-questions.md) 与 [工作台待裁定](../semantics/workbench/open-questions.md)。

## 1. 协议与 SDK 兼容范围

| 项目 | 锁定版本 / 口径 | 角色与说明 |
| --- | --- | --- |
| AG-UI 规范 | `1.0`（[HTTP + SSE](https://docs.ag-ui.com/spec/1.0/basic/transports/http-sse)） | 请求体与 `RUN_STARTED` 均须显式携带 `protocolVersion: "1.0"`；缺省或其他版本在受理前以 HTTP `400 UNSUPPORTED_PROTOCOL_VERSION` 拒绝 |
| 官方 TypeScript 客户端（第一端） | `@ag-ui/client` / `@ag-ui/core` / `@ag-ui/encoder` `1.0.9` | 用于 `#403` 双客户端互通验收第一端及浏览器端操作；不解析任何 `turn.*` 私有流事件 |
| 独立 .NET 客户端实现（第二端） | `Longe.Agent.Core.AgUi` 独立 SSE 解析器与状态机 | 用于 `#403` 双客户端互通验收第二端及 `#404` 工作台消费外部 AG-UI；与第一端不共享事件翻译器 |
| 白瓷目录基线（#405） | `https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json`（本地匹配标识）· Longe UI `992aaaf6b4542a2bcf3d6b24891e268548a151b3` | 复用 [#394](https://github.com/xnoetic/longe/pull/394) 的 27 个公开组件白名单与校验契约；通过双方约定的 `ACTIVITY_SNAPSHOT`（`activityType = "longe.baici.v1"`）传递 |

## 2. 关键元数据的唯一权威来源（区分标准字段与宿主约定）

| 要素 | 来源 | 分类 | 校验与拒绝规则 |
| --- | --- | --- | --- |
| 认证主体 `(TenantId, ClientAppId, AccountId, AuthGeneration)` | `Authorization: Bearer <data-plane JWT>`（复用 `WorkerTokenAuthenticator`） | 宿主约定（R-1） | 绝不采信请求体或 `forwardedProps` 自报的租户、客户端或账户；停用、离职或旧代次返回 `401` |
| 协议版本 | `RunAgentInput.protocolVersion` | AG-UI 1.0 标准 | 必须等于 `"1.0"`，否则 `400 UNSUPPORTED_PROTOCOL_VERSION`（零 `RUN_STARTED`） |
| 会话创建与绑定 | 业务宿主先调用 `POST /v1/sessions`（`aguiReadOnly: true`），取返回的 `sessionId` 填入 `threadId` | 宿主约定 + AG-UI `threadId` | `threadId` 必须是本端当前账户创建的专用只读会话；跨租户/跨账户/跨端返回 `404`，普通非专用会话返回 `403 AGUI_DEDICATED_SESSION_REQUIRED` |
| 单次运行标识 | `RunAgentInput.runId` | AG-UI 1.0 标准 | 映射到独立命名空间请求号 `agui:<runId>`；并发/重放同指纹返回原回执（新增调用数为 0），异指纹返回 `409 REQUEST_CONFLICT` |
| 模型别名与期望序号 | 受信接入层通过宿主约定字段 `forwardedProps.longe.modelAlias`、`forwardedProps.longe.expectedSeq`（或请求头 `X-Longe-Model-Alias`、`X-Longe-Expected-Seq`）传递 | 宿主约定（R-2、R-15） | 仅由已认证业务宿主提供；`expectedSeq` 参与新提交版本校验，同 `runId` 原样重试先查回执、沿用首次期望序号；不受模型别名未授权升级影响（受 Profile 与敏感水位约束） |
| 只读工具范围 | 服务端 `WorkerSessionRecord.AgUiReadOnly` + 管理员 Profile + 已登记只读企业工具 | 服务端强制（R-15） | 客户端不可传参放宽；工具目录与执行门禁同时物理收窄，旧入口直调同一专用会话同样受限 |

## 3. RunAgentInput 输入字段处置矩阵

| 输入字段 | 分类 | 首批处置 | 拒绝 / 降级与安全规则 |
| --- | --- | --- | --- |
| `protocolVersion` | 标准 | 必填支持 | 仅接受 `"1.0"`；缺失或不匹配返回 `400 UNSUPPORTED_PROTOCOL_VERSION` |
| `threadId` | 标准 | 必填支持 | 必须命中本端本人专用只读会话；否则 `404 NOT_FOUND` 或 `403 AGUI_DEDICATED_SESSION_REQUIRED` |
| `runId` | 标准 | 必填支持 | 非空且可用于回执查询路径（≤ 128 字符）；映射到 `agui:<runId>` 幂等键 |
| `messages` | 标准 | 受限支持 | 普通请求仅核对末尾一条新 `role = "user"` 消息及前缀与服务端可见用户历史一致；历史漂移返回 `409 AGUI_HISTORY_MISMATCH` 保留草稿。客户端注入的 `system`、`tool`、伪造 `assistant` 消息或回传的 `activity` 均拒绝或剔除，服务端始终以自身账本恢复上下文 |
| `resume` | 标准 | 单待答支持 | 续答时使用，且**严禁同时夹带新用户消息**（`400 AGUI_RESUME_MIXED_USER_MESSAGE`）；仅支持单条 `interruptId`（多条返回 `400 MULTI_INTERRUPT_UNSUPPORTED`）；校验主体、会话、最新待答、有效期、选项；选项与手输分离入账 |
| `tools` | 标准 | **拒绝 / 不开放** | 首批不开放前端工具执行；携带非空前端 `tools` 声明返回 `400 AGUI_FRONTEND_TOOLS_FORBIDDEN`（绝不静默当成允许执行） |
| `state` | 标准 | 仅允许空状态 | 非空返回 `400 AGUI_UNTRUSTED_STATE_FORBIDDEN`，白瓷表单字段留在页面本地 |
| `context` | 标准 | **拒绝越权 / 不作受信事实** | 不得覆盖提示词、权限或合同对象正文；首批仅允许空列表，非空返回 `400 AGUI_UNTRUSTED_CONTEXT_FORBIDDEN` 或显式标为不支持项 |
| `forwardedProps` | 宿主扩展 | 白名单子键 `longe` | 建议使用 `longe.modelAlias`、`longe.expectedSeq` 和 `longe.clientCapabilities.baici`。兼容平铺的模型名及预期序号，不接受两种写法混用。忽略未知键，拒绝配置覆盖和客户端指定技能 |

## 4. 事件映射与不支持项矩阵

| Worker 事实 / 状态 | AG-UI 1.0 输出事件 | 分类 | 验收与降级规则 |
| --- | --- | --- | --- |
| 受理前拒绝（未登录、关闭入口、版本不符、非专用会话、历史漂移、冲突、权限不足） | HTTP `4xx` / `5xx` JSON 错误 | 标准传输 | **绝不先发 `RUN_STARTED`**，避免页面误判为已运行 |
| 回合已受理启动 | `RUN_STARTED`（`threadId`, `runId`, `protocolVersion: "1.0"`） | 标准 | 与本次受理任务号绑定 |
| 文本增量 `turn.delta` 与最终回答 | `TEXT_MESSAGE_START` → `TEXT_MESSAGE_CONTENT`* → `TEXT_MESSAGE_END` | 标准 | 同一回答共用稳定 `messageId`；收到增量后终态若带全文须去重，仅收到终态全文时也能完整输出；空回答不发气泡 |
| 已落盘工具完成 `turn.tool` | `ACTIVITY_SNAPSHOT`（`activityType: "longe.tool.summary.v1"`）；已知基线后可用 `ACTIVITY_DELTA`（`patch`） | 标准活动 + 宿主约定 | 仅在 `tool_result` 落库后发出；只含获准结果摘要（工具名、成功与否、调用标识、密级），不虚构调用开始、实时原始参数、百分比或敏感原始输出；补丁失败保留上一有效值 |
| 访谈暂停 `turn.interviewRequired` | `RUN_FINISHED`（`outcome: { type: "interrupt", interrupts: [{ id, reason: "ask_user", message, expiresAt, metadata: { options, allowFreeText } }] }`） | 标准中断 | 结束当前 `runId`，保留稳定 `interruptId`；续答在同一 `threadId` 发起新 `runId` |
| 历史待审确认卡 `turn.confirmationRequired` | `RUN_ERROR`（`code: "CONFIRMATION_NOT_SUPPORTED_ON_AGUI"`） | 拒绝映射 | 只读路径应在调用前拦住写工具；若历史存在确认卡，明确提示回原嵌入入口核对，绝不转成 `interrupt` 或成功 |
| 正常完成 `turn.completed` | `RUN_FINISHED`（`outcome: { type: "success" }`） | 标准 | 仅在事务落库后发出，附带已提交 `finalSeq`（宿主元数据），不靠 HTTP 200 或流关闭推定成功 |
| 用户显式停止 `turn.stopped` | `RUN_FINISHED`（`outcome: { type: "cancelled" }`） | 标准 | 与业务失败、断网和正常成功明确分开 |
| 策略阻断 / 需重登 / 失败 / 重启后未知 | `RUN_ERROR`（`code`: `POLICY_BLOCKED` / `REAUTH_REQUIRED` / `TURN_FAILED` / `OUTCOME_UNKNOWN`） | 标准 | 不暴露上游密钥与内部地址（R-8）；重启后结果未知显示待核对，不自动重发 |
| 受信白瓷完整卡片（#405） | `ACTIVITY_SNAPSHOT`（`activityType: "longe.baici.v1"`）+ 配套完整 `TEXT_MESSAGE_*` | 双方约定 | 仅获准 Longe 来源 + 完整回答 + 通过 `992aaaf` 校验后发出；普通客户端无白瓷直接读纯文字；第三方同类型或校验失败退回纯文字 |
| 多 Agent 进度（#406） | `ACTIVITY_SNAPSHOT` / `ACTIVITY_DELTA`（`activityType: "longe.subagent.progress.v1"`，带 `threadId`/`runId`/`subagentRunId`/`parentRunId`） | 标准子 Agent 归属 + 宿主约定 | 缺失 `subagentRunId` 时退回普通进度；仅含授权状态、引用与 ≤ 600 字摘要 |
| `TOOL_CALL_START` / `TOOL_CALL_ARGS` / `TOOL_CALL_END` / `TOOL_CALL_RESULT` | **首批不向业务端发出；工作台消费外部端时只读忽略或仅作非授权提示** | 不支持 / 受限降级 | Worker 当前在工具落盘后发出摘要，不虚构实时参数流；消费外部服务时外部工具事件绝不触发本机执行 |
| `RAW` / `CUSTOM` | **不产生权限或本地副作用** | 受限降级 | 未知扩展不执行、不写库、不改状态，必要时保留可读文字提示 |

## 5. 四类用户动作的严格区分

| 动作 | 唯一入口 | 服务端效果 | 严禁混淆的反例 |
| --- | --- | --- | --- |
| 1. 普通消息 | `POST /v1/ag-ui`（带末尾新 `user` 消息，无 `resume`） | 在专用只读会话受理一轮只读对话 | 拿历史篡改覆盖账本；在普通会话或他端会话提交 |
| 2. 回答访谈 | `POST /v1/ag-ui`（同一 `threadId` 新 `runId`，仅带 `resume`） | 原子消费一次 `interruptId` 并启动续轮，选项与手输分离入账 | 同一 `resume` 夹带新指令；并发点两次执行两轮；把选项当用户原话 |
| 3. 批准操作 | **首批 AG-UI 无入口**；回原嵌入工作台 `/v1/sessions/{id}/decisions/{decisionId}` | 绑定对象版本与载荷 SHA-256 哈希的结构化写确认 | 把访谈 `resume` 或白瓷按钮点击视为批准修改合同 |
| 4. 网络恢复 | 先查原请求回执，再经 `/v1/sessions/{id}/events` 或 `GET /v1/sessions/{id}` 对齐快照 | 只读重建视图，零新增模型与工具调用 | 断线误当用户停止；借重连或递增 `expectedSeq` 自动重发旧请求 |

## 6. 需要形式化的规则、独立性质、反例与决策状态

| 规则与模块 | 决策状态分类 | 需证明的独立性质（#399） | 核心反例 |
| --- | --- | --- | --- |
| Worker R-15（入口开关、专用会话、幂等、只读工具收窄） | **现行规则**：R-1、R-2、R-4、R-7、R-9；**推荐更严方案**：仅专用会话 + 仅业务只读；**待负责人裁定**：Worker 待裁定（会话范围、是否开放写入） | ① 入口关闭、版本不符、跨租户/跨账户/跨端、非专用会话或停用/离职/旧代次恒拒且零状态变更；② 同号同指纹重放零新增执行，同号异指纹恒拒且不改原结果；③ 专用只读会话在首轮、续答、重试及旧入口直调下，写工具/个人 MCP/记忆/例行/前端工具恒拒 | 切回 `/v1/sessions/{id}/turns` 拿到企业写工具；跨端只读开关开启后借 `threadId` 发起运行；同 `runId` 改问题重发覆盖原结果 |
| Worker R-16（流中断、任务绑定停止、终态单调、流中撤权） | **现行规则**：R-1、R-2、R-9；**推荐方案**：按 `(sessionId, taskId)` 原子核对停止 | ① 流断开不中止运行、不触发新运行；② 旧任务 A 迟到停止恒不中止已接手会话的新任务 B；③ 终态单调不可被迟到回调改写；④ 撤权后后续帧交付恒拒 | 刷新页面把后台回合停掉；A 的晚到停止把 B 停掉；停用账号后 SSE 继续推送剩余片段 |
| Worker R-17（访谈一次消费与写批准零隔离） | **现行规则**：R-2、R-3；**推荐更严方案**：单待答一次消费、永不构成写批准；**待负责人裁定**：Worker 待裁定（业务写入） | ① 同一 `interruptId` 至多消费一次，并发重复与已消费续答零新增续轮；② 取消、过期、跨端、撤权或混入新消息恒不开新运行；③ 访谈续答路径的写批准计数恒为 0 | 双击提交触发两轮续答；借 `resume` 绕过确认卡写入合同；把模型选项字句当本人原话存记忆 |
| Workbench R-69（工作台消费外部 AG-UI 与受限交接） | **现行规则**：R-50、R-51、R-59；**推荐更严方案**：逐次确认本次选中文字，零本机副作用；**待负责人裁定**：工作台待裁定 36（外发内容） | ① 拒绝、撤权、未确认或目标/材料变更未重确认时外发计数恒为 0；② 外部 `TOOL_CALL_*`、`STATE_*`、`RAW`/`CUSTOM`、伪造确认卡永远不改变本机权限、账本或产生写副作用 | 切换目标服务未重确认即发旧材料；外部服务下发工具调用试图写本机文件 |
| Workbench R-70 / Worker R-18（白瓷来源与表单本地隔离） | **现行规则**：S-100..S-102、#394；**推荐更严方案**：仅获准 Longe 来源；**待负责人裁定**：工作台待裁定 37（白瓷绘制来源） | 校验器与表单零回传由纯单测与浏览器端到端核对（不另立重复 Lean 模型，复用 #394 `GeneratedUi.lean` 契约口径） | 第三方自称 `longe.baici.v1` 挂载伪装按钮；报名表单六个本地字段随 `state` 回传 |
| Workbench R-71 / Worker R-19（多 Agent 进度归属） | **现行规则**：CR-33、CR-34、CR-39、#384 | 按 `(threadId, runId, subagentRunId)` 归属与迟到事件隔离由纯状态机单测与集成测试核对（复用 `LeadLegion.lean` 级联中止已证定理） | 同名 Agent 两段会话互相覆盖；父停止把已完成子任务改写为中止；无归属时按名字猜测 |
