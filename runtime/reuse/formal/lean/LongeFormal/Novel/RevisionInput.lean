/-
# novel-revise-without-findings：受控修订轮的输入必须包含触发它的审校发现（#1123）

## 1. 对应的 C# 源文件与成员锚点
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `RequiresRevision(Finding)`：要求修订的发现判定（open 的 major/critical `VerifiableConflict`）。
  - `RunReviewCoreAsync`：`needsRevision = report.Findings.Any(RequiresRevision)`——审校记账的唯一依据。
  - `RunReviseGateAsync`：上一轮（round 0 是 `review`，round n 是 `recheck{n-1}`）进度记录里的
    `NeedsRevision` 为真才进入该轮；进入前必须拿到触发它的报告，拿不到就按跳过路径记缺口
    （`revise-skipped:findings-unavailable`），**不发修订调用**。
    `RunInFlightAsync` 的 `retry-confirmed-unbilled` 分支复用同一个 `LoadRevisionBriefingAsync` 与
    同一条跳过路径（缺口码相同），因此本模块的裁决对它同样成立。
  - `LoadRevisionBriefingAsync`：按 C# 的分支顺序取缺口——先看进度里有没有 `ReviewReportId`
    （`review-report-missing:{previousReviewStep}`），再看审校服务在不在（`review-service-unavailable`），
    再按 id 读取（读不出记 `review-report-unreadable:{exception.Failure.Code}`），再看报告是否属于本章
    （`review-report-mismatch`），最后看必修项是否为空（`revision-findings-empty`）。
    必修项 = `report.Findings.Where(RequiresRevision)`，参考项 = 其余 open 发现。
  - `BuildRevisionFindingsSectionAsync` / `DescribeEvidenceAsync`：把必修/参考清单写进修订提示，
    每条给 id、种类、严重度、解释与证据（`documentId#blockId「引文」`；引文按证据自己的修订号从
    不可变历史读回）。纯文本渲染，无状态语义，不建模。
  - `BuildStepPrompt`：`revise*` 的系统提示是「受控修订」（逐条修必修项、最小改动、不动无关段落、
    不新增设定、作者块不动、不把复核当验证）。提示词文字不建模。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `ValidateFinding`：引文必须能定位到固定修订的真实块；通过后把引文位置（`NovelSourceSpan`）与
    引文哈希一起记进 `NovelSourceRef`，修订轮才有引文可写进提示。证据校验与哈希算法不建模。
- 回归用例：`tests/Longe.Novel.Production.Tests/NovelBatchRevisionFindingsTests.cs`；
  回放断言：`tests/Longe.WebHost.Browser.Tests/novel-live-trial.mjs`。

## 2. 缺陷（修复前）
`RunReviseGateAsync` 只读 `NeedsRevision` 布尔值，进入 `revise{n}` 后从不读触发它的报告，
修订提示与起草共用同一个上下文包：模型在不知道要修什么的情况下做一次泛泛的「文风精修」。

## 3. 建模
把一次修订轮的输入决策抽象成纯函数：
- `Finding`（kind/severity/status）、`Report`（书/分支/章文档/扫描集合/发现列表）、
  `Progress`（`needsRevision` + `reviewReportId`）。
- `requiresRevision` 与 C# `RequiresRevision` 逐条对应；`needsRevision` 对应
  `report.Findings.Any(RequiresRevision)`。
- `previousReviewStep` 对应 C# 的 `round == 0 ? "review" : $"recheck{round - 1}"`。
- `ReadResult` 对应 `GetReportAsync` 的两种结局：读到报告，或抛 `NovelException`（带 `Failure.Code`）。
  `resolve` 对应 `LoadRevisionBriefingAsync`：分支顺序与 C# 一致（报告 id → 服务在场 → 读取 →
  是否本章 → 必修项是否为空），返回必修/参考清单或缺口。
- `step` 对应 `RunReviseGateAsync` 的裁决：不需要修订就跳过；需要修订时只有 `resolve` 成功才
  `.call input`，否则 `.skip [缺口]`。
- `beforeStep` 是修复前的规则：`NeedsRevision` 为真就直接调用，输入里没有任何发现清单。

## 4. 抽象掉了什么
- 提示词与引文的具体文本、`NovelSourceRef` 的读回与切片（无状态语义，不建模；由单测与回放断言钉住）。
- durable 检查点/memo/重放机制（见 `ProductionBasic`、`ResumeEpoch`）：这里只保证同一报告内容
  与同一进度得到同一输入，重放一致性由既有 durable 语义承担。
