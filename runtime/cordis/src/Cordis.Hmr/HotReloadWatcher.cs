using System.Collections.Concurrent;
using System.Security.Cryptography;
using Cordis.PluginLoading;
using Cordis.Scripting;

namespace Cordis.Hmr;

/// <summary>One file that failed to mount during a degraded <see cref="HotReloadWatcher.StartAsync"/>.</summary>
public sealed record HotReloadStartFailure(string File, Exception Error);

/// <summary>
/// Structured result of <see cref="HotReloadWatcher.StartAsync"/>: the files
/// that mounted plus the files that failed (degraded start). A failed initial
/// file never throws out of start; it is listed here and reported through the
/// normal failure seams.
/// </summary>
public sealed record HotReloadStartResult(
    IReadOnlyList<string> MountedFiles,
    IReadOnlyList<HotReloadStartFailure> FailedFiles)
{
    /// <summary>True when every initial source mounted.</summary>
    public bool FullyMounted => FailedFiles.Count == 0;
}

/// <summary>
/// Watches a directory of C# plugin sources and keeps the mounted plugin in
/// sync: initial mount on <see cref="StartAsync"/>, then on every file change
/// (debounced) the previous plugin handle is disposed, its collectible
/// assembly context unloaded, and a freshly compiled version mounted.
/// <para>
/// Compile failures leave the previous plugin running. Apply failures restore
/// the previous version from its still-loaded assembly. Observer failures
/// (<see cref="OnError"/>) are contained per handler: one throwing observer
/// never hides the original failure from later observers or
/// <c>internal/error</c>. Watcher errors and buffer overflows trigger a
/// generation-fenced reconciliation loop that only reports convergence after
/// a stable scan. A cleanup-integrity failure fences the watcher: later
/// automatic reloads are rejected instead of stacking new generations on a
/// tree whose reclamation cannot be proven.
/// </para>
/// </summary>
public sealed partial class HotReloadWatcher : IAsyncDisposable
{
    private sealed record Mounted(PluginHandle Handle, CompiledScript Script);

    private sealed record PendingCleanup(
        string File,
        PluginHandle? Handle,
        CompiledScript? Script,
        Exception Failure);

    private sealed record CleanupAttempt(Exception Failure, PendingCleanup? Pending);

    private sealed record CleanupRetryAttempt(
        Exception? Failure,
        PendingCleanup? Pending);

    private sealed record SourceFingerprint(
        long Length,
        long LastWriteUtcTicks,
        byte[] ContentHash,
        string Source);

    /// <summary>
    /// 一轮 reconciliation 的快照已证明稳定、但逐文件 reload 仍失败时，允许的
    /// 连续重试次数。稳定意味着磁盘内容与本轮编译的内容完全一致，重跑同一份
    /// 内容不会产生新结果；预算用尽后停止重扫，逐文件失败留在 degraded，由真实
    /// 文件事件驱动下一次尝试。扫描期间发生漂移不消耗预算。
    /// </summary>
    private const int StableFailureRetries = 3;

    private readonly Context _context;
    private readonly ScriptCompiler _compiler;
    private readonly FileSystemWatcher _watcher;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _alcGrace;
    private readonly TimeSpan _maxQuiet;
    private readonly object _gate = new();
    private readonly Dictionary<string, Mounted> _mounted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private long _dirtySinceMs;
    private readonly RetiredArtifactTracker _retired = new();
    private readonly Timer _flush;
    private readonly Timer? _alcCheck;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _opGate = new();
    private readonly List<PendingCleanup> _pendingCleanup = [];
    private int _inFlight;
    private TaskCompletionSource _inFlightDrained = CompletedSignal();
    private bool _acceptBackgroundOperations = true;
    private long _dirtyGeneration;
    private int _reconciliationRequested;
    private Exception? _faulted;
    private PluginHandle? _pendingActivation;
    private readonly string _identity = Guid.NewGuid().ToString("N");
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, LifecycleCorrelation> _fencedOutcomes = new();
    private readonly AsyncLocal<LifecycleCorrelation?> _reporting = new();
    private LifecycleCorrelation? _reloadCorrelation
    {
        get => _reporting.Value;
        set => _reporting.Value = value;
    }
    private int _disposed;
    private Task? _disposal;

    internal Func<ValueTask>? BeforeBackgroundOperationStartForTesting { get; set; }
    internal Func<string, ValueTask>? AfterReconciliationSnapshotForTesting { get; set; }
    internal Func<string, ValueTask>? BeforeReconciliationReloadForTesting { get; set; }
    internal Func<string, ValueTask>? AfterReconciliationReloadForTesting { get; set; }
    internal Func<CompiledScript, ValueTask>? DisposeScriptForTesting { get; set; }
    internal Func<string, ValueTask>? BeforeStartFileReadForTesting { get; set; }

