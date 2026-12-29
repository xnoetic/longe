/-
工作台 · 会话删除先占位再删、并发与崩溃收尾约定：R-12、R-58（D-113，#303）的形式化模型。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `runtime/workbench/Longe.Agent.Core/SessionDeletionCore.cs` 与 `runtime/workbench/Longe.Agent/Journal.cs`）：
  Life                    → `SessionDeletionLife`（`absent | present | reserved | committing`）
  ReserveRequest          → `SessionDeletionReserveRequest`（受信入口、已归档、存储暂停、忙、未决操作、等待决定）
  ReserveOutcome          → `SessionDeletionReserveOutcome`（放行或首条拒因）
  decideReserve           → `SessionDeletionCore.DecideReserve`（删除占位准入判定）
  ConcurrentOp            → `SessionDeletionConcurrentOp`（`create | append | fork | organize | read`）
  OpVerdict               → `SessionDeletionOpVerdict`（`allow | rejectDeleting | rejectAbsent`）
  checkOp                 → `SessionDeletionCore.CheckConcurrentOp`（占位期间并发操作门禁）
  DiskState               → `SessionDeletionDiskState`（`.events` / `.head` / `.active-work.json` / `.deleting` 磁盘存在位）
  SessionState            → `SessionDeletionState`（内存生命周期 + 磁盘文件状态）
  CommitStep              → `SessionDeletionCommitStep`（`removeSidecar | removeHead | removeEvents | removeMarker`）
  StepEvent               → `SessionDeletionEvent`（占位、释放、开始提交、分步删除、崩溃重启收尾、宿主退出排空）
  step                    → `SessionDeletionCore.Step`（完整两段删除与崩溃/退出收敛状态机）
  recoverFromDisk         → `SessionDeletionCore.RecoverFromDisk`（`Journal.CompletePendingDeletions` 重启收尾判定）
  drainOnShutdown         → `SessionDeletionCore.DrainOnShutdown`（`Journal.Dispose` 退出排空判定）
  observeDisk             → `SessionDeletionCore.ObserveDisk`（只读观察者在任意故障点看到的健康态，永不报损坏）
  AttachmentAction        → `SessionDeletionAttachmentAction`（`deleteExclusive | keepShared`）
  decideAttachmentCleanup → `SessionDeletionCore.DecideAttachmentCleanup`（跨会话共享引用保护）

方向前提：
  * `Journal` 单写者排他锁（`writer.lock`）与 `AgentDesk` 同步锁串行执行同一会话分区的写操作和占位；文件锁与 `AtomicFile` 同目录改名原子性不在模型里，由文件系统与崩溃注入测试核对。
  * 同目录 `<id>.deleting` 标记落盘先于 `reserved` 态暴露，且在删除侧边快照、`.head`、`.events` 之后最后删除；任意中间步崩溃后重开 `Journal` 均先扫描 `*.deleting` 并执行收尾。
  * 跨会话附件与受控产物共享引用集合由 `AgentDesk` 在持锁状态下遍历全部未删除会话计算；模型证明凡被他会话引用的项绝不被判为可删除。
-/
namespace Formal.SessionDeletion

inductive Life where
  | absent
  | present
  | reserved
  | committing
  deriving DecidableEq, Repr

structure ReserveRequest where
  trustedEntry : Bool
  archived : Bool
  storagePaused : Bool
  busy : Bool
  hasUnresolvedOp : Bool
  hasPendingDecision : Bool
  deriving DecidableEq, Repr

inductive ReserveOutcome where
  | allow
  | denyUntrusted
  | denyStoragePaused
  | denyMissing
  | denyAlreadyDeleting
  | denyNotArchived
  | denyBusy
  | denyUnresolvedOp
  | denyPendingDecision
  deriving DecidableEq, Repr