- 报告持久化布局与 `NovelErrorCodes` 的具体取值（失败码建模成可比较的字符串）。
- 修订如何改正文（写回与 CAS 由 `RevisionSafety`、`StateTransitionAtomicity` 建模）。

## 5. 建模假设
- 报告按 id 读取的内容在两次读取之间不变（不可变历史 + 按 id 寻址）。
- 「与本章文档不符」的判据就是建模的四条：书、分支、扫描集合命中、未扫描集合未命中。
- 一个发现是否「要求修订」只取决于 kind/severity/status（与 C# 判定一致）。
- 进度记录里的 `NeedsRevision` 是审校步（review / recheck{n-1}）写下的那个布尔值，本模型不去重算它。
-/

namespace LongeFormal.Novel.RevisionInput

/-! ## A. 发现与判定 -/

/-- 发现种类（对应 `FindingKind`）。 -/
inductive Kind where
  | verifiableConflict
  | needsConfirmation
  | styleSuggestion
  deriving DecidableEq, Repr

/-- 严重度（对应 `FindingSeverity`）。 -/
inductive Severity where
  | info
  | minor
  | major
  | critical
  deriving DecidableEq, Repr

/-- 发现状态（对应 `FindingStatus`）。 -/
inductive Status where
  | open_
  | acknowledged
  | waived
  | resolved
  | dismissed
  deriving DecidableEq, Repr

/-- 一条审校发现：判定只用到 kind/severity/status，其余字段用于提示内容。 -/
structure Finding where
  id : String
  kind : Kind
  severity : Severity
  status : Status
  explanation : String
  deriving DecidableEq, Repr

/-- 要求修订的发现判定（与 C# `NovelBatchEngine.RequiresRevision` 逐条对应）。 -/
def requiresRevision (f : Finding) : Bool :=
  f.kind == Kind.verifiableConflict
    && (f.severity == Severity.major || f.severity == Severity.critical)
    && f.status == Status.open_

/-- 审校记账的 `NeedsRevision`：`report.Findings.Any(RequiresRevision)`。 -/
def needsRevision (findings : List Finding) : Bool :=
  findings.any requiresRevision

/-! ## B. 报告、进度与输入 -/

/-- 持久化审校报告（只保留判定与提示所需的维度）。 -/
structure Report where
  reportId : String
  bookId : String
  branchId : String
  chapterDocumentId : String
  scanned : List String
  unscanned : List String
  findings : List Finding
  deriving DecidableEq, Repr

/-- 上一轮审校步骤的进度记录（`ProgressBody` 的判定维度）。 -/
structure Progress where
  needsRevision : Bool
  reviewReportId : Option String
  deriving DecidableEq, Repr

/-- 上一轮审校/复核的步骤名（对应 C# `round == 0 ? "review" : $"recheck{round - 1}"`）。 -/
def previousReviewStep (round : Nat) : String :=
  if round = 0 then "review" else "recheck" ++ toString (round - 1)

/-- 按 id 读取报告的两种结局（对应 `GetReportAsync` 成功 / 抛 `NovelException`）。 -/
inductive ReadResult where
  /-- 读到报告。 -/
  | report (stored : Report)
  /-- 读取失败，携带 `NovelException.Failure.Code`（例如 `novel/not-found`）。 -/
  | failed (code : String)
  deriving DecidableEq, Repr

/-- 修订输入（对应 `RevisionBriefing`）：必修项与参考项分开。 -/
structure Input where
  reportId : String
  required : List Finding
  reference : List Finding
  deriving DecidableEq, Repr

/-- 读不到可用清单的原因（对应 `RevisionBriefingResult.Gap` 与进度里的缺口码）。 -/
inductive Gap where
  /-- 进度里没有 `ReviewReportId`（步骤名随轮次变化）。 -/
  | reportMissing (step : String)
  /-- 审校服务不在场。 -/
  | serviceUnavailable
  /-- 报告读不出来，携带失败码。 -/
  | reportUnreadable (code : String)
  /-- 报告不属于本章（书/分支/扫描集合不符）。 -/
  | reportMismatch
  /-- 报告里挑不出必修项（进度与报告两份权威不一致）。 -/
  | findingsEmpty
  deriving DecidableEq, Repr

