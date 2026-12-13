/-!
# LongeFormal.Cordis.HmrCoordinator —— Cordis.Hmr 协调器与 ConfigWatch 的对照模型

## 对应 C# 源
- `src/Cordis.Hmr/HotReloadCoordinator.cs`（冻结源 sha256
  `7b0d070c6e794b215fd0571533087758398e30c6b075f41d8e44604d69079123`）。
  下列生产成员与 `anchors/Cordis/HmrCoordinator.yaml` 一一对应（逐条登记）：
  - `RunExclusiveAsync(Func<CancellationToken, Task>, CancellationToken)`（43-49）与
    `RunExclusiveAsync<T>(Func<CancellationToken, Task<T>>, CancellationToken)`（52-58）：
    公共入口，均转发 `EnqueueAsync`。
  - `EnqueueAsync(Func<CancellationToken, Task>, CancellationToken)`（107-116，非泛型转发）
    与 `EnqueueAsync<T>(Func<CancellationToken, Task<T>>, CancellationToken)`（107-138）：
    `_executing` 门拒嵌套（110-114）；`_tail` 上 `ContinueWith+Unwrap` 接龙串行化；
    `_disposed` 时返回 faulted task。
  - `ExecuteAsync<T>`（140-161）：`_executing.Value = true` 包裹 op，finally 复位。
  - `DisposeAsync`（163-172）：置 `_disposed`、逐个 watch dispose、`await _tail`
    （faulted op 被 swallow 续接吸收，排空不抛）。
  - `WatchConfigAsync`（66-88）：登记 watch 后 `watch.Start(parent)`；观察不建目录。
  - `RaiseFileEventForTesting`（92-105）：测试缝，向当前唯一 watch 的文件级 handler
    注入受控事件。
  - `ConfigWatch.Start(string)`（199-203）：记录 parent 后调 `Arm()`——初始武装。
  - `ConfigWatch.Arm`（214-255）：`_gate` 内「复算 → dedup（`SpecEquals`）→ `BuildChain`
    → 先建后撤换上 → 复算」循环（至多 8 轮）。`BuildChain` 对计算与构造之间的目录
    删除竞态抛出的 `ArgumentException`/`IOException` 一律 catch 后 `continue` 重算
    ——不再向事件线程逃逸（finding hmr-arm-race）。**`Arm` 本身不 `Schedule`**：
    调度只来自 `OnChainEvent`。
  - `ConfigWatch.ComputeChain(string, string)`（261-304）：链覆盖 `parent` 的全部现存
    祖先目录——文件系统根到最深现存前缀，每级 watcher 监视链上的下一段名；最深级在
    父目录存在时监视文件名，否则监视第一个缺失段。**任意一级的删除都是其父级
    watcher 的 `Deleted` 事件**（finding hmr-arm-root-dead 的结构性修复）。
  - `ConfigWatch.BuildChain(List<(string Dir, string Name)>)`（312-343）：不设 `Filter`
    （重命名按新名过滤会漏「改名离开」），handler 手工匹配新/旧名；每级订阅
    `Created`/`Changed`/`Deleted`/`Renamed`——`Deleted` 已订阅（finding
    hmr-config-delete-silent）。
  - `ConfigWatch.OnChainEvent(string, bool, FileSystemEventArgs)`（345-368）：名匹配后
    先过测试缝 `ChainEventFilterForTesting`（353），再按 `fileLevel` 分派：文件级只
    `Schedule`，段级 `Arm()+Schedule()`。
  - `ConfigWatch.Schedule()`（387-396）：`_timer.Change(debounce)` 防抖 + 测试缝
    `ScheduleHookForTesting`（394）。模型把「已调度、未入队」抽象成 `pending : Bool`。
  - `ConfigWatch.QueueRefresh()`（398-426）：`RunExclusiveAsync` 入队 refresh、
    `RefreshQueuedHookForTesting`；已 dispose 时 `ObjectDisposedException` 静默返回（#406）。
  - `ConfigWatch.DisposeAsync()`（428-459）：置 disposed、拆链与计时器、**取消 CTS**、
    `await _last`（陈旧失败不重抛，#416）——取消门就是 `cancel` 事件。
  - 换表先建后撤：新链全部 enable 后才释放旧链，无死窗；每轮末尾的复算把
    「间隙内出现/消失的段」收进下一轮武装（finding hmr-arm-gap）。

