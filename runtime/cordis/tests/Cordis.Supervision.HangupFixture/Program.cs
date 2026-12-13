using System.Diagnostics;
using System.Runtime.InteropServices;

// #1010 关停信号契约的隔离子进程夹具。所有模式都只向自己发信号（POSIX：kill(self)；
// Windows：GenerateConsoleCtrlEvent 到自己独占的隐藏 console，发事件前用
// GetConsoleProcessList 复核隔离，绝不向父测试宿主/其他 console 广播），把结果以
// stdout 标记 + 退出码报告给父测试进程；父进程只操作自己启动的这个子进程。
// 除 inherited-ignore-* / multiple-lifecycle / managed-subscriber-late /
// existing-managed-before-reclaim / default-then-opt-in / opt-in-then-default 之外的
// 模式都先把 SIGHUP 规范成 SIG_DFL，使断言不依赖启动链继承来的处置。
// 2026-10-24 起重取是显式 opt-in（Create(reclaimInheritedSighup: true)）：需要重取
// 现场的模式显式传 true；DFL 起步的模式保持默认模式，覆盖默认注册路径。
// 退出码：0 = 断言全过；3 = 观察超时（信号被吞/进程未取消）；4 = 断言失败；
// 130 = 二次信号强制退出；129 = Dispose 后 SIGHUP 默认处置终止（父进程核验）；
// 7 = 看门狗检测到 Dispose/派发锁序死锁并 TerminateProcess
//（console-dispose-during-dispatch 的确定性红绿信号：修复前必死锁，看门狗以
// 7 + DEADLOCK-WATCHDOG 终结；修复后 0 且无看门狗标记）。
internal static class Program
{
    private const int Sighup = 1;
    private const int Sigint = 2;
    private const int Sigterm = 15;
    private const nint SigDfl = 0;
    private const nint SigIgn = 1;
    private const int ActionBufferSize = 256;
    private const uint CtrlBreakEvent = 1;

