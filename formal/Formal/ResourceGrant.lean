/-
Shiye & app-agnostic external read-only resource grants (M6 #136, D-64, D-68, D-71 §7, D-105).

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/ResourceGrant.cs`） | 模型（`Formal.ResourceGrant`） | 规则 / 议题 |
| --- | --- | --- |
| `ResourceGrantPolicy.BindingsMatch` | `bindingsMatch` | R-3 / #62 / #136 绑定完整核对 |
| `ResourceGrantPolicy.AuthorizeRead` | `authorizeRead` | R-3 / #62 / #136 单本只读与一次性消费 |
| `ResourceGrantPolicy.DeliverResult` | `deliverResult` | R-3 / #136 撤权与代次迟到丢弃 |
| `ResourceGrantPolicy.ExposeContainer` | `exposeContainer` | R-7 / #136 未授权容器零泄露 |

方向前提

* `sameSession`、`sameAppIdentity`、`sameAppGeneration`、`sameResourceId`、`sameExecutor`、`wiringUsable`、
  `snapshotValid` 与 `revoked` 均由可信宿主与单一写入者日志比对后产生，不由应用页面或模型提供。
* 密码学指纹、沙箱隔离、跨进程原子性、磁盘 `draft.json` 保留与浏览器跨窗口撤权时序由单测、宿主测试与浏览器回归验证。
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

end Formal.ResourceGrant
