using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// R-105..R-110, Workbench R-73..R-75 (D-141, #425).
/// Pure state-machine matrix &amp; ledger unit tests (zero network/process side effects).
/// </summary>
public sealed class RemoteDaemonPolicyTests
{
    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private static string TempHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "longe-daemon-unit-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(RemoteDaemonListenerState.Disabled, RemoteDaemonListenerState.Starting, true)]
    [InlineData(RemoteDaemonListenerState.Starting, RemoteDaemonListenerState.Listening, true)]
    [InlineData(RemoteDaemonListenerState.Starting, RemoteDaemonListenerState.Faulted, true)]
    [InlineData(RemoteDaemonListenerState.Faulted, RemoteDaemonListenerState.Disabled, true)]
    [InlineData(RemoteDaemonListenerState.Faulted, RemoteDaemonListenerState.Starting, true)]
    [InlineData(RemoteDaemonListenerState.Listening, RemoteDaemonListenerState.Draining, true)]
    [InlineData(RemoteDaemonListenerState.Draining, RemoteDaemonListenerState.Disabled, true)]
    [InlineData(RemoteDaemonListenerState.Disabled, RemoteDaemonListenerState.Listening, false)]
    [InlineData(RemoteDaemonListenerState.Listening, RemoteDaemonListenerState.Disabled, false)]
    [InlineData(RemoteDaemonListenerState.Draining, RemoteDaemonListenerState.Listening, false)]
    [InlineData(RemoteDaemonListenerState.Draining, RemoteDaemonListenerState.Starting, false)]
    public void Listener_state_transition_matrix_is_strict(
        RemoteDaemonListenerState from, RemoteDaemonListenerState to, bool expected)
    {
        Assert.Equal(expected, RemoteDaemonPolicy.IsListenerTransitionValid(from, to));
    }

    [Fact]
    public void Pairing_slot_state_machine_covers_every_state_and_terminal_immutability()
    {
        var pending = new RemotePairingSlotModel(RemotePairingSlotState.Pending, 0, false, null, null, 0);

        // Unauthenticated hello leaves Pending intact with failCount = 0
        var afterBadHello = RemoteDaemonPolicy.PairingHello(pending, helloMacValid: false);
        Assert.Equal(pending, afterBadHello);

        // Finish on Pending is rejected without mutating state
        var (stillPending, outPend) = RemoteDaemonPolicy.PairingFinish(pending, true, true, true, "d1", "dev-1");
        Assert.Equal(RemotePairingSlotState.Pending, stillPending.State);
        Assert.Equal(RemotePairingFinishOutcomeKind.Rejected, outPend.Kind);

        // Cancel & expire from Pending reach terminal states and never reopen
        var cancelled = RemoteDaemonPolicy.PairingCancel(pending);
        Assert.Equal(RemotePairingSlotState.Cancelled, cancelled.State);
        Assert.Equal(cancelled, RemoteDaemonPolicy.PairingHello(cancelled, true));
        Assert.Equal(cancelled, RemoteDaemonPolicy.PairingExpire(cancelled));

        var expired = RemoteDaemonPolicy.PairingExpire(pending);
        Assert.Equal(RemotePairingSlotState.Expired, expired.State);
        Assert.Equal(expired, RemoteDaemonPolicy.PairingCancel(expired));

        // Handshaking -> 3 failures -> FailedClosed
        var hs = RemoteDaemonPolicy.PairingHello(pending, helloMacValid: true);
        Assert.Equal(RemotePairingSlotState.Handshaking, hs.State);
        var (f1, o1) = RemoteDaemonPolicy.PairingFinish(hs, false, true, true, "d", "dev-1");
        Assert.Equal((RemotePairingSlotState.Handshaking, 1, RemotePairingFinishOutcomeKind.Rejected), (f1.State, f1.FailCount, o1.Kind));
        var (f2, o2) = RemoteDaemonPolicy.PairingFinish(f1, true, false, true, "d", "dev-1");
        Assert.Equal((RemotePairingSlotState.Handshaking, 2, RemotePairingFinishOutcomeKind.Rejected), (f2.State, f2.FailCount, o2.Kind));
        var (f3, o3) = RemoteDaemonPolicy.PairingFinish(f2, false, false, true, "d", "dev-1");
        Assert.Equal((RemotePairingSlotState.FailedClosed, 3, RemotePairingFinishOutcomeKind.FailedClosed), (f3.State, f3.FailCount, o3.Kind));
        Assert.Equal(f3, RemoteDaemonPolicy.PairingHello(f3, true));

        // Handshaking -> persisted=false does NOT complete
        var (notPersisted, oNp) = RemoteDaemonPolicy.PairingFinish(hs, true, true, persisted: false, "d-ok", "dev-ok");
        Assert.Equal(RemotePairingSlotState.Handshaking, notPersisted.State);
        Assert.Equal(0, notPersisted.CreatedCount);
        Assert.Equal(RemotePairingFinishOutcomeKind.Rejected, oNp.Kind);

        // Handshaking -> Completed + idempotent same-digest replay + different-digest rejection
        var (done, oDone) = RemoteDaemonPolicy.PairingFinish(hs, true, true, persisted: true, "d-ok", "dev-ok");
        Assert.Equal(RemotePairingSlotState.Completed, done.State);
        Assert.Equal(1, done.CreatedCount);
        Assert.Equal("dev-ok", oDone.DeviceId);

        var (replaySame, oSame) = RemoteDaemonPolicy.PairingFinish(done, true, true, true, "d-ok", "dev-new");
        Assert.Equal(1, replaySame.CreatedCount);
        Assert.Equal(RemotePairingFinishOutcomeKind.Completed, oSame.Kind);
        Assert.Equal("dev-ok", oSame.DeviceId);

        var (replayDiff, oDiff) = RemoteDaemonPolicy.PairingFinish(done, true, true, true, "d-other", "dev-new");
        Assert.Equal(1, replayDiff.CreatedCount);
        Assert.Equal(RemotePairingFinishOutcomeKind.Rejected, oDiff.Kind);

        // RequireConfirm flow
        var hsConfirm = new RemotePairingSlotModel(RemotePairingSlotState.Handshaking, 0, true, null, null, 0);
        var (awaiting, oAwait) = RemoteDaemonPolicy.PairingFinish(hsConfirm, true, true, true, "d-c", "dev-c");
        Assert.Equal(RemotePairingSlotState.AwaitingConfirm, awaiting.State);
        Assert.Equal(RemotePairingFinishOutcomeKind.AwaitingConfirm, oAwait.Kind);
        var (confOk, oConfOk) = RemoteDaemonPolicy.PairingOwnerConfirm(awaiting, approved: true, persisted: true);
        Assert.Equal(RemotePairingSlotState.Completed, confOk.State);
        Assert.Equal(1, confOk.CreatedCount);
        Assert.Equal("dev-c", oConfOk.DeviceId);
        var (confNo, oConfNo) = RemoteDaemonPolicy.PairingOwnerConfirm(awaiting, approved: false, persisted: true);
        Assert.Equal(RemotePairingSlotState.Cancelled, confNo.State);
        Assert.Equal(RemotePairingFinishOutcomeKind.Rejected, oConfNo.Kind);
    }

