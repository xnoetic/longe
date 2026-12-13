/- # Cordis.Supervision HostShutdownSignals — POSIX 关停信号订阅与继承 SIG_IGN 重取（#1010）

## 1. 对应 C# 源文件与成员锚点
- `src/Cordis.Supervision/HostShutdownSignals.cs`
  - `HostShutdownSignals` 构造（POSIX 分支：`Register(SIGINT)`、`Register(SIGTERM)`、
    `RegisterSighup(reclaimInheritedSighup)`；构造失败回收已建立的注册）、
    `Create(exitOnSecondSignal, reclaimInheritedSighup)`（2026-10-24 用户决策：重取
    是显式 opt-in，默认 `false` 尊重继承的 `SIG_IGN`；Windows 无 SIGHUP，参数无效果）、
    `RegisterSighup`（默认模式对观察到 `SIG_IGN` 不写处置、不创建注册、不占 runtime
    登记、稳定诊断；显式 opt-in 仅对继承的 `SIG_IGN` 先写 `SIG_DFL` 再交给运行时；
    runtime 未实际安装时回滚；查询失败不写不注册并诊断）、
    `ReleaseSighupReclaimIfHeld` / `RollBackSighupReclaimLocked`
    （守卫查询失败不写、不假称第三方、保留 pending 并诊断；只有成功看到
    `SIG_DFL` 才尝试写回 `SIG_IGN`；写失败保留 pending 并诊断）、
    `TryQueryHangupDisposition`（`HostShutdownSignalsTestHooks.QueryDisposition`
    可替换的查询包装，失败与任何具体处置区分）、`OnSignal`（`disposed` 拒绝；
    首信号在宿主回调全部返回后才 `Cancel`；第二信号在 `exitOnSecondSignal` 时直接
    130、不 `Cancel`、不跑回调）、`InvokeCallbacks`（逐条隔离）、`OnConsoleSignal`
    （Windows console 派发入口：`e.Cancel = true` 后在 `_lifecycle` 下登记/注销
    在途派发线程并 PulseAll）、`Dispose`（Windows 侧退订前先在 `_lifecycle` 上等
    其它线程的在途 console 派发返回——见「Windows console Dispose 与在途派发的
    锁序」一节；POSIX 侧语义不变）。
    不建模：`RegisterCallback`/`RemoveCallback`/`CallbackRegistration`（多播登记簿记，
    非信号语义——见 anchors 清单 out-of-scope 登记）。
    不建模：`HangupDispositionGate` 锁的调度粒度（抽象为状态转移的原子性；真实
    锁序与并行由代码审查与子进程回归承担）。`_lifecycle` 锁与 .NET `Console`
    内部同步锁的锁序由「Windows console Dispose 与在途派发的锁序」一节建模。
- `src/Cordis.Supervision/PosixSignalDisposition.cs`
  - `TryReadHandler`/`TrySetDefault`/`TrySetIgnored`（`sigaction` 查询与写处置；
    查询失败是独立结果 `false`，不折叠成具体处置。r3 起不再提供把查询失败混同成
    `false` 的 `IsIgnored`/`IsDefault` 布尔便利方法——那是第三轮审查项 1 修掉的
    缺陷形态）。建模为结果，不建模结构布局、`sa_mask`/`sa_flags` 与失败错误码。
- 消费者锚点（资源释放轴，证据由进程级测试承担）：`src/Longe.Cli.Commands/WebHostRunner.cs`
  - `WebHostRunner.RunAsync` 的 `--reclaim-sighup` 旗标 → `Create(reclaimInheritedSighup)`
    → `Task.Delay(Timeout.Infinite, cts.Token)` → `catch (OperationCanceledException)` →
    `finally`（nativeAuth/residentLease/boot/pluginHost 释放）→ `return exitCode`
    （0 = final drain 完成）；`BuildRelaunchArguments` 把 `--reclaim-sighup` 传给重启命令。
- 运行时行为来源：dotnet/runtime v10.0.0
  - `src/native/libs/System.Native/pal_signal.c`
    `InstallSignalHandler` 的 “We respect ignored signals”（已忽略信号不装 handler；
    已有托管登记时后续 Create 不再补装，本层用安装验证守卫回滚）、
    `SignalHandlerLoop` 的 `usePosixSignalHandler` 分支与
    `HandleNonCanceledPosixSignal`；macOS `HAS_CONSOLE_SIGNALS` 会为 SIGINT/SIGQUIT/
    SIGCONT 预装 console handler（因此 SIGINT 的“恢复后处置”不等于启动时的原始值）。
  - `src/libraries/System.Private.CoreLib/src/System/Runtime/InteropServices/PosixSignalRegistration.Unix.cs`
    （SIGINT/SIGQUIT/SIGTERM 专用线程；其余信号 `ThreadPool.UnsafeQueueUserWorkItem`）。

## 2. 建模假设
- **继承的 `SIG_IGN` 是 #1010 的稳定失败形态，且 2026-10-24 起是受尊重的意图**：
  detached / nohup / 后台启动链把 SIGHUP 以 `SIG_IGN` 交给宿主是启动者的明确选择；
  默认模式（`defaultMode`）尊重该忽略：不写处置、不创建注册（挂在 `SIG_IGN` 上的
  注册不派发，还会占住运行时的“已安装”登记——`registryOccupied` 轴——挡住后续
  opt-in 的真实安装）、不持有窗口，输出稳定诊断。原 #1010 修复把重取作为默认
  （`subscribeLegacyDefaultReclaims` 保留该旧默认作为反例）；用户决策后重取仅在
  显式 opt-in（`--reclaim-sighup`）时发生。`SIG_DFL` 与第三方 handler 下两种模式
  都照常注册。
- **守卫查询是三值结果**（第三轮审查项 1）：`sigaction` 查询可能失败。查询失败
  （`query = none`）与“查询成功但看到非 `SIG_DFL`”（确认第三方接管）语义不同：
  前者不写、不假称第三方、保留 pending 供重试、稳定诊断；后者不写、清除 pending。
  旧 C# 把两者折叠在 `IsDefault = ReadHandler && equals` 的 `false` 里，模型用
  `releaseReclaimLegacyQueryConflation` 保留该缺陷形态作为反例。两种模式共享同一套
  守卫与失败语义；模式选择（默认尊重 / 显式重取）与查询失败、第三方接管互不混同。
- **重取只在显式 opt-in 且仅当成功观察到 `SIG_IGN` 时写 `SIG_DFL`**；默认模式
  不写处置。`SIG_DFL` 与第三方 handler 不写、不改（第三方 handler 由运行时先链
  回原 handler；本仓库的确定性证据是另一个 `PosixSignalRegistration` 托管订阅
  者，不是非协作 native takeover）。
- **重取与补装是可失败前提**（第三轮审查项 3）：`subscribe` 显式参数化
  `resetOk`（写 `SIG_DFL` 成功）与 `runtimeInstalled`（运行时实际补装）。
  `resetOk = false` 的合并表达**仅限 opt-in**：TrySetDefault 写失败与 opt-in 的首次
  处置查询失败都不写、不注册、不触碰 runtime 登记（状态轴一致；两者在“是否尝试
  过写”上有别）。`defaultMode` 对 IGN 的提前返回**不读** `resetOk`：其查询失败分支
  的状态结局与 `respectedIgnored` 相同（不写、不注册、不持有窗口），仅诊断文本
  不同，由 C# 的 `ObserveDiagnostic` 缝承担，模型不单独表达。**安装后的验证查询
  失败是另一条路径**：保留已建立注册与 pending 重取窗口（不并入 `resetFailed`，
  也不并入 `runtimeNotInstalled`），只在假设登记。健康池取消定理必须以重取与补装
  都成功为前提，不能无条件描述全部注册输入。
- `subscribe` 的 `resetFailed` / `runtimeNotInstalled` 分支只讨论已知初始处置为
  `SIG_IGN` 的轨迹；`runtimeNotInstalled` 以重取写成功为前提，且回滚自身的查询/
  写失败由 `rollbackReclaim` 单独表达，不由该简化注册转移宣称恢复成功。
- **重取窗口是进程级共享状态**：窗口打开（含 pending 重试）期间，后续实例无论
  何种模式注册 SIGHUP 都持有窗口（`holders` 轴）；默认模式下处置不是 `SIG_IGN`
  （正常交互启动的 `SIG_DFL`，或窗口打开后的 runtime handler）时照常注册。
- 最后持有者退订后的写回有“当前处置仍是 `SIG_DFL`”的守卫；查询与写入是两个
  syscall，对非协作第三方存在 TOCTOU。模型用 `takeover` 参数显式保留该反例，
  不宣称任意并发下的 CAS。所有写分支（任意 `takeover`、任意 `writeOk`）都必须
  经过“守卫查询成功看到 `SIG_DFL`”这同一守卫（第三轮审查项 2；r2 模型曾让
  `takeover = some` 绕过守卫，`releaseReclaimLegacyUnguardedTakeover` 保留失真形态）。
- **恢复/回滚写失败是条件分支**：`writeOk = false` 时处置保持原样（`SIG_DFL`）
  并保留 pending 供下一次注册重试，绝不声称已恢复 `SIG_IGN`；诊断可见性由测试
  观察 `ObserveDiagnostic`，模型用 outcome 的 `diagnosed` 轴表达。
- **`onSignal` 不假设回调 liveness**：`callbacksCompleted = false` 表示首个信号的
  宿主回调尚未返回；此时 C# 还没执行 `CTS.Cancel`，`cancelled` 必须仍为 `false`。
  第二信号只设置 `exitCode = 130`，**保留** `cancelled`（真实 C# 直接
  `Environment.Exit`，不调用 `Cancel`）。`disposed = true` 时 `OnSignal` 直接返回。
- SIGHUP 的托管派发走线程池队列是本次未消除的已知限制：模型用 `starved` 池给出
  “交付被搁置”的性质并如实标注；SIGINT/SIGTERM 走专用线程，不受池状态影响。

## 3. 抽象掉了什么
- 真实 `struct sigaction` 的内存布局、`sa_mask`/`sa_flags`、`sigaction` 失败错误码
  与 macOS console handler 的具体指针值；
- 进程调度、信号合并、线程池排队细节与回调的真实阻塞时长（用
  `callbacksCompleted` 抽象“是否已返回”）；
- .NET 注册簿对不同信号的引用计数实现（模型用 `holders` 抽象本层的重取窗口计数）；
- 注册成功后“runtime 是否补装”验证查询自身的失败分支（C# 保留注册与 pending 并
  诊断；其查询失败轴已由 release/rollback 的 `query = none` 分支完整建模，此处不
  重复状态机）；