/-- 缺口码（与 C# `RevisionBriefingResult.Gap` 的字符串逐字一致）。 -/
def Gap.code : Gap → String
  | .reportMissing step => "review-report-missing:" ++ step
  | .serviceUnavailable => "review-service-unavailable"
  | .reportUnreadable code => "review-report-unreadable:" ++ code
  | .reportMismatch => "review-report-mismatch"
  | .findingsEmpty => "revision-findings-empty"

/-- 修订步骤的裁决：调用模型（带输入）或跳过（带缺口码）。 -/
inductive Outcome where
  | call (input : Input)
  | skip (gaps : List String)
  deriving DecidableEq, Repr

/-! ## C. 修复前的规则：修订输入里没有任何发现清单 -/

/-- 修复前的修订输入：与起草共用上下文包，提示里没有任何审校发现。 -/
def beforeInput : Input :=
  { reportId := "", required := [], reference := [] }

/-- 修复前的裁决：`NeedsRevision` 为真就直接发修订调用，输入恒为空（报告、服务与读取结果都不参与）。 -/
def beforeStep (progress : Progress) (_service : Bool) (_read : ReadResult) (_round : Nat)
    (_bookId _branchId _chapterDoc : String) : Outcome :=
  if progress.needsRevision then .call beforeInput else .skip []

/-- 反例（修复前）：需要修订时发出的调用，输入恒为空的 `beforeInput`。 -/
theorem before_drops_the_findings (progress : Progress) (h : progress.needsRevision = true)
    (service : Bool) (read : ReadResult) (round : Nat) (bookId branchId chapterDoc : String) :
    beforeStep progress service read round bookId branchId chapterDoc = .call beforeInput := by
  simp [beforeStep, h]

/-- 反例（修复前，一般形式）：任意非空发现列表都不进入修订输入——包括触发修订的那条。 -/
theorem before_input_has_no_findings (progress : Progress) (h : progress.needsRevision = true)
    (service : Bool) (read : ReadResult) (round : Nat) (bookId branchId chapterDoc : String)
    (input : Input)
    (hcall : beforeStep progress service read round bookId branchId chapterDoc = .call input) :
    input.required = [] ∧ input.reference = [] := by
  have heq := before_drops_the_findings progress h service read round bookId branchId chapterDoc
  rw [heq] at hcall
  injection hcall with hinput
  rw [← hinput]
  exact ⟨rfl, rfl⟩

/-! ## D. 修复后的规则：按 id 读报告、必修/参考分开、拿不到就不调用 -/

/-- 报告是否属于本章（对应 C# 的书/分支/扫描集合/未扫描集合四条检查）。 -/
def matchesChapter (report : Report) (bookId branchId chapterDoc : String) : Bool :=
  report.bookId == bookId
    && report.branchId == branchId
    && report.scanned.contains chapterDoc
    && !report.unscanned.contains chapterDoc

/-- 读修订输入（对应 `LoadRevisionBriefingAsync`）：分支顺序与 C# 逐条一致。 -/
def resolve (progress : Progress) (service : Bool) (read : ReadResult) (round : Nat)
    (bookId branchId chapterDoc : String) : Except Gap Input :=
  match progress.reviewReportId with
  | none => .error (.reportMissing (previousReviewStep round))
  | some _ =>
    match service, read with
    | false, _ => .error .serviceUnavailable
    | true, .failed code => .error (.reportUnreadable code)
    | true, .report found =>
      if matchesChapter found bookId branchId chapterDoc then
        match found.findings.filter requiresRevision with
        | [] => .error .findingsEmpty
        | required =>
          .ok
            { reportId := found.reportId
              required := required
              reference :=
                found.findings.filter (fun f => f.status == Status.open_ && !requiresRevision f) }
      else .error .reportMismatch

/-- 修订步骤的裁决（对应 `RunReviseGateAsync`）：没有清单就跳过并记缺口，绝不假装有清单。 -/
def step (progress : Progress) (service : Bool) (read : ReadResult) (round : Nat)
    (bookId branchId chapterDoc : String) : Outcome :=
  if progress.needsRevision then
    match resolve progress service read round bookId branchId chapterDoc with
    | .ok input => .call input
    | .error gap => .skip ["revise-skipped:findings-unavailable", "revise-skip-cause:" ++ gap.code]
  else .skip []

/-! ### D.1 回归：任意报告上，必修集合恰好是「使 needsRevision 为真」的那些发现 -/