    [Fact]
    public void Device_ledger_state_machine_forbids_revoked_to_active_and_isolates_siblings()
    {
        IReadOnlyList<RemoteDaemonDeviceModel> devs =
        [
            new("dev-a", 1, RemoteDeviceRole.Operator, RemoteDaemonAccessMode.Full, true, RemoteDeviceLedgerState.Active),
            new("dev-b", 1, RemoteDeviceRole.Viewer, RemoteDaemonAccessMode.Ask, true, RemoteDeviceLedgerState.Active)
        ];

        var updated = RemoteDaemonPolicy.UpdateDevice(devs, "dev-a", RemoteDeviceRole.Viewer, RemoteDaemonAccessMode.Ask, true);
        Assert.Equal(2, updated[0].Gen);
        Assert.Equal(RemoteDeviceLedgerState.Active, updated[0].State);
        Assert.Equal(RemoteDeviceRole.Viewer, updated[0].Role);
        Assert.Equal(1, updated[1].Gen);

        var revoked = RemoteDaemonPolicy.RevokeDevice(updated, "dev-a");
        Assert.Equal(RemoteDeviceLedgerState.Revoked, revoked[0].State);
        Assert.Equal(3, revoked[0].Gen);
        Assert.False(RemoteDaemonPolicy.DeviceLive(revoked, new("dev-a", 2, true)));
        Assert.False(RemoteDaemonPolicy.DeviceLive(revoked, new("dev-a", 3, true)));
        Assert.True(RemoteDaemonPolicy.DeviceLive(revoked, new("dev-b", 1, true)));

        // Revoked -> Active via UpdateDevice is forbidden
        var afterAttempt = RemoteDaemonPolicy.UpdateDevice(revoked, "dev-a", RemoteDeviceRole.Operator, RemoteDaemonAccessMode.Full, true);
        Assert.Equal(RemoteDeviceLedgerState.Revoked, afterAttempt[0].State);
        Assert.Equal(3, afterAttempt[0].Gen);
    }

