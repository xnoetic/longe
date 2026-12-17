# agent-claude 默认 argv 缺 `--permission-prompt-tool stdio`，权限提示到不了 Longe 审批（#586）

- **发现日期**：2026-11-15（M29 审计）
- **关联 issue**：<https://github.com/xnoetic/longe/issues/586>
- **状态**：已修复（模型留作回归定理）
- **形式化模型**：`formal/lean/LongeFormal/Protocols/ClaudePermissionRouting.lean`

## 现象

`AgentClaudeOptions.Argv` 的默认值是
`claude --output-format stream-json --verbose --input-format stream-json`，
`ClaudeRuntime.SpawnSessionAsync` 只在其后追加 `--mcp-config … --strict-mcp-config` 与
`--resume <id>`。Claude Code CLI 只有在 argv 带 `--permission-prompt-tool stdio` 时才把
需要授权的工具调用以 `control_request` / `can_use_tool` 发给宿主（官方 Agent SDK 设置
`canUseTool` 时传的就是 `--permission-prompt-tool=stdio`；本机 CLI 2.1.322 仍接受该参数）。
所以 `ClaudeSessionHandle.OnControlRequestAsync` 的 `can_use_tool` 分支在真实 CLI 下不会触发。
原有假 CLI 不看 argv 就发 `can_use_tool`，真实验收又用 `--tools ""` 关掉全部工具，两边都没覆盖到。

## 反例（修复前规则）

```
legacy_default_never_reaches_bridge :
  route (spawnArgv legacyDefaultArgv none none) = .cliLocal

legacy_default_with_mcp_and_resume_never_reaches_bridge :
  route (spawnArgv legacyDefaultArgv (some "/tmp/longe-mcp/mcp.json") (some "sess-1")) = .cliLocal
```

## 修复后规则

默认 argv 末尾加 `--permission-prompt-tool stdio`。运行时追加的参数和用户在尾部追加的 flag
都不会去掉它：

```
hasStdioPromptTool_append (l r) :
  hasStdioPromptTool l = true → hasStdioPromptTool (l ++ r) = true

fixed_default_reaches_bridge (mcpPath resumeId) :
  route (spawnArgv fixedDefaultArgv mcpPath resumeId) = .bridge

fixed_default_with_user_flags_reaches_bridge (extra mcpPath resumeId) :
  route (spawnArgv (fixedDefaultArgv ++ extra) mcpPath resumeId) = .bridge
```

## 测试对应

- 假 CLI（`tests/Longe.ExternalAgentProviders.Fakes/FakeClaudeCli.cs`）改为与真实 CLI 一致：
  只有 argv 带这对参数时才发 `can_use_tool`。
- `ClaudeRuntimeTests.Can_Use_Tool_Forwarded_To_Bridge` 把默认 argv 的 flag 部分传给假 CLI；
  `Default_Argv_Routes_Permission_Prompts_Over_Stdio` 钉住默认值。
- 原用例 `Argv_Without_Permission_Prompt_Tool_Never_Reaches_Bridge` 复现的是「配置 argv 不带这对参数就绕开
  审批桥」。PR #1227（#1191）之后运行时总会追加写死尾部 `--permission-prompt-tool stdio --setting-sources user
  --permission-mode default`，该用例改为 `Argv_Without_Permission_Prompt_Tool_Still_Reaches_Bridge`（同样的
  argv 现在到达审批桥）；修复前行为只留在模型里：`legacy_user_argv_without_prompt_tool_never_reaches_bridge`
  是反例，`fixed_tail_reaches_bridge` 是回归定理（见 `review-1176-1226.md` §8）。
- `RealClaudeRuntimeTests.Real_cli_routes_tool_permission_to_bridge_and_honours_denial` 是真实 CLI
  的 opt-in 用例（`LONGE_RUN_REAL_CLAUDE=1`），默认跳过。

## 局限

模型只描述「请求是否到达审批桥」，CLI 的权限模式、settings 规则与审批结果不在模型内。
