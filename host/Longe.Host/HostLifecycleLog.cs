using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json.Serialization;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

internal sealed record HostLifecycleEntry(
    string Timestamp,
    int Pid,
    string Version,
    string Event,
    string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExitCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? InFlightCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? InFlightTasks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreviousPid = null,
    string Raw = "");

internal sealed record HostLifecycleSnapshot(
    bool Exists,
    int Limit,
    int Total,
    HostLifecycleEntry[] Entries);

/// <summary>
/// Issue #280. Local-only synchronous host lifecycle log at &lt;dataRoot&gt;/host.lifecycle.
/// Records one UTF-8 line per launch, quit-requested, exit and previous-exit-missing event using
/// strictly closed vocabularies. Never logs session contents, user paths, credentials or upstream
/// text, never participates in Journal/task recovery decisions, and never blocks launch or exit.
/// </summary>
internal sealed class HostLifecycleLog
{
    internal const string FileName = "host.lifecycle";
    internal const string TempPrefix = ".host.lifecycle.tmp-";
    internal const int DefaultMaxBytes = 1_048_576; // 1 MiB
    internal const int DefaultTailLimit = 20;
    internal const int MaxTailLimit = 1000;
    internal const int MaxTasksPerLine = 64;

    internal const string EventLaunch = "launch";
    internal const string EventQuitRequested = "quit-requested";
    internal const string EventExit = "exit";
    internal const string EventPreviousExitMissing = "previous-exit-missing";

    internal const string ReasonLaunchUserOpen = "user-open";
    internal const string ReasonLaunchUpdateRestart = "update-restart";
    internal const string ReasonLaunchCrashRestart = "crash-restart";
    internal const string ReasonLaunchLocalDebug = "local-debug";

    internal const string ReasonQuitMenu = "menu";
    internal const string ReasonQuitLastWindowClosed = "last-window-closed";
    internal const string ReasonQuitUpdate = "update";
    internal const string ReasonSignalTerm = "signal:TERM";
    internal const string ReasonSignalInt = "signal:INT";
    internal const string ReasonOsShutdown = "os-shutdown";
    internal const string ReasonApi = "api";

    internal const string ReasonExitNormal = "normal";
    internal const string ReasonExitStartupFailed = "startup-failed";
    internal const string ReasonExitError = "error";
    internal const string ReasonMissingExit = "missing-exit";
    internal const string ReasonUnknown = "unknown";

    internal static readonly IReadOnlySet<string> Events = new HashSet<string>(StringComparer.Ordinal)
    {
        EventLaunch,
        EventQuitRequested,
        EventExit,
        EventPreviousExitMissing
    };

