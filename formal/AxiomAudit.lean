import Formal

/-!
公理审计：每条定理一行 `#print axioms`。`gate/formal-gate.sh` 运行本文件，
核对每条定理都在这里，并且只依赖 Lean 的三条标准公理。
-/

#print axioms Formal.exhaustiveVectors_complete
#print axioms Formal.exhaustiveVectors_mem_iff
#print axioms Formal.exhaustiveVectors_length
#print axioms Formal.exhaustiveCard_prod
#print axioms Formal.exhaustiveCard_bool
#print axioms Formal.exhaustiveCard_option
#print axioms Formal.Host.removal_survives_boots
#print axioms Formal.Host.disable_survives_boots
#print axioms Formal.Host.agent_cannot_manage
#print axioms Formal.Host.eligibility_requires_all
#print axioms Formal.Host.failed_upgrade_preserves_active
#print axioms Formal.Host.activation_excludes_every_old_generation
#print axioms Formal.Host.execution_requires_fresh_request
#print axioms Formal.Host.pending_blocks_execution
#print axioms Formal.Host.invocation_needs_scope
#print axioms Formal.Host.different_application_denied
#print axioms Formal.Host.fresh_survives_boots
#print axioms Formal.Host.home_is_management
#print axioms Formal.Host.void_requires_unaccepted_idle_current
#print axioms Formal.Host.void_exactly_when_executable
#print axioms Formal.Host.pending_blocks_void
#print axioms Formal.Host.seen_never_conflict
#print axioms Formal.Host.void_changes_nothing
#print axioms Formal.Host.void_records
#print axioms Formal.Host.voided_request_never_executes
#print axioms Formal.Host.one_change_whichever_arrives_first
#print axioms Formal.Host.accepted_request_is_not_voided
