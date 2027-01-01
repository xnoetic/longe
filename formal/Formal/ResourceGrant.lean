/-
Shiye & app-agnostic external read-only resource grants (M6 #136, D-64, D-68, D-71 §7, D-105;
M15 #336 M15-4 optional search + Unicode code point ranged readItem).

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/ResourceGrant.cs`） | 模型（`Formal.ResourceGrant`） | 规则 / 议题 |
| --- | --- | --- |
| `ResourceGrantPolicy.BindingsMatch` | `bindingsMatch` | R-3 / #62 / #136 绑定完整核对 |
| `ResourceGrantPolicy.AuthorizeRead` | `authorizeRead` | R-3 / #62 / #136 单本只读与一次性消费 |
| `ResourceGrantPolicy.DeliverResult` | `deliverResult` | R-3 / #136 撤权与代次迟到丢弃 |
| `ResourceGrantPolicy.ExposeContainer` | `exposeContainer` | R-7 / #136 未授权容器零泄露 |
| `ResourceGrantPolicy.CheckRange` | `checkRange` | R-6 / #336 Unicode 码点左闭右开范围与代理对边界安全 |
| `ResourceGrantPolicy.MergeChunk` | `mergeChunk` | R-6 / #336 整条内容摘要变更拒拼重头读 |
| `ResourceGrantPolicy.AuthorizeOp` | `authorizeOp` | R-3 / R-5 / R-7 / #336 搜索与分段读鉴权、重确认前失效与不可区分 `(MISSING)` |
| `ResourceGrantPolicy.ExposeTool` | `exposeTool` | R-5 / #336 按提供方声明动态暴露工具与老版本兼容 |
| `ResourceGrantPolicy.DeliverEgress` | `deliverEgress` | R-3 / R-4 / R-8 / #336 撤权迟到丢弃、密级外发与宿主自拼出处指针 |
| `ResourceGrantPolicy.ClampSearchLimit` | `clampSearchLimit` | R-6 / #336 搜索单次命中上限 20 条 |
| `ResourceGrantPolicy.ExposeBundledRead` | `exposeBundledRead` | D-130 / R-67 随附应用默认只读工具暴露与第三方/无痕/模式隔离 |
| `ResourceGrantPolicy.VisibleBundledContainer` | `visibleBundledContainer` | D-130 / R-67 随附容器列表屏蔽与「仅本机」云端过滤 |
| `ResourceGrantPolicy.AuthorizeBundledOp` | `authorizeBundledOp` | D-130 / R-67 随附默认只读调用鉴权、写拒绝与第三方隔离 |
| `ResourceGrantPolicy.DeliverBundledEgress` | `deliverBundledEgress` | D-130 / R-67 随附默认读取在途复核、单容器屏蔽与密级出域门禁 |

方向前提

* `sameSession`、`sameAppIdentity`、`sameAppGeneration`、`sameResourceId`、`sameExecutor`、`wiringUsable`、
  `wiringConfirmed`、`snapshotValid`、`revoked`、`egressAllowed` 与 `hostPointerOnly` 均由可信宿主与单一写入者日志比对后产生，不由应用页面或模型提供。
* `wiringUsable` / `wiringConfirmed` 要求原接线同意序号与接口摘要仍匹配且无待重新确认。失效或过期的回执按 `revoked` 处理。
* 密码学指纹、沙箱隔离、跨进程原子性、工作进程私有目录与旧 `draft.json` 保留、跨身份迁移、真实 UTF-16 扩展区汉字切分及浏览器跨窗口撤权时序由单测、宿主测试与浏览器回归验证。
-/
namespace Formal.ResourceGrant

inductive GrantStatus where
  | pending | approved | consumed | revoked | expired | rejected
  deriving DecidableEq

inductive ReadVerdict where
  | allowConsume
  | denyWrite
  | denyCrossResource
  | denyCrossExecutor
  | denyBinding
  | denyState
  deriving DecidableEq

/-- #62 / #136 R-3. Every binding dimension must match verbatim before a read may consume a receipt. -/
def bindingsMatch
    (sameSession sameAppIdentity sameAppGeneration sameResourceId
     isReadAction sameExecutor wiringUsable snapshotValid : Bool) : Bool :=
  sameSession && sameAppIdentity && sameAppGeneration && sameResourceId &&
    isReadAction && sameExecutor && wiringUsable && snapshotValid

/-- #62 / #136 R-3. Only an approved receipt with every binding valid and read-only action on the
exact resource and executor may consume once. Refusal order distinguishes write, cross-resource,
cross-executor, other stale binding, and non-approved receipt state. -/
def authorizeRead
    (state : GrantStatus) (bindingsOk isReadAction sameResourceId sameExecutor : Bool) : ReadVerdict :=
  if !isReadAction then .denyWrite
  else if !sameResourceId then .denyCrossResource
  else if !sameExecutor then .denyCrossExecutor
  else if !bindingsOk then .denyBinding
  else match state with
    | .approved => .allowConsume
    | _ => .denyState

/-- #136 R-3. Checked again on response delivery so any revocation, wiring change, or generation
change while the provider call was in flight drops the late result instead of delivering it. -/
def deliverResult
    (revoked wiringUsable sameSession sameAppIdentity sameAppGeneration sameResourceId : Bool) : Bool :=
  !revoked && wiringUsable && sameSession && sameAppIdentity && sameAppGeneration && sameResourceId

/-- #136 R-7. Agent-facing listing may expose a container only when granted, exact ID matches,
not revoked, and the provider generation still matches. -/
def exposeContainer (granted sameResourceId revoked sameAppGeneration : Bool) : Bool :=
  granted && sameResourceId && !revoked && sameAppGeneration

theorem bindingsMatch_iff
    (ss ai ag ri ra ex wu sv : Bool) :
    bindingsMatch ss ai ag ri ra ex wu sv = true ↔
      ss = true ∧ ai = true ∧ ag = true ∧ ri = true ∧
      ra = true ∧ ex = true ∧ wu = true ∧ sv = true := by
  cases ss <;> cases ai <;> cases ag <;> cases ri <;>
    cases ra <;> cases ex <;> cases wu <;> cases sv <;>
    simp [bindingsMatch]

theorem write_always_denied
    (s : GrantStatus) (bk ri ex : Bool) :
    authorizeRead s bk false ri ex = .denyWrite := by
  simp [authorizeRead]

theorem cross_resource_always_denied
    (s : GrantStatus) (bk ex : Bool) :
    authorizeRead s bk true false ex = .denyCrossResource := by
  simp [authorizeRead]

theorem cross_executor_always_denied
    (s : GrantStatus) (bk : Bool) :
    authorizeRead s bk true true false = .denyCrossExecutor := by
  simp [authorizeRead]

theorem read_requires_approved
    (s : GrantStatus) (bk ra ri ex : Bool)
    (h : authorizeRead s bk ra ri ex = .allowConsume) :
    s = .approved ∧ bk = true ∧ ra = true ∧ ri = true ∧ ex = true := by
  cases s <;> cases bk <;> cases ra <;> cases ri <;> cases ex <;>
    simp [authorizeRead] at h ⊢

theorem consumed_never_reused
    (bk ra ri ex : Bool) :
    authorizeRead .consumed bk ra ri ex ≠ .allowConsume := by
  cases bk <;> cases ra <;> cases ri <;> cases ex <;> decide

theorem revoked_or_expired_never_reads
    (s : GrantStatus) (hs : s = .revoked ∨ s = .expired) (bk ra ri ex : Bool) :
    authorizeRead s bk ra ri ex ≠ .allowConsume := by
  rcases hs with rfl | rfl <;> cases bk <;> cases ra <;> cases ri <;> cases ex <;> decide

theorem revoked_never_delivers
    (wu ss ai ag ri : Bool) :
    deliverResult true wu ss ai ag ri = false := by
  simp [deliverResult]

theorem expired_or_rewired_never_delivers
    (rv expired sameConsent available ss ai ag ri : Bool)
    (h : expired = true ∨ sameConsent = false) :
    deliverResult (rv || expired) (sameConsent && available) ss ai ag ri = false := by
  rcases h with h | h <;> simp [deliverResult, h]

theorem stale_generation_never_delivers
    (rv wu ss ai ri : Bool) :
    deliverResult rv wu ss ai false ri = false := by
  simp [deliverResult]

theorem deliver_iff
    (rv wu ss ai ag ri : Bool) :
    deliverResult rv wu ss ai ag ri = true ↔
      rv = false ∧ wu = true ∧ ss = true ∧ ai = true ∧ ag = true ∧ ri = true := by
  cases rv <;> cases wu <;> cases ss <;> cases ai <;> cases ag <;> cases ri <;>
    simp [deliverResult]

theorem unauthorized_book_never_listed
    (ri rv ag : Bool) :
    exposeContainer false ri rv ag = false := by
  simp [exposeContainer]

theorem mismatched_book_never_listed
    (gr rv ag : Bool) :
    exposeContainer gr false rv ag = false := by
  simp [exposeContainer]

theorem exposeContainer_iff
    (gr ri rv ag : Bool) :
    exposeContainer gr ri rv ag = true ↔
      gr = true ∧ ri = true ∧ rv = false ∧ ag = true := by
  cases gr <;> cases ri <;> cases rv <;> cases ag <;> simp [exposeContainer]

-- ---- M15 #336 (M15-4): optional search + Unicode code point ranged readItem ----

inductive ReadOp where
  | readContainer
  | readItem
  | search
  | writeAttempt
  deriving DecidableEq

inductive RangeVerdict where
  | valid
  | invalidNegative
  | invalidOrder
  | invalidPastEnd
  | invalidSurrogateSplit
  deriving DecidableEq

inductive ChunkMergeVerdict where
  | allowConcat
  | resetOnDigestChange
  | denyInvalidRange
  deriving DecidableEq

inductive ProbeOutcome where
  | allow
  | missing
  | providerStopped
  | denyWrite
  | denyCapability
  deriving DecidableEq

/-- #336 R-6. Half-open Unicode code point range [start, end) validity: non-negative start,
end >= start, start <= totalLength, and cut positions never split a surrogate pair / CJK extension char. -/
def checkRange
    (startNonNeg endGeStart startWithinTotal boundarySafe : Bool) : RangeVerdict :=
  if !startNonNeg then .invalidNegative
  else if !endGeStart then .invalidOrder
  else if !startWithinTotal then .invalidPastEnd
  else if !boundarySafe then .invalidSurrogateSplit
  else .valid

/-- #336 R-6. Two readItem segments may be concatenated only when the range is valid, the whole-item
content digest has not changed between reads, and the new segment starts contiguously at the prior end.
When the digest changes, callers must discard prior segments and re-read from start=0. -/
def mergeChunk
    (rangeOk contiguous sameWholeDigest : Bool) : ChunkMergeVerdict :=
  if !rangeOk then .denyInvalidRange
  else if !sameWholeDigest then .resetOnDigestChange
  else if !contiguous then .denyInvalidRange
  else .allowConcat

/-- #336 R-3 / R-5 / R-7. Unified access decision for readContainer, ranged readItem, and search:
- Write attempts are always denied.
- Unauthorized container, cross-executor, inactive/revoked/expired grant, or un-reconfirmed wiring
  after schema digest change collapses to indistinguishable `missing` WITHOUT revealing provider run
  state, capability, or remote container existence.
- Only with active grant + confirmed wiring + exact container + executor:
  missing optional capability returns `denyCapability`; stopped provider returns `providerStopped`;
  absent or remotely-invisible container returns `missing` (indistinguishable from unauthorized). -/
def authorizeOp
    (op : ReadOp) (grantActive wiringConfirmed sameContainer sameExecutor
     capSupported providerUp remoteVisible : Bool) : ProbeOutcome :=
  match op with
  | .writeAttempt => .denyWrite
  | _ =>
    if !(grantActive && wiringConfirmed && sameContainer && sameExecutor) then .missing
    else if !capSupported then .denyCapability
    else if !providerUp then .providerStopped
    else if !remoteVisible then .missing
    else .allow

/-- #336 R-5. Workbench exposes an optional tool (`search_resource` / `read_resource_item`) only when
the single-container grant is active, wiring is confirmed (not pending reconfirmation), executor matches,
and the provider's manifest declares that capability. -/
def exposeTool
    (grantActive wiringConfirmed sameExecutor capDeclared : Bool) : Bool :=
  grantActive && wiringConfirmed && sameExecutor && capDeclared

/-- #336 R-3 / R-4 / R-8. Post-await delivery gate for search & ranged readItem:
drops late answers on revoke/un-reconfirmed wiring/session/identity/generation/container drift,
blocks when sensitivity exceeds target model egress ceiling, and requires Longe-assembled citation pointers. -/
def deliverEgress
    (revoked wiringConfirmed sameSession sameAppIdentity sameAppGeneration
     sameResourceId egressAllowed hostPointerOnly : Bool) : Bool :=
  !revoked && wiringConfirmed && sameSession && sameAppIdentity &&
    sameAppGeneration && sameResourceId && egressAllowed && hostPointerOnly

/-- #336 R-6. Search returns at most 20 hits per page. -/
def maxSearchHits : Nat := 20

def clampSearchLimit (requested : Nat) : Nat :=
  min requested maxSearchHits

theorem checkRange_valid_iff
    (sn eg st bs : Bool) :
    checkRange sn eg st bs = .valid ↔
      sn = true ∧ eg = true ∧ st = true ∧ bs = true := by
  cases sn <;> cases eg <;> cases st <;> cases bs <;> simp [checkRange]

theorem surrogate_split_always_rejected
    (sn eg st : Bool) :
    checkRange sn eg st false ≠ .valid := by
  cases sn <;> cases eg <;> cases st <;> decide

theorem negative_or_reversed_range_rejected
    (sn eg st bs : Bool)
    (h : sn = false ∨ eg = false) :
    checkRange sn eg st bs ≠ .valid := by
  rcases h with rfl | rfl <;> cases st <;> cases bs <;>
    first | (cases eg <;> decide) | (cases sn <;> decide)

theorem digest_change_never_concatenates
    (rk ct : Bool) :
    mergeChunk rk ct false ≠ .allowConcat := by
  cases rk <;> cases ct <;> decide

theorem mergeChunk_allow_iff
    (rk ct sd : Bool) :
    mergeChunk rk ct sd = .allowConcat ↔
      rk = true ∧ ct = true ∧ sd = true := by
  cases rk <;> cases ct <;> cases sd <;> simp [mergeChunk]

theorem authorizeOp_write_always_denied
    (ga wc sc se cs pu rv : Bool) :
    authorizeOp .writeAttempt ga wc sc se cs pu rv = .denyWrite := by
  simp [authorizeOp]

theorem unauthorized_indistinguishable_from_absent
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (ga wc sc se cs1 pu1 rv1 cs2 pu2 rv2 : Bool)
    (hunauth : ga = false ∨ sc = false) :
    authorizeOp op ga wc sc se cs1 pu1 rv1 = .missing ∧
    authorizeOp op ga wc sc se cs1 pu1 rv1 = authorizeOp op ga wc sc se cs2 pu2 rv2 := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer =>
    rcases hunauth with rfl | rfl <;> cases wc <;> cases se <;>
      simp [authorizeOp]
  | readItem =>
    rcases hunauth with rfl | rfl <;> cases wc <;> cases se <;>
      simp [authorizeOp]
  | search =>
    rcases hunauth with rfl | rfl <;> cases wc <;> cases se <;>
      simp [authorizeOp]

theorem remote_invisible_indistinguishable_from_unauthorized
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (wc sc se cs pu : Bool) :
    authorizeOp op true true true true true true false = .missing ∧
    authorizeOp op false wc sc se cs pu true = .missing := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer => simp [authorizeOp]
  | readItem => simp [authorizeOp]
  | search => simp [authorizeOp]

theorem unreconfirmed_wiring_blocks_old_grant
    (op : ReadOp) (ga sc se cs pu rv : Bool) :
    authorizeOp op ga false sc se cs pu rv ≠ .allow := by
  cases op <;> cases ga <;> cases sc <;> cases se <;> cases cs <;> cases pu <;> cases rv <;> decide

theorem legacy_provider_without_search_not_allowed
    (ga wc sc se pu rv : Bool) :
    authorizeOp .search ga wc sc se false pu rv ≠ .allow := by
  cases ga <;> cases wc <;> cases sc <;> cases se <;> cases pu <;> cases rv <;> decide

theorem provider_stopped_requires_active_auth
    (op : ReadOp) (ga wc sc se cs pu rv : Bool)
    (h : authorizeOp op ga wc sc se cs pu rv = .providerStopped) :
    op ≠ .writeAttempt ∧ ga = true ∧ wc = true ∧ sc = true ∧ se = true ∧ cs = true ∧ pu = false := by
  cases op <;> cases ga <;> cases wc <;> cases sc <;> cases se <;> cases cs <;> cases pu <;> cases rv <;>
    simp [authorizeOp] at h ⊢

theorem authorizeOp_allow_iff
    (op : ReadOp) (ga wc sc se cs pu rv : Bool) :
    authorizeOp op ga wc sc se cs pu rv = .allow ↔
      op ≠ .writeAttempt ∧ ga = true ∧ wc = true ∧ sc = true ∧ se = true ∧
      cs = true ∧ pu = true ∧ rv = true := by
  cases op <;> cases ga <;> cases wc <;> cases sc <;> cases se <;> cases cs <;> cases pu <;> cases rv <;>
    simp [authorizeOp]

theorem legacy_never_exposes_search
    (ga wc se : Bool) :
    exposeTool ga wc se false = false := by
  simp [exposeTool]

theorem unreconfirmed_never_exposes_tool
    (ga se cd : Bool) :
    exposeTool ga false se cd = false := by
  simp [exposeTool]

theorem exposeTool_iff
    (ga wc se cd : Bool) :
    exposeTool ga wc se cd = true ↔
      ga = true ∧ wc = true ∧ se = true ∧ cd = true := by
  cases ga <;> cases wc <;> cases se <;> cases cd <;> simp [exposeTool]

theorem deliverEgress_revoked_drops
    (wc ss ai ag ri eg hp : Bool) :
    deliverEgress true wc ss ai ag ri eg hp = false := by
  simp [deliverEgress]

theorem deliverEgress_unreconfirmed_drops
    (rv ss ai ag ri eg hp : Bool) :
    deliverEgress rv false ss ai ag ri eg hp = false := by
  simp [deliverEgress]

theorem deliverEgress_over_sensitivity_blocks
    (rv wc ss ai ag ri hp : Bool) :
    deliverEgress rv wc ss ai ag ri false hp = false := by
  simp [deliverEgress]

theorem deliverEgress_rejects_provider_pointer
    (rv wc ss ai ag ri eg : Bool) :
    deliverEgress rv wc ss ai ag ri eg false = false := by
  simp [deliverEgress]

theorem deliverEgress_iff
    (rv wc ss ai ag ri eg hp : Bool) :
    deliverEgress rv wc ss ai ag ri eg hp = true ↔
      rv = false ∧ wc = true ∧ ss = true ∧ ai = true ∧ ag = true ∧
      ri = true ∧ eg = true ∧ hp = true := by
  cases rv <;> cases wc <;> cases ss <;> cases ai <;> cases ag <;> cases ri <;> cases eg <;> cases hp <;>
    simp [deliverEgress]

theorem search_limit_bounded (n : Nat) : clampSearchLimit n ≤ 20 :=
  Nat.min_le_right n maxSearchHits

-- ---- D-130 / Workbench R-67 / Host R-98: bundled-app default read access ----

/-- D-130 / R-67. Generic bundled-app read tools are offered ONLY for bundled providers with
confirmed wiring, owner policy in `default` mode, `longe` executor, non-incognito dialogue,
and tool-capable model. Third-party apps stay strictly on R-54 single-container grants. -/
def exposeBundledRead
    (isBundled wiringConfirmed modeIsDefault isLongeExecutor notIncognito dialogueSupportsTools : Bool) : Bool :=
  isBundled && wiringConfirmed && modeIsDefault && isLongeExecutor && notIncognito && dialogueSupportsTools

/-- D-130 / R-67. Container listing hides owner-blocked containers and hides `secret` (local-only)
containers whenever the target model cannot receive `Secret` egress. -/
def visibleBundledContainer
    (containerBlocked isSecret modelAllowsSecret : Bool) : Bool :=
  !containerBlocked && (!isSecret || modelAllowsSecret)

/-- D-130 / R-67. Pre-call authorization for bundled-app default read/search/ranged-read tools:
write attempts are always denied; non-bundled apps, unconfirmed wiring, non-default mode,
blocked containers, non-`longe` executors, and incognito sessions always collapse to `missing`. -/
def authorizeBundledOp
    (op : ReadOp) (isBundled wiringConfirmed modeIsDefault containerBlocked
     isLongeExecutor notIncognito capSupported providerUp : Bool) : ProbeOutcome :=
  match op with
  | .writeAttempt => .denyWrite
  | _ =>
    if !(isBundled && wiringConfirmed && modeIsDefault && !containerBlocked &&
         isLongeExecutor && notIncognito) then .missing
    else if !capSupported then .denyCapability
    else if !providerUp then .providerStopped
    else .allow

/-- D-130 / R-67. Post-await delivery gate for bundled-app default reads: drops late results if
wiring ended, owner switched app out of `default` mode, owner blocked the container, session/
identity/generation drifted, sensitivity exceeds target model egress ceiling, or pointer is
not assembled by Longe. -/
def deliverBundledEgress
    (wiringConfirmed modeStillDefault containerBlocked sameSession
     sameAppIdentity sameAppGeneration egressAllowed hostPointerOnly : Bool) : Bool :=
  wiringConfirmed && modeStillDefault && !containerBlocked && sameSession &&
    sameAppIdentity && sameAppGeneration && egressAllowed && hostPointerOnly

theorem third_party_never_exposed_bundled
    (wc md ex ni dt : Bool) :
    exposeBundledRead false wc md ex ni dt = false := by
  simp [exposeBundledRead]

theorem incognito_never_exposed_bundled
    (ib wc md ex dt : Bool) :
    exposeBundledRead ib wc md ex false dt = false := by
  simp [exposeBundledRead]

theorem non_default_mode_never_exposed_bundled
    (ib wc ex ni dt : Bool) :
    exposeBundledRead ib wc false ex ni dt = false := by
  simp [exposeBundledRead]

theorem exposeBundledRead_iff
    (ib wc md ex ni dt : Bool) :
    exposeBundledRead ib wc md ex ni dt = true ↔
      ib = true ∧ wc = true ∧ md = true ∧ ex = true ∧ ni = true ∧ dt = true := by
  cases ib <;> cases wc <;> cases md <;> cases ex <;> cases ni <;> cases dt <;>
    simp [exposeBundledRead]

theorem blocked_container_never_visible
    (s ma : Bool) :
    visibleBundledContainer true s ma = false := by
  simp [visibleBundledContainer]

theorem secret_container_hidden_from_cloud
    (cb : Bool) :
    visibleBundledContainer cb true false = false := by
  cases cb <;> simp [visibleBundledContainer]

theorem visibleBundledContainer_iff
    (cb s ma : Bool) :
    visibleBundledContainer cb s ma = true ↔
      cb = false ∧ (s = false ∨ ma = true) := by
  cases cb <;> cases s <;> cases ma <;> simp [visibleBundledContainer]

theorem authorizeBundledOp_write_always_denied
    (ib wc md cb ex ni cs pu : Bool) :
    authorizeBundledOp .writeAttempt ib wc md cb ex ni cs pu = .denyWrite := by
  simp [authorizeBundledOp]

theorem authorizeBundledOp_third_party_always_missing
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (wc md cb ex ni cs pu : Bool) :
    authorizeBundledOp op false wc md cb ex ni cs pu = .missing := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer => simp [authorizeBundledOp]
  | readItem => simp [authorizeBundledOp]
  | search => simp [authorizeBundledOp]

theorem authorizeBundledOp_incognito_always_missing
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (ib wc md cb ex cs pu : Bool) :
    authorizeBundledOp op ib wc md cb ex false cs pu = .missing := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer => simp [authorizeBundledOp]
  | readItem => simp [authorizeBundledOp]
  | search => simp [authorizeBundledOp]

theorem authorizeBundledOp_blocked_container_always_missing
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (ib wc md ex ni cs pu : Bool) :
    authorizeBundledOp op ib wc md true ex ni cs pu = .missing := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer => simp [authorizeBundledOp]
  | readItem => simp [authorizeBundledOp]
  | search => simp [authorizeBundledOp]

theorem authorizeBundledOp_non_default_always_missing
    (op : ReadOp) (hop : op ≠ .writeAttempt)
    (ib wc cb ex ni cs pu : Bool) :
    authorizeBundledOp op ib wc false cb ex ni cs pu = .missing := by
  cases op with
  | writeAttempt => exact absurd rfl hop
  | readContainer => simp [authorizeBundledOp]
  | readItem => simp [authorizeBundledOp]
  | search => simp [authorizeBundledOp]

theorem authorizeBundledOp_allow_iff
    (op : ReadOp) (ib wc md cb ex ni cs pu : Bool) :
    authorizeBundledOp op ib wc md cb ex ni cs pu = .allow ↔
      op ≠ .writeAttempt ∧ ib = true ∧ wc = true ∧ md = true ∧ cb = false ∧
      ex = true ∧ ni = true ∧ cs = true ∧ pu = true := by
  cases op <;> cases ib <;> cases wc <;> cases md <;> cases cb <;>
    cases ex <;> cases ni <;> cases cs <;> cases pu <;>
    simp [authorizeBundledOp]

theorem deliverBundledEgress_blocked_drops
    (wc md ss ai ag eg hp : Bool) :
    deliverBundledEgress wc md true ss ai ag eg hp = false := by
  simp [deliverBundledEgress]

theorem deliverBundledEgress_mode_changed_drops
    (wc cb ss ai ag eg hp : Bool) :
    deliverBundledEgress wc false cb ss ai ag eg hp = false := by
  simp [deliverBundledEgress]

theorem deliverBundledEgress_over_sensitivity_blocks
    (wc md cb ss ai ag hp : Bool) :
    deliverBundledEgress wc md cb ss ai ag false hp = false := by
  simp [deliverBundledEgress]

theorem deliverBundledEgress_rejects_provider_pointer
    (wc md cb ss ai ag eg : Bool) :
    deliverBundledEgress wc md cb ss ai ag eg false = false := by
  simp [deliverBundledEgress]

theorem deliverBundledEgress_iff
    (wc md cb ss ai ag eg hp : Bool) :
    deliverBundledEgress wc md cb ss ai ag eg hp = true ↔
      wc = true ∧ md = true ∧ cb = false ∧ ss = true ∧ ai = true ∧
      ag = true ∧ eg = true ∧ hp = true := by
  cases wc <;> cases md <;> cases cb <;> cases ss <;> cases ai <;>
    cases ag <;> cases eg <;> cases hp <;>
    simp [deliverBundledEgress]

end Formal.ResourceGrant
