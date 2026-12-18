/-
# LongeFormal.LocalStorage.PermissionPreservation —— Windows 原子替换的 DACL 保留与失败回收（#1249）

## 对应 C# 源与成员锚点
- `src/Longe.LocalStorage/AtomicFile.cs`
  - `WriteAsync(string, Func<FileStream, CancellationToken, ValueTask>, AtomicFilePermissions,
    AtomicFileTargetExpectation, AtomicFilePublicationCapture?, AtomicFileTestHooks?, CancellationToken)`：
    `PreserveExisting` 分支在 replace syscall 之后把发布前已验证的 DACL 原样写回 target
    （`RestorePreservedTargetPermissions`），再复核 `targetBefore.SamePermissions(targetAfterSyscall)`；
    失败路径上的回滚 syscall-gap 比对改用「我们最后亲自写定并复核过的 DACL」（`publishedPermissions`）。
  - `ReplaceExisting(...)`：syscall 返回后立刻就地捕获发布产物（`out LocalEntry publishedEntry`），
    那是唯一还没被 hook 或失败处理动过的 DACL 观测点。
  - `RollBackReplacement(...)`：Windows 回滚分支在 `File.Replace` 之后同样把 displaced 条目的
    DACL 写回恢复出来的 target，`publishedPermissions` 作为回滚前 syscall-gap 的预期 DACL。
  - `RestorePreservedTargetPermissions(string, LocalEntry, LocalEntry, AtomicPublicationDirectory)`：
    以 `READ_CONTROL | WRITE_DAC` handle 复核 identity → 写回 DACL → 复核 DACL 与路径 entry。
- `src/Longe.LocalStorage/WindowsPathSecurity.cs`
  - `RestoreDacl(SafeFileHandle, string)`：走 `SetKernelObjectSecurity` 的 DACL 段（不经托管
    `SetAccessControl`，后者写入前会重算继承），按 DACL 自身保护位显式给出
    `PROTECTED`/`UNPROTECTED_DACL_SECURITY_INFORMATION`。
  - `OpenDaclAuthority(string)`：no-follow 打开并索取 `WRITE_DAC`，不带 `WRITE_DATA`/`WRITE_OWNER`。
- 真实回归：`tests/Longe.LocalStorage.Tests/WindowsInheritedDaclPublicationTests.cs`
  （在**非受保护、带可继承 ACE** 的目录里跑，与 git 检出的用户仓库一致）。

## 缺陷（RED）
Windows `File.Replace`（`ReplaceFileW`）**不保留被替换文件的 DACL**：它取「被替换条目的非继承
ACE + 替换条目当前所在目录（私有 staging 目录）的继承 ACE」。目标 DACL 全部来自父目录继承时
（git 检出的普通文件正是这种），发布后的 DACL 只剩 staging 目录那条 owner-only ACE。旧规则在
syscall 之后逐项比对 DACL，因此：

1. 内容**已经**替换成功，却抛出 `LocalPathSecurityException: atomic replace syscall published
   unexpected target permissions`；
2. 回滚的 syscall-gap 比对拿 displaced 条目的 DACL 当预期，同样失配，于是回滚被拒；
3. `.staging-<32hex>/displaced`（含用户原文件）留在用户仓库里，`git status` 多出 `??` 目录。

首次写入 100% 复现、重试一次成功——重试时「发布前 target」已经是上次发布的产物，DACL 自然一致。

## 建模假设
- `syscallDacl` 是 replace syscall 的 DACL 产物，作为**观测到的事实**建模（实机探针见旧仓 longe-legacy
  7d9f6a6 的 `formal/lean/findings/2026-11-18-windows-replace-file-drops-inherited-target-dacl.md`），不从 ACE 集合推导；
  本模型不描述 `ReplaceFileW` 的内部合并算法。
- 「写回」抽象为 `restoreDacl`：把已验证 DACL 放到 target 上，并视为原子且可判成败
  （`restoreSucceeds`）。具体的句柄复核、信息位选择与失败分类由 C# 测试覆盖。
- 「发布产物仍是 target 上的那个对象」抽象为 `targetIsOurs` 布尔：真实实现用
  `SameObject`（kind + file id + owner）判定。
- 授权语义沿用 `DaclProvenance`：DACL 相等 ⇒ Windows AccessCheck 判定相同（那里的等价性已对
  相邻重复 ACE 与继承来源标记证明），本模块证明「发布后 target 的 DACL 就是已验证的那个 DACL」，
  因此发布不改变任何主体的授权判定。

