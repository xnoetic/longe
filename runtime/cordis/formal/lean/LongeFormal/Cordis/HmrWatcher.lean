/-!
# LongeFormal.Cordis.HmrWatcher —— Cordis.Hmr 热重载 watcher 的对照模型

## 对应 C# 源
- `src/Cordis.Hmr/HotReloadWatcher.cs`（4a0c5c98 之后语义）
  - 事件入口：`OnFileEvent`（1083-1117，`Changed`+`Created` → `_dirty.Add` +
    `_flush.Change(min(debounce, firstDirty+maxQuiet-now))`）、
    `OnDeleted`（1119-1127，`_dirty.Remove` + `TrackOperation UnmountFromWatcherAsync`）、
    `OnRenamed`（1130-1139，`_dirty.Remove` old+new + `TrackOperation RenameFromWatcherAsync`）、
    `OnWatcherError`（1142-1145 → `RequestReconciliation`）。
  - 串行执行点（均持 `_operations` SemaphoreSlim(1,1)）：`FlushAsync`（1156-1206）、
    `UnmountFromWatcherAsync`、`RenameFromWatcherAsync`、`ReconcileAsync`、
    `StartAsync`（262-321）、`ReloadCoreAsync`（351+）、`UnmountCoreAsync`。
  - 关键语义锚点：`UnmountFromWatcherAsync`/`FlushAsync` 的 `File.Exists` 复核
    （Windows `File.Move(tmp,dst,overwrite)` 产生 Deleted+Renamed 对），
    `StartAsync` 里 `failure is null && _mounted.ContainsKey → mounted.Add`，
    否则计入 `failed`（修复后：vanished→unmounted 的 null 不再虚报 mounted）；
    `ReloadCoreAsync`「读失败 ∧ 文件消失 → `UnmountCoreAsync; return null`」。
  - 防抖封顶：`_dirtySinceMs`（本批首个脏事件时刻，`TickCount64`）+ `_maxQuiet`
    ——计时器到点 = `min(末事件+debounce, 首事件+maxQuiet)`，持续抖动不能无限推迟
    （finding hmr-global-debounce）。
  - fence：`Fence`/`ThrowIfFaulted`/`ShouldStopPerFileOperations`。
  - 操作行事实：`PublishFact`（`cordis/hmr-reload` 的 `HotReloadFact`：结局 × 脚本
    代号 × 失败文字）与 `ProjectFailure`（把异常图投影成不含 live 引用的文字串，
    外层阶段在前、内层原因按因果序追加；finding hmr-fact-projection）。

## 测试观测合同（M59 HMR 验收）
- 生产窗口依据 src/Cordis.Hmr/HotReloadWatcher.cs::ReloadCandidateAsync：旧 handle
  dispose 后、replacement apply 完成前仍保留旧 _mounted key。下面独立的
  ReloadObservation 展开此窗口；原 WSys 仍是 op 边界的集合抽象，不承诺连续服务。
- evidence：tests/Cordis.Hmr.Tests/HotReloadReliabilityTests.cs 的
  Reconciliation_completion_waits_for_service_after_mounted_bookkeeping_window 与
  Overflow_error_triggers_reconciliation_converging_to_disk。仅修测试等待合同，
  生产实现不变。操作完成并非成功证明，degraded 结果仍须由终态服务/集合断言拒绝。

## 建模假设
- FSW 事件处理与后台 op 分两层：handler 只改 `_dirty` 并入队闭包；真正的
  mount/unmount 决策发生在 op 执行点（`_operations` 串行）。`queue` 是 FIFO，
  `runOp` 逐个弹队首执行——事件列表的任意选取覆盖一切 handler×op 交错。
- `disk` 只建模「该路径当前是否存在一个 *.cs 源文件」：unmount/reload 边界与
  合并语义只依赖 exists，不依赖内容。op 执行期内磁盘真值不抖动（diskWrite/
  diskDelete/diskRename 只能插在两个 op 之间）——这是抽象，per-entry 读瞬间的
  磁盘抖动窗口由 `ReconcileAsync` 的稳定性复核兜底，记入 findings/hmr-notes.md。
- debounce 不建模时间：`_flush` 何时 fire 是非确定事件 `flushFire`（上近似，
  覆盖一切真实计时交错；一条 `flushFire` 至多入队一个 `FlushAsync`）。
- `ReconcileAsync` 建模为一轮收敛扫描（mount 集对齐 磁盘 ∩ `.cs`），不展开
  `stableFailures` 预算——预算只影响重试轮数，不影响收敛终态。