- Windows console control 路径（`Console.CancelKeyPress`）的锁序死锁由「Windows
  console Dispose 与在途派发的锁序」一节的两线程模型覆盖（C 已在派发 / C 尚未
  入场两种初始现场 × `needsSync` 两种取值）；模型把「`_consoleDispatchThreads`
  登记清除（托管处理器返回时）」与「Windows 派发锁释放（`HandlerRoutine` 整体
  返回时）」合并成一个 `inFlight`——该合并对死锁分析可靠（`consoleSync` 的
  请求只发生在托管回调内部、必然落在登记窗口内），见该节说明。该节仍不建模：
  线程调度细节、Windows/conhost 内部锁的实现（只按「在途处理器返回前 remove
  阻塞」这一可观察语义建模 `ctrlDispatch`）、C 对 `consoleSync` 的占用（抽象为
  单步短暂持有——初始化后立即归还）、同线程内联 Dispose 的自锁豁免（两线程
  模型中 D ≠ C 恒成立，豁免只防 Dispose 自锁，不改变跨线程等待语义）；
  SIGHUP 模式轴不适用于 Windows（无 SIGHUP 可言）。
-/

namespace LongeFormal.Cordis

/-- 本通道关心的 SIGHUP 处置三态。 -/
inductive HangupDisposition where
  | sigIgn
  | sigDfl
  | foreignHandler
  deriving DecidableEq, Repr

/-- 运行时是否为本信号安装托管 handler：已忽略的信号不安装（`pal_signal.c`
    “We respect ignored signals”）。 -/
def runtimeInstalls (d : HangupDisposition) : Bool :=
  d != HangupDisposition.sigIgn

/-- SIGHUP 注册状态。`holders` 是重取窗口内的活注册数（进程级）；
    `registryOccupied` 是运行时对 SIGHUP 是否已有托管登记（已登记时后续
    `PosixSignalRegistration.Create` 不再补装 handler）。 -/
structure HangupRegistration where
  disposition : HangupDisposition
  installed : Bool
  registryOccupied : Bool
  reclaimed : Bool
  holders : Nat
  deriving DecidableEq, Repr

/-- 启动初始：继承的忽略，尚未注册。 -/
def initialHangup : HangupRegistration where
  disposition := HangupDisposition.sigIgn
  installed := false
  registryOccupied := false
  reclaimed := false
  holders := 0

/-- 旧规则（#1010 修复前）：直接 `PosixSignalRegistration.Create`，不做处置重取。
    挂在 `SIG_IGN` 上的注册不派发，但占住 runtime 登记（`registryOccupied`），
    挡住后续重取的真实安装。 -/
def subscribeOld (m : HangupRegistration) : HangupRegistration :=
  { m with installed := runtimeInstalls m.disposition, registryOccupied := true }

/-- 重取模式（2026-10-24 用户决策）：默认尊重继承的 `SIG_IGN`；强制接管仅在
    显式 opt-in（宿主 `--reclaim-sighup` / `reclaimInheritedSighup: true`）时发生。 -/
inductive ReclaimMode where
  | defaultMode
  | optInMode
  deriving DecidableEq, Repr

/-- 一次注册的抽象结局：正常注册；默认模式尊重继承忽略（不写、不注册、不占
    登记）；重取写失败（含注册前查询失败，见模型假设）；runtime 未实际安装
    （回滚）。 -/
inductive SubscribeResult where
  | registered
  | respectedIgnored
  | resetFailed
  | runtimeNotInstalled
  deriving DecidableEq, Repr

/-- 修复规则（模式化）：`defaultMode` 对观察到 `SIG_IGN` 的处置不写、不注册、
    不占 runtime 登记（返回 `respectedIgnored`）；`optInMode` 按 C# 的真实顺序：
    **先**尝试重取写 `SIG_DFL`（`resetOk`），失败立即返回 `resetFailed` 且**完整保留**
    原状态（含已有 `registryOccupied`：重取失败时 runtime 登记未被触碰）；重取成功
    后若 runtime 已有托管登记（不会补装），安装验证守卫回滚 `SIG_IGN`
    （`runtimeNotInstalled`）；否则由 `runtimeInstalled` 决定注册成功或回滚。已有
    重取窗口时两种模式都只增加持有者计数（处置是进程级资源）；`SIG_DFL` 与第三方
    handler 原样交给运行时（后者被链回）。`resetOk = false` 只抽象 opt-in 的
    TrySetDefault 写失败与首次处置查询失败（两者都不写、不注册、不触碰 runtime
    登记）；defaultMode 的提前返回不读 `resetOk`（其查询失败分支的状态结局与
    `respectedIgnored` 相同，仅诊断文本不同，由 C# 的 `ObserveDiagnostic` 缝承担，
    模型不区分）；安装后的验证查询失败保留已建注册与 pending，是另一条路径、
    不并入 `resetFailed`。 -/
def subscribe (mode : ReclaimMode) (resetOk runtimeInstalled : Bool) (m : HangupRegistration) :
    HangupRegistration × SubscribeResult :=
  if !m.reclaimed && m.disposition == HangupDisposition.sigIgn then
    match mode with
    | .defaultMode =>
        (m, SubscribeResult.respectedIgnored)
    | .optInMode =>
        if !resetOk then
          ({ m with installed := false }, SubscribeResult.resetFailed)
        else if m.registryOccupied then
          ({ disposition := HangupDisposition.sigIgn
             installed := false
             registryOccupied := true
             reclaimed := false
             holders := 0 }, SubscribeResult.runtimeNotInstalled)
        else if runtimeInstalled then
          ({ disposition := HangupDisposition.sigDfl
             installed := true
             registryOccupied := true
             reclaimed := true
             holders := m.holders + 1 }, SubscribeResult.registered)
        else
          ({ disposition := HangupDisposition.sigIgn
             installed := false
             registryOccupied := false
             reclaimed := false
             holders := 0 }, SubscribeResult.runtimeNotInstalled)
  else if m.reclaimed then
    ({ m with installed := runtimeInstalls m.disposition, registryOccupied := true, holders := m.holders + 1 },
      SubscribeResult.registered)
  else
    ({ m with installed := runtimeInstalls m.disposition, registryOccupied := true },
      SubscribeResult.registered)

/-- 旧默认（2026-10-24 模式化前）：默认模式无条件按 opt-in 行为重取，覆盖继承的
    忽略处置。保留作为“默认尊重继承 SIG_IGN”性质的反例形态。 -/
def subscribeLegacyDefaultReclaims (resetOk runtimeInstalled : Bool) (m : HangupRegistration) :
    HangupRegistration × SubscribeResult := subscribe .optInMode resetOk runtimeInstalled m

/-- r5 返工前旧模型（失真，分支顺序反例）：先查 `registryOccupied` 再看重取写
    （`resetOk`），于是“重取写失败 + 已有登记”被错误报告成 `runtimeNotInstalled`
    （假称 runtime 拒装）；且 `resetFailed` 分支把 `registryOccupied` 清成 false，
    遗失“已有托管登记未被触碰”的事实。真实 C# 先 `TrySetDefault`，失败立即返回，
    不触碰 runtime 登记。保留作为建模错误反例。 -/
def subscribeLegacyOccupiedBeforeReset (resetOk runtimeInstalled : Bool) (m : HangupRegistration) :
    HangupRegistration × SubscribeResult :=
  if !m.reclaimed && m.disposition == HangupDisposition.sigIgn then
    if m.registryOccupied then
      ({ disposition := HangupDisposition.sigIgn
         installed := false
         registryOccupied := true
         reclaimed := false
         holders := 0 }, SubscribeResult.runtimeNotInstalled)
    else if resetOk then
      if runtimeInstalled then
        ({ disposition := HangupDisposition.sigDfl
           installed := true
           registryOccupied := true
           reclaimed := true
           holders := m.holders + 1 }, SubscribeResult.registered)
      else
        ({ disposition := HangupDisposition.sigIgn
           installed := false
           registryOccupied := false
           reclaimed := false
           holders := 0 }, SubscribeResult.runtimeNotInstalled)
    else
      ({ disposition := HangupDisposition.sigIgn
         installed := false
         registryOccupied := false
         reclaimed := false
         holders := m.holders }, SubscribeResult.resetFailed)
  else if m.reclaimed then
    ({ m with installed := runtimeInstalls m.disposition, registryOccupied := true, holders := m.holders + 1 },
      SubscribeResult.registered)
  else
    ({ m with installed := runtimeInstalls m.disposition, registryOccupied := true },
      SubscribeResult.registered)

/-- r2 旧模型（失真，项 3 反例）：不表达重取写失败与 runtime 未补装，把每次
    `SIG_IGN` 注册都无条件宣称成“已重取、已安装、持有窗口”。保留作为建模错误
    反例；真实 C# 的两条失败路径见 `subscribe`。 -/
def subscribeNewLegacyUnconditional (m : HangupRegistration) : HangupRegistration :=
  if m.disposition == HangupDisposition.sigIgn then
    { disposition := HangupDisposition.sigDfl
      installed := true
      registryOccupied := true
      reclaimed := true
      holders := m.holders + 1 }
  else if m.reclaimed then
    { m with installed := runtimeInstalls m.disposition, registryOccupied := true, holders := m.holders + 1 }
  else
    { m with installed := runtimeInstalls m.disposition, registryOccupied := true }

/-! ## 回滚与退订恢复：三值守卫查询 + 可失败写 -/

/-- `RollBackSighupReclaimLocked` 的结果：是否尝试写、是否成功、pending 是否保留、
    是否输出稳定诊断。 -/
structure RollbackOutcome where
  disposition : HangupDisposition
  reclaimed : Bool
  writeAttempted : Bool
  writeSucceeded : Bool
  diagnosed : Bool
  deriving DecidableEq, Repr

/-- 注册失败回滚。`query` 是守卫查询结果（`none` = `sigaction` 查询失败）；
    `takeover = some d` 模拟查询后、写入前第三方装上了 d（外部 TOCTOU）；`writeOk`
    模拟写失败。查询失败：不写、不假称第三方、保留 pending（回滚上下文里重取已把
    处置写成 `SIG_DFL`）、稳定诊断。查询成功且非 `SIG_DFL`：第三方接管，不写、清
    pending。只有成功看到 `SIG_DFL` 才尝试写 `SIG_IGN`；写失败保留 pending 并诊断。 -/
