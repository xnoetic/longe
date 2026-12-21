/-
# LongeFormal.Sandbox.WritableRoots —— 可写根派生与越界写判定

## 对应 C# 源 + 成员锚点
- `src/Longe.Sandbox.Local/SandboxWritableRoots.cs`
  - `For`（24-55）：`policy != WorkspaceWrite → []`；否则 `[workspaceRoot]` + 规范化去重后的
    `"/tmp"` 与 `Path.GetTempPath()`；非 `IsPathFullyQualified` 的临时区跳过。
  - #1152 起 `For(policy, ws, temp)` 委托到带额外根的完整派生（额外根为空）；本文件的
    `writableRootsFor` 即额外根为空的特例，非空额外根见 `Sandbox/AdditionalWritableRoots.lean`
    （`rootsWith_no_extras` 证两者在空额外根下逐项相同）。
  - `CanonicalizeArea`（57-71）：`CanonicalizeRoot` 抛 `SandboxException` 时回退
    `TrimEndingDirectorySeparator` 的原拼写——raw 拼写仍留在 roots 列表里。
- `src/Longe.Sandbox.Local/SandboxedFileSystem.cs`
  - `IsUnder`（167-172）：`Path.GetRelativePath` → 非 rooted、`!= ".."`、不以 `"../"` 开头。
  - `WritableAsync`（143-165）：ReadOnly → WriteDenied；重解析 key≠原 key → WriteDenied；
    WorkspaceWrite → scope.WriteRoots 否则默认根集，任一 IsUnder → 允许；其余（dfa）→ 允许。
  - `CheckReadScope`（80-95）：无 scope → 放行；否则必须 IsUnder 某个 readRoot。
- `src/Longe.Sandbox.Local/SessionSandboxState.cs`
  - `Snapshot`（36-48）：收窄域校验——声明的 `scope.WriteRoots` 必须落在
    `SandboxWritableRoots.For(WorkspaceWrite, workspace)` 授予面内（任一 IsUnder），
    越界声明 → `BadWorkspace` fail closed（finding `sandbox-scope-writeroots-replace` 修复后）。
- `src/Longe.Fs.Local/LocalFileSystem.cs` `Contains`（210-221）：同一前缀判定的另一拼写
  （`relative == "." || (...)`），本文件证两者等价。

## 建模假设
- 路径建模为段列表 `List String`（POSIX，单根；不含根符与尾分隔符）。".."/"." 是普通段名。
- `Path.GetRelativePath` 的词法语义：`norm` 先词法归一（去 "."、消 ".."，根处 clamp），
  再剥公共前缀；root 余 k 段 → 结果前缀 k 个 ".."；相等 → "."（C# 返回 "."）。
- C# 两侧输入是 canonical realpath key（`LocalRealPath.Canonicalize` 产物，不含 ".."/"."），
  模型仍让 `relComponents` 内部归一化，覆盖非 canonical 输入时 GetRelativePath 的词法行为。
- `Path.GetRelativePath` 的 `IsPathRooted(relative)` 分支只在与 root 不同卷/相对 root 时出现；
  绝对 canonical 输入下永不触发，故 `IsUnder`/`Contains` 归约为「首段 ≠ ".."」。

