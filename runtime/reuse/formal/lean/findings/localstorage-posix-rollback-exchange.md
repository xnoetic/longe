状态：fixed（提交 d8b430e4，测试 Posix_rollback_exchange_preserves_a_winner_swapped_into_the_exchange_gap）— POSIX 回滚改为有界换回循环：每次 Exchange 后复核 staging 槽位，winner 被挤入时换回 target 保住其已提交公开名并如实失败（上限 MaxRollbackExchangeRecovery=4）。

# localstorage-posix-rollback-exchange — POSIX 回滚用无条件 `Exchange`，syscall gap 里抢占 target 的 winner 被改名挤走

## Severity
Medium（winner 的文件对象不被删/覆盖，但它在 `target` 名上的已提交发布被撤销——
「rollback 不覆盖 winner」在名字维度被破坏；窗口很窄）

## C# location
- `src/Longe.LocalStorage/AtomicFile.cs` 1226-1323 `RollBackReplacement`（POSIX 分支）：

  ```csharp
  var publishedAtRollback = targetParentAuthority.Inspect(targetName);   // 复核 1
  PathSecurity.Require(publishedAtRollback, LocalEntryKind.RegularFile, target);
  if (!publishedEntry.SameObject(publishedAtRollback) || ...) throw ...;

  var displacedAtRollback = displacedParentAuthority.Inspect(displacedName); // 复核 2
  if (!displacedEntry.SameObject(displacedAtRollback) || ...) throw ...;

  ...
  AtomicPublicationDirectory.Exchange(          // POSIX: renameat2(RENAME_EXCHANGE)
      displacedParentAuthority, displacedName, displaced,
      targetParentAuthority, targetName, target);   // 无条件互换，不校验 inode
  ```

- `src/Longe.LocalStorage/AtomicFile.cs` 906-961（catch 中的分支选择）：
  `stagingAtPublish.SameObject(targetAfterFailure) && displacedIsExpected` →
  进入 `RollBackReplacement`；竞争者若在 catch 的事后 inspect 之前抢占，
  走 `else if (published) IdentityChanged` —— 但事后 inspect 与
  `RollBackReplacement` 内部的两次 `Inspect` 之间、以及它们与 `Exchange` 之间，
  都没有任何机制阻止 target 名再易主。

## 缺陷机制
回滚链上的所有判定都是 **look-then-act**：先后做了 target/ displaced 的
SameObject/SamePermissions 复核，随后发起 `Exchange`。`Exchange`（renameat2
`RENAME_EXCHANGE`）本身不接受 expected-inode 条件——POSIX 不存在这个原语
（`RestoreNoReplace` 注释 268-271 明确承认这一点，但只把它归为「quarantine
namespace 篡改」的豁免；这里受影响的是 **target 公开名**一侧）。

交错时间线（same-euid 竞争者，target 名是它正当的写入目标）：

| t | 本线程 | 竞争者（同 euid） |
|---|--------|-------------------|
| 1 | `Exchange(staging↔target)` 成功：target=ours(S)，slot=old(O) | |
| 2 | post-syscall 复核或 receipt 校验失败 → 进入 catch → 判定 `target==S && displaced==O` → 选择 `RollBackReplacement` | |
| 3 | 回滚内 `Inspect(targetName)` == S、`Inspect(displacedName)` == O，全部通过 | |
| 4 | | `rename(winner, target)`：POSIX rename 无条件覆盖 → target=W（对竞争者而言这是一次已提交的合法发布） |
| 5 | `Exchange(displaced↔target)`：**无条件**互换 → target=O，slot（staging 名下）=W | |
| 6 | 收尾 `Inspect(targetName)` == O →「回滚成功」；cleanup `DeleteFileIfOwned(staging, stagingIdentity)` 看到 W≠S → 跳过删除 → W 的 inode 孤悬在私有 staging 目录（0700）里 | |

结局：竞争者以为发布成功（rename 已提交），但它的文件被从 `target` 名上摘除、
挪进调用方私有的随机 staging 目录；target 名显示「未发生任何发布」。
这违反回滚的 preserve-winner 语义（同文件 906-921 分支刻意在 receipt 已变更时
保留 winner——说明设计者认可「target winner 不可动」这一约束，但
`RollBackReplacement` 的无条件 exchange 在 gap 里把它破坏了）。

Windows 无此问题：`File.Replace` 的 rollback 走 backup+`MoveFileNoReplace` 两步，
且 no-replace 失败会如实暴露；回滚路径上每次 move 都复核 expected identity。

## Lean model / counterexample
`LongeFormal/LocalStorage/AtomicPublish.lean` §1：

```lean
theorem rollback_exchange_evicts_winner (ours old winner : Nat) :
    let observed  : PairState := ⟨some ours,   some old⟩   -- 复核观测：放行
    let committed : PairState := ⟨some winner, some old⟩   -- syscall 瞬间真值
    observed.target = some ours ∧
    (exchange committed).target = some old ∧      -- displaced 被恢复
    (exchange committed).slot  = some winner      -- winner 被改到 staging 槽
```

`decide`/`rfl` 判定通过。该反例不是模型臆造：POSIX 无 inode-conditional rename，
因此 observed→committed 的 gap 无法从源码侧封闭，只能靠窗口极窄来缓解。

## xunit 复现草稿
在 `AtomicFileTestHooks` 注入点（代码里已有 `BeforeRollback`/`BeforePublicationSyscall`/
`AfterPublicationSyscallBeforeReceipt`）：

```csharp
// 触发 rollback：让 Expectation.Existing 的 receipt 后复核失败（例如 hook 改内容）。
// 在 BeforeRollback hook 里（它位于复核 1 之前）起后台任务轮询：
//   一旦 displacedAtRollback 复核完成（再用一个 hook 或时序探针），
//   立刻 rename 一个竞争文件到 target —— 抢在 Exchange 之前。
// 断言：Exchange 完成后 target==old entry；
//       staging 目录下出现非 stagingIdentity 的 winner 文件；
//       竞争者的 rename 已返回成功但其发布被撤销。
```

## Confidence
Medium。机制在源码中逐行可见（两次 Inspect 复核后接无条件 Exchange），
且 C# 注释只豁免了「helper quarantine namespace」的 same-euid 篡改，
没有豁免 target 名侧。但也可辩护为「POSIX 无法封闭的固有残余窗口」——
若以威胁模型豁免口径看，可降级为 notes 条目；这里按「rollback 覆盖 winner
的名字性后果」列为 finding。
