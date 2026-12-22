/-
Worker R-1 · R-10 · D-88 · D-90 (Q2). Multi-account isolation, controlled cross-client read-only
session access, strict per-client personal memory isolation, and admin-plane privacy/tenant boundaries.

实现到模型的映射表

| 实现（规划中 `Longe.Worker` 隔离与权限决策模块，依据 `semantics/worker/03-rules.md`） | 模型 |
| --- | --- |
| R-1 数据面会话读操作分类 | `isSessionReadOp` |
| R-1 / D-90 Q2 数据面主客体访问裁决（`WorkerIsolationDecisions.CheckDataAccess`） | `checkDataAccess` |
| R-1 / R-10 管理面租户边界与零内容窥视裁决（`WorkerIsolationDecisions.CheckAdminAccess`） | `checkAdminAccess` |

方向前提

* 模型假定认证层已校验签名并解析出不可伪造、非空的数据面主体 `(TenantId, ClientAppId, AccountId, AuthGeneration)` 与管理面 `(AdminKind, ActorTenantId)`；请求体中客户端自报字段绝不进入本裁决。
* 数据面拒绝时统一按「不存在」返回而不暴露跨租户/跨账户/跨客户端对象的存在性，由服务路由与集成测试（A-1、A-3、A-14）覆盖。
* 跨客户端只读放行（`allowReadOnlyCrossClient`）时响应标明 `originClientAppId` 与只读标记，且绝不自动注入当前客户端的新回合上下文，由集成测试（A-3、A-5）覆盖。
* 操作来源白名单（数据面不暴露提供方/密钥/本机目录授权）通过独立 `DataOp` 与 `AdminOp` 封闭枚举建模；HTTP 路由映射由集成测试（A-1）覆盖。
-/
namespace Formal.WorkerIsolation

/-- Worker R-1 §1. Unforgeable authenticated data-plane principal. -/
structure Principal where
  tenantId : String
  clientAppId : String
  accountId : String
  authGen : Nat
  deriving DecidableEq

/-- Worker R-1 §3–§4. Target session or memory resource ownership tuple. -/
structure TargetResource where
  tenantId : String
  originClientAppId : String
  accountId : String
  deriving DecidableEq

/-- Worker R-1 §4–§5. Closed set of data-plane operations on sessions and personal memory. -/
inductive DataOp where
  | sessionRead
  | sessionList
  | sessionSearch
  | sessionExport
  | sessionWrite
  | draftWrite
  | attachmentMutate
  | sessionFork
  | sessionStop
  | cardApprove
  | coldReview
  | memoryRead
  | memoryWrite
  deriving DecidableEq

/-- Worker R-1 §4, D-90 Q2. Only session read/list/search/export are eligible for controlled
cross-client read-only access when `crossClientSessionRead` is enabled.
Personal memory ops and all session mutations are NEVER eligible. -/
def isSessionReadOp : DataOp → Bool
  | .sessionRead | .sessionList | .sessionSearch | .sessionExport => true
  | _ => false

/-- Worker R-1 §4. Data-plane access decision outcome. -/
inductive DataAccessDecision where
  | allow
  | allowReadOnlyCrossClient
  | deny
  deriving DecidableEq

/-- Worker R-1, D-90 Q2. Data-plane access decision gate.
Requires active account, exact auth generation match, matching tenant, and matching account.
Same client app gets full `allow`.
Different client app (same tenant and account) gets `allowReadOnlyCrossClient` iff the op is
a session read op AND `crossClientSessionRead` is enabled; otherwise `deny`. -/
def checkDataAccess
    (principal : Principal)
    (target : TargetResource)
    (op : DataOp)
    (accountActive : Bool)
    (currentAuthGen : Nat)
    (crossClientSessionRead : Bool) : DataAccessDecision :=
  if !accountActive then .deny
  else if principal.authGen ≠ currentAuthGen then .deny
  else if principal.tenantId ≠ target.tenantId then .deny
  else if principal.accountId ≠ target.accountId then .deny
  else if principal.clientAppId = target.originClientAppId then .allow
  else if isSessionReadOp op && crossClientSessionRead then .allowReadOnlyCrossClient
  else .deny