    /// <param name="context">Context plugins are mounted on.</param>
    /// <param name="directory">Directory of <c>*.cs</c> plugin sources.</param>
    /// <param name="compiler">Compiler to use; defaults to a fresh <see cref="ScriptCompiler"/>.</param>
    /// <param name="debounce">Quiet period after the last file event before reloading.</param>
    /// <param name="alcGracePeriod">
    /// How long a retired collectible context may survive natural collection
    /// before an unload warning is emitted. The watcher never forces a full
    /// GC; reclamation is observed, not assumed.
    /// </param>
    /// <param name="maxQuiet">
    /// Upper bound on how long the global flush may be postponed by continuously
    /// arriving file events; defaults to eight times <paramref name="debounce"/>.
    /// </param>
    public HotReloadWatcher(
        Context context,
        string directory,
        ScriptCompiler? compiler = null,
        TimeSpan? debounce = null,
        TimeSpan? alcGracePeriod = null,
        TimeSpan? maxQuiet = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(directory);

        _context = context;
        _compiler = compiler ?? new ScriptCompiler();
        _debounce = debounce ?? TimeSpan.FromMilliseconds(200);
        _alcGrace = alcGracePeriod ?? TimeSpan.FromMinutes(1);
        _maxQuiet = maxQuiet ?? TimeSpan.FromTicks(_debounce.Ticks * 8);
        _watcher = new FileSystemWatcher(Path.GetFullPath(directory))
        {
            Filter = "*.cs",
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Deleted += OnDeleted;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnWatcherError;
        _flush = new Timer(_ => TrackOperation(() => FlushAsync()));
        if (_alcGrace != Timeout.InfiniteTimeSpan)
        {
            var checkInterval = TimeSpan.FromMilliseconds(Math.Max(500, _alcGrace.TotalMilliseconds / 4));
            _alcCheck = new Timer(_ => CheckRetainedContexts(), null, checkInterval, checkInterval);
        }
    }

    /// <summary>Whether the watcher is currently running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// Whether a cleanup-integrity failure fenced this watcher. While
    /// faulted, automatic reloads are rejected; the host must dispose and
    /// rebuild the watcher.
    /// </summary>
    public bool IsFaulted
    {
        get
        {
            lock (_gate)
            {
                return _faulted is not null;
            }
        }
    }

    /// <summary>The failure that fenced the watcher, if any.</summary>
    public Exception? Fault
    {
        get
        {
            lock (_gate)
            {
                return _faulted;
            }
        }
    }

    /// <summary>Files currently mounted (full paths).</summary>
    public IReadOnlyCollection<string> MountedFiles
    {
        get
        {
            lock (_gate)
            {
                return _mounted.Keys.ToArray();
            }
        }
    }

    /// <summary>
    /// Retired collectible contexts with their reclamation state — the
    /// observable answer to "did Unload actually reclaim the assembly?".
    /// </summary>
    public IReadOnlyList<RetiredArtifact> RetiredAssemblies => _retired.Snapshot();

    /// <summary>
    /// A detached point-in-time projection of the watcher's bookkeeping for
    /// console/diagnostic surfaces: mounted files with their generations, the
    /// dirty/pending-cleanup backlog, and the fault state. <see cref="HotReloadSnapshot.Converged"/>
    /// is only true when no queued, in-flight, or requested work remains.
    /// </summary>
    public HotReloadSnapshot Snapshot()
    {
        int inFlight;
        lock (_opGate)
        {
            inFlight = _inFlight;
        }

        lock (_gate)
        {
            var files = _mounted
                .Select(pair => new HotReloadMountedFile(
                    pair.Key, pair.Value.Script.Generation, pair.Value.Handle.IsActive))
                .OrderBy(file => file.File, StringComparer.Ordinal)
                .ToArray();
            var converged = _dirty.Count == 0
                && _pendingCleanup.Count == 0
                && inFlight == 0
                && Volatile.Read(ref _reconciliationRequested) == 0;
            return new HotReloadSnapshot(
                IsRunning,
                _faulted is not null,
                _faulted?.Message,
                converged,
                _dirty.Count,
                _pendingCleanup.Count,
                _alcGrace,
                files);
        }
    }

    /// <summary>
    /// Mounts every existing source file, then starts watching for changes.
    /// Directory infrastructure failures are fatal; single-file compile or
    /// apply failures produce a degraded start whose per-file failures are
    /// returned in the structured result (and reported through the normal
    /// failure seams).
    /// </summary>
    public async ValueTask<HotReloadStartResult> StartAsync()
    {
        await _operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ThrowIfFaulted();
            if (IsRunning)
            {
                return new HotReloadStartResult([.. MountedFiles], []);
            }

            IsRunning = true;
            try
            {
                _watcher.EnableRaisingEvents = true;
                var mounted = new List<string>();
                var failed = new List<HotReloadStartFailure>();
                foreach (var file in Directory.GetFiles(_watcher.Path!, "*.cs").OrderBy(p => p, StringComparer.Ordinal))
                {
                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }

                    var beforeRead = BeforeStartFileReadForTesting;
                    if (beforeRead is not null)
                    {
                        await beforeRead(file);
                    }

                    var failure = await ReloadCoreAsync(file);
                    // ReloadCoreAsync 对「枚举后、读取前消失」的文件走 unmount 并返回
                    // null——与「成功换代」的 null 合流。是否仍挂载才是记账依据，
                    // 否则 MountedFiles/FullyMounted 会虚报。
                    var fullFile = Path.GetFullPath(file);
                    if (failure is null && _mounted.ContainsKey(fullFile))
                    {
                        mounted.Add(fullFile);
                    }
                    else
                    {
                        failed.Add(new HotReloadStartFailure(fullFile,
                            failure ?? new FileNotFoundException(
                                "file vanished before its first mount", fullFile)));
                    }

                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }
                }

                return new HotReloadStartResult(mounted, failed);
            }
            catch
            {
                IsRunning = false;
                _watcher.EnableRaisingEvents = false;
                throw;
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>
    /// Recompiles <paramref name="file"/> and swaps its mounted plugin. Also
    /// the path taken by the debounced watcher — exposed for tests and manual
    /// triggers. A compile failure keeps the current plugin mounted.
    /// </summary>
    public async ValueTask ReloadAsync(string file)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ThrowIfFaulted();
            await ReloadCoreAsync(file);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async ValueTask<Exception?> ReloadCoreAsync(string file)
    {
        var fullPath = Path.GetFullPath(file);
        string source;
        try
        {
            source = ReadWithRetry(fullPath);
        }
        catch (Exception ex)
        {
            if (!File.Exists(fullPath))
            {
                await UnmountCoreAsync(fullPath);
                return null;
            }

            PublishFact(fullPath, HotReloadOutcome.ReadFailed, MountedGeneration(fullPath), ex);
            Report(fullPath, ex);
            return ex;
        }

        return await ReloadCoreAsync(fullPath, source);
    }

    private async ValueTask<Exception?> ReloadCoreAsync(string fullPath, string source)
    {
        _reloadCorrelation = new LifecycleCorrelation(Guid.NewGuid().ToString("N"),
            LifecycleIdentityKind.Artifact, $"{_identity}:{fullPath}", 0, LifecycleOperationKind.Activation)
        { ArtifactId = fullPath };
        try { return await ReloadCandidateAsync(fullPath, source); }
        finally
        {
            lock (_gate) _pendingActivation = null;
            _reloadCorrelation = null;
        }
    }

    private async ValueTask<Exception?> ReloadCandidateAsync(string fullPath, string source)
    {
        Mounted? previous;
        lock (_gate)
        {
            previous = _mounted.GetValueOrDefault(fullPath);
        }

        CompiledScript script;
        try
        {
            script = _compiler.Compile(source, retiredArtifacts: _retired, sourceLabel: fullPath);
            _reloadCorrelation = _reloadCorrelation! with { ArtifactGeneration = script.Generation };
        }
        catch (Exception ex)
        {
            if (previous?.Handle.IsActive == true && !IsFaulted)
                _reloadCorrelation = _reloadCorrelation!.WithOperation(LifecycleOperationKind.HotReload)
                    with
                { ArtifactGeneration = previous.Script.Generation };
            PublishFact(fullPath, HotReloadOutcome.CompileFailed, previous?.Script.Generation, ex);
            Report(fullPath, ex);
            return ex;
        }

        if (previous is not null)
        {
            try
            {
                await previous.Handle.DisposeAsync();
            }
            catch (Exception handleFailure)
            {
                var candidateCleanup = await CleanupOwnedAsync(fullPath, null, script, handleFailure);
                var failure = candidateCleanup.Failure;
                if (candidateCleanup.Pending is { } pending)
                {
                    failure = Fence(fullPath, failure, pending);
                }

                if (IsCleanupIntegrityFailure(handleFailure))
                {
                    failure = Fence(
                        fullPath,
                        failure,
                        new PendingCleanup(fullPath, previous.Handle, null, handleFailure));
                    PublishFact(fullPath, HotReloadOutcome.ApplyFailed, previous.Script.Generation, failure);
                    Report(fullPath, failure);
                    return failure;
                }

                return await RestorePreviousAsync(fullPath, previous, failure);
            }
        }

        PluginHandle? handle = null;
        try
        {
            handle = MountCandidate(script);
            await handle.Completion;
            lock (_gate)
            {
                ThrowIfFaulted();
                _mounted[fullPath] = new Mounted(handle, script);
                _pendingActivation = null;
            }
        }
        catch (Exception applyFailure)
        {
            if (handle is not null
                && applyFailure is PluginApplyException { CleanupFailed: true })
            {
                Exception fencedOwnerFailure = applyFailure;
                if (previous is not null)
                {
                    lock (_gate)
                    {
                        if (_mounted.TryGetValue(fullPath, out var current)
                            && ReferenceEquals(current, previous))
                        {
                            _mounted.Remove(fullPath);
                        }
                    }

                    try
                    {
                        await DisposeScriptAsync(previous.Script);
                    }
                    catch (Exception scriptFailure)
                    {
                        fencedOwnerFailure = new AggregateException(
                            "The candidate plugin failed and the previous script could not be unloaded.",
                            applyFailure,
                            scriptFailure);
                        RetainPendingCleanup(
                            new PendingCleanup(
                                fullPath,
                                null,
                                previous.Script,
                                fencedOwnerFailure));
                    }
                }

                var fencedFailure = Fence(
                    fullPath,
                    fencedOwnerFailure,
                    new PendingCleanup(fullPath, handle, script, fencedOwnerFailure));
                PublishFact(fullPath, HotReloadOutcome.ApplyFailed, null, fencedFailure);
                Report(fullPath, fencedFailure);
                return fencedFailure;
            }

            var candidateCleanup = await CleanupOwnedAsync(fullPath, handle, script, applyFailure);
            var failure = candidateCleanup.Failure;
            if (candidateCleanup.Pending is { } pending)
            {
                failure = Fence(fullPath, failure, pending);
            }

            if (previous is not null)
            {
                failure = await RestorePreviousAsync(fullPath, previous, failure);
            }
            else
            {
                PublishFact(fullPath, HotReloadOutcome.ApplyFailed, null, failure);
                Report(fullPath, failure);
            }

            return failure;
        }

        if (previous is not null)
        {
            try
            {
                await DisposeScriptAsync(previous.Script);
            }
            catch (Exception ex)
            {
                var failure = new AggregateException(
                    "The previous plugin was replaced but its script failed to unload.", ex);
                Fence(fullPath, failure, new PendingCleanup(fullPath, null, previous.Script, failure));
            }
        }

        PublishFact(fullPath, HotReloadOutcome.Mounted, script.Generation, null);
        CheckRetainedContexts();
        return null;
    }

    private PluginHandle MountCandidate(CompiledScript script)
    {
        lock (_gate)
        {
            ThrowIfFaulted();
            return _pendingActivation = _context.Plugin(script.CreatePlugin());
        }
    }

    private void ThrowIfFaulted()
    {
        Exception? fault;
        lock (_gate)
        {
            fault = _faulted;
        }

        if (fault is not null)
        {
            throw new InvalidOperationException(
                "The hot-reload watcher is faulted. Dispose it and rebuild a new watcher before loading plugins again.",
                fault);
        }
    }

    private Exception Fence(string file, Exception failure, PendingCleanup? pending = null)
    {
        Exception fault;
        lock (_gate)
        {
            if (pending is not null)
            {
                RetainPendingCleanupLocked(pending);
            }

            _faulted = _faulted is null
                ? failure
                : ReferenceEquals(_faulted, failure)
                    ? failure
                    : new AggregateException(
                        "Multiple hot-reload cleanup integrity failures fenced the watcher.",
                        _faulted,
                        failure);
            fault = _faulted;
        }

        _reloadCorrelation = (_reloadCorrelation ?? new LifecycleCorrelation(
            Guid.NewGuid().ToString("N"), LifecycleIdentityKind.Artifact,
            $"{_identity}:{file}", pending?.Script?.Generation ?? 0)
        { ArtifactId = file, ArtifactGeneration = pending?.Script?.Generation })
            .WithOperation(LifecycleOperationKind.Cleanup);
        if (pending?.Script is { } artifact)
            _reloadCorrelation = _reloadCorrelation with { ArtifactGeneration = artifact.Generation };
        _fencedOutcomes.AddOrUpdate(failure, _reloadCorrelation);
        _fencedOutcomes.AddOrUpdate(fault, _reloadCorrelation);
        Report(file, fault);
        return fault;
    }

    private void RetainPendingCleanup(PendingCleanup pending)
    {
        lock (_gate)
        {
            RetainPendingCleanupLocked(pending);
        }
    }

    private void RetainPendingCleanupLocked(PendingCleanup pending)
    {
        if (!_pendingCleanup.Any(existing =>
                ReferenceEquals(existing.Handle, pending.Handle)
                && ReferenceEquals(existing.Script, pending.Script)))
        {
            _pendingCleanup.Add(pending);
        }
    }

    /// <summary>
    /// Natural-GC observation of retired contexts: entries past the grace
    /// period that are still retained emit one warning fact with their
    /// source and generation. Unload() only requests reclamation — this is
    /// the honest "actually reclaimed?" answer.
    /// </summary>
    internal void CheckRetainedContexts()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        foreach (var entry in _retired.CheckRetainedContexts(_alcGrace))
        {
            var failure = new InvalidOperationException(entry.RetentionLimitExceeded
                ? $"The live retired-assembly capacity was exceeded while retiring '{entry.File}' (generation {entry.Generation}); rebuild the watcher."
                : $"The retired assembly for '{entry.File}' (generation {entry.Generation}) " +
                    "is still retained past the grace period; a live reference (delegate, timer, " +
                    "or static cache) is preventing collection.");
            lock (_gate)
            {
                _faulted ??= failure;
                // 同 admission/publication 的锁内终止尚未提交的 exact handle。
                // 所属 reload 仍负责 await cleanup 与 script ownership。
                _pendingActivation?.RequestDispose();
            }
            _context.Events.EmitContained(LifecycleEvents.Error, failure,
                $"hmr-alc:{entry.File}@{entry.Generation}",
                new LifecycleCorrelation($"{_identity}:retained:{entry.Generation}",
                    LifecycleIdentityKind.Artifact, $"{_identity}:{entry.File}", entry.Generation,
                    LifecycleOperationKind.ArtifactRetention)
                { ArtifactId = entry.File, ArtifactGeneration = entry.Generation });
        }
    }

