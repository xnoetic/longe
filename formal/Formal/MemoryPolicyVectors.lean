import Formal.MemoryPolicy
import Formal.WorkerTaintVectors
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
Memory R-1, R-2, R-4, R-6, R-7, D-102, D-107 (#209) 统一记忆系统策略模型向量清单
(`memory-policy-vectors.json`)。
期望值全部由 `Formal.MemoryPolicy` 算出，覆盖 20 类操作：
`partition_access`、`direct_save`、`propose_candidate`、`status_injectable`、`promote_candidate`、
`ignore_candidate`、`promoted_level`、`edit_sensitivity`、`snapshot_replay`、`embedding_write`、
`embedding_query`、`past_session`、`past_session_watermark`、`consolidation_eligible`、
`cluster_max`、`consolidate_cluster`、`restore_batch`、`purge_memory_cascade`、`purge_account_partition`、
`cold_payload_count`。
-/
namespace Formal.MemoryPolicy

open Formal.WorkerTaint

instance : FiniteDomain HostKind where
  all := [.desktop, .server]
  complete := by intro h; cases h <;> simp

instance : FiniteDomain MemoryStatus where
  all := [.pendingCandidate, .active, .archivedSuperseded]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain MemoryOp where
  all := [.read, .write, .propose, .promote, .consolidate, .archiveSearch]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain PromoteActor where
  all := [.userExplicit, .modelTool, .routineJob, .consolidator]
  complete := by intro a; cases a <;> simp

instance : FiniteDomain WriteSourceKind where
  all := [.userTyped, .toolOutput, .externalMcp, .assistantReply, .interviewOption, .attachment]
  complete := by intro w; cases w <;> simp

instance : FiniteDomain InjectionMode where
  all := [.normalTurn, .desktopColdReview, .serverColdReview, .liupeiColdRead]
  complete := by intro m; cases m <;> simp

instance : FiniteDomain SnapshotKind where
  all := [.pinned, .recall]
  complete := by intro k; cases k <;> simp

def hostKindName : HostKind → String
  | .desktop => "desktop"
  | .server => "server"

def scopeKindName : DesktopScope → String
  | .global => "global"
  | .project _ => "project"

def scopeIdOf : DesktopScope → String
  | .global => ""
  | .project id => id

def statusName : MemoryStatus → String
  | .pendingCandidate => "pending_candidate"
  | .active => "active"
  | .archivedSuperseded => "archived_superseded"

def opName : MemoryOp → String
  | .read => "read"
  | .write => "write"
  | .propose => "propose"
  | .promote => "promote"
  | .consolidate => "consolidate"
  | .archiveSearch => "archive_search"

def actorName : PromoteActor → String
  | .userExplicit => "user_explicit"
  | .modelTool => "model_tool"
  | .routineJob => "routine_job"
  | .consolidator => "consolidator"

def sourceKindName : WriteSourceKind → String
  | .userTyped => "user_typed"
  | .toolOutput => "tool_output"
  | .externalMcp => "external_mcp"
  | .assistantReply => "assistant_reply"
  | .interviewOption => "interview_option"
  | .attachment => "attachment"

def modeName : InjectionMode → String
  | .normalTurn => "normal_turn"
  | .desktopColdReview => "desktop_cold_review"
  | .serverColdReview => "server_cold_review"
  | .liupeiColdRead => "liupei_cold_read"

def snapKindName : SnapshotKind → String
  | .pinned => "pinned"
  | .recall => "recall"

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def partitionJson (p : MemoryPartition) : String :=
  objJson
    [("hostKind", strJson (hostKindName p.hostKind)),
     ("tenantId", strJson p.tenantId),
     ("clientAppId", strJson p.clientAppId),
     ("accountId", strJson p.accountId),
     ("scopeKind", strJson (scopeKindName p.scope)),
     ("scopeId", strJson (scopeIdOf p.scope))]

def memberJson (m : ConsolidationMember) : String :=
  objJson
    [("partition", partitionJson m.partition),
     ("status", strJson (statusName m.status)),
     ("pinned", boolJson m.pinned),
     ("level", strJson (levelName m.level))]

def taggedEntryJson (e : TaggedMemoryEntry) : String :=
  objJson
    [("id", strJson e.id),
     ("tenantId", strJson e.tenantId),
     ("accountId", strJson e.accountId),
     ("supersededBy", match e.supersededBy with | none => "null" | some s => strJson s)]

def tablesJson (t : PartitionedMemoryTables) : String :=
  objJson
    [("active", listJson taggedEntryJson t.active),
     ("candidates", listJson taggedEntryJson t.candidates),
     ("archive", listJson taggedEntryJson t.archive),
     ("vectors", listJson taggedEntryJson t.vectors)]

def tablesIdsJson (t : PartitionedMemoryTables) : String :=
  objJson
    [("active", listJson (fun e => strJson e.id) t.active),
     ("candidates", listJson (fun e => strJson e.id) t.candidates),
     ("archive", listJson (fun e => strJson e.id) t.archive),
     ("vectors", listJson (fun e => strJson e.id) t.vectors)]

/-- Representative partition pairs covering server tenant/account/client isolation and
desktop global/project/cross-project/host-mismatch boundaries. -/
inductive PartitionPair where
  | serverSame
  | serverCrossClient
  | serverCrossAccount
  | serverCrossTenant
  | desktopProjA_Global
  | desktopProjA_ProjA
  | desktopProjA_ProjB
  | desktopGlobal_Global
  | desktopGlobal_ProjA
  | hostMismatch
  deriving DecidableEq

instance : FiniteDomain PartitionPair where
  all := [.serverSame, .serverCrossClient, .serverCrossAccount, .serverCrossTenant,
          .desktopProjA_Global, .desktopProjA_ProjA, .desktopProjA_ProjB,
          .desktopGlobal_Global, .desktopGlobal_ProjA, .hostMismatch]
  complete := by intro p; cases p <;> simp

def pairName : PartitionPair → String
  | .serverSame => "server_same"
  | .serverCrossClient => "server_cross_client"
  | .serverCrossAccount => "server_cross_account"
  | .serverCrossTenant => "server_cross_tenant"
  | .desktopProjA_Global => "desktop_projA_global"
  | .desktopProjA_ProjA => "desktop_projA_projA"
  | .desktopProjA_ProjB => "desktop_projA_projB"
  | .desktopGlobal_Global => "desktop_global_global"
  | .desktopGlobal_ProjA => "desktop_global_projA"
  | .hostMismatch => "host_mismatch"

def pairValues : PartitionPair → MemoryPartition × MemoryPartition
  | .serverSame =>
    (⟨.server, "t-1", "app-a", "u-1", .global⟩, ⟨.server, "t-1", "app-a", "u-1", .global⟩)
  | .serverCrossClient =>
    (⟨.server, "t-1", "app-b", "u-1", .global⟩, ⟨.server, "t-1", "app-a", "u-1", .global⟩)
  | .serverCrossAccount =>
    (⟨.server, "t-1", "app-a", "u-2", .global⟩, ⟨.server, "t-1", "app-a", "u-1", .global⟩)
  | .serverCrossTenant =>
    (⟨.server, "t-2", "app-a", "u-1", .global⟩, ⟨.server, "t-1", "app-a", "u-1", .global⟩)
  | .desktopProjA_Global =>
    (⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩,
     ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .global⟩)
  | .desktopProjA_ProjA =>
    (⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩,
     ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩)
  | .desktopProjA_ProjB =>
    (⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩,
     ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-b"⟩)
  | .desktopGlobal_Global =>
    (⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .global⟩,
     ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .global⟩)
  | .desktopGlobal_ProjA =>
    (⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .global⟩,
     ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩)
  | .hostMismatch =>
    (⟨.desktop, "t-1", "app-a", "u-1", .global⟩, ⟨.server, "t-1", "app-a", "u-1", .global⟩)

def partitionAccessVectors : List String :=
  exhaustiveVectors (α := (PartitionPair × MemoryOp) × (Bool × Bool × Bool)) fun
    ((pair, op), (incognito, crossRead, crossProj)) =>
      let (actor, target) := pairValues pair
      let allowed := canAccessPartition actor target op incognito crossRead crossProj
      vec "partition_access"
        (String.intercalate "-" [pairName pair, opName op, boolJson incognito, boolJson crossRead, boolJson crossProj])
        [("actorHostKind", strJson (hostKindName actor.hostKind)),
         ("actorTenantId", strJson actor.tenantId),
         ("actorClientAppId", strJson actor.clientAppId),
         ("actorAccountId", strJson actor.accountId),
         ("actorScopeKind", strJson (scopeKindName actor.scope)),
         ("actorScopeId", strJson (scopeIdOf actor.scope)),
         ("targetHostKind", strJson (hostKindName target.hostKind)),
         ("targetTenantId", strJson target.tenantId),
         ("targetClientAppId", strJson target.clientAppId),
         ("targetAccountId", strJson target.accountId),
         ("targetScopeKind", strJson (scopeKindName target.scope)),
         ("targetScopeId", strJson (scopeIdOf target.scope)),
         ("memoryOp", strJson (opName op)),
         ("incognito", boolJson incognito),
         ("crossClientSessionRead", boolJson crossRead),
         ("allowCrossProjectArchiveSearch", boolJson crossProj)]
        (boolJson allowed)

example : partitionAccessVectors.length =
    exhaustiveCard ((PartitionPair × MemoryOp) × (Bool × Bool × Bool)) :=
  exhaustiveVectors_length _

def directSaveVectors : List String :=
  exhaustiveVectors (α := WriteSourceKind × Bool × Bool × Bool) fun (src, verb, inc, autoSave) =>
    vec "direct_save"
      (String.intercalate "-" [sourceKindName src, boolJson verb, boolJson inc, boolJson autoSave])
      [("source", strJson (sourceKindName src)),
       ("verbatimMatch", boolJson verb),
       ("incognito", boolJson inc),
       ("autoSaveEnabled", boolJson autoSave)]
      (boolJson (canDirectSave src verb inc autoSave))

example : directSaveVectors.length = exhaustiveCard (WriteSourceKind × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

def proposeSamples : List (String × Bool × Bool × Nat × Nat × Nat × Nat) :=
  [ ("allow-empty", false, true, 0, 3, 0, 50),
    ("allow-boundary-turn-2-queue-49", false, true, 2, 3, 49, 50),
    ("deny-turn-cap-3", false, true, 3, 3, 10, 50),
    ("deny-queue-cap-50", false, true, 0, 3, 50, 50),
    ("deny-queue-over-51", false, true, 0, 3, 51, 50),
    ("deny-incognito", true, true, 0, 3, 0, 50),
    ("deny-autosave-off", false, false, 0, 3, 0, 50),
    ("deny-both-turn-and-queue", false, true, 3, 3, 50, 50) ]

def proposeCandidateVectors : List String :=
  proposeSamples.map fun (name, inc, autoSave, tc, tl, qc, ql) =>
    vec "propose_candidate" name
      [("incognito", boolJson inc),
       ("autoSaveEnabled", boolJson autoSave),
       ("turnProposals", natJson tc),
       ("turnLimit", natJson tl),
       ("partitionQueueCount", natJson qc),
       ("queueLimit", natJson ql)]
      (boolJson (canProposeCandidate inc autoSave tc tl qc ql))

def statusInjectableVectors : List String :=
  exhaustiveVectors (α := MemoryStatus) fun s =>
    vec "status_injectable" (statusName s)
      [("status", strJson (statusName s))]
      (boolJson (isStatusInjectable s))

example : statusInjectableVectors.length = exhaustiveCard MemoryStatus :=
  exhaustiveVectors_length _

def promoteCandidateVectors : List String :=
  exhaustiveVectors (α := PromoteActor × MemoryStatus) fun (actor, st) =>
    vec "promote_candidate" (actorName actor ++ "-" ++ statusName st)
      [("actor", strJson (actorName actor)),
       ("status", strJson (statusName st))]
      (boolJson (canPromoteCandidate actor st))

example : promoteCandidateVectors.length = exhaustiveCard (PromoteActor × MemoryStatus) :=
  exhaustiveVectors_length _

def ignoreCandidateVectors : List String :=
  exhaustiveVectors (α := PromoteActor) fun actor =>
    vec "ignore_candidate" (actorName actor)
      [("actor", strJson (actorName actor))]
      (boolJson (canIgnoreCandidate actor))

example : ignoreCandidateVectors.length = exhaustiveCard PromoteActor :=
  exhaustiveVectors_length _

def promotedLevelVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (cand, req) =>
    vec "promoted_level" (levelName cand ++ "-" ++ levelName req)
      [("candidateLevel", strJson (levelName cand)),
       ("requestedLevel", strJson (levelName req))]
      (strJson (levelName (promotedSensitivityLevel cand req)))

example : promotedLevelVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def editSensitivityVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (existing, req) =>
    vec "edit_sensitivity" (levelName existing ++ "-" ++ levelName req)
      [("existingLevel", strJson (levelName existing)),
       ("requestedLevel", strJson (levelName req))]
      (objJson
        [("allowed", boolJson (canEditSensitivity existing req)),
         ("effectiveLevel", strJson (levelName (editedSensitivityLevel existing req)))])

example : editSensitivityVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

/-- Representative live-state configurations for unified pinned/recall snapshot replay eviction. -/
inductive SnapshotCase where
  | validPinnedPublic
  | validPinnedSecretToInternalOnly
  | pinnedUnpinned
  | deletedLive
  | archivedLive
  | pendingLive
  | editedHashMismatch
  | crossProjectDenied
  | incognitoSession
  | overWatermarkSecretToExternal
  | overWatermarkConfidentialToCloud
  | validRecallInternalToCloud
  deriving DecidableEq

instance : FiniteDomain SnapshotCase where
  all := [.validPinnedPublic, .validPinnedSecretToInternalOnly, .pinnedUnpinned,
          .deletedLive, .archivedLive, .pendingLive, .editedHashMismatch,
          .crossProjectDenied, .incognitoSession, .overWatermarkSecretToExternal,
          .overWatermarkConfidentialToCloud, .validRecallInternalToCloud]
  complete := by intro c; cases c <;> simp

def snapCaseName : SnapshotCase → String
  | .validPinnedPublic => "valid_pinned_public"
  | .validPinnedSecretToInternalOnly => "valid_pinned_secret_internal_only"
  | .pinnedUnpinned => "pinned_unpinned"
  | .deletedLive => "deleted_live"
  | .archivedLive => "archived_live"
  | .pendingLive => "pending_live"
  | .editedHashMismatch => "edited_hash_mismatch"
  | .crossProjectDenied => "cross_project_denied"
  | .incognitoSession => "incognito_session"
  | .overWatermarkSecretToExternal => "over_watermark_secret_to_external"
  | .overWatermarkConfidentialToCloud => "over_watermark_confidential_to_cloud"
  | .validRecallInternalToCloud => "valid_recall_internal_to_cloud"

def snapCaseItem (kind : SnapshotKind) : SnapshotCase → SnapshotReplayCheck
  | .validPinnedPublic =>
    ⟨kind, false, true, true, .active, true, true, .l0Public, .l0Public⟩
  | .validPinnedSecretToInternalOnly =>
    ⟨kind, false, true, true, .active, true, true, .l3Secret, .l3Secret⟩
  | .pinnedUnpinned =>
    ⟨kind, false, true, true, .active, false, true, .l0Public, .l3Secret⟩
  | .deletedLive =>
    ⟨kind, false, true, false, .active, true, true, .l0Public, .l3Secret⟩
  | .archivedLive =>
    ⟨kind, false, true, true, .archivedSuperseded, true, true, .l0Public, .l3Secret⟩
  | .pendingLive =>
    ⟨kind, false, true, true, .pendingCandidate, true, true, .l0Public, .l3Secret⟩
  | .editedHashMismatch =>
    ⟨kind, false, true, true, .active, true, false, .l0Public, .l3Secret⟩
  | .crossProjectDenied =>
    ⟨kind, false, false, true, .active, true, true, .l0Public, .l3Secret⟩
  | .incognitoSession =>
    ⟨kind, true, true, true, .active, true, true, .l0Public, .l3Secret⟩
  | .overWatermarkSecretToExternal =>
    ⟨kind, false, true, true, .active, true, true, .l3Secret, .l0Public⟩
  | .overWatermarkConfidentialToCloud =>
    ⟨kind, false, true, true, .active, true, true, .l2Confidential, .l1Internal⟩
  | .validRecallInternalToCloud =>
    ⟨kind, false, true, true, .active, false, true, .l1Internal, .l1Internal⟩

def snapshotReplayVectors : List String :=
  exhaustiveVectors (α := InjectionMode × SnapshotKind × SnapshotCase) fun (mode, kind, sc) =>
    let item := snapCaseItem kind sc
    vec "snapshot_replay"
      (String.intercalate "-" [modeName mode, snapKindName kind, snapCaseName sc])
      [("mode", strJson (modeName mode)),
       ("kind", strJson (snapKindName item.kind)),
       ("incognito", boolJson item.incognito),
       ("partitionAllowed", boolJson item.partitionAllowed),
       ("existsLive", boolJson item.existsLive),
       ("liveStatus", strJson (statusName item.liveStatus)),
       ("livePinned", boolJson item.livePinned),
       ("hashMatches", boolJson item.hashMatches),
       ("liveLevel", strJson (levelName item.liveLevel)),
       ("targetModelMaxLevel", strJson (levelName item.targetModelMaxLevel))]
      (boolJson (canReplaySnapshotItem mode item))

example : snapshotReplayVectors.length = exhaustiveCard (InjectionMode × SnapshotKind × SnapshotCase) :=
  exhaustiveVectors_length _

def coldPayloadCountVectors : List String :=
  exhaustiveVectors (α := InjectionMode) fun mode =>
    let payload : TurnMemoryPayload :=
      { replayedSnapshots := [snapCaseItem .pinned .validPinnedPublic, snapCaseItem .recall .validRecallInternalToCloud]
        newPinnedStatuses := [.active, .pendingCandidate]
        newRecallStatuses := [.active, .archivedSuperseded]
        pendingCandidateCount := 5 }
    vec "cold_payload_count" (modeName mode)
      [("mode", strJson (modeName mode)),
       ("replayedValidCount", natJson (replaySnapshotList mode payload.replayedSnapshots).length),
       ("newPinnedActiveCount", natJson 1),
       ("newRecallActiveCount", natJson 1),
       ("pendingCandidateCount", natJson payload.pendingCandidateCount)]
      (natJson (projectPayloadMemoryCount mode payload))

example : coldPayloadCountVectors.length = exhaustiveCard InjectionMode :=
  exhaustiveVectors_length _

def embeddingWriteVectors : List String :=
  exhaustiveVectors (α := MemoryStatus × SensLevel × SensLevel) fun (st, memLvl, embMax) =>
    vec "embedding_write"
      (String.intercalate "-" [statusName st, levelName memLvl, levelName embMax])
      [("memoryStatus", strJson (statusName st)),
       ("memoryLevel", strJson (levelName memLvl)),
       ("embeddingMaxLevel", strJson (levelName embMax))]
      (boolJson (canEgressEmbeddingWrite st memLvl embMax))

example : embeddingWriteVectors.length = exhaustiveCard (MemoryStatus × SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def embeddingQueryVectors : List String :=
  exhaustiveVectors (α := (SensLevel × SensLevel) × (SensLevel × SensLevel)) fun
    ((sess, inp), (att, embMax)) =>
      vec "embedding_query"
        (String.intercalate "-" [levelName sess, levelName inp, levelName att, levelName embMax])
        [("sessionLevel", strJson (levelName sess)),
         ("userInputLevel", strJson (levelName inp)),
         ("maxAttachmentLevel", strJson (levelName att)),
         ("embeddingMaxLevel", strJson (levelName embMax))]
        (boolJson (canEgressEmbeddingQuery sess inp att embMax))

example : embeddingQueryVectors.length =
    exhaustiveCard ((SensLevel × SensLevel) × (SensLevel × SensLevel)) :=
  exhaustiveVectors_length _

def pastSessionVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × SensLevel × SensLevel) fun (inc, partOk, wm, tgtMax) =>
    vec "past_session"
      (String.intercalate "-" [boolJson inc, boolJson partOk, levelName wm, levelName tgtMax])
      [("targetIncognito", boolJson inc),
       ("partitionAllowed", boolJson partOk),
       ("sessionWatermark", strJson (levelName wm)),
       ("targetModelMaxLevel", strJson (levelName tgtMax))]
      (boolJson (canReturnPastSession inc partOk wm tgtMax))

example : pastSessionVectors.length = exhaustiveCard (Bool × Bool × SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def pastSessionWatermarkSamples : List (String × SensLevel × List SensLevel) :=
  [ ("no-matches-stays-public", .l0Public, []),
    ("no-matches-keeps-secret", .l3Secret, []),
    ("public-hits-secret", .l0Public, [.l0Public, .l3Secret]),
    ("internal-hits-confidential", .l1Internal, [.l2Confidential]),
    ("secret-hits-public-stays-secret", .l3Secret, [.l0Public, .l1Internal]),
    ("public-hits-multiple", .l0Public, [.l1Internal, .l2Confidential, .l0Public]) ]

def pastSessionWatermarkVectors : List String :=
  pastSessionWatermarkSamples.map fun (name, cur, matched) =>
    vec "past_session_watermark" name
      [("currentWatermark", strJson (levelName cur)),
       ("matchedLevels", listJson (fun l => strJson (levelName l)) matched)]
      (strJson (levelName (pastSessionSearchWatermark cur matched)))

def consolidationEligibleVectors : List String :=
  exhaustiveVectors (α := MemoryStatus × Bool) fun (st, pin) =>
    vec "consolidation_eligible" (statusName st ++ "-" ++ boolJson pin)
      [("status", strJson (statusName st)),
       ("pinned", boolJson pin)]
      (boolJson (isConsolidationEligible st pin))

example : consolidationEligibleVectors.length = exhaustiveCard (MemoryStatus × Bool) :=
  exhaustiveVectors_length _

def clusterSamples : List (String × List SensLevel) :=
  [ ("empty", []),
    ("single-public", [.l0Public]),
    ("single-secret", [.l3Secret]),
    ("pub-conf", [.l0Public, .l2Confidential]),
    ("conf-pub", [.l2Confidential, .l0Public]),
    ("pub-int-sec", [.l0Public, .l1Internal, .l3Secret]),
    ("int-int", [.l1Internal, .l1Internal]),
    ("sec-conf-pub", [.l3Secret, .l2Confidential, .l0Public]) ]

def clusterMaxVectors : List String :=
  clusterSamples.map fun (name, ls) =>
    vec "cluster_max" name
      [("sourceLevels", listJson (fun l => strJson (levelName l)) ls)]
      (optLevelJson (clusterMaxSensitivity ls))

def pSrvA : MemoryPartition := ⟨.server, "t-1", "app-a", "u-1", .global⟩
def pSrvB : MemoryPartition := ⟨.server, "t-1", "app-b", "u-1", .global⟩
def pDeskA : MemoryPartition := ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-a"⟩
def pDeskB : MemoryPartition := ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .project "proj-b"⟩
def pDeskG : MemoryPartition := ⟨.desktop, "local-desktop", "desktop-workbench", "p-1", .global⟩

def consolidateClusterSamples :
    List (String × MemoryPartition × MemoryPartition × Bool × List ConsolidationMember × Bool × SensLevel) :=
  [ ("rule-dedup-pub-conf", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .active, false, .l2Confidential⟩], false, .l0Public),
    ("model-allow-conf-to-secret", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .active, false, .l2Confidential⟩], true, .l3Secret),
    ("model-deny-conf-to-cloud", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .active, false, .l2Confidential⟩], true, .l1Internal),
    ("model-deny-secret-to-external", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l3Secret⟩, ⟨pSrvA, .active, false, .l0Public⟩], true, .l0Public),
    ("deny-cross-client-member", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvB, .active, false, .l0Public⟩], false, .l3Secret),
    ("deny-cross-project-member", pDeskA, pDeskA, false,
      [⟨pDeskA, .active, false, .l0Public⟩, ⟨pDeskB, .active, false, .l0Public⟩], false, .l3Secret),
    ("deny-desktop-global-project-mix", pDeskA, pDeskA, false,
      [⟨pDeskA, .active, false, .l0Public⟩, ⟨pDeskG, .active, false, .l0Public⟩], false, .l3Secret),
    ("deny-pinned-member", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .active, true, .l0Public⟩], false, .l3Secret),
    ("deny-pending-member", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .pendingCandidate, false, .l0Public⟩], false, .l3Secret),
    ("deny-archived-member", pSrvA, pSrvA, false,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .archivedSuperseded, false, .l0Public⟩], false, .l3Secret),
    ("deny-incognito-consolidate", pSrvA, pSrvA, true,
      [⟨pSrvA, .active, false, .l0Public⟩, ⟨pSrvA, .active, false, .l0Public⟩], false, .l3Secret),
    ("deny-empty-cluster", pSrvA, pSrvA, false, [], false, .l3Secret),
    ("model-allow-pub-to-external", pDeskA, pDeskA, false,
      [⟨pDeskA, .active, false, .l0Public⟩, ⟨pDeskA, .active, false, .l0Public⟩], true, .l0Public) ]

