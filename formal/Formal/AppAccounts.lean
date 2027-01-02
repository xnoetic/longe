import Formal.Admission

/-!
Longe Host · M15-3 远端账户槽位：身份解耦、受众隔离与受信登录（R-83～R-86，D-118、D-119，#331）。
先于实现写成，照语义包写。

核心四条待证性质（对应 #331 `要形式化`）：
1. 主刷新令牌与任何受众访问令牌，永远不出现在交给应用页、工作进程、Agent 或日志的任何值里（含响应回显丢弃与未同意状态不可区分）；
2. 主刷新令牌永远不发往任何业务目的地，且只随自身绑定的 `clientId` 发往 `issuer`；发往目的地 `D` 的请求，永远不携带 `audience ≠ D` 的访问令牌；
3. 没有得到同意的应用、超出同意的路径与方法，或未运行/代次不符时，请求永远不带令牌；
4. 单应用撤权、卸载或换钥后该应用不再带令牌且不影响同 `(issuer, clientId)` 其他应用；退出某 `(issuer, clientId)` 账户后其下所有应用不再带令牌，不影响同 `issuer` 下其他 `clientId`；`invalid_target`/`invalid_scope`/断网不退出主凭据，`invalid_grant` 立即退出。

实现到模型的映射表（实现名在 `host/Longe.Core/AppAccountPolicy.cs`）：
  AccountTriple         → AccountTriple
  canSendToken          → AppAccountPolicy.CanSendToken
  statusForApp          → AppAccountPolicy.StatusForApp
  selectInjection       → AppAccountPolicy.SelectInjection
  selectExchange        → AppAccountPolicy.SelectExchange
  deliverCheckedResponse → AppAccountPolicy.DeliverCheckedResponse
  handleExchangeError   → AppAccountPolicy.HandleExchangeError
  step / run            → AppAccountPolicy.Step / Run
-/
namespace Formal.AppAccounts

open Formal.Admission

/-- D-119：主凭据的唯一建键三元组 `(本机用户档案, issuer, clientId)`。 -/
structure AccountTriple where
  profile : String
  issuer : String
  clientId : String
  deriving DecidableEq, Repr

/-- S-81, R-84. One issuer/client group. Empty active means signed out.
Only a recorded account verified in this operation can replace the selection. -/
def selectedAccount (active target : String) (saved : List String) (verified : Bool) : String :=
  if verified && saved.contains target then target else active

theorem failed_selection_keeps_current (current target : String) (saved : List String) :
    selectedAccount current target saved false = current := by
  simp [selectedAccount]

theorem unknown_account_cannot_replace_current (current target : String) (saved : List String)
    (verified : Bool) (missing : saved.contains target = false) :
    selectedAccount current target saved verified = current := by
  unfold selectedAccount
  rw [missing]
  simp

/-- T-91：按三元组存放在系统安全存储里的主凭据（刷新令牌）。 -/
structure MasterCred where
  triple : AccountTriple
  refreshToken : String
  displayName : String
  approvedAudiences : List String
  approvedScopes : List String
  deriving DecidableEq, Repr

/-- T-93：仅存于 Host 进程内存、按应用/槽位/受众/范围隔离缓存的短效访问令牌。 -/
structure ScopedAccessToken where
  triple : AccountTriple
  appId : String
  slotId : String
  audience : String
  scopes : List String
  value : String
  deriving DecidableEq, Repr

/-- 用户在受信界面确认的单应用槽位同意记录（绑定应用身份、发布者公钥指纹与白名单）。 -/
structure AppConsent where
  appId : String
  keyFp : String
  slotId : String
  triple : AccountTriple
  destinationId : String
  audience : String
  scopes : List String
  paths : List String
  methods : List String
  deriving DecidableEq, Repr

/-- 令牌投递接收方分类。 -/
inductive Recipient where
  | appPage
  | appWorker
  | agent
  | logOrExport
  | issuerEndpoint (issuer : String) (clientId : String)
  | businessDestination (origin : String)
  deriving DecidableEq, Repr

/-- 拟外发或拟传递的令牌载荷。 -/
inductive OutboundToken where
  | none
  | refresh (triple : AccountTriple) (value : String)
  | access (tok : ScopedAccessToken)
  deriving DecidableEq, Repr

