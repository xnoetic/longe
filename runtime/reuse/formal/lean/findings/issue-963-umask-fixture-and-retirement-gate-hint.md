# Finding: Test Fixture Shared-Writable Ancestor under `umask 0002` and Retirement Gate Leftover Hint (#963 Items 6 & 7)

- **Status:** FIXED（本提交）
- **Issue:** #963（第 6 条、第 7 条）
- **Severity:** Low (test fixture sensitivity to caller `umask 0002` + build gate diagnostic clarity on upgraded checkouts)
- **Component:**
  - 第 6 条（C# 测试夹具与共享辅助类）：
    - `tests/TestSupport/OwnerOnlyTempDirectory.cs` (`OwnerOnlyTempDirectory.Create`, `OwnerOnlyTestDirectory.Ensure`)
    - `tests/Longe.MediaGen.Tools.Tests/MediaGenToolsPipelineTests.cs` (`MediaGenToolsPipelineTests._root`)
    - `tests/Longe.CinePresets.Tests/Support.cs` (`Support.TempDirectory`) & `tests/Longe.CinePresets.Tests/UserPresetTests.cs` (`UserPresetTests.Catalog_plugin_defaults_to_longe_home_cine_presets_directory`)
    - `tests/Longe.Skill.Tests/LocalSkillBoundaryTests.cs`, `SkillContentTests.cs`, `SkillRegistryTests.cs`, `SkillAgentTests.cs`
    - `tests/Longe.Eval.Tests/EvalRunnerTests.cs`
    - `tests/Longe.PluginPackages.Tests/` (`AgentPresetDefaultProtectionTests.cs`, `CapabilityScannerTests.cs`, `EndToEndTests.cs`, `ManifestAdmissionTests.cs`, `ManifestIntegrityTests.cs`, `NuGetPackageSourceTests.cs`, `PluginCliTests.cs`, `PluginInstallerTests.cs`, `PluginManagerAcceptanceTests.cs`, `PluginPackageFixtures.cs`, `PluginPublicationIntegrationTests.cs`, `PluginScaffoldTests.cs`, `PluginSdkTests.cs`, `PluginThemeTests.cs`, `ProfileWriterLockTests.cs`, `RealPluginPackageFixtures.cs`)
    - `tests/Longe.PluginExtensions.Tests/` (`ChengshengGrantStoreTests.cs`, `ChengshengDispatchTests.cs`, `ChengshengRecipeTests.cs`, `ChengshengProjectionCacheTests.cs`, `ChengshengToolsTests.cs`, `DurableTasksTests.cs`, `DurableTasksProcessTests.cs`, `HostedAuditTests.cs`, `HostedDispatchTests.cs`, `HostedEgressTests.cs`, `HostedMeteringTests.cs`, `HostedGatewayTests.cs`, `HostedControlProcessTests.cs`, `RoomsTests.cs`, `RosterTests.cs`, `RosterIntegrationTests.cs`)
  - 第 7 条（Web 退役门禁脚本）：
    - `web/scripts/retirement-gate.mjs` (`describeRetiredPath`, `inspectRetirement`)
    - `src/Longe.Web.Client/Longe.Web.Client.csproj` (`BuildWebClient` MSBuild target) & `tests/Longe.Web.Client.Tests/WebBuildPipelineContractTests.cs` (`Msbuild_wrapper_always_runs_the_strict_fingerprinted_build_and_propagates_failure`)
- **Discovered via:**
  - Issue #963 owner verification on `lazyprod` (Debian 13, login shell `umask 0002`) and checkout upgrade across the `2026-10-13` frontend consolidation boundary
  - Formalization in `formal/lean/LongeFormal/LocalStorage/OwnerOnly.lean` and `formal/lean/LongeFormal/Profiles/RetirementGate.lean`

## Summary & Counterexamples

### 1. 第 6 条：`umask 0002` 下测试夹具默认权限创建临时目录被 `RequireOwnerControlledDirectoryChain` 拒绝

`Longe.LocalStorage.PathSecurity.RequireOwnerControlledDirectoryChain`（`src/Longe.LocalStorage/OwnerOnlyPath.cs:2451-2534`）与 `UnixPathSecurity.RequireStableDirectoryAuthority`（`src/Longe.LocalStorage/UnixPathSecurity.cs:58-77`）要求目标路径的每一级非 sticky 祖先目录均不得包含组可写或其他人可写位（`(mode & 0o022) != 0 && (mode & 0o1000) == 0` 即拒绝）。

