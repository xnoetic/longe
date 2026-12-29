using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Longe.Core;

/// <summary>T-63, R-51 (#225). Closed vocabulary of Rearview system checkpoints and collapsed families.</summary>
public enum RearviewWaypoint
{
    HostBoot,
    AppWire,
    Turn,
    Reference,
    ToolRead,
    ToolWrite,
    Provider,
    LocalAgent,
    App,
    Mcp,
    Skill,
    Agent
}

/// <summary>T-63, R-51 (#225). Third-party names collapse solely to one of these four family names.</summary>
public enum RearviewFamily
{
    App,
    Mcp,
    Skill,
    Agent
}

/// <summary>T-64, R-52 (#225). Honest three-state receipt mark: ✓ (Ok), ? (Unknown, default), ! (Failed).</summary>
public enum RearviewReceipt
{
    Ok,
    Unknown,
    Failed
}

/// <summary>R-52 (#225). Monotonic per-waypoint state mirroring Formal.Rearview.Slot.</summary>
public readonly record struct RearviewSlot(RearviewReceipt Mark, bool Settled)
{
    public static readonly RearviewSlot Initial = new(RearviewReceipt.Unknown, false);
}

/// <summary>R-52 (#225). Events accepted by RearviewRules.StepSlot.</summary>
public enum RearviewSlotEvent
{
    ObserveOk,
    ObserveUnknown,
    ObserveFail,
    Expire
}

/// <summary>T-62, T-65, R-54, R-55 (#225). Strictly public 4-column projection (minute timestamp, trail ID, chain, mark).</summary>
public sealed record RearviewPublicRow(string Minute, string Id, string[] Chain, string Mark);

/// <summary>T-62, R-53 (#225). Local-only correlation columns. Stripped on freeze and on longe://rearview/&lt;id&gt;.</summary>
public sealed record RearviewLocalColumns(string? SessionId = null, string? OperationId = null);

/// <summary>T-62, R-53 (#225). Dual-column local JSONL entry (public 4 columns + local correlation columns).</summary>
public sealed record RearviewEntry(
    string Minute,
    string Id,
    string[] Chain,
    string Mark,
    string? SessionId = null,
    string? OperationId = null)
{
    /// <summary>R-54, R-55. Project strictly to the 4 public columns, dropping local correlation columns.</summary>
    public RearviewPublicRow ToPublic() => new(Minute, Id, [.. Chain], Mark);
}

/// <summary>Read-only aggregate summary for D-67 settings UI (no paths, no correlation IDs, no content).</summary>
public sealed record RearviewSummary(
    long TotalBytes,
    long CapBytes,
    long FileCapBytes,
    int EntryCount,
    int OpenCount,
    int OkCount,
    int UnknownCount,
    int FailedCount,
    bool Paused);

/// <summary>
/// R-51 to R-55 (#225). Pure closed-vocabulary, receipt monotonicity, and persistence rules.
/// Replayed exhaustively against formal/Formal/Rearview.lean.
/// </summary>
public static partial class RearviewRules
{
    private static readonly Dictionary<string, RearviewWaypoint> ExactWaypoints = new(StringComparer.Ordinal)
    {
        ["host_boot"] = RearviewWaypoint.HostBoot,
        ["app_wire"] = RearviewWaypoint.AppWire,
        ["turn"] = RearviewWaypoint.Turn,
        ["reference"] = RearviewWaypoint.Reference,
        ["tool_read"] = RearviewWaypoint.ToolRead,
        ["tool_write"] = RearviewWaypoint.ToolWrite,
        ["provider"] = RearviewWaypoint.Provider,
        ["local_agent"] = RearviewWaypoint.LocalAgent,
        ["app"] = RearviewWaypoint.App,
        ["mcp"] = RearviewWaypoint.Mcp,
        ["skill"] = RearviewWaypoint.Skill,
        ["agent"] = RearviewWaypoint.Agent
    };

