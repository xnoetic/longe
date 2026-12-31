using System.Diagnostics;
using Longe.LocalStorage;

namespace Longe.Agent.Tests;

// R-22, S-41. Use the synthetic test output directory, not a sibling of a
// temporary project: the latter is itself an explicitly writable tree.
public sealed class CommandSandboxTests : IDisposable
{
    private readonly DirectoryInfo test = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "scope-" + Wire.Id()));
    private string Root => Path.Combine(test.FullName, "project \"(allow default)\" 中文");
    private string Outside => Path.Combine(test.FullName, "outside");

    public CommandSandboxTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Outside);
    }

    public void Dispose() => test.Delete(recursive: true);

    private static ProcessStartInfo Info(string directory, string command)
    {
        var info = new ProcessStartInfo("/bin/bash") { WorkingDirectory = directory, ArgumentList = { "-c", command } };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["TMPDIR"] = CommandSandbox.TemporaryDirectory;
        return info;
    }

    private async Task<(int Code, string Output)> Execute(string script, bool restricted = true)
    {
        var root = LocalRealPath.CanonicalizeExisting(Root);
        var id = LocalPathProbe.Inspect(root).Identity;
        await using var command = new CommandProcess(Info(root, script), id, restricted ? root : null, restricted ? id : null);
        command.Start();
        var output = command.StandardOutput.ReadToEndAsync();
        return (await command.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)), await output);
    }

    [Fact]
    public async Task S41_ProjectAndSystemTempAreWritableOutsideReadAndNetworkRemainAvailable()
    {
        Assert.True(CommandSandbox.Available);
        File.WriteAllText(Path.Combine(Outside, "readable"), "read-only");
        var temp = Path.Combine(CommandSandbox.TemporaryDirectory, "test-" + Wire.Id());
        try
        {
            var result = await Execute($"set -e; echo inner > inside; echo temporary > '{temp}'; cat ../outside/readable");
            Assert.Equal((0, "read-only"), result);
            Assert.Equal("inner\n", File.ReadAllText(Path.Combine(Root, "inside")));
            Assert.Equal("temporary\n", File.ReadAllText(temp));
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var sent = await Execute($"echo network > /dev/tcp/127.0.0.1/{port}");
                Assert.Equal((0, ""), sent);
                using var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4));
                using var reader = new StreamReader(connection.GetStream());
                Assert.Equal("network", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)));
            }
            finally { listener.Stop(); }
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public async Task S41_SymlinksAndChildShellsDoNotExpandWritesAndOneUnrestrictedLaunchDoesNotPersist()
    {
        var sensitive = Path.Combine(Outside, "original");
        File.WriteAllText(sensitive, "unchanged");
        Directory.CreateSymbolicLink(Path.Combine(Root, "escape"), Outside);
        foreach (var script in new[] { "echo x > ../outside/new", "echo x > escape/original",
            "/bin/bash -c 'echo x > ../outside/new'", "rm ../outside/original", "mv ../outside/original here" })
        {
            var denied = await Execute(script);
            Assert.NotEqual(0, denied.Code);
            Assert.True(CommandSandbox.MayBeWriteDenied(denied.Code, denied.Output), denied.Output);
            Assert.Equal("unchanged", File.ReadAllText(sensitive));
            Assert.False(File.Exists(Path.Combine(Outside, "new")));
        }
        Assert.Equal(0, (await Execute("echo allowed > ../outside/original", restricted: false)).Code);
        Assert.NotEqual(0, (await Execute("echo blocked > ../outside/original")).Code);
        Assert.Equal("allowed\n", File.ReadAllText(sensitive));
        Assert.False(CommandSandbox.MayBeWriteDenied(0, "Operation not permitted"));
        Assert.False(CommandSandbox.MayBeWriteDenied(1, "not found"));
    }

    [Fact]
    public async Task S41_TmpdirEnvironmentCannotGrantAnAdditionalWritableRoot()
    {
        var root = LocalRealPath.CanonicalizeExisting(Root);
        var id = LocalPathProbe.Inspect(root).Identity;
        var info = Info(root, "echo x > \"$TMPDIR/injected\"");
        info.Environment["TMPDIR"] = Outside;
        await using var command = new CommandProcess(info, id, root, id);
        command.Start();
        Assert.NotEqual(0, await command.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(Path.Combine(Outside, "injected")));
    }

    [Fact]
    public async Task S41_ProbeAndInvalidScopesFailClosed()
    {
        Assert.Null(CommandSandbox.Probe(Path.Combine(Root, "absent")));
        Assert.Null(CommandSandbox.Probe("/usr/bin/false"));
        var id = LocalPathProbe.Inspect(Root).Identity;
        var other = LocalPathProbe.Inspect(Outside).Identity;
        var info = Info(Root, "echo x > ran");
        Assert.Throws<CommandSandboxUnavailableException>(() => new CommandProcess(info, id, Root));
        Assert.Throws<CommandSandboxUnavailableException>(() => new CommandProcess(info, id, null, id));
        await using var replaced = new CommandProcess(info, id, Root, other);
        Assert.Throws<CommandDirectoryChangedException>(replaced.Start);
        await using var escaped = new CommandProcess(info, id, Outside, other);
        Assert.Throws<CommandDirectoryChangedException>(escaped.Start);
        Assert.False(File.Exists(Path.Combine(Root, "ran")));
    }
}