在 `MediaGenToolsPipelineTests`、`Longe.CinePresets.Tests`（`Support.TempDirectory` / `UserPresetTests`）与 `Longe.Skill.Tests`（`LocalSkillBoundaryTests`、`SkillContentTests`、`SkillRegistryTests`、`SkillAgentTests`）中，测试夹具调用默认重载 `Directory.CreateDirectory(path)` 创建 `/tmp/<prefix>-<guid>` 临时根目录及多级子目录。POSIX 下默认请求模式为 `0777`：
- 当调用方 `umask` 为 `0022` 时，`0777 & ~0022 = 0755`（无 `0o022` 写位），目录链检查通过；
- 当调用方 `umask` 为 `0002`（Debian usergroups 默认）时，`0777 & ~0002 = 0775`（含组可写位 `0o020` 且无 sticky 位 `0o1000`），其下子目录或受检目录交给 `LocalStorage` 时触发 `LocalPathSecurityException: local directory chain contains a shared-writable non-sticky boundary`。

**Lean 4 最小反例（`formal/lean/LongeFormal/LocalStorage/OwnerOnly.lean`）：**
- `#eval umaskResult 0o777 0o002` → `493`（即 `0o775`）
- `#eval res (stableDirAuthority ⟨.dir, 1, 2, 1000, umaskResult 0o777 0o002⟩ 1000)` → `Sum.inl Fail.perms`
- `#eval res (chainOK (fun _ => none) 1000 [udir 3 1000 0o700, udir 2 1000 (umaskResult 0o777 0o002), udir 1 0 0o1777])` → `Sum.inl Fail.perms`
- 反例定理：`issue963_pre_fix_default_mkdir_under_umask_0002_rejected`

### 2. 第 7 条：旧检出升级后退役路径仅剩 git 忽略产物（如 `node_modules`）时缺少直接删除提示

从 `2026-10-13` 之前的检出切换到新 `main` 后，退役路径（如 `web/upstream`）下的跟踪文件已被移除，但被 `.gitignore` 忽略的 `node_modules` 等构建产物仍留在磁盘上。`web/scripts/retirement-gate.mjs` 的 `inspectRetirement(root)` 只要检测到 `existsSync(join(root, path))` 即报 `retired file: web/upstream`，不区分「含已跟踪退役文件」、「含未跟踪未忽略文件」与「只剩被忽略产物的旧检出残留」。门禁 CLI 入口将 `{ retiredPathCount, violations, passed }` 作为 JSON 打印到 `stdout`，并由 `web/scripts/build.mjs` 以 `stdio: 'inherit'` 透传。

**Lean 4 最小反例（`formal/lean/LongeFormal/Profiles/RetirementGate.lean`）：**
- 状态 `ignoredLeftoverSample := { pathId := 0, pathExists := true, gitAvailable := true, trackedCount := 0, untrackedUnignoredCount := 0 }`
- `#eval inspectPathPreFix ignoredLeftoverSample` → `some { pathId := 0, hint := RetirementHint.none }`
- `#eval inspectPathPostFix ignoredLeftoverSample` → `some { pathId := 0, hint := RetirementHint.directDeleteIgnoredOnly }`
- 反例定理：`issue963_pre_fix_ignored_leftover_lacks_direct_delete_hint`

## Fix

1. **第 6 条（测试夹具）**：在 `Longe.MediaGen.Tools.Tests.csproj`、`Longe.CinePresets.Tests.csproj`、`Longe.Skill.Tests.csproj` 与 `Longe.Eval.Tests.csproj` 中启用 `<UseOwnerOnlyTempDirectory>true</UseOwnerOnlyTempDirectory>`（`Longe.PluginPackages.Tests.csproj` 与 `Longe.PluginExtensions.Tests.csproj` 已启用该属性），将上述套件的临时根目录改用 `OwnerOnlyTempDirectory.Create("<prefix>-")`、受检子目录改用 `OwnerOnlyTestDirectory.Ensure(path)`（两者均复用 `Longe.LocalStorage.OwnerOnlyPath.EnsureDirectory` 自顶向下以 `0700` 创建所有缺失祖先并校验目录链）。
   - 另注：`Longe.PluginPackages.Tests` 全量 475 个用例在补齐所有测试夹具后，在默认 `umask 0022` 下 475/475 全过；在 `umask 0002` 下 449 通过、26 失败，剩余 26 个失败全部源于 `src/Longe.PluginPackages/` 产品代码（夹具导致的失败已清零，详见文末「产品侧同类问题」章节）。按任务约束「只改测试夹具，不改产品代码」，产品代码保持未改并单列跟踪。
