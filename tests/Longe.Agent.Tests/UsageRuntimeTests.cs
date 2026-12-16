using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-43 / R-8 / R-33 / S-63 / S-65. Multi-account UsageService runtime, R-8 device secret isolation,
// CAS concurrency, cooldown/429 backoff, alerts, and cancellation on disposal.
public sealed class UsageRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("longe-usage-runtime-").FullName;
    private readonly TestClock _clock = new();
    private readonly FakeVaultFactory _vaults = new();

    public void Dispose() => Directory.Delete(_root, true);

    private DeskBinding Binding() => new(
        "ai.longe.workbench@test",
        _root,
        1,
        new string('a', 64),
        ["sessions@1", "agent@1", "models@1"],
        "",
        (action, _) => { action(); return Task.CompletedTask; });

    private UsageService Service(TestProvider? provider = null, bool vaultAvailable = true)
    {
        _vaults.Available = vaultAvailable;
        return new UsageService(Binding(), null, _vaults.Get, new TestCatalog(provider ?? new()), timeProvider: _clock);
    }

    private static UsageAccountInput Input(string secret = "secret-one", string name = "Account") =>
        new("test", name, Credentials: new Dictionary<string, string> { ["token"] = secret });

    [Fact]
    public async Task R8_Accounts_survive_restart_without_plaintext_secrets_or_keychain_reads_on_ReadAsync()
    {
        await using (var service = Service())
        {
            foreach (var secret in new[] { "secret-one", "secret-two", "session_token=with spaces; a=1" })
                await service.SaveAsync(Input(secret));
            // Verify zero plaintext secret bytes exist on disk under usage/
            var disk = File.ReadAllText(Path.Combine(_root, "usage", "accounts.json"));
            Assert.DoesNotContain("secret-one", disk);
            Assert.DoesNotContain("secret-two", disk);
            Assert.DoesNotContain("session_token", disk);

            // ReadAsync never unlocks keychain.
            var beforeResolves = _vaults.ResolveCount;
            var initial = await service.ReadAsync();
            Assert.Equal(beforeResolves, _vaults.ResolveCount);
            Assert.Equal(3, initial.Accounts.Count);
            Assert.DoesNotContain("secret-one", JsonSerializer.Serialize(initial));

            await service.RefreshAsync();
            var snapshot = await service.ReadAsync();
            Assert.Equal([10m, 20m, 30m], snapshot.Accounts.Select(x => x.Reading!.Windows[0].RemainingPercent!.Value).Order());
            Assert.DoesNotContain("secret-one", JsonSerializer.Serialize(snapshot));
        }

        // Reopen: accounts load with "never" status and ZERO keychain unlocks.
        var resolvesBeforeReopen = _vaults.ResolveCount;
        await using var reopened = Service();
        var after = await reopened.ReadAsync();
        Assert.Equal(resolvesBeforeReopen, _vaults.ResolveCount);
        Assert.Equal(3, after.Accounts.Count);
        Assert.All(after.Accounts, x => { Assert.Null(x.Reading); Assert.Equal("never", x.Status); });
    }

    // D-41. A new development signature gives the bundled workbench a new identity and an empty store.
    [Fact]
    public async Task R8_Accounts_of_the_bundled_workbench_outlive_the_development_signer()
    {
        var shared = new ProviderStore(Path.Combine(_root, "shared"), []);
        DeskBinding Signed(string name, bool bundled) => Binding() with
        {
            Identity = "ai.longe.workbench@" + name,
            Store = Directory.CreateDirectory(Path.Combine(_root, name)).FullName,
            Providers = bundled ? shared : null,
        };
        UsageService Open(DeskBinding app) => new(app, null, _vaults.Get, new TestCatalog(new TestProvider()), timeProvider: _clock);

        string id;
        await using (var first = Open(Signed("first", bundled: true))) id = (await first.SaveAsync(Input())).Id;
        await using (var second = Open(Signed("second", bundled: true)))
        {
            Assert.Equal(id, Assert.Single((await second.ReadAsync()).Accounts).Account.Id);
            await second.RefreshAsync(id);
            Assert.Equal("ok", Assert.Single((await second.ReadAsync()).Accounts).Status);
        }
        // An application installed from a file sees neither the record nor the credential.
        await using (var other = Open(Signed("other", bundled: false))) Assert.Empty((await other.ReadAsync()).Accounts);

        string Place(string name, bool bundled) => UsageService.Place(Signed(name, bundled), "/same", id);
        Assert.Equal(Place("first", true), Place("second", true));
        Assert.NotEqual(Place("first", false), Place("second", false));
        Assert.NotEqual(Place("first", true), Place("first", false));
    }

    [Fact]
    public async Task R33_A_damaged_record_is_reported_and_never_replaced()
    {
        await using var service = Service();
        await service.SaveAsync(Input());
        var file = Path.Combine(_root, "usage", "accounts.json");
        var damaged = File.ReadAllText(file)[..^5];
        File.WriteAllText(file, damaged);
        Assert.Equal("storage", (await Assert.ThrowsAsync<UsageException>(() => service.ReadAsync().AsTask())).Code);
        Assert.Equal("storage", (await Assert.ThrowsAsync<UsageException>(() => service.SaveAsync(Input()).AsTask())).Code);
        Assert.Equal(damaged, File.ReadAllText(file));
    }

    [Fact]
    public async Task R33_A_caller_that_gives_up_does_not_cancel_a_shared_query()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestProvider
        {
            Handler = async (_, _, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new UsageReading([new("w", "5小时", 50m)], []);
            }
        };
        await using var service = Service(provider);
        var account = await service.SaveAsync(Input());
        using var leaving = new CancellationTokenSource();
        var first = service.RefreshAsync(account.Id, leaving.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.RefreshAsync().AsTask();
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", Assert.Single((await service.ReadAsync()).Accounts).Status);
    }

    [Fact]
    public async Task R8_Metadata_only_edit_preserves_reading_and_never_unlocks_keychain()
    {
        await using var service = Service();
        var account = await service.SaveAsync(Input());
        await service.RefreshAsync(account.Id);
        var before = Assert.Single((await service.ReadAsync()).Accounts);
        Assert.Equal(10m, before.Reading!.Windows[0].RemainingPercent);

        var resolvesBefore = _vaults.ResolveCount;
        var renamed = await service.SaveAsync(
            new UsageAccountInput("test", "Renamed", Credentials: new Dictionary<string, string>()),
            account.Id, account.Revision);
        Assert.Equal(resolvesBefore, _vaults.ResolveCount);

        var after = Assert.Single((await service.ReadAsync()).Accounts);
        Assert.Equal("Renamed", after.Account.Name);
        Assert.Equal(renamed.Revision, after.Account.Revision);
        Assert.Equal("ok", after.Status);
        Assert.Equal(10m, after.Reading!.Windows[0].RemainingPercent);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    [Fact]
    public async Task R33_Cas_conflict_credential_rotation_and_remove_clears_vault()
    {
        await using var service = Service();
        var account = await service.SaveAsync(Input("secret-one"));
        await service.RefreshAsync(account.Id);
        Assert.NotNull(Assert.Single((await service.ReadAsync()).Accounts).Reading);

        // Stale revision fails with conflict
        var conflict = await Assert.ThrowsAsync<UsageException>(() => service.SaveAsync(Input("", "A"), account.Id, 99).AsTask());
        Assert.Equal("conflict", conflict.Code);

        // Credential rotation discards cached reading
        var rotated = await service.SaveAsync(Input("secret-two"), account.Id, account.Revision);
        var state = Assert.Single((await service.ReadAsync()).Accounts);
        Assert.Equal(rotated.Revision, state.Account.Revision);
        Assert.Null(state.Reading);
        Assert.Equal("never", state.Status);

        // Stale remove fails with conflict; valid remove clears keychain entry
        var badRemove = await Assert.ThrowsAsync<UsageException>(() => service.RemoveAsync(account.Id, account.Revision).AsTask());
        Assert.Equal("conflict", badRemove.Code);

        await service.RemoveAsync(account.Id, rotated.Revision);
        Assert.Empty((await service.ReadAsync()).Accounts);
        Assert.Equal(1, _vaults.ClearCount);
    }

    [Fact]
    public async Task R8_No_keychain_refuses_manual_secret_without_plaintext_fallback()
    {
        await using var service = Service(vaultAvailable: false);
        Assert.False((await service.ReadAsync()).VaultAvailable);
        var noKeychain = await Assert.ThrowsAsync<UsageException>(() => service.SaveAsync(Input("secret-one")).AsTask());
        Assert.Equal("no-keychain", noKeychain.Code);
        Assert.Empty((await service.ReadAsync()).Accounts);
        // Invalid input still fails with bad-input
        var invalid = await Assert.ThrowsAsync<UsageException>(() => service.SaveAsync(Input("")).AsTask());
        Assert.Equal("bad-input", invalid.Code);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("secret")]
    [InlineData("pause")]
    public async Task R33_Old_inflight_fetch_cannot_publish_after_mutation(string operation)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestProvider
        {
            Handler = async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return new UsageReading([new("old", "Old", 1)], []);
            }
        };
        await using var service = Service(provider);
        var account = await service.SaveAsync(Input());
        var refresh = service.RefreshAsync(account.Id).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (operation == "delete") await service.RemoveAsync(account.Id, account.Revision);
        else await service.SaveAsync(Input("secret-two") with { Enabled = operation != "pause" }, account.Id, account.Revision);
        release.SetResult();
        await refresh;
        var states = (await service.ReadAsync()).Accounts;
        if (operation == "delete") Assert.Empty(states);
        else
        {
            Assert.Null(Assert.Single(states).Reading);
            Assert.Equal(operation == "pause" ? "paused" : "never", states[0].Status);
        }
    }

    [Fact]
    public async Task R33_Cooldown_429_backoff_and_parallel_limit_4()
    {
        var fourEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var max = 0;
        var calls = 0;
        var provider = new TestProvider
        {
            Handler = async (account, _, _) =>
            {
                Interlocked.Increment(ref calls);
                var current = Interlocked.Increment(ref active);
                max = Math.Max(max, current);
                if (current == 4) fourEntered.TrySetResult();
                try
                {
                    await release.Task;
                    if (account.Name == "bad") throw new UsageException("auth", "secret-leak");
                    if (account.Name == "limited") throw new UsageException("rate-limited", "429", TimeSpan.FromSeconds(120));
                    return new UsageReading([new("w", "5小时", 0m)], [new("USD", 2m)]);
                }
                finally { Interlocked.Decrement(ref active); }
            }
        };
        await using var service = Service(provider);
        for (var i = 0; i < 6; i++)
            await service.SaveAsync(Input(name: i == 0 ? "bad" : i == 1 ? "limited" : $"Account {i}"));
        var refresh = service.RefreshAsync().AsTask();
        await fourEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, active);
        release.SetResult();
        await refresh;

        Assert.Equal(4, max);
        var snap = await service.ReadAsync();
        var bad = Assert.Single(snap.Accounts, x => x.Account.Name == "bad");
        Assert.Equal("auth", bad.Status);
        Assert.DoesNotContain("secret-leak", bad.Error ?? "");

        // Cooldown prevents immediate re-fetch
        var beforeCalls = calls;
        await service.RefreshAsync();
        Assert.Equal(beforeCalls, calls);

        // Advance 15s: non-limited accounts refresh, 429 account still backed off (120s)
        _clock.Advance(TimeSpan.FromSeconds(15));
        await service.RefreshAsync();
        Assert.Equal(beforeCalls + 5, calls);

        // Advance past 120s: 429 account refreshes too
        _clock.Advance(TimeSpan.FromSeconds(110));
        await service.RefreshAsync();
        Assert.Equal(beforeCalls + 11, calls);

        // Alerts are ordered critical before warning before info
        var severities = snap.Alerts.Select(a => a.Severity).ToArray();
        Assert.Contains("critical", severities);
        Assert.Contains("warning", severities);
        Assert.Equal(severities.OrderBy(s => s switch { "critical" => 0, "warning" => 1, _ => 2 }), severities);

        // Stale alert after >15 minutes
        _clock.Advance(TimeSpan.FromMinutes(16));
        var staleSnap = await service.ReadAsync();
        Assert.Contains(staleSnap.Alerts, a => a.Kind == "stale" && a.Severity == "info");
    }

    [Fact]
    public async Task R33_Dispose_cancels_inflight_and_rejects_further_reads()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestProvider
        {
            Handler = async (_, _, ct) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return new UsageReading([], []);
            }
        };
        var service = Service(provider);
        var acct = await service.SaveAsync(Input());
        var refresh = service.RefreshAsync(acct.Id).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await service.DisposeAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.ReadAsync().AsTask());
    }

    [Fact]
    public async Task R33_Dispatch_validates_whitelist_and_rejects_unknown_fields()
    {
        await using var service = Service();
        using var badOp = JsonDocument.Parse("""{"operation":"delete_all"}""");
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() => service.DispatchAsync(badOp.RootElement, CancellationToken.None))).Code);

        using var extraField = JsonDocument.Parse("""{"operation":"state","unknown":1}""");
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() => service.DispatchAsync(extraField.RootElement, CancellationToken.None))).Code);

        using var removeLink = JsonDocument.Parse("""{"operation":"remove","id":"link:deepseek","expectedRevision":1}""");
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() => service.DispatchAsync(removeLink.RootElement, CancellationToken.None))).Code);
    }

    private sealed class FakeVaultFactory
    {
        private readonly ConcurrentDictionary<string, byte[]> _items = new(StringComparer.Ordinal);
        public bool Available { get; set; } = true;
        public int ResolveCount => Volatile.Read(ref _resolves);
        public int ClearCount => Volatile.Read(ref _clears);
        private int _resolves;
        private int _clears;

        public IDeviceSecret Get(string id) => new Entry(this, id);

        private sealed class Entry(FakeVaultFactory owner, string id) : IDeviceSecret
        {
            public bool Available => owner.Available;

            public void Save(byte[] value)
            {
                if (!Available) throw new DeskError("NO_KEYCHAIN");
                DeviceKeychain.Check(value, UsageService.VaultMaxBytes);
                owner._items[id] = [.. value];
            }

            public byte[] Resolve()
            {
                Interlocked.Increment(ref owner._resolves);
                if (!Available) throw new DeskError("NO_KEYCHAIN");
                if (!owner._items.TryGetValue(id, out var data)) throw new DeskError("NO_CREDENTIAL");
                return [.. data];
            }

            public void Clear()
            {
                Interlocked.Increment(ref owner._clears);
                owner._items.TryRemove(id, out _);
            }
        }
    }

    private sealed class TestCatalog(IUsageProvider provider) : IUsageProviderCatalog
    {
        public IReadOnlyList<IUsageProvider> Providers { get; } = [provider];
    }

    private sealed class TestProvider : IUsageProvider
    {
        private int _index;
        public Func<UsageAccount, IReadOnlyDictionary<string, string>, CancellationToken, ValueTask<UsageReading>>? Handler { get; set; }
        public UsageProviderDefinition Definition { get; } = new(
            "test", "Test", "Test provider",
            [new("token", "Token", "Help")],
            "https://example.test/usage");

        public ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default)
        {
            if (Handler is not null) return Handler(account, credentials, cancellation);
            var n = Interlocked.Increment(ref _index);
            return ValueTask.FromResult(new UsageReading([new("w", "5小时", n * 10m)], []));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
