import Formal.Admission
import Formal.AppAccounts
import Formal.AppNetwork
import Formal.References
import Formal.WorkerTaint

/-!
Longe Host · M19 白瓷 GitHub 应用、设备流账户、只读 GraphQL、动作通道与生态接线（D-144，R-112～R-116，
工作台 R-77，日历 R-8，#435、#436）。先于实现写成，照语义包写。

全部 43 条性质零 `sorry`、零 `native_decide`，仅依赖 Lean 三条标准公理。

实现到模型的映射表：
  admitBuiltInProvider       → AppAccountPolicy.AdmitBuiltInProvider
  validateProviderEndpoints  → AppAccountPolicy.ValidateProviderEndpoints
  stepDeviceFlow             → GitHubDeviceFlowPolicy.Step
  applyRefreshOutcome        → GitHubTokenRotationPolicy.ApplyRefresh
  storeSharedAccessToken     → GitHubTokenRotationPolicy.StoreSharedAccessToken
  beginSingleFlightRefresh   → GitHubTokenRotationPolicy.BeginRefresh
  stepPartitionErase         → GitHubCachePartitionPolicy.Step
  admitManifestGraphQl       → AppNetworkPolicy.AdmitManifestGraphQl
  admitRuntimeGraphQl        → AppNetworkPolicy.AdmitRuntimeGraphQl
  validEtag / admitIfNoneMatch → AppNetworkPolicy.ValidEtag / AdmitIfNoneMatch
  evaluateConditionalResponse → AppNetworkPolicy.EvaluateConditionalResponse
  filterGitHubResponseHeaders → AppNetworkPolicy.FilterResponseHeaders
  parseGitHubPointer         → ReferenceProtocol.ParseGitHubPointer
  effectiveSensitivity       → GitHubSensitivityPolicy.EffectiveSensitivity
  canPersistBodyToDisk       → GitHubCachePolicy.CanPersistBodyToDisk
  admitGitHubAction          → GitHubActionPolicy.AdmitAction
  stepWriteOutcome           → GitHubActionPolicy.StepOutcome
  selectVibeSource           → CalendarVibePolicy.SelectSource
-/
namespace Formal.GitHubApp

open Formal.Admission
open Formal.AppAccounts
open Formal.AppNetwork
open Formal.References
open Formal.WorkerTaint

/-! ## 1. 内置封闭账户提供方目录与 OIDC 同源正交边界（R-83、R-112） -/

def officialGitHubIssuer : String := "https://github.com"
def officialGitHubPackageId : String := "ai.longe.github"
def officialDeviceAuthEndpoint : String := "https://github.com/login/device/code"
def officialVerificationUri : String := "https://github.com/login/device"
def officialTokenEndpoint : String := "https://github.com/login/oauth/access_token"
def officialUserInfoEndpoint : String := "https://api.github.com/user"

structure ProviderBindRequest where
  issuer : String
  packageId : String
  publisherFingerprint : String
  clientId : String
  officialFingerprint : String
  officialClientId : String
  devMode : Bool
  signer : Signer
  allowedLoopback : List String
  loopbackOrigin : Option String
  deriving DecidableEq, Repr

inductive ProviderAdmitVerdict where
  | allowBuiltInGitHub
  | allowDevLoopback (origin : String)
  | allowStandardOidc
  | reject (code : String)
  deriving DecidableEq, Repr

def isBuiltInIssuer (issuer : String) : Bool :=
  issuer == officialGitHubIssuer

def admitBuiltInProvider (req : ProviderBindRequest) : ProviderAdmitVerdict :=
  match req.loopbackOrigin with
  | some orig =>
    if !isLoopbackOrigin orig then .reject "BAD_PACKAGE"
    else if !(req.devMode && req.signer == .localKey && req.allowedLoopback.contains orig) then
      .reject "NETWORK_LOOPBACK_NOT_ALLOWED"
    else .allowDevLoopback orig
  | none =>
    if !isBuiltInIssuer req.issuer then .allowStandardOidc
    else if req.officialClientId.isEmpty then .reject "GITHUB_APP_UNCONFIGURED"
    else if req.packageId != officialGitHubPackageId ||
            req.publisherFingerprint != req.officialFingerprint ||
            req.publisherFingerprint.isEmpty ||
            req.clientId != req.officialClientId then
      .reject "ACCOUNT_PROVIDER_APP_FORBIDDEN"
    else .allowBuiltInGitHub

structure DiscoveryCheck where
  issuer : String
  deviceAuthEndpoint : String
  verificationUri : String
  tokenEndpoint : String
  userInfoEndpoint : String
  allEndpointsSameOriginAsIssuer : Bool
  deriving DecidableEq, Repr

inductive DiscoveryVerdict where
  | valid
  | invalid (code : String)
  deriving DecidableEq, Repr

def validateProviderEndpoints (d : DiscoveryCheck) : DiscoveryVerdict :=
  if isBuiltInIssuer d.issuer then
    if d.deviceAuthEndpoint == officialDeviceAuthEndpoint &&
       d.verificationUri == officialVerificationUri &&
       d.tokenEndpoint == officialTokenEndpoint &&
       d.userInfoEndpoint == officialUserInfoEndpoint then
      .valid
    else .invalid "ACCOUNT_DISCOVERY_INVALID"
  else
    if d.allEndpointsSameOriginAsIssuer then .valid
    else .invalid "ACCOUNT_DISCOVERY_INVALID"

theorem non_builtin_requires_same_origin (d : DiscoveryCheck)
    (hnon : isBuiltInIssuer d.issuer = false)
    (hcross : d.allEndpointsSameOriginAsIssuer = false) :
    validateProviderEndpoints d = .invalid "ACCOUNT_DISCOVERY_INVALID" := by
  simp [validateProviderEndpoints, hnon, hcross]

theorem github_only_pinned_endpoints (d : DiscoveryCheck)
    (hgh : d.issuer = officialGitHubIssuer)
    (hval : validateProviderEndpoints d = .valid) :
    d.deviceAuthEndpoint = officialDeviceAuthEndpoint ∧
    d.verificationUri = officialVerificationUri ∧
    d.tokenEndpoint = officialTokenEndpoint ∧
    d.userInfoEndpoint = officialUserInfoEndpoint := by
  unfold validateProviderEndpoints at hval
  have hbi : isBuiltInIssuer d.issuer = true := by simp [isBuiltInIssuer, hgh]
  simp only [hbi, ↓reduceIte] at hval
  split at hval
  · rename_i hcond
    simp only [Bool.and_eq_true, beq_iff_eq] at hcond
    exact ⟨hcond.1.1.1, hcond.1.1.2, hcond.1.2, hcond.2⟩
  · cases hval

