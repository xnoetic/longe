// D-108, R-9, #274. Deterministic unit tests and synthetic fault probes for StreamInactivityWatchdog,
// StreamWatchdogPolicy, and LocalStallMonitor using a controllable TimeProvider.
//
// Watchdog behaviors adapted from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-inactivity.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-idle-timeout.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/eventLoopLag.ts

using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

public sealed class StreamWatchdogTests
{
    private sealed class FakeClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<FakeTimer> timers = [];
        private DateTimeOffset utcNow = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() { lock (gate) return utcNow; }
        public override long GetTimestamp() { lock (gate) return utcNow.Ticks; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (gate) timers.Add(timer);
            return timer;
        }

        public Action CaptureCallback(TimeSpan due) =>
            timers.Single(timer => timer.NextFire == utcNow + due).Invoke;

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));
            var target = GetUtcNow() + delta;

            while (true)
            {
                FakeTimer? next = null;
                DateTimeOffset nextDue = default;
                lock (gate)
                {
                    foreach (var t in timers)
                    {
                        if (!t.Disposed && t.NextFire is { } due && due <= target)
                        {
                            if (next == null || due < nextDue)
                            {
                                next = t;
                                nextDue = due;
                            }
                        }
                    }

                    if (next == null)
                    {
                        utcNow = target;
                        return;
                    }

                    utcNow = nextDue;
                    next.ConsumeFire(utcNow);
                }

                next.Invoke();
            }
        }

        private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan period = Timeout.InfiniteTimeSpan;
            internal DateTimeOffset? NextFire;
            internal bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    if (Disposed) return false;
                    this.period = period;
                    NextFire = dueTime == Timeout.InfiniteTimeSpan ? null : clock.utcNow + dueTime;
                    return true;
                }
            }

            internal void ConsumeFire(DateTimeOffset now)
            {
                NextFire = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : now + period;
            }

            internal void Invoke() => callback(state);

            public void Dispose()
            {
                lock (clock.gate)
                {
                    Disposed = true;
                    NextFire = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 30)]
    public void QueuedTimeoutAfterDataFrameHonorsNewDeadline(bool keepalive, int seconds)
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        using var dog = new StreamInactivityWatchdog(
            StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, false, clock, stall));
        dog.Start();
        if (keepalive) dog.OnKeepalive();
        var queued = clock.CaptureCallback(TimeSpan.FromSeconds(seconds));
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        dog.OnDataFrame();
        clock.Advance(TimeSpan.FromSeconds(1));
        queued();
        Assert.False(dog.Token.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        Assert.True(dog.Token.IsCancellationRequested);
    }

    [Fact]
    public void MainIdleTimeout_FiresAt60SecondsAndResetsOnDataFrames()
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
        using var dog = new StreamInactivityWatchdog(opts);
        dog.Start();

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(dog.Token.IsCancellationRequested);

        // Real data frame resets main idle timer.
        dog.OnDataFrame();
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(dog.Token.IsCancellationRequested);

        // One more second reaches 60s of silence -> fires MainIdle.
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(dog.Token.IsCancellationRequested);
        Assert.NotNull(dog.FiredResult);
        Assert.Equal(StreamTimeoutKind.MainIdle, dog.FiredResult!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(60), dog.FiredResult.Threshold);
        Assert.False(dog.FiredResult.LocalStall);
    }

    [Fact]
    public void ContinuousStreamPast15Minutes_DoesNotAbort_Hits60MinuteBackstopOnly()
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
        using var dog = new StreamInactivityWatchdog(opts);
        dog.Start();

        // Stream a frame every 30s for 25 minutes (well past old 15-minute cap).
        for (var i = 0; i < 50; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.False(dog.Token.IsCancellationRequested);
            dog.OnDataFrame();
        }
        Assert.False(dog.Token.IsCancellationRequested);

        // Continue until reaching the 60-minute whole-stream backstop.
        for (var i = 0; i < 70; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            if (dog.Token.IsCancellationRequested) break;
            dog.OnDataFrame();
        }

        Assert.True(dog.Token.IsCancellationRequested);
        Assert.Equal(StreamTimeoutKind.AbsoluteCap, dog.FiredResult!.Kind);
        Assert.Equal(TimeSpan.FromMinutes(60), dog.FiredResult.Threshold);
    }

    [Fact]
    public void ReasoningTier_Uses4xMainIdleTimeout_NonReasoningUses1x()
    {
        Assert.True(StreamWatchdogPolicy.IsReasoningRequest(3, "high"));
        Assert.True(StreamWatchdogPolicy.IsReasoningRequest(2, null));
        Assert.False(StreamWatchdogPolicy.IsReasoningRequest(3, "off"));
        Assert.False(StreamWatchdogPolicy.IsReasoningRequest(3, "none"));
        Assert.False(StreamWatchdogPolicy.IsReasoningRequest(0, "high"));

        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        using var normalDog = new StreamInactivityWatchdog(
            StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall));
        using var reasoningDog = new StreamInactivityWatchdog(
            StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: true, clock, stall));

        normalDog.Start();
        reasoningDog.Start();

        // Advance 120s (between 1x=60s and 4x=240s): non-reasoning fires, reasoning stays alive!
        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.True(normalDog.Token.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(60), normalDog.FiredResult!.Threshold);
        Assert.False(reasoningDog.Token.IsCancellationRequested);

        // Advance another 120s (240s total): reasoning finally fires at 240s.
        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.True(reasoningDog.Token.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(240), reasoningDog.FiredResult!.Threshold);
    }

    [Fact]
    public void KeepaliveOnlyStream_StillTimesOutAtMainThreshold()
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
        using var dog = new StreamInactivityWatchdog(opts);
        dog.Start();

        // Gateway sends ": keepalive" every 15s, but never yields model data.
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            dog.OnKeepalive();
            Assert.False(dog.Token.IsCancellationRequested);
        }

        // At t=60s total without any real data frame, main timer fires even though keepalives arrived!
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.True(dog.Token.IsCancellationRequested);
        Assert.Equal(StreamTimeoutKind.MainIdle, dog.FiredResult!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(60), dog.FiredResult.Threshold);
    }

    [Fact]
    public void KeepaliveFollowedByTotalSilence_TimesOutAtShort30SecondThreshold()
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);
        var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
        using var dog = new StreamInactivityWatchdog(opts);
        dog.Start();

        clock.Advance(TimeSpan.FromSeconds(5));
        dog.OnKeepalive();
        Assert.False(dog.Token.IsCancellationRequested);

        // 29s of total silence -> still alive.
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(dog.Token.IsCancellationRequested);

        // 30s of total silence after keepalive -> dead-socket short timeout fires at t=35s!
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(dog.Token.IsCancellationRequested);
        Assert.Equal(StreamTimeoutKind.KeepaliveDead, dog.FiredResult!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(30), dog.FiredResult.Threshold);
    }

    [Fact]
    public void LocalStallAttribution_RearmsUpTo3TimesAndMarksLocalStallOn4thExpiry()
    {
        var clock = new FakeClock();
        using var stall = new LocalStallMonitor(clock);

        // Noise under 50ms is ignored; >= 50ms is recorded.
        stall.SampleElapsed(TimeSpan.FromMilliseconds(530)); // 30ms lag -> ignored
        Assert.Equal(TimeSpan.Zero, stall.BlockedDurationSince(clock.GetUtcNow().AddMinutes(-1)));

        var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
        using var dog = new StreamInactivityWatchdog(opts);
        dog.Start();

        // 3 windows where local stall occupies >= 50% (45s of 60s) -> rearms 3 times without aborting!
        for (var rearm = 1; rearm <= 3; rearm++)
        {
            clock.Advance(TimeSpan.FromSeconds(50));
            stall.RecordStall(TimeSpan.FromSeconds(45), clock.GetUtcNow());
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.False(dog.Token.IsCancellationRequested);
            Assert.Equal(rearm, dog.LocalStallRearms);
        }

        // 4th window still blocked & silent -> exhausts 3 rearms and fires with LocalStall=true + recorded duration!
        clock.Advance(TimeSpan.FromSeconds(50));
        stall.RecordStall(TimeSpan.FromSeconds(45), clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.True(dog.Token.IsCancellationRequested);
        Assert.NotNull(dog.FiredResult);
        Assert.Equal(StreamTimeoutKind.MainIdle, dog.FiredResult!.Kind);
        Assert.True(dog.FiredResult.LocalStall);
        Assert.Equal(3, dog.FiredResult.LocalStallRearms);
        Assert.True(dog.FiredResult.LocalStallMs >= 180_000);
    }

    // #274 Synthetic Fault Probes: short-circuiting keepalive separation or local-stall rearming MUST fail the probe.
    [Fact]
    public void SyntheticFaultProbes_KeepaliveAndLocalStallAttribution()
    {
        static bool RunKeepaliveProbe(bool keepaliveResetsMainBug)
        {
            var clock = new FakeClock();
            using var stall = new LocalStallMonitor(clock);
            var opts = StreamWatchdogPolicy.FromSettings(AgentGuardSettings.Default, isReasoning: false, clock, stall);
            using var dog = new StreamInactivityWatchdog(opts);
            dog.Start();
            for (var i = 0; i < 4; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(16));
                if (dog.Token.IsCancellationRequested) return true;
                if (keepaliveResetsMainBug) dog.OnDataFrame();
                else dog.OnKeepalive();
            }
            return dog.Token.IsCancellationRequested;
        }

        static bool RunLocalStallProbe(bool injectStallMonitor)
        {
            var clock = new FakeClock();
            using var stall = new LocalStallMonitor(clock);
            using var blindStall = new LocalStallMonitor(clock);
            var opts = StreamWatchdogPolicy.FromSettings(
                AgentGuardSettings.Default, isReasoning: false, clock, injectStallMonitor ? stall : blindStall);
            using var dog = new StreamInactivityWatchdog(opts);
            dog.Start();
            clock.Advance(TimeSpan.FromSeconds(50));
            stall.RecordStall(TimeSpan.FromSeconds(45), clock.GetUtcNow());
            clock.Advance(TimeSpan.FromSeconds(10));
            return !dog.Token.IsCancellationRequested && dog.LocalStallRearms == 1;
        }

        Assert.True(RunKeepaliveProbe(keepaliveResetsMainBug: false));
        Assert.False(RunKeepaliveProbe(keepaliveResetsMainBug: true));

        Assert.True(RunLocalStallProbe(injectStallMonitor: true));
        Assert.False(RunLocalStallProbe(injectStallMonitor: false));
    }
}
