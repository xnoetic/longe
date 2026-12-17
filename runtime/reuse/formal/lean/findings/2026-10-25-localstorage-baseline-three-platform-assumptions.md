# LocalStorage 旧基线三红的平台假设（Windows 验收 f01234a5d）

- **状态**：已修复（测试夹具按平台显式化；产品零语义变更）
- **发现日期**：2026-10-25（M59 Windows 完整 native 验收，candidate `f01234a5d`）
- **影响组件**：`tests/Longe.LocalStorage.Tests/ReadOnlyFileTests.cs`、
  `tests/Longe.LocalStorage.Tests/AtomicDirectoryTests.cs`
- **关联**：长路径修复（`windows-long-path-extended-prefix.md`）在上游同一套件里，但三红与本轮
  长路径改动无关（原 callsite baseline 三例原样失败 3/3，已由 Lead 复核）

## 三红与归类

| # | 用例 | 失败点 | 归类 |
|---|---|---|---|
| 1 | `ReadOnlyFileTests.Validation_rejects_widening_without_repair_but_open_can_protect_an_owned_existing_file` | 严格复核未报 `Permissions` | 测试侧 POSIX 前提（拿通用 owner open 当篡改工具） |
| 2 | `ReadOnlyFileTests.Readonly_publication_rejects_permission_change_before_move` | 发布未拒绝（同样没放宽） | 同上 |
| 3 | `AtomicDirectoryTests.Baseline_inspect_failure_after_move_still_enters_restore_path` | 恢复/记录不变式断言为 false | 测试侧平台能力假设 + 钩子在受保护区之外 |

## 因果 1/2：`IsPrivate` 的平台定义决定「通用 owner open 是否解封」

`OwnerOnlyPath.OpenFile(..., tightenPermissions := true)` 的收紧分支是

```csharp
if ((tightenPermissions || createExclusively) && !PathSecurity.IsPrivate(opened))
    PathSecurity.Tighten(stream, LocalEntryKind.RegularFile);   // OwnerOnlyPath.cs:1890-1893
```

- 封条本身：`SealReadOnlyFile` → `PathSecurity.TightenReadOnly`（`OwnerOnlyPath.ReadOnly.cs:71-79`）：
  - POSIX：`UnixPathSecurity.ApplyPermissions(handle, UserRead)` ⇒ mode **0400**（`OwnerOnlyPath.cs:2301-2302`）；
  - Windows：`WindowsPathSecurity.TightenReadOnly` ⇒ 单一 protected allow ACE，owner
    `Read | ChangePermissions | Delete | Synchronize`（`WindowsPathSecurity.cs:229-231, 245-254`）。
- `IsPrivate`（`OwnerOnlyPath.cs:2305-2313`）：
  - POSIX：`RegularFile => UnixMode == PrivateFileMode`（**恰好 0600**，`OwnerOnlyPath.cs:122`）⇒
    `0400` 封条**不**满足 ⇒ 收紧分支执行 ⇒ chmod `0600` ⇒ **封印被解开**（两条用例在 macOS/Linux 绿的原因）；
  - Windows：`WindowsPathSecurity.IsPrivate`（`WindowsPathSecurity.cs:202-227`）= protected DACL 且 allow
    全部为当前 owner ⇒ 封条**已经**满足 ⇒ 收紧分支不执行 ⇒ DACL 一字不改 ⇒ **不可能放宽**。
- 两个用例都把那一次 `OpenFile(..., FileAccess.Read, ...)` 当「同 authority 改权限」的替身，于是
  Windows 上什么都没变：`ValidateReadOnlyFile` 仍看到 `IsPrivateReadOnly` ⇒ 不抛 `Permissions`。
  附带确认：`ValidateFile(path, tightenPermissions: true)`（`OwnerOnlyPath.cs:357-373`）同样只在
  `!IsPrivate` 时收紧，没有旁路；Windows 的 `OpenFile` 只请求 `WriteDac` 访问并校验 owner-only
  （`WindowsPathSecurity.cs:534-537, 594-596`），从不重写既有 DACL。

## 因果 3：quarantine 条目在 Windows 上被 handle 钉住 + 钩子在 try 之外