/-- D-113, R-12. 删除占位准入判定：仅受信入口、非存储暂停、存在且未在删、已归档、空闲、无未决操作且无等待决定时放行。 -/
def decideReserve (life : Life) (req : ReserveRequest) : ReserveOutcome :=
  if !req.trustedEntry then .denyUntrusted
  else if req.storagePaused then .denyStoragePaused
  else
    match life with
    | .absent => .denyMissing
    | .reserved | .committing => .denyAlreadyDeleting
    | .present =>
      if !req.archived then .denyNotArchived
      else if req.busy then .denyBusy
      else if req.hasUnresolvedOp then .denyUnresolvedOp
      else if req.hasPendingDecision then .denyPendingDecision
      else .allow

inductive ConcurrentOp where
  | create
  | append
  | fork
  | organize
  | read
  deriving DecidableEq, Repr

inductive OpVerdict where
  | allow
  | rejectDeleting
  | rejectAbsent
  deriving DecidableEq, Repr

/-- D-113, R-12. 占位期间并发操作门禁：写操作全部拒收，只读在正式开始提交删文件前照常放行。 -/
def checkOp (life : Life) (op : ConcurrentOp) : OpVerdict :=
  match life, op with
  | .absent, .create => .allow
  | .absent, _ => .rejectAbsent
  | .present, _ => .allow
  | .reserved, .read => .allow
  | .reserved, _ => .rejectDeleting
  | .committing, _ => .rejectDeleting

structure DiskState where
  hasEvents : Bool
  hasHead : Bool
  hasSidecar : Bool
  hasDeletingMarker : Bool
  deriving DecidableEq, Repr

structure SessionState where
  life : Life
  disk : DiskState
  deriving DecidableEq, Repr

def cleanAbsentDisk : DiskState :=
  { hasEvents := false, hasHead := false, hasSidecar := false, hasDeletingMarker := false }

def cleanAbsent : SessionState :=
  { life := .absent, disk := cleanAbsentDisk }

inductive CommitStep where
  | removeSidecar
  | removeHead
  | removeEvents
  | removeMarker
  deriving DecidableEq, Repr

inductive StepEvent where
  | reserve (req : ReserveRequest)
  | release
  | beginCommit
  | commitStep (cs : CommitStep)
  | crashAndRecover
  | shutdown
  deriving DecidableEq, Repr

inductive ObserverView where
  | absent
  | present
  | broken
  deriving DecidableEq, Repr

/-- D-113. 只读观察者按磁盘文件态看到的健康视图：带 `.deleting` 且 `.events` 已缺失时按 `absent`（`NO_SESSION`）处理，绝不误判为损坏。 -/
def observeDisk (d : DiskState) : ObserverView :=
  if d.hasDeletingMarker then
    if d.hasEvents then .present else .absent
  else if d.hasEvents then
    .present
  else if d.hasHead then
    .broken
  else
    .absent

/-- D-113. 崩溃重启后 `CompletePendingDeletions` 的磁盘收敛规则。 -/
def recoverFromDisk (d : DiskState) : SessionState :=
  if d.hasDeletingMarker then
    cleanAbsent
  else if d.hasEvents then
    { life := .present, disk := d }
  else
    cleanAbsent

/-- D-113. 宿主退出 `Journal.Dispose` 排空规则：未提交占位释放标记，已提交占位完成删除。 -/
def drainOnShutdown (st : SessionState) : SessionState :=
  match st.life with
  | .absent => cleanAbsent
  | .present => st
  | .reserved => { life := .present, disk := { st.disk with hasDeletingMarker := false } }
  | .committing => cleanAbsent

/-- D-113. 两段删除完整单步状态机。 -/
def step (st : SessionState) : StepEvent → SessionState
  | .reserve req =>
    if decideReserve st.life req == .allow then
      { life := .reserved, disk := { st.disk with hasDeletingMarker := true } }
    else st
  | .release =>
    if st.life == .reserved then
      { life := .present, disk := { st.disk with hasDeletingMarker := false } }
    else st
  | .beginCommit =>
    if st.life == .reserved then
      { life := .committing, disk := st.disk }
    else st
  | .commitStep .removeSidecar =>
    if st.life == .committing then
      { life := .committing, disk := { st.disk with hasSidecar := false } }
    else st
  | .commitStep .removeHead =>
    if st.life == .committing then
      { life := .committing, disk := { st.disk with hasHead := false } }
    else st
  | .commitStep .removeEvents =>
    if st.life == .committing then
      { life := .committing, disk := { st.disk with hasEvents := false } }
    else st
  | .commitStep .removeMarker =>
    if st.life == .committing && !st.disk.hasSidecar && !st.disk.hasHead && !st.disk.hasEvents then
      cleanAbsent
    else st
  | .crashAndRecover => recoverFromDisk st.disk
  | .shutdown => drainOnShutdown st