/-- R-84、R-85：任何路径允许发送令牌的纯守卫。
* 主刷新令牌永远只能发往它所绑定的 `(issuer, clientId)`；
* 受众访问令牌永远只能发往 `origin == tok.audience` 的业务目的地；
* 应用页、工作进程、Agent 与日志/导出包永远不能收到任何令牌。 -/
def canSendToken (r : Recipient) (tok : OutboundToken) : Bool :=
  match tok with
  | .none => true
  | .refresh triple _ =>
    match r with
    | .issuerEndpoint iss cid => iss == triple.issuer && cid == triple.clientId
    | _ => false
  | .access atok =>
    match r with
    | .businessDestination orig => orig == atok.audience
    | _ => false

/-- 账户子系统状态：三元组主凭据、单应用同意账本、内存受众访问令牌缓存。 -/
structure AccountState where
  masters : List MasterCred
  consents : List AppConsent
  accessCache : List ScopedAccessToken
  deriving DecidableEq, Repr

/-- 最小状态暴露结果（R-85）：仅含是否可用、资料显示名（授权含 profile 时）与该应用已批范围。 -/
structure MinStatus where
  available : Bool
  displayName : Option String
  scopes : List String
  deriving DecidableEq, Repr

def hasMaster (s : AccountState) (t : AccountTriple) : Bool :=
  s.masters.any (fun m => m.triple == t)

/-- R-85：向应用页暴露的最小状态。未同意或无有效主凭据时一律返回 `(false, none, [])`，不可区分。 -/
def statusForApp (s : AccountState) (appId keyFp slotId : String) : MinStatus :=
  match s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
  | none => ⟨false, none, []⟩
  | some c =>
    match s.masters.find? (fun m => m.triple == c.triple) with
    | none => ⟨false, none, []⟩
    | some m =>
      let name := if c.scopes.contains "profile" then some m.displayName else none
      ⟨true, name, c.scopes⟩

/-- R-84、R-85：业务代发请求时的盲注入令牌选择。
只有应用运行中、代次相符、路径规范、有匹配同意、目的地与受众一致、路径和方法在同意白名单内、
主凭据在位且存在匹配该 `(triple, appId, slotId, destOrigin, scopes)` 的受众访问令牌时才注入；
永远不返回主刷新令牌。 -/
def selectInjection (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String) : OutboundToken :=
  if !appActive || !genMatch || !validPath 2048 rawPath then .none
  else match s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => .none
    | some c =>
      if c.destinationId != destId || c.audience != destOrigin then .none
      else if !(c.paths.any (fun pref => pathCovers pref rawPath)) then .none
      else if !(c.methods.contains method) then .none
      else if !hasMaster s c.triple then .none
      else match s.accessCache.find? (fun a =>
          a.triple == c.triple && a.appId == appId && a.slotId == slotId &&
          a.audience == destOrigin && a.scopes == c.scopes) with
        | none => .none
        | some atok => .access atok

/-- R-84、D-119：向 `issuer` 换票/刷新/吊销时选择主刷新令牌，强绑 `triple.clientId == requestedClientId`。 -/
def selectExchange (s : AccountState) (triple : AccountTriple) (targetIssuer requestedClientId : String) : OutboundToken :=
  if triple.issuer != targetIssuer || triple.clientId != requestedClientId then .none
  else match s.masters.find? (fun m => m.triple == triple) with
    | none => .none
    | some m => .refresh m.triple m.refreshToken

/-- R-85：防回显响应交付判定。只要正文或响应头检出当前访问令牌或主刷新令牌（含编码变体），整条丢弃。 -/
inductive EchoVerdict where
  | deliver (status : Nat)
  | refused (code : String)
  deriving DecidableEq, Repr

def deliverCheckedResponse (status : Nat) (containsAccessToken containsRefreshToken : Bool) : EchoVerdict :=
  if containsAccessToken || containsRefreshToken then .refused "ACCOUNT_TOKEN_ECHO_REFUSED"
  else .deliver status

/-- R-86：401 后换票错误分流（对齐 `xnoetic/id` 实测错误码）。 -/
inductive ExchangeError where
  | invalidTarget
  | invalidScope
  | invalidGrant
  | networkError
  deriving DecidableEq, Repr

/-- R-86：单应用收回授权：仅删该应用槽位同意与缓存票，不动同三元组其他应用和主凭据。 -/
def revokeApp (s : AccountState) (appId slotId : String) : AccountState :=
  { s with
    consents := s.consents.filter (fun c => !(c.appId == appId && c.slotId == slotId)),
    accessCache := s.accessCache.filter (fun a => !(a.appId == appId && a.slotId == slotId)) }

