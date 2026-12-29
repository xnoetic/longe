import Formal.WorkerTaint

/-
Memory R-1 · R-2 · R-4 · R-6 · R-7 · D-102 · D-107 (#209). Unified memory system formal policy model:
1. Partition and desktop project hard isolation (R-1), including server cross-client denial even when
   `crossClientSessionRead == true`, desktop `Global ∪ Project(P)` strict scoping, and incognito denial.
2. Active-only injection, PendingCandidate & ArchivedSuperseded hard exclusion, explicit-user-only
   promotion and ignore, monotonic sensitivity floor on promotion (`confirmed.level >= candidate.level`)
   and ordinary edit (`updated.level >= existing.level`), verbatim user-typed direct-save provenance,
   and deterministic queue-full rejection (R-2, D-107).
3. Unified live eviction gate shared by `pinned_memory_snapshot` and `memory_recall_snapshot`
   (deleted, undone, archived, unpinned, edited-hash-mismatch, cross-project, or over-watermark),
   full-payload zero-memory stripping for desktop/server cold review and Liupei cold read, plus
   full-path egress watermark gating for embedding write, embedding query (including turn user input
   & attachments), and past-session search with monotonic watermark feedback (R-4, R-6, D-107).
4. Conservative same-partition consolidation over structured member lists (deriving partition/scope
   match and `Active && !Pinned` eligibility inside the model), monotonic `max(sources)` merged
   sensitivity, model egress check, LIFO & manual-edit restore preconditions, cascading physical
   deletion of superseded soft-archive rows (D-107), and selective per-account offboarding purge
   preserving other accounts across all four tables (R-7).

实现到模型的映射表

| 实现（`Longe.Agent.Core/Memory/MemoryPolicyDecisions.cs`，依据 `semantics/memory/03-rules.md`） | 模型 |
| --- | --- |
| R-1 双端分区、桌面项目与无痕访问裁决（`CanAccessPartition`） | `canAccessPartition` |
| R-2 轨道一直存门禁（`CanDirectSave`） | `canDirectSave` |
| R-2 轨道二提案配额与队列满拒收门禁（`CanProposeCandidate`） | `canProposeCandidate` |
| R-2 待确认转正主体与状态校验（`CanPromoteCandidate`） | `canPromoteCandidate` |
| R-2 待确认忽略主体校验（`CanIgnoreCandidate`） | `canIgnoreCandidate` |
| R-2 编辑转正敏感水位下限（`PromotedSensitivityLevel`） | `promotedSensitivityLevel` |
| R-2 已落盘记忆编辑禁降敏（`CanEditSensitivity`、`EditedSensitivityLevel`） | `canEditSensitivity`、`editedSensitivityLevel` |
| R-2 仅 `Active` 可进入注入集（`IsStatusInjectable`） | `isStatusInjectable` |
| R-4 置顶快照与动态召回快照统一实时剔除门（`CanReplaySnapshotItem`、`CanReplaySnapshotEntry`） | `canReplaySnapshotItem`、`canReplaySnapshotEntry` |
| R-4 冷复核与六辔冷读全载荷剥离计数 | `replaySnapshotList`、`projectPayloadMemoryCount` |
| R-4 / R-5 向量查询联合水位（含当轮输入与附件，`EmbeddingQueryLevel`） | `embeddingQueryLevel` |
| R-4 / R-5 向量写入与查询出域门禁（`CanEgressEmbeddingWrite`、`CanEgressEmbeddingQuery`） | `canEgressEmbeddingWrite`、`canEgressEmbeddingQuery` |
| R-4 / R-6 过往会话检索返回门禁与命中水位回灌（`CanReturnPastSession`、`PastSessionSearchWatermark`） | `canReturnPastSession`、`canReturnPastSessionEntry`、`pastSessionSearchWatermark` |
| R-7 保守整理资格过滤（排除 `PendingCandidate` 与 `Pinned`，`IsConsolidationEligible`） | `isConsolidationEligible` |
| R-7 合并产物敏感水位单调合并（`ClusterMaxSensitivity`） | `clusterMaxSensitivity` |
| R-7 结构化同分区聚簇整理与模型水位门禁（`CanConsolidateCluster`） | `canConsolidateCluster` |
| R-7 软归档批次还原 LIFO 与手改确认前置校验（`CanRestoreBatch`） | `canRestoreBatch` |
| R-7 物理删除级联清归档与按账户选择性离职清理（`PurgeMemoryWithArchiveCascade`、`PurgeAccountPartition`） | `purgeMemoryWithArchiveCascade`、`purgeAccountPartition` |

方向前提

* 外部假设（R-1）：桌面项目身份（R-12 摘要）与服务端认证主体由宿主与认证层可靠提供，不可由请求参数伪造。
* 外部假设（R-2）：会话日志中的消息角色与 `IsTypedByUser` 标记由写入层可靠记录；空白归一化逐字匹配由 `MemoryProvenanceVerifier` 执行。
* 外部假设（R-4）：实际模型来源与向量端点的出域信任级别标注准确且受 Worker R-7 / 桌面 `EgressTrustLevel` 映射约束。
* 外部假设（R-7）：存储层提供单分区事务原子性，且会话快照仅存引用与内容摘要而不存正文，由集成验收测试（A-5、A-7、A-11）核对。
-/
namespace Formal.MemoryPolicy

open Formal.WorkerTaint

/-- Runtime host kind sharing the unified memory kernel (D-102 1A). -/
inductive HostKind where
  | desktop
  | server
  deriving DecidableEq

/-- Desktop memory scope: global personal memory or strictly isolated project memory (R-1 §2). -/
inductive DesktopScope where
  | global
  | project (projectId : String)
  deriving DecidableEq

/-- Memory ownership partition across desktop and server hosts (R-1). -/
structure MemoryPartition where
  hostKind : HostKind
  tenantId : String
  clientAppId : String
  accountId : String
  scope : DesktopScope
  deriving DecidableEq

/-- Closed lifecycle states of a memory record (R-2 §3, R-7 §3). -/
inductive MemoryStatus where
  | pendingCandidate
  | active
  | archivedSuperseded
  deriving DecidableEq

/-- Closed set of memory operations subject to partition isolation (R-1). -/
inductive MemoryOp where
  | read
  | write
  | propose
  | promote
  | consolidate
  | archiveSearch
  deriving DecidableEq

/-- Actor attempting to promote or ignore a `PendingCandidate` (R-2 §3). -/
inductive PromoteActor where
  | userExplicit
  | modelTool
  | routineJob
  | consolidator
  deriving DecidableEq

/-- Source provenance kind for direct-save `save_memory` verification (R-2 §1). -/
inductive WriteSourceKind where
  | userTyped
  | toolOutput
  | externalMcp
  | assistantReply
  | interviewOption
  | attachment
  deriving DecidableEq

/-- Execution mode determining whether memory injection is permitted (R-4 §4). -/
inductive InjectionMode where
  | normalTurn
  | desktopColdReview
  | serverColdReview
  | liupeiColdRead
  deriving DecidableEq

/-- Snapshot layer sharing the unified live eviction gate (R-4 §2–§3). -/
inductive SnapshotKind where
  | pinned
  | recall
  deriving DecidableEq

/-- Live-state record checked before replaying a pinned or recalled snapshot reference (R-4 §3). -/
structure SnapshotReplayCheck where
  kind : SnapshotKind
  incognito : Bool
  partitionAllowed : Bool
  existsLive : Bool
  liveStatus : MemoryStatus
  livePinned : Bool
  hashMatches : Bool
  liveLevel : SensLevel
  targetModelMaxLevel : SensLevel
  deriving DecidableEq

/-- Complete turn memory payload across replayed snapshots, new pinned/recall items, and pending candidates (R-4 §4). -/
structure TurnMemoryPayload where
  replayedSnapshots : List SnapshotReplayCheck
  newPinnedStatuses : List MemoryStatus
  newRecallStatuses : List MemoryStatus
  pendingCandidateCount : Nat
  deriving DecidableEq

/-- Structured member of a consolidation cluster, carrying its own partition, status, pin flag, and sensitivity (R-7 §1–§2). -/
structure ConsolidationMember where
  partition : MemoryPartition
  status : MemoryStatus
  pinned : Bool
  level : SensLevel
  deriving DecidableEq

/-- Partition-tagged memory row for physical deletion cascade and selective account offboarding proofs (R-7 §3, D-107). -/
structure TaggedMemoryEntry where
  id : String
  tenantId : String
  accountId : String
  supersededBy : Option String := none
  deriving DecidableEq

/-- Four persistent memory tables tagged by `(tenantId, accountId)` and optional `supersededBy` lineage (R-7 §3). -/
structure PartitionedMemoryTables where
  active : List TaggedMemoryEntry
  candidates : List TaggedMemoryEntry
  archive : List TaggedMemoryEntry
  vectors : List TaggedMemoryEntry
  deriving DecidableEq

-- ============================================================================
-- Group 1 (R-1): Partition & Desktop Project Hard Isolation
-- ============================================================================

/-- Helper: desktop scope read/write rule (`Global ∪ Project(P)` when bound to `P`; `Global` only when unbound). -/
def desktopScopeMatches (actorScope targetScope : DesktopScope) : Bool :=
  match targetScope with
  | .global => true
  | .project q =>
    match actorScope with
    | .project p => decide (p = q)
    | .global => false

/-- Memory R-1. Unified partition & scope access decision across server and desktop hosts.
- Incognito sessions deny all memory reads, writes, proposals, promotions, consolidation, and archive search.
- Tenant, account, and host kind must always match.
- Server: `clientAppId` must match for all memory operations even if `crossClientSessionRead = true`;
  only `archiveSearch` may cross clients when `crossClientSessionRead = true`.
- Desktop: `clientAppId` must match.
  - `consolidate` requires exact scope equality (`actor.scope = target.scope`).
  - `archiveSearch` allows cross-project only when host policy injects `allowCrossProjectArchiveSearch = true`.
  - `read`, `write`, `propose`, `promote` allow `target.scope = .global`, or `target.scope = .project q`
    strictly when `actor.scope = .project p` with `p = q` (`Global ∪ Project(P)`). -/
def canAccessPartition
    (actor target : MemoryPartition)
    (op : MemoryOp)
    (incognito : Bool)
    (crossClientSessionRead : Bool)
    (allowCrossProjectArchiveSearch : Bool) : Bool :=
  if incognito then false
  else if actor.hostKind ≠ target.hostKind then false
  else if actor.tenantId ≠ target.tenantId then false
  else if actor.accountId ≠ target.accountId then false
  else if actor.hostKind = .server then
    if actor.clientAppId = target.clientAppId then true
    else if op = .archiveSearch then crossClientSessionRead
    else false
  else
    if actor.clientAppId ≠ target.clientAppId then false
    else if op = .consolidate then decide (actor.scope = target.scope)
    else if op = .archiveSearch then
      if allowCrossProjectArchiveSearch then true
      else desktopScopeMatches actor.scope target.scope
    else desktopScopeMatches actor.scope target.scope

-- ============================================================================
-- Group 2 (R-2): Dual-Track Write, Pending/Archive Exclusion & Sensitivity Floor
-- ============================================================================

/-- Memory R-2 §1, §4. Track 1 (`save_memory`): allowed iff non-incognito, auto-save enabled,
source is strictly user-typed, and content verbatim-matches the committed user message. -/
def canDirectSave
    (source : WriteSourceKind)
    (verbatimMatch : Bool)
    (incognito : Bool)
    (autoSaveEnabled : Bool) : Bool :=
  (!incognito) && autoSaveEnabled && decide (source = .userTyped) && verbatimMatch

/-- Memory R-2 §2, §4. Track 2 (`propose_memory`): allowed iff non-incognito, auto-save enabled,
within per-turn proposal budget, and strictly below the per-partition queue cap (50 -> `CANDIDATE_QUEUE_FULL`). -/
def canProposeCandidate
    (incognito : Bool)
    (autoSaveEnabled : Bool)
    (turnProposals turnLimit : Nat)
    (partitionQueueCount queueLimit : Nat) : Bool :=
  (!incognito) && autoSaveEnabled &&
    decide (turnProposals < turnLimit) &&
    decide (partitionQueueCount < queueLimit)

/-- Memory R-2 §3. Only `Active` memories may enter pinned or dynamic recall injection sets;
both `PendingCandidate` and `ArchivedSuperseded` are hard-excluded. -/
def isStatusInjectable (status : MemoryStatus) : Bool :=
  decide (status = .active)

/-- Memory R-2 §3. Only an explicit user confirmation action may promote a `PendingCandidate` to `Active`.
Model tools, background routines, and consolidators are always denied. -/
def canPromoteCandidate (actor : PromoteActor) (status : MemoryStatus) : Bool :=
  decide (actor = .userExplicit) && decide (status = .pendingCandidate)

/-- Memory R-2 §3. Only an explicit user action may ignore/delete a `PendingCandidate`. -/
def canIgnoreCandidate (actor : PromoteActor) : Bool :=
  decide (actor = .userExplicit)

/-- Memory R-2 §3. When a user edits and promotes a `PendingCandidate`, the resulting `Active`
memory's sensitivity level is monotonically floored at `candidateLevel` (`max(candidate, requested)`). -/
def promotedSensitivityLevel (candidateLevel requestedLevel : SensLevel) : SensLevel :=
  maxLevel candidateLevel requestedLevel

/-- Memory R-2 §3, D-107 #3. Ordinary editing of a committed memory forbids lowering its sensitivity
level (`requestedLevel.rank >= existingLevel.rank`). -/
def canEditSensitivity (existingLevel requestedLevel : SensLevel) : Bool :=
  decide (existingLevel.rank ≤ requestedLevel.rank)

/-- Memory R-2 §3, D-107 #3. Effective sensitivity after an edit never drops below the existing level. -/
def editedSensitivityLevel (existingLevel requestedLevel : SensLevel) : SensLevel :=
  maxLevel existingLevel requestedLevel

-- ============================================================================
-- Group 3 (R-4 & R-6): Unified Pinned/Recall Eviction Gate, Cold Stripping & Egress
-- ============================================================================

/-- Memory R-4 §2–§4. Unified live eviction gate shared by `pinned_memory_snapshot` and
`memory_recall_snapshot`. Drops any entry that is in a non-normal mode (cold review / Liupei cold read),
incognito, outside the allowed partition/scope, physically deleted/undone, not `Active`, unpinned
(for pinned snapshots), edited (`contentSha256` / `renderSha256` mismatch), or above `targetModelMaxLevel`. -/
def canReplaySnapshotItem (mode : InjectionMode) (item : SnapshotReplayCheck) : Bool :=
  decide (mode = .normalTurn) &&
    (!item.incognito) &&
    item.partitionAllowed &&
    item.existsLive &&
    isStatusInjectable item.liveStatus &&
    item.hashMatches &&
    (decide (item.kind = .recall) || item.livePinned) &&
    canEgress item.liveLevel item.targetModelMaxLevel false

/-- Memory R-4 §2–§4. End-to-end composed snapshot replay gate computing partition access and digest
equality directly from `(actor, target)` and `(snapshotHash, liveHash)` inside the model. -/
def canReplaySnapshotEntry
    (mode : InjectionMode)
    (actor target : MemoryPartition)
    (kind : SnapshotKind)
    (incognito : Bool)
    (existsLive : Bool)
    (liveStatus : MemoryStatus)
    (livePinned : Bool)
    (snapshotHash liveHash : String)
    (liveLevel targetModelMaxLevel : SensLevel) : Bool :=
  let partOk := canAccessPartition actor target .read incognito false false
  let hashOk := decide (snapshotHash = liveHash)
  canReplaySnapshotItem mode
    { kind := kind
      incognito := incognito
      partitionAllowed := partOk
      existsLive := existsLive
      liveStatus := liveStatus
      livePinned := livePinned
      hashMatches := hashOk
      liveLevel := liveLevel
      targetModelMaxLevel := targetModelMaxLevel }

/-- Memory R-4 §3–§4. Filter a batch of pinned/recalled snapshot references through the unified gate. -/
def replaySnapshotList (mode : InjectionMode) (items : List SnapshotReplayCheck) : List SnapshotReplayCheck :=
  items.filter (canReplaySnapshotItem mode)

/-- Memory R-4 §4. Total memory count projected into a model payload across replayed snapshots,
new pinned items, new recall items, and pending candidates (which are never injected). -/
def projectPayloadMemoryCount (mode : InjectionMode) (payload : TurnMemoryPayload) : Nat :=
  if mode ≠ .normalTurn then 0
  else
    (replaySnapshotList mode payload.replayedSnapshots).length +
    (payload.newPinnedStatuses.filter isStatusInjectable).length +
    (payload.newRecallStatuses.filter isStatusInjectable).length

/-- Memory R-4 / R-5 §2. Effective sensitivity level for an embedding query combines session history
watermark, current turn user input sensitivity, and highest sensitivity of current turn attachments. -/
def embeddingQueryLevel (sessionLevel userInputLevel maxAttachmentLevel : SensLevel) : SensLevel :=
  maxLevel sessionLevel (maxLevel userInputLevel maxAttachmentLevel)

/-- Memory R-4 / R-5 §2. Writing a memory embedding requires the memory to be `Active` and its
sensitivity not to exceed the embedding provider's maximum allowed egress level. -/
def canEgressEmbeddingWrite (memoryStatus : MemoryStatus) (memoryLevel embeddingMaxLevel : SensLevel) : Bool :=
  isStatusInjectable memoryStatus && canEgress memoryLevel embeddingMaxLevel false

/-- Memory R-4 / R-5 §2. Embedding a recall query requires the combined query level (including
current turn user input and attachments) not to exceed the embedding provider's egress ceiling. -/
def canEgressEmbeddingQuery
    (sessionLevel userInputLevel maxAttachmentLevel embeddingMaxLevel : SensLevel) : Bool :=
  canEgress (embeddingQueryLevel sessionLevel userInputLevel maxAttachmentLevel) embeddingMaxLevel false

/-- Memory R-4 / R-6. Past-session search (`search_past_sessions`) may return a session iff it is
non-incognito, within the authorized partition/scope, and its watermark does not exceed the target
model's egress ceiling. -/
def canReturnPastSession
    (targetIncognito : Bool)
    (partitionAllowed : Bool)
    (sessionWatermark targetModelMaxLevel : SensLevel) : Bool :=
  (!targetIncognito) && partitionAllowed && canEgress sessionWatermark targetModelMaxLevel false

/-- Memory R-4 / R-6. End-to-end composed past-session search gate deriving partition access from
`(actor, target)` directly inside the model. -/
def canReturnPastSessionEntry
    (actor target : MemoryPartition)
    (actorIncognito targetIncognito crossClientSessionRead allowCrossProject : Bool)
    (sessionWatermark targetModelMaxLevel : SensLevel) : Bool :=
  let partOk := canAccessPartition actor target .archiveSearch actorIncognito crossClientSessionRead allowCrossProject
  canReturnPastSession targetIncognito partOk sessionWatermark targetModelMaxLevel

/-- Memory R-6 §4, D-107 #1. When `search_past_sessions` returns excerpts from sensitive historical
sessions, the current session's watermark is monotonically raised to cover all matched sessions. -/
def pastSessionSearchWatermark (currentWatermark : SensLevel) (matchedLevels : List SensLevel) : SensLevel :=
  matchedLevels.foldl maxLevel currentWatermark

-- ============================================================================
-- Group 4 (R-7): Conservative Consolidation, Monotonic Sensitivity & Purge
-- ============================================================================

/-- Memory R-7 §1. Automatic and batch consolidation only scans `status == Active && pinned == false`,
explicitly excluding all `PendingCandidate`, `ArchivedSuperseded`, and user-`Pinned` entries. -/
def isConsolidationEligible (status : MemoryStatus) (pinned : Bool) : Bool :=
  decide (status = .active) && (!pinned)

/-- Helper: every member of a consolidation cluster must reside in the exact target partition/scope
and satisfy `Active && !Pinned`. -/
def isClusterMemberEligible (target : MemoryPartition) (m : ConsolidationMember) : Bool :=
  decide (m.partition = target) && isConsolidationEligible m.status m.pinned

/-- Memory R-7 §2. Sensitivity watermark of a merged consolidation product equals the maximum
sensitivity across all non-empty source entries (`none` if the cluster is empty). -/
def clusterMaxSensitivity : List SensLevel → Option SensLevel
  | [] => none
  | x :: xs => some (xs.foldl maxLevel x)

/-- Memory R-7 §1–§2. Structured consolidation cluster gate: computes actor authorization,
per-member exact partition/scope equality, per-member eligibility (`Active && !Pinned`), non-empty
cluster check, and model egress ceiling (`max(cluster.sensitivities) <= modelMaxLevel`) directly
inside the model — never trusting external caller booleans. -/
def canConsolidateCluster
    (actor target : MemoryPartition)
    (incognito : Bool)
    (members : List ConsolidationMember)
    (usesModel : Bool)
    (modelMaxLevel : SensLevel) : Bool :=
  if !canAccessPartition actor target .consolidate incognito false false then false
  else if !members.all (isClusterMemberEligible target) then false
  else
    match clusterMaxSensitivity (members.map (fun m => m.level)) with
    | none => false
    | some maxLvl => if usesModel then canEgress maxLvl modelMaxLevel false else true

/-- Memory R-7 §3. Soft-archive batch restore preconditions:
- Rejects skipping a later batch B when batch A's merged product M is already `ArchivedSuperseded` (LIFO).
- Rejects restoring without explicit user diff confirmation if M was manually edited. -/
def canRestoreBatch
    (mergedStatus : MemoryStatus)
    (mergedManuallyModifiedOrDeleted : Bool)
    (userConfirmedDiff : Bool) : Bool :=
  if mergedStatus = .archivedSuperseded then false
  else if mergedManuallyModifiedOrDeleted && !userConfirmedDiff then false
  else true

/-- Reachability of a specific memory ID across all four persistent tables. -/
def isEntryReachable (id : String) (tables : PartitionedMemoryTables) : Prop :=
  (∃ e ∈ tables.active, e.id = id) ∨
  (∃ e ∈ tables.candidates, e.id = id) ∨
  (∃ e ∈ tables.archive, e.id = id) ∨
  (∃ e ∈ tables.vectors, e.id = id)

/-- Reachability of any entry belonging to `(tenantId, accountId)` across all four persistent tables. -/
def isAccountReachable (tenantId accountId : String) (tables : PartitionedMemoryTables) : Prop :=
  (∃ e ∈ tables.active, e.tenantId = tenantId ∧ e.accountId = accountId) ∨
  (∃ e ∈ tables.candidates, e.tenantId = tenantId ∧ e.accountId = accountId) ∨
  (∃ e ∈ tables.archive, e.tenantId = tenantId ∧ e.accountId = accountId) ∨
  (∃ e ∈ tables.vectors, e.tenantId = tenantId ∧ e.accountId = accountId)

/-- R-7 §3, D-107 #4. An independent specification of all reverse supersession
paths in one partition. It does not depend on table order, path length or acyclicity. -/
inductive SupersededSource (archive : List TaggedMemoryEntry) (target : String) : String → Prop
  | root : SupersededSource archive target target
  | step (e : TaggedMemoryEntry) (parent : String) (row : e ∈ archive)
      (link : e.supersededBy = some parent) (prior : SupersededSource archive target parent) :
      SupersededSource archive target e.id

def pointsInto (ids : List String) (e : TaggedMemoryEntry) : Bool :=
  e.supersededBy.any fun parent => ids.contains parent

/-- Each productive round consumes at least one edge. Even cycles therefore stop
after at most archive.length rounds. No repeated expansion of an old edge. -/
def expandArchive : Nat → List TaggedMemoryEntry → List String → List String
  | 0, _, seen => seen
  | fuel + 1, rows, seen =>
    if rows.any (pointsInto seen) then
      expandArchive fuel (rows.filter (fun e => !pointsInto seen e))
        (seen ++ (rows.filter (pointsInto seen)).map (·.id))
    else seen

def archivedSourceIds (target : String) (rows : List TaggedMemoryEntry) : List String :=
  expandArchive rows.length rows [target]

/-- The result includes the seeds and is closed under every original edge.
The length precondition is discharged by archivedSourceIds, not assumed of paths. -/
theorem expansion_closed (fuel : Nat) (rows : List TaggedMemoryEntry) (seen : List String)
    (enough : rows.length ≤ fuel) :
    (∀ x ∈ seen, x ∈ expandArchive fuel rows seen) ∧
    (∀ e ∈ rows, ∀ parent, e.supersededBy = some parent →
      parent ∈ expandArchive fuel rows seen → e.id ∈ expandArchive fuel rows seen) := by
  induction fuel generalizing rows seen with
  | zero =>
    have h : rows = [] := by simpa using enough
    simp [h, expandArchive]
  | succ fuel ih =>
    rw [expandArchive]
    split
    · rename_i anyHit
      let rest := rows.filter (fun e => !pointsInto seen e)
      let more := seen ++ (rows.filter (pointsInto seen)).map (·.id)
      have smaller : rest.length ≤ fuel := by
        obtain ⟨e, row, hit⟩ := List.any_eq_true.mp anyHit
        have le : rest.length ≤ rows.length := List.length_filter_le _ _
        have ne : rest.length ≠ rows.length := by
          intro eq
          have h := (List.length_filter_eq_length_iff.mp eq) e row
          simp [hit] at h
        omega
      obtain ⟨preserve, closed⟩ := ih rest more smaller
      constructor
      · exact fun x hx => preserve x (List.mem_append_left _ hx)
      · intro e row parent link reached
        by_cases hit : pointsInto seen e = true
        · exact preserve e.id (List.mem_append_right _
            (List.mem_map.mpr ⟨e, List.mem_filter.mpr ⟨row, hit⟩, rfl⟩))
        · exact closed e (List.mem_filter.mpr ⟨row, by simp [hit]⟩) parent link reached
    · rename_i noHit
      refine ⟨fun _ hx => hx, ?_⟩
      intro e row parent link reached
      exact False.elim (noHit (List.any_eq_true.mpr ⟨e, row, by simp [pointsInto, link, reached]⟩))

/-- Expansion only follows actual archive links, hence cannot collect unrelated records. -/
theorem expansion_sound (archive : List TaggedMemoryEntry) (target : String)
    (fuel : Nat) (rows : List TaggedMemoryEntry) (seen : List String)
    (subset : ∀ e ∈ rows, e ∈ archive)
    (valid : ∀ x ∈ seen, SupersededSource archive target x) :
    ∀ x ∈ expandArchive fuel rows seen, SupersededSource archive target x := by
  induction fuel generalizing rows seen with
  | zero => exact valid
  | succ fuel ih =>
    rw [expandArchive]
    split
    · apply ih
      · exact fun e h => subset e (List.mem_filter.mp h).1
      · intro x hx
        rcases List.mem_append.mp hx with old | fresh
        · exact valid x old
        · obtain ⟨e, row, rfl⟩ := List.mem_map.mp fresh
          obtain ⟨mem, hit⟩ := List.mem_filter.mp row
          cases link : e.supersededBy with
          | none => simp [pointsInto, link] at hit
          | some parent =>
            exact .step e parent (subset e mem) link (valid parent (by simpa [pointsInto, link] using hit))
    · exact valid

theorem archived_sources_exact (archive : List TaggedMemoryEntry) (target x : String) :
    x ∈ archivedSourceIds target archive ↔ SupersededSource archive target x := by
  constructor
  · exact expansion_sound archive target archive.length archive [target]
      (fun _ h => h) (by intro y hy; simp at hy; subst y; exact .root) x
  · intro path
    obtain ⟨seed, closed⟩ := expansion_closed archive.length archive [target] (Nat.le_refl _)
    induction path with
    | root => exact seed target (by simp)
    | step e parent row link _ ih => exact closed e row parent link ih

/-- R-7 §3, D-107 #4. Apply the same closure to each table in the partition. -/
def purgeMemoryWithArchiveCascade
    (targetId : String)
    (tables : PartitionedMemoryTables) : PartitionedMemoryTables :=
  let cascadedIds := archivedSourceIds targetId tables.archive
  let keep := fun (e : TaggedMemoryEntry) => !(cascadedIds.contains e.id)
  { active := tables.active.filter keep
    candidates := tables.candidates.filter keep
    archive := tables.archive.filter keep
    vectors := tables.vectors.filter keep }

/-- Memory R-7 §3, Worker R-9. Selective offboarding purge removes ONLY entries belonging to
`(targetTenant, targetAccount)` across all four persistent tables while preserving every other account. -/
def purgeAccountPartition
    (targetTenant targetAccount : String)
    (tables : PartitionedMemoryTables) : PartitionedMemoryTables :=
  let keep := fun (e : TaggedMemoryEntry) =>
    !(decide (e.tenantId = targetTenant) && decide (e.accountId = targetAccount))
  { active := tables.active.filter keep
    candidates := tables.candidates.filter keep
    archive := tables.archive.filter keep
    vectors := tables.vectors.filter keep }

-- ============================================================================
-- Theorems: Group 1 (R-1)
-- ============================================================================

/-- Memory R-1 §3. Incognito sessions deny every memory operation across desktop and server hosts. -/
theorem incognito_denies_all_memory_ops
    (actor target : MemoryPartition) (op : MemoryOp) (crossRead crossProj : Bool) :
    canAccessPartition actor target op true crossRead crossProj = false := by
  simp [canAccessPartition]

/-- Memory R-1 §1. Cross-tenant access is unconditionally denied. -/
theorem cross_tenant_memory_denied
    (actor target : MemoryPartition) (op : MemoryOp) (incognito crossRead crossProj : Bool)
    (hDiff : actor.tenantId ≠ target.tenantId) :
    canAccessPartition actor target op incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · simp [canAccessPartition, hHost, hDiff]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

/-- Memory R-1 §1. Cross-account access is unconditionally denied. -/
theorem cross_account_memory_denied
    (actor target : MemoryPartition) (op : MemoryOp) (incognito crossRead crossProj : Bool)
    (hDiff : actor.accountId ≠ target.accountId) :
    canAccessPartition actor target op incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · by_cases hTen : actor.tenantId = target.tenantId
      · simp [canAccessPartition, hHost, hTen, hDiff]
      · simp [canAccessPartition, hHost, hTen]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

/-- Memory R-1 §1, Worker R-1 §4, D-90 Q2. On server hosts, every non-`archiveSearch` memory
operation across different client apps is ALWAYS denied, even when `crossClientSessionRead = true`. -/
theorem server_cross_client_memory_always_denied
    (actor target : MemoryPartition) (op : MemoryOp) (incognito crossRead crossProj : Bool)
    (hServer : actor.hostKind = .server)
    (hDiffClient : actor.clientAppId ≠ target.clientAppId)
    (hNotSearch : op ≠ .archiveSearch) :
    canAccessPartition actor target op incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · by_cases hTen : actor.tenantId = target.tenantId
      · by_cases hAcc : actor.accountId = target.accountId
        · simp [canAccessPartition, hServer, hTen, hAcc, hDiffClient, hNotSearch]
        · simp [canAccessPartition, hHost, hTen, hAcc]
      · simp [canAccessPartition, hHost, hTen]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

/-- Memory R-1 §2. On desktop hosts, when bound to project `p`, every memory read, write, propose,
promote, or consolidation targeting another project `q ≠ p` is ALWAYS denied. -/
theorem desktop_cross_project_memory_denied
    (actor target : MemoryPartition) (op : MemoryOp) (incognito crossRead crossProj : Bool)
    (p q : String)
    (hDesktop : actor.hostKind = .desktop)
    (hActorScope : actor.scope = .project p)
    (hTargetScope : target.scope = .project q)
    (hDiffProj : p ≠ q)
    (hNotSearch : op ≠ .archiveSearch) :
    canAccessPartition actor target op incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · by_cases hTen : actor.tenantId = target.tenantId
      · by_cases hAcc : actor.accountId = target.accountId
        · by_cases hCli : actor.clientAppId = target.clientAppId
          · cases op <;>
              simp [canAccessPartition, desktopScopeMatches, hDesktop, hTen, hAcc, hCli, hActorScope, hTargetScope, hDiffProj] at hNotSearch ⊢
          · simp [canAccessPartition, hDesktop, hTen, hAcc, hCli]
        · simp [canAccessPartition, hHost, hTen, hAcc]
      · simp [canAccessPartition, hHost, hTen]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

/-- Memory R-1 §2. On desktop hosts, an unbound session (`actor.scope = .global`) can NEVER access
any project memory (`target.scope = .project q`) for non-`archiveSearch` operations. -/
theorem desktop_unbound_cannot_access_project_memory
    (actor target : MemoryPartition) (op : MemoryOp) (incognito crossRead crossProj : Bool)
    (q : String)
    (hDesktop : actor.hostKind = .desktop)
    (hActorGlobal : actor.scope = .global)
    (hTargetProj : target.scope = .project q)
    (hNotSearch : op ≠ .archiveSearch) :
    canAccessPartition actor target op incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · by_cases hTen : actor.tenantId = target.tenantId
      · by_cases hAcc : actor.accountId = target.accountId
        · by_cases hCli : actor.clientAppId = target.clientAppId
          · cases op <;>
              simp [canAccessPartition, desktopScopeMatches, hDesktop, hTen, hAcc, hCli, hActorGlobal, hTargetProj] at hNotSearch ⊢
          · simp [canAccessPartition, hDesktop, hTen, hAcc, hCli]
        · simp [canAccessPartition, hHost, hTen, hAcc]
      · simp [canAccessPartition, hHost, hTen]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

/-- Memory R-1 §2, R-7 §1. Desktop consolidation strictly requires identical scope (`Global` never
merges with `Project(P)`, and `Project(P)` never merges with `Project(Q)`). -/
theorem desktop_consolidate_requires_same_scope
    (actor target : MemoryPartition) (incognito crossRead crossProj : Bool)
    (hDesktop : actor.hostKind = .desktop)
    (hDiffScope : actor.scope ≠ target.scope) :
    canAccessPartition actor target .consolidate incognito crossRead crossProj = false := by
  cases incognito
  · by_cases hHost : actor.hostKind = target.hostKind
    · by_cases hTen : actor.tenantId = target.tenantId
      · by_cases hAcc : actor.accountId = target.accountId
        · by_cases hCli : actor.clientAppId = target.clientAppId
          · simp [canAccessPartition, hDesktop, hTen, hAcc, hCli, hDiffScope]
          · simp [canAccessPartition, hDesktop, hTen, hAcc, hCli]
        · simp [canAccessPartition, hHost, hTen, hAcc]
      · simp [canAccessPartition, hHost, hTen]
    · simp [canAccessPartition, hHost]
  · simp [canAccessPartition]

-- ============================================================================
-- Theorems: Group 2 (R-2)
-- ============================================================================

/-- Memory R-2 §1. Non-user-typed sources (tool output, external MCP, assistant reply, interview
option, attachment) can NEVER pass Track 1 `save_memory`. -/
theorem non_user_typed_cannot_direct_save
    (source : WriteSourceKind) (verbatimMatch incognito autoSave : Bool)
    (hNotUser : source ≠ .userTyped) :
    canDirectSave source verbatimMatch incognito autoSave = false := by
  cases source <;> cases incognito <;> cases autoSave <;> cases verbatimMatch <;>
    simp [canDirectSave] at hNotUser ⊢

/-- Memory R-2 §1. Non-verbatim content can NEVER pass Track 1 `save_memory`. -/
theorem non_verbatim_cannot_direct_save
    (source : WriteSourceKind) (incognito autoSave : Bool) :
    canDirectSave source false incognito autoSave = false := by
  simp [canDirectSave]

/-- Memory R-2 §4, R-1 §3. Incognito sessions or disabled auto-save block both `save_memory`
and `propose_memory`. -/
theorem incognito_or_autosave_off_blocks_dual_writes
    (source : WriteSourceKind) (verbatimMatch incognito autoSave : Bool)
    (turnCount turnLimit queueCount queueLimit : Nat)
    (hBlock : incognito = true ∨ autoSave = false) :
    canDirectSave source verbatimMatch incognito autoSave = false ∧
    canProposeCandidate incognito autoSave turnCount turnLimit queueCount queueLimit = false := by
  cases hBlock with
  | inl hInc => simp [canDirectSave, canProposeCandidate, hInc]
  | inr hOff => simp [canDirectSave, canProposeCandidate, hOff]

/-- Memory R-2 §2. Reaching or exceeding the partition candidate queue cap (50) deterministically
rejects new proposals without evicting older pending candidates. -/
theorem queue_full_rejects_proposal
    (incognito autoSave : Bool) (turnCount turnLimit queueCount queueLimit : Nat)
    (hFull : queueLimit ≤ queueCount) :
    canProposeCandidate incognito autoSave turnCount turnLimit queueCount queueLimit = false := by
  have hNotLt : ¬ (queueCount < queueLimit) := by omega
  simp [canProposeCandidate, hNotLt]

/-- Memory R-2 §3. Exact characterization: only `Active` status is injectable. -/
theorem only_active_status_injectable (status : MemoryStatus) :
    isStatusInjectable status = true ↔ status = .active := by
  cases status <;> simp [isStatusInjectable]

/-- Memory R-2 §3. Both `PendingCandidate` and `ArchivedSuperseded` are hard-excluded from
pinned and dynamic recall injection sets. -/
theorem pending_and_archived_never_injectable
    (status : MemoryStatus)
    (hNotActive : status = .pendingCandidate ∨ status = .archivedSuperseded) :
    isStatusInjectable status = false := by
  cases hNotActive with
  | inl h => simp [isStatusInjectable, h]
  | inr h => simp [isStatusInjectable, h]

/-- Memory R-2 §3. Non-user actors (model tool, routine job, consolidator) can NEVER promote a
`PendingCandidate` to `Active`. -/
theorem non_user_actor_cannot_promote
    (actor : PromoteActor) (status : MemoryStatus)
    (hNotUser : actor ≠ .userExplicit) :
    canPromoteCandidate actor status = false := by
  cases actor <;> simp [canPromoteCandidate] at hNotUser ⊢

/-- Memory R-2 §3. Non-user actors can NEVER ignore/delete a `PendingCandidate`. -/
theorem non_user_actor_cannot_ignore
    (actor : PromoteActor)
    (hNotUser : actor ≠ .userExplicit) :
    canIgnoreCandidate actor = false := by
  cases actor <;> simp [canIgnoreCandidate] at hNotUser ⊢

/-- Memory R-2 §3. User edit-and-confirm promotion maintains a monotonic sensitivity floor:
`confirmed.level >= candidate.level` regardless of the requested/UI default level. -/
theorem promoted_level_at_least_candidate
    (candidateLevel requestedLevel : SensLevel) :
    SensLevel.le candidateLevel (promotedSensitivityLevel candidateLevel requestedLevel) := by
  simp only [promotedSensitivityLevel, SensLevel.le, maxLevel_rank]
  omega

/-- Memory R-2 §3, D-107 #3. Ordinary editing of an existing memory ALWAYS rejects lowering its
sensitivity level below `existingLevel`. -/
theorem edit_sensitivity_denies_downgrade
    (existingLevel requestedLevel : SensLevel)
    (hLower : requestedLevel.rank < existingLevel.rank) :
    canEditSensitivity existingLevel requestedLevel = false := by
  simp only [canEditSensitivity, decide_eq_false_iff_not]
  omega

/-- Memory R-2 §3, D-107 #3. Edited sensitivity level is monotonically `>= existingLevel`. -/
theorem edited_level_at_least_existing
    (existingLevel requestedLevel : SensLevel) :
    SensLevel.le existingLevel (editedSensitivityLevel existingLevel requestedLevel) := by
  simp only [editedSensitivityLevel, SensLevel.le, maxLevel_rank]
  omega

-- ============================================================================
-- Theorems: Group 3 (R-4 & R-6)
-- ============================================================================

/-- Memory R-4 §2–§3. Unified live eviction gate shared by BOTH `pinned_memory_snapshot` and
`memory_recall_snapshot`: any deleted/undone, non-Active (`PendingCandidate`/`ArchivedSuperseded`),
edited (`contentSha256` mismatch), out-of-partition, incognito, or over-watermark item is
deterministically evicted from the model payload. -/
theorem snapshot_gate_uniformly_evicts_invalid_or_over_watermark
    (mode : InjectionMode) (item : SnapshotReplayCheck)
    (hInvalid :
      item.incognito = true ∨
      item.partitionAllowed = false ∨
      item.existsLive = false ∨
      item.liveStatus ≠ .active ∨
      item.hashMatches = false ∨
      item.targetModelMaxLevel.rank < item.liveLevel.rank) :
    canReplaySnapshotItem mode item = false := by
  rcases hInvalid with hInc | hPart | hDel | hStat | hHash | hLvl
  · simp [canReplaySnapshotItem, hInc]
  · simp [canReplaySnapshotItem, hPart]
  · simp [canReplaySnapshotItem, hDel]
  · cases hS : item.liveStatus <;> simp [canReplaySnapshotItem, isStatusInjectable, hS] at hStat ⊢
  · simp [canReplaySnapshotItem, hHash]
  · have hEgress : canEgress item.liveLevel item.targetModelMaxLevel false = false := by
      simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
      omega
    simp [canReplaySnapshotItem, hEgress]

/-- Memory R-4 §2–§3. End-to-end composed snapshot replay gate denies unauthorized partitions and
mismatched digests directly without trusting caller booleans. -/
theorem replay_entry_denies_unauthorized_partition_or_hash_mismatch
    (mode : InjectionMode) (actor target : MemoryPartition) (kind : SnapshotKind)
    (incognito existsLive livePinned : Bool) (liveStatus : MemoryStatus)
    (snapshotHash liveHash : String) (liveLevel targetModelMaxLevel : SensLevel)
    (hBad : canAccessPartition actor target .read incognito false false = false ∨ snapshotHash ≠ liveHash) :
    canReplaySnapshotEntry mode actor target kind incognito existsLive liveStatus livePinned
      snapshotHash liveHash liveLevel targetModelMaxLevel = false := by
  cases hBad with
  | inl hPart =>
    simp [canReplaySnapshotEntry, canReplaySnapshotItem, hPart]
  | inr hHash =>
    simp [canReplaySnapshotEntry, canReplaySnapshotItem, hHash]

/-- Memory R-4 §3. A previously pinned snapshot item is deterministically evicted once unpinned. -/
theorem pinned_snapshot_evicted_when_unpinned
    (mode : InjectionMode) (item : SnapshotReplayCheck)
    (hKind : item.kind = .pinned)
    (hUnpinned : item.livePinned = false) :
    canReplaySnapshotItem mode item = false := by
  simp [canReplaySnapshotItem, hKind, hUnpinned]

/-- Memory R-4 §4. Desktop independent cold review, server independent cold review, and Liupei
cold read ALWAYS produce strictly 0 memory items after passing through the replay gate. -/
theorem cold_review_and_cold_read_zero_memories
    (mode : InjectionMode) (items : List SnapshotReplayCheck)
    (hCold : mode ≠ .normalTurn) :
    (replaySnapshotList mode items).length = 0 := by
  induction items with
  | nil => rfl
  | cons x xs ih =>
    have hDrop : canReplaySnapshotItem mode x = false := by
      cases mode <;> simp [canReplaySnapshotItem] at hCold ⊢
    simp [replaySnapshotList, hDrop] at ih ⊢
    exact ih

/-- Memory R-4 §4. Cold review and Liupei cold read strip the ENTIRE memory payload
(replayed snapshots, new pinned items, new recall items, and pending candidates) to strictly 0. -/
theorem cold_review_and_cold_read_full_payload_zero_memories
    (mode : InjectionMode) (payload : TurnMemoryPayload)
    (hCold : mode ≠ .normalTurn) :
    projectPayloadMemoryCount mode payload = 0 := by
  simp [projectPayloadMemoryCount, hCold]

/-- Memory R-2 §3, R-4 §4. Pending candidates never affect the projected memory payload count in any mode. -/
theorem pending_candidates_never_increase_payload_count
    (mode : InjectionMode) (payload : TurnMemoryPayload) (k : Nat) :
    projectPayloadMemoryCount mode { payload with pendingCandidateCount := k } =
    projectPayloadMemoryCount mode { payload with pendingCandidateCount := 0 } := by
  simp [projectPayloadMemoryCount]

/-- Memory R-4 / R-5 §2. Embedding write is blocked whenever the memory is non-Active (including
`ArchivedSuperseded` or `PendingCandidate`) or exceeds the embedding endpoint's egress ceiling. -/
theorem embedding_write_blocks_non_active_or_high_sens
    (status : MemoryStatus) (memLevel embMaxLevel : SensLevel)
    (hBlock : status ≠ .active ∨ embMaxLevel.rank < memLevel.rank) :
    canEgressEmbeddingWrite status memLevel embMaxLevel = false := by
  cases hBlock with
  | inl hStat =>
    cases status <;> simp [canEgressEmbeddingWrite, isStatusInjectable] at hStat ⊢
  | inr hLvl =>
    have hEgress : canEgress memLevel embMaxLevel false = false := by
      simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
      omega
    simp [canEgressEmbeddingWrite, hEgress]

/-- Memory R-4 / R-5 §2. Embedding query is blocked whenever ANY of session watermark, current-turn
user input sensitivity, or current-turn attachment sensitivity exceeds the embedding endpoint's ceiling
(preventing Turn 1 high-sensitivity leaks even when prior session watermark is Public). -/
theorem embedding_query_blocks_high_sens_session_input_or_attachment
    (sessionLevel userInputLevel maxAttachmentLevel embMaxLevel : SensLevel)
    (hHigh :
      embMaxLevel.rank < sessionLevel.rank ∨
      embMaxLevel.rank < userInputLevel.rank ∨
      embMaxLevel.rank < maxAttachmentLevel.rank) :
    canEgressEmbeddingQuery sessionLevel userInputLevel maxAttachmentLevel embMaxLevel = false := by
  simp only [canEgressEmbeddingQuery, embeddingQueryLevel, canEgress,
    Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not, maxLevel_rank]
  omega

/-- Memory R-4 / R-6. Past-session search (`search_past_sessions`) never returns incognito sessions,
out-of-partition sessions, or sessions whose watermark exceeds the target model's egress ceiling. -/
theorem past_session_blocks_incognito_partition_or_high_sens
    (targetIncognito partitionAllowed : Bool) (sessionWatermark targetModelMaxLevel : SensLevel)
    (hBlock :
      targetIncognito = true ∨
      partitionAllowed = false ∨
      targetModelMaxLevel.rank < sessionWatermark.rank) :
    canReturnPastSession targetIncognito partitionAllowed sessionWatermark targetModelMaxLevel = false := by
  rcases hBlock with hInc | hPart | hLvl
  · simp [canReturnPastSession, hInc]
  · simp [canReturnPastSession, hPart]
  · have hEgress : canEgress sessionWatermark targetModelMaxLevel false = false := by
      simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
      omega
    simp [canReturnPastSession, hEgress]

/-- Memory R-4 / R-6. End-to-end composed past-session search gate denies unauthorized partitions,
incognito sessions, or over-watermark sessions directly from `(actor, target)`. -/
theorem past_session_entry_denies_unauthorized_or_incognito_or_high_sens
    (actor target : MemoryPartition)
    (actorIncognito targetIncognito crossRead crossProj : Bool)
    (sessionWatermark targetModelMaxLevel : SensLevel)
    (hBlock :
      actorIncognito = true ∨
      targetIncognito = true ∨
      canAccessPartition actor target .archiveSearch actorIncognito crossRead crossProj = false ∨
      targetModelMaxLevel.rank < sessionWatermark.rank) :
    canReturnPastSessionEntry actor target actorIncognito targetIncognito crossRead crossProj
      sessionWatermark targetModelMaxLevel = false := by
  rcases hBlock with hAInc | hTInc | hPart | hLvl
  · simp [canReturnPastSessionEntry, canAccessPartition, canReturnPastSession, hAInc]
  · simp [canReturnPastSessionEntry, canReturnPastSession, hTInc]
  · simp [canReturnPastSessionEntry, canReturnPastSession, hPart]
  · have hEgress : canEgress sessionWatermark targetModelMaxLevel false = false := by
      simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
      omega
    simp [canReturnPastSessionEntry, canReturnPastSession, hEgress]

/-- Helper for monotonic watermark folds: folding `maxLevel` yields a level `≥ acc` and `≥`
every element in `xs`. -/
theorem foldl_maxLevel_ge_init_and_mem (acc : SensLevel) (xs : List SensLevel) :
    SensLevel.le acc (xs.foldl maxLevel acc) ∧
    ∀ s, s ∈ xs → SensLevel.le s (xs.foldl maxLevel acc) := by
  induction xs generalizing acc with
  | nil =>
    exact ⟨Nat.le_refl _, fun _ h => nomatch h⟩
  | cons y ys ih =>
    simp only [List.foldl_cons]
    have hSub := ih (maxLevel acc y)
    have hMaxAcc : acc.rank ≤ (maxLevel acc y).rank := by rw [maxLevel_rank]; omega
    have hMaxY : y.rank ≤ (maxLevel acc y).rank := by rw [maxLevel_rank]; omega
    constructor
    · exact Nat.le_trans hMaxAcc hSub.1
    · intro s hs
      cases hs with
      | head => exact Nat.le_trans hMaxY hSub.1
      | tail _ hTail => exact hSub.2 s hTail

/-- Memory R-6 §4, D-107 #1. `pastSessionSearchWatermark` monotonically covers both the prior
session watermark and every matched historical session's watermark. -/
theorem past_session_search_watermark_monotone
    (currentWatermark : SensLevel) (matchedLevels : List SensLevel) :
    SensLevel.le currentWatermark (pastSessionSearchWatermark currentWatermark matchedLevels) ∧
    ∀ w, w ∈ matchedLevels → SensLevel.le w (pastSessionSearchWatermark currentWatermark matchedLevels) :=
  foldl_maxLevel_ge_init_and_mem currentWatermark matchedLevels

/-- Memory R-6 §4, D-107 #1. Once `search_past_sessions` hits any session whose watermark exceeds
an external model's egress ceiling, subsequent egress from the current session to that external
model is ALWAYS denied. -/
theorem past_session_high_sens_match_blocks_low_trust_egress
    (currentWatermark w externalModelMax : SensLevel) (matchedLevels : List SensLevel)
    (hMem : w ∈ matchedLevels)
    (hHigh : externalModelMax.rank < w.rank) :
    canEgress (pastSessionSearchWatermark currentWatermark matchedLevels) externalModelMax false = false := by
  have hLe := (past_session_search_watermark_monotone currentWatermark matchedLevels).2 w hMem
  simp only [SensLevel.le] at hLe
  simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
  omega

-- ============================================================================
-- Theorems: Group 4 (R-7)
-- ============================================================================

/-- Memory R-7 §1. Automatic and batch consolidation strictly excludes `PendingCandidate`,
`ArchivedSuperseded`, and user-`Pinned` entries. -/
theorem consolidation_excludes_non_active_and_pinned
    (status : MemoryStatus) (pinned : Bool)
    (hExcluded : status ≠ .active ∨ pinned = true) :
    isConsolidationEligible status pinned = false := by
  cases hExcluded with
  | inl hStat =>
    cases status <;> simp [isConsolidationEligible] at hStat ⊢
  | inr hPin =>
    simp [isConsolidationEligible, hPin]

/-- Memory R-7 §2. Monotonic sensitivity merging: the merged product's sensitivity level is NEVER
below any source entry's sensitivity level (`mergedLevel = max(sources)`). -/
theorem merged_level_ge_every_source
    (sourceLevels : List SensLevel) (merged s : SensLevel)
    (hMerged : clusterMaxSensitivity sourceLevels = some merged)
    (hMem : s ∈ sourceLevels) :
    SensLevel.le s merged := by
  cases sourceLevels with
  | nil => cases hMem
  | cons x xs =>
    simp only [clusterMaxSensitivity, Option.some.injEq] at hMerged
    subst hMerged
    have hFold := foldl_maxLevel_ge_init_and_mem x xs
    cases hMem with
    | head => exact hFold.1
    | tail _ hTail => exact hFold.2 s hTail

/-- Memory R-7 §1. Structured consolidation denies unauthorized actor/target partition or incognito. -/
theorem consolidation_denies_unauthorized_actor_or_incognito
    (actor target : MemoryPartition) (incognito : Bool)
    (members : List ConsolidationMember) (usesModel : Bool) (modelMax : SensLevel)
    (hDenied : canAccessPartition actor target .consolidate incognito false false = false) :
    canConsolidateCluster actor target incognito members usesModel modelMax = false := by
  simp [canConsolidateCluster, hDenied]

/-- Memory R-7 §1. Structured consolidation unconditionally denies any cluster containing a member
from another partition/scope OR any non-`Active` / `Pinned` member (computed inside the model). -/
theorem consolidation_denies_cross_partition_or_ineligible_member
    (actor target : MemoryPartition) (incognito : Bool)
    (members : List ConsolidationMember) (m : ConsolidationMember)
    (usesModel : Bool) (modelMax : SensLevel)
    (hMem : m ∈ members)
    (hBad : m.partition ≠ target ∨ m.status ≠ .active ∨ m.pinned = true) :
    canConsolidateCluster actor target incognito members usesModel modelMax = false := by
  have hNotElig : isClusterMemberEligible target m = false := by
    rcases hBad with hPart | hStat | hPin
    · simp [isClusterMemberEligible, hPart]
    · have hS := consolidation_excludes_non_active_and_pinned m.status m.pinned (Or.inl hStat)
      simp [isClusterMemberEligible, hS]
    · have hP := consolidation_excludes_non_active_and_pinned m.status m.pinned (Or.inr hPin)
      simp [isClusterMemberEligible, hP]
  have hAllFalse : members.all (isClusterMemberEligible target) = false := by
    cases hAll : members.all (isClusterMemberEligible target)
    · rfl
    · have hTrue := List.all_eq_true.mp hAll m hMem
      rw [hNotElig] at hTrue
      cases hTrue
  by_cases hAcc : canAccessPartition actor target .consolidate incognito false false = true
  · simp [canConsolidateCluster, hAcc, hAllFalse]
  · simp [canConsolidateCluster, hAcc]

/-- Memory R-7 §1. Consolidation of an empty cluster is always denied. -/
theorem consolidation_denies_empty_cluster
    (actor target : MemoryPartition) (incognito usesModel : Bool) (modelMax : SensLevel) :
    canConsolidateCluster actor target incognito [] usesModel modelMax = false := by
  by_cases hAcc : canAccessPartition actor target .consolidate incognito false false = true
  · simp [canConsolidateCluster, hAcc, clusterMaxSensitivity]
  · simp [canConsolidateCluster, hAcc]

/-- Memory R-7 §2. Model-assisted consolidation is unconditionally blocked whenever the target
consolidator model's egress level is below the cluster's highest sensitivity level. -/
theorem consolidation_denies_low_trust_model
    (actor target : MemoryPartition) (incognito : Bool)
    (members : List ConsolidationMember) (maxLvl modelMax : SensLevel)
    (hMax : clusterMaxSensitivity (members.map (fun m => m.level)) = some maxLvl)
    (hLow : modelMax.rank < maxLvl.rank) :
    canConsolidateCluster actor target incognito members true modelMax = false := by
  by_cases hAcc : canAccessPartition actor target .consolidate incognito false false = true
  · by_cases hAll : members.all (isClusterMemberEligible target) = true
    · have hEgress : canEgress maxLvl modelMax false = false := by
        simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
        omega
      simp [canConsolidateCluster, hAcc, hAll, hMax, hEgress]
    · simp [canConsolidateCluster, hAcc, hAll]
  · simp [canConsolidateCluster, hAcc]

/-- Memory R-7 §3. LIFO restore guard: if batch A's merged product M was superseded by a later batch B
(`ArchivedSuperseded`), restoring batch A directly is always denied. -/
theorem restore_denies_superseded_merged_product
    (modified confirmed : Bool) :
    canRestoreBatch .archivedSuperseded modified confirmed = false := by
  simp [canRestoreBatch]

/-- Memory R-7 §3. Manual-edit restore guard: if a merged product was manually modified after
consolidation, restoring without explicit user diff confirmation is always denied. -/
theorem restore_requires_confirmation_if_modified
    (mergedStatus : MemoryStatus) :
    canRestoreBatch mergedStatus true false = false := by
  cases mergedStatus <;> simp [canRestoreBatch]

/-- R-7 §3. No path to a removed object survives in any of the four tables,
including arbitrarily deep chains of original records and associated vectors. -/
theorem physical_purge_cascade_unreachable
    (targetId : String) (tables : PartitionedMemoryTables) (id : String)
    (path : SupersededSource tables.archive targetId id) :
    ¬ isEntryReachable id (purgeMemoryWithArchiveCascade targetId tables) := by
  have member := (archived_sources_exact tables.archive targetId id).mpr path
  intro h
  rcases h with ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩ <;>
    have keep := (List.mem_filter.mp he).2 <;> simp [member] at keep

theorem physical_purge_preserves_unrelated
    (targetId : String) (tables : PartitionedMemoryTables) (id : String)
    (outside : ¬ SupersededSource tables.archive targetId id) (h : isEntryReachable id tables) :
    isEntryReachable id (purgeMemoryWithArchiveCascade targetId tables) := by
  have miss : id ∉ archivedSourceIds targetId tables.archive :=
    fun h => outside ((archived_sources_exact tables.archive targetId id).mp h)
  rcases h with ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩ | ⟨e, he, rfl⟩
  · exact Or.inl ⟨e, List.mem_filter.mpr ⟨he, by simp [miss]⟩, rfl⟩
  · exact Or.inr (Or.inl ⟨e, List.mem_filter.mpr ⟨he, by simp [miss]⟩, rfl⟩)
  · exact Or.inr (Or.inr (Or.inl ⟨e, List.mem_filter.mpr ⟨he, by simp [miss]⟩, rfl⟩))
  · exact Or.inr (Or.inr (Or.inr ⟨e, List.mem_filter.mpr ⟨he, by simp [miss]⟩, rfl⟩))

/-- Memory R-7 §3, Worker R-9. Selective offboarding purge makes EVERY entry of
`(targetTenant, targetAccount)` unreachable across all four persistent memory tables. -/
theorem offboarding_purge_account_unreachable
    (targetTenant targetAccount : String) (tables : PartitionedMemoryTables) :
    ¬ isAccountReachable targetTenant targetAccount (purgeAccountPartition targetTenant targetAccount tables) := by
  intro hReach
  rcases hReach with ⟨e, hMem, hT, hA⟩ | ⟨e, hMem, hT, hA⟩ | ⟨e, hMem, hT, hA⟩ | ⟨e, hMem, hT, hA⟩
  · have hKeep := (List.mem_filter.mp hMem).2; simp [hT, hA] at hKeep
  · have hKeep := (List.mem_filter.mp hMem).2; simp [hT, hA] at hKeep
  · have hKeep := (List.mem_filter.mp hMem).2; simp [hT, hA] at hKeep
  · have hKeep := (List.mem_filter.mp hMem).2; simp [hT, hA] at hKeep

/-- Memory R-7 §3, Worker R-9. Selective offboarding purge preserves every entry belonging to any
other `(tenantId, accountId) ≠ (targetTenant, targetAccount)` across all four tables. -/
theorem offboarding_purge_preserves_other_accounts
    (targetTenant targetAccount : String) (tables : PartitionedMemoryTables) (e : TaggedMemoryEntry)
    (hOther : e.tenantId ≠ targetTenant ∨ e.accountId ≠ targetAccount) :
    (e ∈ tables.active → e ∈ (purgeAccountPartition targetTenant targetAccount tables).active) ∧
    (e ∈ tables.candidates → e ∈ (purgeAccountPartition targetTenant targetAccount tables).candidates) ∧
    (e ∈ tables.archive → e ∈ (purgeAccountPartition targetTenant targetAccount tables).archive) ∧
    (e ∈ tables.vectors → e ∈ (purgeAccountPartition targetTenant targetAccount tables).vectors) := by
  have hKeep : (!(decide (e.tenantId = targetTenant) && decide (e.accountId = targetAccount))) = true := by
    cases hOther with
    | inl hT => simp [hT]
    | inr hA => simp [hA]
  refine ⟨?_, ?_, ?_, ?_⟩
  · intro h; exact List.mem_filter.mpr ⟨h, hKeep⟩
  · intro h; exact List.mem_filter.mpr ⟨h, hKeep⟩
  · intro h; exact List.mem_filter.mpr ⟨h, hKeep⟩
  · intro h; exact List.mem_filter.mpr ⟨h, hKeep⟩

end Formal.MemoryPolicy