def rollbackReclaim
    (query takeover : Option HangupDisposition) (writeOk : Bool) : RollbackOutcome :=
  match query with
  | none =>
      { disposition := HangupDisposition.sigDfl
        reclaimed := true
        writeAttempted := false
        writeSucceeded := false
        diagnosed := true }
  | some HangupDisposition.sigDfl =>
      match takeover with
      | some d =>
          if writeOk then
            { disposition := HangupDisposition.sigIgn
              reclaimed := false
              writeAttempted := true
              writeSucceeded := true
              diagnosed := false }
          else
            { disposition := d
              reclaimed := true
              writeAttempted := true
              writeSucceeded := false
              diagnosed := true }
      | none =>
          if writeOk then
            { disposition := HangupDisposition.sigIgn
              reclaimed := false
              writeAttempted := true
              writeSucceeded := true
              diagnosed := false }
          else
            { disposition := HangupDisposition.sigDfl
              reclaimed := true
              writeAttempted := true
              writeSucceeded := false
              diagnosed := true }
  | some d =>
      { disposition := d
        reclaimed := false
        writeAttempted := false
        writeSucceeded := false
        diagnosed := false }

/-- `ReleaseSighupReclaimIfHeld` 的结果：处置、pending、剩余 holders、恢复结局与
    是否诊断。 -/
structure ReleaseOutcome where
  disposition : HangupDisposition
  reclaimed : Bool
  holders : Nat
  restoreAttempted : Bool
  restoreSucceeded : Bool
  diagnosed : Bool
  deriving DecidableEq, Repr

/-- 最后持有者退订。语义与 `rollbackReclaim` 对齐：守卫查询失败不写、不假称第三
    方、保留 pending（holders 已归零）并诊断；查询成功且非 `SIG_DFL` 不写、清
    pending；只有成功看到 `SIG_DFL` 才尝试写回 `SIG_IGN`；`takeover = some d`
    保留“查询后写入前被接管”的外部竞态反例；写失败保留 pending 并诊断。 -/
def releaseReclaim
    (query takeover : Option HangupDisposition) (writeOk : Bool)
    (m : HangupRegistration) : ReleaseOutcome :=
  if m.reclaimed && m.holders ≤ 1 then
    match query with
    | none =>
        { disposition := m.disposition
          reclaimed := true
          holders := 0
          restoreAttempted := false
          restoreSucceeded := false
          diagnosed := true }
    | some HangupDisposition.sigDfl =>
        match takeover with
        | some d =>
            if writeOk then
              { disposition := HangupDisposition.sigIgn
                reclaimed := false
                holders := 0
                restoreAttempted := true
                restoreSucceeded := true
                diagnosed := false }
            else
              { disposition := d
                reclaimed := true
                holders := 0
                restoreAttempted := true
                restoreSucceeded := false
                diagnosed := true }
        | none =>
            if writeOk then
              { disposition := HangupDisposition.sigIgn
                reclaimed := false
                holders := 0
                restoreAttempted := true
                restoreSucceeded := true
                diagnosed := false }
            else
              { disposition := HangupDisposition.sigDfl
                reclaimed := true
                holders := 0
                restoreAttempted := true
                restoreSucceeded := false
                diagnosed := true }
    | some d =>
        { disposition := d
          reclaimed := false
          holders := 0
          restoreAttempted := false
          restoreSucceeded := false
          diagnosed := false }
  else
    { disposition := m.disposition
      reclaimed := m.reclaimed
      holders := m.holders - 1
      restoreAttempted := false
      restoreSucceeded := false
      diagnosed := false }

/-- r2 旧模型（失真，项 2 反例）：`takeover` 优先于处置守卫——守卫查询已经看到
    第三方 handler 时，只要 `takeover = some` 就仍然写 `SIG_IGN`，绕过“必须先成功
    看到 `SIG_DFL`”。真实 C# 在任何 takeover 之前先检查查询结果，非 `SIG_DFL`
    一律不写。保留作为建模错误反例。 -/
def releaseReclaimLegacyUnguardedTakeover (takeover : Option HangupDisposition) (writeOk : Bool)
    (m : HangupRegistration) : ReleaseOutcome :=
  if m.reclaimed && m.holders ≤ 1 then
    match takeover with
    | some _ =>
        if writeOk then
          { disposition := HangupDisposition.sigIgn
            reclaimed := false
            holders := 0
            restoreAttempted := true
            restoreSucceeded := true
            diagnosed := false }
        else
          { disposition := HangupDisposition.foreignHandler
            reclaimed := true
            holders := 0
            restoreAttempted := true
            restoreSucceeded := false
            diagnosed := true }
    | none =>
        if m.disposition == HangupDisposition.sigDfl then
          if writeOk then
            { disposition := HangupDisposition.sigIgn
              reclaimed := false
              holders := 0
              restoreAttempted := true
              restoreSucceeded := true
              diagnosed := false }
          else
            { disposition := HangupDisposition.sigDfl
              reclaimed := true
              holders := 0
              restoreAttempted := true
              restoreSucceeded := false
              diagnosed := true }
        else
          { disposition := m.disposition
            reclaimed := false
            holders := 0
            restoreAttempted := false
            restoreSucceeded := false
            diagnosed := false }
  else
    { disposition := m.disposition
      reclaimed := m.reclaimed
      holders := m.holders - 1
      restoreAttempted := false
      restoreSucceeded := false
      diagnosed := false }

/-- r3 前旧 C# 语义的模型（失真，项 1 反例）：`IsDefault = ReadHandler && equals`
    把查询失败混同为“非 `SIG_DFL`”，与确认第三方接管折叠在同一分支——pending 被
    静默清除、无诊断、不可重试。除该折叠外与修复后规则一致，用于隔离项 1 缺陷。 -/
def releaseReclaimLegacyQueryConflation (query : Option HangupDisposition) (writeOk : Bool)
    (m : HangupRegistration) : ReleaseOutcome :=
  if m.reclaimed && m.holders ≤ 1 then
    if query == some HangupDisposition.sigDfl then
      if writeOk then
        { disposition := HangupDisposition.sigIgn
          reclaimed := false
          holders := 0
          restoreAttempted := true
          restoreSucceeded := true
          diagnosed := false }
      else
        { disposition := HangupDisposition.sigDfl
          reclaimed := true
          holders := 0
          restoreAttempted := true
          restoreSucceeded := false
          diagnosed := true }
    else
      -- 查询失败与“看到非 SIG_DFL”一律当作第三方接管：静默清 pending。
      { disposition := m.disposition
        reclaimed := false
        holders := 0
        restoreAttempted := false
        restoreSucceeded := false
        diagnosed := false }
  else
    { disposition := m.disposition
      reclaimed := m.reclaimed
      holders := m.holders - 1
      restoreAttempted := false
      restoreSucceeded := false
      diagnosed := false }

/-! ## 信号交付与 OnSignal 净效果 -/

/-- 线程池状态：健康，或全部 worker 被同步阻塞（排队工作项在观察窗内不运行）。 -/
inductive PoolState where
  | healthy
  | starved
  deriving DecidableEq, Repr

/-- `HostShutdownSignals` 的抽象状态。`exitCode = none` 表示进程仍存活。 -/
structure ShutdownMachine where
  cancelled : Bool
  exitCode : Option Nat
  disposed : Bool
  deriving DecidableEq, Repr

/-- 初始状态：未收信号、未取消、未 disposed、存活。 -/
def initialMachine : ShutdownMachine where
  cancelled := false
  exitCode := none
  disposed := false

/-- `HostShutdownSignals.OnSignal` 的净效果（回调失败已被 C# 侧逐条吸收）：
    `disposed` 直接返回；首信号只有在宿主回调全部返回后才执行 `Cancel`；
    第二信号在 `exitOnSecond` 时只设置 130，不调用 `Cancel`、不运行回调。 -/
def onSignal
    (exitOnSecond : Bool) (callbacksCompleted : Bool) (count : Nat)
    (m : ShutdownMachine) : ShutdownMachine :=
  if m.disposed then
    m
  else if count = 1 then
    if callbacksCompleted then { m with cancelled := true } else m
  else if exitOnSecond then
    { m with exitCode := some 130 }
  else
    m

/-- 旧模型（失真）：第二信号强制 `cancelled := true`。保留作为建模错误反例。 -/
def onSignalLegacy
    (exitOnSecond : Bool) (count : Nat) (m : ShutdownMachine) : ShutdownMachine :=
  if count = 1 then
    { m with cancelled := true }
  else if exitOnSecond then
    { m with cancelled := true, exitCode := some 130 }
  else
    m

/-- 一次 SIGHUP 交付：`installed = false`（`SIG_IGN` 或未被接管）没有任何托管
    效果且不触发默认处置；`installed = true` 时排入运行时派发，只有池健康才在
    本观察窗处理。返回新状态与“是否被搁置”。 -/
def deliverSighup
    (installed : Bool) (pool : PoolState) (exitOnSecond : Bool)
    (callbacksCompleted : Bool) (count : Nat) (m : ShutdownMachine) :
    ShutdownMachine × Bool :=
  if installed then
    match pool with
    | PoolState.healthy => (onSignal exitOnSecond callbacksCompleted count m, false)
    | PoolState.starved => (m, true)
  else
    (m, true)

/-! ## 旧规则反例（#1010 稳定失败形态） -/

/-- 定理 1（旧规则，`inherited_ignored_sighup_is_swallowed`）：直接注册时，
    继承的 `SIG_IGN` 使运行时根本不安装 handler：信号不取消、不退出、不触发
    默认处置——进程被静默搁浅，且与线程池状态无关。 -/
theorem inherited_ignored_sighup_is_swallowed
    (pool : PoolState) (exitOnSecond callbacksCompleted : Bool) (count : Nat) :
    let m := subscribeOld initialHangup
    m.installed = false ∧
      (deliverSighup m.installed pool exitOnSecond callbacksCompleted count
        initialMachine).2 = true := by
  simp [subscribeOld, runtimeInstalls, initialHangup, deliverSighup]

/-! ## 修复：重取、守卫与已知边界 -/

/-- 定理 2（`reclaim_makes_sighup_installable`）：显式 opt-in 下重取写成功
    （`resetOk`）且运行时实际补装（`runtimeInstalled`）时，继承的 `SIG_IGN` 变成
    `SIG_DFL`、运行时安装 handler，托管回调重新可达。前提显式（项 3 + 模式轴）：
    不能无条件宣称所有 `SIG_IGN` 注册都可安装，默认模式不重取。 -/
theorem reclaim_makes_sighup_installable :
    (subscribe .optInMode true true initialHangup).1.installed = true := by
  simp [subscribe, initialHangup]

/-- 定理 3（`reclaimed_sighup_cancels_on_healthy_pool`）：显式 opt-in 的重取与补装
    都成功后，首个 SIGHUP 在健康池且宿主回调返回后取消令牌——关停续体
    （WebHostRunner 的 finally）由此可达。前提（`subscribe .optInMode true true`，
    显式 opt-in）不可省略：重取失败时交付仍被吞（定理 23），默认模式不重取
    （定理 42）。 -/
