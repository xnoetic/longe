/-
Workbench R-34、R-36 第 6 款、R-40、R-41、R-42 第 2 款、R-43 · D-46、D-47、D-58。
六辔 Agent 第 1 批甲（只读办事）的决策模型，照语义包写：

- R-34 第 1 款：第零关分流。七类不入术先行，附封存编排表走夹具直跑，判据已定走普通核对，其余进装盘。
  不入术与普通核对永不进入任何规则内核；装盘只在名契锁定后让内核入场（R-41 第 1 款）。
- R-34 第 2 款、R-40 门：每个工具按后果归且只归八格之一，没有归格的不提供；命令与直写归「收不回」，
  任何读数下都不提供；名契之外的提案归「不做」，恒闭。
- R-40 读数：六条缰绳各由局面算出收或放。门对缰绳的要求只有「某几条放着」，所以收紧只会关门。
- R-41 第 1 款：约定卡确认后名契才锁；模型无权在锁定后改名契；验过与批准绑定当时那一版名契与检验题。
- R-41 第 2 款与 D-58：关系升为事实只有实测、人定、冷读三条路；起草的回合不能给自己的假设作冷读；
  一条关系只冷读一次；被否的关系原样再交不受理。
- R-34 第 3 款：快照只追加不倒填；模型的说法、无权威来源的条目进不了事实区。
- R-42 第 2 款：名契锁定时留出两次验收的额度，探查只用留出之外的份额，用完即收束，收束不会自己解除。
- R-43：交付卡徽章由账面按固定次序取第一条命中的，模型写的「结果」「下一步」改不了它。
- R-36 第 6 款：察传——同源转述合并计一处，无原件的条目只记待核；察今——截面摘要变了即撤回。