    public static string WireName(RearviewWaypoint waypoint) => waypoint switch
    {
        RearviewWaypoint.HostBoot => "host_boot",
        RearviewWaypoint.AppWire => "app_wire",
        RearviewWaypoint.Turn => "turn",
        RearviewWaypoint.Reference => "reference",
        RearviewWaypoint.ToolRead => "tool_read",
        RearviewWaypoint.ToolWrite => "tool_write",
        RearviewWaypoint.Provider => "provider",
        RearviewWaypoint.LocalAgent => "local_agent",
        RearviewWaypoint.App => "app",
        RearviewWaypoint.Mcp => "mcp",
        RearviewWaypoint.Skill => "skill",
        RearviewWaypoint.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(waypoint))
    };

    public static RearviewWaypoint CollapseFamily(RearviewFamily family) => family switch
    {
        RearviewFamily.App => RearviewWaypoint.App,
        RearviewFamily.Mcp => RearviewWaypoint.Mcp,
        RearviewFamily.Skill => RearviewWaypoint.Skill,
        RearviewFamily.Agent => RearviewWaypoint.Agent,
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    /// <summary>R-51. Exact closed-vocabulary validation. Any non-enum string drops fail-closed (null).</summary>
    public static RearviewWaypoint? NormalizeWaypoint(string? raw) =>
        raw is not null && ExactWaypoints.TryGetValue(raw, out var waypoint) ? waypoint : null;

    /// <summary>R-51. Matches Formal.Rearview.normalizeWaypoint; discards third-party实名 completely.</summary>
    public static RearviewWaypoint? NormalizeInput(string? kind, string? value) => kind switch
    {
        "exact" => NormalizeWaypoint(value),
        "appId" => RearviewWaypoint.App,
        "mcpName" => RearviewWaypoint.Mcp,
        "skillName" => RearviewWaypoint.Skill,
        "agentName" => RearviewWaypoint.Agent,
        _ => null
    };

    public static int Rank(RearviewReceipt receipt) => receipt switch
    {
        RearviewReceipt.Ok => 0,
        RearviewReceipt.Unknown => 1,
        RearviewReceipt.Failed => 2,
        _ => 1
    };

    public static string MarkSymbol(RearviewReceipt receipt) => receipt switch
    {
        RearviewReceipt.Ok => "✓",
        RearviewReceipt.Failed => "!",
        _ => "?"
    };

    public static RearviewReceipt? ParseMark(string? raw) => raw switch
    {
        "✓" => RearviewReceipt.Ok,
        "?" => RearviewReceipt.Unknown,
        "!" => RearviewReceipt.Failed,
        _ => null
    };

    /// <summary>R-52. Initial unsettled `?` upgrades to `✓` only on real completion; settled slots only degrade.</summary>
    public static RearviewSlot StepSlot(RearviewSlot slot, RearviewSlotEvent ev) => ev switch
    {
        RearviewSlotEvent.ObserveOk =>
            !slot.Settled && slot.Mark == RearviewReceipt.Unknown ? new(RearviewReceipt.Ok, true) : slot,
        RearviewSlotEvent.ObserveUnknown =>
            slot.Mark == RearviewReceipt.Failed ? slot : new(RearviewReceipt.Unknown, true),
        RearviewSlotEvent.ObserveFail => new(RearviewReceipt.Failed, true),
        RearviewSlotEvent.Expire =>
            slot.Settled || slot.Mark == RearviewReceipt.Failed ? slot : new(RearviewReceipt.Unknown, true),
        _ => slot
    };

    /// <summary>R-52. Worse mark dominates: ! &gt; ? &gt; ✓.</summary>
    public static RearviewReceipt CombineReceipt(RearviewReceipt a, RearviewReceipt b) =>
        Rank(a) >= Rank(b) ? a : b;

    /// <summary>R-53. Best-effort fail-safe: paused storage or disk-full stops writes silently.</summary>
    public static bool ShouldPersist(bool storagePaused, bool diskFull) => !(storagePaused || diskFull);

    /// <summary>R-54. Truncate timestamps strictly to UTC minute precision (never seconds or sub-second digits).</summary>
    public static string FormatMinute(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);

    public static string? NormalizeMinute(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (MinutePattern().IsMatch(raw) &&
            DateTimeOffset.TryParseExact(raw,
                ["yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
            return FormatMinute(parsed);
        return null;
    }

    public static string NewTrailId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public static bool IsValidTrailId(string? raw) => raw is not null && TrailIdPattern().IsMatch(raw);

    /// <summary>R-51. Strict allowlist for local correlation IDs; rejects paths, prompts, emails and control chars.</summary>
    public static string? SanitizeCorrelationId(string? raw) =>
        raw is not null && CorrelationIdPattern().IsMatch(raw) ? raw : null;

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?Z\z", RegexOptions.CultureInvariant)]
    private static partial Regex MinutePattern();

    [GeneratedRegex(@"\A[a-f0-9]{12,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TrailIdPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._:-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CorrelationIdPattern();
}

/// <summary>
/// T-65, R-54, R-55 (#225). Shared strictly 4-column plain-text `freeze` exporter and `#228`
/// `longe://rearview/&lt;id&gt;` public-only resolver. Byte-for-byte identical preview and export.
/// </summary>
public static class RearviewExporter
{
    public const int PublicColumnCount = 4;

    private static RearviewPublicRow? SanitizePublic(RearviewEntry? entry)
    {
        if (entry is null) return null;
        var minute = RearviewRules.NormalizeMinute(entry.Minute);
        if (minute is null || !RearviewRules.IsValidTrailId(entry.Id)) return null;
        var mark = RearviewRules.ParseMark(entry.Mark);
        if (mark is null) return null;
        var cleanChain = new List<string>(entry.Chain.Length);
        foreach (var raw in entry.Chain)
        {
            if (RearviewRules.NormalizeWaypoint(raw) is { } valid)
                cleanChain.Add(RearviewRules.WireName(valid));
        }
        if (cleanChain.Count == 0) return null;
        return new RearviewPublicRow(minute, entry.Id, [.. cleanChain], RearviewRules.MarkSymbol(mark.Value));
    }

    public static string FormatFreezeLine(RearviewPublicRow row)
    {
        var clean = SanitizePublic(new RearviewEntry(row.Minute, row.Id, row.Chain, row.Mark))
            ?? throw new ArgumentException("Invalid public rearview row.", nameof(row));
        return $"{clean.Minute}\t{clean.Id}\t{string.Join("->", clean.Chain)}\t{clean.Mark}";
    }

    public static string Freeze(IEnumerable<RearviewEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            var clean = SanitizePublic(entry);
            if (clean is null) continue;
            sb.Append(clean.Minute).Append('\t')
              .Append(clean.Id).Append('\t')
              .Append(string.Join("->", clean.Chain)).Append('\t')
              .Append(clean.Mark).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>R-55 (#228). Read-only resolver for `longe://rearview/&lt;id&gt;`. Always strips local correlation columns.</summary>
    public static RearviewPublicRow? ResolvePublic(IEnumerable<RearviewEntry> entries, string? id)
    {
        if (!RearviewRules.IsValidTrailId(id)) return null;
        RearviewPublicRow? found = null;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Id, id, StringComparison.Ordinal)) continue;
            var clean = SanitizePublic(entry);
            if (clean is not null) found = clean;
        }
        return found;
    }

    /// <summary>R-55 (#228). Renders an explicit reference card identically to a `freeze` line (4 public columns only).</summary>
    public static string FormatPublicCard(RearviewPublicRow row) => FormatFreezeLine(row);
}

internal interface IRearviewFileIo
{
    bool Exists(string path);
    long Length(string path);
    DateTime LastWriteUtc(string path);
    void EnsureDirectory(string directory);
    void Append(string path, ReadOnlySpan<byte> utf8Line);
    void Replace(string path, ReadOnlySpan<byte> utf8Line);
    string[] ReadLines(string path);
}

internal sealed class LocalRearviewFileIo : IRearviewFileIo
{
    private const UnixFileMode DirMode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal static readonly LocalRearviewFileIo Instance = new();

    private static bool IsSafeDir(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget is null;
    }

    private static bool IsSafeFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget is null && IsSafeDir(info.DirectoryName!);
    }

    public bool Exists(string path) => IsSafeFile(path);

    public long Length(string path) => IsSafeFile(path) ? new FileInfo(path).Length : 0;

    public DateTime LastWriteUtc(string path) => IsSafeFile(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    public void EnsureDirectory(string directory)
    {
        var existing = new DirectoryInfo(directory);
        if (existing.LinkTarget is not null) throw new IOException("Unsafe rearview directory.");
        if (!existing.Exists)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, DirMode700);
        }
        if (!IsSafeDir(directory) || !OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) & ~DirMode700) != 0)
            throw new IOException("Unsafe rearview directory.");
    }

    private static void Write(string path, ReadOnlySpan<byte> utf8Line, bool rotate)
    {
        var info = new FileInfo(path);
        // This check includes dangling symlinks, for which File.Exists may be false.
        if (!IsSafeDir(info.DirectoryName!) || info.LinkTarget is not null ||
            info.Exists && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~FileMode600) != 0)
            throw new IOException("Unsafe rearview file.");
        var create = rotate || !info.Exists;
        var replacement = rotate ? Path.Combine(info.DirectoryName!, ".rotate-" + Guid.NewGuid().ToString("N")) : path;
        var options = new FileStreamOptions
        {
            Mode = create ? FileMode.CreateNew : FileMode.Open,
            Access = FileAccess.Write,
            Share = FileShare.Read
        };
        if (create && !OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode600;
        var created = false;
        try
        {
            using (var stream = new FileStream(replacement, options))
            {
                created = true;
                if (!create) stream.Seek(0, SeekOrigin.End);
                stream.Write(utf8Line);
            }
            if (rotate) File.Move(replacement, path, overwrite: true);
        }
        catch
        {
            if (rotate && created) File.Delete(replacement);
            throw;
        }
    }

    public void Append(string path, ReadOnlySpan<byte> utf8Line) => Write(path, utf8Line, rotate: false);
    public void Replace(string path, ReadOnlySpan<byte> utf8Line) => Write(path, utf8Line, rotate: true);

    public string[] ReadLines(string path)
    {
        if (!IsSafeFile(path) || Length(path) > RearviewLedger.DefaultFileCapBytes) return [];
        var dir = Path.GetDirectoryName(path);
        if (dir is not null && !IsSafeDir(dir)) return [];
        return File.ReadAllLines(path, Encoding.UTF8);
    }
}