theorem reclaimed_sighup_cancels_on_healthy_pool (exitOnSecond : Bool) :
    let m := (subscribe .optInMode true true initialHangup).1
    ((deliverSighup m.installed PoolState.healthy exitOnSecond true 1
      initialMachine).1).cancelled = true := by
  simp [subscribe, initialHangup, deliverSighup, onSignal, initialMachine]

/-- 定理 4（`subscribe_does_not_touch_default_or_foreign`）：两种模式都不改
    `SIG_DFL` 与第三方 handler 的处置；重取只发生在显式 opt-in 且观察到 `SIG_IGN`
    时。 -/
theorem subscribe_does_not_touch_default_or_foreign
    (mode : ReclaimMode) (resetOk runtimeInstalled : Bool) (d : HangupDisposition)
    (h : d ≠ HangupDisposition.sigIgn) :
    (subscribe mode resetOk runtimeInstalled
        { disposition := d, installed := false, registryOccupied := false, reclaimed := false, holders := 0 }).1.disposition
      = d := by
  cases d
  · exact absurd rfl h
  · simp [subscribe, runtimeInstalls]
  · simp [subscribe, runtimeInstalls]

/-- 定理 5（`foreign_handler_is_installed_without_reclaim`）：第三方 handler 存在
    时运行时照常安装并链回原 handler（`installed = true`），处置不被本层改写。 -/
theorem foreign_handler_is_installed_without_reclaim :
    (subscribeOld
        { disposition := HangupDisposition.foreignHandler,
          installed := false, registryOccupied := false, reclaimed := false, holders := 0 }).installed = true ∧
      (subscribeOld
        { disposition := HangupDisposition.foreignHandler,
          installed := false, registryOccupied := false, reclaimed := false, holders := 0 }).disposition
        = HangupDisposition.foreignHandler := by
  simp [subscribeOld, runtimeInstalls]

/-- 定理 6（`release_restores_inherited_ignore_when_default`）：最后持有者退订且
    守卫查询成功看到 `SIG_DFL`、写成功时，把继承的 `SIG_IGN` 写回。 -/
theorem release_restores_inherited_ignore_when_default :
    releaseReclaim (some HangupDisposition.sigDfl) none true
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }
      = { disposition := HangupDisposition.sigIgn, reclaimed := false,
          holders := 0, restoreAttempted := true, restoreSucceeded := true,
          diagnosed := false } := by
  decide

/-- 定理 7（`release_without_takeover_keeps_foreign`）：退订守卫只写
    `SIG_DFL → SIG_IGN`；守卫查询成功看到第三方 handler 时不写。 -/
theorem release_without_takeover_keeps_foreign
    (d : HangupDisposition) (h : d ≠ HangupDisposition.sigDfl) :
    (releaseReclaim (some d) none true
      { disposition := d, installed := false, registryOccupied := false, reclaimed := true, holders := 1 }).disposition
      = d ∧
      (releaseReclaim (some d) none true
        { disposition := d, installed := false, registryOccupied := false, reclaimed := true, holders := 1
        }).restoreAttempted = false := by
  cases d <;> simp_all [releaseReclaim]

/-- 定理 8（`release_keeps_reclaim_while_holders_remain`）：还有其它持有者注册时，
    退订不写回 `SIG_IGN`（写回是最后一个持有者的责任）。 -/
theorem release_keeps_reclaim_while_holders_remain :
    (releaseReclaim (some HangupDisposition.sigDfl) none true
      { disposition := HangupDisposition.sigDfl, installed := true,
        registryOccupied := false,
        reclaimed := true, holders := 2 }).reclaimed = true ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := HangupDisposition.sigDfl, installed := true,
          registryOccupied := false,
          reclaimed := true, holders := 2 }).holders = 1 ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := HangupDisposition.sigDfl, installed := true,
          registryOccupied := false,
          reclaimed := true, holders := 2 }).restoreAttempted = false := by
  simp [releaseReclaim]

/-- 定理 9（`last_release_restores_ignore_after_multiple_instances`）：两个实例共享
    一次重取；最后一个退订后处置写回 `SIG_IGN`。 -/
theorem last_release_restores_ignore_after_multiple_instances :
    let first := (subscribe .optInMode true true initialHangup).1
    let second := (subscribe .optInMode true true first).1
    let firstRelease := releaseReclaim (some HangupDisposition.sigDfl) none true second
    (releaseReclaim (some HangupDisposition.sigDfl) none true
      { disposition := firstRelease.disposition
        installed := true
        registryOccupied := true
        reclaimed := firstRelease.reclaimed
        holders := firstRelease.holders }).disposition = HangupDisposition.sigIgn := by
  simp [subscribe, initialHangup, releaseReclaim]

/-- 定理 10（`release_takeover_between_query_and_write_can_clobber`，外部竞态反例）：
    守卫查询成功看到 `SIG_DFL` 之后、写回 `SIG_IGN` 之前第三方恰好在窗口内接管时，
    写入会覆盖它。这是明确的接口假设（Longe 内部串行化不能覆盖非协作外部
    actor）；它与项 2 修复不冲突：反例前提是查询**成功看到** `SIG_DFL`。 -/
theorem release_takeover_between_query_and_write_can_clobber :
    (releaseReclaim (some HangupDisposition.sigDfl)
        (some HangupDisposition.foreignHandler) true
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }).disposition
      ≠ HangupDisposition.foreignHandler := by
  simp [releaseReclaim]

/-- 定理 11（`release_restore_failure_keeps_default_and_pending`）：写回失败时
    处置保持 `SIG_DFL`、pending 保留（供下一次注册重试）、恢复结果如实标记失败并
    诊断——不声称已恢复继承处置。 -/
theorem release_restore_failure_keeps_default_and_pending :
    (releaseReclaim (some HangupDisposition.sigDfl) none false
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }).disposition = HangupDisposition.sigDfl ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none false
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).reclaimed = true ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none false
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).restoreAttempted = true ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none false
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).restoreSucceeded = false ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none false
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).diagnosed = true := by
  simp [releaseReclaim]

/-- 定理 12（项 2 一般回归，`release_never_writes_without_confirmed_default`）：
    任意 `takeover`、任意 `writeOk`，只要守卫查询没有**成功看到** `SIG_DFL`
    （查询失败或确认别的处置），都不尝试写。r2 模型让 `takeover = some` 绕过该
    守卫（定理 16 反例）。 -/
theorem release_never_writes_without_confirmed_default
    (query takeover : Option HangupDisposition) (writeOk : Bool) (m : HangupRegistration)
    (h : query ≠ some HangupDisposition.sigDfl) :
    (releaseReclaim query takeover writeOk m).restoreAttempted = false := by
  cases query with
  | none =>
      simp only [releaseReclaim]
      split <;> simp
  | some d =>
      cases d with
      | sigIgn =>
          simp only [releaseReclaim]
          split <;> simp
      | sigDfl => exact absurd rfl h
      | foreignHandler =>
          simp only [releaseReclaim]
          split <;> simp

/-- 定理 13（项 1，`release_query_failure_keeps_pending_and_diagnoses`）：守卫查询
    失败时不写、不假称第三方接管、pending 保留（holders 已归零）、稳定诊断可见。 -/
theorem release_query_failure_keeps_pending_and_diagnoses
    (takeover : Option HangupDisposition) (writeOk : Bool) :
    (releaseReclaim none takeover writeOk
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }).restoreAttempted = false ∧
      (releaseReclaim none takeover writeOk
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).reclaimed = true ∧
      (releaseReclaim none takeover writeOk
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).diagnosed = true := by
  simp [releaseReclaim]

/-- 定理 14（项 1，`release_query_failure_is_retryable`）：查询失败保留的 pending
    在下一次注册（重取窗口仍 pending、runtime 补装）拿回持有者；其后最后一次释放
    （查询成功看到 `SIG_DFL`、写成功）恢复继承的 `SIG_IGN`。 -/
theorem release_query_failure_is_retryable :
    let failed := releaseReclaim none none true
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }
    let rearmed := (subscribe .optInMode true true
      { disposition := failed.disposition, installed := false,
        registryOccupied := false,
        reclaimed := failed.reclaimed, holders := failed.holders }).1
    (releaseReclaim (some HangupDisposition.sigDfl) none true
      { disposition := rearmed.disposition, installed := true,
        registryOccupied := false,
        reclaimed := rearmed.reclaimed, holders := rearmed.holders }).disposition
      = HangupDisposition.sigIgn ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := rearmed.disposition, installed := true,
          registryOccupied := false,
          reclaimed := rearmed.reclaimed, holders := rearmed.holders }).reclaimed = false := by
  decide

/-- 定理 15（项 1 反例，`legacy_release_conflated_query_failure_with_takeover`，
    修复前 C# 语义）：`IsDefault = ReadHandler && equals` 把查询失败混同为“非
    `SIG_DFL`”，与第三方接管同分支——pending 被静默清除且无任何诊断；修复后查询
    失败保留 pending 并诊断。 -/
