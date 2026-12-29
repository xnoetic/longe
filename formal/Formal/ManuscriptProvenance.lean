/-
Manuscript paragraph provenance evolution, split/merge monotonicity, and single-volume diff-card merging
(M15 #339 Part 1, M15-11, M15-12, M15-14, D-116, D-117, Shiye R-17, R-18).

实现到模型的映射表

| 实现（`Longe.Shiye.Worker/ManuscriptProvenance.cs` · `apps/shiye/provenance.js` · `Longe.Agent/ResourceWrite.cs`） | 模型（`Formal.ManuscriptProvenance`） | 规则 / 议题 |
| --- | --- | --- |
| `ManuscriptProvenance.Rank` / `provenanceRank` | `rank` | 拾页 R-17 / #339 靠近模型偏序（`human < model_edited < model`） |
| `ManuscriptProvenance.HasModelInvolvement` / `hasModelInvolvement` | `hasModelInvolvement` | 拾页 R-17 / #339 非人写不变量 |
| `ManuscriptProvenance.Merge` / `mergeProvenance` | `merge` | 拾页 R-17 / #339 并段取最靠近模型的一种 |
| `ManuscriptProvenance.Split` / `splitProvenance` | `split` | 拾页 R-17 / #339 拆段保持原来源不退回人写 |
| `ManuscriptProvenance.OnUserEdit` / `onUserEdit` | `onUserEdit` | 拾页 R-17 / #339 用户改模型段任一字转 `model_edited` |
| `ManuscriptProvenance.OnUserNew` / `onUserNew` | `onUserNew` | 拾页 R-17 / #339 直接输入与粘贴新段按操作记 `human` |
| `ManuscriptProvenance.OnUserPasteInto` / `onUserPasteInto` | `onUserPasteInto` | 拾页 R-17 / #339 粘贴进既有模型段不退回 `human` |
| `ManuscriptProvenance.OnModelInsert` / `onModelInsert` | `onModelInsert` | 拾页 R-17 / #339 仅接受的模型新增段记 `model` |
| `ManuscriptProvenance.OnModelEdit` / `onModelEdit` | `onModelEdit` | 拾页 R-17 / #339 人写段接受模型修改记 `model_edited`；未接受零变更 |
| `ManuscriptProvenance.Step` / `stepProvenance` | `step` | 拾页 R-17 / #339 任意单步操作单调不退回 `human` |
| `ResourceWritePolicy.MergeVolumeDiffCard` | `mergeVolumeDiffCard` | 拾页 R-18 / #339 同轮同卷多处修改合为一张差异卡 |

方向前提

* `decision`、`changed`、`nonEmpty` 与 `sameTurn`、`sameContainer`、`sameItem`、`existingPending`、
  `baseDigestMatches`、`mergedWithinSize` 均由受信宿主与拾页工作进程核对真实状态产生，
  工作进程权威计算段落来源并拒绝页面降级伪造。
* 书稿独立副本深拷贝隔离、双稿占位、打开零模型/零联网与真实差异卡交互由工作进程单测、
  宿主集成测试与真实 Chromium 浏览器回归验证。
-/
namespace Formal.ManuscriptProvenance

inductive Provenance where
  | human
  | modelEdited
  | model
  deriving DecidableEq

inductive DiffDecision where
  | pending
  | accepted
  | rejected
  | voided
  | outcomeUnknown
  deriving DecidableEq

inductive StepOp where
  | userEdit (changed : Bool)
  | userPasteInto (nonEmpty : Bool)
  | modelEdit (decision : DiffDecision) (changed : Bool)
  | splitKeepLeft
  | splitKeepRight
  | mergeWith (other : Provenance)
  deriving DecidableEq

inductive MergeCardVerdict where
  | mergeIntoExistingCard
  | createNewCard
  | denySizeLimit
  deriving DecidableEq

/-- Total order closeness to model: `human (0) < model_edited (1) < model (2)`. -/
def rank : Provenance → Nat
  | .human => 0
  | .modelEdited => 1
  | .model => 2

/-- True iff the paragraph was written by or modified with model participation (never allowed to revert to `human`). -/
def hasModelInvolvement (p : Provenance) : Bool :=
  p != .human

/-- #339 R-17. Merging two paragraphs takes whichever provenance is closest to `model`. -/
def merge (a b : Provenance) : Provenance :=
  match a, b with
  | .model, _ => .model
  | _, .model => .model
  | .modelEdited, _ => .modelEdited
  | _, .modelEdited => .modelEdited
  | .human, .human => .human

/-- #339 R-17. Splitting a paragraph preserves its provenance on both resulting paragraphs. -/
def split (p : Provenance) : Provenance × Provenance :=
  (p, p)

/-- #339 R-17. User editing any character of a `model` paragraph transitions it to `model_edited`.
`model_edited` stays `model_edited`; `human` stays `human`; no-op edits preserve provenance. -/
def onUserEdit (p : Provenance) (changed : Bool) : Provenance :=
  if !changed then p
  else match p with
    | .human => .human
    | .model => .modelEdited
    | .modelEdited => .modelEdited

/-- #339 R-17. Creating a brand-new paragraph by direct typing or paste is recorded as `human` ("按操作记"). -/
def onUserNew (_isPaste : Bool) : Provenance :=
  .human

/-- #339 R-17. Pasting into an existing paragraph acts as a user edit and never downgrades non-human provenance. -/
def onUserPasteInto (p : Provenance) (nonEmpty : Bool) : Provenance :=
  onUserEdit p nonEmpty

/-- #339 R-17. Model inserting a new paragraph enters the manuscript as `model` ONLY when the diff card is accepted. -/
def onModelInsert (decision : DiffDecision) : Option Provenance :=
  if decision == .accepted then some .model else none

/-- #339 R-17. Model modifying an existing paragraph updates text and provenance ONLY when the diff card is accepted
and text changed. Accepted model edit on `human` becomes `model_edited`; unaccepted diffs change neither text nor provenance. -/
def onModelEdit (p : Provenance) (decision : DiffDecision) (changed : Bool) : Provenance × Bool :=
  if decision != .accepted || !changed then (p, false)
  else match p with
    | .human => (.modelEdited, true)
    | .model => (.model, true)
    | .modelEdited => (.modelEdited, true)

/-- Single lifecycle transition on one tracked paragraph lineage. -/
def step (p : Provenance) (op : StepOp) : Provenance :=
  match op with
  | .userEdit changed => onUserEdit p changed
  | .userPasteInto nonEmpty => onUserPasteInto p nonEmpty
  | .modelEdit decision changed => (onModelEdit p decision changed).1
  | .splitKeepLeft => (split p).1
  | .splitKeepRight => (split p).2
  | .mergeWith other => merge p other

/-- Arbitrary finite trace of operations on a paragraph lineage. -/
def applyOps (p : Provenance) : List StepOp → Provenance
  | [] => p
  | op :: rest => applyOps (step p op) rest

/-- #339 R-18. Same-turn edits targeting the same container/volume with an existing pending diff card on the same
base digest merge into that single diff card rather than creating multiple cards, subject to the 64 KiB cap. -/
def mergeVolumeDiffCard
    (sameTurn sameContainer sameItem existingPending baseDigestMatches mergedWithinSize : Bool) : MergeCardVerdict :=
  if !mergedWithinSize then .denySizeLimit
  else if sameTurn && sameContainer && sameItem && existingPending && baseDigestMatches then .mergeIntoExistingCard
  else .createNewCard

-- ---- Theorems ----

theorem merge_comm (a b : Provenance) :
    merge a b = merge b a := by
  cases a <;> cases b <;> rfl

theorem merge_assoc (a b c : Provenance) :
    merge (merge a b) c = merge a (merge b c) := by
  cases a <;> cases b <;> cases c <;> rfl

theorem merge_idem (a : Provenance) :
    merge a a = a := by
  cases a <;> rfl

theorem merge_rank (a b : Provenance) :
    rank (merge a b) = max (rank a) (rank b) := by
  cases a <;> cases b <;> decide

theorem merge_preserves_model_involvement_left (a b : Provenance)
    (h : hasModelInvolvement a = true) :
    hasModelInvolvement (merge a b) = true := by
  cases a <;> cases b <;> simp [hasModelInvolvement, merge] at h ⊢

theorem merge_preserves_model_involvement_right (a b : Provenance)
    (h : hasModelInvolvement b = true) :
    hasModelInvolvement (merge a b) = true := by
  cases a <;> cases b <;> simp [hasModelInvolvement, merge] at h ⊢

theorem merge_human_iff (a b : Provenance) :
    merge a b = .human ↔ a = .human ∧ b = .human := by
  cases a <;> cases b <;> simp [merge]

theorem split_preserves_provenance (p : Provenance) :
    split p = (p, p) := by
  rfl

theorem split_never_returns_human (p : Provenance) (h : p ≠ .human) :
    (split p).1 ≠ .human ∧ (split p).2 ≠ .human := by
  cases p <;> simp [split] at h ⊢

theorem split_then_merge_roundtrip (p : Provenance) :
    merge (split p).1 (split p).2 = p := by
  cases p <;> rfl

theorem userEdit_model_becomes_modelEdited :
    onUserEdit .model true = .modelEdited := by
  rfl

theorem userEdit_never_returns_human (p : Provenance) (changed : Bool) (h : p ≠ .human) :
    onUserEdit p changed ≠ .human := by
  cases p <;> cases changed <;> simp [onUserEdit] at h ⊢

theorem userPasteInto_never_returns_human (p : Provenance) (nonEmpty : Bool) (h : p ≠ .human) :
    onUserPasteInto p nonEmpty ≠ .human := by
  exact userEdit_never_returns_human p nonEmpty h

theorem userNew_always_human (isPaste : Bool) :
    onUserNew isPaste = .human := by
  rfl

theorem accepted_modelInsert_is_model :
    onModelInsert .accepted = some .model := by
  rfl

theorem unaccepted_modelInsert_none (d : DiffDecision) (h : d ≠ .accepted) :
    onModelInsert d = none := by
  cases d <;> simp [onModelInsert] at h ⊢

theorem accepted_modelEdit_human_becomes_modelEdited :
    onModelEdit .human .accepted true = (.modelEdited, true) := by
  rfl

theorem accepted_modelEdit_never_returns_human (p : Provenance) :
    (onModelEdit p .accepted true).1 ≠ .human := by
  cases p <;> decide

theorem unaccepted_modelEdit_no_change (p : Provenance) (d : DiffDecision) (changed : Bool)
    (h : d ≠ .accepted) :
    onModelEdit p d changed = (p, false) := by
  cases p <;> cases d <;> cases changed <;> simp [onModelEdit] at h ⊢

theorem step_monotonic_no_return_to_human (p : Provenance) (op : StepOp)
    (h : hasModelInvolvement p = true) :
    hasModelInvolvement (step p op) = true := by
  cases op with
  | userEdit changed =>
      cases p <;> cases changed <;> simp [hasModelInvolvement, step, onUserEdit] at h ⊢
  | userPasteInto nonEmpty =>
      cases p <;> cases nonEmpty <;> simp [hasModelInvolvement, step, onUserPasteInto, onUserEdit] at h ⊢
  | modelEdit d changed =>
      cases p <;> cases d <;> cases changed <;> simp [hasModelInvolvement, step, onModelEdit] at h ⊢
  | splitKeepLeft =>
      simpa [step, split] using h
  | splitKeepRight =>
      simpa [step, split] using h
  | mergeWith other =>
      exact merge_preserves_model_involvement_left p other h

theorem trace_monotonic_no_return_to_human (p : Provenance) (ops : List StepOp)
    (h : hasModelInvolvement p = true) :
    hasModelInvolvement (applyOps p ops) = true := by
  induction ops generalizing p with
  | nil => exact h
  | cons op rest ih =>
      exact ih (step p op) (step_monotonic_no_return_to_human p op h)

theorem acceptance_scenario_insert_edit_split :
    ∃ p0, onModelInsert .accepted = some p0 ∧
      let p1 := onUserEdit p0 true
      let parts := split p1
      p0 = .model ∧ p1 = .modelEdited ∧ parts.1 ≠ .human ∧ parts.2 ≠ .human := by
  refine ⟨.model, rfl, rfl, rfl, ?_, ?_⟩ <;> decide

theorem same_volume_in_turn_merges_into_single_card :
    mergeVolumeDiffCard true true true true true true = .mergeIntoExistingCard := by
  rfl

theorem over_size_merge_denied (st sc si ep bd : Bool) :
    mergeVolumeDiffCard st sc si ep bd false = .denySizeLimit := by
  simp [mergeVolumeDiffCard]

theorem different_turn_or_volume_creates_new_card (st sc si ep bd : Bool)
    (h : st = false ∨ sc = false ∨ si = false ∨ ep = false ∨ bd = false) :
    mergeVolumeDiffCard st sc si ep bd true = .createNewCard := by
  cases st <;> cases sc <;> cases si <;> cases ep <;> cases bd <;>
    simp [mergeVolumeDiffCard] at h ⊢

end Formal.ManuscriptProvenance
