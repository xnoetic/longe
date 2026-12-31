using System.ComponentModel;
using System.Diagnostics;
using Longe.Agent.CrashFixture;
using Longe.LocalStorage;

namespace Longe.Agent.Tests;

// S-9, R-22. All children are synthetic, independent and short-lived.
public sealed class CommandProcessTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("longe 命令 ");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    public void Dispose() => folder.Delete(recursive: true);

    private CommandProcess Create(string script, string? executable = null, string? identity = null)
    {
        var info = new ProcessStartInfo(executable ?? "/bin/bash")
        {
            WorkingDirectory = folder.FullName,
            ArgumentList = { "-c", script }
        };
        info.Environment.Clear();
        info.Environment["LANG"] = "C";
        return new CommandProcess(info, identity ?? LocalPathProbe.Inspect(folder.FullName).Identity);
    }

    private static async Task Gone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            await process.WaitForExitAsync().WaitAsync(Deadline);
        }
        catch (ArgumentException) { } // Reaped before the lookup.
    }

    [Theory]
    [InlineData(0)]
    [InlineData(125)]
    [InlineData(127)]
    public async Task S9_ShellExitReapsUnwaitedChildAndReturnsOriginalStatus(int code)
    {
        using var other = Process.Start("/bin/sleep", "40")!;
        try
        {
            await using var command = Create($"/bin/sleep 40 & echo $!; echo done >&2; exit {code}");
            command.Start();
            var id = int.Parse((await command.StandardOutput.ReadLineAsync().WaitAsync(Deadline))!);
            Assert.Equal(code, await command.WaitForExitAsync().WaitAsync(Deadline));
            Assert.Equal("done\n", await command.StandardOutput.ReadToEndAsync().WaitAsync(Deadline));
            await Gone(id);
            Assert.False(other.HasExited);
        }
        finally
        {
            if (!other.HasExited) other.Kill();
            await other.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task S9_NoImplicitStdinAndSignalExitIsDistinctFromExecFailure()
    {
        await using var signalled = Create("if read line; then exit 55; fi; kill -HUP $$");
        signalled.Start();
        Assert.Equal(129, await signalled.WaitForExitAsync().WaitAsync(Deadline));
        await using var missing = Create("echo never", Path.Combine(folder.FullName, "missing"));
        Assert.Equal(2, Assert.Throws<Win32Exception>(missing.Start).NativeErrorCode);
    }

    [Fact]
    public async Task S9_ChangedDirectoryRejectedBySupervisorBeforeExec()
    {
        await using var command = Create("echo ran > marker");
        var original = folder.FullName + "-original";
        Directory.Move(folder.FullName, original);
        try
        {
            Directory.CreateDirectory(folder.FullName);
            Assert.Throws<CommandDirectoryChangedException>(command.Start);
            Assert.False(File.Exists(Path.Combine(folder.FullName, "marker")));
            Assert.False(File.Exists(Path.Combine(original, "marker")));
        }
        finally { Directory.Delete(original, recursive: true); }
    }

    [Fact]
    public async Task S9_ConcurrentOutputCannotBlockTheControlChannelOrForgeExit()
    {
        await using var command = Create("echo 'error:2' >&2; /usr/bin/head -c 1048576 /dev/zero & " +
            "/usr/bin/head -c 1048576 /dev/zero >&2; wait; exit 17");
        command.Start();
        var output = command.StandardOutput.ReadToEndAsync();
        Assert.Equal(17, await command.WaitForExitAsync().WaitAsync(Deadline));
        Assert.StartsWith("error:2\n", await output.WaitAsync(Deadline));
        Assert.Equal(2 * 1048576 + 8, (await output).Length);
    }

    [Fact]
    public async Task S9_StopAndCancellationWaitForShellAndChildWithoutTouchingOtherCommands()
    {
        const string held = "/bin/sleep 40 & echo $$ $!; wait";
        await using var first = Create(held);
        await using var second = Create(held);
        first.Start();
        second.Start();
        var ids = (await first.StandardOutput.ReadLineAsync().WaitAsync(Deadline))!.Split(' ');
        var others = (await second.StandardOutput.ReadLineAsync().WaitAsync(Deadline))!.Split(' ');
        using var stop = new CancellationTokenSource();
        var cancelled = first.WaitForExitAsync(stop.Token);
        var running = second.WaitForExitAsync();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Deadline));
        foreach (var id in ids) await Gone(int.Parse(id));
        Assert.False(running.IsCompleted);
        await Task.WhenAll(second.StopAsync(), second.StopAsync()).WaitAsync(Deadline);
        Assert.Equal(137, await running);
        foreach (var id in others) await Gone(int.Parse(id));
    }

    [Fact]
    public async Task S9_TimeoutPausesTheGroupUntilAnExplicitChoice()
    {
        const string script = "(while :; do echo tick >> activity; /bin/sleep 0.04; done) & echo $!; wait";
        await using var command = Create(script);
        command.Start();
        var pid = int.Parse((await command.StandardOutput.ReadLineAsync().WaitAsync(Deadline))!);
        var activity = Path.Combine(folder.FullName, "activity");
        async Task<long> WaitForActivity(long after)
        {
            for (var i = 0; i < 150; i++)
            {
                if (File.Exists(activity) && new FileInfo(activity).Length > after) return new FileInfo(activity).Length;
                await Task.Delay(20);
            }
            throw new TimeoutException("Background task did not make progress.");
        }
        await WaitForActivity(0);
        Assert.True(command.TryPause());
        var before = new FileInfo(activity).Length;
        await Task.Delay(220);
        Assert.Equal(before, new FileInfo(activity).Length);
        Assert.True(command.Resume());
        await WaitForActivity(before);
        Assert.True(command.TryPause());
        await command.StopAsync().WaitAsync(Deadline);
        await Gone(pid);
        Assert.False(command.Resume());
    }

    [Fact]
    public async Task S9_HostCrashEndsTheCommandGroupWithoutADisposeCallback()
    {
        var id = Wire.Id();
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "longe-crash-" + id));
        try
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Longe.Agent.Tests.runtimeconfig.json"),
                    typeof(Probe).Assembly.Location, id, "command-group", "0" }
            };
            using var host = Process.Start(info)!;
            string? line;
            try { line = await host.StandardOutput.ReadLineAsync().WaitAsync(Deadline); }
            finally
            {
                if (!host.HasExited) host.Kill();
                await host.WaitForExitAsync().WaitAsync(Deadline);
            }
            Assert.True(line != null, await host.StandardError.ReadToEndAsync().WaitAsync(Deadline));
            var ids = line.Split(' ');
            Assert.Equal(2, ids.Length);
            foreach (var pid in ids) await Gone(int.Parse(pid));
        }
        finally { root.Delete(recursive: true); }
    }
}