`AtomicDirectory.MoveVerifiedAsync`（`src/Longe.LocalStorage/AtomicDirectory.cs:81-141`）：

```
:103  parent.QuarantineEntryNoReplace(source → destination)   // 线性化点
:105  afterMove?.Invoke();                                    // 测试钩子（try 之外）
:109  try { :111 actualMoved = moved.InspectBound(); … }
:123  catch (Exception failure) { … :139 Data[DirectoryRestoreFailure] = restore; }
```

- Windows 的 quarantine 条目由 `WindowsPathSecurity.OpenEntryForRename`（`WindowsPathSecurity.cs:627-638`）
  打开：desired access 含 `Delete`，share 只有 `FileShareRead | FileShareWrite`（**没有** `FileShareDelete`）。
  只要该 handle 存活，同一 authority 对该对象的 rename 就被 OS 拒绝（sharing violation）——
  「基线缺失」分支在这个平台上由构造不可达。
- 测试钩子在 `:105` 直接 `Directory.Move(target, stash)` ⇒ 抛 Win32 32/33/5 ⇒ 抛在 try **之外** ⇒
  既不恢复也不写 `DirectoryRestoreFailure`，而 source 名在 `:103` 已经让出 ⇒ 旧不变式
  `Directory.Exists(source) || Data[DirectoryRestoreFailure] != null` 必假。
- POSIX 相反：Linux 用 O_PATH fd（无 share 语义）、macOS 根本没有 entry handle
  （`AtomicPublicationDirectory.cs:161-174`），rename 成功 ⇒ bound inspect 与 handle 分歧 ⇒
  走恢复或记录失败分支。

## 修正（只改测试）

1. `ReadOnlyFileTests.WidenOwnerWritable(path)`：新增**显式**篡改 helper
   - Windows：`new FileSecurity()` 设成 protected + 单一 owner `FullControl` allow ACE，
     `new FileInfo(path).SetAccessControl(security)`（与 `OwnerOnlyPathTests.cs:1591, 2043-2053` 同一手法）；
   - POSIX：`File.SetUnixFileMode(path, UserRead | UserWrite)`。
   两个用例改用它，`Permissions` + 「可写」+ 「暴露路径修复后仍能复验」三段断言全部保留。
2. 新增 `Generic_owner_open_unseals_a_read_only_file_only_on_posix`：把平台差异钉成显式契约
   （POSIX：`0400` 被 chmod 回 `0600`，复核报 `Permissions`；Windows：封条保留 ⇒ 复核**不抛**而是通过，
   且 plain `FileStream(Write)` 必须抛 `UnauthorizedAccessException`，之后再 `OpenReadOnlyFile` 复验）。
3. `AtomicDirectoryTests.Baseline_inspect_failure_after_move_still_enters_restore_path` 按平台分支，
   不 skip：
   - Windows：钩子里 `Assert.Throws<IOException>(() => Directory.Move(target, stash))` 并断言
     `HResult & 0xFFFF == 32`（`ERROR_SHARING_VIOLATION`）；**不用** `ThrowsAny<Exception>` + 可重试码集合
     泛接——不借 `AtomicReplaceRetry` 的 5/32/33 泛化本 fixture 因果，若实测不是 32 则拿原始异常回退诊断。
     随后断言 `target` 仍是 `original`、`source` 与 `stash` 都不存在；最后做**反证**：quarantine handle
     释放后同一个 `Directory.Move(target, stash)` 立即成功且内容不变
     —— 所以阻止竞争的是「持有的无 `FILE_SHARE_DELETE` 句柄」，不是 DACL/权限。
   - POSIX：原恢复/记录不变式逐字保留。

## 模型反例与回归

`formal/lean/LongeFormal/LocalStorage/OwnerOnly.lean` §6（锚点 `PathSecurity.IsPrivate`）：

- `posix_sealed_entry_is_not_private` / `posix_sealed_entry_is_private_readonly`：POSIX 封条 `0400`
  不满足 `IsPrivate`、但满足 `IsPrivateReadOnly`（收紧分支会被执行的前提）。