theorem phishing_verification_uri_rejected (d : DiscoveryCheck)
    (hgh : d.issuer = officialGitHubIssuer)
    (hphish : d.verificationUri ≠ officialVerificationUri) :
    validateProviderEndpoints d = .invalid "ACCOUNT_DISCOVERY_INVALID" := by
  unfold validateProviderEndpoints
  have hbi : isBuiltInIssuer d.issuer = true := by simp [isBuiltInIssuer, hgh]
  simp [hbi, hphish]

theorem loopback_override_requires_dev_local_allowlist (req : ProviderBindRequest) (orig : String)
    (h : admitBuiltInProvider req = .allowDevLoopback orig) :
    req.devMode = true ∧ req.signer = .localKey ∧ orig ∈ req.allowedLoopback := by
  unfold admitBuiltInProvider at h
  cases hlo : req.loopbackOrigin with
  | none =>
    simp only [hlo] at h
    split at h
    · cases h
    · split at h
      · cases h
      · split at h <;> cases h
  | some o =>
    simp only [hlo] at h
    split at h
    · cases h
    · split at h
      · cases h
      · cases h
        rename_i _ hnot
        have hdm : req.devMode = true := by cases hm : req.devMode <;> simp_all
        have hsg : req.signer = .localKey := by cases hs : req.signer <;> simp_all
        have hlb : orig ∈ req.allowedLoopback := by
          by_cases hm : orig ∈ req.allowedLoopback
          · exact hm
          · exfalso; simp [hdm, hsg, List.contains_eq_mem, hm] at hnot
        exact ⟨hdm, hsg, hlb⟩

theorem non_official_app_cannot_use_builtin_github (req : ProviderBindRequest)
    (hnoLoop : req.loopbackOrigin = none)
    (hgh : req.issuer = officialGitHubIssuer)
    (hcfg : req.officialClientId.isEmpty = false)
    (hmismatch : req.packageId ≠ officialGitHubPackageId ∨
                 req.publisherFingerprint ≠ req.officialFingerprint ∨
                 req.clientId ≠ req.officialClientId) :
    admitBuiltInProvider req = .reject "ACCOUNT_PROVIDER_APP_FORBIDDEN" := by
  unfold admitBuiltInProvider
  have hbi : isBuiltInIssuer req.issuer = true := by simp [isBuiltInIssuer, hgh]
  simp only [hnoLoop, hbi, Bool.not_true, Bool.false_eq_true, ↓reduceIte, hcfg]
  rcases hmismatch with h | h | h <;> simp [h]

/-! ## 2. RFC 8628 设备流状态机、单调退避与零落盘（R-112） -/

inductive DeviceFlowPhase where
  | polling
  | completed (subject : String)
  | cancelled
  | timedOut
  | failed (code : String)
  deriving DecidableEq, Repr

structure DeviceFlowState where
  phase : DeviceFlowPhase
  deviceCode : String
  userCode : String
  intervalSec : Nat
  expiresInSec : Nat
  persistedMasters : List String
  deriving DecidableEq, Repr

structure DeviceUiSnapshot where
  userCode : String
  intervalSec : Nat
  expiresInSec : Nat
  hasDeviceCode : Bool
  deriving DecidableEq, Repr

def deviceUiSnapshot (s : DeviceFlowState) : DeviceUiSnapshot :=
  ⟨s.userCode, s.intervalSec, s.expiresInSec, false⟩

def isNumericSubject (s : String) : Bool :=
  !s.isEmpty && s.toList.all fun c => '0' ≤ c && c ≤ '9'

inductive DevicePollEvent where
  | authorizationPending
  | slowDown (serverInterval : Option Nat)
  | accessDenied
  | expiredToken
  | unverifiedUserEmail
  | otherError
  | userCancel
  | timeout
  | authorized (subject : Option String) (hasRefreshToken : Bool) (hasExpiresIn : Bool)
  deriving DecidableEq, Repr

def clampInterval (sec : Nat) : Nat :=
  if sec < 5 then 5 else sec

def clampExpiry (sec : Nat) : Nat :=
  if sec > 900 then 900 else sec

def nextSlowDownInterval (current : Nat) (serverInterval : Option Nat) : Nat :=
  let minNext := current + 5
  match serverInterval with
  | none => minNext
  | some s => if s > minNext then s else minNext

def stepDeviceFlow (s : DeviceFlowState) (ev : DevicePollEvent) : DeviceFlowState :=
  match s.phase with
  | .polling =>
    match ev with
    | .authorizationPending => s
    | .slowDown serverInt =>
      { s with intervalSec := nextSlowDownInterval s.intervalSec serverInt }
    | .accessDenied | .userCancel =>
      { s with phase := .cancelled }
    | .expiredToken | .timeout =>
      { s with phase := .timedOut }
    | .unverifiedUserEmail =>
      { s with phase := .failed "ACCOUNT_EMAIL_UNVERIFIED" }
    | .otherError =>
      { s with phase := .failed "ACCOUNT_LOGIN_FAILED" }
    | .authorized subj hasRefresh hasExpires =>
      match subj with
      | some sub =>
        if hasRefresh && hasExpires && isNumericSubject sub then
          let rest := s.persistedMasters.filter (· != sub)
          { s with phase := .completed sub, persistedMasters := rest ++ [sub] }
        else
          { s with phase := .failed "ACCOUNT_LOGIN_FAILED" }
      | none =>
        { s with phase := .failed "ACCOUNT_LOGIN_FAILED" }
  | _ => s

theorem uiSnapshot_never_contains_device_code (s : DeviceFlowState) :
    (deviceUiSnapshot s).hasDeviceCode = false := rfl

theorem slow_down_strictly_increases_interval (s : DeviceFlowState) (srv : Option Nat)
    (hpoll : s.phase = .polling) :
    (stepDeviceFlow s (.slowDown srv)).intervalSec ≥ s.intervalSec + 5 ∧
    (stepDeviceFlow s (.slowDown srv)).intervalSec > s.intervalSec := by
  simp only [stepDeviceFlow, hpoll, nextSlowDownInterval]
  cases srv with
  | none =>
    dsimp only
    omega
  | some n =>
    dsimp only
    split <;> omega

