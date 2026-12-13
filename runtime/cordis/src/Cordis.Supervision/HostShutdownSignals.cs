using System.Runtime.InteropServices;

namespace Cordis.Supervision;

/// <summary>管理宿主 Ctrl-C 与 POSIX 关停信号，并提供统一取消令牌。</summary>
/// <remarks>
/// <para>
/// POSIX 关停通道的组成：SIGINT/SIGTERM/SIGHUP 各注册一个
/// <see cref="PosixSignalRegistration"/>，首个信号取消 <see cref="Token"/>，第二个信号
/// 默认以 130 强制退出（Desktop 传 <c>exitOnSecondSignal: false</c> 保留自身策略）。
/// Windows 走 <see cref="Console.CancelKeyPress"/>：console 事件由 Windows 在专用派发
/// 线程上执行托管处理器（<see cref="OnConsoleSignal"/> 在 <c>_lifecycle</c> 下登记
/// 在途派发）；<see cref="Dispose"/> 在退订前先等其它线程上的在途派发返回，避免与
/// .NET <c>Console</c> 内部同步锁构成锁序反转（详见 <see cref="Dispose"/> 的说明）。
/// </para>
/// <para>
/// <b>SIGHUP 重取是显式 opt-in（2026-10-24 用户决策）</b>：默认
/// （<c>reclaimInheritedSighup: false</c>）尊重继承的忽略处置——.NET 运行时保留
/// 进程启动时继承的忽略处置（<c>pal_signal.c</c> “We respect ignored signals”），
/// 对已忽略的信号不安装托管 handler。detached / nohup 类启动链会把 SIGHUP 以
/// <c>SIG_IGN</c> 交给宿主，这是启动者的明确意图；默认模式下宿主不写处置、
/// <b>也不创建注册对象</b>（一个挂在 <c>SIG_IGN</c> 上的 <see cref="PosixSignalRegistration"/>
/// 不会派发，还会占住运行时的“已安装”登记，挡住后续显式 opt-in 的真实安装），
/// SIGHUP 保持被忽略并输出稳定诊断。当前处置不是 <c>SIG_IGN</c>（正常交互启动的
/// <c>SIG_DFL</c> 或第三方 handler）时，默认模式照常注册，SIGHUP 仍按关停通道处理。
/// 宿主显式选择 <c>reclaimInheritedSighup: true</c>（CLI/WebHost 的
/// <c>--reclaim-sighup</c>）时，在“且仅在”当前处置是 <c>SIG_IGN</c> 时把它重取为
/// <c>SIG_DFL</c> 再注册；<c>SIG_DFL</c> 与任何第三方 handler 都不动（后者由运行时
/// 先链回原 handler）。最后一个重取参与者退订时，如果当前处置仍是 <c>SIG_DFL</c>
/// （运行时的注册已全部归还），把 <c>SIG_IGN</c> 写回；已被第三方接管的处置保持不动。
/// 重取窗口打开期间（含 pending 重试）后续实例——无论何种模式——注册 SIGHUP 时都
/// 持有该窗口；处置是进程级资源，最后释放者负责恢复继承的忽略。查询/写入对
/// 非协作第三方存在不可消除的 TOCTOU 窗口，见 <see cref="PosixSignalDisposition"/>。
/// </para>
/// <para>
/// <b>已知限制（如实声明）</b>：运行时把 SIGHUP 的托管派发排在
/// <c>ThreadPool.UnsafeQueueUserWorkItem</c>（仅 SIGINT/SIGQUIT/SIGTERM 有专用线程）。
/// 托管线程池被同步阻塞的 worker 完全占满时，SIGHUP 的处理器会延迟执行；SIGINT/
/// SIGTERM 走专用线程不受影响。本类不声称任意 starvation 下的 SIGHUP liveness。
/// </para>
/// <para>
/// <b>回调节点</b>：<see cref="RegisterCallback"/> 的回调在信号派发线程上执行；首次
/// 信号先运行回调再取消令牌，第二信号在 <c>exitOnSecondSignal</c> 时不再运行回调而是
/// 直接 <see cref="Environment.Exit(int)"/>（保证强制退出不被宿主回调阻塞）。每个回调
/// 独立捕获异常（一个失败不跳过其余）；令牌的 <see cref="CancellationTokenSource.Cancel()"/>
/// 回调抛出的 <see cref="AggregateException"/> 被吸收并记录，不阻断关停。回调与
/// stderr 诊断自身可以阻塞——这是宿主契约，不在此层提供超时。
/// </para>
/// </remarks>
public sealed class HostShutdownSignals : IDisposable
{
    /// <summary>SIGHUP 在 Linux 与 macOS 上都是 1。</summary>
    private const int SighupNumber = 1;