## 测试缝（`internal`，仅 `tests/Cordis.Hmr.Tests/HmrCoordinatorFindingsTests.cs` 使用）
这四个缝本身不建模（锚点里按 `out-of-scope-with-assumption` 登记），只建模它们在
`Arm`/`OnChainEvent`/`Schedule` 上的可观察后果：
- `ArmSwapHookForTesting`（27，`Arm` 内 218）：每轮复算后、建新链前同步回调。
- `RefreshQueuedHookForTesting`（31，`QueueRefresh` 内 409）：refresh 入队后回调。
- `ScheduleHookForTesting`（34，`Schedule` 内 394）：每次 `Schedule` 请求同步回调。
- `ChainEventFilterForTesting`（37，`OnChainEvent` 内 353）：返回 false 的**外部 FSW
  通知**在 `Arm`/`Schedule` 之前丢弃（注释即写明「仅测试隔离迟到祖先事件」）。
- `RaiseFileEventForTesting`（92-105 / 371-376）：向文件级 handler 注入受控事件，
  复用 `OnChainEvent` 同一路径，不触碰磁盘。

## 建模假设
- 目录路径 = 段序列 `Seg = List String`；`dirs` 为现存目录集合（文件不在
  `dirs`；`file` 只以路径形式出现）。
- 武装面 = `armed : List (Seg × String)`，元素 `(D, n)` 表示「在目录 `D` 上
  的非递归 watcher，只关心名为 `n` 的直接子项」。`computeChain` 保证：
  `armed[i].1 = parent.take i`、`armed` 顶端 watcher 总是挂在 `[]`（文件系统根，
  不可删除）——逐级向上永有事件源。
- 换表：`armBegin`（复算 + dedup，旧链保持存活）与 `armEnd`（新链 enable 完、
  换下、**按现状复算收束**）两事件。间隙内的目录变化对在建新链不可见——
  用 `armed`（旧链）判定间隙可见性是安全的下近似：收束时 `armed` 总是等于
  当前 `computeChain`，漏掉的中间态由复算追回。
- refresh：`Schedule` → `pending := true`（计时器只有一个，幂等）；
  `timerFire` → 入队 refresh job（id=0）；`execOp` 执行时 `cancelled` 则丢弃。
  job 失败被 swallow 续接吞掉，`tail` 后续 job 仍执行。
- 嵌套拒绝（107-138 `_executing` 门）：op 体内调用 `RunExclusiveAsync` → 拒
  （`execOpNested` 事件显式给出「op 执行中尝试入队」这一交错）。
- **fixture 输入受限**：真实回归 `Config_file_delete_schedules_a_refresh` 的路径是
  `_dir/cfg/app.yml`——`WatchConfigAsync` 之前只建好 `_dir/cfg` 并写入
  `_dir/cfg/app.yml`（单一祖先段 `cfg`）。因此 `fixtureWatch` 取 `dirs = [["cfg"]]`、
  `file = ["cfg", "app.yml"]`，初始链两条 watcher：`[] → cfg`（段级）与
  `cfg → app.yml`（文件级）。fixture 期间的外部通知只有两类被纳入这一受限输入：
  目标文件级 `Deleted`（断言驱动）与迟到的段级 `Changed`（`ancestorChanged ["cfg"]`，
  `fileLevel=false`，被测试缝丢弃）。**抽象注意**：实测的迟到通知来自多个祖先
  （`cfg`、trial root、`data/Temp` 等，多条计数），模型把它们**折叠成单个
  `ancestorChanged` 输入**——这是抽象，不是观测到了 `cfg` 段的重复事件。模型里
  `s0`/`gapConverged` 这类多段路径（如 `cfg/a/b/app.yml`）只是**模型自身的一般
  嵌套例子**，不是源码事实。
