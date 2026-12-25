using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using Cordis;
using Longe.Subprocess;
using LongePlugins.NativeMcp;

namespace LongePlugins.AgentAcp;

/// <summary>
/// ACP client provider（#585）：经 NDJSON stdio JSON-RPC 驱动支持 ACP 的
/// agent。协议流程：initialize → session/new|session/resume|session/load → session/prompt
/// （流式 session/update）→ session/cancel；session/request_permission
/// 转 <see cref="IExternalAgentApprovalBridge"/>；fs/terminal 最小授权且
/// 限定在会话 cwd 内。
/// </summary>
internal sealed class AcpClientRuntime : IExternalAgentRuntime
{
    private readonly Context? _host;
    private readonly string _id;
    private readonly ISubprocessRuntime _subprocess;
    private readonly IExternalAgentApprovalBridge _approvals;
    private readonly AgentAcpOptions _options;
    private readonly IReadOnlyList<string> _argv;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly Func<IReadOnlyList<AcpReplayMessage>>? _authorizedHistoryProvider;
    private ExternalAgentDescriptor _descriptor;

    public AcpClientRuntime(
        string id,
        string displayName,
        IReadOnlyList<string> argv,
        ISubprocessRuntime subprocess,
        IExternalAgentApprovalBridge approvals,
        AgentAcpOptions options,
        IReadOnlyDictionary<string, string> environment,
        Context? host = null,
        Func<IReadOnlyList<AcpReplayMessage>>? authorizedHistoryProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        _host = host;
        _id = id;
        _argv = argv ?? throw new ArgumentNullException(nameof(argv));
        _subprocess = subprocess ?? throw new ArgumentNullException(nameof(subprocess));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _options = options;
        _environment = environment;
        _authorizedHistoryProvider = authorizedHistoryProvider;
        _descriptor = new ExternalAgentDescriptor
        {
            Id = id,
            DisplayName = displayName,
            Protocol = "acp",
            Status = ExternalAgentStatus.Unknown,
            SupportsSessions = true,
            SupportsResume = true,
            SupportsPermissionForwarding = true,
        };
    }

    /// <inheritdoc />
    public string Id => _id;

    /// <inheritdoc />
    public ExternalAgentDescriptor Describe() => _descriptor;

    /// <inheritdoc />
    public async ValueTask<ExternalAgentDescriptor> DetectAsync(CancellationToken cancellation = default)
    {
        var probe = await ExternalAgentDetection.ProbeAsync(
            _subprocess, _argv[0], _environment, _options.DetectTimeout, cancellation)
            .ConfigureAwait(false);
        _descriptor = _descriptor with
        {
            Status = probe.Available ? ExternalAgentStatus.Available : ExternalAgentStatus.Unavailable,
            Version = probe.Version,
            StatusDetail = probe.Failure,
        };
        return _descriptor;
    }

