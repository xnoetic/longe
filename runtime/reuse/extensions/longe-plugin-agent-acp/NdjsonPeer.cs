using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using Longe.Subprocess;

namespace LongePlugins.AgentAcp;

/// <summary>
/// NDJSON stdio JSON-RPC peer：request/response/notification 三路分派，
/// server→client 请求经回调路由。供 agent-acp / agent-codex 等基于
/// 行分隔 JSON-RPC 的 provider 共用（internal，不导出给包外）。
/// </summary>
internal sealed class NdjsonPeer : IAsyncDisposable
{
    private readonly ISubprocessHandle _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Func<JsonObject, CancellationToken, ValueTask<JsonNode?>> _onRequest;
    private readonly Action<JsonObject> _onNotification;
    private readonly Func<string, string>? _redactText;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _pendingGate = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly Task _reader;
    private readonly HashSet<Task> _handlers = [];
    private readonly object _handlerGate = new();
    private Task? _disposeTask;
    private int _nextId;
    private int _dead;

    public NdjsonPeer(
        ISubprocessHandle process,
        Func<JsonObject, CancellationToken, ValueTask<JsonNode?>> onRequest,
        Action<JsonObject> onNotification,
        Func<string, string>? redactText = null)
    {
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _input = process.StandardInput ?? throw new ArgumentException("peer requires piped stdin");
        _output = process.StandardOutput ?? throw new ArgumentException("peer requires piped stdout");
        _onRequest = onRequest ?? throw new ArgumentNullException(nameof(onRequest));
        _onNotification = onNotification ?? throw new ArgumentNullException(nameof(onNotification));
        _redactText = redactText;
        _reader = Task.Run(ReadLoopAsync);
        _ = WatchDeathAsync();
    }

    private string Redact(string text) => _redactText is { } redact ? redact(text) : text;

    /// <summary>进程死亡时间戳（诊断）。</summary>
    public bool IsDead => Volatile.Read(ref _dead) != 0;

    /// <summary>底层进程句柄。</summary>
    public ISubprocessHandle Process => _process;

    /// <summary>发送一个 request 并等 result；错误/死亡/取消经异常返回。</summary>
    public async ValueTask<JsonObject> RequestAsync(
        string method,
        JsonObject? parameters,
        CancellationToken cancellation = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var source = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            ObjectDisposedException.ThrowIf(_dead != 0, this);
            _pending[id] = source;
        }

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        try
        {
            await WriteLineAsync(message.ToJsonString(), cancellation).ConfigureAwait(false);
        }
        catch
        {
            lock (_pendingGate)
            {
                _pending.Remove(id);
            }

            throw;
        }

