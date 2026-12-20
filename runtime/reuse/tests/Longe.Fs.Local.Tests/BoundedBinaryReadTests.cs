using Longe.Fs;

namespace Longe.Fs.Local.Tests;

public sealed class BoundedBinaryReadTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-read-bytes-");

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task Binary_without_extension_and_empty_files_round_trip_at_cap(int length)
    {
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("image");
        byte[] bytes = [0xff, 0, 0xfe, 0x80];
        await File.WriteAllBytesAsync(target.TargetKey, bytes[..length]);
        Assert.Equal(bytes[..length], await fs.ReadBytesAsync(target, Math.Max(1, length)));
    }

    [Fact]
    public async Task Only_successful_read_publishes_observation()
    {
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("image");
        await File.WriteAllBytesAsync(target.TargetKey, [0xff, 0, 0xfe, 0x80]);
        var observations = new List<FsIdentityObservation>();
        using var subscription = fs.Observe(observations.Add);
        var error = await Assert.ThrowsAsync<FsException>(() => fs.ReadBytesAsync(target, 3).AsTask());
        Assert.Equal(FsErrorCodes.TooLarge, error.Code);
        Assert.Empty(observations);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fs.ReadBytesAsync(target, 4, cancellation.Token).AsTask());
        Assert.Empty(observations);
        await fs.ReadBytesAsync(target, 4);
        var observed = Assert.Single(observations);
        Assert.Equal(FsIdentityObservationKind.Read, observed.Kind);
        Assert.Equal(target.TargetKey, observed.TargetKey);
    }

    [Fact]
    public async Task Missing_directory_and_invalid_cap_preserve_domain_errors()
    {
        var fs = new LocalFileSystem(_root);
        var missing = await fs.ResolveAsync("missing");
        var error = await Assert.ThrowsAsync<FsException>(() => fs.ReadBytesAsync(missing, 1).AsTask());
        Assert.Equal(FsErrorCodes.NotFound, error.Code);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.ReadBytesAsync(missing, 0).AsTask());
        var directory = await fs.ResolveAsync(".");
        error = await Assert.ThrowsAsync<FsException>(() => fs.ReadBytesAsync(directory, 1).AsTask());
        Assert.Equal(FsErrorCodes.NotRegularFile, error.Code);
    }

    [Fact]
    public async Task Invalid_utf8_is_binary_and_does_not_publish_text_observation()
    {
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("image");
        await File.WriteAllBytesAsync(target.TargetKey, [0xff, 0xfe]);
        var observations = new List<FsIdentityObservation>();
        using var subscription = fs.Observe(observations.Add);
        var error = await Assert.ThrowsAsync<FsException>(() => fs.ReadTextAsync(target, 2).AsTask());
        Assert.Equal(FsErrorCodes.NotText, error.Code);
        Assert.Empty(observations);
        Assert.Equal(new byte[] { 0xff, 0xfe }, await fs.ReadBytesAsync(target, 2));
    }

    [Fact]
    public async Task Unix_fifo_is_not_a_regular_file_and_never_waits_for_a_writer()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "fifo");
        Assert.Equal(0, MakeFifo(path, 0x180));
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("fifo");
        var failure = await Task.Run(async () => await Record.ExceptionAsync(
            () => fs.ReadBytesAsync(target, 4).AsTask())).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FsErrorCodes.NotRegularFile, Assert.IsType<FsException>(failure).Code);
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_target_lock_does_not_wait_for_current_reader()
    {
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("image");
        await File.WriteAllBytesAsync(target.TargetKey, [1]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var subscription = fs.Observe(_ =>
        {
            entered.TrySetResult();
            // 同步 observer 用握手占住第一个 reader 的 target lock；不等待异步 Task。
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("reader was not released");
        });
        var first = Task.Run(async () => await fs.ReadBytesAsync(target, 1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancellation = new CancellationTokenSource();
            var second = fs.ReadBytesAsync(target, 1, cancellation.Token).AsTask();
            Assert.False(second.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(first.IsCompleted);
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Unix_permission_denial_does_not_tighten_or_change_file_mode()
    {
        if (OperatingSystem.IsWindows() || GetEffectiveUserId() == 0) return;
        var fs = new LocalFileSystem(_root);
        var target = await fs.ResolveAsync("denied");
        await File.WriteAllBytesAsync(target.TargetKey, [1]);
        File.SetUnixFileMode(target.TargetKey, 0);
        try
        {
            var failure = await Assert.ThrowsAsync<FsException>(() => fs.ReadBytesAsync(target, 1).AsTask());
            Assert.Equal(FsErrorCodes.PermissionDenied, failure.Code);
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(target.TargetKey));
        }
        finally
        {
            File.SetUnixFileMode(target.TargetKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task Authority_read_is_bounded_and_does_not_change_regular_read_policy()
    {
        var fs = new LocalFileSystem(_root);
        var path = Path.Combine(_root, "bounded");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await fs.ReadBytesWithinAsync("bounded", _root, 4));
        var oversized = await Assert.ThrowsAsync<FsException>(() => fs.ReadBytesWithinAsync("bounded", _root, 3).AsTask());
        Assert.Equal(FsErrorCodes.TooLarge, oversized.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authority_read_rejects_ancestor_links_including_replacement_before_exact_open(bool replaceAfterResolution)
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = OwnerOnlyTempDirectory.Create("longe-bounded-outside-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(outside, "bytes"), [9]);
            var ancestor = Path.Combine(_root, "ancestor");
            if (replaceAfterResolution)
            {
                Directory.CreateDirectory(ancestor);
                await File.WriteAllBytesAsync(Path.Combine(ancestor, "bytes"), [1]);
            }
            else
            {
                Directory.CreateSymbolicLink(ancestor, outside);
            }
            var fs = new LocalFileSystem(_root);
            using var race = fs.Observe(observation =>
            {
                if (!replaceAfterResolution || observation.Kind != FsIdentityObservationKind.BoundedRead) return;
                Directory.Move(ancestor, ancestor + ".displaced");
                Directory.CreateSymbolicLink(ancestor, outside);
            });
            var error = await Assert.ThrowsAsync<FsException>(
                () => fs.ReadBytesWithinAsync("ancestor/bytes", _root, 4).AsTask());
            Assert.Equal(FsErrorCodes.Denied, error.Code);
            Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(Path.Combine(outside, "bytes")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Authority_read_maps_missing_file_and_intermediate_directory_to_not_found()
    {
        var fs = new LocalFileSystem(_root);
        // 缺失末段与缺失中间目录都是普通「不存在」，不是 authority 策略拒绝。
        var missing = await Assert.ThrowsAsync<FsException>(
            () => fs.ReadBytesWithinAsync("missing.txt", _root, 16).AsTask());
        Assert.Equal(FsErrorCodes.NotFound, missing.Code);
        var missingDirectory = await Assert.ThrowsAsync<FsException>(
            () => fs.ReadBytesWithinAsync("no/such/dir/file.txt", _root, 16).AsTask());
        Assert.Equal(FsErrorCodes.NotFound, missingDirectory.Code);
    }

    [Fact]
    public async Task Authority_read_maps_directory_target_and_final_link_to_not_regular_file()
    {
        var fs = new LocalFileSystem(_root);
        Directory.CreateDirectory(Path.Combine(_root, "subdir"));
        var directory = await Assert.ThrowsAsync<FsException>(
            () => fs.ReadBytesWithinAsync("subdir", _root, 16).AsTask());
        Assert.Equal(FsErrorCodes.NotRegularFile, directory.Code);

        if (OperatingSystem.IsWindows()) return;
        // 末段 link 是「目标不是 regular file」；祖先 link 才是 authority 拒绝。
        await File.WriteAllBytesAsync(Path.Combine(_root, "real.bin"), [7]);
        File.CreateSymbolicLink(Path.Combine(_root, "link.bin"), Path.Combine(_root, "real.bin"));
        var link = await Assert.ThrowsAsync<FsException>(
            () => fs.ReadBytesWithinAsync("link.bin", _root, 16).AsTask());
        Assert.Equal(FsErrorCodes.NotRegularFile, link.Code);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path,
        uint mode);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
