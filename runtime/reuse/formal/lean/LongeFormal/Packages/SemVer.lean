/-
# LongeFormal.Packages.SemVer —— SemVer 与 SemVerRange 模型

## 对应 C# 源
- `src/Longe.Core.Contracts/SemVer.cs`：
  - `SemVer.TryParse`（行 22-66）：三段数值 + `-pre` + `+build`，前导零/空段/非法字符拒绝。
  - `SemVer.CompareTo`（行 83-104）+ `ComparePreRelease`（行 124-155）+ `CompareIdentifier`
    （行 157-184）：数值段逐段；无 prerelease > 有 prerelease；数值标识符 < 字母数字；
    纯数值按数值比；短前缀更小。
  - `SemVerRange.TryParse`（行 286-333）：`^`/`~` 单 token，否则空格分隔比较链
    （`>= > <= < =`，无算符 = `=`）。
  - `SemVerRange.Contains`（行 347-358）：所有 comparator 合取。
  - `CaretComparators`（行 363-398）/ `TildeComparators`（行 400-411）：caret 主版本>0 锁
    major，主=0 锁 minor+patch；tilde 锁 minor。`int.MaxValue` 分量省略上界 comparator
    （注释行 366-368）。
  - `Comparator.Matches`（行 464-489）：**只比 major/minor/patch**，忽略 prerelease/build。

## 建模假设
- 数值段建模为 `Nat`：C# 的 `int` 非负性由 `TryParseNumeric` 保证（拒绝负号与前导零），
  `int.MaxValue` 溢出分支（caret/tilde 省略上界）单独以 `openUpper` 参数建模。
- prerelease 标识符建模为 `PreId := num Nat | alnum String`；build 元数据不参与任何
  比较，不建模。
- `Comparator.Matches` 的关键语义（只比 core tuple）按 `cmpCore` 建模；
  `SemVer.CompareTo` 的完整 precedence 单独建模为 `semverCmp`，用于对照「范围匹配」
  与「SemVer 全序」的偏差。
- comparator 的 bound 是 `Core`：解析时 bound 的 prerelease 被丢弃，由
  `parseComp` / `equal_ignores_bound_prerelease` 固定。

## 抽象掉的东西
- 文本解析细节（字符集、前导零、`+`/`-` 分隔）不建模——`TryParse` 的接受集结论
  在 admission 侧另有校验。
- `int.MaxValue` 的分量省略用 `openUpper : Bool` 表达，不建模真实 32 位溢出。

## 结果
- 已声明语义固定：`concat_is_intersection`（比较链 = 交集）、`equal_ignores_prerelease`、
  `equal_ignores_bound_prerelease`、`range_ignores_candidate_prerelease`
  （`>=0.1.0` 接受 SemVer 全序中更小的 `0.1.0-rc`）、
  `upper_bound_rejects_same_core_prerelease`（`<0.2.0` 拒绝 `0.2.0-rc`，上界不 fail-open）。
- 正向补充：`caret_*` / `tilde_*` 展开的正确性（锚点命中、上界互斥、0 主版本语义）、
  `contains_mono_drop` / `contains_mem_matches`（合取链结构性引理）、
  `semverCmp` 的 precedence 样例。
-/

namespace LongeFormal.Packages

/-- prerelease 标识符：纯数值或字母数字（SemVer §9）。 -/
inductive PreId where
  | num (n : Nat)
  | alnum (s : String)
  deriving DecidableEq, Repr

/-- `x.y.z` 核心三元组。 -/
structure Core where
  major : Nat
  minor : Nat
  patch : Nat
  deriving DecidableEq, Repr

/-- 完整版本：core + 可选 prerelease。build 不参与比较，不建模。 -/
structure Ver where
  core : Core
  pre : Option (List PreId) := none
  deriving DecidableEq, Repr

