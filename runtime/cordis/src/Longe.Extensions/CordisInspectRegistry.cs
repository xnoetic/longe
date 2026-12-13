using System.Text.Json.Nodes;
using Cordis;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>Registry and cross-page router behind the read-only inspect tool.</summary>
public sealed class CordisInspectRegistry : IDisposable
{
    private readonly Context _context;
    private readonly Func<TimeSpan> _clientInspectTimeout;
    private readonly Dictionary<string, HostCordisInspectProviderRegistration> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingClientQuery> _pending = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<CordisInspectProviderManifest>? _clientManifest;
    private volatile bool _disposed;

    /// <summary>Create the process-global Host registry bound to its owning context for event emit.</summary>
    /// <param name="context">Owning plugin context.</param>
    /// <param name="clientInspectTimeout">Client 应答时限快照读取（K56/dsh #5409：
    /// <c>clientInspectTimeoutMs</c>，默认 10s）；逐次读取以跟随 volatile 调整，
    /// 超时以 provider-error settle。</param>
    public CordisInspectRegistry(Context context, Func<TimeSpan> clientInspectTimeout)
    {
        _context = context;
        _clientInspectTimeout = clientInspectTimeout;
    }

    /// <summary>Settle 全部 pending 查询为 cancelled；幂等。</summary>
    public void Dispose()
    {
        _disposed = true;
        PendingClientQuery[] pending;
        lock (_pending)
        {
            pending = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var query in pending)
        {
            query.Settle(CordisInspectQueryResolution.Failed(
                "cancelled", $"Client inspect query {query.Provider}.{query.Method.Name} was cancelled"));
            _context.Events.EmitContained("cordis/inspect-query-resolved",
                new JsonObject { ["requestId"] = query.RequestId });
        }
    }

    /// <summary>Register one Host provider.</summary>
    /// <param name="registration">Manifest and local query handler.</param>
    /// <returns>Idempotent disposer.</returns>
    public IDisposable Register(HostCordisInspectProviderRegistration registration)
    {
        var manifest = ValidateManifest(registration.Manifest);
        lock (_providers)
        {
            if (_providers.ContainsKey(manifest.Id))
            {
                throw new InvalidOperationException(
                    $"Host Cordis inspect provider \"{manifest.Id}\" is already registered");
            }

            var stored = registration with { Manifest = manifest };
            _providers[manifest.Id] = stored;
            return new ConditionalDispose(() =>
            {
                lock (_providers)
                {
                    if (_providers.TryGetValue(manifest.Id, out var current) && ReferenceEquals(current, stored))
                    {
                        _providers.Remove(manifest.Id);
                    }
                }
            });
        }
    }

    /// <summary>Replace the mirrored Client provider directory.</summary>
    /// <param name="providers">Complete Client manifest snapshot.</param>
    public void SyncClientManifest(IReadOnlyList<CordisInspectProviderManifest> providers)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<CordisInspectProviderManifest>(providers.Count);
        foreach (var provider in providers)
        {
            var manifest = ValidateManifest(provider);
            if (!ids.Add(manifest.Id))
            {
                throw new ArgumentException(
                    $"Client Cordis inspect manifest repeats provider \"{manifest.Id}\"");
            }

            validated.Add(manifest);
        }

