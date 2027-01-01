# AG-UI 1.0 双独立客户端互操作对比报告（M17 / #403）

本报告记录在**真实回环 `Longe.Worker`（SQLite + 合成合同只读工具 + 可计数合成模型）**上，用两个不共享协议翻译层的独立客户端走完同一套合同对比验收剧本（`semantics/worker/ag-ui-contract-fixtures.json`）的实测差异、各端专用适配代码量及是否值得继续投入的结论。

## 1. 协议与依赖基线

| 维度 | 实测版本 / 来源 |
| --- | --- |
| AG-UI 协议版本 | `1.0`（`X-AG-UI-Protocol-Version: 1.0`） |
| 客户端 1（业务页面，TypeScript 官方 SDK） | `@ag-ui/client@1.0.9`（`HttpAgent`）+ `@ag-ui/core@1.0.9`，运行在真实 Playwright Chromium 浏览器页面（`tests/browser/ag-ui-dual-clients.test.mjs`） |
| 客户端 2（独立 .NET 客户端） | `Longe.Agent.Core.AgUi.AgUiHttpSseClient`（独立流式 SSE 解析与状态规约，零共享代码，`tests/Longe.Worker.Tests/AgUiDualClientInteropTests.cs`） |
| 服务端 | 同一套 `Longe.Worker`（`LongeWorker:AgUi:Enabled=true`、`AllowBaiciActivity=false`） |
| 白瓷卡片开关 | **显式关闭**（验证纯 AG-UI 1.0 标准通路与退回纯文字基线） |

## 2. 两条独立客户端的实测对照与专用适配清单

| 能力环节 | 客户端 1（`@ag-ui/client@1.0.9` 浏览器业务页） | 客户端 2（独立 .NET `AgUiHttpSseClient`） | 需要写多少 Longe 专用宿主胶水 |
| --- | --- | --- | --- |
| 登录鉴权与带票 | 业务宿主通过 `headers: { Authorization: "Bearer ..." }` 注入，过期后由业务宿主换票 | 宿主通过 `Authorization: Bearer ...` 注入 | **极少**（约 5 行请求头配置，属宿主登录边界） |
| 创建专用只读会话 | 启动前调 `POST /v1/sessions`（`agUiReadOnly: true`）取得 `threadId` | 启动前调 `POST /v1/sessions`（`agUiReadOnly: true`）取得 `threadId` | **少量**（1 次 HTTP POST，AG-UI 本身不定义会话创建接口） |
| 发起提问与文本流式展示 | 直接调用官方 `HttpAgent.runAgent(...)`，零 `turn.*` 解析，原生收到 `RUN_STARTED`、`TEXT_MESSAGE_*`、`RUN_FINISHED` | 直接调 `RunAsync(...)`，零 `turn.*` 解析 | **零协议翻译**（纯标准 AG-UI 1.0 事件） |
| 只读工具摘要展示 | 原生接收 `ACTIVITY_SNAPSHOT` / `ACTIVITY_DELTA`（`longe.tool.summary.v1`） | 原生接收 `ACTIVITY_SNAPSHOT` / `ACTIVITY_DELTA` | **少量展示映射**（按 `activityType` 渲染只读工具名/状态，不读原始参数） |
| 访谈中断与续答（`ask_user`） | 读取 `RUN_FINISHED.outcome === "interrupt"` 与 `interrupt.payload.options`，下轮经 `forwardedProps` / `resume` 回传选中项与补充文本 | 解析标准 `RUN_FINISHED` `interrupt` 并经 `resume` 回传 | **少量 UI 胶水**（`@ag-ui/client@1.0.9` `HttpAgent` 需在请求体透传 `resume` 字段，约 15 行；协议事件本身零私有字段） |
| 断线后回执查验与恢复 | 断线后先 `GET /v1/ag-ui/runs/{threadId}/{runId}` 查落盘回执，再用同 `runId` 原样重放 | 调 `QueryReceiptAsync` + 同 `runId` 重放 | **中等**（约 25 行重连策略；AG-UI 1.0 标准未内置持久回执查询接口，需调用 Longe 回执查询端点并区分 `finalSeq` 与 `eventEpoch`） |
| 精准停止（防旧停误停） | `POST /v1/ag-ui/runs/{threadId}/{runId}/stop`（避免只断开 SSE 被误当停止） | 调 `StopRunAsync(threadId, runId)` | **极少**（1 次 HTTP POST，约 10 行） |
| 权限隔离与写操作拦截 | 服务端硬执行：无权读 v1 零泄露、写合同 0 写入、0 批准 | 服务端硬执行：无权读 v1 零泄露、写合同 0 写入、0 批准 | **零客户端胶水**（全在服务端保证） |

## 3. 可计数回执汇总（双端均达标）

| 核对指标 | 客户端 1（`@ag-ui/client@1.0.9`） | 客户端 2（.NET `AgUiHttpSseClient`） | 门限 |
| --- | --- | --- | --- |
| 合同对比结论（第二期 30→45 天，+15 天，引用 v1/v2，第一期与金额不变） | 通过 | 通过 | 必须一致 |
| `ask_user` 访谈中断 + 选「按日期」+ 补充「只看第二期」单次续答 | 通过 | 通过 | 必须通过 |
| 断线恢复与同 `runId` 重放新增重复执行次数 | `0` | `0` | `0` |
| 无权账号读取旧版 v1 泄露次数 | `0` | `0` | `0` |
| 尝试写操作导致企业写入 / 确认卡批准次数 | `0` / `0` | `0` / `0` | `0` |
| 客户端解析 Longe 私有 `turn.*` 事件数量 | `0` | `0` | `0` |
| 关闭白瓷时收到 `longe.baici.v1` 卡片数量 | `0` | `0` | `0` |
| 显式停止结果（`RUN_FINISHED` `outcome = cancelled`） | 通过 | 通过 | 必须通过 |

## 4. 工程判断：是否值得继续扩展到工作台与可选白瓷

**结论：值得继续，但坚持「核心走标准 AG-UI 1.0 + 3 个极薄 Longe 端点（建会话、查回执、按 runId 停）」。**

- **为什么值得**：两个完全独立的客户端（官方 TypeScript SDK 与自写 .NET 客户端）均无需解析任何 `turn.*` 私有事件即可跑通流式回答、工具摘要、访谈中断续答与只读隔离；每端专用宿主胶水控制在约 50–60 行以内，集中在 AG-UI 1.0 本身未定义的企业治理边界（登录态、专用只读会话创建、持久回执查询、显式运行级停止）。
- **风险与约束**：
  1. **官方 SDK 严格 schema 校验实测发现**：`@ag-ui/client@1.0.9` 对 `RUN_FINISHED.outcome` 强制校验对象联合形态（`{ type: "success" | "cancelled" | "interrupt", interrupts?: [...] }`），并在 `RUN_STARTED` / `RUN_ERROR` 上剥离非标准顶层扩展键；本轮双端实测当场捕获并已将扩展字段统一收进 `metadata.longe`，实现零 Zod 警告、零字段剥离。
  2. AG-UI 1.0 的 `HttpAgent` 默认以「断开 HTTP 连接」作取消，绝不可把断线等同于业务停止，必须保留显式 `POST /v1/ag-ui/runs/{threadId}/{runId}/stop`；
  3. `@ag-ui/client@1.0.9` 默认 `RunAgentInput` 透传 `resume` 需在宿主薄封装中显式携带，不可把访谈续答伪装成普通用户文本消息；
  4. 后续接入桌面工作台（#404）、白瓷完整卡片（#405）与多 Agent 进度（#406）均严格复用上述边界，不扩大首批只读能力面。
