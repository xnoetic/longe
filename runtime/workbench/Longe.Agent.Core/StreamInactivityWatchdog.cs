// D-108, R-9, #274. Stream inactivity watchdog with reasoning-tier scaling, separate keepalive dead-socket
// detection, whole-stream backstop cap, and local threadpool/event-loop stall attribution.
//
// Two-tier inactivity, keepalive separation, reasoning 4x tier and local stall rearm design adapted from
// yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-inactivity.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-idle-timeout.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/eventLoopLag.ts

namespace Longe.Agent.Core;

public enum StreamTimeoutKind
{
    MainIdle,
    KeepaliveDead,
    AbsoluteCap
}

public sealed record StreamTimeoutResult(
    StreamTimeoutKind Kind,
    TimeSpan Threshold,
    bool LocalStall,
    long LocalStallMs,
    int LocalStallRearms);

/// <summary>
/// Measures how long the local runtime / threadpool was stalled recently using a 500 ms sampler
/// (or deterministic test injections). Prevents blaming healthy model providers when this process
/// was paused by GC, synchronous disk I/O, or laptop lid sleep/wake.
/// </summary>
public sealed class LocalStallMonitor : IDisposable
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan NoiseThreshold = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan RetentionWindow = TimeSpan.FromMinutes(30);

    public static LocalStallMonitor Shared { get; } = new(TimeProvider.System, autoStart: true);

    private readonly record struct StallSample(DateTimeOffset At, double LagMs);

    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly List<StallSample> samples = [];
    private ITimer? ticker;
    private long lastTimestamp;
    private bool disposed;

    public LocalStallMonitor(TimeProvider? timeProvider = null, bool autoStart = false)
    {
        clock = timeProvider ?? TimeProvider.System;
        if (autoStart)
            Start();
    }

    public void Start()
    {
        lock (gate)
        {
            if (disposed || ticker != null)
                return;
            lastTimestamp = clock.GetTimestamp();
            ticker = clock.CreateTimer(OnTick, null, SampleInterval, SampleInterval);
        }
    }

    private void OnTick(object? _)
    {
        TimeSpan elapsed;
        DateTimeOffset now;
        lock (gate)
        {
            if (disposed)
                return;
            var current = clock.GetTimestamp();
            elapsed = clock.GetElapsedTime(lastTimestamp, current);
            lastTimestamp = current;
            now = clock.GetUtcNow();
        }
        SampleElapsed(elapsed, now);
    }

    /// <summary>Processes one timer tick interval and records lateness above NoiseThreshold.</summary>
    public void SampleElapsed(TimeSpan actualElapsed, DateTimeOffset? at = null)
    {
        var lag = actualElapsed - SampleInterval;
        if (lag >= NoiseThreshold)
            RecordStall(lag, at);
    }

    /// <summary>Records a local stall sample (also used directly by deterministic tests).</summary>
    public void RecordStall(TimeSpan lag, DateTimeOffset? at = null)
    {
        if (lag < NoiseThreshold)
            return;

        var now = at ?? clock.GetUtcNow();
        var cutoff = now - RetentionWindow;
        lock (gate)
        {
            if (disposed)
                return;
            samples.Add(new StallSample(now, lag.TotalMilliseconds));
            if (samples.Count > 0 && samples[0].At < cutoff)
            {
                var removeCount = 0;
                while (removeCount < samples.Count && samples[removeCount].At < cutoff)
                    removeCount++;
                if (removeCount > 0)
                    samples.RemoveRange(0, removeCount);
            }
        }
    }

    /// <summary>Total milliseconds this process was blocked since <paramref name="since"/>.</summary>
    public TimeSpan BlockedDurationSince(DateTimeOffset since)
    {
        double totalMs = 0;
        lock (gate)
        {
            for (var i = samples.Count - 1; i >= 0; i--)
            {
                var s = samples[i];
                if (s.At < since)
                    break;
                var spanMs = (s.At - since).TotalMilliseconds;
                if (spanMs > 0)
                    totalMs += Math.Min(s.LagMs, spanMs);
            }
        }
        return TimeSpan.FromMilliseconds(Math.Max(0, totalMs));
    }

    public void Dispose()
    {
        ITimer? toDispose;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            toDispose = ticker;
            ticker = null;
        }
        toDispose?.Dispose();
    }
}

public static class StreamWatchdogPolicy
{
    public const int DefaultLocalStallRearms = 3;

    public static bool IsReasoningRequest(int reasoningEffortCount, string? effort) =>
        reasoningEffortCount > 0 && effort is not ("off" or "none");

    public static TimeSpan ComputeIdleTimeout(TimeSpan baseIdleTimeout, bool isReasoning) =>
        isReasoning
            ? TimeSpan.FromTicks(baseIdleTimeout.Ticks * AgentGuardSettings.ReasoningIdleMultiplier)
            : baseIdleTimeout;