/-- `Comparator.Matches` 的 tuple 比较：忽略 prerelease/build。 -/
def cmpCore (a b : Core) : Ordering :=
  match compare a.major b.major with
  | .eq => match compare a.minor b.minor with
    | .eq => compare a.patch b.patch
    | o => o
  | o => o

/-- `CompareIdentifier`：数值 < 字母数字；数值按值；字母按 ordinal。 -/
def cmpPreId (a b : PreId) : Ordering :=
  match a, b with
  | .num x, .num y => compare x y
  | .num _, .alnum _ => .lt
  | .alnum _, .num _ => .gt
  | .alnum x, .alnum y => compare x y

/-- `ComparePreRelease` 的标识符列表比较：逐位比，短前缀更小。 -/
def cmpPreList : List PreId → List PreId → Ordering
  | [], [] => .eq
  | [], _ :: _ => .lt
  | _ :: _, [] => .gt
  | x :: xs, y :: ys => match cmpPreId x y with
    | .eq => cmpPreList xs ys
    | o => o

/-- `SemVer.CompareTo` 的完整 precedence（含 prerelease，忽略 build）。 -/
def semverCmp (a b : Ver) : Ordering :=
  match cmpCore a.core b.core with
  | .eq => match a.pre, b.pre with
    | none, none => .eq
    | none, some _ => .gt      -- 无 prerelease 优先级更高
    | some _, none => .lt
    | some xs, some ys => cmpPreList xs ys
  | o => o

def semverLt (a b : Ver) : Bool := semverCmp a b == .lt

/-- 比较算符（`Operator`）。 -/
inductive Op where
  | eq | gt | ge | lt | le
  deriving DecidableEq, Repr

/-- 单个 comparator：算符 + bound（bound 的 prerelease 在解析后即丢弃）。 -/
structure Comp where
  op : Op
  bound : Core
  deriving DecidableEq, Repr

/-- `Comparator.Matches`：只比 core tuple。 -/
def Comp.matches (c : Comp) (cand : Core) : Bool :=
  match c.op, cmpCore cand c.bound with
  | .eq, .eq => true
  | .gt, .gt => true
  | .ge, .gt | .ge, .eq => true
  | .lt, .lt => true
  | .le, .lt | .le, .eq => true
  | _, _ => false

/-- 版本范围 = comparator 合取链（`SemVerRange.Contains`）。 -/
structure Range where
  comps : List Comp
  deriving Repr

def Range.contains (r : Range) (v : Core) : Bool :=
  r.comps.all (Comp.matches · v)

/-- `TryParseComparator` / caret / tilde 展开后 bound 只留 core（prerelease 丢弃）。 -/
def parseComp (op : Op) (bound : Ver) : Comp := ⟨op, bound.core⟩

/-- caret：`^a.b.c`，major>0 锁 major；major=0 且 minor>0 锁 minor；否则锁 patch。
    `openUpper` 对应 C# 的 `int.MaxValue` 省略上界分支。 -/
def caretComps (a : Core) (openUpper : Bool := false) : List Comp :=
  if a.major > 0 then
    [⟨.ge, a⟩] ++ cond openUpper [] [⟨.lt, ⟨a.major + 1, 0, 0⟩⟩]
  else if a.minor > 0 then
    [⟨.ge, a⟩] ++ cond openUpper [] [⟨.lt, ⟨0, a.minor + 1, 0⟩⟩]
  else
    [⟨.ge, a⟩] ++ cond openUpper [] [⟨.lt, ⟨0, 0, a.patch + 1⟩⟩]

/-- tilde：`~a.b.c` 锁 minor，允许 patch 抬升。 -/
def tildeComps (a : Core) (openUpper : Bool := false) : List Comp :=
  [⟨.ge, a⟩] ++ cond openUpper [] [⟨.lt, ⟨a.major, a.minor + 1, 0⟩⟩]

-- ---------------------------------------------------------------------------
-- comparator 级引理
-- ---------------------------------------------------------------------------

