/-
Manuscript typesetting consent binding, Host file-based relay gate, Agent write-grant & turn-limit gate,
and publish separation (M15 #339 Part 2, D-116, D-117, Host R-94, Shiye R-21, Workbench R-65).

实现到模型的映射表

| 实现（`host/Longe.Core/ManuscriptTypesetPolicy.cs`） | 模型（`Formal.ManuscriptTypeset`） | 规则 / 议题 |
| --- | --- | --- |
| `ManuscriptTypesetPolicy.ConsentMatches` | `consentMatches` | 拾页 R-21 / 宿主 R-94 每份书稿一次同意严格绑定 `(书稿, 目的地, 账户)` |
| `ManuscriptTypesetPolicy.RevokeConsent` | `revokeConsent` | 拾页 R-21 / 宿主 R-94 收回同意立即失效 |
| `ManuscriptTypesetPolicy.ValidateStagedFile` | `validateStagedFile` | 宿主 R-94 私有目录普通文件、拒目录外/穿越/软硬链接/摘要不符/超限 |
| `ManuscriptTypesetPolicy.AdmitAction` | `admitAction` | 宿主 R-94 / 拾页 R-21 / 工作台 R-65 统一代发门禁与绝不替代发布 |
| `ManuscriptTypesetPolicy.OutboundRequestsSent` | `outboundRequestsSent` | 宿主 R-94 任意拒绝均零出站请求 |
| `ManuscriptTypesetPolicy.ResultFreshness` | `resultFreshness` | 拾页 R-22 改字后旧试排结果标「不是这一稿的」 |

方向前提

* 宿主先在受信边界验证应用运行态与代次、账户登录与槽位同意、持久化试排同意账本、工作台会话级写入授权
  （由 `ResourceWriteDesk` 权威持有）及单轮试排计数，再对工作进程返回的相对文件名执行逐级路径检查、
  `lstat`/硬链接检查、全量读取与 SHA-256 核对，最后决定是否代发并在 `finally` 中立即删除临时文件。
* 工作进程继续严守宿主 R-39 / R-41 零联网与零跨应用访问红线。
-/
namespace Formal.ManuscriptTypeset

inductive Initiator where
  | user
  | agent
  deriving DecidableEq

inductive ActionKind where
  | typeset
  | publish
  deriving DecidableEq

inductive ConsentScope where
  | typesetOnly
  deriving DecidableEq

structure ConsentBinding where
  manuscriptId : Nat
  destinationId : Nat
  accountId : Nat
  deriving DecidableEq

structure ConsentRecord where
  binding : ConsentBinding
  scope : ConsentScope
  revoked : Bool
  deriving DecidableEq

inductive StagedFileKind where
  | regularInPrivateDir
  | outsidePrivateDir
  | pathTraversal
  | symlink
  | hardlink
  | specialOrMissing
  deriving DecidableEq

inductive StagedFileVerdict where
  | admitFile
  | rejectOutside
  | rejectTraversal
  | rejectSymlink
  | rejectHardlink
  | rejectMissing
  | rejectDigestMismatch
  | rejectSizeLimit
  deriving DecidableEq

inductive TypesetVerdict where
  | allow
  | denyPublishNotAllowed
  | denyAppInactive
  | denyAccountNotSignedIn
  | denyAccountSlotNotConsented
  | denyConsentMissingOrMismatch
  | denyAgentWriteGrantMissing
  | denyTurnLimitExceeded
  | denyRateLimited
  | denyFileInvalid
  | denyDigestMismatch
  | denySizeLimit
  deriving DecidableEq

inductive StaleStatus where
  | fresh
  | stale
  deriving DecidableEq

/-- Workbench R-65 / #339. Maximum Agent typeset calls within one turn. -/
def maxAgentTypesetsPerTurn : Nat := 20

/-- Shiye R-21 / Host R-94. Valid typeset consent must exist, remain unrevoked, be scoped strictly
to `typesetOnly`, and match the exact `(manuscriptId, destinationId, accountId)` triple. -/
def consentMatches (consent : Option ConsentRecord) (target : ConsentBinding) : Bool :=
  match consent with
  | none => false
  | some c => !c.revoked && c.scope == .typesetOnly && c.binding == target

/-- Shiye R-21. Revoking consent immediately marks the record revoked. -/
def revokeConsent (c : ConsentRecord) : ConsentRecord :=
  { c with revoked := true }

/-- Host R-94. Worker-staged file must be a single-link regular file inside the worker's private directory,
within size ceiling, and match the worker-declared SHA-256 digest byte-for-byte. -/
def validateStagedFile (kind : StagedFileKind) (digestMatches withinSize : Bool) : StagedFileVerdict :=
  match kind with
  | .outsidePrivateDir => .rejectOutside
  | .pathTraversal => .rejectTraversal
  | .symlink => .rejectSymlink
  | .hardlink => .rejectHardlink
  | .specialOrMissing => .rejectMissing
  | .regularInPrivateDir =>
      if !withinSize then .rejectSizeLimit
      else if !digestMatches then .rejectDigestMismatch
      else .admitFile

/-- Host R-94 / Shiye R-21 / Workbench R-65. Unified admission gate shared by the Shiye UI button
and the Workbench Agent `typeset_manuscript` tool. Typeset consent can NEVER authorize `publish`. -/
def admitAction
    (action : ActionKind)
    (initiator : Initiator)
    (appActive : Bool)
    (accountSignedIn : Bool)
    (accountSlotConsented : Bool)
    (consent : Option ConsentRecord)
    (target : ConsentBinding)
    (agentHasWriteGrant : Bool)
    (turnTypesetCount : Nat)
    (withinRateLimit : Bool)
    (fileKind : StagedFileKind)
    (fileDigestMatches : Bool)
    (fileWithinSize : Bool) : TypesetVerdict :=
  if action == .publish then .denyPublishNotAllowed
  else if !appActive then .denyAppInactive
  else if !accountSignedIn then .denyAccountNotSignedIn
  else if !accountSlotConsented then .denyAccountSlotNotConsented
  else if !consentMatches consent target then .denyConsentMissingOrMismatch
  else if initiator == .agent && !agentHasWriteGrant then .denyAgentWriteGrantMissing
  else if initiator == .agent && turnTypesetCount >= maxAgentTypesetsPerTurn then .denyTurnLimitExceeded
  else if !withinRateLimit then .denyRateLimited
  else match validateStagedFile fileKind fileDigestMatches fileWithinSize with
    | .admitFile => .allow
    | .rejectDigestMismatch => .denyDigestMismatch
    | .rejectSizeLimit => .denySizeLimit
    | _ => .denyFileInvalid

/-- Host R-94. Outbound HTTP requests are sent if and only if every gate returns `allow`. -/
def outboundRequestsSent (v : TypesetVerdict) : Bool :=
  v == .allow

/-- Shiye R-22. Any manuscript edit changes its digest so the prior typeset result becomes `stale`. -/
def resultFreshness (recordedDigestMatchesCurrent : Bool) : StaleStatus :=
  if recordedDigestMatchesCurrent then .fresh else .stale

-- ---- Theorems ----

theorem validateStagedFile_eq_admit_iff (fk : StagedFileKind) (digestOk sizeOk : Bool) :
    validateStagedFile fk digestOk sizeOk = .admitFile ↔
    fk = .regularInPrivateDir ∧ digestOk = true ∧ sizeOk = true := by
  cases fk <;> cases digestOk <;> cases sizeOk <;> simp [validateStagedFile]

theorem allow_iff_all_guards_hold
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    admitAction action initiator appActive accountSignedIn accountSlotConsented
      consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk = .allow ↔
    (action = .typeset ∧
     appActive = true ∧
     accountSignedIn = true ∧
     accountSlotConsented = true ∧
     consentMatches consent target = true ∧
     (initiator = .agent → agentHasWriteGrant = true ∧ turnCount < maxAgentTypesetsPerTurn) ∧
     withinRate = true ∧
     fileKind = .regularInPrivateDir ∧
     digestOk = true ∧
     sizeOk = true) := by
  unfold admitAction
  cases action
  · cases appActive
    · simp
    · cases accountSignedIn
      · simp
      · cases accountSlotConsented
        · simp
        · cases hc : consentMatches consent target
          · simp
          · cases initiator
            · cases withinRate
              · simp
              · simp only [beq_iff_eq, reduceCtorEq, Bool.not_true, Bool.false_eq_true, ↓reduceIte,
                  true_and, false_implies]
                cases hvf : validateStagedFile fileKind digestOk sizeOk with
                | admitFile =>
                    have hv := (validateStagedFile_eq_admit_iff fileKind digestOk sizeOk).mp hvf
                    simp [hv]
                | rejectDigestMismatch | rejectSizeLimit | rejectOutside | rejectTraversal | rejectSymlink | rejectHardlink | rejectMissing =>
                    have hne : validateStagedFile fileKind digestOk sizeOk ≠ .admitFile := by rw [hvf]; decide
                    constructor
                    · intro h; cases h
                    · rintro ⟨hfk, hdig, hsz⟩
                      exact absurd ((validateStagedFile_eq_admit_iff fileKind digestOk sizeOk).mpr ⟨hfk, hdig, hsz⟩) hne
            · cases agentHasWriteGrant
              · simp
              · by_cases hlim : turnCount ≥ maxAgentTypesetsPerTurn
                · have hge : decide (turnCount ≥ maxAgentTypesetsPerTurn) = true := decide_eq_true hlim
                  simp only [beq_iff_eq, reduceCtorEq, Bool.not_true, Bool.false_eq_true, ↓reduceIte,
                    Bool.and_false, hge, true_and, forall_const]
                  constructor
                  · intro h; cases h
                  · intro h; omega
                · have hlt : turnCount < maxAgentTypesetsPerTurn := by omega
                  have hge : decide (turnCount ≥ maxAgentTypesetsPerTurn) = false := decide_eq_false hlim
                  cases withinRate
                  · simp [hge]
                  · simp only [beq_iff_eq, reduceCtorEq, Bool.not_true, Bool.false_eq_true, ↓reduceIte,
                      Bool.and_false, hge, true_and, hlt, forall_const]
                    cases hvf : validateStagedFile fileKind digestOk sizeOk with
                    | admitFile =>
                        have hv := (validateStagedFile_eq_admit_iff fileKind digestOk sizeOk).mp hvf
                        simp [hv]
                    | rejectDigestMismatch | rejectSizeLimit | rejectOutside | rejectTraversal | rejectSymlink | rejectHardlink | rejectMissing =>
                        have hne : validateStagedFile fileKind digestOk sizeOk ≠ .admitFile := by rw [hvf]; decide
                        constructor
                        · intro h; cases h
                        · rintro ⟨hfk, hdig, hsz⟩
                          exact absurd ((validateStagedFile_eq_admit_iff fileKind digestOk sizeOk).mpr ⟨hfk, hdig, hsz⟩) hne
  · simp

theorem outbound_false_of_ne_allow {v : TypesetVerdict} (h : v ≠ .allow) :
    outboundRequestsSent v = false := by
  cases v <;> simp [outboundRequestsSent] at h ⊢

theorem typeset_consent_never_authorizes_publish
    (initiator : Initiator) (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    admitAction .publish initiator appActive accountSignedIn accountSlotConsented
      consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk = .denyPublishNotAllowed ∧
    outboundRequestsSent
      (admitAction .publish initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  simp [admitAction, outboundRequestsSent]

theorem no_request_without_matching_consent
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : consentMatches consent target = false) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  rw [h] at hc
  exact Bool.false_ne_true hc.2.2.2.2.1

theorem none_consent_never_sends
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        none target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false :=
  no_request_without_matching_consent action initiator appActive accountSignedIn accountSlotConsented
    none target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk rfl

theorem revoked_consent_immediately_blocks
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (c : ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        (some (revokeConsent c)) target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply no_request_without_matching_consent
  simp [consentMatches, revokeConsent]

theorem changed_manuscript_invalidates_consent
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (c : ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : c.binding.manuscriptId ≠ target.manuscriptId) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        (some c) target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply no_request_without_matching_consent
  have hne : c.binding ≠ target := fun heq => h (congrArg ConsentBinding.manuscriptId heq)
  simp [consentMatches, hne]

theorem changed_destination_invalidates_consent
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (c : ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : c.binding.destinationId ≠ target.destinationId) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        (some c) target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply no_request_without_matching_consent
  have hne : c.binding ≠ target := fun heq => h (congrArg ConsentBinding.destinationId heq)
  simp [consentMatches, hne]

theorem changed_account_invalidates_consent
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (c : ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : c.binding.accountId ≠ target.accountId) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        (some c) target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply no_request_without_matching_consent
  have hne : c.binding ≠ target := fun heq => h (congrArg ConsentBinding.accountId heq)
  simp [consentMatches, hne]

theorem agent_without_write_grant_never_sends
    (action : ActionKind)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action .agent appActive accountSignedIn accountSlotConsented
        consent target false turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact Bool.false_ne_true (hc.2.2.2.2.2.1 rfl).1

theorem agent_exceeding_turn_limit_denied
    (action : ActionKind)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : turnCount ≥ maxAgentTypesetsPerTurn) :
    outboundRequestsSent
      (admitAction action .agent appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  have hlt := (hc.2.2.2.2.2.1 rfl).2
  omega

theorem user_not_blocked_by_agent_write_grant
    (target : ConsentBinding) (turnCount : Nat) :
    admitAction .typeset .user true true true
      (some ⟨target, .typesetOnly, false⟩) target false turnCount true
      .regularInPrivateDir true true = .allow := by
  simp [admitAction, consentMatches, validateStagedFile]

theorem non_regular_file_always_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : fileKind ≠ .regularInPrivateDir) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact h hc.2.2.2.2.2.2.2.1

theorem outside_dir_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate .outsidePrivateDir digestOk sizeOk) = false :=
  non_regular_file_always_zero_requests action initiator appActive accountSignedIn accountSlotConsented
    consent target agentHasWriteGrant turnCount withinRate .outsidePrivateDir digestOk sizeOk (by decide)

theorem traversal_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate .pathTraversal digestOk sizeOk) = false :=
  non_regular_file_always_zero_requests action initiator appActive accountSignedIn accountSlotConsented
    consent target agentHasWriteGrant turnCount withinRate .pathTraversal digestOk sizeOk (by decide)