    public static StreamWatchdogOptions FromSettings(
        AgentGuardSettings? settings,
        bool isReasoning,
        TimeProvider? timeProvider = null,
        LocalStallMonitor? stallMonitor = null)
    {
        var norm = (settings ?? AgentGuardSettings.Default).Normalize();
        var baseIdle = TimeSpan.FromSeconds(norm.StreamIdleTimeoutSeconds);
        var main = ComputeIdleTimeout(baseIdle, isReasoning);
        var keepalive = TimeSpan.FromSeconds(norm.EffectiveKeepaliveIdleSeconds);
        var absolute = TimeSpan.FromMinutes(norm.StreamAbsoluteTimeoutMinutes);
        return new StreamWatchdogOptions(
            MainTimeout: main,
            KeepaliveDeadTimeout: keepalive < main ? keepalive : null,
            AbsoluteTimeout: absolute,
            MaxLocalStallRearms: DefaultLocalStallRearms,
            TimeProvider: timeProvider ?? TimeProvider.System,
            StallMonitor: stallMonitor ?? (timeProvider == null || ReferenceEquals(timeProvider, TimeProvider.System)
                ? LocalStallMonitor.Shared
                : new LocalStallMonitor(timeProvider, autoStart: false)));
    }
}

public sealed record StreamWatchdogOptions(
    TimeSpan MainTimeout,
    TimeSpan? KeepaliveDeadTimeout = null,
    TimeSpan? AbsoluteTimeout = null,
    int MaxLocalStallRearms = StreamWatchdogPolicy.DefaultLocalStallRearms,
    TimeProvider? TimeProvider = null,
    LocalStallMonitor? StallMonitor = null);

/// <summary>
/// Two-tier SSE stream inactivity watchdog:
///   1. Main idle timer: reset on real model data frames; NEVER reset by keepalives (comments/pings).
///   2. Keepalive dead-socket timer: armed ONLY after at least one keepalive is seen, refreshed by both
///      keepalives and data frames; fires on total wire silence faster than MainTimeout.
///   3. Absolute backstop timer (default 60 min): armed once at Start(), never reset.
///   4. Local stall attribution: before blaming the provider, checks LocalStallMonitor; if local blocking
///      accounts for >= 50% of the window, rearms up to MaxLocalStallRearms (default 3) times.
/// </summary>
public sealed class StreamInactivityWatchdog : IDisposable
{
    private readonly StreamWatchdogOptions options;
    private readonly TimeProvider clock;
    private readonly LocalStallMonitor stallMonitor;
    private readonly object gate = new();
    private readonly CancellationTokenSource watchdogCts = new();
    private readonly CancellationTokenSource linkedCts;

    private ITimer? mainTimer;
    private ITimer? keepaliveTimer;
    private ITimer? absoluteTimer;

    private DateTimeOffset startedAt;
    private DateTimeOffset mainArmedAt;
    private DateTimeOffset keepaliveArmedAt;
    private bool started;
    private bool sawKeepalive;
    private int localStallRearms;
    private StreamTimeoutResult? fired;
    private bool disposed;

    public StreamInactivityWatchdog(StreamWatchdogOptions options, params CancellationToken[] externalTokens)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        clock = options.TimeProvider ?? TimeProvider.System;
        stallMonitor = options.StallMonitor ?? LocalStallMonitor.Shared;

