/-
# LongeFormal.Sandbox.PolicyResolution —— 快照解析与 spawn 准备期参数

## 对应 C# 源 + 成员锚点
- `src/Longe.Sandbox.Local/SessionSandboxState.cs`
  - `Snapshot`（25-38）：`session is null ? state.Policy : policies.EffectivePolicy(session)`；
    `EnsurePolicyAvailable(policy)`；`scope = session is null ? null : scopes?.Get(session)`；
    **收窄域校验**（36-48）：声明的 `scope.WriteRoots` 必须落在
    `SandboxWritableRoots.For(WorkspaceWrite, workspace)` 授予面内，越界 → `BadWorkspace`；
    `enforcement = NativeAvailable ? Complete : None`；`WorkspaceFor(session).Path`。
  - `WorkspaceFor`（56-84）：`Header.Cwd` 未就绪抛 `InvalidOperationException` → cwd=null →
    provisional `_defaultWorkspace` **不入缓存**（修复后；CWT 只钉住真实 cwd 的 `.ok` 结果，
    Header 就绪后下一次快照即重解析）。
- `src/Longe.Sandbox.Local/SandboxState.cs`
  - `EscalateAsync`（70-95）：`wider == Policy → 不动`；`wider < Policy → NarrowDenied`；
    否则 `Policy = wider` 且 `_sink?.Invoke(Snapshot())`——同一 `_gate` 锁内发布新快照。
- `src/Longe.Sandbox/SandboxTypes.cs`
  - `SessionSandboxPolicyState.EffectivePolicy`：最后一个 `sandbox/mode` durable 事实或默认。
  - `SessionSandboxPolicyState.SetPolicyAsync`（336-361）：policy gate → hostSafety gate →
    `PreparePolicyChange` → `AppendAsync(sandbox/mode)`。
- `src/Longe.Sandbox.Local/SandboxedSubprocessRuntime.cs`
  - `PrepareLaunchCore`（382-431）：`session = AmbientSession.Current`；
    `effectivePolicy = policy ?? state.Policy`；confined → 有 scope 走 `BuildScoped` 否则
    `Build(effectivePolicy, state.WorkspaceRoot)`；
    **`launch.Cwd = session is null ? cwd : state.WorkspaceRoot`**（417 行）——
    bound spawn 丢弃 spec.Cwd，unbound 保留。
  - `SpawnPreparedCore`（349-376）：env 覆写读 `launch.EnvironmentOverrides`——
    prepare 时刻与 seatbelt 文件边界同一次快照冻结在 launch 上的 scope env
    （修复后；此前 spawn 时刻重读 `_snapshot().Scope`，ambient 漂移会换成别会话的覆写）。
- `src/Longe.Sandbox/SandboxHostSafety.cs`（`EnsurePolicyAvailable`，61-66）：host 执行过
  未隔离动态代码后，受限策略不可用 → `SANDBOX_UNAVAILABLE`（fail closed）。

## 建模假设
- `AmbientSession.Current` 建模为显式参数 `ambient? : Option Sid`（AsyncLocal 丢上下文 → none）。
- session 的 durable 事实建模为 `fact : Option Policy`（`EffectivePolicy` 减去默认回退
  之前的「最后一条 sandbox/mode」；`effective` 函数完成 `?? default` 回退）。
- `WorkspaceFor` 建模为 `wsOf : Sid → WorkspaceRes`——`ok p` 已验证、`fallback` =
  Header.Cwd 未就绪时的 provisional default、`bad` = ValidateDirectory 抛错。
  修复后 `wsOf` 表达**每次快照时的即时解析**（fallback 不入缓存 ⇒ 同一 session 的
  相邻两次快照可以先 `.fallback` 后 `.ok p`，模型里即两个 `Sys`）。
- `EnsurePolicyAvailable` 只依赖「请求策略 ≠ dfa ∧ host 已执行未隔离代码」→ Unavailable。
- 原生可用性 `native`（macOS+sandbox-exec）为全局布尔参数。