/-- Worker R-1 §2, R-10. Closed set of admin-plane operations. -/
inductive AdminOp where
  | configManage
  | accountManage
  | readUserSessionContent
  | readUserMemory
  deriving DecidableEq

/-- Worker R-1 §2. Admin actor role separating tenant-scoped admins from platform ops. -/
inductive AdminKind where
  | tenantAdmin
  | platformOps
  deriving DecidableEq

/-- Worker R-1 §2, R-10. Binary access decision for admin-plane operations. -/
inductive AccessDecision where
  | allow
  | deny
  deriving DecidableEq

/-- Worker R-1 §2, R-10. Admin-plane access gate.
Reading user session content or personal memory is ALWAYS denied (even for same-tenant admin
and platformOps). Tenant admins are strictly confined to their own tenant. -/
def checkAdminAccess
    (kind : AdminKind)
    (actorTenant targetTenant : String)
    (op : AdminOp) : AccessDecision :=
  match op with
  | .readUserSessionContent | .readUserMemory => .deny
  | .configManage | .accountManage =>
    match kind with
    | .tenantAdmin => if actorTenant = targetTenant then .allow else .deny
    | .platformOps => .allow

/-- Worker R-1 §3. Cross-tenant data-plane access is unconditionally denied. -/
theorem cross_tenant_data_denied
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (h : principal.tenantId ≠ target.tenantId) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .deny := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · simp [checkDataAccess, hgen, h]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §3. Cross-account data-plane access is unconditionally denied. -/
theorem cross_account_data_denied
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (h : principal.accountId ≠ target.accountId) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .deny := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · by_cases hten : principal.tenantId = target.tenantId
      · simp [checkDataAccess, hgen, hten, h]
      · simp [checkDataAccess, hgen, hten]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §1, R-9. Inactive account or stale/mismatched auth generation is unconditionally denied. -/
theorem inactive_or_stale_gen_data_denied
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (h : accountActive = false ∨ principal.authGen ≠ currentAuthGen) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .deny := by
  cases h with
  | inl hInact => simp [checkDataAccess, hInact]
  | inr hStale =>
    cases accountActive <;> simp [checkDataAccess, hStale]

/-- Worker R-1 §4, D-90 Q2. Across different client apps, every non-read-session op
(all session writes, draft writes, attachment mutations, fork, stop, card approve, cold review,
AND both `memoryRead` and `memoryWrite`) is ALWAYS denied regardless of `crossClientSessionRead`. -/
theorem cross_client_write_and_memory_always_denied
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (hDiffClient : principal.clientAppId ≠ target.originClientAppId)
    (hNotRead : isSessionReadOp op = false) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .deny := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · by_cases hten : principal.tenantId = target.tenantId
      · by_cases hacc : principal.accountId = target.accountId
        · simp [checkDataAccess, hgen, hten, hacc, hDiffClient, hNotRead]
        · simp [checkDataAccess, hgen, hten, hacc]
      · simp [checkDataAccess, hgen, hten]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §4, D-90 Q2. Personal memory reads and writes are strictly isolated by
`(TenantId, ClientAppId, AccountId)` and never allowed cross-client under any switch setting. -/
theorem cross_client_memory_always_denied
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (hDiffClient : principal.clientAppId ≠ target.originClientAppId)
    (hMem : op = .memoryRead ∨ op = .memoryWrite) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .deny := by
  apply cross_client_write_and_memory_always_denied principal target op accountActive currentAuthGen crossRead hDiffClient
  cases hMem with
  | inl h => simp [h, isSessionReadOp]
  | inr h => simp [h, isSessionReadOp]