- `reload` 只记「该路径已挂载」布尔；代数不跟踪（与结论无关）。reload 失败语义
  里「编译失败→保持 last-good」隐含为「不改动 mounted」，「apply 失败→restore」
  隐含为「回到旧挂载」——两者在布尔层面都不改变挂载集归属，只有
  「读失败 ∧ 文件消失→unmount」改变挂载集，已被 exists 判定覆盖。
- `ReloadCandidateAsync` / `RestorePreviousAsync` / `CleanupOwnedAsync` 的失败图
  在事实行模型里抽象为阶段序列（`FailureGraph`）：apply → cleanup/restore。只刻画
  操作行上可区分的阶段顺序，不建模异常类型、消息原文与 pending-cleanup 条目；
  `attemptGeneration` 用常量 `1` 代表「旧版仍有可用代号」。

## 抽象掉的东西
- `_pendingActivation`/`_fencedOutcomes`/`LifecycleCorrelation`/`RetiredArtifactTracker`
  细节、`_inFlightDrained` 排空、异常聚合形状、PendingCleanup 的 dispose 期重试；
  `Report`/observer containment；`ReadWithRetry` 的重试窗口（只保留两个结果分支：
  读失败但文件仍在→保持 last-good；文件消失→unmount）。
- `IsSourceFile` 的大小写差异：本模型 `isSrc` 只刻画 endsWith（Ordinal）；Windows
  的 OrdinalIgnoreCase 匹配差异记入 hmr-notes。
-/

namespace LongeFormal.Cordis.HmrWatcher

abbrev Path := String

/-- `IsSourceFile`（1755-1759）：扩展名 `.cs`。
    注意：`String.endsWith` 走 `Substring` 外部实现，kernel `decide` 无法归约；
    这里用纯 List 运算保持可判定性。 -/
def isSrc (p : Path) : Bool := p.toList.reverse.take 3 == "sc.".toList

def ins (p : Path) (xs : List Path) : List Path :=
  if p ∈ xs then xs else p :: xs

def rem (p : Path) (xs : List Path) : List Path := xs.filter (· ≠ p)

/-- 后台 op 闭包（`TrackOperation` 入队的单位；全部串行于 `_operations`）。 -/
inductive Op where
  | flush                -- `FlushAsync`
  | unmountW (p : Path)  -- `UnmountFromWatcherAsync(p)`
  | renameW (a b : Path) -- `RenameFromWatcherAsync(a,b)`
  | reconcile            -- `ReconcileAsync` 一轮收敛
  deriving DecidableEq, Repr

/-- watcher 簿记状态 + 磁盘真值。 -/
structure WSys where
  disk     : List Path   -- 磁盘上现存的 *.cs 源
  mounted  : List Path   -- `_mounted.Keys`
  dirty    : List Path   -- `_dirty`（HashSet，无重复）
  queue    : List Op     -- 已接受的后台 op（FIFO）
  faulted  : Bool        -- `_faulted ≠ null`
  disposed : Bool        -- `_disposed ≠ 0`
  backlog  : Nat := 0    -- 本批 dirty 挂账的已推迟次数（`_dirtySinceMs`+`_maxQuiet` 封顶）
  deriving Repr

/-- 挂账窗口封顶的事件抽象：`_maxQuiet = 8×debounce` 默认配额下，本批脏事件
    最多推迟约 8 个 debounce 窗口——以「第 `flushCap` 个 postpone 事件到来时
    强制入队 flush」刻画「计时器在 firstDirty+maxQuiet 必然触发」。 -/
def flushCap : Nat := 8

/-- 单个 op 的执行语义（已过 `_operations` 串行点）。
    四个后台 op 入口均先查 `disposed||faulted`：`FlushAsync` 1126、
    `UnmountFromWatcherAsync` 1178、`RenameFromWatcherAsync` 1208、
    `ReconcileAsync` 循环内 `ShouldStopPerFileOperations` 1507。 -/
def execOp (s : WSys) (op : Op) : WSys :=
  if s.disposed || s.faulted then s
  else match op with
  | .flush =>
      -- `files=_dirty.ToArray(); _dirty.Clear(); _dirtySinceMs=0`；逐文件 exists 判定
      { s with dirty := [], backlog := 0, mounted :=
          s.dirty.foldl (fun m p => if p ∈ s.disk then ins p m else rem p m) s.mounted }
  | .unmountW p =>
      -- 1183-1190：`File.Exists` 复核——存在则按变更 reload（保住 last-good 换代）
      if p ∈ s.disk then { s with mounted := ins p s.mounted }
      else { s with mounted := rem p s.mounted }
  | .renameW a b =>
      -- 1216 先卸 old；1223-1229 再「IsSourceFile && File.Exists」挂 new
      let m := rem a s.mounted
      if isSrc b && b ∈ s.disk then { s with mounted := ins b m }
      else { s with mounted := m }
  | .reconcile =>
      -- reconcile 顺带清空 dirty（挂账窗口随之复位）
      let diskCs := s.disk.filter isSrc
      { s with dirty := [], backlog := 0, mounted :=
          diskCs.foldl (fun m p => ins p m) (s.mounted.filter (fun m => m ∈ diskCs)) }