## 抽象掉的东西
- ACE 集合内部结构、继承合并算法、SDDL 编解码与 `SetKernelObjectSecurity` 的信息位组合；
- 内容快照/摘要、fsync/durability、异常 `Data` 附加的具体键名（只建模「主错误保留、清理失败
  另记」的语义）；
- 双槽交换、no-replace rename、瞬时重试退避等发布槽位细节——已由 `AtomicPublish` 覆盖；
- 「发布后第三方改写内容」的 preserve-winner 分支（`publishedContentChanged`）。
-/

import LongeFormal.LocalStorage.DaclProvenance

namespace LongeFormal.LocalStorage.PermissionPreservation

open LongeFormal.LocalStorage.DaclProvenance

/-- 一个 regular file entry：内容标记 + DACL。`content` 只用等值比较，不建模字节。 -/
structure Entry where
  content : Nat
  dacl : Dacl
  deriving DecidableEq, Repr

/-- replace syscall 之后的物理世界：target 名、staging 内的 displaced 备份、
    staging payload 槽位，以及 staging 目录是否还在用户目录里。 -/
structure World where
  target : Option Entry
  displaced : Option Entry
  staging : Option Entry
  stagingDirectory : Bool
  deriving DecidableEq, Repr

/-- 发布判定的结果：发布成功，或失败并保留主错误（清理失败另记，不覆盖主错误）。 -/
inductive Result where
  | published (world : World)
  | failed (world : World) (primary : Nat) (cleanupFailure : Option Nat)
  deriving DecidableEq, Repr

/-- Windows replace syscall 的产物：target 承载替换条目的内容与 syscall 自己的 DACL，
    原 target 落到 `displaced`（保留其原 DACL，备份不改写），staging 目录仍在。
    `syscallDacl` **不是**被替换条目的原 DACL，这正是 #1249 的根因。 -/
def replaceSyscall (original published : Entry) (syscallDacl : Dacl) : World :=
  { target := some ⟨published.content, syscallDacl⟩
    displaced := some original
    staging := none
    stagingDirectory := true }

/-- 把已验证的 DACL 原样写回 target（#1249 的修复动作）。 -/
def restoreDacl (world : World) (verified : Entry) : World :=
  match world.target with
  | none => world
  | some current => { world with target := some { current with dacl := verified.dacl } }

/-- 回滚：把 displaced 放回 target 名，并回收 staging 目录。 -/
def rollback (world : World) : World :=
  { target := world.displaced
    displaced := none
    staging := none
    stagingDirectory := false }

/-- 回收 staging：payload 与 displaced 都不再占据用户目录。 -/
def cleanStaging (world : World) : World :=
  { target := world.target
    displaced := none
    staging := none
    stagingDirectory := false }

/-- 修复前的判定：syscall 之后逐项比对 DACL，不一致就报失败；失败路径既不回滚也不回收
    staging 目录，于是「内容已替换 + 报错 + `.staging-*` 残留」同时成立。 -/
def oldRule (original published : Entry) (syscallDacl : Dacl) : Result :=
  let world := replaceSyscall original published syscallDacl
  if syscallDacl = original.dacl then .published (cleanStaging world)
  else .failed world 1 none

/-- 修复后的判定：syscall 之后把已验证 DACL 写回并复核；写回不可用（或发布产物已被第三方
    换走）即 fail closed，按回滚/保留原内容两条分支收尾，绝不把不一致的 DACL 当成功。 -/
def newRule (original published : Entry) (syscallDacl : Dacl)
    (restoreSucceeds targetIsOurs : Bool) : Result :=
  let world := replaceSyscall original published syscallDacl
  if targetIsOurs then
    if restoreSucceeds then .published (cleanStaging (restoreDacl world original))
    -- DACL 写不回：回滚成原条目并回收 staging。
    else .failed (cleanStaging (restoreDacl (rollback world) original)) 1 none
  else
    -- 发布产物已被第三方换走：不碰 target，原内容留在 displaced 备份里。
    .failed world 1 none

/-! ## 实机反例（RED）

目标 DACL 完全来自父目录继承：SYSTEM / Administrators / 当前用户三条继承 ACE
（`WindowsInheritedDaclPublicationTests` 用带可继承 ACE 的非受保护目录复现）。
replace syscall 产出的 DACL 只有 staging 目录那一条 owner-only ACE。 -/

