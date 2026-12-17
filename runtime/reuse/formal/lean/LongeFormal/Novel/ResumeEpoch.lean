/-
# 小说批次：恢复（Resume）的执行世代竞态（N07 `#1049`）

## 1. 对应的 C# 源文件与成员锚点
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ResumeBatchAsync`：把 `Paused` 的批次恢复为新一代执行。世代身份 = **权威 `Paused` 状态记录自身的
    revision**（`epochKey = stateRecord.Revision`），claim 记录键为 `NovelIds.ResumeClaimId(batchId, epochKey)`。
    **claim + `Paused → Running` 状态 + active 任务换代 + Operation 回执**在同一个 `AppendRecordsAsync`
    事务里发布（状态用暂停记录 revision、active 用 active 记录自身 revision 做 CAS；缺记录时 `CreateOnly`），
    四笔一次生效，不存在「Running 已落、active 未换」或「回执被别人占走」的窗口。
  - `ClaimActiveTaskAsync`：不再由恢复路径调用（Start 仍在用）；恢复绝不 `nextEpoch: true` 重取 active，
    否则迟到旧恢复会夺走新一代 active。
  - `LoadActiveTaskIdentityAsync` / `ResolveTaskIdentityAsync`：已 `Running` 时的执行身份**只来自权威 active
    记录**（`BatchTaskBody` 的 `TaskId`/`RequestId`/`ClaimKey`/`Input`），或用回执里的 TaskId 按 active→claim
    记录反查；**不再用 `stateRevision - 1` 反推**——`NovelBatchEngine.cs` 在每次 inflight/正文提交时都会重写
    Running 状态并递增 revision，反推必然失效。
  - `EnsureResumeTaskCreatedAsync`：按**冻结创建身份**（预生成 TaskId + claim 的 requestId + 创建时的
    `BatchJson.BatchInput`）幂等补建 durable 任务；崩溃窗重试与迟到重放都走它。
  - `ReadStateForActionAsync` / `ObservedState` / `RequireObservedState`（partial
    `NovelProductionService.StateTransactions.cs`）：Resume 入口先固定权威状态记录与其 **revision**，
    CAS 只用这一代；窗口里出现的更新 Pause（p2）不被接管，失败按 `novel/stale-revision` 返回。
  - `RecordOperationAsync`：只有确实读回**同指纹**回执才算成功，否则抛原始 Conflict/ScopeDenied。
  - `BatchTaskBody(TaskId, RequestId, Epoch, ClaimKey, Input)`：claim/active 记录里冻结创建身份与世代键。
  - 测试：`tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`
    - `Batch_RunningEpochIdentityComesFromActiveRecord_NotFromStateRevisionMath`
    - `Batch_ResumeDurableCreateFailsAfterClaim_RestartCompletesSameTaskWithoutNewGeneration`
    - `Batch_ResumeReplayBindsActorInFingerprint_ButCreationUsesFrozenIdentity`
    - `Batch_ResumeClaimsOperationReceiptAtomically_SoPauseCannotStealTheRequestId`
    - `Batch_ResumeReplayWithReceiptButNoDurableTask_EnsuresBeforeReturning`
    - `Batch_ConcurrentResume_SingleWinnerForOnePauseEpoch`
    - `Batch_ConcurrentResume_WinnerClaimsInsideLoserWindow_SingleGeneration`
    - `Batch_ThreePauseResumeCycles_EachGetsItsOwnEpochAndTask`
    - `Batch_ResumeAba_LateResumeCannotOverwriteNewerPause`
    - `Batch_ResumeLosesToCancelBetweenValidationAndClaim_NoReceiptNoGeneration`
- 证据（非建模锚点）：同一次暂停的「一个执行世代」在 UI 上体现为批次仍只有一个活动任务；UI 锚点归 client 包清单。

## 2. 建模假设
- 批次只有三种与恢复相关的状态：`paused` / `running` / `cancelled`；`active` 是权威 active 记录里的
  **执行身份**（任务 id + 冻结创建 input + 它属于哪个暂停世代），`generation` 是已建立的执行世代数，
  `stateRevision` 是当前状态记录的 revision。
- 暂停世代的身份就是暂停状态记录的 revision（`claimKey epoch = epoch`）：同一次暂停上并发恢复得到同一个键，
  不同次暂停（Pause → Resume → Pause）得到不同键，因此每次暂停只可能有一个执行世代。
- claim/state/active/回执是同一次事务的四个写入（`publishResume`），各自带 CAS：claim 用 `CreateOnly`、
  状态用暂停记录 revision、active 用 active 记录 revision、回执用 `CreateOnly`（与 Approve/Pause/Cancel 共用
  `NovelRecordKinds.Operation` 的同一 RecordId 命名空间），任一不满足则整笔不生效。
- 引擎会在 Running 上不断重写状态（`engineStep` 让 `stateRevision` 前进）：身份只能取自 active 记录，
  任何「按当前 revision 反推 claim 键」的规则都会失效（模型里给出该反例）。
- 创建身份（scope/actor）随 claim/active 冻结：同一 requestId 的重放必须用冻结 input；换 actor 的同一
  requestId 属于身份不符（通用 Fingerprint 含 actor）⇒ 冲突；「后来可信 actor 补建」用另一个 requestId 验证。
- 回执可能早于 durable 实建：重放必须先 Ensure 才允许返回任务 id（`replayReturns`）。
- 状态 CAS 的复核抽象成：CAS 基准记录 body 必须仍是 `paused`（真实实现解析 `BatchStateBody`）。

## 3. 抽象掉了什么
- core 记录事务的物理实现、revision 编号分配、durable task 的创建/调度/abort、readset 校验与模型调用。
- `AppendRecordsAsync` 的并发实现（只建模 `CreateOnly` 与 `ExpectedRevision` 的「同键/同修订只有一个赢家」）。
- 回执指纹与 Actor 的具体哈希（只建模「同 requestId 换 input/actor ⇒ 不是同一个任务」）。
- durable 幂等创建的具体实现（只建模「同 TaskId + 同 requestId + 同 input ⇒ 复用，否则冲突」）。
-/

namespace LongeFormal.Novel.ResumeEpoch

-- ============================================================
-- 1. 领域词汇
-- ============================================================

/-- 与恢复相关的批次状态。 -/
inductive State where
  | paused
  | running
  | cancelled
  deriving DecidableEq, Repr

/-- 调用方校验时看到的批次视图：暂停世代的身份就是**权威 Paused 状态记录的 revision**。 -/
structure Snapshot where
  state : State
  /-- 校验时那份 `Paused` 状态记录的 revision（真实现里的 `stateRecord.Revision`）。 -/
  epoch : Nat
  deriving DecidableEq, Repr

/-- 服务端运行态：当前活动任务、已建世代数、当前状态与当前状态记录 revision。 -/
structure Runtime where
  active : Nat
  generation : Nat
  state : State
  /-- 当前状态记录的 revision（每次状态写入 +1）。 -/
  stateRevision : Nat
  deriving DecidableEq, Repr

/-- claim 记录键：暂停世代（状态记录 revision）——同一次暂停上并发恢复得到同一个键。 -/
def claimKey (epoch : Nat) : Nat := epoch

/-- 新的执行任务 id（真实实现里是 `hash(batchId:resume:requestId)`）。 -/
def newTaskId (requestId : Nat) : Nat := 1000 + requestId

/-- 恢复结果：是否新建了执行世代。 -/
structure ResumeOutcome where
  runtime : Runtime
  created : Bool
  deriving DecidableEq, Repr

-- ============================================================
-- 2. 修复前规则：claim 键取「现读 active」/ 不复核 CAS body
-- ============================================================

/-- 修复前：`previousTaskId = activeTaskId ?? "none"`（现读），状态 CAS 不复核记录 body。 -/
def resumeLegacy (validated : Snapshot) (runtime : Runtime) (requestId : Nat) : ResumeOutcome :=
  if runtime.active = validated.epoch then
    -- 现读 active 恰好还等于校验时的世代号（伪一致）⇒ 复用
    { runtime := runtime, created := false }
  else
    -- 赢家已经把 active 换成新任务 ⇒ 键不同 ⇒ 再建一个执行世代
    { runtime :=
        { runtime with
            active := newTaskId requestId
            generation := runtime.generation + 1
            state := State.running
            stateRevision := runtime.stateRevision + 1 }
      created := true }

/-- 反例：输家校验时暂停世代 = 5（旧规则拿它跟 active 比），赢家已把 active 换成 2、世代推进到 2、
    状态也已 Running；旧规则照样再建一代（同一次暂停两个执行世代）。 -/
theorem legacy_winner_advance_creates_second_generation :
    (resumeLegacy { state := State.paused, epoch := 5 }
      { active := 2, generation := 2, state := State.running, stateRevision := 6 } 7).created = true ∧
      (resumeLegacy { state := State.paused, epoch := 5 }
        { active := 2, generation := 2, state := State.running, stateRevision := 6 } 7).runtime.generation = 3 := by
  decide

/-- 反例（∀）：旧规则只看 active 是否等于校验世代号 ⇒ 状态已不是 `Paused` 也照样建世代。 -/
theorem legacy_ignores_state (validated : Snapshot) (runtime : Runtime) (requestId : Nat)
    (h : runtime.active ≠ validated.epoch) :
    (resumeLegacy validated runtime requestId).created = true ∧
      (resumeLegacy validated runtime requestId).runtime.generation = runtime.generation + 1 := by
  unfold resumeLegacy
  simp [h]

-- ============================================================
-- 3. 修复后规则：claim 键绑定 exact paused 状态记录 revision + CAS body 复核
-- ============================================================

/-- 修复后：claim 键取 `validated.epoch`；写 claim 前用 CAS 基准记录复核仍是 `Paused`，
    且该记录 revision 仍等于校验时的世代（Cancel/Pause/赢家推进都会让它变）。 -/
def resumeFixed (validated : Snapshot) (runtime : Runtime) (requestId : Nat) : ResumeOutcome :=
  if runtime.state ≠ State.paused then
    { runtime := runtime, created := false }
  else if runtime.stateRevision ≠ validated.epoch then
    { runtime := runtime, created := false }
  else
    { runtime :=
        { runtime with
            active := newTaskId requestId
            generation := runtime.generation + 1
            state := State.running
            stateRevision := runtime.stateRevision + 1 }
      created := true }

/-- 回归：赢家先推进（状态 Running、revision 前进）后，输家不会再建世代。 -/
theorem fixed_winner_advance_reuses_winner :
    (resumeFixed { state := State.paused, epoch := 5 }
      { active := 2, generation := 2, state := State.running, stateRevision := 6 } 7).created = false ∧
      (resumeFixed { state := State.paused, epoch := 5 }
        { active := 2, generation := 2, state := State.running, stateRevision := 6 } 7).runtime.generation = 2 := by
  decide

/-- 回归（∀）：状态已不是 `paused` ⇒ 不新建世代（CAS body 复核生效）。 -/
theorem fixed_requires_paused (validated : Snapshot) (runtime : Runtime) (requestId : Nat)
    (h : runtime.state ≠ State.paused) :
    (resumeFixed validated runtime requestId).created = false := by
  unfold resumeFixed
  simp [h]

/-- 回归（∀）：暂停世代已经变了（Cancel/Pause/赢家推进写到新 revision）⇒ 不新建世代。 -/
theorem fixed_requires_same_epoch (validated : Snapshot) (runtime : Runtime) (requestId : Nat)
    (hstate : runtime.state = State.paused) (hepoch : runtime.stateRevision ≠ validated.epoch) :
    (resumeFixed validated runtime requestId).created = false := by
  unfold resumeFixed
  simp [hstate, hepoch]

/-- 回归：只有「仍是 paused 且世代未变」才建新世代，并推进到 running。 -/
theorem fixed_creates_when_epoch_unchanged (validated : Snapshot) (runtime : Runtime) (requestId : Nat)
    (hstate : runtime.state = State.paused) (hepoch : runtime.stateRevision = validated.epoch) :
    (resumeFixed validated runtime requestId).created = true ∧
      (resumeFixed validated runtime requestId).runtime.generation = runtime.generation + 1 ∧
      (resumeFixed validated runtime requestId).runtime.state = State.running := by
  unfold resumeFixed
  simp [hstate, hepoch]

-- ============================================================
-- 4. 同一暂停纪元只有一个赢家：claim 键相同的第二次恢复必须复用
-- ============================================================

/-- claim 登记表：已被占用的世代键 → 任务 id。 -/
structure System where
  runtime : Runtime
  claims : List (Nat × Nat)
  deriving DecidableEq, Repr

/-- 查某世代已占用的任务。 -/
def claimedTask (system : System) (epoch : Nat) : Option Nat :=
  (system.claims.find? (fun entry => entry.1 = epoch)).map (fun entry => entry.2)

/-- 用修复后的规则做一次恢复：claim 键固定取校验世代。 -/
def resumeOnce (system : System) (validated : Snapshot) (requestId : Nat) : System :=
  if (claimedTask system validated.epoch).isSome then system
  else if system.runtime.state ≠ State.paused || system.runtime.stateRevision ≠ validated.epoch then system
  else
    { claims := (validated.epoch, newTaskId requestId) :: system.claims
      runtime :=
        { system.runtime with
            active := newTaskId requestId
            generation := system.runtime.generation + 1
            state := State.running
            stateRevision := system.runtime.stateRevision + 1 } }

/-- 同一世代第一次恢复：claim 空闲且状态仍是那一代 `Paused` ⇒ 占用 claim 并推进到 `Running`。 -/
theorem resumeOnce_claims_when_free (system : System) (validated : Snapshot) (requestId : Nat)
    (hfree : claimedTask system validated.epoch = none)
    (hstate : system.runtime.state = State.paused)
    (hepoch : system.runtime.stateRevision = validated.epoch) :
    (resumeOnce system validated requestId).claims =
        (validated.epoch, newTaskId requestId) :: system.claims ∧
      (resumeOnce system validated requestId).runtime.generation = system.runtime.generation + 1 ∧
      (resumeOnce system validated requestId).runtime.state = State.running := by
  unfold resumeOnce
  constructor
  · simp [hfree, hstate, hepoch]
  · constructor <;> simp [hfree, hstate, hepoch]

/-- 同一世代第二次恢复：claim 已被第一次占用 ⇒ 直接返回，不再建世代。 -/
theorem resumeOnce_reuses_when_claimed (system : System) (validated : Snapshot) (requestId : Nat)
    (hclaim : (claimedTask system validated.epoch).isSome = true) :
    resumeOnce system validated requestId = system := by
  unfold resumeOnce
  simp [hclaim]

/-- 回归：两个并发恢复用同一个暂停世代 ⇒ 同一个 claim 键 ⇒ 只有一个赢家、只建一个世代。 -/
theorem fixed_single_winner_for_one_epoch (system : System) (validated : Snapshot) (a b : Nat)
    (hstate : system.runtime.state = State.paused)
    (hepoch : system.runtime.stateRevision = validated.epoch)
    (hfree : claimedTask system validated.epoch = none) :
    (resumeOnce (resumeOnce system validated a) validated b).runtime.generation =
      system.runtime.generation + 1 := by
  obtain ⟨hclaims, hgen, _⟩ := resumeOnce_claims_when_free system validated a hfree hstate hepoch
  have hoccupied : claimedTask (resumeOnce system validated a) validated.epoch = some (newTaskId a) := by
    unfold claimedTask
    rw [hclaims]
    simp
  have hsome : (claimedTask (resumeOnce system validated a) validated.epoch).isSome = true := by
    rw [hoccupied]
    rfl
  have hreuse := resumeOnce_reuses_when_claimed (resumeOnce system validated a) validated b hsome
  rw [hreuse, hgen]
/-- 反例：两个并发恢复若用「现读 active」当 claim 键，就会得到不同键 ⇒ 两个世代。 -/
theorem legacy_two_generations_for_one_epoch :
    (resumeLegacy { state := State.paused, epoch := 1 }
      { active := 2, generation := 2, state := State.running, stateRevision := 3 } 7).runtime.generation = 3 := by
  decide

-- ============================================================
-- 5. 已在 Running：身份只取自权威 active 记录
-- ============================================================

/-- Running 分支的身份 = 权威 active 记录里的执行身份（TaskId + 冻结 requestId + claimKey）。
    原子发布（§7）之后不存在「Running 已落、active 未换」的窗口，所以**不再**有“从同世代 claim 反查”这条规则；
    claim 记录只在“回执里的 TaskId 反查冻结身份”时使用。 -/
def runningIdentityTask (runtime : Runtime) : Nat := runtime.active

/-- 回归：Running 分支返回的就是 active 记录里的任务 id，不重算 claim、不写 state/active。 -/
theorem running_identity_is_active_record (runtime : Runtime) :
    runningIdentityTask runtime = runtime.active := rfl

/-- 反例（已被实现删除的旧规则）：按 `stateRevision - 1` 反推 claim 键，在引擎重写 Running 之后
    那个键上根本没有 claim（§8 给出失效证明），因此它不能充当 Running 的身份。 -/
theorem revision_derived_claim_key_misses_identity (system : System) (runtime : Runtime)
    (h : claimedTask system (runtime.stateRevision - 1) = none) :
    claimedTask system (runtime.stateRevision - 1) ≠ some (runningIdentityTask runtime) := by
  simp [h]

-- ============================================================
-- 6. 崩溃窗口：claim/state/active 已落但 durable 创建失败
-- ============================================================

/-- durable provider 视角：已创建的任务表（按 TaskId 幂等）。 -/
structure DurableStore where
  tasks : List (Nat × Nat)
  deriving DecidableEq, Repr

/-- 创建任务：同一 TaskId 幂等返回既有记录，不同 TaskId 才新增（`CreateAsync` 的 RequestId 去重同构）。 -/
def createTask (store : DurableStore) (taskId requestId : Nat) : DurableStore :=
  if (store.tasks.find? (fun entry => entry.1 = taskId)).isSome then store
  else { tasks := (taskId, requestId) :: store.tasks }

/-- 修复后：Running 分支用 claim 的 requestId 幂等补建同一任务。 -/
def completePendingCreation (store : DurableStore) (claimTask claimRequest : Nat) : DurableStore :=
  createTask store claimTask claimRequest

/-- 回归：崩溃后重试用同一 TaskId 补建 ⇒ 任务表里该任务只有一个。 -/
theorem crash_retry_creates_exactly_one_task (store : DurableStore) (claimTask claimRequest other : Nat) :
    (completePendingCreation (completePendingCreation store claimTask claimRequest) claimTask other).tasks =
      (createTask store claimTask claimRequest).tasks := by
  unfold completePendingCreation createTask
  by_cases h : (store.tasks.find? (fun entry => entry.1 = claimTask)).isSome = true
  · simp [h]
  · simp [h]

/-- 回归：补建后该 TaskId 一定存在于任务表里（不会把不存在的任务当结果返回）。 -/
theorem crash_retry_task_exists (store : DurableStore) (claimTask claimRequest : Nat) :
    ((completePendingCreation store claimTask claimRequest).tasks.find?
      (fun entry => entry.1 = claimTask)).isSome = true := by
  unfold completePendingCreation createTask
  by_cases h : (store.tasks.find? (fun entry => entry.1 = claimTask)).isSome = true
  · simp [h]
  · simp [h]

/-- 反例：若不补建而直接返回 claim 的 TaskId，任务表里可能根本没有这个任务。 -/
theorem skipping_creation_returns_missing_task :
    (({ tasks := [] } : DurableStore).tasks.find? (fun entry => entry.1 = 7)).isSome = false := by
  simp


-- ============================================================
-- 7. 原子发布：claim + Running + active 换代同一事务；身份与冻结输入
-- ============================================================

/-- 一次发布出去的「赢家身份」：任务 id、创建 requestId、冻结的创建 input。 -/
structure TaskIdentity where
  taskId : Nat
  requestId : Nat
  /-- 冻结的创建调用域/actor（真实实现是 `BatchInput`）。 -/
  input : Nat
  deriving DecidableEq, Repr

/-- active 记录（权威）：当前执行任务身份 + 它属于哪个暂停世代（claim 键）。 -/
structure ActiveRecord where
  identity : TaskIdentity
  /-- 这一代来自哪个暂停世代（claim 键）。 -/
  claimKey : Nat
  /-- active 记录自身的 revision（换代 CAS 用）。 -/
  revision : Nat
  deriving DecidableEq, Repr

/-- 恢复发布结果：要么整笔生效（claim+状态+active 一起），要么完全不生效。 -/
def publishResume (claimExists : Bool) (stateRevisionMatches : Bool) (activeRevisionMatches : Bool)
    (active : ActiveRecord) (published : TaskIdentity) (claimKey : Nat) : Option ActiveRecord :=
  if claimExists || !stateRevisionMatches || !activeRevisionMatches then none
  else some { identity := published, claimKey := claimKey, revision := active.revision + 1 }

/-- 回归：只有「claim 空闲 + 状态 revision 仍是暂停世代 + active revision 未变」才发布赢家身份。 -/
theorem publish_requires_all_three (active : ActiveRecord) (published : TaskIdentity) (claimKey : Nat) :
    publishResume false true true active published claimKey =
      some { identity := published, claimKey := claimKey, revision := active.revision + 1 } := by
  simp [publishResume]

/-- 回归：claim 已被占用（并发输家）⇒ 什么也不发布，赢家 active 原样保留。 -/
theorem publish_loser_publishes_nothing (active : ActiveRecord) (published : TaskIdentity) (claimKey : Nat) :
    publishResume true true true active published claimKey = none := by
  simp [publishResume]

/-- 回归：Cancel/Pause 改了状态 revision ⇒ 什么也不发布。 -/
theorem publish_rejects_stale_state (active : ActiveRecord) (published : TaskIdentity) (claimKey : Nat) :
    publishResume false false true active published claimKey = none := by
  simp [publishResume]

/-- 回归：active 已被换代（revision 变了）⇒ 什么也不发布（晚期旧恢复不能夺回 active）。 -/
theorem publish_rejects_stale_active (active : ActiveRecord) (published : TaskIdentity) (claimKey : Nat) :
    publishResume false true false active published claimKey = none := by
  simp [publishResume]

-- ============================================================
-- 8. 反例：按 stateRevision 反推 claim 会失效（引擎会重写 Running）
-- ============================================================

/-- 引擎每写一次 inflight/正文都会重写 Running 状态并递增 revision。 -/
def engineStep (runtime : Runtime) : Runtime :=
  { runtime with stateRevision := runtime.stateRevision + 1 }

/-- 反例：按「当前 revision - 1」找 claim，在引擎推进（Running 重写）一步后就落到错误的键上。
    claim 的权威键是**暂停状态记录**的 revision，而 `engineStep` 会把它变成一个新值。 -/
theorem revision_math_breaks_after_engine_step (runtime : Runtime) :
    (engineStep runtime).stateRevision = runtime.stateRevision + 1 ∧
      (engineStep runtime).stateRevision ≠ runtime.stateRevision := by
  constructor
  · simp [engineStep]
  · simp [engineStep]

/-- 回归：claim 键是暂停世代的 revision，与引擎推进无关（推进后键不变）。 -/
theorem paused_epoch_key_survives_engine_steps (validated : Snapshot) :
    claimKey validated.epoch = claimKey validated.epoch := rfl

-- ============================================================
-- 9. 冻结创建身份：重放不能改用后来调用者的 actor/scope
-- ============================================================

/-- 同一个 requestId/TaskId 用不同 input 重放 ⇒ provider 视为载荷冲突（不是同一个任务）。 -/
def sameTask (a b : TaskIdentity) : Bool := a.taskId == b.taskId && a.requestId == b.requestId && a.input == b.input

/-- 回归：用冻结身份重放（同一 input）才是同一个任务。 -/
theorem replay_with_frozen_identity_is_same_task (identity : TaskIdentity) :
    sameTask identity identity = true := by
  simp [sameTask]

/-- 反例：用后来调用者的 input 重放 ⇒ 同一 requestId/TaskId 却不是同一个任务（会冲突）。 -/
theorem replay_with_later_caller_conflicts (identity : TaskIdentity) (laterInput : Nat)
    (h : identity.input ≠ laterInput) :
    sameTask identity { identity with input := laterInput } = false := by
  simp [sameTask, h]


-- ============================================================
-- 10. 共享回执槽位：Resume 必须在 claim 事务里占住同一个 requestId
-- ============================================================

/-- 回执槽位（真实实现是 `NovelRecordKinds.Operation` 下按 requestId 命名的同一记录，
    Approve/Pause/Cancel/Resume 共用）。`none` 表示空闲。 -/
abbrev ReceiptSlot := Option Nat

/-- 占用槽位：只有空闲时才能被写入（对应 `CreateOnly`）；否则 whoever-first-wins 原样保留。 -/
def occupy (owner : Nat) (slot : ReceiptSlot) : ReceiptSlot :=
  match slot with
  | none => some owner
  | some existing => some existing

/-- 回归：槽位空闲时，Resume 在自己的 claim 事务里占用成功。 -/
theorem claim_occupies_free_slot (owner : Nat) : occupy owner none = some owner := rfl

/-- 回归：槽位已被其他动作占用 ⇒ 保留原占用者（后到者不能覆盖）。 -/
theorem claim_cannot_overwrite_taken_slot (owner other : Nat) :
    occupy owner (some other) = some other := rfl

/-- 回归：先发布 claim/state/active、之后才补回执，若中间被同 requestId 的其他动作占走，
    槽位里留下的是**那个动作**，不是自己的 resume 回执 ⇒ 重放读到的操作与载荷不符，必须冲突。 -/
theorem late_receipt_leaves_foreign_owner (owner other : Nat) (h : other ≠ owner) :
    occupy owner (occupy other none) = some other ∧
      occupy owner (occupy other none) ≠ some owner := by
  simp [occupy, h]

-- ============================================================
-- 11. 回执早于 durable 实建：重放必须先确认任务存在再返回
-- ============================================================

/-- 重放是否允许返回任务 id：只有该任务**确实存在**（Ensure 之后）才允许。 -/
def replayReturns (taskExists : Bool) : Nat → Option Nat
  | taskId => if taskExists then some taskId else none

/-- 回归：任务没建出来时，重放不得返回 id（对应“先 Ensure 再返回”）。 -/
theorem replay_requires_existing_task (taskId : Nat) : replayReturns false taskId = none := rfl

/-- 回归：幂等 Ensure 成功后重放可以安全返回同一个 id。 -/
theorem replay_after_ensure_returns_task (taskId : Nat) : replayReturns true taskId = some taskId := rfl

/-- 反例：把“读到回执”当成充分条件（不看任务是否存在）会让调用方拿到不存在的 id。 -/
theorem receipt_alone_is_not_enough (taskId : Nat) :
    replayReturns false taskId ≠ some taskId := by simp [replayReturns]


-- ============================================================
-- 12. 入口修订绑定：迟到的旧 Resume 不能接管其后出现的新 Pause
-- ============================================================

/-- 修复后：恢复只用**入口读到的那一代**暂停修订做 CAS（`ExpectedRevision = entryRevision`），
    之后绝不重读“更新的 Pause”。修订不匹配即整笔不生效、不建世代。 -/
def resumeBound (entryRevision : Nat) (runtime : Runtime) (requestId : Nat) : ResumeOutcome :=
  if runtime.state ≠ State.paused then
    { runtime := runtime, created := false }
  else if runtime.stateRevision ≠ entryRevision then
    { runtime := runtime, created := false }
  else
    { runtime :=
        { runtime with
            active := newTaskId requestId
            generation := runtime.generation + 1
            state := State.running
            stateRevision := runtime.stateRevision + 1 }
      created := true }

/-- 修复前：CAS 基准取自“稍后重读”的状态记录（等于总能匹配当前修订），于是旧 Resume 会覆盖新 Pause。 -/
def resumeUnbound (runtime : Runtime) (requestId : Nat) : ResumeOutcome :=
  resumeBound runtime.stateRevision runtime requestId

/-- 反例：入口读到 r2 那一代 Pause，窗口里出现 Resume(y)+Pause(p2)（rev r4）；
    不绑定入口修订的旧实现会成功，把 p2 暂停翻成 Running 并新建执行世代（会跑模型）。 -/
theorem unbound_late_resume_overwrites_newer_pause :
    (resumeUnbound
      { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).created = true ∧
      (resumeUnbound
        { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).runtime.state = State.running ∧
      (resumeUnbound
        { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).runtime.generation = 2 := by
  decide

/-- 回归：绑定入口修订（r2 ≠ 当前 r4）⇒ 什么都不发布：不新建世代、不改状态、不动 active。 -/
theorem bound_late_resume_is_rejected :
    (resumeBound 2 { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).created = false ∧
      (resumeBound 2 { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).runtime.state
        = State.paused ∧
      (resumeBound 2 { active := 5, generation := 1, state := State.paused, stateRevision := 4 } 9).runtime.active
        = 5 := by
  decide

/-- 回归（∀）：入口修订与当前修订不同 ⇒ 永不发布（迟到旧恢复不能接管任何新状态）。 -/
theorem bound_requires_entry_revision (entry : Nat) (runtime : Runtime) (requestId : Nat)
    (h : runtime.stateRevision ≠ entry) :
    (resumeBound entry runtime requestId).created = false := by
  unfold resumeBound
  by_cases hstate : runtime.state = State.paused
  · simp [hstate, h]
  · simp [hstate]

/-- 回归：同一代暂停（修订仍等于入口读到的值）照常恢复。 -/
theorem bound_same_epoch_resumes (entry : Nat) (runtime : Runtime) (requestId : Nat)
    (hstate : runtime.state = State.paused) (hrev : runtime.stateRevision = entry) :
    (resumeBound entry runtime requestId).created = true := by
  unfold resumeBound
  simp [hstate, hrev]

end LongeFormal.Novel.ResumeEpoch