/// <summary>
/// T-61, R-51 to R-55 (#225). Local-only, dual-file bounded ring JSONL ledger with zero network code,
/// zero default model-context injection, 60-minute open-chain expiry to honest `?`, and silent
/// best-effort stop on STORAGE_PAUSED or ENOSPC/EDQUOT.
/// </summary>
public sealed class RearviewLedger : IDisposable
{
    public const string FolderName = "rearview";
    public const string FileA = "rearview-a.jsonl";
    public const string FileB = "rearview-b.jsonl";
    public const long DefaultFileCapBytes = 2L * 1024 * 1024;
    public const long DefaultTotalCapBytes = 2L * DefaultFileCapBytes;
    public static readonly TimeSpan DefaultOpenChainTimeout = TimeSpan.FromMinutes(60);
    private const int MaxOpenTrails = 1024;

    internal sealed class WireRow
    {
        [JsonPropertyName("t")] public string? T { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("chain")] public string[]? Chain { get; set; }
        [JsonPropertyName("mark")] public string? Mark { get; set; }
        [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
        [JsonPropertyName("operationId")] public string? OperationId { get; set; }
    }

    private sealed class OpenTrail(string id, DateTimeOffset startedAt, RearviewLocalColumns local)
    {
        internal string Id { get; } = id;
        internal DateTimeOffset StartedAt { get; } = startedAt;
        internal RearviewLocalColumns Local { get; } = local;
        internal List<RearviewWaypoint> Order { get; } = [];
        internal Dictionary<RearviewWaypoint, RearviewSlot> Slots { get; } = [];