/-- R-86：应用卸载：删该应用全部同意与缓存票；若某三元组不再被任何剩余应用声明，同步删除主凭据。 -/
def uninstallApp (s : AccountState) (appId : String) (remainingTriples : List AccountTriple) : AccountState :=
  { masters := s.masters.filter (fun m => remainingTriples.contains m.triple),
    consents := s.consents.filter (fun c => c.appId != appId),
    accessCache := s.accessCache.filter (fun a => a.appId != appId) }

/-- R-86：应用发布者换钥：吊销该应用旧指纹同意与缓存票，不影响同三元组其他应用。 -/
def rotateAppKey (s : AccountState) (appId : String) : AccountState :=
  { s with
    consents := s.consents.filter (fun c => c.appId != appId),
    accessCache := s.accessCache.filter (fun a => a.appId != appId) }

/-- R-86、D-119：退出某个 `(profile, issuer, clientId)` 账户：清该三元组主凭据与全部派生访问令牌，
不影响同 `issuer` 下其他 `clientId`。 -/
def signOutTriple (s : AccountState) (triple : AccountTriple) : AccountState :=
  { s with
    masters := s.masters.filter (fun m => m.triple != triple),
    accessCache := s.accessCache.filter (fun a => a.triple != triple) }

/-- R-86：按 `issuer` 换票返回码决定是否退出三元组。 -/
def handleExchangeError (s : AccountState) (triple : AccountTriple) (err : ExchangeError) : AccountState × String :=
  match err with
  | .invalidTarget => (s, "ACCOUNT_CONSENT_REQUIRED")
  | .invalidScope => (s, "ACCOUNT_CONSENT_REQUIRED")
  | .networkError => (s, "NETWORK_UNREACHABLE")
  | .invalidGrant => (signOutTriple s triple, "ACCOUNT_SIGNIN_REQUIRED")

/-! ## 状态机步骤（供向量回放对拍） -/

inductive AccountEvent where
  | signIn (master : MasterCred)
  | grantConsent (consent : AppConsent)
  | cacheAccess (tok : ScopedAccessToken)
  | revokeApp (appId slotId : String)
  | uninstallApp (appId : String) (remainingTriples : List AccountTriple)
  | rotateAppKey (appId : String)
  | signOutTriple (triple : AccountTriple)
  | exchangeFailed (triple : AccountTriple) (err : ExchangeError)
  deriving DecidableEq, Repr

def step (s : AccountState) (ev : AccountEvent) : AccountState × String :=
  match ev with
  | .signIn m =>
    let rest := s.masters.filter (fun x => x.triple != m.triple)
    ({ s with masters := rest ++ [m] }, "signedIn")
  | .grantConsent c =>
    let rest := s.consents.filter (fun x => !(x.appId == c.appId && x.slotId == c.slotId))
    ({ s with consents := rest ++ [c] }, "consented")
  | .cacheAccess tok =>
    let rest := s.accessCache.filter (fun a =>
      !(a.triple == tok.triple && a.appId == tok.appId && a.slotId == tok.slotId && a.audience == tok.audience))
    ({ s with accessCache := rest ++ [tok] }, "cached")
  | .revokeApp appId slotId => (revokeApp s appId slotId, "revokedApp")
  | .uninstallApp appId rem => (uninstallApp s appId rem, "uninstalledApp")
  | .rotateAppKey appId => (rotateAppKey s appId, "rotatedKey")
  | .signOutTriple t => (signOutTriple s t, "signedOut")
  | .exchangeFailed t err => handleExchangeError s t err

def run (s : AccountState) (evs : List AccountEvent) : AccountState × List String :=
  evs.foldl (fun (acc, outs) ev =>
    let (next, out) := step acc ev
    (next, outs ++ [out])) (s, [])

/-! ## 核心四条性质证明 -/

-- 性质 1a：主刷新令牌与任何受众访问令牌，永远不允许交给应用页、工作进程、Agent 或日志/导出包。
theorem tokens_never_sent_to_untrusted (r : Recipient) (tok : OutboundToken)
    (huntrusted : r = .appPage ∨ r = .appWorker ∨ r = .agent ∨ r = .logOrExport)
    (hsome : tok ≠ .none) :
    canSendToken r tok = false := by
  cases tok with
  | none => exact absurd rfl hsome
  | refresh _ _ => rcases huntrusted with h | h | h | h <;> simp [canSendToken, h]
  | access _ => rcases huntrusted with h | h | h | h <;> simp [canSendToken, h]