theorem matches_ge (b v : Core) :
    (Comp.mk .ge b).matches v = true ↔ cmpCore v b ≠ .lt := by
  simp only [Comp.matches]
  cases cmpCore v b <;> simp

theorem matches_gt (b v : Core) :
    (Comp.mk .gt b).matches v = true ↔ cmpCore v b = .gt := by
  simp only [Comp.matches]
  cases cmpCore v b <;> simp

theorem matches_lt (b v : Core) :
    (Comp.mk .lt b).matches v = true ↔ cmpCore v b = .lt := by
  simp only [Comp.matches]
  cases cmpCore v b <;> simp

theorem matches_le (b v : Core) :
    (Comp.mk .le b).matches v = true ↔ cmpCore v b ≠ .gt := by
  simp only [Comp.matches]
  cases cmpCore v b <;> simp

theorem matches_eq (b v : Core) :
    (Comp.mk .eq b).matches v = true ↔ cmpCore v b = .eq := by
  simp only [Comp.matches]
  cases cmpCore v b <;> simp

theorem cmpCore_refl (c : Core) : cmpCore c c = .eq := by
  simp [cmpCore]

theorem cmpCore_lt_of_major {a b : Core} (h : a.major < b.major) : cmpCore a b = .lt := by
  simp only [cmpCore, Nat.compare_eq_lt.mpr h]

theorem cmpCore_lt_of_minor {a b : Core} (hmaj : a.major = b.major) (h : a.minor < b.minor) :
    cmpCore a b = .lt := by
  simp only [cmpCore, Nat.compare_eq_eq.mpr hmaj, Nat.compare_eq_lt.mpr h]

theorem cmpCore_lt_of_patch {a b : Core} (hmaj : a.major = b.major) (hmin : a.minor = b.minor)
    (h : a.patch < b.patch) : cmpCore a b = .lt := by
  simp only [cmpCore, Nat.compare_eq_eq.mpr hmaj, Nat.compare_eq_eq.mpr hmin,
    Nat.compare_eq_lt.mpr h]

-- ---------------------------------------------------------------------------
-- 已声明语义（prerelease 忽略规则的边界确认）
-- ---------------------------------------------------------------------------

/-- 比较链的合取语义：拼接两段范围 = 交集。`Contains` 对所有 comparator 取 `all`。 -/
theorem concat_is_intersection (r1 r2 : Range) (v : Core) :
    (Range.mk (r1.comps ++ r2.comps)).contains v = (r1.contains v && r2.contains v) := by
  simp [Range.contains, List.all_append]

/-- 候选版本的 prerelease 完全不参与范围匹配。 -/
theorem contains_irrelevant_pre (r : Range) (v1 v2 : Ver) (h : v1.core = v2.core) :
    r.contains v1.core = r.contains v2.core := by rw [h]

/-- `=v` 命中 v 的任何 prerelease 变体（`Matches` 只比 tuple）。 -/
theorem equal_ignores_prerelease (pre : List PreId) :
    (Range.mk [⟨.eq, ⟨1, 2, 3⟩⟩]).contains (⟨⟨1, 2, 3⟩, some pre⟩ : Ver).core = true := by
  rfl

/-- `=1.2.3-alpha`（bound 带 prerelease）命中 `1.2.3`：解析后 bound 被剥成 core。 -/
theorem equal_ignores_bound_prerelease :
    parseComp .eq ⟨⟨1, 2, 3⟩, some [.alnum "alpha"]⟩ = ⟨.eq, ⟨1, 2, 3⟩⟩ ∧
    (Range.mk [parseComp .eq ⟨⟨1, 2, 3⟩, some [.alnum "alpha"]⟩]).contains ⟨1, 2, 3⟩ = true := by
  exact ⟨rfl, rfl⟩

