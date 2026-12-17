/-
# LongeFormal.LocalStorage.SecureOpen —— OpenFile 决策表、独占租约与释放序

## 对应 C# 源
- `src/Longe.LocalStorage/OwnerOnlyPath.cs`
  - `OpenFile`（1794-1928）：share/options 白名单 → EnsureDirectory(parent) →
    `before` inspect → `createExclusively`/`effectiveMode` 映射（1846-1857）→
    `PathSecurity.OpenFile`（O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK，CreateNew 时另加
    O_CREAT|O_EXCL+mode 0600）→ opened-inspect + before 对账（1878-1886）→
    `RequireHandlePath`（1888，POSIX：路径仍解析到同一 inode）→ 收紧（1889-1892）→
    secured 复核 + `IsPrivate`（1894-1908）→ truncate/append（1910-1917）→
    再次 `RequireHandlePath`（1919）→ 返回。
  - `OpenExclusiveLease`（1747-1792）：`OpenFile(OpenOrCreate, ReadWrite, Share.None)`
    → secureCreationRace 时无 hooks 重开一次 → `held=Inspect(stream)`、
    `current=Inspect(path)`，current 必须是 RegularFile ∧ `SameObject(held)` 才返回；
    否则 dispose 重试，attempt==2（第 3 次，行 1785-1790）抛 `LocalPathLeaseException`。
  - `ValidateFileHandleCore`（685-732）：tighten 可选、requirePath 可选的 exact-handle 复核。
- `src/Longe.LocalStorage/UnixPathSecurity.cs`
  - `OpenFile`（464-576）：`share == FileShare.None` ⇒ `flock(LOCK_EX|LOCK_NB)`，
    EWOULDBLOCK(11)/EAGAIN(35) → `LocalPathLeaseException`；`PathBoundFileStream` 包装。
  - `ReleaseExclusiveLock`（585-600）：dispose 时对该 exact descriptor `LOCK_UN`
    （flock 属于 open file description，fork 出的子进程在 exec 前持有副本）。
- `src/Longe.LocalStorage/PathBoundFileStream.cs`（45-87）：Dispose(bool)/DisposeAsync
  两条路径都经 `ReleaseHeldHandle`：基类 flush + 交还 handle 引用 →
  `_releaseBeforeClose`（LOCK_UN）→ `DangerousRelease` → close。
- `src/Longe.LocalStorage/ExclusiveLeaseWait.cs`（23-77）：25ms 轮询的预算等待，
  耗尽预算时重抛最后一次 `LocalPathLeaseException`；`Acquire`（同步）无 hooks 参数。
- `src/Longe.LocalStorage/WindowsPathSecurity.cs`（逐成员登记，见 anchors/Evidence 的
  anchors/LocalStorage/SecureOpen.yaml；§6 只建模 `ExtendedPath` 的形态映射与长度门）
  - `ExtendedPath`：路径型 Win32 入口的 extended-length 前缀适配（§6 建模）。
  - `IsWindowsFullyQualified`：`ExtendedPath` 的绝对性判定（盘符绝对 / UNC），**平台无关判定**；
    §6 把它抽象成 `WinPathKind` 的分类前提，不建模字符串细节。
  - `Inspect` / `InspectPathIdentity` / `TryResolveRealPath`：路径型读取入口，调用点一律先过
    `ExtendedPath`；本模块不建模它们的检查顺序与错误映射（out-of-scope）。
  - `LockDirectory` / `OpenGeneratedFile` / `OpenFile` / `CreatePrivateFile`：路径型打开入口，
    同样先过 `ExtendedPath`；其句柄/权限语义见 `OwnerOnly.lean` 与 `SecureOpen.lean` §1-§5。
  - `MoveFileNoReplace`：`MoveFileExW` 的 no-replace 移动，**源与目标两侧**都过 `ExtendedPath`
    （§6.2 `move_widens_both_sides`）。
  - 未触及的 handle-relative 入口：`OpenEntryAt`（`NtOpenFile`+`RootDirectory`）、
    `MoveEntryNoReplace`、`SetFileInformationByHandle`、`GetFinalPathNameByHandleW`、
    `GetFileInformationByHandleEx`、`Get/SetKernelObjectSecurity`——它们不受长度门影响。

## 建模假设
- filesystem 抽象为「各检查点上 path 当前承载的 entry」序列：调用方步骤之间允许
  任意竞态动作（建模假设 —— C# 的检查点是 inspect/syscall，交错就发生在这些点之间）。
- `SameObject` = kind∧dev:ino∧owner（见 OwnerOnly.lean）。
- flock 绑定 open file description：模型里锁随 `ino` 走，替换路径名所指的 entry 不产生新锁。
- `IsSecureCreationRace` 重试一次：第一次 OpenFile 的 IdentityChanged(secureCreationRace)
  ⇒ 第二次 OpenFile（无 hooks），其异常不再重试。

## 抽象掉的东西
- Windows 独占 handle 语义（FileShare.None 的原生排他，锁文件不可换名）；
  fchmod/normalize 细节（见 OwnerOnly.lean §4）；FileOptions 过滤；DisposeAsync
  的内部路由（只建模「三条释放路径都过 ReleaseHeldHandle」这一不变量）。