-- 性质 1b：远端响应回显访问令牌或主刷新令牌时，永远拒绝交付并返回 `ACCOUNT_TOKEN_ECHO_REFUSED`。
theorem echo_guard_rejects_leaked_token (status : Nat) (hasAccess hasRefresh : Bool)
    (hleaked : hasAccess = true ∨ hasRefresh = true) :
    deliverCheckedResponse status hasAccess hasRefresh = .refused "ACCOUNT_TOKEN_ECHO_REFUSED" := by
  rcases hleaked with h | h <;> simp [deliverCheckedResponse, h]

-- 性质 1c（最小状态暴露）：未获同意的应用查询槽位状态时，无论主凭据是否已登录，返回值恒为 `(false, none, [])`（不可区分）。
theorem unconsented_cannot_distinguish_login (s1 s2 : AccountState) (appId keyFp slotId : String)
    (h1 : ∀ c ∈ s1.consents, !(c.appId == appId && c.keyFp == keyFp && c.slotId == slotId))
    (h2 : ∀ c ∈ s2.consents, !(c.appId == appId && c.keyFp == keyFp && c.slotId == slotId)) :
    statusForApp s1 appId keyFp slotId = statusForApp s2 appId keyFp slotId ∧
    statusForApp s1 appId keyFp slotId = ⟨false, none, []⟩ := by
  have hf1 : s1.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) = none := by
    rw [List.find?_eq_none]
    intro c hc htrue
    have := h1 c hc
    simp [htrue] at this
  have hf2 : s2.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) = none := by
    rw [List.find?_eq_none]
    intro c hc htrue
    have := h2 c hc
    simp [htrue] at this
  simp [statusForApp, hf1, hf2]

-- 性质 2a：主刷新令牌永远不发往任何业务目的地。
theorem refresh_never_sent_to_business (origin : String) (triple : AccountTriple) (val : String) :
    canSendToken (.businessDestination origin) (.refresh triple val) = false := rfl

-- 性质 2b：主刷新令牌只随自身绑定的 `clientId` 发往 `issuer`。
theorem refresh_only_sent_to_bound_issuer_and_client (r : Recipient) (triple : AccountTriple) (val : String) :
    canSendToken r (.refresh triple val) = true ↔ r = .issuerEndpoint triple.issuer triple.clientId := by
  cases r <;> simp [canSendToken]

-- 性质 2c：换票请求绝不携带错误 `clientId` 或发往错误 `issuer`。
theorem exchange_wrong_client_or_issuer_returns_none (s : AccountState) (triple : AccountTriple)
    (targetIssuer requestedClientId : String)
    (hmismatch : triple.issuer ≠ targetIssuer ∨ triple.clientId ≠ requestedClientId) :
    selectExchange s triple targetIssuer requestedClientId = .none := by
  unfold selectExchange
  rcases hmismatch with h | h <;> simp [h]

-- 性质 2d：发往业务目的地 `D` 的请求永远不携带 `audience ≠ D` 的访问令牌。
theorem access_wrong_audience_never_sent (destOrigin : String) (atok : ScopedAccessToken)
    (hne : atok.audience ≠ destOrigin) :
    canSendToken (.businessDestination destOrigin) (.access atok) = false := by
  simp [canSendToken, Ne.symm hne]

-- 性质 2e：盲注入选择永远不发出主刷新令牌，且任何发出的受众访问令牌必满足 `audience == destOrigin`。
theorem injection_never_emits_refresh (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String) (t : AccountTriple) (v : String) :
    selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method ≠ .refresh t v := by
  unfold selectInjection
  split
  · simp
  · cases s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => simp
    | some c =>
      simp only
      split
      · simp
      · split
        · simp
        · split
          · simp
          · split
            · simp
            · cases s.accessCache.find? (fun a =>
                a.triple == c.triple && a.appId == appId && a.slotId == slotId &&
                a.audience == destOrigin && a.scopes == c.scopes) <;> simp