        using var registration = cancellation.Register(() =>
            source.TrySetCanceled(cancellation));
        return await source.Task.ConfigureAwait(false);
    }

    /// <summary>发送一个 notification（无 id）。</summary>
    public async ValueTask NotifyAsync(
        string method,
        JsonObject? parameters,
        CancellationToken cancellation = default)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        await WriteLineAsync(message.ToJsonString(), cancellation).ConfigureAwait(false);
    }

    /// <summary>回答一个 server→client 请求。</summary>
    public async ValueTask RespondAsync(
        int requestId,
        JsonNode? result,
        JsonObject? error = null,
        CancellationToken cancellation = default)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
        };
        if (error is not null)
        {
            message["error"] = error;
        }
        else
        {
            message["result"] = result ?? JsonValue.Create<object?>(null);
        }

        await WriteLineAsync(message.ToJsonString(), cancellation).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var reader = new StreamReader(_output, leaveOpen: true);
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break; // EOF：进程退出或关闭管道。
                }

                JsonObject? message = null;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    Malformed?.Invoke(Redact(line));
                }

                if (message is null)
                {
                    continue;
                }

                if (message.TryGetPropertyValue("method", out _))
                {
                    if (message.TryGetPropertyValue("id", out var rawId))
                    {
                        var requestId = rawId!.GetValue<int>();
                        Task handler;
                        lock (_handlerGate)
                        {
                            if (_cts.IsCancellationRequested) continue;
                            handler = Task.Run(async () =>
                            {
                                try
                                {
                                    var result = await _onRequest(message, _cts.Token).ConfigureAwait(false);
                                    await RespondAsync(requestId, result).ConfigureAwait(false);
                                }
                                catch (Exception failure)
                                {
                                    try
                                    {
                                        await RespondAsync(requestId, null, new JsonObject
                                        {
                                            ["code"] = -32603,
                                            ["message"] = Redact(failure.Message),
                                        }).ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                    }
                                }
                            });
                            _handlers.Add(handler);
                        }
                        _ = handler.ContinueWith(completed =>
                        {
                            lock (_handlerGate) _handlers.Remove(completed);
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                    else
                    {
                        try
                        {
                            _onNotification(message);
                        }
                        catch
                        {
                        }
                    }

                    continue;
                }

                if (message.TryGetPropertyValue("id", out var responseId))
                {
                    var id = responseId!.GetValue<int>();
                    TaskCompletionSource<JsonObject>? pending;
                    lock (_pendingGate)
                    {
                        _pending.Remove(id, out pending);
                    }

                    if (pending is not null)
                    {
                        if (message["error"] is JsonObject error)
                        {
                            pending.TrySetException(new ExternalAgentsException(
                                ExternalAgentErrorCodes.ProtocolError,
                                Redact(error["message"]?.GetValue<string>() ?? "rpc error")));
                        }
                        else
                        {
                            pending.TrySetResult(message["result"] as JsonObject ?? new JsonObject());
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            ReaderFault = failure;
        }
        finally
        {
            FailPending(new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead, "peer stream closed"));
            await _cts.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>畸形帧观察口（测试断言）。</summary>
    public event Action<string>? Malformed;

    /// <summary>读循环终态故障。</summary>
    public Exception? ReaderFault { get; private set; }

    private async Task WatchDeathAsync()
    {
        try
        {
            await _process.Done.ConfigureAwait(false);
        }
        catch
        {
        }

        FailPending(new ExternalAgentsException(
            ExternalAgentErrorCodes.Dead, "provider process exited"));
        await _cts.CancelAsync().ConfigureAwait(false);
    }

    private void FailPending(Exception failure)
    {
        TaskCompletionSource<JsonObject>[] pending;
        lock (_pendingGate)
        {
            // 终态与 request 准入共用一个 fence，不能在最后一次清空后注册无人读取的 pending。
            Volatile.Write(ref _dead, 1);
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (var source in pending)
        {
            source.TrySetException(failure);
        }
    }

    private async Task WriteLineAsync(string json, CancellationToken cancellation)
    {
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json + "\n");
            await _input.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            await _input.FlushAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_handlerGate) return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        FailPending(new ExternalAgentsException(ExternalAgentErrorCodes.Dead, "peer disposed"));
        Exception? primary = null;
        void Capture(Exception failure)
        {
            if (primary is null) primary = failure;
            else if (primary.Data["AcpCleanupFailure"] is Exception previous)
                primary.Data["AcpCleanupFailure"] = new AggregateException(previous, failure);
            else primary.Data["AcpCleanupFailure"] = failure;
        }
        try { await _cts.CancelAsync().ConfigureAwait(false); }
        catch (Exception failure) { Capture(failure); }
        try { _process.Terminate(); }
        catch (Exception failure) { Capture(failure); }
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception failure) { Capture(failure); }
        Task[] handlers;
        lock (_handlerGate) handlers = _handlers.ToArray();
        // reader 超时仍须等待已进入的 callback；保留 primary，不遗留审批正文。
        try { await Task.WhenAll(handlers).ConfigureAwait(false); }
        catch (Exception failure) { Capture(failure); }
        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
    }
}
