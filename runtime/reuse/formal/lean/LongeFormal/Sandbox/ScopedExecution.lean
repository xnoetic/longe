/-
# 会话有效写根与收窄域（#1176 #1186 #1187，PR #1227 复审 #33）

## 对应生产锚点
- `src/Longe.Sandbox.Local/SandboxWritableRoots.cs`：
  - `ScopedFor(SandboxPolicy, string, IReadOnlyList<string>)` —— 本次有效策略与收窄域共同决定的可写根；
  - `Intersect(IReadOnlyList<string>, IReadOnlyList<string>)` —— 按包含关系逐对取更窄一侧的可写根交集；
  - `For(SandboxPolicy, string)` —— `workspace-write` 的缺省允许面（workspace + 平台临时区），
    `read-only` / `danger-full-access` 返回空清单。
- `src/Longe.Sandbox.Local/SandboxedSubprocessRuntime.cs`：`PrepareLaunchCore`（scope 分支的
  `SeatbeltProfile.BuildScoped` 写根）。
- `src/Longe.Sandbox.Local/SandboxedFileSystem.cs`：`WritableAsync`（进程内 fs 写门，与 seatbelt 同一份清单）。
- `src/Longe.Sandbox.Local/SessionSandboxState.cs`：`Snapshot`（收窄域只能落在 workspace-write 缺省面内）。

## 建模假设与抽象
- 路径按路径段序列 `List Nat` 建模，`isUnder` 就是生产 `SandboxedFileSystem.IsUnder` 的 canonical
  词法前缀判定（根自身也算之下）。
- 一份可写根清单按 `allows`（任一多项式前缀匹配）解释为允许面；生产 `Intersect` 逐对取更窄根、
  再把结果并起来，与这里 `intersect` 的构造逐项对应（同一 `narrower` 规则）。
- `granted` 抽象 `SandboxWritableRoots.For`：只有 workspace-write 给出 workspace + 临时区，
  read-only 与 danger-full-access 都返回空清单（后者不设围栏，也就不查询允许清单）。
- 抽象掉 seatbelt 文本、真实 syscall、符号链接、路径规范化的平台差异、环境覆写与 argv 拼装；
  收窄域外的进程行为不建模。
-/

namespace LongeFormal.Sandbox.ScopedExecution

/-- canonical 绝对路径，只保留路径段（包含关系是唯一被建模的结构）。 -/
abbrev Path := List Nat

/-- 会话沙箱策略（`SandboxPolicy`：read-only < workspace-write < danger-full-access）。 -/
inductive Policy where
  | readOnly
  | workspaceWrite
  | dangerFullAccess
  deriving DecidableEq, Repr

/-- 会话自身的写面输入：workspace root 与平台临时区（`SandboxWritableRoots.For` 的 workspace 侧）。 -/
structure Session where
  /-- enforcing provider 已规范化的 workspace root。 -/
  workspace : Path
  /-- 平台临时区（`/tmp` 与每用户临时目录的规范化拼写）。 -/
  tempAreas : List Path
  deriving Repr

/-- 控制器登记的收窄域（`SessionSandboxScope`）。 -/
structure Scope where
  /-- 允许读取的 canonical 根。 -/
  readRoots : List Path
  /-- 允许写入的 canonical 根，本次只建模这一侧。 -/
  writeRoots : List Path
  deriving Repr

/-- 生产 `SandboxedFileSystem.IsUnder(root, target)`：canonical 词法前缀判定，根自身也算之下。 -/
def isUnder : Path → Path → Bool
  | [], _ => true
  | _ :: _, [] => false
  | r :: rs, p :: ps => if r = p then isUnder rs ps else false

/-- 一份可写根清单的允许面：命中任一多项式前缀即放行。 -/
def allows : List Path → Path → Bool
  | [], _ => false
  | r :: rest, p => isUnder r p || allows rest p

theorem isUnder_trans {a b c : Path}
    (hab : isUnder a b = true) (hbc : isUnder b c = true) : isUnder a c = true := by
  induction a generalizing b c with
  | nil => rfl
  | cons x xs ih =>
    cases b with
    | nil => exact absurd hab (by simp [isUnder])
    | cons y ys =>
      cases c with
      | nil => exact absurd hbc (by simp [isUnder])
      | cons z zs =>
        simp only [isUnder] at hab hbc ⊢
        split at hab
        · rename_i hxy
          split at hbc
          · rename_i hyz
            rw [show x = z from hxy.trans hyz]
            simp only [↓reduceIte]
            exact ih hab hbc
          · exact absurd hbc (by simp)
        · exact absurd hab (by simp)