    /// <summary>进程级重取窗口的串行化锁；处置是进程级资源，必须跨实例协调。</summary>
    private static readonly object HangupDispositionGate = new();

    /// <summary>本进程是否把继承的 SIGHUP SIG_IGN 重取成了 SIG_DFL。</summary>
    private static bool s_hangupReclaimed;

    /// <summary>重取窗口内尚有活注册的实例数；归零才允许写回 SIG_IGN。</summary>
    private static int s_hangupReclaimHolders;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly bool _exitOnSecondSignal;
    private readonly bool _reclaimInheritedSighup;

    /// <summary>
    /// Windows：当前正在派发 console 事件的托管线程 id 集合（仅在 <c>_lifecycle</c> 下
    /// 增删，可能并发多个）。<see cref="Dispose"/> 据此在退订前等待其它线程上的
    /// 在途派发返回。POSIX 上恒为 <see langword="null"/>。
    /// </summary>
    private readonly HashSet<int>? _consoleDispatchThreads;

    private readonly ConsoleCancelEventHandler? _consoleHandler;
    private readonly object _lifecycle = new();
    private readonly List<PosixSignalRegistration> _registrations = [];
    private Action? _callbacks;
    private int _signalCount;
    private bool _disposed;
    private bool _holdsSighupReclaim;

