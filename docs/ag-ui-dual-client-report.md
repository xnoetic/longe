# AG-UI 1.0 双客户端互通报告

同一份[合成合同](../semantics/worker/ag-ui-contract-fixtures.json)在两个客户端得到相同的付款条件对比结果。第二期从 30 天延到 45 天，相差 15 天。第一期和两笔金额保持不变。两端都能在收到提问后选择「按日期」、补充「只看第二期」，再取回带 v1、v2 依据的答复。

测试在本机使用 Longe Worker、SQLite 和回环 HTTP 服务。模型和合同来源使用可计数的替身，回答由脚本生成。这些用例检查消息、权限和执行次数，未验证在线模型能否独立读懂合同。

## 两端实际经过的路径

| 观察项 | 官方 TypeScript 客户端 | 独立 .NET 客户端 |
| --- | --- | --- |
| 运行位置 | Chromium 展示业务页，Node 业务宿主运行 `@ag-ui/client@1.0.9` 的 `HttpAgent`。浏览器提交选择和补充文字 | `AgUiHttpSseClient` 直接调用回环 Worker，独立解析 SSE |
| 请求 | `runAgent` 自动发送顶层 `protocolVersion: "1.0"`。初次提问和 `resume` 都通过 SDK 收发 | `RunAsync` 发初次请求和续答，解析标准事件 |
| 工具与回答 | 首轮核对 `longe.tool.summary.v1` 活动、合同条款及 `outcome.type`。从 `outcome.interrupts[0].metadata.options` 取选项 | 核对工具输出、访谈选项、本人输入、任务号、答案及只读工具摘要 |
| 断线 | 首个文字增量到达后调用 `abortRun()`，查询回执并用原运行号和原内容重放 | 首个文字增量到达后取消接收，查询回执直至完成，再核对原任务号和重放正文 |
| 停止 | 收到文字后，业务宿主调用 Worker 停止接口，再核对 `RUN_FINISHED` 的 `outcome.type = cancelled` | 调用 `StopRunAsync`，核对停止回执和流的取消终态 |
| 受限账户 | 合成企业 MCP 拒绝旧版读取，检查发生过拒绝且用户得到明确答复 | 只读工具替身按账户拒绝旧版读取，检查交给模型的工具回复及最终答复 |

两端分别创建专用只读会话，均未解析 Worker 私有 `turn.*` 事件。两端的合同演练关闭白瓷，卡片校验与本地表单留存另见[白瓷专项](../tests/browser/ag-ui-baici.test.mjs)。

## 结果如何复核

- [官方 SDK 与 Chromium](../tests/browser/ag-ui-dual-clients.test.mjs)和[独立 .NET 客户端](../tests/Longe.Worker.Tests/AgUiDualClientInteropTests.cs)各自核对首轮两次模型调用、一次合同读取，续答再调用模型一次。同号重放没有新增模型调用。断线任务只调用模型一次，恢复正文同时包含断线前后的片段。
- 两端都发出「就按新版改合同」，检查写工具未提供、得到拒绝答复且企业写入次数为零。.NET 端另查会话没有写审批记录。测试中的模型遵循拒绝路径，未经允许的工具调用另由[入口测试](../tests/Longe.Worker.Tests/AgUiEntryAdmissionTests.cs)覆盖。
- [关闭演练](../tests/browser/ag-ui-e2e-and-disable.test.mjs)让 Worker 在同一个 SQLite 库上启动三次。关闭后，提交、查回执和停止均收到 `503 AGUI_DISABLED`，原生会话快照仍能读到已提交答复。重开后旧任务号、最终序号和正文一致，停用期间被拒的运行没有回执。另有[原生入口及重放测试](../tests/Longe.Worker.Tests/AgUiDisableDrillTests.cs)。

## 接入取舍

业务方可复用标准事件和 SDK 的访谈续答。登录换票、建专用会话、核对已落库的回执、按运行号停止仍由业务宿主接入。只断开连接时后台任务继续。原入口能满足的页面可以继续使用嵌入式工作台。需要自有业务页面时，再按[接入手册](ag-ui-handbook.md)选择展示范围。

本次未测真实 ERP、单点登录、在线模型、第三方生产客户端和生产数据库。测试页与回环用例也不代表桌面工作台已完成交接或白瓷的全部界面验收。