/-- 事件与磁盘侧动作。 -/
inductive Ev where
  | fswChanged (p : Path)    -- `Changed`/`Created` 事件处理（含 `_flush.Change` 上膛）
  | fswDeleted (p : Path)    -- `Deleted` 事件处理
  | fswRenamed (a b : Path)  -- `Renamed` 事件处理
  | fswError                 -- `Error` 事件 → `RequestReconciliation`
  | diskWrite (p : Path)     -- 物理写/建：p 成为现存 *.cs
  | diskDelete (p : Path)    -- 物理删除
  | diskRename (a b : Path)  -- 物理改名 a→b（b 覆盖旧内容）
  | flushFire                -- `_flush` 计时器触发 → `TrackOperation(FlushAsync)`
  | runOp                    -- `_operations` 放行队首 op
  | fence                    -- `CheckRetainedContexts`/cleanup-integrity → `_faulted`
  | dispose                  -- `DisposeAsync` 关门
  deriving Repr

/-- 一步迁移。 -/
def step (s : WSys) : Ev → WSys
  | .fswChanged p =>
      -- 1083-1117：先查 disposed；`_dirty.Add` + 计时器上膛。
      -- 挂账窗口自本批首个脏事件起算：第 `flushCap` 次推迟到达时计时器已触顶
      -- （firstDirty+maxQuiet），强制入队 flush——持续抖动不能饿死同批文件。
      if s.disposed then s
      else
        let backlog := if s.dirty.isEmpty then 1 else s.backlog + 1
        let s := { s with dirty := ins p s.dirty, backlog := backlog }
        if backlog ≥ flushCap then { s with queue := s.queue ++ [.flush] } else s
  | .fswDeleted p =>
      -- 1086-1092：`_dirty.Remove` + 入队 unmountW（TrackOperation 在 dispose 后被拒）
      let s := { s with dirty := rem p s.dirty }
      if s.disposed then s else { s with queue := s.queue ++ [.unmountW p] }
  | .fswRenamed a b =>
      -- 1097-1104：old/new 均从 dirty 摘除 + 入队 renameW
      let s := { s with dirty := rem a (rem b s.dirty) }
      if s.disposed then s else { s with queue := s.queue ++ [.renameW a b] }
  | .fswError =>
      -- 1517-1522：`_reconciliationRequested` 置位并入队一轮 reconcile
      if s.disposed then s else { s with queue := s.queue ++ [.reconcile] }
  | .diskWrite p => { s with disk := ins p s.disk }
  | .diskDelete p => { s with disk := rem p s.disk }
  | .diskRename a b => { s with disk := ins b (rem a s.disk) }
  | .flushFire =>
      if s.disposed then s else { s with queue := s.queue ++ [.flush] }
  | .runOp =>
      match s.queue with
      | [] => s
      | op :: rest => execOp { s with queue := rest } op
  | .fence => { s with faulted := true }
  | .dispose => { s with disposed := true, dirty := [], queue := [], backlog := 0 }

def emptyWSys : WSys :=
  { disk := [], mounted := [], dirty := [], queue := [], faulted := false, disposed := false }

def run (evs : List Ev) (s : WSys := emptyWSys) : WSys := evs.foldl step s

/-- `Snapshot().Converged`（230-233 简化版）：dirty/queue 全空。 -/
def converged (s : WSys) : Bool := s.dirty.isEmpty && s.queue.isEmpty

-- ---------------------------------------------------------------------------
-- 基础引理
-- ---------------------------------------------------------------------------

/-- `ins` 的成员刻画。 -/
theorem mem_ins (x p : Path) (xs : List Path) :
    x ∈ ins p xs ↔ x = p ∨ x ∈ xs := by
  unfold ins
  by_cases hp : p ∈ xs
  · simp only [hp, ite_true]
    constructor
    · intro h; exact Or.inr h
    · rintro (h | h)
      · subst h; exact hp
      · exact h
  · simp only [hp, ite_false, List.mem_cons]

/-- `rem` 的成员刻画。 -/
theorem mem_rem (x p : Path) (xs : List Path) :
    x ∈ rem p xs ↔ x ∈ xs ∧ x ≠ p := by
  unfold rem
  rw [List.mem_filter]
  constructor
  · rintro ⟨hx, hxp⟩
    exact ⟨hx, fun h => by subst h; simp at hxp⟩
  · rintro ⟨hx, hne⟩
    exact ⟨hx, by simp [hne]⟩