-/

import LongeFormal.LocalStorage.OwnerOnly

namespace LongeFormal.LocalStorage.SecureOpen

open LongeFormal.LocalStorage.OwnerOnly

/-! ## 1. FileMode 决策表（OpenFile 1731-1742, 1861-1862） -/

/-- `System.IO.FileMode` 的相关值。 -/
inductive FMode where
  | createNew | create | open | openOrCreate | truncate | append
  deriving DecidableEq, Repr

/-- `CreatesFile`（1861-1862）：CreateNew|Create|OpenOrCreate|Append。 -/
def createsFile : FMode → Bool
  | .createNew | .create | .openOrCreate | .append => true
  | .open | .truncate => false

/-- OpenFile 的计划（1731-1739）：`createExclusively`/`effectiveMode`（Open|CreateNew）、
    truncate/append 标记。`err` 表示 1731-1733 的「已存在」提前抛错。 -/
structure Plan where
  err : Bool
  createExcl : Bool
  effectiveCreate : Bool
  truncate : Bool
  append : Bool
  deriving DecidableEq, Repr

def planOpen (beforeKind : EKind) (mode : FMode) : Plan :=
  let existing := beforeKind == .file
  if existing && mode == .createNew then ⟨true, false, false, false, false⟩
  else
    let createExcl := beforeKind == .missing && createsFile mode
    ⟨ false, createExcl, createExcl,
      mode == .truncate || (existing && mode == .create),
      mode == .append ⟩

-- 完整决策表 pin 值（before ∈ {missing, file}，mode 全覆盖）
theorem plan_createNew_on_existing_fails :
    (planOpen .file .createNew).err = true := by decide
theorem plan_create_exclusive_when_missing :
    (planOpen .missing .createNew) = ⟨false, true, true, false, false⟩ ∧
    (planOpen .missing .create) = ⟨false, true, true, false, false⟩ ∧
    (planOpen .missing .openOrCreate) = ⟨false, true, true, false, false⟩ ∧
    (planOpen .missing .append) = ⟨false, true, true, false, true⟩ := by decide
theorem plan_open_existing_truncates_only_for_create_truncate :
    (planOpen .file .open) = ⟨false, false, false, false, false⟩ ∧
    (planOpen .file .create) = ⟨false, false, false, true, false⟩ ∧
    (planOpen .file .truncate) = ⟨false, false, false, true, false⟩ ∧
    (planOpen .file .append) = ⟨false, false, false, false, true⟩ := by decide
theorem plan_open_missing_does_not_create :
    (planOpen .missing .open) = ⟨false, false, false, false, false⟩ ∧
    (planOpen .missing .truncate) = ⟨false, false, false, true, false⟩ := by decide

/-- 决策表健全性：已有 entry 上任何非 err 计划都不会独占创建。 -/
theorem existing_never_exclusive (mode : FMode) :
    (planOpen .file mode).createExcl = false := by
  cases mode <;> decide

/-- 缺位时 open/truncate 不产生创建（open() 会 ENOENT 失败）。 -/
theorem missing_noncreating_is_open_only (mode : FMode)
    (h : createsFile mode = false) :
    (planOpen .missing mode).createExcl = false := by
  cases mode <;> simp [createsFile] at h <;> decide

/-! ## 2. secure open 流水线的对账不变量

`secureOpen` 把 1688-1813 建模为：观测序列 `w = [wBefore, wOpened, wPath, wSecured, wFinal]`，
`wOpened` 是 open() 返回 handle 的 entry（其余都是 path 的 inspect 结果）。
只有观测全部一致才返回绑定 `ino` 的 handle；任何一步不符立即拒绝。
- createExcl ⇒ wBefore=missing；open 结果为新 inode `created`（模型输入），
  但 EEXIST 竞态（`wOpened = .raced`）走 1747-1761 的 secureCreationRace 分支。 -/

/-- 一次 secure open 的观测记录。 -/
structure OpenObs where
  wBefore : EKind      -- 行 1720-1724 的 Inspect(path)
  wOpened : Option Nat -- 行 1763 的 Inspect(handle)；none = open 失败（EEXIST 竞态等）
  wPath : Option Nat   -- 行 1773 RequireHandlePath 的 Inspect(path)
  wSecured : Option Nat -- 行 1779 的 Inspect(handle)（tighten 后）
  wFinal : Option Nat  -- 行 1804 RequireHandlePath 的 Inspect(path)
  deriving DecidableEq, Repr

/-- `secureOpen` 结果。 -/
inductive OpenResult where
  | acquired (ino : Nat) | creationRace | rejected
  deriving DecidableEq, Repr

/-- 忠实移植：before 已存在 ⇒ opened 必须 SameObject(before)；before 缺失 ⇒
    必须 createExcl（否则 1765-1771 IdentityChanged）；之后每次 path 复核都要
    回到同一 inode。`w*` 为 none 视作 open/inspect 失败（上抛）。 -/
