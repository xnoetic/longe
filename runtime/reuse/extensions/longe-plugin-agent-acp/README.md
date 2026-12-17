# longe-plugin-agent-acp

ACP（Agent Client Protocol）client provider（milestone 29 / #585）：
经 NDJSON stdio JSON-RPC 驱动支持 ACP 的 agent 进程。包 id：
`dev.longe.plugin.agent-acp`。

## 能力

- **协议面**：`initialize` → `session/new` | `session/resume` | `session/load` → `session/prompt`
  （流式 `session/update`）→ `session/cancel`。
- **server→client 请求**：`session/request_permission` 转
  `IExternalAgentApprovalBridge`；`fs/read_text_file`/`fs/write_text_file`
  经 `IFileSystem` 的 no-follow / exact-root 与 guarded write 限定在会话 cwd 内；
  `terminal/create`、`output`、`wait_for_exit`、`kill`、`release` 经宿主
  `IShellExecutor` 的受限进程世界执行。缺少真实 owner、文件服务或沙箱
  enforcement 时 `initialize` 对应 capability 为 false，回调 fail closed；文件
  写入另需 `WorkspaceWrite`，`ReadOnly` 不宣告写入 capability。
- **resume**：先检查 initialize 的能力；声明 `sessionCapabilities.resume: {}` 时
  使用 `session/resume`，仅声明 `loadSession: true` 时使用 `session/load`。
  不支持或畸形声明立即失败并排空进程，不偷偷创建新会话；恢复保持原 sessionId、cwd
  与本次 MCP 配置。协议依据：[session setup](https://agentclientprotocol.com/protocol/v1/session-setup)。
- **mcpServers 透传**：`ExternalAgentSessionSpec.McpServers` 以 http 条目
  注入 `session/new`/`session/resume`/`session/load`。

回调绑定启动 spec 中的 exact requester Session/Scope、registry publication 与
当前有效 Owner；scope 必须是 Agent 当前 exact pipeline，每次回调另取得并保留
该 pipeline snapshot，rebind 后旧 scope 与新造 same-owner/session scope 均拒绝。
provider sessionId 和 opaque terminalId 不能跨 peer 使用。
terminal 创建和文件写入经 `IExternalAgentApprovalBridge` 审批；owner retirement、
cancel、close 和外部进程退出都会取消在途等待并排空命令句柄，清理失败向上传播。
terminal cwd 只能在 owner Session cwd 内；每 peer 最多 8 个句柄，命令最多
32 KiB / 64 个参数，输出及文件内容最多 256 KiB（输出保留 UTF-8 完整字符
尾部），命令期限 120 秒、回调等待期限 30 秒、清理期限 5 秒。
非空 ACP `env` override 当前明确拒绝，需后续受控环境 seam 才能开放。

## 内置配方（缺省 `AgentAcpOptions.Recipes` 为空时启用）

| provider id | argv |
|---|---|
| `gemini-cli` | `gemini --acp` |
| `longe-acp` | `longe acp`（apps/Longe.AcpHost） |

自定义配方经 `AgentAcpOptions.Recipes` 提供 `id → argv`。

## 配置

`DetectTimeout`（默认 3s）、`ExtraEnvironment`、`ExtraEnvironmentAllowlist`
同 external-agents 环境窄化约定。

## 测试

`Longe.ExternalAgentProviders.Tests` 的 ACP 套件以真实子进程假 ACP agent
（`tests/Longe.ExternalAgentProviders.Fakes`）跑协议行为：多回合、resume、
cancel、permission 转发、crash-mid-turn、malformed 帧容忍；terminal 五个实际回调、
输出/句柄上限、peer/cwd 越界、symlink 读逃逸、release 清理失败、owner retirement
和 crash 排空也经该子进程验证。macOS 套件另走实际 `SandboxedSubprocessPlugin` /
`LocalShellExecutor` 执行无联网 printf；ACPHost 自驱动测试验证实际协议握手与
未配置 provider 的错误，不声称真实付费模型验收。
