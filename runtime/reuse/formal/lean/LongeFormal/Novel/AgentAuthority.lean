/-
# novel-agent-authority：取消批次只归作者（#1049）与 agent 取上下文快照落后要拒绝（#1047）

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `CancelBatchAsync`：入口第一行 `caller.RequireHuman(nameof(CancelBatchAsync))`，拒绝发生在
    任何读、回执写、状态迁移与 durable abort 之前。
- `src/Longe.Novel.Production/NovelShared.cs`
  - `NovelCaller.RequireHuman`：非 Human 抛 `NovelErrorCodes.Forbidden`。
- `src/Longe.Novel.Production.Local/BatchStateMachine.cs`
  - `CanAct`：Cancel 的可取消前置状态为 Proposed/Approved/Running/Paused/Blocked（终态不可）。
- `src/Longe.Novel.Tools/NovelWorkflowTools.cs`
  - `RegisterWorkflow`：注册表不再有 `novel_batch_cancel`，保留 `novel_batch_pause`。
- `src/Longe.Novel.Tools/NovelToolsPlugin.cs`
  - `RequireAgentFreshSnapshotAsync`：`novel_context` 的 agent 快照新鲜度门；
  - `Apply`：`novel_context` 先过该门再调 `INovelContextService.CompileAsync`。
- 回归用例：`tests/Longe.Novel.Production.Tests/NovelBatchStateActionTests.cs`
  （`Agent_cancel_is_forbidden_and_leaves_no_record_state_or_abort`、
  `Agent_cancel_is_forbidden_even_when_the_state_machine_allows_cancel`）、
  `tests/Longe.Novel.Tools.Tests/NovelAgentAuthorityTests.cs`。

## 建模
取消动作被抽象成一次可观察结果：终态、留下的记录 id、发出的 durable abort。
`legacyCancel` 是修复前的规则（任何 actor 都能把可取消的批次推到 Cancelled）；
`cancel` 是修复后的规则（只有 Human 进入取消路径，其余 actor 在任何写入之前返回零痕迹）。
批次状态只保留「是否终态」这一维（`cancellable = ¬isTerminal`），与 `CanAct` 的 Cancel 行一致。

上下文侧把请求快照与分支 head 抽象为「分支级修订 + 按稳定文档 id 索引的修订向量」，
`behind` 是「请求快照修订落后于 head」的判定，与工具层实现逐一对应（分支修订或任一文档修订落后）。
覆盖是否完整是 head 侧的独立事实（`Head.coverageComplete`），**不**参与快照落后判定。

## 抽象掉的东西
- 回执的具体记录种类/编号、CAS 修订号与事务实现（由 `StateTransitionAtomicity` 建模）。
- `durable abort` 的真实 I/O（由 `StateTransitionAtomicity` 建模）。
- 上下文编译本身的检索、预算与脱敏（由 `Context` 建模）；这里只证明「提前拒绝」
  这一步的判定与它相对 core 读集比对的收益边界。
- core 读集 CAS 只抽象为依赖文档修订比对（`readSetAccepts`）；基线指针、块版本、结构与
  附属记录的 CAS 由 `Authority` / `RevisionSafety` 等模块建模。门按分支修订判定，比依赖级
  CAS 更保守（`gate_stricter_than_read_set_cas`），但覆盖了每一个注定被 CAS 拒绝的包
  （`gate_rejects_every_doomed_pack`）。
-/

namespace LongeFormal.Novel.AgentAuthority

/-! ## A. 取消的 actor 门（#1049） -/

/-- 操作者种类（对应 `NovelActorKind`）。 -/
inductive ActorKind where
  | human
  | agent
  | task
  deriving DecidableEq, Repr

/-- 批次状态（对应 `ProductionBatchState`，只保留判定所需的区分）。 -/
inductive BatchState where
  | proposed
  | approved
  | running
  | paused
  | blocked
  | completed
  | cancelled
  deriving DecidableEq, Repr

/-- 终态判定（对应 `BatchStateMachine.IsTerminal`）。 -/
def isTerminal (s : BatchState) : Bool :=
  match s with
  | .completed | .cancelled => true
  | _ => false

/-- `BatchStateMachine.CanAct(state, Cancel)` 的可取消前置状态。 -/
def cancellable (s : BatchState) : Bool := !isTerminal s

theorem cancellable_of_running : cancellable .running = true := by decide

theorem cancellable_of_paused : cancellable .paused = true := by decide