def secureOpen (mode : FMode) (before : Entry) (o : OpenObs) : OpenResult :=
  let plan := planOpen before.kind mode
  if plan.err then .rejected
  else match o.wOpened with
    | none =>
      -- open 失败：createExcl 时复核 raced entry（1749-1760）
      if plan.createExcl then .creationRace else .rejected
    | some opened =>
      let identityOk :=
        if before.kind == .missing then plan.createExcl
        else sameObject before ⟨.file, before.dev, opened, before.owner, before.mode⟩
      if identityOk && o.wPath == some opened &&
         o.wSecured == some opened && o.wFinal == some opened then
        .acquired opened
      else .rejected

/-- 稳态：观测全一致 ⇒ 获得原 entry 的 handle。 -/
theorem stable_open_acquires :
    secureOpen .open ⟨.file, 1, 7, 1000, 0o600⟩
      ⟨.file, some 7, some 7, some 7, some 7⟩ = .acquired 7 := by decide

/-- 反例 pin 值：before=file(ino 7)，open 到 ino 8（被替换）⇒ IdentityChanged，绝不返回。 -/
theorem swapped_at_open_rejected :
    secureOpen .open ⟨.file, 1, 7, 1000, 0o600⟩
      ⟨.file, some 8, some 8, some 8, some 8⟩ = .rejected := by decide

/-- before=missing 但调用方未请求创建语义（open）⇒ 即使 open 成功也拒绝
    （1765-1771 的第一支：`before.Missing ∧ ¬createExclusively`）。 -/
theorem appeared_during_plain_open_rejected :
    secureOpen .open missingEntry
      ⟨.missing, some 8, some 8, some 8, some 8⟩ = .rejected := by decide

/-- 创建竞态：missing + createExcl 但 open 返回 EEXIST（wOpened=none）
    ⇒ `creationRace`（C# 抛 IsSecureCreationRace；`OpenExclusiveLease` 凭此重试）。 -/
theorem create_race_is_classified :
    secureOpen .openOrCreate missingEntry
      ⟨.missing, none, none, none, none⟩ = .creationRace := by decide

/-- 非创建模式 open 失败直接上抛（不重分类为 race）。 -/
theorem plain_open_failure_not_race :
    secureOpen .open missingEntry
      ⟨.missing, none, none, none, none⟩ = .rejected := by decide

/-- 中段 path 复核失败：opened=7，RequireHandlePath 时 path 已是 8 ⇒ 拒绝。 -/
theorem path_swap_at_handle_check_rejected :
    secureOpen .open ⟨.file, 1, 7, 1000, 0o600⟩
      ⟨.file, some 7, some 8, some 7, some 7⟩ = .rejected := by decide

/-- **健全性**：`secureOpen` 只要 `acquired i`，则 open 之后的所有 path/handle 复核
    观测到的 inode 都是 i —— 即返回的 handle 自 open 起在每一步都与 path 同名同物。 -/
theorem acquired_means_all_checks_point_to_it (mode : FMode) (before : Entry)
    (o : OpenObs) (i : Nat)
    (h : secureOpen mode before o = .acquired i) :
    o.wOpened = some i ∧ o.wPath = some i ∧ o.wSecured = some i ∧ o.wFinal = some i := by
  cases mode <;> cases ho1 : o.wOpened <;> cases ho2 : o.wPath <;>
    cases ho3 : o.wSecured <;> cases ho4 : o.wFinal <;>
    cases hbk : before.kind <;>
    simp_all [secureOpen, planOpen, createsFile, sameObject] <;>
    split at h <;> simp_all

/-- 对已有 entry 的 acquire 蕴含 open 对账通过 identity（owner/kind/dev/ino 相同）。 -/
theorem acquired_on_existing_preserves_identity (mode : FMode) (before : Entry)
    (o : OpenObs) (i : Nat)
    (hb : before.kind = .file)
    (h : secureOpen mode before o = .acquired i) :
    before.ino = i := by
  cases mode <;> cases ho1 : o.wOpened <;> cases ho2 : o.wPath <;>
    cases ho3 : o.wSecured <;> cases ho4 : o.wFinal <;>
    simp_all [secureOpen, planOpen, createsFile, sameObject] <;>
    split at h <;> simp_all

/-! ## 3. `OpenExclusiveLease`（OwnerOnlyPath.cs 1632-1677）——flock + held/path 对账 + 重试上限

每次尝试：`OpenFile(OpenOrCreate, ReadWrite, Share.None)` 拿到 `held`（带 LOCK_EX 的 handle），
inspect held 与 path，`current` 必须是 RegularFile ∧ SameObject(held) 才成功；
否则 dispose held 重试；attempt==2 时抛 `LocalPathLeaseException`（注释 1643-1644）。 -/

/-- 单次租约尝试的观测。 -/
structure LeaseTry where
  openOk : Bool          -- OpenFile 成功（含 share=None 的 flock）
  heldIno : Nat
  currentKind : EKind    -- Inspect(path) 的 kind
  currentIno : Nat       -- Inspect(path) 的 ino
  deriving DecidableEq, Repr

