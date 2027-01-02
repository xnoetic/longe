using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Longe.Agent;

internal sealed class CommandDirectoryChangedException() : Win32Exception("审批时的工作目录已改变。");

/// <summary>
/// S-9, R-22. One noninteractive command in a new session. Only the supervisor
/// may signal the group, while the leader's PID is still reserved. Closing the
/// host's control pipe has the same effect on cancellation, disposal or crash.
/// </summary>
internal sealed class CommandProcess : IAsyncDisposable
{
    private readonly Process supervisor;
    private readonly object control = new();
    private TaskCompletionSource<string>? pending;
    private bool paused;
    private Task<int>? completion;
    private int started;
    private int stopping;

    internal CommandProcess(ProcessStartInfo command, string workingDirectoryIdentity,
        string? projectRoot = null, string? projectIdentity = null)
    {
        if (!Path.IsPathFullyQualified(command.FileName) || !Path.IsPathFullyQualified(command.WorkingDirectory) ||
            command.Arguments.Length != 0 || command.UseShellExecute)
            throw new ArgumentException("Command requires an absolute executable and directory and an argument list.", nameof(command));
        if ((projectRoot != null || projectIdentity != null) &&
            (string.IsNullOrEmpty(projectRoot) || !Path.IsPathFullyQualified(projectRoot) || string.IsNullOrEmpty(projectIdentity) ||
             !CommandSandbox.Available)) throw new CommandSandboxUnavailableException();
        var info = new ProcessStartInfo(CommandSandbox.Helper)
        {
            WorkingDirectory = command.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = command.StandardOutputEncoding ?? Encoding.UTF8,
            StandardErrorEncoding = Encoding.ASCII
        };
        // M18 D-115 (#428): Always pass read-deny paths (master key, vault-v1/, owner.key, cli-admin.key,
        // CREDENTIALS_DIRECTORY) even when projectRoot is empty (Full / relaxed write mode).
        // Seatbelt enforces them in both cases. On Linux the helper installs no Landlock rules in
        // Full or relaxed mode, so these files stay readable there (R-76 residual risk).
        if (CommandSandbox.ReadDenyAvailable)
        {
            foreach (var denyPath in CommandSandbox.CollectProtectedDenyReadPaths())
            {
                info.ArgumentList.Add("--deny-read");
                info.ArgumentList.Add(denyPath);
            }
        }
        info.ArgumentList.Add(workingDirectoryIdentity);
        info.ArgumentList.Add(projectRoot ?? "");
        info.ArgumentList.Add(projectIdentity ?? "");
        info.ArgumentList.Add(command.FileName);
        foreach (var arg in command.ArgumentList) info.ArgumentList.Add(arg);
        // Preserve exactly the resolved command environment, never merge the host's,
        // and strip any systemd credential or CLI admin environment variables (D-115 / #428).
        info.Environment.Clear();
        foreach (var pair in command.Environment)
        {
            if (string.Equals(pair.Key, "CREDENTIALS_DIRECTORY", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.StartsWith("LONGE_CLI_ADMIN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pair.Key, "LONGE_OWNER_KEY", StringComparison.OrdinalIgnoreCase))
                continue;
            info.Environment.Add(pair);
        }
        supervisor = new Process { StartInfo = info };
    }

    // The command's stdout and stderr share this pipe. Its stdin is /dev/null.
    internal StreamReader StandardOutput => supervisor.StandardOutput;

    internal void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Command already started.");
        if (!supervisor.Start()) throw new Win32Exception("无法启动命令管理进程。");
        try
        {
            // The close-on-exec handshake distinguishes exec failure from a command
            // that chose to exit 125 or 127. Never parse the command's own output.
            var line = supervisor.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (line == "cwd") throw new CommandDirectoryChangedException();
            if (line == "sandbox") throw new CommandSandboxUnavailableException();
            if (line != null && line.StartsWith("error:", StringComparison.Ordinal) &&
                int.TryParse(line.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var error))
                throw new Win32Exception(error);
            if (line != "ok") throw new IOException("无法确认命令是否已启动。");
            completion = ObserveAsync();
        }
        catch (TimeoutException e)
        {
            throw new IOException("无法确认命令是否已启动。", e);
        }
        finally
        {
            if (completion == null) RequestStop();
        }
    }

    private async Task<int> ObserveAsync()
    {
        // A single reader owns the private channel, even if a pause times out
        // while the supervisor is reporting an exit or the host is stopping.
        try
        {
            string? reply;
            while ((reply = await supervisor.StandardError.ReadLineAsync().ConfigureAwait(false)) is "paused" or "resumed")
                Volatile.Read(ref pending)?.TrySetResult(reply);
            if (reply != "done") RequestStop();
            await supervisor.WaitForExitAsync().ConfigureAwait(false);
            if (reply != "done") throw new IOException("无法确认命令和子进程已结束。");
            return supervisor.ExitCode;
        }
        finally { Volatile.Read(ref pending)?.TrySetResult(""); }
    }

    // The supervisor stays awake while its group is stopped. Only offer the
    // user a timeout decision after the kernel acknowledges a stopped shell.
    internal bool TryPause() => ChangeState(true);
    internal bool Resume() => ChangeState(false);

    private bool ChangeState(bool pause)
    {
        lock (control)
        {
            if (completion == null || completion.IsCompleted || Volatile.Read(ref stopping) != 0 ||
                pause == paused) return false;
            var ack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref pending, ack);
            try
            {
                if (supervisor.HasExited) return false;
                supervisor.StandardInput.BaseStream.WriteByte((byte)(pause ? 'P' : 'R'));
                supervisor.StandardInput.BaseStream.Flush();
                var reply = ack.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                if (reply == (pause ? "paused" : "resumed"))
                {
                    paused = pause;
                    return Volatile.Read(ref stopping) == 0;
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException) { }
            finally { Volatile.Write(ref pending, null); }
            RequestStop();
            return false;
        }
    }

    private void RequestStop()
    {
        if (Interlocked.Exchange(ref stopping, 1) == 0) supervisor.StandardInput.Close();
    }

    internal async Task<int> WaitForExitAsync(CancellationToken token = default)
    {
        var exit = completion ?? throw new InvalidOperationException("Command has not started.");
        using var registration = token.UnsafeRegister(static state => ((CommandProcess)state!).RequestStop(), this);
        var code = await exit.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return code;
    }

    internal Task StopAsync()
    {
        if (completion == null) return Task.CompletedTask;
        RequestStop();
        return completion;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally { supervisor.Dispose(); }
    }
}
