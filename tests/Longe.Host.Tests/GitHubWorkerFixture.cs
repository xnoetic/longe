using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M19 #439, D-72, A-88. Longe.GitHub.Worker in a process of its own, spoken to the way the Host does.
/// Loading it here would put an application's code into the process that stands for Longe.</summary>
internal sealed class GitHubWorkerFixture : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly Process process;
    private long last;

    private GitHubWorkerFixture(Process process) => this.process = process;

    public static async Task<GitHubWorkerFixture> StartAsync(string home)
    {
        Directory.CreateDirectory(home);
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Path.Combine(FindRoot(output), "runtime", "app-worker", "Longe.GitHub.Worker", "bin",
            output.Parent!.Name, output.Name, "Longe.GitHub.Worker.dll");
        Assert.True(File.Exists(program), program);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(program);
        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var worker = new GitHubWorkerFixture(process);
        try
        {
            Assert.True((await worker.ExchangeAsync(new { longe = 1, home })).GetProperty("ready").GetBoolean());
            return worker;
        }
        catch
        {
            await worker.DisposeAsync();
            throw;
        }
    }

    public async Task<JsonElement> AskAsync(string? through, string operation, object input)
    {
        var id = ++last;
        var answer = await ExchangeAsync(new Dictionary<string, object?>
        {
            ["id"] = id, ["interface"] = through, ["operation"] = operation, ["input"] = input
        });
        Assert.Equal(id, answer.GetProperty("id").GetInt64());
        Assert.True(answer.TryGetProperty("output", out var output), operation);
        return output;
    }

    private async Task<JsonElement> ExchangeAsync(object message)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(Patience);
        return JsonDocument.Parse(line ?? throw new InvalidOperationException("The worker stopped.")).RootElement.Clone();
    }

    private static string FindRoot(DirectoryInfo from)
    {
        for (var at = from; at is not null; at = at.Parent)
            if (Directory.Exists(Path.Combine(at.FullName, "runtime", "app-worker"))) return at.FullName;
        throw new DirectoryNotFoundException("runtime/app-worker");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(Patience);
        }
        catch (Exception e) when (e is TimeoutException or IOException) { process.Kill(true); }
        process.Dispose();
    }
}