def consolidateClusterVectors : List String :=
  consolidateClusterSamples.map fun (name, actor, target, inc, members, usesModel, modelMax) =>
    vec "consolidate_cluster" name
      [("actor", partitionJson actor),
       ("target", partitionJson target),
       ("incognito", boolJson inc),
       ("members", listJson memberJson members),
       ("usesModel", boolJson usesModel),
       ("modelMaxLevel", strJson (levelName modelMax))]
      (boolJson (canConsolidateCluster actor target inc members usesModel modelMax))

def restoreBatchVectors : List String :=
  exhaustiveVectors (α := MemoryStatus × Bool × Bool) fun (st, modified, confirmed) =>
    vec "restore_batch"
      (String.intercalate "-" [statusName st, boolJson modified, boolJson confirmed])
      [("mergedStatus", strJson (statusName st)),
       ("mergedManuallyModifiedOrDeleted", boolJson modified),
       ("userConfirmedDiff", boolJson confirmed)]
      (boolJson (canRestoreBatch st modified confirmed))

example : restoreBatchVectors.length = exhaustiveCard (MemoryStatus × Bool × Bool) :=
  exhaustiveVectors_length _

def sampleTables : PartitionedMemoryTables :=
  { active :=
      [ ⟨"mem_merged", "t-1", "u-1", none⟩,
        ⟨"mem_keep_u1", "t-1", "u-1", none⟩,
        ⟨"mem_other_u2", "t-1", "u-2", none⟩ ]
    candidates :=
      [ ⟨"cand_u1", "t-1", "u-1", none⟩,
        ⟨"cand_u2", "t-1", "u-2", none⟩ ]
    archive :=
      [ ⟨"arch_s1", "t-1", "u-1", some "mem_merged"⟩,
        ⟨"arch_s2", "t-1", "u-1", some "mem_merged"⟩,
        ⟨"arch_other_u1", "t-1", "u-1", some "mem_keep_u1"⟩,
        ⟨"arch_u2", "t-1", "u-2", some "mem_other_u2"⟩ ]
    vectors :=
      [ ⟨"mem_merged", "t-1", "u-1", none⟩,
        ⟨"arch_s1", "t-1", "u-1", none⟩,
        ⟨"mem_keep_u1", "t-1", "u-1", none⟩,
        ⟨"mem_other_u2", "t-1", "u-2", none⟩ ] }