    private HostShutdownSignals(bool exitOnSecondSignal, bool reclaimInheritedSighup)
    {
        _exitOnSecondSignal = exitOnSecondSignal;
        _reclaimInheritedSighup = reclaimInheritedSighup;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // reclaimInheritedSighup 在 Windows 无 SIGHUP 可言：参数被接受但无效果。
                _consoleDispatchThreads = [];
                _consoleHandler = OnConsoleSignal;
                Console.CancelKeyPress += _consoleHandler;
            }
            else
            {
                Register(PosixSignal.SIGINT);
                Register(PosixSignal.SIGTERM);
                RegisterSighup(_reclaimInheritedSighup);
            }
        }
        catch
        {
            // 构造失败（例如 SIGHUP 注册抛出）：回收已经建立的 SIGINT/SIGTERM 注册与
            // SIGHUP 重取窗口，不留半构造实例的信号注册/持有者泄漏。
            Dispose();
            throw;
        }
    }

    /// <summary>获取第一个关停信号取消的令牌。</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>创建并开始侦听平台支持的关停信号。</summary>
    /// <param name="exitOnSecondSignal">第二个信号是否以 130 强制退出；Desktop 可保留自身策略。</param>
    /// <param name="reclaimInheritedSighup">
    /// 是否显式接管继承的 SIGHUP <c>SIG_IGN</c>（nohup / detached 启动链的明确意图）。
    /// 默认 <see langword="false"/>：尊重忽略处置，SIGHUP 不注册也不取消令牌；<see langword="true"/>
    /// 时仅在观察到 <c>SIG_IGN</c> 的前提下先写 <c>SIG_DFL</c> 再注册，最后一个参与者
    /// 退订后恢复继承的忽略。POSIX 专用；Windows 没有 SIGHUP，参数无效果。
    /// </param>
    public static HostShutdownSignals Create(
        bool exitOnSecondSignal = true,
        bool reclaimInheritedSighup = false) => new(exitOnSecondSignal, reclaimInheritedSighup);

    /// <summary>注册每次信号的宿主回调；返回的对象用于移除回调。</summary>
    public IDisposable RegisterCallback(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_lifecycle)
        {
            _callbacks += callback;
        }

        return new CallbackRegistration(this, callback);
    }

    /// <summary>
    /// 退订全部信号入口、归还重取窗口并释放令牌。Windows console 通道上先在
    /// <c>_lifecycle</c> 上等"其它线程上的在途 console 派发"全部返回，再执行
    /// <see cref="Console.CancelKeyPress"/> 退订；POSIX 通道语义不变。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么先等（触发条件）</b>：.NET <c>Console</c> 的事件 add/remove 访问器持有
    /// <c>Console</c> 内部同步锁，注销最后一个处理器时会同步等待 Windows 在途
    /// ctrl 处理器返回（<c>SetConsoleCtrlHandler(remove)</c> 的可观察语义）。若派发
    /// 线程此刻<b>首次</b>触碰 <c>Console.Error</c> 等需要 <c>Console</c> 惰性初始化的
    /// 成员（例如令牌回调或 <c>ReportCallbackFailure</c> 写 stderr），就要取同一把
    /// 锁：退订线程持 <c>Console</c> 锁等派发返回、派发线程等锁——锁序反转，进程
    /// 死锁。典型触发：令牌回调在派发线程上执行时，主线程已因令牌取消继续往下走
    /// 并调用 <see cref="Dispose"/>（<c>Cancel()</c> 先置令牌再跑回调，回调按 LIFO
    /// 执行）。
    /// </para>
    /// <para>
    /// <b>等待的代价不变</b>：本等待只是把原来发生在 <c>Console.CancelKeyPress -=</c>
    /// 内部（持 <c>Console</c> 锁）的"等在途处理器返回"挪到不持 <c>Console</c> 锁的
    /// 位置，不会让 <see cref="Dispose"/> 比原来更容易永久阻塞——原实现的 remove
    /// 本来就会等到在途处理器返回。
    /// </para>
    /// <para>
    /// <b>同线程豁免</b>：宿主回调或 await 续体可能在 console 派发线程上内联调用
    /// <see cref="Dispose"/>；当前线程自己就在派发中时不等自己，只等其它线程上的
    /// 在途派发。
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_consoleHandler is not null)
            {
                // Windows：退订前等其它线程上的在途 console 派发返回。Monitor.Wait
                // 期间 _lifecycle 被释放，派发线程的 finally 能注销并唤醒。当前线程
                // 的在途登记恒定（只有本线程能登记/注销自己），self 只需计算一次。
                var current = Environment.CurrentManagedThreadId;
                var self = _consoleDispatchThreads!.Contains(current) ? 1 : 0;
                while (_consoleDispatchThreads.Count - self > 0)
                {
                    Monitor.Wait(_lifecycle);
                }
            }
        }

        // 不持 _lifecycle 地退订：CancelKeyPress -= 内部要取 Console 的内部同步锁，
        // 与 _lifecycle 不得构成另一方向的嵌套。
        if (_consoleHandler is not null)
        {
            Console.CancelKeyPress -= _consoleHandler;
        }

        PosixSignalRegistration[] registrations;
        lock (_lifecycle)
        {
            registrations = [.. _registrations];
            _registrations.Clear();
        }

        foreach (var registration in registrations)
        {
            registration.Dispose();
        }

        ReleaseSighupReclaimIfHeld();
        _cancellation.Dispose();
    }

    /// <summary>
    /// Windows console control 事件的派发入口：无论后续是否被 <c>_disposed</c> 拒绝，
    /// 先把 <c>eventArgs.Cancel</c> 置为 <see langword="true"/>（与修复前一致：
    /// 进程不被默认处置终止），再在 <c>_lifecycle</c> 下登记当前线程为在途派发、
    /// 运行共享的 <see cref="OnSignal"/>；finally 里注销登记并
    /// <see cref="Monitor.PulseAll(object)"/> 唤醒等待在途派发的
    /// <see cref="Dispose"/>。POSIX 通道不经此处。
    /// </summary>
    private void OnConsoleSignal(object? _, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;

        lock (_lifecycle)
        {
            if (_disposed)
            {
                // Dispose 之后的迟到派发：与 OnSignal 的拒绝同判，不登记、不回调。
                return;
            }

            _consoleDispatchThreads!.Add(Environment.CurrentManagedThreadId);
        }

        try
        {
            OnSignal();
        }
        finally
        {
            lock (_lifecycle)
            {
                _consoleDispatchThreads!.Remove(Environment.CurrentManagedThreadId);
                Monitor.PulseAll(_lifecycle);
            }
        }
    }

    private void Register(PosixSignal signal)
    {
        PosixSignalRegistration? registration = null;
        try
        {
            registration = CreateRegistration(signal, context =>
            {
                context.Cancel = true;
                OnSignal();
            });
        }
        catch (PlatformNotSupportedException)
        {
        }

        if (registration is null)
        {
            return;
        }

        lock (_lifecycle)
        {
            if (_disposed)
            {
                registration.Dispose();
                return;
            }

            _registrations.Add(registration);
        }
    }

    /// <summary>
    /// 注册 SIGHUP。默认模式尊重继承的 <c>SIG_IGN</c>（2026-10-24 用户决策）：不写处置、
    /// 不创建注册对象——挂在 <c>SIG_IGN</c> 上的注册既不会派发，又会占住运行时的
    /// “已安装”登记，挡住后续显式 opt-in 的真实安装——并输出稳定诊断。显式
    /// <c>reclaimInheritedSighup</c> 时仅在观察到 <c>SIG_IGN</c> 的前提下先写
    /// <c>SIG_DFL</c> 再注册（见类型级说明）。失败路径分两类：**首次处置查询失败与
    /// 重取写失败**不写处置、不创建注册、不持有窗口，如实返回（结局与
    /// <c>resetFailed</c> 对应）；**安装后的验证查询失败**与此不同——既不能断定
    /// runtime 已补装，也不能在不确认 <c>SIG_DFL</c> 的前提下回滚写，因此保留
    /// 已建立的注册与 pending 重取窗口、输出稳定诊断，供下一次注册/释放重试。
    /// runtime 未实际安装（验证查询成功看到仍为 <c>SIG_DFL</c>）时回滚继承的忽略。
    /// </summary>
    private void RegisterSighup(bool reclaimInheritedSighup)
    {
        PosixSignalRegistration registration = null!;
        var reclaimedNow = false;
        var registered = false;
        lock (HangupDispositionGate)
        {
            if (!s_hangupReclaimed)
            {
                if (!TryQueryHangupDisposition(out var inherited))
                {
                    // 查询失败：无法判断是否继承 SIG_IGN。不写处置（写 SIG_DFL 前
                    // 必须先成功看到 SIG_IGN）、不创建注册（同样不能占住 runtime 的
                    // 已安装登记）、不持有重取窗口；稳定诊断让“SIGHUP 可能仍被忽略”
                    // 可观察，而不是被混同成“本就不需要重取”。
                    ReportDiagnostic(
                        "cordis: SIGHUP disposition could not be queried (sigaction failed); "
                            + "SIGHUP left unregistered (cannot detect an inherited SIG_IGN"
                            + (reclaimInheritedSighup ? " for this opt-in registration)" : ")"));
                    return;
                }

                if (inherited == PosixSignalDisposition.IgnoredHandler)
                {
                    if (!reclaimInheritedSighup)
                    {
                        // 默认尊重继承的忽略（nohup / detached 启动链的明确意图）：不写
                        // 处置、不注册（不占 runtime 登记）、不持有窗口；稳定诊断指引
                        // 显式接管入口。SIGHUP 保持被忽略，SIGINT/SIGTERM 不受影响。
                        ReportDiagnostic(
                            "cordis: SIGHUP disposition is SIG_IGN (inherited); default keeps it "
                                + "ignored (pass the host's --reclaim-sighup option to force reclamation)");
                        return;
                    }

                    if (PosixSignalDisposition.TrySetDefault(SighupNumber))
                    {
                        s_hangupReclaimed = true;
                        reclaimedNow = true;
                    }
                    else
                    {
                        // 重取写失败：处置仍是 SIG_IGN，注册只会得到不派发的假可用对象；
                        // 不注册、不持有窗口，稳定诊断。
                        ReportDiagnostic(
                            "cordis: SIGHUP inherited as SIG_IGN could not be reset to the default disposition; "
                                + "SIGHUP stays ignored");
                        return;
                    }
                }
            }

            try
            {
                registration = CreateRegistration(PosixSignal.SIGHUP, context =>
                {
                    context.Cancel = true;
                    OnSignal();
                });
            }
            catch (PlatformNotSupportedException)
            {
                if (reclaimedNow)
                {
                    RollBackSighupReclaimLocked();
                }

                return;
            }
            catch
            {
                if (reclaimedNow)
                {
                    RollBackSighupReclaimLocked();
                }

                throw;
            }

            if (reclaimedNow)
            {
                if (!TryQueryHangupDisposition(out var afterRegistration))
                {
                    // 验证查询失败：既不能断定 runtime 已补装，也不能在不确认
                    // SIG_DFL 的前提下回滚写。保留注册与 pending 重取窗口，稳定诊断。
                    ReportDiagnostic(
                        "cordis: could not verify whether the runtime installed the SIGHUP handler "
                            + "(sigaction failed); keeping the registration and the pending reclaim");
                }
                else if (afterRegistration == PosixSignalDisposition.DefaultHandler)
                {
                    // 另一个托管订阅者先看到继承的 SIG_IGN：runtime 把它记为已安装但
                    // 实际没装 handler，本次 Create 不会补装。不能把进程留在“默认终止
                    // 但没人派发”的 SIG_DFL 上：回滚继承的忽略。
                    RollBackSighupReclaimLocked();
                    registration.Dispose();
                    ReportDiagnostic(
                        "cordis: SIGHUP reclaim was not installed by the runtime (another registration "
                            + "observed the inherited SIG_IGN); restoring SIG_IGN");
                    return;
                }
            }

            if (s_hangupReclaimed)
            {
                s_hangupReclaimHolders++;
                _holdsSighupReclaim = true;
            }

            registered = true;
        }

        if (!registered)
        {
            return;
        }

        lock (_lifecycle)
        {
            if (_disposed)
            {
                registration.Dispose();
                ReleaseSighupReclaimIfHeld();
                return;
            }

            _registrations.Add(registration);
        }
    }

    /// <summary>
    /// 最后一个重取参与者退订：运行时的注册已全部归还处置后，如果成功查询到的当前
    /// 处置仍是 <c>SIG_DFL</c>（没有被第三方接管），把继承的 <c>SIG_IGN</c> 写回。
    /// 查询失败时不写、不把失败假称成第三方接管、不遗忘 pending，输出稳定诊断供
    /// 下一次注册重试。
    /// </summary>
    private void ReleaseSighupReclaimIfHeld()
    {
        if (!_holdsSighupReclaim)
        {
            return;
        }

        _holdsSighupReclaim = false;
        lock (HangupDispositionGate)
        {
            if (!s_hangupReclaimed)
            {
                return;
            }

            s_hangupReclaimHolders--;
            if (s_hangupReclaimHolders > 0)
            {
                return;
            }

            if (!TryQueryHangupDisposition(out var handler))
            {
                // 查询失败：不写处置（写回前必须成功看到 SIG_DFL）、不把失败假称成
                // 第三方接管、不静默遗忘 pending；holders 已归零，保留 pending 供
                // 下一次注册/释放重试，稳定诊断。
                ReportDiagnostic(
                    "cordis: SIGHUP disposition could not be queried before restoring "
                        + "the inherited SIG_IGN (sigaction failed); keeping SIG_DFL and "
                        + "retrying on the next registration");
                return;
            }

            if (handler != PosixSignalDisposition.DefaultHandler)
            {
                // 查询成功且已不是 SIG_DFL：第三方接管，不写回，清除 pending。
                s_hangupReclaimed = false;
                return;
            }

            if (TryRestoreIgnored(SighupNumber))
            {
                s_hangupReclaimed = false;
                return;
            }

            // 恢复失败：保留 pending（holders 已归零）供下一次注册重试；稳定诊断，
            // 不声称已恢复继承处置。
            ReportDiagnostic(
                "cordis: SIGHUP inherited SIG_IGN could not be restored (sigaction failed); "
                    + "keeping SIG_DFL and retrying on the next registration");
        }
    }

    private static void RollBackSighupReclaimLocked()
    {
        s_hangupReclaimHolders = 0;
        if (!TryQueryHangupDisposition(out var handler))
        {
            // 查询失败：不写（回滚写前必须先成功看到 SIG_DFL）、不把失败假称成
            // 第三方接管、不静默遗忘 pending；保留 pending 供下一次注册重试，稳定诊断。
            ReportDiagnostic(
                "cordis: SIGHUP disposition could not be queried during rollback "
                    + "(sigaction failed); keeping SIG_DFL and retrying on the next registration");
            return;
        }

        if (handler != PosixSignalDisposition.DefaultHandler)
        {
            // 回滚前处置已被接管：不覆盖第三方，清除 pending。
            s_hangupReclaimed = false;
            return;
        }

        if (TryRestoreIgnored(SighupNumber))
        {
            s_hangupReclaimed = false;
            return;
        }

        // 回滚失败：保留 pending（holders=0）供下一次注册重试；稳定诊断。
        ReportDiagnostic(
            "cordis: SIGHUP inherited SIG_IGN could not be restored during rollback "
                + "(sigaction failed); keeping SIG_DFL and retrying on the next registration");
    }

    private static bool TryRestoreIgnored(int signal) =>
        HostShutdownSignalsTestHooks.RestoreIgnored is { } restore
            ? restore(signal)
            : PosixSignalDisposition.TrySetIgnored(signal);

    /// <summary>
    /// 读取 SIGHUP 当前处置（测试钩子优先）。查询失败返回 <see langword="false"/>，
    /// 调用方必须把失败与任何具体处置区分开，不得混同。
    /// </summary>
    private static bool TryQueryHangupDisposition(out nint handler)
    {
        if (HostShutdownSignalsTestHooks.QueryDisposition is { } query)
        {
            var (success, value) = query(SighupNumber);
            handler = value;
            return success;
        }

        return PosixSignalDisposition.TryReadHandler(SighupNumber, out handler);
    }

    private static PosixSignalRegistration CreateRegistration(
        PosixSignal signal, Action<PosixSignalContext> handler) =>
        HostShutdownSignalsTestHooks.RegistrationFactory is { } factory
            ? factory(signal, handler)
            : PosixSignalRegistration.Create(signal, handler);

    private void OnSignal()
    {
        int count;
        lock (_lifecycle)
        {
            if (_disposed)
            {
                // Dispose 之后的迟到派发：不得计数、不得回调、更不得替新宿主
                // Environment.Exit。
                return;
            }

            count = Interlocked.Increment(ref _signalCount);
        }

        if (count > 1 && _exitOnSecondSignal)
        {
            // 第二信号是强制退出：不运行宿主回调，避免回调阻塞/异常挡住 130。
            Environment.Exit(130);
            return;
        }

        InvokeCallbacks();

        if (count == 1)
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (AggregateException error)
            {
                // Cancel 会运行全部令牌回调后才聚合抛出：吸收并记录，不阻断关停。
                ReportCallbackFailure(error);
            }
            catch (ObjectDisposedException)
            {
                // 与 Dispose 竞速：令牌已释放，无需再取消。
            }
        }
    }

    /// <summary>逐条隔离调用宿主回调：一个抛出不得跳过其余回调。</summary>
    private void InvokeCallbacks()
    {
        Action? callbacks;
        lock (_lifecycle)
        {
            callbacks = _callbacks;
        }

        if (callbacks is null)
        {
            return;
        }

        foreach (var handler in callbacks.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception error)
            {
                ReportCallbackFailure(error);
            }
        }
    }

    private static void ReportCallbackFailure(Exception error)
    {
        try
        {
            Console.Error.WriteLine($"cordis: shutdown callback failed: {error.Message}");
        }
        catch (Exception)
        {
            // stderr 不可写时静默：不能因诊断本身破坏关停。stderr 可阻塞属于宿主契约。
        }
    }

    private static void ReportDiagnostic(string message)
    {
        try
        {
            HostShutdownSignalsTestHooks.ObserveDiagnostic?.Invoke(message);
        }
        catch (Exception)
        {
            // 观察者失败不得影响关停路径。
        }

        try
        {
            Console.Error.WriteLine(message);
        }
        catch (Exception)
        {
            // 诊断失败不影响关停路径。
        }
    }

    private void RemoveCallback(Action callback)
    {
        lock (_lifecycle)
        {
            _callbacks -= callback;
        }
    }

    private sealed class CallbackRegistration(HostShutdownSignals owner, Action callback) : IDisposable
    {
        public void Dispose() => owner.RemoveCallback(callback);
    }
}