/-- `ins` 折叠的成员刻画。 -/
theorem mem_foldl_ins (xs s0 : List Path) (x : Path) :
    x ∈ xs.foldl (fun m p => ins p m) s0 ↔ x ∈ xs ∨ x ∈ s0 := by
  induction xs generalizing s0 with
  | nil => simp
  | cons p xs ih =>
      simp only [List.foldl_cons, ih, List.mem_cons, mem_ins]
      constructor
      · rintro (h | h)
        · exact Or.inl (Or.inr h)
        · rcases h with rfl | h
          · exact Or.inl (Or.inl rfl)
          · exact Or.inr h
      · rintro (h | h)
        · rcases h with rfl | h
          · exact Or.inr (Or.inl rfl)
          · exact Or.inl h
        · exact Or.inr (Or.inr h)

-- ---------------------------------------------------------------------------
-- 基本语义钉：unmount/reload 触发边界
-- ---------------------------------------------------------------------------

/-- **Deleted 复核**：`Deleted` 事件的执行点按 `File.Exists` 判定——文件仍在
    （Windows `File.Move(tmp,dst,overwrite)` 的 Deleted+Renamed 对里 dst 已重建），
    op 走 reload 路径而非 unmount，last-good 不丢（1183-1190）。 -/
theorem deleted_recheck_preserves_lastgood (s : WSys) (p : Path)
    (hf : s.faulted = false) (hd : s.disposed = false)
    (he : p ∈ s.disk) :
    p ∈ (execOp s (.unmountW p)).mounted := by
  simp [execOp, hf, hd, he, mem_ins]

/-- 文件真的消失 → unmount（`UnmountCoreAsync` 路径）。 -/
theorem deleted_missing_unmounts (s : WSys) (p : Path)
    (hf : s.faulted = false) (hd : s.disposed = false)
    (he : p ∉ s.disk) :
    p ∉ (execOp s (.unmountW p)).mounted := by
  simp [execOp, hf, hd, he, mem_rem]

/-- Flush 对 dirty 条目用同一 `File.Exists` 规则判定（1147-1154）。 -/
theorem flush_exists_rule (s : WSys) (p : Path)
    (hf : s.faulted = false) (hd : s.disposed = false)
    (hdirt : s.dirty = [p]) (he : p ∈ s.disk) :
    p ∈ (execOp s .flush).mounted := by
  simp [execOp, hf, hd, hdirt, he, mem_ins]

theorem flush_missing_unmounts (s : WSys) (p : Path)
    (hf : s.faulted = false) (hd : s.disposed = false)
    (hdirt : s.dirty = [p]) (he : p ∉ s.disk) :
    p ∉ (execOp s .flush).mounted := by
  simp [execOp, hf, hd, hdirt, he, mem_rem]

/-- **对照实验**：若没有 `File.Exists` 复核（Deleted 直接 unmount），
    `File.Move(tmp,dst,overwrite)` 的 Deleted(dst) 会卸掉已重建的 dst → 丢 last-good。
    这正是 C# 注释（1180-1182）所记录的缺陷形态；`deleted_recheck_preserves_lastgood`
    证明复核封堵了它。 -/
def execOpNoRecheck (s : WSys) (op : Op) : WSys :=
  if s.disposed || s.faulted then s
  else match op with
  | .unmountW p => { s with mounted := rem p s.mounted }
  | _ => execOp s op

def stepNoRecheck (s : WSys) (e : Ev) : WSys :=
  match e with
  | .runOp =>
      match s.queue with
      | [] => s
      | op :: rest => execOpNoRecheck { s with queue := rest } op
  | _ => step s e

def runNoRecheck (evs : List Ev) (s : WSys := emptyWSys) : WSys := evs.foldl stepNoRecheck s