- **过滤缝的等价性只限 fixture 输入域**：`testFilter`（对应
  `ChainEventFilterForTesting`）只描述 fixture 允许的那两类通知——目标文件级
  `Deleted` 与迟到段级 `ancestorChanged`。`fileWrite`、`dirAppear`、`dirVanish` 等
  其它输入**不在本 fixture 受限输入与等价性声明内**（模型保留它们只是为了描述一般
  路径，并不声称 C# 过滤缝对它们的行为）。同理，`runFiltered_eq_run_of_kept` /
  `run_filtered_control_events_eq_run` 是**模型自身**的性质（"没被丢弃的事就交给同一个
  `step`"），不是对 C# 过滤缝全输入域的断言。
- `ScheduleHookForTesting` 的计数、`RefreshQueuedHookForTesting`、
  `RaiseFileEventForTesting` 的返回值与注入事件的同步副作用都不建模：模型只用
  `pending`/`refreshes`/`armed` 三个可观察量代理「初始 Arm 不调度」「受控 `Deleted`
  与真实 `Deleted` 走同一路径」。

## 抽象掉的东西
- `_last`/`_gate`/`ObjectDisposedException` 捕获细节、`TaskCompletionSource`、
  `TimeProvider` 时间、`_watches` 多 watch（每 watch 独立状态机，建模单个）、
  `file` 在一次 watch 内的变化（`WatchConfigAsync` 按调用固定）、换表次数
  上限（8）——上界只防止路径级抖动的死循环，不影响收束性论证。
- 测试缝的同步副作用（`ScheduleHook` 计数、`deletedSeen` TCS 完成、注入事件的
  返回值）、`_timer.Change` 的防抖重置、BCL 通知的条数与投递顺序：模型只保留
  「哪条通知被丢弃、哪条进入 `step`」。
-/

namespace LongeFormal.Cordis.HmrCoordinator

abbrev Seg := List String

/-- `file` 的父目录（`Path.GetDirectoryName`）。 -/
def Seg.parent (p : Seg) : Seg := p.dropLast
/-- 末段名（`Path.GetFileName` / MissingSegment filter 值）。 -/
def Seg.leaf (p : Seg) : String := p.getLast?.getD "?"

/-- coordinator + 单个 ConfigWatch 的簿记状态。 -/
structure CSys where
  dirs      : List Seg               -- 现存目录
  file      : Seg                    -- 被 watch 的配置文件（末段 = 文件名）
  armed     : List (Seg × String)    -- 武装链：每个已存在祖先一个 (watcherDir → 监视名)
  swapping  : Bool                   -- Arm 换表进行中（旧链仍存活，先建后撤）
  tail      : List Nat               -- `_tail` 链上的 job id（refresh 用特殊 id 0）
  ran       : List Nat               -- 实际执行了的 op 序
  failed    : List Nat               -- 抛出异常的 op（被 swallow，不阻断后续）
  executing : Bool                   -- `_executing` AsyncLocal
  rejected  : List Nat               -- 嵌套/已 dispose 被拒的入队
  cancelled : Bool                   -- watch CTS 已取消
  disposed  : Bool                   -- coordinator disposed
  pending   : Bool                   -- 已调度未入队的 refresh（`Schedule` 幂等）
  refreshes : Nat                    -- 已实际执行的 refresh 数
  deriving Repr, DecidableEq

def insS (x : Seg) (xs : List Seg) : List Seg := if x ∈ xs then xs else x :: xs

/-- `computeArm` 的段走查：沿 `parent` 逐段下钻，停在首个缺失段之前——
    返回 `(最长现存前缀 root, 最深级监视名)`：root==parent → 文件名；
    否则第一个缺失段（`MissingSegment`）。 -/
def computeArm (dirs : List Seg) (file : Seg) : Seg × String :=
  let parent := file.parent
  let rec walk (pre : Seg) : List String → Seg
    | [] => pre
    | h :: t =>
        let nxt := pre ++ [h]
        if nxt ∈ dirs then walk nxt t else pre
  let root := walk [] parent
  if root == parent then (root, file.leaf)
  else (root, (parent.drop root.length).head?.getD "?")