/-- 回归：`resolve` 成功时，报告里每一条要求修订的发现都在必修集合里。
    对任意报告、任意发现列表成立，不是对某个固定样例。 -/
theorem resolve_required_complete (progress : Progress) (stored : Report) (round : Nat)
    (bookId branchId chapterDoc : String) (input : Input)
    (hok : resolve progress true (.report stored) round bookId branchId chapterDoc = .ok input) :
    ∀ f, f ∈ stored.findings → requiresRevision f = true → f ∈ input.required := by
  intro f hmem hrequired
  unfold resolve at hok
  cases hrid : progress.reviewReportId with
  | none =>
    rw [hrid] at hok
    simp at hok
  | some rid =>
    rw [hrid] at hok
    cases hm : matchesChapter stored bookId branchId chapterDoc
    · simp [hm] at hok
    · simp only [hm] at hok
      cases hfilter : stored.findings.filter requiresRevision with
      | nil =>
        rw [hfilter] at hok
        simp at hok
      | cons head tail =>
        rw [hfilter] at hok
        injection hok with hinput
        rw [← hinput, ← hfilter]
        exact List.mem_filter.mpr ⟨hmem, hrequired⟩

/-- 回归：必修集合与审校记账同源——某条发现进了必修集合，`needsRevision` 就是真。 -/
theorem required_implies_needsRevision (findings : List Finding) (f : Finding)
    (hmem : f ∈ findings.filter requiresRevision) : needsRevision findings = true := by
  have hf : f ∈ findings := (List.mem_filter.mp hmem).1
  have hr : requiresRevision f = true := (List.mem_filter.mp hmem).2
  exact List.any_eq_true.mpr ⟨f, hf, hr⟩

/-- 回归：反方向——`needsRevision` 为真时必修集合非空（不会出现「说要修但清单是空的」）。 -/
theorem needsRevision_implies_required_nonempty (findings : List Finding)
    (h : needsRevision findings = true) : findings.filter requiresRevision ≠ [] := by
  unfold needsRevision at h
  rw [List.any_eq_true] at h
  obtain ⟨f, hf, hr⟩ := h
  intro hnil
  have : f ∈ ([] : List Finding) := hnil ▸ List.mem_filter.mpr ⟨hf, hr⟩
  exact List.not_mem_nil this

/-- 回归：非 open 的发现永远不会进必修集合（resolved/dismissed/waived 都不算）。 -/
theorem not_open_is_not_required (f : Finding) (hstatus : f.status ≠ Status.open_) :
    requiresRevision f = false := by
  simp [requiresRevision, hstatus]

theorem resolved_never_required (report : Report) (f : Finding)
    (hstatus : f.status ≠ Status.open_) (hmem : f ∈ report.findings.filter requiresRevision) :
    False := by
  have hr : requiresRevision f = true := (List.mem_filter.mp hmem).2
  rw [not_open_is_not_required f hstatus] at hr
  exact absurd hr (by simp)

/-- 回归：参考项与必修项不相交（同一发现不会既「必须修」又「仅供参考」）。 -/
theorem reference_excludes_required (report : Report) (f : Finding)
    (hmem : f ∈ report.findings.filter (fun x => x.status == Status.open_ && !requiresRevision x)) :
    requiresRevision f = false := by
  have hp : (f.status == Status.open_ && !requiresRevision f) = true :=
    (List.mem_filter.mp hmem).2
  simp only [Bool.and_eq_true] at hp
  simpa using hp.2

/-! ### D.2 回归：拿不到清单就不产生修订调用 -/

/-- 辅助：`resolve` 成功时必修集合一定非空（空集合走的是缺口分支）。 -/
theorem resolve_required_nonempty (progress : Progress) (service : Bool) (read : ReadResult)
    (round : Nat) (bookId branchId chapterDoc : String) (input : Input)
    (hok : resolve progress service read round bookId branchId chapterDoc = .ok input) :
    input.required ≠ [] := by
  intro hempty
  unfold resolve at hok
  cases hrid : progress.reviewReportId with
  | none =>
    rw [hrid] at hok
    simp at hok
  | some rid =>
    rw [hrid] at hok
    cases hservice : service
    · simp [hservice] at hok
    · simp only [hservice] at hok
      cases hread : read
      · rename_i stored
        simp only [hread] at hok
        cases hm : matchesChapter stored bookId branchId chapterDoc
        · simp [hm] at hok
        · simp only [hm] at hok
          cases hfilter : stored.findings.filter requiresRevision with
          | nil =>
            rw [hfilter] at hok
            simp at hok
          | cons head tail =>
            rw [hfilter] at hok
            injection hok with hinput
            rw [← hinput] at hempty
            simp at hempty
      · rename_i code
        simp [hread] at hok

