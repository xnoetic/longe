/-
# LongeFormal.LocalStorage.OwnerOnly —— owner-only 判定与目录链权威的忠实模型

## 对应 C# 源
- `src/Longe.LocalStorage/OwnerOnlyPath.cs`
  - `LocalEntry`/`LocalEntryKind`（2093-2119）：`SameObject` = Kind ∧ Identity(dev:inode) ∧ Owner；
    `SamePermissions` = UnixMode ∧ WindowsSecurity 等价（本模型只保留 UnixMode）。
  - `PathSecurity.Require`（2128-2155）：Missing→Missing、ReparsePoint→ReparsePoint、
    kind 不符→UnexpectedType、owner 非当前主体→WrongOwner（`requireCurrentOwner`）。
  - `PathSecurity.RequireKind`（2157-2179）：Missing/ReparsePoint/UnexpectedType 三分支顺序。
  - `PathSecurity.IsPrivate`（2192-2200）：目录 ==0700、文件 ==0600，其余 kind 一律 false。
  - `PathSecurity.IsPrivateReadOnly`（2181-2184）：POSIX `UnixMode == UserRead`(0400)。
  - `PathSecurity.RequireOwnerControlledDirectoryChain`（2451-2534）：逐祖先
    inspect；Missing 上溯；ReparsePoint 仅信任 owner=="0" 的 POSIX symlink
    （Windows 一律拒绝），递归校验解析目标并用 identity 集查环；非目录拒绝；
    目录走 `UnixPathSecurity.RequireStableDirectoryAuthority`。
- `src/Longe.LocalStorage/UnixPathSecurity.cs`
  - `RequireStableDirectoryAuthority`（58-77）：owner ∈ {euid, "0"}；
    `(mode & (GroupWrite|OtherWrite)) ≠ 0 ∧ ¬Sticky` ⇒ Permissions。
  - `CreateDirectory`+`NormalizeCreatedDirectoryMode`（208-229, 628-741）配合
    `PathSecurity.NormalizeCreatedDirectory`（OwnerOnlyPath.cs 2341-2401）：
    POSIX 创建目录 mode ⊆ 0700（umask 掩码结果）才归一；带 0700 之外位（更宽或特殊位）
    的 entry 原样返回，交给调用方 `IsPrivate` fail closed。
  - `Inspect`（79-142）：statx/lstat 的 `mode & 0xF000` 判 kind，`mode & 0x0FFF` 为权限位；
    ENOENT(2)/ENOTDIR(20) → Missing，其余错误向上抛（**不**伪装 missing）。
- 测试夹具回归锚点（#963 第 6 条）：
  - `tests/TestSupport/OwnerOnlyTempDirectory.cs`（`OwnerOnlyTempDirectory.Create`、`OwnerOnlyTestDirectory.Ensure`）：
    统一经 `OwnerOnlyPath.EnsureDirectory` 自顶向下以 `0700` 创建缺失祖先与目标目录并核对目录链。
  - `tests/Longe.MediaGen.Tools.Tests/MediaGenToolsPipelineTests.cs`（`_root`）
  - `tests/Longe.CinePresets.Tests/Support.cs`（`Support.TempDirectory`）与 `UserPresetTests.cs`
  - `tests/Longe.Skill.Tests/LocalSkillBoundaryTests.cs`、`SkillContentTests.cs`、`SkillRegistryTests.cs`、`SkillAgentTests.cs`
  - `tests/Longe.Eval.Tests/EvalRunnerTests.cs`
  - `tests/Longe.PluginPackages.Tests/`（`AgentPresetDefaultProtectionTests.cs`、`CapabilityScannerTests.cs`、`EndToEndTests.cs`、`ManifestAdmissionTests.cs`、`ManifestIntegrityTests.cs`、`NuGetPackageSourceTests.cs`、`PluginCliTests.cs`、`PluginInstallerTests.cs`、`PluginManagerAcceptanceTests.cs`、`PluginPackageFixtures.cs`、`PluginPublicationIntegrationTests.cs`、`PluginScaffoldTests.cs`、`PluginSdkTests.cs`、`PluginThemeTests.cs`、`ProfileWriterLockTests.cs`、`RealPluginPackageFixtures.cs`）
  - `tests/Longe.PluginExtensions.Tests/`（`ChengshengGrantStoreTests.cs`、`ChengshengDispatchTests.cs`、`ChengshengRecipeTests.cs`、`ChengshengProjectionCacheTests.cs`、`ChengshengToolsTests.cs`、`DurableTasksTests.cs`、`DurableTasksProcessTests.cs`、`HostedAuditTests.cs`、`HostedDispatchTests.cs`、`HostedEgressTests.cs`、`HostedMeteringTests.cs`、`HostedGatewayTests.cs`、`HostedControlProcessTests.cs`、`RoomsTests.cs`、`RosterTests.cs`、`RosterIntegrationTests.cs`）：
    夹具临时根目录与受检子目录统一改用上述共享 helper，避免默认 `Directory.CreateDirectory`
    在调用方 `umask 0002` 下产生 `0775`（组可写、无 sticky）而被
    `RequireOwnerControlledDirectoryChain` / `RequireStableDirectoryAuthority` 拒绝。