    internal static readonly IReadOnlySet<string> LaunchReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        ReasonLaunchUserOpen,
        ReasonLaunchUpdateRestart,
        ReasonLaunchCrashRestart,
        ReasonLaunchLocalDebug,
        ReasonUnknown
    };

    internal static readonly IReadOnlySet<string> QuitReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        ReasonQuitMenu,
        ReasonQuitLastWindowClosed,
        ReasonQuitUpdate,
        ReasonSignalTerm,
        ReasonSignalInt,
        ReasonOsShutdown,
        ReasonApi,
        ReasonUnknown
    };

    internal static readonly IReadOnlySet<string> ExitReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        ReasonQuitMenu,
        ReasonQuitLastWindowClosed,
        ReasonQuitUpdate,
        ReasonSignalTerm,
        ReasonSignalInt,
        ReasonOsShutdown,
        ReasonApi,
        ReasonExitNormal,
        ReasonExitStartupFailed,
        ReasonExitError,
        ReasonUnknown
    };

    internal static readonly IReadOnlySet<string> MissingExitReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        ReasonMissingExit,
        ReasonUnknown
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string home;
    private readonly string filePath;
    private readonly string version;
    private readonly int pid;
    private readonly int maxBytes;
    private readonly int retainedTargetBytes;
    private readonly TimeProvider clock;
    private readonly Func<bool> allowsWrite;
    private readonly Lock gate = new();

    private Func<IEnumerable<string>>? inFlightTasksProvider;
    private bool launchRecorded;
    private bool quitRequestedRecorded;
    private string? firstQuitReason;
    private bool exitRecorded;

    internal string FilePath => filePath;

    internal HostLifecycleLog(
        string home,
        StorageHealth? storage = null,
        IStorageGate? storageGate = null,
        Func<bool>? allowsWrite = null,
        Func<IEnumerable<string>>? inFlightTasksProvider = null,
        TimeProvider? clock = null,
        string? version = null,
        int? pid = null,
        int maxBytes = DefaultMaxBytes)
    {
        this.home = Path.GetFullPath(home);
        filePath = Path.Combine(this.home, FileName);
        this.version = SanitizeVersion(version ?? typeof(HostLifecycleLog).Assembly.GetName().Version?.ToString(3));
        this.pid = pid is > 0 ? pid.Value : Environment.ProcessId;
        this.maxBytes = Math.Max(512, maxBytes);
        retainedTargetBytes = Math.Max(256, this.maxBytes / 2);
        this.clock = clock ?? TimeProvider.System;
        this.inFlightTasksProvider = inFlightTasksProvider;
        this.allowsWrite = allowsWrite
            ?? (storageGate != null
                ? () => storageGate.AllowsChange
                : storage != null
                    ? () => !storage.Snapshot.AdmissionPaused && storage.Admits(StorageWork.Change)
                    : static () => true);
    }

    internal void BindInFlightTasks(Func<IEnumerable<string>> provider)
    {
        lock (gate) inFlightTasksProvider = provider;
    }

    internal static string NormalizeLaunchReason(string? reason) =>
        reason is not null && LaunchReasons.Contains(reason) ? reason : ReasonUnknown;

    // D-77. macOS sends its own pipe tokens for manual quit and power-off.
    internal static string ShellQuitReason(string? reason) => reason switch
    {
        "quit" or "force_quit" => ReasonQuitMenu,
        "system_power_off" => ReasonOsShutdown,
        _ => NormalizeQuitReason(reason)
    };

    internal static string NormalizeQuitReason(string? reason) =>
        reason is not null && QuitReasons.Contains(reason) ? reason : ReasonUnknown;

    internal static string NormalizeExitReason(string? reason) =>
        reason is not null && ExitReasons.Contains(reason) ? reason : ReasonUnknown;

    internal static string ResolveLaunchReason(string[]? args, string? envReason = null, bool isDevelopment = true)
    {
        if (args is { Length: > 0 })
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.StartsWith("--launch-reason=", StringComparison.Ordinal))
                    return NormalizeLaunchReason(arg["--launch-reason=".Length..]);
                if (string.Equals(arg, "--launch-reason", StringComparison.Ordinal))
                    return NormalizeLaunchReason(i + 1 < args.Length ? args[i + 1] : null);
            }
        }
        var configured = envReason ?? Environment.GetEnvironmentVariable("LONGE_LAUNCH_REASON");
        if (configured != null) return NormalizeLaunchReason(configured);
        return isDevelopment ? ReasonLaunchLocalDebug : ReasonUnknown;
    }

    internal bool RecordLaunch(string? reason)
    {
        lock (gate)
        {
            if (launchRecorded) return false;
            launchRecorded = true;
            var normalized = NormalizeLaunchReason(reason);
            if (!CanWrite()) return false;

            var last = TryReadLastValidEntry();
            if (last is not null && !string.Equals(last.Event, EventExit, StringComparison.Ordinal))
            {
                var missingLine = FormatLine(
                    EventPreviousExitMissing,
                    ReasonMissingExit,
                    previousPid: last.Pid > 0 ? last.Pid : null);
                TryAppendLine(missingLine);
            }

            var launchLine = FormatLine(EventLaunch, normalized);
            return TryAppendLine(launchLine);
        }
    }

    internal bool RecordQuitRequested(string? reason, IEnumerable<string>? explicitTaskIds = null)
    {
        lock (gate)
        {
            if (quitRequestedRecorded) return false;
            quitRequestedRecorded = true;
            var normalized = NormalizeQuitReason(reason);
            firstQuitReason = normalized;
            if (!CanWrite()) return false;

            var tasks = CaptureInFlightTasks(explicitTaskIds);
            var line = FormatLine(
                EventQuitRequested,
                normalized,
                inFlightCount: tasks.Length,
                inFlightTasks: tasks);
            return TryAppendLine(line);
        }
    }

    internal bool RecordExit(int exitCode, string? fallbackReason = null, IEnumerable<string>? explicitTaskIds = null)
    {
        lock (gate)
        {
            if (exitRecorded) return false;
            exitRecorded = true;
            if (!CanWrite()) return false;

            var reason = firstQuitReason
                ?? (fallbackReason != null
                    ? NormalizeExitReason(fallbackReason)
                    : exitCode == 0 ? ReasonExitNormal : ReasonExitError);
            var tasks = CaptureInFlightTasks(explicitTaskIds);
            var line = FormatLine(
                EventExit,
                reason,
                exitCode: exitCode,
                inFlightCount: tasks.Length);
            return TryAppendLine(line);
        }
    }

    internal IDisposable DeferExit(Func<(int ExitCode, string FallbackReason)> resolve) =>
        new ExitRecorder(this, resolve);

    private sealed class ExitRecorder(HostLifecycleLog log, Func<(int ExitCode, string FallbackReason)> resolve) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            var (code, fallback) = resolve();
            log.RecordExit(code, fallback);
        }
    }

    internal HostLifecycleSnapshot ReadRecent(int limit = DefaultTailLimit)
    {
        var take = Math.Clamp(limit, 1, MaxTailLimit);
        lock (gate)
        {
            return ReadRecentFromPath(filePath, take, maxBytes);
        }
    }

    internal static HostLifecycleSnapshot ReadRecentFromPath(string path, int limit = DefaultTailLimit, int maxScanBytes = DefaultMaxBytes)
    {
        var take = Math.Clamp(limit, 1, MaxTailLimit);
        try
        {
            if (!IsSafeExistingRegularFile(path))
                return new HostLifecycleSnapshot(false, take, 0, []);
            var bytes = ReadTailBytes(path, Math.Max(maxScanBytes, DefaultMaxBytes) * 2L);
            if (bytes.Length == 0)
                return new HostLifecycleSnapshot(true, take, 0, []);
            var text = Utf8NoBom.GetString(bytes);
            var parsed = new List<HostLifecycleEntry>();
            foreach (var raw in text.Split('\n'))
            {
                if (TryParseLine(raw, out var entry))
                    parsed.Add(entry);
            }
            var total = parsed.Count;
            var start = Math.Max(0, total - take);
            var slice = parsed.GetRange(start, total - start).ToArray();
            return new HostLifecycleSnapshot(true, take, total, slice);
        }
        catch (Exception ex) when (IsIoOrSecurity(ex))
        {
            return new HostLifecycleSnapshot(false, take, 0, []);
        }
    }

    internal static bool TryParseLine(string rawLine, out HostLifecycleEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(rawLine)) return false;
        var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
        if (line.Length == 0) return false;

        string? timestamp = null;
        int? pid = null;
        string? version = null;
        string? ev = null;
        string? reason = null;
        int? exitCode = null;
        int? inFlightCount = null;
        string[]? inFlightTasks = null;
        int? previousPid = null;

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1) return false;
            var key = token[..eq];
            var value = token[(eq + 1)..];
            switch (key)
            {
                case "timestamp":
                    if (timestamp != null || !DateTimeOffset.TryParse(
                            value, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.RoundtripKind,
                            out _))
                        return false;
                    timestamp = value;
                    break;
                case "pid":
                    if (pid != null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPid) || parsedPid <= 0)
                        return false;
                    pid = parsedPid;
                    break;
                case "version":
                    if (version != null || !IsValidVersionToken(value)) return false;
                    version = value;
                    break;
                case "event":
                    if (ev != null || !Events.Contains(value)) return false;
                    ev = value;
                    break;
                case "reason":
                    if (reason != null) return false;
                    reason = value;
                    break;
                case "exit_code":
                    if (exitCode != null || !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedExit))
                        return false;
                    exitCode = parsedExit;
                    break;
                case "in_flight_count":
                    if (inFlightCount != null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount) || parsedCount < 0)
                        return false;
                    inFlightCount = parsedCount;
                    break;
                case "in_flight_tasks":
                    if (inFlightTasks != null) return false;
                    var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0 || parts.Any(static id => !IsOpaqueTaskId(id))) return false;
                    inFlightTasks = parts;
                    break;
                case "previous_pid":
                    if (previousPid != null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPrev) || parsedPrev <= 0)
                        return false;
                    previousPid = parsedPrev;
                    break;
                default:
                    return false;
            }
        }

        if (timestamp is null || pid is null || version is null || ev is null || reason is null)
            return false;

        if (!IsValidReason(ev, reason)) return false;
        if (ev == EventExit && (exitCode == null || inFlightCount == null)) return false;
        entry = new HostLifecycleEntry(
            timestamp,
            pid.Value,
            version,
            ev,
            reason,
            exitCode,
            inFlightCount,
            inFlightTasks,
            previousPid,
            line);
        return true;
    }

    private bool CanWrite()
    {
        try { return allowsWrite(); }
        catch { return false; }
    }

    private string[] CaptureInFlightTasks(IEnumerable<string>? explicitTaskIds)
    {
        IEnumerable<string>? source = explicitTaskIds;
        if (source is null)
        {
            var provider = inFlightTasksProvider;
            if (provider is null) return [];
            try { source = provider(); }
            catch { return []; }
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in source)
        {
            if (IsOpaqueTaskId(raw)) ids.Add(raw);
        }
        if (ids.Count == 0) return [];
        return [.. ids.Order(StringComparer.Ordinal)];
    }

    private string FormatLine(
        string ev,
        string reason,
        int? exitCode = null,
        int? inFlightCount = null,
        string[]? inFlightTasks = null,
        int? previousPid = null)
    {
        var ts = clock.GetUtcNow().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var sb = new StringBuilder(160);
        sb.Append("timestamp=").Append(ts);
        sb.Append(" pid=").Append(pid.ToString(CultureInfo.InvariantCulture));
        sb.Append(" version=").Append(version);
        sb.Append(" event=").Append(ev);
        sb.Append(" reason=").Append(reason);
        if (previousPid is > 0)
            sb.Append(" previous_pid=").Append(previousPid.Value.ToString(CultureInfo.InvariantCulture));
        if (exitCode.HasValue)
            sb.Append(" exit_code=").Append(exitCode.Value.ToString(CultureInfo.InvariantCulture));
        if (inFlightCount.HasValue)
            sb.Append(" in_flight_count=").Append(inFlightCount.Value.ToString(CultureInfo.InvariantCulture));
        if (inFlightTasks is { Length: > 0 })
        {
            sb.Append(" in_flight_tasks=");
            var limit = Math.Min(inFlightTasks.Length, MaxTasksPerLine);
            for (var i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(inFlightTasks[i]);
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    private HostLifecycleEntry? TryReadLastValidEntry()
    {
        try
        {
            if (!IsSafeExistingRegularFile(filePath)) return null;
            var bytes = ReadTailBytes(filePath, Math.Max(maxBytes, DefaultMaxBytes));
            if (bytes.Length == 0) return null;
            var text = Utf8NoBom.GetString(bytes);
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (TryParseLine(lines[i], out var entry))
                    return entry;
            }
            return null;
        }
        catch (Exception ex) when (IsIoOrSecurity(ex))
        {
            return null;
        }
    }

    private bool TryAppendLine(string line)
    {
        try
        {
            if (!IsSafeDirectory(home)) return false;
            var existingKind = LocalPathProbe.InspectKind(filePath);
            if (existingKind is not null && existingKind != LocalPathEntryKind.RegularFile)
                return false;
            if (existingKind == LocalPathEntryKind.RegularFile && new FileInfo(filePath).LinkTarget != null)
                return false;

            var lineBytes = Utf8NoBom.GetBytes(line);
            if (lineBytes.Length > maxBytes) return false;

            long currentSize = 0;
            var tornTail = false;
            if (existingKind == LocalPathEntryKind.RegularFile)
            {
                var info = new FileInfo(filePath);
                currentSize = info.Length;
                if (currentSize > 0)
                    tornTail = LastByteIsNotNewline(filePath);
            }

            if (!tornTail && currentSize + lineBytes.Length <= maxBytes)
            {
                AppendDirect(filePath, lineBytes);
                return true;
            }

            CompactAndAppend(filePath, lineBytes);
            return true;
        }
        catch (Exception ex) when (IsIoOrSecurity(ex))
        {
            return false;
        }
    }

    private static void AppendDirect(string path, ReadOnlySpan<byte> lineBytes)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.Read
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFileMode;

        using (var stream = new FileStream(path, options))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write(lineBytes);
            stream.Flush(flushToDisk: true);
        }
        TryTightenPrivateMode(path);
    }

    private void CompactAndAppend(string path, byte[] lineBytes)
    {
        var existing = ReadTailBytes(path, Math.Max((long)maxBytes * 2, (long)retainedTargetBytes * 2));
        // Removing a torn suffix alone must not evict complete records.
        var budget = existing.Length <= maxBytes - lineBytes.Length
            ? existing.Length
            : Math.Max(0, retainedTargetBytes - lineBytes.Length);
        var tail = SliceLineAlignedTail(existing, budget);
        var tempPath = Path.Combine(home, TempPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = PrivateFileMode;

            using (var stream = new FileStream(tempPath, options))
            {
                if (tail.Length > 0) stream.Write(tail);
                stream.Write(lineBytes);
                stream.Flush(flushToDisk: true);
            }
            TryTightenPrivateMode(tempPath);
            File.Move(tempPath, path, overwrite: true);
            TryTightenPrivateMode(path);
        }
        finally
        {
            try
            {
                if (LocalPathProbe.InspectKind(tempPath) == LocalPathEntryKind.RegularFile)
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (IsIoOrSecurity(ex)) { }
        }
    }

    private static ReadOnlySpan<byte> SliceLineAlignedTail(byte[] existing, int maxTailBytes)
    {
        if (existing.Length == 0 || maxTailBytes <= 0) return [];
        var start = Math.Max(0, existing.Length - maxTailBytes);
        if (start > 0 && existing[start - 1] != (byte)'\n')
        {
            var nl = Array.IndexOf(existing, (byte)'\n', start);
            if (nl < 0 || nl + 1 >= existing.Length) return [];
            start = nl + 1;
        }
        return existing.AsSpan(start);
    }

    private static bool LastByteIsNotNewline(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0) return false;
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() != '\n';
    }

    private static byte[] ReadTailBytes(string path, long maxReadBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0) return [];
        var toRead = (int)Math.Min(stream.Length, maxReadBytes);
        if (stream.Length > toRead) stream.Seek(-toRead, SeekOrigin.End);
        var buffer = new byte[toRead];
        var read = 0;
        while (read < toRead)
        {
            var n = stream.Read(buffer, read, toRead - read);
            if (n <= 0) break;
            read += n;
        }
        // Only a newline commits a record. Never complete a torn exit on the next append.
        var end = buffer.AsSpan(0, read).LastIndexOf((byte)'\n') + 1;
        return end == buffer.Length ? buffer : buffer[..end];
    }

    private static bool IsSafeDirectory(string path)
    {
        if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.Directory) return false;
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget == null;
    }

    private static bool IsSafeExistingRegularFile(string path)
    {
        if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile) return false;
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget == null;
    }

    private static void TryTightenPrivateMode(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & ~PrivateFileMode) != 0)
                File.SetUnixFileMode(path, PrivateFileMode);
        }
        catch (Exception ex) when (IsIoOrSecurity(ex)) { }
    }

    private static string SanitizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ReasonUnknown;
        var trimmed = raw.Trim();
        return IsValidVersionToken(trimmed) ? trimmed : ReasonUnknown;
    }

    private static bool IsValidVersionToken(string value)
    {
        if (value.Length is 0 or > 32) return false;
        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+'))
                return false;
        }
        return true;
    }

    private static bool IsValidReason(string ev, string reason) => ev switch
    {
        EventLaunch => LaunchReasons.Contains(reason),
        EventQuitRequested => QuitReasons.Contains(reason),
        EventExit => ExitReasons.Contains(reason),
        EventPreviousExitMissing => MissingExitReasons.Contains(reason),
        _ => false
    };

    internal static bool IsOpaqueTaskId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64) return false;
        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or ':' or '.'))
                return false;
        }
        return true;
    }

    private static bool IsIoOrSecurity(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException
            or PlatformNotSupportedException or NotSupportedException or InvalidOperationException;
}