theorem injection_audience_matches_destination (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String) (atok : ScopedAccessToken)
    (h : selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .access atok) :
    atok.audience = destOrigin ∧ canSendToken (.businessDestination destOrigin) (.access atok) = true := by
  unfold selectInjection at h
  split at h
  · simp at h
  · cases hc : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => simp [hc] at h
    | some c =>
      simp only [hc] at h
      split at h
      · simp at h
      · split at h
        · simp at h
        · split at h
          · simp at h
          · split at h
            · simp at h
            · cases ha : s.accessCache.find? (fun a =>
                a.triple == c.triple && a.appId == appId && a.slotId == slotId &&
                a.audience == destOrigin && a.scopes == c.scopes) with
              | none => simp [ha] at h
              | some a =>
                simp only [ha, OutboundToken.access.injEq] at h
                subst h
                have hprop := List.find?_some ha
                simp only [Bool.and_eq_true, beq_iff_eq] at hprop
                exact ⟨hprop.1.2, by simp [canSendToken, hprop.1.2]⟩

-- 性质 3a：没有得到同意的应用，请求永远不带令牌。
theorem no_consent_never_injects (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String)
    (hnone : ∀ c ∈ s.consents, !(c.appId == appId && c.keyFp == keyFp && c.slotId == slotId)) :
    selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .none := by
  have hf : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) = none := by
    rw [List.find?_eq_none]
    intro c hc htrue
    have := hnone c hc
    simp [htrue] at this
  unfold selectInjection
  split
  · rfl
  · simp [hf]

-- 性质 3b：路径非法或不在同意路径白名单内，请求永远不带令牌。
theorem outside_path_never_injects (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String)
    (hbad : validPath 2048 rawPath = false ∨
      ∀ c ∈ s.consents, c.appId = appId → c.keyFp = keyFp → c.slotId = slotId →
        ∀ pref ∈ c.paths, pathCovers pref rawPath = false) :
    selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .none := by
  unfold selectInjection
  rcases hbad with hinv | hout
  · simp [hinv]
  · split
    · rfl
    · cases hc : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
      | none => rfl
      | some c =>
        have hmem := List.mem_of_find?_eq_some hc
        have hp := List.find?_some hc
        simp only [Bool.and_eq_true, beq_iff_eq] at hp
        have hany : c.paths.any (fun pref => pathCovers pref rawPath) = false := by
          rw [List.any_eq_false]
          intro pref hpref
          simp [hout c hmem hp.1.1 hp.1.2 hp.2 pref hpref]
        simp only [hany, Bool.not_false, ↓reduceIte]
        split <;> rfl

-- 性质 3c：方法不在同意方法白名单内，请求永远不带令牌。
theorem outside_method_never_injects (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String)
    (hbad : ∀ c ∈ s.consents, c.appId = appId → c.keyFp = keyFp → c.slotId = slotId → method ∉ c.methods) :
    selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .none := by
  unfold selectInjection
  split
  · rfl
  · cases hc : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => rfl
    | some c =>
      simp only
      have hmem := List.mem_of_find?_eq_some hc
      have hp := List.find?_some hc
      simp only [Bool.and_eq_true, beq_iff_eq] at hp
      have hm : c.methods.contains method = false := by
        simpa [List.contains_eq_mem] using hbad c hmem hp.1.1 hp.1.2 hp.2
      split
      · rfl
      · split
        · rfl
        · rw [hm]; rfl

-- 性质 3d：应用未运行或代次不符时，请求永远不带令牌。
theorem inactive_or_stale_gen_never_injects (s : AccountState) (appId keyFp : String) (appActive genMatch : Bool)
    (slotId destId destOrigin rawPath method : String)
    (hdown : appActive = false ∨ genMatch = false) :
    selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .none := by
  rcases hdown with h | h <;> simp [selectInjection, h]

