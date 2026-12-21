/-
# LongeFormal.Sandbox.AdditionalWritableRoots —— 显式额外可写根（v0.47 P21 #1152，K112）

## 对应 C# 源 + 成员锚点
- `src/Longe.Sandbox.Local/SandboxWritableRoots.cs`
  - `WorkspaceRoots`：`policy != WorkspaceWrite → []`；否则 `[workspaceRoot]` 后接逐项
    `AdditionalRoot` 校验过的额外目录，保序去重。
  - `AdditionalRoot`：`LocalRealPath.CanonicalizeExisting` 失败 / 不是目录 / 物理路径 ≠ 点名拼写
    （`Path.GetFullPath` 后逐字比较）→ `SANDBOX_INVALID_ROOT`；否则返回物理路径。
  - `For(policy, workspaceRoot, additionalRoots, userTempPath)`：`WorkspaceRoots` 之后接规范化临时区。
- `src/Longe.Sandbox.Local/SandboxedFileSystem.cs` `WritableAsync`：无收窄域时写根取
  `SandboxWritableRoots.For(policy, workspace, snapshot.AdditionalWritableRoots)`。
- `src/Longe.Sandbox.Local/SessionSandboxState.cs` `Snapshot`：额外根取自
  `ISandboxPolicyState.AdditionalWritableRoots`，workspace 取自 header cwd，二者互不推导。
- `src/Longe.Sandbox/SandboxTypes.cs` `SessionSandboxPolicyState.NormalizeAdditionalWritableRoots`
  （配置期只校验绝对与无 NUL，保序去重）。
- `src/Longe.Bundles.Core/CoreBundleCatalogs.Security.cs`：`sandbox-policy` 行把
  `config.AdditionalWritableRoots ++ BundleRuntimeOptions.AdditionalWritableRoots` 交给策略状态。
- `apps/Longe.Headless/HeadlessPolicyOptions.cs` `Preflight`：每个 `--add-dir` 必须出现在
  `ISandboxPolicyState.AdditionalWritableRoots` 中，否则 fail loud。

## 建模假设
- 路径沿用 `WritableRoots` 的段列表；`Path.GetFullPath` 的词法归一视为调用方已完成（点名路径即 clean）。
- 文件系统物理事实建模为神谕 `PhysOracle : Path → Option (Path × Bool)`：`some (q, isDir)` 是
  严格 realpath 成功的物理路径与目录性，`none` 是缺席 / 不可读 / 解析失败。符号链接表现为 `q ≠ p`。
- 写门判定复用 `WritableRoots.writeGate`（无收窄域分支）。

## 抽象掉的东西
- realpath 的具体失败原因、TOCTOU（C# 在每次派生时重新校验，模型对应「每次调用重算」）；
- 大小写折叠与 Windows 拼写；配置期绝对 / NUL 校验（类型上路径即绝对段列表）；
- Seatbelt profile 文本：它与 fs 写门消费同一 `For` 结果，parity 由 xUnit 钉住。
-/

import LongeFormal.Sandbox.WritableRoots

namespace LongeFormal.Sandbox.AdditionalRoots

open LongeFormal.Sandbox

/-- `SANDBOX_INVALID_ROOT`。 -/
inductive RootErr where
  | invalidRoot
  deriving DecidableEq, Repr

/-- 物理目录神谕：严格 realpath 的结果与目录性；`none` = 缺席或不可读。 -/
abbrev PhysOracle := Path → Option (Path × Bool)

/-- `SandboxWritableRoots.AdditionalRoot`：存在、是目录、物理路径逐字等于点名路径。 -/
def additionalRoot (o : PhysOracle) (p : Path) : Except RootErr Path :=
  match o p with
  | some (q, true) => if q = p then .ok q else .error .invalidRoot
  | _ => .error .invalidRoot

/-- 逐项校验（C# foreach 中任一项抛出即整次派生失败）。 -/
def validateAll (o : PhysOracle) : List Path → Except RootErr (List Path)
  | [] => .ok []
  | p :: ps =>
      match additionalRoot o p, validateAll o ps with
      | .ok q, .ok qs => .ok (q :: qs)
      | .error e, _ => .error e
      | .ok _, .error e => .error e

/-- `SandboxWritableRoots.For(policy, ws, extras, temp)`：额外目录排在 workspace 之后、临时区之前。 -/
def writableRootsWith (pol : Policy) (ws : Path) (extras areas : List Path)
    (canonOf : Path → Option Path) (o : PhysOracle) : Except RootErr (List Path) :=
  if pol != .ww then .ok []
  else
    match validateAll o extras with
    | .ok xs => .ok (dedup (ws :: (xs ++ areas.map (canonArea canonOf))))
    | .error e => .error e

/-! ## 单根校验 -/

