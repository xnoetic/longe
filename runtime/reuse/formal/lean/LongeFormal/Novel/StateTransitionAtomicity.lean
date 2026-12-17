/-
# novel-state-actions：Approve/Pause/Cancel 的回执与状态原子性

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelProductionService.StateTransactions.cs`
  - `ApplyStateOperationAsync`：把“状态操作回执”与“batch-state CAS”放进同一个 core 事务；
    回执写进既有的 `production.operation` 记录（与 Start/Resume/Resolve 共用同一 requestId
    命名空间，**不新增第二个命名空间**），并冻结动作发生时的任务 id 清单。
  - `ApplyPendingAbortsAsync`：状态 fence 已持久后，只对**回执冻结的**任务补发 abort；
    逐个调用 `AbortAsync`，只 `catch (KeyNotFoundException)`（任务从未创建或已过留存窗口）并继续
    下一个，其它异常照常上抛。
- `src/Longe.DurableTasks/IDurableTasks.cs`
  - `IDurableTasks.AbortAsync` 契约：任务记录不存在（从未创建，或终态任务超过留存窗口已被回收）时
    抛 `KeyNotFoundException`；已持久化终态是 no-op。
- `extensions/longe-plugin-durable-tasks/DurableTaskService.cs`
  - `DurableTaskService.AbortAsync`（契约实现）：先读记录，缺失抛 `KeyNotFoundException`；终态直接返回；
    否则以 CAS 置位 AbortRequested 并通知调度器。
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ApproveBatchAsync` / `PauseBatchAsync` / `CancelBatchAsync`：重放只读原回执，
    不改写后续世代的状态、不取消后来 Resume 产生的新任务；不迁移旧格式回执。
- 测试：`tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`
  - `Batch_PauseAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort`
  - `Batch_CancelAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort`
  （测试替身 `RecordingDurableTasks.AbortAsync` 对齐契约：记录本次调用后，对不存在的 id 抛
  `KeyNotFoundException`。）

## 建模
一次状态动作拆成两笔可观察写入：`receipt`（幂等回执）与 `state`（batch-state）。
`splitApply` 是修复前的两段写；`atomicApply` 是修复后的单事务。重放按 `replay` 分类：
`None`（没有回执，重新执行）、`Same`（同载荷重放，只做收尾）、`Conflict`（异载荷）。
`replayAbortTargets` 决定重放时 abort 哪些任务：**始终**取回执冻结的 ids，与当前状态、
当前批次任务都无关。旧动作只清理它当时冻结的那批任务；新世代任务不在冻结清单里，
因此既不会被误杀，也不需要“状态仍是 Paused”这种与实现不符的条件。

冻结清单来自动作发生时批次的 batch-task 记录（active + 各次 resume claim），可以含 durable store
里**不存在**的 id：典型是 Resume 崩溃窗（claim + `Paused→Running` + active 换代 + 回执已同事务落盘，
`CreateAsync` 失败或进程退出），以及终态任务过了留存窗口被回收。`DurableStore` 只建模每个 id 的
`AbortAsync` 结果（存在 → `aborted`、不存在 → `keyNotFound`，外加与存在性无关的 `transportFailed`
代表其它异常）。`strictAbortTail` 是没有 catch 的旧规则（第一个非 `aborted` 就上抛）；
`skippingAbortTail` 是现行规则（`keyNotFound` 跳过继续，其它异常上抛）。`runStateAction` 把收尾
接在已提交的状态 fence（`atomicApply true`）之后：`abortsIssued` 是实际发出的 abort 调用（含失败的
那一次，对应替身的 `Aborts` 记录），`reportsSuccess` 是调用方是否看到成功。跳过缺失 id 是安全的前提：
状态 fence 在任何 abort 之前已持久，`NovelBatchEngine.RunInitAsync`/章节步骤只在 `Running` 时推进，
因此缺失的任务即便之后被补建，也不会越过 `Paused`/`Cancelled` 执行。

## 抽象掉的东西
- core 的物理事务实现与故障注入机制（由单元测试的 store wrapper 覆盖）。
- durable 任务 abort 的 I/O 细节：只建模每个 id 的调用结果三分类，不建模 AbortRequested 的 CAS
  重试、调度器信号与终态 no-op 的内部过程（终态记录计作 `aborted`，即不抛异常）。
