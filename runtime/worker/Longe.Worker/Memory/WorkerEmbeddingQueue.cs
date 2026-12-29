using System.Threading.Channels;
using Longe.Agent.Core.Memory;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Memory;

/// <summary>
/// Best-effort vector work. A job retains identifiers only. One consumer, no timer or retry loop.
/// A full queue drops new work: the next normal turn can discover it from authoritative storage.
/// </summary>
internal sealed class WorkerEmbeddingQueue : IAsyncDisposable
{
    private readonly record struct Job(MemoryPartition Owner, long AuthGeneration, string? Id);
    private readonly IWorkerStore store;
    private readonly WorkerActiveCallRegistry activeCalls;
    private readonly WorkerEmbeddingIndexService indexer;
    private readonly object sync = new();
    private readonly Channel<Job> queue;
    private readonly Dictionary<Job, DateTimeOffset?> pending = [];
    private readonly CancellationTokenSource stopping;
    private Task? consumer;
    private TaskCompletionSource? idle;
    private bool disposed;

    internal WorkerEmbeddingQueue(WorkerEmbeddingIndexService indexer, int capacity, CancellationToken applicationStopping,
        IWorkerStore store, WorkerActiveCallRegistry activeCalls)
    {
        this.indexer = indexer;
        this.store = store;
        this.activeCalls = activeCalls;
        Capacity = Math.Clamp(capacity, 1, 4096);
        queue = Channel.CreateBounded<Job>(new BoundedChannelOptions(Capacity)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        stopping = CancellationTokenSource.CreateLinkedTokenSource(applicationStopping);
    }

    internal int Capacity { get; }
    internal bool Enabled => indexer.Enabled;
    internal int PendingCount { get { lock (sync) return pending.Count; } }
    internal Task WhenIdle { get { lock (sync) return idle?.Task ?? Task.CompletedTask; } }
    internal bool ScheduleBackfill(MemoryPartition partition, long generation) =>
        Enqueue(new(partition, generation, null), null);
    internal bool Schedule(MemoryPartition partition, string id, long generation) =>
        Enqueue(new(partition, generation, id), null);
    internal bool Schedule(MemoryRecord record, long generation) =>
        Enqueue(new(record.ToPartition(MemoryHostKind.Server), generation, record.MemoryId), record.UpdatedAtUtc);

    private bool Enqueue(Job job, DateTimeOffset? version)
    {
        if (!Enabled)
            return false;
        lock (sync)
        {
            if (disposed || stopping.IsCancellationRequested)
                return false;
            if (pending.TryGetValue(job, out var existing))
            {
                if (version is not null && (existing is null || version > existing))
                    pending[job] = version;
                return true;
            }
            if (pending.Count >= Capacity || !queue.Writer.TryWrite(job))
                return false;
            pending.Add(job, version);
            idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (consumer is null)
            {
                // Do not retain the first HTTP request's context for the worker's lifetime.
                using (ExecutionContext.SuppressFlow())
                    consumer = Task.Run(ConsumeAsync);
            }
            return true;
        }
    }

    private async Task ConsumeAsync()
    {
        var ct = stopping.Token;
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                DateTimeOffset? version;
                lock (sync)
                    version = pending[job];
                try
                {
                    await ExecuteAsync(job, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    ct.ThrowIfCancellationRequested();
                    // Optional enhancement only. Do not retry immediately or log request bodies.
                    // A later normal turn can repair a storage or provider failure.
                }
                lock (sync)
                {
                    // A newer edit during the request gets one fresh lookup at the tail.
                    if (pending[job] != version && !ct.IsCancellationRequested && queue.Writer.TryWrite(job))
                        continue;
                    pending.Remove(job);
                    if (pending.Count == 0)
                        MarkIdle();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lock (sync)
            {
                pending.Clear();
                while (queue.Reader.TryRead(out _)) { }
                MarkIdle();
            }
        }
    }

    private async Task ExecuteAsync(Job job, CancellationToken ct)
    {
        // R-9. Register before rechecking: suspension either cancels this lease or is already
        // visible in storage. Restoring an account does not authorize jobs from its old generation.
        var owner = job.Owner;
        using var lease = activeCalls.Register(new ActiveCallMetadata(
            Guid.NewGuid().ToString("N"), owner.TenantId, owner.AccountId, "", "", "memory.embedding"), ct);
        var live = await store.GetAccountAsync(owner.TenantId, owner.AccountId, lease.Token).ConfigureAwait(false);
        if (live is null || !WorkerLifecyclePolicy.CanDispatch(
                new WorkerAccountRecord(live.Status, live.AuthGeneration, live.DataRetained),
                job.AuthGeneration, WorkerRuntimeOp.ModelCall))
            return;
        if (job.Id is null)
            await indexer.TryBackfillMissingVectorsAsync(owner, maxBatch: 16, lease.Token).ConfigureAwait(false);
        else
            await indexer.IndexCurrentAsync(owner, job.Id, lease.Token).ConfigureAwait(false);
    }

    private void MarkIdle()
    {
        idle?.TrySetResult();
        idle = null;
    }

    public async ValueTask DisposeAsync()
    {
        Task drain;
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            queue.Writer.TryComplete();
            drain = consumer ?? Task.CompletedTask;
        }
        await stopping.CancelAsync().ConfigureAwait(false);
        await drain.ConfigureAwait(false);
        stopping.Dispose();
    }
}
