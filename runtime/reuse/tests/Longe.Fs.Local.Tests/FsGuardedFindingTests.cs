using Longe.Fs;

namespace Longe.Fs.Local.Tests;

/// <summary>
/// formal/lean/findings/fsguarded-* 修复的回归测试：
/// display/key 分叉写钉死在 canonical key、观察者回调再入拒绝、安全拒绝的错误码分流。
/// </summary>
public sealed class FsGuardedFindingTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-fsguarded-");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>伪造「resolve 后 display 拼写被换绑」的 FsTarget：key 与 display 指向不同文件。</summary>
    private static FsTarget Diverged(FsTarget resolved, string displayPath)
        => new(resolved.TargetKey, displayPath);

    /// <summary>把 <paramref name="path"/> 的版本令牌伪造成与 <paramref name="asOf"/> 一致（同 mtime 同 size）。</summary>
    private static void ForgeVersionToken(string path, string asOf)
    {
        var reference = new FileInfo(asOf);
        reference.Refresh();
        var size = reference.Length;
        var seed = new string('d', checked((int)size));
        OwnerOnlyTestFile.WriteAllText(path, seed);
        File.SetLastWriteTimeUtc(path, reference.LastWriteTimeUtc);
    }

    // ---- fsguarded-display-key-divergence ----

    [Fact]
    public async Task Guarded_replace_verifies_and_commits_on_the_canonical_target()
    {
        // 版本复核与发布都必须钉在 canonical key：旧实现按 key 复核、按 display 发布，
        // 伪造同版本令牌的 display 文件即可骗过发布复核，写落在未复核的对象上。
        var keyPath = Path.Combine(_root, "key.txt");
        var displayPath = Path.Combine(_root, "display.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "canonical");
        ForgeVersionToken(displayPath, keyPath);

        var fs = new LocalFileSystem(_root);
        var key = await fs.ResolveAsync("key.txt");
        var version = (await fs.StatAsync(key))!.Version;

        var outcome = await fs.WriteTextAsync(
            Diverged(key, displayPath),
            "payload",
            FsWriteIntent.ReplaceIfVersion(version));

        Assert.Equal("payload", await File.ReadAllTextAsync(keyPath));
        Assert.Equal(new string('d', "canonical".Length), await File.ReadAllTextAsync(displayPath));
        Assert.False(outcome.Created);
        Assert.Equal("canonical", outcome.Before);
        Assert.Equal((await fs.StatAsync(key))!.Version, outcome.Version);
    }

    [Fact]
    public async Task Unguarded_write_observes_and_commits_on_the_canonical_target()
    {
        // 无守卫写同样钉在 key：display 分叉时旧实现「读 K 写 D」。
        var keyPath = Path.Combine(_root, "key.txt");
        var displayPath = Path.Combine(_root, "display.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "canonical");
        await OwnerOnlyTestFile.WriteAllTextAsync(displayPath, "diverged!");

        var fs = new LocalFileSystem(_root);
        var key = await fs.ResolveAsync("key.txt");

        var outcome = await fs.WriteTextAsync(Diverged(key, displayPath), "payload");

        Assert.Equal("payload", await File.ReadAllTextAsync(keyPath));
        Assert.Equal("diverged!", await File.ReadAllTextAsync(displayPath));
        Assert.Equal("canonical", outcome.Before);
        Assert.False(outcome.Created);
    }

    [Fact]
    public async Task Guarded_edit_verifies_and_commits_on_the_canonical_target()
    {
        var keyPath = Path.Combine(_root, "key.txt");
        var displayPath = Path.Combine(_root, "display.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "alpha beta");
        ForgeVersionToken(displayPath, keyPath);

        var fs = new LocalFileSystem(_root);
        var key = await fs.ResolveAsync("key.txt");
        var version = (await fs.StatAsync(key))!.Version;

        var outcome = await fs.EditTextAsync(
            Diverged(key, displayPath),
            new FsEditRequest("beta", "gamma"),
            version);

        Assert.Equal("alpha gamma", await File.ReadAllTextAsync(keyPath));
        Assert.Equal(new string('d', "alpha beta".Length), await File.ReadAllTextAsync(displayPath));
        Assert.Equal("alpha beta", outcome.Before);
        Assert.Equal("alpha gamma", outcome.After);
    }

    // ---- fsguarded-observer-reentry ----

    [Fact]
    public async Task Observer_reentry_into_a_locked_operation_is_denied_not_deadlocked()
    {
        // 观察者回调在 per-key 临界区内同步派发：回调里再次进入带锁操作必须被拒绝
        // （SemaphoreSlim 无再入检测——旧实现同 key 会把自己排死、跨 key 会 ABBA 成环）。
        var keyPath = Path.Combine(_root, "watched.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "seed");
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("watched.txt");

        Exception? reentry = null;
        using var subscription = fs.Observe(observation =>
        {
            try
            {
                _ = fs.StatAsync(target).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                reentry ??= ex;
            }
        });

        // 旧实现：嵌套 WaitAsync 在同一异步流里等自己持有的信号量——挂死；
        // 30s 超时把它落成断言失败而非挂住套件。修复后立即 FS_DENIED，读照常完成。
        var read = await fs.ReadTextAsync(target)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("seed", read);

        var failure = Assert.IsType<FsException>(reentry);
        Assert.Equal(FsErrorCodes.Denied, failure.Code);
    }

    [Fact]
    public async Task Observer_exception_does_not_block_other_observers_and_stays_visible()
    {
        var keyPath = Path.Combine(_root, "watched.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "seed");
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("watched.txt");

        var secondDeliveries = 0;
        using var first = fs.Observe(_ => throw new InvalidOperationException("observer one failed"));
        using var second = fs.Observe(_ => Interlocked.Increment(ref secondDeliveries));

        // 单个观察者失败：同批其余观察者仍收到派发；首个异常派发完后沿调用方传播。
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await fs.ReadTextAsync(target).AsTask());
        Assert.Equal(1, Volatile.Read(ref secondDeliveries));
    }

    // ---- fsguarded-security-error-codes ----

    [Fact]
    public async Task Write_through_a_symlink_display_is_refused_with_not_regular_file()
    {
        // 与读路径同码：display 末段是链接 → FS_NOT_REGULAR_FILE
        // （旧实现的写侧 Map 没有 LocalPathSecurityException 分流，压平成 FS_IO_ERROR）。
        var keyPath = Path.Combine(_root, "key.txt");
        var linkPath = Path.Combine(_root, "link.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(keyPath, "canonical");
        File.CreateSymbolicLink(linkPath, keyPath);

        var fs = new LocalFileSystem(_root);
        var key = await fs.ResolveAsync("key.txt");

        var failure = await Assert.ThrowsAsync<FsException>(async () =>
            await fs.WriteTextAsync(new FsTarget(key.TargetKey, linkPath), "payload"));
        Assert.Equal(FsErrorCodes.NotRegularFile, failure.Code);
        Assert.Equal("canonical", await File.ReadAllTextAsync(keyPath));
    }

    [Fact]
    public async Task Guarded_write_with_diverged_display_reparse_point_is_refused_closed()
    {
        // display 拼写守卫无条件运行：链接末段即使 key 缺席也拒绝（fail closed），
        // 不再等到发布期才在原子写里拦下。
        var linkPath = Path.Combine(_root, "link.txt");
        File.CreateSymbolicLink(linkPath, Path.Combine(_root, "does-not-exist.txt"));

        var fs = new LocalFileSystem(_root);
        var missing = await fs.ResolveAsync("missing.txt");

        var failure = await Assert.ThrowsAsync<FsException>(async () =>
            await fs.WriteTextAsync(new FsTarget(missing.TargetKey, linkPath), "payload"));
        Assert.Equal(FsErrorCodes.NotRegularFile, failure.Code);
    }
}