/-- Deliberately put A before B. A one-pass filter cannot see that C also replaces A.
Use a stale candidate and vector to check the same closure across tables. -/
def multiBatch : PartitionedMemoryTables :=
  { active := [⟨"C", "t", "u", none⟩, ⟨"keep", "t", "u", none⟩]
    candidates := [⟨"A", "t", "u", none⟩, ⟨"candidate", "t", "u", none⟩]
    archive := [⟨"A", "t", "u", some "B"⟩, ⟨"B", "t", "u", some "C"⟩,
                ⟨"sibling", "t", "u", some "B"⟩, ⟨"unrelated", "t", "u", some "keep"⟩]
    vectors := [⟨"A", "t", "u", none⟩, ⟨"B", "t", "u", none⟩, ⟨"keep", "t", "u", none⟩] }

def cyclicArchive : PartitionedMemoryTables :=
  { multiBatch with archive := ⟨"C", "t", "u", some "A"⟩ :: multiBatch.archive }

def purgeCascadeVectors : List String :=
  [ ("delete-two-hop-and-sibling", "C", multiBatch),
    ("delete-chain-middle-keeps-parent", "B", multiBatch),
    ("delete-cycle-halts", "C", cyclicArchive),
    ("delete-unrelated-keeps-cycle", "keep", cyclicArchive),
    ("delete-merged-cascades-archive", "mem_merged", sampleTables),
    ("delete-single-keeps-others", "mem_keep_u1", sampleTables),
    ("delete-candidate-only", "cand_u1", sampleTables),
    ("delete-missing-noop", "mem_absent", sampleTables) ].map fun (name, targetId, tables) =>
      vec "purge_memory_cascade" name
        [("targetId", strJson targetId),
         ("tables", tablesJson tables)]
        (tablesIdsJson (purgeMemoryWithArchiveCascade targetId tables))

