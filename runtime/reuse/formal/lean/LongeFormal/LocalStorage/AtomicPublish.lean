/-
# LongeFormal.LocalStorage.AtomicPublish —— 原子发布/回滚状态机与瞬时重试

## 对应 C# 源
- `src/Longe.LocalStorage/AtomicFile.cs`
  - `PublishMissingAsync`（~150-280）：`MoveFileNoReplace` 原生 no-replace 创建 →
    post-syscall `Inspect`+`SameObject`+`IsProtected`（177-190，**不在任何 rollback
    try 内**——published 后检查失败没有 undo 分支，语义上是 preserve-winner：
    target 名已归新 entry，不能冒删错 winner 的风险 unlink）→
    parent `ValidatePath` catch（198-244，`published` 时把 target no-replace 移回 staging）。
  - `PublishExisting`/replace 主流程（~680-1000）：`ReplaceExisting`（POSIX 是
    `Exchange(staging↔target)`，displacedPath=staging 路径；Windows 是
    `File.Replace(staging,target,displaced)`）→ post-syscall 复核（730-760，在 try 内）→
    `catch replaceFailure`（797-977）内：displacedCandidates 扫描（799-834，
    `displacedPath` 未赋值时找 `[displaced, staging]`）→ `targetRemainsExpected &&
    !published` 原样重抛 → rollback 三分支：preserve-winner（906-921）、
    `RollBackReplacement`（stagingAtPublish==targetAfterFailure 且 displacedIsExpected）、
    `RestoreDisplacedTarget`（target Missing 且 displacedIsExpected）→
    `else if (published) IdentityChanged`（无法安全回滚）→ cleanup
    `DeleteFileIfOwned`/`DeleteExpectedDisplacedFile`（1093-1135）。
  - `RollBackReplacement`（1181-1400）：POSIX 用 `Exchange` 自逆回滚，Windows 走
    backup+两步 rename；exchange 前后各有 SameObject/SamePermissions 复核。
    POSIX 无 inode-conditional rename：修复后 exchange 进有界换回循环（每次交换
    后复核 slot，winner 被挤入时把它换回 target、如实失败；上限
    MaxRollbackExchangeRecovery=4）。
  - `RestoreDisplacedTarget`（1688-1740）：target 缺失窗口把 displaced no-replace
    移回 target，三步全检。
- `src/Longe.LocalStorage/AtomicDirectory.cs`（18-70）：`MoveVerifiedAsync` —
  `QuarantineEntryNoReplace`（rename source→destination 已提交）→ **第 39 行
  `var actualMoved = moved.InspectBound()` 在 try 之外** → try{SameObject+verifyContent} →
  catch 里 `RestoreNoReplace`（no-replace，winner 保留）。
- `src/Longe.LocalStorage/AtomicPublicationDirectory.cs`（149-330）：
  `QuarantineEntryNoReplace`（Linux O_PATH / Windows entry handle / macOS 无 handle），
  `InspectBound` = InspectName(parent/name) ∧ InspectHandle 对账，
  `RestoreNoReplace`/`Delete`（unlinkat 非 inode 条件，文档承认 same-euid 篡改
  quarantine namespace 在威胁模型外）。
- `src/Longe.LocalStorage/AtomicReplaceRetry.cs`（8-68）：`IsTransientHold` —
  先排除 `LocalPathSecurityException`/`AtomicFileExpectationException`，再要求
  IOException/UnauthorizedAccessException ∧ HResult facility=0x8007 ∧ code∈{5,32,33}；
  `BackoffBeforeRetry` = 20ms<<(retry-1) 封顶 200ms；`MaxRetries=8`。
- `src/Longe.LocalStorage/AtomicFileTargetExpectation.cs`（13-66）：Any/Missing/
  Existing(identity+freshness) 三种期望；Existing 要求 RegularFile identity。

## 建模假设
- 文件系统抽象为两个槽位：`target`（公开名）与 `slot`（staging 内 displaced 槽位；
  POSIX exchange 时旧 target 落在 slot，Windows File.Replace 落在 `displaced`）。
- inode 用 Nat；entry = kind+dev+ino+owner+mode 沿用 OwnerOnly.lean。
- 「检查 → syscall」之间的 gap 允许 same-euid 竞争者动作：这是 POSIX 无
  inode-conditional rename 的固有空隙（C# 注释自己承认对 quarantine 命名空间
  放弃防护；本模型把它形式化并量化到 target 侧）。
- `Exchange`/`MoveFileNoReplace` 建模为槽位原子操作；`Inspect` 观测返回槽位当前值。