theorem legacy_release_conflated_query_failure_with_takeover :
    (releaseReclaimLegacyQueryConflation none true
      { disposition := HangupDisposition.sigDfl, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }).reclaimed = false ∧
      (releaseReclaimLegacyQueryConflation none true
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).diagnosed = false ∧
      (releaseReclaim none none true
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).reclaimed = true ∧
      (releaseReclaim none none true
        { disposition := HangupDisposition.sigDfl, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).diagnosed = true := by
  decide

/-- 定理 16（项 2 反例，`legacy_release_model_writes_after_foreign_query`，r2 模型
    失真）：守卫查询已经看到第三方 handler 时，r2 的 `releaseReclaim` 仍因
    `takeover = some` 而尝试写；真实 C# 无论其后有没有 takeover 都不写（Lead 的
    `RestoreGuardReview.lean` 复现 `restoreAttempted = true`）。修复后模型：同一
    输入不写。 -/
theorem legacy_release_model_writes_after_foreign_query :
    (releaseReclaimLegacyUnguardedTakeover (some HangupDisposition.foreignHandler) true
      { disposition := HangupDisposition.foreignHandler, installed := false,
        registryOccupied := false,
        reclaimed := true, holders := 1 }).restoreAttempted = true ∧
      (releaseReclaim (some HangupDisposition.foreignHandler)
          (some HangupDisposition.foreignHandler) true
        { disposition := HangupDisposition.foreignHandler, installed := false,
          registryOccupied := false,
          reclaimed := true, holders := 1 }).restoreAttempted = false := by
  decide

/-- 定理 17（`rollback_never_writes_without_confirmed_default`，项 2 一般回归的
    回滚侧）：任意 `takeover`、`writeOk`，守卫查询没有成功看到 `SIG_DFL` 就不写。 -/
theorem rollback_never_writes_without_confirmed_default
    (query takeover : Option HangupDisposition) (writeOk : Bool)
    (h : query ≠ some HangupDisposition.sigDfl) :
    (rollbackReclaim query takeover writeOk).writeAttempted = false := by
  cases query with
  | none => simp [rollbackReclaim]
  | some d =>
      cases d with
      | sigIgn => simp [rollbackReclaim]
      | sigDfl => exact absurd rfl h
      | foreignHandler => simp [rollbackReclaim]

/-- 定理 18（`rollback_restores_inherited_ignore`）：注册失败回滚在查询成功看到
    `SIG_DFL` 且写成功时写回 `SIG_IGN`。 -/
theorem rollback_restores_inherited_ignore :
    (rollbackReclaim (some HangupDisposition.sigDfl) none true) =
      { disposition := HangupDisposition.sigIgn, reclaimed := false,
        writeAttempted := true, writeSucceeded := true, diagnosed := false } := by
  decide

/-- 定理 19（`rollback_keeps_foreign_untouched`）：回滚守卫只写 `SIG_DFL`；查询
    成功看到第三方处置时不写、不改。 -/
theorem rollback_keeps_foreign_untouched
    (d : HangupDisposition) (h : d ≠ HangupDisposition.sigDfl) :
    (rollbackReclaim (some d) none true).disposition = d ∧
      (rollbackReclaim (some d) none true).writeAttempted = false := by
  cases d <;> simp_all [rollbackReclaim]

/-- 定理 20（`rollback_failure_keeps_default_and_pending`）：回滚写失败时处置保持
    `SIG_DFL`、pending 保留并如实标记失败、诊断可见。 -/
theorem rollback_failure_keeps_default_and_pending :
    (rollbackReclaim (some HangupDisposition.sigDfl) none false).disposition
        = HangupDisposition.sigDfl ∧
      (rollbackReclaim (some HangupDisposition.sigDfl) none false).reclaimed = true ∧
      (rollbackReclaim (some HangupDisposition.sigDfl) none false).writeSucceeded = false ∧
      (rollbackReclaim (some HangupDisposition.sigDfl) none false).diagnosed = true := by
  simp [rollbackReclaim]

/-- 定理 21（项 1，`rollback_query_failure_keeps_pending_and_diagnoses`）：回滚守卫
    查询失败时不写、不假称第三方、pending 保留、稳定诊断可见。 -/
theorem rollback_query_failure_keeps_pending_and_diagnoses
    (takeover : Option HangupDisposition) (writeOk : Bool) :
    (rollbackReclaim none takeover writeOk).writeAttempted = false ∧
      (rollbackReclaim none takeover writeOk).reclaimed = true ∧
      (rollbackReclaim none takeover writeOk).diagnosed = true := by
  simp [rollbackReclaim]

/-- 定理 22（项 3，`reset_failure_keeps_inherited_ignore_honest`）：重取写失败
    （含注册前查询失败）时处置保持 `SIG_IGN`、runtime 不安装、不持有重取窗口、
    结局如实标记 `resetFailed`——不把“注册存在但信号被吞”伪装成可用。 -/
theorem reset_failure_keeps_inherited_ignore_honest :
    (subscribe .optInMode false true initialHangup).1 =
      { disposition := HangupDisposition.sigIgn, installed := false,
        registryOccupied := false,
        reclaimed := false, holders := 0 } ∧
      (subscribe .optInMode false true initialHangup).2 = SubscribeResult.resetFailed := by
  decide

/-- 定理 23（项 3，`reset_failed_sighup_stays_swallowed_even_on_healthy_pool`）：
    重取写失败时即使池健康，SIGHUP 交付仍被搁置——健康池取消定理（定理 3）的
    `subscribe .optInMode true true`（显式 opt-in）前提不可省略。 -/
theorem reset_failed_sighup_stays_swallowed_even_on_healthy_pool
    (exitOnSecond callbacksCompleted : Bool) (count : Nat) :
    let m := (subscribe .optInMode false true initialHangup).1
    (deliverSighup m.installed PoolState.healthy exitOnSecond callbacksCompleted count
      initialMachine).2 = true := by
  simp [subscribe, initialHangup, deliverSighup]

/-- 定理 24（项 3，`runtime_not_installed_rolls_back_to_inherited_ignore`）：runtime
    未实际补装（另一托管订阅者先见过 IGN）时回滚：处置回到 `SIG_IGN`、不安装、
    不持有窗口。 -/
theorem runtime_not_installed_rolls_back_to_inherited_ignore :
    (subscribe .optInMode true false initialHangup).1 =
      { disposition := HangupDisposition.sigIgn, installed := false,
        registryOccupied := false,
        reclaimed := false, holders := 0 } ∧
      (subscribe .optInMode true false initialHangup).2 = SubscribeResult.runtimeNotInstalled := by
  decide

/-- 定理 25（项 3 反例，`legacy_subscribe_model_overclaims_installability`，r2 模型
    失真）：r2 的模型无条件宣称 IGN 注册即已安装并持有窗口；真实 C#
    的重取写与 runtime 补装都可能失败（定理 22/24）。 -/
theorem legacy_subscribe_model_overclaims_installability :
    (subscribeNewLegacyUnconditional initialHangup).installed = true ∧
      (subscribe .optInMode false true initialHangup).1.installed = false := by
  decide

/-- 定理 26（`reclaimed_sighup_still_delayed_by_starved_pool`，已知限制）：
    重取只解决“已忽略信号被咽下”；SIGHUP 的托管派发仍走线程池队列，池被完全
    冻结时交付被搁置。本修复不声称任意 starvation 下的 SIGHUP liveness。 -/
theorem reclaimed_sighup_still_delayed_by_starved_pool
    (exitOnSecond callbacksCompleted : Bool) (count : Nat) :
    let m := (subscribe .optInMode true true initialHangup).1
    (deliverSighup m.installed PoolState.starved exitOnSecond callbacksCompleted count
      initialMachine).2 = true ∧
      ((deliverSighup m.installed PoolState.starved exitOnSecond callbacksCompleted count
      initialMachine).1).cancelled = initialMachine.cancelled := by
  simp [subscribe, initialHangup, deliverSighup]

/-! ## 信号通道边界（修复不改 SIGINT/SIGTERM） -/

/-- 关停信号词汇。 -/
inductive ShutdownSignal where
  | sighup
  | sigint
  | sigterm
  deriving DecidableEq, Repr

/-- 托管处理器的派发通道：专用线程（终止类信号）或线程池队列（SIGHUP）。 -/
inductive DispatchLane where
  | dedicatedThread
  | poolQueue
  deriving DecidableEq, Repr

def signalLane : ShutdownSignal → DispatchLane
  | .sighup => .poolQueue
  | _ => .dedicatedThread

def laneFires (lane : DispatchLane) (pool : PoolState) : Bool :=
  match lane with
  | .dedicatedThread => true
  | .poolQueue => pool == .healthy

/-- 定理 27（`terminate_signal_lanes_unchanged`）：SIGINT/SIGTERM 仍走专用线程，
    任意池状态下可达；修复只改 SIGHUP 的处置准入。 -/
theorem terminate_signal_lanes_unchanged (pool : PoolState) :
    laneFires (signalLane .sigint) pool = true ∧
      laneFires (signalLane .sigterm) pool = true := by
  simp [signalLane, laneFires]

/-- 定理 28（`sighup_lane_keeps_pool_dependency`）：SIGHUP 当前通道是线程池队列。 -/
theorem sighup_lane_keeps_pool_dependency : signalLane .sighup = .poolQueue := rfl

/-! ## OnSignal 与回调隔离（修复前后语义） -/

/-- 定理 29（`first_signal_never_forces_exit`）：首信号在回调返回后只取消令牌、
    不强制退出。 -/
theorem first_signal_never_forces_exit (exitOnSecond : Bool) :
    (onSignal exitOnSecond true 1 initialMachine).cancelled = true ∧
      (onSignal exitOnSecond true 1 initialMachine).exitCode = none := by
  simp [onSignal, initialMachine]

/-- 定理 30（`first_signal_cancellation_waits_for_callbacks`）：首个信号的宿主回调
    尚未返回时 `CTS.Cancel` 还没执行，`cancelled` 必须仍为 `false`；模型不假设
    回调 liveness。 -/
theorem first_signal_cancellation_waits_for_callbacks (exitOnSecond : Bool) :
    (onSignal exitOnSecond false 1 initialMachine).cancelled = false := by
  simp [onSignal, initialMachine]

/-- 定理 31（`legacy_model_overclaims_cancellation_on_forced_exit`，建模错误反例）：
    旧模型把第二信号的 `cancelled` 强制为 true；真实 C# 的第二信号直接
    `Environment.Exit(130)`、不调用 `Cancel`，首回调阻塞时 `cancelled` 仍为 false。 -/
theorem legacy_model_overclaims_cancellation_on_forced_exit :
    (onSignalLegacy true 2 initialMachine).cancelled = true ∧
      (onSignal true false 2 initialMachine).cancelled = false := by
  simp [onSignalLegacy, onSignal, initialMachine]

/-- 定理 32（`blocked_first_callback_forces_exit_without_cancellation`）：首个回调
    永久阻塞时，第二信号仍以 130 强制退出，但 `cancelled` 保持 false——取消可达
    与强制退出是两个轴。 -/
theorem blocked_first_callback_forces_exit_without_cancellation :
    (onSignal true false 2 initialMachine).cancelled = false ∧
      (onSignal true false 2 initialMachine).exitCode = some 130 := by
  simp [onSignal, initialMachine]

/-- 定理 33（`second_signal_forces_exit_130`）：第二信号在 `exitOnSecond` 时以
    130 强制退出（不运行宿主回调），且不把未发生的取消写成已发生。 -/
theorem second_signal_forces_exit_130 :
    (onSignal true true 2 initialMachine).cancelled = false ∧
      (onSignal true true 2 initialMachine).exitCode = some 130 := by
  simp [onSignal, initialMachine]

/-- 定理 34（`second_signal_without_force_exit_keeps_running`）：Desktop 等
    `exitOnSecond = false` 的实例在第二信号后不强制退出、也不取消。 -/
theorem second_signal_without_force_exit_keeps_running :
    (onSignal false true 2 initialMachine).cancelled = false ∧
      (onSignal false true 2 initialMachine).exitCode = none := by
  simp [onSignal, initialMachine]

/-- 定理 35（`disposed_instance_ignores_signal`）：`Dispose` 后的迟到派发被
    `disposed` 轴拒绝：不计数、不回调、不替代新宿主退出。 -/
theorem disposed_instance_ignores_signal
    (exitOnSecond callbacksCompleted : Bool) (count : Nat) (m : ShutdownMachine)
    (h : m.disposed = true) :
    onSignal exitOnSecond callbacksCompleted count m = m := by
  simp [onSignal, h]

/-- 多播回调的调用计数：`throwsAt = some i` 表示第 i 个回调抛出。旧规则把整条
    多播一次调用，抛出处之后的回调被跳过；新规则每条独立 `try/catch`。 -/
def oldCallbackRuns (count : Nat) (throwsAt : Option Nat) : Nat :=
  match throwsAt with
  | none => count
  | some index => if index < count then index + 1 else count

def newCallbackRuns (count : Nat) (_throwsAt : Option Nat) : Nat := count

/-- 定理 36（`old_multicast_skips_callbacks_after_the_throwing_one`，旧规则反例）：
    旧实现只调用到抛出处，剩余已登记回调被跳过。 -/
theorem old_multicast_skips_callbacks_after_the_throwing_one
    (count index : Nat) (h : index + 2 ≤ count) :
    oldCallbackRuns count (some index) < count := by
  have hIndex : index < count := by omega
  have hSucc : index + 1 < count := by omega
  simp [oldCallbackRuns, hIndex, hSucc]

/-- 定理 37（`new_multicast_runs_every_callback`）：逐条隔离后每个回调都被调用，
    一个失败不跳过其余。 -/
theorem new_multicast_runs_every_callback (count : Nat) (throwsAt : Option Nat) :
    newCallbackRuns count throwsAt = count := rfl

/-- 令牌取消的结果：旧规则让回调的 `AggregateException` 冒出，新规则吸收后仍然
    是已取消。 -/
inductive CancelOutcome where
  | cancelled
  | threw
  deriving DecidableEq, Repr

def cancelOld (tokenCallbackThrows : Bool) : CancelOutcome :=
  if tokenCallbackThrows then CancelOutcome.threw else CancelOutcome.cancelled

def cancelNew (_tokenCallbackThrows : Bool) : CancelOutcome := CancelOutcome.cancelled

/-- 定理 38（`cancel_new_still_cancels_when_a_token_callback_throws`）：令牌回调
    抛出的 `AggregateException` 被吸收，取消态仍达成。 -/
theorem cancel_new_still_cancels_when_a_token_callback_throws (throws : Bool) :
    cancelNew throws = CancelOutcome.cancelled := rfl

/-- 定理 39（`cancel_old_propagates_when_a_token_callback_throws`，旧规则反例）：
    旧实现让聚合异常穿过信号派发路径。 -/
theorem cancel_old_propagates_when_a_token_callback_throws :
    cancelOld true = CancelOutcome.threw := rfl

/-- 消费证据轴：`Dispose` 恢复 `SIG_DFL` 后，SIGHUP 的内核默认动作是终止
    （退出码 128 + 1 = 129）；隔离子进程用例 `unarmed-default` 以真实退出码钉住。 -/
def defaultTerminate (m : ShutdownMachine) (signo : Nat) : ShutdownMachine :=
  { m with exitCode := some (128 + signo) }

/-- 定理 40（`unarmed_sighup_default_terminates`）：Dispose 后的默认处置终止值。 -/
theorem unarmed_sighup_default_terminates (m : ShutdownMachine) :
    (defaultTerminate m 1).exitCode = some 129 := by
  rfl

/-! ## 模式轴（2026-10-24 用户决策）：默认尊重与显式 opt-in -/

/-- 定理 41（`default_mode_respects_inherited_ignore`）：默认模式对继承的
    `SIG_IGN` 不写处置、不创建注册、不占 runtime 登记、不持有窗口，结局如实标记
    `respectedIgnored`。 -/
theorem default_mode_respects_inherited_ignore (resetOk runtimeInstalled : Bool) :
    (subscribe .defaultMode resetOk runtimeInstalled initialHangup).1 =
      { disposition := HangupDisposition.sigIgn
        installed := false
        registryOccupied := false
        reclaimed := false
        holders := 0 } ∧
      (subscribe .defaultMode resetOk runtimeInstalled initialHangup).2
        = SubscribeResult.respectedIgnored := by
  simp [subscribe, initialHangup]

/-- 定理 42（`default_mode_sighup_stays_ignored_even_on_healthy_pool`）：默认
    模式下继承忽略的 SIGHUP 即使在健康池也不取消、不退出——与旧规则“被吞”的
    区别在于这是启动者明确意图，且有稳定诊断可观察。 -/
theorem default_mode_sighup_stays_ignored_even_on_healthy_pool
    (exitOnSecond callbacksCompleted : Bool) (count : Nat) :
    let m := (subscribe .defaultMode true true initialHangup).1
    (deliverSighup m.installed PoolState.healthy exitOnSecond callbacksCompleted count
      initialMachine).2 = true := by
  simp [subscribe, initialHangup, deliverSighup]

/-- 定理 43（`legacy_default_reclaim_overwrote_inherited_ignore`，旧默认反例）：
    2026-10-24 模式化前，默认模式无条件按 opt-in 行为把继承的 `SIG_IGN` 重取成
    `SIG_DFL`，违背“默认尊重启动者意图”；修复后同一输入保持 `SIG_IGN`。 -/
theorem legacy_default_reclaim_overwrote_inherited_ignore :
    (subscribeLegacyDefaultReclaims true true initialHangup).1.disposition
      = HangupDisposition.sigDfl ∧
      (subscribe .defaultMode true true initialHangup).1.disposition
        = HangupDisposition.sigIgn := by
  simp [subscribeLegacyDefaultReclaims, subscribe, initialHangup]

/-- 定理 44（`default_mode_does_not_occupy_the_runtime_registry_so_opt_in_installs`）：
    默认实例不创建挂在 `SIG_IGN` 上的死注册（不占 runtime 登记），随后的显式
    opt-in 仍能真正重取并安装；这是“不占住已安装登记”模式的直接性质。 -/
theorem default_mode_does_not_occupy_the_runtime_registry_so_opt_in_installs :
    let afterDefault := (subscribe .defaultMode true true initialHangup).1
    afterDefault.registryOccupied = false ∧
      (subscribe .optInMode true true afterDefault).1.installed = true ∧
      (subscribe .optInMode true true afterDefault).2 = SubscribeResult.registered := by
  simp [subscribe, initialHangup]

/-- 定理 45（`legacy_dead_registration_blocks_later_opt_in`，旧规则反例）：
    旧规则的注册挂在 `SIG_IGN` 上（不派发）却占住 runtime 登记；随后的 opt-in
    重取后 runtime 不补装，安装验证守卫回滚 `SIG_IGN`——不把进程留在“默认终止
    但没人派发”的 `SIG_DFL` 上（与夹具 `existing-managed-before-reclaim` 同型）。 -/
theorem legacy_dead_registration_blocks_later_opt_in :
    let afterOld := subscribeOld initialHangup
    afterOld.installed = false ∧ afterOld.registryOccupied = true ∧
      (subscribe .optInMode true true afterOld).2 = SubscribeResult.runtimeNotInstalled ∧
      (subscribe .optInMode true true afterOld).1.disposition
        = HangupDisposition.sigIgn := by
  simp [subscribeOld, runtimeInstalls, subscribe, initialHangup]

/-- 定理 46（`opt_in_then_default_shares_the_window_and_last_release_restores`）：
    先 opt-in 后默认参与：处置是进程级资源，默认实例在重取窗口打开时注册并持有
    窗口；中间退订不写回，最后一个退订才恢复继承的 `SIG_IGN`。 -/
theorem opt_in_then_default_shares_the_window_and_last_release_restores :
    let optIn := (subscribe .optInMode true true initialHangup).1
    let both := (subscribe .defaultMode true true optIn).1
    both.holders = 2 ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := both.disposition
          installed := true
          registryOccupied := true
          reclaimed := both.reclaimed
          holders := both.holders }).reclaimed = true ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := both.disposition
          installed := true
          registryOccupied := true
          reclaimed := both.reclaimed
          holders := both.holders }).holders = 1 ∧
      (releaseReclaim (some HangupDisposition.sigDfl) none true
        { disposition := HangupDisposition.sigDfl
          installed := true
          registryOccupied := true
          reclaimed := true
          holders := 1 }).disposition = HangupDisposition.sigIgn := by
  simp [subscribe, initialHangup, releaseReclaim]