/-- `>=0.1.0` 接受 `0.1.0-rc`——尽管 SemVer 全序里 `0.1.0-rc < 0.1.0`。
    这是「忽略 candidate prerelease」的真实后果，已确认为有意决策。 -/
theorem range_ignores_candidate_prerelease :
    semverLt ⟨⟨0, 1, 0⟩, some [.alnum "rc"]⟩ ⟨⟨0, 1, 0⟩, none⟩ = true ∧
    (Range.mk [⟨.ge, ⟨0, 1, 0⟩⟩]).contains (⟨⟨0, 1, 0⟩, some [.alnum "rc"]⟩ : Ver).core = true := by
  decide

/-- 一般形式：同 core 的 prerelease 版本在 SemVer 全序里更小，却被 `>=`/`<=`/`=` 全部命中。 -/
theorem own_prerelease_accepted_by_nonstrict (v : Ver) (hpre : v.pre.isSome = true) :
    (Comp.mk .ge v.core).matches v.core = true ∧
    (Comp.mk .le v.core).matches v.core = true ∧
    (Comp.mk .eq v.core).matches v.core = true ∧
    semverLt v ⟨v.core, none⟩ = true := by
  have hcmp : cmpCore v.core v.core = .eq := cmpCore_refl _
  refine ⟨?_, ?_, ?_, ?_⟩
  · rw [matches_ge, hcmp]; simp
  · rw [matches_le, hcmp]; simp
  · rw [matches_eq, hcmp]
  · unfold semverLt semverCmp
    rw [hcmp]
    cases hp : v.pre <;> simp_all

/-- 对偶方向：`<0.2.0` 拒绝 `0.2.0-rc`——tuple 相等不满足 `<`，上界不 fail-open。 -/
theorem upper_bound_rejects_same_core_prerelease :
    (Range.mk [⟨.lt, ⟨0, 2, 0⟩⟩]).contains (⟨⟨0, 2, 0⟩, some [.alnum "rc"]⟩ : Ver).core = false := by
  decide

/-- `<0.2.0` 接受 `0.1.9` 的 prerelease（tuple 严格小）。 -/
theorem upper_bound_accepts_lower_core_prerelease :
    (Range.mk [⟨.lt, ⟨0, 2, 0⟩⟩]).contains (⟨⟨0, 1, 9⟩, some [.alnum "rc"]⟩ : Ver).core = true := by
  decide

/-- `>v` 拒绝同 tuple 的 prerelease；`>=v`/`<=v`/`=v` 接受。 -/
theorem strict_ops_reject_same_core :
    (Range.mk [⟨.gt, ⟨1, 0, 0⟩⟩]).contains (⟨⟨1, 0, 0⟩, some [.alnum "rc"]⟩ : Ver).core = false ∧
    (Range.mk [⟨.lt, ⟨1, 0, 0⟩⟩]).contains (⟨⟨1, 0, 0⟩, some [.alnum "rc"]⟩ : Ver).core = false ∧
    (Range.mk [⟨.ge, ⟨1, 0, 0⟩⟩]).contains (⟨⟨1, 0, 0⟩, some [.alnum "rc"]⟩ : Ver).core = true ∧
    (Range.mk [⟨.le, ⟨1, 0, 0⟩⟩]).contains (⟨⟨1, 0, 0⟩, some [.alnum "rc"]⟩ : Ver).core = true := by
  decide

-- ---------------------------------------------------------------------------
-- caret / tilde 展开
-- ---------------------------------------------------------------------------