/-- 父目录继承下来的三条 Allow ACE（SYSTEM 18、Administrators 544、当前用户 1002）。 -/
def inheritedTriple : Dacl :=
  { autoInherited := false,
    isProtected := false,
    aces := [⟨.allow, true, 0, 0x1F01FF, 18, 0⟩,
             ⟨.allow, true, 0, 0x1F01FF, 544, 0⟩,
             ⟨.allow, true, 0, 0x1F01FF, 1002, 0⟩] }

/-- 私有 staging 目录里新建文件的 DACL：只有当前用户那一条继承 ACE。 -/
def stagingDirOnly : Dacl :=
  { autoInherited := true,
    isProtected := false,
    aces := [⟨.allow, true, 0, 0x1F01FF, 1002, 0⟩] }

/-- 用户仓库里被 git 检出、正要被覆盖的普通文件。 -/
def reproOriginal : Entry := ⟨1, inheritedTriple⟩

/-- staging payload（新内容），其自身 DACL 是私有 staging 目录的产物。 -/
def reproPublished : Entry := ⟨2, stagingDirOnly⟩

/-- 修复前规则的最小反例：内容已经替换、错误已经报出、staging 目录仍然留着。 -/
theorem old_rule_reports_failure_after_publishing_and_leaves_staging :
    oldRule reproOriginal reproPublished stagingDirOnly =
      .failed
        { target := some ⟨2, stagingDirOnly⟩
          displaced := some reproOriginal
          staging := none
          stagingDirectory := true }
        1
        none := by
  decide

/-- 反例的两条现场事实：target 已是新内容（发布其实成功），且 staging 目录还在。 -/
theorem old_rule_failure_hides_a_completed_publication :
    (match oldRule reproOriginal reproPublished stagingDirOnly with
     | .failed world _ _ => world.target = some ⟨2, stagingDirOnly⟩ && world.stagingDirectory
     | .published _ => false) = true := by
  decide

/-! ## 结果访问器：世界与主错误分开读，失败判定不清洗主错误 -/

/-- 结果里的物理世界（成功与失败都带世界）。 -/
def Result.world : Result → World
  | .published world => world
  | .failed world _ _ => world

/-- 结果里的主错误（发布成功时为 `none`）。 -/
def Result.primary : Result → Option Nat
  | .published _ => none
  | .failed _ primary _ => some primary

/-! ## 回归（GREEN） -/

/-- 修复后：同一份实机输入被正确发布——DACL 是已验证的原 DACL，staging 目录已回收。 -/
theorem new_rule_publishes_with_the_preserved_dacl :
    newRule reproOriginal reproPublished stagingDirOnly true true =
      .published { target := some ⟨2, inheritedTriple⟩
                   displaced := none
                   staging := none
                   stagingDirectory := false } := by
  decide

/-- 成功分支的世界形态（`targetIsOurs` 与 `restoreSucceeds` 都为真）。 -/
theorem new_rule_success_world (original published : Entry) (syscallDacl : Dacl) :
    Result.world (newRule original published syscallDacl true true) =
      cleanStaging (restoreDacl (replaceSyscall original published syscallDacl) original) := rfl

/-- 发布结果的 DACL 恰是已验证的 DACL（不是「收窄或放宽后的近似」）。 -/
theorem new_rule_published_dacl_is_the_verified_dacl
    (original published : Entry) (syscallDacl : Dacl)
    (world : World)
    (h : newRule original published syscallDacl true true = .published world) :
    world.target = some ⟨published.content, original.dacl⟩ := by
  have hw : cleanStaging (restoreDacl (replaceSyscall original published syscallDacl) original) = world := by
    have hstep := congrArg Result.world h
    rwa [new_rule_success_world] at hstep
  rw [← hw]
  simp [cleanStaging, restoreDacl, replaceSyscall]

/-- 任意 DACL 与自身等价（比较器自反）。 -/
theorem equivalent_self (d : Dacl) : equivalentDacl d d = true := by
  simp [equivalentDacl, normalizeDacl]

/-- 因此发布与「不发布、保持原 DACL」在授权语义上等价。 -/
theorem new_rule_publishes_an_equivalent_dacl
    (original published : Entry) (syscallDacl : Dacl) (world : World) (current : Entry)
    (h : newRule original published syscallDacl true true = .published world)
    (htarget : world.target = some current) :
    equivalentDacl current.dacl original.dacl = true := by
  have hsame := new_rule_published_dacl_is_the_verified_dacl
    original published syscallDacl world h
  rw [htarget] at hsame
  have hcurrent : current = ⟨published.content, original.dacl⟩ := Option.some.inj hsame
  rw [hcurrent]
  exact equivalent_self original.dacl