- 产品层私有目录回归锚点（#997）：
  - `src/Longe.PluginPackages/PluginSdk.cs`、`CapabilityScanner.cs`、`NuGetPackageSource.cs`、`PluginScaffold.cs`
  - `src/Longe.PluginMarket.Local/Project/PluginProjectService.cs`、`PluginArchiveExtractor.cs`
  - `src/Longe.PluginMarket.Tools/PluginProjectLifecycleService.cs`（`AllocateBuildDirectory`）
  - `src/Longe.Evolution.Local/EvolutionController.cs`、`src/Longe.Cli.Commands/WebHostRunner.cs`
  - `extensions/longe-plugin-durable-tasks/DurableTasksPlugin.cs`：
    产品代码在已为 `0700` 的 `LONGE_HOME` 或项目根下创建嵌套子目录（如 `plugins/<id>/src`、`build-<n>`、`.longe/durable-tasks`、`cli-web`）时统一经 `OwnerOnlyPath.EnsureDirectory` 创建。

## 建模假设
- 安全主体 = effective UID：`Uid`（`0` = root）。`Owner` 直接建模为 `Nat` uid；
  C# 里是字符串化 uid 再 `Ordinal` 比较，等价于数值相等。
- entry identity 抽象为 `(dev, ino)` 对；`SameObject` = kind ∧ (dev,ino) ∧ owner。
- umask 语义：`mkdir(path, 0700)` / `open(O_CREAT|O_EXCL, 0600)` 的结果 mode =
  请求 mode 与 `~umask` 的按位与（只会丢位）。
- 路径链建模为祖先 `Entry` 列表 + 可选 link 目标链（`resolve` 抽象为给出另一条链）。
- `/proc` magic-link 归一（NormalizeLinuxDirectoryHandle 的 fchmodat2/proc fallback）
  抽象为「exact-handle fchmod 到 0700」一步。

## 抽象掉的东西
- Windows DACL/SID 语义（`WindowsPathSecurity`）只保留「可验证/不可验证」布尔面。
- readlink 长度增长循环、Marshal 缓冲区、异常层次（一律归为 `Fail` 单子）。
- `OwnerOnlyPathTestHooks`：它们正是交错点，用「世界快照序列」建模而不是回调。
-/

namespace LongeFormal.LocalStorage.OwnerOnly

/-! ## 1. entry 与 SameObject/SamePermissions -/

/-- `LocalEntryKind`。 -/
inductive EKind where
  | missing | file | dir | link | other
  deriving DecidableEq, Repr

/-- `LocalEntry` 的可判定核心：identity = (dev, ino)。 -/
structure Entry where
  kind : EKind
  dev : Nat
  ino : Nat
  owner : Nat
  mode : Nat -- st_mode & 0x0FFF（权限位+setuid/setgid/sticky）
  deriving DecidableEq, Repr

/-- `LocalEntry.Missing`。 -/
def missingEntry : Entry := ⟨.missing, 0, 0, 0, 0⟩

/-- `LocalEntry.SameObject`（2111-2114）。 -/
def sameObject (a b : Entry) : Bool :=
  a.kind == b.kind && a.dev == b.dev && a.ino == b.ino && a.owner == b.owner

/-- `LocalEntry.SamePermissions` 的 POSIX 面（2116-2118，Windows 面抽象为相等）。 -/
def samePermissions (a b : Entry) : Bool := a.mode == b.mode

theorem sameObject_refl (e : Entry) : sameObject e e := by
  simp [sameObject]

theorem sameObject_symm {a b : Entry} (h : sameObject a b) : sameObject b a := by
  simp only [sameObject, Bool.and_eq_true, beq_iff_eq] at h ⊢
  obtain ⟨⟨⟨h1, h2⟩, h3⟩, h4⟩ := h
  exact ⟨⟨⟨h1.symm, h2.symm⟩, h3.symm⟩, h4.symm⟩

