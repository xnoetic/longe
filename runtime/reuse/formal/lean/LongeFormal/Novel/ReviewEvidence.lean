/-
# novel-review-evidence：审校证据接受面（#1118）

## 对应 C#/TypeScript 源码锚点
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `ValidateFinding`（逐块证据校验；修复前只认本次扫描集合 `documents`）：模型把作者基线
    （`creative-contract`）的条款列进 evidence 时整条发现被拒，报告只在 `unknownAreas` 留
    `invalid-evidence:unknown-document:creative-contract`；
  - `ReviewAsync`（装配报告：`Findings` + `UnknownAreas` + `RejectedFindings`；被拒发现同时计入
    覆盖缺口）；
  - `LoadBaselinesAsync`（作者基线按**钉住修订**读取：`Snapshot.CanonRevision` / `Snapshot.IntentRevision`）；
  - `BuildReviewPrompt`（基线块与正文块分开装进提示）。
- `src/Longe.Novel.Review/ReviewContracts.cs`
  - `Finding.Evidence`（只放被审正文引用）、`Finding.BaselineEvidence`（作者基线引用，只作参照）；
  - `ReviewReport.UnknownAreas`（覆盖缺口）与 `ReviewReport.RejectedFindings`（未采纳发现 + 原因码）。
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`
  - `ValidateFindingOwnershipAsync` / `EffectiveDirectionImpactAsync`：只读 `Finding.Evidence`，
    基线引用不参与修订提案与修复目标。

## 建模
证据引用抽象为 `Evidence`：来自哪个集合（`manuscript` 被审正文 / `baseline` 钉住的作者基线 /
`foreign` 两者之外）、文档/块、引用携带的修订号、块是否存在、引文是否命中。

`intake` 是修复后的规则：先拒空证据；逐条按集合校验——`foreign` 立刻 `unknown-document`，
声称是 `baseline` 但文档**不在钉住表里**（加载器没读到它）同样 `unknown-document`；块缺失
`unknown-block`，引文不命中 `quote-mismatch`；全部通过之后若**没有一条**正文证据则
`baseline-only`。`legacyIntake` 是修复前的真实规则：只有 `manuscript` 集合内的证据算数，
其余一律 `unknown-document`。

报告层抽象为 `runFindings`：每个发现的结论汇总为 `Report{adopted, rejected}`；
`unknownAreas` 是拒绝原因的映射，`coverageComplete` 等价于“没有被拒发现”，
即“证据被拒 ⇒ 覆盖不完整”，不允许谎报全绿。

## 建模假设
- **基线引用的修订号由加载器决定，校验器不做修订比对。** C# 的 `LoadBaselinesAsync` 用
  `NovelDocumentQuery(book, branch, pinned.DocumentId, pinned.Revision)` 按钉住修订取文档，
  `ValidateFinding` 把 `evidenceDocument.Revision` 原样写进 `NovelSourceRef`；`ValidateFinding`
  自己只判定「这个文档在不在可接受集合里」与「块/引文是否可定位」。因此模型里 `Evidence.revision`
  只是引用携带的值，**模型不证明**它等于钉住修订——那条性质由加载器构造保证，并由 xUnit
  `Review_BaselineEvidenceUsesPinnedRevisionNotHead`（契约 head 推到 r3、钉住 r2）覆盖。
  模型保留校验器真实做的那条：基线文档必须在钉住表里（`isPinned`）。
- 同一文档既在被审正文又在基线集合时按正文证据算（C# 先查 `documents`，命中即不进
  `BaselineEvidence`）。
- 引文命中抽象为布尔 `quoteMatches`：它代表「引文文本在该修订的块文本里逐字出现」，
  因此“引文取自 head 新稿、钉住修订的块里没这句话”建模为 `quoteMatches = false`。

## 抽象掉
- JSON 编解码、记录 CAS、实际模型输出（只保留“每个发现的证据列表”这一形状）；
- 文本内容本身（C# 是 `block.Text.Contains(quote, StringComparison.Ordinal)`）：本模型不证明
  引文比对算法正确，只证明“可定位性逐条被要求”；
- 报告的持久化与存储编解码；`missingEvidence`、发现状态机与豁免（与本缺陷无关）；
- **信封级 `documentId` 校验未建模**：C# 的 `ValidateFinding` 先查 `anchorKnown`
  （信封 `documentId` 必须落在扫描集合或基线集合里，否则 `unknown-document`）。它只决定
  `RejectedFinding.DocumentId` 的记录值与被拒时机，不改变接受面（证据项仍逐条判来源），
  模型只对证据项判定来源。
-/

namespace LongeFormal.Novel.ReviewEvidence

/-! ### 证据与集合 -/

/-- 一条证据引用来自哪个集合。`manuscript` = 本次扫描集合（被审正文）；`baseline` = 报告钉住的
作者基线（契约/正史）；`foreign` = 两者之外（任何情况下都不许当证据）。 -/
inductive EvidenceSource where
  | manuscript
  | baseline
  | foreign
  deriving DecidableEq, Repr

/-- 一条证据引用。`revision` 是校验器从实际加载的文档取到的修订号
（C# 直接用 `evidenceDocument.Revision`；基线文档是按钉住修订加载的，见「建模假设」）。 -/
structure Evidence where
  source : EvidenceSource
  documentId : Nat
  blockId : Nat
  revision : Nat
  blockExists : Bool
  quoteMatches : Bool
  deriving DecidableEq, Repr

/-- 默认证据（仅在“没有基线证据”这种不可能路径上占位，见 `intake`）。 -/
def noEvidence : Evidence := ⟨.foreign, 0, 0, 0, false, false⟩

/-- 钉住的基线修订表：documentId → 钉住修订（对应 `Snapshot.CanonRevision` / `Snapshot.IntentRevision`）。 -/
abbrev PinTable := List (Nat × Nat)

/-- 按文档查钉住修订。 -/
def pinnedRev : PinTable → Nat → Option Nat
  | [], _ => none
  | (documentId, revision) :: rest, target =>
      if documentId == target then some revision else pinnedRev rest target

/-- 该文档是否在钉住表里：C# 侧等价于「`LoadBaselinesAsync` 真的读到了这份基线文档」。 -/
def isPinned (pinned : PinTable) (documentId : Nat) : Bool :=
  match pinnedRev pinned documentId with
  | some _ => true
  | none => false

/-- 在钉住表里 ⇒ 表里确实记着一个钉住修订。 -/
theorem isPinned_some (pinned : PinTable) (documentId : Nat)
    (h : isPinned pinned documentId = true) : ∃ revision, pinnedRev pinned documentId = some revision := by
  unfold isPinned at h
  cases hp : pinnedRev pinned documentId with
  | none => simp [hp] at h
  | some revision => exact ⟨revision, rfl⟩

/-- 拒绝原因码（对应 `ValidateFinding` 的 `invalid-evidence:*` 稳定短码）。 -/
inductive Reason where
  | emptyEvidence
  | unknownDocument (documentId : Nat)
  | unknownBlock (documentId blockId : Nat)
  | quoteMismatch (documentId blockId : Nat)
  | baselineOnly (documentId : Nat)
  deriving DecidableEq, Repr

/-- 原因码文本（报告里写的就是这些短码）。 -/
def reasonCode : Reason → String
  | .emptyEvidence => "invalid-evidence:empty"
  | .unknownDocument documentId => s!"invalid-evidence:unknown-document:{documentId}"
  | .unknownBlock documentId blockId => s!"invalid-evidence:unknown-block:{documentId}/{blockId}"
  | .quoteMismatch documentId blockId => s!"invalid-evidence:quote-mismatch:{documentId}/{blockId}"
  | .baselineOnly documentId => s!"invalid-evidence:baseline-only:{documentId}"

/-- 任何原因码都有文本：不存在“没有原因”的拒绝。 -/
theorem reasonCode_ne_nil (reason : Reason) : reasonCode reason ≠ "" := by
  cases reason <;> simp [reasonCode]

/-- 一条证据的校验结论：算作哪个集合，或拒绝。

与 C# `ValidateFinding` 一致：正文证据不看钉住表；基线证据只要求「文档在钉住表里」
（`isPinned`）+ 块/引文可定位；两边都不在 ⇒ 未知文档。**不做修订号比对**——引用修订是
加载器的产物（见文件头「建模假设」）。 -/
def classify (pinned : PinTable) (e : Evidence) : Except Reason EvidenceSource :=
  match e.source with
  | .foreign => .error (.unknownDocument e.documentId)
  | .manuscript =>
      if e.blockExists then
        if e.quoteMatches then .ok .manuscript else .error (.quoteMismatch e.documentId e.blockId)
      else .error (.unknownBlock e.documentId e.blockId)
  | .baseline =>
      if isPinned pinned e.documentId then
        if e.blockExists then
          if e.quoteMatches then .ok .baseline else .error (.quoteMismatch e.documentId e.blockId)
        else .error (.unknownBlock e.documentId e.blockId)
      else .error (.unknownDocument e.documentId)

/-- 修复前的真实规则：只有被审正文（`manuscript`）集合里的证据算数，其余一律 `unknown-document`
（这正是 `creative-contract` 条款被整条丢弃的原因）。 -/
def legacyClassify (e : Evidence) : Except Reason EvidenceSource :=
  match e.source with
  | .manuscript =>
      if e.blockExists then
        if e.quoteMatches then .ok .manuscript else .error (.quoteMismatch e.documentId e.blockId)
      else .error (.unknownBlock e.documentId e.blockId)
  | _ => .error (.unknownDocument e.documentId)

/-- 校验是否通过（`Except` 的 `isOk`，这里显式定义以便完全可判定地求值）。 -/
def isOkB : Except Reason EvidenceSource → Bool
  | .ok _ => true
  | .error _ => false

/-- 一条证据是否通过校验。 -/
def checkOne (pinned : PinTable) (e : Evidence) : Bool := isOkB (classify pinned e)

/-- 全部证据是否都通过校验。 -/
def allChecked (pinned : PinTable) (evs : List Evidence) : Bool :=
  evs.all (fun e => checkOne pinned e)

/-- 被审正文证据（`Finding.Evidence` 的来源）。 -/
def manuscriptEvidence (evs : List Evidence) : List Evidence :=
  evs.filter (fun e => e.source == EvidenceSource.manuscript)

/-- 作者基线证据（`Finding.BaselineEvidence` 的来源，只作参照）。 -/
def baselineEvidence (evs : List Evidence) : List Evidence :=
  evs.filter (fun e => e.source == EvidenceSource.baseline)

/-- 第一个失败原因（保留 C# 循环“首个失败决定原因码”的顺序）。 -/
def firstBad (pinned : PinTable) : List Evidence → Reason
  | [] => .emptyEvidence
  | e :: rest =>
      match classify pinned e with
      | .error r => r
      | .ok _ => firstBad pinned rest

/-- 修复前的首个失败原因。 -/
def firstBadLegacy : List Evidence → Reason
  | [] => .emptyEvidence
  | e :: rest =>
      match legacyClassify e with
      | .error r => r
      | .ok _ => firstBadLegacy rest

/-- 一个发现的校验结论。 -/
inductive Verdict where
  | accept (manuscript baseline : List Evidence)
  | reject (reason : Reason)
  deriving DecidableEq, Repr

/-- 校验一个发现的证据列表（修复后的接受面：正文 + 钉住基线，且必须至少一条正文证据）。 -/
def intake (pinned : PinTable) (evs : List Evidence) : Verdict :=
  if evs.isEmpty then .reject .emptyEvidence
  else if allChecked pinned evs then
    if (manuscriptEvidence evs).isEmpty then
      .reject (.baselineOnly ((baselineEvidence evs).headD noEvidence).documentId)
    else .accept (manuscriptEvidence evs) (baselineEvidence evs)
  else .reject (firstBad pinned evs)

/-- 校验一个发现的证据列表（修复前的接受面：只有被审正文算证据）。 -/
def legacyIntake (evs : List Evidence) : Verdict :=
  if evs.isEmpty then .reject .emptyEvidence
  else if evs.all (fun e => isOkB (legacyClassify e)) then .accept (manuscriptEvidence evs) []
  else .reject (firstBadLegacy evs)

/-! ### classify 的语义 -/

/-- 通过校验的证据，其结论等于它自己的来源集合（`classify` 只会返回元素本身所在的集合）。 -/
theorem classify_ok_source (pinned : PinTable) (e : Evidence) (src : EvidenceSource)
    (h : classify pinned e = .ok src) : src = e.source := by
  cases hs : e.source with
  | foreign => simp [classify, hs] at h
  | manuscript =>
      by_cases hb : e.blockExists = true
      · by_cases hq : e.quoteMatches = true
        · simp only [classify, hs, hb, hq] at h
          exact (Except.ok.inj h).symm
        · simp [classify, hs, hb, hq] at h
      · simp [classify, hs, hb] at h
  | baseline =>
      by_cases hpin : isPinned pinned e.documentId = true
      · by_cases hb : e.blockExists = true
        · by_cases hq : e.quoteMatches = true
          · simp only [classify, hs, hpin, hb, hq] at h
            exact (Except.ok.inj h).symm
          · simp [classify, hs, hpin, hb, hq] at h
        · simp [classify, hs, hpin, hb] at h
      · simp [classify, hs, hpin] at h

/-- 正文证据通过校验 ⇒ 它可定位（块存在 + 引文命中）。 -/
theorem classify_ok_manuscript (pinned : PinTable) (e : Evidence)
    (h : classify pinned e = .ok .manuscript) :
    e.source = .manuscript ∧ e.blockExists = true ∧ e.quoteMatches = true := by
  have hsrc : e.source = .manuscript := (classify_ok_source pinned e .manuscript h).symm
  by_cases hb : e.blockExists = true
  · by_cases hq : e.quoteMatches = true
    · exact ⟨hsrc, hb, hq⟩
    · simp [classify, hsrc, hb, hq] at h
  · simp [classify, hsrc, hb] at h

/-- 基线证据通过校验 ⇒ 它在钉住表里且可定位。 -/
theorem classify_ok_baseline (pinned : PinTable) (e : Evidence)
    (h : classify pinned e = .ok .baseline) :
    e.source = .baseline ∧ e.blockExists = true ∧ e.quoteMatches = true
      ∧ isPinned pinned e.documentId = true := by
  have hsrc : e.source = .baseline := (classify_ok_source pinned e .baseline h).symm
  by_cases hpin : isPinned pinned e.documentId = true
  · by_cases hb : e.blockExists = true
    · by_cases hq : e.quoteMatches = true
      · exact ⟨hsrc, hb, hq, hpin⟩
      · simp [classify, hsrc, hpin, hb, hq] at h
    · simp [classify, hsrc, hpin, hb] at h
  · simp [classify, hsrc, hpin] at h

/-- `isOkB` 为真 ⇒ 校验给出某个成功结论。 -/
theorem isOkB_ok (pinned : PinTable) (e : Evidence) (h : checkOne pinned e = true) :
    ∃ src, classify pinned e = .ok src := by
  unfold checkOne isOkB at h
  cases hcls : classify pinned e with
  | ok src => exact ⟨src, rfl⟩
  | error r => simp [hcls] at h

/-- 全部证据通过校验 ⇒ 每条都通过。 -/
theorem allChecked_mem (pinned : PinTable) (evs : List Evidence)
    (h : allChecked pinned evs = true) : ∀ e ∈ evs, checkOne pinned e = true := by
  unfold allChecked at h
  simpa using h

theorem mem_manuscript_of_mem (evs : List Evidence) (e : Evidence)
    (h : e ∈ manuscriptEvidence evs) : e ∈ evs ∧ e.source = .manuscript := by
  unfold manuscriptEvidence at h
  obtain ⟨hmem, hbeq⟩ := List.mem_filter.1 h
  exact ⟨hmem, beq_iff_eq.mp hbeq⟩

theorem mem_baseline_of_mem (evs : List Evidence) (e : Evidence)
    (h : e ∈ baselineEvidence evs) : e ∈ evs ∧ e.source = .baseline := by
  unfold baselineEvidence at h
  obtain ⟨hmem, hbeq⟩ := List.mem_filter.1 h
  exact ⟨hmem, beq_iff_eq.mp hbeq⟩

/-- 一条被审正文证据（块存在、引文命中）通过修复后的校验。 -/
theorem manuscript_checkOne (pinned : PinTable) (e : Evidence)
    (hsrc : e.source = .manuscript) (hb : e.blockExists = true) (hq : e.quoteMatches = true) :
    checkOne pinned e = true := by
  simp [checkOne, isOkB, classify, hsrc, hb, hq]

/-! ### 修复后的接受面：三条硬约束 -/

/-- 被采纳发现的正文证据非空（发现必须锚定在被审正文）。 -/
theorem accepted_manuscript_nonempty (pinned : PinTable) (evs ms bl : List Evidence)
    (h : intake pinned evs = .accept ms bl) : ms ≠ [] := by
  by_cases hne : evs.isEmpty = true
  · simp [intake, hne] at h
  · by_cases hall : allChecked pinned evs = true
    · by_cases hms : (manuscriptEvidence evs).isEmpty = true
      · simp [intake, hne, hall, hms] at h
      · simp only [intake, hne, hall, hms] at h
        cases h
        simpa using hms
    · simp [intake, hne, hall] at h

/-- 被采纳发现的正文证据全部来自扫描集合且可定位（块存在 + 引文命中）。 -/
theorem accepted_manuscript_evidence_located (pinned : PinTable) (evs ms bl : List Evidence)
    (h : intake pinned evs = .accept ms bl) :
    ∀ e ∈ ms, e.source = .manuscript ∧ e.blockExists = true ∧ e.quoteMatches = true := by
  by_cases hne : evs.isEmpty = true
  · simp [intake, hne] at h
  · by_cases hall : allChecked pinned evs = true
    · by_cases hms : (manuscriptEvidence evs).isEmpty = true
      · simp [intake, hne, hall, hms] at h
      · simp only [intake, hne, hall, hms] at h
        cases h
        intro e he
        obtain ⟨hmem, hsrc⟩ := mem_manuscript_of_mem evs e he
        have hchk := allChecked_mem pinned evs hall e hmem
        obtain ⟨src, hcls⟩ := isOkB_ok pinned e hchk
        have hsrcOk : src = .manuscript := by rw [classify_ok_source pinned e src hcls, hsrc]
        have hcls' : classify pinned e = .ok .manuscript := by
          rw [← hsrcOk]; exact hcls
        exact classify_ok_manuscript pinned e hcls'
    · simp [intake, hne, hall] at h

/-- 被采纳发现的基线证据全部来自**钉住的基线文档**（`isPinned` = 加载器真的读到了它）且可定位。

引用携带的修订号由加载器给出、校验器不比对，因此这里不断言「修订 = 钉住修订」；
那条性质见文件头「建模假设」与 `Review_BaselineEvidenceUsesPinnedRevisionNotHead`。 -/
theorem accepted_baseline_evidence_located_and_pinned (pinned : PinTable)
    (evs ms bl : List Evidence) (h : intake pinned evs = .accept ms bl) :
    ∀ e ∈ bl, e.source = .baseline ∧ e.blockExists = true ∧ e.quoteMatches = true
      ∧ isPinned pinned e.documentId = true := by
  by_cases hne : evs.isEmpty = true
  · simp [intake, hne] at h
  · by_cases hall : allChecked pinned evs = true
    · by_cases hms : (manuscriptEvidence evs).isEmpty = true
      · simp [intake, hne, hall, hms] at h
      · simp only [intake, hne, hall, hms] at h
        cases h
        intro e he
        obtain ⟨hmem, hsrc⟩ := mem_baseline_of_mem evs e he
        have hchk := allChecked_mem pinned evs hall e hmem
        obtain ⟨src, hcls⟩ := isOkB_ok pinned e hchk
        have hsrcOk : src = .baseline := by rw [classify_ok_source pinned e src hcls, hsrc]
        have hcls' : classify pinned e = .ok .baseline := by
          rw [← hsrcOk]; exact hcls
        exact classify_ok_baseline pinned e hcls'
    · simp [intake, hne, hall] at h

/-- 被采纳发现不凭空多出证据（两类证据都来自输入）。 -/
theorem accepted_evidence_from_input (pinned : PinTable) (evs ms bl : List Evidence)
    (h : intake pinned evs = .accept ms bl) :
    ∀ e ∈ ms ++ bl, e ∈ evs := by
  by_cases hne : evs.isEmpty = true
  · simp [intake, hne] at h
  · by_cases hall : allChecked pinned evs = true
    · by_cases hms : (manuscriptEvidence evs).isEmpty = true
      · simp [intake, hne, hall, hms] at h
      · simp only [intake, hne, hall, hms] at h
        cases h
        intro e he
        simp only [List.mem_append] at he
        rcases he with he | he
        · exact (mem_manuscript_of_mem evs e he).1
        · exact (mem_baseline_of_mem evs e he).1
    · simp [intake, hne, hall] at h

/-! ### 结构安全：基线引用永不进入修复目标 -/

/-- 修复目标（= `Finding.Evidence` 能贡献的文档集合）；只有被审正文证据能算作可改目标。 -/
def repairTargets (evidence : List Evidence) : List Nat :=
  (evidence.filter (fun e => e.source == EvidenceSource.manuscript)).map (fun e => e.documentId)

theorem baseline_filtered_out : ∀ (bl : List Evidence),
    (∀ e ∈ bl, e.source = EvidenceSource.baseline) →
    bl.filter (fun e => e.source == EvidenceSource.manuscript) = [] := by
  intro bl
  induction bl with
  | nil => intro _; simp
  | cons e rest ih =>
      intro h
      have he : e.source = EvidenceSource.baseline := h e (by simp)
      have hrest : ∀ x ∈ rest, x.source = EvidenceSource.baseline := fun x hx => h x (by simp [hx])
      simp [he, ih hrest]

theorem manuscript_filtered_out_of_baseline : ∀ (evs : List Evidence),
    (∀ e ∈ evs, e.source = EvidenceSource.manuscript) →
    evs.filter (fun e => e.source == EvidenceSource.baseline) = [] := by
  intro evs
  induction evs with
  | nil => intro _; simp
  | cons e rest ih =>
      intro h
      have he : e.source = EvidenceSource.manuscript := h e (by simp)
      have hrest : ∀ x ∈ rest, x.source = EvidenceSource.manuscript := fun x hx => h x (by simp [hx])
      simp [he, ih hrest]

/-- 被采纳后发现的目标集合只由正文证据决定：基线引用对修复目标没有任何贡献
（即使某个文档既出现在正文证据里又出现在基线证据里，贡献目标的是那条正文证据）。 -/
theorem baseline_evidence_never_a_repair_target (ms bl : List Evidence)
    (hB : ∀ e ∈ bl, e.source = EvidenceSource.baseline) :
    repairTargets (ms ++ bl) = repairTargets ms := by
  unfold repairTargets
  rw [List.filter_append, baseline_filtered_out bl hB]
  simp

/-- 回归：混合证据的发现，其目标集合就是正文证据的文档集合（契约文档不在其中）。 -/
theorem accepted_targets_are_manuscript_only (pinned : PinTable) (evs ms bl : List Evidence)
    (h : intake pinned evs = .accept ms bl) :
    repairTargets (ms ++ bl) = ms.map (fun e => e.documentId) := by
  have hB : ∀ e ∈ bl, e.source = EvidenceSource.baseline :=
    fun e he => (accepted_baseline_evidence_located_and_pinned pinned evs ms bl h e he).1
  rw [baseline_evidence_never_a_repair_target ms bl hB]
  unfold repairTargets
  congr 1
  apply List.filter_eq_self.2
  intro e he
  have hsrc := (accepted_manuscript_evidence_located pinned evs ms bl h e he).1
  simp [hsrc]

/-! ### 报告层：守恒、覆盖不谎报、旧规则不回退 -/

/-- 一条被采纳的发现：正文证据与基线证据分开保存（基线不在可改集合里）。 -/
structure AdoptedFinding where
  manuscript : List Evidence
  baseline : List Evidence
  deriving DecidableEq, Repr

/-- 报告（抽象 `ReviewReport` 的结论面）。 -/
structure Report where
  adopted : List AdoptedFinding
  rejected : List Reason
  deriving DecidableEq, Repr

/-- 覆盖缺口（= `ReviewReport.UnknownAreas`）：每个未采纳发现贡献它自己的原因码。 -/
def unknownAreas (report : Report) : List String := report.rejected.map reasonCode

/-- 覆盖是否完整（= `ReviewReport.CoverageComplete` 里与 unknown 有关的那一半）。 -/
def coverageComplete (report : Report) : Bool := report.rejected.isEmpty

/-- 跑一批发现（每个发现一个证据列表）：保留采纳结论与**全部**被拒原因。 -/
def runFindings (pinned : PinTable) : List (List Evidence) → Report
  | [] => ⟨[], []⟩
  | evs :: rest =>
      match intake pinned evs with
      | .accept ms bl =>
          ⟨⟨ms, bl⟩ :: (runFindings pinned rest).adopted, (runFindings pinned rest).rejected⟩
      | .reject r => ⟨(runFindings pinned rest).adopted, r :: (runFindings pinned rest).rejected⟩

/-- 跑一批发现（修复前的接受面：只有被审正文算证据）。 -/
def runLegacyFindings : List (List Evidence) → Report
  | [] => ⟨[], []⟩
  | evs :: rest =>
      match legacyIntake evs with
      | .accept ms bl =>
          ⟨⟨ms, bl⟩ :: (runLegacyFindings rest).adopted, (runLegacyFindings rest).rejected⟩
      | .reject r => ⟨(runLegacyFindings rest).adopted, r :: (runLegacyFindings rest).rejected⟩

/-- 被采纳的发现必定带非空正文证据（报告面）。 -/
theorem adopted_has_manuscript (pinned : PinTable) (envelopes : List (List Evidence))
    (report : Report) (h : runFindings pinned envelopes = report) :
    ∀ finding ∈ report.adopted, finding.manuscript ≠ [] := by
  induction envelopes generalizing report with
  | nil =>
      simp only [runFindings] at h
      subst h
      intro finding hf
      simp at hf
  | cons evs rest ih =>
      simp only [runFindings] at h
      split at h
      · rename_i ms bl haccept
        subst h
        intro finding hf
        simp only [List.mem_cons] at hf
        rcases hf with rfl | hf
        · exact accepted_manuscript_nonempty pinned evs ms bl haccept
        · exact ih (runFindings pinned rest) rfl finding hf
      · rename_i reason hreject
        subst h
        intro finding hf
        exact ih (runFindings pinned rest) rfl finding hf

/-- 守恒：每个信封都恰好变成一条被采纳或一条被拒的发现（没有发现被静默丢掉）。 -/
theorem adopted_plus_rejected_counts_every_envelope (pinned : PinTable)
    (envelopes : List (List Evidence)) :
    (runFindings pinned envelopes).adopted.length
        + (runFindings pinned envelopes).rejected.length = envelopes.length := by
  induction envelopes with
  | nil => rfl
  | cons evs rest ih =>
      simp only [runFindings]
      split
      · simp only [List.length_cons]
        omega
      · simp only [List.length_cons]
        omega

/-- 被拒发现的原因码一定会出现在覆盖缺口清单里。 -/
theorem rejected_reason_in_unknown_areas (report : Report) (reason : Reason)
    (h : reason ∈ report.rejected) : reasonCode reason ∈ unknownAreas report := by
  unfold unknownAreas
  exact List.mem_map_of_mem h

/-- 有未采纳发现时覆盖一定不完整（不得谎报全绿）。 -/
theorem rejection_means_incomplete (report : Report) (h : report.rejected ≠ []) :
    coverageComplete report = false := by
  unfold coverageComplete
  simpa using h

/-! ### 旧规则不回退：修复前采纳过的发现，修复后照样采纳 -/

/-- 修复前规则下通过校验的证据必是可定位的被审正文证据。 -/
theorem legacyClassify_ok_manuscript (e : Evidence)
    (h : legacyClassify e = .ok .manuscript) :
    e.source = .manuscript ∧ e.blockExists = true ∧ e.quoteMatches = true := by
  by_cases hsrc : e.source = .manuscript
  · by_cases hb : e.blockExists = true
    · by_cases hq : e.quoteMatches = true
      · exact ⟨hsrc, hb, hq⟩
      · simp [legacyClassify, hsrc, hb, hq] at h
    · simp [legacyClassify, hsrc, hb] at h
  · cases hsource : e.source with
    | manuscript => exact absurd hsource hsrc
    | baseline => simp [legacyClassify, hsource] at h
    | foreign => simp [legacyClassify, hsource] at h

/-- 非正文来源在修复前规则下必被拒（这就是契约条款被整条丢弃的地方）。 -/
theorem legacyClassify_source_rejected (e : Evidence) (h : e.source ≠ .manuscript) :
    ∃ reason, legacyClassify e = .error reason := by
  cases hsource : e.source with
  | manuscript => exact absurd hsource h
  | baseline => exact ⟨.unknownDocument e.documentId, by simp [legacyClassify, hsource]⟩
  | foreign => exact ⟨.unknownDocument e.documentId, by simp [legacyClassify, hsource]⟩

/-- 修复前规则采纳一个发现时的完整刻画：全部证据都是可定位的被审正文证据，
正文证据列表就是 `manuscriptEvidence evs`，基线证据为空。 -/
theorem legacy_accept_spec (evs ms bl : List Evidence) (h : legacyIntake evs = .accept ms bl) :
    (∀ e ∈ evs, e.source = .manuscript ∧ e.blockExists = true ∧ e.quoteMatches = true)
      ∧ ms = manuscriptEvidence evs ∧ bl = [] := by
  by_cases hne : evs.isEmpty = true
  · simp [legacyIntake, hne] at h
  · by_cases hall : evs.all (fun e => isOkB (legacyClassify e)) = true
    · simp only [legacyIntake, hne, hall] at h
      cases h
      refine ⟨?_, rfl, rfl⟩
      intro e he
      have hchk : isOkB (legacyClassify e) = true :=
        (by simpa using hall : ∀ x ∈ evs, isOkB (legacyClassify x) = true) e he
      by_cases hsrc : e.source = .manuscript
      · by_cases hb : e.blockExists = true
        · by_cases hq : e.quoteMatches = true
          · exact ⟨hsrc, hb, hq⟩
          · simp [legacyClassify, hsrc, hb, hq, isOkB] at hchk
        · simp [legacyClassify, hsrc, hb, isOkB] at hchk
      · obtain ⟨reason, hreason⟩ := legacyClassify_source_rejected e hsrc
        simp [hreason, isOkB] at hchk
    · simp [legacyIntake, hne, hall] at h

/-- 不回退：修复前规则采纳过的发现，修复后一定照样采纳，正文证据相同、基线证据为空。 -/
theorem legacy_accepted_is_still_accepted (pinned : PinTable) (evs ms bl : List Evidence)
    (h : legacyIntake evs = .accept ms bl) : intake pinned evs = .accept ms [] := by
  obtain ⟨hall, hms, _hbl⟩ := legacy_accept_spec evs ms bl h
  -- 修复前规则采纳要求证据非空
  have hne : evs.isEmpty = false := by
    by_cases hnil : evs.isEmpty = true
    · simp [legacyIntake, hnil] at h
    · simpa using hnil
  -- 每条证据都是可定位正文证据 ⇒ 修复后的校验也全部通过
  have hcheck : allChecked pinned evs = true := by
    unfold allChecked
    have hpoint : ∀ e ∈ evs, checkOne pinned e = true := by
      intro e he
      obtain ⟨hsrc, hb, hq⟩ := hall e he
      exact manuscript_checkOne pinned e hsrc hb hq
    simpa using hpoint
  -- 全部是正文证据 ⇒ 基线证据为空，正文证据列表就是输入本身
  have hblEmpty : baselineEvidence evs = [] := by
    unfold baselineEvidence
    exact manuscript_filtered_out_of_baseline evs (fun e he => (hall e he).1)
  have hmsEq : manuscriptEvidence evs = evs := by
    unfold manuscriptEvidence
    apply List.filter_eq_self.2
    intro e he
    simp [(hall e he).1]
  have hmsne : (manuscriptEvidence evs).isEmpty = false := by
    rw [hmsEq]
    simpa using hne
  simp [intake, hne, hcheck, hmsne, hblEmpty, hms]

/-! ### 反例（修复前）与回归（修复后） -/

/-- 被审章节正文里的一句（块存在、引文命中）。 -/
def manuscriptRef : Evidence := ⟨.manuscript, 1, 7, 1, true, true⟩

/-- 创作契约（钉住文档 2）的契约条款引用（块存在、引文命中）。 -/
def contractRef : Evidence := ⟨.baseline, 2, 3, 2, true, true⟩

/-- 同一块上的引文取自 head 新稿：钉住修订的块文本里没有这句话（`quoteMatches = false`）。 -/
def contractHeadTextRef : Evidence := ⟨.baseline, 2, 3, 2, true, false⟩

/-- 钉住表：契约（文档 2）钉在 r2。 -/
def pinnedContract : PinTable := [(2, 2)]

/-- 反例（修复前）：一条“正文 + 契约”的混合证据发现被整条拒绝，原因码是
`unknown-document:2`——契约条款被当成未知文档，而不是参照证据。 -/
theorem legacy_rejects_contract_clause_evidence :
    legacyIntake [manuscriptRef, contractRef] = .reject (.unknownDocument 2) := by
  decide

/-- 反例（修复前）的报告面：同一批发现在报告里 0 条被采纳、1 条被拒，于是
`coverageComplete = false`（对应 live 记录里每份报告都标“覆盖不完整”）。 -/
theorem legacy_report_loses_finding_and_is_incomplete :
    (runLegacyFindings [[manuscriptRef, contractRef]]).adopted.length = 0
    ∧ (runLegacyFindings [[manuscriptRef, contractRef]]).rejected.length = 1
    ∧ coverageComplete (runLegacyFindings [[manuscriptRef, contractRef]]) = false := by
  decide

/-- 回归（修复后）：同样的混合证据被采纳，正文与基线各自归档。 -/
theorem fixed_accepts_contract_clause_evidence :
    intake pinnedContract [manuscriptRef, contractRef] = .accept [manuscriptRef] [contractRef] := by
  decide

/-- 回归（修复后）：被采纳发现的正文证据非空，基线证据来自钉住表里的文档。 -/
theorem fixed_keeps_manuscript_anchor_and_pinned_baseline :
    intake pinnedContract [manuscriptRef, contractRef] = .accept [manuscriptRef] [contractRef]
    ∧ isPinned pinnedContract contractRef.documentId = true := by
  decide

/-- 回归（修复后）：契约文档不是修复目标（目标集合只有正文文档 1）。 -/
theorem fixed_baseline_is_not_a_repair_target :
    repairTargets ([manuscriptRef] ++ [contractRef]) = [1] := by
  decide

/-- 回归（修复后的真实行为）：引文取自 head 新稿、钉住修订的块文本里没有这句话 ⇒
`quote-mismatch`。「引用落在钉住修订上」是 `LoadBaselinesAsync` 按钉住修订加载的结果，
校验器只逐条比对块文本（见文件头「建模假设」）。 -/
theorem baseline_evidence_quoting_head_only_text_is_rejected :
    intake pinnedContract [manuscriptRef, contractHeadTextRef] = .reject (.quoteMismatch 2 3) := by
  decide

/-- 回归：声称是基线、但文档不在钉住表里（加载器没读到它）⇒ 仍是 `unknown-document`。 -/
theorem baseline_evidence_outside_the_pinned_table_is_rejected :
    intake pinnedContract [manuscriptRef, ⟨.baseline, 9, 4, 1, true, true⟩]
      = .reject (.unknownDocument 9) := by
  decide

/-- 回归（修复后）：只有基线证据的发现被拒，原因点名该基线文档（不是“未知文档”）。 -/
theorem fixed_rejects_baseline_only_with_reason :
    intake pinnedContract [contractRef] = .reject (.baselineOnly 2) := by
  decide

/-- 回归（修复后）：基线里不存在的块照样被拒（放宽不等于放过）。 -/
theorem fixed_still_rejects_unknown_block_in_baseline :
    intake pinnedContract [manuscriptRef, ⟨.baseline, 2, 3, 2, false, true⟩]
      = .reject (.unknownBlock 2 3) := by
  decide

/-- 回归（修复后）：基线之外、扫描集合之外的文档仍被拒为未知文档。 -/
theorem fixed_still_rejects_foreign_document :
    intake pinnedContract [manuscriptRef, ⟨.foreign, 9, 4, 1, true, true⟩]
      = .reject (.unknownDocument 9) := by
  decide

/-- 回归（修复后）：空证据仍然被拒（不因为接受基线就允许“无证据断言”）。 -/
theorem fixed_still_rejects_empty_evidence :
    intake pinnedContract [] = .reject .emptyEvidence := by
  decide

/-- 回归（不回退）：修复前采纳过的混合批次，修复后照样采纳。 -/
theorem fixed_keeps_legacy_adoption :
    legacyIntake [manuscriptRef, manuscriptRef] = .accept [manuscriptRef, manuscriptRef] []
    ∧ intake pinnedContract [manuscriptRef, manuscriptRef]
        = .accept [manuscriptRef, manuscriptRef] [] := by
  decide

end LongeFormal.Novel.ReviewEvidence
