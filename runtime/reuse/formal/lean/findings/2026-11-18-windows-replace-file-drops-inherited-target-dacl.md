状态：fixed（Windows 实机红绿已核实：新增 5 个 Windows 用例在基线上 3 红 / 修后 5 绿；三平台全量验收待 ct）。

# 2026-11-18-windows-replace-file-drops-inherited-target-dacl —— Windows AtomicFile PreserveExisting 首次写入必失败并残留 `.staging-*`

## Severity
High（Windows 上对任何 DACL 完全来自父目录继承的既有文件写一次就失败，100% 复现；失败一次后重试才成功，且每次失败都在用户仓库留下 `.staging-<32hex>/displaced`；报告 #1249）

## 真实失败场景与证据
语义设计教练 P0 试跑（2026-11-17）里，模型对 git 检出的既有文本文件调用 fs `write`：

```json
{"message":"atomic replace syscall published unexpected target permissions: C:\\…\\semantic"}
```

- 4/4 次写入全部先在第一次失败、模型重试后 `completed`，内容正确；
- 每次失败都在目标目录留下隐藏目录，里面是被移走的原文件：
  `semantic/.concept.md.staging-4ac7fb6d39564cb3bf8bd9061e548213/displaced`（873 bytes）等 4 处；
- 用户 `git status` 里多出 4 个 `??` 目录。
- 调用链：`FsToolsPlugin.Write` → `LocalFileSystem.WriteTextAsync` → `AtomicFile.WriteAsync(..., PreserveExisting)`
  → `AtomicFile.cs:754`（issue 里的 736-761 行区间）`unexpected target permissions`。

## 复现（本机确定性最小复现）
在**非受保护、带可继承 ACE** 的目录（`SYSTEM` / `Administrators` / 当前用户三条 OICI FullControl）
里用 `File.WriteAllTextAsync` 建叶子文件（与 git 检出同形），再走 `AtomicFile.WriteAsync(..., PreserveExisting)`：

```
parent sddl      = D:(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;FA;;;1002)
before  target   = D:(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;1002)
staging (private)= D:AI(A;ID;FA;;;1002)          ← 私有 staging 目录继承给 payload
published target = D:AI(A;ID;FA;;;1002)          ← 只剩 staging 目录那一条
displaced        = D:(A;;FA;;;SY)(A;;FA;;;BA)(A;ID;FA;;;1002)
```

即：**发布成功、内容是新内容、DACL 被换成 staging 侧的一条 owner-only ACE**，随后
`targetBefore.SamePermissions(targetAfterSyscall)` 如实为 false → 抛错。重试一次成功，因为
第二次的「发布前 target」已经是上次发布的产物，`before` 与 `published` 自然一致。

`File.Replace` 各变体实测（同一 before/target）：

| 变体 | published DACL |
|---|---|
| `File.Replace(..., ignoreMetadataErrors: true)`（.NET 默认） | `D:AI(A;ID;FA;;;1002)` |
| `File.Replace(..., ignoreMetadataErrors: false)` | 同上 |
| `ReplaceFileW(flags=0)` / `ReplaceFileW(REPLACEFILE_IGNORE_MERGE_ERRORS)` | 同上 |

结论：与 merge-error 标志无关。`ReplaceFileW` 的行为可概括为
**「被替换条目的非继承 ACE + 替换条目当前所在目录（私有 staging 目录）的继承 ACE」**：
- 目标 DACL 全部为继承 ACE 时（git 检出的普通文件、`%TEMP%` 里新建的文件），旧 ACE 全部丢弃，
  重新继承只得到 staging 目录那一条 → 只剩 owner-only；
- 目标 DACL 含显式 ACE 时，显式 ACE 保留，再叠加 staging 目录的继承 ACE
  （这正是 #1032/#1026 里 `D:AI(A;;FA;;;SID)(A;ID;FA;;;SID)` 的来源，见
  `2026-10-26-windows-acl-duplicate-ace-false-rejection.md`）。

因此 #1249 是同一个 syscall 行为的第二个分支：那次修的是「显式+继承重复 ACE 被判不等」，
这次是「继承 ACE 被整体替换成 staging 目录的 ACE」。

## 为什么既有测试没抓到
`tests/Longe.LocalStorage.Tests` 的所有用例都跑在 `OwnerOnlyTempDirectory`（protected、单条
owner-only ACE）里；那种目录下 syscall 前后 DACL 归一后恰好相等，`PreserveExisting` 不会失败。
本地 `%TEMP%` 若被外部工具授予了 `Modify` 给额外主体，这些用例反而更早地在
`RequireStableDirectoryAuthority` 处因环境 fail closed（本机 `CodexSandboxUsers` 即如此），
也不会走到发布路径。

## 真因
1. `ShouldApplyExistingPermissionsToStaging` 的 Windows 分支被排除（`&& !isWindows`），
   依据是注释里「Windows staging 保持私有，File.Replace 发布时才继承目标 DACL」的假设；
   该假设只在目标 DACL 含显式 ACE 时近似成立，纯继承目标上不成立。
2. receipt 复核在 **syscall 之后**才发现 DACL 变了，而回滚的 syscall-gap 比对用
   `displacedEntry` 的 DACL 当预期，同样失配 → 回滚被拒（`could not safely roll back` /
   `changed in the rollback syscall gap`），`published` 保持 true → cleanup 不删 displaced，
   非空 staging 目录删除失败 → `.staging-*` 残留，清理失败只被附加到主错误。
3. 后果组合：**内容已替换却报失败**（假失败）、**原文件被扣在 `.staging-*` 里**（污染用户仓库）。

## C# 修复
写入语义按 AGENTS.md「通用 Fs 替换已有文件保留原 DACL」：不是放宽比较，而是**真的把 DACL 保留住**。