/-- inode 复用别名：同 (dev,ino) 同 owner 同 kind 的**另一个** entry 被判相同——
    SameObject 是 dev:inode 键，不含 btime/ctime。这是建模假设，不是缺陷断言。 -/
theorem sameObject_inode_reuse_alias :
    sameObject ⟨.file, 7, 42, 1000, 0o600⟩ ⟨.file, 7, 42, 1000, 0o600⟩ = true := by
  decide

/-! ## 2. owner-only 判定（Require / RequireStableDirectoryAuthority / IsPrivate） -/

/-- `LocalPathSecurityFailure` 与本模型相关的分支。 -/
inductive Fail where
  | missing | reparse | badType | wrongOwner | perms | identity | io
  deriving DecidableEq, Repr

abbrev Res := Except Fail Unit

def ok : Res := .ok ()
def fail (f : Fail) : Res := .error f

/-- `Except` 没有 DecidableEq；判定比较用 `Sum` 投影（同 Session.TornTail）。 -/
def res : Res → Sum Fail Unit
  | .ok () => .inr ()
  | .error f => .inl f

/-- `PathSecurity.RequireKind`（2157-2179）。 -/
def requireKind (e : Entry) (expected : EKind) : Res :=
  if e.kind == .missing then fail .missing
  else if e.kind == .link then fail .reparse
  else if e.kind != expected then fail .badType
  else ok

/-- `PathSecurity.Require`（2128-2155）的 POSIX 面：
    owner 必须是 euid 或 "0"（trusted authority）。 -/
def require (e : Entry) (expected : EKind) (euid : Nat)
    (requireCurrentOwner : Bool := true) : Res :=
  match requireKind e expected with
  | .error f => .error f
  | .ok () =>
    if !requireCurrentOwner then ok
    else if e.owner == euid || e.owner == 0 then ok
    else fail .wrongOwner

/-- `UnixPathSecurity.RequireStableDirectoryAuthority`（58-77）。 -/
def stableDirAuthority (e : Entry) (euid : Nat) : Res :=
  if e.owner != euid && e.owner != 0 then fail .wrongOwner
  else
    let sharedWrite := 0o022
    let sticky := 0o1000
    if (e.mode &&& sharedWrite) != 0 && (e.mode &&& sticky) == 0
      then fail .perms
    else ok

/-- `PathSecurity.IsPrivate`（2192-2200）POSIX 面：dir==0700，file==0600，其余 false。 -/
def isPrivate (e : Entry) : Bool :=
  match e.kind with
  | .dir => e.mode == 0o700
  | .file => e.mode == 0o600
  | _ => false

/-- `PathSecurity.IsPrivateReadOnly`（2181-2184）POSIX 面：`mode == 0400`。 -/
def isPrivateReadOnly (e : Entry) : Bool :=
  e.kind == .file && e.mode == 0o400

-- pinned 行为：owner 判定
theorem foreign_owner_fails :
    res (require ⟨.dir, 1, 1, 2000, 0o700⟩ .dir 1000) = .inl .wrongOwner := by decide
theorem euid_owner_ok :
    res (require ⟨.dir, 1, 1, 1000, 0o700⟩ .dir 1000) = .inr () := by decide
theorem root_owner_ok :
    res (require ⟨.file, 1, 2, 0, 0o600⟩ .file 1000) = .inr () := by decide
theorem require_missing_first :
    res (require missingEntry .file 1000) = .inl .missing := by decide
theorem require_link_is_reparse :
    res (require ⟨.link, 1, 9, 1000, 0o777⟩ .file 1000) = .inl .reparse := by decide
theorem require_kind_mismatch :
    res (require ⟨.dir, 1, 1, 1000, 0o700⟩ .file 1000) = .inl .badType := by decide
/-- wrong owner 在 kind 检查之后：link 的外国 owner 报 reparse 而非 wrongOwner。 -/
theorem link_wrong_owner_reports_reparse :
    res (require ⟨.link, 1, 9, 2000, 0o777⟩ .dir 1000) = .inl .reparse := by decide
/-- `requireCurrentOwner:false`（Windows LockDirectory / SyncDirectory 前置路径）跳过 owner 检查。 -/
theorem owner_skipped_when_not_required :
    res (require ⟨.dir, 1, 1, 2000, 0o700⟩ .dir 1000 (requireCurrentOwner := false)) = .inr () := by
  decide

