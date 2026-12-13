using System.Runtime.Loader;

namespace Cordis.PluginLoading;

/// <summary>卸载请求与自然 GC 观察结果；请求成功不等于程序集已经回收。</summary>
public enum RetiredArtifactState
{
    /// <summary>已成功请求卸载，最近观察时 context 仍存活。</summary>
    ObservedAlive,

    /// <summary>弱引用已失效，context 已回收。</summary>
    Reclaimed,
}

/// <summary>
/// 可收集 ALC 的回收采样状态：显式区分「尚未完成 GC 采样或观察窗口未满」与
/// 「经过 GC 采样且超过观察窗口仍存活」，避免把当前轮未触发 GC 误判为永久泄漏。
/// </summary>
public enum AlcCollectibilityStatus
{
    /// <summary>尚未经过 GC 采样或观察宽限期未满，不能推断存在永久泄漏。</summary>
    SampleUnknown,

    /// <summary>弱引用已失效，可收集 ALC 已被 CLR 回收。</summary>
    Reclaimed,

    /// <summary>已完成 GC 采样且观察宽限期已过，弱引用仍指向存活 ALC。</summary>
    StillAlive,
}

/// <summary>
/// 可收集 ALC 的纯标量 detached 快照。不保存 <see cref="WeakReference"/>、
/// <see cref="AssemblyLoadContext"/>、<see cref="System.Reflection.Assembly"/>、
/// <see cref="Type"/>、<see cref="System.Reflection.MethodInfo"/>、<see cref="Delegate"/>
/// 或 <see cref="Exception"/>。
/// </summary>
/// <param name="Source">来源文件或编译产物名称。</param>
/// <param name="PackageId">动态包 stable id；非包产物为空。</param>
/// <param name="Generation">tracker 分配的 exact artifact generation。</param>
/// <param name="RetiredAt">Unload 成功返回的时刻。</param>
/// <param name="ObservedAt">本次标量快照观察的时刻。</param>
/// <param name="ObservationWindowMs">自 <paramref name="RetiredAt"/> 至 <paramref name="ObservedAt"/> 的观察窗口毫秒数。</param>
/// <param name="SampledGcCount">该退休记录已历经的显式 GC 采样次数。</param>
/// <param name="GracePeriodElapsed">观察窗口是否已达到或超过指定的宽限期。</param>
/// <param name="Status">回收判定状态。</param>
public sealed record AlcLifecycleSnapshot(
    string Source,
    string? PackageId,
    long Generation,
    DateTimeOffset RetiredAt,
    DateTimeOffset ObservedAt,
    long ObservationWindowMs,
    int SampledGcCount,
    bool GracePeriodElapsed,
    AlcCollectibilityStatus Status);

/// <summary>只包含 detached 元数据与弱 ALC 引用的诊断；保留快照不会钉住插件。</summary>
public sealed record RetiredArtifact
{
    /// <summary>来源文件或编译产物名称，不保存源程序集对象。</summary>
    public required string Source { get; init; }

    /// <summary>HMR 来源文件的兼容诊断名称。</summary>
    public string File => Source;

    /// <summary>动态包 stable id；非包产物为空。</summary>
    public string? PackageId { get; init; }

    /// <summary>tracker 内编译时分配的 exact artifact generation，重试卸载不分配新值。</summary>
    public required long Generation { get; init; }

    /// <summary>Unload 成功返回的时刻。</summary>
    public required DateTimeOffset RetiredAt { get; init; }

    /// <summary>记录产生时，存活的已退休产物已超过 tracker 容量，不能再等待宽限期。</summary>
    public bool RetentionLimitExceeded { get; init; }

    /// <summary>只供观察的弱引用，不应修改其 Target。</summary>
    public required WeakReference Context { get; init; }

    /// <summary>记录只在 Unload 成功返回后发布。</summary>
    public bool UnloadRequested => true;

    /// <summary>观察时仍存活；不推断一定存在泄漏，也不主动触发 GC。</summary>
    public bool IsRetained => Context.IsAlive;

    /// <summary>本次读取时的自然回收观察。</summary>
    public RetiredArtifactState State => IsRetained
        ? RetiredArtifactState.ObservedAlive
        : RetiredArtifactState.Reclaimed;
}

/// <summary>
/// 动态包与 HMR 共用的有界弱引用诊断。只保存字符串、数值与弱 ALC 引用，
/// 额外保留至多一条未递送的容量事实；不持有 exception、handle、delegate、Type 或 assembly；不触发生产 GC。
/// </summary>
public sealed class RetiredArtifactTracker
{
    private sealed record Entry(RetiredArtifact Artifact)
    {
        public bool Warned { get; set; }

        public int SampledGcCount { get; set; }
    }

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private long _generation;
    private RetiredArtifact? _pendingCapacityIncident;