/-- `ComputeChain`（234-263）：最深现存前缀 `root`；链 = `parent` 的前缀
    `parent.take i`（i ∈ [0, root.length]），第 i 级 watcher 监视
    `parent[i]`（i==root.length 且 root==parent 时为 `file.leaf`——
    `parent.getD i file.leaf` 恰好统一这两种情形：最深级监视文件名或
    第一个缺失段）。第 0 级是文件系统根监视顶层段：逐级向上永有事件源。 -/
def computeChain (dirs : List Seg) (file : Seg) : List (Seg × String) :=
  let parent := file.parent
  let root := (computeArm dirs file).1
  (List.range (root.length + 1)).map fun i =>
    (parent.take i, parent.getD i file.leaf)

/-- 事件可见性：`armed` 链上任一级 watcher 的 `(watchDir, watchedName)` 命中。
    换表期间旧链仍存活（先建后撤），不再有死窗。 -/
def visible (s : CSys) (child : Seg) : Bool :=
  s.armed.any (fun (d, n) => child.parent == d && child.leaf == n)

/-- `Arm` 前半（201-206）：复算链；与现状相同则不动；不同则进入换表。
    旧链在新链全部 enable 前保持存活（先建后撤），`swapping` 只标记「正在换」。 -/
def armBegin (s : CSys) : CSys :=
  if computeChain s.dirs s.file == s.armed then s
  else { s with swapping := true }

/-- `OnChainEvent`（318-345）：命中链上监视名（Renamed 旧名同判）→
    文件级（最深级监视文件名）只 `Schedule`；段级 `Arm()+Schedule()`。 -/
def onChainEv (s : CSys) (child : Seg) : CSys :=
  let fileLevel := child.parent == s.file.parent && child.leaf == s.file.leaf
  let s := if fileLevel then s else armBegin s
  { s with pending := true }

/-- 换表收束（216-224）：新链换上后按现状复算——`for` 循环把「间隙内漂移」
    收进下一轮，收束时 `armed` 恒等于当前 `computeChain`。构造/enable 竞态
    失败已在循环内 catch 并向上退到现存祖先，不会逃逸到事件线程。 -/
def armEnd (s : CSys) : CSys :=
  if !s.swapping then s
  else { s with armed := computeChain s.dirs s.file, swapping := false }

inductive Ev where
  | dirAppear (d : Seg)      -- 物理：`mkdir d`
  | dirVanish (d : Seg)      -- 物理：删目录 `d`（连同子树）
  | fileWrite                -- 物理：写 `file`（可见 → Schedule）
  | fileDelete               -- 物理：删 `file`（`Deleted` 已订阅 → 可见 → Schedule）
  | ancestorChanged (d : Seg)
                             -- 外部：Arm 后 BCL 对刚创建祖先段的段级 Changed（fileLevel=false）
  | armEndEv                 -- 换表收束
  | timerFire                -- `Schedule` 计时器触发 → `QueueRefresh`
  | execOp (fails : Bool)    -- `_tail` 摘首执行（fails=op 抛出，被吞）
  | execOpNested (id : Nat) (fails : Bool)
                             -- 摘首执行，且该 op 体内嵌套调 `RunExclusiveAsync id`
  | enqueue (id : Nat)       -- 外部 `RunExclusiveAsync(id)`
  | cancel                   -- `ConfigWatch.DisposeAsync` 取消 CTS
  | dispose                  -- coordinator `DisposeAsync`
  deriving Repr

