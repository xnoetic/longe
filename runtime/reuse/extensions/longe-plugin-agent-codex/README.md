# longe-plugin-agent-codex

Codex provider（milestone 29 / #586 前半）：常驻 `codex app-server`
stdio JSON-RPC 线程 + `codex exec` 一次性兜底。包 id：
`dev.longe.plugin.agent-codex`。

## 能力

- **app-server provider**（`codex`）：`initialize` → `thread/start` |
  `thread/resume` → `turn/start`（`item/*` 流式）→ `turn/interrupt`。
  Codex 自带的 workspace-write 沙箱保留——spawn 不经 longe 再包一层。
- **审批转发**：`execCommandApproval` / `applyPatchApproval` /
  `item/tool/requestUserInput` 转 `IExternalAgentApprovalBridge`。
- **一次性兜底**（`codex-exec`）：`codex exec "{prompt}"` 每轮独立调用，
  无会话语义，不支持 resume。
- **resume**：`thread/resume` 按 threadId 恢复。

## 配置（`AgentCodexOptions`）

| 字段 | 默认 |
|---|---|
| `AppServerArgv` | `codex app-server` |
| `ExecArgv` | `codex exec {prompt}`（含 `{prompt}` 占位才注册兜底） |
| `DetectTimeout` | 3s |

## 限定作用域 MCP

`ExternalAgentSessionSpec.McpServers` 非空时，new 与 resume 均经 stdio 的
`thread/start` / `thread/resume` 参数 `config.mcp_servers` 传递；每项包含
`url`、`http_headers` 和 `required: true`。这些临时 capability 不进入 argv
或 Longe provider-state。公开更新、审批详情与原生 RPC 错误中的已知 header/token
会被脱敏。恢复时 caller 必须重新签发当前 endpoint 和 header，不重用旧 token。

协议字段遵循 [官方配置参考](https://developers.openai.com/codex/config-reference/)；
[官方 app-server 文档](https://developers.openai.com/codex/app-server/)描述线程生命周期。
测试启动本地假 app-server 子进程验证实际 stdin 参数，不调用真实模型或读取 native 凭据。

非空 MCP spec 在本次进程禁用 `apps`、`plugins`、`code_mode_host`、`remote_plugin`，
并在 new/resume 后调用 exact thread 的 `mcpServerStatus/list`，有界读取一页。
每个指定 server 必须实际 connected 且完成工具发现；非 spec 的 connected/有工具项使
启动失败，模型 turn 不会开始。flag 被接受、thread config 被接受都不是隔离证明。
公开启动诊断只含指定名称、状态、工具数量；RPC/header/config 不写入诊断。

可设置 `LONGE_RUN_NATIVE_MCP_STATUS=1` 运行
`McpNativeAcceptanceTests.Real_native_startup_confirms_scoped_inventory_without_model_turn`，
只检查生产 HTTP endpoint 与原生启动，不开始模型 turn。客户端不能满足限定 inventory
合同时启动失败；先解决隔离失败，再单独 opt-in 运行模型 echo 验收。

### 线程里出现 spec 以外的 MCP 服务端

本机 Codex 配置里的其他 MCP 服务端（实测有 `node_repl`）也会出现在线程 inventory 里。
它们的工具调用只有 command / file-change 审批会转给 Longe，MCP 工具调用不经审批桥，
也不受房间作用域约束，所以出现这类服务端时启动失败，不开始模型 turn。错误信息列出这些
服务端的名称（最多 8 个，每个最多 64 个字符；名称里出现的 MCP header 值显示为
`[redacted]`）。这时 Codex 不能作为带房间工具的群成员。

处理办法二选一：

- 给 Longe 用的 Codex 准备独立配置目录，只保留需要的设置，并在该目录登录一次
  （`CODEX_HOME=<目录> codex login`），再在 `AgentCodexOptions.ExtraEnvironment` 里设
  `CODEX_HOME: <目录>`。服务端如果来自 `config.toml` 的 `mcp_servers`，也可以在那里设
  `enabled = false`。改完后会话重新启动时仍会核对 inventory；
- 群成员改用 agent-acp 或 agent-claude。

不带作用域 MCP 的单聊会话不做这项检查，行为不变。
