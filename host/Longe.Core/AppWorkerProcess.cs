using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Longe.Core;

/// <summary>R-38, R-41. One worker process and the lines exchanged with it: one JSON document a line, over its
/// standard input and output. It is told where its private folder is, and nothing else about Longe. Longe never
/// loads its assemblies.</summary>
internal sealed class WorkerProcess
{
    private const int MaxLine = 1024 * 1024;
    private static readonly TimeSpan Drain = TimeSpan.FromSeconds(1);
    private static readonly string[] Passed = ["HOME","LANG","LC_ALL","LC_CTYPE","TMPDIR","TZ"];

    private readonly Process process;
    private readonly Action ready;
    private readonly Action<long,JsonElement?> answered;
    private readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>(new() { SingleReader=true });
    private readonly CancellationTokenSource gone = new();
    private volatile bool stopping;

    private WorkerProcess(Process process, Action ready, Action<long,JsonElement?> answered)
    {
        (this.process,this.ready,this.answered) = (process,ready,answered);
        Id = process.Id;
        Exited = LeaveAsync(Task.WhenAll(WriteAsync(),ReadAsync(),DiscardAsync()));
    }

    /// <summary>Completes when the process is gone and everything it wrote before has been handled.</summary>
    internal Task Exited { get; }
    internal int Id { get; }

    internal static WorkerProcess Start(string starter, string settings, string entry, string home,
        Action ready, Action<long,JsonElement?> answered)
    {
        var info = new ProcessStartInfo(starter)
        {
            UseShellExecute=false, WorkingDirectory=home,
            RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true
        };
        foreach (var argument in new[] { "exec","--runtimeconfig",settings,entry }) info.ArgumentList.Add(argument);
        // D-72. Longe's own variables and any key in the user's shell stay out. Only what is listed goes in.
        info.Environment.Clear();
        foreach (var name in Passed)
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        // No debugger, profiler or diagnostics socket in a process nobody attaches to.
        info.Environment["DOTNET_EnableDiagnostics"] = "0";
        var worker = new WorkerProcess(Process.Start(info) ?? throw new IOException("Not started."),ready,answered);
        worker.Send(JsonSerializer.SerializeToUtf8Bytes(new WorkerStartMessage(1,home),CoreJsonContext.Strict.WorkerStartMessage));
        return worker;
    }

    internal void Send(byte[] line) => outgoing.Writer.TryWrite([..line,(byte)'\n']);

    /// <summary>R-38. Closing its input is the request to stop. What was not written yet is not sent any more.</summary>
    internal void Stop()
    {
        stopping = true;
        outgoing.Writer.TryComplete();
    }

    /// <summary>R-38. Ends it together with everything it started.</summary>
    internal void Kill()
    {
        try { process.Kill(entireProcessTree:true); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It is gone already, or what it started could not be listed. Then at least the process itself ends:
            // it was halted for the listing and would never leave by itself.
            try { process.Kill(); }
            catch (Exception again) when (again is InvalidOperationException or Win32Exception) { }
        }
    }

    // A worker that does not read keeps this waiting, and nothing else.
    private async Task WriteAsync()
    {
        try
        {
            await using var input = process.StandardInput.BaseStream;
            await foreach (var line in outgoing.Reader.ReadAllAsync())
            {
                if (stopping) break;
                await input.WriteAsync(line,gone.Token);
                await input.FlushAsync(gone.Token);
            }
        }
        // It no longer reads. Its exit says the rest.
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
    }

    private async Task LeaveAsync(Task exchange)
    {
        await process.WaitForExitAsync();
        outgoing.Writer.TryComplete();
        // Something it started may still hold its pipes open. Longe does not wait for that.
        gone.CancelAfter(Drain);
        await exchange;
        gone.Dispose();
        process.Dispose();
    }

    private async Task ReadAsync()
    {
        await using var output = process.StandardOutput.BaseStream;
        var buffer = new byte[16 * 1024];
        var length = 0;
        try
        {
            while (await output.ReadAsync(buffer.AsMemory(length),gone.Token) is var count and > 0)
            {
                var start = 0;
                var fresh = length;
                length += count;
                while (buffer.AsSpan(fresh,length - fresh).IndexOf((byte)'\n') is var end and >= 0)
                {
                    Handle(buffer.AsMemory(start,fresh + end - start));
                    start = fresh = fresh + end + 1;
                }
                buffer.AsSpan(start,length - start).CopyTo(buffer);
                length -= start;
                if (length < buffer.Length) continue;
                if (length >= MaxLine)
                {
                    Kill();
                    return;
                }
                Array.Resize(ref buffer,buffer.Length * 2);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
    }

    // Never kept or logged: it may hold what the user stored there.
    private async Task DiscardAsync()
    {
        await using var errors = process.StandardError.BaseStream;
        try { await errors.CopyToAsync(Stream.Null,gone.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
    }

    // A line that is neither says nothing. The time limits still end what waits for it.
    private void Handle(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("ready",out var first) && first.ValueKind == JsonValueKind.True) ready();
            else if (root.TryGetProperty("id",out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number))
                answered(number,root.TryGetProperty("output",out var output) ? output.Clone() : null);
        }
        // The second is a name or a text with half of a character in it.
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
    }
}