theorem find?_filter_same_other {α : Type} (xs : List α) (p q : α → Bool)
    (himp : ∀ x ∈ xs, p x = true → q x = true) :
    (xs.filter q).find? p = xs.find? p := by
  induction xs with
  | nil => rfl
  | cons x rest ih =>
    have ih' := ih (fun y hy hp => himp y (List.mem_cons_of_mem x hy) hp)
    cases hqx : q x with
    | true =>
      rw [List.filter_cons_of_pos hqx, List.find?_cons, List.find?_cons]
      cases p x <;> simp [ih']
    | false =>
      have hpx : p x = false := by
        cases h : p x
        · rfl
        · have := himp x List.mem_cons_self h
          simp [hqx] at this
      rw [List.filter_cons_of_neg (by simp [hqx]), List.find?_cons, hpx]
      exact ih'

theorem any_filter_same_other {α : Type} (xs : List α) (p q : α → Bool)
    (himp : ∀ x ∈ xs, p x = true → q x = true) :
    (xs.filter q).any p = xs.any p := by
  induction xs with
  | nil => rfl
  | cons x rest ih =>
    have ih' := ih (fun y hy hp => himp y (List.mem_cons_of_mem x hy) hp)
    cases hqx : q x with
    | true =>
      rw [List.filter_cons_of_pos hqx, List.any_cons, List.any_cons, ih']
    | false =>
      have hpx : p x = false := by
        cases h : p x
        · rfl
        · have := himp x List.mem_cons_self h
          simp [hqx] at this
      rw [List.filter_cons_of_neg (by simp [hqx]), List.any_cons, hpx, Bool.false_or]
      exact ih'

-- 性质 4a：单应用撤权后该应用不再带令牌，且不影响同 `(issuer, clientId)` 的其他应用。
theorem revoke_app_blocks_target_preserves_sibling (s : AccountState)
    (app1 slot1 app2 keyFp1 keyFp2 slot2 destId1 destId2 destOrigin1 destOrigin2 rawPath1 rawPath2 method1 method2 : String)
    (appActive1 genMatch1 appActive2 genMatch2 : Bool)
    (hne : app2 ≠ app1) :
    selectInjection (revokeApp s app1 slot1) app1 keyFp1 appActive1 genMatch1 slot1 destId1 destOrigin1 rawPath1 method1 = .none ∧
    selectInjection (revokeApp s app1 slot1) app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 =
      selectInjection s app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 := by
  constructor
  · apply no_consent_never_injects
    intro c hc
    simp only [revokeApp, List.mem_filter, Bool.not_eq_true', Bool.and_eq_false_iff, beq_eq_false_iff_ne] at hc ⊢
    rcases hc.2 with h | h
    · left; left; exact h
    · right; exact h
  · unfold selectInjection revokeApp
    simp only
    have hcEq : (s.consents.filter (fun c => !(c.appId == app1 && c.slotId == slot1))).find?
        (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) =
      s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) := by
      apply find?_filter_same_other
      intro c _ hp
      simp only [Bool.and_eq_true, beq_iff_eq] at hp
      simp [hp.1.1, hne]
    rw [hcEq]
    split
    · rfl
    · cases s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) with
      | none => rfl
      | some c =>
        have haEq : (s.accessCache.filter (fun a => !(a.appId == app1 && a.slotId == slot1))).find?
            (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
              a.audience == destOrigin2 && a.scopes == c.scopes) =
          s.accessCache.find? (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
              a.audience == destOrigin2 && a.scopes == c.scopes) := by
          apply find?_filter_same_other
          intro a _ hp
          simp only [Bool.and_eq_true, beq_iff_eq] at hp
          simp [hp.1.1.1.2, hne]
        dsimp only
        rw [haEq]
        rfl

-- 性质 4b：单应用卸载后该应用不再带令牌；同三元组仍有其他应用声明时不影响其他应用；无人再用时清理主凭据。
theorem uninstall_app_blocks_target_and_cleans_last_master (s : AccountState)
    (app1 keyFp1 slot1 destId1 destOrigin1 rawPath1 method1 : String) (appActive1 genMatch1 : Bool)
    (remaining : List AccountTriple) (orphanTriple : AccountTriple)
    (horphan : orphanTriple ∉ remaining) :
    selectInjection (uninstallApp s app1 remaining) app1 keyFp1 appActive1 genMatch1 slot1 destId1 destOrigin1 rawPath1 method1 = .none ∧
    hasMaster (uninstallApp s app1 remaining) orphanTriple = false := by
  constructor
  · apply no_consent_never_injects
    intro c hc
    simp only [uninstallApp, List.mem_filter, bne_iff_ne] at hc
    simp [hc.2]
  · simp only [hasMaster, uninstallApp, List.any_eq_false, List.mem_filter, beq_iff_eq, List.contains_eq_mem, decide_eq_true_eq]
    intro m hm heq
    exact horphan (heq ▸ hm.2)

theorem uninstall_app_preserves_sibling (s : AccountState)
    (app1 app2 keyFp2 slot2 destId2 destOrigin2 rawPath2 method2 : String)
    (appActive2 genMatch2 : Bool) (remaining : List AccountTriple)
    (hne : app2 ≠ app1)
    (hkept : ∀ c ∈ s.consents, c.appId = app2 → c.triple ∈ remaining) :
    selectInjection (uninstallApp s app1 remaining) app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 =
      selectInjection s app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 := by
  unfold selectInjection uninstallApp
  simp only
  have hcEq : (s.consents.filter (fun c => c.appId != app1)).find?
      (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) =
    s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) := by
    apply find?_filter_same_other
    intro c _ hp
    simp only [Bool.and_eq_true, beq_iff_eq] at hp
    simp [hp.1.1, hne]
  rw [hcEq]
  split
  · rfl
  · cases hc : s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) with
    | none => rfl
    | some c =>
      have hmem := List.mem_of_find?_eq_some hc
      have hcp := List.find?_some hc
      simp only [Bool.and_eq_true, beq_iff_eq] at hcp
      have htri : c.triple ∈ remaining := hkept c hmem hcp.1.1
      have hmEq : hasMaster { masters := s.masters.filter (fun m => remaining.contains m.triple),
                              consents := s.consents.filter (fun c => c.appId != app1),
                              accessCache := s.accessCache.filter (fun a => a.appId != app1) } c.triple =
                  hasMaster s c.triple := by
        unfold hasMaster
        apply any_filter_same_other
        intro m _ heq
        simp only [beq_iff_eq] at heq
        simpa [heq, List.contains_eq_mem] using htri
      have haEq : (s.accessCache.filter (fun a => a.appId != app1)).find?
          (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
            a.audience == destOrigin2 && a.scopes == c.scopes) =
        s.accessCache.find? (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
            a.audience == destOrigin2 && a.scopes == c.scopes) := by
        apply find?_filter_same_other
        intro a _ hp
        simp only [Bool.and_eq_true, beq_iff_eq] at hp
        simp [hp.1.1.1.2, hne]
      dsimp only
      rw [hmEq, haEq]