/-- 回归（一般形式）：裁决为 `.call` 时必修集合一定非空——绝不在没有清单时假装修订。 -/
theorem call_implies_required_nonempty (progress : Progress) (service : Bool) (read : ReadResult)
    (round : Nat) (bookId branchId chapterDoc : String) (input : Input)
    (hcall : step progress service read round bookId branchId chapterDoc = .call input) :
    input.required ≠ [] := by
  by_cases hneeds : progress.needsRevision = true
  · simp only [step, hneeds] at hcall
    cases hres : resolve progress service read round bookId branchId chapterDoc with
    | ok resolved =>
      rw [hres] at hcall
      simp only [ite_true] at hcall
      injection hcall with hinput
      rw [← hinput]
      exact resolve_required_nonempty progress service read round bookId branchId chapterDoc
        resolved hres
    | error gap =>
      rw [hres] at hcall
      simp at hcall
  · have hf : progress.needsRevision = false := by
      cases hb : progress.needsRevision <;> simp_all
    simp only [step, hf] at hcall
    simp at hcall

/-! ### D.3 回归：四条缺口路径的缺口码与 C# 逐字一致 -/

/-- 步骤名规则：round 0 读 `review`。 -/
theorem previous_step_zero : previousReviewStep 0 = "review" := by
  simp [previousReviewStep]

/-- 步骤名规则：round n+1 读 `recheck{n}`。 -/
theorem previous_step_succ (round : Nat) : previousReviewStep (round + 1) = "recheck" ++ toString round := by
  simp [previousReviewStep]

/-- 缺口一（任意轮次）：进度里没有报告 id ⇒ 不调用，缺口码带该轮次的上一步步骤名。 -/
theorem missing_report_id_skips (round : Nat) (service : Bool) (read : ReadResult)
    (bookId branchId chapterDoc : String) :
    step { needsRevision := true, reviewReportId := none } service read round bookId branchId chapterDoc
      = .skip
          ["revise-skipped:findings-unavailable",
           "revise-skip-cause:" ++ (Gap.reportMissing (previousReviewStep round)).code] := by
  simp [step, resolve]

/-- 缺口二：审校服务不在场 ⇒ 不调用，缺口码是 `review-service-unavailable`（任意轮次与报告内容）。
    分支顺序与 C# 一致：进度里没有报告 id 时先报上一条件。 -/
theorem service_unavailable_skips (round : Nat) (read : ReadResult)
    (bookId branchId chapterDoc : String) (reportId : String) :
    step { needsRevision := true, reviewReportId := some reportId } false read round bookId branchId
        chapterDoc
      = .skip
          ["revise-skipped:findings-unavailable",
           "revise-skip-cause:" ++ Gap.serviceUnavailable.code] := by
  simp [step, resolve]

/-- 缺口三：报告读不出来 ⇒ 不调用，缺口码带读取失败的失败码（对任意失败码成立）。 -/
theorem unreadable_report_skips (progress : Progress) (reportId code : String)
    (hid : progress.reviewReportId = some reportId) (hneeds : progress.needsRevision = true)
    (round : Nat) (bookId branchId chapterDoc : String) :
    step progress true (.failed code) round bookId branchId chapterDoc
      = .skip
          ["revise-skipped:findings-unavailable",
           "revise-skip-cause:" ++ (Gap.reportUnreadable code).code] := by
  simp [step, resolve, hid, hneeds]

/-- 缺口四：报告不属于本章 ⇒ 不调用（不会把别章的冲突改到本章）。 -/
theorem mismatched_report_skips (progress : Progress) (stored : Report)
    (bookId branchId chapterDoc : String)
    (hid : progress.reviewReportId = some stored.reportId)
    (hneeds : progress.needsRevision = true)
    (hmatch : matchesChapter stored bookId branchId chapterDoc = false)
    (round : Nat) :
    step progress true (.report stored) round bookId branchId chapterDoc
      = .skip
          ["revise-skipped:findings-unavailable",
           "revise-skip-cause:" ++ Gap.reportMismatch.code] := by
  simp [step, resolve, hid, hneeds, hmatch]