## 抽象掉的东西
- realpath 物理语义（symlink 展开、inode）——调用方保证输入已 canonical；
- Windows 盘符、`/` vs `\`、跨卷差异；字符串大小写（Ordinal vs macOS 大小写折叠）；
- `CanonicalizeArea` 的 raw-回退用 `canonOf : Path → Option Path` 神谕参数表达
  （失败 → 回传原拼写），不展开 realpath 失败的具体原因。
-/

import LongeFormal.Sandbox.Types

namespace LongeFormal.Sandbox

/-! ## 词法归一与相对化（`Path.GetRelativePath` 的建模） -/

/-- 词法归一一步：`"."` 丢弃、`".."` 消去末段（根处 clamp）、其他段压入。 -/
def normStep (acc : Path) (s : String) : Path :=
  if s = "." then acc else if s = ".." then acc.dropLast else acc ++ [s]

/-- 词法归一：`Path.GetRelativePath` 内部对两端做的 PathInternal 折叠。 -/
def norm (p : Path) : Path := p.foldl normStep []

/-- 「路径不含 `.`/`..` 段」= canonical realpath 输入的性质。 -/
def Clean (p : Path) : Prop := ∀ s ∈ p, s ≠ "." ∧ s ≠ ".."

theorem foldl_normStep_clean (acc p : Path) (h : Clean p) :
    p.foldl normStep acc = acc ++ p := by
  induction p generalizing acc with
  | nil => simp
  | cons x xs ih =>
    have hx := h x List.mem_cons_self
    have hxs : Clean xs := fun s hs => h s (List.mem_cons_of_mem x hs)
    simp only [List.foldl_cons]
    have fx : normStep acc x = acc ++ [x] := by
      simp [normStep, hx.1, hx.2]
    rw [fx, ih (acc ++ [x]) hxs, List.append_assoc]
    simp

/-- canonical 输入上 `norm` 是恒等（C# 里 realpath key 本来就没有 `.`/`..`）。 -/
theorem norm_of_clean {p : Path} (h : Clean p) : norm p = p := by
  simpa [norm] using foldl_normStep_clean [] p h

theorem clean_append {r s : Path} (hr : Clean r) (hs : Clean s) : Clean (r ++ s) := by
  intro x hx
  rcases List.mem_append.mp hx with h1 | h1
  · exact hr x h1
  · exact hs x h1

/-- 公共前缀长度（`GetRelativePath` 的最长公共目录段前缀）。 -/
def common : Path → Path → Nat
  | a :: as, b :: bs => if a == b then 1 + common as bs else 0
  | _, _ => 0

theorem common_self_prefix (r s : Path) : common r (r ++ s) = r.length := by
  induction r with
  | nil => simp [common]
  | cons a as ih =>
    simp only [List.cons_append, common, beq_self_eq_true, ite_true, List.length_cons]
    omega

theorem common_append_self (r s : Path) : common (r ++ s) r = r.length := by
  induction r with
  | nil => simp [common]
  | cons a as ih =>
    simp only [List.cons_append, common, beq_self_eq_true, ite_true, List.length_cons]
    omega

/-- `relComponents root target`：相对路径的段表示。相等 → `["."]`；
    root 余 k 段 → 结果前缀 k 个 `".."`，再接 target 余段。 -/
def relComponents (root target : Path) : Path :=
  let r := norm root
  let t := norm target
  let k := common r t
  let rRest := r.drop k
  let tRest := t.drop k
  if rRest.isEmpty && tRest.isEmpty then ["."]
  else List.replicate rRest.length ".." ++ tRest

/-- `SandboxedFileSystem.IsUnder`（167-172 行）：相对结果首段不是 `".."`。
    C# 三条件（非 rooted、`!= ".."`、非 `"../"` 前缀）在段表示下归约为这一条。 -/
def isUnder (root target : Path) : Bool :=
  (relComponents root target).head? != some ".."

/-- `LocalFileSystem.Contains`（210-221 行）：`relative == "."` 单独放行，其余同 `isUnder`。 -/
def contains (root target : Path) : Bool :=
  relComponents root target == ["."] || (relComponents root target).head? != some ".."

/-- 两拼写等价：`rel = ["."]` 时 `isUnder` 已经成立（`"." ≠ ".."`）。 -/
theorem contains_iff_isUnder (root target : Path) :
    contains root target = isUnder root target := by
  unfold contains isUnder
  cases hb : relComponents root target == ["."]
  · rfl
  · simp [beq_iff_eq.mp hb]

theorem drop_len_self (l : List α) : l.drop l.length = [] :=
  List.drop_eq_nil_iff.mpr (Nat.le_refl _)

/-- 前缀闭包：clean 输入下 `r ++ s`（含 `s = []` 即 root 自身）判为 under。
    对应 C#：root 自身与子路径都 writable——`rel = "."` 或无 `..` 前缀。 -/
theorem isUnder_append {r s : Path} (hr : Clean r) (hs : Clean s) :
    isUnder r (r ++ s) = true := by
  simp only [isUnder, relComponents, norm_of_clean hr,
    norm_of_clean (clean_append hr hs), common_self_prefix, drop_len_self,
    List.drop_left, List.isEmpty_nil, Bool.true_and]
  cases s with
  | nil => simp
  | cons x xs =>
      have hx : x ≠ ".." := (hs x List.mem_cons_self).2
      simp [hx]

/-- 父目录判为外部：clean `r ++ s`（s 非空）作为 root 时，`r` 逃逸到其外。 -/
theorem isUnder_parent_false {r s : Path} (hr : Clean r) (hs : Clean s) (hne : s ≠ []) :
    isUnder (r ++ s) r = false := by
  simp only [isUnder, relComponents, norm_of_clean hr,
    norm_of_clean (clean_append hr hs), common_append_self, drop_len_self,
    List.drop_left]
  cases s with
  | nil => exact absurd rfl hne
  | cons x xs =>
      simp [List.isEmpty_cons, List.replicate_succ]

/-- 兄弟前缀不会混淆：`["a","b"]` 不 under `["a","bc"]`（段级判定优于字符串前缀）。 -/
example : isUnder ["a", "bc"] ["a", "b"] = false := by decide
example : isUnder ["a", "b"] ["a", "b", "c"] = true := by decide
example : isUnder ["a", "b"] ["a", "b"] = true := by decide
/-- `".."` 段逃逸被词法归一挡下：`a/../b` ⇒ rel 到 `a/c` 以 `..` 起头。 -/
example : isUnder ["a", "c"] ["a", "..", "b"] = false := by decide
/-- root 逃逸：`r` 本身不在其某个父目录之下时按 `..` 前缀拒绝。 -/
example : isUnder ["a", "b"] ["a"] = false := by decide

/-! ## `SandboxWritableRoots.For` 的建模 -/

/-- 保序去重（C# `roots.Contains(..., StringComparer.Ordinal)` + Add 的语义）：
    累加器版——已见则跳过，未见过则压入，末尾反转，结构与 `List.eraseDups` 等价。 -/
def dedup (l : List Path) : List Path := dedup.loop l []
where
  loop : List Path → List Path → List Path
    | [], acc => acc.reverse
    | x :: xs, acc => if acc.contains x then loop xs acc else loop xs (x :: acc)

theorem nodup_reverse {l : List α} : l.reverse.Nodup ↔ l.Nodup := by
  rw [List.nodup_iff_pairwise_ne, List.pairwise_reverse]
  constructor <;> intro h
  · exact h.imp fun hne => Ne.symm hne
  · exact h.imp fun hne => Ne.symm hne

/-- 循环不变量（成员资格）：结果中的元素 = 余下输入 ∪ 累加器。 -/
theorem dedupLoop_mem_iff (acc l : List Path) (y : Path) :
    (y ∈ dedup.loop l acc) ↔ (y ∈ l ∨ y ∈ acc) := by
  induction l generalizing acc with
  | nil => simp [dedup.loop, List.mem_reverse]
  | cons x xs ih =>
      simp only [dedup.loop]
      by_cases hx : acc.contains x
      · rw [ite_eq_left hx, ih acc]
        have hxm : x ∈ acc := by
          rw [List.contains_eq_mem] at hx; exact of_decide_eq_true hx
        constructor
        · rintro (h | h)
          · exact Or.inl (List.mem_cons_of_mem _ h)
          · exact Or.inr h
        · rintro (h | h)
          · rcases List.mem_cons.mp h with rfl | h
            · exact Or.inr hxm
            · exact Or.inl h
          · exact Or.inr h
      · rw [ite_eq_right hx, ih (x :: acc)]
        simp only [List.mem_cons]
        constructor
        · rintro (h | rfl | h)
          · exact Or.inl (Or.inr h)
          · exact Or.inl (Or.inl rfl)
          · exact Or.inr h
        · rintro (h | h)
          · rcases h with rfl | h
            · exact Or.inr (Or.inl rfl)
            · exact Or.inl h
          · exact Or.inr (Or.inr h)

/-- 循环不变量（Nodup）：累加器无重复则结果无重复（`contains` 拦截重复压入）。 -/
theorem dedupLoop_nodup (acc : List Path) (hacc : acc.Nodup) :
    ∀ l : List Path, (dedup.loop l acc).Nodup := by
  intro l
  induction l generalizing acc with
  | nil =>
      simp only [dedup.loop]
      exact nodup_reverse.mpr hacc
  | cons x xs ih =>
      simp only [dedup.loop]
      by_cases hx : acc.contains x
      · rw [ite_eq_left hx]; exact ih acc hacc
      · rw [ite_eq_right hx]
        apply ih
        rw [List.nodup_cons]
        constructor
        · have h2 : acc.contains x = false := Bool.eq_false_of_ne_true hx
          have hcm := List.contains_eq_mem x acc
          rw [h2] at hcm
          exact of_decide_eq_false hcm.symm
        · exact hacc

theorem dedup_sub {l : List Path} {y : Path} (h : y ∈ dedup l) : y ∈ l :=
  (dedupLoop_mem_iff [] l y).mp h |>.resolve_right List.not_mem_nil

theorem dedup_nodup (l : List Path) : (dedup l).Nodup :=
  dedupLoop_nodup [] .nil l

/-- `CanonicalizeArea`：`canonOf` 返回 `none` = `CanonicalizeRoot` 抛 `SandboxException`，
    回退 raw 拼写（`TrimEndingDirectorySeparator`，段表示下为恒等）。 -/
def canonArea (canonOf : Path → Option Path) (a : Path) : Path :=
  (canonOf a).getD a

/-- `SandboxWritableRoots.For`（24-55）：`policy ≠ ww → []`；否则 `[ws]` 与规范化去重的临时区。
    `areas` 仅含 `IsPathFullyQualified` 的项（未限定者在调用侧被跳过）。
    C# 还要求 ws 绝对路径否则 ArgumentException——建模为 `ws ≠ []`。 -/
def writableRootsFor (p : Policy) (ws : Path) (areas : List Path)
    (canonOf : Path → Option Path) : List Path :=
  if p != .ww then []
  else dedup (ws :: areas.map (canonArea canonOf))

theorem rootsFor_ro_empty (ws areas canonOf) :
    writableRootsFor .ro ws areas canonOf = [] := rfl

theorem rootsFor_dfa_empty (ws areas canonOf) :
    writableRootsFor .dfa ws areas canonOf = [] := rfl

/-- workspace 必在 ww 根集中（dedup 保留首个出现）。 -/
theorem rootsFor_ww_has_ws (ws areas canonOf) :
    ws ∈ writableRootsFor .ww ws areas canonOf := by
  simp [writableRootsFor, dedup, dedup.loop]
  rw [dedupLoop_mem_iff]
  exact Or.inr (List.mem_singleton.mpr rfl)

theorem rootsFor_ww_nodup (ws areas canonOf) :
    (writableRootsFor .ww ws areas canonOf).Nodup := by
  simp [writableRootsFor, dedup]
  exact dedupLoop_nodup [] .nil _

/-- canonical 失败回退 raw：raw 拼写仍在根集中（fs 门按词法判定放行 raw 根下目标；
    seatbelt `subpath` 则按 canonical 拼写签发——两边语义不同，见旧仓 `formal/lean/findings/`）。 -/
example : canonArea (fun _ => none) ["tmp"] = ["tmp"] := rfl

/-! ## `SandboxedFileSystem.WritableAsync` / `CheckReadScope` 写门判定 -/

/-- `WritableAsync`（143-165）：三段判定。
    `claimed` = 调用方持有的目标 key；`resolved` = 写时刻重解析结果（伪造/TOCTOU 检查）。 -/
def writeGate (policy : Policy) (scope? : Option Scope)
    (defaultRoots : List Path) (claimed resolved : Path) : Except Err Unit :=
  if policy == .ro then .error .writeDenied
  else if resolved != claimed then .error .writeDenied
  else if policy == .ww then
    let roots := match scope? with | some s => s.writeRoots | none => defaultRoots
    if roots.any (fun r => isUnder r resolved) then .ok () else .error .writeDenied
  else .ok ()

/-- `CheckReadScope`（80-95）：无收窄域放行；否则须命中某个 readRoot。 -/
def checkRead (scope? : Option Scope) (target : Path) : Except Err Unit :=
  match scope? with
  | none => .ok ()
  | some s =>
      if s.readRoots.any (fun r => isUnder r target) then .ok ()
      else .error .readDenied

theorem writeGate_ro_denied (sc roots c r) :
    writeGate .ro sc roots c r = .error .writeDenied := rfl

theorem writeGate_dfa {c r : Path} (h : c = r) (sc roots) :
    writeGate .dfa sc roots c r = .ok () := by
  subst h; simp [writeGate]

/-- 伪造目标（重解析 key ≠ 原 key）在任何策略下都拒绝——包含 dfa 前的一致性检查。 -/
theorem writeGate_forged_denied {c r : Path} (h : c ≠ r) (sc roots p) :
    writeGate p sc roots c r = .error .writeDenied := by
  have h' : r ≠ c := Ne.symm h
  cases p <;> simp [writeGate, h']

/-- ww 下未命中任何根 → 拒绝。 -/
theorem writeGate_ww_outside (roots : List Path) (t : Path)
    (h : ∀ r ∈ roots, isUnder r t = false) :
    writeGate .ww none roots t t = .error .writeDenied := by
  unfold writeGate
  have hany : roots.any (fun r => isUnder r t) = false := by
    rw [List.any_eq_false]
    intro x hx htrue
    rw [h x hx] at htrue
    cases htrue
  simp [hany]

/-- ww 下命中某根 → 放行。 -/
theorem writeGate_ww_under (roots : List Path) (t : Path) (r : Path)
    (hin : r ∈ roots) (h : isUnder r t = true) :
    writeGate .ww none roots t t = .ok () := by
  unfold writeGate
  have hany : roots.any (fun r => isUnder r t) = true :=
    List.any_eq_true.mpr ⟨r, hin, h⟩
  simp [hany]

/-- `SessionSandboxState.Snapshot` 的收窄域校验：声明写根必须全部落在
    `writableRootsFor .ww ws areas` 授予面内——收窄域「只收窄不放宽」就此
    从约定变成机制（修复后；此前 `writeGate` 直接用 `scope.writeRoots` 替换默认根集，
    控制器可声明 workspace 之外的任意绝对根而扩权）。 -/
def checkScopeWriteRoots (scope? : Option Scope) (ws : Path)
    (areas : List Path) (canonOf : Path → Option Path) : Except Err Unit :=
  match scope? with
  | none => .ok ()
  | some s =>
      let granted := writableRootsFor .ww ws areas canonOf
      if s.writeRoots.all (fun w => granted.any (fun r => isUnder r w))
      then .ok ()
      else .error .badWorkspace

/-- 越过授予面的写根声明在校验处 fail closed（修复后的反例：旧语义下同一 scope
    会让 `writeGate` 对 workspace 外目标放行，见 finding）。 -/
example :
    checkScopeWriteRoots (some ⟨[], [["private", "x"]], []⟩) ["ws"] [["tmp"]] (fun _ => none)
      = .error .badWorkspace := rfl

/-- 落在授予面内（workspace ∪ 临时区）的声明照常通过。 -/
example :
    checkScopeWriteRoots (some ⟨[["ws"]], [["ws", "sub"]], []⟩) ["ws"] [["tmp"]] (fun _ => none)
      = .ok () := rfl

/-- 收窄域收窄：默认根下但不在 scope 内的目标被拒。 -/
example :
    writeGate .ww (some ⟨[["ws"]], [["ws", "sub"]], []⟩)
      [["ws"], ["tmp"]] ["ws", "other", "f"] ["ws", "other", "f"]
      = .error .writeDenied := rfl

theorem checkRead_unscoped_ok (t : Path) :
    checkRead none t = .ok () := rfl

theorem checkRead_scoped (s : Scope) (t : Path) :
    checkRead (some s) t = .ok () ↔
      s.readRoots.any (fun r => isUnder r t) = true := by
  simp [checkRead]

end LongeFormal.Sandbox