2. **第 7 条（退役门禁提示）**：在 `web/scripts/retirement-gate.mjs`（`describeRetiredPath(root, path)`，8–17 行）中保持门禁通过/失败判定不变（退役路径存在即违规）：
   - 先检查 `existsSync(join(root, '.git'))`，再执行 `git -C <root> ls-files -- <path>`；若 `.git` 不存在、命令失败或输出非空（存在已跟踪文件），返回裸违规 `retired file: <path>`（fail closed，且在存在已跟踪文件时无需执行第二次查询）；
   - 再执行 `git -C <root> ls-files --others --exclude-standard -- <path>`；若命令失败，返回裸违规 `retired file: <path>`；
   - 若存在未跟踪且未忽略文件，返回：`retired file: <path>（该路径下没有 git 跟踪的文件，但有未跟踪文件，删除前请先确认）`；
   - 若两次查询均为空（只剩被忽略构建产物），返回：`retired file: <path>（该路径下没有 git 跟踪的文件，只剩 node_modules 等被忽略的产物，是旧检出残留，可直接删除：rm -rf <path>）`。

## Verification

- **Lean 4 Proofs:**
  - `formal/lean/LongeFormal/LocalStorage/OwnerOnly.lean`:
    - `issue963_pre_fix_default_mkdir_under_umask_0002_rejected`
    - `umaskResult_0700_no_shared_write`
    - `umaskResult_0700_stableDirAuthority_ok`
    - `issue963_post_fix_explicit_0700_under_umask_0002_ok`
  - `formal/lean/LongeFormal/Profiles/RetirementGate.lean`:
    - 门禁判定不变定理（锚定至 C# `WebBuildPipelineContractTests.Msbuild_wrapper_always_runs_the_strict_fingerprinted_build_and_propagates_failure`）：
      `inspectPath_violation_iff_preFix`、`inspectPath_violation_iff_exists`、`inspectAll_violatingPathIds_eq_preFix`、`inspectAll_gate_pass_iff_preFix`
    - 提示分类与安全性定理（对应 JS `describeRetiredPath`，由 `web/scripts/retirement-gate.test.mjs` 验证；C# 形式化锚点漂移门禁不覆盖 JS 源码）：
      `issue963_pre_fix_ignored_leftover_lacks_direct_delete_hint`、`ignored_only_leftover_gets_direct_delete_hint`、`untracked_unignored_gets_confirm_hint`、`tracked_files_never_direct_delete`、`untracked_unignored_files_never_direct_delete`、`git_unavailable_never_direct_delete`、`unsafe_state_never_direct_delete`、`direct_delete_hint_iff_safe_ignored_leftover`
- **Regression Tests:**
  - `tests/Longe.MediaGen.Tools.Tests/MediaGenToolsPipelineTests.cs` (`MediaGenToolsPipelineTests` under `umask 0002` and `umask 0022`)
  - `tests/Longe.CinePresets.Tests/UserPresetTests.cs` (`UserPresetTests` under `umask 0002` and `umask 0022`)
  - `tests/Longe.Skill.Tests/LocalSkillBoundaryTests.cs`, `SkillContentTests.cs`, `SkillRegistryTests.cs`, `SkillAgentTests.cs` (under `umask 0002` and `umask 0022`)
  - `tests/Longe.Eval.Tests/EvalRunnerTests.cs` (under `umask 0002` and `umask 0022`)
  - `tests/Longe.PluginPackages.Tests/` (full suite 475/475 under default `umask 0022`; 449/475 passed under `umask 0002` with 0 fixture-caused failures and 26 product-caused failures)
  - `tests/Longe.PluginExtensions.Tests/` (full suite 1147 tests: 1146 passed, 1 skipped, 0 failed under both `umask 0002` and `umask 0022`)
  - `web/scripts/retirement-gate.test.mjs` (`retirement gate distinguishes ignored leftovers, untracked files, and tracked files in git repo`)

## 产品侧同类问题（未修，另开 issue 跟踪）

