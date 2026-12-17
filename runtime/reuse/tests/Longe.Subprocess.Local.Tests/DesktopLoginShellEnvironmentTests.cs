using Xunit;

namespace Longe.Subprocess.Local.Tests;

/// <summary>
/// #791 / K82：login-shell 环境读取——定界 <c>env -0</c> 解析、合并排除项、
/// 候选顺序与去重、超时杀进程组、Windows 原样返回、超时变量缺省 10000。
/// POSIX-only 用例在 Windows 上跳过。
/// </summary>
public class DesktopLoginShellEnvironmentTests
{
    private static readonly Dictionary<string, string> Base =
        new()
        {
            ["HOME"] = "/home/user",
            ["LONGE_HOME"] = "/data/longe",
            ["PATH"] = "/usr/bin",
        };

    [Fact]
    public void Timeout_defaults_to_ten_seconds_and_validates()
    {
        Assert.Equal(10_000, DesktopLoginShellEnvironment.ResolveConfig(new Dictionary<string, string?>()).TimeoutMs);
        Assert.Equal(5_000,
            DesktopLoginShellEnvironment.ResolveConfig(
                new Dictionary<string, string?> { ["LONGE_DESKTOP_LOGIN_SHELL_TIMEOUT_MS"] = "5000" }).TimeoutMs);
        foreach (var bad in new[] { "abc", "999", "0.5", "-1" })
        {
            Assert.Throws<ArgumentException>(
                () => DesktopLoginShellEnvironment.ResolveConfig(
                    new Dictionary<string, string?> { ["LONGE_DESKTOP_LOGIN_SHELL_TIMEOUT_MS"] = bad }));
        }
    }

    [Fact]
    public void Parse_extracts_delimited_env_with_rc_noise()
    {
        var dump = $"noise from .zshrc\n\0{DesktopLoginShellEnvironment.Delimiter}\0"
            + "PATH=/a:/b\0HOME=/u\0X=\0\0"
            + DesktopLoginShellEnvironment.Delimiter + "\0trailing rc output\n";
        var parsed = DesktopLoginShellEnvironment.ParseOutput(dump);
        Assert.NotNull(parsed);
        Assert.Equal("/a:/b", parsed!["PATH"]);
        Assert.Equal("/u", parsed["HOME"]);
        Assert.Equal("", parsed["X"]);
        Assert.False(parsed.ContainsKey("noise from .zshrc\n"));
    }

    [Fact]
    public void Parse_returns_null_without_both_delimiters()
    {
        Assert.Null(DesktopLoginShellEnvironment.ParseOutput("no markers"));
        Assert.Null(DesktopLoginShellEnvironment.ParseOutput($"\0{DesktopLoginShellEnvironment.Delimiter}\0partial"));
    }

    [Fact]
    public void Merge_skips_session_probe_and_launcher_owned_keys()
    {
        var merged = DesktopLoginShellEnvironment.Merge(
            Base,
            new Dictionary<string, string>
            {
                ["PATH"] = "/login/bin",
                ["PWD"] = "/tmp/probe",
                ["OLDPWD"] = "/tmp",
                ["SHLVL"] = "1",
                ["_"] = "/usr/bin/env",
                ["DISABLE_AUTO_UPDATE"] = "false",
                ["ZSH_TMUX_AUTOSTARTED"] = "false",
                ["ZSH_TMUX_AUTOSTART"] = "true",
                ["LONGE_HOME"] = "/evil",
                ["LONGE_WEB_PORT"] = "0",
                ["MY_KEY"] = "v",
            });
        Assert.Equal("/login/bin", merged["PATH"]);
        Assert.Equal("/data/longe", merged["LONGE_HOME"]);
        Assert.Equal("v", merged["MY_KEY"]);
        Assert.False(merged.ContainsKey("PWD"));
        Assert.False(merged.ContainsKey("OLDPWD"));
        Assert.False(merged.ContainsKey("SHLVL"));
        Assert.False(merged.ContainsKey("_"));
        Assert.False(merged.ContainsKey("DISABLE_AUTO_UPDATE"));
        Assert.False(merged.ContainsKey("LONGE_WEB_PORT"));
    }

    [Fact]
    public void Candidates_dedup_account_shell_then_fixed()
    {
        var shells = DesktopLoginShellEnvironment.Candidates();
        Assert.Equal(shells, shells.Distinct(StringComparer.Ordinal).ToList());
        Assert.Contains("/bin/zsh", shells);
        Assert.Contains("/bin/bash", shells);
        Assert.Contains("/bin/sh", shells);
        // 账户记录的 login shell（这里一般是 /bin/bash）排在固定列表之前。
        var account = PosixUserInfo.UserShell();
        if (!string.IsNullOrEmpty(account))
        {
            Assert.Equal(account, shells[0]);
        }
    }

    [Fact]
    public async Task Windows_returns_base_unchanged()
    {
        var result = await DesktopLoginShellEnvironment.ReadAsync(
            Base,
            new LoginShellConfig { TimeoutMs = 10_000 },
            new LoginShellReadOptions { IsWindows = true });
        Assert.Same(Base, result.Environment);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Posix_first_candidate_env_wins()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // /bin/sh 至少能跑通定界 dump；真实 login shell 的合并结果必须含 PATH。
        var result = await DesktopLoginShellEnvironment.ReadAsync(
            Base,
            new LoginShellConfig { TimeoutMs = 10_000 },
            new LoginShellReadOptions { Shells = ["/bin/sh"] });
        Assert.Empty(result.Failures);
        Assert.Equal("/data/longe", result.Environment["LONGE_HOME"]);
        Assert.Contains("PATH", result.Environment.Keys);
    }