-- pinned 行为：共享可写非 sticky 边界
theorem shared_writable_nonsticky_rejected :
    res (stableDirAuthority ⟨.dir, 1, 1, 1000, 0o777⟩ 1000) = .inl .perms := by decide
theorem group_write_rejected :
    res (stableDirAuthority ⟨.dir, 1, 1, 1000, 0o770⟩ 1000) = .inl .perms := by decide
theorem sticky_shared_writable_ok :  -- /tmp = 1777
    res (stableDirAuthority ⟨.dir, 1, 1, 0, 0o1777⟩ 1000) = .inr () := by decide
theorem private_dir_ok :
    res (stableDirAuthority ⟨.dir, 1, 1, 1000, 0o700⟩ 1000) = .inr () := by decide
theorem foreign_dir_rejected_before_mode :
    res (stableDirAuthority ⟨.dir, 1, 1, 2000, 0o1777⟩ 1000) = .inl .wrongOwner := by decide

-- pinned 行为：private 判定为**严格相等**
theorem dir_0755_not_private :
    isPrivate ⟨.dir, 1, 1, 1000, 0o755⟩ = false := by decide
theorem file_0644_not_private :
    isPrivate ⟨.file, 1, 1, 1000, 0o644⟩ = false := by decide
theorem file_0600_private :
    isPrivate ⟨.file, 1, 1, 1000, 0o600⟩ = true := by decide
theorem file_0400_private_readonly :
    isPrivateReadOnly ⟨.file, 1, 1, 1000, 0o400⟩ = true := by decide
/-- setuid 位让 file 不再 private（严格相等，不是子集）。 -/
theorem setuid_file_not_private :
    isPrivate ⟨.file, 1, 1, 1000, 0o4600⟩ = false := by decide

/-! ## 3. 目录链权威（RequireOwnerControlledDirectoryChain） -/

/-- 一级祖先的判定结果：`cont` 继续上溯、`acceptLink` 信任 root link 并递归其目标。 -/
inductive Step where
  | cont | acceptLink | reject (f : Fail)
  deriving DecidableEq, Repr

/-- `RequireOwnerControlledDirectoryChain` 单步（2461-2524）：
    missing→上溯；link→仅信任 owner==0（POSIX），查环失败/非根 link 拒绝；
    非目录拒绝；目录→stableDirAuthority。 -/
def chainStep (e : Entry) (euid : Nat) (seenLinks : List (Nat × Nat))
    (isWindows : Bool := false) : Step :=
  match e.kind with
  | .missing => .cont
  | .link =>
    if isWindows || e.owner != 0 then .reject .reparse
    else if (seenLinks.contains (e.dev, e.ino)) then .reject .reparse
    else .acceptLink
  | .dir =>
    match stableDirAuthority e euid with
    | .ok () => .cont
    | .error f => .reject f
  | _ => .reject .badType

/-- 沿祖先链逐步判定。`links` 是「当前正在解析的信任 link」栈（防环）；
    `resolve` 抽象 link 目标：给出该 link 目标的祖先链（从目标自身向上）。
    fuel 化以可判定求值（link 目标链非结构递减）；fuel 取足量，每步/每次解析各耗 1。 -/
def chainAux (resolve : (Nat × Nat) → Option (List Entry)) (euid : Nat) :
    Nat → List Entry → List (Nat × Nat) → Res
  | 0, _, _ => .error .io
  | _ + 1, [], _ => ok
  | fuel + 1, e :: rest, links =>
    match chainStep e euid links with
    | .cont => chainAux resolve euid fuel rest links
    | .reject f => .error f
    | .acceptLink =>
      match resolve (e.dev, e.ino) with
      | none => .error .io          -- readlink 失败：I/O 不得伪装 missing
      | some targetChain =>
        match chainAux resolve euid fuel targetChain ((e.dev, e.ino) :: links) with
        | .error f => .error f
        | .ok () => chainAux resolve euid fuel rest links

/-- `RequireOwnerControlledDirectoryChain(path)`：full 自身 + 逐祖先。 -/
def chainOK (resolve : (Nat × Nat) → Option (List Entry)) (euid : Nat)
    (ancestors : List Entry) : Res :=
  chainAux resolve euid (ancestors.length + 32) ancestors []

-- 链行为 pin 值
def udir (ino : Nat) (owner : Nat := 1000) (mode : Nat := 0o700) : Entry :=
  ⟨.dir, 1, ino, owner, mode⟩