/-- 成功路径不收留 staging 目录：用户仓库里不再出现 `.staging-*`。 -/
theorem new_rule_success_leaves_no_staging
    (original published : Entry) (syscallDacl : Dacl) (restoreSucceeds : Bool)
    (world : World)
    (h : newRule original published syscallDacl restoreSucceeds true = .published world) :
    world.stagingDirectory = false := by
  have hw : Result.world (newRule original published syscallDacl restoreSucceeds true) = world := by
    simpa [Result.world, newRule] using congrArg Result.world h
  rw [← hw]
  cases restoreSucceeds <;> rfl

/-- 成功发布时主错误为空：修复不会把成功标成失败。 -/
theorem new_rule_success_has_no_primary_error
    (original published : Entry) (syscallDacl : Dacl) :
    Result.primary (newRule original published syscallDacl true true) = none := rfl

/-- DACL 写不回时按回滚收尾：target 恢复成原条目（内容 + 原 DACL），
    displaced 槽位与 staging 目录都归零。 -/
theorem new_rule_restore_failure_rolls_back_and_cleans
    (original published : Entry) (syscallDacl : Dacl) :
    (Result.world (newRule original published syscallDacl false true)).target
        = some ⟨original.content, original.dacl⟩ ∧
      (Result.world (newRule original published syscallDacl false true)).stagingDirectory = false ∧
      (Result.world (newRule original published syscallDacl false true)).displaced = none := by
  simp [newRule, Result.world, cleanStaging, restoreDacl, rollback, replaceSyscall]

/-- 发布产物已被第三方换走时绝不「成功」：fail closed。 -/
theorem new_rule_foreign_target_is_rejected
    (original published : Entry) (syscallDacl : Dacl) (restoreSucceeds : Bool) :
    (match newRule original published syscallDacl restoreSucceeds false with
     | .failed _ _ _ => true
     | .published _ => false) = true := by
  cases restoreSucceeds <;> simp [newRule]

/-- 失败时不丢用户原内容：`targetIsOurs = false` 分支不碰 target，displaced 备份仍在。 -/
theorem new_rule_foreign_target_keeps_the_original_backup
    (original published : Entry) (syscallDacl : Dacl) (restoreSucceeds : Bool)
    (world : World) (primary : Nat) (cleanupFailure : Option Nat)
    (h : newRule original published syscallDacl restoreSucceeds false
          = .failed world primary cleanupFailure) :
    world.displaced = some original := by
  have hw : Result.world (newRule original published syscallDacl restoreSucceeds false) = world := by
    simpa [Result.world] using congrArg Result.world h
  rw [← hw]
  cases restoreSucceeds <;> rfl

/-- 修复不放宽既有判定：syscall 已经保留了 DACL 时，新规则照旧发布。 -/
theorem new_rule_accepts_everything_old_rule_accepted
    (original published : Entry) :
    newRule original published original.dacl true true =
      .published { target := some ⟨published.content, original.dacl⟩
                   displaced := none
                   staging := none
                   stagingDirectory := false } := by
  simp [newRule, cleanStaging, restoreDacl, replaceSyscall]

/-- DACL 写回幂等：写两次等于写一次（回滚链上的重复写回不改变结果）。 -/
theorem restoreDacl_idempotent (world : World) (verified : Entry) :
    restoreDacl (restoreDacl world verified) verified = restoreDacl world verified := by
  cases h : world.target with
  | none => simp [restoreDacl, h]
  | some current => simp [restoreDacl, h]

/-- 回滚后 staging 目录与 displaced 槽位都归零（既有 fail-closed 收尾在修复后仍成立）。 -/
theorem rollback_leaves_no_staging (world : World) :
    (rollback world).stagingDirectory = false ∧ (rollback world).displaced = none := by
  constructor <;> rfl

/-- 回滚保留用户原内容：回滚后的 target 就是 displaced 那个 entry。 -/
theorem rollback_restores_the_displaced_entry (original : Entry) :
    (rollback (replaceSyscall original reproPublished stagingDirOnly)).target = some original := by
  rfl

end LongeFormal.LocalStorage.PermissionPreservation
