/-
# Claude Code 权限提示路由：默认 argv 缺 `--permission-prompt-tool stdio`（#586）

## 1. 对应 C# 源文件与成员锚点
- `extensions/longe-plugin-agent-claude/AgentClaudeOptions.cs`
  - `AgentClaudeOptions.Argv`（默认 argv）
- `extensions/longe-plugin-agent-claude/ClaudeRuntime.cs`
  - `ClaudeRuntime.SpawnSessionAsync`：先从配置的 `Argv` 清洗掉 `--permission-prompt-tool`、
    `--setting-sources`、`--permission-mode`、`--settings` 与绕过审批的开关（#1191，清洗本身见
    `Protocols/PoisonMessageRecovery`），再追加 `--mcp-config <path> --strict-mcp-config`（有作用域
    MCP 时）与 `--resume <id>`（恢复时），最后写死尾部
    `--permission-prompt-tool stdio --setting-sources user --permission-mode default`
  - `ClaudeSessionHandle.OnControlRequestAsync`：`can_use_tool` 分支转给审批桥

## 2. 建模假设
- Claude Code CLI（实测 2.1.322）在 `-p`/stream-json 模式下，只有 argv 中出现相邻的
  `--permission-prompt-tool stdio` 时，才把需要授权的工具调用以 `control_request`
  / `can_use_tool` 经 stdout 发给宿主；否则按 CLI 自身权限模式处理，宿主收不到请求。
  官方 Agent SDK 设置 `canUseTool` 时传的正是 `--permission-prompt-tool=stdio`。
- 运行时追加的参数（MCP 配置文件路径、resume id）不会恰好组成这对参数；模型只要求
  「前缀里已有这对参数时，任意追加都保留它」，不依赖追加内容。
- `spawnArgv` 是 #586 修复前后「默认 argv 原样在前、MCP/resume 在后」的拼接，用于默认 argv 的
  反例与回归；#1191 之后真正决定路由的是写死的尾部：`fixed_tail_reaches_bridge` 证明任意前缀
  （清洗后的用户参数与中间段）后接该尾部都到达审批桥，路由不再取决于默认 argv 或用户覆盖。

## 3. 抽象掉的内容
- 进程启动、NDJSON 帧、审批桥的 allow/deny 结果与超时；CLI 的权限模式与 settings 规则。
- 只对「请求是否到达 Longe 审批桥」建模，不对审批结果建模。
-/
namespace LongeFormal.Protocols.ClaudePermissionRouting

/-- argv 中是否出现相邻的 `--permission-prompt-tool stdio`。 -/
def hasStdioPromptTool : List String → Bool
  | a :: b :: rest =>
      (a == "--permission-prompt-tool" && b == "stdio") || hasStdioPromptTool (b :: rest)
  | _ => false

/-- 需要授权的工具调用去向。 -/
inductive Route where
  /-- 经 `can_use_tool` 到达 Longe 审批桥。 -/
  | bridge
  /-- 留在 CLI 内部按其自身权限模式处理，Longe 收不到。 -/
  | cliLocal
  deriving DecidableEq, Repr

/-- CLI 对权限提示的路由。 -/
def route (argv : List String) : Route :=
  if hasStdioPromptTool argv then .bridge else .cliLocal

/-- `SpawnSessionAsync` 的 argv 拼接：基础 argv、可选 MCP 配置、可选 resume。 -/
def spawnArgv (base : List String) (mcpPath resumeId : Option String) : List String :=
  base
    ++ (match mcpPath with | some p => ["--mcp-config", p, "--strict-mcp-config"] | none => [])
    ++ (match resumeId with | some r => ["--resume", r] | none => [])

/-- 修复前的默认 argv。 -/
def legacyDefaultArgv : List String :=
  ["claude", "--output-format", "stream-json", "--verbose", "--input-format", "stream-json"]

/-- 修复后的默认 argv。 -/
def fixedDefaultArgv : List String :=
  legacyDefaultArgv ++ ["--permission-prompt-tool", "stdio"]

/-! ## 修复前反例 -/

/-- 修复前：默认 argv 新建会话时，权限提示到不了审批桥。 -/
theorem legacy_default_never_reaches_bridge :
    route (spawnArgv legacyDefaultArgv none none) = .cliLocal := by decide

/-- 修复前：带作用域 MCP 并恢复会话时同样到不了。 -/
theorem legacy_default_with_mcp_and_resume_never_reaches_bridge :
    route (spawnArgv legacyDefaultArgv (some "/tmp/longe-mcp/mcp.json") (some "sess-1")) = .cliLocal := by
  decide