theorem additionalRoot_ok {o : PhysOracle} {p q : Path}
    (h : additionalRoot o p = .ok q) : q = p := by
  unfold additionalRoot at h
  split at h
  · rename_i q' _
    by_cases hq : q' = p
    · subst hq
      simp at h
      subst h
      rfl
    · simp [hq] at h
  · cases h

theorem additionalRoot_valid {o : PhysOracle} {p : Path}
    (h : o p = some (p, true)) : additionalRoot o p = .ok p := by
  simp [additionalRoot, h]

/-- 符号链接（物理路径 ≠ 点名拼写）被拒绝，而不是跟随链接授予别处。 -/
theorem additionalRoot_symlink_rejected {o : PhysOracle} {p q : Path} {d : Bool}
    (h : o p = some (q, d)) (hne : q ≠ p) : additionalRoot o p = .error .invalidRoot := by
  cases d <;> simp [additionalRoot, h, hne]

theorem additionalRoot_missing_rejected {o : PhysOracle} {p : Path}
    (h : o p = none) : additionalRoot o p = .error .invalidRoot := by
  simp [additionalRoot, h]

theorem additionalRoot_file_rejected {o : PhysOracle} {p q : Path}
    (h : o p = some (q, false)) : additionalRoot o p = .error .invalidRoot := by
  simp [additionalRoot, h]

/-! ## 整表校验 -/

theorem validateAll_ok {o : PhysOracle} :
    ∀ {ps qs : List Path}, validateAll o ps = .ok qs → qs = ps
  | [], qs, h => by
      simp [validateAll] at h
      exact h
  | p :: ps, qs, h => by
      unfold validateAll at h
      split at h
      · rename_i q qs' h1 h2
        injection h with h3
        rw [← h3, additionalRoot_ok h1, validateAll_ok h2]
      · cases h
      · cases h

theorem validateAll_valid {o : PhysOracle} :
    ∀ {ps : List Path}, (∀ p ∈ ps, o p = some (p, true)) → validateAll o ps = .ok ps
  | [], _ => rfl
  | p :: ps, h => by
      have hp := additionalRoot_valid (h p List.mem_cons_self)
      have hps := validateAll_valid (fun x hx => h x (List.mem_cons_of_mem p hx))
      simp [validateAll, hp, hps]

/-- 任一额外根无效 ⇒ 整表失败（不存在「部分授予」）。 -/
theorem validateAll_invalid {o : PhysOracle} :
    ∀ {ps : List Path} {p : Path}, p ∈ ps → additionalRoot o p = .error .invalidRoot →
      validateAll o ps = .error .invalidRoot
  | [], _, hp, _ => by cases hp
  | x :: xs, p, hp, hbad => by
      unfold validateAll
      rcases List.mem_cons.mp hp with rfl | hxs
      · rw [hbad]
      · have ih := validateAll_invalid hxs hbad
        rw [ih]
        cases additionalRoot o x with
        | ok q => rfl
        | error e => cases e; rfl

/-! ## 派生 -/

theorem rootsWith_ro (ws extras areas canonOf o) :
    writableRootsWith .ro ws extras areas canonOf o = .ok [] := rfl

theorem rootsWith_dfa (ws extras areas canonOf o) :
    writableRootsWith .dfa ws extras areas canonOf o = .ok [] := rfl

/-- 回归：没有额外根时与既有派生 `writableRootsFor` 逐项相同。 -/
theorem rootsWith_no_extras (ws areas canonOf o) :
    writableRootsWith .ww ws [] areas canonOf o = .ok (writableRootsFor .ww ws areas canonOf) := rfl

theorem rootsWith_invalid {ws extras areas canonOf o} {p : Path}
    (hp : p ∈ extras) (hbad : additionalRoot o p = .error .invalidRoot) :
    writableRootsWith .ww ws extras areas canonOf o = .error .invalidRoot := by
  simp [writableRootsWith, validateAll_invalid hp hbad]

theorem rootsWith_valid {ws extras areas canonOf o}
    (h : ∀ p ∈ extras, o p = some (p, true)) :
    writableRootsWith .ww ws extras areas canonOf o
      = .ok (dedup (ws :: (extras ++ areas.map (canonArea canonOf)))) := by
  simp [writableRootsWith, validateAll_valid h]

/-- 成功派生的根集恰为 workspace ∪ 额外根 ∪ 规范化临时区，没有其它来源。 -/
theorem rootsWith_mem {ws extras areas canonOf o} {roots : List Path}
    (h : writableRootsWith .ww ws extras areas canonOf o = .ok roots) (r : Path) :
    r ∈ roots ↔ (r = ws ∨ r ∈ extras ∨ r ∈ areas.map (canonArea canonOf)) := by
  unfold writableRootsWith at h
  simp only [bne_self_eq_false, Bool.false_eq_true, ite_false] at h
  split at h
  · rename_i xs hxs
    have hx := validateAll_ok hxs
    subst hx
    injection h with h1
    subst h1
    simp only [dedup]
    rw [dedupLoop_mem_iff]
    simp
  · cases h