theorem unfinished_device_flow_never_persists_master (s : DeviceFlowState) (ev : DevicePollEvent)
    (hunf : ev = .authorizationPending ∨ (∃ n, ev = .slowDown n) ∨ ev = .accessDenied ∨
            ev = .expiredToken ∨ ev = .unverifiedUserEmail ∨ ev = .otherError ∨
            ev = .userCancel ∨ ev = .timeout) :
    (stepDeviceFlow s ev).persistedMasters = s.persistedMasters := by
  cases hp : s.phase with
  | polling =>
    rcases hunf with h | ⟨n, h⟩ | h | h | h | h | h | h <;> simp [stepDeviceFlow, hp, h]
  | completed _ => simp [stepDeviceFlow, hp]
  | cancelled => simp [stepDeviceFlow, hp]
  | timedOut => simp [stepDeviceFlow, hp]
  | failed _ => simp [stepDeviceFlow, hp]

theorem missing_subject_or_token_never_persists_master (s : DeviceFlowState)
    (subj : Option String) (hasRefresh hasExpires : Bool)
    (hbad : subj = none ∨ hasRefresh = false ∨ hasExpires = false ∨
            (∃ sub, subj = some sub ∧ isNumericSubject sub = false)) :
    (stepDeviceFlow s (.authorized subj hasRefresh hasExpires)).persistedMasters = s.persistedMasters := by
  cases hp : s.phase with
  | polling =>
    rcases hbad with h | h | h | ⟨sub, hs, hn⟩
    · simp [stepDeviceFlow, hp, h]
    · cases subj <;> simp [stepDeviceFlow, hp, h]
    · cases subj <;> simp [stepDeviceFlow, hp, h]
    · simp [stepDeviceFlow, hp, hs, hn]
  | completed _ => simp [stepDeviceFlow, hp]
  | cancelled => simp [stepDeviceFlow, hp]
  | timedOut => simp [stepDeviceFlow, hp]
  | failed _ => simp [stepDeviceFlow, hp]

/-! ## 3. 单账户共享 `ghu_`、单飞单次轮换刷新与 `bad_refresh_token` 清理（R-113） -/

structure SharedAccessEntry where
  accountKey : String
  tokenValue : String
  deriving DecidableEq, Repr

structure RotationState where
  masters : List String
  sharedAccess : List SharedAccessEntry
  inFlightRefresh : List String
  deriving DecidableEq, Repr

inductive RefreshOutcome where
  | rotated (newAccess : String)
  | badRefreshToken
  | invalidGrant
  | networkError
  | incorrectClientCredentials
  | keychainWriteFailed (newAccess : String)
  deriving DecidableEq, Repr

def storeSharedAccessToken (entries : List SharedAccessEntry) (acct tok : String) : List SharedAccessEntry :=
  entries.filter (fun e => e.accountKey != acct) ++ [⟨acct, tok⟩]

def applyRefreshOutcome (s : RotationState) (acct : String) (out : RefreshOutcome) : RotationState × String :=
  let clearedFlight := s.inFlightRefresh.filter (· != acct)
  match out with
  | .rotated newTok =>
    ({ masters := s.masters,
       sharedAccess := storeSharedAccessToken s.sharedAccess acct newTok,
       inFlightRefresh := clearedFlight }, "OK")
  | .badRefreshToken | .invalidGrant =>
    ({ masters := s.masters.filter (· != acct),
       sharedAccess := s.sharedAccess.filter (fun e => e.accountKey != acct),
       inFlightRefresh := clearedFlight }, "ACCOUNT_SIGNIN_REQUIRED")
  | .networkError =>
    ({ s with inFlightRefresh := clearedFlight }, "NETWORK_UNREACHABLE")
  | .incorrectClientCredentials =>
    ({ s with inFlightRefresh := clearedFlight }, "ACCOUNT_LOGIN_FAILED")
  | .keychainWriteFailed newTok =>
    ({ masters := s.masters,
       sharedAccess := storeSharedAccessToken s.sharedAccess acct newTok,
       inFlightRefresh := clearedFlight }, "ACCOUNT_VAULT_UNAVAILABLE")

def beginSingleFlightRefresh (s : RotationState) (acct : String) : RotationState × Nat :=
  if s.inFlightRefresh.contains acct then (s, 0)
  else ({ s with inFlightRefresh := s.inFlightRefresh ++ [acct] }, 1)

theorem bad_refresh_token_purges_master_and_access (s : RotationState) (acct : String)
    (out : RefreshOutcome) (herr : out = .badRefreshToken ∨ out = .invalidGrant) :
    let (next, code) := applyRefreshOutcome s acct out
    code = "ACCOUNT_SIGNIN_REQUIRED" ∧
    acct ∉ next.masters ∧
    ∀ e ∈ next.sharedAccess, e.accountKey ≠ acct := by
  rcases herr with rfl | rfl <;>
  · simp [applyRefreshOutcome, List.mem_filter]

theorem network_or_config_error_preserves_master (s : RotationState) (acct : String)
    (out : RefreshOutcome) (herr : out = .networkError ∨ out = .incorrectClientCredentials) :
    (applyRefreshOutcome s acct out).1.masters = s.masters := by
  rcases herr with rfl | rfl <;> simp [applyRefreshOutcome]

theorem single_access_token_per_account (entries : List SharedAccessEntry) (acct tok : String) :
    ((storeSharedAccessToken entries acct tok).filter (fun e => e.accountKey == acct)).length = 1 := by
  unfold storeSharedAccessToken
  rw [List.filter_append]
  have hempty : (entries.filter (fun e => e.accountKey != acct)).filter (fun e => e.accountKey == acct) = [] := by
    rw [List.filter_eq_nil_iff]
    intro e he
    rw [List.mem_filter] at he
    simp_all
  simp [hempty]

theorem single_flight_refresh_at_most_one_request (s : RotationState) (acct : String) :
    let (s1, c1) := beginSingleFlightRefresh s acct
    let (_, c2) := beginSingleFlightRefresh s1 acct
    c1 ≤ 1 ∧ c2 = 0 := by
  unfold beginSingleFlightRefresh
  by_cases h : acct ∈ s.inFlightRefresh
  · simp [h]
  · simp [h]