internal sealed class HostLifecycleSignals : IDisposable
{
    private readonly HostLifecycleLog log;
    private readonly Lock gate = new();
    private readonly List<PosixSignalRegistration> registrations = [];
    private readonly ConsoleCancelEventHandler cancelHandler;
    private readonly EventHandler processExitHandler;
    private IHostApplicationLifetime? boundLifetime;
    private CancellationTokenRegistration stoppingRegistration;
    private bool disposed;

    private HostLifecycleSignals(HostLifecycleLog log)
    {
        this.log = log;
        cancelHandler = OnCancelKeyPress;
        processExitHandler = OnProcessExit;
        RegisterPosixSignals();
        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += processExitHandler;
    }

    internal static HostLifecycleSignals Attach(HostLifecycleLog log) => new(log);

    internal void BindApplication(IHostApplicationLifetime lifetime)
    {
        lock (gate)
        {
            if (disposed) return;
            boundLifetime = lifetime;
            // Register after app.StartAsync() as well so that whether the runtime dispatches
            // POSIX signal handlers FIFO or LIFO relative to ConsoleLifetime, our attribution
            // runs before ConsoleLifetime triggers ApplicationStopping.
            RegisterPosixSignals();
            stoppingRegistration = lifetime.ApplicationStopping.Register(() =>
                log.RecordQuitRequested(HostLifecycleLog.ReasonUnknown));
        }
    }

