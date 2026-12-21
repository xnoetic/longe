using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using LongePlugins.NativeMcp;
using Longe.Subprocess;

namespace LongePlugins.AgentClaude;

/// <summary>
/// Claude Code provider（#586 后半）：<c>claude --output-format stream-json
/// --input-format stream-json</c> 常驻 stdin NDJSON 通道。用户消息经 stdin
/// 以 user content block 送入；<c>control_request</c> 的 <c>can_use_tool</c>
/// 经审批桥决定 allow/deny；<c>--resume &lt;sessionId&gt;</c> 恢复真实会话。
/// 若 CLI 版本不支持 stdin stream-json，运行时应升级 CLI。
/// </summary>
internal sealed class ClaudeRuntime : IExternalAgentRuntime
{
    private readonly string _id;
    private readonly ISubprocessRuntime _subprocess;
    private readonly IExternalAgentApprovalBridge _approvals;
    private readonly AgentClaudeOptions _options;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private ExternalAgentDescriptor _descriptor;

    public ClaudeRuntime(
        string id,
        ISubprocessRuntime subprocess,
        IExternalAgentApprovalBridge approvals,
        AgentClaudeOptions options,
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
            DisplayName = "Claude Code",
            Protocol = "claude-stream-json",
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
            _subprocess, _options.Argv[0], _environment, _options.DetectTimeout, cancellation)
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
        return await SpawnSessionAsync(spec, resumeId: null, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerSessionId);
        return await SpawnSessionAsync(spec, resumeId: providerSessionId, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExternalAgentUpdate> PromptAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var handle = (ClaudeSessionHandle)session;
        if (!handle.IsAlive)
        {
            throw new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead, "claude process is dead");
        }

