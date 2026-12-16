/-
# novel-review-style：审校的文风类发现与 Style 覆盖（#1121 / #1122）

## 对应 C# 源
- `src/Longe.Novel.Review/ReviewContracts.cs`
  - `ReviewCheckKinds`（`Default = [rules, semantic, placeholder]`，`Style = "style"`）。
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - 批次审校请求（约 755 行）：修复前 `ReviewCheckKinds.Default`（从不请求 style）；
    修复后 `[.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]`（**只在批次请求处加**，
    `Default` 本身的语义不变）。
  - `needsRevision`：`Findings.Any(f => f.Kind == VerifiableConflict && Severity ∈ {Critical, Major}
    && Status == Open)`——文风发现不参与。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `AddDeterministicStyleFindings`：请求了 style 才跑（口头禅频次 / 对白回声）。
  - `ValidateFinding`：`style-suggestion` 的正文证据必须带非空 quote，否则
    `invalid-evidence:style-quote-missing:<doc>/<block>`。
  - `ReviewAsync`：`coveredKinds` 只在「确定性 + 模型」两半都跑完时加入 `style`；
    模型不可用/预算为 0/输出不可解析时记缺口（`style-model-unavailable` 等），不冒充已覆盖。

## 建模
- `CheckKind` / `requestsStyle`：请求类别里有没有 `style`；`batchKindsLegacy` 与
  `batchKindsFixed` 就是修复前后批次真实发出的类别列表。
- `Finding`：只保留与本缺陷相关的四元组（种类、是否 major、是否带非空 quote、引文是否可定位）。
- `accept`（修复后）与 `acceptLegacy`（修复前）：修复前对任何种类都不要求 quote，
  修复后对 `style-suggestion` 要求非空 quote。
- `needsRevision`：批次硬冲突判定的形状（只认 `verifiable-conflict` 且 major/critical）。
- `Plan` + `covered` + `styleGaps`：Style 计入覆盖的条件与缺口记账。

## 抽象掉
- 真实的频次阈值、词表与对白切分（`StyleTicPerThousandChars`、`StyleTics`、
  `FindDialogueEchoes`）：模型只保留“请求了才跑”与“产出恒为 style-suggestion”这两条契约，
  阈值与误报边界由 C# 单测覆盖。
- 审校报告持久化、`RejectedFinding` 的字段、提示词文本本身（由 C# 单测断言关键判据存在）。
- 语义检查的其余类别（rules/placeholder）的产出。
-/

namespace LongeFormal.Novel.ReviewStyle

/-- 审校检查类别（与本模块相关的四个）。 -/
inductive CheckKind where
  | rules
  | semantic
  | placeholder
  | style
  deriving DecidableEq, Repr

/-- `ReviewCheckKinds.Default`：Web 端默认请求仍是这三类（本任务不改它的语义）。 -/
def defaultKinds : List CheckKind := [.rules, .semantic, .placeholder]

/-- 修复前批次的审校请求类别：就是 Default，从不请求 style。 -/
def batchKindsLegacy : List CheckKind := defaultKinds

/-- 修复后批次的审校请求类别：Default + style（只在批次请求处加）。 -/
def batchKindsFixed : List CheckKind := defaultKinds ++ [.style]

/-- 请求里有没有 style。 -/
def requestsStyle (kinds : List CheckKind) : Bool := kinds.contains CheckKind.style

/-- 发现种类（只区分本模块关心的四种）。 -/
inductive CheckKind4 where
  | conflict
  | needsConfirmation
  | styleSuggestion
  | other
  deriving DecidableEq, Repr

/-- 审校发现（只保留与本缺陷相关的四元组）。 -/
structure Finding where
  /-- 发现种类。 -/
  kind : CheckKind4
  /-- 是否 major 及以上（批次硬冲突判定只看这个 + 种类）。 -/
  major : Bool
  /-- 正文证据是否带非空 quote。 -/
  hasQuote : Bool
  /-- 引文能否在被审正文里定位（块存在 + 逐字命中）。 -/
  locatable : Bool
  deriving DecidableEq, Repr

/-- 一条 style-suggestion（带可定位引文）。 -/
def styleFinding : Finding := ⟨.styleSuggestion, false, true, true⟩

/-- 一条不带引文的 style-suggestion（修复前会被接收，修复后被拒）。 -/
def styleFindingWithoutQuote : Finding := ⟨.styleSuggestion, false, false, true⟩

/-- 一条 major 的硬冲突。 -/
def hardConflict : Finding := ⟨.conflict, true, true, true⟩

/-- 修复前的接受面：只看引文能否定位（不要求 quote 非空）。 -/
def acceptLegacy (finding : Finding) : Option String :=
  if finding.locatable then none else some "invalid-evidence:unlocatable"