## 抽象掉的东西
- `ConditionalWeakTable` 的引用相等与 GC（建模为纯函数 `Sid → _`）；
- `sandbox/mode` 事件序列（只用「最后一个事实」抽象，`effectiveFromLog` 提供对账）；
- `SeatbeltProfile` 的文本生成（只建模「走 Build 还是 BuildScoped、writeRoots 来源」）；
- `EnsurePolicyAvailable` 的非受限通过情形（dfa 永不检查）。
-/

import LongeFormal.Sandbox.WritableRoots

namespace LongeFormal.Sandbox

/-! ## 会话标识与工作区解析 -/

/-- exact session 引用抽象为自然数 id（CWT 按引用键控）。 -/
abbrev Sid := Nat

/-- `WorkspaceFor` 的三态结果（`SessionSandboxState.cs` 56-84）。 -/
inductive WsRes where
  | ok : Path → WsRes         -- 已验证的 session cwd（Header.Cwd canonical；唯一入 CWT 的结果）
  | fallback : WsRes          -- Header.Cwd 未就绪 → provisional _defaultWorkspace（不入缓存）
  | bad : WsRes               -- OwnerOnlyPath.ValidateDirectory 失败 → BadWorkspace
  deriving DecidableEq, Repr

/-- `SessionSandboxPolicyState.EnsurePolicyAvailable` 与 `SandboxHostSafety` 的接口：
    host 执行过未隔离动态代码后，受限策略不可用。 -/
structure Sys where
  worldPolicy : Policy
  worldWs : Path
  defaultPolicy : Policy
  factOf : Sid → Option Policy          -- durable 最后一条 sandbox/mode
  scopeOf : Sid → Option Scope          -- `SessionSandboxScopes` 注册表
  wsOf : Sid → WsRes                    -- `WorkspaceFor` 的即时解析（含 provisional fallback）
  unconfinedExecuted : Bool             -- SandboxHostSafety._unconfinedCodeExecuted
  native : Bool                         -- NativeAvailable（每次快照现算）
  areas : List Path := []               -- 收窄域校验授予面的临时区列表（/tmp、GetTempPath）
  canonOf : Path → Option Path := fun _ => none  -- CanonicalizeArea 神谕

/-- `EffectivePolicy`：`session.Events` 最后一条 `sandbox/mode` 事实或 `defaultPolicy`。 -/
def effective (sys : Sys) (s : Sid) : Policy :=
  (sys.factOf s).getD sys.defaultPolicy

/-- `EnsurePolicyAvailable`：受限策略 + 已执行未隔离代码 → Unavailable；dfa 跳过检查。 -/
def ensureAvailable (sys : Sys) (p : Policy) : Except Err Unit :=
  if p != .dfa && sys.unconfinedExecuted then .error .unavailable else .ok ()

/-- `SessionSandboxState.Snapshot`（25-38 行）的逐行建模。 -/
def snapshot (sys : Sys) (ambient? : Option Sid) : Except Err Snap :=
  let policy := match ambient? with
    | none => sys.worldPolicy
    | some s => effective sys s
  match ensureAvailable sys policy with
  | .error e => .error e
  | .ok () =>
    match ambient? with
    | none => .ok {
        policy := policy,
        enforcement := if sys.native then .complete else .none,
        workspace := sys.worldWs,
        scope := none }
    | some s =>
      match sys.wsOf s with
      | .bad => .error .badWorkspace
      | res =>
        -- 36-48 行收窄域校验：声明写根 ⊆ workspace-write 授予面，fail closed。
        let ws := match res with | .ok p => p | _ => sys.worldWs
        match checkScopeWriteRoots (sys.scopeOf s) ws sys.areas sys.canonOf with
        | .error e => .error e
        | .ok () => .ok {
            policy := policy,
            enforcement := if sys.native then .complete else .none,
            workspace := ws,
            scope := sys.scopeOf s }

/-! ### 快照解析的核心性质 -/