    private void RegisterPosixSignals()
    {
        if (OperatingSystem.IsWindows()) return;
        TryRegister(PosixSignal.SIGTERM, HostLifecycleLog.ReasonSignalTerm);
        TryRegister(PosixSignal.SIGINT, HostLifecycleLog.ReasonSignalInt);
    }

    private void TryRegister(PosixSignal signal, string reason)
    {
        try
        {
            registrations.Add(PosixSignalRegistration.Create(signal, context =>
            {
                log.RecordQuitRequested(reason);
                IHostApplicationLifetime? lifetime;
                lock (gate) lifetime = boundLifetime;
                if (lifetime != null)
                {
                    context.Cancel = true;
                    try { lifetime.StopApplication(); }
                    catch { }
                }
            }));
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or IOException)
        {
            // Signals unavailable in this environment; fallback hooks remain active.
        }
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        log.RecordQuitRequested(HostLifecycleLog.ReasonSignalInt);
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        log.RecordQuitRequested(HostLifecycleLog.ReasonOsShutdown);
        log.RecordExit(Environment.ExitCode);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            boundLifetime = null;
        }
        // A signal callback may itself be waiting for gate while Dispose waits for it.
        stoppingRegistration.Dispose();
        foreach (var reg in registrations)
        {
            try { reg.Dispose(); } catch { }
        }
        registrations.Clear();
        Console.CancelKeyPress -= cancelHandler;
        AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
    }
}