def step (s : CSys) : Ev → CSys
  | .dirAppear d =>
      let s := { s with dirs := insS d s.dirs }
      if visible s d then onChainEv s d else s
  | .dirVanish d =>
      -- 链上每一级都被其父级 watcher 监视（含 `Deleted`）：段删除对父级
      -- 可见 → Arm+Schedule 回退武装；旧实现不订阅 Deleted，根删除即死表。
      let s := { s with dirs := s.dirs.filter (fun x => x ≠ d && !d.isPrefixOf x) }
      if visible s d then onChainEv s d else s
  | .fileWrite =>
      if visible s s.file then { s with pending := true } else s
  | .fileDelete =>
      -- `Deleted` 已订阅：删除与写入对称——可见 → Schedule。
      if visible s s.file then { s with pending := true } else s
  | .ancestorChanged d =>
      -- 外部段级 Changed（不是 Arm 合成）：命中已武装祖先链 → Arm+Schedule。
      if visible s d then onChainEv s d else s
  | .armEndEv => armEnd s
  | .timerFire =>
      if s.pending && !s.disposed then
        { s with tail := s.tail ++ [0], pending := false }
      else s
  | .execOp fails =>
      match s.tail with
      | [] => s
      | id :: rest =>
          let skip := id == 0 && s.cancelled          -- 取消门
          { s with tail := rest,
                   ran := if skip then s.ran else s.ran ++ [id],
                   failed := if fails then s.failed ++ [id] else s.failed,
                   refreshes := if id == 0 && !skip then s.refreshes + 1 else s.refreshes }
  | .execOpNested nid fails =>
      match s.tail with
      | [] => s
      | id :: rest =>
          -- op 体在 `_executing=true` 流内调 RunExclusiveAsync → 107-138 拒绝
          let skip := id == 0 && s.cancelled
          { s with tail := rest,
                   ran := if skip then s.ran else s.ran ++ [id],
                   failed := if fails then s.failed ++ [id] else s.failed,
                   rejected := s.rejected ++ [nid],
                   refreshes := if id == 0 && !skip then s.refreshes + 1 else s.refreshes }
  | .enqueue id =>
      if s.executing || s.disposed then { s with rejected := s.rejected ++ [id] }
      else { s with tail := s.tail ++ [id] }
  | .cancel => { s with cancelled := true }
  | .dispose => { s with disposed := true, cancelled := true, tail := [] }

def run (evs : List Ev) (s : CSys) : CSys := evs.foldl step s

/-- 外部 FSW 通知里被测试缝丢弃的那一类：初始 `Arm` 之后 BCL 对刚创建祖先段迟到
    投递的段级 `Changed`（`fileLevel=false`）。注意这是**通知**分类，不是物理状态分类。 -/
def isLateAncestorNotification : Ev → Bool
  | .ancestorChanged _ => true
  | _ => false

/-- 测试观察隔离（C# `ChainEventFilterForTesting`，353）：事件缝在 `OnChainEvent`
    内、`Arm`/`Schedule` 之前丢弃**外部 FSW 通知**——只丢迟到的祖先段级 `Changed`，
    目标文件级 `Deleted` 放行。其余事件（`armEndEv`/`timerFire`/`execOp`/`enqueue`/
    `cancel`/`dispose` 等控制事件与 `dirAppear`/`dirVanish` 等物理目录变化）在这一模型
    里根本不属于该缝的输入域，因此不经事件缝。**等价性只限 fixture 允许的两类通知**
    （文件级 `Deleted` + 迟到段级 `ancestorChanged`），不是对 C# 过滤缝全输入域的声明。 -/
def testFilter : Ev → Bool
  | .ancestorChanged _ => false
  | _ => true

/-- 在本模型的输入域里，过滤缝丢弃的事件恰好就是迟到的祖先段级通知（模型性质）。 -/
theorem testFilter_eq (e : Ev) : testFilter e = !isLateAncestorNotification e := by
  cases e <;> rfl

/-- 保留事件原样交给 `step`：过滤缝不建第二套状态机。 -/
def runFiltered (evs : List Ev) (s : CSys) : CSys :=
  evs.foldl (fun s e => if testFilter e then step s e else s) s

/-- 未被丢弃的事件序列上 `runFiltered` 与 `run` 逐字相同——本模型里过滤缝只摘通知，
    且对未被摘的事件复用同一个 `step`（不建平行状态机）。这是模型自身的性质：
    "没被丢弃的事就交给 `step`"，不是对 C# 过滤缝全输入域的断言。 -/
theorem runFiltered_eq_run_of_kept :
    ∀ (evs : List Ev) (s : CSys), (∀ e ∈ evs, testFilter e = true) →
      runFiltered evs s = run evs s
  | [], s, _ => rfl
  | e :: rest, s, h => by
      have he : testFilter e = true := h e (by simp)
      have hrest : ∀ x ∈ rest, testFilter x = true := fun x hx => h x (by simp [hx])
      simp only [runFiltered, run, List.foldl_cons, he, ite_true]
      exact runFiltered_eq_run_of_kept rest (step s e) hrest