-- 性质 4c：发布者换钥后，该应用（含新指纹或旧指纹）不再带令牌，不影响同 `(issuer, clientId)` 的其他应用。
theorem key_rotate_blocks_target_preserves_sibling (s : AccountState)
    (app1 keyFp1 slot1 app2 keyFp2 slot2 destId1 destId2 destOrigin1 destOrigin2 rawPath1 rawPath2 method1 method2 : String)
    (appActive1 genMatch1 appActive2 genMatch2 : Bool)
    (hne : app2 ≠ app1) :
    selectInjection (rotateAppKey s app1) app1 keyFp1 appActive1 genMatch1 slot1 destId1 destOrigin1 rawPath1 method1 = .none ∧
    selectInjection (rotateAppKey s app1) app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 =
      selectInjection s app2 keyFp2 appActive2 genMatch2 slot2 destId2 destOrigin2 rawPath2 method2 := by
  constructor
  · apply no_consent_never_injects
    intro c hc
    simp only [rotateAppKey, List.mem_filter, bne_iff_ne] at hc
    simp [hc.2]
  · unfold selectInjection rotateAppKey
    simp only
    have hcEq : (s.consents.filter (fun c => c.appId != app1)).find?
        (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) =
      s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) := by
      apply find?_filter_same_other
      intro c _ hp
      simp only [Bool.and_eq_true, beq_iff_eq] at hp
      simp [hp.1.1, hne]
    rw [hcEq]
    split
    · rfl
    · cases s.consents.find? (fun c => c.appId == app2 && c.keyFp == keyFp2 && c.slotId == slot2) with
      | none => rfl
      | some c =>
        have haEq : (s.accessCache.filter (fun a => a.appId != app1)).find?
            (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
              a.audience == destOrigin2 && a.scopes == c.scopes) =
          s.accessCache.find? (fun a => a.triple == c.triple && a.appId == app2 && a.slotId == slot2 &&
              a.audience == destOrigin2 && a.scopes == c.scopes) := by
          apply find?_filter_same_other
          intro a _ hp
          simp only [Bool.and_eq_true, beq_iff_eq] at hp
          simp [hp.1.1.1.2, hne]
        dsimp only
        rw [haEq]
        rfl

