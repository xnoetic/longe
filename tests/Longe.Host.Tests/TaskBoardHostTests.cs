using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>Collaboration CR-28 / CA-37 · #234. Protects taskboard-v1.json in StorageCleaner Layer 4.</summary>
public sealed class TaskBoardHostTests : IAsyncDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-tb-host-" + Guid.NewGuid().ToString("N"));

    public TaskBoardHostTests() => Directory.CreateDirectory(home);

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(home, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CA37_TaskBoardStateFile_IsLayer4ProtectedAndNeverDeleted()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var tbFile = Path.Combine(store, StorageCleaner.ProtectedTaskBoardFile);
        const string content = "{\"version\":1,\"boardRevision\":1,\"cards\":[]}";
        File.WriteAllText(tbFile, content);
        var tmpFile = Path.Combine(store, ".longe-leftover.tmp");
        File.WriteAllText(tmpFile, "tmp");

        var oldTime = DateTime.UtcNow.AddDays(-60);
        File.SetLastWriteTimeUtc(tbFile, oldTime);
        File.SetLastWriteTimeUtc(tmpFile, oldTime);

        Assert.True(StorageCleaner.IsLayer4ProtectedStoreFile(tbFile));

        await using var health = new StorageHealth(home);
        var settings = new ShellSettings(home);
        await using var cleaner = new StorageCleaner(home, health, settings, () => store, () => null, () => [], enableAutoTimer: false);

        var overview = cleaner.GetOverview();
        Assert.True(overview.SessionsAndReceiptsBytes >= content.Length);

        var scan = cleaner.Scan(new StorageScanInput("all_inactive", 1));
        Assert.Equal(1, scan.SafeResiduals.Count);
        cleaner.Execute(new StorageCleanInput(scan.ScanId, scan.Generation, IncludeSafeResiduals: true));

        Assert.True(File.Exists(tbFile));
        Assert.Equal(content, File.ReadAllText(tbFile));
        Assert.False(File.Exists(tmpFile));
        Assert.True(cleaner.Audit().Healthy);
    }

    [Fact]
    public void CA37_TaskBoardServiceChannels_EnforceExactTrustBoundary()
    {
        Assert.Equal("agent@1", ServiceProtocol.Required("taskBoard", owner: false));
        Assert.Null(ServiceProtocol.Required("taskBoard", owner: true));
        Assert.Equal("agent@1", ServiceProtocol.Required("taskBoardAuth", owner: true));
        Assert.Null(ServiceProtocol.Required("taskBoardAuth", owner: false));
    }
}