/-- 初始 watch：`WatchConfigAsync` 装配后的第一次 `Arm`（直接收束到链）。 -/
def initWatch (dirs : List Seg) (file : Seg) : CSys :=
  { dirs := dirs, file := file, armed := computeChain dirs file,
    swapping := false,
    tail := [], ran := [], failed := [], executing := false, rejected := [],
    cancelled := false, disposed := false, pending := false, refreshes := 0 }

/-- watch `cfg/a/b/app.yml`，现存目录只有 `cfg`：初始链 `[([],cfg), (cfg,a)]`
    ——文件系统根监视 `cfg` 段，`cfg` 监视缺失段 `a`。 -/
def s0 : CSys := initWatch [["cfg"]] ["cfg", "a", "b", "app.yml"]

-- ---------------------------------------------------------------------------
-- 武装机：正常下钻 / 间隙收束 / 根删除复活 / 构造竞态回退
-- ---------------------------------------------------------------------------

/-- 链式不变量：`armed` 首级总是文件系统根 `[]`——顶端 watcher 永不因目录
    删除失源，逐级向下总有事件源兜底（旧实现单 watcher 的 watched-root
    删除即失联正是缺这条性质）。 -/
theorem armed_chain_starts_at_fs_root :
    s0.armed.head? = some ([], "cfg") := by decide

/-- 正常下钻到叶子 + 文件写 → refresh 真正执行。 -/
theorem arm_descends_and_refreshes :
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,        -- → 链 + (cfg/a → b)
                  .dirAppear ["cfg", "a", "b"], .armEndEv,  -- → 链 + (cfg/a/b → app.yml)
                  .fileWrite, .timerFire, .execOp false] s0
    s.armed.getLast? = some (["cfg", "a", "b"], "app.yml") ∧
    s.refreshes = 1 ∧ s.ran = [0] := by decide

/-- 中间段事件进入换表（swapping），旧链保持存活；该次 `Schedule` 已挂 pending。 -/
theorem arm_partial_descent_swaps :
    let s := run [.dirAppear ["cfg", "a"]] s0
    s.swapping = true ∧ s.pending = true ∧
    s.armed = [([], "cfg"), (["cfg"], "a")] := by decide

/-- **间隙不再卡死（修复 hmr-arm-gap）**：`b` 的创建落在 `a` 换表间隙里 →
    对旧链不可见（下近似建模）；但收束时 `armed` 复算为当前 `computeChain`，
    `cfg/a/b` 已被收编——武装直达叶子，无需外部段事件自愈。 -/
def gapConverged : CSys :=
  run [.dirAppear ["cfg", "a"], .dirAppear ["cfg", "a", "b"], .armEndEv] s0

theorem arm_gap_converges_to_leaf :
    gapConverged.armed.getLast? = some (["cfg", "a", "b"], "app.yml") ∧
    gapConverged.swapping = false := by decide

/-- 出清早期调度后，叶子武装下写入立即可见并兑现 refresh——间隙丢段
    不再存在（旧实现此处写入不可见，refresh 永久失联）。 -/
theorem gap_write_now_refreshes :
    let drained := run [.timerFire, .execOp false] gapConverged   -- refreshes=1
    (run [.fileWrite, .timerFire, .execOp false] drained).refreshes = 2 := by decide

/-- **根删除可复活（修复 hmr-arm-root-dead）**：删 `cfg/a` → 其父级 watcher
    `cfg→a` 收到 `a` 的 `Deleted` → 回退武装到 `cfg` 级；目录重建逐级下钻，
    写入再次兑现 refresh。旧实现单 watcher 死亡后无任何事件源，永久失联。 -/
theorem armed_root_delete_recovers :
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,
                  .dirAppear ["cfg", "a", "b"], .armEndEv] s0      -- 叶子武装
    let s := run [.timerFire, .execOp false] s                      -- 出清（refreshes=1）
    let s := run [.dirVanish ["cfg", "a"], .armEndEv] s             -- 根删 → Deleted 可见 → 回退 cfg|a
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,
                  .dirAppear ["cfg", "a", "b"], .armEndEv] s        -- 重建逐级下钻
    let s := run [.fileWrite, .timerFire, .execOp false] s
    s.armed.getLast? = some (["cfg", "a", "b"], "app.yml") ∧ s.refreshes = 2 := by decide