theorem chain_all_private :
    res (chainOK (fun _ => none) 1000 [udir 3, udir 2, udir 1 0 0o755]) = .inr () := by decide

theorem chain_shared_writable_ancestor_rejected :
    res (chainOK (fun _ => none) 1000 [udir 3, udir 2 1000 0o777, udir 1]) = .inl .perms := by
  decide

theorem chain_foreign_link_rejected :
    res (chainOK (fun _ => none) 1000
      [udir 3, ⟨.link, 1, 9, 1000, 0o777⟩, udir 1]) = .inl .reparse := by decide

/-- POSIX 信任 owner==0 的 symlink：递归校验目标链。 -/
theorem chain_root_link_trusted_and_followed :
    res (chainOK
      (fun p => if p = (1, 9) then some [udir 8, udir 7] else none) 1000
      [udir 3, ⟨.link, 1, 9, 0, 0o777⟩, udir 1]) = .inr () := by decide

/-- 信任 link 的目标链自身受检：目标链里有共享可写祖先同样拒绝。 -/
theorem chain_root_link_bad_target_rejected :
    res (chainOK
      (fun p => if p = (1, 9) then some [udir 8 1000 0o777] else none) 1000
      [udir 3, ⟨.link, 1, 9, 0, 0o777⟩, udir 1]) = .inl .perms := by decide

/-- link 环（identity 复现于 links 栈）被拒绝。 -/
theorem chain_link_cycle_rejected :
    res (chainOK
      (fun p => if p = (1, 9) then some [⟨.link, 1, 9, 0, 0o777⟩] else none) 1000
      [⟨.link, 1, 9, 0, 0o777⟩, udir 1]) = .inl .reparse := by decide

theorem chain_windows_rejects_any_link :
    chainStep ⟨.link, 1, 9, 0, 0o777⟩ 1000 [] (isWindows := true)
      = .reject .reparse := by decide

theorem chain_nondir_ancestor_rejected :
    res (chainOK (fun _ => none) 1000
      [udir 3, ⟨.file, 1, 9, 1000, 0o600⟩, udir 1]) = .inl .badType := by decide

/-- missing 祖先被跳过（创建路径的中段缺位上溯）。 -/
theorem chain_missing_ancestor_skipped :
    res (chainOK (fun _ => none) 1000 [udir 3, missingEntry, udir 1]) = .inr () := by decide

/-! ## 4. 创建归一：umask 子集判别（NormalizeCreatedDirectory 2388-2401） -/

/-- POSIX 归一判别：`mode` 含 0700 之外的位 ⇒ 不是 umask 掩码结果，原样交回
    （其后 `IsPrivate` fail closed）；子集（umask 只会丢位）⇒ 归一到 0700。 -/
def normalizeDirMode (mode : Nat) : Nat :=
  if (mode &&& (0o7777 ^^^ 0o700)) != 0 then mode else 0o700

/-- umask 掩码：只会丢位。 -/
def umaskResult (requested umask : Nat) : Nat :=
  requested &&& (0o7777 ^^^ umask)

theorem umask_never_adds_bits (req um : Nat) :
    umaskResult req um &&& req = umaskResult req um := by
  show (req &&& (0o7777 ^^^ um)) &&& req = req &&& (0o7777 ^^^ um)
  rw [Nat.and_comm (req &&& (0o7777 ^^^ um)) req, ← Nat.and_assoc, Nat.and_self]

/-- 对任意 `umask`，显式请求 `0700` 创建的目录绝不会带上组/其他写位 `0o022`
    （复用 `umask_never_adds_bits`）。 -/
theorem umaskResult_0700_no_shared_write (um : Nat) :
    umaskResult 0o700 um &&& 0o022 = 0 := by
  rw [← umask_never_adds_bits 0o700 um, Nat.and_assoc]
  have h : (0o700 &&& 0o022 : Nat) = 0 := by decide
  rw [h, Nat.and_zero]

/-- 对任意 `umask`，当前主体以显式 `0700` 创建的目录（无论是否进一步归一）
    直接满足 `RequireStableDirectoryAuthority`（不含 `0o022` 共享写位）。 -/
theorem umaskResult_0700_stableDirAuthority_ok (dev ino euid um : Nat) :
    stableDirAuthority ⟨.dir, dev, ino, euid, umaskResult 0o700 um⟩ euid = ok := by
  unfold stableDirAuthority
  simp [umaskResult_0700_no_shared_write]

