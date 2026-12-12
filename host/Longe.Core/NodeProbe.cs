using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>IO boundary for S-1/S-2. Only receives admitted, locally signed development packages.</summary>
public interface IStartupProbe
{
    Task<bool> StartAsync(VerifiedPackage candidate, Draft copy);
}

/// <summary>
/// Starts the same draft reader as the editor in a short-lived child. The child sees a JSON copy,
/// no arguments containing user data, no inherited credentials and no path to the profile.
/// Node permissions alone are not a sandbox for third-party programs. Those are out of scope.
/// </summary>
public sealed class NodeProbe : IStartupProbe
{
    public async Task<bool> StartAsync(VerifiedPackage candidate, Draft copy)
    {
        var executable = Environment.GetEnvironmentVariable("LONGE_NODE");
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
            throw new InvalidOperationException("No local application runtime.");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment.Clear();
        foreach (var arg in new[] { "--permission", "--no-addons", "--disable-proto=throw",
            "--disallow-code-generation-from-strings", "--input-type=module", "--max-old-space-size=48", "-" })
            start.ArgumentList.Add(arg);

        using var proc = Process.Start(start) ?? throw new IOException("Runtime unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var discard = proc.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var output = proc.StandardOutput.ReadToEndAsync();
            var input = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(copy, DevelopmentProfile.Json));
            var nonce = Guid.NewGuid().ToString("N");
            var source = candidate.Bundle.Runtime + "\n" + $$"""
                const snapshot = JSON.parse(Buffer.from('{{input}}', 'base64').toString('utf8'))
                const opened = openWorkbench(Object.freeze(snapshot))
                if (opened.text === snapshot.text && opened.revision === snapshot.revision)
                  process.stdout.write('ready:{{nonce}}')
                """;
            await proc.StandardInput.WriteAsync(source.AsMemory(), deadline.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(deadline.Token);
            await discard;
            var line = await output;
            return proc.ExitCode == 0 && line == "ready:" + nonce;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // Timeout alone is not evidence. A trial is known to have stopped only after WaitForExit.
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
            return false;
        }
    }
}
