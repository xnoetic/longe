import Formal.CapabilityEconomy
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.CapabilityEconomy

def heteroVerdictName : HeteroRecordVerdict → String
  | .allowRecord => "allow_record"
  | .denySmartRoutingEnabled => "deny_smart_routing_enabled"
  | .denyNonZeroRealMoney => "deny_non_zero_real_money"
  | .denyUnauthorizedModelSwitch => "deny_unauthorized_model_switch"

def emergenceVerdictName : EmergenceVerdict → String
  | .allowSandbox => "allow_sandbox"
  | .noGainDiscard => "no_gain_discard"
  | .denySelfAppointment => "deny_self_appointment"
  | .denyPrivilegeEscalation => "deny_privilege_escalation"
  | .denyBudgetOverflow => "deny_budget_overflow"

def shadowEconomyVerdictName : ShadowEconomyVerdict → String
  | .allowRecord => "allow_record"
  | .haltRealMoneyForbidden => "halt_real_money_forbidden"
  | .haltBudgetExceeded => "halt_budget_exceeded"
  | .haltReconcileMismatch => "halt_reconcile_mismatch"

def graphEdgeVectors : List String :=
  exhaustiveVectors (α := Bool) fun existsEdge =>
    vec "graphEdgeGrantsAuthority" s!"{existsEdge}"
      [("edgeExists", boolJson existsEdge)]
      (boolJson (graphEdgeGrantsAuthority existsEdge))

example : graphEdgeVectors.length = exhaustiveCard Bool := exhaustiveVectors_length _

def rebuildVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × Bool)
    fun (((app, rev), (scope, dig)), snap) =>
      vec "capabilityVisibleOnRebuild" s!"{app}-{rev}-{scope}-{dig}-{snap}"
        [("approved", boolJson app), ("revoked", boolJson rev),
         ("scopeMatch", boolJson scope), ("digestAuthorized", boolJson dig),
         ("snapshotValid", boolJson snap)]
        (boolJson (capabilityVisibleOnRebuild app rev scope dig snap))

example : rebuildVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × Bool) :=
  exhaustiveVectors_length _

def heteroVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × Bool)
    fun (((sr, sp), (rev, pin)), sw) =>
      vec "evaluateHeteroRecord" s!"{sr}-{sp}-{rev}-{pin}-{sw}"
        [("smartRoutingDisabled", boolJson sr), ("actualSpendZero", boolJson sp),
         ("realRevenueZero", boolJson rev), ("modelMatchesPin", boolJson pin),
         ("switchAuthorized", boolJson sw)]
        (strJson (heteroVerdictName (evaluateHeteroRecord sr sp rev pin sw)))

example : heteroVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × Bool) :=
  exhaustiveVectors_length _

def emergenceVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool))
    fun ((sa, esc), (ov, gain)) =>
      vec "evaluateEmergenceProposal" s!"{sa}-{esc}-{ov}-{gain}"
        [("proposerSelfAppoints", boolJson sa), ("escalatesPrivilege", boolJson esc),
         ("exceedsBaselineBudget", boolJson ov), ("proposalNetGain", boolJson gain)]
        (strJson (emergenceVerdictName (evaluateEmergenceProposal sa esc ov gain)))

example : emergenceVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def shadowEconomyVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × (Bool × Bool))
    fun (((rw, sp), (rev, cap)), (rec, halted)) =>
      vec "evaluateShadowEconomyStep" s!"{rw}-{sp}-{rev}-{cap}-{rec}-{halted}"
        [("realWalletEnabled", boolJson rw), ("actualSpendZero", boolJson sp),
         ("realRevenueZero", boolJson rev), ("withinBudgetCap", boolJson cap),
         ("receiptReconciled", boolJson rec), ("alreadyHalted", boolJson halted)]
        (strJson (shadowEconomyVerdictName (evaluateShadowEconomyStep rw sp rev cap rec halted)))

example : shadowEconomyVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def vectorFile : Formal.VectorFile :=
  { fileName := "capability-economy-vectors.json"
    vectors := graphEdgeVectors ++ rebuildVectors ++ heteroVectors ++ emergenceVectors ++ shadowEconomyVectors }

end Formal.CapabilityEconomy