/-- 修复后的接受面：`style-suggestion` 必须带非空 quote，其余仍只看可定位性。 -/
def accept (finding : Finding) : Option String :=
  if finding.kind = CheckKind4.styleSuggestion && !finding.hasQuote then
    some "invalid-evidence:style-quote-missing"
  else if finding.locatable then none
  else some "invalid-evidence:unlocatable"

/-- 批次的硬冲突判定（`needsRevision` 的形状）。 -/
def needsRevision (findings : List Finding) : Bool :=
  findings.any (fun finding => decide (finding.kind = CheckKind4.conflict) && finding.major)

/-- 确定性文风检查的产出：请求了 style（且正文里确有超阈值现象）才会产出一条 style-suggestion。 -/
def deterministicStyleFindings (kinds : List CheckKind) (textHasTics : Bool) : List Finding :=
  if requestsStyle kinds && textHasTics then [styleFinding] else []

/-- 修复前批次的请求类别里没有 style ⇒ 无论正文如何都没有文风发现。 -/
theorem legacy_batch_never_reports_style (textHasTics : Bool) :
    deterministicStyleFindings batchKindsLegacy textHasTics = [] := by
  cases textHasTics <;> simp [deterministicStyleFindings, batchKindsLegacy, defaultKinds,
    requestsStyle]

/-- 修复后批次的请求类别含 style ⇒ 正文有超阈值现象时会报一条文风发现。 -/
theorem fixed_batch_reports_style (textHasTics : Bool) :
    (deterministicStyleFindings batchKindsFixed textHasTics).length
      = (if textHasTics then 1 else 0) := by
  cases textHasTics <;> simp [deterministicStyleFindings, batchKindsFixed, defaultKinds,
    requestsStyle]

/-- style 仍然是 Default 之外的类别：加它没有改变 Default 的语义。 -/
theorem style_is_not_in_default : requestsStyle defaultKinds = false := by
  decide

/-- 修复前反例：不带引文的 style-suggestion 被接收（作者无法定位到要改的句子）。 -/
theorem legacy_accepts_style_without_quote :
    acceptLegacy styleFindingWithoutQuote = none := by
  decide

/-- 修复后：同一条被拒，原因码写清是缺引文。 -/
theorem fixed_rejects_style_without_quote :
    accept styleFindingWithoutQuote = some "invalid-evidence:style-quote-missing" := by
  decide

/-- 回归（一般形式）：被接受的文风建议一定有非空且可定位的引文。 -/
theorem accepted_style_has_locatable_quote (finding : Finding)
    (h : accept finding = none) (hStyle : finding.kind = CheckKind4.styleSuggestion) :
    finding.hasQuote = true ∧ finding.locatable = true := by
  unfold accept at h
  rw [hStyle] at h
  simp only at h
  by_cases hQuote : finding.hasQuote = true
  · by_cases hLoc : finding.locatable = true
    · exact ⟨hQuote, hLoc⟩
    · simp [hQuote, hLoc] at h
  · simp [hQuote] at h

/-- 回归：非文风类发现仍按可定位性接受（修复不改变其它种类的规矩）。 -/
theorem accept_non_style_unchanged (finding : Finding)
    (hKind : finding.kind ≠ CheckKind4.styleSuggestion) :
    accept finding = acceptLegacy finding := by
  unfold accept acceptLegacy
  simp [hKind]

/-- 回归（对任意发现列表）：文风发现从不触发批次修订——把一条 style-suggestion
（即使是 major）放进任何列表都不改变 `needsRevision`。 -/
theorem style_finding_never_requires_revision (findings : List Finding) (finding : Finding)
    (hKind : finding.kind = CheckKind4.styleSuggestion) :
    needsRevision (finding :: findings) = needsRevision findings := by
  simp [needsRevision, hKind]

/-- 回归：一条 major 的硬冲突确实会触发修订（对照，说明上面的等式不是空洞的）。 -/
theorem major_conflict_requires_revision (findings : List Finding) :
    needsRevision (hardConflict :: findings) = true := by
  simp [needsRevision, hardConflict]

/-- 一次审校的运行条件，按 C# `ReviewAsync` 的分支所需信息逐位建模。

分支顺序（与实现逐字一致）：未请求 semantic → 请求了但无可扫文档 → 模型不可用 →
预算为 0 → 调用后输出不可解析 → 解析成功（Style 计入覆盖）。 -/
structure Plan where
  /-- 请求类别（`rules/semantic/placeholder/style` 的任意子集）。 -/
  kinds : List CheckKind
  /-- 请求里是否有 `semantic`：文风的模型部分固定搭在这一次语义调用上。 -/
  semanticRequested : Bool
  /-- 扫描集合是否非空（`scanned.Count > 0`）。 -/
  scannedAny : Bool
  /-- 模型是否可用（`model is not null && ModelStatus.Available`）。 -/
  modelAvailable : Bool
  /-- 预算是否允许调用（`MaxModelCalls > 0`）。 -/
  budgetAllows : Bool
  /-- 模型输出是否解析成功（`NovelEnvelopeJson.TryParseArray` 返回非 null）。 -/
  outputParsed : Bool
  deriving DecidableEq, Repr