inductive LeaseStep where
  | acquired (ino : Nat) | retry | leaseErr
  deriving DecidableEq, Repr

/-- 单次尝试（1655-1662 的 POSIX 顺序 + 1670-1672 的 held/current 对账）。
    `openOk` 已是 OpenFile 内部 secureCreationRace 单次重试（1663-1666）之后的结局，
    因此租约循环只需建模 held/current 对账与 attempt 上限。 -/
def leaseTry (t : LeaseTry) : LeaseStep :=
  if !t.openOk then .leaseErr                      -- open/对账失败上抛
  else if t.currentKind == .file && t.currentIno == t.heldIno then .acquired t.heldIno
  else .retry                                      -- held 是孤儿 inode：dispose 重试

/-- `OpenExclusiveLease` 全程：至多 3 次尝试（attempt<2 可 retry，==2 抛异常）。 -/
def leaseLoop : List LeaseTry → LeaseStep
  | [] => .leaseErr
  | t :: ts =>
    match leaseTry t with
    | .acquired i => .acquired i
    | .leaseErr => .leaseErr
    | .retry =>
      match ts with
      | [] => .leaseErr          -- attempt==2：LocalPathLeaseException（1674-1675）
      | _ => leaseLoop ts

/-- 正常路径：第一次尝试 held==current ⇒ 立即获得。 -/
theorem lease_acquires_when_stable :
    leaseLoop [⟨true, 7, .file, 7⟩] = .acquired 7 := by decide

/-- 反例 pin 值：held=7 但 path 已换成 ino=8 ⇒ 不返回锁，进入 retry。 -/
theorem lease_retires_orphan_handle :
    leaseTry ⟨true, 7, .file, 8⟩ = .retry := by decide

/-- held/current 对账拒绝 non-file（目录占位 ⇒ retry）。 -/
theorem lease_rejects_directory_at_path :
    leaseTry ⟨true, 7, .dir, 7⟩ = .retry := by decide

/-- 重试上限：连续 3 次孤儿 handle ⇒ `leaseErr`（LocalPathLeaseException）。 -/
theorem lease_gives_up_after_three :
    leaseLoop [⟨true, 7, .file, 8⟩, ⟨true, 9, .file, 10⟩, ⟨true, 11, .file, 12⟩]
      = .leaseErr := by decide

/-- 第 3 次（attempt==2）成功仍返回 acquire：cap 只在 retry 时触发。 -/
theorem third_attempt_can_succeed :
    leaseLoop [⟨true, 7, .file, 8⟩, ⟨true, 9, .file, 10⟩, ⟨true, 11, .file, 11⟩]
      = .acquired 11 := by decide

theorem leaseTry_acquired_iff (t : LeaseTry) (i : Nat) :
    leaseTry t = .acquired i ↔
      (t.openOk = true ∧ t.currentKind = .file ∧ t.currentIno = t.heldIno ∧ t.heldIno = i) := by
  unfold leaseTry
  cases hok : t.openOk with
  | false => simp
  | true =>
    simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, true_and]
    by_cases hc : (t.currentKind == EKind.file && t.currentIno == t.heldIno) = true
    · simp only [hc, ↓reduceIte]
      simp only [Bool.and_eq_true, beq_iff_eq] at hc
      simp [hc.1, hc.2]
    · simp only [hc, Bool.false_eq_true, ↓reduceIte]
      simp only [Bool.and_eq_true, beq_iff_eq, not_and] at hc
      constructor
      · intro h; cases h
      · rintro ⟨hk, hino, _⟩
        exact False.elim (hc hk hino)

/-- **租约获取可靠性（soundness）**：`leaseLoop` 返回 `.acquired i` 蕴含存在某次尝试同时通过
    `openOk = true`、`currentKind = .file` 与 `currentIno = heldIno = i` 对账。 -/
theorem leaseLoop_acquired_sound (ts : List LeaseTry) (i : Nat)
    (h : leaseLoop ts = .acquired i) :
    ∃ t ∈ ts, t.openOk = true ∧ t.currentKind = .file ∧ t.currentIno = t.heldIno ∧ t.heldIno = i := by
  induction ts with
  | nil => simp [leaseLoop] at h
  | cons t rest ih =>
    simp only [leaseLoop] at h
    cases ht : leaseTry t with
    | acquired j =>
      rw [ht] at h
      injection h with hj
      subst hj
      exact ⟨t, List.mem_cons_self, (leaseTry_acquired_iff t j).mp ht⟩
    | leaseErr =>
      rw [ht] at h
      cases h
    | retry =>
      rw [ht] at h
      cases rest with
      | nil => cases h
      | cons t2 rest' =>
        obtain ⟨w, hw, hprop⟩ := ih h
        exact ⟨w, List.mem_cons_of_mem t hw, hprop⟩

/-- 带显式 `attempt` 计数的 `OpenExclusiveLease` 循环（C# 行 1754-1791）：
    每次 `retry` 时若 `n + 1 ≥ 3`（即 `attempt == 2` 已耗尽全部 3 次尝试）则立即返回 `.leaseErr`，
    不再由输入列表长度决定重试次数。 -/
