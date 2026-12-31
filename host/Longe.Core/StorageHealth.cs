using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Longe.Core;

public enum StorageReading { Unread, Normal, Notice, Severe, Exhausted }
[JsonConverter(typeof(JsonStringEnumConverter<StorageStatus>))]
public enum StorageStatus
{
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("normal")] Normal,
    [JsonStringEnumMemberName("notice")] Notice,
    [JsonStringEnumMemberName("severe")] Severe,
    [JsonStringEnumMemberName("paused")] Paused
}
public enum StorageCheck { Ok, Full, Failed }
// R-27, D-86. Read, Settle and zero-new-block Cleanup are never refused. Change covers every new durable write.
public enum StorageWork { Read, Settle, Cleanup, Request, Change, Automatic }

/// <summary>T-40, R-26. The one answer for every page. No path, user name, exception text or content.</summary>
public sealed record StorageHealthSnapshot(StorageStatus Status, long? FreeBytes, long? TotalBytes,
    DateTimeOffset? CheckedAt, string Reason, string? FailureDomain, bool AdmissionPaused, bool AutomaticPaused,
    long SnapshotRevision, long OperationGeneration, string? DiagnosticCode);

/// <summary>R-26 to R-28, D-82. Pure decisions, replayed against formal/Formal/Storage.lean.</summary>
public static class StorageDecisions
{
    public const long PauseLine = 64_000_000;
    public static long SevereLine(long total) => Math.Min(total / 100, 2_000_000_000);
    public static long NoticeLine(long total) => Math.Min(total / 20, 10_000_000_000);

    public static StorageReading Classify(long free, long total) =>
        total <= 0 || free < 0 || total < free ? StorageReading.Unread :
        free < PauseLine ? StorageReading.Exhausted :
        free < SevereLine(total) ? StorageReading.Severe :
        free < NoticeLine(total) ? StorageReading.Notice : StorageReading.Normal;

    public readonly record struct State(bool Latched, StorageReading Seen, long Faults);

    public static StorageStatus Status(State s) => s.Latched ? StorageStatus.Paused : s.Seen switch
    {
        StorageReading.Normal => StorageStatus.Normal,
        StorageReading.Notice => StorageStatus.Notice,
        StorageReading.Severe => StorageStatus.Severe,
        StorageReading.Exhausted => StorageStatus.Paused,
        _ => StorageStatus.Unknown
    };

    public static State Probe(State s, StorageReading r) =>
        r == StorageReading.Exhausted ? Full(s) with { Seen = r } : s with { Seen = r };
    public static State Full(State s) => s with { Latched = true, Faults = s.Faults + 1 };
    public static State Restart(bool kept) => new(kept, StorageReading.Unread, 0);

    // R-28. A check that began before a later write failure cannot clear that failure.
    public static State Recheck(State s, long since, StorageReading r, StorageCheck c)
    {
        var clears = r is StorageReading.Normal or StorageReading.Notice or StorageReading.Severe &&
            c == StorageCheck.Ok && since == s.Faults;
        return s with { Seen = c == StorageCheck.Failed ? StorageReading.Unread : r,
            Latched = !clears && (s.Latched || r == StorageReading.Exhausted || c == StorageCheck.Full) };
    }

    public static bool Admits(StorageStatus status, StorageWork work) => work switch
    {
        StorageWork.Read or StorageWork.Settle or StorageWork.Cleanup => true,
        StorageWork.Automatic => status is not (StorageStatus.Paused or StorageStatus.Severe),
        _ => status != StorageStatus.Paused
    };

    public static bool Newer(long generation, long revision, long nextGeneration, long nextRevision) =>
        generation < nextGeneration || generation == nextGeneration && revision < nextRevision;
}

/// <summary>What the coordinator needs from the machine. Tests replace it and never fill a real disk.</summary>
public interface IStorageVolume
{
    // Null when the system cannot tell. Never zero or unlimited.
    (long Free, long Total)? Measure();
    // Write, sync and delete one small file in Longe's own profile.
    void TryWrite();
}

internal sealed class ProfileVolume(string home) : IStorageVolume
{
    private const string Trial = "storage-check.tmp";

    public (long Free, long Total)? Measure()
    {
        try
        {
            var drive = new DriveInfo(home);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void TryWrite()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path = Path.Combine(home, Trial);
        File.Delete(path); // Left by a Host that stopped during an earlier check.
        try
        {
            using var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(new byte[64 * 1024]);
            stream.Flush(flushToDisk: true);
        }
        finally { File.Delete(path); }
    }
}

/// <summary>
/// R-26 to R-28, S-26, S-27. The only owner of storage health in one Host process. Readings and write
/// failures meet here under one lock. Pages, the workbench and the application journals only ask it.
/// </summary>
public sealed class StorageHealth : IAsyncDisposable
{
    private enum CoordinatorPhase { Active, Disposing, Disposed }

