using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Longe.LocalStorage.Tests;

/// <summary>
/// POSIX 独占打开（flock）的锁寿命必须止于本进程释放该流。flock 锁属于 open file
/// description（OFD），dup(2) 与 fork(2) 得到的 descriptor 副本共享同一个 OFD；这里用本进程
/// dup 出的副本确定性地替代"并发线程 fork 出、尚未 exec 的子进程"继承的副本——两者对锁的
/// 影响完全相同，而后者只能靠概率竞态复现。
/// </summary>
public sealed class ExclusiveLockReleaseTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-exclusive-lock-");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Disposing_an_exclusive_open_releases_the_lock_a_surviving_descriptor_copy_shares()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "artifact");
        int copy;
        using (var first = OwnerOnlyPath.OpenFile(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            copy = Duplicate(first);
            first.WriteByte(1);
        }

        try
        {
            using var next = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(1, next.ReadByte());

            // 释放只发生在 dispose：持有期间的排他语义不变。
            Assert.Throws<LocalPathLeaseException>(() =>
            {
                using var contender = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
        }
        finally
        {
            CloseDescriptor(copy);
        }
    }

    [Fact]
    public async Task Async_disposing_a_lease_releases_it_for_a_successor_despite_a_surviving_descriptor_copy()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "session.lock");
        int copy;
        await using (var lease = OwnerOnlyPath.OpenExclusiveLease(path))
        {
            copy = Duplicate(lease);
        }

        try
        {
            await using var successor = OwnerOnlyPath.OpenExclusiveLease(path);
        }
        finally
        {
            CloseDescriptor(copy);
        }
    }

    [Fact]
    public void A_finalized_exclusive_open_releases_its_lock_and_still_closes_its_descriptor()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "leaked");
        var (copy, descriptor) = OpenExclusiveAndAbandon(path);
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            // 释放动作额外持有的 SafeHandle 引用不能把 descriptor 永久留在进程里：该编号要么已
            // 关闭，要么已被别处复用为另一个对象。须在下面重新打开同一文件之前核对。
            Assert.False(StillRefersTo(descriptor, path), $"descriptor {descriptor} still refers to {path}");
            using var successor = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            CloseDescriptor(copy);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int Copy, int Descriptor) OpenExclusiveAndAbandon(string path)
    {
        var abandoned = OwnerOnlyPath.OpenFile(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return (Duplicate(abandoned), abandoned.SafeFileHandle.DangerousGetHandle().ToInt32());
    }

    private static bool StillRefersTo(int descriptor, string path)
    {
        using var probe = new SafeFileHandle(descriptor, ownsHandle: false);
        try
        {
            return UnixPathSecurity.Inspect(probe).SameObject(UnixPathSecurity.Inspect(path));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static int Duplicate(FileStream stream)
    {
        var copy = Dup(stream.SafeFileHandle.DangerousGetHandle().ToInt32());
        Assert.True(copy >= 0, $"dup failed with errno {Marshal.GetLastPInvokeError()}");
        return copy;
    }

    private static void CloseDescriptor(int descriptor)
        => Assert.Equal(0, Close(descriptor));

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int Dup(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}