- durable provider 缺席（`_durableResolver()` 为 null）时直接返回、不发任何 abort 的分支。
- 冻结清单的具体顺序（实现按 batch-task 记录 id 分页查询的顺序）：模型对任意顺序成立，
  反例②是规则层面的反例，不声称对应某条具体的 C# 记录顺序。
- 业务前置校验（计划/契约 revision、模型可用性等）。
-/

namespace LongeFormal.Novel.StateTransitionAtomicity

/-- 一次状态动作留下的可观察写入。 -/
structure Snapshot where
  hasReceipt : Bool
  stateApplied : Bool
  deriving DecidableEq, Repr

/-- 修复前：先写回执，再写状态（两次独立写入，第二笔可能失败）。 -/
def splitApply (receiptWritten stateWritten : Bool) : Snapshot :=
  { hasReceipt := receiptWritten, stateApplied := stateWritten }

/-- 修复后：两笔写入同一事务，要么都生效，要么都不生效。 -/
def atomicApply (committed : Bool) : Snapshot :=
  { hasReceipt := committed, stateApplied := committed }

/-- 修复前的最小反例：回执成功、状态写失败 ⇒ 重放会拿到“动作已完成”的错觉而状态从未变。 -/
theorem split_write_loses_action :
    (splitApply true false).hasReceipt = true ∧ (splitApply true false).stateApplied = false := by
  decide

/-- 修复后不存在半态：回执在则状态也在，状态在则回执也在。 -/
theorem atomic_write_keeps_both (committed : Bool) :
    (atomicApply committed).hasReceipt = (atomicApply committed).stateApplied := rfl

/-- 事务失败（未提交）时两笔都不落盘：同 requestId 重试是“重新执行”，不是“重放旧状态”。 -/
theorem failed_transaction_leaves_nothing :
    (atomicApply false).hasReceipt = false ∧ (atomicApply false).stateApplied = false := by
  decide

/-- 重放分类：只认同一 `production.operation` 记录上的同操作名 + 同指纹回执；
通用回执（没有冻结清单）不迁移，直接按“不是本动作”拒绝。 -/
inductive Replay where
  | none | same | conflict
  deriving DecidableEq, Repr

/-- 重放时是否允许写状态：只有“没有回执”（重新执行）才写；同载荷重放与异载荷都不写。 -/
def mayWriteState (replay : Replay) : Bool :=
  match replay with
  | .none => true
  | .same => false
  | .conflict => false

theorem replay_never_rewrites_state : mayWriteState .same = false := rfl

theorem conflict_never_rewrites_state : mayWriteState .conflict = false := rfl

/-- 重放 abort 的目标只来自回执冻结的 id。 -/
structure Receipt where
  frozenTaskIds : List Nat
  operation : Nat
  deriving DecidableEq, Repr

structure Batch where
  currentTaskIds : List Nat
  state : Nat

/-- 重放 abort 的目标：**始终**是回执冻结的 id（实现里 `ApplyPendingAbortsAsync` 就补发这份
清单，不按当前状态改成空列表）。 -/
def replayAbortTargets (receipt : Receipt) : List Nat := receipt.frozenTaskIds

/-- 旧动作重放补发的就是它自己冻结的那批任务（不是空、也不是当前批次任务）。 -/
theorem replay_aborts_always_frozen (receipt : Receipt) :
    replayAbortTargets receipt = receipt.frozenTaskIds := rfl

/-- 目标清单与当前批次状态/任务无关：换代不会改变旧动作要清理的 id。 -/
theorem replay_targets_independent_of_current (receipt : Receipt) (_batch : Batch) :
    replayAbortTargets receipt = receipt.frozenTaskIds := rfl

/-- 冻结清单之外的任务（例如 Resume 新任务）永远不会被旧动作的 abort 命中。 -/
theorem abort_never_targets_new_generation
    (receipt : Receipt) (newTask : Nat)
    (h : newTask ∉ receipt.frozenTaskIds) : newTask ∉ replayAbortTargets receipt := h

/-! ## ABA：入口读到的修订就是 CAS 基准