    /// <inheritdoc />
    public async ValueTask<IExternalAgentSessionHandle> StartSessionAsync(
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
    {
        var (peer, handle) = await SpawnPeerAsync(spec, cancellation).ConfigureAwait(false);
        try
        {
            var initialized = await peer.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = ClientCapabilities(handle.Callbacks),
                ["clientInfo"] = new JsonObject { ["name"] = "longe", ["version"] = "0.1.0" },
            }, cancellation).ConfigureAwait(false);
            handle.CompactGuard.ObserveInitialize(initialized);
            var created = await peer.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = spec.WorkingDirectory,
                ["mcpServers"] = McpServersJson(spec),
            }, cancellation).ConfigureAwait(false);
            handle.ProviderSessionIdValue = created["sessionId"]?.GetValue<string>()
                ?? throw new ExternalAgentsException(
                    ExternalAgentErrorCodes.ProtocolError,
                    "session/new returned no sessionId");
            handle.Callbacks.BindSession(handle.ProviderSessionIdValue);
            return handle;
        }
        catch (Exception primary)
        {
            await CleanupFailedStartAsync(handle, primary).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerSessionId);
        var (peer, handle) = await SpawnPeerAsync(spec, cancellation).ConfigureAwait(false);
        try
        {
            var initialized = await peer.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = ClientCapabilities(handle.Callbacks),
                ["clientInfo"] = new JsonObject { ["name"] = "longe", ["version"] = "0.1.0" },
            }, cancellation).ConfigureAwait(false);
            handle.CompactGuard.ObserveInitialize(initialized);
            var loaded = await peer.RequestAsync(ResumeMethod(initialized), new JsonObject
            {
                ["sessionId"] = providerSessionId,
                ["cwd"] = spec.WorkingDirectory,
                ["mcpServers"] = McpServersJson(spec),
            }, cancellation).ConfigureAwait(false);
            if (loaded is not JsonObject response)
                throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError, "malformed ACP resume response");
            if (response.TryGetPropertyValue("sessionId", out var returned)
                && (returned is not JsonValue value || !value.TryGetValue<string>(out var id)
                    || !string.Equals(id, providerSessionId, StringComparison.Ordinal)))
                throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError, "ACP resume changed the requested session identity");
            handle.ProviderSessionIdValue = providerSessionId;
            handle.Callbacks.BindSession(handle.ProviderSessionIdValue);
            return handle;
        }
        catch (Exception primary)
        {
            await CleanupFailedStartAsync(handle, primary).ConfigureAwait(false);
            throw;
        }
    }

    private static string ResumeMethod(JsonNode initialized)
    {
        static ExternalAgentsException Malformed() => new(
            ExternalAgentErrorCodes.ProtocolError, "malformed ACP resume capabilities");
        if (initialized is not JsonObject reply || reply["agentCapabilities"] is not JsonObject capabilities)
            throw Malformed();
        var supportsLoad = false;
        if (capabilities.TryGetPropertyValue("loadSession", out var load))
        {
            if (load is not JsonValue value || !value.TryGetValue<bool>(out supportsLoad)) throw Malformed();
        }
        var supportsResume = false;
        if (capabilities.TryGetPropertyValue("sessionCapabilities", out var sessions))
        {
            if (sessions is not JsonObject sessionCapabilities) throw Malformed();
            if (sessionCapabilities.TryGetPropertyValue("resume", out var resume))
            {
                if (resume is not JsonObject) throw Malformed();
                supportsResume = true;
            }
        }
        if (supportsResume) return "session/resume";
        if (supportsLoad) return "session/load";
        throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError,
            "ACP agent does not advertise session resume or load support");
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExternalAgentUpdate> PromptAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var handle = (AcpSessionHandle)session;
        if (handle.Peer.IsDead)
        {
            throw new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead, "acp peer is dead");
        }

        // R-54 (#231). Proactive 90% window guard before sending the next user turn.
        // Never forges a user chat bubble; emits honest adapter maintenance status trace (#63).
        var outgoingPrompt = prompt;
        var compactDecision = handle.CompactGuard.Decide();
        if (compactDecision.Kind != AcpCompactActionKind.None)
        {
            AcpMaintenanceTrace? trace = null;
            if (compactDecision.Kind == AcpCompactActionKind.SendCommand && compactDecision.Command is { } cmd)
            {
                try
                {
                    await handle.Peer.RequestAsync("session/prompt", new JsonObject
                    {
                        ["sessionId"] = handle.ProviderSessionId,
                        ["prompt"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = cmd,
                        }),
                    }, cancellation).ConfigureAwait(false);
                    // Swallow maintenance command updates so they never leak into the next user turn's reply buffer.
                    handle.ClearBuffer();
                    trace = handle.CompactGuard.RecordCommandExecuted(cmd, compactDecision.UsedTokens, compactDecision.WindowTokens);
                }
                catch (Exception ex) when (ex is ExternalAgentsException or IOException or InvalidOperationException)
                {
                    compactDecision = handle.CompactGuard.Decide(preferRebuild: true);
                }
            }

            if (trace is null && compactDecision.Kind == AcpCompactActionKind.RebuildSession)
            {
                var authorized = _authorizedHistoryProvider?.Invoke() ?? [];
                var replay = AcpReplayBudget.Build(
                    "",
                    authorized,
                    prompt,
                    new AcpReplayBudgetConfig(
                        ContextWindowTokens: _options.ContextWindowTokens,
                        MaxUtf8Bytes: _options.MaxReplayUtf8Bytes));
                outgoingPrompt = replay.Prompt;
                await RebuildPeerSessionAsync(handle, cancellation).ConfigureAwait(false);
                trace = handle.CompactGuard.RecordSessionRebuilt(replay, compactDecision.UsedTokens, compactDecision.WindowTokens);
            }

            if (trace is not null)
            {
                yield return new ExternalAgentUpdate
                {
                    Kind = ExternalAgentUpdateKind.Status,
                    Payload = AcpCompactGuard.ToStatusPayload(trace),
                };
            }
        }

        var updates = System.Threading.Channels.Channel.CreateUnbounded<ExternalAgentUpdate>();
        foreach (var buffered in handle.BeginPrompt(updates.Writer))
        {
            yield return buffered;
        }
        handle.Harvester.BeginTurn();
        string stopReason;
        try
        {
            var request = handle.Peer.RequestAsync("session/prompt", new JsonObject
            {
                ["sessionId"] = handle.ProviderSessionId,
                ["prompt"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = outgoingPrompt,
                }),
            }, cancellation).AsTask();
            while (true)
            {
                var readTask = updates.Reader.WaitToReadAsync(cancellation).AsTask();
                var completed = await Task.WhenAny(readTask, request).ConfigureAwait(false);
                if (completed == request)
                {
                    var result = await request.ConfigureAwait(false);
                    stopReason = result["stopReason"]?.GetValue<string>() ?? "end_turn";
                    while (updates.Reader.TryRead(out var buffered))
                    {
                        yield return buffered;
                    }

                    break;
                }

                if (!await readTask.ConfigureAwait(false))
                {
                    await request.ConfigureAwait(false);
                    throw new ExternalAgentsException(
                        ExternalAgentErrorCodes.ProtocolError,
                        "update channel closed before prompt response");
                }

                while (updates.Reader.TryRead(out var update))
                {
                    yield return update;
                }
            }
        }
        finally
        {
            handle.Harvester.EndTurn();
            handle.EndPrompt(updates.Writer);
        }
    }

    /// <inheritdoc />
    public async ValueTask CancelAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (AcpSessionHandle)session;
        try
        {
            await handle.Peer.NotifyAsync("session/cancel", new JsonObject
            {
                ["sessionId"] = handle.ProviderSessionId,
            }, cancellation).ConfigureAwait(false);
        }
        catch (Exception primary)
        {
            try { handle.LastHarvestReport = await handle.Harvester.HarvestAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception harvest) { primary.Data["AcpHarvestFailure"] = harvest; }
            try { await handle.Callbacks.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { primary.Data["AcpCleanupFailure"] = cleanup; }
            throw;
        }
        handle.LastHarvestReport = await handle.Harvester.HarvestAsync(cancellation).ConfigureAwait(false);
        await handle.Callbacks.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask CloseSessionAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (AcpSessionHandle)session;
        Exception? primary = null;
        try { handle.Harvester.Dispose(); } catch (Exception failure) { primary = failure; }
        try { await handle.Callbacks.DisposeAsync().ConfigureAwait(false); }
        catch (Exception failure) { primary ??= failure; }
        try { await handle.Peer.DisposeAsync().ConfigureAwait(false); await handle.ExitCleanup.ConfigureAwait(false); }
        catch (Exception cleanup) { if (primary is null) throw; primary.Data["AcpCleanupFailure"] = cleanup; }
        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
    }

    private async ValueTask RebuildPeerSessionAsync(AcpSessionHandle target, CancellationToken cancellation)
    {
        var oldPeer = target.Peer;
        var oldExit = target.ExitCleanup;
        var oldHarvester = target.Harvester;
        var (newPeer, fresh) = await SpawnPeerAsync(target.Spec, cancellation, target).ConfigureAwait(false);
        try
        {
            var initialized = await newPeer.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = ClientCapabilities(fresh.Callbacks),
                ["clientInfo"] = new JsonObject { ["name"] = "longe", ["version"] = "0.1.0" },
            }, cancellation).ConfigureAwait(false);
            target.CompactGuard.ObserveInitialize(initialized);
            var created = await newPeer.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = target.Spec.WorkingDirectory,
                ["mcpServers"] = McpServersJson(target.Spec),
            }, cancellation).ConfigureAwait(false);
            var newId = created["sessionId"]?.GetValue<string>()
                ?? throw new ExternalAgentsException(
                    ExternalAgentErrorCodes.ProtocolError,
                    "session/new returned no sessionId during rebuild");
            var oldCallbacks = target.Callbacks;
            target.SetPeer(newPeer);
            target.ExitCleanup = fresh.ExitCleanup;
            target.SwapHarvester(fresh.Harvester);
            target.SwapCallbacks(fresh.Callbacks);
            target.ProviderSessionIdValue = newId;
            target.Callbacks.BindSession(newId);
            oldHarvester.Dispose();
            try { await oldPeer.DisposeAsync().ConfigureAwait(false); await oldExit.ConfigureAwait(false); }
            catch { }
            try { await oldCallbacks.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
        catch (Exception primary)
        {
            fresh.Harvester.Dispose();
            await CleanupFailedStartAsync(fresh, primary).ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask CleanupFailedStartAsync(AcpSessionHandle handle, Exception primary)
    {
        try { await handle.Callbacks.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) { primary.Data["AcpCleanupFailure"] = cleanup; }
        try { await handle.Peer.DisposeAsync().ConfigureAwait(false); await handle.ExitCleanup.ConfigureAwait(false); }
        catch (Exception cleanup) { primary.Data["AcpPeerCleanupFailure"] = cleanup; }
    }

    private async ValueTask<(NdjsonPeer, AcpSessionHandle)> SpawnPeerAsync(
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation,
        AcpSessionHandle? notifyTarget = null)
    {
        var environment = ExternalAgentEnvironment.Build(
            _options.ExtraEnvironment,
            _options.ExtraEnvironmentAllowlist);
        var spawn = new SubprocessSpawnSpec(
            _argv,
            spec.WorkingDirectory,
            new SubprocessStdio(
                SubprocessStdinMode.Pipe,
                SubprocessOutputMode.Pipe,
                SubprocessOutputMode.Collect(64 * 1024)),
            graceMs: 2000,
            cancellation: cancellation,
            environment: environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
            inheritScrubbedEnvironment: false);
        var callbacks = new AcpHostCallbacks(_host, spec, _approvals, _id);
        var redactor = new NativeMcpConfiguration(spec);
        ISubprocessHandle? process = null;
        try
        {
            process = _subprocess.Spawn(spawn);
            var handle = new AcpSessionHandle(null!, spec, callbacks,
                new AcpTurnProcessHarvester(process.ProcessId, _options.HarvestGracePeriod),
                new AcpCompactGuard(_options.ContextWindowTokens));
            var sink = notifyTarget ?? handle;
            var peer = new NdjsonPeer(
                process,
                onRequest: (message, token) => OnServerRequestAsync(redactor.Redact(message), spec, sink.Callbacks, token),
                onNotification: message => OnServerNotification(sink, redactor.Redact(message)),
                redactText: redactor.RedactText);
            handle.SetPeer(peer);
            handle.ExitCleanup = ObserveExitAsync();
            return (peer, handle);
        }
        catch (Exception primary)
        {
            try { await callbacks.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { primary.Data["AcpCleanupFailure"] = cleanup; }
            if (process is not null)
            {
                try { process.Terminate(); await process.Done.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception cleanup) { primary.Data["AcpPeerCleanupFailure"] = cleanup; }
            }
            throw;
        }
        async Task ObserveExitAsync()
        {
            try { await process!.Done.ConfigureAwait(false); }
            catch (Exception primary)
            {
                try { await callbacks.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { primary.Data["AcpCleanupFailure"] = cleanup; }
                throw;
            }
            await callbacks.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<JsonNode?> OnServerRequestAsync(JsonObject message, ExternalAgentSessionSpec spec, AcpHostCallbacks callbacks, CancellationToken peerCancellation)
    {
        var method = message["method"]?.GetValue<string>();
        var parameters = message["params"] as JsonObject;
        switch (method)
        {
            case "session/request_permission":
                {
                    callbacks.EnsurePeerSession(parameters ?? new JsonObject());
                    var title = parameters?["toolCall"]?["title"]?.GetValue<string>()
                        ?? parameters?["toolCall"]?["toolCallId"]?.GetValue<string>()
                        ?? "permission";
                    var options = parameters?["options"] as JsonArray;
                    var optionCount = options?.Count ?? 2;
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(peerCancellation, callbacks.Cancellation);
                    var granted = await _approvals.RequestPermissionAsync(
                        spec, _id, title, parameters?["toolCall"]?.ToJsonString(), optionCount,
                        lifetime.Token).ConfigureAwait(false);
                    var selectedOptionId = SelectPermissionOptionId(options, granted ? "allow_once" : "reject_once");
                    return new JsonObject
                    {
                        ["outcome"] = selectedOptionId is not null
                            ? new JsonObject
                            {
                                ["outcome"] = "selected",
                                ["optionId"] = selectedOptionId,
                            }
                            : new JsonObject
                            {
                                ["outcome"] = "cancelled",
                            },
                    };
                }
            case "fs/read_text_file":
            case "fs/write_text_file":
            case "terminal/create":
            case "terminal/output":
            case "terminal/wait_for_exit":
            case "terminal/kill":
            case "terminal/release":
                return await callbacks.RequestAsync(method, parameters ?? new JsonObject()).ConfigureAwait(false);
            default:
                throw new ExternalAgentsException(
                    ExternalAgentErrorCodes.ProtocolError,
                    $"unsupported agent→client request '{method}'");
        }
    }

    private static string? SelectPermissionOptionId(JsonArray? options, string expectedKind)
    {
        if (options is null)
        {
            return null;
        }

        foreach (var entry in options)
        {
            if (entry is not JsonObject option)
            {
                continue;
            }

            if (string.Equals(option["kind"]?.GetValue<string>(), expectedKind, StringComparison.Ordinal)
                && option["optionId"]?.GetValue<string>() is { Length: > 0 } optionId)
            {
                return optionId;
            }
        }

        return null;
    }

    private static void OnServerNotification(AcpSessionHandle handle, JsonObject message)
    {
        if (message["method"]?.GetValue<string>() != "session/update")
        {
            return;
        }

        var parameters = message["params"] as JsonObject;
        var update = parameters?["update"] as JsonObject;
        var kind = update?["sessionUpdate"]?.GetValue<string>();
        handle.CompactGuard.ObserveUpdate(kind, update);
        handle.Deliver(MapUpdate(kind, update));
    }

    private static ExternalAgentUpdate MapUpdate(string? kind, JsonObject? update)
        => kind switch
        {
            "agent_message_chunk" => new ExternalAgentUpdate
            {
                Kind = ExternalAgentUpdateKind.TextDelta,
                Text = update?["content"]?["text"]?.GetValue<string>(),
            },
            "agent_thought_chunk" => new ExternalAgentUpdate
            {
                Kind = ExternalAgentUpdateKind.ThinkingDelta,
                Text = update?["content"]?["text"]?.GetValue<string>(),
            },
            "tool_call" or "tool_call_update" => new ExternalAgentUpdate
            {
                Kind = ExternalAgentUpdateKind.ToolCall,
                Payload = update,
            },
            _ => new ExternalAgentUpdate
            {
                Kind = ExternalAgentUpdateKind.Status,
                Payload = update,
            },
        };

    private static JsonObject ClientCapabilities(AcpHostCallbacks callbacks)
        => new()
        {
            ["fs"] = new JsonObject { ["readTextFile"] = callbacks.FsAvailable, ["writeTextFile"] = callbacks.FsWriteAvailable },
            ["terminal"] = callbacks.TerminalAvailable,
        };

    private static JsonArray McpServersJson(ExternalAgentSessionSpec spec)
    {
        var array = new JsonArray();
        if (spec.McpServers is null)
        {
            return array;
        }

        foreach (var server in spec.McpServers)
        {
            var entry = new JsonObject
            {
                ["name"] = server.Name,
                ["type"] = "http",
                ["url"] = server.Url.ToString(),
            };
            if (server.Headers is { Count: > 0 })
            {
                var headers = new JsonObject();
                foreach (var (key, value) in server.Headers)
                {
                    headers[key] = value;
                }

                entry["headers"] = headers;
            }

            array.Add(entry);
        }

        return array;
    }

    internal sealed class AcpSessionHandle(
        NdjsonPeer peer,
        ExternalAgentSessionSpec spec,
        AcpHostCallbacks callbacks,
        AcpTurnProcessHarvester? harvester = null,
        AcpCompactGuard? compactGuard = null) : IExternalAgentSessionHandle
    {
        private readonly string _id = $"acp-{Guid.NewGuid():N}";
        private readonly object _gate = new();
        private NdjsonPeer? _peer = peer;
        private AcpHostCallbacks _callbacks = callbacks;
        private AcpTurnProcessHarvester _harvester = harvester ?? new AcpTurnProcessHarvester(0);
        private List<ExternalAgentUpdate> _buffer = [];

        public AcpHostCallbacks Callbacks => _callbacks;
        public AcpTurnProcessHarvester Harvester => _harvester;
        public AcpCompactGuard CompactGuard { get; } = compactGuard ?? new AcpCompactGuard();
        public HarvesterReport? LastHarvestReport { get; set; }
        public Task ExitCleanup { get; internal set; } = Task.CompletedTask;
        public string Id => _id;
        public string? ProviderSessionId => ProviderSessionIdValue;
        public bool IsAlive => _peer is { IsDead: false };
        public NdjsonPeer Peer => _peer ?? throw new InvalidOperationException("peer not attached");
        public ExternalAgentSessionSpec Spec => spec;
        public string? ProviderSessionIdValue { get; set; }
        public System.Threading.Channels.ChannelWriter<ExternalAgentUpdate>? Push { get; set; }

        internal void SetPeer(NdjsonPeer bound) => _peer = bound;
        internal void SwapHarvester(AcpTurnProcessHarvester next) => _harvester = next;
        internal void SwapCallbacks(AcpHostCallbacks next) => _callbacks = next;
        internal void ClearBuffer() { lock (_gate) _buffer.Clear(); }

        internal void Deliver(ExternalAgentUpdate update)
        {
            lock (_gate)
            {
                if (Push is { } writer)
                {
                    writer.TryWrite(update);
                    return;
                }

                _buffer.Add(update);
            }
        }

        /// <summary>原子 drain+writer 发布：lock 内取走全部 buffer 并设 Push，
        /// 此后 Deliver 直写 writer 不再回 buffer。</summary>
        internal ExternalAgentUpdate[] BeginPrompt(
            System.Threading.Channels.ChannelWriter<ExternalAgentUpdate> writer)
        {
            lock (_gate)
            {
                var drained = _buffer.ToArray();
                _buffer.Clear();
                Push = writer;
                return drained;
            }
        }

        /// <summary>prompt 结束：只撤本 turn 的 writer（并发 deliver 已直写）。</summary>
        internal void EndPrompt(
            System.Threading.Channels.ChannelWriter<ExternalAgentUpdate> writer)
        {
            lock (_gate)
            {
                if (ReferenceEquals(Push, writer))
                {
                    Push = null;
                }
            }
        }
    }
}