theorem isUnder_self (p : Path) : isUnder p p = true := by
  induction p with
  | nil => rfl
  | cons x xs ih => simp [isUnder, ih]

theorem allows_append (xs ys : List Path) (path : Path) :
    allows (xs ++ ys) path = (allows xs path || allows ys path) := by
  induction xs with
  | nil => simp [allows]
  | cons x xs ih => simp [allows, ih, Bool.or_assoc]

/-- 生产 `SandboxWritableRoots.For`：只有 workspace-write 给出允许面。 -/
def granted (p : Policy) (s : Session) : List Path :=
  match p with
  | .readOnly => []
  | .workspaceWrite => s.workspace :: s.tempAreas
  | .dangerFullAccess => []

/-- 会话自身策略所允许的路径（完全权限不设围栏 = 一切可写）。 -/
def sessionAllows (p : Policy) (s : Session) (path : Path) : Bool :=
  match p with
  | .dangerFullAccess => true
  | _ => allows (granted p s) path

/-- 生产 `SandboxWritableRoots.Intersect` 的逐对规则：两棵树相交时取更窄的一侧。 -/
def narrower (root bound : Path) : Option Path :=
  if isUnder bound root then some root
  else if isUnder root bound then some bound
  else none

/-- 一个根与上界清单逐项求交（生产 `Intersect` 内层循环）。 -/
def narrowers (root : Path) : List Path → List Path
  | [] => []
  | b :: bs =>
    match narrower root b with
    | none => narrowers root bs
    | some r => r :: narrowers root bs

/-- 两份可写根清单的交集（生产 `SandboxWritableRoots.Intersect`）。 -/
def intersect : List Path → List Path → List Path
  | [], _ => []
  | r :: rs, bounds => narrowers r bounds ++ intersect rs bounds

/-- 收窄域在场的有效写根（生产 `SandboxWritableRoots.ScopedFor`）。 -/
def effectiveWritable (p : Policy) (s : Session) (scope : Scope) : List Path :=
  match p with
  | .readOnly => []
  | .dangerFullAccess => scope.writeRoots
  | .workspaceWrite => intersect (granted .workspaceWrite s) scope.writeRoots

/-- 修复前 `PrepareLaunchCore` 的 scope 分支：直接把 `scope.WriteRoots` 交给 `BuildScoped`。 -/
def legacySeatbeltWritable (scope : Scope) : List Path := scope.writeRoots

/-- 修复前 `SandboxedFileSystem.WritableAsync`：只读先拒，否则有 scope 就用 scope 写根。 -/
def legacyFsWritable (p : Policy) (scope : Scope) : List Path :=
  match p with
  | .readOnly => []
  | _ => scope.writeRoots

/-! ### 交集不拓宽任何一侧 -/

theorem narrower_sound {root b r : Path} (h : narrower root b = some r) :
    (r = root ∧ isUnder b root = true) ∨ (r = b ∧ isUnder root b = true) := by
  unfold narrower at h
  split at h
  · rename_i hbound
    exact Or.inl ⟨(Option.some.inj h).symm, hbound⟩
  · split at h
    · rename_i hroot
      exact Or.inr ⟨(Option.some.inj h).symm, hroot⟩
    · exact absurd h (by simp)

theorem narrowers_allows_both (root path : Path) :
    ∀ bounds, allows (narrowers root bounds) path = true →
      isUnder root path = true ∧ allows bounds path = true
  | [], h => by simp [narrowers, allows] at h
  | b :: bs, h => by
    simp only [narrowers] at h
    split at h
    · rename_i hnone
      have ih := narrowers_allows_both root path bs h
      exact ⟨ih.1, by simp [allows, ih.2]⟩
    · rename_i r hsome
      simp only [allows] at h
      rw [Bool.or_eq_true] at h
      have ih := narrowers_allows_both root path bs
      rcases narrower_sound hsome with ⟨hr, hb⟩ | ⟨hr, hb⟩
      · -- narrower 取 root：bound 在 root 之下
        subst hr
        cases h with
        | inl hpath => exact ⟨hpath, by simp [allows, isUnder_trans hb hpath]⟩
        | inr hrest =>
          obtain ⟨hroot, hbs⟩ := ih hrest
          exact ⟨hroot, by simp [allows, isUnder_trans hb hroot]⟩
      · -- narrower 取 bound：root 在 bound 之下
        subst hr
        cases h with
        | inl hpath => exact ⟨isUnder_trans hb hpath, by simp [allows, hpath]⟩
        | inr hrest =>
          obtain ⟨hroot, hbs⟩ := ih hrest
          exact ⟨hroot, by simp [allows, hbs]⟩

