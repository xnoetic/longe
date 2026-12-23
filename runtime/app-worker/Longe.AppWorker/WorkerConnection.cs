using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Longe.AppWorker;

/// <summary>R-39. One request. <c>Interface</c> is null when the application's own page asks, otherwise the
/// interface it came through. It never says which application is asking.</summary>
public sealed record WorkerRequest(string? Interface, string Operation, JsonElement Input);

/// <summary>Answers one request with exactly the output fields the manifest names. Requests may overlap. An
/// exception ends that request as failed, and nothing else.</summary>
public delegate Task<JsonElement> WorkerAnswer(WorkerRequest request, CancellationToken stop);

/// <summary>D-99, R-38..R-42. The worker's side of its connection with Longe: one JSON document a line over
/// standard input and output. Longe starts the process, tells it where its private folder is and closes its
/// input when it has to stop.</summary>
public static class WorkerConnection
{
    // Longe gives a worker 10 seconds to get ready and 3 to stop.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(6), Leave = TimeSpan.FromSeconds(3);

    /// <summary>Runs until Longe closes the connection, also because Longe itself is gone. <c>open</c> receives
    /// the private folder, already locked for this process, and prepares whatever answering needs.</summary>
    /// <returns>The exit code. Not 0 when it never got ready.</returns>
    public static async Task<int> RunAsync(Func<string,CancellationToken,Task<WorkerAnswer>> open)
    {
        using var output = Console.OpenStandardOutput();
        // Only this class writes to the connection. Whatever else prints goes to the discarded error output.
        Console.SetOut(Console.Error);
        var lines = Channel.CreateUnbounded<string>(new() { SingleReader=true,SingleWriter=true });
        using var stop = new CancellationTokenSource();
        // A thread of its own: a request that blocks every other one still cannot keep the process alive.
        new Thread(() => Listen(lines.Writer,stop)) { IsBackground=true,Name="Longe" }.Start();

        if (Folder(await FirstAsync(lines.Reader)) is not { } home) return 2;
        using var held = await HoldAsync(home + ".lock",stop.Token);
        if (held == null) return 3;
        var answer = await open(home,stop.Token);
        Write(output,new { ready=true });
        var running = new List<Task>();
        await foreach (var line in lines.Reader.ReadAllAsync())
        {
            running.RemoveAll(task => task.IsCompleted);
            running.Add(Task.Run(() => AnswerAsync(output,answer,line,stop.Token)));
        }
        await Task.WhenAny(Task.WhenAll(running),Task.Delay(Leave));
        return 0;
    }

    private static void Listen(ChannelWriter<string> lines, CancellationTokenSource stop)
    {
        using var input = new StreamReader(Console.OpenStandardInput(),Encoding.UTF8);
        while (input.ReadLine() is { } line) lines.TryWrite(line);
        lines.TryComplete();
        try { _ = stop.CancelAsync(); }
        catch (ObjectDisposedException) { return; }
        Thread.Sleep(Leave);
        Environment.Exit(0);
    }

    private static async Task<string?> FirstAsync(ChannelReader<string> lines) =>
        await lines.WaitToReadAsync() && lines.TryRead(out var line) ? line : null;

    private static string? Folder(string? line)
    {
        try
        {
            using var document = JsonDocument.Parse(line ?? "");
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("longe",out var version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number == 1 &&
                root.TryGetProperty("home",out var home) && home.ValueKind == JsonValueKind.String ? home.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // R-38. The one before may still be stopping. Two never touch the same files, so this one waits for it.
    private static async Task<FileStream?> HoldAsync(string path, CancellationToken stop)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); !stop.IsCancellationRequested && waited.Elapsed < Patience;)
        {
            try { return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
            catch (IOException) { await Task.Delay(50,CancellationToken.None); }
        }
        return null;
    }

    private static async Task AnswerAsync(Stream output, WorkerAnswer answer, string line, CancellationToken stop)
    {
        long? id = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            id = root.GetProperty("id").GetInt64();
            var value = await answer(new WorkerRequest(root.GetProperty("interface").GetString(),
                root.GetProperty("operation").GetString()!,root.GetProperty("input").Clone()),stop);
            Write(output,new { id,output=value });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Longe discards this. It helps when the program is started by hand.
            Console.Error.WriteLine(error);
            if (id != null) Write(output,new { id,failed=true });
        }
    }

    private static void Write<T>(Stream output, T message)
    {
        byte[] line = [..JsonSerializer.SerializeToUtf8Bytes(message),(byte)'\n'];
        try
        {
            lock (output)
            {
                output.Write(line);
                output.Flush();
            }
        }
        // Longe is gone. The closed input ends this process.
        catch (IOException) { }
    }
}
