/-
# LongeFormal.Sandbox.Types —— 沙箱词汇的公共类型

## 对应 C# 源
- `src/Longe.Sandbox/SandboxTypes.cs`
  - `SandboxPolicy`（9-25）：`ReadOnly`/`WorkspaceWrite`/`DangerFullAccess`，比较序即严格度序
    （`wider < Policy` 的枚举比较，`SandboxState.EscalateAsync` 83 行）。
  - `SandboxEnforcement`（28-38）：`Complete`/`Partial`/`None`。
  - `SandboxErrorCodes`（41-72）：`Unavailable`/`WriteDenied`/`ReadDenied`/`NarrowDenied`/
    `BadWorkspace`/`SplitWorld`/`InvalidRoot`（#1152；`InvalidRoot` 在
    `Sandbox/AdditionalWritableRoots.lean` 以 `RootErr.invalidRoot` 建模，不进本枚举）。
  - `SandboxStateSnapshot`（216-244）：policy + enforcement + workspaceRoot + scope。
- `src/Longe.Sandbox/SessionSandboxScope.cs`
  - `SessionSandboxScope`（22-57）：readRoots/writeRoots/environment；ctor 只校验
    `IsPathFullyQualified`（38-42），不校验 canonical——canonical 是调用方契约而非机制。

## 建模假设
- `Policy` 的三值序 = C# 枚举底层值序（声明顺序），`SandboxEscalation.IsStrictlyWider`
  （`src/Longe.Sandbox/SandboxEscalation.cs` 24-30）与 `wider < Policy` 都按此序。
- `SessionSandboxScope` 建模为 record；ctor 的「至少一根 + 绝对路径」约束不作为类型级
  不变量，在使用点以参数表达（C# 机制同样只在校验点把关）。
- `Scope.env` 建模为有序键值对列表（`IReadOnlyDictionary<string,string>`）；次序不影响
  语义，合并语义见 `PolicyResolution.mergeEnv`。

## 抽象掉的东西
- `Partial` enforcement：生产代码从未产出它（`SessionSandboxState.Snapshot` 35 行只给
  `Complete`/`None`），保留构造子但不出现于结论。
- `SplitWorld`：world 组合守卫（`SandboxPlugins.ExecutionWorldGuard`）属挂载期检查，不在
  本次建模重点；错误枚举里保留以便报告。
-/

namespace LongeFormal.Sandbox

/-- `SandboxPolicy`：三值严格度序 ReadOnly < WorkspaceWrite < DangerFullAccess。 -/
inductive Policy where
  | ro | ww | dfa
  deriving DecidableEq, Repr

/-- 枚举底层值序（`wider < Policy` 的 C# 语义）。 -/
def Policy.rank : Policy → Nat
  | .ro => 0 | .ww => 1 | .dfa => 2

/-- `p` 至少与 `q` 一样宽（`p.rank ≥ q.rank`）。 -/
def Policy.ge (p q : Policy) : Prop := q.rank ≤ p.rank

/-- `SandboxEscalation.IsStrictlyWider` 的模式等价形式（按 rank 严格大于）。 -/
def strictlyWider (effective requested : Policy) : Prop := effective.rank < requested.rank

/-- `SandboxEnforcement`。`partial` 是 Lean 保留字，改用 `part`。 -/
inductive Enforcement where
  | complete | part | none
  deriving DecidableEq, Repr

/-- `SandboxErrorCodes` 的建模子集。 -/
inductive Err where
  | unavailable     -- SANDBOX_UNAVAILABLE
  | writeDenied     -- SANDBOX_WRITE_DENIED
  | readDenied      -- SANDBOX_READ_DENIED
  | narrowDenied    -- SANDBOX_NARROW_DENIED
  | badWorkspace    -- SANDBOX_BAD_WORKSPACE
  | staleRelease    -- 模型内部：租约释放与登记不符（C# 由 IDisposable 契约保证不发生）
  deriving DecidableEq, Repr

/-- 绝对路径 = 段列表（不含根符号与尾分隔符）；".." / "." 保留为普通段名，
    `WritableRoots.norm` 负责词法归一。 -/
abbrev Path := List String

/-- `SessionSandboxScope`（只建模三个字段；ctor 校验在使用点表达）。 -/
structure Scope where
  readRoots : List Path
  writeRoots : List Path
  env : List (String × String)
  deriving DecidableEq, Repr

/-- `SandboxStateSnapshot`（含收窄域）。 -/
structure Snap where
  policy : Policy
  enforcement : Enforcement
  workspace : Path
  scope : Option Scope := none
  deriving DecidableEq, Repr

/-- `SandboxHostSafety` 的宿主事实（`_unconfinedCodeExecuted`）：执行过未隔离动态代码。 -/
structure HostSafety where
  unconfinedExecuted : Bool
  deriving DecidableEq, Repr

end LongeFormal.Sandbox