1. `WindowsPathSecurity.RestoreDacl(SafeFileHandle, string)`：经 `SetKernelObjectSecurity` 的 DACL 段
   原样写回（不经托管 `SetAccessControl`——它在写入前会重算继承、把继承 ACE 折成显式并追加父目录
   继承 ACE），并按 DACL 自身的保护位显式给出 `PROTECTED`/`UNPROTECTED_DACL_SECURITY_INFORMATION`，
   结果不依赖写回前该 entry 的保护状态。
2. `WindowsPathSecurity.OpenDaclAuthority(string)`：no-follow 打开，只要 `READ_CONTROL | WRITE_DAC`
   （不要 `WRITE_DATA`/`WRITE_OWNER`）。
3. `AtomicFile.RestorePreservedTargetPermissions(...)`：handle 上复核 identity → 写回已验证 DACL →
   复核 DACL 与路径 entry；打开/写入/复核任一失败一律 fail closed。
4. `AtomicFile.WriteAsync` 的 `PreserveExisting` 分支：syscall 后、receipt 之前调用上面的写回，
   让「发布后 DACL == 发布前 DACL」成为**事实**而不是假设。
5. `AtomicFile.ReplaceExisting(..., out LocalEntry publishedEntry)`：syscall 返回后**就地**捕获发布产物；
   `publishedPermissions` 随之成为失败回滚 syscall-gap 的预期 DACL（替换掉「拿 displaced 的 DACL 当预期」
   的旧写法）——回滚不再因为 syscall 改写了 DACL 而被误拒。
6. `RollBackReplacement(...)`：Windows 回滚的 `File.Replace` 之后同样把 displaced 条目的 DACL 写回
   恢复出来的 target，避免「一次失败写入静默丢掉原文件继承来的授权」。

放宽与收紧的边界：
- 真正的权限异常仍 fail closed（写不回、写回后仍不等、发布产物被第三方换走都报错）；
- 语义等价判定（`NormalizeDaclProvenance`）**未改动**，没有为了绕过失败而放宽比较；
- 回滚 gap 的 DACL 预期从「displaced 的 DACL」改成「我们自己最后写定并复核过的 DACL」，
  这是收紧（预期更精确、不再是错误假设），不是放宽。

## 测试
`tests/Longe.LocalStorage.Tests/WindowsInheritedDaclPublicationTests.cs`（5 个 Windows 用例，均在
非受保护、带可继承 ACE 的目录里跑）：

- `PreserveExisting_republishes_the_inherited_target_dacl_on_the_first_write`（#1249 回归）
- `PreserveExisting_repeated_writes_keep_the_inherited_dacl_stable`
- `Failed_publication_rolls_back_the_original_dacl_and_leaves_no_staging`
- `PreserveExisting_still_rejects_a_planted_competitor_in_the_replace_gap`（真异常仍 fail closed）
- `PreserveExisting_refuses_a_target_swapped_after_publication_and_keeps_the_original`

红绿（本机，`dotnet test --filter FullyQualifiedName~WindowsInheritedDaclPublicationTests`）：
- 基线 `9d9aedf89`（另开干净 worktree，只拷入新测试文件）：**3 红 2 绿**，红的三条分别是
  `atomic replace syscall published unexpected target permissions`、
  重复写入失败、以及回滚路径 `ReplaceRollbackFailure`；
- 修复后：**5 绿**。
- 全量 `Longe.LocalStorage.Tests` 红集合与基线逐名一致（34 个唯一名、39 个用例），均为本机
  `%TEMP%` 外部 ACL 引起的既有环境失败，未新增失败。

## Lean 4 形式化模型与证明
模块：`formal/lean/LongeFormal/LocalStorage/PermissionPreservation.lean`

- 状态机：`replaceSyscall`（target 拿 `syscallDacl`、原条目进 `displaced`、staging 目录仍在）→
  `restoreDacl`（写回已验证 DACL）→ `cleanStaging` / `rollback`。
- `syscallDacl` 作为**观测到的事实**建模（上文表格），不推导 `ReplaceFileW` 的内部合并算法。
- 反例（RED）：`old_rule_reports_failure_after_publishing_and_leaves_staging` —— 修复前规则在
  实机输入下输出「失败 + target 已是新内容 + staging 目录仍在」；
  `old_rule_failure_hides_a_completed_publication` 把「假失败」这一现场事实钉住。
- 回归（GREEN）：`new_rule_publishes_with_the_preserved_dacl`、
  `new_rule_published_dacl_is_the_verified_dacl`、
  `new_rule_publishes_an_equivalent_dacl`（发布 DACL 与已验证 DACL 授权等价）、
  `new_rule_success_leaves_no_staging`、`new_rule_success_has_no_primary_error`。
- fail closed 保持：`new_rule_foreign_target_is_rejected`（发布产物被换走绝不成功）、
  `new_rule_foreign_target_keeps_the_original_backup`（失败时不丢原内容）、
  `new_rule_restore_failure_rolls_back_and_cleans`（写不回则回滚成原条目并回收 staging）。
- 不放宽：`new_rule_accepts_everything_old_rule_accepted`（旧规则接受的情形新规则同样发布）。
- 幂等：`restoreDacl_idempotent`；既有收尾：`rollback_leaves_no_staging`、
  `rollback_restores_the_displaced_entry`。
- 门禁：零 `sorry`、零 `native_decide`、零自定义 `axiom`。

## 关联
- issue #1249（本报告）；同一 syscall 行为的另一分支见 #1032 / #1026 与
  `2026-10-26-windows-acl-duplicate-ace-false-rejection.md`。
- 锚点：`formal/lean/anchors/LocalStorage/PermissionPreservation.yaml`。