    private static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "";
        try
        {
            return mode switch
            {
                "inherited-ignore-rearm" => InheritedIgnoreAndRearm(),
                "default-respects-inherited-ignore" => DefaultRespectsInheritedIgnore(),
                "default-then-opt-in" => DefaultThenOptInLifecycle(),
                "opt-in-then-default" => OptInThenDefaultHolders(),
                "callback-throw" => CallbackThrow(),
                "token-callback-throw" => TokenCallbackThrow(),
                "second-130" => SecondSignalForcesExit(),
                "second-blocked" => SecondSignalWhileCallbackBlocked(),
                "managed-subscriber-existing" => ExistingManagedSubscriberCoexists(),
                "managed-subscriber-late" => LateManagedSubscriberSurvivesHostDispose(),
                "existing-managed-before-reclaim" => ExistingManagedSubscriberKeepsInheritedIgnored(),
                "multi-lifecycle" => MultipleLifecycleAndRearmFromIgnored(),
                "restore-failure" => RestoreFailureIsVisibleAndRetryable(),
                "release-query-failure" => ReleaseQueryFailureKeepsPendingAndIsRetryable(),
                "rollback-query-failure" => RollbackQueryFailureKeepsPendingAndIsRetryable(),
                "constructor-failure" => ConstructorFailureReclaimsExistingRegistrations(),
                "terminate-signals" => TerminateSignalsUnchanged(),
                "unarmed-default" => UnarmedTakesDefault(),
                "console-callback-throw" => ConsoleCallbackThrow(),
                "console-token-callback-throw" => ConsoleTokenCallbackThrow(),
                "console-second-130" => ConsoleSecondSignalForcesExit(),
                "console-dispose-late" => ConsoleDisposeLateRejection(),
                "console-dispose-during-dispatch" => ConsoleDisposeDuringDispatch(),
                "launch-dfl" => LaunchWithDefaultDisposition(args.Length > 1 ? args[1..] : []),
                _ => Unknown(mode),
            };
        }
        catch (Exception failure)
        {
            Console.Error.WriteLine($"fixture-failure: {failure}");
            return 4;
        }
    }

    private static int Unknown(string mode)
    {
        Console.Error.WriteLine($"unknown mode '{mode}'");
        return 4;
    }

    private static bool Require(bool condition, string what)
    {
        if (!condition)
        {
            Console.Error.WriteLine($"fixture-setup-failure: {what}");
        }

        return condition;
    }

    private static bool NormalizeHangup() => Require(SetDisposition(Sighup, SigDfl), "reset SIGHUP to SIG_DFL");

    // 继承的 SIG_IGN 必须由显式 opt-in 重取：两轮 Create/信号/Dispose 都要取消，并在
    // 退订后把 SIG_IGN 写回（恢复继承处置）。
    private static int InheritedIgnoreAndRearm()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var ok = true;
        for (var round = 0; round < 2; round++)
        {
            var signals = Cordis.Supervision.HostShutdownSignals.Create(
                exitOnSecondSignal: false, reclaimInheritedSighup: true);
            kill(Environment.ProcessId, Sighup);
            var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            signals.Dispose();
            var restored = IsIgnored(Sighup);
            Console.WriteLine($"ROUND-{round} CANCELLED={cancelled} RESTORED-IGNORED={restored}");
            ok &= cancelled && restored;
            if (!cancelled)
            {
                Console.WriteLine($"ROUND-{round} TIMEOUT");
            }
        }

        return ok ? 0 : 4;
    }

    // 默认模式尊重继承的忽略：不写处置（IGN 保持）、不取消令牌；随后 SIGTERM 仍走
    // 原关停通道。内核级 SIG_IGN 没有正事件可等，“未取消”用有界负向窗口表述。
    private static int DefaultRespectsInheritedIgnore()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        if (!Require(SetDisposition(Sigterm, SigDfl), "reset SIGTERM to SIG_DFL"))
        {
            return 4;
        }

        bool termCancelled;
        using (var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false))
        {
            kill(Environment.ProcessId, Sighup);
            var hangupCancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            var keptIgnored = IsIgnored(Sighup);
            if (hangupCancelled || !keptIgnored)
            {
                Console.WriteLine($"HUP-CANCELLED={hangupCancelled} DISPOSITION-KEPT-IGN={keptIgnored}");
                return 4;
            }

            kill(Environment.ProcessId, Sigterm);
            termCancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        }

        var restoredIgnored = IsIgnored(Sighup);
        Console.WriteLine(
            $"HUP-CANCELLED=False DISPOSITION-KEPT-IGN=True TERM-CANCELLED={termCancelled} "
                + $"RESTORED-IGN={restoredIgnored}");
        return termCancelled && restoredIgnored ? 0 : 4;
    }

    // 同一进程内 default→opt-in 真并存：默认实例保持活着的同时建显式 opt-in。
    // 默认实例不注册（也不占 runtime 的“已安装”登记）：随后的显式 opt-in 仍能真正
    // 重取并取消，且默认实例自身的令牌不受 SIGHUP 影响；退订默认实例不写回
    // （窗口由 opt-in 持有），最后退订 opt-in 才恢复 IGN。若默认实例错误创建了
    // runtime 注册（旧缺陷形态），opt-in 的安装验证会回滚 IGN，HUP 不会取消。
    private static int DefaultThenOptInLifecycle()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var probe = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var defaultCancelled = probe.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
        var defaultKeptIgnored = IsIgnored(Sighup);
        if (defaultCancelled || !defaultKeptIgnored)
        {
            Console.WriteLine($"DEFAULT-CANCELLED={defaultCancelled} DEFAULT-IGN-KEPT={defaultKeptIgnored}");
            return 4;
        }

        using var optIn = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        kill(Environment.ProcessId, Sighup);
        var optInCancelled = optIn.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var probeUntouched = !probe.Token.WaitHandle.WaitOne(TimeSpan.Zero);

        // 默认实例先退：它不持有重取窗口，退订不得写回 IGN（opt-in 仍持有）。
        probe.Dispose();
        var ignoredWhileDefaultHeld = IsIgnored(Sighup);

        optIn.Dispose();
        var restoredIgnored = IsIgnored(Sighup);

        Console.WriteLine(
            $"DEFAULT-CANCELLED=False DEFAULT-IGN-KEPT=True OPTIN-CANCELLED={optInCancelled} "
                + $"PROBE-UNTOUCHED={probeUntouched} IGN-WHILE-DEFAULT-HELD={ignoredWhileDefaultHeld} "
                + $"RESTORED-AFTER-LAST={restoredIgnored}");
        return optInCancelled && probeUntouched && !ignoredWhileDefaultHeld && restoredIgnored ? 0 : 4;
    }

    // 先 opt-in 后默认参与：处置是进程级资源，默认实例在重取窗口打开时注册并持有
    // 窗口。两种退出顺序都覆盖：默认先退（还有持有者，不写回）与默认最后退
    // （默认参与者负责最终写回 IGN）。
    private static int OptInThenDefaultHolders()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        // ROUND-A：默认实例先退——窗口仍由 opt-in 持有，不写回；opt-in 最后退才恢复。
        var optInA = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        var laterA = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var optInACancelled = optInA.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var laterACancelled = laterA.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        laterA.Dispose();
        var ignoredWhileHeldA = IsIgnored(Sighup);
        optInA.Dispose();
        var restoredAfterLastA = IsIgnored(Sighup);

        if (!restoredAfterLastA)
        {
            Console.WriteLine("ROUND-A-SETUP-FAILED");
            return 4;
        }

        // ROUND-B：opt-in 先退——默认参与者仍持有窗口，不写回；默认最后退，
        // 由它负责把继承的 IGN 写回。
        var optInB = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        var laterB = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var optInBCancelled = optInB.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var laterBCancelled = laterB.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        optInB.Dispose();
        var ignoredWhileHeldB = IsIgnored(Sighup);
        laterB.Dispose();
        var restoredByDefaultLast = IsIgnored(Sighup);

        Console.WriteLine(
            $"ROUND-A OPTIN-CANCELLED={optInACancelled} DEFAULT-CANCELLED={laterACancelled} "
                + $"IGN-WHILE-HELD={ignoredWhileHeldA} RESTORED-AFTER-LAST={restoredAfterLastA}");
        Console.WriteLine(
            $"ROUND-B OPTIN-CANCELLED={optInBCancelled} DEFAULT-CANCELLED={laterBCancelled} "
                + $"IGN-WHILE-OPTIN-HELD={ignoredWhileHeldB} RESTORED-BY-DEFAULT-LAST={restoredByDefaultLast}");
        return optInACancelled && laterACancelled && !ignoredWhileHeldA && restoredAfterLastA
                && optInBCancelled && laterBCancelled && !ignoredWhileHeldB && restoredByDefaultLast
            ? 0
            : 4;
    }

    // 一个回调抛异常不得跳过其余回调，也不得丢取消。回调是否执行用事件会合，
    // 不依赖 Token.WaitHandle（Cancel 先置 token 再跑回调）。
    private static int CallbackThrow()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        var secondRan = new ManualResetEventSlim(false);
        signals.RegisterCallback(() => throw new InvalidOperationException("callback deliberately failing"));
        signals.RegisterCallback(() => secondRan.Set());
        kill(Environment.ProcessId, Sighup);
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var ran = secondRan.Wait(TimeSpan.FromSeconds(10));
        Console.WriteLine($"SECOND-RAN={ran} CANCELLED={cancelled}");
        return ran && cancelled ? 0 : 4;
    }

    // CancellationToken 注册的回调抛异常（Cancel 聚合抛出）不得阻断取消。
    // 同样用回调事件而非 token 句柄证明回调真的执行过。
    private static int TokenCallbackThrow()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        var secondRan = new ManualResetEventSlim(false);
        signals.Token.Register(() => throw new InvalidOperationException("token callback deliberately failing"));
        signals.Token.Register(() => secondRan.Set());
        kill(Environment.ProcessId, Sighup);
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var ran = secondRan.Wait(TimeSpan.FromSeconds(10));
        Console.WriteLine($"SECOND-RAN={ran} CANCELLED={cancelled}");
        return ran && cancelled ? 0 : 4;
    }

    // 第二个信号必须触发 Environment.Exit(130)（父进程以退出码 130 核验）。
    private static int SecondSignalForcesExit()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: true);
        kill(Environment.ProcessId, Sighup);
        if (!signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
        {
            Console.WriteLine("TIMEOUT");
            return 3;
        }

        // 先打印标记再发信号，避免 Exit(130) 与标记输出竞争。
        Console.WriteLine("SECOND-SENT");
        kill(Environment.ProcessId, Sighup);
        Thread.Sleep(TimeSpan.FromSeconds(10));

        // 走到这里说明强制退出没有发生。
        Console.WriteLine("NO-EXIT");
        return 4;
    }

    // 首个信号的宿主回调同步阻塞时，第二个信号仍须强制退出 130；且此时首个
    // 信号尚未执行 CTS.Cancel（真实 C# 第二信号不再宣称已取消）。
    private static int SecondSignalWhileCallbackBlocked()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: true);
        var entered = new ManualResetEventSlim(false);
        signals.RegisterCallback(() =>
        {
            Console.WriteLine("CALLBACK-ENTERED");
            entered.Set();
            Thread.Sleep(Timeout.Infinite);
        });

        kill(Environment.ProcessId, Sighup);
        if (!entered.Wait(TimeSpan.FromSeconds(10)))
        {
            Console.WriteLine("CALLBACK-NOT-ENTERED");
            return 3;
        }

        kill(Environment.ProcessId, Sighup);
        Thread.Sleep(TimeSpan.FromSeconds(10));

        Console.WriteLine("NO-EXIT");
        return 4;
    }

    // 先存在的「其他托管订阅者」（PosixSignalRegistration，共享 runtime handler）
    // 不得被本层覆盖；双方都派发。不是非协作 native sigaction 接管。
    private static int ExistingManagedSubscriberCoexists()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        var managedFired = new ManualResetEventSlim(false);
        using var managed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            managedFired.Set();
        });
        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var fired = managedFired.Wait(TimeSpan.FromSeconds(10));
        Console.WriteLine($"MANAGED-FIRED={fired} CANCELLED={cancelled}");
        return fired && cancelled ? 0 : 4;
    }

    // 本实例先从继承 SIG_IGN 重取并注册；随后加入另一个托管订阅者。
    // 最后退订本实例时当前处置不是 SIG_DFL（runtime handler），守卫必须跳过写回；
    // 另一个托管订阅者继续派发。不要据此声称非协作 native takeover。
    private static int LateManagedSubscriberSurvivesHostDispose()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var signals = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        var managedFired = new ManualResetEventSlim(false);
        var managed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            managedFired.Set();
        });

        kill(Environment.ProcessId, Sighup);
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var firedBefore = managedFired.Wait(TimeSpan.FromSeconds(10));

        // 退订本实例：runtime 注册表还有托管订阅者，处置不是 DFL → 不写回 SIG_IGN。
        signals.Dispose();
        var ignoredAfterDispose = IsIgnored(Sighup);
        managedFired.Reset();
        kill(Environment.ProcessId, Sighup);
        var firedAfter = managedFired.Wait(TimeSpan.FromSeconds(10));

        Console.WriteLine(
            $"FIRST-CANCELLED={cancelled} MANAGED-BEFORE={firedBefore} "
                + $"IGNORED-AFTER-HOST-DISPOSE={ignoredAfterDispose} MANAGED-AFTER={firedAfter}");
        managed.Dispose();
        return cancelled && firedBefore && !ignoredAfterDispose && firedAfter ? 0 : 4;
    }

    // 继承 SIG_IGN 时另一个托管订阅者先注册：runtime 认为信号已处理却不装 handler。
    // 本层重取后必须发现 runtime 并未安装（Create 后处置仍是 DFL），回滚 SIG_IGN，
    // 不能把进程留在「默认终止但没有 handler」的状态。
    private static int ExistingManagedSubscriberKeepsInheritedIgnored()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var managed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);
        var signals = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        var ignoredAfterCreate = IsIgnored(Sighup);
        kill(Environment.ProcessId, Sighup);
        // 处置若被错误留在 SIG_DFL，这一步会直接终止进程（父进程看到 129 且没有 ALIVE）。
        Console.WriteLine($"IGNORED-AFTER-CREATE={ignoredAfterCreate} ALIVE=True");
        signals.Dispose();
        var ignoredAfterDispose = IsIgnored(Sighup);
        managed.Dispose();
        Console.WriteLine($"IGNORED-AFTER-DISPOSE={ignoredAfterDispose}");
        return ignoredAfterCreate && ignoredAfterDispose ? 0 : 4;
    }

    // 从继承 SIG_IGN 起步的多实例生命周期：中间退订不写回 IGN（还有持有者），
    // 最终退订恢复 IGN，再武装仍有效。
    private static int MultipleLifecycleAndRearmFromIgnored()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var first = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        var second = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        kill(Environment.ProcessId, Sighup);
        var firstCancelled = first.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var secondCancelled = second.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));

        // 退订其中一个：还有持有者，处置不得写回 SIG_IGN。
        first.Dispose();
        var ignoredWhileHeld = IsIgnored(Sighup);

        var third = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        kill(Environment.ProcessId, Sighup);
        var thirdCancelled = third.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));

        second.Dispose();
        third.Dispose();
        var ignoredAfterLast = IsIgnored(Sighup);

        // 再武装：从已恢复的 IGN 重新重取，仍能取消。
        var fourth = Cordis.Supervision.HostShutdownSignals.Create(
            exitOnSecondSignal: false, reclaimInheritedSighup: true);
        kill(Environment.ProcessId, Sighup);
        var fourthCancelled = fourth.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        fourth.Dispose();
        var ignoredAfterFourth = IsIgnored(Sighup);

        Console.WriteLine(
            $"FIRST={firstCancelled} SECOND={secondCancelled} THIRD={thirdCancelled} "
                + $"IGNORED-WHILE-HELD={ignoredWhileHeld} RESTORED-AFTER-LAST={ignoredAfterLast} "
                + $"FOURTH={fourthCancelled} RESTORED-AFTER-FOURTH={ignoredAfterFourth}");
        return firstCancelled && secondCancelled && thirdCancelled && !ignoredWhileHeld
                && ignoredAfterLast && fourthCancelled && ignoredAfterFourth
            ? 0
            : 4;
    }

    // 恢复失败必须可见、不得声称已恢复；pending 状态供下一次注册重试。
    private static int RestoreFailureIsVisibleAndRetryable()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var diagnostics = new List<string>();
        Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = message =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(message);
            }
        };
        Cordis.Supervision.HostShutdownSignalsTestHooks.RestoreIgnored = _ => false;

        bool cancelled;
        try
        {
            var signals = Cordis.Supervision.HostShutdownSignals.Create(
                exitOnSecondSignal: false, reclaimInheritedSighup: true);
            kill(Environment.ProcessId, Sighup);
            cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            signals.Dispose();
        }
        finally
        {
            Cordis.Supervision.HostShutdownSignalsTestHooks.RestoreIgnored = null;
            Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = null;
        }

        // 恢复失败：处置仍是 DFL（不能声称已恢复 IGN），且诊断可见。
        var stillDefault = IsDefault(Sighup);
        bool sawDiagnostic;
        lock (diagnostics)
        {
            sawDiagnostic = diagnostics.Exists(
                message => message.Contains("could not be restored", StringComparison.Ordinal));
        }

        // pending 保留：下一次注册（默认模式同样会拿回重取窗口：处置是进程级资源）
        // 退订后恢复继承的 IGN。
        var retry = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        retry.Dispose();
        var restoredOnRetry = IsIgnored(Sighup);

        Console.WriteLine(
            $"CANCELLED={cancelled} STILL-DEFAULT={stillDefault} DIAGNOSTIC={sawDiagnostic} "
                + $"RESTORED-ON-RETRY={restoredOnRetry}");
        return cancelled && stillDefault && sawDiagnostic && restoredOnRetry ? 0 : 4;
    }

    // 最后一次释放的守卫查询失败：不得写、不得假称第三方接管、不得静默遗忘
    // pending；稳定诊断可见，处置保持 SIG_DFL；下一次注册拿回重取窗口，退订后
    // 恢复继承的 IGN。
    private static int ReleaseQueryFailureKeepsPendingAndIsRetryable()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var diagnostics = new List<string>();
        Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = message =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(message);
            }
        };

        bool cancelled;
        try
        {
            var signals = Cordis.Supervision.HostShutdownSignals.Create(
                exitOnSecondSignal: false, reclaimInheritedSighup: true);
            kill(Environment.ProcessId, Sighup);
            cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));

            // 只在退订路径注入查询失败：注册阶段的查询照常工作。
            Cordis.Supervision.HostShutdownSignalsTestHooks.QueryDisposition = _ => (false, 0);
            signals.Dispose();
        }
        finally
        {
            Cordis.Supervision.HostShutdownSignalsTestHooks.QueryDisposition = null;
            Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = null;
        }

        // 查询失败：处置仍是 DFL（不能声称已恢复 IGN，也不能声称第三方接管）。
        var stillDefault = IsDefault(Sighup);
        bool sawDiagnostic;
        lock (diagnostics)
        {
            sawDiagnostic = diagnostics.Exists(
                message => message.Contains("could not be queried before restoring", StringComparison.Ordinal));
        }

        // pending 保留：下一次注册（默认模式同样拿回重取窗口）恢复继承的 IGN。
        var retry = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var retryCancelled = retry.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        retry.Dispose();
        var restoredOnRetry = IsIgnored(Sighup);

        Console.WriteLine(
            $"CANCELLED={cancelled} STILL-DEFAULT={stillDefault} DIAGNOSTIC={sawDiagnostic} "
                + $"RETRY-CANCELLED={retryCancelled} RESTORED-ON-RETRY={restoredOnRetry}");
        return cancelled && stillDefault && sawDiagnostic && retryCancelled && restoredOnRetry ? 0 : 4;
    }

    // 注册失败回滚的守卫查询失败：不得写、不得假称第三方接管、不得静默遗忘
    // pending；稳定诊断可见，处置保持 SIG_DFL；下一次注册拿回重取窗口，退订后
    // 恢复继承的 IGN。
    private static int RollbackQueryFailureKeepsPendingAndIsRetryable()
    {
        if (!Require(SetDisposition(Sighup, SigIgn), "set SIGHUP to SIG_IGN"))
        {
            return 4;
        }

        var diagnostics = new List<string>();
        Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = message =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(message);
            }
        };

        // 第一次处置查询照常报告继承的 SIG_IGN；其后（回滚守卫）的查询全部失败。
        var queries = 0;
        Cordis.Supervision.HostShutdownSignalsTestHooks.QueryDisposition = signal =>
        {
            queries++;
            return queries == 1 ? (true, ReadHandler(signal)) : (false, 0);
        };

        bool threw;
        try
        {
            Cordis.Supervision.HostShutdownSignalsTestHooks.RegistrationFactory = (signal, handler) =>
                signal == PosixSignal.SIGHUP
                    ? throw new InvalidOperationException("injected SIGHUP registration failure")
                    : PosixSignalRegistration.Create(signal, handler);
            try
            {
                var signals = Cordis.Supervision.HostShutdownSignals.Create(
                    exitOnSecondSignal: false, reclaimInheritedSighup: true);
                signals.Dispose();
                threw = false;
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
        }
        finally
        {
            Cordis.Supervision.HostShutdownSignalsTestHooks.RegistrationFactory = null;
            Cordis.Supervision.HostShutdownSignalsTestHooks.QueryDisposition = null;
            Cordis.Supervision.HostShutdownSignalsTestHooks.ObserveDiagnostic = null;
        }

        // 查询失败：处置仍是 DFL（回滚没有写 IGN，pending 也没有被静默清除）。
        var stillDefault = IsDefault(Sighup);
        bool sawDiagnostic;
        lock (diagnostics)
        {
            sawDiagnostic = diagnostics.Exists(
                message => message.Contains("could not be queried during rollback", StringComparison.Ordinal));
        }

        // pending 保留：下一次注册（默认模式同样拿回重取窗口）恢复继承的 IGN。
        var retry = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sighup);
        var retryCancelled = retry.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        retry.Dispose();
        var restoredOnRetry = IsIgnored(Sighup);

        Console.WriteLine(
            $"THREW={threw} STILL-DEFAULT={stillDefault} DIAGNOSTIC={sawDiagnostic} "
                + $"RETRY-CANCELLED={retryCancelled} RESTORED-ON-RETRY={restoredOnRetry}");
        return threw && stillDefault && sawDiagnostic && retryCancelled && restoredOnRetry ? 0 : 4;
    }

    // 构造中 SIGHUP 注册失败：已建立的 SIGINT/SIGTERM 注册必须被回收，三个信号的
    // 处置都回到构造前（SIGINT 在 macOS 由 runtime console handler 持有，不能假设
    // 一定是 SIG_DFL）；从 IGN 起步时 SIGHUP 的重取也必须回滚为 IGN。
    private static int ConstructorFailureReclaimsExistingRegistrations()
    {
        var ok = true;
        // DFL-START 走默认模式（DFL 下默认照常注册）；IGN-START 走显式 opt-in
        //（默认模式对 IGN 不创建注册，注入的注册失败无从触发）。
        ok &= ConstructorFailureKeepsDispositions(SigDfl, "DFL-START", reclaimInheritedSighup: false);
        ok &= ConstructorFailureKeepsDispositions(SigIgn, "IGN-START", reclaimInheritedSighup: true);
        return ok ? 0 : 4;
    }

    private static bool ConstructorFailureKeepsDispositions(nint hangupHandler, string label, bool reclaimInheritedSighup)
    {
        if (!Require(SetDisposition(Sighup, hangupHandler), $"set SIGHUP disposition for {label}"))
        {
            return false;
        }

        // SIGTERM 不是 console-managed，且第一次注册时才会捕获 orig；显式规范成
        // DFL 使环境（testhost 可能把 SIGINT 以 SIG_IGN 交给子进程）不影响本用例。
        if (!Require(SetDisposition(Sigterm, SigDfl), $"reset SIGTERM for {label}"))
        {
            return false;
        }

        var termBefore = ReadHandler(Sigterm);
        var hupBefore = ReadHandler(Sighup);
        var threw = TryCreateWithInjectedSighupFailure(reclaimInheritedSighup);

        // 失败构造之后再做一次正常 Create/Dispose + SIGTERM：证明失败实例没有把
        // runtime 注册表/处置留在半构造状态；TERM-RESTORED 对比同时是泄漏探针
        //（若失败实例留下 token，正常实例退订就不是最后一个，处置不会回到 DFL）。
        var normal = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        kill(Environment.ProcessId, Sigterm);
        var sigtermCancelled = normal.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        normal.Dispose();

        var termAfter = ReadHandler(Sigterm);
        var hupAfter = ReadHandler(Sighup);
        Console.WriteLine(
            $"{label} THREW={threw} TERM-RESTORED={termAfter == termBefore} "
                + $"HUP-RESTORED={hupAfter == hupBefore} SIGTERM-CANCELLED={sigtermCancelled}");
        return threw && termAfter == termBefore && hupAfter == hupBefore && sigtermCancelled;
    }

    private static bool TryCreateWithInjectedSighupFailure(bool reclaimInheritedSighup)
    {
        Cordis.Supervision.HostShutdownSignalsTestHooks.RegistrationFactory = (signal, handler) =>
            signal == PosixSignal.SIGHUP
                ? throw new InvalidOperationException("injected SIGHUP registration failure")
                : PosixSignalRegistration.Create(signal, handler);
        try
        {
            var signals = Cordis.Supervision.HostShutdownSignals.Create(
                exitOnSecondSignal: false, reclaimInheritedSighup: reclaimInheritedSighup);
            signals.Dispose();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        finally
        {
            Cordis.Supervision.HostShutdownSignalsTestHooks.RegistrationFactory = null;
        }
    }

    // SIGINT/SIGTERM 不因 #1010 的重取改动回归：两者各自规范化到 DFL 后
    // kill 必须取消令牌（重取只针对 SIGHUP）。
    private static int TerminateSignalsUnchanged()
    {
        var ok = true;
        foreach (var signal in new[] { Sigint, Sigterm })
        {
            if (!Require(SetDisposition(signal, SigDfl), $"reset signal {signal} to SIG_DFL"))
            {
                return 4;
            }

            var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
            kill(Environment.ProcessId, signal);
            var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            signals.Dispose();
            Console.WriteLine($"SIGNAL-{signal} CANCELLED={cancelled}");
            ok &= cancelled;
        }

        return ok ? 0 : 4;
    }

    // Dispose 后 disposition 必须回到接管前（SIG_DFL）：kill 自己后进程被默认动作
    // 终止——父进程通过“子进程在时限内以 128+1 退出”核验；若退出失败则打印 ALIVE。
    private static int UnarmedTakesDefault()
    {
        if (!NormalizeHangup())
        {
            return 4;
        }

        var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        signals.Dispose();
        kill(Environment.ProcessId, Sighup);
        Thread.Sleep(TimeSpan.FromSeconds(10));
        Console.WriteLine("ALIVE");
        return 4;
    }

    // ---------- Windows console control 通道（共享 OnSignal/回调隔离/Dispose 语义） ----------

    // console-* 模式用 GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, 0) 向自己所在的 console
    // 发事件（实测：CTRL_C_EVENT 由进程自发时不会被送达——独立探针在隔离 console 里
    // raw SetConsoleCtrlHandler 对 CTRL_C 未触发、对 CTRL_BREAK 触发；两者在 .NET 里
    // 都走同一个 Console.CancelKeyPress 派发，e.Cancel 均被尊重）；父进程以
    // CREATE_NO_WINDOW 启动本夹具，使其独占一个隐藏 console。发送前用
    // GetConsoleProcessList 复核隔离：若还有其他进程共享本 console，拒绝发送，
    // 绝不向父测试宿主/其他 console 广播。
    private static bool RequireWindowsConsoleIsolation()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("fixture-setup-failure: console-* modes require Windows");
            return false;
        }

        var buffer = new uint[16];
        var count = GetConsoleProcessList(buffer, (uint)buffer.Length);
        if (count != 1 || buffer[0] != (uint)Environment.ProcessId)
        {
            Console.Error.WriteLine(
                "fixture-setup-failure: console is not isolated (other processes share it); "
                    + "refusing to broadcast a console control event");
            return false;
        }

        return true;
    }

    private static void SendConsoleBreak()
    {
        if (!GenerateConsoleCtrlEvent(CtrlBreakEvent, 0))
        {
            throw new InvalidOperationException(
                $"GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT) failed: {Marshal.GetLastPInvokeError()}");
        }
    }

    // 一个回调抛异常不得跳过其余回调，也不得丢取消（Windows：console 事件入口）。
    private static int ConsoleCallbackThrow()
    {
        if (!RequireWindowsConsoleIsolation())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        var secondRan = new ManualResetEventSlim(false);
        signals.RegisterCallback(() => throw new InvalidOperationException("console callback deliberately failing"));
        signals.RegisterCallback(() => secondRan.Set());
        SendConsoleBreak();
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var ran = secondRan.Wait(TimeSpan.FromSeconds(10));
        Console.WriteLine($"SECOND-RAN={ran} CANCELLED={cancelled}");
        return ran && cancelled ? 0 : 4;
    }

    // 令牌回调抛异常（Cancel 聚合抛出）不得阻断取消（Windows：console 事件入口）。
    private static int ConsoleTokenCallbackThrow()
    {
        if (!RequireWindowsConsoleIsolation())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        var secondRan = new ManualResetEventSlim(false);
        signals.Token.Register(() => throw new InvalidOperationException("console token callback deliberately failing"));
        signals.Token.Register(() => secondRan.Set());
        SendConsoleBreak();
        var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        var ran = secondRan.Wait(TimeSpan.FromSeconds(10));
        Console.WriteLine($"SECOND-RAN={ran} CANCELLED={cancelled}");
        return ran && cancelled ? 0 : 4;
    }

    // 第二个 console 事件必须触发 Environment.Exit(130)（父进程以退出码 130 核验）。
    private static int ConsoleSecondSignalForcesExit()
    {
        if (!RequireWindowsConsoleIsolation())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create();
        SendConsoleBreak();
        if (!signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
        {
            Console.WriteLine("TIMEOUT");
            return 3;
        }

        Console.WriteLine("SECOND-SENT");
        Console.Out.Flush();
        SendConsoleBreak();
        Thread.Sleep(TimeSpan.FromSeconds(10));

        Console.WriteLine("NO-EXIT");
        return 4;
    }

    // 注：「首回调阻塞时第二事件强退 130」在 Windows console 通道上无法驱动：实测
    // （探针 ctrlprobe2，Windows NT 10.0.26200）conhost 对每个进程串行投递 console
    // control 事件——首个 handler 阻塞期间，后续 CTRL_BREAK 不会被送达
    // （second-delivered=False）。这是平台边界而非共享 OnSignal 缺陷：count>1 →
    // Exit(130) 路径由 console-second-130（首 handler 已返回后的第二事件）验证，
    // 阻塞变体由 POSIX 夹具模式 second-blocked 验证。

    // Dispose 退订：退出实例后，迟到的 console 事件不得到达它（不计数、不回调、
    // 不替代新宿主 Exit(130)）。夹具自己持有 CancelKeyPress（Cancel=true）以免无
    // 订阅者时默认处置终止进程；宿主先订阅，若泄漏在原地会先于夹具回调执行，
    // LATE-CALLBACK-RAN 确定性可见。
    private static int ConsoleDisposeLateRejection()
    {
        if (!RequireWindowsConsoleIsolation())
        {
            return 4;
        }

        using var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
        var lateCallback = new ManualResetEventSlim(false);
        signals.RegisterCallback(() => lateCallback.Set());
        signals.Dispose();

        var observed = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler probe = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            observed.Set();
        };
        Console.CancelKeyPress += probe;
        try
        {
            SendConsoleBreak();
            var saw = observed.Wait(TimeSpan.FromSeconds(10));
            var late = lateCallback.IsSet;
            Console.WriteLine($"EVENT-OBSERVED={saw} LATE-CALLBACK-RAN={late} ALIVE=True");
            return saw && !late ? 0 : 4;
        }
        finally
        {
            Console.CancelKeyPress -= probe;
        }
    }

    // Dispose 退订与在途派发的锁序死锁回归（实机证据：Windows 11 / .NET 10.0.401，
    // 纯 .NET 探针与旧 HostShutdownSignals 现场都 15/15 卡死；预热 Console.Error 后
    // 0/15）。现场：派发线程（Windows 为 console ctrl 事件创建）上的令牌回调首次
    // 触碰 Console.Error（首次惰性初始化要取 Console 内部同步锁），主线程同时执行
    // CancelKeyPress -=（remove 访问器持同一把锁，并等在途处理器返回）→ 锁序反转。
    // 本夹具：只预热 Console.Out（绝不碰 Console.Error，必须让派发线程首次初始化
    // 它）；令牌回调 LIFO 下先注册的最后执行——等主线程的“即将 Dispose”信号再睡
    // 200ms 然后首触 Console.Error，后注册的 secondRan.Set() 立即放行主线程；主线程
    // 看到取消与 secondRan 后立即 Dispose。修复前：死锁→看门狗 30 秒后写
    // DEADLOCK-WATCHDOG 并 TerminateProcess(7)（不能用 Environment.Exit，它可能被
    // 同一把锁卡住）；修复后：Dispose 先在 _lifecycle 上等在途派发返回再退订，
    // 正常输出 DISPOSED 并以 0 退出。
    private static int ConsoleDisposeDuringDispatch()
    {
        if (!RequireWindowsConsoleIsolation())
        {
            return 4;
        }

        // 只预热 Console.Out：绝不触碰 Console.Error——首次初始化必须发生在派发
        // 线程上，才能构成旧实现的锁序反转现场。
        _ = Console.Out;
        Console.Out.WriteLine("WARMED-OUT=True");
        Console.Out.Flush();

        var finished = new ManualResetEventSlim(false);
        var watchdog = new Thread(() =>
        {
            if (!finished.Wait(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    Console.Out.WriteLine("DEADLOCK-WATCHDOG");
                    Console.Out.Flush();
                }
                catch (Exception)
                {
                    // 标记输出是尽力而为；退出码 7 才是权威信号。
                }

                TerminateProcess(GetCurrentProcess(), 7);
            }
        })
        {
            IsBackground = true
        };
        watchdog.Start();

        try
        {
            var signals = Cordis.Supervision.HostShutdownSignals.Create(exitOnSecondSignal: false);
            var secondRan = new ManualResetEventSlim(false);
            var aboutToDispose = new ManualResetEventSlim(false);

            // 令牌回调按 LIFO（后注册先执行）：本回调最后执行——等主线程“即将
            // Dispose”的信号，再留出主线程进入 Dispose 的时间窗，然后首次触碰
            // Console.Error（首次初始化需要 Console 内部同步锁）。
            signals.Token.Register(() =>
            {
                if (!aboutToDispose.Wait(TimeSpan.FromSeconds(20)))
                {
                    return;
                }

                Thread.Sleep(200);
                Console.Error.WriteLine("console-dispose-during-dispatch: first Console.Error touch");
            });

            // 后注册先执行：立即放行主线程。
            signals.Token.Register(() => secondRan.Set());

            SendConsoleBreak();
            var cancelled = signals.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            var ran = secondRan.Wait(TimeSpan.FromSeconds(10));

            // 主线程已看到取消与 secondRan：慢回调仍在等/在睡。发出“即将 Dispose”
            // 并立即退订——旧实现在此死锁（看门狗以 7 + DEADLOCK-WATCHDOG 终结），
            // 修复后等在途派发返回后正常退订。
            aboutToDispose.Set();
            signals.Dispose();

            Console.Out.WriteLine($"DISPOSED SECOND-RAN={ran} CANCELLED={cancelled}");
            return ran && cancelled ? 0 : 4;
        }
        finally
        {
            finished.Set();
        }
    }

    // ---------- 确定性 DFL 启动链（供 ShutdownSignalProbe 的“正常启动=DFL”用例） ----------

    // launch-dfl <target> <args...>：先把本进程的 SIGHUP/SIGTERM 处置规范为 SIG_DFL
    //（sigaction 直写，不依赖 shell trap——入场已被忽略的信号 shell 不一定能重置，
    // 且 PosixSignalRegistration 对继承的 IGN 不会安装 handler），再注册转发 handler
    //（处置已是 DFL，runtime 正常安装→被捕获），然后启动目标——被捕获的处置在子进程
    // exec 后自动回 SIG_DFL（POSIX：exec 重置 caught 处置、保留 IGN），使“正常启动
    // = DFL”的测试输入不依赖父测试进程恰好继承的处置。收到 SIGHUP/SIGTERM 时转发
    // 给子进程，等待子进程退出并回传退出码。
    private static int LaunchWithDefaultDisposition(string[] target)
    {
        if (!Require(target.Length >= 1, "launch-dfl requires a target executable"))
        {
            return 4;
        }

        if (!Require(SetDisposition(Sighup, SigDfl), "reset SIGHUP to SIG_DFL for launch"))
        {
            return 4;
        }

        if (!Require(SetDisposition(Sigterm, SigDfl), "reset SIGTERM to SIG_DFL for launch"))
        {
            return 4;
        }

        Process? child = null;
        using var forwardHangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            if (child is { } spawned) BestEffortForward(spawned.Id, Sighup);
        });
        using var forwardTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            if (child is { } spawned) BestEffortForward(spawned.Id, Sigterm);
        });

        child = Process.Start(BuildTargetStart(target))
            ?? throw new InvalidOperationException("launch-dfl failed to start the target");
        child.WaitForExit();
        return child.ExitCode;
    }

    private static ProcessStartInfo BuildTargetStart(string[] target)
    {
        var start = new ProcessStartInfo(target[0]) { UseShellExecute = false };
        foreach (var argument in target[1..])
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static void BestEffortForward(int pid, int signal)
    {
        try
        {
            if (kill(pid, signal) != 0)
            {
                Console.Error.WriteLine($"launch-dfl: forward {signal} to {pid} failed: errno {Marshal.GetLastPInvokeError()}");
            }
        }
        catch (Exception failure)
        {
            Console.Error.WriteLine($"launch-dfl: forward {signal} to {pid} threw: {failure.Message}");
        }
    }

    private static bool SetDisposition(int signal, nint handler)
    {
        var action = Marshal.AllocHGlobal(ActionBufferSize);
        try
        {
            Marshal.Copy(new byte[ActionBufferSize], 0, action, ActionBufferSize);
            Marshal.WriteIntPtr(action, handler);
            return sigaction(signal, action, IntPtr.Zero) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    private static nint ReadHandler(int signal)
    {
        var action = Marshal.AllocHGlobal(ActionBufferSize);
        try
        {
            Marshal.Copy(new byte[ActionBufferSize], 0, action, ActionBufferSize);
            return sigaction(signal, IntPtr.Zero, action) == 0
                ? Marshal.ReadIntPtr(action)
                : -2;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    private static bool IsIgnored(int signal) => ReadHandler(signal) == SigIgn;

    private static bool IsDefault(int signal) => ReadHandler(signal) == SigDfl;

    [DllImport("libc", EntryPoint = "sigaction", SetLastError = true)]
    private static extern int sigaction(int signum, IntPtr act, IntPtr oldact);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processIds, uint processCount);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();
}