    private async ValueTask<Exception> RestorePreviousAsync(
        string fullPath,
        Mounted previous,
        Exception failure)
    {
        PluginHandle? restored = null;
        try
        {
            restored = MountCandidate(previous.Script);
            await restored.Completion;
            await restored.AwaitSettledAsync();
            if (restored.IsActive && !IsFaulted)
                _reloadCorrelation = _reloadCorrelation!.WithOperation(LifecycleOperationKind.HotReload);
            lock (_gate)
            {
                ThrowIfFaulted();
                _mounted[fullPath] = new Mounted(restored, previous.Script);
                _pendingActivation = null;
            }

            PublishFact(fullPath, HotReloadOutcome.RestoredLastGood, previous.Script.Generation, failure);
        }
        catch (Exception restoreFailure)
        {
            var restoreCleanupFailed = restored is not null
                && restoreFailure is PluginApplyException { CleanupFailed: true };
            Exception restore;
            if (restoreCleanupFailed)
            {
                restore = Fence(
                    fullPath,
                    restoreFailure,
                    new PendingCleanup(fullPath, restored, previous.Script, restoreFailure));
            }
            else
            {
                var restoreCleanup = await CleanupOwnedAsync(
                    fullPath,
                    restored,
                    previous.Script,
                    restoreFailure);
                restore = restoreCleanup.Failure;
                if (restoreCleanup.Pending is { } pending)
                {
                    restore = Fence(fullPath, restore, pending);
                }
            }

            lock (_gate)
            {
                _mounted.Remove(fullPath);
            }

            failure = new AggregateException(
                "Plugin apply failed and the previous version could not be restored.",
                failure,
                restore);
            failure = Fence(fullPath, failure);
            PublishFact(fullPath, HotReloadOutcome.ApplyFailed, null, failure);
        }

        Report(fullPath, failure);
        return failure;
    }

