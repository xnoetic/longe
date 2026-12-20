using System.Collections.Concurrent;
using Longe.Fs;
using Longe.Fs.Local;

namespace Longe.Fs.Local.Tests;

/// <summary>
/// <see cref="LocalFileSystem.WatchTargetAsync"/> 的单目标失效缝测试（#345 D-B3）：
/// 真实临时目录 + 真实 <see cref="FileSystemWatcher"/>；事件到达是 OS 异步的，
/// 用有界轮询收敛。文件目标只放行该路径；目录目标只报直接子项；任何事件都折成
/// 一次 changed(null) 失效。
/// </summary>
public sealed class WatchTargetTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NegativeWindow = TimeSpan.FromMilliseconds(500);

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "longe-watch-target-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class Collected : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Exception?> _events = new();
        private readonly IAsyncDisposable _watch;

        public Collected(IAsyncDisposable watch) => _watch = watch;

        internal int Count => _events.Count;

        internal void Clear() { while (_events.TryDequeue(out _)) { } }

        public ValueTask DisposeAsync() => _watch.DisposeAsync();
    }

    private static async Task<Collected> WatchAsync(IFileSystem fs, string path, ConcurrentQueue<Exception?> events)
    {
        var target = await fs.ResolveAsync(path);
        return new Collected(await fs.WatchTargetAsync(target, events.Enqueue));
    }

    private static async Task<bool> WaitForAsync(Func<bool> done)
    {
        var deadline = Environment.TickCount64 + (long)EventTimeout.TotalMilliseconds;
        while (!done() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
        }

        return done();
    }

    private static async Task SettleAsync() => await Task.Delay(NegativeWindow);

    [Fact]
    public async Task File_target_fires_on_write_delete_recreate_and_ignores_siblings()
    {
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var file = Path.Combine(temp.Path, "watched.txt");
        var sibling = Path.Combine(temp.Path, "sibling.txt");
        File.WriteAllText(file, "seed");
        File.WriteAllText(sibling, "seed");

        var events = new ConcurrentQueue<Exception?>();
        await using var watch = await WatchAsync(fs, file, events);

        File.WriteAllText(file, "one");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "target write produced no invalidation");
        events.Clear();

        File.WriteAllText(sibling, "two");
        await SettleAsync();
        Assert.Empty(events);

        File.Delete(file);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "target delete produced no invalidation");
        events.Clear();

        File.WriteAllText(file, "recreated");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "target recreate produced no invalidation");
    }

    [Fact]
    public async Task Directory_target_fires_on_direct_children_and_ignores_grandchildren()
    {
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var dir = Path.Combine(temp.Path, "watched");
        var nested = Path.Combine(dir, "nested");
        Directory.CreateDirectory(nested);

        var events = new ConcurrentQueue<Exception?>();
        await using var watch = await WatchAsync(fs, dir, events);

        // 一次写入可产生多条异步事件；先验证负例，避免把直系子项的迟到事件算作孙项事件。
        File.WriteAllText(Path.Combine(nested, "grandchild.txt"), "deep");
        await SettleAsync();
        Assert.Empty(events);

        File.WriteAllText(Path.Combine(dir, "child.txt"), "one");
        Directory.CreateDirectory(Path.Combine(dir, "child-dir"));
        Assert.True(await WaitForAsync(() => events.Count >= 1), "direct child produced no invalidation");
    }

    [Fact]
    public async Task Directory_target_survives_delete_and_recreate()
    {
        // FileSystemWatcher 绑的是目录 inode：目录目标删除+重建后，只绑自身的旧实现
        // 对新 inode 静默死绑（无 Error、无 Deleted，之后事件全丢）。修复后父目录
        // watcher 跟踪目标 entry 的生死、重建时按名重挂子项 watcher。
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var dir = Path.Combine(temp.Path, "watched");
        Directory.CreateDirectory(dir);

        var events = new ConcurrentQueue<Exception?>();
        await using var watch = await WatchAsync(fs, dir, events);

        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "initial child event produced no invalidation");
        events.Clear();

        Directory.Delete(dir, recursive: true);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "directory delete produced no invalidation");
        events.Clear();

        Directory.CreateDirectory(dir);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "directory recreate produced no invalidation");
        events.Clear();

        // 死绑复现面：新 inode 内的变化仍要产生失效。
        File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "event inside recreated directory produced no invalidation");
    }

    [Fact]
    public async Task Directory_target_survives_rename_away_and_back()
    {
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var dir = Path.Combine(temp.Path, "watched");
        var away = Path.Combine(temp.Path, "away");
        Directory.CreateDirectory(dir);

        var events = new ConcurrentQueue<Exception?>();
        await using var watch = await WatchAsync(fs, dir, events);

        Directory.Move(dir, away);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "rename away produced no invalidation");
        events.Clear();

        Directory.Move(away, dir);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "rename back produced no invalidation");
        events.Clear();

        File.WriteAllText(Path.Combine(dir, "back.txt"), "b");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "event after rename-back produced no invalidation");
    }

    [Fact]
    public async Task File_target_rename_away_fires_an_invalidation()
    {
        // 旧名一侧触及目标也放行：file→other 改名离开是失效（旧实现的 basename
        // Filter 在源头把新名不同的事件吞掉，rename-away 静默漏报）。
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var file = Path.Combine(temp.Path, "watched.txt");
        File.WriteAllText(file, "seed");

        var events = new ConcurrentQueue<Exception?>();
        await using var watch = await WatchAsync(fs, file, events);

        File.Move(file, Path.Combine(temp.Path, "moved.txt"));
        Assert.True(await WaitForAsync(() => events.Count >= 1), "rename away produced no invalidation");
        events.Clear();

        File.Move(Path.Combine(temp.Path, "moved.txt"), file);
        Assert.True(await WaitForAsync(() => events.Count >= 1), "rename back produced no invalidation");
        events.Clear();

        File.WriteAllText(file, "two");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "write after rename-back produced no invalidation");
    }

    [Fact]
    public async Task Dispose_stops_the_underlying_watcher()
    {
        using var temp = new TempDir();
        var fs = new LocalFileSystem(temp.Path);
        var file = Path.Combine(temp.Path, "file.txt");
        File.WriteAllText(file, "seed");

        var events = new ConcurrentQueue<Exception?>();
        var watch = await WatchAsync(fs, file, events);
        File.WriteAllText(file, "one");
        Assert.True(await WaitForAsync(() => events.Count >= 1), "write before dispose produced no invalidation");
        events.Clear();

        await watch.DisposeAsync();
        File.WriteAllText(file, "two");
        await SettleAsync();
        Assert.Empty(events);
    }

    [Fact]
    public async Task Providers_without_target_watch_throw_NotSupportedException()
    {
        using var temp = new TempDir();
        IFileSystem fs = new DelegatingFileSystem(new LocalFileSystem(temp.Path));
        var target = await fs.ResolveAsync(temp.Path);
        await Assert.ThrowsAsync<NotSupportedException>(
            () => fs.WatchTargetAsync(target, static _ => { }).AsTask());
    }

    /// <summary>不实现 <c>WatchTargetAsync</c> 的 provider：命中接口缺省实现（sandbox 等远程执行世界同形）。</summary>
    private sealed class DelegatingFileSystem(IFileSystem inner) : IFileSystem
    {
        public ValueTask<FsTarget> ResolveAsync(string path, string? cwd = null, CancellationToken cancellation = default)
            => inner.ResolveAsync(path, cwd, cancellation);
        public ValueTask<FsInfo?> StatAsync(FsTarget target, CancellationToken cancellation = default)
            => inner.StatAsync(target, cancellation);
        public ValueTask<FsPathInfo?> LstatAsync(string path, string? cwd = null, CancellationToken cancellation = default)
            => inner.LstatAsync(path, cwd, cancellation);
        public bool Contains(FsTarget root, FsTarget target) => inner.Contains(root, target);
        public ValueTask<IReadOnlyList<FsDirEntry>> ListAsync(FsTarget target, CancellationToken cancellation = default)
            => inner.ListAsync(target, cancellation);
        public ValueTask<byte[]> ReadBytesAsync(FsTarget target, int maxBytes, CancellationToken cancellation = default)
            => inner.ReadBytesAsync(target, maxBytes, cancellation);
        public ValueTask<byte[]> ReadByteRangeAsync(FsTarget target, long offset, int length, CancellationToken cancellation = default)
            => inner.ReadByteRangeAsync(target, offset, length, cancellation);
        public ValueTask<string> ReadTextAsync(FsTarget target, int? maxBytes = null, CancellationToken cancellation = default)
            => inner.ReadTextAsync(target, maxBytes, cancellation);
        public ValueTask<FsWriteOutcome> WriteTextAsync(FsTarget target, string content, FsWriteIntent? intent = null, CancellationToken cancellation = default)
            => inner.WriteTextAsync(target, content, intent, cancellation);
        public ValueTask<FsEditOutcome> EditTextAsync(FsTarget target, FsEditRequest edit, string? expectedVersion = null, CancellationToken cancellation = default)
            => inner.EditTextAsync(target, edit, expectedVersion, cancellation);
        public ValueTask<IFileSystemWatch> WatchAsync(FsTarget target, FsWatchOptions? options = null, CancellationToken cancellation = default)
            => inner.WatchAsync(target, options, cancellation);
    }
}