/-! ## 4. 账户分区缓存退登擦除与崩溃重启保护（R-42、R-85、R-116） -/

inductive PartitionStatus where
  | active
  | pendingErase
  | erased
  deriving DecidableEq, Repr

structure PartitionEntry where
  partitionId : String
  status : PartitionStatus
  deriving DecidableEq, Repr

inductive CacheReadVerdict where
  | allow
  | refused (code : String)
  deriving DecidableEq, Repr

def partitionStatusOf (ps : List PartitionEntry) (pid : String) : PartitionStatus :=
  match ps.find? (fun p => p.partitionId == pid) with
  | some p => p.status
  | none => .erased

def setPartitionStatus (ps : List PartitionEntry) (pid : String) (st : PartitionStatus) : List PartitionEntry :=
  ps.filter (fun p => p.partitionId != pid) ++ [⟨pid, st⟩]

def readPartitionCache (ps : List PartitionEntry) (pid : String) : CacheReadVerdict :=
  match partitionStatusOf ps pid with
  | .active => .allow
  | .pendingErase => .refused "GITHUB_CACHE_ERASING"
  | .erased => .refused "NO_DATA"

def beginPartitionErase (ps : List PartitionEntry) (pid : String) : List PartitionEntry :=
  setPartitionStatus ps pid .pendingErase

def finishPartitionErase (ps : List PartitionEntry) (pid : String) : List PartitionEntry :=
  setPartitionStatus ps pid .erased

/-- 模拟擦除中途崩溃并重启：落盘的 `pendingErase` 标记保持不变。 -/
def restartHostPartitions (ps : List PartitionEntry) : List PartitionEntry := ps

theorem partitionStatusOf_set_same (ps : List PartitionEntry) (pid : String) (st : PartitionStatus) :
    partitionStatusOf (setPartitionStatus ps pid st) pid = st := by
  unfold partitionStatusOf setPartitionStatus
  have hnone : (ps.filter (fun p => p.partitionId != pid)).find? (fun p => p.partitionId == pid) = none := by
    rw [List.find?_eq_none]
    intro x hx
    rw [List.mem_filter] at hx
    simp_all
  rw [List.find?_append, hnone]
  simp

theorem partitionStatusOf_set_other (ps : List PartitionEntry) (pid other : String) (st : PartitionStatus)
    (hne : other ≠ pid) :
    partitionStatusOf (setPartitionStatus ps pid st) other = partitionStatusOf ps other := by
  have htail : ([⟨pid, st⟩] : List PartitionEntry).find? (fun p => p.partitionId == other) = none := by
    simp [Ne.symm hne]
  have hfilt : (ps.filter (fun p => p.partitionId != pid)).find? (fun p => p.partitionId == other) =
               ps.find? (fun p => p.partitionId == other) := by
    induction ps with
    | nil => rfl
    | cons hd tl ih =>
      by_cases h1 : hd.partitionId = pid
      · have h2 : (hd.partitionId == other) = false := by simp [h1, Ne.symm hne]
        have h3 : (hd.partitionId != pid) = false := by simp [h1]
        simp only [List.filter, List.find?, h3, h2]
        exact ih
      · have h3 : (hd.partitionId != pid) = true := by simp [h1]
        simp only [List.filter, List.find?, h3]
        cases (hd.partitionId == other)
        · exact ih
        · rfl
  simp only [partitionStatusOf, setPartitionStatus, List.find?_append, htail, hfilt]
  cases ps.find? (fun p => p.partitionId == other) <;> rfl

theorem pending_erase_blocks_all_reads (ps : List PartitionEntry) (pid : String) :
    readPartitionCache (beginPartitionErase ps pid) pid = .refused "GITHUB_CACHE_ERASING" := by
  unfold readPartitionCache beginPartitionErase
  rw [partitionStatusOf_set_same]

theorem restart_preserves_pending_erase_block (ps : List PartitionEntry) (pid : String) :
    readPartitionCache (restartHostPartitions (beginPartitionErase ps pid)) pid =
      .refused "GITHUB_CACHE_ERASING" := by
  simpa [restartHostPartitions] using pending_erase_blocks_all_reads ps pid

theorem erase_account_preserves_other_account (ps : List PartitionEntry) (pid other : String)
    (hne : other ≠ pid) :
    partitionStatusOf (finishPartitionErase (beginPartitionErase ps pid) pid) other =
      partitionStatusOf ps other := by
  unfold finishPartitionErase beginPartitionErase
  rw [partitionStatusOf_set_other _ _ _ _ hne, partitionStatusOf_set_other _ _ _ _ hne]

/-! ## 5. 清单只读 GraphQL、受控 `If-None-Match` / `304` 与响应头白名单（R-79、R-80、R-114） -/

inductive GraphQlOpKind where
  | singleQuery
  | mutation
  | subscription
  | multiOp
  | parseError
  deriving DecidableEq, Repr

structure ManifestGraphQlQuery where
  id : String
  opKind : GraphQlOpKind
  deriving DecidableEq, Repr

def admitManifestGraphQl (qs : List ManifestGraphQlQuery) : Bool :=
  qs.all fun q => !q.id.isEmpty && q.opKind == .singleQuery

structure RuntimeGraphQlRequest where
  declaredQueries : List ManifestGraphQlQuery
  queryId : String
  hasRawQueryText : Bool
  hasRawPostBody : Bool
  deriving DecidableEq, Repr

def admitRuntimeGraphQl (req : RuntimeGraphQlRequest) : Bool :=
  if req.hasRawQueryText || req.hasRawPostBody then false
  else match req.declaredQueries.find? (fun q => q.id == req.queryId) with
    | none => false
    | some q => !q.id.isEmpty && q.opKind == .singleQuery

theorem manifest_graphql_admits_only_single_query (qs : List ManifestGraphQlQuery) (q : ManifestGraphQlQuery)
    (hadmit : admitManifestGraphQl qs = true) (hmem : q ∈ qs) :
    q.opKind = .singleQuery := by
  unfold admitManifestGraphQl at hadmit
  rw [List.all_eq_true] at hadmit
  have hq := hadmit q hmem
  simp only [Bool.and_eq_true, beq_iff_eq] at hq
  exact hq.2

