import Formal.WorkerIsolation
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
Worker R-1, R-10, D-90 Q2 隔离模型向量清单 (`worker-isolation-vectors.json`)。
期望值全部由 `Formal.WorkerIsolation` 算出，覆盖 `data_access`（260 条）与 `admin_access`（32 条）。
-/
namespace Formal.WorkerIsolation

instance : FiniteDomain DataOp where
  all := [.sessionRead, .sessionList, .sessionSearch, .sessionExport,
          .sessionWrite, .draftWrite, .attachmentMutate, .sessionFork,
          .sessionStop, .cardApprove, .coldReview, .memoryRead, .memoryWrite]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain AdminOp where
  all := [.configManage, .accountManage, .readUserSessionContent, .readUserMemory]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain AdminKind where
  all := [.tenantAdmin, .platformOps]
  complete := by intro k; cases k <;> simp

/-- Representative principal/target/status/generation combinations for data-plane isolation replay. -/
inductive DataScenario where
  | sameAllActive
  | crossClientActive
  | crossAccountSameClient
  | crossAccountCrossClient
  | crossTenantSameAppAndAccount
  | inactiveSameAll
  | staleGenSameAll
  | futureGenSameAll
  | inactiveCrossClient
  | staleGenCrossClient
  deriving DecidableEq

instance : FiniteDomain DataScenario where
  all := [.sameAllActive, .crossClientActive, .crossAccountSameClient, .crossAccountCrossClient,
          .crossTenantSameAppAndAccount, .inactiveSameAll, .staleGenSameAll, .futureGenSameAll,
          .inactiveCrossClient, .staleGenCrossClient]
  complete := by intro s; cases s <;> simp

/-- Representative tenant identifiers for exhaustive admin-plane replay. -/
inductive TenantSample where
  | tA
  | tB
  deriving DecidableEq

instance : FiniteDomain TenantSample where
  all := [.tA, .tB]
  complete := by intro t; cases t <;> simp

def tenantIdOf : TenantSample → String
  | .tA => "tenant-a"
  | .tB => "tenant-b"

def scenarioName : DataScenario → String
  | .sameAllActive => "same_all_active"
  | .crossClientActive => "cross_client_active"
  | .crossAccountSameClient => "cross_account_same_client"
  | .crossAccountCrossClient => "cross_account_cross_client"
  | .crossTenantSameAppAndAccount => "cross_tenant_same_app_account"
  | .inactiveSameAll => "inactive_same_all"
  | .staleGenSameAll => "stale_gen_same_all"
  | .futureGenSameAll => "future_gen_same_all"
  | .inactiveCrossClient => "inactive_cross_client"
  | .staleGenCrossClient => "stale_gen_cross_client"

def scenarioParams : DataScenario → Principal × TargetResource × Bool × Nat
  | .sameAllActive =>
    (⟨"tenant-a", "app-a", "acc-1", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .crossClientActive =>
    (⟨"tenant-a", "app-b", "acc-1", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .crossAccountSameClient =>
    (⟨"tenant-a", "app-a", "acc-2", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .crossAccountCrossClient =>
    (⟨"tenant-a", "app-b", "acc-2", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .crossTenantSameAppAndAccount =>
    (⟨"tenant-b", "app-a", "acc-1", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .inactiveSameAll =>
    (⟨"tenant-a", "app-a", "acc-1", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, false, 2)
  | .staleGenSameAll =>
    (⟨"tenant-a", "app-a", "acc-1", 1⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .futureGenSameAll =>
    (⟨"tenant-a", "app-a", "acc-1", 3⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)
  | .inactiveCrossClient =>
    (⟨"tenant-a", "app-b", "acc-1", 2⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, false, 2)
  | .staleGenCrossClient =>
    (⟨"tenant-a", "app-b", "acc-1", 1⟩, ⟨"tenant-a", "app-a", "acc-1"⟩, true, 2)

def dataOpName : DataOp → String
  | .sessionRead => "session_read"
  | .sessionList => "session_list"
  | .sessionSearch => "session_search"
  | .sessionExport => "session_export"
  | .sessionWrite => "session_write"
  | .draftWrite => "draft_write"
  | .attachmentMutate => "attachment_mutate"
  | .sessionFork => "session_fork"
  | .sessionStop => "session_stop"
  | .cardApprove => "card_approve"
  | .coldReview => "cold_review"
  | .memoryRead => "memory_read"
  | .memoryWrite => "memory_write"

def dataDecisionName : DataAccessDecision → String
  | .allow => "allow"
  | .allowReadOnlyCrossClient => "allow_read_only_cross_client"
  | .deny => "deny"

def adminKindName : AdminKind → String
  | .tenantAdmin => "tenant_admin"
  | .platformOps => "platform_ops"

def adminOpName : AdminOp → String
  | .configManage => "config_manage"
  | .accountManage => "account_manage"
  | .readUserSessionContent => "read_user_session_content"
  | .readUserMemory => "read_user_memory"

def accessDecisionName : AccessDecision → String
  | .allow => "allow"
  | .deny => "deny"

def dataAccessVectors : List String :=
  exhaustiveVectors (α := DataScenario × DataOp × Bool) fun (sc, op, crossRead) =>
    let (p, t, active, curGen) := scenarioParams sc
    let decision := checkDataAccess p t op active curGen crossRead
    vec "data_access"
      (String.intercalate "-" [scenarioName sc, dataOpName op, boolJson crossRead])
      [("principalTenant", strJson p.tenantId),
       ("principalClientApp", strJson p.clientAppId),
       ("principalAccount", strJson p.accountId),
       ("principalAuthGen", natJson p.authGen),
       ("targetTenant", strJson t.tenantId),
       ("targetOriginClientApp", strJson t.originClientAppId),
       ("targetAccount", strJson t.accountId),
       ("dataOp", strJson (dataOpName op)),
       ("accountActive", boolJson active),
       ("currentAuthGen", natJson curGen),
       ("crossClientSessionRead", boolJson crossRead)]
      (strJson (dataDecisionName decision))

example : dataAccessVectors.length = exhaustiveCard (DataScenario × DataOp × Bool) :=
  exhaustiveVectors_length _

def adminAccessVectors : List String :=
  exhaustiveVectors (α := (AdminKind × TenantSample) × (TenantSample × AdminOp)) fun
    ((kind, actorT), (targetT, op)) =>
      let aStr := tenantIdOf actorT
      let tStr := tenantIdOf targetT
      let decision := checkAdminAccess kind aStr tStr op
      vec "admin_access"
        (String.intercalate "-" [adminKindName kind, aStr, tStr, adminOpName op])
        [("adminKind", strJson (adminKindName kind)),
         ("actorTenant", strJson aStr),
         ("targetTenant", strJson tStr),
         ("adminOp", strJson (adminOpName op))]
        (strJson (accessDecisionName decision))

example : adminAccessVectors.length = exhaustiveCard ((AdminKind × TenantSample) × (TenantSample × AdminOp)) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "worker-isolation-vectors.json"
    vectors := dataAccessVectors ++ adminAccessVectors }

end Formal.WorkerIsolation