        internal void Ensure(RearviewWaypoint wp)
        {
            if (Slots.ContainsKey(wp)) return;
            Slots[wp] = RearviewSlot.Initial;
            Order.Add(wp);
        }

        internal void Apply(RearviewWaypoint wp, RearviewSlotEvent ev)
        {
            Ensure(wp);
            Slots[wp] = RearviewRules.StepSlot(Slots[wp], ev);
        }

        internal void ExpireUnsettled()
        {
            foreach (var wp in Order)
                Slots[wp] = RearviewRules.StepSlot(Slots[wp], RearviewSlotEvent.Expire);
        }

        internal RearviewEntry ToEntry()
        {
            var overall = Order.Count == 0 ? RearviewReceipt.Unknown : RearviewReceipt.Ok;
            var chain = new string[Order.Count];
            for (var i = 0; i < Order.Count; i++)
            {
                var wp = Order[i];
                chain[i] = RearviewRules.WireName(wp);
                overall = RearviewRules.CombineReceipt(overall, Slots[wp].Mark);
            }
            return new RearviewEntry(
                RearviewRules.FormatMinute(StartedAt),
                Id,
                chain,
                RearviewRules.MarkSymbol(overall),
                RearviewRules.SanitizeCorrelationId(Local.SessionId),
                RearviewRules.SanitizeCorrelationId(Local.OperationId));
        }
    }