theorem graphql_runtime_rejects_raw_text_and_undeclared (req : RuntimeGraphQlRequest)
    (hbad : req.hasRawQueryText = true ∨ req.hasRawPostBody = true ∨
            ∀ q ∈ req.declaredQueries, q.id ≠ req.queryId) :
    admitRuntimeGraphQl req = false := by
  unfold admitRuntimeGraphQl
  rcases hbad with h | h | hnone
  · simp [h]
  · simp [h]
  · split
    · rfl
    · have hf : req.declaredQueries.find? (fun q => q.id == req.queryId) = none := by
        rw [List.find?_eq_none]
        intro q hq
        simp [hnone q hq]
      simp [hf]

theorem graphql_never_admits_mutation_or_subscription (req : RuntimeGraphQlRequest)
    (hall : ∀ q ∈ req.declaredQueries, q.id = req.queryId → q.opKind = .mutation ∨ q.opKind = .subscription) :
    admitRuntimeGraphQl req = false := by
  unfold admitRuntimeGraphQl
  split
  · rfl
  · cases hf : req.declaredQueries.find? (fun q => q.id == req.queryId) with
    | none => rfl
    | some q =>
      have hmem := List.mem_of_find?_eq_some hf
      have hid : q.id = req.queryId := by
        have := List.find?_some hf
        simpa using this
      rcases hall q hmem hid with hm | hs
      · simp [hm]
      · simp [hs]

def isEtagChar (c : Char) : Bool :=
  0x21 ≤ c.toNat && c.toNat ≤ 0x7E && c != '"' && c != '\\'

def validQuotedEtagChars (cs : List Char) : Bool :=
  match cs with
  | '"' :: rest =>
    match rest.reverse with
    | '"' :: innerRev => innerRev.all isEtagChar
    | _ => false
  | _ => false

def validEtag (s : String) : Bool :=
  if s.isEmpty || s.length > 256 then false
  else
    match s.toList with
    | 'W' :: '/' :: rest => validQuotedEtagChars rest
    | cs => validQuotedEtagChars cs

def admitIfNoneMatch (method : String) (ifNoneMatch : Option String) : Bool :=
  match ifNoneMatch with
  | none => true
  | some etag => (method == "GET" || method == "HEAD") && validEtag etag

theorem ifNoneMatch_requires_get_or_head (method etag : String)
    (hneGet : method ≠ "GET") (hneHead : method ≠ "HEAD") :
    admitIfNoneMatch method (some etag) = false := by
  simp [admitIfNoneMatch, hneGet, hneHead]

theorem isEtagChar_rejects_control (c : Char) (hctl : c.toNat < 0x21) :
    isEtagChar c = false := by
  unfold isEtagChar
  have : ¬(0x21 ≤ c.toNat) := by omega
  simp [this]

theorem validQuotedEtagChars_rejects_control (cs : List Char) (c : Char)
    (hc : c ∈ cs) (hlt : c.toNat < 0x21) :
    validQuotedEtagChars cs = false := by
  have hnotEtag : isEtagChar c = false := isEtagChar_rejects_control c hlt
  cases cs with
  | nil => cases hc
  | cons first rest =>
    unfold validQuotedEtagChars
    by_cases hq1 : first = '"'
    · subst hq1
      simp only [List.mem_cons] at hc
      rcases hc with rfl | hrest
      · exact absurd hlt (by decide)
      · cases hrev : rest.reverse with
        | nil => simp [hrev]
        | cons last innerRev =>
          by_cases hq2 : last = '"'
          · subst hq2
            have hmem_rev : c ∈ rest.reverse := List.mem_reverse.mpr hrest
            rw [hrev] at hmem_rev
            simp only [List.mem_cons] at hmem_rev
            rcases hmem_rev with rfl | hinner
            · exact absurd hlt (by decide)
            · simp only [hrev]
              rw [List.all_eq_false]
              exact ⟨c, hinner, by simp [hnotEtag]⟩
          · simp [hrev, hq2]
    · simp [hq1]

theorem ifNoneMatch_rejects_crlf_or_control (method etag : String)
    (hbad : ∃ c ∈ etag.toList, c.toNat < 0x21) :
    admitIfNoneMatch method (some etag) = false := by
  unfold admitIfNoneMatch
  simp only [Bool.and_eq_false_iff]
  right
  unfold validEtag
  rcases hbad with ⟨c, hc, hlt⟩
  split
  · rfl
  · cases hlist : etag.toList with
    | nil => rw [hlist] at hc; cases hc
    | cons a ta =>
      cases ta with
      | nil =>
        rw [hlist] at hc
        have hq := validQuotedEtagChars_rejects_control [a] c hc hlt
        cases a <;> simpa [validQuotedEtagChars] using hq
      | cons b tb =>
        rw [hlist] at hc
        by_cases hw : a = 'W' ∧ b = '/'
        · rcases hw with ⟨rfl, rfl⟩
          simp only [List.mem_cons] at hc
          rcases hc with rfl | rfl | htb
          · exact absurd hlt (by decide)
          · exact absurd hlt (by decide)
          · exact validQuotedEtagChars_rejects_control tb c htb hlt
        · have hq := validQuotedEtagChars_rejects_control (a :: b :: tb) c hc hlt
          by_cases ha : a = 'W'
          · subst ha
            have hb : b ≠ '/' := fun hb => hw ⟨rfl, hb⟩
            simpa [hb] using hq
          · simpa [ha] using hq

inductive ConditionalVerdict where
  | deliver (status : Nat)
  | reject (code : String)
  deriving DecidableEq, Repr

def evaluateConditionalResponse (appActive genMatch hadIfNoneMatch : Bool)
    (status bodyBytes : Nat) (mediaType : String)
    (containsAccessToken containsRefreshToken : Bool) : ConditionalVerdict :=
  if !appActive || !genMatch then .reject "NETWORK_CANCELLED"
  else if containsAccessToken || containsRefreshToken then .reject "ACCOUNT_TOKEN_ECHO_REFUSED"
  else if status == 304 then
    if !hadIfNoneMatch || bodyBytes != 0 then .reject "NETWORK_CONTENT_TYPE_REFUSED"
    else .deliver 304
  else if !allowedContentType status bodyBytes mediaType then .reject "NETWORK_CONTENT_TYPE_REFUSED"
  else .deliver status

