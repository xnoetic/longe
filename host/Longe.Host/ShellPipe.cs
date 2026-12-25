using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Host;

internal sealed record PipeFrame(
    string Id,
    string Kind,
    string? Method = null,
    JsonElement? Params = null,
    bool? Ok = null,
    JsonElement? Result = null,
    string? Error = null,
    string? Event = null,
    JsonElement? Payload = null);

/// <summary>
/// S-55, R-52 (docs/desktop-app-plan.md §2.3). Full-duplex anonymous pipe transport between the
/// native desktop shell and Longe Host.
/// First line Host->Shell is the one-shot handoff JSON (port, instance, version, ticket).
/// All subsequent lines are framed JSON messages with required `id`, `kind`, and 64 KiB cap so
/// Host->Shell picker requests and Shell->Host ticket/task/view/shutdown requests interleave
/// concurrently without deadlocking.
/// </summary>
internal sealed class ShellPipe : IAsyncDisposable
{
    internal const int MaxFrameBytes = 64 * 1024;
    internal const int MaxIdLength = 64;

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict
    };

    private static readonly HashSet<string> AllowedInboundMethods = new(StringComparer.Ordinal)
    {
        "ticket.issue",
        "tasks.status",
        "tasks.stop",
        "view.close",
        "host.shutdown"
    };

    private readonly int outFd;
    private readonly int inFd;
    private readonly bool ownsFds;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PipeFrame>> pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private Func<PipeFrame, CancellationToken, Task<object?>>? inboundHandler;
    private Action? onParentClosed;
    private Task? readerTask;
    private int closed;

    internal ShellPipe(int pipeOutFd, int pipeInFd, bool ownsFds = true)
    {
        PosixFd.SetCloseOnExec(pipeOutFd);
        PosixFd.SetCloseOnExec(pipeInFd);
        outFd = pipeOutFd;
        inFd = pipeInFd;
        this.ownsFds = ownsFds;
    }

    internal async Task SendHandoffAsync(int port, string instance, string version, string ticket)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { port, instance, version, ticket }, WireJson);
        await WriteLineRawAsync(payload, stop.Token);
    }

    internal void Start(Func<PipeFrame, CancellationToken, Task<object?>> handler, Action parentClosed)
    {
        inboundHandler = handler;
        onParentClosed = parentClosed;
        readerTask = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken token)
    {
        if (Volatile.Read(ref closed) != 0) throw new HostError("UNAVAILABLE", 503);
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PipeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        try
        {
            var paramEl = parameters is null
                ? (JsonElement?)null
                : JsonSerializer.SerializeToElement(parameters, WireJson);
            var frame = new PipeFrame(Id: id, Kind: "request", Method: method, Params: paramEl);
            await WriteFrameAsync(frame, token);
            using var reg = token.Register(() => tcs.TrySetCanceled(token));
            var reply = await tcs.Task;
            if (reply.Ok != true)
                throw new HostError(reply.Error ?? "UNAVAILABLE", 503);
            return reply.Result ?? default;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    internal Task SendEventAsync(string eventName, object? payload, CancellationToken token = default)
    {
        var el = payload is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(payload, WireJson);
        return WriteFrameAsync(new PipeFrame(Id: "evt-" + Guid.NewGuid().ToString("N")[..12], Kind: "event", Event: eventName, Payload: el), token);
    }

    private async Task WriteFrameAsync(PipeFrame frame, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, WireJson);
        if (bytes.Length > MaxFrameBytes)
            throw new HostError("BAD_INPUT", 400);
        await WriteLineRawAsync(bytes, token);
    }

    private async Task WriteLineRawAsync(byte[] payload, CancellationToken token)
    {
        if (payload.Length > MaxFrameBytes)
            throw new HostError("BAD_INPUT", 400);
        var line = new byte[payload.Length + 1];
        payload.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        await writeGate.WaitAsync(token);
        try
        {
            if (Volatile.Read(ref closed) != 0) throw new IOException("Pipe closed.");
            PosixFd.WriteAll(outFd, line);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private void ReadLoop()
    {
        var chunk = new byte[8192];
        var line = new MemoryStream(4096);
        var discarding = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var read = PosixFd.PollAndRead(inFd, chunk, 100);
                if (read < 0) continue;
                if (read == 0) break; // Parent EOF -> graceful shutdown (R-52).

                for (var i = 0; i < read; i++)
                {
                    var b = chunk[i];
                    if (b == (byte)'\n')
                    {
                        if (discarding)
                        {
                            discarding = false;
                            line.SetLength(0);
                            TryEmitProtocolError("FRAME_TOO_LARGE");
                            continue;
                        }
                        if (line.Length > 0)
                        {
                            var raw = line.ToArray();
                            line.SetLength(0);
                            DispatchFrame(raw);
                        }
                        continue;
                    }
                    if (discarding) continue;
                    if (line.Length >= MaxFrameBytes)
                    {
                        discarding = true;
                        line.SetLength(0);
                        continue;
                    }
                    line.WriteByte(b);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            CancelAllPending();
            if (!stop.IsCancellationRequested)
            {
                try { onParentClosed?.Invoke(); }
                catch { }
            }
        }
    }

    private void DispatchFrame(byte[] raw)
    {
        PipeFrame? frame;
        try
        {
            frame = JsonSerializer.Deserialize<PipeFrame>(raw, WireJson);
        }
        catch (JsonException)
        {
            TryEmitProtocolError("BAD_FRAME");
            return;
        }
        if (frame is null || !IsValidId(frame.Id) || frame.Kind is not ("request" or "response" or "event"))
        {
            TryEmitProtocolError("BAD_FRAME");
            return;
        }

        if (frame.Kind == "response")
        {
            if (pending.TryRemove(frame.Id, out var waiter))
                waiter.TrySetResult(frame);
            return;
        }

        if (frame.Kind == "event")
            return;

        // Inbound request: enforce strict least-privilege method allowlist (R-7, R-52).
        if (string.IsNullOrEmpty(frame.Method) || !AllowedInboundMethods.Contains(frame.Method))
        {
            _ = SendReplyAsync(frame.Id, ok: false, result: null, error: "DENIED");
            return;
        }

        var handler = inboundHandler;
        if (handler is null)
        {
            _ = SendReplyAsync(frame.Id, ok: false, result: null, error: "UNAVAILABLE");
            return;
        }

        // Dispatch concurrently so multiple Shell->Host and Host->Shell calls interleave freely.
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await handler(frame, stop.Token);
                await SendReplyAsync(frame.Id, ok: true, result: result, error: null);
            }
            catch (HostError err)
            {
                await SendReplyAsync(frame.Id, ok: false, result: null, error: err.Code);
            }
            catch (OperationCanceledException)
            {
                await SendReplyAsync(frame.Id, ok: false, result: null, error: "UNAVAILABLE");
            }
            catch (Exception)
            {
                await SendReplyAsync(frame.Id, ok: false, result: null, error: "UNAVAILABLE");
            }
        });
    }

    private async Task SendReplyAsync(string id, bool ok, object? result, string? error)
    {
        if (Volatile.Read(ref closed) != 0) return;
        try
        {
            var resultEl = result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(result, WireJson);
            await WriteFrameAsync(new PipeFrame(Id: id, Kind: "response", Ok: ok, Result: resultEl, Error: error), stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or HostError) { }
    }

    private void TryEmitProtocolError(string code)
    {
        if (Volatile.Read(ref closed) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await SendEventAsync("protocol.error", new { code }, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or HostError) { }
        });
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxIdLength && !id.Any(c => char.IsControl(c) || c > 127);

    private void CancelAllPending()
    {
        foreach (var kv in pending)
        {
            if (pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetResult(new PipeFrame(kv.Key, "response", Ok: false, Error: "UNAVAILABLE"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        await stop.CancelAsync();
        CancelAllPending();
        if (readerTask is not null)
        {
            try { await readerTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        }
        if (ownsFds)
        {
            PosixFd.Close(outFd);
            PosixFd.Close(inFd);
        }
        writeGate.Dispose();
        stop.Dispose();
    }
}