def run (st : SessionState) (evs : List StepEvent) : SessionState :=
  evs.foldl step st

/-- 状态良构不变量：内存态与磁盘 `.events` / `.deleting` 标记始终一致，绝不出现无 `.deleting` 的残缺半删态。 -/
def wellFormed (st : SessionState) : Bool :=
  match st.life with
  | .absent => !st.disk.hasEvents && !st.disk.hasHead && !st.disk.hasSidecar && !st.disk.hasDeletingMarker
  | .present => st.disk.hasEvents && !st.disk.hasDeletingMarker
  | .reserved => st.disk.hasEvents && st.disk.hasDeletingMarker
  | .committing => st.disk.hasDeletingMarker

inductive AttachmentAction where
  | deleteExclusive
  | keepShared
  deriving DecidableEq, Repr

/-- D-113. 从属附件与受控产物清理判定：仅当由被删会话引用且无任何其他会话共享时才可删除。 -/
def decideAttachmentCleanup (referencedByDeletedSession sharedByOtherSession : Bool) : AttachmentAction :=
  if referencedByDeletedSession && !sharedByOtherSession then
    .deleteExclusive
  else
    .keepShared

/-- 性质 1：非受信入口或未归档会话永不允许进入删除占位。 -/
theorem untrusted_or_unarchived_never_reserves (life : Life) (req : ReserveRequest)
    (h : req.trustedEntry = false ∨ req.archived = false) :
    decideReserve life req ≠ .allow := by
  unfold decideReserve
  rcases h with ht | ha
  · simp [ht]
  · cases req.trustedEntry <;> cases req.storagePaused <;> cases life <;> simp [ha]

/-- 性质 2：忙会话、有未决操作、有等待决定或处于 `STORAGE_PAUSED` 时永不允许进入删除占位。 -/
theorem busy_unresolved_pending_or_paused_never_reserves (life : Life) (req : ReserveRequest)
    (h : req.busy = true ∨ req.hasUnresolvedOp = true ∨ req.hasPendingDecision = true ∨ req.storagePaused = true) :
    decideReserve life req ≠ .allow := by
  unfold decideReserve
  cases req.trustedEntry
  · simp
  · cases hp : req.storagePaused
    · cases life
      · simp
      · cases req.archived
        · simp
        · rcases h with hb | hu | hpd | hsp
          · simp [hb]
          · cases req.busy <;> simp [hu]
          · cases req.busy <;> cases req.hasUnresolvedOp <;> simp [hpd]
          · simp_all
      · simp
      · simp
    · simp

/-- 性质 3：处于删除占位（`.reserved`）期间，所有写操作（`create`/`append`/`fork`/`organize`）一律拒收，只读（`read`）照常放行。 -/
theorem reserved_blocks_writes_allows_read (op : ConcurrentOp) :
    (op = .read → checkOp .reserved op = .allow) ∧
    (op ≠ .read → checkOp .reserved op = .rejectDeleting) := by
  cases op <;> simp [checkOp]