-- #963 第 6 条修复前反例：夹具以默认权限（POSIX 请求 0777）创建临时根目录，
-- 在调用方 umask 0002 下得到 0775（493），含组写位且无 sticky，被
-- RequireStableDirectoryAuthority 与 RequireOwnerControlledDirectoryChain 拒绝。
#eval umaskResult 0o777 0o002
#eval res (stableDirAuthority ⟨.dir, 1, 2, 1000, umaskResult 0o777 0o002⟩ 1000)
#eval res (chainOK (fun _ => none) 1000
  [udir 3 1000 0o700, udir 2 1000 (umaskResult 0o777 0o002), udir 1 0 0o1777])

/-- #963 第 6 条修复前反例定理：默认 `Directory.CreateDirectory`（请求 `0777`）
    在 `umask 0002` 下产生 `0775`，导致子目录的目录链校验报 `.perms`。 -/
theorem issue963_pre_fix_default_mkdir_under_umask_0002_rejected :
    umaskResult 0o777 0o002 = 0o775 ∧
    res (stableDirAuthority ⟨.dir, 1, 2, 1000, umaskResult 0o777 0o002⟩ 1000) = .inl .perms ∧
    res (chainOK (fun _ => none) 1000
      [udir 3 1000 0o700, udir 2 1000 (umaskResult 0o777 0o002), udir 1 0 0o1777]) = .inl .perms := by
  decide

/-- #963 第 6 条修复后回归实例：夹具显式请求 `0700` 在 `umask 0002` 下得到 `0700`，
    其下子目录链（含 `/tmp` 的 `01777` 根）通过 `chainOK`。 -/
theorem issue963_post_fix_explicit_0700_under_umask_0002_ok :
    umaskResult 0o700 0o002 = 0o700 ∧
    res (chainOK (fun _ => none) 1000
      [udir 3 1000 0o700, udir 2 1000 (umaskResult 0o700 0o002), udir 1 0 0o1777]) = .inr () := by
  decide

-- #997 修复前反例：即便外层 `LONGE_HOME` / workspace 根（ino=2）已是 0700，
-- 产品代码在其下用默认 `Directory.CreateDirectory` 创建中间私有目录（如 `plugins/foo`、`build-1`、
-- `.longe/durable-tasks`，ino=3）在 `umask 0002` 下得到 `0775`；随后 `OwnerOnlyPath` 在其下
-- 创建或打开受保护文件/子目录（ino=4）时，祖先链校验在 ino=3 处以 `.perms` fail closed，
-- 且对 ino=3 本身的 `isPrivate` 校验亦为 `false`。
#eval isPrivate ⟨.dir, 1, 3, 1000, umaskResult 0o777 0o002⟩
#eval res (chainOK (fun _ => none) 1000
  [udir 4 1000 0o700, udir 3 1000 (umaskResult 0o777 0o002), udir 2 1000 0o700, udir 1 0 0o1777])

/-- #997 修复前反例定理：外层根已为 `0700` 时，产品代码以默认 `0777` 创建嵌套私有目录在
    `umask 0002` 下落成 `0775`，既不满足 `isPrivate`，也令后代目录链校验以 `.perms` 失败。 -/
theorem issue997_pre_fix_nested_product_dir_under_umask_0002_rejected :
    isPrivate ⟨.dir, 1, 3, 1000, umaskResult 0o777 0o002⟩ = false ∧
    res (chainOK (fun _ => none) 1000
      [udir 4 1000 0o700, udir 3 1000 (umaskResult 0o777 0o002), udir 2 1000 0o700, udir 1 0 0o1777]) = .inl .perms := by
  decide

/-- #997 修复后回归定理：产品代码改用 `OwnerOnlyPath.EnsureDirectory`（请求 `0700` 并在受限 umask 下归一）
    创建嵌套目录后，在 `umask 0002` 下本身满足 `isPrivate` 且后代目录链校验通过。 -/
theorem issue997_post_fix_nested_product_dir_ensure_0700_ok :
    isPrivate ⟨.dir, 1, 3, 1000, normalizeDirMode (umaskResult 0o700 0o002)⟩ = true ∧
    res (chainOK (fun _ => none) 1000
      [udir 4 1000 0o700,
       udir 3 1000 (normalizeDirMode (umaskResult 0o700 0o002)),
       udir 2 1000 0o700,
       udir 1 0 0o1777]) = .inr () := by
  decide