    private static readonly CoreJsonContext WireJson = new(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false
    });

    private readonly string directory;
    private readonly StorageHealth? storage;
    private readonly TimeProvider time;
    private readonly IRearviewFileIo io;
    private readonly long fileCapBytes;
    private readonly TimeSpan openChainTimeout;
    private readonly Lock gate = new();
    private readonly Dictionary<string, OpenTrail> open = new(StringComparer.Ordinal);
    private string activeFile;
    private bool pausedByIoError;
    private bool disposed;

    public long FileCapBytes => fileCapBytes;
    public long TotalCapBytes => fileCapBytes * 2;
    public bool IsPaused => storage?.Snapshot.AdmissionPaused == true || pausedByIoError;

    public RearviewLedger(
        string home,
        StorageHealth? storage = null,
        TimeProvider? time = null,
        long fileCapBytes = DefaultFileCapBytes,
        TimeSpan? openChainTimeout = null)
        : this(home, storage, time, LocalRearviewFileIo.Instance, fileCapBytes, openChainTimeout)
    {
    }

    internal RearviewLedger(
        string home,
        StorageHealth? storage,
        TimeProvider? time,
        IRearviewFileIo io,
        long fileCapBytes = DefaultFileCapBytes,
        TimeSpan? openChainTimeout = null)
    {
        if (fileCapBytes <= 0) throw new ArgumentOutOfRangeException(nameof(fileCapBytes));
        directory = Path.Combine(home, FolderName);
        this.storage = storage;
        this.time = time ?? TimeProvider.System;
        this.io = io;
        this.fileCapBytes = fileCapBytes;
        this.openChainTimeout = openChainTimeout ?? DefaultOpenChainTimeout;
        activeFile = PickActiveFile();
    }

    private string PathA => Path.Combine(directory, FileA);
    private string PathB => Path.Combine(directory, FileB);

    private string PickActiveFile()
    {
        try
        {
            var hasA = io.Exists(PathA);
            var hasB = io.Exists(PathB);
            if (!hasA && !hasB) return PathA;
            if (hasA && !hasB) return PathA;
            if (!hasA && hasB) return PathB;
            return io.LastWriteUtc(PathB) >= io.LastWriteUtc(PathA) ? PathB : PathA;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PathA;
        }
    }

    private (string Older, string Newer) ReadOrder() =>
        string.Equals(activeFile, PathA, StringComparison.Ordinal) ? (PathB, PathA) : (PathA, PathB);

    private bool CanWrite() =>
        RearviewRules.ShouldPersist(storage?.Snapshot.AdmissionPaused == true, pausedByIoError);

    /// <summary>R-51, R-52. Opens a trail with an initial unsettled `?` waypoint. Returns null if dropped or paused.</summary>
    public string? Begin(RearviewWaypoint start, RearviewLocalColumns? local = null)
    {
        lock (gate)
        {
            if (disposed) return null;
            FlushExpiredLocked();
            if (!CanWrite()) return null;
            if (open.Count >= MaxOpenTrails)
            {
                var oldest = open.Values.OrderBy(t => t.StartedAt).FirstOrDefault();
                if (oldest is not null)
                {
                    oldest.ExpireUnsettled();
                    PersistLocked(oldest.ToEntry());
                    open.Remove(oldest.Id);
                }
            }
            var id = RearviewRules.NewTrailId();
            var trail = new OpenTrail(id, time.GetUtcNow(), local ?? new RearviewLocalColumns());
            trail.Ensure(start);
            open[id] = trail;
            return id;
        }
    }

    /// <summary>R-51. Fail-closed entry point for raw string waypoints.</summary>
    public string? BeginRaw(string? rawWaypoint, RearviewLocalColumns? local = null) =>
        RearviewRules.NormalizeWaypoint(rawWaypoint) is { } valid ? Begin(valid, local) : null;

    /// <summary>R-51. Opens a trail whose starting point is a third-party family name (实名 discarded).</summary>
    public string? BeginCollapsed(RearviewFamily family, RearviewLocalColumns? local = null) =>
        Begin(RearviewRules.CollapseFamily(family), local);

    public void Touch(string? trailId, RearviewWaypoint waypoint)
    {
        if (trailId is null) return;
        lock (gate)
        {
            if (disposed) return;
            FlushExpiredLocked();
            if (!open.TryGetValue(trailId, out var trail)) return;
            trail.Ensure(waypoint);
        }
    }