def leaseLoopN : Nat → List LeaseTry → LeaseStep
  | _, [] => .leaseErr
  | n, t :: ts =>
    match leaseTry t with
    | .acquired i => .acquired i
    | .leaseErr => .leaseErr
    | .retry => if n + 1 ≥ 3 then .leaseErr else leaseLoopN (n + 1) ts

/-- **重试上限一般定理**：对任意长度 `≥ 3` 的观测流，只要前 3 次尝试均落入 `.retry`（孤儿 inode），
    `leaseLoopN 0 ts` 必定以 `.leaseErr` 终止（不会在后续第 4 次尝试中意外 acquire）。 -/
theorem leaseLoopN_cap (ts : List LeaseTry)
    (h : ∀ t ∈ ts.take 3, leaseTry t = .retry) (hlen : 3 ≤ ts.length) :
    leaseLoopN 0 ts = .leaseErr := by
  rcases ts with _ | ⟨t0, _ | ⟨t1, _ | ⟨t2, rest⟩⟩⟩
  · simp at hlen
  · simp at hlen
  · simp at hlen
  · have ht0 : leaseTry t0 = .retry := h t0 (by simp)
    have ht1 : leaseTry t1 = .retry := h t1 (by simp)
    have ht2 : leaseTry t2 = .retry := h t2 (by simp)
    simp [leaseLoopN, ht0, ht1, ht2]

/-! ### 3b. 独占租约互斥状态机与路径替换（`swap`）残余分析（#985） -/

/-- 租约互斥状态：`pathIno` 为路径当前指向的 inode，`holders` 为当前存活的 `(owner, ino)` 独占流。 -/
structure LState where
  pathIno : Nat
  holders : List (Nat × Nat)       -- (owner, ino)
  deriving DecidableEq, Repr

/-- 租约事件：`acquire` 在当前 `pathIno` 未被占用时登记 `(o, pathIno)`；
    `release` 释放指定 `owner` 持有的锁；`swap` 模拟外部将路径指向新 inode。 -/
inductive LEvent where
  | acquire (o : Nat) | release (o : Nat) | swap (newIno : Nat)
  deriving DecidableEq, Repr

def lstep (s : LState) : LEvent → LState
  | .acquire o => if s.holders.any (·.2 == s.pathIno) then s
                  else { s with holders := (o, s.pathIno) :: s.holders }
  | .release o => { s with holders := s.holders.filter (·.1 != o) }
  | .swap n => { s with pathIno := n }

/-- 互斥核心不变量：所有在途持有者锁定的 inode 互不相同（POSIX `flock(LOCK_EX)` 按 inode 排他）。 -/
def ExclInv (s : LState) : Prop := (s.holders.map (·.2)).Nodup

private theorem mem_map_of_mem_map_filter {α β : Type} (xs : List α) (p : α → Bool) (f : α → β)
    {y : β} (hy : y ∈ (xs.filter p).map f) : y ∈ xs.map f := by
  rw [List.mem_map] at hy ⊢
  obtain ⟨x, hx, rfl⟩ := hy
  exact ⟨x, (List.mem_filter.mp hx).1, rfl⟩

private theorem nodup_map_filter {α β : Type} (xs : List α) (p : α → Bool) (f : α → β)
    (h : (xs.map f).Nodup) : ((xs.filter p).map f).Nodup := by
  induction xs with
  | nil => simp
  | cons x rest ih =>
    simp only [List.map_cons, List.nodup_cons] at h
    simp only [List.filter_cons]
    split
    · simp only [List.map_cons, List.nodup_cons]
      refine ⟨?_, ih h.2⟩
      intro hmem
      exact h.1 (mem_map_of_mem_map_filter rest p f hmem)
    · exact ih h.2

/-- 任意 `LEvent`（`acquire`/`release`/`swap`）均保持 `ExclInv`。 -/
theorem excl_inv_preserved (s : LState) (e : LEvent) (h : ExclInv s) :
    ExclInv (lstep s e) := by
  cases e with
  | acquire o =>
    simp only [lstep]
    by_cases hany : (s.holders.any (·.2 == s.pathIno)) = true
    · simp only [hany, ↓reduceIte]
      exact h
    · simp only [hany, Bool.false_eq_true, ↓reduceIte]
      unfold ExclInv at h ⊢
      simp only [List.map_cons, List.nodup_cons]
      refine ⟨?_, h⟩
      intro hmem
      rw [List.mem_map] at hmem
      obtain ⟨p, hp, hp2⟩ := hmem
      apply hany
      rw [List.any_eq_true]
      exact ⟨p, hp, beq_iff_eq.mpr hp2⟩
  | release o =>
    exact nodup_map_filter s.holders (·.1 != o) (·.2) h
  | swap n =>
    exact h