    /// <summary>创建 tracker；所有 context 均滞留时也严格限制记录数。</summary>
    /// <param name="capacity">最多保留的记录数；优先淘汰已回收记录，否则淘汰最老记录。</param>
    /// <param name="timeProvider">记录退休时刻与观察宽限判定的时钟；缺省为系统时钟。</param>
    public RetiredArtifactTracker(int capacity = 64, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>返回只读 detached 快照；owner Dispose 后仍可观察回收。</summary>
    public IReadOnlyList<RetiredArtifact> Snapshot()
    {
        lock (_gate)
        {
            return Array.AsReadOnly(_entries.Select(entry => entry.Artifact).ToArray());
        }
    }

    /// <summary>
    /// 返回不含 <see cref="WeakReference"/> 的纯标量 detached 快照。在尚未执行显式 GC 采样
    /// 或观察宽限期未满时，仍存活的 ALC 报告为 <see cref="AlcCollectibilityStatus.SampleUnknown"/>。
    /// </summary>
    /// <param name="now">观察时刻；缺省为注入时钟的 <see cref="TimeProvider.GetUtcNow()"/>。</param>
    /// <param name="gracePeriod">可选观察宽限期；缺省或 <see cref="Timeout.InfiniteTimeSpan"/> 时宽限期视为未满。</param>
    /// <returns>纯标量快照列表。</returns>
    public IReadOnlyList<AlcLifecycleSnapshot> SnapshotScalars(
        DateTimeOffset? now = null,
        TimeSpan? gracePeriod = null)
    {
        var observedAt = now ?? _time.GetUtcNow();
        lock (_gate)
        {
            return BuildScalarSnapshotsLocked(observedAt, gracePeriod);
        }
    }

    /// <summary>
    /// 主动触发双轮 GC + 终结器等待以采样可收集 ALC 的回收状态，并返回纯标量快照。
    /// 仅当 GC 采样后弱引用仍存活且 <paramref name="gracePeriod"/> 观察窗口已满时，
    /// 才报告为 <see cref="AlcCollectibilityStatus.StillAlive"/>。
    /// </summary>
    /// <param name="gracePeriod">判定滞留所需的最小观察窗口。</param>
    /// <param name="now">观察时刻；缺省为 GC 采样完成后的注入时钟。</param>
    /// <returns>采样后的纯标量快照列表。</returns>
    public IReadOnlyList<AlcLifecycleSnapshot> SampleCollectibility(
        TimeSpan gracePeriod = default,
        DateTimeOffset? now = null)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var observedAt = now ?? _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                entry.SampledGcCount++;
            }

            return BuildScalarSnapshotsLocked(observedAt, gracePeriod);
        }
    }

    private IReadOnlyList<AlcLifecycleSnapshot> BuildScalarSnapshotsLocked(
        DateTimeOffset observedAt,
        TimeSpan? gracePeriod)
    {
        var snapshots = new AlcLifecycleSnapshot[_entries.Count];
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            var artifact = entry.Artifact;
            var window = observedAt - artifact.RetiredAt;
            var windowMs = Math.Max(0L, (long)window.TotalMilliseconds);
            var graceElapsed = gracePeriod is { } gp
                && gp != Timeout.InfiniteTimeSpan
                && window >= gp;
            var isAlive = artifact.Context.IsAlive;
            var status = !isAlive
                ? AlcCollectibilityStatus.Reclaimed
                : entry.SampledGcCount > 0 && graceElapsed
                    ? AlcCollectibilityStatus.StillAlive
                    : AlcCollectibilityStatus.SampleUnknown;

            snapshots[i] = new AlcLifecycleSnapshot(
                artifact.Source,
                artifact.PackageId,
                artifact.Generation,
                artifact.RetiredAt,
                observedAt,
                windowMs,
                entry.SampledGcCount,
                graceElapsed,
                status);
        }

        return Array.AsReadOnly(snapshots);
    }

    /// <summary>取出首次超过 grace 或存活容量上限的记录；每条记录最多告警一次，不保留告警回调。</summary>
    /// <param name="gracePeriod">自然回收宽限期；Infinite 禁用观察告警。</param>
    /// <returns>调用方可转换为自身 contained 告警的 detached 记录。</returns>
    public IReadOnlyList<RetiredArtifact> CheckRetainedContexts(TimeSpan gracePeriod)
    {
        if (gracePeriod == Timeout.InfiniteTimeSpan)
        {
            return [];
        }

        lock (_gate)
        {
            var warnings = new List<RetiredArtifact>();
            // 容量溢出在 RecordUnload 时已经发生。即使承载记录随后回收或淘汰，
            // 仍保留一条 detached 待递送事实，不能从后续 GC 推导该事故未发生。
            if (_pendingCapacityIncident is { } capacityIncident)
            {
                warnings.Add(capacityIncident);
                _pendingCapacityIncident = null;
                foreach (var entry in _entries.Where(entry => entry.Artifact.Generation == capacityIncident.Generation))
                    entry.Warned = true;
            }
            var threshold = _time.GetUtcNow() - gracePeriod;
            var overdue = _entries.Where(entry => !entry.Warned
                && entry.Artifact.IsRetained && entry.Artifact.RetiredAt < threshold).ToArray();
            foreach (var entry in overdue)
            {
                entry.Warned = true;
            }

            warnings.AddRange(overdue.Select(entry => entry.Artifact));
            return warnings.AsReadOnly();
        }
    }

    internal long NextGeneration() => Interlocked.Increment(ref _generation);

    internal void RecordUnload(AssemblyLoadContext context, string source, string? packageId, long generation)
    {
        lock (_gate)
        {
            var retentionLimitExceeded = false;
            if (_entries.Count == _capacity)
            {
                var reclaimed = _entries.FindIndex(entry => !entry.Artifact.IsRetained);
                retentionLimitExceeded = reclaimed < 0;
                _entries.RemoveAt(reclaimed < 0 ? 0 : reclaimed);
            }

            var artifact = new RetiredArtifact
            {
                Source = source,
                PackageId = packageId,
                Generation = generation,
                RetiredAt = _time.GetUtcNow(),
                RetentionLimitExceeded = retentionLimitExceeded,
                Context = new WeakReference(context),
            };
            _entries.Add(new Entry(artifact));
            if (retentionLimitExceeded) _pendingCapacityIncident ??= artifact;
        }
    }
}
