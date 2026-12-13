using System.Diagnostics;

namespace Cordis.Supervision.Tests;

/// <summary>
/// #1010：POSIX 关停信号契约。.NET 运行时保留进程启动时继承的忽略处置
/// （<c>pal_signal.c</c> “We respect ignored signals”），对已忽略的信号不安装托管
/// handler；detached / nohup 类启动链把 SIGHUP 以 <c>SIG_IGN</c> 交给宿主。自
/// 2026-10-24 起默认尊重该忽略（不写处置、不注册、不占 runtime 登记），强制接管
/// 改为显式 opt-in（<c>reclaimInheritedSighup</c> / <c>--reclaim-sighup</c>）。
/// 这里在隔离子进程（<c>Cordis.Supervision.HangupFixture</c>）内钉住宿主级语义：
/// 默认尊重与显式重取、两种模式的同进程生命周期与混合实例 holders、回调隔离、
/// 二次信号强制退出、其他托管订阅者的共存、多实例生命周期、恢复/构造/查询失败的
/// 可观察性与 Dispose 后的处置归还。夹具只向自己发信号，测试进程只操作自己启动的
/// 子进程，不向测试运行器安装任何信号入口。POSIX 语义在 Windows 显式 skip；
/// Windows 侧共享的 OnSignal/回调隔离/Dispose 语义由 console-* 用例在真实 console
/// control 事件上验证（夹具独占隐藏 console，发送前复核隔离，不广播到测试宿主），
/// 其中 Dispose 与在途派发的 Console 内部锁锁序死锁由
/// console-dispose-during-dispatch 的看门狗红绿核验。
/// </summary>
public class HostShutdownSignalsTests
{
    private const string PosixOnly = "POSIX SIGHUP disposition semantics are unavailable on Windows.";

    private const string WindowsOnly = "Windows console control events are unavailable on POSIX.";

    /// <summary>等待子进程给出裁决的上界；失败路径由 finally 清理 exact PID。</summary>
    private static readonly TimeSpan VerdictTimeout = TimeSpan.FromMinutes(2);

    private static readonly Lazy<string> FixtureDll = new(() =>
    {
        var assembly = typeof(HostShutdownSignalsTests).Assembly.Location;
        var directory = Path.GetDirectoryName(assembly)
            ?? throw new InvalidOperationException("test assembly has no directory");
        var dll = Path.Combine(directory, "Cordis.Supervision.HangupFixture.dll");
        return File.Exists(dll)
            ? dll
            : throw new FileNotFoundException(
                "hangup fixture assembly not found next to the test assembly; "
                    + "build Cordis.Supervision.HangupFixture before running these tests", dll);
    });

    [SkippableFact]
    public async Task Inherited_ignored_sighup_is_reclaimed_by_explicit_opt_in_and_disposition_restored()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("inherited-ignore-rearm");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("ROUND-0 CANCELLED=True RESTORED-IGNORED=True", result.Stdout);
        Assert.Contains("ROUND-1 CANCELLED=True RESTORED-IGNORED=True", result.Stdout);
        Assert.DoesNotContain("TIMEOUT", result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Default_mode_respects_inherited_ignored_sighup_and_sigterm_still_cancels()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("default-respects-inherited-ignore");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "HUP-CANCELLED=False DISPOSITION-KEPT-IGN=True TERM-CANCELLED=True RESTORED-IGN=True",
            result.Stdout);
        // 默认尊重不是静默吞掉：稳定诊断指引显式接管入口。
        Assert.Contains("default keeps it ignored", result.Stderr);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Default_then_opt_in_reclaims_within_the_same_process()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("default-then-opt-in");

        // 默认实例与显式 opt-in 真并存：默认实例不得占住 runtime 的“已安装”登记
        //（否则 opt-in 的安装验证会回滚 IGN，HUP 不会取消）；默认实例自己的令牌
        // 不受 SIGHUP 影响，也不持有重取窗口，退订不写回，最后退订 opt-in 才恢复 IGN。
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "DEFAULT-CANCELLED=False DEFAULT-IGN-KEPT=True OPTIN-CANCELLED=True "
                + "PROBE-UNTOUCHED=True IGN-WHILE-DEFAULT-HELD=False RESTORED-AFTER-LAST=True",
            result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Opt_in_then_default_instances_share_the_process_level_reclaim_window()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("opt-in-then-default");