- **Tracking Issue:** #997
- **背景**：在补齐 `tests/Longe.PluginPackages.Tests/` 全部 16 个测试文件的夹具目录创建（保留 `ProfileWriterLockTests.cs:364`、`PluginInstallerTests.cs:1072`、`ProfilePatchStoreNameAssertionTests.cs:210` 三处故意将文件路径建为目录的错误注入测试）后，在 `umask 0002` 下运行 `Longe.PluginPackages.Tests` 全量 475 个测试，原先由夹具导致的 19 个失败（含 `EndToEndTests.cs:71` 调用 `RealPluginPackageFixtures.CopyTree` 在 `RealPluginPackageFixtures.cs:197` 创建 `profiles/local/plugins/<id>/<version>`，以及 `PluginManagerAcceptanceTests.cs:790` 创建 `profiles/local`）已全部通过；剩余 **26 个失败** 100% 由 `src/Longe.PluginPackages/` 产品代码直接调用 `Directory.CreateDirectory` 引起：

| 产品代码位置 | 问题说明 | `umask 0002` 下报错边界目录 | 影响测试数（`Longe.PluginPackages.Tests`） |
|---|---|---|---|
| `src/Longe.PluginPackages/PluginSdk.cs:89`（`WriteLocalPointersAsync`：`Directory.CreateDirectory(longeDirectory)`）及 `src/Longe.PluginPackages/PluginSdk.cs:197`（`InstantiateTemplateAsync`：`Directory.CreateDirectory(Path.GetDirectoryName(destination)!)`） | `WriteLocalPointersAsync` 先用默认权限创建 `<projectDirectory>/.longe`（在 `umask 0002` 下为 `0775`），紧接着在同函数第 91 行对子目录 `<projectDirectory>/.longe/local` 调用 `OwnerOnlyPath.EnsureDirectory(local)`；后者回溯校验祖先链时立即拒绝刚创建的 `.longe`（若项目根由 `InstantiateTemplateAsync` 第 197 行创建，则 `<projectDirectory>` 同样为 `0775`）。 | `<projectDirectory>/.longe` | **13**（`PluginCliTests` 2 个 + `PluginSdkTests` 11 个） |
| `src/Longe.PluginPackages/CapabilityScanner.cs:90-94`（`ScanAsync`：`Directory.CreateDirectory(staging)`） | `ScanAsync` 在系统临时目录下用 `Directory.CreateDirectory(staging)` 创建 `longe-cap-scan-<guid>` 暂存包目录（`0775`），随后在第 125 行调用 `PackageAdmission.AdmitAsync(staging)`，触发 `LocalContentSnapshot.CaptureArtifactDirectoryAsync` 祖先链校验拒绝。 | `<temp>/longe-cap-scan-<guid>` | **8**（`CapabilityScannerTests` 8 个） |
| `src/Longe.PluginPackages/NuGetPackageSource.cs:147-148`（`ResolveAsync`：`Directory.CreateDirectory(packageRoot)`）及 `src/Longe.PluginPackages/NuGetPackageSource.cs:452`（`ExtractEntries`：`Directory.CreateDirectory(Path.GetDirectoryName(destinationFull)!)`） | `PluginInstaller.ResolveSourceAsync`（`src/Longe.PluginPackages/PluginInstaller.cs:620`）传入未创建的 `extractRoot = <workRoot>/nuget`，`ResolveAsync` 第 148 行调用 `Directory.CreateDirectory(packageRoot)` 将 `nuget` 与 `nuget/extracted` 均建为 `0775`（第 452 行再将包内子目录建为 `0775`），随后 `PluginInstaller.InstallAsync` 调用 `PackageAdmission.AdmitAsync(resolved.ExtractedDirectory)` 时被祖先链校验拒绝。 | `<home>/profiles/local/plugins/.staging-<guid>/nuget/extracted` | **5**（`PluginInstallerTests` 3 个 + `PluginManagerAcceptanceTests` 2 个） |
| `src/Longe.PluginPackages/PluginScaffold.cs:51,128`（`CreateAsync`：`Directory.CreateDirectory(root)`；`WriteFileAsync`：`Directory.CreateDirectory(Path.GetDirectoryName(path)!)`） | 当调用方传入尚不存在的 `outDir` 时，第 51 行将 `outDir` 创建为 `0775`（第 128 行将 `profile/`、`locale/` 创建为 `0775`）；后续对该目录执行 `PluginScaffold.PackAsync(outDir)` / `PackageAdmission.AdmitAsync(outDir)` 时会在 `outDir` 边界被拒绝（现有 `PluginScaffoldTests` 因夹具预先以 `0700` 创建了 `outDir` 而未在当前用例集中触发失败，但 CLI `longe plugin init <不存在的目录>` + `pack` 在 `umask 0002` 下同样会触发）。 | `<outDir>`（当 `outDir` 由 `PluginScaffold.CreateAsync` 创建时） | **0**（当前测试由夹具预建 `outDir`，潜在同类隐患） |
