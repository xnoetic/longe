using System.Diagnostics;

internal static class OwnerOnlyTempDirectory
{
    internal static string Create(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var parent = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetTempPath();
        if (string.IsNullOrWhiteSpace(parent))
        {
            throw new InvalidOperationException("current user profile directory is unavailable");
        }

        // Windows 会把 cwd 编码进 session 目录，再叠加哈希与 staging 名；
        // 描述性测试前缀不属于语义，省略它以保留原生路径预算，随机性仍是完整 GUID。
        var name = Guid.NewGuid().ToString("N");
        var path = Path.Combine(parent, OperatingSystem.IsWindows() ? name : prefix + name);
        Longe.LocalStorage.OwnerOnlyPath.EnsureDirectory(path);
        return path;
    }
}

/// <summary>
/// 「同一检出里的 Release 构建/发布」跨进程独占锁（#1007）。多个测试类、测试进程各自经
/// <c>dotnet build/publish --configuration Release</c> 写入同一份 <c>src/*/obj/Release/net10.0</c>
/// 中间产物，MSBuild 之间没有协调，时序撞上就会报 <c>refint/Longe.Composition.dll</c> 被占用。
/// 参与此协议的测试把 Release 构建/发布串行到检出内固定的 owner-only lease 文件上：
/// <c>.longe-test-locks/release-build.lock</c>。锁身份不依赖进程的临时目录或仓库路径的拼写，
/// 同一检出内所有测试进程排队，不同 worktree 互不阻塞。
/// </summary>
/// <remarks>
/// 锁粒度是「每个检出一把」，不可重入：持锁期间不能再调用
/// <see cref="PublishedApplicationTestSupport.PublishAsync"/> 或再次调用
/// <see cref="AcquireAsync"/>，否则自锁。持锁方必须保证锁内只做 Release 构建/发布及其输出检查，
/// 尽快释放。锁文件不得删除或替换；手动构建与 testhost 被强杀后仍运行的构建子进程不受此协议保护。
/// </remarks>
internal static class ReleaseBuildLock
{
    /// <summary>等待预算：全量并行跑时 Release 发布排队可能很长。</summary>
    private static readonly TimeSpan WaitBudget = TimeSpan.FromMinutes(60);

    /// <summary>获取 <paramref name="repositoryRoot"/> 检出对应的 Release 构建锁。</summary>
    /// <param name="repositoryRoot">仓库根目录（含 Longe.slnx 的检出根）。</param>
    /// <param name="cancellation">取消等待。</param>
    /// <returns>独占 lease 流；dispose 时释放锁，POSIX 在 close 前显式解锁。</returns>
    /// <exception cref="InvalidOperationException">预算耗尽时锁仍被他人持有（inner 为
    /// <see cref="Longe.LocalStorage.LocalPathLeaseException"/>）。</exception>
    internal static async ValueTask<FileStream> AcquireAsync(
        string repositoryRoot,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        cancellation.ThrowIfCancellationRequested();
        // #1007：不能按 TMPDIR + 路径字符串哈希选锁，否则同检出会因临时目录、末尾 /、
        // 大小写别名等分裂成多把锁。让文件系统在同一检出内解析固定条目；安全校验失败直接上抛。
        var lockDirectory = Path.Combine(Path.GetFullPath(repositoryRoot), ".longe-test-locks");
        Longe.LocalStorage.OwnerOnlyPath.EnsureDirectory(lockDirectory);
        var path = Path.Combine(lockDirectory, "release-build.lock");
        try
        {
            return await Longe.LocalStorage.ExclusiveLeaseWait.AcquireAsync(
                path, WaitBudget, cancellation);
        }
        catch (Longe.LocalStorage.LocalPathLeaseException ex)
        {
            throw new InvalidOperationException(
                $"timed out waiting {WaitBudget} for the release build lock {path}; " +
                "another test process is holding the Release build/publish lease for this checkout",
                ex);
        }
    }
}

internal static class OwnerOnlyTestDirectory
{
    internal static string Ensure(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Longe.LocalStorage.OwnerOnlyPath.EnsureDirectory(path);
        return Path.GetFullPath(path);
    }
}