/-- unbound 快照 = WORLD 策略：会话侧 fact 不参与（`session is null ? state.Policy`）。 -/
theorem unbound_world_policy (sys : Sys)
    (h : ensureAvailable sys sys.worldPolicy = .ok ()) :
    snapshot sys none = .ok ⟨sys.worldPolicy,
      if sys.native then .complete else .none, sys.worldWs, none⟩ := by
  simp [snapshot, h]

/-- bound 快照 = EffectivePolicy（最后 durable 事实或默认），workspace 取会话捕获——
    前提是收窄域通过授予面校验（`checkScopeWriteRoots` 是新加的 fail-closed 检查）。 -/
theorem bound_effective_policy (sys : Sys) (s : Sid) (p : Path)
    (h : ensureAvailable sys (effective sys s) = .ok ())
    (hws : sys.wsOf s = .ok p)
    (hsc : checkScopeWriteRoots (sys.scopeOf s) p sys.areas sys.canonOf = .ok ()) :
    snapshot sys (some s) = .ok ⟨effective sys s,
      if sys.native then .complete else .none, p, sys.scopeOf s⟩ := by
  simp [snapshot, h, hws, hsc]

/-- `Header.Cwd` 未就绪时 workspace 落回 `_defaultWorkspace`——provisional、不入缓存：
    Header 就绪后的下一次快照按新 `wsOf` 重算（`fallback_not_sticky` 示例）。 -/
theorem bound_fallback_workspace (sys : Sys) (s : Sid)
    (h : ensureAvailable sys (effective sys s) = .ok ())
    (hws : sys.wsOf s = .fallback)
    (hsc : checkScopeWriteRoots (sys.scopeOf s) sys.worldWs sys.areas sys.canonOf = .ok ()) :
    snapshot sys (some s) = .ok ⟨effective sys s,
      if sys.native then .complete else .none, sys.worldWs, sys.scopeOf s⟩ := by
  simp [snapshot, h, hws, hsc]

/-- 收窄域写根越界 → 快照 fail closed（`SessionSandboxState.cs` 36-48）。 -/
theorem scope_write_root_outside_surface_denied (sys : Sys) (s : Sid) (p : Path)
    (h : ensureAvailable sys (effective sys s) = .ok ())
    (hws : sys.wsOf s = .ok p)
    (hsc : checkScopeWriteRoots (sys.scopeOf s) p sys.areas sys.canonOf = .error .badWorkspace) :
    snapshot sys (some s) = .error .badWorkspace := by
  simp [snapshot, h, hws, hsc]

/-- 修复后语义（F5）：fallback 不钉住——同一 session 先 fallback 后就绪，
    相邻两次快照分别返回 default 与真实 cwd。修复前的 CWT 缓存会让第二次仍是 default。 -/
example :
    let sys0 : Sys := {
      worldPolicy := .ww, worldWs := ["w"], defaultPolicy := .ro,
      factOf := fun _ => none, scopeOf := fun _ => none,
      wsOf := fun _ => .fallback, unconfinedExecuted := false, native := true }
    let sys1 : Sys := { sys0 with wsOf := fun _ => .ok ["w2"] }
    snapshot sys0 (some 0) = .ok ⟨.ro, .complete, ["w"], none⟩
    ∧ snapshot sys1 (some 0) = .ok ⟨.ro, .complete, ["w2"], none⟩ := ⟨rfl, rfl⟩

/-- host 污点下的受限快照 fail closed（unbound 与 bound 同判：查的是解析后的策略）。 -/
theorem confined_denied_after_unconfined (sys : Sys) (s? : Option Sid)
    (hu : sys.unconfinedExecuted = true)
    (hp : (match s? with | none => sys.worldPolicy | some s => effective sys s)
          ≠ Policy.dfa) :
    ∃ e, snapshot sys s? = .error e := by
  cases s? with
  | none =>
      have h2 : ensureAvailable sys sys.worldPolicy = .error .unavailable := by
        simp [ensureAvailable, hu, hp]
      exact ⟨.unavailable, by simp [snapshot, h2]⟩
  | some s =>
      have h2 : ensureAvailable sys (effective sys s) = .error .unavailable := by
        simp [ensureAvailable, hu, hp]
      exact ⟨.unavailable, by simp [snapshot, h2]⟩