    [Fact]
    public async Task Failing_candidate_is_recorded_and_next_tried()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await DesktopLoginShellEnvironment.ReadAsync(
            Base,
            new LoginShellConfig { TimeoutMs = 10_000 },
            new LoginShellReadOptions { Shells = ["/nonexistent-shell", "/bin/sh"] });
        Assert.Single(result.Failures);
        Assert.Equal("/nonexistent-shell", result.Failures[0].Shell);
        Assert.False(string.IsNullOrEmpty(result.Failures[0].Reason));
        Assert.Contains("PATH", result.Environment.Keys);
    }

    [Fact]
    public async Task Shell_without_dump_is_unparsed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // 一个只打印噪声的伪 shell：没有两个定界符 → unparsed。
        var fake = Path.Combine(Path.GetTempPath(), $"longe-fake-shell-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(fake, "#!/bin/sh\necho noise\nexit 0\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        try
        {
            var result = await DesktopLoginShellEnvironment.ReadAsync(
                Base,
                new LoginShellConfig { TimeoutMs = 10_000 },
                new LoginShellReadOptions { Shells = [fake] });
            Assert.Single(result.Failures);
            Assert.Equal("unparsed", result.Failures[0].Reason);
            Assert.Same(Base, result.Environment);
        }
        finally
        {
            File.Delete(fake);
        }
    }

    [Fact]
    public async Task Sleeping_shell_times_out_and_process_group_is_killed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // sleep 的伪 shell：timeout 后返回 'timeout' 且进程组被 SIGKILL。
        var fake = Path.Combine(Path.GetTempPath(), $"longe-sleep-shell-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(fake, "#!/bin/sh\n/bin/sleep 60\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        try
        {
            var result = await DesktopLoginShellEnvironment.ReadAsync(
                Base,
                new LoginShellConfig { TimeoutMs = 1_000 },
                new LoginShellReadOptions { Shells = [fake] });
            Assert.Single(result.Failures);
            Assert.Equal("timeout", result.Failures[0].Reason);
            Assert.Same(Base, result.Environment);
        }
        finally
        {
            File.Delete(fake);
        }
    }

    [Fact]
    public async Task Cancellation_aborts_probe()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var fake = Path.Combine(Path.GetTempPath(), $"longe-sleep-shell-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(fake, "#!/bin/sh\n/bin/sleep 60\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        using var cts = new CancellationTokenSource(200);
        try
        {
            var result = await DesktopLoginShellEnvironment.ReadAsync(
                Base,
                new LoginShellConfig { TimeoutMs = 10_000 },
                new LoginShellReadOptions { Shells = [fake], Cancellation = cts.Token });
            Assert.Single(result.Failures);
            Assert.Equal("aborted", result.Failures[0].Reason);
        }
        finally
        {
            File.Delete(fake);
        }
    }

    [Fact]
    public async Task Probe_reaps_child_on_success_and_timeout_leaving_no_zombie_process()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var pidFile = Path.Combine(Path.GetTempPath(), $"longe-probe-pid-{Guid.NewGuid():N}.txt");
        var okShell = Path.Combine(Path.GetTempPath(), $"longe-ok-shell-{Guid.NewGuid():N}.sh");
        var hangShell = Path.Combine(Path.GetTempPath(), $"longe-hang-shell-{Guid.NewGuid():N}.sh");
        var delimiter = DesktopLoginShellEnvironment.Delimiter;
        await File.WriteAllTextAsync(
            okShell,
            $"#!/bin/sh\nprintf '%s' \"$$\" > '{pidFile}'\nprintf '\\0{delimiter}\\0REAPED_OK=1\\0\\0{delimiter}\\0'\n");
        await File.WriteAllTextAsync(
            hangShell,
            $"#!/bin/sh\nprintf '%s' \"$$\" > '{pidFile}'\n/bin/sleep 60\n");
        File.SetUnixFileMode(okShell, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        File.SetUnixFileMode(hangShell, UnixFileMode.UserExecute | UnixFileMode.UserRead);

        try
        {
            var okResult = await DesktopLoginShellEnvironment.ReadAsync(
                Base,
                new LoginShellConfig { TimeoutMs = 5_000 },
                new LoginShellReadOptions { Shells = [okShell] });
            Assert.Empty(okResult.Failures);
            Assert.Equal("1", okResult.Environment["REAPED_OK"]);
            var okPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
            // A zombie process still responds 0 to kill(pid, 0); ESRCH (3) proves waitpid reaped it.
            Assert.Equal(-1, KillProbe(okPid, 0));
            Assert.Equal(3 /* ESRCH */, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());

            var hangResult = await DesktopLoginShellEnvironment.ReadAsync(
                Base,
                new LoginShellConfig { TimeoutMs = 1_000 },
                new LoginShellReadOptions { Shells = [hangShell] });
            Assert.Single(hangResult.Failures);
            Assert.Equal("timeout", hangResult.Failures[0].Reason);
            var hangPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
            Assert.Equal(-1, KillProbe(hangPid, 0));
            Assert.Equal(3 /* ESRCH */, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        }
        finally
        {
            File.Delete(okShell);
            File.Delete(hangShell);
            File.Delete(pidFile);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillProbe(int pid, int sig);
}