/-- 0700 目录在 umask 000/022/077 下的创建结果都是 0700 子集 ⇒ 归一为 0700。 -/
theorem created_dir_normalizes_common_umask (um : Nat)
    (h : um = 0 ∨ um = 0o022 ∨ um = 0o077 ∨ um = 0o777) :
    isPrivate ⟨.dir, 1, 1, 1000, normalizeDirMode (umaskResult 0o700 um)⟩ = true := by
  rcases h with rfl | rfl | rfl | rfl <;> decide

/-- 竞态者预建的 0755 目录不是 umask 结果 ⇒ 不归一，`IsPrivate` fail closed。 -/
theorem raced_0755_dir_not_normalized :
    normalizeDirMode 0o755 = 0o755 ∧
    isPrivate ⟨.dir, 1, 1, 1000, 0o755⟩ = false := by decide

/-- 极端：竞态者建的 0755+setgid 目录同样被拒。 -/
theorem raced_wide_dir_fails :
    isPrivate ⟨.dir, 1, 1, 1000, normalizeDirMode 0o2755⟩ = false := by decide

/-- 文件创建的对应规则（UnixPathSecurity.OpenFile 524-537）：
    O_EXCL 创建结果的 mode 是 0600&~umask（必为 0600 子集），`≠0600` 就归一。
    因为 O_EXCL 保证了 entry 是本调用创建的，所以**无需**目录那样的子集判别。 -/
def normalizeFileMode (mode : Nat) : Nat :=
  if mode != 0o600 then 0o600 else mode

theorem created_file_normalizes (um : Nat)
    (h : um = 0 ∨ um = 0o077 ∨ um = 0o777) :
    isPrivate ⟨.file, 1, 1, 1000, normalizeFileMode (umaskResult 0o600 um)⟩ = true := by
  rcases h with rfl | rfl | rfl <;> decide

/-! ## 5. missing 分类纪律：只有 ENOENT/ENOTDIR 判 missing -/

/-- `MissingOrThrow`/`MissingAtOrThrow`（1223-1234, 1210-1221）：errno 2|20 → Missing，
    其余 → IOException（EACCES=13 尤其不得伪装 missing）。 -/
def missingOrThrow (err : Nat) : Except Fail Entry :=
  if err == 2 || err == 20 then .ok missingEntry else .error .io

/-- `Except Fail Entry` 也无 DecidableEq，同样投影。 -/
def resE : Except Fail Entry → Sum Fail Entry
  | .ok e => .inr e
  | .error f => .inl f

theorem eacces_is_not_missing :
    resE (missingOrThrow 13) = .inl .io := by decide
theorem enoent_is_missing :
    resE (missingOrThrow 2) = .inr missingEntry := by decide
theorem enotdir_is_missing :
    resE (missingOrThrow 20) = .inr missingEntry := by decide

/-! ## 6. 只读封条与通用 owner open 的收紧分支（M59 Windows 三红之一）

`OwnerOnlyPath.OpenFile(..., tightenPermissions := true)` 的收紧分支是
`if ((tightenPermissions || createExclusively) && !IsPrivate(opened)) Tighten(...)`
（OwnerOnlyPath.cs:1890-1893）。只读封条（`SealReadOnlyFile` → `TightenReadOnly`）在两个平台上
的 `IsPrivate` 判定不同，于是同一次 open 的结果不同：

- POSIX：`TightenReadOnly` = `ApplyPermissions(UserRead)` = **0400**，而 `IsPrivate` 要求 `0600`
  严格相等 ⇒ 封条**不**满足 ⇒ 收紧分支执行 ⇒ chmod 0600，封印被解开；
- Windows：`TightenReadOnly` 写入单一 protected allow ACE（Read|ChangePermissions|Delete|Synchronize），
  `WindowsPathSecurity.IsPrivate` 只要求「protected DACL 且 allow 全为当前 owner」⇒ 封条**已经**
  满足 ⇒ 收紧分支不执行 ⇒ 封印保留。

旧夹具把「通用 owner open 会放宽权限」当成跨平台事实，并拿它当篡改工具：Windows 上因此拿不到
`Permissions`（`ReadOnlyFileTests` 两条红）。修正后的夹具改用**显式**篡改（POSIX chmod 0600 /
Windows 把 DACL 换成 owner FullControl），两平台都能拆掉封印。本节只建模 `sealed / widened`
两态与对应迁移。

建模边界（诚实声明，勿读成机制证明）：
- Windows 的 **DACL/SID 构造、ACE 集合比较、`SetKernelObjectSecurity` 调用与 SDDL 归一均不建模**；
  `sealedSatisfiesIsPrivate .windows = true` 是外部实现前提（`WindowsPathSecurity.IsPrivate` 只要求
  protected DACL 且 allow 全为当前 owner），不是本模型证明的结论。
