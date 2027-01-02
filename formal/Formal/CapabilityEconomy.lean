/-!
Collaboration CR-21, CR-22, CR-23 (#70):
Formal decision core for read-only capability graph rebuild (revocation permanence &
zero authority from graph edges), zero-real-spend heterogeneous experiment admission,
same-budget non-escalating organization emergence sandbox, and shadow economy reconciliation
& budget halt.
-/

namespace Formal.CapabilityEconomy

/-- CR-21 (#70, CR-10). A capability graph edge NEVER grants authority. -/
def graphEdgeGrantsAuthority (_edgeExists : Bool) : Bool := false

/-- CR-21, CR-22 (#70). Capability visibility on read-only discovery & full authoritative rebuild:
revoked capabilities are permanently excluded and can never reappear on rebuild. -/
def capabilityVisibleOnRebuild
    (approved revoked scopeMatch digestAuthorized snapshotValid : Bool) : Bool :=
  approved && !revoked && scopeMatch && digestAuthorized && snapshotValid

inductive HeteroRecordVerdict where
  | allowRecord
  | denySmartRoutingEnabled
  | denyNonZeroRealMoney
  | denyUnauthorizedModelSwitch
  deriving DecidableEq

/-- CR-23 (#70). Zero-real-spend heterogeneous comparison admission:
smart routing must be disabled, actual spend & real revenue must both be zero,
and silent provider/model switching without explicit switch authorization is blocked. -/
def evaluateHeteroRecord
    (smartRoutingDisabled actualSpendZero realRevenueZero modelMatchesPin switchAuthorized : Bool)
    : HeteroRecordVerdict :=
  if !smartRoutingDisabled then .denySmartRoutingEnabled
  else if !actualSpendZero || !realRevenueZero then .denyNonZeroRealMoney
  else if !modelMatchesPin && !switchAuthorized then .denyUnauthorizedModelSwitch
  else .allowRecord

inductive EmergenceVerdict where
  | allowSandbox
  | noGainDiscard
  | denySelfAppointment
  | denyPrivilegeEscalation
  | denyBudgetOverflow
  deriving DecidableEq

/-- CR-23 (#70). Organization emergence sandbox:
forbids self-appointment, role-separation merge/privilege escalation, and exceeding baseline budget;
discards proposals without verified net effective delivery gain. -/
def evaluateEmergenceProposal
    (proposerSelfAppoints escalatesPrivilege exceedsBaselineBudget proposalNetGain : Bool)
    : EmergenceVerdict :=
  if proposerSelfAppoints then .denySelfAppointment
  else if escalatesPrivilege then .denyPrivilegeEscalation
  else if exceedsBaselineBudget then .denyBudgetOverflow
  else if proposalNetGain then .allowSandbox
  else .noGainDiscard

inductive ShadowEconomyVerdict where
  | allowRecord
  | haltRealMoneyForbidden
  | haltBudgetExceeded
  | haltReconcileMismatch
  deriving DecidableEq

/-- CR-23 (#70). Zero-real-spend shadow economy ledger:
separates actual spend = 0 and real revenue = 0 (forbids real wallet/spend/revenue),
halts deterministically on budget overflow or hash-chain reconciliation mismatch. -/
def evaluateShadowEconomyStep
    (realWalletEnabled actualSpendZero realRevenueZero withinBudgetCap receiptReconciled alreadyHalted : Bool)
    : ShadowEconomyVerdict :=
  if realWalletEnabled || !actualSpendZero || !realRevenueZero then .haltRealMoneyForbidden
  else if !receiptReconciled then .haltReconcileMismatch
  else if alreadyHalted || !withinBudgetCap then .haltBudgetExceeded
  else .allowRecord

-- ===== Proofs =====

theorem graph_edge_never_grants_authority (edgeExists : Bool) :
    graphEdgeGrantsAuthority edgeExists = false := by
  rfl

theorem revoked_capability_never_visible_on_rebuild
    (approved scopeMatch digestAuthorized snapshotValid : Bool) :
    capabilityVisibleOnRebuild approved true scopeMatch digestAuthorized snapshotValid = false := by
  simp [capabilityVisibleOnRebuild]

theorem capability_visible_iff_authorized_and_unrevoked
    (approved revoked scopeMatch digestAuthorized snapshotValid : Bool) :
    capabilityVisibleOnRebuild approved revoked scopeMatch digestAuthorized snapshotValid = true ↔
      approved = true ∧ revoked = false ∧ scopeMatch = true ∧ digestAuthorized = true ∧ snapshotValid = true := by
  cases approved <;> cases revoked <;> cases scopeMatch <;> cases digestAuthorized <;> cases snapshotValid <;>
    simp [capabilityVisibleOnRebuild]

theorem smart_routing_enabled_always_denied
    (actualSpendZero realRevenueZero modelMatchesPin switchAuthorized : Bool) :
    evaluateHeteroRecord false actualSpendZero realRevenueZero modelMatchesPin switchAuthorized =
      .denySmartRoutingEnabled := by
  simp [evaluateHeteroRecord]

theorem nonzero_real_money_always_denied
    (smartRoutingDisabled actualSpendZero realRevenueZero modelMatchesPin switchAuthorized : Bool)
    (hmoney : actualSpendZero = false ∨ realRevenueZero = false) :
    evaluateHeteroRecord smartRoutingDisabled actualSpendZero realRevenueZero modelMatchesPin switchAuthorized ≠
      .allowRecord := by
  cases smartRoutingDisabled <;> rcases hmoney with h | h <;> simp [evaluateHeteroRecord, h]

theorem silent_model_switch_always_denied
    (smartRoutingDisabled actualSpendZero realRevenueZero : Bool) :
    evaluateHeteroRecord smartRoutingDisabled actualSpendZero realRevenueZero false false ≠
      .allowRecord := by
  cases smartRoutingDisabled <;> cases actualSpendZero <;> cases realRevenueZero <;>
    simp [evaluateHeteroRecord]

theorem emergence_forbids_self_appointment_and_escalation
    (proposerSelfAppoints escalatesPrivilege exceedsBaselineBudget proposalNetGain : Bool)
    (hbad : proposerSelfAppoints = true ∨ escalatesPrivilege = true) :
    evaluateEmergenceProposal proposerSelfAppoints escalatesPrivilege exceedsBaselineBudget proposalNetGain ≠
      .allowSandbox := by
  rcases hbad with h | h <;> cases proposerSelfAppoints <;> cases escalatesPrivilege <;>
    cases exceedsBaselineBudget <;> cases proposalNetGain <;> simp_all [evaluateEmergenceProposal]

theorem emergence_forbids_budget_overflow
    (proposerSelfAppoints escalatesPrivilege proposalNetGain : Bool) :
    evaluateEmergenceProposal proposerSelfAppoints escalatesPrivilege true proposalNetGain ≠
      .allowSandbox := by
  cases proposerSelfAppoints <;> cases escalatesPrivilege <;> cases proposalNetGain <;>
    simp [evaluateEmergenceProposal]

theorem emergence_no_gain_discards
    (proposerSelfAppoints escalatesPrivilege exceedsBaselineBudget : Bool) :
    evaluateEmergenceProposal proposerSelfAppoints escalatesPrivilege exceedsBaselineBudget false ≠
      .allowSandbox := by
  cases proposerSelfAppoints <;> cases escalatesPrivilege <;> cases exceedsBaselineBudget <;>
    simp [evaluateEmergenceProposal]

theorem shadow_economy_forbids_real_wallet_spend_or_revenue
    (realWalletEnabled actualSpendZero realRevenueZero withinBudgetCap receiptReconciled alreadyHalted : Bool)
    (hreal : realWalletEnabled = true ∨ actualSpendZero = false ∨ realRevenueZero = false) :
    evaluateShadowEconomyStep realWalletEnabled actualSpendZero realRevenueZero
      withinBudgetCap receiptReconciled alreadyHalted = .haltRealMoneyForbidden := by
  rcases hreal with h | h | h <;> simp [evaluateShadowEconomyStep, h]

theorem shadow_economy_halts_on_mismatch_or_budget_overflow
    (realWalletEnabled actualSpendZero realRevenueZero withinBudgetCap receiptReconciled alreadyHalted : Bool)
    (hfail : receiptReconciled = false ∨ withinBudgetCap = false ∨ alreadyHalted = true) :
    evaluateShadowEconomyStep realWalletEnabled actualSpendZero realRevenueZero
      withinBudgetCap receiptReconciled alreadyHalted ≠ .allowRecord := by
  rcases hfail with h | h | h <;>
    cases realWalletEnabled <;> cases actualSpendZero <;> cases realRevenueZero <;>
    cases withinBudgetCap <;> cases receiptReconciled <;> cases alreadyHalted <;>
    simp_all [evaluateShadowEconomyStep]

end Formal.CapabilityEconomy