/-- 定理 47（`reset_failure_preserves_existing_registry_occupation`，r5 针对回归）：
    重取写失败（`resetOk = false`）时立即返回 `resetFailed`：不触碰 runtime 登记已
    有的占用（已有托管登记保持 `registryOccupied = true`）、处置保持 `SIG_IGN`、
    不安装、不持有窗口——绝不把重取失败假称成 runtime 拒装。 -/
theorem reset_failure_preserves_existing_registry_occupation :
    (subscribe .optInMode false true { initialHangup with registryOccupied := true }).2
      = SubscribeResult.resetFailed ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).1.registryOccupied
        = true ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).1.disposition
        = HangupDisposition.sigIgn ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).1.installed
        = false ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).1.reclaimed
        = false := by
  simp [subscribe, initialHangup]

/-- 定理 48（`reset_failure_never_claims_runtime_refusal`，一般回归）：任意状态、
    任意 `runtimeInstalled`，重取写失败的结局都不是 `runtimeNotInstalled`——
    “runtime 拒装”只能在重取写成功之后才可被报告。 -/
theorem reset_failure_never_claims_runtime_refusal
    (installed occupied reclaimed : Bool) (d : HangupDisposition) (holders : Nat)
    (runtimeInstalled : Bool) :
    let m : HangupRegistration :=
      { disposition := d, installed := installed, registryOccupied := occupied,
        reclaimed := reclaimed, holders := holders }
    (subscribe .optInMode false runtimeInstalled m).2 ≠ SubscribeResult.runtimeNotInstalled := by
  cases reclaimed <;> cases d <;> simp [subscribe]

/-- 定理 49（`reset_failure_preserves_existing_state`，一般回归）：`SIG_IGN` 起步时
    重取写失败完整保留原状态轴（runtime 登记、持有者计数、处置），只把
    `installed` 归位 false。 -/