theorem cancelled_not_cancellable : cancellable .cancelled = false := by decide

theorem completed_not_cancellable : cancellable .completed = false := by decide

/-- 一次取消的可观察痕迹：终态、留下的记录、发出的 durable abort。 -/
structure CancelOutcome where
  state : BatchState
  records : List String
  aborts : List String
  deriving DecidableEq, Repr

/-- 修复前规则：任何 actor 都能把可取消的批次推到 Cancelled 并留下回执与 abort。 -/
def legacyCancel (_actor : ActorKind) (state : BatchState) (tasks : List String)
    (requestId : String) : CancelOutcome :=
  if cancellable state then ⟨.cancelled, [requestId], tasks⟩ else ⟨state, [], []⟩

/-- 修复后规则：只有 Human 进入取消路径；其余 actor 在任何读写之前被拒（零痕迹）。 -/
def cancel (actor : ActorKind) (state : BatchState) (tasks : List String)
    (requestId : String) : CancelOutcome :=
  match actor with
  | .human => legacyCancel actor state tasks requestId
  | .agent => ⟨state, [], []⟩
  | .task => ⟨state, [], []⟩

/-- 修复前反例：Agent 取消 Running 批次被接受，状态、回执与 abort 全都落了。 -/
example :
    (legacyCancel .agent .running ["task-1"] "cancel-1").state = .cancelled
      ∧ (legacyCancel .agent .running ["task-1"] "cancel-1").records = ["cancel-1"]
      ∧ (legacyCancel .agent .running ["task-1"] "cancel-1").aborts = ["task-1"] := by
  decide

/-- 修复后同一现场：状态不动、没有记录、没有 abort。 -/
example :
    (cancel .agent .running ["task-1"] "cancel-1").state = .running
      ∧ (cancel .agent .running ["task-1"] "cancel-1").records = []
      ∧ (cancel .agent .running ["task-1"] "cancel-1").aborts = [] := by
  decide

/-- 非人类 actor 的取消对任意状态都是零痕迹（不只是反例里的那一个现场）。 -/
theorem non_human_cancel_leaves_no_trace (actor : ActorKind) (hactor : actor ≠ .human)
    (state : BatchState) (tasks : List String) (requestId : String) :
    (cancel actor state tasks requestId).state = state
      ∧ (cancel actor state tasks requestId).records = []
      ∧ (cancel actor state tasks requestId).aborts = [] := by
  cases actor with
  | human => exact absurd rfl hactor
  | agent => simp [cancel]
  | task => simp [cancel]

/-- 作者照常可取消：可取消状态被推到终态 Cancelled。 -/
theorem author_cancel_reaches_terminal (state : BatchState) (h : cancellable state = true)
    (tasks : List String) (requestId : String) :
    (cancel .human state tasks requestId).state = .cancelled := by
  simp [cancel, legacyCancel, h]

/-- 作者取消冻结的正是本次请求的回执与既有任务清单（不新增、不误杀别的任务）。 -/
theorem author_cancel_freezes_receipt_and_tasks (state : BatchState) (h : cancellable state = true)
    (tasks : List String) (requestId : String) :
    (cancel .human state tasks requestId).records = [requestId]
      ∧ (cancel .human state tasks requestId).aborts = tasks := by
  simp [cancel, legacyCancel, h]

/-- 终态批次上的作者取消不改变任何东西（`CanAct` 不允许，规则与 actor 门互不越界）。 -/
theorem author_cancel_terminal_is_noop (state : BatchState) (h : cancellable state = false)
    (tasks : List String) (requestId : String) :
    cancel .human state tasks requestId = ⟨state, [], []⟩ := by
  simp [cancel, legacyCancel, h]

/-! ## A2. 工具面：模型可见集合不含取消 -/

/-- 批次相关工具（与 `RegisterWorkflow` 的注册项一一对应）。 -/
inductive Tool where
  | proposeBatch
  | startBatch
  | pauseBatch
  | resumeBatch
  | readBatch
  | briefs
  | cancelBatch
  deriving DecidableEq, Repr

/-- 修复前的模型可见集合：取消仍在。 -/
def legacyModelTools : List Tool :=
  [.proposeBatch, .startBatch, .pauseBatch, .resumeBatch, .cancelBatch, .readBatch, .briefs]

/-- 修复后的模型可见集合：取消被移除，暂停保留（暂停可恢复）。 -/
def modelTools : List Tool :=
  [.proposeBatch, .startBatch, .pauseBatch, .resumeBatch, .readBatch, .briefs]

