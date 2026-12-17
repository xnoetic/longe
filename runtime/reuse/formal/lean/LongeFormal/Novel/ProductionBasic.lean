/-
# novel-production：批次状态机、预算单调、写入 fence 与恢复幂等

## 对应 C# 源
- `src/Longe.Novel.Production.Local/BatchStateMachine.cs`
  - `CanAct`（审批/启动/暂停/恢复/取消/处置的允许矩阵）；
  - `IsTerminal`（Completed/Cancelled）；
  - `CanTransition`（终态不可逆）。
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `RunInitAsync`：只接 Approved/Running 的代（Paused 必须先经作者 Resume，旧任务不得复活暂停），
    active-task 指向本任务才继续；「无剩余单元」收尾与 `RunBriefStepAsync` 的最后一章收尾**同一规则**：
    `SetStateAsync(Completed, expectedCurrent: Running)` 守卫写入后 `LoadAsync` 回读，
    回读不是 Completed 就返回 `Incomplete`（DeadLetter），否则才 `Done(Completed)`（#1049）；
  - `RunApplyAsync`：`progress.IsDone` 先短路（commit → progress 窗口），
    仅 `Running` 可写，提交与 batch-state 记录 CAS 同事务（写入 fence），
    commit 标记与文档修订同事务；
  - `EnterInFlightAsync`：稳定 in-flight 记录 id + 每次尝试独立 nonce 的 append requestId
    作持久执行权 CAS；
  - `SetStateAsync`：单条 batch-state 记录 + `ExpectedRevision` CAS，终态不可逆。
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ClaimActiveTaskAsync`：同一批次只有一条 active-task 记录（CreateOnly / ExpectedRevision CAS）；
  - `StartBatchAsync` / `ResumeBatchAsync`：先争执行权，再按预生成 `TaskId` 幂等建 durable 任务。

## 建模
批次抽象为 `Batch`：状态、已用调用数、预算上限、已完成步骤集合、执行权持有者。
文档写入与步骤记账抽象为 `Step`（chapter + stepKey）。写入 fence 建模为
“提交附带 batch-state CAS，CAS 失败则本次写入不生效”。

## 抽象掉的东西
- durable task 的 claim generation / etag / 重试上限（由 `DurableTasks.StateMachine` 建模）。
- 模型输出内容与文学质量（不可由证明覆盖）。
- 记录物理布局与 revision 分配（只保留 CAS 成功/失败这一维）。
- 收尾「回读 Running → 写 Completed」之间作者并发暂停/取消的交错：不枚举时序，
  而以“写入发生时批次的实际状态 `b`”参数化——定理对任意 `b` 全称量化，覆盖所有交错结果。
-/

namespace LongeFormal.Novel.ProductionBasic

/-- 批次状态（对应 `ProductionBatchState`）。 -/
inductive BatchState where
  | proposed | approved | running | paused | blocked | completed | cancelled
  deriving DecidableEq, Repr

/-- 暂停/阻塞原因（对应 `ProductionHoldReason`，只保留影响写权的几种）。 -/
inductive Hold where
  | staleContext | outcomeUnknown | stopCondition | budgetExhausted | userRequest
  deriving DecidableEq, Repr

/-- 一次批次步骤（章 + 步骤名）。 -/
structure Step where
  chapter : Nat
  name : String
  deriving DecidableEq, Repr

/-- 批次可观察面。 -/
structure Batch where
  state : BatchState
  spend : Nat
  maxCalls : Nat
  done : List Step
  executing : Option Nat   -- active-task 记录指向的 durable 任务编号
  deriving DecidableEq, Repr

/-- 空批次（Proposed、零消耗）。 -/
def initial (maxCalls : Nat) : Batch :=
  { state := .proposed, spend := 0, maxCalls := maxCalls, done := [], executing := none }

/-- 终态判定（对应 `IsTerminal`）。 -/
def isTerminal (s : BatchState) : Bool :=
  match s with
  | .completed | .cancelled => true
  | _ => false

/-- 状态迁移矩阵（对应 `CanTransition`：终态不可逆，Running 只能由 Approved/Paused/Running 进入）。 -/
def canTransition (pre post : BatchState) : Bool :=
  if isTerminal pre then false
  else match post with
    | .running => match pre with
        | .approved | .paused | .running => true
        | _ => false
    | .approved => pre == .proposed
    | .proposed => false
    | _ => !isTerminal pre

/-- 迁移后的批次。 -/
def transition (b : Batch) (to : BatchState) : Batch :=
  if canTransition b.state to then { b with state := to } else b

/-- 只有 Running 的批次可以落盘正文（写入 fence 的业务条件）。 -/
def canWrite (b : Batch) : Bool := b.state == .running && b.executing.isSome

/-- 预算只缩不扩：一次模型调用把 spend 加一，只有未超预算才允许。 -/
def canCall (b : Batch) : Bool := b.spend + 1 <= b.maxCalls

/-- 记账一次调用（超预算时不变；对应“0 剩余不得调用”）。 -/
def spendOne (b : Batch) : Batch :=
  if canCall b then { b with spend := b.spend + 1 } else b

/-- 完成一个步骤（幂等：已在 `done` 中则不重复追加）。 -/
def markDone (b : Batch) (s : Step) : Batch :=
  if s ∈ b.done then b else { b with done := b.done ++ [s] }

/-! ## 定理 -/

/-- 终态不可逆：任何迁移都不会离开 Completed/Cancelled。 -/
theorem terminal_absorbs (b : Batch) (to : BatchState) (h : isTerminal b.state = true) :
    (transition b to).state = b.state := by
  simp [transition, canTransition, h]

/-- 预算单调：一次调用不会减少已用调用数。 -/
theorem spend_monotone (b : Batch) : b.spend ≤ (spendOne b).spend := by
  unfold spendOne
  split
  · simp
  · exact Nat.le_refl _

/-- 预算不越界：任何调用之后 spend 仍不超过 maxCalls。 -/
theorem spend_bounded (b : Batch) (h : b.spend + 1 ≤ b.maxCalls) :
    (spendOne b).spend ≤ b.maxCalls := by
  have : canCall b = true := by simp [canCall, h]
  simp [spendOne, this]
  exact h

/-- 预算耗尽后 `spendOne` 是恒等：不会因为重试“偷偷”多调用一次。 -/
theorem spend_exhausted_noop (b : Batch) (h : ¬ b.spend + 1 ≤ b.maxCalls) :
    spendOne b = b := by
  have : canCall b = false := by simp [canCall, h]
  simp [spendOne, this]

/-- 暂停后不可写：Paused 的批次 `canWrite = false`（迟到执行不得落盘）。 -/
theorem paused_cannot_write (b : Batch) (h : b.state = .paused) : canWrite b = false := by
  simp [canWrite, h]

/-- 取消后不可写。 -/
theorem cancelled_cannot_write (b : Batch) (h : b.state = .cancelled) : canWrite b = false := by
  simp [canWrite, h]

/-- 阻塞后不可写（outcome-unknown 的批次必须等人工处置）。 -/
theorem blocked_cannot_write (b : Batch) (h : b.state = .blocked) : canWrite b = false := by
  simp [canWrite, h]

/-- 写入需要执行权：`canWrite` 蕴含 active-task 记录指向某个任务。 -/
theorem write_requires_owner (b : Batch) (h : canWrite b = true) : b.executing.isSome := by
  simp [canWrite] at h
  exact h.2

/-- 非执行权持有者不能写：active-task 记录指向别的任务时，本任务的写权判定为假。 -/
def mayWrite (b : Batch) (taskId : Nat) : Bool :=
  match b.executing with
  | some owner => decide (owner = taskId) && decide (b.state = .running)
  | none => false

theorem superseded_cannot_write (b : Batch) (owner taskId : Nat)
    (h : b.executing = some owner) (hne : owner ≠ taskId) :
    mayWrite b taskId = false := by
  simp [mayWrite, h, hne]

/-- 步骤标记幂等：第二次标记同一 (章, 步骤) 不会重复记账。 -/
theorem markDone_idempotent (b : Batch) (s : Step) :
    markDone (markDone b s) s = markDone b s := by
  unfold markDone
  split
  · rfl
  · rename_i h
    have hmem : s ∈ (b.done ++ [s]) := List.mem_append_right _ (List.mem_singleton_self s)
    simp [hmem]

/-- 恢复幂等：已完成的步骤不会被重新执行（用于 commit → progress 窗口的短路）。 -/
def alreadyDone (b : Batch) (s : Step) : Bool :=
  if s ∈ b.done then true else false

theorem recover_skips_done (b : Batch) (s : Step) (h : alreadyDone b s = true) :
    s ∈ b.done := by
  unfold alreadyDone at h
  split at h
  · assumption
  · simp at h

/-- 并发 Start：active-task 记录已存在时，第二个 claim 返回既有 owner（不新建任务）。 -/
def tryClaim (b : Batch) (candidate : Nat) : Option Nat :=
  match b.executing with
  | some existing => some existing
  | none => some candidate

theorem claim_single_owner (b : Batch) (candidate : Nat) (owner : Nat)
    (h : b.executing = some owner) :
    tryClaim b candidate = some owner := by
  simp [tryClaim, h]

/-- 首次 claim 的赢家就是记录下来的 owner。 -/
theorem claim_first_wins (b : Batch) (candidate : Nat) (h : b.executing = none) :
    tryClaim b candidate = some candidate := by
  simp [tryClaim, h]

/-- 带期望当前状态的迁移（Start 期望 Approved、Resume 期望 Paused）：
并发暂停抢先时不再写入 Running。 -/
def guardedTransition (b : Batch) (expected : BatchState) (to : BatchState) : Batch :=
  if b.state = expected then transition b to else b

/-- 并发 Pause 之后，带期望 Approved 的 Start 迁移不会把批次改回 Running。 -/
theorem paused_not_resurrected_by_start (b : Batch) (hpaused : b.state = .paused) :
    (guardedTransition b .approved .running).state = .paused := by
  simp [guardedTransition, hpaused]

/-- 并发 Cancel 之后，迟到的 Running 迁移同样无效（终态不可逆）。 -/
theorem cancelled_not_resurrected (b : Batch) (hcancelled : b.state = .cancelled) (to : BatchState) :
    (transition b to).state = .cancelled := by
  simp [transition, canTransition, isTerminal, hcancelled]

/-- 提交标记记账：恢复时按标记的 spendDelta 记账，与正常路径一致（不因崩溃漏记一次调用）。 -/
def markerSpend (markerDelta : Nat) (b : Batch) : Batch :=
  { b with spend := b.spend + markerDelta }

theorem marker_spend_preserved (b : Batch) (delta : Nat) (h : delta = 1) :
    (markerSpend delta b).spend = b.spend + 1 := by
  simp [markerSpend, h]

/-- 提交标记记录的是本步骤自己的新修订，不是“恢复时读到的当前修订”（作者可能已改稿）。 -/
def markerRevision (ownRevision : Nat) (_currentRevision : Nat) : Nat := ownRevision

theorem marker_keeps_own_revision (own current : Nat) (h : own ≠ current) :
    markerRevision own current ≠ current := by
  simp [markerRevision, h]

/-- 结构复用：基线已有绑定该文档的章节节点时，写稿不会新增第二个章节节点。 -/
def structureWithChapter (nodes : List String) (existingBoundNode : Option String)
    (freshNode : String) : List String :=
  match existingBoundNode with
  | some _ => nodes
  | none => freshNode :: nodes

theorem reuse_does_not_add_node (nodes : List String) (node : String) :
    (structureWithChapter nodes (some node) "ignored").length = nodes.length := by
  simp [structureWithChapter]

/-- 结构节点 upsert：以稳定 nodeId 作为键，重复登记不会让节点数超过原数量 + 1。 -/
def upsertNode (nodes : List String) (nodeId : String) : List String :=
  nodeId :: nodes.filter (fun existing => existing ≠ nodeId)

theorem upsertNode_length_bound (nodes : List String) (nodeId : String) :
    (upsertNode nodes nodeId).length ≤ nodes.length + 1 := by
  have hle : (nodes.filter (fun existing => existing ≠ nodeId)).length ≤ nodes.length :=
    List.length_filter_le _ _
  simp only [upsertNode, List.length_cons]
  exact Nat.succ_le_succ hle

/-- 生成时的基线指针（Canon/Intent 的文档修订；none 表示当时不存在）。 -/
structure BaselinePin where
  canon : Option Nat
  intent : Option Nat
  deriving DecidableEq, Repr

/-- 提交时是否接受按 `pin` 生成的候选：只有当前指针与生成时完全一致才允许。 -/
def baselineAccept (pin current : BaselinePin) : Bool :=
  decide (pin = current)

/-- 只换 pin（基线文档本身没改）也必须拒绝旧生成结果。 -/
theorem repinned_baseline_rejects (pin current : BaselinePin) (h : pin ≠ current) :
    baselineAccept pin current = false := by
  simp [baselineAccept, h]

/-- pin 未变时，head 前进（本批自己写稿）不影响基于该 pin 的提交。 -/
theorem head_advance_keeps_pin (pin : BaselinePin) :
    baselineAccept pin pin = true := by
  simp [baselineAccept]

/-- 未声明 pin 的普通编辑不做串行检查（对应 `NovelReadSet.Baselines = none`）。 -/
def baselineCheck (pin : Option BaselinePin) (current : BaselinePin) : Bool :=
  match pin with
  | none => true
  | some declared => baselineAccept declared current

theorem undeclared_baseline_never_blocks (current : BaselinePin) :
    baselineCheck none current = true := by
  simp [baselineCheck]

/-! ## 无剩余单元时的收尾（#1049）

对应 `NovelBatchEngine.RunInitAsync` 的 `FindNextUnit(...) is null` 分支，与 `RunBriefStepAsync`
最后一章收尾同一规则。`b` 是**写入 Completed 时**批次的实际状态（回读到 Running 之后，
作者可能已并发暂停/取消）。返回 `(写后批次, 任务是否报告 Completed)`。 -/

/-- 修复前：无守卫 `SetStateAsync(Completed)`，且无条件返回 `Done(Completed)`。 -/
def legacyFinishNoRemaining (b : Batch) : Batch × Bool :=
  (transition b .completed, true)

/-- 修复后的写入部分：`SetStateAsync(Completed, expectedCurrent: Running)`。 -/
def finishAfter (b : Batch) : Batch :=
  guardedTransition b .running .completed

/-- 修复后：守卫写入 + 回读，只有回读为 Completed 才报告完成（否则 `Incomplete`）。 -/
def finishNoRemaining (b : Batch) : Batch × Bool :=
  (finishAfter b, (finishAfter b).state == .completed)

/-- 修复前反例一：Paused 的批次被无守卫的 Completed 覆盖（暂停丢失）。 -/
example : (legacyFinishNoRemaining { initial 1 with state := .paused }).1.state = .completed := by
  decide

/-- 修复前反例二：并发取消后批次仍是 Cancelled（写入被静默拒绝），任务却报告完成（谎报）。 -/
example : (legacyFinishNoRemaining { initial 1 with state := .cancelled }).1.state = .cancelled
    ∧ (legacyFinishNoRemaining { initial 1 with state := .cancelled }).2 = true := by
  decide

/-- 修复后同一现场：Paused 保持 Paused 且不报告完成。 -/
example : (finishNoRemaining { initial 1 with state := .paused }).1.state = .paused
    ∧ (finishNoRemaining { initial 1 with state := .paused }).2 = false := by
  decide

/-- 修复后同一现场：Cancelled 保持 Cancelled 且不报告完成。 -/
example : (finishNoRemaining { initial 1 with state := .cancelled }).1.state = .cancelled
    ∧ (finishNoRemaining { initial 1 with state := .cancelled }).2 = false := by
  decide

/-- 非 Running 的批次，收尾不改动批次（守卫挡住）。 -/
theorem finish_nonrunning_unchanged (b : Batch) (h : b.state ≠ .running) :
    finishAfter b = b := by
  simp [finishAfter, guardedTransition, h]

/-- 并发暂停：Paused 保持 Paused，且任务不报告完成。 -/
theorem finish_paused_keeps_pause (b : Batch) (h : b.state = .paused) :
    (finishNoRemaining b).1.state = .paused ∧ (finishNoRemaining b).2 = false := by
  have hun : finishAfter b = b := finish_nonrunning_unchanged b (by simp [h])
  simp [finishNoRemaining, hun, h]

/-- 并发取消：Cancelled 保持 Cancelled，且任务不报告完成。 -/
theorem finish_cancelled_keeps_cancel (b : Batch) (h : b.state = .cancelled) :
    (finishNoRemaining b).1.state = .cancelled ∧ (finishNoRemaining b).2 = false := by
  have hun : finishAfter b = b := finish_nonrunning_unchanged b (by simp [h])
  simp [finishNoRemaining, hun, h]

/-- 报告完成蕴含批次确为 Completed（不再谎报）。 -/
theorem finish_report_sound (b : Batch) (h : (finishNoRemaining b).2 = true) :
    (finishNoRemaining b).1.state = .completed := by
  simpa [finishNoRemaining] using h

/-- 无并发干扰（仍是 Running）时正常收尾成 Completed 并报告完成。 -/
theorem finish_running_completes (b : Batch) (h : b.state = .running) :
    (finishNoRemaining b).1.state = .completed ∧ (finishNoRemaining b).2 = true := by
  simp [finishNoRemaining, finishAfter, guardedTransition, transition, canTransition, isTerminal, h]

end LongeFormal.Novel.ProductionBasic
