namespace Longe.LocalStorage.Tests;

public sealed class ExclusiveLeaseWaitTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-lease-wait-");

    private string LockPath => Path.Combine(_root, "writer.lock");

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
    public async Task AcquireAsync_returns_lease_immediately_when_uncontended()
    {
        var attempts = 0;
        var contended = 0;
        await using var lease = await ExclusiveLeaseWait.AcquireAsync(
            LockPath, TimeSpan.FromSeconds(1), beforeAttempt: () => attempts++, onContended: () => contended++);

        Assert.Equal(1, attempts);
        Assert.Equal(0, contended);
        Assert.Throws<LocalPathLeaseException>(() => OwnerOnlyPath.OpenExclusiveLease(LockPath));
    }

    [Fact]
    public async Task AcquireAsync_rethrows_lease_exception_after_budget_and_reports_contention_once()
    {
        using var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);
        var attempts = 0;
        var contended = 0;

        await Assert.ThrowsAsync<LocalPathLeaseException>(async () =>
            await ExclusiveLeaseWait.AcquireAsync(
                LockPath, TimeSpan.FromMilliseconds(100), beforeAttempt: () => attempts++, onContended: () => contended++));

        Assert.True(attempts > 1);
        Assert.Equal(1, contended);
    }

    [Fact]
    public async Task AcquireAsync_waits_for_holder_to_release()
    {
        var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);
        var waiting = ExclusiveLeaseWait.AcquireAsync(LockPath, TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(ExclusiveLeaseWait.PollInterval * 3);
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        await using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AcquireAsync_honors_cancellation_while_waiting()
    {
        using var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ExclusiveLeaseWait.AcquireAsync(LockPath, TimeSpan.FromSeconds(10), cts.Token));
    }

    [Fact]
    public void Acquire_rethrows_lease_exception_after_budget()
    {
        using var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);

        Assert.Throws<LocalPathLeaseException>(() => ExclusiveLeaseWait.Acquire(LockPath, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task Acquire_waits_for_holder_to_release()
    {
        var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);
        var waiting = Task.Run(() => ExclusiveLeaseWait.Acquire(LockPath, TimeSpan.FromSeconds(10)));
        await Task.Delay(ExclusiveLeaseWait.PollInterval * 3);
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Acquire_honors_cancellation_while_waiting()
    {
        using var held = OwnerOnlyPath.OpenExclusiveLease(LockPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Assert.ThrowsAny<OperationCanceledException>(() => ExclusiveLeaseWait.Acquire(LockPath, TimeSpan.FromSeconds(10), cts.Token));
    }
}