    // A rename needs no new data block, so the mark can still change on a full disk.
    internal const string ReadyMark = "storage-ready-v1", PausedMark = "storage-paused-v1";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30), Fresh = TimeSpan.FromSeconds(5);
    private readonly ConditionalWeakTable<Exception, Exception> reported = new();
    private readonly string home;
    private readonly IStorageVolume volume;
    private readonly TimeProvider time;
    private readonly long generation;
    private readonly object gate = new();
    private readonly SemaphoreSlim checking = new(1, 1);
    private readonly ITimer timer;
    private StorageDecisions.State state;
    private StorageHealthSnapshot snapshot;
    private long lastProbe;
    private CoordinatorPhase phase = CoordinatorPhase.Active;
    private Task? disposeTask;

    public StorageHealth(string home, IStorageVolume? volume = null, TimeProvider? time = null)
    {
        this.home = home;
        this.volume = volume ?? new ProfileVolume(home);
        this.time = time ?? TimeProvider.System;
        generation = this.time.GetUtcNow().ToUnixTimeMilliseconds();
        var kept = File.Exists(Path.Combine(home, PausedMark));
        state = StorageDecisions.Restart(kept);
        snapshot = new(StorageDecisions.Status(state), null, null, null, kept ? "restored" : "none", null,
            kept, kept, 1, generation, kept ? "STORAGE_PAUSED" : null);
        if (!kept) Prepare();
        Probe();
        timer = this.time.CreateTimer(_ => Probe(), null, Interval, Interval);
    }

    public StorageHealthSnapshot Snapshot { get { lock (gate) return snapshot; } }

    private void Prepare()
    {
        try
        {
            var path = Path.Combine(home, ReadyMark);
            if (!File.Exists(path)) using (File.Create(path)) { }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report(error, "settings"); }
    }