    private async ValueTask<CleanupAttempt> CleanupOwnedAsync(
        string file,
        PluginHandle? handle,
        CompiledScript? script,
        Exception failure)
    {
        List<Exception>? cleanupFailures = null;
        PluginHandle? pendingHandle = null;
        CompiledScript? pendingScript = null;
        if (handle is not null)
        {
            try
            {
                await handle.DisposeAsync();
            }
            catch (Exception cleanup)
            {
                (cleanupFailures ??= []).Add(cleanup);
                pendingHandle = handle;
            }
        }

        if (pendingHandle is not null)
        {
            pendingScript = script;
        }
        else if (script is not null)
        {
            try
            {
                await DisposeScriptAsync(script);
            }
            catch (Exception cleanup)
            {
                (cleanupFailures ??= []).Add(cleanup);
                pendingScript = script;
            }
        }

        if (cleanupFailures is null)
        {
            return new CleanupAttempt(failure, null);
        }

        var aggregate = new AggregateException(
            "A hot-reload rollback failed to release every exact owner.",
            [failure, .. cleanupFailures]);
        return new CleanupAttempt(
            aggregate,
            new PendingCleanup(file, pendingHandle, pendingScript, aggregate));
    }

    private async ValueTask<CleanupRetryAttempt> RetryPendingCleanupAsync(
        PendingCleanup pending)
    {
        List<Exception>? failures = null;
        var handleReleased = pending.Handle is null;
        if (pending.Handle is not null)
        {
            Exception? terminalFailure = null;
            try
            {
                await pending.Handle.DisposeAsync();
            }
            catch (Exception cleanup)
            {
                terminalFailure = cleanup;
            }

            try
            {
                await pending.Handle.RetryCleanupAsync();
                handleReleased = true;
            }
            catch (Exception cleanup)
            {
                (failures ??= []).Add(cleanup);
            }

            if (terminalFailure is not null)
            {
                failures = CollectUnexpectedTerminalFailures(
                    terminalFailure,
                    pending.Failure,
                    failures);
                if (failures is { Count: > 0 })
                {
                    handleReleased = false;
                }
            }
        }

        var scriptReleased = false;
        if (handleReleased && pending.Script is not null)
        {
            try
            {
                await DisposeScriptAsync(pending.Script);
                scriptReleased = true;
            }
            catch (Exception cleanup)
            {
                (failures ??= []).Add(cleanup);
            }
        }

        var failure = failures is null
            ? null
            : new AggregateException(
                "A final hot-reload cleanup retry failed to release every exact owner.",
                [pending.Failure, .. failures]);
        var residue = failure is null
            ? null
            : new PendingCleanup(
                pending.File,
                handleReleased ? null : pending.Handle,
                scriptReleased ? null : pending.Script,
                failure);
        return new CleanupRetryAttempt(failure, residue);
    }