#eval route (spawnArgv legacyDefaultArgv none none)

/-! ## 修复后回归定理 -/

/-- 前缀里已有这对参数时，向尾部追加任意参数都保留它。 -/
theorem hasStdioPromptTool_append (l r : List String) (h : hasStdioPromptTool l = true) :
    hasStdioPromptTool (l ++ r) = true := by
  induction l with
  | nil => simp [hasStdioPromptTool] at h
  | cons a t ih =>
    cases t with
    | nil => simp [hasStdioPromptTool] at h
    | cons b rest =>
      simp only [hasStdioPromptTool, Bool.or_eq_true, Bool.and_eq_true] at h
      show hasStdioPromptTool (a :: b :: (rest ++ r)) = true
      simp only [hasStdioPromptTool, Bool.or_eq_true, Bool.and_eq_true]
      rcases h with h | h
      · exact Or.inl h
      · exact Or.inr (ih h)

theorem fixed_default_has_stdio_prompt_tool : hasStdioPromptTool fixedDefaultArgv = true := by decide

/-- 修复后：无论是否带作用域 MCP、是否恢复，权限提示都到达审批桥。 -/
theorem fixed_default_reaches_bridge (mcpPath resumeId : Option String) :
    route (spawnArgv fixedDefaultArgv mcpPath resumeId) = .bridge := by
  unfold route spawnArgv
  rw [List.append_assoc, hasStdioPromptTool_append _ _ fixed_default_has_stdio_prompt_tool]
  rfl

/-- 用户在默认 argv 尾部追加 flag（如 `--tools Write`）后仍然到达审批桥。 -/
theorem fixed_default_with_user_flags_reaches_bridge (extra : List String)
    (mcpPath resumeId : Option String) :
    route (spawnArgv (fixedDefaultArgv ++ extra) mcpPath resumeId) = .bridge := by
  unfold route spawnArgv
  rw [List.append_assoc, List.append_assoc,
    hasStdioPromptTool_append _ _ fixed_default_has_stdio_prompt_tool]
  rfl

/-! ## 写死尾部（#1191） -/

/-- 只靠配置 argv 时，用户把这对参数改成别的值（`--permission-prompt-tool not-stdio`）就绕开了审批桥。 -/
theorem legacy_user_prompt_tool_override_never_reaches_bridge :
    route (spawnArgv ["claude", "--permission-prompt-tool", "not-stdio"] none none) = .cliLocal := by
  decide

/-- 只靠配置 argv 时，用户自定义的 argv 里完全没有这对参数（如假 CLI 的 `--scenario permission`），
同样到不了审批桥；对应 main 上 #586 的旧用例 `Argv_Without_Permission_Prompt_Tool_Never_Reaches_Bridge`。 -/
theorem legacy_user_argv_without_prompt_tool_never_reaches_bridge :
    route (spawnArgv ["claude", "--scenario", "permission"] none none) = .cliLocal := by
  decide

/-- 运行时写死的权限尾部：审批桥 `stdio`、设置来源 `user`、权限模式 `default`。 -/
def forcedTail : List String :=
  ["--permission-prompt-tool", "stdio", "--setting-sources", "user", "--permission-mode", "default"]

/-- 任意前缀之后出现这对参数，判定就成立。 -/
theorem hasStdioPromptTool_pair_suffix (pre rest : List String) :
    hasStdioPromptTool (pre ++ "--permission-prompt-tool" :: "stdio" :: rest) = true := by
  induction pre with
  | nil => simp [hasStdioPromptTool]
  | cons a t ih =>
    cases t with
    | nil => simp [hasStdioPromptTool]
    | cons b t' =>
      show hasStdioPromptTool (a :: b :: (t' ++ "--permission-prompt-tool" :: "stdio" :: rest)) = true
      simp only [hasStdioPromptTool, Bool.or_eq_true]
      exact Or.inr ih

/-- 修复后：无论清洗后的用户参数与 MCP/resume 中间段是什么，写死尾部都让权限提示到达审批桥。 -/
theorem fixed_tail_reaches_bridge (pre : List String) :
    route (pre ++ forcedTail) = .bridge := by
  unfold route forcedTail
  rw [hasStdioPromptTool_pair_suffix]
  rfl

end LongeFormal.Protocols.ClaudePermissionRouting