theorem reset_failure_preserves_existing_state
    (installed occupied : Bool) (holders : Nat) (runtimeInstalled : Bool) :
    let m : HangupRegistration :=
      { disposition := HangupDisposition.sigIgn, installed := installed,
        registryOccupied := occupied, reclaimed := false, holders := holders }
    (subscribe .optInMode false runtimeInstalled m).2 = SubscribeResult.resetFailed ∧
      (subscribe .optInMode false runtimeInstalled m).1.registryOccupied = occupied ∧
      (subscribe .optInMode false runtimeInstalled m).1.holders = holders ∧
      (subscribe .optInMode false runtimeInstalled m).1.disposition
        = HangupDisposition.sigIgn := by
  simp [subscribe]

/-- 定理 50（`legacy_subscribe_conflates_reset_failure_with_occupied_registry`，
    r5 前旧模型反例）：旧模型先查 `registryOccupied` 再看重取写，把“重取失败 +
    已有登记”错误报告成 `runtimeNotInstalled`（假称 runtime 拒装、掩盖重取失败）；
    真实 C# 先 `TrySetDefault`，失败立即返回 `resetFailed` 并保留登记。 -/
theorem legacy_subscribe_conflates_reset_failure_with_occupied_registry :
    (subscribeLegacyOccupiedBeforeReset false true { initialHangup with registryOccupied := true }).2
      = SubscribeResult.runtimeNotInstalled ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).2
        = SubscribeResult.resetFailed ∧
      (subscribe .optInMode false true { initialHangup with registryOccupied := true }).1.registryOccupied
        = true ∧
      (subscribeLegacyOccupiedBeforeReset false true { initialHangup with registryOccupied := true }).1.registryOccupied
        = true := by
  decide

/-! ## Windows console Dispose 与在途派发的锁序（修复：先等在途派发再退订）

Windows 上关停通道走 `Console.CancelKeyPress`：.NET `Console` 的事件 add/remove
访问器持有 `Console` 内部同步锁，注销最后一个处理器时会同步
`PosixSignalRegistration.Dispose()` → `SetConsoleCtrlHandler(remove)`，其可观察
语义是「在途 ctrl 处理器返回前阻塞」。派发线程（Windows 为 console ctrl 事件
创建）首次触碰 `Console.Error` 等需要 `Console` 惰性初始化的成员时要取同一把
锁。旧协议里 Dispose 线程 D 持有 `consoleSync` 等在途派发（`ctrlDispatch`）清空、
派发线程 C 占着 `ctrlDispatch` 等 `consoleSync`——锁序反转死锁（Windows 11 /
.NET 10.0.401 实机：纯 .NET 探针 15/15 卡死，预热 `Console.Error` 后 0/15；
详见 findings/windows-console-dispose-dispatch-deadlock.md）。新协议把等待挪到取
`consoleSync` 之前（在 `_lifecycle` 上等 `inFlight` 清空，不持 `Console` 锁），
消除反转；等待本身不比旧协议更易永久阻塞——旧协议的 remove 本来就会等在途
处理器返回。

两线程有限状态模型：D（disposer）与 C（dispatcher）；资源 `consoleSync`（.NET
`Console` 内部锁，仅 D 长持有）与 `ctrlDispatch`（在途处理器占用的派发锁，
模型化为 `inFlight`）；`needsSync` 参数化「C 在派发中是否需要 `consoleSync`」
（例如令牌回调里首次 `Console.Error` 访问）。`_lifecycle` 只用于 D 的等待与在
途登记，不参与与 `consoleSync` 的任何循环，故抽象为转移的使能条件而不建模为
资源。同线程豁免（宿主回调/await 续体在 C 的线程上内联调用 Dispose 时不等
自己）在两线程模型里不出现：D 与 C 恒为不同线程，豁免只防止 Dispose 自锁，
不改变跨线程等待语义。

建模抽象（登记清除早于派发锁释放）：C# 里 `_consoleDispatchThreads` 的登记在
我们的托管处理器（`OnConsoleSignal` 的 try 体）返回时就清除，而 Windows 的派发
锁（`ctrlDispatch`）要等 `HandlerRoutine` 整体返回才释放；模型把两者合并成一
个 `inFlight`。该合并对「是否死锁」可靠：C 对 `consoleSync` 的请求只发生在
托管回调内部，因此必然落在登记窗口内（请求窗口 ⊆ 登记窗口 ⊆ 派发锁窗口）；
修复后 D 在取 `consoleSync` 之前已等到登记清空，此后 C 不会再请求
`consoleSync`（剩余只是 `Console.HandlePosixSignal` / `HandlerRoutine` 的收尾），
D 再在 remove 里等派发锁释放不会构成循环。合并既不会漏掉危险重叠，也不会
制造虚假死锁。回归定理（54–56）覆盖两种初始现场：C 已在派发（实机死锁现场）
与 C 尚未入场（ctrl 事件未到达），各对 `needsSync` 两种取值。 -/

/-- 线程 D（disposer）的程序计数：未开始 Dispose；新协议先在 `_lifecycle` 上
    等在途派发清空；持有 `consoleSync`（`Console.CancelKeyPress -=` 的 remove
    访问器内部）等 remove 完成；完成。 -/
inductive CtrlDisposerPos where
  | dIdle
  | dWaitDispatch
  | dHasSync
  | dDone
  deriving DecidableEq, BEq, Repr

/-- 线程 C（dispatcher）的程序计数：未进入派发；派发中（占用 `ctrlDispatch`）；
    等 `consoleSync`（首次初始化 `Console.Error` 被挡住）；完成。 -/
inductive CtrlDispatcherPos where
  | cIdle
  | cDispatching
  | cBlockedOnSync
  | cDone
  deriving DecidableEq, BEq, Repr

/-- 锁序现场状态：两个线程位置、`consoleSync` 是否被 D 持有、`inFlight`
    （`ctrlDispatch` 是否被 C 占用）与参数 `needsSync`。 -/
structure CtrlDisposeState where
  dPos : CtrlDisposerPos
  cPos : CtrlDispatcherPos
  consoleSync : Bool
  inFlight : Bool
  needsSync : Bool
  deriving DecidableEq, BEq, Repr

/-- D 的一步：旧协议从 `dIdle` 直接取 `consoleSync`（remove 访问器持锁）；新协议
    先进入 `dWaitDispatch`（不持 `Console` 锁），等 `inFlight` 清空才取
    `consoleSync`；`dHasSync` 上 remove 阻塞到 `inFlight` 清空后完成并释放锁。
    返回原状态表示该线程当前无法推进。 -/
def ctrlDisposerStep (newProtocol : Bool) (s : CtrlDisposeState) : CtrlDisposeState :=
  match s.dPos with
  | .dIdle =>
      if newProtocol then { s with dPos := .dWaitDispatch }
      else { s with dPos := .dHasSync, consoleSync := true }
  | .dWaitDispatch =>
      if s.inFlight then s else { s with dPos := .dHasSync, consoleSync := true }
  | .dHasSync =>
      if s.inFlight then s else { s with dPos := .dDone, consoleSync := false }
  | .dDone => s

/-- C 的一步：进入派发要求 D 尚未开始 Dispose（`_disposed` 拒绝迟入场）且
    `ctrlDispatch` 空闲；`needsSync = true` 时派发中要取 `consoleSync`——被 D
    持有则进入 `cBlockedOnSync`，取到则（短暂借用并归还后）完成；`needsSync =
    false` 直接完成。返回原状态表示该线程当前无法推进。 -/
def ctrlDispatcherStep (s : CtrlDisposeState) : CtrlDisposeState :=
  match s.cPos with
  | .cIdle =>
      if s.dPos == .dIdle && !s.inFlight then
        { s with cPos := .cDispatching, inFlight := true }
      else s
  | .cDispatching =>
      if s.needsSync && s.consoleSync then { s with cPos := .cBlockedOnSync }
      else { s with cPos := .cDone, inFlight := false }
  | .cBlockedOnSync =>
      if s.consoleSync then s else { s with cPos := .cDone, inFlight := false }
  | .cDone => s

/-- 一次交错：任一可推进的线程走一步（至多两个后继）。 -/
def ctrlDisposeStep (newProtocol : Bool) (s : CtrlDisposeState) : List CtrlDisposeState :=
  (if ctrlDisposerStep newProtocol s != s then [ctrlDisposerStep newProtocol s] else [])
    ++ (if ctrlDispatcherStep s != s then [ctrlDispatcherStep s] else [])

/-- 死锁状态：没有任何线程能推进，且要么 D 未完成、要么 C 已进入派发却未完成
    （`cDispatching` / `cBlockedOnSync`）。C 停在 `cIdle`（从未收到派发请求）
    是静止而非死锁——真实现场里 ctrl 派发线程根本不存在，D 独自完成退订是
    正常终止。 -/
def ctrlDisposeDeadlocked (newProtocol : Bool) (s : CtrlDisposeState) : Bool :=
  ctrlDisposeStep newProtocol s == []
    && (s.dPos != .dDone || s.cPos == .cDispatching || s.cPos == .cBlockedOnSync)

/-- 可达集（BFS + fuel）：状态空间至多 4×4×2×2×2 = 128，且两个线程的位置各自
    单调前进（无环），fuel 8 远超直径；无去重的列表长度 ≤ 2^fuel，`decide` 可在
    内核内完整求值。 -/
def ctrlDisposeReachable (newProtocol : Bool) :
    Nat → CtrlDisposeState → List CtrlDisposeState
  | 0, s => [s]
  | fuel + 1, s =>
      let nexts := (ctrlDisposeStep newProtocol s).filter (fun t => t != s)
      s :: nexts.flatMap (ctrlDisposeReachable newProtocol fuel)

/-- Lead 实机现场：C 已进入派发（在途），D 刚开始 Dispose；`needsSync` 由定理
    分别取 true/false。 -/
def ctrlDisposeInitial (needsSync : Bool) : CtrlDisposeState where
  dPos := .dIdle
  cPos := .cDispatching
  consoleSync := false
  inFlight := true
  needsSync := needsSync

/-- 第二种初始现场：C 尚未进入派发（ctrl 事件未到达，`cIdle` / `inFlight =
    false`），D 未开始 Dispose——覆盖「Dispose 与首次派发同时起步」的交错。 -/
def ctrlDisposeInitialCIdle (needsSync : Bool) : CtrlDisposeState where
  dPos := .dIdle
  cPos := .cIdle
  consoleSync := false
  inFlight := false
  needsSync := needsSync

/-- 同一 `needsSync` 下的两种初始现场。 -/
def ctrlDisposeEntryInitials (needsSync : Bool) : List CtrlDisposeState :=
  [ctrlDisposeInitial needsSync, ctrlDisposeInitialCIdle needsSync]

/-- 回归定理的完整初始集：两种现场 × `needsSync` 两值，共 4 个。 -/
def ctrlDisposeInitials : List CtrlDisposeState :=
  ctrlDisposeEntryInitials true ++ ctrlDisposeEntryInitials false