真机复核：只比较“状态枚举相等”挡不住 Running A → Pause → Resume B → Running B：
旧 Cancel/Pause 会用 B 的修订去 CAS，把新世代取消/暂停。入口必须保留权威记录的
**修订号**作为基准，任何中间写入都会让 CAS 失败。 -/

/-- 动作入口读到的权威状态：状态枚举 + 记录修订。 -/
structure Observed where
  state : Nat
  revision : Nat
  deriving DecidableEq, Repr

/-- 提交时的 CAS 判定：只有当前修订等于入口读到的修订才允许写入。 -/
def casAccepts (observed current : Observed) : Bool :=
  decide (observed.revision = current.revision)

/-- ABA 反例：枚举相同（Running A / Running B）但修订已跳过两代 → 拒绝。 -/
theorem aba_same_enum_new_revision_rejected :
    casAccepts ⟨1, 10⟩ ⟨1, 12⟩ = false := by
  decide

/-- exact 绑定：修订相同才接受（枚举自然相同）。 -/
theorem cas_accepts_same_revision : casAccepts ⟨1, 10⟩ ⟨1, 10⟩ = true := by
  decide

/-- 旧动作因 CAS 失败不改变新世代的状态（不做“枚举相等就写”的降级）。 -/
def applyIfCas (observed current : Observed) (newState : Nat) : Nat :=
  if casAccepts observed current then newState else current.state

theorem stale_action_leaves_current_state (observed current : Observed) (newState : Nat)
    (h : observed.revision ≠ current.revision) :
    applyIfCas observed current newState = current.state := by
  have hcas : casAccepts observed current = false := by
    simp [casAccepts, h]
  simp [applyIfCas, hcas]

/-- ABA 之后用新 request 重新读取（拿到 B 的修订）则可以正常操作 B。 -/
theorem fresh_request_after_aba_works (current : Observed) (newState : Nat) :
    applyIfCas current current newState = newState := by
  simp [applyIfCas, casAccepts]

/-- 缺记录（Proposed）时首次写入必须是 only-create，不能以“无期望修订”盲写覆盖并发写入。 -/
structure FirstWrite where
  hasRecord : Bool
  createOnly : Bool
  expectedRevision : Option Nat
  deriving DecidableEq, Repr

def firstWriteAllowed (write : FirstWrite) : Bool :=
  if write.hasRecord then write.expectedRevision.isSome else write.createOnly

theorem proposed_first_write_needs_create_only :
    firstWriteAllowed ⟨false, true, none⟩ = true := by
  decide

theorem blind_expectedless_update_rejected :
    firstWriteAllowed ⟨false, false, none⟩ = false := by
  decide

/-! ## 冻结任务可能不在 durable store 里：abort 收尾跳过 `KeyNotFoundException`

`IDurableTasks.AbortAsync` 对不存在的任务记录抛 `KeyNotFoundException`。冻结清单里的 id 不保证
存在（Resume 崩溃窗、留存窗口回收），所以收尾必须把“任务不存在”当作“没有需要阻止的执行世代”，
而不是让已经提交了状态 fence 的动作失败。 -/

/-- 对单个任务 id 调 `AbortAsync` 的结果。 -/
inductive AbortResult where
  /-- 记录存在：置位 AbortRequested（已持久化终态是 no-op），不抛异常。 -/
  | aborted
  /-- 记录不存在（从未创建，或终态任务已过留存窗口被回收）：抛 `KeyNotFoundException`。 -/
  | keyNotFound
  /-- 与存在性无关的其它异常（I/O、存储冲突重试耗尽、取消等）。 -/
  | transportFailed
  deriving DecidableEq, Repr

/-- durable store 的可观察部分：每个任务记录是否存在，以及与存在性无关的故障注入。 -/
structure DurableStore where
  present : Nat → Bool
  transportFails : Nat → Bool

/-- `IDurableTasks.AbortAsync` 契约。 -/
def durableAbort (store : DurableStore) (id : Nat) : AbortResult :=
  if store.transportFails id then .transportFailed
  else if store.present id then .aborted
  else .keyNotFound

