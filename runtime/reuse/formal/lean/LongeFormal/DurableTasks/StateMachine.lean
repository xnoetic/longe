/-
# LongeFormal.DurableTasks.StateMachine —— durable task 状态机与调度裁决的 Lean 模型

## 对应 C# 源
- `src/Longe.DurableTasks/DurableTaskStates.cs`：`DurableTaskStateKind`/`DurableTaskOutcome`/
  `DurableTaskWait` 词汇（pending/running/waiting/completing/terminal；completed/faulted/
  cancelled/orphaned/dead-letter；waiting{on, policy}）。
- `extensions/longe-plugin-durable-tasks/DurableTaskEngine.cs` `DurableTaskTransitions`：
  Claim / ReleaseToPending / EnterWaiting / WakeToPending / Advance / EnterCompleting /
  Settle / EnterAbortJoin / SetAbort / Migrate / SetHold（行 28-200）。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`
  - `AdjudicateAsync`（行 287-328）：terminal→GC 通道；非本 authority 跳过；按 State 分派。
  - `TryClaimAsync`（行 330-366）：定义不可解析 → hold pending；可解析 → CAS claim+派生 flight。
  - `AdjudicateRunningAsync`（行 368-392）：无活跃 flight 的孤立 claim → ReleaseToPending。
  - `AdjudicateWaitingAsync`（行 394-448）：abort→AdjudicateAbortAsync；abort-join→级联+join
    结算；time 到期→wake；children→EvaluateChildrenWaitAsync；signal/null→不动。
  - `EvaluateChildrenWaitAsync`（行 450-526）：manifest 畸形→faulted；child 物理缺失→faulted；
    failFast+失败→级联 abort+wake；allSettled→wake。
  - `AdjudicateCompletingAsync`（行 528-554）：abort 先走 `AdjudicateAbortAsync`
    （与 pending/waiting 同判，durabletasks-completing-abort 修复后行为）；
    否则非后台子任务全终态即按既有 Outcome 结算。
  - `AdjudicateAbortAsync`（行 549-617）：级联→有活跃非后台子任务→EnterAbortJoin；缺定义→
    orphaned；否则定义收尾→cancelled。
  - `RunFlightAsync`（行 704-720）：flight loop 顶序 = terminal? → claim fence → abort。
  - `RunAbortSettlementAsync`（行 868-932）：与 AdjudicateAbortAsync 同构。
- `extensions/longe-plugin-durable-tasks/DurableTaskRunContext.cs` `CommitAsync`（行 46-96）：
  终态/claim-世代/AbortRequested 三栅栏先于 CAS 写。
- `extensions/longe-plugin-durable-tasks/DurableTaskService.cs` `AbortAsync`（行 156-202）：
  终态丢弃迟到取消；已 AbortRequested 幂等；否则 CAS SetAbort。

## 建模假设
- 记录面抽象为 `Rec`：state/abort/outcome/waitOn/failFast/abortJoinMemo；Revision/Etag/时间戳
  不进判定；CAS 竞争归约为「读到的记录+当时环境」的单步裁决。
- 外部环境抽象为 `Env` 谓词（定义可解析、wakeAt 到期、manifest 良构、child 缺失、非后台
  子任务全终态/存在活跃/有失败、本实例有无活跃 flight）——与 C# 一致：C# 也是非事务快照。
- 每步 = 调度器单拍能落盘的一次 CAS；CAS 败者重试不改变可达集，不建模重试计数。
- flight 内 `definition.RunAsync` 返回的 StepResult 抽象为环境给定的提交意图；本文件只管
  记录面的裁决，不管定义内部逻辑（hosted run 的阶段机见 HostedRun.lean）。

## 抽象掉的东西
- storage etag/Revision/UpdatedAt/tombstone 压缩细节（幂等维度见 Idempotency.lean）。
- 定义迁移（Migrate 只换 checkpoint+DefinitionVersion，不改变本模型关心的 state 维度）。
- GC/pinned 细节：只建模「terminal 不再迁移」这一条。
-/

namespace LongeFormal.DurableTasks.StateMachine

inductive State where
  | pending | running | waiting | completing | terminal
  deriving DecidableEq, Repr

inductive Outcome where
  | completed | faulted | cancelled | orphaned | deadLetter
  deriving DecidableEq, Repr

inductive WaitOn where
  | time | children | signal
  deriving DecidableEq, Repr

/-- 记录面：只留裁决所需字段。 -/
structure Rec where
  state : State
  abort : Bool := false            -- DurableTaskRecord.AbortRequested
  outcome : Option Outcome := none -- completing/terminal 的 Outcome
  waitOn : Option WaitOn := none   -- Wait.On（waiting 时非空）
  waitFailFast : Bool := false     -- Wait.Policy == FailFast
  abortJoin : Bool := false        -- memos["$durable.abortJoin"] 已写（EnterAbortJoin 恒写 cancelled）
  deriving DecidableEq, Repr

/-- 调用时刻的外部环境谓词。 -/
structure Env where
  defAvailable : Bool      -- ResolveDefinition → Definition/Migration
  flightAlive : Bool       -- 本实例有该任务的未完成 flight
  wakeDue : Bool           -- declared wakeAt ≤ now
  childrenManifest : Bool  -- waiting{children} 的 children 清单良构
  childMissing : Bool      -- 声明的子任务物理缺失
  childrenAllTerminal : Bool -- 非后台子任务全部终态（含「没有子任务」）
  hasActiveChildren : Bool   -- 存在非终态非后台子任务
  childFailed : Bool         -- 有终态子任务的 outcome ≠ completed
  abortAwaitingPeer : Bool := false -- 定义报告「结局未知」：AwaitingPeer，或实现结算接口的定义抛异常
  deriving DecidableEq, Repr

/-- 一次裁决的落盘效果。 -/
inductive Act where
  | claim                -- pending → running{claim=gen} 并派生 flight
  | hold                 -- pending 保持，写 HoldReason（missing-definition/too-new/...）
  | releaseToPending     -- running 孤立 claim → pending
  | wakeToPending        -- waiting → pending
  | abortJoin            -- → waiting{children,failFast} + abortJoin memo
  | parkAbortRetry       -- → waiting{signal}（保留 abort 标记，下轮重试定义收尾）
  | settle (o : Outcome) -- → terminal{o}
  | none                 -- 本轮无写
  deriving DecidableEq, Repr

/-- 修复前（#1210）：`AbortAsync` 返回即视为已收尾，调度器无条件 `Settle(Cancelled)`——
不管定义报告的是「远端仍在跑」。 -/
def abortSettleLegacy (env : Env) : Act :=
  if env.hasActiveChildren then .abortJoin
  else if !env.defAvailable then .settle .orphaned
  else .settle .cancelled

/-- 结算定义在一次收尾调用里的结局（`RunAbortDefinitionAsync` 看到的东西）。 -/
inductive AbortOutcome where
  /-- 报告 `Settled`：副作用已收敛。 -/
  | settled
  /-- 报告 `AwaitingPeer`：外部对端未确认停止。 -/
  | awaitingPeer
  /-- 抛 `OperationCanceledException`（收尾拿到的 token 已被取消，或调度器停机）。 -/
  | threwCancelled
  /-- 抛其它异常（审计写失败、配额控制库瞬态、wire 中断……）。 -/
  | threwOther
  deriving DecidableEq, Repr

/-- 旧规则（返工 A 修复前）：`AbortAsync` 抛出的 `OperationCanceledException` 被 rethrow
给外层，外层只记诊断就吞掉；其它异常同样只记诊断——两者都被当成「已收尾」并
`Settle(Cancelled)`。`AwaitingPeer` 是唯一被尊重的信号；**取消异常尤其致命**：
`RunFlightAsync` 当时把已经取消的 `abortSignal` 交给收尾，收尾一开始就抛取消，
于是「对端未确认停止」的记录被当场终态化。 -/
def awaitingPeerSignalLegacy (settlementDefined : Bool) (outcome : AbortOutcome) : Bool :=
  settlementDefined && outcome == .awaitingPeer

/-- 修复后（返工 A）：实现 `IDurableTaskAbortSettlement` 的定义**任何**非 `Settled`
结局（含取消异常）都是「结局未知」⇒ 停车重试；普通 `IDurableTaskAbortDefinition`
仍按旧语义（恒 false，调用方记诊断后照常结算）。 -/
def awaitingPeerSignal (settlementDefined : Bool) (outcome : AbortOutcome) : Bool :=
  settlementDefined && outcome != .settled

/-- `AdjudicateAbortAsync`/`RunAbortSettlementAsync`（行 549-617、868-932，修复后）：
级联取消 → 仍有活跃非后台子任务则进入 abort-join；定义报告「结局未知」
（`AwaitingPeer`，或实现结算接口的定义抛任何异常）→ park 成可观察 waiting{signal}
并下轮重试，**不结算终态**；否则缺定义 → orphaned；有定义 →（收尾后）cancelled。
收尾细节不建模。 -/
def abortSettle (env : Env) : Act :=
  if env.hasActiveChildren then .abortJoin
  else if env.abortAwaitingPeer then .parkAbortRetry
  else if !env.defAvailable then .settle .orphaned
  else .settle .cancelled

/-- **回归（返工 A）**：结算定义的任何非 `Settled` 结局（含取消异常）都视为「结局未知」。 -/
theorem any_abort_failure_is_awaiting_peer (outcome : AbortOutcome)
    (h : outcome ≠ AbortOutcome.settled) :
    awaitingPeerSignal true outcome = true := by
  cases outcome <;> simp [awaitingPeerSignal] at h ⊢

/-- 返工 A 的取消异常特例：收尾拿到已取消的 token 也照样停车。 -/
theorem cancelled_exception_is_awaiting_peer :
    awaitingPeerSignal true AbortOutcome.threwCancelled = true := by decide

/-- 返工 A 的边界：普通 `IDurableTaskAbortDefinition` 抛异常仍是旧语义（不 park）。 -/
theorem plain_definition_exception_keeps_legacy (outcome : AbortOutcome) :
    awaitingPeerSignal false outcome = false := by
  cases outcome <;> simp [awaitingPeerSignal]

/-- 定义自报已收尾 ⇒ 正常结算。 -/
theorem settled_definition_settles :
    awaitingPeerSignal true AbortOutcome.settled = false := by decide

/-- **旧规则反例（返工 A）**：取消异常被外层吞掉 ⇒ 旧规则认为「已收尾」。 -/
theorem legacy_cancelled_exception_settles :
    awaitingPeerSignalLegacy true AbortOutcome.threwCancelled = false := by decide

/-- **旧规则反例（返工 A，状态级）**：收尾抛取消异常时旧规则仍 `Settle(Cancelled)`——
对端未确认停止就终态化，配额与会话占用再无人结算（等价于 `abortSettleLegacy` 不看
`abortAwaitingPeer`）。 -/
theorem legacy_cancelled_exception_settles_terminal :
    awaitingPeerSignalLegacy true AbortOutcome.threwCancelled = false
      ∧ abortSettleLegacy
          { defAvailable := true, flightAlive := false, wakeDue := false,
            childrenManifest := true, childMissing := false, childrenAllTerminal := true,
            hasActiveChildren := false, childFailed := false,
            abortAwaitingPeer := awaitingPeerSignalLegacy true AbortOutcome.threwCancelled }
        = .settle .cancelled := by
  decide

/-- `AdjudicateWaitingAsync`（行 394-448）+ `EvaluateChildrenWaitAsync`（行 450-526）。 -/
def adjudicateWaiting (r : Rec) (env : Env) : Act :=
  if r.abort then abortSettle env
  else if r.abortJoin then
    -- abort-join：子树未齐则不动；齐则按 memo（恒 cancelled）结算
    if env.childrenAllTerminal then .settle .cancelled else .none
  else match r.waitOn with
    | some .time => if env.wakeDue then .wakeToPending else .none
    | some .children =>
      if !env.childrenManifest then .settle .faulted      -- task/children-manifest
      else if env.childMissing then .settle .faulted      -- task/child-missing
      else if env.childFailed && r.waitFailFast then .wakeToPending
      else if env.childrenAllTerminal then .wakeToPending
      else .none
    | _ => .none   -- signal / waitOn 缺席：本轮不动（见下「signal 死等」讨论）

/-- `AdjudicateCompletingAsync`（行 528-554，修复后）：abort 与 pending/waiting
同判——级联+按需 abort-join+结算 cancelled；无 abort 才按既有 outcome 结算。
（修复前不检查 `r.abort` 的反例见 finding durabletasks-completing-abort。） -/
def adjudicateCompleting (r : Rec) (env : Env) : Act :=
  if r.abort then abortSettle env
  else if env.childrenAllTerminal then .settle (r.outcome.getD .completed) else .none

/-- `AdjudicateAsync`（行 287-328）：running 分支只处理孤立 claim；
abort 的裁决在 flight 内（`flightTop`）。 -/
def adjudicate (r : Rec) (env : Env) : Act :=
  match r.state with
  | .terminal => .none
  | .pending => if r.abort then abortSettle env
                else if env.defAvailable then .claim else .hold
  | .running => if env.flightAlive then .none else .releaseToPending
  | .waiting => adjudicateWaiting r env
  | .completing => adjudicateCompleting r env

/-- `RunFlightAsync` loop 顶序（行 704-724）：terminal → 退出；claim 失代 → 退出；
AbortRequested → `RunAbortSettlementAsync`（与 abortSettle 同构）。 -/
def flightTop (r : Rec) (claimed : Bool) (env : Env) : Act :=
  if r.state == .terminal then .none
  else if !claimed then .none
  else if r.abort then abortSettle env
  else .none

/-- `CommitAsync` 三栅栏（DurableTaskRunContext.cs 行 58-76）：
终态 / claim 世代失配 / AbortRequested 任一成立即 task/conflict。 -/
def commitAllowed (r : Rec) (claimedForMe : Bool) : Bool :=
  r.state != .terminal && claimedForMe && !r.abort

/-- **回归**：定义报告 `AwaitingPeer` 时取消收尾只 park（保留 abort 与记录可观察），
不结算终态——任意阶段同判。 -/
theorem abort_awaiting_peer_parks (env : Env)
    (hc : env.hasActiveChildren = false) (hp : env.abortAwaitingPeer = true) :
    adjudicate { state := .pending, abort := true } env = .parkAbortRetry
    ∧ adjudicate { state := .completing, abort := true, outcome := some .completed } env
        = .parkAbortRetry := by
  simp [adjudicate, adjudicateCompleting, abortSettle, hc, hp]

/-- **回归（返工 A/3）**：定义抛取消异常（结局未知）时调度器按 AwaitingPeer 处理并 park——
任务不得终态化，配额与会话占用保持到下轮重试成功。 -/
theorem abort_settlement_exception_parks (env : Env)
    (hc : env.hasActiveChildren = false)
    (hp : env.abortAwaitingPeer = awaitingPeerSignal true AbortOutcome.threwCancelled) :
    adjudicate { state := .pending, abort := true } env = .parkAbortRetry
      ∧ adjudicate { state := .completing, abort := true, outcome := some .completed } env
          = .parkAbortRetry := by
  have hpeer : env.abortAwaitingPeer = true := by
    rw [hp]; decide
  simp [adjudicate, adjudicateCompleting, abortSettle, hc, hpeer]

/-- 修复前的对照反例：远端仍在跑（`AwaitingPeer`）时旧规则照样结算 cancelled——
任务提前终态化，配额与会话占用再无人结算。 -/
theorem legacy_abort_settles_while_peer_running :
    ∃ env : Env,
      env.abortAwaitingPeer = true ∧ env.hasActiveChildren = false
        ∧ env.defAvailable = true ∧ abortSettleLegacy env = .settle .cancelled := by
  refine ⟨{ defAvailable := true, flightAlive := false, wakeDue := false,
            childrenManifest := true, childMissing := false, childrenAllTerminal := true,
            hasActiveChildren := false, childFailed := false,
            abortAwaitingPeer := true }, rfl, rfl, rfl, ?_⟩
  simp [abortSettleLegacy]

-- ============ 正面定理 ============

/-- 终态吸收：terminal 记录不再有裁决写。 -/
theorem terminal_absorbing (r : Rec) (env : Env) (h : r.state = .terminal) :
    adjudicate r env = .none := by
  simp [adjudicate, h]

/-- flight 在终态上无写（直接退出）。 -/
theorem flight_terminal_quiet (r : Rec) (claimed : Bool) (env : Env)
    (h : r.state = .terminal) : flightTop r claimed env = .none := by
  simp [flightTop, h]

/-- claim 失代的 flight 无写（claim fence）。 -/
theorem flight_unclaimed_quiet (r : Rec) (env : Env)
    (h : r.state ≠ .terminal) : flightTop r false env = .none := by
  simp [flightTop, h]

/-- pending+abort+无活跃子任务+有定义 ⇒ 本轮即 settle cancelled。 -/
theorem abort_pending_no_children_settles (env : Env)
    (hc : env.hasActiveChildren = false) (hd : env.defAvailable = true)
    (hp : env.abortAwaitingPeer = false) :
    adjudicate { state := .pending, abort := true } env = .settle .cancelled := by
  simp [adjudicate, abortSettle, hc, hd, hp]

/-- pending+abort+无活跃子任务+缺定义 ⇒ 孤儿终态。 -/
theorem abort_pending_no_def_orphans (env : Env)
    (hc : env.hasActiveChildren = false) (hd : env.defAvailable = false)
    (hp : env.abortAwaitingPeer = false) :
    adjudicate { state := .pending, abort := true } env = .settle .orphaned := by
  simp [adjudicate, abortSettle, hc, hd, hp]

/-- pending+abort+有活跃子任务 ⇒ 先进入 abort-join（级联后等待）。 -/
theorem abort_pending_with_children_joins (env : Env)
    (hc : env.hasActiveChildren = true) :
    adjudicate { state := .pending, abort := true } env = .abortJoin := by
  simp [adjudicate, abortSettle, hc]

/-- abort-join 等齐子树终态后按 memo 结算为 cancelled。 -/
theorem abortJoin_settles_cancelled_when_children_done (env : Env)
    (hd : env.childrenAllTerminal = true) :
    adjudicate { state := .waiting, abortJoin := true, waitOn := some .children,
                 waitFailFast := true }
               env = .settle .cancelled := by
  simp [adjudicate, adjudicateWaiting, hd]

/-- abort-join 未齐不动。 -/
theorem abortJoin_waits (env : Env)
    (hd : env.childrenAllTerminal = false) :
    adjudicate { state := .waiting, abortJoin := true, waitOn := some .children,
                 waitFailFast := true }
               env = .none := by
  simp [adjudicate, adjudicateWaiting, hd]

/-- children-manifest 畸形判 faulted（非成功路径）。 -/
theorem children_wait_bad_manifest_faults (env : Env)
    (hm : env.childrenManifest = false) :
    adjudicate { state := .waiting, waitOn := some .children } env = .settle .faulted := by
  simp [adjudicate, adjudicateWaiting, hm]

/-- waiting{signal} 无 abort 是死等态（routines 依赖 abort 唤醒）。 -/
theorem signal_wait_dead_park (env : Env) :
    adjudicate { state := .waiting, waitOn := some .signal } env = .none := by
  simp [adjudicate, adjudicateWaiting]

/-- running+孤立 claim ⇒ 释回 pending（checkpoint/abort 保留）。 -/
theorem running_orphan_released (env : Env) (hf : env.flightAlive = false) :
    adjudicate { state := .running } env = .releaseToPending := by
  simp [adjudicate, hf]

/-- abort 已落盘 ⇒ 本世代一切 commit 被拒（结算与取消的 CAS 顺序裁决）。 -/
theorem abort_fences_commit (r : Rec) (claimed : Bool) (h : r.abort = true) :
    commitAllowed r claimed = false := by
  simp [commitAllowed, h]

-- ===== 修复后行为（原反例 finding durabletasks-completing-abort 不再成立）=====

/-- completing+abort+有活跃子任务 ⇒ 与 pending 同判进入 abort-join（级联后等待），
修复后 abort 不再被吞。 -/
theorem completing_abort_joins_like_pending (env : Env)
    (ha : env.hasActiveChildren = true) :
    adjudicate { state := .completing, abort := true, outcome := some .completed } env
      = .abortJoin
    ∧ adjudicate { state := .pending, abort := true } env = .abortJoin :=
  ⟨by simp [adjudicate, adjudicateCompleting, abortSettle, ha],
   by simp [adjudicate, abortSettle, ha]⟩

/-- completing+abort+子任务已全终态+有定义 ⇒ 结算 cancelled 而非已提交的
completed——abort 落盘一定兑现，不会静默按原 outcome 结算。 -/
theorem completing_abort_settles_cancelled (env : Env)
    (hc : env.hasActiveChildren = false) (hd : env.defAvailable = true)
    (hp : env.abortAwaitingPeer = false) :
    adjudicate { state := .completing, abort := true, outcome := some .completed } env
      = .settle .cancelled := by
  simp [adjudicate, adjudicateCompleting, abortSettle, hc, hd, hp]

-- 修复后求值输出
#eval adjudicate { state := .completing, abort := true, outcome := some .completed }
        { defAvailable := true, flightAlive := true, wakeDue := false,
          childrenManifest := true, childMissing := false,
          childrenAllTerminal := false, hasActiveChildren := true, childFailed := false }
-- Act.abortJoin —— completing 上 abort 与 pending 同判

#eval adjudicate { state := .pending, abort := true }
        { defAvailable := true, flightAlive := true, wakeDue := false,
          childrenManifest := true, childMissing := false,
          childrenAllTerminal := false, hasActiveChildren := true, childFailed := false }
-- Act.abortJoin —— 同条件 pending 进入取消收尾（行为一致）

end LongeFormal.DurableTasks.StateMachine