        _clientManifest = validated;
    }

    /// <summary>Return the complete known Host and Client provider directory.</summary>
    /// <returns>Host providers followed by the Client providers.</returns>
    public IReadOnlyList<CordisInspectProviderView> List()
    {
        List<CordisInspectProviderView> views = [];
        lock (_providers)
        {
            foreach (var provider in _providers.Values)
            {
                views.Add(View(CordisInspectPlatform.Host, provider.Manifest));
            }
        }

        foreach (var provider in _clientManifest ?? [])
        {
            views.Add(View(CordisInspectPlatform.Client, provider));
        }

        return views;
    }

    /// <summary>Execute one provider query on its owning platform.</summary>
    /// <param name="platform">Host or Client runtime.</param>
    /// <param name="providerId">Provider selected from <see cref="List"/>.</param>
    /// <param name="methodName">Declared method name.</param>
    /// <param name="input">Optional lossless JSON input.</param>
    /// <param name="agent">Requesting Agent and scope.</param>
    /// <param name="cancellationToken">Tool-call cancellation.</param>
    /// <returns>Provider JSON data.</returns>
    public async ValueTask<JsonNode?> QueryAsync(
        CordisInspectPlatform platform,
        string providerId,
        string methodName,
        JsonNode? input,
        IAgent agent,
        CancellationToken cancellationToken)
    {
        if (platform == CordisInspectPlatform.Host)
        {
            HostCordisInspectProviderRegistration? registration;
            lock (_providers)
            {
                _providers.TryGetValue(providerId, out registration);
            }

            if (registration is null)
            {
                throw InspectErrorCodes.Stamp(
                    new InvalidOperationException(
                        $"Host Cordis inspect provider \"{providerId}\" is not registered"),
                    InspectErrorCodes.ProviderNotFound);
            }

            var method = FindMethod(registration.Manifest, methodName);
            ValidateInput("Host", providerId, method, input);
            cancellationToken.ThrowIfCancellationRequested();
            var data = await registration.Query(
                methodName, input, new HostCordisInspectQueryContext(cancellationToken, agent)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return ValidateOutput("Host", providerId, method, data);
        }

        return await QueryClientAsync(providerId, methodName, input, agent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accept the first valid Client response for a pending query.</summary>
    /// <param name="agent">Agent whose Session owns the query.</param>
    /// <param name="requestId">Pending Client query identity.</param>
    /// <param name="resolution">Client provider result or failure.</param>
    /// <returns>Whether this response settled the still-pending query.</returns>
    public CordisInspectResolveAck ResolveClientQuery(
        IAgent agent, string requestId, CordisInspectQueryResolution resolution)
    {
        CordisInspectQueryResolution validated;
        lock (_pending)
        {
            // Remove 是唯一认领点：归属/Ok/output 校验全部通过才摘除——无效应答不认领，
            // 后续有效应答仍可 settle；两个并发的有效应答只有一个能摘掉（真 ack）。
            if (!_pending.TryGetValue(requestId, out var pending)
                || !ReferenceEquals(pending.Agent, agent))
            {
                return new CordisInspectResolveAck(false);
            }

            // K56：失败应答不认领——只保留首个失败诊断（供超时消息回传），
            // 不阻止其他页面的有效应答。
            if (!resolution.Ok)
            {
                pending.Failure ??= $"{resolution.Reason}: {resolution.Message}";
                return new CordisInspectResolveAck(false);
            }

            try
            {
                validated = CordisInspectQueryResolution.Succeeded(
                    ValidateOutput("Client", pending.Provider, pending.Method, resolution.Data));
            }
            catch (Exception validationFailure)
            {
                pending.Failure ??= validationFailure.Message;
                return new CordisInspectResolveAck(false);
            }

            _pending.Remove(requestId);
            pending.Settle(validated);
        }

        _context.Events.EmitContained("cordis/inspect-query-resolved", new JsonObject { ["requestId"] = requestId });
        return new CordisInspectResolveAck(true);
    }

    private async ValueTask<JsonNode?> QueryClientAsync(
        string providerId,
        string methodName,
        JsonNode? input,
        IAgent agent,
        CancellationToken cancellationToken)
    {
        var provider = _clientManifest?.FirstOrDefault(
            candidate => candidate.Id == providerId);
        if (provider is null)
        {
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException(
                    $"Client Cordis inspect provider \"{providerId}\" is not registered"),
                InspectErrorCodes.ProviderNotFound);
        }

        var method = FindMethod(provider, methodName);
        ValidateInput("Client", providerId, method, input);
        // K56：网关侧在线预检——提供 presence 服务且无活页面时在派发前失败；
        // headless 等无此服务的组合不预检（与上游 gateway === undefined 同构）。
        if (_context.Get<IRemoteClientPresence>() is { HasLiveClient: false })
        {
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException(
                    $"Client inspect query {providerId}.{methodName} has no connected Harness page. "
                    + "Open or reconnect the Harness page, then retry."),
                InspectErrorCodes.ClientUnavailable);
        }

        cancellationToken.ThrowIfCancellationRequested();
        // 重挂后的新表不能再签发上代已使用过的编号。
        var requestId = $"inspect-{Guid.NewGuid():N}";
        var request = new JsonObject
        {
            ["requestId"] = requestId,
            ["agentId"] = agent.Id.Value,
            ["provider"] = providerId,
            ["method"] = methodName,
        };
        if (input is not null)
        {
            request["input"] = input.DeepClone();
        }

        var completion = new TaskCompletionSource<CordisInspectQueryResolution>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pending[requestId] = new PendingClientQuery(
                requestId, agent, providerId, method, completion);
        }

        // K56：caller 取消与应答时限同源分流——取消为 cancelled，时限为
        // provider-error（带首个失败诊断，无失败则提示重连页面）。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = _clientInspectTimeout();
        deadline.CancelAfter(timeout);

        void OnAbort()
        {
            PendingClientQuery? pending;
            string? failure;
            lock (_pending)
            {
                if (!_pending.Remove(requestId, out pending))
                {
                    return;
                }

                failure = pending.Failure;
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                var detail = failure is null
                    ? "Open or reconnect the Harness page, then retry."
                    : $"Client failure: {failure}";
                pending.Settle(CordisInspectQueryResolution.Failed(
                    "provider-error",
                    $"Client inspect query {providerId}.{methodName} timed out after "
                    + $"{(long)timeout.TotalMilliseconds}ms. {detail}"));
            }
            else
            {
                pending.Settle(CordisInspectQueryResolution.Failed(
                    "cancelled", $"Client inspect query {providerId}.{methodName} was cancelled"));
            }

            _context.Events.EmitContained("cordis/inspect-query-resolved", new JsonObject { ["requestId"] = requestId });
        }

        using var registration = deadline.Token.Register(OnAbort);
        if (deadline.IsCancellationRequested)
        {
            OnAbort();
        }
        else
        {
            _context.Events.EmitContained("cordis/inspect-query", request);
        }

        var resolution = await completion.Task.ConfigureAwait(false);
        if (!resolution.Ok)
        {
            var code = resolution.Reason == "cancelled"
                ? InspectErrorCodes.ClientUnavailable
                : InspectErrorCodes.Timeout;
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException($"{providerId}.{methodName}: {resolution.Message}"),
                code);
        }

        return resolution.Data;
    }

    private static CordisInspectProviderView View(
        CordisInspectPlatform platform, CordisInspectProviderManifest manifest)
        => new(platform, manifest.Id, manifest.Description, manifest.Methods.ToArray());

    private static CordisInspectProviderManifest ValidateManifest(CordisInspectProviderManifest manifest)
    {
        if (manifest.Id.Trim().Length == 0)
        {
            throw new ArgumentException("Cordis inspect provider id must not be empty");
        }

        if (manifest.Description.Trim().Length == 0)
        {
            throw new ArgumentException($"Cordis inspect provider \"{manifest.Id}\" needs a description");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var methods = new List<CordisInspectMethodManifest>(manifest.Methods.Count);
        foreach (var method in manifest.Methods)
        {
            if (method.Name.Trim().Length == 0)
            {
                throw new ArgumentException(
                    $"Cordis inspect provider \"{manifest.Id}\" has an empty method name");
            }

            if (!names.Add(method.Name))
            {
                throw new ArgumentException(
                    $"Cordis inspect provider \"{manifest.Id}\" repeats method \"{method.Name}\"");
            }

            if (method.Description.Trim().Length == 0)
            {
                throw new ArgumentException(
                    $"Cordis inspect method {manifest.Id}.{method.Name} needs a description");
            }

            JsonSchemaSubset.AssertSupported(method.InputSchema);
            JsonSchemaSubset.AssertSupported(method.OutputSchema);
            methods.Add(method);
        }

        return manifest with { Methods = methods };
    }

    private static CordisInspectMethodManifest FindMethod(
        CordisInspectProviderManifest manifest, string name)
    {
        var method = manifest.Methods.FirstOrDefault(candidate => candidate.Name == name);
        if (method is null)
        {
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException(
                    $"Cordis inspect provider \"{manifest.Id}\" has no method \"{name}\""),
                InspectErrorCodes.MethodNotFound);
        }

        return method;
    }

    private static void ValidateInput(
        string platform, string provider, CordisInspectMethodManifest method, JsonNode? input)
    {
        var violations = JsonSchemaSubset.ValidateValue(
            method.InputSchema, input ?? new JsonObject(), "input");
        if (violations.Count > 0)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException(
                    $"{platform} Cordis inspect {provider}.{method.Name} rejected input: {string.Join("; ", violations)}"),
                InspectErrorCodes.InvalidInput);
        }
    }

    private static JsonNode? ValidateOutput(
        string platform, string provider, CordisInspectMethodManifest method, JsonNode? data)
    {
        if (!JsonSchemaSubset.IsLosslessJsonValue(data))
        {
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException(
                    $"{platform} Cordis inspect {provider}.{method.Name} returned a non-JSON value"),
                InspectErrorCodes.InvalidOutput);
        }

        var violations = JsonSchemaSubset.ValidateValue(method.OutputSchema, data, "output");
        if (violations.Count > 0)
        {
            throw InspectErrorCodes.Stamp(
                new InvalidOperationException(
                    $"{platform} Cordis inspect {provider}.{method.Name} returned invalid output: {string.Join("; ", violations)}"),
                InspectErrorCodes.InvalidOutput);
        }

        return data;
    }

    private sealed record PendingClientQuery(
        string RequestId,
        IAgent Agent,
        string Provider,
        CordisInspectMethodManifest Method,
        TaskCompletionSource<CordisInspectQueryResolution> Completion)
    {
        /// <summary>首个失败诊断（K56：超时消息回传；失败应答为
        /// <c>reason: message</c>，输出校验错误为异常消息）。</summary>
        public string? Failure { get; set; }

        public void Settle(CordisInspectQueryResolution resolution)
            => Completion.TrySetResult(resolution);
    }

    private sealed class ConditionalDispose(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