theorem status_304_without_ifNoneMatch_rejected (appActive genMatch : Bool)
    (bodyBytes : Nat) (mediaType : String) (echoA echoR : Bool) :
    evaluateConditionalResponse appActive genMatch false 304 bodyBytes mediaType echoA echoR ≠ .deliver 304 := by
  unfold evaluateConditionalResponse
  split
  · simp
  · split <;> simp

theorem status_304_with_body_rejected (appActive genMatch hadInm : Bool)
    (bodyBytes : Nat) (hpos : bodyBytes > 0) (mediaType : String) (echoA echoR : Bool) :
    evaluateConditionalResponse appActive genMatch hadInm 304 bodyBytes mediaType echoA echoR ≠ .deliver 304 := by
  unfold evaluateConditionalResponse
  have hne : (bodyBytes != 0) = true := by simp; omega
  split
  · simp
  · split
    · simp
    · simp [hne]

theorem status_304_still_enforces_echo_and_gen_guard (appActive genMatch hadInm : Bool)
    (mediaType : String) (echoA echoR : Bool)
    (hfail : appActive = false ∨ genMatch = false ∨ echoA = true ∨ echoR = true) :
    evaluateConditionalResponse appActive genMatch hadInm 304 0 mediaType echoA echoR ≠ .deliver 304 := by
  unfold evaluateConditionalResponse
  rcases hfail with h | h | h | h
  · simp [h]
  · simp [h]
  · split <;> simp [h]
  · split <;> simp [h]

def allowedGitHubResponseHeaders : List String :=
  allowedResponseHeaders ++
    ["link", "x-ratelimit-limit", "x-ratelimit-remaining", "x-ratelimit-reset",
     "x-ratelimit-used", "x-ratelimit-resource"]

def filterGitHubResponseHeaders (headers : List (String × String)) : List (String × String) :=
  headers.filter fun p => allowedGitHubResponseHeaders.contains p.1

theorem github_response_headers_never_leak_set_cookie (headers : List (String × String))
    (p : String × String) (hmem : p ∈ filterGitHubResponseHeaders headers) :
    p.1 ≠ "set-cookie" ∧ p.1 ≠ "set-cookie2" := by
  unfold filterGitHubResponseHeaders at hmem
  rw [List.mem_filter] at hmem
  have hcont := hmem.2
  constructor
  · intro heq; rw [heq] at hcont; simp [allowedGitHubResponseHeaders, allowedResponseHeaders] at hcont
  · intro heq; rw [heq] at hcont; simp [allowedGitHubResponseHeaders, allowedResponseHeaders] at hcont

/-! ## 6. `github` 扩展指针解析、公私仓密级现查与 Q8 私有仓正文禁落盘（R-87、R-116、工作台 R-77） -/

structure GitHubPointer where
  owner : String
  repo : String
  kind : String
  number : Nat
  deriving DecidableEq, Repr

def parsePositiveNat (s : String) : Option Nat :=
  if s.isEmpty || !(s.toList.all References.isAsciiDigit) then none
  else
    let n := s.toList.foldl (fun acc c => acc * 10 + (c.toNat - '0'.toNat)) 0
    if n == 0 then none else some n

def parseGitHubPointer (raw : String) : Option GitHubPointer :=
  if !raw.startsWith "longe://github/" || hasControlChar raw then none
  else if hasForbiddenUriChar (raw.drop 15) then none
  else
    match (raw.drop 15).splitOn "/" with
    | [owner, repo, kind, numStr] =>
      if (validateIdSegment owner).isSome || (validateIdSegment repo).isSome then none
      else if kind != "pull" && kind != "issues" then none
      else match parsePositiveNat numStr with
        | none => none
        | some n => some ⟨owner, repo, kind, n⟩
    | _ => none

theorem parsePositiveNat_pos (s : String) (n : Nat) (h : parsePositiveNat s = some n) : n > 0 := by
  unfold parsePositiveNat at h
  split at h
  · cases h
  · dsimp only at h
    split at h
    · cases h
    · cases h
      rename_i hnz
      simp only [beq_iff_eq] at hnz
      omega

theorem github_pointer_requires_positive_number (raw : String) (ptr : GitHubPointer)
    (h : parseGitHubPointer raw = some ptr) :
    (ptr.kind = "pull" ∨ ptr.kind = "issues") ∧ ptr.number > 0 := by
  unfold parseGitHubPointer at h
  split at h
  · cases h
  · split at h
    · cases h
    · cases hsp : (raw.drop 15).splitOn "/" with
      | nil => simp [hsp] at h
      | cons owner r1 =>
        cases r1 with
        | nil => simp [hsp] at h
        | cons repo r2 =>
          cases r2 with
          | nil => simp [hsp] at h
          | cons kind r3 =>
            cases r3 with
            | nil => simp [hsp] at h
            | cons numStr r4 =>
              cases r4 with
              | nil =>
                simp only [hsp] at h
                split at h
                · cases h
                · split at h
                  · cases h
                  · cases hp : parsePositiveNat numStr with
                    | none => simp [hp] at h
                    | some n =>
                      simp only [hp] at h
                      cases h
                      rename_i _ hkind
                      have hk : kind = "pull" ∨ kind = "issues" := by
                        by_cases h1 : kind = "pull"
                        · exact Or.inl h1
                        · by_cases h2 : kind = "issues"
                          · exact Or.inr h2
                          · exfalso; simp [h1, h2] at hkind
                      exact ⟨hk, parsePositiveNat_pos numStr n hp⟩
              | cons _ _ => simp [hsp] at h

theorem github_pointer_owner_mismatch_collapses_missing
    (officialFp : String) (provider : ProviderIdentity) (ctx : AccessCtx) (obj : TargetObj)
    (hmismatch : provider.packageId ≠ officialGitHubPackageId ∨
                 provider.publisherFingerprint ≠ officialFp ∨
                 officialFp.isEmpty = true) :
    resolveOwnedRef (some ⟨officialGitHubPackageId, officialFp⟩) provider ctx obj = .missing := by
  unfold resolveOwnedRef ownerMatches
  rcases hmismatch with h | h | h <;> simp [h]

inductive RepoVisibility where
  | pubRepo
  | privRepo
  | internalRepo
  | unknownRepo
  deriving DecidableEq, Repr

def hostSensitivity : RepoVisibility → SensLevel
  | .pubRepo => .l0Public
  | .privRepo => .l2Confidential
  | .internalRepo => .l2Confidential
  | .unknownRepo => .l3Secret

