using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Longe.LocalStorage;
using Longe.Subprocess;

namespace Longe.Skill.Library.Local;

internal sealed class GitSkillSource(ISubprocessRuntime runtime, string libraryDirectory, string executable)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int FileLimit = 8 * 1024 * 1024;
    private const int TotalLimit = 64 * 1024 * 1024;
    private const long StagingLimit = 256L * 1024 * 1024;

    internal async ValueTask<(LocalContentSnapshot Content, string Commit)> AcquireAsync(SkillSource source, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var token = deadline.Token;
        var environment = IsolatedEnvironment();
        var git = await runtime.ResolveExecutableAsync(executable, environment, token).ConfigureAwait(false);
        var version = Utf8.GetString(await RunAsync(git, libraryDirectory, ["--version"], environment, 1024, token, monitorStaging: false).ConfigureAwait(false));
        var match = Regex.Match(version, @"git version (\d+)\.(\d+)", RegexOptions.CultureInvariant);
        if (!match.Success || int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) < 2
            || (match.Groups[1].Value == "2" && int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) < 32))
            throw new InvalidOperationException("Skill Git sources require Git 2.32 or newer for configuration isolation; configure gitExecutable.");
        var stage = Path.Combine(libraryDirectory, "git-staging", Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(stage);
        var stageIdentity = OwnerOnlyPath.CaptureDirectory(stage);
        var empty = Path.Combine(stage, "empty"); OwnerOnlyPath.EnsureDirectory(empty);
        var repo = Path.Combine(stage, "repo"); OwnerOnlyPath.EnsureDirectory(repo);
        string[] prefix = ["--no-pager", "--literal-pathspecs", "-c", "core.hooksPath=" + empty,
            "-c", "credential.helper=", "-c", "credential.interactive=false", "-c", "protocol.allow=never",
            "-c", "protocol.https.allow=always", "-c", "protocol.file.allow=" + (Path.IsPathFullyQualified(source.Location) ? "always" : "never"),
            "-c", "http.followRedirects=false", "-c", "fetch.fsckObjects=true", "-c", "transfer.fsckObjects=true",
            "-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "fetch.unpackLimit=1", "--git-dir=" + repo];
        Exception? failure = null;
        try
        {
            await RunAsync(git, stage, [.. prefix, "init", "--bare", "--template=" + empty, repo], environment, 8192, token).ConfigureAwait(false);
            await RunAsync(git, stage, [.. prefix, "fetch", "--depth=1", "--no-tags", "--no-recurse-submodules", "--no-auto-gc", "--", source.Location, source.RequestedRef!], environment, 8192, token).ConfigureAwait(false);
            var commit = Utf8.GetString(await RunAsync(git, stage, [.. prefix, "rev-parse", "--verify", "FETCH_HEAD^{commit}"], environment, 1024, token).ConfigureAwait(false)).Trim();
            if (!Regex.IsMatch(commit, "^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Git did not resolve an exact commit.");
            var tree = source.Subdirectory.Length == 0 ? commit : commit + ":" + source.Subdirectory;
            var listing = Utf8.GetString(await RunAsync(git, stage, [.. prefix, "ls-tree", "-r", "-z", "-l", tree], environment, 1024 * 1024, token).ConfigureAwait(false));
            var entries = new List<(string Path, string ObjectId, int Size)>();
            long total = 0;
            foreach (var record in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = record.IndexOf('\t');
                if (separator < 0) throw new InvalidDataException("Invalid Git tree record.");
                var metadata = record[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (metadata.Length != 4 || metadata[0] is not ("100644" or "100755") || metadata[1] != "blob")
                    throw new InvalidDataException("Git skill sources may contain only regular files; links and submodules are rejected.");
                if (!int.TryParse(metadata[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > FileLimit
                    || (total += size) > TotalLimit || entries.Count >= 1024)
                    throw new InvalidDataException("Git skill source exceeds the content size limit.");
                if (!Regex.IsMatch(metadata[2], "^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Invalid Git object identity.");
                entries.Add((record[(separator + 1)..], metadata[2], size));
            }
            // 先验证全体路径与跨平台冲突，再取得正文；不把 Git 路径交给 checkout 或 shell。
            LocalContentSnapshot.FromFiles(entries.Select(entry => new KeyValuePair<string, byte[]>(entry.Path, [])));
            var files = new List<KeyValuePair<string, byte[]>>();
            foreach (var entry in entries)
            {
                var bytes = await RunAsync(git, stage, [.. prefix, "cat-file", "blob", entry.ObjectId], environment, entry.Size, token).ConfigureAwait(false);
                if (bytes.Length != entry.Size) throw new InvalidDataException("Git blob length differs from its tree record.");
                files.Add(new(entry.Path, bytes));
            }
            return (LocalContentSnapshot.FromFiles(files), commit);
        }
        catch (OperationCanceledException exception) when (!cancellation.IsCancellationRequested)
        { failure = new TimeoutException("Git skill acquisition exceeded its 120 second deadline.", exception); throw failure; }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try { OwnerOnlyPath.DeletePrivateTree(stage, stageIdentity); }
            catch (Exception cleanup) when (failure is not null) { failure.Data["SkillGitCleanupFailure"] = cleanup; }
        }
    }

    private async ValueTask<byte[]> RunAsync(string git, string cwd, string[] arguments,
        IReadOnlyDictionary<string, string?> environment, int maximumBytes, CancellationToken cancellation, bool monitorStaging = true)
    {
        // 仅 child 的 umask 收紧，宿主进程不改变全局 umask。所有不可信值始终为 argv。
        string[] argv = OperatingSystem.IsWindows() ? [git, .. arguments]
            : ["/bin/sh", "-c", "umask 077; exec \"$@\"", "longe-skill-git", git, .. arguments];
        var process = runtime.Spawn(new(argv, cwd,
            new(SubprocessStdinMode.Ignore, SubprocessOutputMode.Pipe, SubprocessOutputMode.Collect(16384)), 500, cancellation, environment));
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var monitor = monitorStaging ? MonitorAsync(cwd, process, monitorCancellation.Token) : Task.CompletedTask;
        Exception? failure = null;
        try
        {
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            while (true)
            {
                var count = await process.StandardOutput!.ReadAsync(buffer, cancellation).ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > maximumBytes) throw new InvalidDataException("Git output exceeds its declared byte limit.");
                output.Write(buffer, 0, count);
            }
            var outcome = await process.Done.ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!outcome.Succeeded) throw new IOException("Git source acquisition failed: " + process.CollectedStderr!.ReadFrom(0).Text.Trim());
            return output.ToArray();
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            monitorCancellation.Cancel();
            process.Terminate();
            try
            {
                await process.Done.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested) { }
            catch (Exception cleanup) when (failure is not null) { failure.Data["SkillGitProcessCleanupFailure"] = cleanup; }
        }
    }

    private static async Task MonitorAsync(string directory, ISubprocessHandle process, CancellationToken cancellation)
    {
        try
        {
            while (!process.Done.IsCompleted)
            {
                await Task.WhenAny(process.Done, Task.Delay(100, cancellation)).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                // Git fetch 没有总下载硬配额；按 100ms 检查私有 staging，超量即终止整棵进程树。
                // 这是截止时间之外的主动磁盘预算检查，不声称每个网络字节都被同步拦截。
                if (DirectoryBytes(directory, 0) > StagingLimit) throw new InvalidDataException("Git staging exceeds the 256 MiB acquisition budget.");
            }
        }
        catch { process.Terminate(); throw; }
    }

    internal static long DirectoryBytes(string directory, int depth, Action<string>? beforeInspect = null, Action<string>? beforeOpen = null)
    {
        var identity = OwnerOnlyPath.CaptureDirectory(directory, tightenPermissions: false);
        for (var attempt = 0; ; attempt++)
        {
            OwnerOnlyPath.ValidateDirectory(directory, identity, tightenPermissions: false);
            try { return MeasureDirectory(directory, depth, beforeInspect, beforeOpen); }
            // Git 的临时 pack/lock rename 只让当前采样失效；有限重试仍重新验证整个暂存根。
            catch (FileNotFoundException) when (attempt < 2) { }
            catch (DirectoryNotFoundException) when (attempt < 2) { }
            // no-follow open 保留原生缺失码；只重试消失，不能吞掉权限或安全拒绝。
            catch (IOException exception) when (attempt < 2
                && exception is not LocalPathSecurityException
                && exception.InnerException is Win32Exception native
                && (native.NativeErrorCode == 2 || OperatingSystem.IsWindows() && native.NativeErrorCode == 3))
            { }
            catch (LocalPathSecurityException exception) when (attempt < 2 && exception.Failure is LocalPathSecurityFailure.Missing or LocalPathSecurityFailure.IdentityChanged) { }
        }
    }

    private static long MeasureDirectory(string directory, int depth, Action<string>? beforeInspect, Action<string>? beforeOpen)
    {
        if (depth > 32) throw new InvalidDataException("Git staging has excessive directory depth.");
        OwnerOnlyPath.ValidateDirectory(directory, tightenPermissions: false);
        long bytes = 0; var count = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            beforeInspect?.Invoke(path);
            if (++count > 100_000) throw new InvalidDataException("Git staging has excessive entries.");
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Git staging contains a link.");
            if ((attributes & FileAttributes.Directory) != 0) bytes += MeasureDirectory(path, depth + 1, beforeInspect, beforeOpen);
            else
            {
                // 预算观察不改 Git 正在管理的对象权限；临时 rename 由整次采样的有限重试处理。
                beforeOpen?.Invoke(path);
                using var opened = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.None, tightenPermissions: false);
                bytes += opened.Length;
            }
            if (bytes > StagingLimit) return bytes;
        }
        return bytes;
    }

    private static Dictionary<string, string?> IsolatedEnvironment()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            var name = (string)item.Key;
            if (name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase)
                || name is "BASH_ENV" or "ENV" or "SSH_ASKPASS" or "LD_PRELOAD") environment[name] = null;
        }
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        environment["GIT_NO_LAZY_FETCH"] = "1";
        // 固定 C locale：AcquireAsync 以正则解析 `git --version` 的人类可读输出，
        // 不能随用户语言的 gettext 译文漂移（#1437；与 Git.Runner / GitReadRunner 同一约定）。
        environment["LC_ALL"] = "C";
        return environment;
    }
}