/-- dfa 快照在 host 污点后仍可用（dfa 不需要隔离执行体）。 -/
theorem dfa_available_after_unconfined (sys : Sys) :
    ensureAvailable sys .dfa = .ok () := by
  simp [ensureAvailable]

/-- `NativeAvailable=false` 时 enforcement=None——声明的 confinement 需要运行时再核对
    （`EnsureEnforcedForTurn`/`EnsureEnforced` 分别检查）。 -/
theorem enforcement_reflects_native (sys : Sys)
    (h : ensureAvailable sys sys.worldPolicy = .ok ()) :
    snapshot sys none = .ok ⟨sys.worldPolicy,
      if sys.native then .complete else .none, sys.worldWs, none⟩ :=
  unbound_world_policy sys h
/-! ## `SandboxState.EscalateAsync`（70-95） -/

/-- Escalate 的判定：同值 no-op（不发快照）；收窄 → NarrowDenied；放宽 → 换 policy + 发快照。
    返回 `(新策略, 是否发布快照)`。 -/
def escalate (cur wider : Policy) : Except Err (Policy × Bool) :=
  if wider == cur then .ok (cur, false)
  else if wider.rank < cur.rank then .error .narrowDenied
  else .ok (wider, true)

/-- escalate 单调：成功后策略不下降。 -/
theorem escalate_monotone (cur wider : Policy) :
    (escalate cur wider).toOption.all
      (fun res => decide (cur.rank ≤ res.1.rank)) = true := by
  cases cur <;> cases wider <;> decide

/-- escalate 只在真正变更时发快照。 -/
theorem escalate_records_iff_change (cur wider : Policy) :
    (escalate cur wider).toOption.all
      (fun res => decide (res.2 = true ↔ wider ≠ cur)) = true := by
  cases cur <;> cases wider <;> decide

/-- escalate 永不收窄：尝试收窄直接 NarrowDenied。 -/
theorem escalate_narrow_denied (cur wider : Policy)
    (h : wider.rank < cur.rank) : escalate cur wider = .error .narrowDenied := by
  cases cur <;> cases wider <;> simp_all [escalate, Policy.rank]

/-- world 策略只放宽不收窄 ⇒ 已被快照固定的 unbound spawn 不会因世界翻转而失效。 -/
theorem escalate_never_narrows_world (cur wider : Policy) :
    (escalate cur wider).toOption.all
      (fun res => decide (wider.rank ≤ res.1.rank)) = true := by
  cases cur <;> cases wider <;> decide

/-! ## `PrepareLaunchCore` 的 argv/cwd/包装解析（382-431） -/

/-- prepare 产出的 launch 骨架。 -/
structure Launch where
  argv : List String
  wrapped : Bool            -- sandbox-exec 包装与否
  cwd : Path
  mode : Policy
  enforcement : Enforcement
  envOverrides : Option (List (String × String)) := none
                            -- `EnvironmentOverrides`：prepare 冻结的 scope env
  deriving DecidableEq, Repr

/-- `PrepareLaunchCore` 的策略/包装/cwd 解析。
    `override?` = spec.SandboxPolicy（`policy ?? state.Policy`）；
    `ambient?` = `AmbientSession.Current`；非原生 + 受限 → ctor 期已 fail-closed，
    这里照录运行期的同一判断（400-404 行）。 -/