/-- fs 写门（无收窄域）：放行 ⇔ 目标位于 workspace、某个额外根或临时区之下。 -/
theorem writeGate_with_extras {ws extras areas canonOf o} {roots : List Path}
    (h : writableRootsWith .ww ws extras areas canonOf o = .ok roots) (t : Path) :
    writeGate .ww none roots t t = .ok () ↔
      ∃ r, (r = ws ∨ r ∈ extras ∨ r ∈ areas.map (canonArea canonOf)) ∧ isUnder r t = true := by
  have hg : writeGate .ww none roots t t = .ok () ↔ ∃ r, r ∈ roots ∧ isUnder r t = true := by
    simp [writeGate]
  rw [hg]
  constructor
  · rintro ⟨r, hr, hu⟩
    exact ⟨r, (rootsWith_mem h r).mp hr, hu⟩
  · rintro ⟨r, hr, hu⟩
    exact ⟨r, (rootsWith_mem h r).mpr hr, hu⟩

/-- read-only 下额外根不授予任何东西：根集为空，写门拒绝。 -/
theorem readOnly_grants_nothing (ws extras areas canonOf o) (t : Path) :
    writableRootsWith .ro ws extras areas canonOf o = .ok []
      ∧ writeGate .ro none [] t t = .error .writeDenied := ⟨rfl, rfl⟩

/-- 判定一次派生是否以 `SANDBOX_INVALID_ROOT` 失败（`Except` 无 `DecidableEq`，取可判定投影）。 -/
def rejected : Except RootErr (List Path) → Bool
  | .error .invalidRoot => true
  | .ok _ => false

/-- 反例：经符号链接到达的额外根被拒绝（物理路径 `["elsewhere"]` ≠ 点名 `["repo","link"]`）。 -/
theorem counterexample_symlinked_root_rejected :
    rejected (writableRootsWith .ww ["ws"] [["repo", "link"]] [] (fun _ => none)
      (fun p => if p = ["repo", "link"] then some (["elsewhere"], true) else none)) = true := by decide

/-- 有效额外根：其下目标可写，workspace 与额外根之外不可写。 -/
theorem valid_extra_root_granted_after_workspace :
    (writableRootsWith .ww ["ws"] [["repo", ".git"]] [] (fun _ => none)
      (fun p => some (p, true))).toOption = some [["ws"], ["repo", ".git"]] := by decide

/-! ## 与工作目录独立 -/

/-- 会话视图：header 基准 cwd（workspace 来源）与运行时有效 cwd（`working-directory/change`）。 -/
structure SessionView where
  headerCwd : Path
  effectiveCwd : Path
  deriving DecidableEq, Repr

/-- `SessionSandboxState.Snapshot` 的写根：workspace 来自 header 基准，额外根来自策略 authority。 -/
def sessionRoots (pol : Policy) (s : SessionView) (extras areas : List Path)
    (canonOf : Path → Option Path) (o : PhysOracle) : Except RootErr (List Path) :=
  writableRootsWith pol s.headerCwd extras areas canonOf o

/-- 切换工作目录既不改写 header 基准，也不扩大写根或额外授予。 -/
theorem change_directory_does_not_widen (pol s c extras areas canonOf o) :
    sessionRoots pol { s with effectiveCwd := c } extras areas canonOf o
      = sessionRoots pol s extras areas canonOf o := rfl

/-! ## headless preflight：授予必须由 sandbox-policy 行承载 -/

/-- `sandbox-policy` 行的有效额外根：行配置后接宿主授予（`NormalizeAdditionalWritableRoots` 保序去重）。 -/
def carriedRoots (config host : List Path) : List Path := dedup (config ++ host)

/-- `HeadlessPolicyOptions.Preflight` 的目录检查。 -/
def preflightRoots (requested carried : List Path) : Bool :=
  requested.all (fun r => carried.contains r)

/-- shipped 行（builtin factory 合并宿主授予）上 preflight 恒通过。 -/
theorem preflight_passes_on_carrying_row (config host : List Path) :
    preflightRoots host (carriedRoots config host) = true := by
  unfold preflightRoots carriedRoots
  rw [List.all_eq_true]
  intro r hr
  have hmem : r ∈ dedup (config ++ host) := by
    simp only [dedup]
    rw [dedupLoop_mem_iff]
    exact Or.inl (List.mem_append.mpr (Or.inr hr))
  simpa using hmem

/-- 反例：overlay 换掉行实现、拿不到宿主授予时，preflight 拒绝而不是静默少授权。 -/
theorem counterexample_replaced_row_fails_preflight :
    preflightRoots [["repo", ".git"]] [] = false := by decide

end LongeFormal.Sandbox.AdditionalRoots