private theorem filter_snd_eq_nil_of_not_mem (xs : List (Nat × Nat)) (target : Nat)
    (hnot : target ∉ xs.map (·.2)) :
    xs.filter (·.2 == target) = [] := by
  induction xs with
  | nil => rfl
  | cons p rest ih =>
    simp only [List.map_cons, List.mem_cons, not_or] at hnot
    have hne : (p.2 == target) = false := beq_eq_false_iff_ne.mpr (Ne.symm hnot.1)
    simp [hne, ih hnot.2]

private theorem filter_snd_eq_length_le_one (xs : List (Nat × Nat)) (target : Nat)
    (h : (xs.map (·.2)).Nodup) :
    (xs.filter (·.2 == target)).length ≤ 1 := by
  induction xs with
  | nil => simp
  | cons p rest ih =>
    simp only [List.map_cons, List.nodup_cons] at h
    simp only [List.filter_cons]
    by_cases hpeq : (p.2 == target) = true
    · simp only [hpeq, ↓reduceIte]
      have hp2 : p.2 = target := beq_iff_eq.mp hpeq
      rw [hp2] at h
      rw [filter_snd_eq_nil_of_not_mem rest target h.1]
      simp
    · simp only [hpeq, Bool.false_eq_true, ↓reduceIte]
      exact ih h.2

/-- **路径当前 inode 的租约唯一性**：在 `ExclInv` 下，绑定到当前 `pathIno` 的活跃持有者至多 1 个。 -/
theorem at_most_one_lease_on_path (s : LState) (h : ExclInv s) :
    (s.holders.filter (·.2 == s.pathIno)).length ≤ 1 :=
  filter_snd_eq_length_le_one s.holders s.pathIno h

/-- **显式反例（`swap` 残余说明）**：
    POSIX `flock` 锁的是 inode 而非目录项。若允许外部在 owner 1 持有 `ino = 7` 期间将路径替换为
    `newIno = 8`（`.swap 8`），旧持有者 `(1, 7)` 退化为孤儿（`ino ≠ pathIno`），此时 owner 2
    对 `pathIno = 8` 的 `.acquire 2` 仍会成功——`holders` 中同时存在两个持有者 `[(2, 8), (1, 7)]`
    （尽管指向当前 `pathIno = 8` 的持有者仍至多 1 个）。
    因此完整的路径级独占必须依赖：
    1) `OpenExclusiveLease` 打开后复核 `current.SameObject(held)`（`leaseLoop_acquired_sound`）过滤创建期竞态；
    2) `OwnerOnly` 受控目录链（见 `OwnerOnly.lean`）排除非信任方对活跃 `session.lock` 路径的外部替换。 -/
theorem swap_residual_allows_orphan_and_new_holder :
    let s0 : LState := { pathIno := 7, holders := [] }
    let s1 := lstep s0 (.acquire 1)
    let s2 := lstep s1 (.swap 8)
    let s3 := lstep s2 (.acquire 2)
    ExclInv s3 ∧
    s3.holders = [(2, 8), (1, 7)] ∧
    s3.holders.length = 2 ∧
    (s3.holders.filter (·.2 == s3.pathIno)).length = 1 := by
  refine ⟨by simp [ExclInv, lstep], by decide⟩

/-! ## 4. `PathBoundFileStream` 释放序（PathBoundFileStream.cs 45-87 + UnixPathSecurity.ReleaseExclusiveLock 585-600）

释放必经 `ReleaseHeldHandle`：① base.Flush/DangerousAddRef 已交还 → ② `_releaseBeforeClose`
（独占打开时 = `flock(LOCK_UN)`）→ ③ `DangerousRelease` → ④ 基类 Dispose/close。
三条出口（Dispose(bool)、DisposeAsync 走 stream-disposed 分支、finalizer）不变量相同：
**LOCK_UN 发生在 close 之前**（flock 属于 open file description，fork+exec 窗口期子进程
会短暂持有副本；显式 UN 让锁寿命不取决于 descriptor 引用计数）。 -/

inductive ReleaseEvent where
  | flush | releaseAddRef | lockUn | releaseRef | close
  deriving DecidableEq, Repr

/-- 任一释放路径产生的事件序。 -/
def releaseOrder : List ReleaseEvent :=
  [.flush, .releaseAddRef, .lockUn, .releaseRef, .close]

/-- 在事件序中 `a` 严格先于 `b` 出现。 -/
def before (a b : ReleaseEvent) (xs : List ReleaseEvent) : Bool :=
  match xs with
  | [] => false
  | x :: rest => (x == a && rest.contains b) || before a b rest

/-- 核心不变量 pin 值：LOCK_UN 严格先于 close。 -/
theorem unlock_precedes_close :
    before .lockUn .close releaseOrder = true := by decide
theorem addref_released_before_unlock :
    before .releaseAddRef .lockUn releaseOrder = true := by decide
theorem flush_before_unlock :
    before .flush .lockUn releaseOrder = true := by decide

/-! ## 5. `ExclusiveLeaseWait`（ExclusiveLeaseWait.cs 17-77）

