using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Longe.Agent;

namespace Longe.Host;

// D-138, Calendar R-8 §1. Safe argument-list invocation of the local `gh` CLI without shell interpolation,
// token extraction, or interactive prompts.

internal sealed record GhCommandResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut = false,
    bool NotFound = false);

internal interface IGhCliRunner
{
    Task<GhCommandResult> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken);
}

internal sealed class ProcessGhCliRunner : IGhCliRunner
{
    private const int MaxStdoutBytes = 8 * 1024 * 1024;
    private const int MaxStderrBytes = 512 * 1024;

    private readonly Func<string?> resolveExecutable;

    internal ProcessGhCliRunner(Func<string?>? resolveExecutable = null)
    {
        this.resolveExecutable = resolveExecutable ?? ResolveGhExecutable;
    }

    public async Task<GhCommandResult> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var executable = resolveExecutable();
        if (string.IsNullOrWhiteSpace(executable))
            return new GhCommandResult(-1, "", "gh CLI not found.", NotFound: true);

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // Keep `gh` strictly non-interactive and color-free; never touch or inject tokens.
        // R-8 only covers github.com; a user-level GH_HOST would silently query an enterprise instance instead.
        psi.Environment["GH_HOST"] = "github.com";
        psi.Environment["GH_PROMPT_DISABLED"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["CLICOLOR"] = "0";

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Win32Exception)
        {
            return new GhCommandResult(-1, "", "gh CLI not found.", NotFound: true);
        }
        catch (FileNotFoundException)
        {
            return new GhCommandResult(-1, "", "gh CLI not found.", NotFound: true);
        }

        if (process is null)
            return new GhCommandResult(-1, "", "Failed to start gh CLI.", NotFound: true);

        using (process)
        {
            try { process.StandardInput.Close(); } catch { }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var stdoutTask = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxStdoutBytes, timeoutCts.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError.BaseStream, MaxStderrBytes, timeoutCts.Token);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                KillTree(process);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                throw;
            }

            string stdout = "";
            string stderr = "";
            try { stdout = await stdoutTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (IOException) { }
            try { stderr = await stderrTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (IOException) { }

            if (timedOut)
                return new GhCommandResult(-1, stdout, string.IsNullOrEmpty(stderr) ? "gh command timed out." : stderr, TimedOut: true);

            return new GhCommandResult(process.ExitCode, stdout, stderr);
        }
    }

    internal static string? ResolveGhExecutable()
    {
        // A .cmd shim re-parses arguments through cmd.exe, which would break the argument-list guarantee.
        var name = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var dirs = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var trimmed = dir.Trim();
            // A relative PATH entry would resolve against the working directory.
            if (Path.IsPathFullyQualified(trimmed) && seen.Add(trimmed))
                dirs.Add(trimmed);
        }

        // First search current PATH, then CommandRuntime's login-shell captured search paths (covers macOS .app launch).
        var rawPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(rawPath))
        {
            foreach (var segment in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                AddDir(segment);
        }

        try
        {
            var envView = CommandRuntime.Describe();
            foreach (var d in envView.Inherited) AddDir(d);
            foreach (var d in envView.Added) AddDir(d);
        }
        catch
        {
            // Fall through to well-known fallback directories.
        }

        if (OperatingSystem.IsMacOS())
        {
            AddDir("/opt/homebrew/bin");
            AddDir("/usr/local/bin");
            AddDir("/usr/bin");
        }
        else if (OperatingSystem.IsLinux())
        {
            AddDir("/usr/local/bin");
            AddDir("/usr/bin");
            AddDir("/snap/bin");
        }

        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static async Task<string> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
            if (read <= 0) break;
            var keep = Math.Min(read, maxBytes - total);
            if (keep > 0)
            {
                ms.Write(buffer, 0, keep);
                total += keep;
            }
            if (total >= maxBytes)
            {
                // Drain remaining output so the child never blocks on a full pipe.
                while (await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false) > 0) { }
                break;
            }
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            try { process.Kill(); }
            catch (Exception again) when (again is InvalidOperationException or Win32Exception) { }
        }
    }
}