/-- caret 锚点必命中自身范围。 -/
theorem caret_contains_anchor (a : Core) (openUpper : Bool) :
    (Range.mk (caretComps a openUpper)).contains a = true := by
  unfold caretComps Range.contains
  have hself : cmpCore a a = .eq := cmpCore_refl a
  by_cases hmaj : a.major > 0
  · simp only [hmaj, ↓reduceIte]
    cases openUpper <;>
      simp [Comp.matches, hself,
        cmpCore_lt_of_major (a := a) (b := ⟨a.major + 1, 0, 0⟩) (Nat.lt_succ_self a.major)]
  · have hmajeq : a.major = 0 := Nat.eq_zero_of_not_pos hmaj
    by_cases hmin : a.minor > 0
    · simp only [hmaj, hmin, ↓reduceIte]
      cases openUpper <;>
        simp [Comp.matches, hself,
          cmpCore_lt_of_minor (a := a) (b := ⟨0, a.minor + 1, 0⟩) hmajeq
            (Nat.lt_succ_self a.minor)]
    · have hmineq : a.minor = 0 := Nat.eq_zero_of_not_pos hmin
      simp only [hmaj, hmin, ↓reduceIte]
      cases openUpper <;>
        simp [Comp.matches, hself,
          cmpCore_lt_of_patch (a := a) (b := ⟨0, 0, a.patch + 1⟩) hmajeq hmineq
            (Nat.lt_succ_self a.patch)]

/-- major>0 的 caret：`^a.b.c` = `>=a.b.c <a+1.0.0`。 -/
theorem caret_major_semantics (a : Core) (h : a.major > 0) (v : Core) :
    (Range.mk (caretComps a)).contains v = true ↔
      cmpCore v a ≠ .lt ∧ cmpCore v ⟨a.major + 1, 0, 0⟩ = .lt := by
  simp only [caretComps, Range.contains, h, ↓reduceIte, cond, List.all_append, List.all_cons, List.all_nil, Bool.and_true, Bool.and_eq_true]
  rw [matches_ge, matches_lt]

/-- major=0 且 minor>0：`^0.b.c` = `>=0.b.c <0.b+1.0`。 -/
theorem caret_zero_minor_semantics (a : Core) (hmaj : ¬a.major > 0) (hmin : a.minor > 0)
    (v : Core) :
    (Range.mk (caretComps a)).contains v = true ↔
      cmpCore v a ≠ .lt ∧ cmpCore v ⟨0, a.minor + 1, 0⟩ = .lt := by
  simp only [caretComps, Range.contains, hmaj, hmin, ↓reduceIte, cond, List.all_append, List.all_cons, List.all_nil, Bool.and_true, Bool.and_eq_true]
  rw [matches_ge, matches_lt]

/-- major=0 且 minor=0：`^0.0.c` = `>=0.0.c <0.0.c+1`（npm 同语义，近精确匹配）。 -/
theorem caret_zero_patch_semantics (a : Core) (hmaj : ¬a.major > 0) (hmin : ¬a.minor > 0)
    (v : Core) :
    (Range.mk (caretComps a)).contains v = true ↔
      cmpCore v a ≠ .lt ∧ cmpCore v ⟨0, 0, a.patch + 1⟩ = .lt := by
  simp only [caretComps, Range.contains, hmaj, hmin, ↓reduceIte, cond, List.all_append, List.all_cons, List.all_nil, Bool.and_true, Bool.and_eq_true]
  rw [matches_ge, matches_lt]

/-- tilde：`~a.b.c` = `>=a.b.c <a.b+1.0`。 -/
theorem tilde_semantics (a : Core) (v : Core) :
    (Range.mk (tildeComps a)).contains v = true ↔
      cmpCore v a ≠ .lt ∧ cmpCore v ⟨a.major, a.minor + 1, 0⟩ = .lt := by
  simp only [tildeComps, Range.contains, cond, List.all_append, List.all_cons, List.all_nil, Bool.and_true, Bool.and_eq_true]
  rw [matches_ge, matches_lt]

/-- 具体值核对：`^1.2.3` 命中 `1.9.9`，拒绝 `2.0.0` 与 `1.2.2`。 -/
theorem caret_example :
    (Range.mk (caretComps ⟨1, 2, 3⟩)).contains ⟨1, 9, 9⟩ = true ∧
    (Range.mk (caretComps ⟨1, 2, 3⟩)).contains ⟨2, 0, 0⟩ = false ∧
    (Range.mk (caretComps ⟨1, 2, 3⟩)).contains ⟨1, 2, 2⟩ = false := by
  decide

