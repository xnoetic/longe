# longe-plugin-agent-claude

Claude Code provider（milestone 29 / #586 后半）：`claude
--output-format stream-json --input-format stream-json` 常驻 stdin NDJSON
通道。包 id：`dev.longe.plugin.agent-claude`。

## 能力

- **stream-json 常驻会话**：stdin 以 user content block 送 prompt；stdout
  收 `system/init`（捕获 `session_id`）、`assistant` 文本增量、`result`
  回合结束帧。
- **审批转发**：默认 argv 带 `--permission-prompt-tool stdio`，CLI 才会把需要
  授权的工具调用以 `control_request` 的 `can_use_tool` 发到 stdio；它经
  `IExternalAgentApprovalBridge` 裁决，回 `control_response` allow/deny。
  自定义 `Argv` 时必须保留这对参数，否则审批请求不会到达 Longe。
- **resume**：spawn 时追加 `--resume <sessionId>` 恢复真实会话。
- **interrupt**：`control_request {subtype: "interrupt"}`。

若本机 claude 版本不支持 stdin stream-json，应升级 CLI——插件不模拟
降级路径。

## 配置（`AgentClaudeOptions`）

| 字段 | 默认 |
|---|---|
| `Argv` | `claude --output-format stream-json --verbose --input-format stream-json --permission-prompt-tool stdio` |
| `DetectTimeout` | 3s |

## 限定作用域 MCP

`ExternalAgentSessionSpec.McpServers` 非空时，provider 创建 owner-only 的临时
`mcp.json`（POSIX 0700 目录 / 0600 文件，Windows 使用现有 private ACL helper），
通过 `--mcp-config <绝对路径> --strict-mcp-config` 传递。argv 只含文件路径，
header/token 只存在于私有配置和已授权的 IPC 中；公开更新与审批详情会脱敏。

每次 new/resume 都创建新配置，caller 必须重新提供当前限定 endpoint。
close、cancel 与进程退出回收文件；launch 失败在抛出前清理，清理失败附属原始错误。
cancel 在发送 interrupt 后关闭该进程以排空资源，后续使用显式 resume 接入新 endpoint。
原生进程已失败时，cleanup fault 附属该 primary failure，不覆盖它。

配置结构为 `mcpServers.<name>.{type: "http", url, headers}`，与
[官方 MCP 文档](https://code.claude.com/docs/en/mcp)一致。仅验证本地假 CLI 子进程；
没有读取本机 Claude 凭据，也没有发起真实模型调用。