def prepareLaunch (sys : Sys) (snap : Snap) (ambient? : Option Sid)
    (argv : List String) (specCwd : Path) (override? : Option Policy) : Except Err Launch :=
  let effectivePolicy := override?.getD snap.policy
  if effectivePolicy != .dfa && !sys.native then .error .unavailable
  else .ok {
    argv := if effectivePolicy == .dfa then argv else
        "sandbox-exec" :: "-p" :: "<profile>" :: "--" :: argv,
    wrapped := effectivePolicy != .dfa,
    cwd := match ambient? with | none => specCwd | some _ => snap.workspace,
    mode := effectivePolicy,
    enforcement := if effectivePolicy == .dfa then .none else .complete,
    envOverrides := snap.scope.map (·.env) }

/-- bound spawn 丢弃 spec.Cwd（417 行 `session is null ? cwd : state.WorkspaceRoot`）。 -/
theorem bound_spawn_cwd_is_workspace (sys : Sys) (snap : Snap) (s : Sid)
    (argv : List String) (specCwd : Path) (ov : Option Policy)
    (hn : sys.native = true) :
    (prepareLaunch sys snap (some s) argv specCwd ov).toOption.map (·.cwd)
      = some snap.workspace := by
  simp [prepareLaunch, hn]
  exact ⟨_, rfl, rfl⟩

/-- unbound spawn 保留 spec.Cwd（唯一尊重调用方 cwd 的路径）。 -/
theorem unbound_spawn_keeps_spec_cwd (sys : Sys) (snap : Snap)
    (argv : List String) (specCwd : Path) (ov : Option Policy)
    (hn : sys.native = true) :
    (prepareLaunch sys snap none argv specCwd ov).toOption.map (·.cwd)
      = some specCwd := by
  simp [prepareLaunch, hn]
  exact ⟨_, rfl, rfl⟩

/-- override 优先于快照策略（`policy ?? state.Policy`）。 -/
theorem override_wins (sys : Sys) (snap : Snap) (ambient? : Option Sid)
    (argv : List String) (specCwd : Path) (p : Policy) :
    (prepareLaunch sys snap ambient? argv specCwd (some p)).toOption.map (·.mode)
      = (if p != .dfa && !sys.native then none else some p) := by
  cases p <;> cases hb : sys.native <;> cases ambient? <;>
    simp [prepareLaunch, hb] <;> first | exact ⟨_, rfl, rfl⟩ | rfl

/-- 非原生平台上受限 spawn 必失败（ctor 同款 fail-closed）。 -/
theorem confined_needs_native (sys : Sys) (snap : Snap) (ambient? : Option Sid)
    (argv : List String) (specCwd : Path) (p : Policy)
    (hn : sys.native = false) (hp : p ≠ .dfa) :
    ∃ e, prepareLaunch sys snap ambient? argv specCwd (some p) = .error e := by
  unfold prepareLaunch
  simp [hn, hp]

/-- seatbelt 包装的 argv 前缀（`SeatbeltProfile.Build`/`BuildScoped` 的实际包装形态）。 -/
theorem confined_wrapped (sys : Sys) (snap : Snap) (ambient? : Option Sid)
    (argv : List String) (specCwd : Path) (p : Policy)
    (hn : sys.native = true) (hp : p ≠ .dfa) :
    (prepareLaunch sys snap ambient? argv specCwd (some p)).toOption.map (·.wrapped)
      = some true := by
  cases p <;> simp_all [prepareLaunch] <;> exact ⟨_, rfl, rfl⟩

/-! ## `SeatbeltProfile` 写根选择 + `SpawnPreparedCore` 的 launch 冻结 env -/

/-- seatbelt 写根集合：dfa → 无 profile；confined + scope → `scope.writeRoots`；
    confined 无 scope → `SandboxWritableRoots.For`。对应 `SandboxedSubprocessRuntime`
    399-404 行 `state.Scope is {} ? BuildScoped : Build`。 -/
def profileRoots (eff : Policy) (ws : Path) (scope? : Option Scope)
    (areas : List Path) (canonOf : Path → Option Path) : Option (List Path) :=
  if eff == .dfa then none
  else some (match scope? with
    | some s => s.writeRoots
    | none => writableRootsFor eff ws areas canonOf)