/-- 定理 51（修复前反例，`legacy_console_dispose_dispatch_deadlock_trajectory`）：
    旧协议下从「C 已进入派发、D 刚开始 Dispose」出发的具体轨迹——D 先取
    `consoleSync`（remove 访问器持锁），C 派发中需要 `consoleSync`（首次初始化
    `Console.Error`）被挡住——两步到达死锁状态：D 持 `consoleSync` 等 `inFlight`
    清空、C 占 `ctrlDispatch` 等 `consoleSync`，双方都无法推进且都未完成。 -/
theorem legacy_console_dispose_dispatch_deadlock_trajectory :
    let s0 := ctrlDisposeInitial true
    let s1 := ctrlDisposerStep false s0
    let s2 := ctrlDispatcherStep s1
    (ctrlDisposeStep false s0).contains s1 = true ∧
      (ctrlDisposeStep false s1).contains s2 = true ∧
      ctrlDisposeDeadlocked false s2 = true := by
  decide

/-- 定理 52（修复前反例，`legacy_console_dispose_dispatch_deadlock_reachable`）：
    旧协议的可达集里存在死锁状态（BFS 全枚举，`decide` 验证）。 -/
theorem legacy_console_dispose_dispatch_deadlock_reachable :
    ((ctrlDisposeReachable false 8 (ctrlDisposeInitial true)).any
      (ctrlDisposeDeadlocked false)) = true := by
  decide

/-- 定理 53（触发条件，`legacy_console_dispose_without_sync_need_completes`）：
    旧协议在 `needsSync = false`（派发不触碰 `Console` 惰性初始化成员）时，从
    两种初始现场（C 已在派发 / C 尚未入场）出发都没有死锁且两线程都能完成——
    锁序反转的触发条件正是 C 在派发中需要 `consoleSync`。 -/
theorem legacy_console_dispose_without_sync_need_completes :
    (ctrlDisposeEntryInitials false).all (fun s0 =>
      ((ctrlDisposeReachable false 8 s0).any
        (fun s => ctrlDisposeDeadlocked false s)) = false
        && ((ctrlDisposeReachable false 8 s0).any
              (fun s => s.dPos == .dDone && s.cPos == .cDone)) = true) = true := by
  decide

/-- 定理 54（修复后回归，`console_dispose_waits_outside_console_lock_never_deadlocks`）：
    新协议下对两种初始现场（C 已在派发 / C 尚未入场）× `needsSync` 两种取值，
    全部可达状态都不是死锁：D 在不持 `consoleSync` 的位置等 `inFlight` 清空，
    取 `consoleSync` 时 C 已不可能再入场（`_disposed` 拒绝迟入场），两个锁不可
    能被交叉持有。 -/
theorem console_dispose_waits_outside_console_lock_never_deadlocks :
    (ctrlDisposeInitials.all (fun s0 =>
      ((ctrlDisposeReachable true 8 s0).any
        (fun s => ctrlDisposeDeadlocked true s)) = false)) = true := by
  decide

/-- 定理 55（修复后 liveness，`console_dispose_waits_outside_console_lock_both_threads_complete`）：
    新协议下对两种初始现场 × `needsSync` 两种取值，两线程都完成的终态可达
    （C 未入场的现场走「C 先入场」的交错）——新等待只是把「等在途派发返回」
    挪到不持 `Console` 锁的位置，不引入新的永久阻塞。 -/
theorem console_dispose_waits_outside_console_lock_both_threads_complete :
    (ctrlDisposeInitials.all (fun s0 =>
      ((ctrlDisposeReachable true 8 s0).any
        (fun s => s.dPos == .dDone && s.cPos == .cDone)) = true)) = true := by
  decide

/-- 定理 56（修复后结构不变式，`console_dispose_sync_blocked_state_unreachable`）：
    新协议下对两种初始现场 × `needsSync` 两种取值，C 被 `consoleSync` 挡住的
    `cBlockedOnSync` 状态不可达——D 取 `consoleSync` 前 `inFlight` 必已清空，
    且此后 C 不能再入场；这正是定理 54 无死锁的机制。 -/
theorem console_dispose_sync_blocked_state_unreachable :
    (ctrlDisposeInitials.all (fun s0 =>
      ((ctrlDisposeReachable true 8 s0).all
        (fun s => s.cPos != .cBlockedOnSync)) = true)) = true := by
  decide

end LongeFormal.Cordis

/-!
## 模型审查反例复现（Lead 的 `ModelReview.lean` / `RestoreGuardReview.lean` 同型检查）

- 第二信号轴（r1 模型失真）：`(onSignal true false 2 …).cancelled` = `false`、
  `.exitCode` = `some 130`；旧模型 `onSignalLegacy` 强制 `cancelled = true`。
- 项 2（r2 模型失真）：守卫查询看到 foreign 时，r2 `releaseReclaim` 因
  `takeover = some` 仍尝试写（`true`）；修复后模型同一输入不写（`false`）。
- 项 1（修复前 C# 语义）：查询失败被混同为“非 SIG_DFL”→ 静默清 pending
  （`false`）；修复后保留 pending（`true`）。
- 模式轴（2026-10-24 用户决策）：默认模式对继承 `SIG_IGN` 返回 `respectedIgnored`
  且处置不变；旧默认无条件重取成 `sigDfl`；旧规则的死注册占住 runtime 登记，
  随后 opt-in 走 `runtimeNotInstalled` 回滚。r5 返工：重取写失败优先于登记检查，
  旧模型（`subscribeLegacyOccupiedBeforeReset`）把“重取失败 + 已有登记”跟报成
  `runtimeNotInstalled` 且清空 `registryOccupied`，修复后同一输入返回
  `resetFailed` 且保留登记。
-/

#eval (LongeFormal.Cordis.onSignal true false 2 LongeFormal.Cordis.initialMachine).cancelled
#eval (LongeFormal.Cordis.onSignal true false 2 LongeFormal.Cordis.initialMachine).exitCode
#eval (LongeFormal.Cordis.onSignalLegacy true 2 LongeFormal.Cordis.initialMachine).cancelled
#eval (LongeFormal.Cordis.releaseReclaimLegacyUnguardedTakeover
    (some .foreignHandler) true
    { disposition := .foreignHandler, installed := false, registryOccupied := false, reclaimed := true, holders := 1 }).restoreAttempted
#eval (LongeFormal.Cordis.releaseReclaim (some .foreignHandler)
    (some .foreignHandler) true
    { disposition := .foreignHandler, installed := false, registryOccupied := false, reclaimed := true, holders := 1 }).restoreAttempted
#eval (LongeFormal.Cordis.releaseReclaimLegacyQueryConflation none true
    { disposition := .sigDfl, installed := false, registryOccupied := false, reclaimed := true, holders := 1 }).reclaimed
#eval (LongeFormal.Cordis.releaseReclaim none none true
    { disposition := .sigDfl, installed := false, registryOccupied := false, reclaimed := true, holders := 1 }).reclaimed
#eval (LongeFormal.Cordis.subscribe .defaultMode true true LongeFormal.Cordis.initialHangup).2
#eval (LongeFormal.Cordis.subscribeLegacyDefaultReclaims true true
    LongeFormal.Cordis.initialHangup).1.disposition
#eval (LongeFormal.Cordis.subscribe .optInMode true true
    (LongeFormal.Cordis.subscribeOld LongeFormal.Cordis.initialHangup)).2
#eval (LongeFormal.Cordis.subscribe .optInMode false true
    { LongeFormal.Cordis.initialHangup with registryOccupied := true }).2
#eval (LongeFormal.Cordis.subscribeLegacyOccupiedBeforeReset false true
    { LongeFormal.Cordis.initialHangup with registryOccupied := true }).2
#eval (LongeFormal.Cordis.subscribeLegacyOccupiedBeforeReset false true
    { LongeFormal.Cordis.initialHangup with registryOccupied := true }).1.registryOccupied

/-!
## Windows console Dispose/派发锁序反例复现（修复前后对照）

- 轨迹（定理 51）：旧协议下 D 先取 `consoleSync`，C 派发中需要锁被挡住
  （`cBlockedOnSync`）→ 死锁状态（无任何可推进线程且未全部完成）。
- 可达集（定理 52/54）：旧协议 `needsSync=true` 存在死锁可达状态（`true`）；
  新协议两种 `needsSync` 取值都无死锁（`false`）。
- 完成性（定理 55）：新协议两种 `needsSync` 取值下两线程都完成的终态可达（`true`）。
- 第二初始现场（C 尚未入场，`ctrlDisposeInitialCIdle`）：旧协议 `needsSync=true`
  死锁同样可达（C 先入场的交错，`true`）；旧协议 `needsSync=false` 与新协议两种
  取值都无死锁且可完成（定理 53/54/55/56 对该现场同样成立）。
-/

#eval LongeFormal.Cordis.ctrlDisposeInitial true
#eval (LongeFormal.Cordis.ctrlDisposerStep false (LongeFormal.Cordis.ctrlDisposeInitial true)).dPos
#eval (LongeFormal.Cordis.ctrlDispatcherStep
    (LongeFormal.Cordis.ctrlDisposerStep false (LongeFormal.Cordis.ctrlDisposeInitial true))).cPos
#eval (LongeFormal.Cordis.ctrlDisposeDeadlocked false
    (LongeFormal.Cordis.ctrlDispatcherStep
      (LongeFormal.Cordis.ctrlDisposerStep false (LongeFormal.Cordis.ctrlDisposeInitial true))))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable false 8 (LongeFormal.Cordis.ctrlDisposeInitial true)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked false s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable false 8 (LongeFormal.Cordis.ctrlDisposeInitial false)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked false s
      || (s.dPos == .dDone && s.cPos == .cDone)))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitial true)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked true s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitial false)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked true s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitial true)).any
    (fun s => s.dPos == .dDone && s.cPos == .cDone))
#eval LongeFormal.Cordis.ctrlDisposeInitialCIdle true
#eval ((LongeFormal.Cordis.ctrlDisposeReachable false 8 (LongeFormal.Cordis.ctrlDisposeInitialCIdle true)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked false s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable false 8 (LongeFormal.Cordis.ctrlDisposeInitialCIdle false)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked false s
      || (s.dPos == .dDone && s.cPos == .cDone)))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitialCIdle true)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked true s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitialCIdle false)).any
    (fun s => LongeFormal.Cordis.ctrlDisposeDeadlocked true s))
#eval ((LongeFormal.Cordis.ctrlDisposeReachable true 8 (LongeFormal.Cordis.ctrlDisposeInitialCIdle true)).any
    (fun s => s.dPos == .dDone && s.cPos == .cDone))