/-- 一次收尾：按冻结清单顺序实际发出的 abort 调用（含失败的那一次）与是否有异常上抛。 -/
structure AbortTail where
  issued : List Nat
  failed : Bool
  deriving DecidableEq, Repr

/-- 修复前规则（没有 catch）：第一个非 `aborted` 的结果就把异常上抛，其后的冻结 id 不再处理。 -/
def strictAbortTail (store : DurableStore) : List Nat → AbortTail
  | [] => ⟨[], false⟩
  | id :: rest =>
    match durableAbort store id with
    | .aborted =>
      let tail := strictAbortTail store rest
      ⟨id :: tail.issued, tail.failed⟩
    | .keyNotFound => ⟨[id], true⟩
    | .transportFailed => ⟨[id], true⟩

/-- 现行规则（`ApplyPendingAbortsAsync`）：只 catch `KeyNotFoundException` 并继续下一个；
其它异常照常上抛（同 requestId 重试会重放同一份冻结清单）。 -/
def skippingAbortTail (store : DurableStore) : List Nat → AbortTail
  | [] => ⟨[], false⟩
  | id :: rest =>
    match durableAbort store id with
    | .aborted | .keyNotFound =>
      let tail := skippingAbortTail store rest
      ⟨id :: tail.issued, tail.failed⟩
    | .transportFailed => ⟨[id], true⟩

/-- 一次 Pause/Cancel（新执行或同载荷重放）对外可观察的结果。 -/
structure ActionOutcome where
  /-- 回执与状态（同事务，收尾之前已提交）。 -/
  snapshot : Snapshot
  /-- 实际发出的 abort 调用（对应测试替身 `RecordingDurableTasks.Aborts`）。 -/
  abortsIssued : List Nat
  /-- 调用方是否看到成功（没有异常从收尾上抛）。 -/
  reportsSuccess : Bool
  deriving DecidableEq, Repr

/-- 状态 fence（回执 + 状态同事务）先提交，再按 `replayAbortTargets`（冻结清单）收尾。 -/
def runStateAction (tail : DurableStore → List Nat → AbortTail)
    (store : DurableStore) (receipt : Receipt) : ActionOutcome :=
  let result := tail store (replayAbortTargets receipt)
  { snapshot := atomicApply true, abortsIssued := result.issued, reportsSuccess := !result.failed }

/-- C# 回归用例的形状：Start 建出的任务 0 仍在 store 里；Resume 崩溃窗 claim 的任务 1 从未建出来。
active 与 resume-claim 两条 batch-task 记录都指向任务 1，所以冻结清单是 `[1, 1]`。 -/
def crashWindowStore : DurableStore := ⟨fun id => id == 0, fun _ => false⟩

/-- 崩溃窗之后的 Pause/Cancel 回执（`operation` 字段与本节无关）。 -/
def crashWindowReceipt : Receipt := ⟨[1, 1], 0⟩

/-! ### 修复前（没有 catch）的最小反例 -/

/-- 反例①：状态 fence 已提交（回执与状态都在），动作却以 KeyNotFound 失败，第二个冻结 id 也没处理；
只要该任务仍不存在，同 requestId 重放读到同一份冻结清单，会在同一个 id 上再次失败。 -/
theorem strict_missing_task_fails_after_fence :
    runStateAction strictAbortTail crashWindowStore crashWindowReceipt
      = ⟨⟨true, true⟩, [1], false⟩ := by
  decide

/-- 反例②（只完成一半）：缺失 id 之后的冻结 id 一律收不到 abort，即便任务 2 仍然存在。 -/
theorem strict_missing_task_skips_later_frozen :
    runStateAction strictAbortTail ⟨fun id => id == 2, fun _ => false⟩ ⟨[1, 2], 0⟩
      = ⟨⟨true, true⟩, [1], false⟩ := by
  decide

/-- 反例③：同一回执、都没有 I/O 故障，只因冻结任务是否存在，动作对外结果就不同。 -/
theorem strict_outcome_depends_on_presence :
    runStateAction strictAbortTail ⟨fun _ => false, fun _ => false⟩ ⟨[1], 0⟩
      ≠ runStateAction strictAbortTail ⟨fun _ => true, fun _ => false⟩ ⟨[1], 0⟩ := by
  decide

