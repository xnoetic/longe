using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using LongePlugins.NativeMcp;
using Longe.Subprocess;
using LongePlugins.AgentAcp;

namespace LongePlugins.AgentCodex;

/// <summary>
/// Codex provider（#586 前半）：<c>codex app-server</c> stdio JSON-RPC
/// 常驻线程，按 threadId 恢复；保留 Codex 自身的 workspace-write 沙箱
/// （spawn 不经 longe 再包一层）。server→client 审批请求经审批桥转发。
/// </summary>
internal sealed class CodexRuntime : IExternalAgentRuntime
{
    private readonly string _id;
    private readonly ISubprocessRuntime _subprocess;
    private readonly IExternalAgentApprovalBridge _approvals;
    private readonly AgentCodexOptions _options;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private ExternalAgentDescriptor _descriptor;

    public CodexRuntime(
        string id,
        ISubprocessRuntime subprocess,
        IExternalAgentApprovalBridge approvals,
        AgentCodexOptions options,
        IReadOnlyDictionary<string, string> environment)
    {
        _id = id;
        _subprocess = subprocess ?? throw new ArgumentNullException(nameof(subprocess));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _options = options;
        _environment = environment;
        _descriptor = new ExternalAgentDescriptor
        {
            Id = id,
            DisplayName = "Codex",
            Protocol = "codex-app-server",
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
            _subprocess, _options.AppServerArgv[0], _environment, _options.DetectTimeout, cancellation)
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
        var (peer, handle) = SpawnPeer(spec, cancellation);
        try
        {
            await RequestSafeAsync(peer, spec, "initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "longe", ["version"] = "0.1.0" },
            }, cancellation).ConfigureAwait(false);
            await peer.NotifyAsync("initialized", new JsonObject(), cancellation)
                .ConfigureAwait(false);
            var started = await RequestSafeAsync(peer, spec, "thread/start", new JsonObject
            {
                ["cwd"] = spec.WorkingDirectory,
                ["config"] = new NativeMcpConfiguration(spec).CodexConfig(),
            }, cancellation).ConfigureAwait(false);
            handle.ProviderSessionIdValue =
                started["thread"]?["id"]?.GetValue<string>()
                ?? throw new ExternalAgentsException(
                    ExternalAgentErrorCodes.ProtocolError,
                    "thread/start returned no thread id");
            await VerifyMcpInventoryAsync(peer, handle, spec, cancellation).ConfigureAwait(false);
            return handle;
        }
        catch (Exception primary)
        {
            try { await peer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { primary.Data["NativeCleanupFailure"] = cleanup; }
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
    {
        var (peer, handle) = SpawnPeer(spec, cancellation);
        try
        {
            await RequestSafeAsync(peer, spec, "initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "longe", ["version"] = "0.1.0" },
            }, cancellation).ConfigureAwait(false);
            await peer.NotifyAsync("initialized", new JsonObject(), cancellation)
                .ConfigureAwait(false);
            var resumed = await RequestSafeAsync(peer, spec, "thread/resume", new JsonObject
            {
                ["threadId"] = providerSessionId,
                ["cwd"] = spec.WorkingDirectory,
                ["config"] = new NativeMcpConfiguration(spec).CodexConfig(),
            }, cancellation).ConfigureAwait(false);
            handle.ProviderSessionIdValue =
                resumed["thread"]?["id"]?.GetValue<string>() ?? providerSessionId;
            await VerifyMcpInventoryAsync(peer, handle, spec, cancellation).ConfigureAwait(false);
            return handle;
        }
        catch (Exception primary)
        {
            try { await peer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { primary.Data["NativeCleanupFailure"] = cleanup; }
            throw;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExternalAgentUpdate> PromptAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var handle = (CodexSessionHandle)session;
        if (handle.Peer.IsDead)
        {
            throw new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead, "codex app-server is dead");
        }

        var updates = System.Threading.Channels.Channel.CreateUnbounded<ExternalAgentUpdate>();
        try
        {
            foreach (var buffered in handle.BeginPrompt(updates.Writer))
            {
                yield return buffered;
            }

            var turnDone = handle.BeginTurnWait(cancellation);
            var started = await RequestSafeAsync(handle.Peer, handle.Spec, "turn/start", new JsonObject
            {
                ["threadId"] = handle.ProviderSessionId,
                ["input"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = prompt,
                }),
            }, cancellation).ConfigureAwait(false);
            handle.BindTurnId(started["turn"]?["id"]?.GetValue<string>());
            while (true)
            {
                var readTask = updates.Reader.WaitToReadAsync(cancellation).AsTask();
                var completed = await Task.WhenAny(readTask, turnDone).ConfigureAwait(false);
                if (completed == turnDone)
                {
                    var turn = await turnDone.ConfigureAwait(false);
                    while (updates.Reader.TryRead(out var buffered))
                    {
                        yield return buffered;
                    }

                    var status = turn?["status"]?.GetValue<string>();
                    if (status == "failed")
                    {
                        var message = turn?["error"]?["message"]?.GetValue<string>();
                        throw new ExternalAgentsException(
                            ExternalAgentErrorCodes.ProtocolError,
                            $"codex turn failed{(message is not null ? $": {message}" : "")}");
                    }

                    if (status == "completed")
                    {
                        yield return new ExternalAgentUpdate
                        {
                            Kind = ExternalAgentUpdateKind.TextDelta,
                            Text = handle.TakeCompletedAnswer(),
                        };
                    }

                    break;
                }

                if (!await readTask.ConfigureAwait(false))
                {
                    await turnDone.ConfigureAwait(false);
                    break;
                }

                while (updates.Reader.TryRead(out var update))
                {
                    yield return update;
                }
            }
        }
        finally
        {
            handle.EndPrompt(updates.Writer);
        }
    }

    /// <inheritdoc />
    /// <remarks>ActiveTurnId 未绑定（turn/start response 未回）不等于 server 未开始——
    /// request 已发出、response withheld 期间 server 可能已分配 id。此窗口内无法
    /// 按 exact id interrupt，改走 fail-closed：关闭 peer、标记 session 不可复用。
    /// 已绑定 turn.id 时正常发 turn/interrupt。</remarks>
    public async ValueTask CancelAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (CodexSessionHandle)session;
        if (handle.ActiveTurnId is { } turnId)
        {
            var done = handle.TurnDone;
            using var settle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            settle.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await RequestSafeAsync(handle.Peer, handle.Spec, "turn/interrupt", new JsonObject
                {
                    ["threadId"] = handle.ProviderSessionId,
                    ["turnId"] = turnId,
                }, settle.Token).ConfigureAwait(false);
                if (done is not null)
                {
                    await done.WaitAsync(settle.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                await handle.Peer.DisposeAsync().ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
            }
            catch (ExternalAgentsException)
            {
                await handle.Peer.DisposeAsync().ConfigureAwait(false);
            }

            return;
        }

        await handle.Peer.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask CloseSessionAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (CodexSessionHandle)session;
        await handle.Peer.DisposeAsync().ConfigureAwait(false);
    }

    private static async ValueTask<JsonObject> RequestSafeAsync(NdjsonPeer peer, ExternalAgentSessionSpec spec,
        string method, JsonObject parameters, CancellationToken cancellation)
    {
        try { return await peer.RequestAsync(method, parameters, cancellation).ConfigureAwait(false); }
        catch (ExternalAgentsException failure)
        {
            // 原生 error 的文本可能反射 MCP header；不要把 raw inner exception 带到公开错误与日志。
            throw new ExternalAgentsException(failure.Code, new NativeMcpConfiguration(spec).RedactText(failure.Message));
        }
    }

    private (NdjsonPeer, CodexSessionHandle) SpawnPeer(ExternalAgentSessionSpec spec, CancellationToken cancellation)
    {
        var spawn = new SubprocessSpawnSpec(
            // 只改变本次进程；本机 CLI 的 apps/plugin MCP 注入与普通 mcp_servers 表不同。
            // 开始 turn 前仍以实际 inventory 复核，不能把 flag 被接受当作隔离证明。
            spec.McpServers is { Count: > 0 } ? [.._options.AppServerArgv,"--disable","apps","--disable","plugins",
                "--disable","code_mode_host","--disable","remote_plugin"] : _options.AppServerArgv,
            spec.WorkingDirectory,
            new SubprocessStdio(
                SubprocessStdinMode.Pipe,
                SubprocessOutputMode.Pipe,
                SubprocessOutputMode.Collect(64 * 1024)),
            graceMs: 2000,
            cancellation: cancellation,
            environment: _environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
            inheritScrubbedEnvironment: false);
        var process = _subprocess.Spawn(spawn);
        var configuration = new NativeMcpConfiguration(spec);
        var handle = new CodexSessionHandle(null!, spec);
        var peer = new NdjsonPeer(
            process,
            onRequest: (message, token) => OnServerRequestAsync(configuration.Redact(message), spec, token),
            onNotification: message => Deliver(handle, configuration.Redact(message)));
        handle.SetPeer(peer);
        _ = Task.Run(async () =>
        {
            try
            {
                await process.Done.ConfigureAwait(false);
            }
            catch
            {
            }

            handle.FailTurn(new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead, "codex app-server exited mid-turn"));
        });
        return (peer, handle);

        static void Deliver(CodexSessionHandle owner, JsonObject message)
        {
            if (message["method"]?.GetValue<string>() == "turn/completed")
            {
                owner.NotifyTurnCompleted(message["params"] as JsonObject);
            }

            var parameters = message["params"] as JsonObject;
            if (message["method"]?.GetValue<string>() == "item/completed"
                && parameters?["item"]?["type"]?.GetValue<string>() == "agentMessage")
            {
                owner.ObserveAgentMessage(parameters);
            }

            var update = MapNotification(message);
            if (update is not null)
            {
                owner.Deliver(update);
            }
        }
    }

