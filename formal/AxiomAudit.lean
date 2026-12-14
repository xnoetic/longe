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
#print axioms Formal.Host.preparation_requires_fresh
#print axioms Formal.Host.home_preserves_owner_choice
#print axioms Formal.Host.void_requires_unaccepted_idle_current
#print axioms Formal.Host.void_exactly_when_executable
#print axioms Formal.Host.pending_blocks_void
#print axioms Formal.Host.seen_never_conflict
#print axioms Formal.Host.void_changes_nothing
#print axioms Formal.Host.void_records
#print axioms Formal.Host.voided_request_never_executes
#print axioms Formal.Host.one_change_whichever_arrives_first
#print axioms Formal.Host.accepted_request_is_not_voided
#print axioms Formal.Workbench.only_fresh_is_accepted
#print axioms Formal.Workbench.replay_after_acceptance
#print axioms Formal.Workbench.no_admission_after_void
#print axioms Formal.Workbench.void_and_submit_compete
#print axioms Formal.Workbench.final_job_is_stable
#print axioms Formal.Workbench.stopping_cannot_complete
#print axioms Formal.Workbench.dispatch_requires_approval
#print axioms Formal.Workbench.prepare_requires_approval
#print axioms Formal.Workbench.approval_and_revoke_exclude
#print axioms Formal.Workbench.first_decision_wins
#print axioms Formal.Workbench.unknown_requires_receipt
#print axioms Formal.Workbench.restore_does_not_grant
#print axioms Formal.Workbench.stays_closed
#print axioms Formal.Workbench.closed_history_cannot_retry
#print axioms Formal.Workbench.unknown_never_retries
#print axioms Formal.Workbench.issued_at_most_once
#print axioms Formal.Workbench.published_survives_stop
#print axioms Formal.Workbench.compact_only_paired
#print axioms Formal.Workbench.malformed_pair_stays_invalid
#print axioms Formal.Workbench.recovery_preserves_barrier
#print axioms Formal.Workbench.external_history_requires_consent
