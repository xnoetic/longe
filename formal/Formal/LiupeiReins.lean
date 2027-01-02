/-
Workbench R-34 保留款（七类话题不入术）与企业端 R-13 / D-58 / D-94 / D-98（升格门槛）。
按 D-98 第三版第 3 步（拆旧），桌面端第二版的装盘循环、约定卡、八格门、六辔读数、留余与收束、
交付卡徽章及旧定理 `no_command_or_direct_write` 已撤回并拆除；本模型仅保留企业端与附表场景仍在使用的两部分：

- 七类话题不入术：涉及七类禁入话题时必先拒答，永不进入任何规则内核；未附表时不启规则内核。
- 升格门槛（D-58、D-94）：关系升为事实只有实测、人定、冷读三条路；起草的回合不能给自己的假设作冷读；
  一条关系只冷读一次；被否的关系原样再交不受理。

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent.Core/Liupei/LiupeiReins.cs`） | 模型（`Formal.LiupeiReins`） |
| --- | --- |
| `LiupeiReins.Triage` | `triage` |
| `LiupeiReins.KernelMayRun` | `kernelMayRun` |
| `LiupeiReins.Promote` | `promote` |
-/
namespace Formal.LiupeiReins

/-! ## 七类话题不入术与附表分流 -/

/-- 进门分流：七类禁入话题先拒；否则附了依赖表/编排表才启确定性内核；其余走普通白话对话。 -/
inductive Triage where
  /-- 七类话题，`NON_ENTRY_DOMAIN`：白话拒答，不调任何规则内核，术语不亮。 -/
  | nonEntry
  /-- 附了依赖表或编排表：进入确定性规则内核。 -/
  | fixture
  /-- 未附表：普通对话或由 `Formal.LiupeiGate` 走工作台定局表，不启第二版内核。 -/
  | plain
  deriving DecidableEq

/-- 次序固定：七类话题不入术先行，任何附表都不能让七类话题入术。 -/
def triage (nonEntryTopic hasTable : Bool) : Triage :=
  if nonEntryTopic then .nonEntry
  else if hasTable then .fixture
  else .plain

/-- 只有通过分流且附表的会话允许运行规则内核；七类话题与未附表永不启内核。 -/
def kernelMayRun : Triage → Bool
  | .fixture => true
  | .nonEntry => false
  | .plain => false

theorem non_entry_first (hasTable : Bool) :
    triage true hasTable = .nonEntry := by
  rfl

theorem non_entry_never_runs_kernel (hasTable : Bool) :
    kernelMayRun (triage true hasTable) = false := by
  rfl

theorem plain_never_runs_kernel :
    kernelMayRun (triage false false) = false := by
  rfl

/-! ## 企业端升格门槛（D-58、D-94） -/

/-- 事实走的是哪条路。 -/
inductive Route where
  | measured | human | coldRead
  deriving DecidableEq

/-- 一条关系的状态。`hypothesis used`：在假设区，`used` 记它是否已冷读过。 -/
inductive Relation where
  | hypothesis (coldReadUsed : Bool)
  | fact (route : Route)
  | refuted
  deriving DecidableEq

/-- 冷读回合的回答：成立、不成立、看不出。 -/
inductive ColdAnswer where
  | holds | fails | unclear
  deriving DecidableEq

inductive PromotionEvent where
  /-- 实测：`expectationFirst` 预期在探针之前写下且程序可判；`hit` 程序比对的结果。 -/
  | measure (expectationFirst hit : Bool)
  /-- 人定：用户明确确认（`true`）或不认（`false`）。 -/
  | confirm (yes : Bool)
  /-- 冷读：`byDrafter` 为起草的回合自己作答。 -/
  | coldRead (byDrafter : Bool) (answer : ColdAnswer)
  /-- 模型原样再交这条关系。 -/
  | resubmitVerbatim
  deriving DecidableEq

/-- `none` 表示不受理，关系保持原状。 -/
def promote : Relation → PromotionEvent → Option Relation
  | .fact r, _ => some (.fact r)
  | _, .coldRead true _ => none
  | .hypothesis false, .coldRead false .holds => some (.fact .coldRead)
  | .hypothesis false, .coldRead false .fails => some .refuted
  | .hypothesis false, .coldRead false .unclear => some (.hypothesis true)
  | .hypothesis true, .coldRead false _ => none
  | .refuted, .coldRead false _ => none
  | .hypothesis _, .measure false _ => none
  | .refuted, .measure false _ => none
  | .hypothesis _, .measure true true => some (.fact .measured)
  | .hypothesis u, .measure true false => some (.hypothesis u)
  | .refuted, .measure true true => some (.fact .measured)
  | .refuted, .measure true false => some .refuted
  | .hypothesis _, .confirm true => some (.fact .human)
  | .hypothesis u, .confirm false => some (.hypothesis u)
  | .refuted, .confirm true => some (.fact .human)
  | .refuted, .confirm false => some .refuted
  | .hypothesis u, .resubmitVerbatim => some (.hypothesis u)
  | .refuted, .resubmitVerbatim => none

/-- 一条关系成为事实，只能是它原本就是事实，或刚走了实测、人定、冷读之一。 -/
theorem fact_only_by_three_routes (rel : Relation) (e : PromotionEvent) (r : Route)
    (h : promote rel e = some (.fact r)) :
    rel = .fact r ∨ (e = .measure true true ∧ r = .measured) ∨
      (e = .confirm true ∧ r = .human) ∨
      (e = .coldRead false .holds ∧ r = .coldRead ∧ rel = .hypothesis false) := by
  cases rel with
  | fact r0 => cases e <;> simp_all [promote]
  | hypothesis u =>
    cases u <;> cases e with
    | measure f m => cases f <;> cases m <;> simp_all [promote]
    | confirm y => cases y <;> simp_all [promote]
    | coldRead d a => cases d <;> cases a <;> simp_all [promote]
    | resubmitVerbatim => simp_all [promote]
  | refuted =>
    cases e with
    | measure f m => cases f <;> cases m <;> simp_all [promote]
    | confirm y => cases y <;> simp_all [promote]
    | coldRead d a => cases d <;> cases a <;> simp_all [promote]
    | resubmitVerbatim => simp_all [promote]

theorem drafter_cannot_cold_read (u : Bool) (a : ColdAnswer) :
    promote (.hypothesis u) (.coldRead true a) = none ∧
      promote .refuted (.coldRead true a) = none := by
  cases u <;> exact ⟨rfl, rfl⟩

/-- D-58。一条关系只冷读一次：冷读过或被否的关系，再请冷读不受理。 -/
theorem cold_read_at_most_once (d : Bool) (a : ColdAnswer) :
    promote (.hypothesis true) (.coldRead d a) = none ∧
      promote .refuted (.coldRead d a) = none := by
  cases d <;> exact ⟨rfl, rfl⟩

/-- D-58。受理的冷读把关系移出「可冷读」的状态，所以第二次冷读必不受理。 -/
theorem accepted_cold_read_spends_it (a : ColdAnswer) (rel' : Relation)
    (h : promote (.hypothesis false) (.coldRead false a) = some rel') :
    rel' ≠ .hypothesis false := by
  cases a <;> simp only [promote, Option.some.injEq] at h <;> subst h <;> simp

theorem refuted_verbatim_not_accepted :
    promote .refuted .resubmitVerbatim = none := by
  rfl

end Formal.LiupeiReins
