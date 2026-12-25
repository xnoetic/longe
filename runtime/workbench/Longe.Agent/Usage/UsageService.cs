using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-43 / R-8 / R-33. Ported from longe-legacy 7d9f6a6 (src/Longe.Usage.Runtime + UsageHttpApi).
// Multi-account usage runtime backed by Longe's owner-only metadata files + R-8 IDeviceSecret vault
// (ai.longe.workbench.usage) and live ProviderHub route linking.
// Opening history, cold boot, ReadAsync, and metadata-only edits never unlock Keychain or hit network.

internal sealed class ProviderHubRouteSource(ProviderHub hub) : IUsageRouteSource
{
    public event Action<string?>? Changed
    {
        add => hub.Changed += value;
        remove => hub.Changed -= value;
    }

    public UsageRouteEntry[] ListRoutes() => hub.ListUsageRoutes();

    public string ResolveApiKey(string route, string expectedFingerprint, long expectedKeyRevision)
        => hub.ResolveUsageApiKey(route, expectedFingerprint, expectedKeyRevision);
}

internal sealed class UsageService : IAsyncDisposable
{
    internal const string VaultServiceName = "ai.longe.workbench.usage";
    internal const string VaultItemLabel = "Longe · 用量与额度";
    internal const int VaultMaxBytes = 48 * 1024;
    private const string LinkPrefix = "link:";
    private const string LinkAuthMessage = "尚未在模型设置填写密钥，或密钥不可用。";