    public void TouchCollapsed(string? trailId, RearviewFamily family) =>
        Touch(trailId, RearviewRules.CollapseFamily(family));

    public void Mark(string? trailId, RearviewWaypoint waypoint, RearviewSlotEvent ev)
    {
        if (trailId is null) return;
        lock (gate)
        {
            if (disposed) return;
            FlushExpiredLocked();
            if (!open.TryGetValue(trailId, out var trail)) return;
            trail.Apply(waypoint, ev);
        }
    }

    public void MarkRaw(string? trailId, string? rawWaypoint, RearviewSlotEvent ev)
    {
        if (RearviewRules.NormalizeWaypoint(rawWaypoint) is { } valid)
            Mark(trailId, valid, ev);
    }

    public void MarkCollapsed(string? trailId, RearviewFamily family, RearviewSlotEvent ev) =>
        Mark(trailId, RearviewRules.CollapseFamily(family), ev);

    /// <summary>R-52. Closes and persists an open trail; any still-unsettled slot honestly settles as `?`.</summary>
    public void Finish(string? trailId)
    {
        if (trailId is null) return;
        lock (gate)
        {
            if (disposed || !open.Remove(trailId, out var trail)) return;
            trail.ExpireUnsettled();
            PersistLocked(trail.ToEntry());
        }
    }

    /// <summary>R-51, R-52. Records a single checkpoint trail immediately with the given honest mark.</summary>
    public string? RecordOnce(RearviewWaypoint waypoint, RearviewReceipt mark, RearviewLocalColumns? local = null)
    {
        var ev = mark switch
        {
            RearviewReceipt.Ok => RearviewSlotEvent.ObserveOk,
            RearviewReceipt.Failed => RearviewSlotEvent.ObserveFail,
            _ => RearviewSlotEvent.ObserveUnknown
        };
        var id = Begin(waypoint, local);
        if (id is null) return null;
        Mark(id, waypoint, ev);
        Finish(id);
        return id;
    }

    /// <summary>R-52. Flushes every open trail older than the open-chain timeout (default 60 min) as honest `?`.</summary>
    public int FlushExpired()
    {
        lock (gate)
        {
            if (disposed) return 0;
            return FlushExpiredLocked();
        }
    }

    private int FlushExpiredLocked()
    {
        var now = time.GetUtcNow();
        List<OpenTrail>? expired = null;
        foreach (var trail in open.Values)
        {
            if (now - trail.StartedAt < openChainTimeout) continue;
            expired ??= [];
            expired.Add(trail);
        }
        if (expired is null) return 0;
        foreach (var trail in expired)
        {
            open.Remove(trail.Id);
            trail.ExpireUnsettled();
            PersistLocked(trail.ToEntry());
        }
        return expired.Count;
    }