def effectiveSensitivity (vis : RepoVisibility) (pageClaimed : SensLevel) : SensLevel :=
  maxLevel (hostSensitivity vis) pageClaimed

def canEgressGitHubMaterial (vis : RepoVisibility) (pageClaimed modelMaxSens : SensLevel) : Bool :=
  decide ((effectiveSensitivity vis pageClaimed).rank ≤ modelMaxSens.rank)

def canPersistBodyToDisk (vis : RepoVisibility) (isUserDraft : Bool) : Bool :=
  isUserDraft || (vis == .pubRepo)

theorem maxLevel_ge_left (a b : SensLevel) : (maxLevel a b).rank ≥ a.rank := by
  unfold maxLevel
  split
  · exact Nat.le_refl _
  · omega

theorem page_cannot_downgrade_host_sensitivity (vis : RepoVisibility) (pageClaimed : SensLevel) :
    (effectiveSensitivity vis pageClaimed).rank ≥ (hostSensitivity vis).rank :=
  maxLevel_ge_left (hostSensitivity vis) pageClaimed

theorem private_or_internal_at_least_confidential (vis : RepoVisibility) (pageClaimed : SensLevel)
    (hpriv : vis = .privRepo ∨ vis = .internalRepo) :
    (effectiveSensitivity vis pageClaimed).rank ≥ SensLevel.l2Confidential.rank := by
  have h := page_cannot_downgrade_host_sensitivity vis pageClaimed
  rcases hpriv with rfl | rfl <;> exact h

theorem unknown_visibility_always_secret (pageClaimed : SensLevel) :
    effectiveSensitivity .unknownRepo pageClaimed = .l3Secret := by
  cases pageClaimed <;> rfl

theorem private_repo_blocked_on_public_only_model (vis : RepoVisibility) (pageClaimed : SensLevel)
    (hnonpub : vis = .privRepo ∨ vis = .internalRepo ∨ vis = .unknownRepo) :
    canEgressGitHubMaterial vis pageClaimed .l0Public = false := by
  unfold canEgressGitHubMaterial
  have hge : (effectiveSensitivity vis pageClaimed).rank ≥ 2 := by
    have h := page_cannot_downgrade_host_sensitivity vis pageClaimed
    rcases hnonpub with rfl | rfl | rfl
    · exact h
    · exact h
    · exact Nat.le_trans (by decide : 2 ≤ 3) h
  have hnot : ¬((effectiveSensitivity vis pageClaimed).rank ≤ 0) := by omega
  exact decide_eq_false hnot

theorem private_internal_unknown_body_never_persisted (vis : RepoVisibility)
    (hnonpub : vis = .privRepo ∨ vis = .internalRepo ∨ vis = .unknownRepo) :
    canPersistBodyToDisk vis false = false := by
  rcases hnonpub with rfl | rfl | rfl <;> rfl

theorem user_draft_always_persistable (vis : RepoVisibility) :
    canPersistBodyToDisk vis true = true := rfl

/-! ## 7. 宿主 GitHub 动作通道、分级确认与 `unknownOutcome` 恢复（R-115、工作台 R-77） -/

inductive GitHubActionKind where
  | comment
  | reviewComment
  | createIssue
  | setIssueState
  | addLabels
  | removeLabel
  | submitReview
  deriving DecidableEq, Repr

inductive ActionCaller where
  | githubAppPage
  | agentPropose
  | ordinaryRequestBridge
  deriving DecidableEq, Repr

inductive ActionTicketState where
  | pending
  | confirmed
  | consumed
  | invalidated
  | unknownOutcome
  | settled
  | notFoundUncertain
  deriving DecidableEq, Repr

structure ActionTicket where
  state : ActionTicketState
  accountSubject : String
  targetId : String
  action : GitHubActionKind
  digest : Nat
  headSha : Option String
  deriving DecidableEq, Repr

structure ActionRequest where
  caller : ActionCaller
  appActive : Bool
  activeAccountSubject : String
  requestAccountSubject : String
  targetId : String
  action : GitHubActionKind
  isSelfAuthoredIssue : Bool
  isPullRequest : Bool
  digest : Nat
  liveHeadSha : Option String
  ticket : Option ActionTicket
  deriving DecidableEq, Repr

inductive ActionVerdict where
  | allow
  | deny (code : String)
  deriving DecidableEq, Repr

def actionRequiresHostConfirm (caller : ActionCaller) (action : GitHubActionKind)
    (isSelfAuthoredIssue isPullRequest : Bool) : Bool :=
  match caller with
  | .agentPropose => true
  | .ordinaryRequestBridge => true
  | .githubAppPage =>
    match action with
    | .submitReview => true
    | .setIssueState => isPullRequest || !isSelfAuthoredIssue
    | _ => false

def ticketMatchesRequest (t : ActionTicket) (req : ActionRequest) : Bool :=
  t.state == .confirmed &&
  t.accountSubject == req.activeAccountSubject &&
  t.targetId == req.targetId &&
  t.action == req.action &&
  t.digest == req.digest &&
  (req.action != .submitReview || (t.headSha.isSome && t.headSha == req.liveHeadSha))

def admitGitHubAction (req : ActionRequest) : ActionVerdict :=
  match req.caller with
  | .ordinaryRequestBridge => .deny "NETWORK_CONFIRMATION_REQUIRED"
  | _ =>
    if !req.appActive then .deny "NO_APP"
    else if req.activeAccountSubject.isEmpty || req.requestAccountSubject != req.activeAccountSubject then
      .deny "DENIED"
    else if !actionRequiresHostConfirm req.caller req.action req.isSelfAuthoredIssue req.isPullRequest then
      .allow
    else match req.ticket with
      | none => .deny "GITHUB_CONFIRMATION_REQUIRED"
      | some t =>
        if t.state == .unknownOutcome then .deny "GITHUB_WRITE_OUTCOME_UNKNOWN"
        else if ticketMatchesRequest t req then .allow
        else .deny "GITHUB_CONFIRMATION_INVALID"

theorem ordinary_request_cannot_execute_github_action (req : ActionRequest)
    (hord : req.caller = .ordinaryRequestBridge) :
    admitGitHubAction req = .deny "NETWORK_CONFIRMATION_REQUIRED" := by
  simp [admitGitHubAction, hord]