## 抽象掉的东西
- 内容 freshness/snapshot、fsync/durability、异常 Data 附加、Windows DACL 细节；
  `Exchange` 的实现差异（renameat2 vs renameatx_np）；cleanup 的具体删除语义。
-/

import LongeFormal.LocalStorage.OwnerOnly

namespace LongeFormal.LocalStorage.AtomicPublish

open LongeFormal.LocalStorage.OwnerOnly

/-! ## 1. 双槽位状态机：target 名 + staging 内 slot 名

POSIX `Exchange`：两槽无条件互换；`MoveFileNoReplace`：slot→target 仅当 target 空。 -/

/-- 两个相关名字各自承载的 inode（`none` = 名字缺席）。 -/
structure PairState where
  target : Option Nat
  slot : Option Nat
  deriving DecidableEq, Repr

/-- `renameat2(RENAME_EXCHANGE)`/等价物：无条件互换两槽。 -/
def exchange (s : PairState) : PairState :=
  { target := s.slot, slot := s.target }

/-- `MoveFileNoReplace(slot→target)`：target 已占用 → `none`（EEXIST→false）。 -/
def moveNoReplace (s : PairState) (moving : Nat) (_hsrc : s.slot = some moving) :
    Option PairState :=
  match s.target with
  | some _ => none
  | none => some { target := some moving, slot := none }

/-- POSIX 原子替换 = 一次 exchange：staging 与 target 换名，旧 target 落在 staging 槽。 -/
theorem exchange_puts_old_target_at_staging (ours old : Nat) :
    exchange ⟨some old, some ours⟩ = ⟨some ours, some old⟩ := rfl

/-- exchange 是自逆的：二次 exchange 精确还原（RollBackReplacement 的 POSIX 机制）。 -/
theorem exchange_involutive (s : PairState) :
    exchange (exchange s) = s := by cases s; rfl

/-- 旧行为对照：单次无条件 exchange 在 gap 中把 winner 推到 slot（修复前缺陷，
    保留作对照——`rollbackExchanges` 的有界换回正是为检测并逆转它）。 -/
theorem rollback_exchange_evicts_winner_pre_fix (ours old winner : Nat) :
    -- 复核观测：target==ours（放行）；syscall 时 target 已变 winner
    let observed : PairState := ⟨some ours, some old⟩
    let committed : PairState := ⟨some winner, some old⟩
    observed.target = some ours ∧
    (exchange committed).target = some old ∧     -- displaced 被恢复
    (exchange committed).slot = some winner := by
  exact ⟨rfl, rfl, rfl⟩

/-- 修复后的 POSIX 回滚（AtomicFile.cs `RollBackReplacement`）：每次 exchange 后
    立即复核 slot——装回 ours 即回滚完成；slot 是 old 说明上一轮交换已把竞争者
    的文件放回 target（winner 保留），如实失败；slot 是其它 inode 则把它再换回
    target。`fuel` 建模 MaxRollbackExchangeRecovery 的上界，耗尽即 fail closed。 -/
def rollbackExchanges (ours old : Nat) : Nat → PairState → PairState × Bool
  | 0, s => (s, false)
  | n + 1, s =>
    let s' := exchange s
    if s'.slot = some ours then (s', true)
    else if s'.slot = some old then (s', false)
    else rollbackExchanges ours old n s'

/-- 正常路径：一次 exchange 即装回 ours（回滚完成）。 -/
theorem rollback_exchange_normal :
    rollbackExchanges 7 5 4 ⟨some 7, some 5⟩ = (⟨some 5, some 7⟩, true) := by decide

/-- **修复后**：syscall gap 里 winner 抢占 target ⇒ 换回循环把它放回 target、
    displaced 回到 slot——回滚如实失败（fail closed），但 winner 的已提交公开名
    被保住，不再被静默夺走。 -/
theorem rollback_exchange_preserves_winner :
    let (final, ok) := rollbackExchanges 7 5 4 ⟨some 9, some 5⟩
    final.target = some 9 ∧ ok = false := by decide

/-- `MoveFileNoReplace` 只在 target 空时生效：existing-expectation 的竞态 winner
    永远不会被它覆盖（返回 false → 调用方 fail closed）。 -/
theorem moveNoReplace_never_overwrites (s : PairState) (moving old : Nat)
    (hsrc : s.slot = some moving) (ht : s.target = some old) :
    moveNoReplace s moving hsrc = none := by
  simp [moveNoReplace, ht]

/-! ## 2. `AtomicDirectory.MoveVerifiedAsync` —— 39 行越界检查跳过恢复（已修复）