internal static class OwnerOnlyTestFile
{
    internal static async Task WriteAllTextAsync(
        string path,
        string contents,
        CancellationToken cancellation = default)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(contents);
        await WriteAllBytesAsync(path, bytes, cancellation);
    }

    internal static async Task WriteAllBytesAsync(
        string path,
        byte[] contents,
        CancellationToken cancellation = default)
    {
        await using var stream = Longe.LocalStorage.OwnerOnlyPath.OpenFile(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(contents.AsMemory(), cancellation);
    }

    internal static void WriteAllText(string path, string contents)
        => WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(contents));

    internal static void WriteAllBytes(string path, ReadOnlySpan<byte> contents)
    {
        using var stream = Longe.LocalStorage.OwnerOnlyPath.OpenFile(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.SequentialScan);
        stream.Write(contents);
    }
}

internal static class PublishedApplicationTestSupport
{
    internal static async Task<string> ResolveOrPublishAsync(
        string environmentVariable,
        string project,
        string assembly,
        string outputPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPrefix);
        var prepublished = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(prepublished))
        {
            var full = Path.GetFullPath(prepublished);
            return File.Exists(full)
                ? full
                : throw new FileNotFoundException("missing pre-published application entry", full);
        }

        var output = OwnerOnlyTempDirectory.Create(outputPrefix);
        return await PublishAsync(FindRepositoryRoot(), project, assembly, output);
    }

    internal static async Task<string> PublishAsync(
        string repositoryRoot,
        string project,
        string assembly,
        string output)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(output);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repositoryRoot,
        };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        // #1275：测试进程里的 publish 不启 MSBuild server——否则一个常驻 server 会继承
        // 测试宿主的控制台管道，`dotnet test` 在测试跑完后仍等不到 EOF（看起来像挂死）。
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.ArgumentList.Add("publish");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add("Release");
        start.ArgumentList.Add("--nologo");
        start.ArgumentList.Add("--disable-build-servers");
        // 内部 publish 限定单 MSBuild 节点，避免多个 Web csproj 的 build.mjs 在全局
        // web build lock 上并发等待；外层 driver 的 -m:1 不会传进测试进程。
        start.ArgumentList.Add("-m:1");
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(output);

        // #1007：publish 写 src/*/obj/Release/net10.0 中间产物，同一检出内多个测试进程/类
        // 并发发布会互相踩 refint；串行到每检出一把 lease。进程退出且 stdout/stderr 读完才释放。
        await using var releaseBuild = await ReleaseBuildLock.AcquireAsync(repositoryRoot);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"failed to publish {project}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdoutTask, stderrTask);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"publish failed: {stderr}\n{stdout}");
        }

        var dll = Path.Combine(output, assembly);
        return File.Exists(dll)
            ? dll
            : throw new FileNotFoundException("missing published application entry", dll);
    }

    internal static void AssertAdjacentWorkerPayload(string entryDll)
    {
        var directory = Path.GetDirectoryName(entryDll)
            ?? throw new InvalidOperationException($"published entry has no directory: {entryDll}");
        foreach (var name in new[]
        {
            "Longe.PtcRuntime.Worker.dll",
            "Longe.PtcRuntime.Worker.deps.json",
            "Longe.PtcRuntime.Worker.runtimeconfig.json",
        })
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("missing published worker payload", path);
            }
        }

        var appHost = Path.Combine(
            directory,
            OperatingSystem.IsWindows()
                ? "Longe.PtcRuntime.Worker.exe"
                : "Longe.PtcRuntime.Worker");
        if (!File.Exists(appHost))
        {
            throw new FileNotFoundException("missing published worker apphost", appHost);
        }

        if (!OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(appHost) & UnixFileMode.UserExecute) == 0)
        {
            throw new InvalidOperationException(
                $"published worker apphost is not executable: {appHost}");
        }
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Longe.slnx")))
        {
            root = root.Parent;
        }

        return root?.FullName
            ?? throw new DirectoryNotFoundException("could not locate Longe.slnx");
    }
}