/-- GREEN：交集放行的路径必须同时被两侧清单放行（不是 `S ⊆ S`：两边的来源不同）。 -/
theorem intersect_never_widens (roots bounds : List Path) (path : Path)
    (h : allows (intersect roots bounds) path = true) :
    allows roots path = true ∧ allows bounds path = true := by
  induction roots with
  | nil => simp [intersect, allows] at h
  | cons r rs ih =>
    simp only [intersect] at h
    rw [allows_append, Bool.or_eq_true] at h
    cases h with
    | inl hpair =>
      obtain ⟨hr, hb⟩ := narrowers_allows_both r path bounds hpair
      exact ⟨by simp [allows, hr], hb⟩
    | inr hrest =>
      obtain ⟨hrs, hb⟩ := ih hrest
      exact ⟨by simp [allows, hrs], hb⟩

/-! ### 修复前反例 -/

/-- RED：旧 seatbelt 分支对 read-only 会话同样放行 scope 写根（策略根本没进这一分支）。 -/
theorem legacy_seatbelt_allows_scope_write_under_read_only
    (root : Path) (rest : List Path) :
    allows (legacySeatbeltWritable ⟨[root], root :: rest⟩) root = true := by
  simp [legacySeatbeltWritable, allows, isUnder_self]

/-- RED 的对照：同一场景下修复后的规则一个可写根都不给。 -/
theorem read_only_with_a_scope_grants_no_write
    (s : Session) (scope : Scope) (path : Path) :
    allows (effectiveWritable .readOnly s scope) path = false := by
  simp [effectiveWritable, allows]

/-- 旧 fs 写门本来就在只读上 fail closed；不修的是 seatbelt 侧——两侧曾经不是同一条规则。 -/
theorem legacy_fs_denies_read_only (scope : Scope) (path : Path) :
    allows (legacyFsWritable .readOnly scope) path = false := by
  simp [legacyFsWritable, allows]

/-! ### 修复后回归定理 -/

/-- GREEN（全称）：有效写根永远是收窄域写根的子集。 -/
theorem effective_writable_never_exceeds_the_scope
    (p : Policy) (s : Session) (scope : Scope) (path : Path)
    (h : allows (effectiveWritable p s scope) path = true) :
    allows scope.writeRoots path = true := by
  cases p with
  | readOnly => simp [effectiveWritable, allows] at h
  | workspaceWrite => exact (intersect_never_widens _ _ _ h).2
  | dangerFullAccess => simpa [effectiveWritable] using h

/-- GREEN（全称）：有效写根永远是会话自身策略允许面的子集（完全权限自身不设围栏）。 -/
theorem effective_writable_never_exceeds_the_session_policy
    (p : Policy) (s : Session) (scope : Scope) (path : Path)
    (h : allows (effectiveWritable p s scope) path = true) :
    sessionAllows p s path = true := by
  cases p with
  | readOnly => simp [effectiveWritable, allows] at h
  | workspaceWrite =>
    have hsurf := (intersect_never_widens _ _ _ h).1
    simpa [sessionAllows] using hsurf
  | dangerFullAccess => rfl

/-- GREEN（全称）：workspace-write 下写权限同时受两侧约束，任一侧不给就写不了。 -/
theorem workspace_write_requires_both_sides
    (s : Session) (scope : Scope) (path : Path)
    (h : allows (effectiveWritable .workspaceWrite s scope) path = true) :
    allows (granted .workspaceWrite s) path = true ∧ allows scope.writeRoots path = true :=
  intersect_never_widens _ _ _ h

/-! ### 启动目录：分支不覆盖调用方 cwd（#1176） -/

/-- `PrepareLaunchCore` 的两种启动形态：带 scope 的 `BuildScoped` 与不带 scope 的 `Build`。 -/
inductive LaunchShape where
  | scoped
  | unscoped
  deriving DecidableEq, Repr

/-- 两种形态都只替换 argv/profile，cwd 一律取调用方传入的 cwd（不回落到 scope 或进程 cwd）。 -/
def launchCwd (shape : LaunchShape) (caller : Path) : Path :=
  match shape with
  | .scoped => caller
  | .unscoped => caller

/-- GREEN：收窄域分支与缺省分支一样保留调用方 cwd。 -/
theorem launch_uses_the_callers_cwd (shape : LaunchShape) (caller processCwd : Path)
    (h : caller ≠ processCwd) : launchCwd shape caller ≠ processCwd := by
  cases shape <;> simpa [launchCwd] using h

end LongeFormal.Sandbox.ScopedExecution