/-- 确定性文风检查跑没跑（只看请求类别：不需要模型，也不依赖扫描/预算）。 -/
def deterministicRan (plan : Plan) : Bool := requestsStyle plan.kinds

/-- 模型文风检查跑没跑：请求了 style 且语义调用真的走到了“解析成功”那一支。 -/
def modelStyleRan (plan : Plan) : Bool :=
  requestsStyle plan.kinds && plan.semanticRequested && plan.scannedAny &&
    plan.modelAvailable && plan.budgetAllows && plan.outputParsed

/-- 实际覆盖的类别（style 只在确定性与模型两半都跑完时计入）。 -/
def covered (plan : Plan) : List CheckKind :=
  if deterministicRan plan && modelStyleRan plan then [.style] else []

/-- 覆盖缺口：按 C# 的分支顺序产出**与实现逐字相同**的文风缺口码。

1. 没请求 style ⇒ 不记（默认请求的报告不受影响）；
2. 请求了 style 但没请求 semantic ⇒ `style-model-not-requested`；
3. semantic 请求了但扫描集合为空 ⇒ `style-no-scanned-documents`；
4. 模型不可用 ⇒ `style-model-unavailable`；
5. 预算为 0 ⇒ `style-model-calls-not-permitted`；
6. 模型输出不可解析 ⇒ `style-output-unparsed`；
7. 走到解析成功 ⇒ 没有缺口（Style 计入覆盖）。 -/
def styleGaps (plan : Plan) : List String :=
  if !requestsStyle plan.kinds then []
  else if !plan.semanticRequested then ["style-model-not-requested"]
  else if !plan.scannedAny then ["style-no-scanned-documents"]
  else if !plan.modelAvailable then ["style-model-unavailable"]
  else if !plan.budgetAllows then ["style-model-calls-not-permitted"]
  else if !plan.outputParsed then ["style-output-unparsed"]
  else []

/-- 回归（对任意 Plan）：Style 计入覆盖 ⇔ 六个条件全满足（请求了 style、请求了 semantic、
有可扫文档、模型可用、预算允许、输出可解析）。 -/
theorem style_covered_iff_all_conditions (plan : Plan) :
    CheckKind.style ∈ covered plan ↔
      (requestsStyle plan.kinds = true ∧ plan.semanticRequested = true ∧ plan.scannedAny = true
        ∧ plan.modelAvailable = true ∧ plan.budgetAllows = true ∧ plan.outputParsed = true) := by
  unfold covered modelStyleRan deterministicRan
  by_cases hRequested : requestsStyle plan.kinds = true
  · by_cases hSemantic : plan.semanticRequested = true
    · by_cases hScanned : plan.scannedAny = true
      · by_cases hModel : plan.modelAvailable = true
        · by_cases hBudget : plan.budgetAllows = true
          · by_cases hParsed : plan.outputParsed = true
            · simp [hRequested, hSemantic, hScanned, hModel, hBudget, hParsed]
            · simp [hRequested, hSemantic, hScanned, hModel, hBudget, hParsed]
          · simp [hRequested, hSemantic, hScanned, hModel, hBudget]
        · simp [hRequested, hSemantic, hScanned, hModel]
      · simp [hRequested, hSemantic, hScanned]
    · simp [hRequested, hSemantic]
  · simp [hRequested]

/-- 回归（对任意 Plan）：请求了 Style 却没计入覆盖 ⇒ `styleGaps` 一定非空
（不允许“没查也不记缺口”）。 -/
theorem uncovered_style_has_gap (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hNotCovered : CheckKind.style ∉ covered plan) :
    styleGaps plan ≠ [] := by
  unfold styleGaps
  cases plan with
  | mk kinds semanticRequested scannedAny modelAvailable budgetAllows outputParsed =>
      simp only at hRequested
      cases semanticRequested <;> cases scannedAny <;> cases modelAvailable <;>
        cases budgetAllows <;> cases outputParsed <;>
        simp_all [covered, modelStyleRan, deterministicRan]

/-- 分支码（对任意 Plan）：没请求 semantic ⇒ `style-model-not-requested`。 -/
theorem gap_when_semantic_not_requested (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = false) :
    styleGaps plan = ["style-model-not-requested"] := by
  unfold styleGaps
  simp [hRequested, hSemantic]