- `explicitTamper` / `repairSeal` 的迁移也是外部前提：前者是测试自己写 DACL / chmod 后的观测态，
  后者是 `OpenReadOnlyFile` → `TightenReadOnly` 在两种平台上都能重建封条的实测行为；
  两者都不是本模型证明的机制。
- 因此本节证明的仅是：给定「封条是否已满足平台 `IsPrivate`」这两个外部判定，通用 owner open、
  显式篡改与修复三条路径的**可观测结果**（反例 + 回归），不声称证明了内核 ACL 语义。
-/

/-- 只读封条状态（本模型只需两态）。 -/
inductive SealState where
  | sealed
  | widened
deriving DecidableEq, Repr

/-- 平台差异面只来自「封条是否已满足 `IsPrivate`」。 -/
inductive SealPlatform where
  | posix
  | windows
deriving DecidableEq, Repr

/-- POSIX 封条是 0400，而 `IsPrivate` 要求 0600 严格相等 ⇒ 不满足。 -/
theorem posix_sealed_entry_is_not_private :
    isPrivate ⟨.file, 1, 7, 1000, 0o400⟩ = false := by decide

/-- POSIX 封条本身仍是只读保护：`IsPrivateReadOnly` 为真。 -/
theorem posix_sealed_entry_is_private_readonly :
    isPrivateReadOnly ⟨.file, 1, 7, 1000, 0o400⟩ = true := by decide

/-- 封条是否已满足平台的 `IsPrivate`：POSIX 走真实 mode 判定，Windows 由 `WindowsPathSecurity.IsPrivate`
    的 «protected DACL 且 allow 全为 owner» 定义直接给出 true（外部前提，见假设）。 -/
def sealedSatisfiesIsPrivate : SealPlatform → Bool
  | .posix => isPrivate ⟨.file, 1, 7, 1000, 0o400⟩
  | .windows => true

/-- 通用 owner open 后的封条状态：收紧分支只在 `!IsPrivate` 时执行。 -/
def genericOwnerOpen (p : SealPlatform) (s : SealState) : SealState :=
  match s with
  | .widened => .widened
  | .sealed => if sealedSatisfiesIsPrivate p then .sealed else .widened

/-- 同 authority 的显式篡改（POSIX chmod 0600 / Windows 替换成 owner FullControl DACL）。 -/
def explicitTamper (_ : SealPlatform) (_ : SealState) : SealState := .widened

/-- 暴露路径的修复（`OpenReadOnlyFile` → `TightenReadOnly`）：两平台都重新封上。 -/
def repairSeal (_ : SealPlatform) (_ : SealState) : SealState := .sealed

/-- 严格复核的判定面：`ValidateReadOnlyFile` 的 `Permissions` 分支（`!IsPrivateReadOnly`）。 -/
def validateSealed : SealState → Bool
  | .sealed => true
  | .widened => false

/-- 反例（旧夹具前提）：通用 owner open 只在 POSIX 解开封印，Windows 保留封条——
    所以拿它当篡改工具的用例在 Windows 上拿不到 `Permissions`。 -/
theorem old_fixture_assumption_generic_open_widens_everywhere :
    genericOwnerOpen .posix .sealed = .widened
      ∧ genericOwnerOpen .windows .sealed = .sealed
      ∧ validateSealed (genericOwnerOpen .windows .sealed) = true := by decide

/-- 回归：显式篡改在两平台都拆掉封印，严格复核因此都能报 `Permissions`。 -/
theorem explicit_tamper_is_detected_on_both_platforms :
    validateSealed (explicitTamper .posix .sealed) = false
      ∧ validateSealed (explicitTamper .windows .sealed) = false := by decide

/-- 回归：暴露路径的修复在两平台都重建封条（用例后半段的 repair 断言）。 -/
theorem repair_reseals_after_explicit_tamper_on_both_platforms :
    validateSealed (repairSeal .posix (explicitTamper .posix .sealed)) = true
      ∧ validateSealed (repairSeal .windows (explicitTamper .windows .sealed)) = true := by decide

/-- 稳定性：已放宽的条目上再跑通用 open 不会翻回封条（不掩盖竞态）。 -/
theorem generic_open_keeps_widened_state (p : SealPlatform) :
    genericOwnerOpen p .widened = .widened := by rfl

end LongeFormal.LocalStorage.OwnerOnly