/-- dfa 无 seatbelt 包装（spawn 直通）。 -/
theorem dfa_no_profile (ws scope? areas canonOf) :
    profileRoots .dfa ws scope? areas canonOf = none := rfl

/-- scoped 会话的 seatbelt 写根 = scope.writeRoots（不与默认可写根集合并/求交）。 -/
theorem scoped_profile_uses_scope_roots (ws : Path) (s : Scope) (areas canonOf) :
    profileRoots .ww ws (some s) areas canonOf = some s.writeRoots := rfl

/-- env 键查找：后者覆盖前者（`merged[key] = value` 的字典语义 ⇒ 后写赢）。 -/
def lookupEnv (env : List (String × String)) (k : String) : Option String :=
  (env.reverse.find? (fun (k2, _) => k2 == k)).map (·.2)

/-- `SpawnPreparedCore`（356-364）env 合并：`scope.Environment` 覆盖 `spec.Environment`。
    `Count = 0` 时原样返回。 -/
def mergeEnv (spec : List (String × String)) (scope? : Option Scope) : List (String × String) :=
  match scope? with
  | none => spec
  | some s =>
      if s.env.isEmpty then spec
      else spec.filter (fun (k, _) => !(s.env.any (fun (k2, _) => k2 == k))) ++ s.env

/-- env 覆盖的具体反例：scope 的 `TMPDIR` 覆盖 spec 的同名词条。 -/
example :
    lookupEnv (mergeEnv [("TMPDIR", "/caller")] (some ⟨[], [], [("TMPDIR", "/scoped")]⟩)) "TMPDIR"
      = some "/scoped" := rfl

/-- **修复后语义（F4）**：`SpawnPreparedCore` 读 `launch.EnvironmentOverrides`——
    prepare 时刻与 seatbelt 文件边界同一次快照冻结的 scope env。
    ambient 漂移在签名层面被消除：本函数没有 ambient 参数，
    prepare→spawn 之间 AsyncLocal 换会话或丢成 null 都不再影响覆写来源。 -/
def spawnEnv (launch : Launch) (spec : List (String × String)) : List (String × String) :=
  match launch.envOverrides with
  | none => spec
  | some env => mergeEnv spec (some ⟨[], [], env⟩)

/-- prepare 把快照 scope 的 env 冻结进 launch（`state.Scope?.Environment` 实参）。 -/
theorem prepareLaunch_freezes_scope_env (sys : Sys) (snap : Snap) (ambient? : Option Sid)
    (argv : List String) (specCwd : Path) (ov : Option Policy)
    (hn : sys.native = true) :
    (prepareLaunch sys snap ambient? argv specCwd ov).toOption.map (·.envOverrides)
      = some (snap.scope.map (·.env)) := by
  cases ov <;> cases snap.policy <;> simp [prepareLaunch, hn] <;> exact ⟨_, rfl, rfl⟩

/-- 修复后语义：prepare 于 scoped 会话 A 冻结的覆写，spawn 时无论 ambient 是谁都取 A
    的 `TMPDIR`——修复前此处取的是 spawn 时刻 ambient 会话的值（B 的或 null）。 -/
example :
    let launch : Launch := {
      argv := [], wrapped := true, cwd := ["w"], mode := .ww,
      enforcement := .complete, envOverrides := some [("TMPDIR", "/a")] }
    spawnEnv launch [] = [("TMPDIR", "/a")] := rfl

/-- 修复后语义：ambient 丢失成 null 时覆写仍在（冻结在 launch 上），
    spec 自有键照旧保留——修复前 spawn 重读会得到 scope=none → 覆写整体消失。 -/
example :
    let launch : Launch := {
      argv := [], wrapped := true, cwd := ["w"], mode := .ww,
      enforcement := .complete, envOverrides := some [("TMPDIR", "/a")] }
    spawnEnv launch [("X", "y")] = [("X", "y"), ("TMPDIR", "/a")] := rfl

end LongeFormal.Sandbox