    // The process latch is authoritative. A mark that cannot be moved only weakens a restart, and a
    // disk that is still full pauses that new process on its first reading.
    private void Mark(bool paused)
    {
        try
        {
            File.Move(Path.Combine(home, paused ? ReadyMark : PausedMark),
                Path.Combine(home, paused ? PausedMark : ReadyMark), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private (string Reason, string? Domain, string? Code) ProjectMetadata(bool wasLatched, StorageDecisions.State next,
        StorageReading reading, StorageCheck? check) =>
        next.Latched
            ? wasLatched
                ? (snapshot.Reason, snapshot.FailureDomain, snapshot.DiagnosticCode)
                : check == StorageCheck.Full
                    ? ("writeFailed", null, "STORAGE_FULL")
                    : ("threshold", null, "STORAGE_PAUSED")
            : reading == StorageReading.Unread
                ? ("probeFailed", null, "STORAGE_UNREAD")
                : check == StorageCheck.Failed
                    ? ("checkFailed", null, "STORAGE_CHECK_FAILED")
                    : check.HasValue
                        ? (reading == StorageReading.Normal ? "recheck" : "threshold", null, null)
                        : reading == StorageReading.Normal
                            ? ("none", null, null)
                            : ("threshold", null, null);

    private void Publish(StorageDecisions.State next, (long Free, long Total)? measured, bool read,
        string reason, string? domain, string? code)
    {
        var was = state.Latched;
        state = next;
        if (was != next.Latched) Mark(next.Latched);
        var status = StorageDecisions.Status(next);
        snapshot = new(status, read ? measured?.Free : snapshot.FreeBytes, read ? measured?.Total : snapshot.TotalBytes,
            read ? time.GetUtcNow() : snapshot.CheckedAt, reason, domain,
            !StorageDecisions.Admits(status, StorageWork.Request), !StorageDecisions.Admits(status, StorageWork.Automatic),
            snapshot.SnapshotRevision + 1, generation, code);
    }

    private static StorageReading Classify((long Free, long Total)? measured) =>
        measured is { } m ? StorageDecisions.Classify(m.Free, m.Total) : StorageReading.Unread;

    public void Probe()
    {
        lock (gate) if (phase != CoordinatorPhase.Active) return;
        var started = time.GetTimestamp();
        var measured = volume.Measure();
        lock (gate)
        {
            // A slow reading that began before a newer one must not replace it.
            if (phase != CoordinatorPhase.Active || started < lastProbe) return;
            lastProbe = started;
            var reading = Classify(measured);
            if (reading == StorageReading.Unread) measured = null;
            var was = state.Latched;
            var next = StorageDecisions.Probe(state, reading);
            // Keep the first cause while paused. Only the numbers move.
            var (reason, domain, code) = ProjectMetadata(was, next, reading, check: null);
            Publish(next, measured, true, reason, domain, code);
        }
    }

    /// <summary>R-27. Asked at the point where new work would begin, never by a page.</summary>
    public bool Admits(StorageWork work)
    {
        if (work is StorageWork.Read or StorageWork.Settle or StorageWork.Cleanup) return true;
        bool stale;
        lock (gate) stale = phase == CoordinatorPhase.Active && time.GetElapsedTime(lastProbe) > Fresh;
        if (stale) Probe();
        lock (gate) return StorageDecisions.Admits(StorageDecisions.Status(state), work);
    }

    public void Require(StorageWork work)
    {
        if (!Admits(work)) throw new HostError("STORAGE_PAUSED");
    }

    /// <summary>R-27. One small settings file. The atomic replacement keeps the old file on failure.</summary>
    public T Save<T>(Func<T> write)
    {
        Require(StorageWork.Change);
        try { return write(); }
        catch (Exception error) when (error is IOException && Report(error,"settings")) { throw new HostError("STORAGE_PAUSED"); }
    }

    /// <summary>
    /// R-26. A write reported that the disk, or this user's quota, is full. Takes effect at once, whatever
    /// the last reading said. Returns whether the error was such a report.
    /// </summary>
    public bool Report(Exception error, string domain)
    {
        var causes = FullCauses(error).ToArray();
        if (causes.Length == 0) return false;
        lock (gate)
        {
            if (phase != CoordinatorPhase.Active) return true;
            // R-28. Wrappers can arrive after recovery. Remember every cause in a batch.
            var fresh = false;
            foreach (var cause in causes) fresh |= reported.TryAdd(cause, cause);
            if (!fresh) return true;
            Publish(StorageDecisions.Full(state), null, false, "writeFailed", domain, "STORAGE_FULL");
        }
        return true;
    }

    // ENOSPC is 28 on Linux and macOS. EDQUOT is 122 on Linux and 69 on macOS.
    // .NET keeps the raw errno in HResult, and Longe.LocalStorage wraps it in a Win32Exception.
    public static bool IsFull(Exception? error) => FullCauses(error).Any();

    private static IEnumerable<Exception> FullCauses(Exception? error)
    {
        var quota = OperatingSystem.IsMacOS() ? 69 : 122;
        Exception? innermost = null;
        while (error != null)
        {
            if (error is AggregateException many)
            {
                foreach (var cause in many.InnerExceptions.SelectMany(FullCauses))
                {
                    innermost = null;
                    yield return cause;
                }
                break;
            }
            if (error is Win32Exception native && (native.NativeErrorCode == 28 || native.NativeErrorCode == quota) ||
                error is IOException io && (io.HResult == 28 || io.HResult == quota))
                innermost = error;
            error = error.InnerException;
        }
        if (innermost != null) yield return innermost;
    }

    /// <summary>R-28. Only an explicit user action calls this. It never sends, retries or replays anything.</summary>
    public async Task<StorageHealthSnapshot> RecheckAsync()
    {
        lock (gate) if (phase != CoordinatorPhase.Active) return snapshot;
        try { await checking.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return Snapshot; }
        try
        {
            long since;
            lock (gate)
            {
                if (phase != CoordinatorPhase.Active) return snapshot;
                since = state.Faults;
            }
            var started = time.GetTimestamp();
            var measured = volume.Measure();
            var reading = Classify(measured);
            if (reading == StorageReading.Unread) measured = null;
            var check = StorageCheck.Failed;
            if (reading is not (StorageReading.Unread or StorageReading.Exhausted))
            {
                try { volume.TryWrite(); check = StorageCheck.Ok; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { if (IsFull(error)) check = StorageCheck.Full; }
            }
            lock (gate)
            {
                if (phase != CoordinatorPhase.Active) return snapshot;
                var was = state.Latched;
                var fresherMeasurement = started >= lastProbe;
                if (fresherMeasurement) lastProbe = started;
                var next = StorageDecisions.Recheck(state, since, reading, check);
                if (!fresherMeasurement)
                {
                    if (check != StorageCheck.Failed) next = next with { Seen = state.Seen };
                }
                var (reason, domain, code) = ProjectMetadata(was, next, fresherMeasurement ? reading : state.Seen, check);
                Publish(next, measured, fresherMeasurement, reason, domain, code);
            }
        }
        finally { checking.Release(); }
        return Snapshot;
    }

    public ValueTask DisposeAsync()
    {
        Task? existing = null;
        TaskCompletionSource? gateTcs = null;
        lock (gate)
        {
            if (phase == CoordinatorPhase.Disposed) return ValueTask.CompletedTask;
            if (phase == CoordinatorPhase.Disposing) existing = disposeTask!;
            else
            {
                phase = CoordinatorPhase.Disposing;
                gateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask = gateTcs.Task;
            }
        }
        if (existing != null) return new ValueTask(existing);
        return new ValueTask(RunDisposeAsync(gateTcs!));
    }

    private async Task RunDisposeAsync(TaskCompletionSource gateTcs)
    {
        try { await DisposeCoreAsync().ConfigureAwait(false); }
        catch (Exception ex) { gateTcs.TrySetException(ex); throw; }
        gateTcs.TrySetResult();
    }

    private async Task DisposeCoreAsync()
    {
        await timer.DisposeAsync().ConfigureAwait(false);
        await checking.WaitAsync().ConfigureAwait(false);
        try { lock (gate) phase = CoordinatorPhase.Disposed; }
        finally
        {
            checking.Release();
            checking.Dispose();
        }
    }
}