/-- Worker R-1 §4, D-90 Q2. Cross-client access NEVER returns full read-write `.allow`. -/
theorem cross_client_never_full_allow
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool)
    (hDiffClient : principal.clientAppId ≠ target.originClientAppId) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead ≠ .allow := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · by_cases hten : principal.tenantId = target.tenantId
      · by_cases hacc : principal.accountId = target.accountId
        · cases hRead : isSessionReadOp op <;> cases crossRead <;>
            simp [checkDataAccess, hgen, hten, hacc, hDiffClient, hRead]
        · simp [checkDataAccess, hgen, hten, hacc]
      · simp [checkDataAccess, hgen, hten]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §4, D-90 Q2. For an active authenticated account accessing its own session
from another client app, a session read op gets `allowReadOnlyCrossClient` iff the switch is on. -/
theorem cross_client_session_read_iff_switch_on
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (currentAuthGen : Nat) (crossRead : Bool)
    (hGen : principal.authGen = currentAuthGen)
    (hTen : principal.tenantId = target.tenantId)
    (hAcc : principal.accountId = target.accountId)
    (hDiffClient : principal.clientAppId ≠ target.originClientAppId)
    (hReadOp : isSessionReadOp op = true) :
    checkDataAccess principal target op true currentAuthGen crossRead = .allowReadOnlyCrossClient ↔
      crossRead = true := by
  cases crossRead <;> simp [checkDataAccess, hGen, hTen, hAcc, hDiffClient, hReadOp]

/-- Worker R-1 §4, R-4, D-90 Q2. Closing `crossClientSessionRead` denies every cross-client
data operation immediately. -/
theorem closing_cross_client_switch_denies_immediately
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat)
    (hDiffClient : principal.clientAppId ≠ target.originClientAppId) :
    checkDataAccess principal target op accountActive currentAuthGen false = .deny := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · by_cases hten : principal.tenantId = target.tenantId
      · by_cases hacc : principal.accountId = target.accountId
        · simp [checkDataAccess, hgen, hten, hacc, hDiffClient]
        · simp [checkDataAccess, hgen, hten, hacc]
      · simp [checkDataAccess, hgen, hten]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §1–§4. Exact characterization of full `.allow` on the data plane. -/
theorem data_full_allow_iff
    (principal : Principal) (target : TargetResource) (op : DataOp)
    (accountActive : Bool) (currentAuthGen : Nat) (crossRead : Bool) :
    checkDataAccess principal target op accountActive currentAuthGen crossRead = .allow ↔
      accountActive = true ∧
      principal.authGen = currentAuthGen ∧
      principal.tenantId = target.tenantId ∧
      principal.accountId = target.accountId ∧
      principal.clientAppId = target.originClientAppId := by
  cases accountActive
  · simp [checkDataAccess]
  · by_cases hgen : principal.authGen = currentAuthGen
    · by_cases hten : principal.tenantId = target.tenantId
      · by_cases hacc : principal.accountId = target.accountId
        · by_cases hcli : principal.clientAppId = target.originClientAppId
          · simp [checkDataAccess, hgen, hten, hacc, hcli]
          · cases hRead : isSessionReadOp op <;> cases crossRead <;>
              simp [checkDataAccess, hgen, hten, hacc, hcli, hRead]
        · simp [checkDataAccess, hgen, hten, hacc]
      · simp [checkDataAccess, hgen, hten]
    · simp [checkDataAccess, hgen]

/-- Worker R-1 §2. Tenant admin operations targeting another tenant are always denied. -/
theorem tenant_admin_cross_tenant_denied
    (actorTenant targetTenant : String) (op : AdminOp)
    (hDiff : actorTenant ≠ targetTenant) :
    checkAdminAccess .tenantAdmin actorTenant targetTenant op = .deny := by
  cases op <;> simp [checkAdminAccess, hDiff]

/-- Worker R-10. No admin role (neither same-tenant admin nor platformOps) may read user
session content or personal memory. -/
theorem admin_never_reads_user_content_or_memory
    (kind : AdminKind) (actorTenant targetTenant : String) (op : AdminOp)
    (h : op = .readUserSessionContent ∨ op = .readUserMemory) :
    checkAdminAccess kind actorTenant targetTenant op = .deny := by
  cases h with
  | inl h1 => simp [h1, checkAdminAccess]
  | inr h2 => simp [h2, checkAdminAccess]

end Formal.WorkerIsolation
