using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Longe.AppWorker;

/// <summary>R-39, R-36 (#333). One request. <c>Interface</c> is null when the application's own page asks, otherwise the
/// interface it came through. For cross-application wiring calls, <c>CallerIdentity</c> is filled by Longe Host from the
/// verified requesting application (never from caller input); <c>CallerTrustedProxy</c> is set only by Host for trusted
/// bundled-workbench cross-source delegation.</summary>
public sealed record WorkerRequest(
    string? Interface,
    string Operation,
    JsonElement Input,
    string? CallerIdentity = null,
    bool CallerTrustedProxy = false);

/// <summary>Answers one request with exactly the output fields the manifest names, in at most 64 KiB of JSON
/// (R-36). Requests may overlap. An exception, or an answer that is larger, ends that request as failed, and
/// nothing else.</summary>
public delegate Task<JsonElement> WorkerAnswer(WorkerRequest request, CancellationToken stop);

/// <summary>D-99, R-38..R-42. The worker's side of its connection with Longe: one JSON document a line over
/// standard input and output. Longe starts the process, tells it where its private folder is and closes its
/// input when it has to stop.</summary>
public static class WorkerConnection
{
    // Longe gives a worker 10 seconds to get ready and 3 to stop.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(6), Leave = TimeSpan.FromSeconds(3);
    private const int MaxAnswer = 64 * 1024;
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex Escapes = new(@"\\(?:u([dD][89aAbB][0-9a-fA-F]{2})\\u([dD][c-fC-F][0-9a-fA-F]{2})|u([0-9A-Fa-f]{4})|.)");
    // R-38. Only the end of the process gives it back: a request that was not finished may still be writing.
    private static FileStream? held;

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
        if ((held = await HoldAsync(Path.TrimEndingDirectorySeparator(home) + ".lock",stop.Token)) == null) return 3;
        var answer = await open(home,stop.Token);
        Write(output,"{\"ready\":true}");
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
            if (new FileInfo(path).LinkTarget != null) return null;
            try
            {
                return OperatingSystem.IsWindows()
                    ? new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)
                    : new FileStream(path,new FileStreamOptions
                    {
                        Mode=FileMode.OpenOrCreate,Access=FileAccess.ReadWrite,Share=FileShare.None,
                        UnixCreateMode=UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
            }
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
            var callerIdentity = root.TryGetProperty("callerIdentity", out var callerEl) && callerEl.ValueKind == JsonValueKind.String
                ? callerEl.GetString()
                : null;
            var callerTrustedProxy = root.TryGetProperty("callerTrustedProxy", out var proxyEl) && proxyEl.ValueKind == JsonValueKind.True;
            var text = Text(await answer(new WorkerRequest(root.GetProperty("interface").GetString(),
                root.GetProperty("operation").GetString()!,root.GetProperty("input").Clone(),callerIdentity,callerTrustedProxy),stop));
            if (Encoding.UTF8.GetByteCount(text) > MaxAnswer) throw new InvalidOperationException("An answer holds at most 64 KiB.");
            Write(output,"{\"id\":" + id + ",\"output\":" + text + "}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Longe discards this. It helps when the program is started by hand.
            Console.Error.WriteLine(error);
            if (id != null) Write(output,"{\"id\":" + id + ",\"failed\":true}");
        }
    }

    // Longe counts bytes, and a page escapes only what JSON itself asks for. Every encoder that comes with .NET
    // escapes more, by a list that changes: wide spaces and all characters beyond the basic plane are on it. So
    // what need not be escaped is put back (preserving valid surrogate pairs as UTF-8 while keeping lone surrogates
    // escaped), and a text that fitted into a request fits into the answer.
    private static string Text(JsonElement answer) => Escapes.Replace(JsonSerializer.Serialize(answer,Relaxed),found =>
    {
        if (found.Groups[1].Success)
            return char.ConvertFromUtf32(char.ConvertToUtf32((char)Convert.ToInt32(found.Groups[1].Value,16),
                (char)Convert.ToInt32(found.Groups[2].Value,16)));
        return found.Groups[3].Success && (char)Convert.ToInt32(found.Groups[3].Value,16) is >= ' ' and not ('"' or '\\') and var plain &&
            !char.IsSurrogate(plain) ? plain.ToString() : found.Value;
    });

    private static void Write(Stream output, string message)
    {
        var line = Encoding.UTF8.GetBytes(message + "\n");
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