- `old_fixture_assumption_generic_open_widens_everywhere`（**反例**）：
  `genericOwnerOpen .posix .sealed = .widened` ∧ `genericOwnerOpen .windows .sealed = .sealed` ∧
  Windows 复核仍通过 —— 旧夹具的「通用 open 一定放宽」只在 POSIX 成立。
- `explicit_tamper_is_detected_on_both_platforms`（回归）：显式篡改后两平台复核都失败。
- `repair_reseals_after_explicit_tamper_on_both_platforms`（回归）：`OpenReadOnlyFile` 的修复路径两平台都重建封条。
- `generic_open_keeps_widened_state`（平移性）：已放宽状态不会被通用 open 翻回封条。

`formal/lean/LongeFormal/LocalStorage/AtomicPublish.lean` §6（锚点
`WindowsPathSecurity.OpenEntryForRename`）：

- `old_fixture_assumption_displacement_possible_everywhere`（**反例**）：`oldFixtureHolds .posix = true`
  ∧ `oldFixtureHolds .windows = false`（Windows 上位移不可达 ⇒ 旧不变式必假）。
- `fixed_fixture_is_platform_exact`（回归）：Windows 必须观察到 OS 拒绝、POSIX 必须走到恢复/记录，
  两侧都为 true。

建模假设（已写入锚点 assumptions）：Windows 封条 DACL 已是 owner-only（`IsPrivate` 真值由
`WindowsPathSecurity.IsPrivate` 定义直接给出）；Win32 rename 要求每个打开该对象的 handle 都带
`FILE_SHARE_DELETE`；macOS quarantine 无 entry handle；`afterMove` 钩子在受保护区之外（`AtomicDirectory.cs:105`
vs `:109`，属测试钩子而非生产语义）。

## 验证

- **Windows（真实结果，Lead 原生全包实跑）**：`2026-10-25 12:07:53–12:08:21 UTC`，exit code **0**，
  测试耗时 16s，`Longe.LocalStorage.Tests` **259/259 通过、0 skip**；本 findings 描述的两个用例
  （当时 hash：`ReadOnlyFileTests.cs` `da115bd214e2a8265fee212d0d12e13092200b264c24eef3a48e576007e1ffbb`、
  `AtomicDirectoryTests.cs` `476899cb2366e2e37ba0fd08c40210e236e9af4563bbeae01029797307149671`）均为绿，
  包括：真实 `IOException` + `HResult & 0xFFFF == 32`（`ERROR_SHARING_VIOLATION`），以及
  「quarantine handle 释放后同一个 `Directory.Move` 立即成功」的反证。
  证据：远端 `development/localstorage-fixture-win-green/{completion.json,test.log,results.trx}`（Lead 下载）。
- macOS：`dotnet test tests/Longe.LocalStorage.Tests -c Release` 全包 **255/255**（`logs/localstorage-full-macos.trx`）；
  定向两类 15/15（`logs/localstorage-targeted-macos.trx`）。注意 macOS 只跑 POSIX 分支，
  Windows 分支的正确性由上面的 Windows 实跑提供。
- `lake build LongeFormal.LocalStorage.OwnerOnly LongeFormal.LocalStorage.AtomicPublish`：通过。
- `check-formal-anchors --mode strict`：`modules=210 anchors=1490 matched=1490 drifted=0`。
- `npm run formal:check`：210 模块 / 4638 theorem+lemma，源码预检通过（README 计数由 Lead 统一）。

## 遗留 / 未决

- **seal 的持久性是平台变量**：POSIX 上任何 `tightenPermissions: true` 的通用 owner open 会把 `0400`
  封条改回 `0600`（`IsPrivate` 只认 0600），Windows 不会。两者都不违反现有文档（「收紧」只在非
  private 时执行），但「只读封条能不能被普通 open 解开」并非跨平台不变式。是否统一需单独立项
  （改 `IsPrivate` 属安全核心，须配形式化）。
- `afterMove` 钩子位于受保护区之外：若希望「线性化点之后任何失败都进入恢复」，需把
  `AtomicDirectory.cs:105` 移进 `:109` 的 try（一行，但改变钩子语义，需要 owner 决策；本次按要求未动）。
- 本次只调整测试与模型，产品代码零变更。