        var updates = System.Threading.Channels.Channel.CreateUnbounded<ExternalAgentUpdate>();
        try
        {
            foreach (var buffered in handle.BeginPrompt(updates.Writer))
            {
                yield return buffered;
            }
            var result = handle.BeginTurn(cancellation);
            await handle.WritePromptAsync(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = prompt,
                    }),
                },
            }, cancellation).ConfigureAwait(false);
            while (true)
            {
                var readTask = updates.Reader.WaitToReadAsync(cancellation).AsTask();
                var completed = await Task.WhenAny(readTask, result).ConfigureAwait(false);
                if (completed == result)
                {
                    await result.ConfigureAwait(false);
                    while (updates.Reader.TryRead(out var buffered))
                    {
                        yield return buffered;
                    }

                    break;
                }

                if (!await readTask.ConfigureAwait(false))
                {
                    await result.ConfigureAwait(false);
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
    public async ValueTask CancelAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (ClaudeSessionHandle)session;
        Exception? primary = null;
        try
        {
            await handle.WriteMessageAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = $"longe-interrupt-{Guid.NewGuid():N}",
                ["request"] = new JsonObject { ["subtype"] = "interrupt" },
            }, cancellation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            primary = failure;
            throw;
        }
        finally
        {
            try { await handle.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (primary is not null)
            {
                primary.Data["NativeMcpCleanupFailure"] = cleanup;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask CloseSessionAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default)
    {
        var handle = (ClaudeSessionHandle)session;
        await handle.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask<ClaudeSessionHandle> SpawnSessionAsync(
        ExternalAgentSessionSpec spec,
        string? resumeId,
        CancellationToken cancellation)
    {
        var configuration = new NativeMcpConfiguration(spec);
        await configuration.CreateClaudeFileAsync(cancellation).ConfigureAwait(false);
        var argv = new List<string>(_options.Argv);
        RemoveOptionWithValue(argv, "--permission-prompt-tool");
        RemoveOptionWithValue(argv, "--setting-sources");
        RemoveOptionWithValue(argv, "--permission-mode");
        // --settings 的 JSON 可以带 permissions.defaultMode=bypassPermissions 与 allow 列表，
        // 同样会在审批桥之前放行工具；配置里不许留。
        RemoveOptionWithValue(argv, "--settings");
        // 绕过审批桥的开关：CLI 见到它们就不再调用 --permission-prompt-tool。
        RemoveFlag(argv, "--dangerously-skip-permissions");
        RemoveFlag(argv, "--allow-dangerously-skip-permissions");
        RemoveVariadicOption(argv, "--allowedTools");
        RemoveVariadicOption(argv, "--allowed-tools");
        if (configuration.Path is { } path)
        {
            argv.Add("--mcp-config"); argv.Add(path);
            argv.Add("--strict-mcp-config");
        }
        if (resumeId is not null)
        {
            argv.Add("--resume");
            argv.Add(resumeId);
        }
        // 审批桥必须真实启用；项目/local 设置不得在 Longe 审批前预放行工具。
        argv.Add("--permission-prompt-tool"); argv.Add("stdio");
        argv.Add("--setting-sources"); argv.Add("user");
        argv.Add("--permission-mode"); argv.Add("default");

        var spawn = new SubprocessSpawnSpec(
            argv,
            spec.WorkingDirectory,
            new SubprocessStdio(
                SubprocessStdinMode.Pipe,
                SubprocessOutputMode.Pipe,
                SubprocessOutputMode.Collect(64 * 1024)),
            graceMs: 2000,
            cancellation: cancellation,
            environment: _environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
            inheritScrubbedEnvironment: false);
        try
        {
            var process = _subprocess.Spawn(spawn);
            return new ClaudeSessionHandle(this, process, spec, configuration);
        }
        catch (Exception failure)
        {
            try { configuration.Dispose(); } catch (Exception cleanup) { failure.Data["NativeMcpCleanupFailure"] = cleanup; }
            throw;
        }
    }

    /// <summary>移除无值开关（如 <c>--dangerously-skip-permissions</c>）；argv[0] 是可执行文件，不参与清洗。</summary>
    internal static void RemoveFlag(List<string> argv, string name)
    {
        for (var index = argv.Count - 1; index >= 1; index--)
        {
            if (argv[index] == name) argv.RemoveAt(index);
        }
    }

    /// <summary>
    /// 移除可变长选项（如 <c>--allowedTools A B</c> 与 <c>--allowedTools=A</c>）：跟着选项的非 <c>-</c>
    /// 开头参数都是它的值，一并移除；遇到下一个 <c>-</c> 开头的 flag 即停。
    /// </summary>
    internal static void RemoveVariadicOption(List<string> argv, string name)
    {
        for (var index = argv.Count - 1; index >= 1; index--)
        {
            if (argv[index].StartsWith(name + "=", StringComparison.Ordinal))
            {
                argv.RemoveAt(index);
                continue;
            }
            if (argv[index] != name) continue;
            var end = index + 1;
            while (end < argv.Count && !argv[end].StartsWith("-", StringComparison.Ordinal)) end++;
            argv.RemoveRange(index, end - index);
        }
    }

    /// <summary>移除带值选项（<c>--name value</c> 与 <c>--name=value</c>），保留 argv[0] 与后续 flag。</summary>
    internal static void RemoveOptionWithValue(List<string> argv, string name)
    {
        for (var index = argv.Count - 1; index >= 1; index--)
        {
            if (argv[index].StartsWith(name + "=", StringComparison.Ordinal))
            {
                argv.RemoveAt(index);
                continue;
            }
            if (argv[index] != name)
            {
                continue;
            }
            // 只删真正的值：下一个参数本身是 flag 时说明这条选项是无值形式，
            // 跟着删就会吃掉用户配置里紧邻的合法 flag（如 `--permission-prompt-tool --verbose`）。
            if (index + 1 < argv.Count && !argv[index + 1].StartsWith("-", StringComparison.Ordinal))
            {
                argv.RemoveAt(index + 1);
            }
            argv.RemoveAt(index);
        }
    }

    internal sealed class ClaudeSessionHandle : IExternalAgentSessionHandle
    {
        private static readonly JsonSerializerOptions JsonOptions = new();
        private readonly ClaudeRuntime _runtime;
        private readonly NativeMcpConfiguration _configuration;
        private readonly ISubprocessHandle _process;
        private readonly StreamWriter _stdin;
        private readonly SemaphoreSlim _stdinGate = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _reader;
        private TaskCompletionSource<JsonObject?> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ClaudeSessionHandle(ClaudeRuntime runtime, ISubprocessHandle process, ExternalAgentSessionSpec spec, NativeMcpConfiguration configuration)
        {
            _configuration = configuration;
            _runtime = runtime;
            _process = process;
            Spec = spec;
            _stdin = new StreamWriter(process.StandardInput!, new System.Text.UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            _reader = Task.Run(ReadLoop);
            _exitWatch = Task.Run(async () =>
            {
                try { await process.Done.ConfigureAwait(false); }
                finally { Exited = true; _configuration.Dispose(); }
            });
        }

        private readonly Task _exitWatch;
        internal bool Exited;

        public string Id { get; } = $"claude-{Guid.NewGuid():N}";
        public string? ProviderSessionId { get; internal set; }
        public bool IsAlive => !Exited;
        public ExternalAgentSessionSpec Spec { get; }
        public System.Threading.Channels.ChannelWriter<ExternalAgentUpdate>? Push { get; set; }
        private readonly object _gate = new();
        private List<ExternalAgentUpdate> _buffer = [];

        internal async ValueTask WritePromptAsync(JsonObject message, CancellationToken cancellation)
        {
            try { await WriteMessageAsync(message, cancellation).ConfigureAwait(false); }
            catch (ExternalAgentsException primary) when (primary.Code == ExternalAgentErrorCodes.Dead)
            {
                // public Prompt 的失败必须等物理进程与短期 config cleanup；不重放未确认输入。
                try { await DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { primary.Data["NativeMcpCleanupFailure"] = cleanup; }
                throw;
            }
        }

        public async ValueTask WriteMessageAsync(JsonObject message, CancellationToken cancellation)
        {
            var line = message.ToJsonString();
            await _stdinGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                await _stdin.WriteLineAsync(line.AsMemory(), cancellation).ConfigureAwait(false);
                await _stdin.FlushAsync(cancellation).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is IOException or ObjectDisposedException)
            {
                throw new ExternalAgentsException(ExternalAgentErrorCodes.Dead,
                    "claude stdin closed before the input was confirmed", failure);
            }
            finally
            {
                _stdinGate.Release();
            }
        }

        /// <summary>开新回合并返回其 result 等待器。</summary>
        public Task BeginTurn(CancellationToken cancellation)
        {
            _result = new TaskCompletionSource<JsonObject?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            return _result.Task.WaitAsync(cancellation);
        }

        public async ValueTask DisposeAsync()
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch { }
            _process.Terminate();
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { await _exitWatch.ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                if (_result.Task.IsFaulted)
                {
                    try { await _result.Task.ConfigureAwait(false); }
                    catch (Exception primary)
                    {
                        primary.Data["NativeMcpCleanupFailure"] = cleanup;
                        throw;
                    }
                }
                throw;
            }
        }

        private async Task ReadLoop()
        {
            var stdout = new StreamReader(
                _process.StandardOutput!, new System.Text.UTF8Encoding(false));
            try
            {
                string? line;
                while ((line = await stdout.ReadLineAsync(_lifetime.Token).ConfigureAwait(false)) is not null)
                {
                    JsonObject? message = null;
                    try
                    {
                        message = JsonNode.Parse(line) as JsonObject;
                    }
                    catch (JsonException)
                    {
                    }

                    if (message is null)
                    {
                        continue;
                    }

                    await OnMessageAsync(_configuration.Redact(message)).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            if (!_result.Task.IsCompleted)
            {
                _result.TrySetException(new ExternalAgentsException(
                    ExternalAgentErrorCodes.Dead, "claude stdout closed"));
            }
        }

        private async Task OnMessageAsync(JsonObject message)
        {
            var type = message["type"]?.GetValue<string>();
            switch (type)
            {
                case "system" when message["subtype"]?.GetValue<string>() == "init":
                    ProviderSessionId = message["session_id"]?.GetValue<string>();
                    Deliver(new ExternalAgentUpdate
                    {
                        Kind = ExternalAgentUpdateKind.Status,
                        Payload = message,
                    });
                    break;
                case "assistant":
                case "stream_event":
                    Deliver(new ExternalAgentUpdate
                    {
                        Kind = ExternalAgentUpdateKind.TextDelta,
                        Text = ExtractText(message),
                        Payload = message,
                    });
                    break;
                case "control_request":
                    await OnControlRequestAsync(message).ConfigureAwait(false);
                    break;
                case "result":
                    Deliver(new ExternalAgentUpdate
                    {
                        Kind = ExternalAgentUpdateKind.Status,
                        Payload = message,
                    });
                    if (message["is_error"]?.GetValue<bool>() == true)
                    {
                        _result.TrySetException(new ExternalAgentsException(
                            ExternalAgentErrorCodes.Unavailable,
                            "Claude Code reported a failed turn: " + (message["subtype"]?.GetValue<string>() ?? "native_error")));
                    }
                    else
                    {
                        _result.TrySetResult(message);
                    }
                    break;
                default:
                    Deliver(new ExternalAgentUpdate
                    {
                        Kind = ExternalAgentUpdateKind.Status,
                        Payload = message,
                    });
                    break;
            }
        }

        private async Task OnControlRequestAsync(JsonObject message)
        {
            var request = message["request"] as JsonObject;
            var requestId = message["request_id"]?.GetValue<string>();
            var subtype = request?["subtype"]?.GetValue<string>();
            var response = new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject
                {
                    ["subtype"] = "success",
                    ["request_id"] = requestId,
                },
            };
            if (subtype == "can_use_tool")
            {
                var toolName = request?["tool_name"]?.GetValue<string>() ?? "tool";
                var granted = await _runtime._approvals.RequestPermissionAsync(
                    Spec, _runtime._id, toolName, request?.ToJsonString(), 2, _lifetime.Token)
                    .ConfigureAwait(false);
                response["response"] = granted
                    ? new JsonObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = requestId,
                        ["response"] = new JsonObject
                        {
                            ["behavior"] = "allow",
                            ["updatedInput"] = request?["input"]?.DeepClone(),
                        },
                    }
                    : new JsonObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = requestId,
                        ["response"] = new JsonObject
                        {
                            ["behavior"] = "deny",
                            ["message"] = "denied by longe approval policy",
                        },
                    };
            }

            await WriteMessageAsync(response, _lifetime.Token).ConfigureAwait(false);
        }

        private void Deliver(ExternalAgentUpdate update)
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

        private static string? ExtractText(JsonObject message)
        {
            var content = message["message"]?["content"] as JsonArray;
            if (content is not null)
            {
                var builder = new System.Text.StringBuilder();
                foreach (var block in content)
                {
                    if (block?["type"]?.GetValue<string>() == "text")
                    {
                        builder.Append(block["text"]?.GetValue<string>());
                    }
                }

                return builder.Length > 0 ? builder.ToString() : null;
            }

            return message["event"]?["delta"]?["text"]?.GetValue<string>();
        }
    }
}
