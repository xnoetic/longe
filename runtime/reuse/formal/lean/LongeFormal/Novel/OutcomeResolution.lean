/-
# 小说批次：结果未知的人工裁决（N07 `#1049` 受控裁决事务）

## 1. 对应的 C# 源文件与成员锚点
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ResolveUnknownOutcomeAsync`：人工核对外部调用结果（skip / retry-confirmed-unbilled / adopt）。
    修复点：裁决记录（`novel.resolution`）+ 操作回执（`novel.operation`）+ 批次状态（`novel.batch-state`，
    带 `ExpectedRevision` CAS）在**同一个 core 事务**里写入；成功写 `Paused` 且 `HoldReason = null`；
    幂等指纹覆盖完整 adopt 载荷（含真实结果）；事务失败不伪成功、不推进状态。
- `tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`
  - `Resolve_*` 七条（首轮五条 + CAS 复核与只读重放两条）；`Batch_ConcurrentResume_*` 两条（含赢家先推进 active 的竞态）。
- 证据（非本清单的建模锚点）：`web/packages/longe/client-novel/src/client/WorkflowPanel.tsx` 只作为作者可见行为的
  证据——它仅当 `state === 'paused' && holdReason == null` 才渲染「继续创作」，因此修复前核对完成后作者没有入口。
  该 UI 的成员锚点归 client 包自己的清单，本模块不重复登记。

## 2. 建模假设
- 批次状态抽象成 `State × Hold`：`blocked/outcomeUnknown`、`paused/none`、`paused/userRequest` 等；
  「能否继续创作」只看 `paused ∧ no hold`。
- 裁决载荷抽象成 `Step = skip | adopt(result)`；幂等指纹是 `(memoKey, step)` 的单射函数
  （真实实现还包含 scope/actor/batch 维度，模型只保留区分「换结果」所需的维度）。
- 一次裁决要写三样东西：裁决记录、操作回执、状态记录。事务语义抽象成「全成或全不成」。
- 并发赢家抽象成「状态记录已被别人按期望修订改掉」⇒ CAS 失败。

## 3. 抽象掉了什么
- core 的 JSON 记录体、revision 编号与锁；`AppendRecordsAsync` 内部实现（只建模其原子性与 CAS）。
- durable task 的恢复/暂停细节、模型调用与计费（这些在 `NovelBatchEngine` 的模型里）。
- 「旧数据修复」的触发条件（只看重放路径），不建模历史记录的形状。
-/

namespace LongeFormal.Novel.OutcomeResolution

-- ============================================================
-- 1. 领域词汇
-- ============================================================

/-- 批次是否被某种原因挂起。 -/
inductive Hold where
  /-- 没有挂起原因（作者可以继续）。 -/
  | none
  /-- 外部调用结果未知，等待人工核对。 -/
  | outcomeUnknown
  /-- 作者主动暂停等其他原因。 -/
  | other
  deriving DecidableEq, Repr

/-- 批次状态（只看与裁决相关的两种）。 -/
inductive BatchState where
  | blocked
  | paused
  | running
  deriving DecidableEq, Repr

/-- 批次视图。 -/
structure Batch where
  state : BatchState
  hold : Hold
  deriving DecidableEq, Repr

/-- 人工裁决的处置。 -/
inductive Step where
  /-- 跳过该步骤的可选结果。 -/
  | skip
  /-- 采用操作员已取回的真实结果（结果内容参与指纹）。 -/
  | adopt (result : Nat)
  deriving DecidableEq, Repr

/-- 幂等指纹：直接建模成 `(memoKey, 完整处置载荷)` 的结构对——与实现里对
    `{memoKey, action, adoptedResult}` 做规范哈希同构（哈希抗碰撞性在这里是前提，不是被证明的）。 -/
def fingerprint (memo : Nat) (step : Step) : Nat × Step := (memo, step)

/-- 持久化的三样东西。 -/
structure Store where
  resolution : Option (Nat × Step)
  /-- 操作回执里的幂等指纹（结构对：memoKey + 完整处置载荷）。 -/
  operation : Option (Nat × Step)
  batch : Batch
  deriving DecidableEq, Repr

/-- 修复后：同 requestId 同载荷的重放只读当前批次，不写任何状态。 -/
def replay (store : Store) : Store := store

/-- 作者能否继续创作：Paused 且没有挂起原因。 -/
def canResume (batch : Batch) : Bool :=
  batch.state == BatchState.paused && batch.hold == Hold.none

-- ============================================================
-- 2. 修复前规则：三步分开写、失败被忽略、成功也留着 outcome-unknown
-- ============================================================

/-- 修复前：裁决记录与操作回执先写，状态另写一次；状态写失败也不回滚。
    且“已核对完成”仍写成 `Paused + outcomeUnknown`。 -/
def oldResolve (store : Store) (memo : Nat) (step : Step) (stateWriteOk : Bool) : Store :=
  { resolution := some (memo, step)
    operation := some (fingerprint memo step)
    batch := if stateWriteOk then { state := BatchState.paused, hold := Hold.outcomeUnknown } else store.batch }

/-- 反例一：状态写失败（崩溃窗口）后，裁决记录与操作回执仍然在 —— 已经“成功”了一半。 -/
theorem old_partial_write_survives_crash (store : Store) (memo : Nat) (step : Step) :
    (oldResolve store memo step false).resolution = some (memo, step) ∧
      (oldResolve store memo step false).operation = some (fingerprint memo step) := by
  simp [oldResolve]

/-- 反例二：状态写失败后批次仍停在 blocked/outcome-unknown，重放看到操作回执就直接返回，
    于是**永久卡住**，作者核对完也无法继续。 -/
def oldReplay (store : Store) (memo : Nat) (step : Step) : Store :=
  if store.operation == some (fingerprint memo step) then store else store

theorem old_replay_never_resumes (store : Store) (memo : Nat) (step : Step)
    (hblocked : store.batch.state = BatchState.blocked) :
    (oldReplay (oldResolve store memo step false) memo step).batch.state = BatchState.blocked := by
  unfold oldReplay oldResolve
  simp [hblocked]

/-- 反例三：即使状态写成功，旧实现仍把 hold 留在 outcome-unknown ⇒ 作者没有「继续创作」入口。 -/
theorem old_success_still_holds (store : Store) (memo : Nat) (step : Step) :
    canResume (oldResolve store memo step true).batch = false := by
  simp [oldResolve, canResume]

/-- 旧规则的“指纹”只覆盖 memoKey 与处置种类（不含 adopt 的真实结果）：
    于是同一 requestId 换一份真实结果时看起来是“同一次裁决”。 -/
def oldFingerprint (memo : Nat) (step : Step) : Nat × Nat :=
  match step with
  | .skip => (memo, 1)
  | .adopt _ => (memo, 2)

/-- 反例四：旧规则下两份不同的 adopt 结果指纹相同 ⇒ 换结果不被拒绝。 -/
theorem old_fingerprint_ignores_adoption (memo a b : Nat) :
    oldFingerprint memo (.adopt a) = oldFingerprint memo (.adopt b) := by
  simp [oldFingerprint]

-- ============================================================
-- 3. 修复后规则：一个事务 + 完整指纹 + 成功即清 hold
-- ============================================================

/-- 修复后：三样东西在一个事务里——全成（`ok = true`）或全不变。 -/
def newResolve (store : Store) (memo : Nat) (step : Step) (ok : Bool) : Store :=
  if ok then
    { resolution := some (memo, step)
      operation := some (fingerprint memo step)
      batch := { state := BatchState.paused, hold := Hold.none } }
  else store

/-- 回归一：成功裁决后作者可以直接继续创作（Paused 且无 hold）。 -/
theorem new_success_allows_resume (store : Store) (memo : Nat) (step : Step) :
    canResume (newResolve store memo step true).batch = true := by
  simp [newResolve, canResume]

/-- 回归二：成功裁决清空待核对项（模型里体现为 hold = none，真实实现是裁决记录让 pending 变空）。 -/
theorem new_success_clears_hold (store : Store) (memo : Nat) (step : Step) :
    (newResolve store memo step true).batch.hold = Hold.none := by
  simp [newResolve]

/-- 回归三：事务失败 ⇒ 存储完全不变（没有伪成功的半成品）。 -/
theorem new_failure_is_noop (store : Store) (memo : Nat) (step : Step) :
    newResolve store memo step false = store := by
  simp [newResolve]

/-- 回归四：成功之后的同载荷重放是**只读**（不再调用 newResolve，也不写状态）。 -/
theorem new_replay_is_read_only (store : Store) (memo : Nat) (step : Step) :
    replay (newResolve store memo step true) = newResolve store memo step true := rfl

/-- 回归四补：只读重放之后作者仍可直接继续创作（不会被退回 blocked）。 -/
theorem new_replay_stays_resolved (store : Store) (memo : Nat) (step : Step) :
    canResume (replay (newResolve store memo step true)).batch = true := by
  simp [replay, newResolve, canResume]

/-- 回归五：同 requestId 换 adopt 结果 ⇒ 指纹不同 ⇒ 拒绝（RequestConflict）。 -/
theorem new_fingerprint_distinguishes_results (memo a b : Nat) (h : a ≠ b) :
    fingerprint memo (.adopt a) ≠ fingerprint memo (.adopt b) := by
  intro heq
  have : Step.adopt a = Step.adopt b := (Prod.mk.inj heq).2
  exact h (Step.adopt.inj this)

/-- 回归六：指纹对 memoKey 也单射（换 memoKey 不会被当成同一次裁决）。 -/
theorem new_fingerprint_distinguishes_memo (m1 m2 : Nat) (step : Step) (h : m1 ≠ m2) :
    fingerprint m1 step ≠ fingerprint m2 step := by
  intro heq
  exact h (Prod.mk.inj heq).1

/-- 回归：指纹对「完整处置载荷」是单射（memoKey + 处置种类 + adopt 结果全部参与）。
    这就是“完整 payload 可区分”的精确陈述。 -/
theorem fingerprint_injective {m1 m2 : Nat} {s1 s2 : Step}
    (h : fingerprint m1 s1 = fingerprint m2 s2) : m1 = m2 ∧ s1 = s2 := by
  constructor
  · exact (Prod.mk.inj h).1
  · exact (Prod.mk.inj h).2

-- ============================================================
-- 4. 状态 CAS：并发赢家不被覆盖
-- ============================================================

/-- 带期望当前状态的写入：仅当状态仍是期望值时才改（真实实现是 `ExpectedRevision` CAS）。 -/
def applyIfCurrent (store : Store) (expected : BatchState) (next : Batch) : Store :=
  if store.batch.state == expected then { store with batch := next } else store

/-- 回归七：并发 Pause/Cancel 已经改过状态 ⇒ 我们的裁决写入不生效，赢家保持。 -/
theorem cas_protects_concurrent_winner (store : Store) (expected : BatchState) (winner next : Batch)
    (h : winner.state ≠ expected) :
    (applyIfCurrent { store with batch := winner } expected next).batch = winner := by
  unfold applyIfCurrent
  have : (winner.state == expected) = false := by
    simp [h]
  simp [this]

/-- 回归八：状态仍是期望值时才允许落盘（否则一次裁决就不能被并发打断）。 -/
theorem cas_applies_when_expected (store : Store) (next : Batch) :
    (applyIfCurrent { store with batch := { store.batch with state := BatchState.blocked } }
      BatchState.blocked next).batch = next := by
  unfold applyIfCurrent
  simp


-- ============================================================
-- 5. 重放只读；以及“修复旧 hold”规则的反例
-- ============================================================

/-- 旧“修复”规则：把任何 `Paused + outcomeUnknown` 都清成无 hold
    （用于对照：首 tag 前不需要迁移未发布旧数据，且这条规则会误伤新状态）。 -/
def repairHolds (store : Store) : Store :=
  { store with batch := { state := BatchState.paused, hold := Hold.none } }

/-- 回归：只读重放不改变任何记录（尤其不会动后来新出现的 hold）。 -/
theorem replay_read_only (store : Store) : replay store = store := rfl

/-- 反例：重放若“修复”hold，会把后来新一次未知调用的 hold 一起清掉。 -/
theorem replay_must_not_repair (store : Store) (h : store.batch.hold = Hold.outcomeUnknown) :
    (repairHolds store).batch.hold ≠ store.batch.hold := by
  simp [repairHolds, h]

/-- 反例：裁决 A 之后继续创作、又出现一次未知调用 B（Paused+outcomeUnknown）时，
    重放 A 若走“修复”规则，会把 B 的待核对状态清掉——作者会误以为 B 已核对。 -/
theorem repair_hides_pending_unknown :
    (repairHolds
      { resolution := some (1, Step.adopt 0), operation := some (fingerprint 1 (Step.adopt 0))
        batch := { state := BatchState.paused, hold := Hold.outcomeUnknown } }).batch.hold = Hold.none := by
  simp [repairHolds]

/-- 修复规则还会把 blocked 的批次误改成 paused（更早的错误状态被“修好”）。 -/
theorem repair_unblocks_blocked_batch :
    (repairHolds { resolution := none, operation := none,
                   batch := { state := BatchState.blocked, hold := Hold.outcomeUnknown } }).batch.state =
      BatchState.paused := by
  simp [repairHolds]

-- ============================================================
-- 6. CAS 基准复核：用用于 CAS 的那份记录校验，而不是早先的视图
-- ============================================================

/-- 只有「当前状态与校验时完全一致」才写入；否则保持赢家原样。 -/
def resolveIfUnchanged (validated current next : Batch) : Batch :=
  if current = validated then next else current

/-- 回归：两读之间被 Cancel/Pause 抢先（当前 ≠ 校验值）⇒ 不写，赢家保持。 -/
theorem stale_validation_rejected (validated current next : Batch) (h : current ≠ validated) :
    resolveIfUnchanged validated current next = current := by
  unfold resolveIfUnchanged
  simp [h]

/-- 回归：状态没变时才允许落盘。 -/
theorem unchanged_validation_applies (validated next : Batch) :
    resolveIfUnchanged validated validated next = next := by
  unfold resolveIfUnchanged
  simp

/-- 反例（旧规则）：只看早先视图、不再复核 CAS 记录 ⇒ 赢家的 Cancelled 被写成 Paused。 -/
def resolveIgnoringCas (validated _current next : Batch) : Batch := next

theorem ignoring_cas_overwrites_winner :
    resolveIgnoringCas { state := BatchState.blocked, hold := Hold.outcomeUnknown }
      { state := BatchState.blocked, hold := Hold.other } { state := BatchState.paused, hold := Hold.none } =
      { state := BatchState.paused, hold := Hold.none } := rfl

end LongeFormal.Novel.OutcomeResolution