/// <summary>
/// 仅供测试注入的最小缝：确定性覆盖 POSIX 注册失败与处置恢复失败这两条正常路径
/// 无法自然触发的分支。生产代码在未安装钩子时行为不变；钩子必须由安装者在同一
/// 线程/进程内及时清除。
/// </summary>
internal static class HostShutdownSignalsTestHooks
{
    /// <summary>替换 <see cref="PosixSignalRegistration.Create"/>；用于构造失败注入。</summary>
    internal static Func<PosixSignal, Action<PosixSignalContext>, PosixSignalRegistration>? RegistrationFactory
    {
        get;
        set;
    }

    /// <summary>替换 <see cref="PosixSignalDisposition.TrySetIgnored"/>；用于恢复失败注入。</summary>
    internal static Func<int, bool>? RestoreIgnored { get; set; }

    /// <summary>
    /// 替换处置查询（<see cref="PosixSignalDisposition.TryReadHandler"/> 包装）；用于
    /// 查询失败注入。返回 (成功, handler)；失败时 handler 值无意义。
    /// </summary>
    internal static Func<int, (bool Success, nint Handler)>? QueryDisposition { get; set; }

    /// <summary>观察内部诊断（best-effort；观察者自身异常被吞掉）。</summary>
    internal static Action<string>? ObserveDiagnostic { get; set; }
}