    // thread/start config 接受不等于实际 MCP 加载；先确认 exact thread 的 inventory 再允许 turn。
    private async ValueTask VerifyMcpInventoryAsync(NdjsonPeer peer, CodexSessionHandle handle,
        ExternalAgentSessionSpec spec, CancellationToken cancellation)
    {
        if (spec.McpServers is not { Count: > 0 }) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var status = await RequestSafeAsync(peer, spec, "mcpServerStatus/list", new JsonObject
        { ["threadId"] = handle.ProviderSessionId, ["limit"] = 100 }, budget.Token).ConfigureAwait(false);
        if (status?["data"] is not JsonArray entries || status["nextCursor"] is not null)
            throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError, "Codex MCP inventory is missing or exceeds the bounded page");
        var names = spec.McpServers.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var configuration = new NativeMcpConfiguration(spec);
        var inventory = new JsonArray();
        foreach (var server in spec.McpServers)
        {
            var matching = entries.OfType<JsonObject>().Where(e => StringOf(e["name"]) == server.Name).ToArray();
            if (matching.Length != 1 || StringOf(matching[0]["runtimeStatus"]) != "connected"
                || matching[0]["toolsError"] is not null || matching[0]["tools"] is not JsonObject tools)
                throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError, "Codex scoped MCP server is absent or not connected in the actual thread inventory");
            inventory.Add(new JsonObject { ["name"] = server.Name, ["state"] = "connected", ["toolCount"] = tools.Count });
        }
        var foreign = entries.OfType<JsonObject>().Where(e => !names.Contains(StringOf(e["name"]) ?? "")
            && (StringOf(e["runtimeStatus"]) == "connected" || e["tools"] is JsonObject { Count: > 0 }))
            .Select(e => ReportName(configuration.RedactText(StringOf(e["name"]) ?? "")))
            .Take(8).ToArray();
        // 越界服务端的工具调用不经 Longe 审批，也不受房间作用域约束，所以仍然整体拒绝（fail closed）；
        // 错误里列出服务端名并给出处理办法，用户才知道该关掉哪个。
        if (foreign.Length > 0)
            throw new ExternalAgentsException(ExternalAgentErrorCodes.ProtocolError, configuration.RedactText(
                "Codex thread exposed MCP server(s) outside this session specification: " + string.Join(", ", foreign)
                + ". Their tool calls would bypass Longe approval, so the scoped session was refused. Disable these servers "
                + "for the Codex used by Longe (for example a dedicated CODEX_HOME), or use agent-acp / agent-claude for room members."));
        handle.Deliver(new ExternalAgentUpdate
        {
            Kind = ExternalAgentUpdateKind.Status,
            Payload = configuration.Redact(new JsonObject { ["nativeMcpInventory"] = inventory })
        });
    }

    // 报告里的越界服务端名：已在截断前脱敏，这里只做长度限幅——不切出半个代理对，空名用占位符。
    private static string ReportName(string redacted)
    {
        if (redacted.Length == 0) return "(unnamed)";
        if (redacted.Length <= 64) return redacted;
        var length = char.IsHighSurrogate(redacted[63]) ? 63 : 64;
        return redacted[..length];
    }

    // inventory 的 name/runtimeStatus 是外部 JSON：非字符串一律按缺失处理，不让原生 InvalidOperationException 逃逸。
    private static string? StringOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private async ValueTask<JsonNode?> OnServerRequestAsync(JsonObject message, ExternalAgentSessionSpec spec, CancellationToken cancellation)
    {
        var method = message["method"]?.GetValue<string>();
        var parameters = message["params"] as JsonObject;
        switch (method)
        {
            case "item/commandExecution/requestApproval":
            case "item/fileChange/requestApproval":
                {
                    var kind = parameters?["command"]?.GetValue<string>()
                        ?? parameters?["reason"]?.GetValue<string>()
                        ?? method!;
                    var granted = await _approvals.RequestPermissionAsync(
                        spec, _id, kind, parameters?.ToJsonString(), 2, cancellation)
                        .ConfigureAwait(false);
                    return new JsonObject
                    {
                        ["decision"] = granted ? "accept" : "decline",
                    };
                }
            case "item/tool/requestUserInput":
                {
                    var kind = parameters?["questions"]?[0]?["question"]?.GetValue<string>()
                        ?? "requestUserInput";
                    var granted = await _approvals.RequestPermissionAsync(
                        spec, _id, kind, parameters?.ToJsonString(), 2, cancellation)
                        .ConfigureAwait(false);
                    var answers = new JsonObject();
                    if (parameters?["questions"] is JsonArray questions)
                    {
                        foreach (var question in questions)
                        {
                            var qid = question?["id"]?.GetValue<string>();
                            if (qid is not null)
                            {
                                answers[qid] = new JsonObject
                                {
                                    ["answers"] = new JsonArray(granted ? "yes" : "no"),
                                };
                            }
                        }
                    }

                    return new JsonObject { ["answers"] = answers };
                }
            default:
                throw new ExternalAgentsException(
                    ExternalAgentErrorCodes.ProtocolError,
                    $"unsupported codex→client request '{method}'");
        }
    }

    private static ExternalAgentUpdate? MapNotification(JsonObject message)
    {
        var method = message["method"]?.GetValue<string>() ?? "";
        var parameters = message["params"] as JsonObject;
        return method switch
        {
            "item/agentMessage/delta" => null,
            "item/reasoning/textDelta" or "item/reasoning/summaryTextDelta"
                => new ExternalAgentUpdate
                {
                    Kind = ExternalAgentUpdateKind.ThinkingDelta,
                    Text = parameters?["delta"]?.GetValue<string>(),
                },
            "turn/completed" =>
                new ExternalAgentUpdate
                {
                    Kind = ExternalAgentUpdateKind.Status,
                    Payload = parameters,
                },
            "item/started" or "item/completed" when parameters?["item"]?["type"]?.GetValue<string>()
                is "commandExecution" or "fileChange" or "mcpToolCall" or "dynamicToolCall"
                    or "webSearch" or "imageGeneration" or "collabAgentToolCall" => new ExternalAgentUpdate
                    {
                        Kind = method == "item/started" ? ExternalAgentUpdateKind.ToolCall : ExternalAgentUpdateKind.ToolResult,
                        Payload = parameters,
                    },
            "item/completed" when parameters?["item"]?["type"]?.GetValue<string>()
                == "agentMessage" => null,
            _ => new ExternalAgentUpdate
            {
                Kind = ExternalAgentUpdateKind.Status,
                Payload = parameters,
            },
        };
    }

    internal sealed class CodexSessionHandle : IExternalAgentSessionHandle
    {
        private readonly string _id = $"codex-{Guid.NewGuid():N}";
        private readonly ExternalAgentSessionSpec _spec;
        private readonly object _gate = new();
        private NdjsonPeer? _peer;
        private List<ExternalAgentUpdate> _buffer = [];
        private readonly List<JsonObject> _pendingAgentMessages = [];
        private string? _finalAnswer;
        private string? _partialAnswer;
        private string? _unphasedAnswer;

        public CodexSessionHandle(NdjsonPeer peer, ExternalAgentSessionSpec spec)
        {
            _peer = peer;
            _spec = spec;
        }

        public string Id => _id;
        public string? ProviderSessionId => ProviderSessionIdValue;
        public bool IsAlive => _peer is { IsDead: false };
        public NdjsonPeer Peer => _peer ?? throw new InvalidOperationException("peer not attached");
        public ExternalAgentSessionSpec Spec => _spec;
        public string? ProviderSessionIdValue { get; set; }
        public System.Threading.Channels.ChannelWriter<ExternalAgentUpdate>? Push { get; set; }

        /// <summary>当前回合 id（turn/start 应答的 turn.id）。</summary>
        public string? ActiveTurnId { get; set; }

        internal void SetPeer(NdjsonPeer peer) => _peer = peer;

        /// <summary>reader/prompt 边界的 thread-safe 投递：push 直写或入 buffer。</summary>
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

        /// <summary>原子 drain+writer 发布：lock 内取走全部 buffer 并设 Push。</summary>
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

        /// <summary>prompt 结束：只撤本 turn 的 writer。</summary>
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

        private TaskCompletionSource<JsonObject?> _turnDone =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>当前 turn 完成等待器（BeginTurnWait 返回的 Task；null 时无 in-flight）。</summary>
        public Task<JsonObject?>? TurnDone => _turnDone.Task;

        /// <summary>重置并返回当前 turn 的完成等待器（须在发 turn/start 之前调用）。
        /// 清 ActiveTurnId 与 pending completed：turn/start response 未回期间到达的
        /// turn/completed 由 NotifyTurnCompleted 存 pending，BindTurnId 按 exact
        /// turn.id 校验（stale 丢弃、本 turn 完成），不依赖 ActiveTurnId 非空判断。</summary>
        public Task<JsonObject?> BeginTurnWait(CancellationToken cancellation)
        {
            lock (_gate)
            {
                ActiveTurnId = null;
                _pendingCompleted.Clear();
                _pendingAgentMessages.Clear();
                _finalAnswer = null;
                _partialAnswer = null;
                _unphasedAnswer = null;
                _turnDone = new TaskCompletionSource<JsonObject?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return _turnDone.Task.WaitAsync(cancellation);
        }

        internal void ObserveAgentMessage(JsonObject parameters)
        {
            var threadId = parameters["threadId"]?.GetValue<string>();
            var turnId = parameters["turnId"]?.GetValue<string>();
            if (!string.Equals(threadId, ProviderSessionIdValue, StringComparison.Ordinal)
                || turnId is null)
            {
                return;
            }

            lock (_gate)
            {
                if (ActiveTurnId is null)
                {
                    _pendingAgentMessages.Add((JsonObject)parameters.DeepClone());
                }
                else if (string.Equals(turnId, ActiveTurnId, StringComparison.Ordinal))
                {
                    StoreAgentMessage(parameters);
                }
            }
        }

        internal string TakeCompletedAnswer()
        {
            lock (_gate)
            {
                var answer = _finalAnswer ?? _partialAnswer ?? _unphasedAnswer;
                if (string.IsNullOrWhiteSpace(answer))
                {
                    throw new ExternalAgentsException(
                        ExternalAgentErrorCodes.ProtocolError,
                        "codex turn completed without an answer");
                }

                return answer;
            }
        }

        private void StoreAgentMessage(JsonObject parameters)
        {
            var item = parameters["item"] as JsonObject;
            var phase = item?["phase"]?.GetValue<string>();
            var text = AgentMessageText(item);
            switch (phase)
            {
                case "final_answer":
                    _finalAnswer = text;
                    break;
                case "partial_answer":
                    _partialAnswer = text;
                    break;
                case null:
                    _unphasedAnswer = text;
                    break;
                case "commentary":
                    break;
                default:
                    throw new ExternalAgentsException(
                        ExternalAgentErrorCodes.ProtocolError,
                        $"codex returned unsupported agent message phase '{phase}'");
            }
        }

        private static string AgentMessageText(JsonObject? item)
        {
            if (item?["content"] is JsonArray content)
            {
                return string.Concat(content
                    .OfType<JsonObject>()
                    .Where(part => part["type"]?.GetValue<string>() == "text")
                    .Select(part => part["text"]?.GetValue<string>() ?? ""));
            }

            return item?["text"]?.GetValue<string>() ?? "";
        }

        private readonly List<JsonObject> _pendingCompleted = new();

        /// <summary>notification 回调：turn/completed 到达时完成等待器。
        /// ActiveTurnId 已绑定时按 exact turn.id 校验；未绑定时存 pending 列表，
        /// BindTurnId 后只匹配本 turn.id 的完成（stale/早到其他 turn 丢弃）。
        /// Notify（reader thread）与 Bind（prompt thread）经 _gate 同步。</summary>
        internal void NotifyTurnCompleted(JsonObject? parameters)
        {
            var turn = parameters?["turn"] as JsonObject;
            lock (_gate)
            {
                if (ActiveTurnId is not null)
                {
                    var bound = turn?["id"]?.GetValue<string>();
                    if (!string.Equals(bound, ActiveTurnId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _turnDone.TrySetResult(turn);
                    return;
                }

                if (turn is not null)
                {
                    _pendingCompleted.Add(turn);
                }
            }
        }

        /// <summary>turn/start response 绑定 turn.id：在 pending 列表中找 exact
        /// turn.id 匹配的完成（missing id 不匹配、stale 丢弃），匹配则完成等待器。</summary>
        internal void BindTurnId(string? turnId)
        {
            lock (_gate)
            {
                ActiveTurnId = turnId;
                if (turnId is not null)
                {
                    var match = _pendingCompleted.FirstOrDefault(
                        pending => pending["id"]?.GetValue<string>() == turnId);
                    if (match is not null)
                    {
                        _turnDone.TrySetResult(match);
                    }
                }

                if (turnId is not null)
                {
                    foreach (var message in _pendingAgentMessages)
                    {
                        if (message["turnId"]?.GetValue<string>() == turnId)
                        {
                            StoreAgentMessage(message);
                        }
                    }
                }

                _pendingAgentMessages.Clear();
                _pendingCompleted.Clear();
            }
        }

        /// <summary>peer 死亡：等待器立即失败（不重放）。</summary>
        internal void FailTurn(Exception failure)
            => _turnDone.TrySetException(failure);

    }
}
