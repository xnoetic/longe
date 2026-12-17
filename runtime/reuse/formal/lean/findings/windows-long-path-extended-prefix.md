状态：fixed（回归测试 `Longe.LocalStorage.Tests.WindowsLongPathTests`；Windows 定向红 1/1、绿 4/4，见「验证」）

# windows-long-path-extended-prefix —— 路径型 Win32 入口不补 extended-length 前缀，>260 的 session 产物在 Windows 上打不开

## Severity
High（Windows 上所有「产物路径超过 MAX_PATH」的会话都无法 staging/发布/读取；不是数据损坏，而是整条持久化路径直接失败：`LocalPathSecurityException(Missing)` 会误导为「文件不存在」）

## 症状与真实证据（Windows 验收 candidate `f01234a5d`）
`tests/Longe.Bundles.Tests` 的 JSONL 持久化套件在 Windows x64 上失败，报
`failed to open local file without following reparse points`；staging 路径长度 **296**。

前提（外部事实，不是本修复的推论）：验收机 `HKLM\SYSTEM\CurrentControlSet\Control\FileSystem`
的 `LongPathsEnabled = 0`，而 testhost 清单已是 `longPathAware=True`——即「清单前提已满足、
机器开关未开」。产品不应依赖该 registry 开关。

Lead 原生最小证明（`C:/Users/yiqi/Code/longe-artifacts/m59/development/windows-longpath-native-proof.json`）：
同一 `CreateFileW + FILE_FLAG_OPEN_REPARSE_POINT`，
- 317 字符 plain 路径 → `opened=false`, `GetLastError=3`（`ERROR_PATH_NOT_FOUND`）；
- 同父目录 320 字符 extended（`\\?\`）路径 → `opened=true`, `error=0`。
即该配置下裸 Win32 的长路径边界只由前缀解除。

## C# location（按成员，不记行号以免漂移）
- `src/Longe.LocalStorage/WindowsPathSecurity.cs`
  - `ExtendedPath`（新增）：路径型入口的唯一适配点，`WindowsPathSecurity` 内部 `private const
    MaxPath = 260` 门。
  - `IsWindowsFullyQualified`（新增，private）：`ExtendedPath` 的绝对性判定（盘符绝对 / UNC），
    不用 `Path.IsPathFullyQualified`（其判定依赖宿主平台）。
  - 路径型入口（一律先过 `ExtendedPath` 传参）：`Inspect`、`TryResolveRealPath`、
    `LockDirectory`、`OpenGeneratedFile`、`OpenFile`、`CreatePrivateFile`
    （→`CreateFileWithSecurity`）、`InspectPathIdentity`、`MoveFileNoReplace`
    （→`MoveFileExW`，源与目标两侧）。
  - 未改动（handle-relative）：`OpenEntryAt`（`NtOpenFile`+`RootDirectory`）、`MoveEntryNoReplace`、
    `SetFileInformationByHandle`/`SetFileDisposition`、`GetFileInformationByHandleEx`/
    `GetFileAttributeTagInfo`、`GetFinalPathNameByHandleW`、`NtSetInformationFile`、
    `Get/SetKernelObjectSecurity`。
- `src/Longe.Session.Persistence.Jsonl/JsonlFormat.cs` 的 staging 命名（cwd 转义后截断再加
  后缀）是路径变长的**来源**，不是缺陷；缺陷在打开层。
- `src/Longe.LocalStorage/AtomicFile.cs` 的 staging 创建/替换都走上述路径型入口（以及 .NET 的
  `File.Replace`，后者自带长路径扩展）。

## Defect
`CreateFileW`/`MoveFileExW` 不像 .NET 的 `FileStream`/`DirectoryInfo` 那样自动补 `\\?\`
（`EnsureExtendedPrefixOverMaxPath`）。因此 `path.Length >= 260` 时：
- `CreateFileW` 返回 `ERROR_PATH_NOT_FOUND`，而 `Inspect` 把它映射成
  `LocalPathSecurityFailure.Missing`——真因（路径太长）被伪装成「文件不存在」；
- `AtomicFile` 的 staging 发布同样失败，整个 JSONL 会话无法落盘。

## Fix（最小面，产品语义只加长路径前缀）
`ExtendedPath(path)`：仅当 `path.Length >= 260` 时，把**已规范化**的 Windows 绝对路径转成
extended-length 形式，其它一律原样返回：

| 输入 | 输出 |
|---|---|
| `C:\...`（≥260） | `\\?\C:\...` |
| `\\server\share\...`（≥260） | `\\?\UNC\server\share\...` |
| 已 `\\?\` / `\\.\` | 原样（幂等，不引入设备命名空间） |
| 相对路径 | 原样（加前缀会变非法） |
| 含 `/`、`.`/`..` 段、段尾空格或点 | 原样（`\\?\` 会禁用这些归一化） |
| < 260 | 原样（常见路径继续走 Win32 既有归一化） |

`MoveFileNoReplace` 对源与目标使用同一规则。B3（`ERROR_PATH_NOT_FOUND` 的 wrong-code 映射）
未做：本修复让长路径不再落到那条分支，映射语义留待单独决策。

## Lean model / counterexample
`LongeFormal/LocalStorage/SecureOpen.lean` §6（只建模形态映射与长度门；分类条件与 260/32767
上限是**抽象前提**，不是被证明的分类器）：

- `WinPathKind`（relative / deviceNamespace / extended / nonCanonical / short·long × drive·unc）
  → `widen : WinPathKind → WinPathForm`，与 C# 判定顺序一致。
- `WinPathForm` 区分 `verbatim` 与 `alreadyExtended`（两者都不加前缀，但后者已是设备路径，
  不受 260 限制）；`widen .extended = .alreadyExtended`，`accepted` 只有 `verbatim` 走 legacy 上限。
- **RED**：`long_path_rejected_without_prefix : accepted .verbatim 296 = false`。
- **GREEN**：`long_drive_path_accepted_after_widening`、`long_unc_path_accepted_after_widening`、
  `already_extended_long_path_stays_accepted`（保留的 `\\?\` 长路径不被判 legacy 拒绝）、
  `move_widens_both_sides`（盘符源 + UNC 目标）。
- **语义不变（回归）**：`non_canonical_paths_are_not_widened`、`relative_paths_are_not_widened`、
  `device_namespace_is_preserved`、`already_extended_paths_are_not_rewritten`、
  `short_paths_are_not_widened`、`legacy_limit_is_exclusive`（259 接受 / 260 拒绝）。

建模边界：`deviceNamespace` 只建模「原样传递」，其长度语义 out-of-scope；`LongPathsEnabled=0`
是本节的实测配置前提；字符串拼接、8.3 名、reparse point 与大小写都不在模型内。

## Tests
`tests/Longe.LocalStorage.Tests/WindowsLongPathTests.cs`：
- 形态转换（跨平台可跑）：短路径/UNC 短路径/相对/设备命名空间/已 extended/非规范一律原样；
  长盘符与长 UNC 分别得到 `\\?\`、`\\?\UNC\`。
- Windows-only 真实 >260 路径往返：`OwnerOnlyPath.EnsureDirectory` →
  `AtomicFile.WriteAsync`（创建，`Missing` 期望）→ `OwnerOnlyPath.CaptureFile` +
  `OpenFileIfExists` 读到内容 → 再 `WriteAsync`（原子替换，`Existing(identity)` 期望）→
  读新内容 → `Directory.Delete(recursive)` 后确认消失。

## 验证（不宣称全绿）
- **Windows 定向**（`yiqipc`，candidate `f01234a5d`）：修复前该长路径用例**红 1/1**；
  修复后定向过滤 **绿 4/4**（含真实 >260 往返）。
- **Windows LocalStorage 全包**：**255/258**。3 个失败是
  `ReadOnlyFileTests.Validation_rejects_widening_without_repair_but_open_can_protect_an_owned_existing_file`、
  `ReadOnlyFileTests.Readonly_publication_rejects_permission_change_before_move`、
  `AtomicDirectoryTests.Baseline_inspect_failure_after_move_still_enters_restore_path`；
  旧 callsite 基线上同样 **3/3** 失败，因此**不是**本长路径改动的回归，另线诊断中。
  本修复不宣称 LocalStorage 全包绿。
- **macOS 本树**：`tests/Longe.LocalStorage.Tests` 258/258 通过（长路径往返用例按平台跳过，
  形态转换用例在 macOS 上真跑）；`lake build` 与 `npm run formal:check` 通过。

## 锚点（formal/lean/anchors/LocalStorage/SecureOpen.yaml，`reviewedAt=f01234a5d`）
按 #1000 逐成员登记（不再只用 referencedSymbols 代替成员登记）：
- `ExtendedPath`：`mapped`，claims = 上面 RED + GREEN + 语义不变共 10 条；`referencedSymbols`
  显式包含 `IsWindowsFullyQualified`（闭包显式登记）。
- `IsWindowsFullyQualified`、`Inspect`、`InspectPathIdentity`、`TryResolveRealPath`、
  `LockDirectory`、`OpenGeneratedFile`、`OpenFile`、`CreatePrivateFile`：
  `out-of-scope-with-assumption`，claims 空，assumption 写明「调用点先过 `ExtendedPath`」等边界。
- `MoveFileNoReplace`：`mapped`，复用 `move_widens_both_sides`。

## Status
- 修复：`src/Longe.LocalStorage/WindowsPathSecurity.cs`（`ExtendedPath` + `IsWindowsFullyQualified`
  + 8 个路径型入口）。
- 关联：M59 Windows 验收失败项 B（B1）；B2 未动、B3 延后；三例 ReadOnly/AtomicDirectory 失败
  与本改动无关（旧 callsite 基线同样失败）。
