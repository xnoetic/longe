/-
External resource write-side interface & per-edit diff confirmation (M15 #338, M15-11, D-116, D-117).

This model stands alongside `Formal.ResourceGrant` without relaxing `ResourceGrant.write_always_denied`.
Read-only grants (`longe.resource.read@1`) can never write; write authorization (`longe.resource.write@1`)
is requested and revoked independently and enforces per-edit user acceptance in all four access modes.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/ResourceWrite.cs`） | 模型（`Formal.ResourceWrite`） | 规则 / 议题 |
| --- | --- | --- |
| `ResourceWritePolicy.WriteGrantValid` | `writeGrantValid` | 拾页 R-14 / 工作台 R-60 / #338 独立写入授权 |
| `ResourceWritePolicy.WriteBindingsMatch` | `writeBindingsMatch` | 拾页 R-14 / 工作台 R-60 / #338 会话/代次/容器/执行者绑定 |
| `ResourceWritePolicy.EvaluatePropose` | `evaluatePropose` | 拾页 R-14, R-15 / #338 提议校验（禁删/64 KiB/10 张上限/只读拒写） |
| `ResourceWritePolicy.EvaluateAccept` | `evaluateAccept` | 拾页 R-14, R-15 / #338 四档均须用户点击接受与二次复核 |
| `ResourceWritePolicy.EvaluateApply` | `evaluateApply` | 拾页 R-15 / #338 一次性回执原子落盘与内容摘要核对 |
| `ResourceWritePolicy.InvalidateInFlight` | `invalidateInFlight` | 拾页 R-14 / #338 撤权与换代次作废全部在途提议 |
| `ResourceWritePolicy.ReconcileUnknown` | `reconcileUnknown` | 拾页 R-15 / #338 结果不明先查最新摘要再定性 |
| `ResourceWritePolicy.IsAppliedReceipt` | `isAppliedReceipt` | 拾页 R-15 / 工作台 R-60 / #338 模型口头宣称永不判为已修改 |

方向前提

* `actor`、`sameSession`、`sameAppIdentity`、`sameAppGeneration`、`sameContainer`、`sameExecutor`、
  `wiringUsable`、`withinSize`、`underPending`、`baseDigestOk`、`digestMatches`、`oldDigestMatches`、
  `appliedContentMatches`、`probeSucceeded`、`matchesProposed` 与 `matchesBefore` 均由受信宿主与
  单一写入者日志核对真实提供方数据产生，不由应用页面、Agent 或执行者自报。
* 临时文件 `fsync` + 原子换名、64 KiB UTF-8 字节计数、跨进程杀工作进程重开核对及浏览器受信差异卡
  由工作进程单测、宿主集成测试与真实 Chromium 浏览器回归验证。
-/
namespace Formal.ResourceWrite

inductive GrantKind where
  | none | readOnly | writeGrant
  deriving DecidableEq

inductive WriteGrantStatus where
  | active | revoked | expired | staleGeneration | wiringVoid
  deriving DecidableEq

inductive AccessMode where
  | plan | ask | acceptEdits | full
  deriving DecidableEq

inductive WriteOp where
  | update | create | delete
  deriving DecidableEq

inductive Actor where
  | user | agent | appPage | executor
  deriving DecidableEq

inductive CardStatus where
  | pending | accepted | applied | rejected | voided | outcomeUnknown
  deriving DecidableEq

inductive ProposeVerdict where
  | showCard
  | denyReadOnly
  | denyNoWriteGrant
  | denyDelete
  | denyCrossContainer
  | denyCrossExecutor
  | denyBinding
  | denySizeLimit
  | denyPendingLimit
  | denyStaleDigest
  deriving DecidableEq

inductive AcceptVerdict where
  | issueReceipt
  | denyNonUser
  | denyCardState
  | denyGrantInvalid
  | denyDigestDrift
  deriving DecidableEq

inductive ApplyVerdict where
  | commitWrite
  | denyNotAccepted
  | denyReceiptSpent
  | denyGrantInvalid
  | denyOldDigestMismatch
  | denyContentMismatch
  | denyDelete
  deriving DecidableEq

inductive ReconcileOutcome where
  | confirmedApplied
  | confirmedUnchanged
  | driftedOther
  | stillUnknown
  deriving DecidableEq

/-- #338 R-14. A read-only grant never confers write authority; only an active independent write grant does. -/
def writeGrantValid (kind : GrantKind) (status : WriteGrantStatus) : Bool :=
  kind == .writeGrant && status == .active

/-- #338 R-14. Write authority binds session, app identity, app generation, container, executor, and live wiring. -/
def writeBindingsMatch
    (sameSession sameAppIdentity sameAppGeneration sameContainer sameExecutor wiringUsable : Bool) : Bool :=
  sameSession && sameAppIdentity && sameAppGeneration && sameContainer && sameExecutor && wiringUsable

/-- #338 R-14 / R-15. Propose only validates and stages a diff card; it never writes to disk.
Delete is always denied; read-only grants cannot write; size (> 64 KiB) and per-turn pending cap (10)
are enforced; stale base digests and revoked/inactive grants never display a diff card. -/
def evaluatePropose
    (grantKind : GrantKind) (grantActive : Bool) (op : WriteOp)
    (sameContainer sameExecutor bindingsOk withinSize underPending baseDigestOk : Bool) : ProposeVerdict :=
  if op == .delete then .denyDelete
  else if grantKind == .readOnly then .denyReadOnly
  else if grantKind == .none || !grantActive then .denyNoWriteGrant
  else if !sameContainer then .denyCrossContainer
  else if !sameExecutor then .denyCrossExecutor
  else if !bindingsOk then .denyBinding
  else if !withinSize then .denySizeLimit
  else if !underPending then .denyPendingLimit
  else if !baseDigestOk then .denyStaleDigest
  else .showCard

/-- #338 R-14 / R-15. Accepting a pending diff card requires an explicit user click in all four access modes
(including `full`), a pending card, an active write grant on the same app generation, and an unchanged base digest.
Agent, app page, and executor can never accept on behalf of the user. -/
def evaluateAccept
    (actor : Actor) (_mode : AccessMode) (card : CardStatus)
    (grantStillValid sameGeneration digestMatches : Bool) : AcceptVerdict :=
  if actor != .user then .denyNonUser
  else if card != .pending then .denyCardState
  else if !grantStillValid || !sameGeneration then .denyGrantInvalid
  else if !digestMatches then .denyDigestDrift
  else .issueReceipt

/-- #338 R-15. Applying a write requires a user-accepted card, a fresh one-time receipt (lands at most once),
a valid grant on the same generation, matching old digest at the provider, matching accepted content digest,
and a non-delete operation. -/
def evaluateApply
    (card : CardStatus) (op : WriteOp)
    (receiptFresh grantStillValid sameGeneration oldDigestMatches appliedContentMatches : Bool) : ApplyVerdict :=
  if op == .delete then .denyDelete
  else if card != .accepted then .denyNotAccepted
  else if !receiptFresh then .denyReceiptSpent
  else if !grantStillValid || !sameGeneration then .denyGrantInvalid
  else if !oldDigestMatches then .denyOldDigestMismatch
  else if !appliedContentMatches then .denyContentMismatch
  else .commitWrite

/-- #338 R-14. Revocation, generation advance, or wiring break voids every pending proposal immediately. -/
def invalidateInFlight
    (card : CardStatus) (revoked generationChanged wiringBroken : Bool) : CardStatus :=
  if card == .pending && (revoked || generationChanged || wiringBroken) then .voided else card

/-- #338 R-15. Unknown apply outcomes (timeout or killed worker) never auto-retry and never show as applied;
reconciliation probes the latest authoritative digest first. -/
def reconcileUnknown
    (probeSucceeded matchesProposed matchesBefore : Bool) : ReconcileOutcome :=
  if !probeSucceeded then .stillUnknown
  else if matchesProposed then .confirmedApplied
  else if matchesBefore then .confirmedUnchanged
  else .driftedOther

/-- #338 R-15 / Workbench R-60. UI modified status reflects only a verified applied receipt, never model prose. -/
def isAppliedReceipt (card : CardStatus) (_modelClaimsModified : Bool) : Bool :=
  card == .applied

-- ---- Theorems ----

theorem writeGrantValid_iff (k : GrantKind) (s : WriteGrantStatus) :
    writeGrantValid k s = true ↔ k = .writeGrant ∧ s = .active := by
  cases k <;> cases s <;> simp [writeGrantValid]

theorem readOnly_never_valid_write_grant (s : WriteGrantStatus) :
    writeGrantValid .readOnly s = false := by
  cases s <;> rfl

theorem revoked_or_stale_write_grant_invalid (k : GrantKind) (s : WriteGrantStatus) (hs : s ≠ .active) :
    writeGrantValid k s = false := by
  cases k <;> cases s <;> simp [writeGrantValid] at hs ⊢

theorem writeBindingsMatch_iff (ss ai ag sc se wu : Bool) :
    writeBindingsMatch ss ai ag sc se wu = true ↔
      ss = true ∧ ai = true ∧ ag = true ∧ sc = true ∧ se = true ∧ wu = true := by
  cases ss <;> cases ai <;> cases ag <;> cases sc <;> cases se <;> cases wu <;>
    simp [writeBindingsMatch]

theorem propose_readOnly_always_denied
    (ga : Bool) (op : WriteOp) (sc se bk ws up bd : Bool) :
    evaluatePropose .readOnly ga op sc se bk ws up bd ≠ .showCard := by
  cases op <;> simp [evaluatePropose]

theorem propose_delete_always_denied
    (gk : GrantKind) (ga sc se bk ws up bd : Bool) :
    evaluatePropose gk ga .delete sc se bk ws up bd = .denyDelete := by
  simp [evaluatePropose]

theorem propose_cross_container_denied
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (se bk ws up bd : Bool) :
    evaluatePropose gk ga op false se bk ws up bd ≠ .showCard := by
  cases gk <;> cases ga <;> cases op <;> simp [evaluatePropose]

theorem propose_cross_executor_denied
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (sc bk ws up bd : Bool) :
    evaluatePropose gk ga op sc false bk ws up bd ≠ .showCard := by
  cases gk <;> cases ga <;> cases op <;> cases sc <;> simp [evaluatePropose]

theorem propose_over_size_denied
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (sc se bk up bd : Bool) :
    evaluatePropose gk ga op sc se bk false up bd ≠ .showCard := by
  cases gk <;> cases ga <;> cases op <;> cases sc <;> cases se <;> cases bk <;> simp [evaluatePropose]

theorem propose_over_pending_limit_denied
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (sc se bk ws bd : Bool) :
    evaluatePropose gk ga op sc se bk ws false bd ≠ .showCard := by
  cases gk <;> cases ga <;> cases op <;> cases sc <;> cases se <;> cases bk <;> cases ws <;> simp [evaluatePropose]

theorem propose_stale_digest_denied
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (sc se bk ws up : Bool) :
    evaluatePropose gk ga op sc se bk ws up false ≠ .showCard := by
  cases gk <;> cases ga <;> cases op <;> cases sc <;> cases se <;> cases bk <;> cases ws <;> cases up <;>
    simp [evaluatePropose]

theorem propose_inactive_grant_never_shows_card
    (gk : GrantKind) (op : WriteOp) (sc se bk ws up bd : Bool) :
    evaluatePropose gk false op sc se bk ws up bd ≠ .showCard := by
  cases gk <;> cases op <;> simp [evaluatePropose]

theorem propose_showCard_implies_all_guards
    (gk : GrantKind) (ga : Bool) (op : WriteOp) (sc se bk ws up bd : Bool)
    (h : evaluatePropose gk ga op sc se bk ws up bd = .showCard) :
    gk = .writeGrant ∧ ga = true ∧ op ≠ .delete ∧ sc = true ∧ se = true ∧
      bk = true ∧ ws = true ∧ up = true ∧ bd = true := by
  cases gk <;> cases ga <;> cases op <;> cases sc <;> cases se <;>
    cases bk <;> cases ws <;> cases up <;> cases bd <;>
    simp [evaluatePropose] at h ⊢

theorem non_user_never_accepts
    (a : Actor) (ha : a ≠ .user) (m : AccessMode) (c : CardStatus) (gv sg dm : Bool) :
    evaluateAccept a m c gv sg dm = .denyNonUser := by
  cases a <;> simp [evaluateAccept] at ha ⊢

theorem accept_independent_of_access_mode
    (a : Actor) (m1 m2 : AccessMode) (c : CardStatus) (gv sg dm : Bool) :
    evaluateAccept a m1 c gv sg dm = evaluateAccept a m2 c gv sg dm := by
  rfl

theorem full_mode_still_requires_user_accept
    (a : Actor) (ha : a ≠ .user) (c : CardStatus) (gv sg dm : Bool) :
    evaluateAccept a .full c gv sg dm = .denyNonUser := by
  exact non_user_never_accepts a ha .full c gv sg dm

theorem digest_drift_blocks_accept
    (a : Actor) (m : AccessMode) (c : CardStatus) (gv sg : Bool) :
    evaluateAccept a m c gv sg false ≠ .issueReceipt := by
  cases a <;> cases c <;> cases gv <;> cases sg <;> simp [evaluateAccept]

theorem accept_requires_all_guards
    (a : Actor) (m : AccessMode) (c : CardStatus) (gv sg dm : Bool)
    (h : evaluateAccept a m c gv sg dm = .issueReceipt) :
    a = .user ∧ c = .pending ∧ gv = true ∧ sg = true ∧ dm = true := by
  cases a <;> cases c <;> cases gv <;> cases sg <;> cases dm <;>
    simp [evaluateAccept] at h ⊢

theorem unaccepted_diff_never_commits
    (c : CardStatus) (hc : c ≠ .accepted) (op : WriteOp) (rf gv sg od ac : Bool) :
    evaluateApply c op rf gv sg od ac ≠ .commitWrite := by
  cases c <;> cases op <;> simp [evaluateApply] at hc ⊢

theorem spent_receipt_never_commits
    (c : CardStatus) (op : WriteOp) (gv sg od ac : Bool) :
    evaluateApply c op false gv sg od ac ≠ .commitWrite := by
  cases c <;> cases op <;> simp [evaluateApply]

theorem already_applied_never_commits_again
    (op : WriteOp) (rf gv sg od ac : Bool) :
    evaluateApply .applied op rf gv sg od ac ≠ .commitWrite := by
  exact unaccepted_diff_never_commits .applied (by decide) op rf gv sg od ac

theorem late_or_revoked_write_never_commits
    (c : CardStatus) (op : WriteOp) (rf gv sg od ac : Bool)
    (h : gv = false ∨ sg = false) :
    evaluateApply c op rf gv sg od ac ≠ .commitWrite := by
  rcases h with rfl | rfl <;> cases c <;> cases op <;> cases rf <;>
    simp [evaluateApply]

theorem old_digest_mismatch_never_commits
    (c : CardStatus) (op : WriteOp) (rf gv sg ac : Bool) :
    evaluateApply c op rf gv sg false ac ≠ .commitWrite := by
  cases c <;> cases op <;> cases rf <;> cases gv <;> cases sg <;> simp [evaluateApply]

theorem content_mismatch_never_commits
    (c : CardStatus) (op : WriteOp) (rf gv sg od : Bool) :
    evaluateApply c op rf gv sg od false ≠ .commitWrite := by
  cases c <;> cases op <;> cases rf <;> cases gv <;> cases sg <;> cases od <;> simp [evaluateApply]

theorem apply_delete_never_commits
    (c : CardStatus) (rf gv sg od ac : Bool) :
    evaluateApply c .delete rf gv sg od ac = .denyDelete := by
  simp [evaluateApply]

theorem commitWrite_implies_all_invariants
    (c : CardStatus) (op : WriteOp) (rf gv sg od ac : Bool)
    (h : evaluateApply c op rf gv sg od ac = .commitWrite) :
    c = .accepted ∧ op ≠ .delete ∧ rf = true ∧ gv = true ∧ sg = true ∧ od = true ∧ ac = true := by
  cases c <;> cases op <;> cases rf <;> cases gv <;> cases sg <;> cases od <;> cases ac <;>
    simp [evaluateApply] at h ⊢

theorem revoke_or_generation_voids_pending_proposal
    (rv gc wb : Bool) (h : rv = true ∨ gc = true ∨ wb = true) :
    invalidateInFlight .pending rv gc wb = .voided := by
  rcases h with rfl | rfl | rfl <;> simp [invalidateInFlight]

theorem voided_proposal_never_accepts_or_commits
    (a : Actor) (m : AccessMode) (op : WriteOp) (rf gv sg dm od ac : Bool) :
    evaluateAccept a m .voided gv sg dm ≠ .issueReceipt ∧
      evaluateApply .voided op rf gv sg od ac ≠ .commitWrite := by
  constructor
  · cases a <;> simp [evaluateAccept]
  · exact unaccepted_diff_never_commits .voided (by decide) op rf gv sg od ac

theorem reconcile_failed_probe_stays_unknown (mp mb : Bool) :
    reconcileUnknown false mp mb = .stillUnknown := by
  simp [reconcileUnknown]

theorem reconcile_unchanged_never_claims_applied :
    reconcileUnknown true false true = .confirmedUnchanged := by
  rfl

theorem model_claim_without_applied_diff_never_modified
    (c : CardStatus) (hc : c ≠ .applied) (claim : Bool) :
    isAppliedReceipt c claim = false := by
  cases c <;> simp [isAppliedReceipt] at hc ⊢

end Formal.ResourceWrite