/-- 具体值核对：`~1.2.3` 命中 `1.2.9`，拒绝 `1.3.0` 与 `1.2.2`。 -/
theorem tilde_example :
    (Range.mk (tildeComps ⟨1, 2, 3⟩)).contains ⟨1, 2, 9⟩ = true ∧
    (Range.mk (tildeComps ⟨1, 2, 3⟩)).contains ⟨1, 3, 0⟩ = false ∧
    (Range.mk (tildeComps ⟨1, 2, 3⟩)).contains ⟨1, 2, 2⟩ = false := by
  decide

/-- 具体值核对：`^0.2.3` 命中 `0.2.9`，拒绝 `0.3.0`；`^0.0.3` 拒绝 `0.0.4`。 -/
theorem caret_zero_example :
    (Range.mk (caretComps ⟨0, 2, 3⟩)).contains ⟨0, 2, 9⟩ = true ∧
    (Range.mk (caretComps ⟨0, 2, 3⟩)).contains ⟨0, 3, 0⟩ = false ∧
    (Range.mk (caretComps ⟨0, 0, 3⟩)).contains ⟨0, 0, 3⟩ = true ∧
    (Range.mk (caretComps ⟨0, 0, 3⟩)).contains ⟨0, 0, 4⟩ = false := by
  decide

-- ---------------------------------------------------------------------------
-- 结构性质
-- ---------------------------------------------------------------------------

/-- 从范围里删掉一个 comparator 只会放宽（交集成子集）。 -/
theorem contains_mono_drop (pre post : List Comp) (c : Comp) (v : Core)
    (h : (Range.mk (pre ++ c :: post)).contains v = true) :
    (Range.mk (pre ++ post)).contains v = true := by
  simp only [Range.contains, List.all_append, List.all_cons, Bool.and_eq_true] at h ⊢
  exact ⟨h.1, h.2.2⟩

/-- `contains` 是合取链：命中范围的版本必命中其中任一 comparator。 -/
theorem contains_mem_matches (r : Range) (v : Core) (c : Comp)
    (hc : c ∈ r.comps) (h : r.contains v = true) :
    c.matches v = true := by
  simp only [Range.contains, List.all_eq_true] at h
  exact h c hc

/-- `semverCmp` 在 core 不等时退化为 tuple 比较。 -/
theorem semverCmp_core_dominates (a b : Ver) (h : cmpCore a.core b.core ≠ .eq) :
    semverCmp a b = cmpCore a.core b.core := by
  unfold semverCmp
  cases hcmp : cmpCore a.core b.core with
  | eq => exact absurd hcmp h
  | lt => simp
  | gt => simp

/-- SemVer precedence：同 core 时，无 prerelease > 有 prerelease。 -/
theorem release_gt_prerelease (c : Core) (pre : List PreId) :
    semverCmp ⟨c, none⟩ ⟨c, some pre⟩ = .gt := by
  simp [semverCmp, cmpCore]

/-- prerelease 内部序：数值标识符 < 字母数字标识符。 -/
theorem numeric_lt_alnum :
    semverCmp ⟨⟨1, 0, 0⟩, some [.num 1]⟩ ⟨⟨1, 0, 0⟩, some [.alnum "a"]⟩ = .lt := by
  decide

/-- prerelease 内部序：更短的前缀更小（`1.0.0-alpha < 1.0.0-alpha.1`）。 -/
theorem shorter_prefix_lt :
    semverCmp ⟨⟨1, 0, 0⟩, some [.alnum "alpha"]⟩ ⟨⟨1, 0, 0⟩, some [.alnum "alpha", .num 1]⟩ = .lt := by
  decide

end LongeFormal.Packages