    [Fact]
    public void Advertise_and_tls_binding_validation_enforces_spec_guards()
    {
        // 0.0.0.0 and wildcard forbidden in advertiseAddress
        Assert.False(RemoteDaemonPolicy.TryParseHostPort("0.0.0.0:17311", allowWildcard: false, out _, out _));
        Assert.False(RemoteDaemonPolicy.TryParseHostPort("[::]:17311", allowWildcard: false, out _, out _));
        Assert.True(RemoteDaemonPolicy.TryParseHostPort("0.0.0.0:17311", allowWildcard: true, out _, out _));
        Assert.True(RemoteDaemonPolicy.TryParseHostPort("192.168.1.20:17311", allowWildcard: false, out var h, out var p));
        Assert.Equal("192.168.1.20", h);
        Assert.Equal(17311, p);

        // Behind TLS proxy refuses non-loopback bind
        var badProxyCfg = RemoteDaemonConfigRecord.Default with
        {
            ListenAddress = "0.0.0.0:17311",
            BehindTlsProxy = true,
            PublicUrl = "https://devpc.example.com"
        };
        var ex = Assert.Throws<HostError>(() => RemoteDaemonStore.ValidateConfig(badProxyCfg, requireActiveChecks: true));
        Assert.Equal("REMOTE_PROXY_NON_LOOPBACK", ex.Code);

        // TLS bindings per mode
        var fp = new string('a', 64);
        Assert.Equal("spki:" + fp, RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, fp, null));
        Assert.Equal("origin:https://devpc.example.com",
            RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Public, null, "https://devpc.example.com"));
        Assert.Equal("origin:https://127.0.0.1:17311",
            RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Untrusted, null, "https://127.0.0.1:17311"));
    }

    [Fact]
    public void Store_imports_v1_revoked_tombstones_readonly_and_preserves_devices_on_disable()
    {
        var home = TempHome();
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
            // Seed remote-access-v1.json with a revoked device
            var v1Store = new RemoteAccessStore(home, clock);
            v1Store.SetEnabled(true, "wss://relay.example.test");
            var v1Dev = v1Store.RegisterPairedDevice("Old Phone", new string('b', 64), 0);
            v1Store.RevokeDevice(v1Dev.DeviceId);
            var v1RawBefore = File.ReadAllText(Path.Combine(home, RemoteAccessStore.FileName));

            var v2Store = new RemoteDaemonStore(home, clock);
            var initial = v2Store.Read();
            Assert.Contains(initial.Devices, d => d.DeviceId == v1Dev.DeviceId && d.ParsedState == RemoteDeviceLedgerState.Revoked);
            Assert.Equal(v1RawBefore, File.ReadAllText(Path.Combine(home, RemoteAccessStore.FileName)));

            // Enable -> pair device A (full) -> advance clock -> pair device B (ask)
            v2Store.SetEnabled(true);
            var devA = v2Store.RegisterPairedDevice("MacBook", "spkiA", new string('1', 64),
                RemoteDeviceRole.Operator, RemoteDaemonAccessMode.Full, RemoteTlsMode.Pinned);
            clock.Advance(TimeSpan.FromMinutes(2));
            var devB = v2Store.RegisterPairedDevice("Phone", "spkiB", new string('2', 64),
                RemoteDeviceRole.Operator, RemoteDaemonAccessMode.Ask, RemoteTlsMode.Untrusted);

            // Follow-up list for devA (everHadFull) includes devB
            var followUp = v2Store.GetFollowUpDevicesAfter(devA.DeviceId);
            Assert.Single(followUp);
            Assert.Equal(devB.DeviceId, followUp[0].DeviceId);

            // Lowering devA to ask still remembers EverHadFullMaxMode!
            v2Store.UpdateDevice(devA.DeviceId, maxMode: RemoteDaemonAccessMode.Ask);
            Assert.Single(v2Store.GetFollowUpDevicesAfter(devA.DeviceId));

            // Disable preserves all paired devices (unlike M13 SetEnabled(false))
            v2Store.SetEnabled(false);
            var afterDisable = v2Store.Read();
            Assert.False(afterDisable.Config.Enabled);
            Assert.Equal(RemoteDeviceLedgerState.Active, afterDisable.Devices.Single(d => d.DeviceId == devA.DeviceId).ParsedState);
            Assert.Equal(RemoteDeviceLedgerState.Active, afterDisable.Devices.Single(d => d.DeviceId == devB.DeviceId).ParsedState);

            // Missing maxMode in JSON fails closed to Ask
            var missingCap = devA with { MaxMode = null };
            Assert.Equal(RemoteDaemonAccessMode.Ask, missingCap.EffectiveMaxMode);
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Store_trips_in_memory_circuit_breaker_on_storage_paused()
    {
        var home = TempHome();
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
            await using var storage = new StorageHealth(home);
            var store = new RemoteDaemonStore(home, clock, storage);
            store.SetEnabled(true);
            var dev = store.RegisterPairedDevice("Laptop", "spki", new string('c', 64),
                RemoteDeviceRole.Operator, RemoteDaemonAccessMode.Full, RemoteTlsMode.Pinned);
            Assert.True(store.IsDeviceLive(dev.DeviceId, 1));

            var tripped = false;
            store.OnCircuitTripped += () => tripped = true;

            // Simulate storage failure (ENOSPC, errno 28)
            Assert.True(storage.Report(new IOException("No space left on device", 28), "remote-daemon"));
            Assert.Throws<HostError>(() => store.UpdateDevice(dev.DeviceId, role: RemoteDeviceRole.Viewer));
            Assert.True(tripped);
            Assert.True(store.IsCircuitOpen);
            Assert.False(store.IsDeviceLive(dev.DeviceId, 1));
        }
        finally { Cleanup(home); }
    }
}
