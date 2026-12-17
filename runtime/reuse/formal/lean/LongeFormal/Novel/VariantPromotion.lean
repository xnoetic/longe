/-
大纲分支（变体）的选择与"事实"之间的边界（M58 N06）。

C# 锚点：
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`：`SelectVariantAsync`
  —— 只有人类可调用（`caller.RequireHuman`），先做基底快照比对（`SameSnapshot`，变化则记
  `Conflict` 而不是覆盖新设定），再用 `CommitSelectionAsync` 的 createOnly 记录选出唯一赢家，
  随后把其余 `Proposed` 变体标 `Rejected`、把上一次选中标 `Superseded`、把自己标 `Selected`；
  注释与返回值都说明"选中只成为当前计划，不把计划事件提升为已发生事实（canon 不变）"。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`：`RequireVariantAsync` /
  `ListVariantsAsync` / `CommitSelectionAsync` —— 变体以独立分支承载，状态
  `Proposed/Selected/Rejected/Superseded`，选择记录 createOnly 保证并发只有一个赢家。
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`：默认 ContextPack 只编译
  请求指定的那**一个**分支（`NovelContextRequest.Snapshot.BranchId`），未选分支不进包。

建模假设：
- 正史事实（canon）与变体分支内容分开存放：`Fact.branch = 0` 表示正史，其余表示某个变体分支的
  内容；"内容算不算事实"仍由 claim 的类别与状态决定（见 `Story` / `Context` 模块），
  本模块只建模"选择把哪条分支当当前计划"，不重述 claim 语义。
- 选择是唯一权威记录（createOnly + CAS）：同一 `requestId` 换参数冲突、并发只有一个赢家；
  模型用顺序应用表达，`Superseded` 保证任何时刻最多一条 `Selected`。
- 拒绝/被取代的变体不能进入默认 ContextPack：默认包只读正史 + 选中分支。
- 抽象掉：HTTP 路由、记录持久化格式、模型调用与 token 预算、真实快照比对细节
  （`SameSnapshot` 用"基底未变"这一前提表达）。

-/

namespace LongeFormal.Novel.Variant

/-- 变体状态（与 `OutlineVariantStatus` 对应）。 -/
inductive Status
  | proposed
  | selected
  | rejected
  | superseded
  deriving DecidableEq, Repr

/-- 一条内容事实及其来源分支（`branch = 0` 表示正史）。 -/
structure Fact where
  /-- 事实 id。 -/
  id : Nat
  /-- 来源分支：0 = 正史，其余为变体分支 id。 -/
  branch : Nat
  deriving DecidableEq, Repr

/-- 一个变体：id、状态与它自己分支里的内容事实。 -/
structure Variant where
  /-- 变体 id。 -/
  id : Nat
  /-- 当前状态。 -/
  status : Status
  /-- 该分支的内容事实（来源分支都是本变体）。 -/
  facts : List Fact
  deriving DecidableEq, Repr

/-- 世界状态：正史事实 + 变体列表 + 当前选中的计划分支。 -/
structure State where
  /-- 正史事实（只有 `branch = 0`）。 -/
  canon : List Fact
  /-- 全部分支变体。 -/
  variants : List Variant
  /-- 当前选中的计划分支。 -/
  selected : Option Nat
  deriving DecidableEq, Repr

/-- 变体事实只能来自它自己的分支；正史事实只能来自正史分支。 -/
def Consistent (s : State) : Prop :=
  (∀ f, f ∈ s.canon → f.branch = 0)
    ∧ (∀ v, v ∈ s.variants → ∀ f, f ∈ v.facts → f.branch = v.id)

/-- 单个变体在选中之后的新状态：目标 → `Selected`；上次选中/提案中 → `Superseded`；
    其余提案中 → `Rejected`；其它保持不变。 -/
def nextStatus (prev : Option Nat) (id vid : Nat) (st : Status) : Status :=
  if vid = id then Status.selected
  else if some vid = prev ∧ (st = Status.selected ∨ st = Status.proposed) then Status.superseded
  else if st = Status.proposed then Status.rejected
  else st

/-- 状态转移：`select` 只改状态与选中指针，不改任何内容。 -/
def restatus (s : State) (id : Nat) : List Variant :=
  s.variants.map fun v => { v with status := nextStatus s.selected id v.id v.status }

/-- 选中一个变体；拒绝/被取代的变体不可选（真实实现抛 `InvalidState`）。 -/
def select (s : State) (id : Nat) : Option State :=
  match s.variants.find? (fun v => v.id == id) with
  | none => none
  | some v =>
      if v.status = Status.rejected ∨ v.status = Status.superseded then none
      else some { s with variants := restatus s id, selected := some id }

/-- 朴素规则（"选中即晋级为事实"）：把选中分支的内容并进正史。 -/
def legacySelect (s : State) (id : Nat) : State :=
  match s.variants.find? (fun v => v.id == id) with
  | none => s
  | some v => { s with canon := s.canon ++ v.facts, selected := some id }

/-- 默认 ContextPack 可读的内容：正史 + 选中的那一条分支。 -/
def packFacts (s : State) : List Fact :=
  match s.selected with
  | none => s.canon
  | some id => s.canon ++ ((s.variants.filter (fun v => v.id == id)).flatMap (fun v => v.facts))

/-! ### 选择的状态转移：只动状态，不动内容 -/

/-- 被接受的选择一定就是把目标标成 `Selected`、指针指向目标的那个状态。 -/
theorem select_variants_eq_restatus (s : State) (id : Nat) (s' : State)
    (h : select s id = some s') : s'.variants = restatus s id := by
  unfold select at h
  cases hfind : s.variants.find? (fun v => v.id == id) with
  | none => simp [hfind] at h
  | some v =>
      by_cases hbad : v.status = Status.rejected ∨ v.status = Status.superseded
      · simp [hfind, hbad] at h
      · simp only [hfind, hbad, ite_false, Option.some.injEq] at h
        rw [← h]

/-- 选中之后，正史一条都不变（分支升级不是事实升级）。 -/
theorem select_keeps_canon (s : State) (id : Nat) (s' : State) (h : select s id = some s') :
    s'.canon = s.canon := by
  unfold select at h
  cases hfind : s.variants.find? (fun v => v.id == id) with
  | none => simp [hfind] at h
  | some v =>
      by_cases hbad : v.status = Status.rejected ∨ v.status = Status.superseded
      · simp [hfind, hbad] at h
      · simp only [hfind, hbad, ite_false, Option.some.injEq] at h
        rw [← h]

/-- 选中之后，当前计划就是它。 -/
theorem select_sets_plan (s : State) (id : Nat) (s' : State) (h : select s id = some s') :
    s'.selected = some id := by
  unfold select at h
  cases hfind : s.variants.find? (fun v => v.id == id) with
  | none => simp [hfind] at h
  | some v =>
      by_cases hbad : v.status = Status.rejected ∨ v.status = Status.superseded
      · simp [hfind, hbad] at h
      · simp only [hfind, hbad, ite_false, Option.some.injEq] at h
        rw [← h]

/-- 分支升级 ≠ 事实升级：选中之后，分支里那些**原本不在正史**的内容仍然不在正史。 -/
theorem select_is_not_fact_promotion (s : State) (id : Nat) (s' : State) (h : select s id = some s')
    (f : Fact) (hnot : f ∉ s.canon) : f ∉ s'.canon := by
  rw [select_keeps_canon s id s' h]
  exact hnot

/-- 选中不改任何变体的内容（只改状态）：每个变体都能在新状态里找到同 id、同内容的自己。 -/
theorem select_keeps_variant_contents (s : State) (id : Nat) (s' : State) (h : select s id = some s')
    (v : Variant) (hv : v ∈ s.variants) :
    ∃ v', v' ∈ s'.variants ∧ v'.id = v.id ∧ v'.facts = v.facts := by
  have hs : s'.variants = restatus s id := select_variants_eq_restatus s id s' h
  refine ⟨{ v with status := nextStatus s.selected id v.id v.status }, ?_, rfl, rfl⟩
  rw [hs]
  exact List.mem_map.mpr ⟨v, hv, rfl⟩

/-- 目标变体在选中后被标成 `Selected`。 -/
theorem nextStatus_target (prev : Option Nat) (id vid : Nat) (st : Status) (hid : vid = id) :
    nextStatus prev id vid st = Status.selected := by
  subst hid
  simp [nextStatus]

/-- 提案中的兄弟变体不会被标成 `Selected`：要么被取代、要么被拒绝。 -/
theorem nextStatus_sibling_not_selected (prev : Option Nat) (id vid : Nat) (st : Status)
    (hne : vid ≠ id) (hprop : st = Status.proposed) :
    nextStatus prev id vid st ≠ Status.selected := by
  unfold nextStatus
  subst hprop
  by_cases hs : some vid = prev <;> simp [hne, hs]

/-- 选中把目标变体标成 `Selected`。 -/
theorem select_marks_target (s : State) (id : Nat) (s' : State) (h : select s id = some s')
    (v : Variant) (hv : v ∈ s.variants) (hid : v.id = id) :
    ∃ v', v' ∈ s'.variants ∧ v'.id = id ∧ v'.status = Status.selected := by
  have hs : s'.variants = restatus s id := select_variants_eq_restatus s id s' h
  refine ⟨{ v with status := nextStatus s.selected id v.id v.status }, ?_, hid, ?_⟩
  · rw [hs]
    exact List.mem_map.mpr ⟨v, hv, rfl⟩
  · exact nextStatus_target s.selected id v.id v.status hid

/-- 提案中的兄弟变体不会被标成 `Selected`（并发选向只有 CAS 赢家能写这份状态）。 -/
theorem select_marks_proposed_siblings (s : State) (id : Nat) (s' : State)
    (h : select s id = some s') (w : Variant) (hw : w ∈ s.variants) (hne : w.id ≠ id)
    (hprop : w.status = Status.proposed) :
    ∃ w', w' ∈ s'.variants ∧ w'.id = w.id ∧ w'.status ≠ Status.selected := by
  have hs : s'.variants = restatus s id := select_variants_eq_restatus s id s' h
  refine ⟨{ w with status := nextStatus s.selected id w.id w.status }, ?_, rfl, ?_⟩
  · rw [hs]
    exact List.mem_map.mpr ⟨w, hw, rfl⟩
  · exact nextStatus_sibling_not_selected s.selected id w.id w.status hne hprop

/-- 拒绝/被取代的变体不可再被选中。 -/
theorem select_rejects_rejected_variant (s : State) (id : Nat) (v : Variant)
    (hv : s.variants.find? (fun x => x.id == id) = some v) (hrej : v.status = Status.rejected) :
    select s id = none := by
  unfold select
  rw [hv]
  simp [hrej]

/-! ### 分支隔离：默认包只读正史与选中分支 -/

/-- 别的分支独有的内容不会进默认包。 -/
theorem sibling_fact_not_in_pack (s : State) (id : Nat) (f : Fact)
    (hsel : s.selected = some id) (hcons : Consistent s)
    (hnotCanon : f ∉ s.canon) (hnotSel : f.branch ≠ id) :
    f ∉ packFacts s := by
  intro hmem
  simp only [packFacts, hsel, List.mem_append, List.mem_flatMap, List.mem_filter] at hmem
  rcases hmem with hc | ⟨v, hv, hfv⟩
  · exact hnotCanon hc
  · have hidEq : v.id = id := by simpa using hv.2
    have hbranch : f.branch = v.id := hcons.2 v hv.1 f hfv
    exact hnotSel (hbranch.trans hidEq)

/-- 选中分支自己的内容可以进包（隔离定理不是靠"包永远是空的"成立的）。 -/
theorem selected_fact_in_pack (s : State) (id : Nat) (f : Fact) (v : Variant)
    (hsel : s.selected = some id) (hv : v ∈ s.variants) (hid : v.id = id) (hf : f ∈ v.facts) :
    f ∈ packFacts s := by
  simp only [packFacts, hsel, List.mem_append, List.mem_flatMap, List.mem_filter]
  exact Or.inr ⟨v, ⟨hv, by simpa using hid⟩, hf⟩

/-! ### 朴素规则的反例：选中即晋级为事实 -/

/-- 反例状态：正史只有事实 1，变体 2 里有事实 9，当前没有选中任何分支。 -/
def counterExample : State :=
  { canon := [{ id := 1, branch := 0 }]
    variants := [{ id := 2, status := Status.proposed, facts := [{ id := 9, branch := 2 }] }]
    selected := none }

/-- 朴素规则下，选中的分支内容进了正史（真实实现不会这样）。 -/
theorem legacy_select_promotes_fact :
    ({ id := 9, branch := 2 } : Fact) ∈ (legacySelect counterExample 2).canon := by
  decide

/-- 真实规则下，同一次选择没有把分支内容变成正史。 -/
theorem select_does_not_promote_fact :
    (select counterExample 2).map
        (fun s => decide (({ id := 9, branch := 2 } : Fact) ∈ s.canon)) = some false := by
  decide

/-- 真实规则下，选择把当前计划指向它（分支升级只到"计划"这一层）。 -/
theorem select_promotes_plan_only :
    (select counterExample 2).map (fun s => decide (s.selected = some 2)) = some true := by
  decide

end LongeFormal.Novel.Variant