theorem non_active_account_action_denied (req : ActionRequest)
    (hneq : req.requestAccountSubject ≠ req.activeAccountSubject) :
    admitGitHubAction req ≠ .allow := by
  unfold admitGitHubAction
  cases req.caller
  · simp [hneq]
    split <;> simp
  · simp [hneq]
    split <;> simp
  · simp

theorem agent_action_always_requires_confirmation (req : ActionRequest)
    (hagent : req.caller = .agentPropose) (hnone : req.ticket = none) :
    admitGitHubAction req ≠ .allow := by
  unfold admitGitHubAction
  simp only [hagent, actionRequiresHostConfirm, Bool.not_true, Bool.false_eq_true, ↓reduceIte, hnone]
  split
  · simp
  · split <;> simp

theorem submit_review_always_requires_confirmation (req : ActionRequest)
    (hrev : req.action = .submitReview) (hnone : req.ticket = none) :
    admitGitHubAction req ≠ .allow := by
  unfold admitGitHubAction
  cases hc : req.caller <;> simp [hrev, actionRequiresHostConfirm, hnone]
  all_goals
    split
    · simp
    · split <;> simp

theorem close_other_or_pr_requires_confirmation (req : ActionRequest)
    (hact : req.action = .setIssueState)
    (hguard : req.isSelfAuthoredIssue = false ∨ req.isPullRequest = true)
    (hnone : req.ticket = none) :
    admitGitHubAction req ≠ .allow := by
  unfold admitGitHubAction
  cases hc : req.caller
  · rcases hguard with h | h
    · simp only [hact, actionRequiresHostConfirm, h, hnone, Bool.not_false, Bool.or_true, Bool.not_true,
        Bool.false_eq_true, ↓reduceIte]
      split
      · simp
      · split <;> simp
    · simp only [hact, actionRequiresHostConfirm, h, hnone, Bool.true_or, Bool.not_true,
        Bool.false_eq_true, ↓reduceIte]
      split
      · simp
      · split <;> simp
  · simp only [actionRequiresHostConfirm, hnone, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    split
    · simp
    · split <;> simp
  · simp

theorem drifted_or_consumed_ticket_denied (req : ActionRequest) (t : ActionTicket)
    (hneed : actionRequiresHostConfirm req.caller req.action req.isSelfAuthoredIssue req.isPullRequest = true)
    (ht : req.ticket = some t)
    (hbad : t.state ≠ .confirmed ∨ t.digest ≠ req.digest ∨
            t.accountSubject ≠ req.activeAccountSubject ∨
            (req.action = .submitReview ∧ t.headSha ≠ req.liveHeadSha)) :
    admitGitHubAction req ≠ .allow := by
  unfold admitGitHubAction
  cases hc : req.caller
  · simp only [hc] at hneed
    simp only [hneed, Bool.not_true, Bool.false_eq_true, ↓reduceIte, ht]
    split
    · simp
    · split
      · simp
      · split
        · simp
        · have htm : ticketMatchesRequest t req = false := by
            unfold ticketMatchesRequest
            rcases hbad with h | h | h | ⟨hrev, hsha⟩
            · simp [h]
            · simp [h]
            · simp [h]
            · simp [hrev, hsha]
          simp [htm]
  · simp only [hc] at hneed
    simp only [hneed, Bool.not_true, Bool.false_eq_true, ↓reduceIte, ht]
    split
    · simp
    · split
      · simp
      · split
        · simp
        · have htm : ticketMatchesRequest t req = false := by
            unfold ticketMatchesRequest
            rcases hbad with h | h | h | ⟨hrev, hsha⟩
            · simp [h]
            · simp [h]
            · simp [h]
            · simp [hrev, hsha]
          simp [htm]
  · simp

inductive WriteOutcomeEvent where
  | networkDropped
  | autoRetryAttempt
  | reconcileFound
  | reconcileNotFound
  deriving DecidableEq, Repr

structure WriteOutcomeMachine where
  state : ActionTicketState
  autoRetries : Nat
  claimedNotSent : Bool
  deriving DecidableEq, Repr

def stepWriteOutcome (m : WriteOutcomeMachine) (ev : WriteOutcomeEvent) : WriteOutcomeMachine × String :=
  match ev with
  | .networkDropped =>
    ({ m with state := .unknownOutcome }, "GITHUB_WRITE_OUTCOME_UNKNOWN")
  | .autoRetryAttempt =>
    if m.state == .unknownOutcome then (m, "GITHUB_WRITE_OUTCOME_UNKNOWN")
    else (m, "DENIED")
  | .reconcileFound =>
    if m.state == .unknownOutcome then ({ m with state := .settled, claimedNotSent := false }, "OK")
    else (m, "INVALID_COMMAND")
  | .reconcileNotFound =>
    if m.state == .unknownOutcome then ({ m with state := .notFoundUncertain, claimedNotSent := false }, "GITHUB_WRITE_OUTCOME_UNKNOWN")
    else (m, "INVALID_COMMAND")

theorem unknown_outcome_never_auto_retries (m : WriteOutcomeMachine)
    (hunk : m.state = .unknownOutcome) :
    let (next, code) := stepWriteOutcome m .autoRetryAttempt
    code = "GITHUB_WRITE_OUTCOME_UNKNOWN" ∧ next.autoRetries = m.autoRetries := by
  simp [stepWriteOutcome, hunk]

theorem not_found_after_unknown_never_claims_not_sent (m : WriteOutcomeMachine)
    (hunk : m.state = .unknownOutcome) :
    let (next, _) := stepWriteOutcome m .reconcileNotFound
    next.state = .notFoundUncertain ∧ next.claimedNotSent = false := by
  simp [stepWriteOutcome, hunk]

/-! ## 8. 日历 Vibe Coding 双源路由（D-144 Q4、日历 R-8） -/

inductive VibeSource where
  | ghCli
  | githubAppCache
  | unavailable
  deriving DecidableEq, Repr

def selectVibeSource (ghAvailable githubAppAvailable : Bool) : VibeSource :=
  if ghAvailable then .ghCli
  else if githubAppAvailable then .githubAppCache
  else .unavailable

theorem vibe_source_prefers_gh_when_available (appAvail : Bool) :
    selectVibeSource true appAvail = .ghCli := rfl

theorem vibe_source_falls_back_to_app_when_gh_absent :
    selectVibeSource false true = .githubAppCache := rfl

end Formal.GitHubApp