/-- **构造竞态回退（修复 hmr-arm-race）**：换表间隙里 root 被删 → `BuildChain`
    的构造/enable 失败被 catch，向上退到现存祖先重算——收束后武装合法，
    异常不再向事件线程逃逸（`crashed` 状态随修复一并移除）。 -/
theorem arm_ctor_race_converges_at_ancestor :
    let s := run [.dirAppear ["cfg", "a"],       -- armBegin → swapping（目标含 cfg/a）
                  .dirVanish ["cfg", "a"],        -- 间隙内 root 被删；旧链上 Deleted 仍可见
                  .armEndEv] s0
    s.armed = [([], "cfg"), (["cfg"], "a")] ∧ s.swapping = false := by decide

/-- **删除不再静默（修复 hmr-config-delete-silent）**：`Deleted` 已订阅——叶子
    武装下 `fileDelete` 与 `fileWrite` 对称，都调度刷新。 -/
theorem file_delete_schedules_like_write :
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,
                  .dirAppear ["cfg", "a", "b"], .armEndEv,
                  .timerFire] s0   -- 叶子武装且 pending 已排空
    (run [.fileDelete] s).pending = true ∧
    (run [.fileWrite] s).pending = true := by decide

-- ---------------------------------------------------------------------------
-- `_tail` 串行队列 / 嵌套拒绝 / 取消
-- ---------------------------------------------------------------------------

/-- fixture 对齐的初始态：源码回归 `Config_file_delete_schedules_a_refresh` 的路径是
    `_dir/cfg/app.yml`，`WatchConfigAsync` 之前就建好 `_dir/cfg` 并写入该文件，
    第一次 `Arm` 直接得到两条 watcher 的链（pending/refreshes 均为 0）。 -/
def fixtureWatch : CSys :=
  initWatch [["cfg"]] ["cfg", "app.yml"]

/-- **初始 Arm 本身不调度（回归）**：`initWatch` 只收束 watcher 链，pending/refreshes 均为 0。 -/
theorem arm_alone_does_not_schedule :
    s0.pending = false ∧ s0.refreshes = 0 := by
  constructor <;> decide

/-- 源码 fixture 的初始武装就是「根 → `cfg` 段」+「`cfg` → `app.yml` 文件级」。 -/
theorem fixture_arm_matches_source_path :
    fixtureWatch.armed = [([], "cfg"), (["cfg"], "app.yml")] := by decide

/-- 叶子目录既存（fixture 受限输入）时同样：`Arm` 不调度。 -/
theorem fixture_arm_alone_does_not_schedule :
    fixtureWatch.pending = false ∧ fixtureWatch.refreshes = 0 := by
  constructor <;> decide

/-- 模型内过滤判定：控制事件与物理目录变化在这条缝的输入域之外，过滤谓词对它们是 true
    （模型定位，不是对 C# 全输入域的声明）。 -/
theorem test_filter_keeps_control_events :
    testFilter .armEndEv = true ∧ testFilter .timerFire = true ∧
    testFilter (.execOp false) = true ∧ testFilter (.enqueue 1) = true ∧
    testFilter (.dirVanish ["cfg", "a"]) = true ∧
    testFilter .fileDelete = true := by
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> rfl

/-- 模型内性质：控制事件序列上 `runFiltered` 与 `run` 完全一致（过滤缝不是平行状态机）。 -/
theorem run_filtered_control_events_eq_run (s : CSys) :
    runFiltered [.armEndEv, .timerFire, .execOp false] s =
      run [.armEndEv, .timerFire, .execOp false] s :=
  runFiltered_eq_run_of_kept _ s (by
    intro e he
    simp only [List.mem_cons, List.not_mem_nil, or_false] at he
    rcases he with rfl | rfl | rfl <;> rfl)

/-- **Arm 转移不可能合成刷新（一般形式）**：`armBegin`/`armEnd` 均保持 `pending`，
    调度只能来自外部链事件。 -/