theorem legacy_exposed_cancel : .cancelBatch ∈ legacyModelTools := by decide

theorem cancel_not_model_visible : .cancelBatch ∉ modelTools := by decide

theorem pause_remains_model_visible : .pauseBatch ∈ modelTools := by decide

/-- 工具面与 actor 门互为兜底：即使取消工具被误恢复，模型调用也以 Agent 身份被门拒绝。 -/
theorem restored_cancel_tool_would_still_be_refused (state : BatchState) (tasks : List String)
    (requestId : String) :
    (cancel .agent state tasks requestId).state = state
      ∧ (cancel .agent state tasks requestId).records = [] := by
  simp [cancel]

/-! ## B. agent 取上下文时的快照新鲜度门（#1047） -/

/-- 固定输入快照：分支级修订 + 按稳定文档 id 索引的修订向量。 -/
structure Snapshot where
  revision : Nat
  documents : String → Nat

/-- 请求快照是否落后于 head：分支修订或任一被钉住的文档修订落后即算落后。 -/
def behind (ids : List String) (requested head : Snapshot) : Bool :=
  requested.revision < head.revision
    || ids.any (fun id => requested.documents id < head.documents id)

/-- 同一快照永不「落后」：全等输入不是过期。 -/
theorem behind_self (ids : List String) (snapshot : Snapshot) : behind ids snapshot snapshot = false := by
  simp [behind, Nat.lt_irrefl, List.any_eq_false]

/-- head 侧事实：快照 + 覆盖是否完整（覆盖缺口与过期是两件独立的事）。 -/
structure Head where
  snapshot : Snapshot
  coverageComplete : Bool

/-- 编译结局：照常编译（附带覆盖是否完整）或按快照落后拒绝。 -/
inductive ContextOutcome where
  | compiled (coverageComplete : Bool)
  | staleRejected
  deriving DecidableEq, Repr

/-- 修复前：快照落后照常编译（只在包里记一条 unresolved）。 -/
def legacyContext (head : Head) (_requestedActor : ActorKind) (_requested : Snapshot) : ContextOutcome :=
  .compiled head.coverageComplete

/-- 修复后：仅当调用者是 Agent 且快照落后时拒绝，其余一律照常编译。 -/
def contextOutcome (ids : List String) (head : Head) (requestedActor : ActorKind)
    (requested : Snapshot) : ContextOutcome :=
  if requestedActor = .agent && behind ids requested head.snapshot then .staleRejected
  else .compiled head.coverageComplete

/-- 落后的 agent 请求被拒绝。 -/
theorem agent_stale_context_rejected (ids : List String) (head : Head) (requested : Snapshot)
    (h : behind ids requested head.snapshot = true) :
    contextOutcome ids head .agent requested = .staleRejected := by
  simp [contextOutcome, h]

/-- 当前的 agent 请求照常编译。 -/
theorem agent_current_context_compiles (ids : List String) (head : Head) (requested : Snapshot)
    (h : behind ids requested head.snapshot = false) :
    contextOutcome ids head .agent requested = .compiled head.coverageComplete := by
  simp [contextOutcome, h]

/-- 拒绝的判据就是「快照落后」，没有第二条隐藏条件。 -/
theorem agent_rejection_iff_stale (ids : List String) (head : Head) (requested : Snapshot) :
    contextOutcome ids head .agent requested = .staleRejected
      ↔ behind ids requested head.snapshot = true := by
  unfold contextOutcome
  by_cases h : behind ids requested head.snapshot = true
  · simp [h]
  · have hf : behind ids requested head.snapshot = false := by
      cases hv : behind ids requested head.snapshot <;> simp_all
    simp [hf]

/-- 覆盖不完整不构成拒绝：当前快照 + 缺块级覆盖照常编译（缺口由包显式呈现）。 -/
theorem incomplete_coverage_is_not_staleness (ids : List String) (requested : Snapshot) :
    contextOutcome ids ⟨requested, false⟩ .agent requested = .compiled false := by
  simp [contextOutcome, behind_self]

/-- 作者（人类主体，经典入口的历史修订查询）不受这条门影响。 -/
theorem author_context_never_rejected (ids : List String) (head : Head) (requested : Snapshot) :
    contextOutcome ids head .human requested ≠ .staleRejected := by
  simp [contextOutcome]