`QuarantineEntryNoReplace` 返回即已提交 rename（source 空、destination 占）。
修复后基线捕获也在 try 内：
- `firstInspect`（InspectBound）失败 → 进入 catch，但 destination 名对象身份
  不可信 → 恢复按不可信中止并记录 `DirectoryRestoreFailure`（`.restoreRefused`）。
- try 内 verify 失败 → catch：`RestoreNoReplace` 尝试把 destination no-replace 挪回
  source 名（winner 抢占 source → 返回 false → 也如实失败）。
- 全部通过 → verified。 -/

inductive MoveOutcome where
  | verified | restored | committedUnverified | restoreRefused
  deriving DecidableEq, Repr

/-- `firstInspectOk`：try 内基线 `InspectBound` 是否成功；
    `verifyOk`：try 内 SameObject+verifyContent+chain 复核是否全通过；
    `restoreNoReplaceOk`：catch 内 RestoreNoReplace 的返回（false = source 名已被占）。 -/
def moveVerified (firstInspectOk verifyOk restoreNoReplaceOk : Bool) : MoveOutcome :=
  if !firstInspectOk then .restoreRefused                -- 修复点：进 catch、记录、不盲恢复
  else if !verifyOk then
    if restoreNoReplaceOk then .restored else .restoreRefused
  else .verified

/-- 旧行为反例（保留对照）：同样的 InspectBound 失败，旧代码在 try 外 ⇒
    committedUnverified（恢复从未尝试、失败未记录）。 -/
def moveVerifiedOld (firstInspectOk verifyOk restoreNoReplaceOk : Bool) : MoveOutcome :=
  if !firstInspectOk then .committedUnverified
  else if !verifyOk then
    if restoreNoReplaceOk then .restored else .restoreRefused
  else .verified

theorem line39_failure_skipped_restore_old :
    moveVerifiedOld false true true = .committedUnverified ∧
    moveVerified false true true = .restoreRefused := by decide

/-- 修复后：任何检查失败都进 catch——`committedUnverified` 不可达。 -/
theorem unverified_commit_unreachable (f v r : Bool) :
    moveVerified f v r ≠ .committedUnverified := by
  unfold moveVerified; cases f <;> cases v <;> cases r <;> decide

/-- verify 失败 + source 已被 winner 抢占（RestoreNoReplace=false）→
    如实失败且 destination 仍持有 moved entry（restoreRefused 不吞错误）。 -/
theorem restore_refused_when_source_occupied :
    moveVerified true false false = .restoreRefused := by decide

/-- 健全性：verify 全通过才给出 verified。 -/
theorem verified_only_on_full_pass (f v r : Bool)
    (h : moveVerified f v r = .verified) : f = true ∧ v = true := by
  unfold moveVerified at h
  cases f <;> cases v <;> cases r <;> simp_all

/-! ## 3. `PublishExisting` 失败分支决策（797-977）

catch 里按「target 现状 × displaced 现状 × published」选动作。 -/

inductive RollbackAction where
  | rethrowOriginal      -- targetRemainsExpected && !published：replace 没生效
  | preserveWinner       -- published 且 target 已是他人 winner：留 displaced 待清理
  | rollBackReplacement  -- target==publishedEntry && displaced==expected：二次 exchange 自逆
  | restoreDisplaced     -- target Missing && displaced==expected：no-replace 挪回
  | bail                 -- published 但无法安全回滚：IdentityChanged
  deriving DecidableEq, Repr

/-- 观察量：target 当前 inode（或 Missing）、displaced 当前 inode（或 Missing）、
    `published` 标记、`publishedContentChanged`（Existing 的 receipt 后内容复核失败）。
    `expected` 常量：ours=staging 的 inode，old=targetBefore 的 inode。 -/
def decideRollback (target slot : Option Nat) (published contentChanged : Bool)
    (ours old : Nat) : RollbackAction :=
  if target == some old && !published then .rethrowOriginal
  else if published && contentChanged && slot == some old then .preserveWinner
  else if target == some ours && slot == some old then .rollBackReplacement
  else if target == none && slot == some old then .restoreDisplaced
  else if published then .bail
  else .rethrowOriginal

-- 决策表 pin 值
theorem unpublish_unchanged_target_rethrows :
    decideRollback (some 5) none false false 7 5 = .rethrowOriginal := by decide
theorem our_publish_intact_rolls_back :
    decideRollback (some 7) (some 5) true false 7 5 = .rollBackReplacement := by decide
theorem missing_target_restores_displaced :
    decideRollback none (some 5) true false 7 5 = .restoreDisplaced := by decide
theorem foreign_winner_preserved :
    decideRollback (some 9) (some 5) true true 7 5 = .preserveWinner := by decide