        // 两种退出顺序：默认先退（还有持有者，不写回）与默认最后退（默认参与者
        // 负责最终写回继承的 IGN）。
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "ROUND-A OPTIN-CANCELLED=True DEFAULT-CANCELLED=True "
                + "IGN-WHILE-HELD=False RESTORED-AFTER-LAST=True",
            result.Stdout);
        Assert.Contains(
            "ROUND-B OPTIN-CANCELLED=True DEFAULT-CANCELLED=True "
                + "IGN-WHILE-OPTIN-HELD=False RESTORED-BY-DEFAULT-LAST=True",
            result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Failing_callback_does_not_skip_remaining_callbacks_or_cancellation()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("callback-throw");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SECOND-RAN=True CANCELLED=True", result.Stdout);
    }

    [SkippableFact]
    public async Task Failing_token_callbacks_do_not_block_cancellation()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("token-callback-throw");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SECOND-RAN=True CANCELLED=True", result.Stdout);
    }

    [SkippableFact]
    public async Task Second_signal_forces_exit_130()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("second-130");

        // 夹具打出 SECOND-SENT 后应被 Environment.Exit(130) 终止。
        Assert.Contains("SECOND-SENT", result.Stdout);
        Assert.Equal(130, result.ExitCode);
        Assert.DoesNotContain("NO-EXIT", result.Stdout);
    }

    [SkippableFact]
    public async Task Second_signal_forces_exit_while_the_first_callback_blocks()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("second-blocked");

        // 首个回调在派发线程上永久阻塞；第二个信号必须仍以 130 强制退出。
        Assert.Contains("CALLBACK-ENTERED", result.Stdout);
        Assert.Equal(130, result.ExitCode);
        Assert.DoesNotContain("NO-EXIT", result.Stdout);
    }

    [SkippableFact]
    public async Task Existing_managed_subscriber_is_not_overwritten_and_both_dispatch()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("managed-subscriber-existing");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("MANAGED-FIRED=True CANCELLED=True", result.Stdout);
    }

    [SkippableFact]
    public async Task Late_managed_subscriber_survives_host_dispose_without_restoring_ignored()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // 本实例从 SIG_IGN 重取后注册；随后加入另一个托管订阅者。最后退订本实例时
        // 当前处置不是 SIG_DFL，守卫必须跳过写回，另一订阅者继续派发。
        var result = await RunPosixFixtureAsync("managed-subscriber-late");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "FIRST-CANCELLED=True MANAGED-BEFORE=True IGNORED-AFTER-HOST-DISPOSE=False "
                + "MANAGED-AFTER=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Existing_managed_subscriber_keeps_inherited_ignored_when_runtime_did_not_install()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // 继承 SIG_IGN 时另一托管订阅者先注册：runtime 记为已安装但不装 handler。
        // 本层重取后必须回滚 SIG_IGN，不能留下“默认终止但没人派发”的状态。
        var result = await RunPosixFixtureAsync("existing-managed-before-reclaim");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("IGNORED-AFTER-CREATE=True ALIVE=True", result.Stdout);
        Assert.Contains("IGNORED-AFTER-DISPOSE=True", result.Stdout);
    }

    [SkippableFact]
    public async Task Multiple_lifecycle_from_inherited_ignored_restores_only_after_last()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // 从 SIG_IGN 起步：中间退订（还有持有者）不得写回 IGN；最后退订恢复 IGN；
        // 再武装仍有效。
        var result = await RunPosixFixtureAsync("multi-lifecycle");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "FIRST=True SECOND=True THIRD=True IGNORED-WHILE-HELD=False "
                + "RESTORED-AFTER-LAST=True FOURTH=True RESTORED-AFTER-FOURTH=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Restore_failure_is_reported_and_retried_by_the_next_registration()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("restore-failure");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "CANCELLED=True STILL-DEFAULT=True DIAGNOSTIC=True RESTORED-ON-RETRY=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Release_guard_query_failure_keeps_pending_and_is_retryable()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // 最后一次释放的守卫查询失败：不写、不假称第三方接管、不遗忘 pending；
        // 诊断可见，下一次注册重试后恢复继承的 IGN。
        var result = await RunPosixFixtureAsync("release-query-failure");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "CANCELLED=True STILL-DEFAULT=True DIAGNOSTIC=True RETRY-CANCELLED=True "
                + "RESTORED-ON-RETRY=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Rollback_guard_query_failure_keeps_pending_and_is_retryable()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // 注册失败回滚的守卫查询失败：不写、不假称第三方接管、不遗忘 pending；
        // 诊断可见，下一次注册重试后恢复继承的 IGN。
        var result = await RunPosixFixtureAsync("rollback-query-failure");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "THREW=True STILL-DEFAULT=True DIAGNOSTIC=True RETRY-CANCELLED=True "
                + "RESTORED-ON-RETRY=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Constructor_failure_reclaims_existing_sigint_sigterm_registrations()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        var result = await RunPosixFixtureAsync("constructor-failure");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "DFL-START THREW=True TERM-RESTORED=True HUP-RESTORED=True SIGTERM-CANCELLED=True",
            result.Stdout);
        Assert.Contains(
            "IGN-START THREW=True TERM-RESTORED=True HUP-RESTORED=True SIGTERM-CANCELLED=True",
            result.Stdout);
    }

    [SkippableFact]
    public async Task Sigint_and_sigterm_still_cancel_the_token()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // #1010 的处置重取只针对 SIGHUP；SIGINT/SIGTERM 的注册与取消不得回归。
        var result = await RunPosixFixtureAsync("terminate-signals");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SIGNAL-2 CANCELLED=True", result.Stdout);
        Assert.Contains("SIGNAL-15 CANCELLED=True", result.Stdout);
    }

    [SkippableFact]
    public async Task After_dispose_default_disposition_terminates_on_sighup()
    {
        Skip.If(OperatingSystem.IsWindows(), PosixOnly);

        // Dispose 后 SIGHUP 回到 SIG_DFL：夹具被默认动作终止，退出码精确等于
        // 128 + SIGHUP(1)；若入口泄漏在原地，夹具会打印 ALIVE 生存到超时。
        var result = await RunPosixFixtureAsync("unarmed-default");

        Assert.Equal(129, result.ExitCode);
        Assert.DoesNotContain("ALIVE", result.Stdout);
    }

    // ---------- Windows：真实 console control 事件上的共享 OnSignal/回调隔离/Dispose 语义 ----------

    [SkippableFact]
    public async Task Windows_console_callback_throw_does_not_skip_remaining_callbacks_or_cancellation()
    {
        Skip.If(!OperatingSystem.IsWindows(), WindowsOnly);

        var result = await RunConsoleFixtureAsync("console-callback-throw");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SECOND-RAN=True CANCELLED=True", result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Windows_console_failing_token_callbacks_do_not_block_cancellation()
    {
        Skip.If(!OperatingSystem.IsWindows(), WindowsOnly);

        var result = await RunConsoleFixtureAsync("console-token-callback-throw");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SECOND-RAN=True CANCELLED=True", result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Windows_console_second_signal_forces_exit_130()
    {
        Skip.If(!OperatingSystem.IsWindows(), WindowsOnly);

        var result = await RunConsoleFixtureAsync("console-second-130");

        Assert.Contains("SECOND-SENT", result.Stdout);
        Assert.Equal(130, result.ExitCode);
        Assert.DoesNotContain("NO-EXIT", result.Stdout);
    }

    // 「首回调阻塞时第二信号 130」是 POSIX 侧用例（second-blocked）：Windows console
    // 通道上 conhost 串行投递事件（阻塞的 handler 挡住后续事件，探针实测
    // second-delivered=False），无法用 console control 事件驱动同一现场；共享的
    // count>1 → Environment.Exit(130) 路径已由上面的第二事件用例验证。

    // Dispose 与在途 console 派发的锁序死锁回归（实机证据：Windows 11 / .NET
    // 10.0.401 旧实现 15/15 卡死；详见
    // formal/lean/findings/windows-console-dispose-dispatch-deadlock.md）。夹具只预热
    // Console.Out，把 Console.Error 的首次惰性初始化留给派发线程：旧实现里主线程
    // CancelKeyPress -= 持 Console 内部锁等在途处理器返回，派发线程的令牌回调首次
    // 触碰 Console.Error 要取同一把锁→锁序反转；修复后 Dispose 先在不持 Console 锁
    // 的位置等在途派发返回再退订。修复前该用例确定性以退出码 7 + DEADLOCK-WATCHDOG
    // 失败（看门狗 TerminateProcess，不能用 Environment.Exit——它可能被同一把锁卡住）。
    [SkippableFact]
    public async Task Windows_console_dispose_waits_for_in_flight_dispatch_without_console_lock_inversion()
    {
        Skip.If(!OperatingSystem.IsWindows(), WindowsOnly);

        var result = await RunConsoleFixtureAsync("console-dispose-during-dispatch");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("DISPOSED SECOND-RAN=True CANCELLED=True", result.Stdout);
        Assert.DoesNotContain("DEADLOCK-WATCHDOG", result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    [SkippableFact]
    public async Task Windows_console_event_after_dispose_does_not_reach_the_disposed_instance()
    {
        Skip.If(!OperatingSystem.IsWindows(), WindowsOnly);

        var result = await RunConsoleFixtureAsync("console-dispose-late");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("EVENT-OBSERVED=True LATE-CALLBACK-RAN=False ALIVE=True", result.Stdout);
        Assert.DoesNotContain("fixture-", result.Stderr);
    }

    /// <summary>
    /// 启动隔离子进程夹具并等待裁决。所有退出路径（含断言失败与超时）都在 finally
    /// 里终止并回收本方法创建的确切 PID；夹具自身不派生子进程，因此不做树杀。
    /// </summary>
    private static async Task<FixtureResult> RunPosixFixtureAsync(string mode)
    {
        if (OperatingSystem.IsWindows())
        {
            // 防御性不变量：所有调用方都应先 Skip.If；这里保持响亮而不是空 return。
            throw new PlatformNotSupportedException("POSIX signal semantics are not available on Windows");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(FixtureDll.Value);
        start.ArgumentList.Add(mode);

        return await RunFixtureProcessAsync(start, mode);
    }

    /// <summary>
    /// Windows console 入口：CREATE_NO_WINDOW 让夹具独占一个隐藏 console；夹具向自己发
    /// CTRL_BREAK_EVENT（.NET 里 CTRL_C/CTRL_BREAK 都走同一个 Console.CancelKeyPress
    /// 派发，且 CTRL_C_EVENT 由进程自发不会被送达——实测），发送前用
    /// GetConsoleProcessList 复核隔离（非隔离则拒发），因此事件不可能广播到父测试宿主
    /// 或其它 console。
    /// </summary>
    private static async Task<FixtureResult> RunConsoleFixtureAsync(string mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows console semantics are not available on POSIX");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(FixtureDll.Value);
        start.ArgumentList.Add(mode);

        return await RunFixtureProcessAsync(start, mode);
    }

    private static async Task<FixtureResult> RunFixtureProcessAsync(ProcessStartInfo start, string mode)
    {
        var process = Process.Start(start)
            ?? throw new InvalidOperationException($"failed to start fixture '{mode}'");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            if (!await WaitForExitAsync(process, VerdictTimeout))
            {
                Assert.Fail($"fixture '{mode}' did not exit within {VerdictTimeout}");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new FixtureResult(stdout, stderr, process.ExitCode);
        }
        finally
        {
            TerminateExactPid(process);
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 进程被清理后流关闭属预期；这里只负责观测掉异常。
            }

            process.Dispose();
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static void TerminateExactPid(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException)
        {
            // 进程已经退出并被回收。
        }

        try
        {
            process.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception)
        {
            // 已退出或句柄失效；清理是尽力而为，不覆盖测试结论。
        }
    }

    private sealed record FixtureResult(string Stdout, string Stderr, int ExitCode);
}