/-- 辅助不变量：单步迁移保持状态良构。 -/
theorem step_preserves_wellFormed (st : SessionState) (ev : StepEvent) (h : wellFormed st = true) :
    wellFormed (step st ev) = true := by
  cases st with
  | mk life disk =>
    cases disk with
    | mk evs hd sc mk =>
      cases ev with
      | reserve req =>
        dsimp only [step]
        split
        · rename_i hdec
          have hlife : life = .present := by
            simp only [decideReserve] at hdec
            split at hdec
            · simp at hdec
            · split at hdec
              · simp at hdec
              · cases life <;> simp at hdec
                rfl
          subst hlife
          simp_all [wellFormed]
        · exact h
      | release =>
        cases life <;> simp_all [step, wellFormed]
      | beginCommit =>
        cases life <;> simp_all [step, wellFormed]
      | commitStep cs =>
        cases cs <;> cases life <;> cases evs <;> cases hd <;> cases sc <;> cases mk <;>
          simp_all [step, wellFormed, cleanAbsent, cleanAbsentDisk]
      | crashAndRecover =>
        cases life <;> cases evs <;> cases mk <;>
          simp_all [step, recoverFromDisk, wellFormed, cleanAbsent, cleanAbsentDisk]
      | shutdown =>
        cases life <;> cases evs <;> cases mk <;>
          simp_all [step, drainOnShutdown, wellFormed, cleanAbsent, cleanAbsentDisk]

/-- 任意长度的事件序列均保持状态良构。 -/
theorem run_preserves_wellFormed (st : SessionState) (evs : List StepEvent)
    (h : wellFormed st = true) : wellFormed (run st evs) = true := by
  induction evs generalizing st with
  | nil => exact h
  | cons e rest ih => exact ih (step st e) (step_preserves_wellFormed st e h)

/-- 任意良构状态（含任意中间删文件步）对只读观察者均永不显示为损坏。 -/
theorem wellFormed_never_observed_broken (st : SessionState) (h : wellFormed st = true) :
    observeDisk st.disk ≠ .broken := by
  cases st with
  | mk life disk =>
    cases disk with
    | mk evs hd sc mk =>
      cases life <;> cases evs <;> cases hd <;> cases mk <;> simp_all [wellFormed, observeDisk]

/-- 性质 4：任意良构状态发生崩溃并重启收尾后，`.deleting` 存在则干净收敛为 `absent`，不存在则维持完整 `present`（或已 `absent`），绝不损坏。 -/
theorem crash_recovery_converges_cleanly (st : SessionState) (h : wellFormed st = true) :
    let r := step st .crashAndRecover
    wellFormed r = true ∧
    (st.disk.hasDeletingMarker = true → r = cleanAbsent) ∧
    (st.disk.hasDeletingMarker = false → (r.life = .present ∧ r.disk = st.disk) ∨ r = cleanAbsent) ∧
    observeDisk r.disk ≠ .broken := by
  cases st with
  | mk life disk =>
    cases disk with
    | mk evs hd sc mk =>
      cases life <;> cases evs <;> cases hd <;> cases sc <;> cases mk <;>
        simp_all [step, recoverFromDisk, wellFormed, observeDisk, cleanAbsent, cleanAbsentDisk]

/-- 性质 5：宿主正常退出排空后，绝不遗留 `reserved` / `committing` 悬空占位或残留 `.deleting` 标记。 -/
theorem shutdown_leaves_no_dangling_reservation (st : SessionState) (h : wellFormed st = true) :
    let d := step st .shutdown
    wellFormed d = true ∧ d.life ≠ .reserved ∧ d.life ≠ .committing ∧ d.disk.hasDeletingMarker = false := by
  cases st with
  | mk life disk =>
    cases disk with
    | mk evs hd sc mk =>
      cases life <;> cases evs <;> cases hd <;> cases sc <;> cases mk <;>
        simp_all [step, drainOnShutdown, wellFormed, cleanAbsent, cleanAbsentDisk]

/-- 性质 6：跨会话共享引用的附件与受控产物绝不会被删除。 -/
theorem shared_attachment_never_deleted (refByDeleted : Bool) :
    decideAttachmentCleanup refByDeleted true = .keepShared := by
  cases refByDeleted <;> rfl

/-- 附件清理当且仅当由被删会话引用且无他会话共享时执行独占删除。 -/
theorem attachment_deleted_iff_exclusive (refByDeleted sharedByOther : Bool) :
    decideAttachmentCleanup refByDeleted sharedByOther = .deleteExclusive ↔
      refByDeleted = true ∧ sharedByOther = false := by
  cases refByDeleted <;> cases sharedByOther <;> simp [decideAttachmentCleanup]

end Formal.SessionDeletion