theorem arm_transitions_do_not_schedule (s : CSys) :
    (armBegin s).pending = s.pending ∧ (armEnd s).pending = s.pending := by
  constructor
  · unfold armBegin
    split <;> rfl
  · unfold armEnd
    split <;> rfl

/-- **旧 fixture 观察假设的反例**：初始 Arm 后没有文件级删除，也不等于「无外部事件」——
    Windows 在 Arm 后为刚建立的祖先段投递段级 `Changed`（实测多条、来自多个祖先，
    模型将其**折叠成单个 `ancestorChanged` 输入**；这是抽象，不是观测到了 `cfg` 段的
    重复事件），会 `Arm`+`Schedule` 并兑现一次 refresh（旧断言「删除前 refreshes==0」
    因此以 Expected 0 / Actual 3 失败）。 -/
theorem old_fixture_quiet_after_arm_assumption_counterexample :
    (run [.ancestorChanged ["cfg"]] fixtureWatch).pending = true
      ∧ (run [.ancestorChanged ["cfg"], .timerFire, .execOp false]
          fixtureWatch).refreshes = 1 := by
  constructor <;> decide

/-- 测试过滤隔离：迟到的段级 `Changed` 被丢弃，既不调度也不改武装。 -/
theorem test_filter_drops_ancestor_changed :
    let s := runFiltered [.ancestorChanged ["cfg"], .ancestorChanged ["cfg"]] fixtureWatch
    s.pending = false ∧ s.armed = fixtureWatch.armed ∧ s.refreshes = 0 := by
  decide

/-- 测试过滤隔离：目标文件级 `Deleted` 仍可调度并兑现 refresh（0 → 1）。 -/
theorem test_filter_keeps_target_file_delete :
    (runFiltered [.fileDelete, .timerFire, .execOp false] fixtureWatch).refreshes = 1 := by
  decide

/-- 被断言的 refresh 只能由真实 `Deleted` 驱动：同样过滤、无删除时 0 → 0。 -/
theorem test_filter_without_delete_does_not_refresh :
    (runFiltered [.timerFire, .execOp false] fixtureWatch).refreshes = 0 := by
  decide

/-- 入队顺序 = 执行顺序（`ContinueWith` 接龙）：三个 op 按 FIFO 运行。 -/
theorem enqueue_serial_fifo :
    let s := run [.enqueue 1, .enqueue 2, .enqueue 3,
                  .execOp false, .execOp false, .execOp false] s0
    s.ran = [1, 2, 3] := by decide

/-- op 抛出被 swallow 续接吞掉，不阻断后续 op（`Faulted_refresh_...` 族语义）。 -/
theorem faulted_op_tail_continues :
    let s := run [.enqueue 1, .enqueue 2,
                  .execOp true, .execOp false] s0
    s.ran = [1, 2] ∧ s.failed = [1] := by decide

/-- 嵌套 `RunExclusiveAsync` 被拒（107-138 `_executing` 门）：op 体内的入队
    不进入 `_tail`。 -/
theorem nested_enqueue_rejected :
    let s := { s0 with tail := [7] }
    let s := run [.execOpNested 9 false] s
    s.ran = [7] ∧ s.rejected = [9] ∧ s.tail = [] := by decide

/-- 取消后 refresh job 丢弃（取消门）：不执行、不计数。 -/
theorem cancel_drops_refresh :
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,
                  .dirAppear ["cfg", "a", "b"], .armEndEv] s0
    let s := run [.fileWrite, .timerFire, .cancel, .execOp false] s
    s.ran = [] ∧ s.refreshes = 0 := by decide

/-- `Schedule` 幂等：计时器只有一个，连续调度只留一个 pending → 入队一个 refresh。 -/
theorem schedule_idempotent :
    let s := run [.dirAppear ["cfg", "a"], .armEndEv,
                  .dirAppear ["cfg", "a", "b"], .armEndEv] s0   -- 叶子武装
    let s := run [.fileWrite, .fileWrite, .fileWrite] s          -- 连续调度
    let s := run [.timerFire] s
    s.tail = [0] := by decide

end LongeFormal.Cordis.HmrCoordinator