async `AcquireAsync`（24-50）：每轮 cancel-check → `beforeAttempt` → try acquire →
catch `LocalPathLeaseException`：**先置 `contended` 并首次调用 `onContended`**（42-47，
先于预算检查）→ `clock.Elapsed >= budget` 则原样重抛 → `Task.Delay(25ms)`。
sync `Acquire`（60-77）：catch 的 `when (clock.Elapsed < budget)` 过滤器决定重抛；
无 hooks；用 `WaitHandle.WaitOne` 等 25ms 且响应取消。
pin 住的语义：① 首次 attempt 必然执行（budget=0 也不跳过）；② `onContended`
在预算判定之前且全程至多一次；③ 非 lease 异常不经等待直接上抛。 -/

/-- 等待循环的状态：elapsed（ms 累计）、已尝试次数、onContended 是否已报告。 -/
structure WaitSt where
  elapsed : Nat
  attempts : Nat
  reported : Bool
  deriving DecidableEq, Repr

/-- 一轮的结果：acquire 返回 `ok`/`contended`/`err`。 -/
inductive PollOutcome where
  | ok | contended | err
  deriving DecidableEq, Repr

/-- 一轮（38-49）：attempt 已执行；contended 时**先消费 onContended 通知**，
    再按 `elapsed >= budget` 判定重抛或进 25ms 轮询。
    （`onContended` 是否已发在返回值里不可见：用 `reported` 字段记录。） -/
def waitStep (st : WaitSt) (budget : Nat) (outcome : PollOutcome) :
    Sum WaitSt PollOutcome :=
  let st := { st with attempts := st.attempts + 1 }
  match outcome with
  | .ok => .inr .ok
  | .err => .inr .err
  | .contended =>
    let st := { st with reported := true }          -- 44-47：先通知（至多一次）
    if st.elapsed >= budget then .inr .err          -- 48-49：耗尽预算重抛
    else .inl { st with elapsed := st.elapsed + 25 }

/-- 不变量 pin 值：第一次竞争必定先执行了 attempt 且不报错（budget>0 时 elapsed=0<budget）。 -/
theorem first_contention_continues (budget : Nat) (hb : 0 < budget) :
    waitStep ⟨0, 0, false⟩ budget .contended
      = .inl { elapsed := 25, attempts := 1, reported := true } := by
  cases budget with
  | zero => omega
  | succ b => simp [waitStep]

/-- 预算耗尽：elapsed>=budget 的 contended 直接 err（重抛），不再 sleep。 -/
theorem budget_exhaustion_rethrows :
    waitStep ⟨100, 5, true⟩ 100 .contended = .inr .err := by decide

/-- budget=0 时首次竞争立即重抛：attempt 已执行且 onContended 已在重抛前消费。 -/
theorem zero_budget_rethrows_after_first_attempt :
    waitStep ⟨0, 0, false⟩ 0 .contended = .inr .err := by decide

/-- err（非竞争异常）不视为竞争：直接上抛，不消耗预算不 sleep。 -/
theorem non_contention_propagates :
    waitStep ⟨0, 0, false⟩ 1000 .err = .inr .err := by decide

/-! ## 6. Windows 路径型入口的 extended-length 前缀（长路径修复）

`WindowsPathSecurity.ExtendedPath` 是路径型 Win32 入口（`CreateFileW` / `MoveFileExW`）的
唯一适配点：.NET 的 FileStream / DirectoryInfo 会自己补长路径前缀，裸 P/Invoke 不会。