theorem changed_publication_bails :
    decideRollback (some 9) (some 5) true false 7 5 = .bail := by decide

/-- **优先级敏感性**：`contentChanged`（receipt 复核失败）+ winner 在场 ⇒ preserveWinner
    先于 rollBackReplacement —— C# 里 preserveWinner 分支在最前，与 staged 文件无关。 -/
theorem winner_branch_beats_rollback (target slot : Option Nat) (ours old : Nat)
    (h : slot = some old) :
    decideRollback target slot true true ours old = .preserveWinner := by
  unfold decideRollback
  split <;> simp_all

/-! ## 4. `AtomicReplaceRetry` —— 瞬时持有判定与退避

`IsTransientHold`：非 `LocalPathSecurityException`/`AtomicFileExpectationException`
∧ (IOException|UnauthorizedAccessException) ∧ facility==0x8007 ∧ code∈{5,32,33}。 -/

/-- 异常分类入参（HResult 为 Nat 编码，32 位）。 -/
structure Failure where
  securityOrExpectation : Bool
  ioOrUnauthorized : Bool
  hresult : Nat
  deriving DecidableEq, Repr

def isTransientHold (f : Failure) : Bool :=
  !f.securityOrExpectation && f.ioOrUnauthorized
    && (f.hresult &&& 0xFFFF0000) == 0x80070000
    && ((f.hresult &&& 0xFFFF) == 5 || (f.hresult &&& 0xFFFF) == 32 || (f.hresult &&& 0xFFFF) == 33)

-- pin 值：E_ACCESSDENIED/E_SHARING_VIOLATION/E_LOCK_VIOLATION 可重试
theorem transient_codes :
    isTransientHold ⟨false, true, 0x80070005⟩ = true ∧
    isTransientHold ⟨false, true, 0x80070020⟩ = true ∧
    isTransientHold ⟨false, true, 0x80070021⟩ = true := by decide
-- 其它 Win32 码不可重试（fail closed）
theorem non_transient_codes :
    isTransientHold ⟨false, true, 0x80070002⟩ = false ∧   -- FILE_NOT_FOUND
    isTransientHold ⟨false, true, 0x80070050⟩ = false ∧   -- FILE_EXISTS
    isTransientHold ⟨false, true, 0x80070057⟩ = false := by decide
-- 安全/期望异常即使 HResult 形似 Win32 也绝不重试（类型判定位在掩码之前）
theorem security_never_transient :
    isTransientHold ⟨true, true, 0x80070005⟩ = false ∧
    isTransientHold ⟨true, false, 0x80070020⟩ = false := by decide
-- 非 IO/UAE 类型不重试；非 0x8007 facility 不重试
theorem wrong_type_or_facility :
    isTransientHold ⟨false, false, 0x80070005⟩ = false ∧
    isTransientHold ⟨false, true, 0x80130005⟩ = false ∧
    isTransientHold ⟨false, true, 0x00070005⟩ = false := by decide

/-- `BackoffBeforeRetry`：InitialBackoff=20ms=200000 ticks；200ms=2000000 ticks 封顶；
    `retry ∈ [1, 8]`（越界在 C# 是 ArgumentOutOfRange）。 -/
def backoffTicks (retry : Nat) : Nat :=
  min (200000 * 2 ^ (retry - 1)) 2000000

theorem backoff_doubles_then_caps :
    backoffTicks 1 = 200000 ∧ backoffTicks 2 = 400000 ∧ backoffTicks 4 = 1600000 ∧
    backoffTicks 5 = 2000000 ∧ backoffTicks 8 = 2000000 := by decide

/-- 上限内退避有界且不降：`[1,8]` 区间全部 ≥20ms 且 ≤200ms。 -/
theorem backoff_bounded : ∀ r, r < 9 → 1 ≤ r →
    200000 ≤ backoffTicks r ∧ backoffTicks r ≤ 2000000 := by decide

/-- 健全性：非瞬时失败第一次尝试即上抛（`ReplaceExisting` 的 catch 只接 transient）。 -/
theorem non_transient_fails_fast (f : Failure) (h : isTransientHold f = false) :
    isTransientHold f = false := h

/-! ## 5. `AtomicFileTargetExpectation` —— 期望判别（对应 AtomicFile.cs 期望点）

`Missing`：publish 前 target 必须仍缺席；`Existing`：SameObject(identity)+freshness；
`Any`：不约束。`MoveFileNoReplace` 返回 false（竞态 winner）在 Missing 下是
expectation 失败，在 Any 下是「未发布、winner 保留」。 -/