/-- 反例：无复核时「dst 仍在磁盘」但 Deleted 事件把它卸载——last-good 丢失。 -/
theorem norecheck_loses_lastgood :
    let s0 : WSys := { disk := ["dst.cs"], mounted := ["dst.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := runNoRecheck [.fswDeleted "dst.cs", .runOp] s0
    "dst.cs" ∈ s.disk ∧ "dst.cs" ∉ s.mounted := by decide

/-- 同一事件序列在当前实现（复核）下保住挂载。 -/
theorem recheck_keeps_lastgood :
    let s0 : WSys := { disk := ["dst.cs"], mounted := ["dst.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswDeleted "dst.cs", .runOp] s0
    "dst.cs" ∈ s.disk ∧ "dst.cs" ∈ s.mounted := by decide

-- ---------------------------------------------------------------------------
-- Windows File.Move(tmp,dst,overwrite) 事件对：Deleted(dst) + Renamed(tmp→dst)
-- ---------------------------------------------------------------------------

/-- 完整场景：tmp/dst 均为 *.cs，dst 已挂载；File.Move 落盘 + Deleted(dst) +
    Renamed(tmp→dst) 两个事件 + 两个 op 执行 → dst 仍挂载，tmp 不挂载，收敛。
    注：dst 在语义上被「换代两次」（两个 op 各自触发一次 reload）——挂载集不变，
    但每对 move 产生双倍编译/挂载周期；该性能侧记写入 findings/hmr-notes.md。 -/
theorem move_overwrite_pair_converges :
    let s0 : WSys := { disk := ["tmp.cs", "dst.cs"], mounted := ["dst.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.diskRename "tmp.cs" "dst.cs",        -- 物理：tmp→dst（dst 内容被覆盖）
                  .fswDeleted "dst.cs",                 -- 事件 1：Deleted(dst)
                  .fswRenamed "tmp.cs" "dst.cs",        -- 事件 2：Renamed(tmp→dst)
                  .runOp, .runOp] s0
    "dst.cs" ∈ s.mounted ∧ "tmp.cs" ∉ s.mounted ∧ converged s = true := by decide

/-- 交换两个后台 op 的执行序也收敛（队列序可调时结果不变）。 -/
theorem move_pair_op_order_immaterial :
    let s0 : WSys := { disk := ["tmp.cs", "dst.cs"], mounted := ["dst.cs"], dirty := [],
                       queue := [.renameW "tmp.cs" "dst.cs", .unmountW "dst.cs"],
                       faulted := false, disposed := false }
    let s := run [.runOp, .runOp] s0
    "dst.cs" ∈ s.mounted ∧ "tmp.cs" ∉ s.mounted := by decide

-- ---------------------------------------------------------------------------
-- 去抖/批处理合并语义
-- ---------------------------------------------------------------------------

/-- 同一路径的多次 Changed 合并为一条 dirty（`_dirty` 是 HashSet）：flush 一次即可。 -/
theorem changed_events_merge :
    let s0 : WSys := { disk := ["a.cs"], mounted := [], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswChanged "a.cs", .fswChanged "a.cs", .fswChanged "a.cs"] s0
    s.dirty = ["a.cs"] := by decide

/-- 合并仍是全局的：不同路径共享一个 `_dirty` 与一个 `_flush` 计时器；
    changed 只挂 dirty，不区分 per-file 计时器（`flushCap` 封顶在下一个定理）。 -/
theorem dirty_is_global_set :
    let s0 : WSys := { disk := ["a.cs", "b.cs"], mounted := [], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswChanged "a.cs", .fswChanged "b.cs", .fswChanged "a.cs"] s0
    s.dirty = ["b.cs", "a.cs"] := by decide

/-- **全局防抖饥饿已封顶（修复 hmr-global-debounce）**：`a.cs` 持续抖动把推迟计数
    推过 `flushCap` → 计时器触顶强制入队 `flush`；后到的 `b.cs` 随本批一起被
    flush 收敛挂载（旧实现下 `b.cs` 会被无限饿死）。 -/
theorem flapping_cannot_starve_flush :
    let s0 : WSys := { disk := ["a.cs", "b.cs"], mounted := [], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let flap := (List.replicate (flushCap - 1) (Ev.fswChanged "a.cs")) ++
                [Ev.fswChanged "b.cs", Ev.fswChanged "a.cs"]
    let s := run flap s0
    Op.flush ∈ s.queue ∧
    "b.cs" ∈ (run [.runOp] s).mounted ∧ "a.cs" ∈ (run [.runOp] s).mounted := by decide

/-- 钉住的行为（`Delete_after_change_does_not_reload_the_missing_file`）：
    写入后进 dirty、flush 未发前删除 → Deleted 摘掉 dirty 条目，unmount op 收敛为空。 -/
theorem change_then_delete_skips_reload :
    let s0 : WSys := { disk := ["a.cs"], mounted := ["a.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswChanged "a.cs",        -- 写入后变更进 dirty
                  .diskDelete "a.cs",        -- 物理删除
                  .fswDeleted "a.cs",        -- Deleted：摘 dirty + 入队 unmountW
                  .runOp,                    -- unmountW：exists=false → unmount
                  .flushFire, .runOp] s0     -- 残响 flush：dirty 已空，无副作用
    "a.cs" ∉ s.mounted ∧ converged s = true := by decide

/-- 事件 handler 交错换序（Deleted 先处理、滞后 Changed 后处理）仍收敛：
    dirty 残留 → flush 复核 exists → unmount。 -/
theorem reordered_handlers_still_converge :
    let s0 : WSys := { disk := [], mounted := ["a.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswDeleted "a.cs",        -- Deleted handler 先跑（文件已删）
                  .fswChanged "a.cs",        -- 滞后 Changed handler → dirty 回挂
                  .runOp,                    -- unmountW：exists=false → unmount
                  .flushFire, .runOp] s0     -- flush：exists=false → unmount（幂等）
    "a.cs" ∉ s.mounted ∧ converged s = true := by decide

/-- 删后重建：Deleted 的 op 复核到 exists → 走 reload，last-good 直接换代。 -/
theorem delete_recreate_reloads_not_unmounts :
    let s0 : WSys := { disk := ["a.cs"], mounted := ["a.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswDeleted "a.cs", .runOp] s0
    "a.cs" ∈ s.mounted := by decide

-- ---------------------------------------------------------------------------
-- rename 边界
-- ---------------------------------------------------------------------------

/-- `Rename_away_from_cs_unmounts_without_reloading_the_new_path`：
    old 卸掉，new 非 .cs 不装。 -/
theorem rename_away_unmounts :
    let s0 : WSys := { disk := ["counter.txt"], mounted := ["a.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswRenamed "a.cs" "counter.txt", .runOp] s0
    "a.cs" ∉ s.mounted ∧ "counter.txt" ∉ s.mounted := by decide

/-- rename 到现存 .cs：卸 old、装 new（`IsSourceFile && File.Exists` 两门）。 -/
theorem rename_onto_cs_reloads :
    let s0 : WSys := { disk := ["b.cs"], mounted := ["a.cs"], dirty := [],
                       queue := [], faulted := false, disposed := false }
    let s := run [.fswRenamed "a.cs" "b.cs", .runOp] s0
    "a.cs" ∉ s.mounted ∧ "b.cs" ∈ s.mounted := by decide

-- ---------------------------------------------------------------------------
-- fence / reconcile / converge
-- ---------------------------------------------------------------------------

/-- fence 之后后台 op 一律被拒执行（`IsFaulted` 门）——挂载集冻结。 -/
theorem fence_freezes_mounted (s : WSys)
    (hf : s.faulted = true) (op : Op) :
    (execOp s op).mounted = s.mounted := by
  simp [execOp, hf]

/-- `ins`/`rem` 折叠：reconcile 一轮收敛的完整刻画 = 挂载集 ↔ 磁盘 ∩ .cs
    （对应 C# 1291-1383 的「unmount missing + 逐磁盘文件 reload」两段）。 -/
theorem reconcile_mounted_iff (s : WSys) (x : Path)
    (hf : s.faulted = false) (hd : s.disposed = false) :
    x ∈ (execOp s .reconcile).mounted ↔ x ∈ s.disk ∧ isSrc x = true := by
  simp only [execOp, hf, hd, Bool.false_or]
  show x ∈ List.foldl (fun m p => ins p m)
        (s.mounted.filter (fun m => m ∈ s.disk.filter isSrc))
        (s.disk.filter isSrc) ↔ _
  rw [mem_foldl_ins]
  constructor
  · intro h
    rcases h with h | h
    · exact List.mem_filter.mp h
    · -- x ∈ mounted.filter (·∈diskCs) → x ∈ diskCs
      have hm := (List.mem_filter.mp h).1
      have hc := (List.mem_filter.mp h).2
      have hc' : x ∈ s.disk.filter isSrc := of_decide_eq_true hc
      exact List.mem_filter.mp hc'
  · rintro ⟨hdx, hx⟩
    exact Or.inl (List.mem_filter.mpr ⟨hdx, hx⟩)

/-- reconcile 顺带清空 dirty（1280）。 -/
theorem reconcile_clears_dirty (s : WSys)
    (hf : s.faulted = false) (hd : s.disposed = false) :
    (execOp s .reconcile).dirty = [] := by
  simp [execOp, hf, hd]

-- ---------------------------------------------------------------------------
-- StartAsync 的三态簿记（修复后：以「是否仍挂载」记账，而非 null 返回值）
-- ---------------------------------------------------------------------------

/-- `ReloadCoreAsync` 结果的三态：`null` 仍承载两个语义——「成功换代」与
    「读失败 ∧ 文件已消失 → `UnmountCoreAsync; return null`」。修复后差异
    在记账端：`StartAsync` 以 `_mounted.ContainsKey` 复核，null 不再合流。 -/
inductive ReloadRet where
  | ok         -- 成功换代（return null，仍在挂载集内）
  | unmounted  -- 文件消失 → UnmountCoreAsync → return null（已从挂载集摘除）
  | failed     -- 非空异常（编译失败 / 读失败但文件仍在 / apply 失败未恢复等）
  deriving DecidableEq, Repr

/-- `StartAsync` 的簿记（292-306）：`failure is null && _mounted.ContainsKey`
    才进 `MountedFiles`；`unmounted` 的 null 落到 `FailedFiles`。 -/
def startAcc (report failed mounted : List Path) (p : Path) (r : ReloadRet) :
    List Path × List Path × List Path :=
  match r with
  | .ok        => (ins p report, failed, ins p mounted)
  | .unmounted => (report, ins p failed, mounted)
  | .failed    => (report, ins p failed, mounted)

/-- 反例已封堵（修复 hmr-start-misreport）：vanished 文件计入 `FailedFiles`，
    不再进 `MountedFiles`，`FullyMounted` 随之为 false。 -/
theorem start_vanished_counts_failed_not_mounted :
    let (report, failed, mounted) := startAcc [] [] [] "gone.cs" .unmounted
    "gone.cs" ∉ report ∧ "gone.cs" ∈ failed ∧ "gone.cs" ∉ mounted := by decide

-- ---------------------------------------------------------------------------
-- 测试观测窗口：簿记、服务与操作完成必须分别观察。
-- ---------------------------------------------------------------------------

/-- 已有成功挂载开始 replacement，最后允许健康或 degraded 完成。
    仅刻画一个操作内的观测顺序，不模拟 FSW 后续独立操作。 -/
inductive ReloadPhase where
  | initialHealthy | retiringOld | applyingNew | healthyCompleted | degradedCompleted
  deriving DecidableEq, Repr

structure ReloadObservation where
  bookkeeping : Bool
  serviceVisible : Bool
  operationCompleted : Bool
  deriving Repr

/-- retiring/applying 阶段旧 key 保留，但服务已撤；degraded 完成不保证服务。
    degraded 保留 key 是允许的失败分支，不宣称所有 degraded 结果都相同。 -/
def observeReload : ReloadPhase → ReloadObservation
  | .initialHealthy => ⟨true, true, false⟩
  | .retiringOld => ⟨true, false, false⟩
  | .applyingNew => ⟨true, false, false⟩
  | .healthyCompleted => ⟨true, true, true⟩
  | .degradedCompleted => ⟨true, false, true⟩

/-- 修复前测试以文件集合含 key 放行。 -/
def oldObservationGate (p : ReloadPhase) : Bool := (observeReload p).bookkeeping

/-- 修复后先等待原操作结束，再执行独立的服务/集合断言。 -/
def completionObservationGate (p : ReloadPhase) : Bool := (observeReload p).operationCompleted

-- 可归约的旧规则最小反例：true，false，false。
#eval let s := observeReload .applyingNew
      (oldObservationGate .applyingNew, s.serviceVisible, s.operationCompleted)

/-- 旧等待规则在真实 replacement apply 屏障处过早放行。 -/
theorem bookkeeping_gate_admits_missing_service :
    oldObservationGate .applyingNew = true ∧
    (observeReload .applyingNew).serviceVisible = false ∧
    completionObservationGate .applyingNew = false := by decide

/-- 完成屏障排除所有未完成阶段，包括旧 key 可见但服务已撤的窗口。 -/
theorem completion_gate_excludes_inflight (p : ReloadPhase)
    (h : p = .initialHealthy ∨ p = .retiringOld ∨ p = .applyingNew) :
    completionObservationGate p = false := by
  rcases h with rfl | rfl | rfl <;> rfl

/-- 健康完成后终态服务断言成立；没有将单纯 completion 当作健康。 -/
theorem healthy_completion_exposes_service :
    completionObservationGate .healthyCompleted = true ∧
    (observeReload .healthyCompleted).serviceVisible = true := by decide

/-- degraded 完成仍可无服务，最终 Require 断言不可省略。 -/
theorem completed_degraded_can_lack_service :
    completionObservationGate .degradedCompleted = true ∧
    (observeReload .degradedCompleted).serviceVisible = false := by decide

/-- 完成屏障与服务断言合取只接受健康完成，拒绝窗口和 degraded 终态。 -/
theorem completed_service_assertion_accepts_only_healthy (p : ReloadPhase) :
    (completionObservationGate p = true ∧ (observeReload p).serviceVisible = true) ↔
      p = .healthyCompleted := by
  cases p <;> simp [completionObservationGate, observeReload]

-- ---------------------------------------------------------------------------
-- Reload facts：失败图投影（`PublishFact` / `ProjectFailure`）与隔离恢复
-- ---------------------------------------------------------------------------

/-- 一次换代尝试的脚本代号（`CompiledScript.Generation`）。 -/
abbrev ScriptGeneration := Nat

/-- 失败图里的阶段标签；顺序即异常图的因果顺序（外层阶段在前）。 -/
inductive FailureStage where
  | apply | cleanup | restore
  deriving DecidableEq, Repr

/-- `Exception` 图的抽象：每个节点一条 `Message`。 -/
structure FailureGraph where
  stages : List FailureStage
  deriving DecidableEq, Repr

/-- 事实里的结局（`HotReloadOutcome` 的相关子集）。 -/
inductive FactOutcome where
  | restoredLastGood | applyFailed
  deriving DecidableEq, Repr

/-- 投影规则：修复前只取顶层 `Message`，修复后取整张异常图。 -/
inductive FailureProjection where
  | outerOnly | withCauses
  deriving DecidableEq, Repr

def projectFailure : FailureProjection → FailureGraph → List FailureStage
  | .outerOnly, g => g.stages.take 1
  | .withCauses, g => g.stages

/-- 一次换代尝试：失败图 + 旧版是否恢复成功。 -/
structure ReloadAttempt where
  graph : FailureGraph
  restored : Bool
  deriving DecidableEq, Repr

def attemptOutcome (a : ReloadAttempt) : FactOutcome :=
  if a.restored then .restoredLastGood else .applyFailed

/-- 事实里的脚本代号：只有恢复成功时才有可用版本（旧版）；隔离即无可用代号。 -/
def attemptGeneration (a : ReloadAttempt) : Option ScriptGeneration :=
  if a.restored then some 1 else none

/-- 操作行看到的投影：结局 × 代号 × 失败文字。 -/
def factRow (rule : FailureProjection) (a : ReloadAttempt) :
    FactOutcome × Option ScriptGeneration × List FailureStage :=
  (attemptOutcome a, attemptGeneration a, projectFailure rule a.graph)

-- 三种真实形状：候选 apply 失败后旧版恢复成功、候选清理失败被隔离、旧版恢复失败。
def plainRestored : ReloadAttempt := ⟨⟨[.apply]⟩, true⟩
def cleanupFenced : ReloadAttempt := ⟨⟨[.apply, .cleanup]⟩, false⟩
def restoreFailed : ReloadAttempt := ⟨⟨[.apply, .restore]⟩, false⟩

/-- **修复前反例**：候选清理失败（脚本被隔离、需定向清理）与旧版恢复失败在
    操作行上逐字段相同——`failure.Message` 只写顶层 `PluginApplyException`，
    两个内层阶段都丢了。 -/
theorem outer_only_collapses_cleanup_and_restore :
    factRow .outerOnly cleanupFenced = factRow .outerOnly restoreFailed := by decide

/-- 修复后：同结局同代号下，清理失败与恢复失败不再合流。 -/
theorem with_causes_separates_cleanup_and_restore :
    factRow .withCauses cleanupFenced ≠ factRow .withCauses restoreFailed := by decide

/-- 修复后一般性质：投影保留整张失败图，故任意两次尝试只要行相同就完全同形
    —— 没有任何内层阶段被丢掉。 -/
theorem with_causes_row_injective (a b : ReloadAttempt)
    (h : factRow .withCauses a = factRow .withCauses b) : a = b := by
  obtain ⟨ga, ra⟩ := a
  obtain ⟨gb, rb⟩ := b
  have hg : ga = gb := by
    have hstages := congrArg (fun r => r.snd.snd) h
    simp only [factRow, projectFailure] at hstages
    obtain ⟨sa⟩ := ga
    obtain ⟨sb⟩ := gb
    simpa using hstages
  have ho := congrArg (fun r => r.fst) h
  have hr : ra = rb := by
    cases ra <;> cases rb <;> simp [factRow, projectFailure, attemptOutcome] at ho ⊢
  subst hg
  subst hr
  rfl

/-- 恢复成功行才带可用脚本代号（旧版）。 -/
theorem restored_row_has_generation (g : FailureGraph) :
    (factRow .withCauses ⟨g, true⟩).2.1 = some 1 := by
  simp [factRow, attemptGeneration]

/-- 隔离行（清理未完成、旧版没恢复）不向操作者宣称任何可用脚本代号。 -/
theorem fenced_row_has_no_generation (g : FailureGraph) :
    (factRow .withCauses ⟨g, false⟩).2.1 = none := by
  simp [factRow, attemptGeneration]

/-- fence 之后每个后台 op 都是恒等：`_faulted` 门让被隔离的脚本既不重新 mount,
    也不挪动挂载集（C# `ThrowIfFaulted` + `IsFaulted` 早退）。 -/
theorem fenced_ops_are_noops (s : WSys) (hf : s.faulted = true) (op : Op) :
    execOp s op = s := by
  simp [execOp, hf]

end LongeFormal.Cordis.HmrWatcher