private theorem strictAbortTail_failed_of_missing (store : DurableStore) :
    ∀ ids : List Nat, (∃ id ∈ ids, store.present id = false) →
      (strictAbortTail store ids).failed = true := by
  intro ids
  induction ids with
  | nil =>
    intro h
    obtain ⟨_, hmem, _⟩ := h
    cases hmem
  | cons id rest ih =>
    intro h
    cases ht : store.transportFails id
    · cases hp : store.present id
      · simp [strictAbortTail, durableAbort, ht, hp]
      · have hrest : ∃ x ∈ rest, store.present x = false := by
          obtain ⟨x, hmem, hx⟩ := h
          cases List.mem_cons.mp hmem with
          | inl hxid => subst hxid; rw [hp] at hx; cases hx
          | inr hxrest => exact ⟨x, hxrest, hx⟩
        simp [strictAbortTail, durableAbort, ht, hp, ih hrest]
    · simp [strictAbortTail, durableAbort, ht]

/-- 旧规则下这不是个别现象：只要冻结清单里有一个任务不存在（例如更早世代的终态任务已过留存窗口），
每一次 Pause/Cancel 都会在提交状态 fence 之后对调用方报失败。 -/
theorem strict_any_missing_frozen_task_fails_action (store : DurableStore) (receipt : Receipt)
    (h : ∃ id ∈ receipt.frozenTaskIds, store.present id = false) :
    (runStateAction strictAbortTail store receipt).reportsSuccess = false ∧
      (runStateAction strictAbortTail store receipt).snapshot = atomicApply true := by
  simp [runStateAction, replayAbortTargets, strictAbortTail_failed_of_missing store _ h]

/-! ### 现行规则：缺失的冻结任务被跳过 -/

private theorem skippingAbortTail_ignores_presence (s₁ s₂ : DurableStore)
    (h : s₁.transportFails = s₂.transportFails) :
    ∀ ids : List Nat, skippingAbortTail s₁ ids = skippingAbortTail s₂ ids := by
  intro ids
  induction ids with
  | nil => rfl
  | cons id rest ih =>
    have hf : s₁.transportFails id = s₂.transportFails id := congrFun h id
    cases ht : s₂.transportFails id
    · cases hp₁ : s₁.present id <;> cases hp₂ : s₂.present id <;>
        simp [skippingAbortTail, durableAbort, hf, ht, hp₁, hp₂, ih]
    · simp [skippingAbortTail, durableAbort, hf, ht]

private theorem skippingAbortTail_of_no_transport (store : DurableStore) :
    ∀ ids : List Nat, (∀ id ∈ ids, store.transportFails id = false) →
      skippingAbortTail store ids = ⟨ids, false⟩ := by
  intro ids
  induction ids with
  | nil => intro _; rfl
  | cons id rest ih =>
    intro h
    have ht : store.transportFails id = false := h id (List.mem_cons_self ..)
    have hrest : ∀ x ∈ rest, store.transportFails x = false :=
      fun x hx => h x (List.mem_cons_of_mem _ hx)
    cases hp : store.present id <;>
      simp [skippingAbortTail, durableAbort, ht, hp, ih hrest]

private theorem skippingAbortTail_issued_sub (store : DurableStore) :
    ∀ ids : List Nat, ∀ x ∈ (skippingAbortTail store ids).issued, x ∈ ids := by
  intro ids
  induction ids with
  | nil => intro x hx; simp [skippingAbortTail] at hx
  | cons id rest ih =>
    intro x hx
    cases ht : store.transportFails id
    · cases hp : store.present id
      · simp only [skippingAbortTail, durableAbort, ht, hp] at hx
        cases List.mem_cons.mp hx with
        | inl hxid => exact hxid ▸ List.mem_cons_self ..
        | inr hxrest => exact List.mem_cons_of_mem _ (ih x hxrest)
      · simp only [skippingAbortTail, durableAbort, ht, hp] at hx
        cases List.mem_cons.mp hx with
        | inl hxid => exact hxid ▸ List.mem_cons_self ..
        | inr hxrest => exact List.mem_cons_of_mem _ (ih x hxrest)
    · simp [skippingAbortTail, durableAbort, ht] at hx
      exact hx ▸ List.mem_cons_self ..

