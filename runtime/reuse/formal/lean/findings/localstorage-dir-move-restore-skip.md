状态：fixed（src/Longe.LocalStorage/AtomicDirectory.cs：基线 InspectBound 移入 try；回归测试 Baseline_inspect_failure_after_move_still_enters_restore_path）

# localstorage-dir-move-restore-skip — `AtomicDirectory.MoveVerifiedAsync` 在 try 外做首个 `InspectBound`，抛错时整体跳过 no-replace 恢复

## Severity
Medium（并发/故障窗口内的契约违背：注释承诺「失败时 no-replace 恢复」，此路径下恢复根本不执行）

## C# location
- `src/Longe.LocalStorage/AtomicDirectory.cs` 36-56：

  ```csharp
  using var moved = parent.QuarantineEntryNoReplace(Path.GetFileName(source), source,
      Path.GetFileName(destination), destination, destinationParent)
      ?? throw new IOException("Directory destination is occupied; no entry was replaced.");
  var actualMoved = moved.InspectBound();      // 第 39 行：在 try 之外
  try
  {
      if (!sourceIdentity.Entry.SameObject(moved.InspectBound()))   // 第 42 行：try 内
          throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged, ...);
      await verifyContent(destination, cancellation).ConfigureAwait(false);
      ...
  }
  catch (Exception failure)
  {
      try { ... moved.RestoreNoReplace(Path.GetFileName(source), source, parent) ... }
      catch (Exception restore) { failure.Data["Longe.LocalStorage.DirectoryRestoreFailure"] = restore; }
      throw;
  }
  ```

- `src/Longe.LocalStorage/AtomicPublicationDirectory.cs` 252-264 `InspectBound`：
  ```csharp
  var atName = InspectName();            // parent/name 的即时 stat
  var opened = InspectHandle();          // Linux O_PATH / Windows entry handle 的 stat
  if (opened is not null && !opened.SameObject(atName))
      throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged, ...);
  return opened ?? atName;
  ```

## 缺陷机制
`QuarantineEntryNoReplace` 返回非 null 时，source 目录**已经**经 no-replace rename 落到
destination 名下（线性化点已过）。此后「失败即恢复」的语义完全依赖 try/catch 包住的所有检查。
但捕获 restore 基线 `actualMoved` 的 `moved.InspectBound()` 被放在 try **之外**：

- Linux/Windows 上 `InspectBound` 在「name 所指 entry ≠ entry handle 所指对象」时抛
  `IdentityChanged`；`InspectName` 本身的 I/O 失败也会上抛。
- 该处抛出的异常**不被** `catch (Exception failure)` 捕获（它在 try 块之外），于是
  `RestoreNoReplace` 一次都不会执行，`failure.Data["Longe.LocalStorage.DirectoryRestoreFailure"]`
  也不会被填充——对外表现为「移动失败」，对内物理状态是「move 已提交且未经任何验证」：
  source 名空缺、destination 名持有未验证 entry（可能是原目录，也可能是同 euid 竞争者在
  两次检查之间换上去的诱饵）。
- 对比同一个调用 `moved.InspectBound()`：落在第 42 行（try 内）抛错会正常进入 catch
  并尝试 restore。**同一次 inspect 失败，因为行号不同而得到「恢复」或「裸奔」两种结局**。

交错时间线（Linux，same-euid 竞争者，威胁模型内——destination 是调用方可预测的语义目标，
不属于「随机 quarantine namespace」豁免）：

| t | 本线程 | 竞争者（同 euid） |
|---|--------|-------------------|
| 1 | `QuarantineEntryNoReplace`：source→destination rename 已提交 | |
| 2 | | rename destination→attacker_stash；把诱饵放到 destination 名 |
| 3 | `moved.InspectBound()`：`atName`（诱饵）≠ `opened`（O_PATH 原对象）→ 抛 IdentityChanged | |
| 4 | 异常直接离开函数：**不执行** `RestoreNoReplace`；destination 名下是诱饵或原目录（未验证），source 名空缺 | |

对照组（`AtomicFile.cs` 的 PublishExisting）：post-syscall `Inspect`（730 行）抛错
**在** try 内 → `catch replaceFailure` → 按 displacedCandidates 恢复 —— 设计上就是要
兜住「syscall 已提交、复核失败」这条路的；`MoveVerifiedAsync` 把同样的检查漏到了 catch 外。

## Lean model / counterexample
`LongeFormal/LocalStorage/AtomicPublish.lean` §2：

```lean
theorem line39_failure_skips_restore :
    moveVerified false true true = .committedUnverified ∧   -- 39 行失败：不恢复
    moveVerified true false true  = .restored               -- 42 行失败：恢复
```

`#eval`/`decide` 判定通过。`moveVerified` 的三个入参分别对应
「39 行 InspectBound 成功」「try 内复核通过」「RestoreNoReplace 返回 true」。

## xunit 复现草稿
需要 OwnerOnlyPathTestHooks 类的注入点；`AtomicDirectory.MoveVerifiedAsync` 有
`beforeMove` hook，但 39 行失败点目前没有钩子。可在 `MoveVerifiedAsync(source, identity, destination, verifyContent, ct, beforeMove)` 的 `beforeMove` 回调里：

```csharp
// beforeMove 在 quarantine 之前触发；竞争窗口在 quarantine 返回与 InspectBound 之间。
// 用 FileSystemWatcher/轮询在 destination 名出现后立刻 rename 走它并放诱饵，
// 断言：MoveVerifiedAsync 抛出 IdentityChanged，
//       且 source 名下不存在 entry（未恢复）、
//       destination 名下仍是诱饵（未验证内容也被保留）。
// 对照：把同样的竞争放在 verifyContent 内 → 断言 source 名被 no-replace 恢复。
```

## Confidence
High（缺陷机制由源码结构直接确认：39 行位于 try 外是事实；
Linux/Windows 上 `InspectBound` 的 throw 分支在
`AtomicPublicationDirectory.cs` 258-262 逐行可见。残留不确定性只在触发窗口的宽窄，
不影响缺陷存在性。）