    private static List<Exception>? CollectUnexpectedTerminalFailures(
        Exception terminalFailure,
        Exception expectedFailure,
        List<Exception>? failures)
    {
        var expected = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        CollectFailureGraph(expectedFailure, expected);
        CollectUnexpected(terminalFailure);
        return failures;

        void CollectUnexpected(Exception failure)
        {
            if (expected.Contains(failure))
            {
                return;
            }

            if (failure is AggregateException aggregate)
            {
                foreach (var aggregateFailure in aggregate.InnerExceptions)
                {
                    CollectUnexpected(aggregateFailure);
                }

                return;
            }

            if (failure.InnerException is { } innerFailure)
            {
                CollectUnexpected(innerFailure);
                return;
            }

            (failures ??= []).Add(failure);
        }
    }

    private static void CollectFailureGraph(Exception failure, HashSet<Exception> failures)
    {
        if (!failures.Add(failure))
        {
            return;
        }

        if (failure is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                CollectFailureGraph(inner, failures);
            }
        }
        else if (failure.InnerException is { } inner)
        {
            CollectFailureGraph(inner, failures);
        }
    }

    /// <summary>Unmounts the plugin of <paramref name="file"/>, if currently mounted.</summary>
    public async ValueTask UnmountAsync(string file)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await UnmountCoreAsync(file);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async ValueTask UnmountCoreAsync(string file)
    {
        var fullPath = Path.GetFullPath(file);
        Mounted? mounted;
        lock (_gate)
        {
            mounted = _mounted.GetValueOrDefault(fullPath);
        }

        if (mounted is null)
        {
            return;
        }

        try
        {
            await DisposeMountedAsync(mounted, fullPath);
        }
        catch (Exception failure)
        {
            Fence(
                fullPath,
                failure,
                new PendingCleanup(fullPath, mounted.Handle, mounted.Script, failure));
            throw;
        }

        lock (_gate)
        {
            if (_mounted.TryGetValue(fullPath, out var current)
                && ReferenceEquals(current, mounted))
            {
                _mounted.Remove(fullPath);
            }
        }

        PublishFact(fullPath, HotReloadOutcome.Unmounted, null, null);
    }

    /// <inheritdoc cref="IAsyncDisposable.DisposeAsync"/>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task inFlightDrained;
        lock (_opGate)
        {
            if (_disposal is not null)
            {
                return new ValueTask(_disposal);
            }

            _acceptBackgroundOperations = false;
            Volatile.Write(ref _disposed, 1);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
            inFlightDrained = _inFlightDrained.Task;
        }

        _ = DisposeCoreAsync(completion, inFlightDrained);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion, Task inFlightDrained)
    {
        List<Exception>? failures = null;
        try
        {
            IsRunning = false;
            _watcher.EnableRaisingEvents = false;
            await _flush.DisposeAsync();
            if (_alcCheck is not null)
            {
                await _alcCheck.DisposeAsync();
            }

            await inFlightDrained;
            await _operations.WaitAsync();
            try
            {
                KeyValuePair<string, Mounted>[] mounted;
                PendingCleanup[] pendingCleanup;
                lock (_gate)
                {
                    mounted = _mounted.ToArray();
                    pendingCleanup = _pendingCleanup.ToArray();
                    _dirty.Clear();
                }

                foreach (var (file, item) in mounted)
                {
                    var pending = pendingCleanup.FirstOrDefault(owner =>
                        ReferenceEquals(owner.Handle, item.Handle)
                        && ReferenceEquals(owner.Script, item.Script));
                    if (pending is not null)
                    {
                        continue;
                    }

                    try
                    {
                        await DisposeMountedAsync(item, file);
                        lock (_gate)
                        {
                            if (_mounted.TryGetValue(file, out var current)
                                && ReferenceEquals(current, item))
                            {
                                _mounted.Remove(file);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        (failures ??= []).Add(ex);
                    }
                }

                foreach (var pending in pendingCleanup)
                {
                    var retry = await RetryPendingCleanupAsync(pending);
                    lock (_gate)
                    {
                        _pendingCleanup.Remove(pending);
                        if (retry.Pending is not null)
                        {
                            _pendingCleanup.Add(retry.Pending);
                        }

                        if (retry.Failure is null
                            && _mounted.TryGetValue(pending.File, out var current)
                            && ReferenceEquals(current.Handle, pending.Handle)
                            && ReferenceEquals(current.Script, pending.Script))
                        {
                            _mounted.Remove(pending.File);
                        }
                    }

                    if (retry.Failure is not null)
                    {
                        (failures ??= []).Add(retry.Failure);
                    }
                }
            }
            finally
            {
                _operations.Release();
            }

            _watcher.Dispose();
            if (failures is { Count: > 0 })
            {
                throw new AggregateException("One or more hot-reload plugins failed to unload.", failures);
            }

            completion.SetResult();
        }
        catch (Exception ex)
        {
            try
            {
                _watcher.Dispose();
            }
            catch (Exception watcherFailure)
            {
                ex = new AggregateException("Hot-reload watcher disposal also failed.", ex, watcherFailure);
            }

            completion.SetException(ex);
        }
    }

    // ---- event plumbing ----

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TimeSpan due;
        lock (_gate)
        {
            // 挂账窗口从本批首个脏事件起算并被 _maxQuiet 封顶：持续抖动的文件不断
            // 重置防抖计时器时，同批其他文件不能被无限饿死。TickCount64 单调，
            // 不受系统时钟回拨影响。
            var nowMs = Environment.TickCount64;
            if (_dirty.Count == 0)
            {
                _dirtySinceMs = nowMs;
            }

            _dirty.Add(e.FullPath);
            _dirtyGeneration++;

            var deadlineMs = _dirtySinceMs + _maxQuiet.TotalMilliseconds;
            var quietDueMs = nowMs + _debounce.TotalMilliseconds;
            due = TimeSpan.FromMilliseconds(Math.Max(0d, Math.Min(quietDueMs, deadlineMs) - nowMs));
        }

        try
        {
            _flush.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        lock (_gate)
        {
            _dirty.Remove(e.FullPath);
            _dirtyGeneration++;
        }

        TrackOperation(() => UnmountFromWatcherAsync(e.FullPath));
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        lock (_gate)
        {
            _dirty.Remove(e.OldFullPath);
            _dirty.Remove(e.FullPath);
            _dirtyGeneration++;
        }

        TrackOperation(() => RenameFromWatcherAsync(e.OldFullPath, e.FullPath));
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Report(_watcher.Path!, e.GetException());
        RequestReconciliation();
    }

    internal async ValueTask HandleWatcherErrorForTestingAsync(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        Report(_watcher.Path!, failure);
        Interlocked.Exchange(ref _reconciliationRequested, 1);
        await ReconcileAsync();
    }

    private async Task FlushAsync()
    {
        await _operations.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || IsFaulted)
            {
                return;
            }

            string[] files;
            lock (_gate)
            {
                files = _dirty.ToArray();
                _dirty.Clear();
                _dirtySinceMs = 0;
            }

            foreach (var file in files)
            {
                if (ShouldStopPerFileOperations())
                {
                    break;
                }

                try
                {
                    if (File.Exists(file))
                    {
                        await ReloadCoreAsync(file);
                    }
                    else
                    {
                        await UnmountCoreAsync(file);
                    }
                }
                catch (Exception ex)
                {
                    Report(file, ex);
                }

                if (ShouldStopPerFileOperations())
                {
                    break;
                }
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task UnmountFromWatcherAsync(string file)
    {
        await _operations.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && !IsFaulted)
            {
                // Windows 上 replace（File.Move overwrite）先报 Deleted 再报 Renamed/Created；
                // 事件处理晚于落盘，目标已重新存在时按变更走 reload，保住 last-good，
                // 与 FlushAsync 对 dirty 条目的判定同一规则。
                if (File.Exists(file))
                {
                    await ReloadCoreAsync(file);
                }
                else
                {
                    await UnmountCoreAsync(file);
                }
            }
        }
        catch (Exception ex)
        {
            Report(file, ex);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task RenameFromWatcherAsync(string oldPath, string newPath)
    {
        await _operations.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || IsFaulted)
            {
                return;
            }

            List<Exception>? failures = null;
            try
            {
                await UnmountCoreAsync(oldPath);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }

            if (!ShouldStopPerFileOperations()
                && IsSourceFile(newPath)
                && File.Exists(newPath))
            {
                try
                {
                    await ReloadCoreAsync(newPath);
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }

            if (failures is { Count: > 0 })
            {
                throw new AggregateException("A renamed hot-reload plugin did not converge cleanly.", failures);
            }
        }
        catch (Exception ex)
        {
            Report(newPath, ex);
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>
    /// Generation-fenced reconciliation after watcher errors/overflows: scan a
    /// stable snapshot, converge the mounted set to the directory, and repeat
    /// while dirty events or new reconciliation requests arrived during the
    /// scan. Only a scan that observed no drift reports convergence (by
    /// exiting silently).
    /// <para>
    /// Drift always earns another round. A round whose snapshot proved stable
    /// but whose per-file reloads failed is retried only
    /// <see cref="StableFailureRetries"/> times: recompiling byte-identical
    /// content cannot produce a different result, so a permanently failing
    /// source stays a degraded per-file failure instead of spinning this loop
    /// (and its recompiles, remounts and failure reports) forever.
    /// </para>
    /// </summary>
    private async Task ReconcileAsync()
    {
        await _operations.WaitAsync();
        try
        {
            var stableFailures = 0;
            while (!ShouldStopPerFileOperations())
            {
                Interlocked.Exchange(ref _reconciliationRequested, 0);
                long observedGeneration;
                lock (_gate)
                {
                    observedGeneration = _dirtyGeneration;
                    _dirty.Clear();
                }

                var roundSucceeded = true;
                var paths = Directory.GetFiles(_watcher.Path!, "*.cs")
                    .Select(Path.GetFullPath)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
                var disk = paths.ToHashSet(StringComparer.Ordinal);
                var before = new SortedDictionary<string, SourceFingerprint>(StringComparer.Ordinal);

                // 1) 磁盘上已消失的挂载全部卸载。
                string[] missing;
                lock (_gate)
                {
                    missing = _mounted.Keys.Where(path => !disk.Contains(path)).ToArray();
                }

                foreach (var path in missing)
                {
                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }

                    try
                    {
                        await UnmountCoreAsync(path);
                    }
                    catch (Exception ex)
                    {
                        roundSucceeded = false;
                        Report(path, ex);
                    }

                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }
                }

                // 2) overflow 意味着任意 change event 都可能丢失；磁盘上每个
                // source 都从本轮捕获的精确内容重新编译，绝不在 reload 时重读。
                foreach (var path in paths)
                {
                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }

                    try
                    {
                        var beforeReload = BeforeReconciliationReloadForTesting;
                        if (beforeReload is not null)
                        {
                            await beforeReload(path);
                        }

                        if (ShouldStopPerFileOperations())
                        {
                            break;
                        }

                        var fingerprint = CaptureSourceFingerprint(path);
                        if (fingerprint is null)
                        {
                            roundSucceeded = false;
                            continue;
                        }

                        before.Add(path, fingerprint);
                        var afterSnapshot = AfterReconciliationSnapshotForTesting;
                        if (afterSnapshot is not null)
                        {
                            await afterSnapshot(path);
                        }

                        if (ShouldStopPerFileOperations())
                        {
                            break;
                        }

                        if (await ReloadCoreAsync(path, fingerprint.Source) is not null)
                        {
                            roundSucceeded = false;
                        }

                        var afterReload = AfterReconciliationReloadForTesting;
                        if (afterReload is not null)
                        {
                            await afterReload(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        roundSucceeded = false;
                        Report(path, ex);
                    }

                    if (ShouldStopPerFileOperations())
                    {
                        break;
                    }
                }

                if (ShouldStopPerFileOperations())
                {
                    break;
                }

                var after = CaptureSourceSnapshot(_watcher.Path!);
                bool stable;
                lock (_gate)
                {
                    // 事件可能在 overflow 后继续丢失；除了 generation/request，
                    // 还必须证明 scan 前后 path + metadata + content 完全稳定。
                    stable = _dirtyGeneration == observedGeneration
                        && Volatile.Read(ref _reconciliationRequested) == 0
                        && SourceSnapshotsEqual(before, after);
                }

                if (stable && roundSucceeded)
                {
                    return;
                }

                if (!stable)
                {
                    // 扫描期间磁盘发生漂移：下一轮针对新内容，不消耗重试预算。
                    stableFailures = 0;
                    continue;
                }

                if (++stableFailures >= StableFailureRetries)
                {
                    // 内容已稳定且仍然失败：逐文件失败每轮都已上报，停在 degraded，
                    // 等待真实文件事件而不是无界重扫。
                    return;
                }

                var retryMilliseconds = Math.Clamp(_debounce.TotalMilliseconds, 50, 250);
                await Task.Delay(TimeSpan.FromMilliseconds(retryMilliseconds));
            }
        }
        catch (Exception ex)
        {
            Report(_watcher.Path!, ex);
        }
        finally
        {
            _operations.Release();
        }
    }

    private static SortedDictionary<string, SourceFingerprint> CaptureSourceSnapshot(string directory)
    {
        var snapshot = new SortedDictionary<string, SourceFingerprint>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(directory, "*.cs")
                     .Select(Path.GetFullPath)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var fingerprint = CaptureSourceFingerprint(file);
            if (fingerprint is not null)
            {
                snapshot.Add(file, fingerprint);
            }
        }

        return snapshot;
    }

    private static SourceFingerprint? CaptureSourceFingerprint(string file)
    {
        try
        {
            var source = ReadWithRetry(file);
            var info = new FileInfo(file);
            info.Refresh();
            if (!info.Exists)
            {
                return null;
            }

            return new SourceFingerprint(
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)),
                source);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            if (!Directory.Exists(Path.GetDirectoryName(file)))
            {
                throw;
            }

            return null;
        }
    }

    private static bool SourceSnapshotsEqual(
        IReadOnlyDictionary<string, SourceFingerprint> before,
        IReadOnlyDictionary<string, SourceFingerprint> after)
    {
        if (before.Count != after.Count)
        {
            return false;
        }

        foreach (var (path, fingerprint) in before)
        {
            if (!after.TryGetValue(path, out var current)
                || fingerprint.Length != current.Length
                || fingerprint.LastWriteUtcTicks != current.LastWriteUtcTicks
                || !fingerprint.ContentHash.AsSpan().SequenceEqual(current.ContentHash))
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldStopPerFileOperations()
        => Volatile.Read(ref _disposed) != 0 || IsFaulted;

    private void RequestReconciliation()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _reconciliationRequested, 1) == 1)
        {
            return;
        }

        TrackOperation(ReconcileAsync);
    }

    /// <summary>
    /// Observer containment: each <see cref="OnError"/> handler is invoked in
    /// isolation; a throwing handler becomes its own contained incident and
    /// the original failure always reaches <c>internal/error</c> afterwards.
    /// </summary>
    /// <summary>
    /// 每次 per-file reload/unmount 收敛后发布一条 detached 事实（#194 ledger 源）。
    /// Contained 派发：listener 失败进 internal/error，永不影响 watcher。
    /// </summary>
    private void PublishFact(string file, HotReloadOutcome outcome, long? generation, Exception? failure)
        => _context.Events.EmitContained(
            HotReloadEvents.Reload,
            new HotReloadFact(file, outcome, generation, ProjectFailure(failure)));

    /// <summary>
    /// Projects a failure graph into one detached, string-only message: the outer
    /// stage first (apply, cleanup, restore), then the nested causes in order. The
    /// fact keeps only text, so a projected message can never pin a collectible ALC.
    /// </summary>
    private static string? ProjectFailure(Exception? failure)
    {
        if (failure is null)
        {
            return null;
        }

        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var messages = new List<string>();
        Collect(failure);
        return messages.Count == 0 ? failure.GetType().FullName : string.Join("; ", messages);

        void Collect(Exception current)
        {
            if (!seen.Add(current))
            {
                return;
            }

            if (current.Message.Length > 0)
            {
                messages.Add(current.Message);
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                {
                    Collect(inner);
                }
            }
            else if (current.InnerException is { } inner)
            {
                Collect(inner);
            }
        }
    }

    /// <summary>当前该文件已挂载制品的代次；未挂载为 <see langword="null"/>。</summary>
    private long? MountedGeneration(string fullPath)
    {
        lock (_gate)
        {
            return _mounted.GetValueOrDefault(fullPath)?.Script.Generation;
        }
    }

    private void Report(string file, Exception exception)
    {
        foreach (var observer in Volatile.Read(ref _errorObservers))
        {
            try
            {
                observer.Handler(file, exception);
            }
            catch (Exception observerFailure)
            {
                _context.Events.EmitContained(
                    LifecycleEvents.Error,
                    observerFailure,
                    $"hmr-observer:{file}");
            }
        }

        _context.Events.EmitContained(LifecycleEvents.Error, exception, $"hmr:{file}",
            FindFencedCorrelation(exception, 0) ?? _reloadCorrelation ?? new LifecycleCorrelation(
                Guid.NewGuid().ToString("N"),
                LifecycleIdentityKind.Observer, _identity, 0));
    }

    /// <summary>
    /// Resolves the correlation of an already-fenced failure even when a
    /// background wrapper (e.g. rename's aggregate) re-reports the same
    /// underlying operation: the correlation must span the outer operation,
    /// so a wrapped fence outcome deduplicates instead of opening a second
    /// independent incident.
    /// </summary>
    private LifecycleCorrelation? FindFencedCorrelation(Exception? exception, int depth)
    {
        if (exception is null || depth > 16)
        {
            return null;
        }

        if (_fencedOutcomes.TryGetValue(exception, out var correlation))
        {
            return correlation;
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (FindFencedCorrelation(inner, depth + 1) is { } nested)
                {
                    return nested;
                }
            }

            return null;
        }

        return FindFencedCorrelation(exception.InnerException, depth + 1);
    }

    // ---- background operation tracking ----

    private void TrackOperation(Func<Task> start)
        => _ = AcceptBackgroundOperation(start, reportFailure: true);

    internal Task<bool> AcceptBackgroundOperationForTesting(Func<Task> start)
        => AcceptBackgroundOperation(start, reportFailure: false);

    private Task<bool> AcceptBackgroundOperation(Func<Task> start, bool reportFailure)
    {
        ArgumentNullException.ThrowIfNull(start);

        TaskCompletionSource<bool> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_opGate)
        {
            if (!_acceptBackgroundOperations)
            {
                completion.SetResult(false);
                return completion.Task;
            }

            if (_inFlight == 0)
            {
                _inFlightDrained = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _inFlight++;
            _ = RunAcceptedBackgroundOperationAsync(start, completion, reportFailure);
        }

        return completion.Task;
    }

    private async Task RunAcceptedBackgroundOperationAsync(
        Func<Task> start,
        TaskCompletionSource<bool> completion,
        bool reportFailure)
    {
        await Task.Yield();
        try
        {
            var beforeStart = BeforeBackgroundOperationStartForTesting;
            if (beforeStart is not null)
            {
                await beforeStart();
            }

            var operation = start();
            completion.TrySetResult(true);
            await operation;
        }
        catch (Exception ex)
        {
            completion.TrySetResult(true);
            if (reportFailure)
            {
                Report(_watcher.Path!, ex);
            }
        }
        finally
        {
            lock (_opGate)
            {
                if (_inFlight <= 0)
                {
                    throw new InvalidOperationException(
                        "The accepted background operation count underflowed.");
                }

                _inFlight--;
                if (_inFlight == 0)
                {
                    _inFlightDrained.TrySetResult();
                }
            }
        }
    }

    private ValueTask DisposeScriptAsync(CompiledScript script)
        => DisposeScriptForTesting?.Invoke(script) ?? script.DisposeAsync();

    private async ValueTask DisposeMountedAsync(Mounted mounted, string? file)
    {
        List<Exception>? failures = null;
        try
        {
            await mounted.Handle.DisposeAsync();
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }

        // handle 未静止时保留 script ownership，不能提前请求卸载并谎报退休。
        if (failures is null)
        {
            try
            {
                await DisposeScriptAsync(mounted.Script);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is { Count: > 0 })
        {
            throw new AggregateException(
                "A hot-reload plugin failed to unload completely."
                    + (file is null ? "" : $" ({file})"),
                failures);
        }
    }

    private static bool IsCleanupIntegrityFailure(Exception failure)
        => failure switch
        {
            PluginApplyException apply => apply.CleanupFailed,
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsCleanupIntegrityFailure),
            _ => true,
        };

    private static TaskCompletionSource CompletedSignal()
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
    }

    private static string ReadWithRetry(string path)
    {
        // Editors save via truncate+write; give the write a moment to land.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(20 * (attempt + 1));
            }
        }
    }

    private static bool IsSourceFile(string path)
        => string.Equals(
            Path.GetExtension(path),
            ".cs",
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