**前提（外部事实，不是模型结论）**：本节的 260 上限只在
「testhost 清单 `longPathAware=true` 且机器 registry `LongPathsEnabled=0`」这一配置下成立，
它是 Windows 验收机的实测配置（`HKLM\SYSTEM\CurrentControlSet\Control\FileSystem`）。
产品不依赖该开关：路径边界自己补 `\\?\`，因此在上限模型里 extended 形态的上限是 32767。

**抽象前提（刻意不建模的东西）**：`WinPathKind` 的分类条件（长度门、绝对性、`.`/`..`、
段尾空格/点、`/` 混用）是把 C# 的字符串判定**抽象成前提**，不是被证明的分类器；
字符串拼接、大小写、8.3 名与 reparse point 语义都不在模型内。
`deviceNamespace`（`\\.\`）只建模「原样传递」，其**长度语义 out-of-scope**——本模块不声称
设备命名空间下长路径的可接受性（C# 侧对其不做任何长度处理）。
-/

/-- `ExtendedPath` 的输入分类，顺序与 C# 判定一致（先短路径/设备命名空间，再绝对性，
    再非规范段）。分类本身是抽象前提（见节首）。 -/
inductive WinPathKind where
  | relative        -- 非 Windows 绝对路径：Win32 按当前目录解析，加前缀会变非法
  | deviceNamespace -- `\\.\`：不引入也不篡改（长度语义 out-of-scope）
  | extended        -- `\\?\`：调用方已经扩展
  | nonCanonical    -- 含 `/`、`.`/`..` 段、段尾空格或点：`\\?\` 会禁用这些归一化
  | shortDrive | shortUnc
  | longDrive | longUnc
  deriving DecidableEq, Repr

/-- 交给 Win32 的路径形态。`alreadyExtended` 与 `verbatim` 必须分开：两者都不加前缀，
    但前者已经是设备路径（不受 260 限制），后者不是（受 260 限制）。 -/
inductive WinPathForm where
  | verbatim | alreadyExtended | extendedDrive | extendedUnc
  deriving DecidableEq, Repr

/-- `WindowsPathSecurity.ExtendedPath` 的形态映射：只有长绝对路径被改写，已扩展的保持
    原形态（`alreadyExtended`，不是 `verbatim`）。 -/
def widen : WinPathKind → WinPathForm
  | .longDrive => .extendedDrive
  | .longUnc => .extendedUnc
  | .extended => .alreadyExtended
  | _ => .verbatim

/-- 前缀文本：`alreadyExtended` 保留调用方自带的前缀（本条不新增、不改写），
    `verbatim` 无前缀。 -/
def prefixOf : WinPathForm → Option String
  | .verbatim => none
  | .alreadyExtended => none
  | .extendedDrive => some "\\\\?\\"
  | .extendedUnc => some "\\\\?\\UNC\\"

/-! ### 6.1 不改变既有归一化语义（回归定理） -/

/-- `.`/`..`/混用分隔符/段尾空格或点：不加前缀，语义保持不变。 -/
theorem non_canonical_paths_are_not_widened : widen .nonCanonical = .verbatim := by decide

/-- 相对路径不加前缀（加了会变成非法路径）。 -/
theorem relative_paths_are_not_widened : widen .relative = .verbatim := by decide

/-- 设备命名空间原样传递，不引入 `\\.\`（其长度语义 out-of-scope）。 -/
theorem device_namespace_is_preserved : widen .deviceNamespace = .verbatim := by decide

/-- 已 extended 的路径不重复改写：形态变成 `alreadyExtended`（不是 `verbatim`）。 -/
theorem already_extended_paths_are_not_rewritten : widen .extended = .alreadyExtended := by decide

/-- 短路径（< 260）一律原样，常见路径继续走 Win32 既有归一化。 -/
theorem short_paths_are_not_widened :
    widen .shortDrive = .verbatim ∧ widen .shortUnc = .verbatim := by decide

/-! ### 6.2 长路径可达性：红基线 → 回归定理

长度门模型（抽象前提）：不带 `\\?\` 的 CreateFileW 在 `LongPathsEnabled=0` 时接受 `< 260`
（否则 `ERROR_PATH_NOT_FOUND`）；带前缀的形态上限是 32767。
-/

/-- Windows legacy 路径上限（不含终止符）。 -/
def maxPath : Nat := 260

/-- extended-length 路径上限。 -/
def maxExtendedPath : Nat := 32767

/-- Win32 是否接受该形态与长度：**只有 `verbatim` 走 legacy 上限**；`alreadyExtended`
    与两种改写形态都按 extended 上限判，不会被当成 legacy 拒绝。 -/
def accepted : WinPathForm → Nat → Bool
  | .verbatim, len => len < maxPath
  | _, len => len < maxExtendedPath

/-- 红基线（RED）：修复前 296 字符的 staging 路径按 legacy 上限被拒。
    对应 Windows 上 `Inspect` → `CreateFileW` 的 `ERROR_PATH_NOT_FOUND`。 -/
theorem long_path_rejected_without_prefix : accepted .verbatim 296 = false := by decide

/-- 回归（GREEN）：修复后同样的长盘符路径被接受。 -/
theorem long_drive_path_accepted_after_widening : accepted (widen .longDrive) 296 = true := by decide

/-- 回归（GREEN）：UNC 长路径同样被接受。 -/
theorem long_unc_path_accepted_after_widening : accepted (widen .longUnc) 296 = true := by decide

/-- 回归（GREEN）：调用方已经 `\\?\` 的长路径保持可用——`alreadyExtended` 不被判 legacy
    拒绝（这是 `verbatim`/`alreadyExtended` 必须分开的直接后果）。 -/
theorem already_extended_long_path_stays_accepted :
    accepted (widen .extended) 296 = true
      ∧ accepted .alreadyExtended 296 = true
      ∧ prefixOf (widen .extended) = none := by
  decide

/-- 边界精确：259 接受、260 拒绝（`<` 而非 `<=`，与 .NET `EnsureExtendedPrefixOverMaxPath` 同阈值）。 -/
theorem legacy_limit_is_exclusive :
    accepted .verbatim 259 = true ∧ accepted .verbatim 260 = false := by decide

/-- `MoveFileNoReplace` 对源与目标使用同一映射：staging 与 target 在同一目录，
    两侧都可能超过 260。 -/
def moveForms (src dst : WinPathKind) : WinPathForm × WinPathForm := (widen src, widen dst)

/-- 回归（GREEN）：盘符长路径源 + UNC 长路径目标，move 两侧都被接受（两个前缀分支都覆盖）。 -/
theorem move_widens_both_sides :
    accepted (moveForms .longDrive .longUnc).1 296 = true
      ∧ accepted (moveForms .longDrive .longUnc).2 296 = true := by
  decide

end LongeFormal.LocalStorage.SecureOpen