    internal static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = UsageJsonContext.Default
    };

    private static readonly JsonSerializerOptions StoreJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        TypeInfoResolver = UsageJsonContext.Default
    };

    internal sealed record StoredAccountEntry(UsageAccount Account, string[] SavedFields);
    internal sealed record AccountsFile(int Version, StoredAccountEntry[] Accounts);
    internal sealed record StoredLink(int Version, string Kind, string Route, string? Provider, bool Enabled, UsageAlertSettings Alerts, DateTimeOffset CreatedAt, long Revision);
    internal sealed record LinksFile(int Version, StoredLink[] Links);

    private sealed record QueryIdentity(string Provider, string Kind, string BaseUrl, string Fingerprint, long KeyRevision, long RouteVersion);
    private sealed class LinkedIdentity(QueryIdentity query)
    {
        public QueryIdentity Query { get; } = query;
    }
    private sealed record DerivedAccount(UsageAccount Account, UsageRouteEntry Route, LinkedIdentity Identity);

    private sealed record FetchSubject(
        UsageAccount Account,
        Func<bool> IsCurrent,
        Func<bool> SameCredential,
        Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> CredentialsAsync);

    private readonly string _folder;
    private readonly Func<string, IDeviceSecret> _vault;
    private readonly bool _vaultAvailable;
    private readonly HttpClient? _ownedHttp;
    private readonly Dictionary<string, IUsageProvider> _providers;
    private readonly IUsageRouteSource? _routes;
    private readonly TimeProvider _time;
    private enum ServiceLifecycle { Idle, Running, Disposing, Disposed }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _parallel = new(4, 4);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, UsageAccountState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _nextAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Task Task, long Token)> _inflight = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _activeFetches = [];
    private readonly Dictionary<string, LinkedIdentity> _linkedIdentities = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _routeVersions = new(StringComparer.Ordinal);
    private readonly object _lifecycle = new();
    private long _flightSeq;
    private ServiceLifecycle _lifecycleState = ServiceLifecycle.Idle;
    private Task? _loop;
    private Task? _dispose;

    private bool IsDisposingOrDisposed
    {
        get { lock (_lifecycle) return _lifecycleState is ServiceLifecycle.Disposing or ServiceLifecycle.Disposed; }
    }

    private static string ResolveIdleStatus(UsageAccountState state) =>
        !state.Account.Enabled ? "paused"
        : state.ErrorCode switch
        {
            "auth" => "auth",
            "rate-limited" => "rate-limited",
            not null => "error",
            _ => state.Reading is null ? "never" : "ok",
        };

    private string AccountsPath => Path.Combine(_folder, "accounts.json");
    private string LinksPath => Path.Combine(_folder, "links.json");

    internal UsageService(
        DeskBinding app,
        ProviderHub? hub,
        Func<string, IDeviceSecret>? secrets = null,
        IUsageProviderCatalog? catalog = null,
        IUsageRouteSource? routeSource = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        // D-41. The bundled workbench keeps its accounts beside its provider settings, so a new development
        // signature finds them again. Every other app keeps its own under its own identity.
        _folder = Path.Combine(Wire.Absolute(app.Providers?.Folder ?? app.Store), "usage");
        _time = timeProvider ?? TimeProvider.System;
        IDeviceSecret MakeVault(string accountId)
        {
            var partition = Place(app, _folder, accountId);
            return OperatingSystem.IsLinux()
                ? new LinuxSecretService(partition, VaultServiceName, VaultItemLabel, VaultMaxBytes)
                : new DeviceKeychain(partition, VaultServiceName, VaultMaxBytes);
        }
        _vault = secrets ?? MakeVault;
        _vaultAvailable = secrets is not null ? secrets("probe").Available : MakeVault("probe").Available;
        if (catalog is null)
        {
            _ownedHttp = UsageHttp.CreateClient();
            catalog = new UsageProviderCatalog(_ownedHttp);
        }
        UsageLinkMatcher.ValidateCatalog(catalog.Providers);
        _providers = catalog.Providers.ToDictionary(x => x.Definition.Id, StringComparer.Ordinal);
        _routes = routeSource ?? (hub is not null ? new ProviderHubRouteSource(hub) : null);
        if (_routes is not null) _routes.Changed += OnRoutesChanged;
    }

    internal static string Place(DeskBinding app, string folder, string accountId) => Wire.Digest(new UsagePlacePayload(
        app.Providers is null ? app.Identity : "bundled-workbench",
        folder,
        accountId));

    private void OnRoutesChanged(string? route)
    {
        if (IsDisposingOrDisposed || string.IsNullOrEmpty(route)) return;
        // 同步递增该路由版本，不等待 _gate，避免在途旧请求在刷新前抢先发布。
        _routeVersions.AddOrUpdate(route, 1, static (_, current) => current + 1);
    }

    /// <summary>幂等启动 5 分钟周期轮询。默认立即刷新一次；界面首次打开可传 immediate:false 避免隐藏冷请求。</summary>
    internal void Start(bool immediate = true)
    {
        lock (_lifecycle)
        {
            ThrowIfDisposed();
            if (_lifecycleState == ServiceLifecycle.Running) return;
            _lifecycleState = ServiceLifecycle.Running;
            _loop = Task.Run(() => PollAsync(immediate));
        }
    }

    internal async ValueTask<UsageSnapshot> ReadAsync(CancellationToken cancellation = default)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var accounts = LoadAccounts();
            var (derived, unlinked) = Derive();
            var now = _time.GetUtcNow();
            var states = accounts.Select(x => StateFor(x.Account, now))
                .Concat(derived.Select(x => StateFor(x.Account, now))).ToArray();
            return new(_providers.Values.Select(x => x.Definition).ToArray(), states, BuildAlerts(states), now, unlinked, _vaultAvailable);
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask RefreshAsync(string? id = null, CancellationToken cancellation = default)
    {
        if (id is not null && !IsLinkId(id)) RequireManualId(id);
        List<Task> pending = [];
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var accounts = LoadAccounts();
            var (derived, _) = Derive();
            var subjects = accounts.Select(ManualSubject).Concat(derived.Select(LinkedSubject)).ToList();
            if (id is not null && subjects.All(x => x.Account.Id != id)) throw Failure("not-found");
            foreach (var subject in subjects.Where(x => x.Account.Enabled && (id is null || x.Account.Id == id)))
            {
                var account = subject.Account;
                if (_inflight.TryGetValue(account.Id, out var existing)) { pending.Add(existing.Task); continue; }
                var now = _time.GetUtcNow();
                if (_nextAttempts.TryGetValue(account.Id, out var nextAttempt) && now < nextAttempt) continue;
                _states[account.Id] = StateFor(account, now) with { Status = "refreshing" };
                var flightToken = ++_flightSeq;
                var task = Task.Run(() => FetchAsync(subject, flightToken), CancellationToken.None);
                _inflight[account.Id] = (task, flightToken);
                _activeFetches.Add(task);
                _ = task.ContinueWith(t =>
                {
                    _gate.Wait(CancellationToken.None);
                    try { _activeFetches.Remove(t); }
                    finally { _gate.Release(); }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                pending.Add(task);
            }
        }
        finally { _gate.Release(); }
        // Several callers may share one query. A caller that gives up stops waiting and cancels nobody else's.
        await Task.WhenAll(pending).WaitAsync(cancellation).ConfigureAwait(false);
    }

    internal async ValueTask<UsageAccount> SaveAsync(UsageAccountInput input, string? id = null,
        long? expectedRevision = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (id is not null && IsLinkId(id)) return await SaveLinkAsync(input, id, expectedRevision, cancellation).ConfigureAwait(false);
        var provider = _providers.GetValueOrDefault(input.Provider ?? "") ?? throw Failure("bad-input");
        ValidateInput(input, provider.Definition);
        if ((id is null && expectedRevision is not null) || (id is not null && expectedRevision is not > 0))
            throw Failure("bad-input");
        var accountId = id is null ? Guid.NewGuid().ToString("N") : RequireManualId(id);

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var list = LoadAccounts();
            var existingIndex = list.FindIndex(x => x.Account.Id == accountId);
            var old = existingIndex >= 0 ? list[existingIndex] : null;
            if (id is not null && old is null) throw Failure("not-found");
            if ((id is null && old is not null) || (old is not null && old.Account.Revision != expectedRevision))
                throw Failure("conflict");
            if (id is null && list.Count >= 128) throw Failure("bad-input");
            if (old?.Account.Revision == long.MaxValue) throw Failure("conflict");

            var sameProvider = old is not null && old.Account.Provider == input.Provider;
            var supplied = input.Credentials is null
                ? []
                : input.Credentials.Where(p => !string.IsNullOrWhiteSpace(p.Value))
                    .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            var trimmedEndpoint = string.IsNullOrWhiteSpace(input.Endpoint) ? null : input.Endpoint.Trim();

            string[] savedFields;
            bool secretsChanged;
            bool wroteVault = false;

            if (sameProvider && supplied.Count == 0)
            {
                // 纯元数据编辑：绝不解锁钥匙串，仅核对已有字段清单满足必填要求。
                var knownFields = old!.SavedFields.ToHashSet(StringComparer.Ordinal);
                foreach (var field in provider.Definition.Fields)
                    if (field.Required && !knownFields.Contains(field.Id)) throw Failure("bad-input");
                savedFields = old.SavedFields;
                secretsChanged = false;
            }
            else
            {
                Dictionary<string, string>? previousSecrets = null;
                var merged = new Dictionary<string, string>(StringComparer.Ordinal);
                if (sameProvider)
                {
                    if (!_vaultAvailable) throw new UsageException("no-keychain", "当前环境缺少设备安全存储，无法保存手动账号凭据。");
                    previousSecrets = TryReadVaultSecrets(accountId);
                    if (previousSecrets is not null)
                        foreach (var pair in previousSecrets) merged[pair.Key] = pair.Value;
                }
                foreach (var pair in supplied) merged[pair.Key] = pair.Value;
                ValidateCredentials(merged, provider.Definition);
                if (!_vaultAvailable) throw new UsageException("no-keychain", "当前环境缺少设备安全存储，无法保存手动账号凭据。");

                secretsChanged = previousSecrets is null
                    || previousSecrets.Count != merged.Count
                    || previousSecrets.Any(p => !merged.TryGetValue(p.Key, out var v) || v != p.Value);
                WriteVaultSecrets(accountId, merged);
                wroteVault = true;
                savedFields = merged.Keys.Order(StringComparer.Ordinal).ToArray();
            }

            var account = new UsageAccount(
                accountId,
                (old?.Account.Revision ?? 0) + 1,
                input.Provider!,
                input.Name.Trim(),
                input.Enabled,
                trimmedEndpoint,
                input.Alerts ?? new(),
                old?.Account.CreatedAt ?? _time.GetUtcNow());

            var entry = new StoredAccountEntry(account, savedFields);
            if (existingIndex >= 0) list[existingIndex] = entry;
            else list.Add(entry);

            try
            {
                PersistAccounts(list);
            }
            catch
            {
                if (id is null && wroteVault)
                    try { _vault(accountId).Clear(); } catch { }
                throw;
            }

            var queryChanged = old is null
                || old.Account.Provider != account.Provider
                || old.Account.Endpoint != account.Endpoint
                || secretsChanged;
            if (queryChanged)
            {
                _nextAttempts.Remove(accountId);
                _inflight.Remove(accountId);
            }
            RetainState(accountId, account, queryChanged);
            return account;
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask RemoveAsync(string id, long expectedRevision, CancellationToken cancellation = default)
    {
        if (IsLinkId(id)) throw Failure("bad-input");
        RequireManualId(id);
        if (expectedRevision < 1) throw Failure("bad-input");

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var list = LoadAccounts();
            var index = list.FindIndex(x => x.Account.Id == id);
            if (index < 0) throw Failure("not-found");
            if (list[index].Account.Revision != expectedRevision) throw Failure("conflict");
            list.RemoveAt(index);
            PersistAccounts(list);
            if (_vaultAvailable)
            {
                try { _vault(id).Clear(); }
                catch (DeskError) { }
            }
            _states.Remove(id);
            _nextAttempts.Remove(id);
            _inflight.Remove(id);
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask<UsageAccount> LinkAsync(string route, string provider, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(route) || route.Length > 200 || route.Any(char.IsControl)) throw Failure("bad-input");
        var adapter = _providers.GetValueOrDefault(provider ?? "") ?? throw Failure("bad-input");
        if (!adapter.Definition.ExplicitLink) throw Failure("bad-input");

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var (_, unlinked) = Derive();
            if (unlinked.All(x => x.Route != route)) throw Failure("not-found");
            var source = _routes ?? throw Failure("not-found");
            var info = source.ListRoutes().FirstOrDefault(x => x.Route == route) ?? throw Failure("not-found");
            if (adapter.Definition.SupportsEndpoint) ValidateEndpoint(info.BaseUrl, adapter.Definition);

            var links = LoadLinks();
            var index = links.FindIndex(x => x.Route == route);
            var old = index >= 0 ? links[index] : null;
            if (old?.Provider is not null || old?.Revision == long.MaxValue) throw Failure("conflict");

            var saved = new StoredLink(2, "link", route, adapter.Definition.Id, old?.Enabled ?? true,
                old?.Alerts ?? new(), old?.CreatedAt ?? _time.GetUtcNow(), (old?.Revision ?? 0) + 1);
            if (index >= 0) links[index] = saved;
            else links.Add(saved);
            PersistLinks(links);

            return Derive().Derived.FirstOrDefault(x => x.Account.Id == LinkPrefix + route)?.Account
                ?? throw Failure("not-found");
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask UnlinkAsync(string id, long expectedRevision, CancellationToken cancellation = default)
    {
        if (!IsLinkId(id) || expectedRevision < 1) throw Failure("bad-input");
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var (derived, _) = Derive();
            var current = derived.FirstOrDefault(x => x.Account.Id == id) ?? throw Failure("not-found");
            if (!current.Account.Link!.Explicit) throw Failure("bad-input");

            var links = LoadLinks();
            var index = links.FindIndex(x => x.Route == current.Route.Route);
            if (index < 0 || links[index].Revision != expectedRevision) throw Failure("conflict");
            links.RemoveAt(index);
            PersistLinks(links);
            _states.Remove(id);
            _nextAttempts.Remove(id);
            _inflight.Remove(id);
            _linkedIdentities.Remove(id);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Host /api/usage JSON 协议分发；字段白名单与旧仓 UsageHttpApi 逐项对齐。</summary>
    internal async Task<object> DispatchAsync(JsonElement request, CancellationToken cancellation)
    {
        var operation = JsonText(request, "operation")!;
        JsonFields(request, operation switch
        {
            "state" => ["operation", "activate"],
            "refresh" => ["operation", "id"],
            "remove" => ["operation", "id", "expectedRevision"],
            "save" => ["operation", "id", "expectedRevision", "account"],
            "link" => ["operation", "route", "provider"],
            "unlink" => ["operation", "id", "expectedRevision"],
            _ => throw Failure("bad-input"),
        });

        switch (operation)
        {
            case "state":
                if (request.TryGetProperty("activate", out var activate))
                {
                    if (activate.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Failure("bad-input");
                    if (activate.GetBoolean()) Start(immediate: false);
                }
                return await ReadAsync(cancellation).ConfigureAwait(false);

            case "refresh":
                Start(immediate: false);
                await RefreshAsync(JsonText(request, "id", optional: true), cancellation).ConfigureAwait(false);
                return await ReadAsync(cancellation).ConfigureAwait(false);

            case "remove":
            {
                var removeId = JsonText(request, "id")!;
                if (IsLinkId(removeId)) throw Failure("bad-input");
                await RemoveAsync(removeId, JsonRevision(request) ?? throw Failure("bad-input"), cancellation).ConfigureAwait(false);
                return new UsageOkResponse(true);
            }

            case "link":
                Start(immediate: false);
                return await LinkAsync(JsonText(request, "route")!, JsonText(request, "provider")!, cancellation).ConfigureAwait(false);

            case "unlink":
                await UnlinkAsync(JsonText(request, "id")!, JsonRevision(request) ?? throw Failure("bad-input"), cancellation).ConfigureAwait(false);
                return new UsageOkResponse(true);

            case "save":
            {
                Start(immediate: false);
                var id = JsonText(request, "id", optional: true);
                var linked = id is not null && IsLinkId(id);
                var revision = JsonRevision(request, linked ? 0 : 1);
                if ((id is null) != (revision is null)) throw Failure("bad-input");
                if (!request.TryGetProperty("account", out var account)) throw Failure("bad-input");
                JsonFields(account, ["provider", "name", "enabled", "endpoint", "alerts", "credentials"]);
                var providerId = JsonText(account, "provider")!;
                var name = JsonText(account, "name")!;
                if (!_providers.TryGetValue(providerId, out var adapter)) throw Failure("bad-input");
                var definition = adapter.Definition;
                var endpoint = JsonText(account, "endpoint", optional: true);
                if (endpoint is not null && (!definition.SupportsEndpoint || linked)) throw Failure("bad-input");
                var enabled = true;
                if (account.TryGetProperty("enabled", out var flag))
                {
                    if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Failure("bad-input");
                    enabled = flag.GetBoolean();
                }
                UsageAlertSettings? alerts = null;
                if (account.TryGetProperty("alerts", out var settings))
                {
                    JsonFields(settings, ["warningPercent", "criticalPercent", "balanceWarning"]);
                    alerts = new(
                        JsonNumber(settings, "warningPercent", 20m),
                        JsonNumber(settings, "criticalPercent", 5m),
                        JsonNumber(settings, "balanceWarning", 5m));
                    ValidateAlerts(alerts);
                }
                Dictionary<string, string>? credentials = null;
                if (account.TryGetProperty("credentials", out var secrets))
                {
                    JsonFields(secrets, definition.Fields.Select(f => f.Id).ToArray());
                    credentials = new(StringComparer.Ordinal);
                    foreach (var field in secrets.EnumerateObject())
                    {
                        if (field.Value.ValueKind != JsonValueKind.String) throw Failure("bad-input");
                        credentials.Add(field.Name, field.Value.GetString()!);
                    }
                }
                if (linked && credentials is { Count: > 0 }) throw Failure("bad-input");
                return await SaveAsync(new(providerId, name, enabled, endpoint, alerts, credentials), id, revision, cancellation).ConfigureAwait(false);
            }

            default:
                throw Failure("bad-input");
        }
    }

    private async ValueTask<UsageAccount> SaveLinkAsync(UsageAccountInput input, string id, long? expectedRevision, CancellationToken cancellation)
    {
        if (expectedRevision is null or < 0 || input.Credentials is { Count: > 0 } || input.Endpoint is not null)
            throw Failure("bad-input");
        var alerts = input.Alerts ?? new();
        ValidateAlerts(alerts);
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var (derived, _) = Derive();
            var current = derived.FirstOrDefault(x => x.Account.Id == id) ?? throw Failure("not-found");
            if (current.Account.Provider != input.Provider) throw Failure("bad-input");

            var links = LoadLinks();
            var index = links.FindIndex(x => x.Route == current.Route.Route);
            var old = index >= 0 ? links[index] : null;
            if ((old?.Revision ?? 0) != expectedRevision || old?.Revision == long.MaxValue) throw Failure("conflict");
            var saved = new StoredLink(2, "link", current.Route.Route, old?.Provider, input.Enabled, alerts,
                old?.CreatedAt ?? _time.GetUtcNow(), expectedRevision.Value + 1);
            if (index >= 0) links[index] = saved;
            else links.Add(saved);
            PersistLinks(links);

            var account = current.Account with { Revision = saved.Revision, Enabled = saved.Enabled, Alerts = saved.Alerts, CreatedAt = saved.CreatedAt };
            RetainState(id, account, queryChanged: false);
            return account;
        }
        finally { _gate.Release(); }
    }

    private FetchSubject ManualSubject(StoredAccountEntry stored)
    {
        var account = stored.Account;
        return new(
            account,
            () =>
            {
                var live = LoadAccounts().FirstOrDefault(x => x.Account.Id == account.Id)?.Account;
                return live is not null && live.Revision == account.Revision && live.Enabled;
            },
            // SaveAsync drops the flight itself when the credentials or the endpoint change.
            () => false,
            _ => ValueTask.FromResult(ReadVaultSecrets(account.Id)));
    }

    private FetchSubject LinkedSubject(DerivedAccount derived)
    {
        return new(
            derived.Account,
            () => IsDerivedCurrent(derived),
            () => _linkedIdentities.TryGetValue(derived.Account.Id, out var live) && SameSource(live.Query, derived.Identity.Query),
            _ =>
            {
                if (_routes is null) throw new DeskError("REVOKED");
                var key = _routes.ResolveApiKey(derived.Route.Route, derived.Route.Fingerprint, derived.Route.KeyRevision);
                IReadOnlyDictionary<string, string> creds = new Dictionary<string, string>(StringComparer.Ordinal) { ["apiKey"] = key };
                return ValueTask.FromResult(creds);
            });
    }

    private async Task FetchAsync(FetchSubject subject, long flightToken)
    {
        var account = subject.Account;
        var lifetime = _shutdown;
        var entered = false;
        try
        {
            await _parallel.WaitAsync(lifetime.Token).ConfigureAwait(false);
            entered = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30), _time);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, deadline.Token);
            var attempt = _time.GetUtcNow();
            await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (IsDisposingOrDisposed || !subject.IsCurrent()) return;
                _nextAttempts[account.Id] = attempt.AddSeconds(15);
                if (_states.TryGetValue(account.Id, out var current) && current.Account.Revision == account.Revision)
                    _states[account.Id] = current with { LastAttemptAt = attempt };
            }
            finally { _gate.Release(); }

            UsageReading? reading = null;
            UsageException? failure = null;
            try
            {
                var credentials = await subject.CredentialsAsync(request.Token).ConfigureAwait(false);
                await _gate.WaitAsync(request.Token).ConfigureAwait(false);
                try
                {
                    if (IsDisposingOrDisposed || !subject.IsCurrent()) return;
                }
                finally { _gate.Release(); }
                reading = Normalize(await _providers[account.Provider].FetchAsync(account, credentials, request.Token).ConfigureAwait(false));
                request.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { failure = Failure("network"); }
            catch (DeskError error) when (error.Code == "REVOKED") { return; }
            catch (DeskError error) when (error.Code is "NO_CREDENTIAL" or "KEYCHAIN" or "NO_KEYCHAIN" or "BAD_CREDENTIAL")
            {
                failure = Failure("auth", message: account.Link is not null ? LinkAuthMessage : null);
            }
            catch (UsageException error) { failure = Failure(error.Code, error.RetryAfter); }
            catch (HttpRequestException) { failure = Failure("network"); }
            catch (Exception) { failure = Failure("protocol"); }

            lifetime.Token.ThrowIfCancellationRequested();
            await PublishAsync(subject, flightToken, reading, failure, attempt, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            if (entered) _parallel.Release();
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var replaced = _inflight.TryGetValue(account.Id, out var live) && live.Token != flightToken;
                if (!replaced) _inflight.Remove(account.Id);
                if (!replaced && _states.TryGetValue(account.Id, out var current)
                    && current.Account.Revision == account.Revision && current.Status == "refreshing")
                    _states[account.Id] = current with { Status = ResolveIdleStatus(current) };
            }
            finally { _gate.Release(); }
        }
    }

    private async Task PublishAsync(FetchSubject subject, long flightToken, UsageReading? reading, UsageException? failure,
        DateTimeOffset attempt, CancellationToken cancellation)
    {
        var account = subject.Account;
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (IsDisposingOrDisposed) return;
            var now = _time.GetUtcNow();
            // R-33. The provider limits the key, not the name on the card: an edit that kept the credentials still
            // waits. An answer for credentials that were replaced says nothing about the new ones.
            var ours = _inflight.TryGetValue(account.Id, out var live) && live.Token == flightToken || subject.SameCredential();
            if (failure?.Code == "rate-limited" && ours && _nextAttempts.ContainsKey(account.Id))
                _nextAttempts[account.Id] = now + TimeSpan.FromSeconds(Math.Clamp(failure.RetryAfter?.TotalSeconds ?? 300, 15, 900));
            if (!subject.IsCurrent()) return;
            var state = StateFor(account, now);
            state = failure is null
                ? new(account, reading, "ok", now, attempt, null, null)
                : state with
                {
                    Status = failure.Code is "auth" or "rate-limited" ? failure.Code : "error",
                    LastAttemptAt = attempt,
                    ErrorCode = failure.Code,
                    Error = failure.Message,
                    Stale = state.Reading is not null,
                };
            _states[account.Id] = state;
        }
        finally { _gate.Release(); }
    }

    private async Task PollAsync(bool immediate)
    {
        try
        {
            if (!immediate)
                await Task.Delay(TimeSpan.FromMinutes(5), _time, _shutdown.Token).ConfigureAwait(false);
            while (!_shutdown.IsCancellationRequested)
            {
                // One bad round, such as an unreadable record, must not end the polling.
                try { await RefreshAsync(cancellation: _shutdown.Token).ConfigureAwait(false); }
                catch (Exception) when (!_shutdown.IsCancellationRequested) { }
                await Task.Delay(TimeSpan.FromMinutes(5), _time, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (IsDisposingOrDisposed) { }
    }

    private (List<DerivedAccount> Derived, List<UsageUnlinkedRoute> Unlinked) Derive()
    {
        List<DerivedAccount> derived = [];
        List<UsageUnlinkedRoute> unlinked = [];
        if (_routes is not null)
        {
            var links = LoadLinks().ToDictionary(x => x.Route, StringComparer.Ordinal);
            var explicitAllowed = _providers.Values.Any(p => p.Definition.ExplicitLink);
            foreach (var route in _routes.ListRoutes())
            {
                links.TryGetValue(route.Route, out var stored);
                var provider = ResolveProvider(route, stored, out var baseUrl);
                if (provider is null)
                {
                    if (baseUrl is not null && explicitAllowed)
                        unlinked.Add(new(route.Route, route.DisplayName, route.Kind, baseUrl.Host));
                    continue;
                }
                var definition = provider.Definition;
                var id = LinkPrefix + route.Route;
                var account = new UsageAccount(
                    id, stored?.Revision ?? 0, definition.Id, route.DisplayName, stored?.Enabled ?? true,
                    definition.SupportsEndpoint ? route.BaseUrl : null,
                    stored?.Alerts ?? new(), stored?.CreatedAt ?? _time.GetUtcNow(),
                    new UsageAccountLink(route.Route, route.DisplayName, route.Kind, baseUrl!.Host, stored?.Provider is not null));
                var routeVersion = _routeVersions.GetOrAdd(route.Route, 0);
                var query = new QueryIdentity(definition.Id, route.Kind, route.BaseUrl, route.Fingerprint, route.KeyRevision, routeVersion);
                if (!_linkedIdentities.TryGetValue(id, out var identity) || identity.Query != query)
                {
                    if (identity is null || !SameSource(identity.Query, query)) _nextAttempts.Remove(id);
                    _linkedIdentities[id] = identity = new(query);
                    _inflight.Remove(id);
                    if (_states.TryGetValue(id, out var previous))
                        _states[id] = new(account, null, account.Enabled ? "never" : "paused", null, previous.LastAttemptAt, null, null);
                }
                derived.Add(new(account, route, identity));
            }
        }
        var live = derived.Select(x => x.Account.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _states.Keys.Concat(_linkedIdentities.Keys).Concat(_nextAttempts.Keys).Concat(_inflight.Keys)
            .Where(id => IsLinkId(id) && !live.Contains(id)).Distinct().ToArray())
        {
            _states.Remove(id);
            _nextAttempts.Remove(id);
            _inflight.Remove(id);
            _linkedIdentities.Remove(id);
        }
        return (derived, unlinked);
    }

    // Saving a provider always bumps its version, even for a new name. The key and address decide the rate limit.
    private static bool SameSource(QueryIdentity a, QueryIdentity b) =>
        a.Provider == b.Provider && a.BaseUrl == b.BaseUrl && a.KeyRevision == b.KeyRevision;

    private bool IsDerivedCurrent(DerivedAccount derived)
    {
        if (_routes is null || !_linkedIdentities.TryGetValue(derived.Account.Id, out var identity) || !ReferenceEquals(identity, derived.Identity))
            return false;
        var info = _routes.ListRoutes().FirstOrDefault(x => x.Route == derived.Route.Route);
        if (info is null) return false;
        var stored = LoadLinks().FirstOrDefault(x => x.Route == info.Route);
        var provider = ResolveProvider(info, stored, out _);
        if (provider is null || !(stored?.Enabled ?? true) || (stored?.Revision ?? 0) != derived.Account.Revision)
            return false;
        var live = new QueryIdentity(provider.Definition.Id, info.Kind, info.BaseUrl, info.Fingerprint, info.KeyRevision, _routeVersions.GetOrAdd(info.Route, 0));
        return live == derived.Identity.Query;
    }

    private IUsageProvider? ResolveProvider(UsageRouteEntry info, StoredLink? stored, out Uri? baseUrl)
    {
        baseUrl = null;
        if (!info.HasKey && info.Keyless) return null;
        if (!Uri.TryCreate(info.BaseUrl, UriKind.Absolute, out var parsed) || !UsageLinkMatcher.IsEligible(parsed)) return null;
        baseUrl = parsed;
        return stored?.Provider is { } explicitId ? _providers.GetValueOrDefault(explicitId) : UsageLinkMatcher.Match(_providers.Values, parsed);
    }

    private UsageAccountState StateFor(UsageAccount account, DateTimeOffset now)
    {
        var state = _states.TryGetValue(account.Id, out var cached) && cached.Account.Revision == account.Revision
            ? cached
            : new UsageAccountState(account, null, account.Enabled ? "never" : "paused", null, null, null, null);
        return state with
        {
            Account = account,
            Status = account.Enabled ? state.Status : "paused",
            Stale = state.Reading is not null && (state.ErrorCode is not null || now - state.UpdatedAt > TimeSpan.FromMinutes(15)),
        };
    }

    private void RetainState(string id, UsageAccount saved, bool queryChanged)
    {
        if (!_states.TryGetValue(id, out var cached)) return;
        if (queryChanged || cached.Account.Revision != saved.Revision - 1)
        {
            _states[id] = new(saved, null, saved.Enabled ? "never" : "paused", null, cached.LastAttemptAt, null, null);
            return;
        }
        var updated = cached with { Account = saved };
        var status = !saved.Enabled ? "paused"
            : cached.Status is "paused" or "refreshing" ? ResolveIdleStatus(updated)
            : cached.Status;
        _states[id] = updated with { Status = status };
    }

    private List<StoredAccountEntry> LoadAccounts()
    {
        if (LocalPathProbe.InspectKind(AccountsPath) is null) return [];
        try
        {
            var raw = Wire.Read(AccountsPath, 512 * 1024);
            var file = JsonSerializer.Deserialize(raw, UsageJsonContext.Store.AccountsFile);
            if (file is null || file.Version != 1 || file.Accounts is null) throw Failure("storage");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            List<StoredAccountEntry> result = [];
            foreach (var entry in file.Accounts)
            {
                if (entry is null || entry.Account is null || entry.SavedFields is null) throw Failure("storage");
                RequireManualId(entry.Account.Id);
                if (!seen.Add(entry.Account.Id) || entry.Account.Revision < 1 || entry.Account.Alerts is null || entry.Account.CreatedAt == default)
                    throw Failure("storage");
                if (!_providers.TryGetValue(entry.Account.Provider, out var provider)) throw Failure("storage");
                ValidateInput(new(entry.Account.Provider, entry.Account.Name, entry.Account.Enabled,
                    entry.Account.Endpoint, entry.Account.Alerts), provider.Definition);
                result.Add(entry);
            }
            return result;
        }
        catch (Exception ex) when (ex is UsageException or JsonException or DeskError or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A damaged record is reported, never replaced by an empty one.
            throw Failure("storage");
        }
    }

    private void PersistAccounts(List<StoredAccountEntry> list)
    {
        OwnerOnlyPath.EnsureDirectory(_folder);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new AccountsFile(1, list.ToArray()), UsageJsonContext.Store.AccountsFile);
        Wire.Write(AccountsPath, bytes);
    }

    private List<StoredLink> LoadLinks()
    {
        if (LocalPathProbe.InspectKind(LinksPath) is null) return [];
        try
        {
            var raw = Wire.Read(LinksPath, 256 * 1024);
            var file = JsonSerializer.Deserialize(raw, UsageJsonContext.Store.LinksFile);
            if (file is null || file.Version != 2 || file.Links is null) throw Failure("storage");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            List<StoredLink> result = [];
            foreach (var link in file.Links)
            {
                if (link is null || link.Version != 2 || link.Kind != "link" || string.IsNullOrWhiteSpace(link.Route)
                    || link.Revision < 1 || link.Alerts is null || link.CreatedAt == default || !seen.Add(link.Route))
                    throw Failure("storage");
                if (link.Provider is not null && (!_providers.TryGetValue(link.Provider, out var provider) || !provider.Definition.ExplicitLink))
                    throw Failure("storage");
                ValidateAlerts(link.Alerts);
                result.Add(link);
            }
            return result;
        }
        catch (Exception ex) when (ex is UsageException or JsonException or DeskError or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A damaged record is reported, never replaced by an empty one.
            throw Failure("storage");
        }
    }

    private void PersistLinks(List<StoredLink> links)
    {
        OwnerOnlyPath.EnsureDirectory(_folder);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new LinksFile(2, links.ToArray()), UsageJsonContext.Store.LinksFile);
        Wire.Write(LinksPath, bytes);
    }

    // R-8. Manual credentials are stored only as Base64-encoded UTF-8 JSON inside IDeviceSecret.
    private void WriteVaultSecrets(string accountId, Dictionary<string, string> secrets)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(secrets, UsageJsonContext.Store.DictionaryStringString);
        byte[]? encoded = null;
        try
        {
            encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(jsonBytes));
            if (encoded.Length > VaultMaxBytes) throw Failure("bad-input");
            _vault(accountId).Save(encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
            if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
        }
    }

    private IReadOnlyDictionary<string, string> ReadVaultSecrets(string accountId)
    {
        var encoded = _vault(accountId).Resolve();
        byte[]? jsonBytes = null;
        try
        {
            var base64 = Encoding.ASCII.GetString(encoded);
            jsonBytes = Convert.FromBase64String(base64);
            var map = JsonSerializer.Deserialize(jsonBytes, UsageJsonContext.Store.DictionaryStringString);
            if (map is null) throw new DeskError("KEYCHAIN");
            return new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new DeskError("KEYCHAIN");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
            if (jsonBytes is not null) CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    private Dictionary<string, string>? TryReadVaultSecrets(string accountId)
    {
        try
        {
            return new Dictionary<string, string>(ReadVaultSecrets(accountId), StringComparer.Ordinal);
        }
        catch (DeskError)
        {
            return null;
        }
    }

    private static IReadOnlyList<UsageAlert> BuildAlerts(IEnumerable<UsageAccountState> states)
    {
        var alerts = new List<UsageAlert>();
        foreach (var state in states.Where(x => x.Account.Enabled))
        {
            var id = state.Account.Id;
            if (state.ErrorCode is not null)
                alerts.Add(new(id, state.ErrorCode == "auth" ? "critical" : "warning", state.ErrorCode == "auth" ? "auth" : "error", state.Error!));
            if (state.Stale) alerts.Add(new(id, "info", "stale", "显示的是旧数据，请刷新后查看。"));
            if (state.Reading is not { } reading) continue;
            foreach (var window in reading.Windows)
            {
                if (window.RemainingPercent is not { } remaining || remaining > state.Account.Alerts.WarningPercent) continue;
                alerts.Add(new(id, remaining <= state.Account.Alerts.CriticalPercent ? "critical" : "warning", "quota",
                    $"{window.Label} 剩余 {remaining.ToString("0.##", CultureInfo.InvariantCulture)}%", window.Id));
            }
            foreach (var balance in reading.Balances.Where(x => x.Remaining <= state.Account.Alerts.BalanceWarning))
                alerts.Add(new(id, balance.Remaining <= 0 ? "critical" : "warning", "balance",
                    $"余额 {balance.Remaining.ToString("0.##", CultureInfo.InvariantCulture)} {balance.Currency}"));
        }
        return alerts.OrderBy(x => x.Severity switch { "critical" => 0, "warning" => 1, _ => 2 }).ToArray();
    }

    private static UsageReading Normalize(UsageReading reading)
    {
        if (reading?.Windows is null || reading.Balances is null || reading.Windows.Count > 128 || reading.Balances.Count > 128
            || reading.Windows.Any(x => x is null || string.IsNullOrWhiteSpace(x.Id) || string.IsNullOrWhiteSpace(x.Label))
            || reading.Balances.Any(x => x is null || string.IsNullOrWhiteSpace(x.Currency)))
            throw Failure("protocol");
        return reading with
        {
            Windows = Array.AsReadOnly(reading.Windows.Select(x => x with
            {
                RemainingPercent = x.RemainingPercent is { } value ? Math.Clamp(value, 0m, 100m) : null,
            }).ToArray()),
            Balances = Array.AsReadOnly(reading.Balances.ToArray()),
        };
    }

    internal static bool IsLinkId(string id) => id.StartsWith(LinkPrefix, StringComparison.Ordinal) && id.Length > LinkPrefix.Length;

    private static string RequireManualId(string id) =>
        Guid.TryParseExact(id, "N", out _) && id == id.ToLowerInvariant() ? id : throw Failure("bad-input");

    private static void ValidateInput(UsageAccountInput input, UsageProviderDefinition provider)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 120 || input.Name.Any(char.IsControl))
            throw Failure("bad-input");
        ValidateAlerts(input.Alerts ?? new());
        ValidateEndpoint(input.Endpoint, provider);
        if (input.Credentials is not null)
        {
            if (input.Credentials.Count > provider.Fields.Count) throw Failure("bad-input");
            foreach (var pair in input.Credentials)
                if (!provider.Fields.Any(x => x.Id == pair.Key) || pair.Value is null || pair.Value.Length > 16384
                    || pair.Value.Any(char.IsControl))
                    throw Failure("bad-input");
            if (input.Credentials.Sum(x => (long)x.Value.Length) > 32768) throw Failure("bad-input");
        }
    }

    private static void ValidateAlerts(UsageAlertSettings alerts)
    {
        if (alerts.WarningPercent is < 0 or > 100 || alerts.CriticalPercent < 0
            || alerts.CriticalPercent > alerts.WarningPercent || alerts.BalanceWarning < 0
            || alerts.BalanceWarning > 1_000_000_000m)
            throw Failure("bad-input");
    }

    private static void ValidateEndpoint(string? endpoint, UsageProviderDefinition provider)
    {
        if (endpoint is not null)
        {
            if (!provider.SupportsEndpoint || endpoint.Length > 2048
                || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)
                || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0
                || (parsed.Scheme != "https" && !(parsed.Scheme == "http" && parsed.IsLoopback)))
                throw Failure("bad-input");
        }
        if (provider.SupportsEndpoint && string.IsNullOrWhiteSpace(endpoint)) throw Failure("bad-input");
    }

    private static void ValidateCredentials(Dictionary<string, string> secrets, UsageProviderDefinition provider)
    {
        foreach (var field in provider.Fields)
            if (field.Required && (!secrets.TryGetValue(field.Id, out var value) || string.IsNullOrWhiteSpace(value)))
                throw Failure("bad-input");
        if (secrets.Sum(x => (long)x.Value.Length) > 32768) throw Failure("bad-input");
    }

    private static void JsonFields(JsonElement element, string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Failure("bad-input");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw Failure("bad-input");
    }

    private static string? JsonText(JsonElement element, string name, bool optional = false)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Failure("bad-input");
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return optional ? null : throw Failure("bad-input");
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw Failure("bad-input");
        return value.GetString();
    }

    private static long? JsonRevision(JsonElement element, long minimum = 1)
    {
        if (!element.TryGetProperty("expectedRevision", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < minimum)
            throw Failure("bad-input");
        return number;
    }

    private static decimal JsonNumber(JsonElement element, string name, decimal fallback)
    {
        if (!element.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number)) throw Failure("bad-input");
        return number;
    }

    private static UsageException Failure(string code, TimeSpan? retryAfter = null, string? message = null) => code switch
    {
        "bad-input" => new(code, "账号字段无效。"),
        "not-found" => new(code, "账号不存在。"),
        "conflict" => new(code, "账号已更改，请重新读取后再试。"),
        "auth" => new(code, message ?? "凭据已失效，请更新凭据。"),
        "rate-limited" => new(code, "查询受到限流，请稍后重试。", retryAfter),
        "network" => new(code, "暂时无法连接服务商。"),
        "no-keychain" => new(code, "当前环境缺少设备安全存储，无法保存手动账号凭据。"),
        "storage" => new(code, "本机保存的用量账号记录读不出来，原文件没有改动。"),
        _ => new("protocol", "服务商数据或账号记录无效。"),
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposingOrDisposed, this);

    public ValueTask DisposeAsync()
    {
        Task? loopToAwait;
        TaskCompletionSource? gateTcs;
        Task toAwait;
        lock (_lifecycle)
        {
            if (_dispose is not null) return new(_dispose);
            _lifecycleState = ServiceLifecycle.Disposing;
            loopToAwait = _loop;
            gateTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            toAwait = _dispose = gateTcs.Task;
        }
        _ = DisposeCoreAsync(loopToAwait, gateTcs);
        return new(toAwait);
    }

    private async Task DisposeCoreAsync(Task? loopToAwait, TaskCompletionSource gateTcs)
    {
        try
        {
            if (_routes is not null) _routes.Changed -= OnRoutesChanged;
            await _shutdown.CancelAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            Task[] pending;
            try { pending = [.. _activeFetches, .. loopToAwait is null ? Array.Empty<Task>() : [loopToAwait]]; }
            finally { _gate.Release(); }
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception) { /* Each failure was reported to its caller. Shutdown continues. */ }
            finally
            {
                _states.Clear();
                _nextAttempts.Clear();
                _inflight.Clear();
                _activeFetches.Clear();
                _linkedIdentities.Clear();
                _ownedHttp?.Dispose();
                _shutdown.Dispose();
                lock (_lifecycle) _lifecycleState = ServiceLifecycle.Disposed;
            }
        }
        finally { gateTcs.TrySetResult(); }
    }
}