/-- 批量生产的系统路径（Task 身份在固定快照上编译）不受这条门影响。 -/
theorem system_context_never_rejected (ids : List String) (head : Head) (requested : Snapshot) :
    contextOutcome ids head .task requested ≠ .staleRejected := by
  simp [contextOutcome]

/-! ### 修复前反例与收益边界

core 的读集 CAS 是**依赖级**的（`LocalNovelStore.ValidateReadSetAndBase`）：只比对提交声明的
依赖文档修订，无关文档变化不阻塞（N01：禁止仅以整书 head 不同无差别拒绝）。这里把一个包的
依赖抽象为请求快照修订向量中的一组文档 id `deps`；提交只有在每个依赖文档的钉住修订仍等于
head 时才通过读集比对。建模假设：文档修订单调（head 上的修订不小于任何曾发布快照里的修订）。 -/

/-- 抽象出的 core 读集比对：每个依赖文档的钉住修订都等于 head 才接受。 -/
def readSetAccepts (deps : List String) (pin head : Snapshot) : Bool :=
  deps.all (fun id => pin.documents id == head.documents id)

/-- 门覆盖每一个注定被读集 CAS 拒绝的包：只要包依赖的某个文档已在 head 上前进，
编译前就被拒绝（不会在过期基线上起草后才在提交时失败）。 -/
theorem gate_rejects_every_doomed_pack (ids deps : List String) (head : Head) (requested : Snapshot)
    (hsub : ∀ id, id ∈ deps → id ∈ ids)
    (mono : ∀ id, requested.documents id ≤ head.snapshot.documents id)
    (hdoomed : readSetAccepts deps requested head.snapshot = false) :
    contextOutcome ids head .agent requested = .staleRejected := by
  apply agent_stale_context_rejected
  unfold readSetAccepts at hdoomed
  rw [List.all_eq_false] at hdoomed
  obtain ⟨id, hmem, hneq⟩ := hdoomed
  have hne : requested.documents id ≠ head.snapshot.documents id := by
    intro heq
    exact hneq (by simp [heq])
  have hlt : requested.documents id < head.snapshot.documents id :=
    Nat.lt_of_le_of_ne (mono id) hne
  unfold behind
  have hany : ids.any (fun i => decide (requested.documents i < head.snapshot.documents i)) = true :=
    List.any_eq_true.mpr ⟨id, hsub id hmem, by simp [hlt]⟩
  simp [hany]

/-- 门比读集 CAS 更保守（代价，而不是提交规则的改变）：分支修订前进但包依赖的文档都没变时
（例如分支上新建了一篇无关文档），提交本可通过读集比对，门仍要求先重新读取快照。 -/
theorem gate_stricter_than_read_set_cas :
    ∃ (ids deps : List String) (head : Head) (requested : Snapshot),
      contextOutcome ids head .agent requested = .staleRejected
        ∧ readSetAccepts deps requested head.snapshot = true := by
  refine ⟨["chapter-0001"], ["chapter-0001"], ⟨⟨5, fun _ => 4⟩, true⟩, ⟨4, fun _ => 4⟩, ?_⟩
  decide

/-- 重新读取快照后门必然放行：拒绝之后总有前进的路，不会因门本身卡死。 -/
theorem reread_snapshot_passes (ids : List String) (head : Head) :
    contextOutcome ids head .agent head.snapshot = .compiled head.coverageComplete := by
  simp [contextOutcome, behind_self]

/-- 修复前：agent 拿落后快照编译成功（若依赖文档已变，后续提交注定被 CAS 拒绝，但起草代价已花掉）。 -/
example : legacyContext ⟨⟨5, fun _ => 5⟩, true⟩ .agent ⟨4, fun _ => 4⟩ = .compiled true := by
  decide

/-- 修复后同一现场：编译前就被拒绝。 -/
example :
    contextOutcome ["chapter-0001"] ⟨⟨5, fun _ => 5⟩, true⟩ .agent ⟨4, fun _ => 4⟩
      = .staleRejected := by
  decide

/-- 收益的核心不变式：落后的 agent 请求不会产出任何编译结果。 -/
theorem stale_request_never_compiles (ids : List String) (head : Head) (requested : Snapshot)
    (coverage : Bool) (h : behind ids requested head.snapshot = true) :
    contextOutcome ids head .agent requested ≠ .compiled coverage := by
  simp [agent_stale_context_rejected ids head requested h]

end LongeFormal.Novel.AgentAuthority