private theorem skippingAbortTail_failed_iff (store : DurableStore) :
    ∀ ids : List Nat, (skippingAbortTail store ids).failed = true ↔
      ∃ id ∈ ids, store.transportFails id = true := by
  intro ids
  induction ids with
  | nil => simp [skippingAbortTail]
  | cons id rest ih =>
    cases ht : store.transportFails id
    · cases hp : store.present id <;>
        simp [skippingAbortTail, durableAbort, ht, hp, ih]
    · simp [skippingAbortTail, durableAbort, ht]

/-- 动作结果与冻结任务是否存在无关：两个 store 只在“哪些任务记录存在”上不同（I/O 故障相同），
Pause/Cancel 的回执、状态、发出的 abort 与对外结果完全一致。 -/
theorem missing_tasks_do_not_change_action_outcome (s₁ s₂ : DurableStore) (receipt : Receipt)
    (h : s₁.transportFails = s₂.transportFails) :
    runStateAction skippingAbortTail s₁ receipt = runStateAction skippingAbortTail s₂ receipt := by
  simp [runStateAction, skippingAbortTail_ignores_presence s₁ s₂ h]

/-- 不会因为任务缺失而失败：没有其它 I/O 故障时，无论冻结任务存在与否，动作都报告成功、
状态 fence 已提交，并且逐个对冻结清单里的每个 id 都发出了 abort（不在缺失 id 处中断）。 -/
theorem missing_tasks_never_fail_action (store : DurableStore) (receipt : Receipt)
    (h : ∀ id ∈ receipt.frozenTaskIds, store.transportFails id = false) :
    runStateAction skippingAbortTail store receipt
      = ⟨atomicApply true, receipt.frozenTaskIds, true⟩ := by
  simp [runStateAction, replayAbortTargets, skippingAbortTail_of_no_transport store _ h]

/-- 只 abort 冻结 id：对任意 store（含缺失任务与 I/O 故障），发出的 abort 都来自回执冻结的清单。 -/
theorem missing_task_aborts_only_frozen (store : DurableStore) (receipt : Receipt) (id : Nat)
    (h : id ∈ (runStateAction skippingAbortTail store receipt).abortsIssued) :
    id ∈ receipt.frozenTaskIds :=
  skippingAbortTail_issued_sub store receipt.frozenTaskIds id h

/-- 跳过缺失任务不会扩大打击面：不在冻结清单里的任务（例如之后 Resume 的新世代任务）
无论在 store 里是否存在，都收不到旧动作的 abort。 -/
theorem missing_task_aborts_never_target_new_generation (store : DurableStore) (receipt : Receipt)
    (newTask : Nat) (h : newTask ∉ receipt.frozenTaskIds) :
    newTask ∉ (runStateAction skippingAbortTail store receipt).abortsIssued :=
  fun hmem => h (missing_task_aborts_only_frozen store receipt newTask hmem)

/-- catch 只针对“任务不存在”：其它异常仍让动作对调用方失败（同 requestId 重试会重放冻结清单），
缺失本身永远不会成为失败原因。 -/
theorem only_transport_failure_fails_action (store : DurableStore) (receipt : Receipt) :
    (runStateAction skippingAbortTail store receipt).reportsSuccess = false ↔
      ∃ id ∈ receipt.frozenTaskIds, store.transportFails id = true := by
  simp only [runStateAction, replayAbortTargets, Bool.not_eq_false']
  exact skippingAbortTail_failed_iff store receipt.frozenTaskIds

/-- C# 回归用例的形状（崩溃窗之后的 Pause/Cancel）：状态 fence 已提交，两个冻结 id 都发了 abort，
动作报告成功，结果与任务 1 当初是否建出来无关。 -/
theorem crash_window_action_commits_and_skips_missing :
    runStateAction skippingAbortTail crashWindowStore crashWindowReceipt
        = ⟨⟨true, true⟩, [1, 1], true⟩ ∧
      runStateAction skippingAbortTail crashWindowStore crashWindowReceipt
        = runStateAction skippingAbortTail ⟨fun _ => true, fun _ => false⟩ crashWindowReceipt := by
  decide

end LongeFormal.Novel.StateTransitionAtomicity