    private void PersistLocked(RearviewEntry entry)
    {
        if (!CanWrite()) return;
        var wire = new WireRow
        {
            T = entry.Minute,
            Id = entry.Id,
            Chain = entry.Chain,
            Mark = entry.Mark,
            SessionId = entry.SessionId,
            OperationId = entry.OperationId
        };
        var line = JsonSerializer.SerializeToUtf8Bytes(wire, WireJson.WireRow);
        var payload = new byte[line.Length + 1];
        line.CopyTo(payload, 0);
        payload[^1] = (byte)'\n';
        if (payload.Length > fileCapBytes) return;

        try
        {
            io.EnsureDirectory(directory);
            var currentLen = io.Exists(activeFile) ? io.Length(activeFile) : 0;
            if (currentLen + payload.Length > fileCapBytes)
            {
                var next = string.Equals(activeFile, PathA, StringComparison.Ordinal) ? PathB : PathA;
                io.Replace(next, payload);
                activeFile = next;
            }
            else
            {
                io.Append(activeFile, payload);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            pausedByIoError = true;
            if (StorageHealth.IsFull(ex))
            {
                try { storage?.Report(ex, "rearview"); }
                catch { }
            }
        }
    }

    /// <summary>Parses one JSONL line strictly fail-closed. Invalid waypoints are dropped; empty/bad lines return null.</summary>
    public static RearviewEntry? TryParseLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > 4096) return null;
        try
        {
            var wire = JsonSerializer.Deserialize(line, WireJson.WireRow);
            if (wire is null) return null;
            var minute = RearviewRules.NormalizeMinute(wire.T);
            var mark = RearviewRules.ParseMark(wire.Mark);
            if (minute is null || mark is null || !RearviewRules.IsValidTrailId(wire.Id) || wire.Chain is null)
                return null;
            var cleanChain = new List<string>(wire.Chain.Length);
            foreach (var raw in wire.Chain)
            {
                if (RearviewRules.NormalizeWaypoint(raw) is { } valid)
                    cleanChain.Add(RearviewRules.WireName(valid));
            }
            if (cleanChain.Count == 0) return null;
            return new RearviewEntry(
                minute,
                wire.Id!,
                [.. cleanChain],
                RearviewRules.MarkSymbol(mark.Value),
                RearviewRules.SanitizeCorrelationId(wire.SessionId),
                RearviewRules.SanitizeCorrelationId(wire.OperationId));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private List<RearviewEntry> ReadPersistedLocked()
    {
        var entries = new List<RearviewEntry>();
        var (older, newer) = ReadOrder();
        foreach (var path in new[] { older, newer })
        {
            string[] lines;
            try { lines = io.ReadLines(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var line in lines)
            {
                if (TryParseLine(line) is { } entry)
                    entries.Add(entry);
            }
        }
        return entries;
    }

    /// <summary>Read-only view of persisted entries plus currently open trails (unsettled shown honestly as `?`).</summary>
    public IReadOnlyList<RearviewEntry> ReadEntries(bool includeOpen = true)
    {
        lock (gate)
        {
            var entries = ReadPersistedLocked();
            if (includeOpen && open.Count > 0)
            {
                foreach (var trail in open.Values.OrderBy(t => t.StartedAt))
                    entries.Add(trail.ToEntry());
            }
            return entries;
        }
    }

    /// <summary>R-54. Strictly 4-column plain-text freeze snapshot (works read-only during STORAGE_PAUSED).</summary>
    public string ExportFreeze() => RearviewExporter.Freeze(ReadEntries(includeOpen: true));

    /// <summary>R-55 (#228). Resolves `longe://rearview/&lt;id&gt;` strictly to the 4 public columns.</summary>
    public RearviewPublicRow? ResolvePublicReference(string? id) =>
        RearviewExporter.ResolvePublic(ReadEntries(includeOpen: true), id);

    public RearviewSummary Summary()
    {
        lock (gate)
        {
            var entries = ReadPersistedLocked();
            int ok = 0, unknown = 0, failed = 0;
            foreach (var e in entries)
            {
                switch (RearviewRules.ParseMark(e.Mark))
                {
                    case RearviewReceipt.Ok: ok++; break;
                    case RearviewReceipt.Failed: failed++; break;
                    default: unknown++; break;
                }
            }
            foreach (var t in open.Values)
            {
                var mark = RearviewRules.ParseMark(t.ToEntry().Mark);
                switch (mark)
                {
                    case RearviewReceipt.Ok: ok++; break;
                    case RearviewReceipt.Failed: failed++; break;
                    default: unknown++; break;
                }
            }
            long totalBytes = 0;
            try
            {
                if (io.Exists(PathA)) totalBytes += io.Length(PathA);
                if (io.Exists(PathB)) totalBytes += io.Length(PathB);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new RearviewSummary(totalBytes, TotalCapBytes, fileCapBytes, entries.Count, open.Count,
                ok, unknown, failed, IsPaused);
        }
    }

    /// <summary>R-54 (#240). Static offline exporter for recovery pages that run without a live Host HTTP server.</summary>
    public static string ExportFreezeText(string home)
    {
        using var ledger = new RearviewLedger(home);
        return ledger.ExportFreeze();
    }

    /// <summary>R-53 (#160, D-86). Measures bounded Rearview disk usage in `<home>/rearview/` without writing.</summary>
    public static long MeasureBytes(string home)
    {
        var dir = Path.Combine(home, FolderName);
        if (!Directory.Exists(dir)) return 0;
        try { if (new DirectoryInfo(dir).LinkTarget is not null) return 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        long total = 0;
        foreach (var file in new[] { FileA, FileB })
        {
            try
            {
                var path = Path.Combine(dir, file);
                var info = new FileInfo(path);
                if (info.Exists && info.LinkTarget is null) total += info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            foreach (var trail in open.Values.ToArray())
            {
                trail.ExpireUnsettled();
                PersistLocked(trail.ToEntry());
            }
            open.Clear();
            disposed = true;
        }
    }
}