预检四项、不重送与切到计划模式时的撤回随第 1 批乙另建模型。

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent.Core/Liupei/LiupeiReins.cs`） | 模型（`Formal.LiupeiReins`） |
| --- | --- |
| `LiupeiReins.Triage` | `triage` |
| `LiupeiReins.KernelMayRun` | `kernelMayRun` |
| `LiupeiReins.CellOf` | `cellOf` |
| `LiupeiReins.CellOpen` | `cellOpen` |
| `LiupeiReins.Offered` | `offered` |
| `LiupeiReins.Read` | `readReins` |
| `LiupeiReins.CovenantStep` | `covenantStep` |
| `LiupeiReins.PassStillValid` | `passStillValid` |
| `LiupeiReins.Promote` | `promote` |
| `LiupeiReins.EntersFactZone` | `entersFactZone` |
| `LiupeiReins.Reserve` | `reserve` |
| `LiupeiReins.ProbeAllowed` | `probeAllowed` |
| `LiupeiReins.Badge` | `badge` |
| `LiupeiReins.IndependentSources` | `independentSources` |
| `LiupeiReins.StillCurrent` | `stillCurrent` |
-/
namespace Formal.LiupeiReins

/-! ## R-34 第 1 款：第零关分流 -/

/-- R-34 第 1 款。一条消息进门时走哪一路。 -/
inductive Triage where
  /-- 七类话题，`NON_ENTRY_DOMAIN`：白话拒答，不调任何规则内核，术语不亮。 -/
  | nonEntry
  /-- 消息或附件已带封存编排表：按确定性夹具直跑。 -/
  | fixture
  /-- `ORDINARY_DECIDED`：现成判据已唯一决定结果，按普通核对作答，没有名契。 -/
  | ordinary
  /-- 进入多轮装盘。 -/
  | loading
  deriving DecidableEq

/-- R-34 第 1 款。次序固定：不入术先行，任何东西都不能让七类话题入术。 -/
def triage (nonEntryTopic sealedTable decided : Bool) : Triage :=
  if nonEntryTopic then .nonEntry
  else if sealedTable then .fixture
  else if decided then .ordinary
  else .loading

/-- R-34、R-41 第 1 款。这一步能不能运行规则内核：夹具直跑可以；装盘要等名契锁定；
不入术与普通核对永不。 -/
def kernelMayRun (t : Triage) (covenantLocked : Bool) : Bool :=
  match t with
  | .fixture => true
  | .loading => covenantLocked
  | .ordinary => false
  | .nonEntry => false

theorem non_entry_first (sealedTable decided : Bool) :
    triage true sealedTable decided = .nonEntry := by
  rfl

theorem non_entry_never_runs_kernel (sealedTable decided locked : Bool) :
    kernelMayRun (triage true sealedTable decided) locked = false := by
  rfl

theorem ordinary_never_runs_kernel (locked : Bool) :
    kernelMayRun .ordinary locked = false := by
  rfl

theorem loading_kernel_waits_for_lock :
    kernelMayRun .loading false = false := by
  rfl

/-! ## R-34 第 2 款、R-40：工具归格与门 -/

/-- 六辔 Agent 可能出现的工具。`unclassified` 代表任何还没有归格的新工具。 -/
inductive Tool where
  | findFiles | searchText | readFile | readMaterial | runHarness
  | stageSnapshot | updateTodos | askUser
  | proposeEdit
  | runCommand | writeFile | editFile
  | unclassified
  deriving DecidableEq

/-- R-40 的八格：看、等、报、问、试、落、收不回、不做。 -/
inductive Cell where
  | look | wait | report | ask | trial | land | irreversible | forbidden
  deriving DecidableEq

/-- R-40。每个工具按后果归且只归一格。同一个提案工具，目标是名契锁定的那一份走「试」，
在名契之外归「不做」。没有归格的工具没有格。 -/
def cellOf (t : Tool) (targetInCovenant : Bool) : Option Cell :=
  match t with
  | .findFiles | .searchText | .readFile | .readMaterial | .runHarness => some .look
  | .stageSnapshot | .updateTodos => some .report
  | .askUser => some .ask
  | .proposeEdit => some (if targetInCovenant then .trial else .forbidden)
  | .runCommand | .writeFile | .editFile => some .irreversible
  | .unclassified => none

/-- R-40。六条缰绳的读数，`true` 为放，`false` 为收。 -/
structure Reins where
  time : Bool
  position : Bool
  human : Bool
  momentum : Bool
  change : Bool
  verify : Bool
  deriving DecidableEq

/-- R-40 门何时开。门对缰绳的要求只能是「某几条放着」。
`lookReady`：来源在、授权在，且记入查证上限的探查还有留出之外的份额（R-42）。
`budgetOk`：剩下的额度够验一次。 -/
def cellOpen (c : Cell) (r : Reins) (lookReady budgetOk : Bool) : Bool :=
  match c with
  | .look => lookReady
  | .wait => true
  | .report => true
  | .ask => true
  | .trial => r.time && r.position && r.human && r.momentum && r.change && budgetOk
  | .land => r.time && r.position && r.human && r.momentum && r.change && r.verify
  | .irreversible => false
  | .forbidden => false

/-- R-40。工具在这一着出现，当且仅当它归了格且那一格开着。 -/
def offered (t : Tool) (targetInCovenant : Bool) (r : Reins) (lookReady budgetOk : Bool) : Bool :=
  match cellOf t targetInCovenant with
  | none => false
  | some c => cellOpen c r lookReady budgetOk

theorem no_command_or_direct_write (tic : Bool) (r : Reins) (lookReady budgetOk : Bool) :
    offered .runCommand tic r lookReady budgetOk = false ∧
    offered .writeFile tic r lookReady budgetOk = false ∧
    offered .editFile tic r lookReady budgetOk = false := by
  exact ⟨rfl, rfl, rfl⟩

theorem unclassified_never_offered (tic : Bool) (r : Reins) (lookReady budgetOk : Bool) :
    offered .unclassified tic r lookReady budgetOk = false := by
  rfl

theorem forbidden_never_open (r : Reins) (lookReady budgetOk : Bool) :
    cellOpen .forbidden r lookReady budgetOk = false := by
  rfl

theorem proposal_outside_covenant_never_offered (r : Reins) (lookReady budgetOk : Bool) :
    offered .proposeEdit false r lookReady budgetOk = false := by
  rfl

/-- `r` 至少与 `s` 一样放：`s` 放着的每一条，`r` 也放着。 -/
def Reins.covers (r s : Reins) : Prop :=
  (s.time = true → r.time = true) ∧ (s.position = true → r.position = true) ∧
  (s.human = true → r.human = true) ∧ (s.momentum = true → r.momentum = true) ∧
  (s.change = true → r.change = true) ∧ (s.verify = true → r.verify = true)

/-- R-40。缰绳收紧只会关门：在更紧的读数下开着的门，在更松的读数下也开着。 -/
theorem contracting_never_opens (c : Cell) (r s : Reins) (lookReady budgetOk : Bool)
    (h : r.covers s) (hs : cellOpen c s lookReady budgetOk = true) :
    cellOpen c r lookReady budgetOk = true := by
  obtain ⟨ht, hp, hh, hm, hc, hv⟩ := h
  cases c <;> simp_all [cellOpen]

theorem land_needs_all_six (r : Reins) (lookReady budgetOk : Bool)
    (h : cellOpen .land r lookReady budgetOk = true) :
    r.time = true ∧ r.position = true ∧ r.human = true ∧ r.momentum = true ∧
    r.change = true ∧ r.verify = true := by
  simp_all [cellOpen]

theorem trial_needs_five_and_budget (r : Reins) (lookReady budgetOk : Bool)
    (h : cellOpen .trial r lookReady budgetOk = true) :
    r.time = true ∧ r.position = true ∧ r.human = true ∧ r.momentum = true ∧
    r.change = true ∧ budgetOk = true := by
  simp_all [cellOpen]

/-! ## R-40：读数 -/

/-- R-40 读数表用到的局面。全部来自最新快照、名契与宿主此刻的状态，关模型可算。 -/
structure CaseState where
  /-- 察今：所凭材料或目标的截面变了，还没重核。 -/
  crossSectionStale : Bool
  covenantLocked : Bool
  /-- 手里有在现行名契之下验过的候选。 -/
  verifiedCandidate : Bool
  /-- 剩下的额度够验一次（R-42）。 -/
  budgetForOneVerification : Bool
  planMode : Bool
  /-- 名契锁定了可改的那一份。 -/
  writableTargetLocked : Bool
  /-- 宿主已签发退路凭据。 -/
  rollbackIssued : Bool
  /-- 约定卡交给用户了，还没有确认。 -/
  cardPending : Bool
  questionPending : Bool
  /-- 验过的候选还没有得到批准。 -/
  awaitingApproval : Bool
  kernelAbstained : Bool
  legislationHold : Bool
  explanationsUnseparated : Bool
  unknownOutcome : Bool
  /-- 换过一次框之后又走到头。 -/
  reframeExhausted : Bool
  deriving DecidableEq

/-- R-40 读数表。每条缰绳在列出的任一情形成立时收着，否则放着。
名契锁定之前没有查证上限，时辔的第二个条件不适用。 -/
def readReins (s : CaseState) : Reins :=
  { time := !(s.crossSectionStale ||
        (s.covenantLocked && !s.verifiedCandidate && !s.budgetForOneVerification))
    position := !(s.planMode || !s.writableTargetLocked || !s.rollbackIssued)
    human := !(s.cardPending || s.questionPending || s.awaitingApproval)
    momentum := !(!s.covenantLocked || s.kernelAbstained || s.legislationHold ||
        s.explanationsUnseparated)
    change := !(s.unknownOutcome || s.reframeExhausted)
    verify := s.verifiedCandidate }

theorem unknown_outcome_closes_trial_and_land (s : CaseState) (lookReady budgetOk : Bool)
    (h : s.unknownOutcome = true) :
    cellOpen .trial (readReins s) lookReady budgetOk = false ∧
    cellOpen .land (readReins s) lookReady budgetOk = false := by
  simp [cellOpen, readReins, h]

theorem unlocked_closes_trial_and_land (s : CaseState) (lookReady budgetOk : Bool)
    (h : s.covenantLocked = false) :
    cellOpen .trial (readReins s) lookReady budgetOk = false ∧
    cellOpen .land (readReins s) lookReady budgetOk = false := by
  simp [cellOpen, readReins, h]

theorem no_rollback_credential_closes_trial_and_land (s : CaseState) (lookReady budgetOk : Bool)
    (h : s.rollbackIssued = false) :
    cellOpen .trial (readReins s) lookReady budgetOk = false ∧
    cellOpen .land (readReins s) lookReady budgetOk = false := by
  simp [cellOpen, readReins, h]

theorem pending_question_or_approval_closes_trial (s : CaseState) (lookReady budgetOk : Bool)
    (h : s.questionPending = true ∨ s.awaitingApproval = true) :
    cellOpen .trial (readReins s) lookReady budgetOk = false := by
  rcases h with h | h <;> simp [cellOpen, readReins, h]

theorem stale_cross_section_closes_trial_and_land (s : CaseState) (lookReady budgetOk : Bool)
    (h : s.crossSectionStale = true) :
    cellOpen .trial (readReins s) lookReady budgetOk = false ∧
    cellOpen .land (readReins s) lookReady budgetOk = false := by
  simp [cellOpen, readReins, h]

/-- R-40。落盘的门开时，手里的候选在现行名契之下验过，并且已不在等批准，即已获用户批准。 -/
theorem land_means_verified_and_approved (s : CaseState) (lookReady budgetOk : Bool)
    (h : cellOpen .land (readReins s) lookReady budgetOk = true) :
    s.verifiedCandidate = true ∧ s.awaitingApproval = false ∧ s.covenantLocked = true := by
  simp_all [cellOpen, readReins]

/-! ## R-41 第 1 款：约定卡与名契 -/

/-- 名契的状态：没有、约定卡待确认、被附意见退回、已锁定。 -/
inductive Covenant where
  | none | drafted | returned | locked
  deriving DecidableEq

inductive CovenantEvent where
  /-- 执行者交来（或重交）约定卡草案。 -/
  | stageDraft
  /-- 用户在受信界面接受约定卡。 -/
  | accept
  /-- 用户附意见退回。 -/
  | returnWithComments
  /-- 锁定之后用户改名契，等于重新立问。 -/
  | userAmend
  deriving DecidableEq

/-- R-41 第 1 款。`none` 表示不受理。锁定之后执行者无权改名契，只有用户改名契才回到草案。 -/
def covenantStep : Covenant → CovenantEvent → Option Covenant
  | .none, .stageDraft => some .drafted
  | .drafted, .stageDraft => some .drafted
  | .returned, .stageDraft => some .drafted
  | .drafted, .accept => some .locked
  | .drafted, .returnWithComments => some .returned
  | .locked, .userAmend => some .none
  | _, _ => none

theorem only_acceptance_locks (c : Covenant) (e : CovenantEvent)
    (h : covenantStep c e = some .locked) : c = .drafted ∧ e = .accept := by
  cases c <;> cases e <;> simp_all [covenantStep]

theorem executor_cannot_relock_or_amend (e : CovenantEvent) (h : e ≠ .userAmend) :
    covenantStep .locked e = none := by
  cases e <;> simp_all [covenantStep]

/-- 验过与批准绑定的那一版：名契版本与检验题版本。 -/
structure Binding where
  covenantVersion : Nat
  testSetVersion : Nat
  deriving DecidableEq

/-- R-41 第 1 款。先前的通过只在名契与检验题都还是那一版时才算。 -/
def passStillValid (passed current : Binding) : Bool :=
  passed.covenantVersion == current.covenantVersion &&
    passed.testSetVersion == current.testSetVersion

theorem relock_voids_pass (b : Binding) :
    passStillValid b { b with covenantVersion := b.covenantVersion + 1 } = false := by
  simp [passStillValid]

theorem appended_test_voids_pass (b : Binding) :
    passStillValid b { b with testSetVersion := b.testSetVersion + 1 } = false := by
  simp [passStillValid]

/-! ## R-41 第 2 款与 D-58：升格门槛 -/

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
  /-- 人定：用户在约定卡或提问里确认（`true`）或不认（`false`）。 -/
  | confirm (yes : Bool)
  /-- 冷读：`byDrafter` 为起草的回合自己作答。 -/
  | coldRead (byDrafter : Bool) (answer : ColdAnswer)
  /-- 模型原样再交这条关系。 -/
  | resubmitVerbatim
  deriving DecidableEq

/-- R-41 第 2 款。`none` 表示不受理，关系保持原状。 -/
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

/-- R-41 第 2 款。一条关系成为事实，只能是它原本就是事实，或刚走了实测、人定、冷读之一。 -/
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

/-- R-34 第 3 款、R-41 第 2 款。条目的来路。 -/
inductive EntryKind where
  /-- 原文摘录：带位置与摘要，只证明原文如此。 -/
  | quote
  /-- 宿主持久化回执。 -/
  | receipt
  /-- 用户在提问里明确确认的业务事实或取舍。 -/
  | userAnswer
  /-- 模型读出的关系，走 `promote`。 -/
  | relation
  /-- 模型自己的说法。 -/
  | modelClaim
  deriving DecidableEq

/-- R-34 第 3 款。哪类条目可由受信层直接追加进事实区：要有权威来源。关系另走升格门槛。 -/
def entersFactZone (k : EntryKind) (authoritative : Bool) : Bool :=
  match k with
  | .quote => authoritative
  | .receipt => authoritative
  | .userAnswer => authoritative
  | .relation => false
  | .modelClaim => false

theorem model_claim_never_fact (a : Bool) : entersFactZone .modelClaim a = false := by
  rfl

theorem no_authority_no_fact (k : EntryKind) : entersFactZone k false = false := by
  cases k <;> rfl

/-- R-34 第 3 款。快照只追加：新一版保留旧版的全部条目，版本只增不减。 -/
def appendSnapshot {α : Type} (snapshot added : List α) : List α := snapshot ++ added

theorem snapshot_keeps_old {α : Type} (snapshot added : List α) :
    snapshot <+: appendSnapshot snapshot added := by
  exact List.prefix_append snapshot added

theorem snapshot_never_shrinks {α : Type} (snapshot added : List α) :
    snapshot.length ≤ (appendSnapshot snapshot added).length := by
  simp [appendSnapshot]

/-! ## R-42 第 2 款：留余与收束 -/

/-- 名契锁定时从查证上限里留出两次验收的额度；上限不足两次的，全部留给验收。 -/
def reserve (cap : Nat) : Nat := min 2 cap

/-- 探针与内核查证只用留出之外的份额。`usedExplore` 是已记的探查次数，`usedVerify` 是已记的验收次数。
验收先用自己留出的那两次，没用完的留出部分探查不得动用。 -/
def probeAllowed (cap usedExplore usedVerify : Nat) : Bool :=
  decide (usedExplore + max usedVerify (reserve cap) < cap)

/-- R-42。探查的消耗不超过上限减留出。 -/
theorem probe_never_eats_reserve (cap e v : Nat) (h : probeAllowed cap e v = true) :
    e + 1 ≤ cap - reserve cap := by
  simp only [probeAllowed, reserve, decide_eq_true_eq] at h
  simp only [reserve]
  omega

/-- R-42。收束之后没有新的探查：额度只会被用掉，所以不放探查之后一直不放。 -/
theorem convergence_is_sticky (cap e v e' v' : Nat)
    (h : probeAllowed cap e v = false) (he : e ≤ e') (hv : v ≤ v') :
    probeAllowed cap e' v' = false := by
  simp only [probeAllowed, reserve, decide_eq_false_iff_not, Nat.not_lt] at h ⊢
  omega

/-- R-42、S-74。上限不超过两次时，全部留给验收，记入上限的探查一次都不放。 -/
theorem small_cap_never_explores (cap e v : Nat) (h : cap ≤ 2) :
    probeAllowed cap e v = false := by
  simp only [probeAllowed, reserve, decide_eq_false_iff_not, Nat.not_lt]
  omega

/-! ## R-43：交付卡徽章 -/

inductive Badge where
  /-- 已发布 -/
  | published
  /-- 按要求停手 -/
  | stopped
  /-- 副本已核对 -/
  | copyChecked
  /-- 草稿 -/
  | draft
  /-- 仍待核实 -/
  | pending
  deriving DecidableEq

/-- R-43。从上往下取第一条命中的。 -/
def badge (landedReceipt userStopped verifiedUnlanded candidateUnverified : Bool) : Badge :=
  if landedReceipt then .published
  else if userStopped then .stopped
  else if verifiedUnlanded then .copyChecked
  else if candidateUnverified then .draft
  else .pending

/-- 交付卡：程序看的账，加上模型写的「结果」与「下一步」。 -/
structure Card where
  landedReceipt : Bool
  userStopped : Bool
  verifiedUnlanded : Bool
  candidateUnverified : Bool
  result : String
  next : String

def cardBadge (c : Card) : Badge :=
  badge c.landedReceipt c.userStopped c.verifiedUnlanded c.candidateUnverified

/-- R-43。模型写什么都改不了徽章。 -/
theorem badge_ignores_model_text (c : Card) (result next : String) :
    cardBadge { c with result := result, next := next } = cardBadge c := by
  rfl

theorem published_only_with_receipt (l s v u : Bool) (h : badge l s v u = .published) :
    l = true := by
  cases l <;> cases s <;> cases v <;> cases u <;> simp_all [badge]

/-! ## R-36 第 6 款：察传与察今 -/

/-- 去重，保留每个值最后一次出现。 -/
def dedup : List Nat → List Nat
  | [] => []
  | x :: xs => if xs.contains x then dedup xs else x :: dedup xs

/-- 察传。每条依据记它指向的原话或原件（`some origin`）；只有无原件推理的记 `none`，
不计为依据，只记待核。独立来源数是不同原件的个数。 -/
def independentSources (origins : List (Option Nat)) : Nat :=
  (dedup (origins.filterMap id)).length

theorem dedup_replicate (o n : Nat) : dedup (List.replicate (n + 1) o) = [o] := by
  induction n with
  | zero => rfl
  | succ k ih =>
    rw [List.replicate_succ, dedup]
    simp only [List.replicate_succ, List.contains_cons, BEq.rfl, Bool.true_or, if_true]
    rw [← List.replicate_succ]
    exact ih

/-- 察传。同源 N 次转述的独立证据计数恒为 1。 -/
theorem same_source_counts_once (o n : Nat) :
    independentSources (List.replicate (n + 1) (some o)) = 1 := by
  have h : (List.replicate (n + 1) (some o)).filterMap id = List.replicate (n + 1) o := by
    induction n with
    | zero => rfl
    | succ k ih =>
      rw [List.replicate_succ, List.filterMap_cons]
      simp only [id]
      rw [ih, ← List.replicate_succ]
  simp [independentSources, h, dedup_replicate]

/-- 察传。无原件推理不增加独立来源数。 -/
theorem no_original_adds_nothing (origins : List (Option Nat)) :
    independentSources (none :: origins) = independentSources origins := by
  rfl

/-- 察今。读稿时记下的截面摘要与此刻的摘要相同才算仍然有效；不同即撤回受影响的初稿。 -/
def stillCurrent (readDigest nowDigest : Nat) : Bool := readDigest == nowDigest

theorem drift_withdraws (a b : Nat) (h : a ≠ b) : stillCurrent a b = false := by
  simp [stillCurrent, h]

end Formal.LiupeiReins