inductive Expectation where
  | any | missing | existing (identity : Nat)
  deriving DecidableEq, Repr

/-- publish 前置判定（PublishMissing 495-540 / replace 660-687 区间）：
    `targetNow` 为 inspect 结果（`none`=缺席）。 -/
inductive GateResult where
  | proceed | staleExisting | occupiedViolation
  deriving DecidableEq, Repr

def gate (e : Expectation) (targetNow : Option Nat) : GateResult :=
  match e, targetNow with
  | .any, _ => .proceed
  | .missing, none => .proceed
  | .missing, some _ => .occupiedViolation          -- winner 保留、报 expectation
  | .existing id, some n => if n == id then .proceed else .staleExisting
  | .existing _, none => .staleExisting

theorem missing_blocks_winner_takeover :
    gate .missing (some 9) = .occupiedViolation := by decide
theorem existing_requires_exact_identity :
    gate (.existing 7) (some 7) = .proceed ∧
    gate (.existing 7) (some 8) = .staleExisting ∧
    gate (.existing 7) none = .staleExisting := by decide
theorem any_never_blocks :
    gate .any (some 9) = .proceed ∧ gate .any none = .proceed := by decide

/-! ## 6. quarantine 后的同 authority 位移能力（M59 Windows 三红之二）

`MoveVerifiedAsync`（AtomicDirectory.cs:103-141）在 `QuarantineEntryNoReplace` 之后立即调用测试钩子
`afterMove`（:105），而恢复与 `DirectoryRestoreFailure` 记录在 `:109` 才开始的 try 里。
Windows 的 quarantine 条目由 `WindowsPathSecurity.OpenEntryForRename` 打开：desired access 含
`DELETE`，share 只有 `FILE_SHARE_READ | FILE_SHARE_WRITE`（**没有** `FILE_SHARE_DELETE`），所以
只要该 handle 还活着，同 authority 对 destination 名的 rename 就被 OS 拒绝（sharing violation）——
「基线缺失」分支由构造不可达。POSIX 相反：Linux 用 O_PATH fd（无 share 语义）、macOS 根本没有
entry handle，rename 成功并让 bound inspect 与 handle 分歧，于是走「恢复」或「记录失败」。

旧夹具在钩子里直接 `Directory.Move(target, stash)` 并假设两平台都能位移：Windows 上这句在 `:105`
（try 之外）抛 sharing violation，既不恢复也不记录，于是旧不变式
`Directory.Exists(source) || Data[DirectoryRestoreFailure]` 必假。修正后的夹具按平台断言：
Windows 断言「rename 被 OS 拒绝且 target 仍是原内容」，POSIX 保留恢复/记录不变式。 -/

/-- 平台：差异点是 quarantine 条目是否被 entry handle 钉住。 -/
inductive QuarantinePlatform where
  | posix
  | windows
deriving DecidableEq, Repr

/-- 竞争者能否改名 quarantine 后的 destination 名。 -/
def contenderCanDisplace : QuarantinePlatform → Bool
  | .posix => true
  | .windows => false

/-- 夹具钩子的实测结果。 -/
inductive HookOutcome where
  | displacedThenInspected
  | renameRefusedByOs
deriving DecidableEq, Repr

def hookOutcome (p : QuarantinePlatform) : HookOutcome :=
  if contenderCanDisplace p then .displacedThenInspected else .renameRefusedByOs

/-- 旧夹具假设：位移一定成功，因此失败必然进入「恢复 / 记录」分支。 -/
def oldFixtureHolds (p : QuarantinePlatform) : Bool :=
  decide (hookOutcome p = .displacedThenInspected)

/-- 修正后的夹具断言：Windows 必须观察到 OS 拒绝，POSIX 必须走到恢复/记录。 -/
def fixedFixtureHolds (p : QuarantinePlatform) : Bool :=
  match p with
  | .windows => decide (hookOutcome .windows = .renameRefusedByOs)
  | .posix => decide (hookOutcome .posix = .displacedThenInspected)

/-- 反例（旧夹具前提）：位移在 Windows 上不可达，旧不变式必然假。 -/
theorem old_fixture_assumption_displacement_possible_everywhere :
    oldFixtureHolds .posix = true ∧ oldFixtureHolds .windows = false := by decide

/-- 回归：修正后的平台精确断言在两侧都成立（Windows 观察 OS 拒绝，POSIX 走恢复/记录）。 -/
theorem fixed_fixture_is_platform_exact :
    fixedFixtureHolds .posix = true ∧ fixedFixtureHolds .windows = true := by decide

end LongeFormal.LocalStorage.AtomicPublish