/-- 缺口五：报告里挑不出必修项 ⇒ 不调用（进度与报告不一致时也不假装清单为空就是修完）。 -/
theorem empty_required_skips (progress : Progress) (stored : Report)
    (bookId branchId chapterDoc : String)
    (hid : progress.reviewReportId = some stored.reportId)
    (hneeds : progress.needsRevision = true)
    (hmatch : matchesChapter stored bookId branchId chapterDoc = true)
    (hempty : stored.findings.filter requiresRevision = [])
    (round : Nat) :
    step progress true (.report stored) round bookId branchId chapterDoc
      = .skip
          ["revise-skipped:findings-unavailable",
           "revise-skip-cause:" ++ Gap.findingsEmpty.code] := by
  simp [step, resolve, hid, hneeds, hmatch, hempty]

/-- 恢复一致性：同一报告内容、同一读取结果与同一进度必然得到同一裁决（重放不改变依据）。 -/
theorem resolve_deterministic (progress : Progress) (service : Bool) (read : ReadResult)
    (round : Nat) (bookId branchId chapterDoc : String) (i1 i2 : Input)
    (h1 : resolve progress service read round bookId branchId chapterDoc = .ok i1)
    (h2 : resolve progress service read round bookId branchId chapterDoc = .ok i2) : i1 = i2 := by
  rw [h1] at h2
  exact Except.ok.inj h2

/-! ## E. 反例与回归的可执行对照（`#eval` 输出见旧仓 longe-legacy 7d9f6a6 的 `formal/lean/findings/novel-revise-without-findings.md`） -/

/-- 样例：一条 open 的 major 可验证冲突（形态同真实试写第 3 章的第一条冲突，文字是与修订测试相同的合成样例）。 -/
def sampleFinding : Finding :=
  { id := "f-report-1-1", kind := Kind.verifiableConflict, severity := Severity.major,
    status := Status.open_, explanation := "雨量读数判断自相矛盾" }

/-- 样例：报告只含上面那条必修发现。 -/
def sampleReport : Report :=
  { reportId := "report-1", bookId := "book", branchId := "main",
    chapterDocumentId := "chapter-0003", scanned := ["chapter-0003"], unscanned := [],
    findings := [sampleFinding] }

/-- 样例：上一轮审校说需要修订，并留下报告 id。 -/
def sampleProgress : Progress :=
  { needsRevision := true, reviewReportId := some "report-1" }

-- 修复前的裁决：调用里没有发现清单（RED）。
#eval
  match beforeStep sampleProgress true (.report sampleReport) 0 "book" "main" "chapter-0003" with
  | .call input => s!"call required={input.required.length} reference={input.reference.length}"
  | .skip gaps => s!"skip {gaps}"

-- 修复后的裁决：必修项恰好是那条 major 冲突（GREEN）。
#eval
  match step sampleProgress true (.report sampleReport) 0 "book" "main" "chapter-0003" with
  | .call input =>
      s!"call required={input.required.map (fun f : Finding => f.id)} reference={input.reference.length}"
  | .skip gaps => s!"skip {gaps}"

-- 修复后的缺口路径：服务不在场（GREEN）。
#eval step sampleProgress false (.report sampleReport) 0 "book" "main" "chapter-0003"

-- 修复后的缺口路径：报告读取失败（GREEN）。
#eval step sampleProgress true (.failed "novel/not-found") 0 "book" "main" "chapter-0003"

-- 修复后的缺口路径：round 2 的报告 id 缺失，缺口码带 `recheck1`（GREEN）。
#eval step { needsRevision := true, reviewReportId := none } true (.report sampleReport) 2
  "book" "main" "chapter-0003"

/-- 反例的判定（修复前的规则）：样例里那条必修发现不在调用输入的必修集合中。 -/
theorem sample_before_drops_required (input : Input)
    (hcall : beforeStep sampleProgress true (.report sampleReport) 0 "book" "main" "chapter-0003"
      = .call input) :
    sampleFinding ∉ input.required := by
  have hempty :=
    before_input_has_no_findings sampleProgress rfl true (.report sampleReport) 0 "book" "main"
      "chapter-0003" input hcall
  rw [hempty.1]
  simp

/-- 样例的必修判定确实是「要求修订」。 -/
theorem sample_requires_revision : requiresRevision sampleFinding = true := by decide

end LongeFormal.Novel.RevisionInput