/-- 分支码：没有可扫文档 ⇒ `style-no-scanned-documents`（C# 里补的就是这一条）。 -/
theorem gap_when_no_scanned_documents (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = false) :
    styleGaps plan = ["style-no-scanned-documents"] := by
  unfold styleGaps
  simp [hRequested, hSemantic, hScanned]

/-- 分支码：模型不可用 ⇒ `style-model-unavailable`。 -/
theorem gap_when_model_unavailable (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hModel : plan.modelAvailable = false) :
    styleGaps plan = ["style-model-unavailable"] := by
  unfold styleGaps
  simp [hRequested, hSemantic, hScanned, hModel]

/-- 分支码：预算为 0 ⇒ `style-model-calls-not-permitted`（**不是** unavailable）。 -/
theorem gap_when_budget_zero (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hModel : plan.modelAvailable = true)
    (hBudget : plan.budgetAllows = false) :
    styleGaps plan = ["style-model-calls-not-permitted"] := by
  unfold styleGaps
  simp [hRequested, hSemantic, hScanned, hModel, hBudget]

/-- 分支码：模型输出不可解析 ⇒ `style-output-unparsed`。 -/
theorem gap_when_output_unparsed (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hModel : plan.modelAvailable = true)
    (hBudget : plan.budgetAllows = true) (hParsed : plan.outputParsed = false) :
    styleGaps plan = ["style-output-unparsed"] := by
  unfold styleGaps
  simp [hRequested, hSemantic, hScanned, hModel, hBudget, hParsed]

/-- 回归：六个条件全满足 ⇒ Style 计入覆盖且没有缺口。 -/
theorem full_coverage_has_no_gap (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hModel : plan.modelAvailable = true)
    (hBudget : plan.budgetAllows = true) (hParsed : plan.outputParsed = true) :
    CheckKind.style ∈ covered plan ∧ styleGaps plan = [] := by
  refine ⟨?_, ?_⟩
  · rw [style_covered_iff_all_conditions]
    simp [hRequested, hSemantic, hScanned, hModel, hBudget, hParsed]
  · unfold styleGaps
    simp [hRequested, hSemantic, hScanned, hModel, hBudget, hParsed]

/-- 回归：没请求 style ⇒ 既不记 style 覆盖，也不记 style 缺口（不污染默认请求的报告）。 -/
theorem unrequested_style_is_silent (plan : Plan)
    (h : requestsStyle plan.kinds = false) :
    CheckKind.style ∉ covered plan ∧ styleGaps plan = [] := by
  refine ⟨?_, ?_⟩
  · unfold covered
    simp [deterministicRan, h]
  · unfold styleGaps
    simp [h]

/-- 回归：模型不可用（其余条件都满足）⇒ 不计覆盖且缺口恰为 `style-model-unavailable`。 -/
theorem unavailable_model_is_partial_coverage (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hUnavailable : plan.modelAvailable = false) :
    CheckKind.style ∉ covered plan ∧ styleGaps plan = ["style-model-unavailable"] := by
  refine ⟨?_, ?_⟩
  · rw [style_covered_iff_all_conditions]
    simp [hRequested, hSemantic, hScanned, hUnavailable]
  · exact gap_when_model_unavailable plan hRequested hSemantic hScanned hUnavailable

/-- 回归：预算为 0（其余条件都满足）⇒ 不计覆盖且缺口恰为 `style-model-calls-not-permitted`。 -/
theorem zero_budget_is_partial_coverage (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = true) (hModel : plan.modelAvailable = true)
    (hBudget : plan.budgetAllows = false) :
    CheckKind.style ∉ covered plan ∧ styleGaps plan = ["style-model-calls-not-permitted"] := by
  refine ⟨?_, ?_⟩
  · rw [style_covered_iff_all_conditions]
    simp [hRequested, hSemantic, hScanned, hModel, hBudget]
  · exact gap_when_budget_zero plan hRequested hSemantic hScanned hModel hBudget

/-- 回归：扫描集合为空（其余条件都满足）⇒ 不计覆盖且缺口恰为 `style-no-scanned-documents`。 -/
theorem no_scanned_documents_is_partial_coverage (plan : Plan)
    (hRequested : requestsStyle plan.kinds = true) (hSemantic : plan.semanticRequested = true)
    (hScanned : plan.scannedAny = false) :
    CheckKind.style ∉ covered plan ∧ styleGaps plan = ["style-no-scanned-documents"] := by
  refine ⟨?_, ?_⟩
  · rw [style_covered_iff_all_conditions]
    simp [hRequested, hSemantic, hScanned]
  · exact gap_when_no_scanned_documents plan hRequested hSemantic hScanned

end LongeFormal.Novel.ReviewStyle