-- 性质 4d（D-119）：退出某 `(profile, issuer, clientId)` 后，其下所有应用不再带令牌，
-- 且不影响同 `issuer` 下其他 `clientId` 的应用。
theorem signout_triple_blocks_all_its_apps (s : AccountState) (triple : AccountTriple)
    (appId keyFp slotId destId destOrigin rawPath method : String) (appActive genMatch : Bool)
    (hbound : ∀ c ∈ s.consents, c.appId = appId → c.keyFp = keyFp → c.slotId = slotId → c.triple = triple) :
    selectInjection (signOutTriple s triple) appId keyFp appActive genMatch slotId destId destOrigin rawPath method = .none := by
  unfold selectInjection signOutTriple
  split
  · rfl
  · cases hc : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => rfl
    | some c =>
      simp only
      have hmem := List.mem_of_find?_eq_some hc
      have hp := List.find?_some hc
      simp only [Bool.and_eq_true, beq_iff_eq] at hp
      have htri : c.triple = triple := hbound c hmem hp.1.1 hp.1.2 hp.2
      have hnom : hasMaster { s with
          masters := s.masters.filter (fun m => m.triple != triple),
          accessCache := s.accessCache.filter (fun a => a.triple != triple) } c.triple = false := by
        simp [hasMaster, htri]
      split
      · rfl
      · split
        · rfl
        · split
          · rfl
          · rw [hnom]; rfl

theorem signout_triple_preserves_other_client (s : AccountState)
    (profile issuer cid1 cid2 appId keyFp slotId destId destOrigin rawPath method : String)
    (appActive genMatch : Bool)
    (hne : cid2 ≠ cid1)
    (hother : ∀ c ∈ s.consents, c.appId = appId → c.keyFp = keyFp → c.slotId = slotId →
      c.triple = ⟨profile, issuer, cid2⟩) :
    selectInjection (signOutTriple s ⟨profile, issuer, cid1⟩) appId keyFp appActive genMatch slotId destId destOrigin rawPath method =
      selectInjection s appId keyFp appActive genMatch slotId destId destOrigin rawPath method := by
  have htne : AccountTriple.mk profile issuer cid2 ≠ AccountTriple.mk profile issuer cid1 := by
    intro h; cases h; exact hne rfl
  unfold selectInjection signOutTriple
  simp only
  split
  · rfl
  · cases hc : s.consents.find? (fun c => c.appId == appId && c.keyFp == keyFp && c.slotId == slotId) with
    | none => rfl
    | some c =>
      have hmem := List.mem_of_find?_eq_some hc
      have hp := List.find?_some hc
      simp only [Bool.and_eq_true, beq_iff_eq] at hp
      have htri : c.triple = ⟨profile, issuer, cid2⟩ := hother c hmem hp.1.1 hp.1.2 hp.2
      have hmEq : hasMaster { s with
          masters := s.masters.filter (fun m => m.triple != ⟨profile, issuer, cid1⟩),
          accessCache := s.accessCache.filter (fun a => a.triple != ⟨profile, issuer, cid1⟩) } c.triple =
        hasMaster s c.triple := by
        unfold hasMaster
        apply any_filter_same_other
        intro m _ heq
        simp only [beq_iff_eq] at heq
        simp [heq, htri, htne]
      have haEq : (s.accessCache.filter (fun a => a.triple != ⟨profile, issuer, cid1⟩)).find?
          (fun a => a.triple == c.triple && a.appId == appId && a.slotId == slotId &&
            a.audience == destOrigin && a.scopes == c.scopes) =
        s.accessCache.find? (fun a => a.triple == c.triple && a.appId == appId && a.slotId == slotId &&
            a.audience == destOrigin && a.scopes == c.scopes) := by
        apply find?_filter_same_other
        intro a _ hap
        simp only [Bool.and_eq_true, beq_iff_eq] at hap
        simp [hap.1.1.1.1, htri, htne]
      dsimp only
      rw [hmEq, haEq]

-- 性质 4e（R-86）：`invalid_grant` 立即退出该三元组并返回 `ACCOUNT_SIGNIN_REQUIRED`；
-- `invalid_target`、`invalid_scope` 与纯断网均保留主凭据不退出。
theorem invalid_grant_signs_out_triple (s : AccountState) (triple : AccountTriple) :
    let (s', code) := handleExchangeError s triple .invalidGrant
    code = "ACCOUNT_SIGNIN_REQUIRED" ∧ hasMaster s' triple = false := by
  simp [handleExchangeError, signOutTriple, hasMaster]

theorem invalid_target_and_scope_keep_master (s : AccountState) (triple : AccountTriple) (err : ExchangeError)
    (hinc : err = .invalidTarget ∨ err = .invalidScope) :
    handleExchangeError s triple err = (s, "ACCOUNT_CONSENT_REQUIRED") := by
  rcases hinc with rfl | rfl <;> rfl

theorem network_error_keeps_master (s : AccountState) (triple : AccountTriple) :
    handleExchangeError s triple .networkError = (s, "NETWORK_UNREACHABLE") := rfl

end Formal.AppAccounts