        var tokens = new CancellationToken[externalTokens.Length + 1];
        externalTokens.CopyTo(tokens, 0);
        tokens[externalTokens.Length] = watchdogCts.Token;
        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(tokens);
    }

    public CancellationToken Token => linkedCts.Token;

    public StreamTimeoutResult? FiredResult
    {
        get { lock (gate) return fired; }
    }

    public int LocalStallRearms
    {
        get { lock (gate) return localStallRearms; }
    }

    public long TotalLocalStallMs
    {
        get
        {
            DateTimeOffset since;
            lock (gate)
            {
                if (!started)
                    return 0;
                since = startedAt;
            }
            return (long)Math.Round(stallMonitor.BlockedDurationSince(since).TotalMilliseconds);
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (disposed || started)
                return;
            started = true;
            startedAt = clock.GetUtcNow();

            if (options.AbsoluteTimeout is { } abs && abs > TimeSpan.Zero)
                absoluteTimer = clock.CreateTimer(OnAbsoluteExpired, null, abs, Timeout.InfiniteTimeSpan);

            ArmMainLocked();
        }
    }

    /// <summary>Called on every real SSE data frame (non-comment, non-ping). Resets main timer.</summary>
    public void OnDataFrame()
    {
        lock (gate)
        {
            if (disposed || fired != null || !started)
                return;
            ArmMainLocked();
            if (sawKeepalive)
                ArmKeepaliveLocked();
        }
    }

    /// <summary>
    /// Called on SSE comment lines (: ...) and ping/keepalive events.
    /// NEVER resets the main idle timer; arms/refreshes the shorter dead-socket keepalive timer.
    /// </summary>
    public void OnKeepalive()
    {
        lock (gate)
        {
            if (disposed || fired != null || !started)
                return;
            sawKeepalive = true;
            ArmKeepaliveLocked();
        }
    }

    private void ArmMainLocked()
    {
        if (options.MainTimeout <= TimeSpan.Zero)
            return;
        mainArmedAt = clock.GetUtcNow();
        if (mainTimer == null)
            mainTimer = clock.CreateTimer(OnMainExpired, null, options.MainTimeout, Timeout.InfiniteTimeSpan);
        else
            mainTimer.Change(options.MainTimeout, Timeout.InfiniteTimeSpan);
    }

    private void ArmKeepaliveLocked()
    {
        if (options.KeepaliveDeadTimeout is not { } ka || ka <= TimeSpan.Zero || ka >= options.MainTimeout)
            return;
        keepaliveArmedAt = clock.GetUtcNow();
        if (keepaliveTimer == null)
            keepaliveTimer = clock.CreateTimer(OnKeepaliveExpired, null, ka, Timeout.InfiniteTimeSpan);
        else
            keepaliveTimer.Change(ka, Timeout.InfiniteTimeSpan);
    }

    private void OnMainExpired(object? _)
    {
        HandleIdleExpiry(isKeepalive: false);
    }

    private void OnKeepaliveExpired(object? _)
    {
        HandleIdleExpiry(isKeepalive: true);
    }

    private void HandleIdleExpiry(bool isKeepalive)
    {
        var shouldCancel = false;
        lock (gate)
        {
            if (disposed || fired != null)
                return;

            var threshold = isKeepalive ? options.KeepaliveDeadTimeout!.Value : options.MainTimeout;
            var armedAt = isKeepalive ? keepaliveArmedAt : mainArmedAt;
            // D-108. Change cannot retract a callback already queued before a frame.
            var remaining = threshold - (clock.GetUtcNow() - armedAt);
            if (remaining > TimeSpan.Zero)
            {
                var timer = isKeepalive ? keepaliveTimer : mainTimer;
                timer?.Change(remaining > threshold ? threshold : remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            var blockedInWindow = stallMonitor.BlockedDurationSince(armedAt);
            var totalBlockedMs = (long)Math.Round(stallMonitor.BlockedDurationSince(startedAt).TotalMilliseconds);

            if (blockedInWindow >= TimeSpan.FromTicks(threshold.Ticks / 2))
            {
                if (localStallRearms < options.MaxLocalStallRearms)
                {
                    localStallRearms++;
                    if (isKeepalive)
                        ArmKeepaliveLocked();
                    else
                        ArmMainLocked();
                    return;
                }

                fired = new StreamTimeoutResult(
                    isKeepalive ? StreamTimeoutKind.KeepaliveDead : StreamTimeoutKind.MainIdle,
                    threshold,
                    LocalStall: true,
                    LocalStallMs: totalBlockedMs,
                    LocalStallRearms: localStallRearms);
            }
            else
            {
                fired = new StreamTimeoutResult(
                    isKeepalive ? StreamTimeoutKind.KeepaliveDead : StreamTimeoutKind.MainIdle,
                    threshold,
                    LocalStall: false,
                    LocalStallMs: totalBlockedMs,
                    LocalStallRearms: localStallRearms);
            }

            StopTimersLocked();
            shouldCancel = true;
        }

        if (shouldCancel)
        {
            try { watchdogCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void OnAbsoluteExpired(object? _)
    {
        var shouldCancel = false;
        lock (gate)
        {
            if (disposed || fired != null)
                return;

            var totalBlockedMs = (long)Math.Round(stallMonitor.BlockedDurationSince(startedAt).TotalMilliseconds);
            fired = new StreamTimeoutResult(
                StreamTimeoutKind.AbsoluteCap,
                options.AbsoluteTimeout ?? TimeSpan.FromMinutes(AgentGuardSettings.DefaultStreamAbsoluteTimeoutMinutes),
                LocalStall: false,
                LocalStallMs: totalBlockedMs,
                LocalStallRearms: localStallRearms);
            StopTimersLocked();
            shouldCancel = true;
        }

        if (shouldCancel)
        {
            try { watchdogCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void StopTimersLocked()
    {
        mainTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        keepaliveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        absoluteTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        ITimer? t1, t2, t3;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            t1 = mainTimer;
            t2 = keepaliveTimer;
            t3 = absoluteTimer;
            mainTimer = keepaliveTimer = absoluteTimer = null;
        }
        t1?.Dispose();
        t2?.Dispose();
        t3?.Dispose();
        linkedCts.Dispose();
        watchdogCts.Dispose();
    }
}