theorem symlink_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate .symlink digestOk sizeOk) = false :=
  non_regular_file_always_zero_requests action initiator appActive accountSignedIn accountSlotConsented
    consent target agentHasWriteGrant turnCount withinRate .symlink digestOk sizeOk (by decide)

theorem hardlink_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate .hardlink digestOk sizeOk) = false :=
  non_regular_file_always_zero_requests action initiator appActive accountSignedIn accountSlotConsented
    consent target agentHasWriteGrant turnCount withinRate .hardlink digestOk sizeOk (by decide)

theorem special_or_missing_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate .specialOrMissing digestOk sizeOk) = false :=
  non_regular_file_always_zero_requests action initiator appActive accountSignedIn accountSlotConsented
    consent target agentHasWriteGrant turnCount withinRate .specialOrMissing digestOk sizeOk (by decide)

theorem digest_mismatch_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind false sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact Bool.false_ne_true hc.2.2.2.2.2.2.2.2.1

theorem oversized_file_zero_requests
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk false) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact Bool.false_ne_true hc.2.2.2.2.2.2.2.2.2

theorem unauthenticated_never_sends
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool)
    (h : accountSignedIn = false ∨ accountSlotConsented = false) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  cases h with
  | inl h1 => rw [h1] at hc; exact Bool.false_ne_true hc.2.2.1
  | inr h2 => rw [h2] at hc; exact Bool.false_ne_true hc.2.2.2.1

theorem rate_limited_never_sends
    (action : ActionKind) (initiator : Initiator)
    (appActive accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator appActive accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount false fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact Bool.false_ne_true hc.2.2.2.2.2.2.1

theorem inactive_app_never_sends
    (action : ActionKind) (initiator : Initiator)
    (accountSignedIn accountSlotConsented : Bool)
    (consent : Option ConsentRecord) (target : ConsentBinding)
    (agentHasWriteGrant : Bool) (turnCount : Nat) (withinRate : Bool)
    (fileKind : StagedFileKind) (digestOk sizeOk : Bool) :
    outboundRequestsSent
      (admitAction action initiator false accountSignedIn accountSlotConsented
        consent target agentHasWriteGrant turnCount withinRate fileKind digestOk sizeOk) = false := by
  apply outbound_false_of_ne_allow
  intro hall
  have hc := (allow_iff_all_guards_hold ..).mp hall
  exact Bool.false_ne_true hc.2.1

theorem edit_marks_old_result_stale :
    resultFreshness false = .stale ∧ resultFreshness true = .fresh :=
  ⟨rfl, rfl⟩

end Formal.ManuscriptTypeset