def purgeAccountVectors : List String :=
  [ ("offboard-u1-preserves-u2", "t-1", "u-1", sampleTables),
    ("offboard-u2-preserves-u1", "t-1", "u-2", sampleTables),
    ("offboard-other-tenant-noop", "t-2", "u-1", sampleTables) ].map fun (name, tId, aId, tables) =>
      vec "purge_account_partition" name
        [("targetTenant", strJson tId),
         ("targetAccount", strJson aId),
         ("tables", tablesJson tables)]
        (tablesIdsJson (purgeAccountPartition tId aId tables))

def vectorFile : VectorFile :=
  { fileName := "memory-policy-vectors.json"
    vectors := partitionAccessVectors ++ directSaveVectors ++ proposeCandidateVectors ++
      statusInjectableVectors ++ promoteCandidateVectors ++ ignoreCandidateVectors ++
      promotedLevelVectors ++ editSensitivityVectors ++ snapshotReplayVectors ++
      coldPayloadCountVectors ++ embeddingWriteVectors ++ embeddingQueryVectors ++
      pastSessionVectors ++ pastSessionWatermarkVectors ++ consolidationEligibleVectors ++
      clusterMaxVectors ++ consolidateClusterVectors ++ restoreBatchVectors ++
      purgeCascadeVectors ++ purgeAccountVectors }

end Formal.MemoryPolicy
