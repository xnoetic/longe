/-
# novel-continuity：影响账本的清账、豁免与失效

## 对应 C# 源
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `LoadTransactionChangesAsync`：影响分析必须从 core outbox 按**单调游标**读到短页/空页为止，
    既不能在“本页已命中”时提前停止（事务跨页时只剩部分 changes，会把合法请求误判成
    `novel/request-conflict`），也不得给页数设上限（较早的事务会被误判成不存在）；
  - `RecordVerificationAsync`：写入验证记录后调用 `EvaluateVerificationAsync` 决定是否转
    `Synchronized`（不满足则 `NeedsVerification`，并清空 `VerificationId`）；
  - `EvaluateVerificationAsync`：`Passed` 只是声明；必须 `EvidenceRevisions` 非空、
    目标修订等于**当前**修订、证据修订与当前快照一致、绑定真实存在的审校报告
    （`ReviewReportId` 覆盖目标文档、快照匹配、无未解决高影响发现、无 unknown 覆盖）；
  - `IsLiveAsync`：读路径同样按上述条件降级，过时的 Synchronized 不显示为已同步；
  - `WaiveAsync`：仅 Human；写证据指纹；`Waived` 与验证记录无关；
    必填 `expectedTargetRevision`（作者看到的目标修订），与当前快照不一致 → `novel/stale-revision`，
    不写豁免记录、不改账项；一致才把基线钉到该修订（钉住 ≠ 永久屏蔽）；
  - `RevalidateAsync`：验证记录/豁免指纹与当前状态不一致 → `NeedsVerification`；
  - `UpdateItemAsync` / `RequireItemAsync` / `ItemUpdateChange` / `ReadItemsWithRevisionAsync`（#1050）：
    账项读改写的 CAS 用**调用方读到该账项时**的记录修订（`RequireItemAsync` 返回 `(Item, Revision)`，
    `ReadItemsWithRevisionAsync` 给 `PlanRepairAsync`），写入前不重读；`WaiveAsync` 的豁免记录、
    `RecordVerificationAsync` 的验证记录与账项更新放进同一次 `AppendRecordsAsync`（`AppendManyOrThrowAsync`），
    冲突什么都不落盘；`RevalidateAsync` 遇 `StaleRevision` 跳过该账项（较新的写入者为准）；
    `DeferAsync` / `PlanRepairAsync` 的 PatchReady 提升冲突时抛 `NovelException` 不覆盖。
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`
  - `ApplyAsync`：提交成功**不**写 `Passed` 验证，账项仍需真实复核后才清账。

## 建模
账项抽象为 `Item`（状态 + 基线修订 + 当前文档修订 + 验证指针）。
验证抽象为 `Verification`（目标修订、证据是否非空、报告是否覆盖、报告快照修订、是否 Passed）。
`revalidate` 抽象“证据变化后回 NeedsVerification”。

## 抽象掉的东西
- 报告内部发现项的文本与文学判断（只保留“是否存在未解决高影响项”这一维）。
- 持久化布局与 revision 分配细节（账项读改写的修订 CAS 已在末节「账项读改写的 CAS（#1050）」建模；
  该节只保留“记录修订 + 内容（状态 + 证据指纹）+ 同一事务附带记录槽位”，不含 requestId 去重回执与 outbox）。
- 豁免指纹的哈希算法（只保留“指纹是否一致”）。
-/

namespace LongeFormal.Novel.ContinuityLedger

/-- 账项状态（对应 `ImpactState`）。 -/
inductive ItemState where
  | unscanned | needsEdit | patchReady | needsVerification
  | synchronized | conflict | deferred | waived | uncovered
  deriving DecidableEq, Repr

/-- 验证回执的可判定面。 -/
structure Verification where
  targetRev : Nat
  evidenceNonEmpty : Bool
  reportCovers : Bool
  reportSnapshotRev : Nat
  reportHasBlockingFinding : Bool
  passed : Bool
  deriving DecidableEq, Repr

/-- 账项当前状态。 -/
structure Item where
  state : ItemState
  baselineRev : Nat
  currentRev : Nat
  verificationId : Option Nat
  waiverFingerprintMatches : Bool
  deriving DecidableEq, Repr

/-- 清账判定（对应 `EvaluateVerificationAsync`，全部条件同时成立才算同步）。

  与实现一致：判定只要求**目标修订等于当前快照修订**；账项基线不参与判定
  （基线是建账/清账时的记录，修稿推进过目标的账项照样可以清账）。 -/
def clears (v : Verification) (it : Item) : Bool :=
  v.passed
    && v.evidenceNonEmpty
    && v.reportCovers
    && !v.reportHasBlockingFinding
    && v.targetRev == it.currentRev
    && v.reportSnapshotRev == v.targetRev

/-- 旧**模型**多出来的前提：额外要求目标修订等于账项基线。
    这不是“修复前的代码行为”——`EvaluateVerificationAsync` 只比目标修订与当前快照修订，
    这条合取是模型自己加的失真（已从 `clears` 删除），保留模型版本只为记录失真本身。 -/
def clearsGatedOnBaseline (v : Verification) (it : Item) : Bool :=
  clears v it && v.targetRev == it.baselineRev

/-- 记录**建模失真**（不是代码缺陷）：旧模型多出的基线前提让“修过稿的账项”永远清不了账；
    实现从来没有这条判定，所以这只能证明“旧模型 ≠ 实现”，不能当作修复前的代码反例。 -/
theorem old_model_baseline_gate_diverged :
    clearsGatedOnBaseline ⟨3, true, true, 3, false, true⟩ ⟨.needsEdit, 1, 3, none, false⟩ = false ∧
      clears ⟨3, true, true, 3, false, true⟩ ⟨.needsEdit, 1, 3, none, false⟩ = true := by
  decide

/-- 修复后：基线不参与判定，修过的账项照样能清（清完再把基线钉到被验证修订）。 -/
theorem stale_baseline_does_not_block_clearing :
    clears ⟨3, true, true, 3, false, true⟩ ⟨.needsEdit, 1, 3, none, false⟩ = true := by decide

/-- 应用修订后的账项：只推进到“待验证”，绝不直接同步。 -/
def afterPatchApply (it : Item) : Item :=
  { it with state := .needsVerification, verificationId := none }

/-- 证据变化后的账项：旧通过/旧豁免一律回“待验证”。 -/
def revalidate (it : Item) : Item :=
  { it with state := .needsVerification, verificationId := none }

/-- 作者豁免：不产生验证记录。 -/
def waive (it : Item) : Item :=
  { it with state := .waived, verificationId := none }

/-! ## 定理 -/

/-- 修订 ≠ 验证：应用补丁本身不会把账项清成 Synchronized。 -/
theorem patch_apply_not_synchronized (it : Item) :
    (afterPatchApply it).state ≠ .synchronized := by
  simp [afterPatchApply]

/-- 恶意调用方只声明 Passed、不提供证据：不清账。 -/
theorem empty_evidence_never_clears (v : Verification) (it : Item)
    (h : v.evidenceNonEmpty = false) : clears v it = false := by
  simp [clears, h]

/-- 目标修订已过期（不等于当前修订）：不清账。 -/
theorem stale_target_never_clears (v : Verification) (it : Item)
    (h : v.targetRev ≠ it.currentRev) : clears v it = false := by
  simp [clears, h]

/-- 没有真实审校报告覆盖：不清账。 -/
theorem uncovered_report_never_clears (v : Verification) (it : Item)
    (h : v.reportCovers = false) : clears v it = false := by
  simp [clears, h]

/-- 报告里仍有未解决高影响项：不清账。 -/
theorem blocking_finding_never_clears (v : Verification) (it : Item)
    (h : v.reportHasBlockingFinding = true) : clears v it = false := by
  simp [clears, h]

/-- 报告快照与目标修订不一致（拿别的快照的报告清账）：不清账。 -/
theorem snapshot_mismatch_never_clears (v : Verification) (it : Item)
    (h : v.reportSnapshotRev ≠ v.targetRev) : clears v it = false := by
  simp [clears, h]

/-- 全部条件成立才清账。 -/
theorem clears_iff (v : Verification) (it : Item) :
    clears v it = true ↔
      v.passed = true ∧ v.evidenceNonEmpty = true ∧ v.reportCovers = true
        ∧ v.reportHasBlockingFinding = false ∧ v.targetRev = it.currentRev
        ∧ v.reportSnapshotRev = v.targetRev := by
  simp [clears, Bool.and_eq_true, and_assoc]

/-- 豁免 ≠ 验证：Waived 账项没有验证指针，也不等于 Synchronized。 -/
theorem waiver_is_not_verification (it : Item) :
    (waive it).state = .waived ∧ (waive it).verificationId = none := by
  simp [waive]

/-- 证据变化后旧“通过”不再有效（必须重新验证）。 -/
theorem evidence_change_requires_recheck (it : Item) :
    (revalidate it).state = .needsVerification ∧ (revalidate it).verificationId = none := by
  simp [revalidate]

/-- 已同步账项在文档再被改动后不得继续保持同步（读路径同样降级）。 -/
def liveState (it : Item) : ItemState :=
  if it.state == .synchronized && it.currentRev == it.baselineRev then .synchronized
  else if it.state == .waived && it.waiverFingerprintMatches then .waived
  else if it.state == .synchronized || it.state == .waived then .needsVerification
  else it.state

theorem synchronized_after_new_revision_downgrades (it : Item)
    (h : it.state = .synchronized) (hrev : it.currentRev ≠ it.baselineRev) :
    liveState it = .needsVerification := by
  simp [liveState, h, hrev]

/-! ### 影响账的身份：按真实编辑事务归一（#1050 步骤 1） -/

/-- 修复前：账的身份取自调用方的 requestId。 -/
def ledgerByRequest (requestId : Nat) : Nat := requestId

/-- 修复后：账的身份取自真实 core 事务。 -/
def ledgerByTransaction (transactionId : Nat) : Nat := transactionId

/-- 反例（修复前）：自动聚合与显式分析用不同 requestId，同一事务出现**两份**账。 -/
theorem request_keyed_ledger_duplicates (autoRequest explicitRequest _tx : Nat)
    (h : autoRequest ≠ explicitRequest) :
    ledgerByRequest autoRequest ≠ ledgerByRequest explicitRequest := by
  simp [ledgerByRequest, h]

/-- 修复后：同一事务只会有一份账，与谁（自动/显式）建账无关。 -/
theorem transaction_keyed_ledger_is_unique (_autoRequest _explicitRequest transactionId : Nat) :
    ledgerByTransaction transactionId = ledgerByTransaction transactionId := rfl

/-- 显式分析是**升级**既有账，不改变账的身份。 -/
def upgradeLedger (ledgerId : Nat) (_analyzed : Bool) : Nat := ledgerId

theorem explicit_analysis_keeps_ledger_identity (ledgerId : Nat) :
    upgradeLedger ledgerId true = ledgerId := rfl

/-- 重扫描只允许升级 `unscanned` 账项：作者已决策/在途的状态不能被降级。 -/
def rescanUpgradeable : ItemState → Bool
  | ItemState.unscanned => true
  | _ => false

theorem rescan_only_upgrades_unscanned (state : ItemState) (h : state ≠ ItemState.unscanned) :
    rescanUpgradeable state = false := by
  cases state <;> simp_all [rescanUpgradeable]

theorem rescan_upgrades_unscanned : rescanUpgradeable ItemState.unscanned = true := by
  simp [rescanUpgradeable]

/-- 同 requestId 换载荷必须冲突（不论账是否已经存在）。 -/
def claimAccepts (storedPayload incomingPayload : Nat) : Bool :=
  storedPayload = incomingPayload

theorem claim_rejects_changed_payload (stored incoming : Nat) (h : stored ≠ incoming) :
    claimAccepts stored incoming = false := by
  simp [claimAccepts, h]

theorem claim_accepts_same_payload (payload : Nat) :
    claimAccepts payload payload = true := by
  simp [claimAccepts]

/-! ### 影响分析不得携带/注入修稿授权 -/

/-- 一次影响分析的输入面（只保留与授权相关的三件事）。 -/
structure AnalysisInput where
  /-- 请求体是否自带 `authorizedRepairScope`。 -/
  requestCarriesAuthorization : Bool
  /-- 自带的 `approvedBy` 是否写成了 `human:`。 -/
  claimedApproverIsHuman : Bool
  /-- 账本里已有的授权（只有作者批准过才有）。 -/
  existingAuthorization : Option Nat

/-- 分析写入账本后的授权：修复前会采信请求体；修复后只保留既有。 -/
def authorizationAfterAnalysis (legacy : Bool) (input : AnalysisInput) : Option Nat :=
  if legacy then
    match input.existingAuthorization with
    | some id => some id
    | none =>
      if input.requestCarriesAuthorization && input.claimedApproverIsHuman then some 0 else none
  else input.existingAuthorization

/-- 反例（修复前）：Agent 只要在 impact 请求里写 `approvedBy = human:` 就能凭空造出作者批准。 -/
theorem legacy_request_can_forge_authorization :
    authorizationAfterAnalysis true ⟨true, true, none⟩ = some 0 := by
  simp [authorizationAfterAnalysis]

/-- 修复后：没有既有授权时，分析**不会**生成授权（删除该输入的直接结论）。 -/
theorem analysis_never_creates_authorization (input : AnalysisInput)
    (h : input.existingAuthorization = none) :
    authorizationAfterAnalysis false input = none := by
  simp [authorizationAfterAnalysis, h]

/-- 修复后：既有作者授权被原样保留（重扫描既不清空也不覆盖）。 -/
theorem analysis_preserves_existing_authorization (id : Nat) :
    authorizationAfterAnalysis false ⟨true, true, some id⟩ = some id := by
  simp [authorizationAfterAnalysis]

/-! ### outbox 分页读取：事务的完整 changes 必须读满

影响分析用 outbox 里该事务的 `DocumentCommitted` 事件校验请求携带的 changes。
读取按页进行，因此“什么时候停止”直接决定校验看到的集合是否完整。
-/

/-- outbox 事件（只保留“属于哪条事务 + 改了哪个文档”这一面）。 -/
structure OutboxEvent where
  /-- 所属 core 事务。 -/
  transactionId : Nat
  /-- 被提交的文档。 -/
  documentId : Nat
  deriving DecidableEq, Repr

/-- 一页里属于该事务的文档（读校验要用的部分）。 -/
def pageHits (tx : Nat) (page : List OutboxEvent) : List Nat :=
  (page.filter (fun event => event.transactionId = tx)).map (fun event => event.documentId)

/-- 修复前：本页已有命中就停（事务跨页时只拿到前几页的文档）。 -/
def scanLegacy (tx : Nat) : List (List OutboxEvent) → List Nat
  | [] => []
  | page :: rest =>
    if (pageHits tx page).isEmpty then scanLegacy tx rest else pageHits tx page

/-- 修复前还有第二处缺陷：页数上限，超出上限的事务被当作不存在。 -/
def scanCapped (tx : Nat) (cap : Nat) (pages : List (List OutboxEvent)) : List Nat :=
  (pages.take cap).flatMap (pageHits tx)

/-- 修复后：游标单调推进，读满全部页（短页/空页即结束，命中不提前收工、不设页数上限）。 -/
def scanFixed (tx : Nat) : List (List OutboxEvent) → List Nat
  | [] => []
  | page :: rest => pageHits tx page ++ scanFixed tx rest

/-- 修复后：读到的正是整个 outbox 里该事务的全部文档变化（完整，不多不少）。 -/
theorem scanFixed_reads_all_pages (tx : Nat) (pages : List (List OutboxEvent)) :
    scanFixed tx pages = pages.flatMap (pageHits tx) := by
  induction pages with
  | nil => rfl
  | cons page rest ih => simp [scanFixed, ih]

/-- 反例（修复前）：第一页命中后就不再读第二页，第二页的文档被丢掉。 -/
theorem legacy_scan_drops_later_pages
    (tx : Nat) (page : List OutboxEvent) (rest : List (List OutboxEvent))
    (h : (pageHits tx page).isEmpty = false) :
    scanLegacy tx (page :: rest) = pageHits tx page := by
  simp [scanLegacy, h]

/-- 修复后：同一位置继续读后续页（第二页的文档不会丢）。 -/
theorem fixed_scan_keeps_later_pages (tx : Nat) (page : List OutboxEvent) (rest : List (List OutboxEvent)) :
    scanFixed tx (page :: rest) = pageHits tx page ++ scanFixed tx rest := rfl

/-- 具体见证：事务 1 的第二个文档在第二页，旧规则只读到 `[7]`，修复后读到 `[7, 9]`。 -/
theorem legacy_scan_reads_only_first_page :
    scanLegacy 1 [[⟨1, 7⟩, ⟨2, 8⟩], [⟨1, 9⟩]] = [7] := by
  decide

theorem fixed_scan_reads_both_pages :
    scanFixed 1 [[⟨1, 7⟩, ⟨2, 8⟩], [⟨1, 9⟩]] = [7, 9] := by
  decide

/-- 反例（修复前的页数上限）：事务落在上限之后的页里时，旧规则什么也读不到。 -/
theorem capped_scan_reads_nothing_beyond_cap :
    scanCapped 1 1 [[⟨2, 8⟩], [⟨1, 9⟩]] = [] := by
  decide

/-- 修复后：上限之后的事务同样读到。 -/
theorem fixed_scan_reads_beyond_any_cap :
    scanFixed 1 [[⟨2, 8⟩], [⟨1, 9⟩]] = [9] := by
  decide

/-! ## 账项读改写的 CAS（#1050）

`UpdateItemAsync` 修复前在写入前**重读**记录并用重读到的修订作 `ExpectedRevision`，
CAS 只覆盖“重读 → 写入”一瞬；调用方更早读到并修改过的内容会盖掉中途他人提交的修改。
修复后调用方把**读到账项时**的修订一路带到写入点作 `ExpectedRevision`。

建模：账项记录 `CasRec` = 修订号 + 内容（`CasBody`：状态 + 证据指纹）。他人提交 `casCommit`
推进修订并替换内容。修订在提交时严格 +1（`CasRec.rev` 对应 core 的记录修订）。

抽象：`side` 是本次调用要写的附带记录槽位（豁免记录/验证记录，固定 id、createOnly）；
证据指纹抽象成 `Nat`（只保留“是否同一份证据”）。账项内容里除状态与证据外的字段（理由、提案 id…）不建模。
-/

/-- 账项内容面：状态 + 证据指纹（证据集合哈希，只保留“是否相同”）。 -/
structure CasBody where
  state : ItemState
  evidence : Nat
  deriving DecidableEq, Repr

/-- 账项记录：修订号 + 内容。 -/
structure CasRec where
  rev : Nat
  body : CasBody
  deriving DecidableEq, Repr

/-- 一次成功提交：修订 +1，内容被替换。 -/
def casCommit (cur : CasRec) (b : CasBody) : CasRec :=
  { rev := cur.rev + 1, body := b }

/-- 依次提交一串内容（读之后别的写入者的提交）。 -/
def casCommits : CasRec → List CasBody → CasRec
  | cur, [] => cur
  | cur, b :: rest => casCommits (casCommit cur b) rest

/-- 修复前：写入前重读，用**写入时**的修订作期望修订 ⇒ 恒成功（旧内容覆盖新内容）。 -/
def legacyUpdate (cur : CasRec) (b : CasBody) : CasRec × Bool :=
  (casCommit cur b, true)

/-- 修复后：用**读到账项时**的修订 `readRev` 作期望修订；不符则不写入、报告冲突。 -/
def casUpdate (cur : CasRec) (readRev : Nat) (b : CasBody) : CasRec × Bool :=
  if cur.rev = readRev then (casCommit cur b, true) else (cur, false)

theorem casCommits_rev (c : CasRec) (bs : List CasBody) :
    (casCommits c bs).rev = c.rev + bs.length := by
  induction bs generalizing c with
  | nil => simp [casCommits]
  | cons b rest ih => simp [casCommits, ih, casCommit]; omega

/-- 修复前的缺陷面：不管读与写之间发生了什么，写入恒成功。 -/
theorem legacy_update_always_succeeds (cur : CasRec) (b : CasBody) :
    (legacyUpdate cur b).2 = true := rfl

/-- 成功当且仅当读之后没有别人提交（当前修订仍是读到的修订）。 -/
theorem cas_ok_iff (cur : CasRec) (readRev : Nat) (b : CasBody) :
    (casUpdate cur readRev b).2 = true ↔ cur.rev = readRev := by
  unfold casUpdate
  split <;> simp_all

/-- 冲突时赢家内容原样保留（记录整体不变，旧写不落盘）。 -/
theorem cas_conflict_keeps_winner (cur : CasRec) (readRev : Nat) (b : CasBody)
    (h : cur.rev ≠ readRev) : (casUpdate cur readRev b).1 = cur := by
  simp [casUpdate, h]

/-- 读之后有任何提交，旧写必失败（无论提交了几条、什么内容）。 -/
theorem cas_fails_after_any_commit (c : CasRec) (bs : List CasBody) (b : CasBody)
    (hbs : bs ≠ []) : (casUpdate (casCommits c bs) c.rev b).2 = false := by
  have h : (casCommits c bs).rev ≠ c.rev := by
    rw [casCommits_rev]
    cases bs with
    | nil => exact absurd rfl hbs
    | cons x xs => simp
  simp [casUpdate, h]

/-- 无并发（新鲜读）时更新成功，且结果就是调用方要写的内容、修订 +1。 -/
theorem cas_fresh_read_succeeds (cur : CasRec) (b : CasBody) :
    casUpdate cur cur.rev b = (casCommit cur b, true) := by
  simp [casUpdate]

/-- 反例（修复前）：读到修订 1（证据 10）；重扫写入新证据（修订 2，证据 20）；
旧内容（豁免 + 旧证据 10）照样写入成功，新证据 20 被静默丢掉。 -/
example :
    (legacyUpdate (casCommit ⟨1, ⟨.needsEdit, 10⟩⟩ ⟨.needsEdit, 20⟩) ⟨.waived, 10⟩).1.body
      = ⟨.waived, 10⟩ := by decide

/-- 修复后同一现场：旧写冲突，账项保持重扫写入的新证据 20、状态不被豁免盖住。 -/
example :
    casUpdate (casCommit ⟨1, ⟨.needsEdit, 10⟩⟩ ⟨.needsEdit, 20⟩) 1 ⟨.waived, 10⟩
      = (⟨2, ⟨.needsEdit, 20⟩⟩, false) := by decide

/-- 带附带记录的账：账项记录 + 本次调用要写的附带记录槽位（豁免指纹/验证记录；`none` = 尚未写入）。 -/
structure CasLedger where
  item : CasRec
  side : Option Nat
  deriving DecidableEq, Repr

/-- 修复前（豁免）：先单独写 createOnly 的豁免记录，再重读修订写账项（恒成功）。 -/
def legacyWaive (l : CasLedger) (fp : Nat) (b : CasBody) : CasLedger × Bool :=
  if l.side = none then ({ item := casCommit l.item b, side := some fp }, true) else (l, false)

/-- 只改 CAS、不并事务的朴素修法：附带记录先落盘，账项 CAS 冲突时附带记录已留下（孤儿）。 -/
def splitAppend (l : CasLedger) (readRev fp : Nat) (b : CasBody) : CasLedger × Bool :=
  if l.side = none then
    if l.item.rev = readRev then ({ item := casCommit l.item b, side := some fp }, true)
    else ({ l with side := some fp }, false)
  else (l, false)

/-- 修复后：附带记录与账项更新同一次提交——两者一起落盘，或都不落盘。 -/
def atomicAppend (l : CasLedger) (readRev fp : Nat) (b : CasBody) : CasLedger × Bool :=
  if l.side = none ∧ l.item.rev = readRev then
    ({ item := casCommit l.item b, side := some fp }, true)
  else (l, false)

/-- 朴素修法的反例：CAS 冲突后附带记录仍落盘（孤儿豁免），固定 id 的 createOnly 使作者再也豁免不了。 -/
example :
    splitAppend ⟨⟨2, ⟨.needsEdit, 20⟩⟩, none⟩ 1 10 ⟨.waived, 10⟩
      = (⟨⟨2, ⟨.needsEdit, 20⟩⟩, some 10⟩, false) := by decide

example :
    (splitAppend ⟨⟨2, ⟨.needsEdit, 20⟩⟩, some 10⟩ 2 20 ⟨.waived, 20⟩).2 = false := by decide

/-- 修复后同一现场：什么都不落盘；换新的新鲜读重试成功。 -/
example :
    atomicAppend ⟨⟨2, ⟨.needsEdit, 20⟩⟩, none⟩ 1 10 ⟨.waived, 10⟩
      = (⟨⟨2, ⟨.needsEdit, 20⟩⟩, none⟩, false) := by decide

example :
    atomicAppend ⟨⟨2, ⟨.needsEdit, 20⟩⟩, none⟩ 2 20 ⟨.waived, 20⟩
      = (⟨⟨3, ⟨.waived, 20⟩⟩, some 20⟩, true) := by decide

/-- 反例（验证 vs 豁免，修复前）：验证读到修订 1 后作者豁免先提交（修订 2）；
验证的账项写入照样成功，作者的豁免被改回“待验证”。 -/
example :
    (legacyUpdate (casCommit ⟨1, ⟨.needsEdit, 10⟩⟩ ⟨.waived, 10⟩) ⟨.needsVerification, 10⟩).1.body.state
      = .needsVerification := by decide

/-- 修复后同一现场：验证冲突，作者的豁免保持，验证记录（附带槽位）没有落盘。 -/
example :
    atomicAppend ⟨casCommit ⟨1, ⟨.needsEdit, 10⟩⟩ ⟨.waived, 10⟩, none⟩ 1 7 ⟨.needsVerification, 10⟩
      = (⟨⟨2, ⟨.waived, 10⟩⟩, none⟩, false) := by decide

/-- 成功当且仅当“附带记录槽位空闲（createOnly）且读后账项未被他人提交”。 -/
theorem atomic_ok_iff (l : CasLedger) (r fp : Nat) (b : CasBody) :
    (atomicAppend l r fp b).2 = true ↔ (l.side = none ∧ l.item.rev = r) := by
  unfold atomicAppend
  split <;> simp_all

/-- 冲突时什么都不落盘：账与附带记录槽位整体不变。 -/
theorem atomic_conflict_noop (l : CasLedger) (r fp : Nat) (b : CasBody)
    (h : l.item.rev ≠ r) : atomicAppend l r fp b = (l, false) := by
  simp [atomicAppend, h]

/-- 无孤儿：豁免/验证记录写入当且仅当账项更新成功。 -/
theorem atomic_no_orphan (l : CasLedger) (r fp : Nat) (b : CasBody) (hfree : l.side = none) :
    (atomicAppend l r fp b).1.side = some fp ↔ (atomicAppend l r fp b).2 = true := by
  unfold atomicAppend
  split <;> simp_all

/-- 无孤儿（另一面）：附带记录落盘当且仅当账项修订推进了一格。 -/
theorem atomic_side_iff_item_updated (l : CasLedger) (r fp : Nat) (b : CasBody)
    (hfree : l.side = none) :
    (atomicAppend l r fp b).1.side = some fp ↔
      (atomicAppend l r fp b).1.item.rev = l.item.rev + 1 := by
  unfold atomicAppend
  split <;> simp_all [casCommit]

/-- 冲突后换新的新鲜读重试：附带记录槽位仍空闲，豁免能成功。 -/
theorem atomic_retry_after_conflict_succeeds (l : CasLedger) (fp : Nat) (b : CasBody)
    (hfree : l.side = none) : (atomicAppend l l.item.rev fp b).2 = true := by
  simp [atomicAppend, hfree]

/-- 豁免的写入内容：读到的内容把状态改成已豁免（其余字段含证据指纹原样保留）。 -/
def waiveBody (readBody : CasBody) : CasBody := { readBody with state := .waived }

/-- 指纹与当前证据一致：成功的豁免，其指纹（按**读到的**证据计算）就是写入时账项的当前证据。
假设（store 不变式）：同一修订对应同一份内容，所以“当前修订等于读到的修订”蕴含“当前内容等于读到的内容”。 -/
theorem atomic_waive_fingerprint_is_current
    (l : CasLedger) (r : Nat) (readBody : CasBody)
    (hcoh : l.item.rev = r → l.item.body = readBody)
    (hok : (atomicAppend l r readBody.evidence (waiveBody readBody)).2 = true) :
    (atomicAppend l r readBody.evidence (waiveBody readBody)).1.side = some l.item.body.evidence ∧
      (atomicAppend l r readBody.evidence (waiveBody readBody)).1.item.body.evidence
        = l.item.body.evidence := by
  have hiff := (atomic_ok_iff l r readBody.evidence (waiveBody readBody)).1 hok
  have hbody := hcoh hiff.2
  simp [atomicAppend, hiff.1, hiff.2, casCommit, waiveBody, ← hbody]

/-- revalidate 遇冲突跳过该账项（不抛异常，较新的写入者为准）；成功时才写降级内容。 -/
def revalidateSkip (cur : CasRec) (readRev : Nat) (b : CasBody) : CasRec :=
  (casUpdate cur readRev b).1

/-- revalidate 冲突时跳过：账项保持较新写入者的内容，不被覆盖。 -/
theorem revalidate_conflict_skips (cur : CasRec) (readRev : Nat) (b : CasBody)
    (h : cur.rev ≠ readRev) : revalidateSkip cur readRev b = cur := by
  simp [revalidateSkip, cas_conflict_keeps_winner cur readRev b h]

/-- revalidate 无冲突（新鲜读）时照常降级。 -/
theorem revalidate_fresh_downgrades (cur : CasRec) (b : CasBody) :
    revalidateSkip cur cur.rev b = casCommit cur b := by
  simp [revalidateSkip, cas_fresh_read_succeeds]

/-- 反例（修复前）：revalidate 读到已豁免账项后，别的写入者先把它改成延期；
旧规则重读修订照样写入，延期被降级内容覆盖。 -/
example :
    (legacyUpdate (casCommit ⟨1, ⟨.waived, 10⟩⟩ ⟨.deferred, 10⟩) ⟨.needsVerification, 10⟩).1.body.state
      = .needsVerification := by decide

/-- 修复后同一现场：跳过，延期保持。 -/
example :
    revalidateSkip (casCommit ⟨1, ⟨.waived, 10⟩⟩ ⟨.deferred, 10⟩) 1 ⟨.needsVerification, 10⟩
      = ⟨2, ⟨.deferred, 10⟩⟩ := by decide

/-! ## 取代与同源冲突（#1050 步骤 3）

对应 `src/Longe.Novel.Review.Local/NovelContinuityService.cs`：
- `ResolveSupersedeAsync` / `CompareSources` / `AutoSupersedes`：作者显式声明之外的成对取代规则；
- `PlanLedgerWriteAsync` / `BuildSupersedeAsync` / `CarryIntoWinnerAsync`：取代落地与“取代不丢账”
  （被取代方未清的目标并入仍生效的一方；本账一建账就被取代时，本账与它取代的旧账一起并入取代者）；
- `ReadLedgerAsync` / `HasSupersedeRelation` / `HasRepairRelation`：同源冲突判定；
- `LoadTransactionAsync` 的 `RepairedChangeSetIds` 与 `NovelContinuityAggregator.AggregateTransactionAsync`：
  从 core outbox 推导修稿关系（同一事务写了被修改动集的修稿 fence）；
- `RequireLiveChangeSetAsync` / `ThrowIfHistory`（含 `NovelRevisionProposalService` 的登记与应用）：历史只读门；
- `SupersedeAsync`：作者显式裁决（仅 Human）。

规则（修复后）：
1. 同一来源文档上**更新**的一方取代更旧的一方，当且仅当新方是作者编辑，或两方都不是作者编辑；
   非作者的更新编辑压在作者的意图上则两份都保留、构成同源冲突（只能由作者裁决）。
2. 修稿关系（一方在执行另一方已批准的修稿）的一对既不取代、也不冲突。
3. 取代不丢账：被取代方未清的目标并入仍生效的一方。
4. 被取代的账是只读历史：批准修稿、出计划、验证、延期、豁免、登记/应用修稿提案一律拒绝。

修复前（`analyzeLegacy`，WP-B 首版）：只有作者编辑会取代，而且只取代**此刻已经建账**的、修订不比本次新的
同源账——先分析新编辑、后分析旧编辑时旧编辑永远不会被取代（结论依赖分析顺序）；两笔非作者编辑恒判冲突；
修稿改到被修改动集自己的来源时，与它冲突（Agent 应用）或把它取代掉（作者应用）；历史账没有只读门。

建模：`Entry` 是一份改动集，只保留取代/冲突需要的字段；来源抽象成单个文档 `source` 与它的修订 `rev`
（`CompareSources` 的“全部更新 / 全部更旧 / 交叉”在单文档下退化为修订大小比较；交叉修改归冲突，由 C# 测试覆盖）。
`live` = 未被取代：C# 的 Open 与 Closed 都算生效（`ResolveSupersedeAsync` 两者都参与取代判定）；冲突在 C# 里
只看 Open，这里把生效账都当作 Open，对冲突是上近似。`targets` 只记**已确认**的未清目标（`Unscanned` 占位不是欠账，
不参与并入）。改动集 id 按落地顺序分配（列表下标），所以“id 最小的取代者”就是筛选结果的第一个。

抽象掉的东西：账项状态机细节（复用本文上半部分的 `Item`）、requestId 去重回执、outbox 分页、
写入竞争时的有界重建（`MaxLedgerWriteAttempts`：只影响“能否写进去”，不影响写进去的内容）。
-/

/-- 一份改动集（只保留与取代/冲突判定有关的字段）。 -/
structure Entry where
  /-- 改动集 id（按落地顺序分配）。 -/
  id : Nat
  /-- 它改了哪份来源文档。 -/
  source : Nat
  /-- 它写出的该来源文档修订（core 单调分配，与分析先后无关）。 -/
  rev : Nat
  /-- 提交者是否作者（core outbox 里已验证的提交者，`ChangeSetBody.AuthorEdit`）。 -/
  author : Bool
  /-- 它在执行哪些改动集已批准的修稿（`ChangeSetBody.RepairOf`）。 -/
  repairOf : List Nat
  /-- 仍生效（未被取代）。 -/
  live : Bool
  /-- 它取代过哪些改动集。 -/
  supersedes : List Nat
  /-- 它仍未清的已确认目标文档。 -/
  targets : List Nat
  deriving DecidableEq, Repr

/-- 一笔待建账的编辑（来自 core outbox 的已验证事实 + 本次分析确认的目标）。 -/
structure Edit where
  source : Nat
  rev : Nat
  author : Bool
  repairOf : List Nat
  targets : List Nat
  deriving DecidableEq, Repr

/-- 成对取代规则（`AutoSupersedes`）：新方是作者，或两方都不是作者。 -/
def autoSupersedes (newerAuthor olderAuthor : Bool) : Bool := newerAuthor || !olderAuthor

/-- 修稿关系（`HasRepairRelation`）。 -/
def repairRelated (a b : Entry) : Bool := a.repairOf.contains b.id || b.repairOf.contains a.id

/-- 与本次编辑可比的账：生效、同源、不在修稿关系里（`ResolveSupersedeAsync` 的筛选）。 -/
def comparable (newId : Nat) (edit : Edit) (o : Entry) : Bool :=
  o.live && o.source == edit.source && !edit.repairOf.contains o.id && !o.repairOf.contains newId

/-- 被本次编辑取代：更旧，且规则允许本次编辑取代它。 -/
def isVictim (newId : Nat) (edit : Edit) (o : Entry) : Bool :=
  comparable newId edit o && decide (o.rev < edit.rev) && autoSupersedes edit.author o.author

/-- 能取代本次编辑：更新，且规则允许它取代本次编辑。 -/
def isSuperseder (newId : Nat) (edit : Edit) (o : Entry) : Bool :=
  comparable newId edit o && decide (edit.rev < o.rev) && autoSupersedes o.author edit.author

/-- 本次编辑的取代者（id 最小的那个；id 按落地顺序分配，所以就是第一个）。 -/
def supersederOf (newId : Nat) (edit : Edit) (prior : List Entry) : Option Entry :=
  (prior.filter (isSuperseder newId edit)).head?

/-- 本次编辑带来的欠账：自己确认的目标 + 被它取代的旧账未清的目标。 -/
def carriedDebt (newId : Nat) (edit : Edit) (prior : List Entry) : List Nat :=
  edit.targets ++ (prior.filter (isVictim newId edit)).flatMap (·.targets)

/-- 一次建账（修复后，`PlanLedgerWriteAsync`）：被取代的旧账转历史；本账若一建账就被取代，
    它带来的欠账并入取代者；否则留在本账。 -/
def analyze (edit : Edit) (prior : List Entry) : List Entry :=
  let newId := prior.length
  let debt := carriedDebt newId edit prior
  let winner := supersederOf newId edit prior
  prior.map (fun o =>
      if isVictim newId edit o then { o with live := false }
      else if winner = some o then { o with supersedes := o.supersedes ++ [newId], targets := o.targets ++ debt }
      else o)
    ++ [{ id := newId, source := edit.source, rev := edit.rev, author := edit.author,
          repairOf := edit.repairOf, live := winner.isNone,
          supersedes := (prior.filter (isVictim newId edit)).map (·.id), targets := debt }]

/-- 同源冲突（`ReadLedgerAsync`）：两份都生效、改了同一来源，没有取代关系，也不在修稿关系里。 -/
def conflicted (a b : Entry) : Bool :=
  a.id != b.id && a.live && b.live && a.source == b.source
    && !a.supersedes.contains b.id && !b.supersedes.contains a.id && !repairRelated a b

/-- 冲突对数（有向计数，两个方向各算一次）。 -/
def conflictCount (entries : List Entry) : Nat :=
  (entries.flatMap (fun a => entries.map (fun b => if conflicted a b then 1 else 0))).sum

/-- 生效账里仍未清的目标文档（历史账不计）。 -/
def outstandingDocs (entries : List Entry) : List Nat :=
  entries.flatMap (fun e => if e.live then e.targets else [])

/-- 生效账的来源修订（与 id 无关的账本形状，用来比较两种分析顺序）。 -/
def liveRevs (entries : List Entry) : List Nat :=
  (entries.filter (·.live)).map (·.rev)

/-- 修复前（WP-B 首版）的建账：只有作者编辑会取代，且只取代此刻已存在、修订不比本次新的同源生效账；
    没有“一建账就被取代”，也没有修稿关系。 -/
def analyzeLegacy (edit : Edit) (prior : List Entry) : List Entry :=
  let newId := prior.length
  let victim := fun (o : Entry) => edit.author && o.live && o.source == edit.source && decide (o.rev ≤ edit.rev)
  prior.map (fun o => if victim o then { o with live := false } else o)
    ++ [{ id := newId, source := edit.source, rev := edit.rev, author := edit.author,
          repairOf := [], live := true,
          supersedes := (prior.filter victim).map (·.id),
          targets := edit.targets ++ (prior.filter victim).flatMap (·.targets) }]

/-- 修复前的冲突判定：没有修稿关系。 -/
def conflictedLegacy (a b : Entry) : Bool :=
  a.id != b.id && a.live && b.live && a.source == b.source
    && !a.supersedes.contains b.id && !b.supersedes.contains a.id

def conflictCountLegacy (entries : List Entry) : Nat :=
  (entries.flatMap (fun a => entries.map (fun b => if conflictedLegacy a b then 1 else 0))).sum

/-- 同一份设定的旧编辑（修订 2）与新编辑（修订 3）。 -/
def olderEdit (author : Bool) : Edit := ⟨1, 2, author, [], [7]⟩
def newerEdit (author : Bool) : Edit := ⟨1, 3, author, [], [8]⟩

/-- 反例（修复前，结论依赖分析顺序）：作者连改两次同一设定——按时间顺序建账没有冲突，
    先建新编辑的账就成了冲突（旧编辑再也不会被取代）。 -/
theorem legacy_author_reedit_order_dependent :
    conflictCountLegacy (analyzeLegacy (newerEdit true) (analyzeLegacy (olderEdit true) [])) = 0
      ∧ conflictCountLegacy (analyzeLegacy (olderEdit true) (analyzeLegacy (newerEdit true) [])) = 2 := by
  decide

/-- 反例（修复前）：Agent 旧、作者新——按时间顺序作者取代 Agent，倒序就成了冲突。 -/
theorem legacy_agent_then_author_order_dependent :
    conflictCountLegacy (analyzeLegacy (newerEdit true) (analyzeLegacy (olderEdit false) [])) = 0
      ∧ conflictCountLegacy (analyzeLegacy (olderEdit false) (analyzeLegacy (newerEdit true) [])) = 2 := by
  decide

/-- 反例（修复前）：两笔 Agent 编辑无论顺序都判成冲突，日常的连续修稿被卡住等作者裁决。 -/
theorem legacy_agent_pair_always_conflicts :
    conflictCountLegacy (analyzeLegacy (newerEdit false) (analyzeLegacy (olderEdit false) [])) = 2
      ∧ conflictCountLegacy (analyzeLegacy (olderEdit false) (analyzeLegacy (newerEdit false) [])) = 2 := by
  decide

/-- 作者改了设定（改动集 0）；随后在批准范围内把同一份设定修了一遍（修稿 fence 指向改动集 0）。 -/
def repairOwnSource (step : Edit → List Entry → List Entry) (repairerIsAuthor : Bool) : List Entry :=
  step ⟨1, 3, repairerIsAuthor, [0], [8]⟩ (step ⟨1, 2, true, [], [7]⟩ [])

/-- 反例（修复前）：修稿改到被修改动集自己的来源——Agent 应用修稿与它冲突，作者应用修稿把它取代掉。 -/
theorem legacy_repair_on_own_source_breaks_repaired :
    conflictCountLegacy (repairOwnSource analyzeLegacy false) = 2
      ∧ (repairOwnSource analyzeLegacy true).head?.map (·.live) = some false := by
  decide

/-- 修复后：同一来源上一旧一新两笔编辑（任意作者/非作者组合、任意修订、任意目标），两种分析顺序给出同一账本：
    冲突数相同、生效账的来源修订相同、未清目标相同。 -/
theorem pair_order_independent (a b : Bool) (s r₁ r₂ : Nat) (t₁ t₂ : List Nat) (h : r₁ < r₂) :
    conflictCount (analyze ⟨s, r₂, b, [], t₂⟩ (analyze ⟨s, r₁, a, [], t₁⟩ []))
        = conflictCount (analyze ⟨s, r₁, a, [], t₁⟩ (analyze ⟨s, r₂, b, [], t₂⟩ []))
      ∧ (∀ r, r ∈ liveRevs (analyze ⟨s, r₂, b, [], t₂⟩ (analyze ⟨s, r₁, a, [], t₁⟩ []))
          ↔ r ∈ liveRevs (analyze ⟨s, r₁, a, [], t₁⟩ (analyze ⟨s, r₂, b, [], t₂⟩ [])))
      ∧ (∀ d, d ∈ outstandingDocs (analyze ⟨s, r₂, b, [], t₂⟩ (analyze ⟨s, r₁, a, [], t₁⟩ []))
          ↔ d ∈ outstandingDocs (analyze ⟨s, r₁, a, [], t₁⟩ (analyze ⟨s, r₂, b, [], t₂⟩ []))) := by
  have h' : ¬ r₂ < r₁ := Nat.lt_asymm h
  cases a <;> cases b <;>
    simp [analyze, carriedDebt, supersederOf, isVictim, isSuperseder, comparable, autoSupersedes,
      conflictCount, conflicted, repairRelated, liveRevs, outstandingDocs, h, h', or_comm]

/-- 修复后两种顺序的共同结论（不是“都退化成同一个错误答案”）：规则允许新方取代旧方时只剩新编辑生效、没有冲突，
    否则（非作者的新编辑压在作者意图上）两份都生效、互为冲突。 -/
theorem pair_outcome (a b : Bool) (s r₁ r₂ : Nat) (t₁ t₂ : List Nat) (h : r₁ < r₂) :
    conflictCount (analyze ⟨s, r₁, a, [], t₁⟩ (analyze ⟨s, r₂, b, [], t₂⟩ []))
        = (if autoSupersedes b a then 0 else 2)
      ∧ liveRevs (analyze ⟨s, r₁, a, [], t₁⟩ (analyze ⟨s, r₂, b, [], t₂⟩ []))
        = (if autoSupersedes b a then [r₂] else [r₂, r₁]) := by
  have h' : ¬ r₂ < r₁ := Nat.lt_asymm h
  cases a <;> cases b <;>
    simp [analyze, carriedDebt, supersederOf, isVictim, isSuperseder, comparable, autoSupersedes,
      conflictCount, conflicted, repairRelated, liveRevs, h, h']

/-- 修复后的安全性：非作者编辑永远不会让生效的作者意图失效——不论账本里已有什么、按什么顺序建账
    （非作者只能制造冲突，取代只能由作者完成）。 -/
theorem non_author_edit_never_supersedes_author (edit : Edit) (prior : List Entry)
    (hagent : edit.author = false) (o : Entry) (ho : o ∈ prior)
    (hauthor : o.author = true) (hlive : o.live = true) :
    ∃ o' ∈ analyze edit prior, o'.id = o.id ∧ o'.live = true ∧ o'.author = true := by
  have hv : isVictim prior.length edit o = false := by
    simp [isVictim, autoSupersedes, hagent, hauthor]
  by_cases hw : supersederOf prior.length edit prior = some o
  · refine ⟨{ o with supersedes := o.supersedes ++ [prior.length],
                     targets := o.targets ++ carriedDebt prior.length edit prior }, ?_, rfl, hlive, hauthor⟩
    simp only [analyze]
    exact List.mem_append_left _ (List.mem_map.mpr ⟨o, ho, by simp [hv, hw]⟩)
  · refine ⟨o, ?_, rfl, hlive, hauthor⟩
    simp only [analyze]
    exact List.mem_append_left _ (List.mem_map.mpr ⟨o, ho, by simp [hv, hw]⟩)

/-- 修复后：修稿编辑永远不会让它正在执行的那份账失效。 -/
theorem repair_edit_never_supersedes_repaired (edit : Edit) (prior : List Entry) (o : Entry)
    (ho : o ∈ prior) (hrep : o.id ∈ edit.repairOf) (hlive : o.live = true) :
    ∃ o' ∈ analyze edit prior, o'.id = o.id ∧ o'.live = true := by
  have hv : isVictim prior.length edit o = false := by
    simp [isVictim, comparable, hrep]
  by_cases hw : supersederOf prior.length edit prior = some o
  · refine ⟨{ o with supersedes := o.supersedes ++ [prior.length],
                     targets := o.targets ++ carriedDebt prior.length edit prior }, ?_, rfl, hlive⟩
    simp only [analyze]
    exact List.mem_append_left _ (List.mem_map.mpr ⟨o, ho, by simp [hv, hw]⟩)
  · refine ⟨o, ?_, rfl, hlive⟩
    simp only [analyze]
    exact List.mem_append_left _ (List.mem_map.mpr ⟨o, ho, by simp [hv, hw]⟩)

/-- 冲突只按来源文档判定：不同来源影响同一目标文档是合并，不是冲突。 -/
theorem different_sources_never_conflict (a b : Entry) (h : a.source ≠ b.source) :
    conflicted a b = false := by
  simp [conflicted, h]

/-- 修复后：修稿关系的一对永远不构成同源冲突（两个方向都不算）。 -/
theorem repair_pair_never_conflicts (a b : Entry) (h : a.id ∈ b.repairOf) :
    conflicted a b = false ∧ conflicted b a = false := by
  simp [conflicted, repairRelated, h]

/-- 修复后同一现场：Agent 与作者应用修稿都不再破坏被修的账（仍生效、没有冲突）。 -/
theorem repair_on_own_source_keeps_repaired :
    conflictCount (repairOwnSource analyze false) = 0
      ∧ (repairOwnSource analyze false).head?.map (·.live) = some true
      ∧ (repairOwnSource analyze true).head?.map (·.live) = some true := by
  decide

/-- 取代者一定生效、一定比本次编辑新，因此它不会同时是被取代者。 -/
theorem superseder_is_live_and_not_victim (newId : Nat) (edit : Edit) (prior : List Entry) (w : Entry)
    (hw : supersederOf newId edit prior = some w) :
    w ∈ prior ∧ w.live = true ∧ isVictim newId edit w = false := by
  have hmem : w ∈ prior.filter (isSuperseder newId edit) := List.mem_of_mem_head? hw
  have hpair := List.mem_filter.mp hmem
  have hsup : (comparable newId edit w = true ∧ edit.rev < w.rev) ∧ autoSupersedes w.author edit.author = true := by
    simpa [isSuperseder, Bool.and_eq_true] using hpair.2
  have hcomp := hsup.1.1
  simp only [comparable, Bool.and_eq_true] at hcomp
  refine ⟨hpair.1, hcomp.1.1.1, ?_⟩
  have hnot : ¬ w.rev < edit.rev := Nat.lt_asymm hsup.1.2
  simp [isVictim, hnot]

/-- 取代不丢账（修复后，全称）：建账前任何生效账里的未清目标，建账后仍在某份生效账里——
    被取代的旧账把它带进本账；本账一建账就被取代时，连同本账的欠账一起并入取代者。 -/
theorem analyze_preserves_outstanding (edit : Edit) (prior : List Entry) (d : Nat)
    (hd : d ∈ outstandingDocs prior) : d ∈ outstandingDocs (analyze edit prior) := by
  simp only [outstandingDocs, List.mem_flatMap] at hd
  obtain ⟨o, ho, hdo⟩ := hd
  have hlive : o.live = true := by
    by_cases hl : o.live = true
    · exact hl
    · simp [hl] at hdo
  have hdo' : d ∈ o.targets := by simpa [hlive] using hdo
  simp only [analyze, outstandingDocs, List.flatMap_append, List.mem_append, List.mem_flatMap, List.mem_map]
  by_cases hv : isVictim prior.length edit o = true
  · -- 被取代：d 进了本次编辑带来的欠账。
    have hdebt : d ∈ carriedDebt prior.length edit prior := by
      simp only [carriedDebt, List.mem_append, List.mem_flatMap, List.mem_filter]
      exact Or.inr ⟨o, ⟨ho, hv⟩, hdo'⟩
    cases hw : supersederOf prior.length edit prior with
    | none =>
      -- 本账生效：欠账留在本账。
      right
      exact ⟨_, List.mem_singleton_self _, by simp [hdebt]⟩
    | some w =>
      -- 本账一建账就被取代：欠账并入取代者（取代者生效、且不是被取代者）。
      obtain ⟨hwm, hwl, hwv⟩ := superseder_is_live_and_not_victim prior.length edit prior w hw
      left
      exact ⟨_, ⟨w, hwm, rfl⟩, by simp [hwv, hwl, hdebt]⟩
  · -- 没被取代：它仍生效，目标只会增加。
    have hv' : isVictim prior.length edit o = false := by simpa using hv
    left
    by_cases hw : supersederOf prior.length edit prior = some o
    · exact ⟨_, ⟨o, ho, rfl⟩, by simp [hv', hw, hlive, hdo']⟩
    · exact ⟨_, ⟨o, ho, rfl⟩, by simp [hv', hw, hlive, hdo']⟩

/-- 作者显式裁决（`SupersedeAsync`）：非作者一律拒绝且什么都不写；作者裁决两份生效账时，败方转历史、
    败方未清的目标并入胜方。 -/
def explicitSupersede (human : Bool) (winner loser : Nat) (ledger : List Entry) : Option (List Entry) :=
  if human = false || winner == loser then none
  else
    match ledger.find? (·.id == winner), ledger.find? (·.id == loser) with
    | some w, some l =>
      if w.live && l.live then
        some (ledger.map (fun e =>
          if e.id == loser then { e with live := false }
          else if e.id == winner then { e with supersedes := e.supersedes ++ [loser], targets := e.targets ++ l.targets }
          else e))
      else none
    | _, _ => none

/-- 非作者的裁决请求一律拒绝（不产生任何新账本）。 -/
theorem non_human_explicit_supersede_rejected (winner loser : Nat) (ledger : List Entry) :
    explicitSupersede false winner loser ledger = none := by
  simp [explicitSupersede]

/-- 作者先改设定（0）、Agent 后改同一设定（1）：同源冲突。 -/
def authorThenAgent : List Entry := analyze (newerEdit false) (analyze (olderEdit true) [])

/-- 作者裁决以自己那份为准：冲突解除、Agent 那份转历史、它的欠账并入作者那份（一件不丢）。 -/
theorem explicit_supersede_resolves_conflict_and_keeps_debt :
    conflictCount authorThenAgent = 2
      ∧ (explicitSupersede true 0 1 authorThenAgent).map conflictCount = some 0
      ∧ (explicitSupersede true 0 1 authorThenAgent).map outstandingDocs = some [7, 8] := by
  decide

/-- 修稿类操作（`RequireLiveChangeSetAsync` / `ThrowIfHistory` 守住的入口）。 -/
inductive RepairOp where
  | approve | plan | verify | defer | waive | draftProposal | applyProposal
  deriving DecidableEq, Repr

/-- 修复后：只有生效的账接受修稿类操作。 -/
def acceptsOp (e : Entry) (_op : RepairOp) : Bool := e.live

/-- 修复前：没有历史只读门，被取代的账照样能批准、出计划、清账、修稿。 -/
def acceptsOpLegacy (_e : Entry) (_op : RepairOp) : Bool := true

/-- 被取代的历史账拒绝每一种修稿类操作。 -/
theorem history_rejects_every_repair_op (e : Entry) (op : RepairOp) (h : e.live = false) :
    acceptsOp e op = false := by
  simp [acceptsOp, h]

/-- 反例（修复前）：作者再次修改后被取代的旧账（`authorReEdit` 里的 0 号）仍接受修稿操作。 -/
def authorReEdit : List Entry := analyze (newerEdit true) (analyze (olderEdit true) [])

theorem legacy_history_accepts_repair_ops :
    (authorReEdit.head?.map (·.live)) = some false
      ∧ ∀ op, (authorReEdit.head?.map (fun e => acceptsOpLegacy e op)) = some true := by
  refine ⟨by decide, fun op => ?_⟩
  cases op <;> decide

/-- 修复后同一现场：被取代的旧账拒绝全部修稿操作，生效的新账照常接受。 -/
theorem fixed_history_rejects_repair_ops :
    ∀ op, (authorReEdit.map (fun e => acceptsOp e op)) = [false, true] := by
  intro op
  cases op <;> decide

/-- 导出仍被未清账挡住：取代只把历史移出未清集合，不会让「全书无矛盾」。 -/
def exportBlocked (entries : List Entry) : Bool := entries.any (fun entry => entry.live && !entry.targets.isEmpty)

theorem export_blocked_by_live_debt : exportBlocked authorReEdit = true := by
  decide

theorem superseded_history_does_not_block_export :
    exportBlocked [⟨0, 1, 1, true, [], false, [], [9]⟩] = false := by
  decide

/-- 引用共同来源的账项标成 `conflict`；`unscanned` 占位除外。 -/
def markConflict (shared : Nat) (items : List (Nat × ItemState)) : List (Nat × ItemState) :=
  items.map (fun entry =>
    if entry.1 = shared && entry.2 ≠ .unscanned then (entry.1, .conflict) else entry)

/-- 冲突标记不碰 `unscanned` 占位（否则一次冲突会把整本账标成冲突）。 -/
theorem conflict_skips_unscanned_placeholder :
    markConflict 1 [(2, ItemState.unscanned), (3, ItemState.needsEdit)]
      = [(2, ItemState.unscanned), (3, ItemState.needsEdit)] := by
  decide

/-- 引用共同来源的账项会被标成冲突。 -/
theorem conflict_marks_shared_source :
    markConflict 1 [(1, ItemState.needsEdit)] = [(1, ItemState.conflict)] := by
  decide

/-- 修复前的清账：不看冲突，只看验证条件。 -/
def recordVerificationLegacy (v : Verification) (it : Item) : Item :=
  if clears v it then { it with state := .synchronized }
  else { it with state := .needsVerification, verificationId := none }

/-- 修复后：冲突账项一律拒绝清账（`novel/continuity-conflict`），状态原样保留。 -/
def recordVerification (v : Verification) (it : Item) : Option Item :=
  if it.state = .conflict then none
  else some (if clears v it then { it with state := .synchronized }
    else { it with state := .needsVerification, verificationId := none })

theorem conflict_cannot_be_cleared (v : Verification) (it : Item) (h : it.state = .conflict) :
    recordVerification v it = none := by
  simp [recordVerification, h]

/-- 反例（修复前）：同源冲突的账项被一次“通过”的验证清成同步，冲突证据被抹掉。 -/
theorem legacy_conflict_cleared_by_verification :
    (recordVerificationLegacy ⟨3, true, true, 3, false, true⟩
      ⟨.conflict, 3, 3, none, false⟩).state = .synchronized := by
  decide

/-- 未冲突账项的清账行为不变（修复不是“一律拒绝”）。 -/
theorem non_conflict_verification_unchanged (v : Verification) (it : Item) (h : it.state ≠ .conflict) :
    recordVerification v it = some (recordVerificationLegacy v it) := by
  simp [recordVerification, recordVerificationLegacy, h]

/-- 本账是否被冲突挡住计划修稿/导出。 -/
def repairBlocked (items : List Item) : Bool := items.any (fun item => item.state = .conflict)

theorem conflict_blocks_repair (items : List Item) (item : Item)
    (hmem : item ∈ items) (h : item.state = .conflict) : repairBlocked items = true := by
  simp only [repairBlocked]
  exact List.any_eq_true.mpr ⟨item, hmem, by simpa using h⟩

/-- 作者豁免自己这侧的冲突账项（另一条出路）。 -/
def waiveConflicted (items : List Item) : List Item :=
  items.map (fun item => if item.state = .conflict then { item with state := .waived } else item)

theorem waiver_unblocks_own_side (items : List Item) : repairBlocked (waiveConflicted items) = false := by
  simp only [repairBlocked, waiveConflicted, List.any_eq_false, List.mem_map]
  intro entry
  rintro ⟨item, _hmem, rfl⟩
  by_cases h : item.state = .conflict
  · simp [h]
  · simp [h]

/-! ## 按复核报告清账：可达性、证据读取、覆盖判定与伪造引用（K1）

对应 `src/Longe.Novel.Review.Local/NovelContinuityService.cs`：
- `VerifyFromReviewAsync` / `ApplyVerificationAsync`（K1）：清账入口只收 5 个 id，验证记录由服务端从
  **持久化审校报告**推导（目标修订取 `report.InputSnapshot.DocumentRevisions[target]`，证据取 `report.ReadSet`）；
  报告不存在 → `novel/not-found`，同 requestId 不同载荷 → `novel/request-conflict`，`waive` 仍仅 Human；
- `EvaluateVerificationAsync`（K1 修复 1）：新增“报告必须真的读过每条证据来源”
  （`review-report-missing-evidence:<docId>`）——部分范围的报告仍可 `CoverageComplete == true`，
  只看目标文档的报告不能替证据来源作证；
- `IsCoverageGapReason` / `IsScanGapReason` / `PlanRepairAsync` 的 `SemanticCoverageComplete`（K1 修复 2）：
  只有“查过没命中”（`semantic-scan-no-match`）不算覆盖缺口；扫描未跑/输出未解析/聚合未完成/候选不可判定都算；
- `ParseSemanticCitations` / `PlanAnalyzedItems`（K1 修复 3）：模型引用了快照内文档但块无效（含空块 id）→
  `semantic-candidate-unverifiable`（覆盖缺口），不再伪装成 `semantic-scan-no-match`；
- `src/Longe.Novel.Web/NovelWorkflowRoutes.cs` 的 `impact-verify` 与
  `src/Longe.Novel.Tools/NovelWorkflowTools.cs` 的 `novel_record_verification`：清账的两条消费者
  （修复前 `RecordVerificationAsync` 没有任何 HTTP 路由或 agent 工具，清账不可到达）。

## 建模
- 可达性按状态机建模：修复前的账项动作逐条列成 `LegacyAction`（分析/重扫、修稿计划、修稿落盘、延期、豁免、
  取代、证据失效降级）与转移函数 `stepLegacy`，`runLegacy` 跑任意长度序列；修复后再加上清账动作
  （`Action.verifyFromReview`，仍要求 `Consumers` 里确有 HTTP 路由或 agent 工具），见 `stepFixed` / `runFixed`；
- 报告抽象成 `Report{targetRev, readsEvidence, coverageComplete}`，`deriveFromReport` 表示服务端从报告推导回执；
  自报字段按**请求体 + 路由解析**建模（`ClaimRequest` 的 `claimed*` 字段与 `parseClaimRequest`）：
  夹带自报字段的请求被 400 拒绝（`none`），不是“忽略后照常推导”；
- 清账与豁免都把账项钉在“被验证/被豁免时的目标修订”上（`clearRepaired` / `waiveWith`），
  豁免还要求作者带回自己看到的修订（`waiveWith seen it`，不一致即 `none`）；
  读路径的 live 判定要求当前目标修订等于该钉住的修订；基线**不参与清账判定**（`clears` 只比当前修订）；
- 扫描结论抽象成 `Scan`（命中/没命中/没跑/未解析/聚合未完成/候选不可判定）；
- 动作集只收**会写账项状态**的动作：`repair-approve`（只改范围授权）、`review`（只产报告）、
  `proposal`（只出草稿）不改账项，因此不在 `LegacyAction` 里；`Synchronized` 在生产代码里
  只有 `ApplyVerificationAsync` 一处写入（其余写入点是 Conflict/NeedsEdit/NeedsVerification/PatchReady/
  Deferred/Waived），这是 `legacy_step_never_synchronizes` 的生产侧依据。

## 抽象掉的东西
- 报告与账项的物理布局、requestId 去重回执（见「账项读改写的 CAS」一节）、`ReadSet` 排序与 `MaxBy(Revision)`；
- 覆盖率的百分数与 `UnknownAreas` 文本（只保留“是否存在覆盖缺口”这一布尔面）；
- 路由/工具的参数校验细节（`RequireText` / `SameBranch`）与面板文案。
-/

/-- 清账写入者的消费者面：HTTP 路由与 agent 工具。 -/
structure Consumers where
  /-- 是否有 `impact-verify` 这类 HTTP 入口。 -/
  httpRoute : Bool
  /-- 是否有 `novel_record_verification` 这类 agent 工具。 -/
  agentTool : Bool
  deriving DecidableEq, Repr

/-- 清账是否可到达：至少要有一条消费者入口，否则只有域服务方法、作者与 Agent 都够不到。 -/
def reachable (c : Consumers) : Bool := c.httpRoute || c.agentTool

/-- 修复前：`RecordVerificationAsync` 只有域方法，没有路由也没有工具。 -/
def consumersBefore : Consumers := { httpRoute := false, agentTool := false }

/-- 修复后：`impact-verify` 与 `novel_record_verification` 都接上了。 -/
def consumersAfter : Consumers := { httpRoute := true, agentTool := true }

/-- 修复前作者/Agent 能对账项触发的动作（按 `NovelWorkflowRoutes` 与 `NovelWorkflowTools` 逐条列）。 -/
inductive LegacyAction where
  /-- `POST /impact`（含重扫）：推进/升级账项与证据，从不把账项写成已同步。 -/
  | analyze
  /-- `POST /repair-plan`：只把 `NeedsEdit` 提升为 `PatchReady`。 -/
  | planRepair
  /-- `POST /proposal-apply`（修稿落盘）：账项回“待验证”（`afterPatchApply`）。 -/
  | applyProposal
  /-- `POST /impact-defer`。 -/
  | deferItem
  /-- `POST /impact-waive`（修复前两轮都是“改状态 + 基线”，没有作者看到的修订）。 -/
  | waiveItem
  /-- `POST /supersede`：只改“哪条账为准”与冲突标记，不改账项状态。 -/
  | supersede
  /-- 读路径/分析前的证据失效降级（`RevalidateAsync`）。 -/
  | revalidateItem
  deriving DecidableEq, Repr

/-- 单个旧动作对账项的影响：只有三个动作真的写状态，其余对账项是恒等。 -/
def stepLegacy (a : LegacyAction) (it : Item) : Item :=
  match a with
  | .analyze => it
  | .planRepair => if it.state == .needsEdit then { it with state := .patchReady } else it
  | .applyProposal => afterPatchApply it
  | .deferItem => { it with state := .deferred }
  | .waiveItem => waive it
  | .supersede => it
  | .revalidateItem => revalidate it

/-- 任意长度的旧动作序列。 -/
def runLegacy (actions : List LegacyAction) (it : Item) : Item :=
  actions.foldl (fun item action => stepLegacy action item) it

/-- 旧动作不会把账项写成 `Synchronized`：没有哪个旧动作产生同步。 -/
theorem legacy_step_never_synchronizes (a : LegacyAction) (it : Item)
    (h : it.state ≠ .synchronized) : (stepLegacy a it).state ≠ .synchronized := by
  cases a <;> simp [stepLegacy, afterPatchApply, revalidate, waive, h]
  case planRepair => split <;> simp_all

/-- 反例（修复前）：从任何“未同步”状态出发，**任意长度**的旧动作序列都到不了 `Synchronized`
    ——“修稿 → 复核 → 清账”在代码里根本没有清账这一步（对动作序列归纳，不是枚举几条轨迹）。 -/
theorem legacy_clearing_unreachable (actions : List LegacyAction) (it : Item)
    (h : it.state ≠ .synchronized) : (runLegacy actions it).state ≠ .synchronized := by
  induction actions generalizing it with
  | nil => simpa [runLegacy] using h
  | cons action rest ih =>
      have step := legacy_step_never_synchronizes action it h
      simpa [runLegacy, List.foldl_cons] using ih (stepLegacy action it) step

/-- 审校报告的可判定面（`ReviewReport` 的抽象）。 -/
structure Report where
  /-- 报告快照里目标文档的修订。 -/
  targetRev : Nat
  /-- 报告是否真的读过每条证据来源。 -/
  readsEvidence : Bool
  /-- 报告的覆盖是否完整（`CoverageComplete`）。 -/
  coverageComplete : Bool
  deriving DecidableEq, Repr

/-- 服务端从账项 + 报告推导出的验证面（不含调用方声明）。 -/
structure Derived where
  targetRev : Nat
  evidenceRead : Bool
  coverageComplete : Bool
  deriving DecidableEq, Repr

/-- 推导：目标修订与证据都来自报告，不来自请求体。 -/
def deriveFromReport (r : Report) : Derived :=
  { targetRev := r.targetRev, evidenceRead := r.readsEvidence, coverageComplete := r.coverageComplete }

/-- 修复前的清账判定：只看目标修订与覆盖，不看报告是否读过证据来源。 -/
def clearsLegacyEvidence (d : Derived) (it : Item) : Bool :=
  d.targetRev == it.currentRev && d.coverageComplete

/-- 修复后：证据没读过就一定不清（`review-report-missing-evidence:<docId>`）。 -/
def clearsFixedEvidence (d : Derived) (it : Item) : Bool :=
  d.evidenceRead && clearsLegacyEvidence d it

/-- 反例（修复前）：报告只读了目标文档，账项的证据来源根本没进范围，照样被清成同步。 -/
theorem legacy_partial_report_clears :
    clearsLegacyEvidence (deriveFromReport ⟨2, false, true⟩)
      ⟨.needsVerification, 2, 2, none, false⟩ = true := by decide

/-- 修复后同一现场：不清（服务端给 `review-report-missing-evidence:<docId>`）。 -/
theorem fixed_partial_report_does_not_clear :
    clearsFixedEvidence (deriveFromReport ⟨2, false, true⟩)
      ⟨.needsVerification, 2, 2, none, false⟩ = false := by decide

/-- 读过证据的报告照旧能清账（修复不是“一律拒绝”）。 -/
theorem fixed_full_report_clears :
    clearsFixedEvidence (deriveFromReport ⟨2, true, true⟩)
      ⟨.needsVerification, 2, 2, none, false⟩ = true := by decide

/-- 语义扫描结论（对应 `semantic-scan-*` 与 `semantic-candidate-unverifiable`）。 -/
inductive Scan where
  | matched | noMatch | notRun | unparsed | pending | unverifiable
  deriving DecidableEq, Repr

/-- 覆盖缺口：扫描没跑、输出没解析、聚合未完成、候选不可判定。 -/
def isCoverageGap : Scan → Bool
  | .notRun => true
  | .unparsed => true
  | .pending => true
  | .unverifiable => true
  | .matched => false
  | .noMatch => false

/-- 修复前的 `SemanticCoverageComplete`：账项拿到过结论（不再是 `Unscanned`）就算覆盖。 -/
def coverageCompleteLegacy (verdicts : List (ItemState × Scan)) : Bool :=
  verdicts.all (fun entry => entry.1 != .unscanned)

/-- 修复后：`Unscanned` 与“`Uncovered` 且有覆盖缺口原因”都算没覆盖。 -/
def coverageCompleteFixed (verdicts : List (ItemState × Scan)) : Bool :=
  verdicts.all (fun entry =>
    entry.1 != .unscanned && !(entry.1 == .uncovered && isCoverageGap entry.2))

/-- 反例（修复前）：语义扫描根本没跑，账项被记成 `Uncovered`，计划仍报“覆盖已完整”。 -/
theorem legacy_unrun_scan_claims_complete :
    coverageCompleteLegacy [(.uncovered, .notRun)] = true := by decide

/-- 修复后同一现场：扫描没跑就是覆盖缺口，不能报完整。 -/
theorem fixed_unrun_scan_is_incomplete :
    coverageCompleteFixed [(.uncovered, .notRun)] = false := by decide

/-- “查过但没命中”不算缺口：修复只收窄缺口定义，没有把正常结论也算成缺口。 -/
theorem fixed_no_match_counts_as_covered :
    coverageCompleteFixed [(.uncovered, .noMatch)] = true := by decide

/-- 尚未扫描的账项在修复前后都算没覆盖（回归面不变）。 -/
theorem unscanned_never_complete :
    coverageCompleteLegacy [(.unscanned, .noMatch)] = false ∧
      coverageCompleteFixed [(.unscanned, .noMatch)] = false := by decide

/-- 模型给出的引用：块有效、块无效（快照内文档但块号不存在/为空）、文档不在快照内。 -/
inductive Citation where
  | validBlock (doc : Nat) | forgedBlock (doc : Nat) | outsideSnapshot (doc : Nat)
  deriving DecidableEq, Repr

/-- 引用被忽略：快照外的文档不进账项。 -/
def citationIgnored : Citation → Bool
  | .outsideSnapshot _ => true
  | .validBlock _ => false
  | .forgedBlock _ => false

/-- 修复前：快照内文档的坏块引用被归成“查过没命中”（`semantic-scan-no-match`）。 -/
def reasonLegacy : Citation → String
  | .validBlock _ => "semantic-scan-hit"
  | .forgedBlock _ => "semantic-scan-no-match"
  | .outsideSnapshot _ => "semantic-scan-no-match"

/-- 修复后：坏块引用是覆盖缺口（`semantic-candidate-unverifiable`）。 -/
def reasonFixed : Citation → String
  | .validBlock _ => "semantic-scan-hit"
  | .forgedBlock _ => "semantic-candidate-unverifiable"
  | .outsideSnapshot _ => "semantic-scan-no-match"

/-- 反例（修复前）：伪造块引用与“查过没命中”同 reason——工具/面板无法区分“模型编了块号”。 -/
theorem legacy_forged_citation_masquerades_as_no_match :
    reasonLegacy (.forgedBlock 7) = reasonLegacy (.outsideSnapshot 8) := by simp [reasonLegacy]

/-- 修复后：坏块引用不再用“查过没命中”这个词。 -/
theorem fixed_forged_citation_is_not_no_match :
    reasonFixed (.forgedBlock 7) ≠ "semantic-scan-no-match" := by simp [reasonFixed]

/-- 修复后：坏块引用被判成覆盖缺口，因此可以（也只有这种情况下）重新扫描升级。 -/
theorem fixed_forged_citation_is_a_coverage_gap :
    isCoverageGap .unverifiable = true ∧ reasonFixed (.forgedBlock 7) = "semantic-candidate-unverifiable" := by
  refine ⟨by decide, by simp [reasonFixed]⟩

/-- 清账：把账项钉在**已验证的修订**上（对应 `ApplyVerificationAsync` 的 `BaselineRevision` 推进）。 -/
def clearRepaired (it : Item) (verifiedRev : Nat) : Item :=
  { it with state := .synchronized, baselineRev := verifiedRev }

/-- 修复前的清账只改状态、不动基线。 -/
def clearRepairedLegacy (it : Item) : Item := { it with state := .synchronized }

/-- 读路径的 live 判定（对应 `IsLiveAsync` 的 Synchronized 分支）。 -/
def liveSynchronized (it : Item) (verifiedRev : Nat) : Bool :=
  it.state == .synchronized && verifiedRev == it.currentRev && verifiedRev == it.baselineRev

/-- 反例（修复前）：账项在基线 r1 建账、修稿已把它推到 r3，清账只改状态——
读出来立刻是“证据已变、需重新复核”，改动集永远关不掉（浏览器现场）。 -/
theorem legacy_cleared_repaired_item_is_not_live :
    liveSynchronized (clearRepairedLegacy ⟨.needsEdit, 1, 3, none, false⟩) 3 = false := by decide

/-- 修复后：清账把基线钉到已验证修订，live 判定成立。 -/
theorem fixed_cleared_repaired_item_is_live :
    liveSynchronized (clearRepaired ⟨.needsEdit, 1, 3, none, false⟩ 3) 3 = true := by decide

/-- 钉住不等于永久放行：目标真的前进一次（`currentRev` 3 → 4，被验证修订仍是 3），旧“通过”立刻失效。 -/
theorem pinned_clear_downgrades_after_further_revision :
    liveSynchronized (clearRepaired ⟨.needsEdit, 1, 3, none, false⟩ 3) 3 = true ∧
      liveSynchronized ({ clearRepaired ⟨.needsEdit, 1, 3, none, false⟩ 3 with currentRev := 4 }) 3 = false := by
  decide

/-- 读路径的 Waived 判定（对应 `IsLiveAsync` 的 Waived 分支：指纹匹配且当前目标修订 == 账项基线）。 -/
def liveWaived (it : Item) : Bool :=
  it.state == .waived && it.waiverFingerprintMatches && it.currentRev == it.baselineRev

/-- 修复前（第一轮）的豁免：只改状态，基线停在建账修订。 -/
def waiveLegacy (it : Item) : Item :=
  { it with state := .waived, verificationId := none, waiverFingerprintMatches := true }

/-- 第二轮修复的豁免：不看作者看到的修订，直接把基线钉到**写豁免那一刻**的当前修订。 -/
def waivePinned (it : Item) : Item := { waiveLegacy it with baselineRev := it.currentRev }

/-- 修复后的豁免（本轮）：作者必须带回**自己看到的目标修订**（`expectedTargetRevision`）。
  与当前快照不一致 → `none`（服务侧 `novel/stale-revision`，不写豁免记录、不改账项）；
  一致才写豁免并把基线钉在该修订上。 -/
def waiveWith (seen : Nat) (it : Item) : Option Item :=
  if seen == it.currentRev then some { waivePinned it with baselineRev := seen } else none

/-- 调用方陷阱（本轮）：`waiveWith it.currentRev it = some (waivePinned it)` —— 调用方若在**点击那一刻**
  才重读快照再当成“作者看到的修订”传进来，修订校验恒等成立，语义退化成第二轮旧规则。
  所以这份修订必须在**展示账项时**取一次并留住（`RepairPanel.targetRevisions`），服务端无法从
  `expectedTargetRevision` 里分辨它是展示时读的还是点击时读的。 -/
theorem passing_the_click_time_revision_is_the_legacy_rule (it : Item) :
    waiveWith it.currentRev it = some (waivePinned it) := by
  obtain ⟨s, b, c, v, f⟩ := it
  simp [waiveWith, waivePinned, waiveLegacy]

/-- 反例（修复前，第一轮）：账项在 r1 建账、修稿已推到 r3，作者豁免后读路径立刻把它降级成“待复核”。 -/
theorem legacy_waive_repaired_item_is_not_live :
    liveWaived (waiveLegacy ⟨.needsEdit, 1, 3, none, false⟩) = false := by decide

/-- 反例（第二轮规则，并发缺口）：作者看到的是 r3、读到账项之后目标被推到 r4，
    旧规则不看作者看到的修订，直接把基线钉到 r4 —— 作者没看过的改动被顺手一起豁免。 -/
theorem legacy_waive_pins_the_revision_the_author_never_saw :
    (waivePinned ⟨.needsEdit, 1, 4, none, false⟩).baselineRev = 4 ∧
      liveWaived (waivePinned ⟨.needsEdit, 1, 4, none, false⟩) = true := by decide

/-- 回归：同一现场（作者看到 r3、目标已到 r4），新规则直接拒绝豁免。 -/
theorem stale_waiver_is_rejected :
    waiveWith 3 ⟨.needsEdit, 1, 4, none, false⟩ = none := by decide

/-- 回归：被拒的豁免不改账项——账项仍不是已豁免（读路径也不会把它当 live）。 -/
theorem stale_waiver_leaves_the_item_unchanged :
    waiveWith 3 ⟨.needsEdit, 1, 4, none, false⟩ = none ∧
      liveWaived ⟨.needsEdit, 1, 4, none, false⟩ = false := by decide

/-- 修复后：修订一致才豁免，且钉在**作者看到的**那一版上，读路径保持已豁免。 -/
theorem fixed_waive_repaired_item_is_live :
    (waiveWith 3 ⟨.needsEdit, 1, 3, none, false⟩).map liveWaived = some true := by decide

/-- 钉住不等于永久屏蔽：豁免后目标再前进一次（`currentRev` 3 → 4），豁免立刻失效待复核。 -/
theorem pinned_waiver_downgrades_after_further_revision :
    (waiveWith 3 ⟨.needsEdit, 1, 3, none, false⟩).map
        (fun it => liveWaived { it with currentRev := 4 }) = some false := by decide

/-- 清账请求体（`ImpactVerifyCommand` 的抽象）：四个必填 id + 可能夹带的自报字段。 -/
structure ClaimRequest where
  requestId : String
  branchId : String
  impactItemId : String
  reviewReportId : String
  /-- 夹带的自报“通过”（路由按 `UnmappedMemberHandling.Disallow` 视为未映射成员）。 -/
  claimedPassed : Option Bool := none
  /-- 夹带的自报目标修订。 -/
  claimedTargetRev : Option Nat := none
  /-- 夹带的自报证据修订集合。 -/
  claimedEvidence : Option (List Nat) := none
  deriving DecidableEq, Repr

/-- 请求体是否夹带自报字段。 -/
def carriesSelfReport (r : ClaimRequest) : Bool :=
  r.claimedPassed.isSome || r.claimedTargetRev.isSome || r.claimedEvidence.isSome

/-- 路由解析：夹带任何自报字段 → 400（`none`），与 `UnmappedMemberHandling.Disallow` 一致；
    只有“四个 id + 没有夹带”的请求才会进入后面的推导。 -/
def parseClaimRequest (r : ClaimRequest) : Option ClaimRequest :=
  if carriesSelfReport r then none else some r

/-- 路由 + 推导的端到端结论：解析失败即拒绝（不落验证记录）；否则清账结论只由账项 + 报告决定。 -/
def verifyEndpoint (r : ClaimRequest) (report : Report) (it : Item) : Option Bool :=
  match parseClaimRequest r with
  | none => none
  | some _ => some (clearsFixedEvidence (deriveFromReport report) it)

/-- 夹带自报字段的请求一律被拒：根本进不到“清账”这一步。 -/
theorem carried_self_report_is_rejected (r : ClaimRequest) (h : carriesSelfReport r = true) :
    parseClaimRequest r = none := by simp [parseClaimRequest, h]

/-- 反例（旧说辞“忽略自报字段就行”）：自报通过 + 自报证据的请求在入口就被拒（`none`，不落记录）；
    就算真进了推导，报告没读过证据来源也清不了账。 -/
theorem forged_self_report_does_not_clear :
    verifyEndpoint ⟨"r-1", "main", "item-1", "report-1", some true, some 2, some [2]⟩
        ⟨2, false, true⟩ ⟨.needsVerification, 2, 2, none, false⟩ = none ∧
      clearsFixedEvidence (deriveFromReport ⟨2, false, true⟩)
        ⟨.needsVerification, 2, 2, none, false⟩ = false := by
  refine ⟨by decide, by decide⟩

/-- 被接受的请求（不夹带自报字段）：清账结论只由报告与账项决定——任意两份合规请求在同一报告/账项下结论相同。 -/
theorem accepted_requests_clear_identically (first second : ClaimRequest) (report : Report) (it : Item)
    (h₁ : carriesSelfReport first = false) (h₂ : carriesSelfReport second = false) :
    verifyEndpoint first report it = verifyEndpoint second report it := by
  simp [verifyEndpoint, parseClaimRequest, h₁, h₂]

/-- 修复后动作：旧动作 + 新增的“按持久化报告清账”（`POST /impact-verify` 与 `novel_record_verification`）。 -/
inductive Action where
  | legacy (a : LegacyAction)
  | verifyFromReview
  deriving DecidableEq, Repr

/-- 单个动作（修复后）对账项的影响：清账那条仍要求确有消费者入口（`reachable`）。 -/
def stepFixed (c : Consumers) (report : Report) (a : Action) (it : Item) : Item :=
  match a with
  | .legacy action => stepLegacy action it
  | .verifyFromReview =>
      if reachable c && clearsFixedEvidence (deriveFromReport report) it then
        clearRepaired it (deriveFromReport report).targetRev
      else it

/-- 任意长度的修复后动作序列。 -/
def runFixed (c : Consumers) (report : Report) (actions : List Action) (it : Item) : Item :=
  actions.foldl (fun item action => stepFixed c report action item) it

/-- 修复后：同一起点（修过稿的 `NeedsEdit`）给一条具体序列就能到 `Synchronized`。 -/
theorem fixed_clearing_reaches_synchronized :
    (runFixed consumersAfter ⟨3, true, true⟩ [.legacy .planRepair, .verifyFromReview]
      ⟨.needsEdit, 1, 3, none, false⟩).state = .synchronized := by decide

/-- 没有消费者入口时，同一条序列仍然清不了账：可达性不是文案问题，而是“有没有这条动作”。 -/
theorem clearing_requires_a_consumer :
    (runFixed consumersBefore ⟨3, true, true⟩ [.legacy .planRepair, .verifyFromReview]
      ⟨.needsEdit, 1, 3, none, false⟩).state ≠ .synchronized := by decide

/-- 三条修复同时成立时，清账才既可达又有依据：一条动作序列就能到 `Synchronized`（可达）∧
    报告读过证据（有依据）∧ 覆盖判断说实话。 -/
theorem clearing_requires_reachable_evidence_and_coverage :
    (runFixed consumersAfter ⟨2, true, true⟩ [.verifyFromReview]
      ⟨.needsVerification, 2, 2, none, false⟩).state = .synchronized ∧
      clearsFixedEvidence (deriveFromReport ⟨2, true, true⟩) ⟨.needsVerification, 2, 2, none, false⟩ = true ∧
      coverageCompleteFixed [(.uncovered, .noMatch)] = true ∧
      coverageCompleteFixed [(.uncovered, .notRun)] = false := by
  refine ⟨by decide, by decide, by decide, by decide⟩

end LongeFormal.Novel.ContinuityLedger
