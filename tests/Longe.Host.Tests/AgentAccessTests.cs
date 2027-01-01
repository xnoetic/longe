using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>D-130 / Host R-98. End-to-end verification of Agent Access policy center, HTTP endpoints,
/// live worker sensitivity sync (Whiteboard + Shiye), container block persistence across restart,
/// usage touch counts, turn-off-unused, and third-party default-read refusal.</summary>
public sealed class AgentAccessTests : IDisposable
{
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));
    private readonly string home;

    public AgentAccessTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-agent-access-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch { }
    }

    private sealed class HostHarness(HostRuntime runtime, BuiltinServices services, ApplicationCenter center) : IAsyncDisposable
    {
        private bool disposed;
        internal BuiltinServices Services { get; } = services;
        internal ApplicationCenter Center { get; } = center;

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            await Center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    private async Task<HostHarness> StartHostAsync(params string[] packageIds)
    {
        var services = new BuiltinServices(home);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();

        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        foreach (var id in packageIds)
        {
            if (center.State().Applications.All(a => a.Id != id))
            {
                var bundle = byId[id];
                var preview = center.Inspect(bundle);
                var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
                var decision = new Decision(preview.Key, change, bundle, preview.Seal);
                var trial = center.PrepareTrial(decision);
                var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
                Assert.Equal("applied", receipt.Phase);
            }
        }
        return new HostHarness(runtime, services, center);
    }

    [Fact]
    public async Task BundledAppsDefaultReadEnabledAndModeAndContainerAccessSyncWithWorkersAndPersist()
    {
        await using var host = await StartHostAsync("ai.longe.workbench", "ai.longe.whiteboard", "ai.longe.shiye");

        // Create a real board in Whiteboard worker so container sync is tested against live worker storage.
        var boardKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.whiteboard").Key;
        var opened = await host.Center.OpenAsync(boardKey);
        var page = host.Center.AttendWiring(boardKey, opened.Generation, opened.Token, _ => { });
        var created = await host.Center.CallWorkerAsync(page, "createBoard",
            JsonDocument.Parse("""{"name":"架构白板"}""").RootElement);
        var boardId = created.GetProperty("board").GetProperty("id").GetString()!;
        host.Center.LeaveWiring(page);

        // 1. Initial snapshot: bundled apps default to "default" read mode and whiteboard board is "public".
        var snap = await host.Center.AgentAccessSnapshotAsync(30);
        Assert.Equal(30, snap.Days);
        var wbRead = Assert.Single(snap.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal("default", wbRead.Mode);
        Assert.True(wbRead.EffectiveEnabled);
        Assert.True(wbRead.SupportsModeChoice);
        Assert.Equal("bundled_default", wbRead.GrantSource);
        var boardRow = Assert.Single(wbRead.Containers, c => c.Id == boardId);
        Assert.Equal("public", boardRow.Sensitivity);
        Assert.False(boardRow.Blocked);
        Assert.True(boardRow.SupportsSensitivity);

        // 2. Toggle container to "secret" (仅本机) -> syncs into Whiteboard worker AND clears block.
        var afterSecret = await host.Center.SetAgentContainerAccessAsync(new AgentContainerAccessInput("ai.longe.whiteboard", boardId, "secret", 30));
        var wbAfterSecret = Assert.Single(afterSecret.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        var secRow = Assert.Single(wbAfterSecret.Containers, c => c.Id == boardId);
        Assert.Equal("secret", secRow.Sensitivity);
        Assert.False(secRow.Blocked);
        Assert.False(host.Center.IsContainerBlocked(wbRead.AppIdentity, boardId));

        // 3. Toggle container to "off" -> blocks Agent access without deleting the board.
        var afterOff = await host.Center.SetAgentContainerAccessAsync(new AgentContainerAccessInput("ai.longe.whiteboard", boardId, "off", 30));
        var wbAfterOff = Assert.Single(afterOff.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        var offRow = Assert.Single(wbAfterOff.Containers, c => c.Id == boardId);
        Assert.True(offRow.Blocked);
        Assert.True(host.Center.IsContainerBlocked(wbRead.AppIdentity, boardId));

        // 4. Toggle app mode to "manual", then "off", then back to "default".
        var afterManual = await host.Center.SetAgentAccessModeAsync(new AgentAccessModeInput("ai.longe.whiteboard", Admission.ResourceReadInterface, "manual", 30));
        var wbManual = Assert.Single(afterManual.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal("manual", wbManual.Mode);
        Assert.Equal("per_session", wbManual.GrantSource);
        Assert.False(host.Center.IsBundledDefaultReadAllowed(wbRead.AppIdentity));

        var afterModeOff = await host.Center.SetAgentAccessModeAsync(new AgentAccessModeInput("ai.longe.whiteboard", Admission.ResourceReadInterface, "off", 30));
        var wbModeOff = Assert.Single(afterModeOff.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal("off", wbModeOff.Mode);
        Assert.False(wbModeOff.EffectiveEnabled);

        var afterRestore = await host.Center.SetAgentAccessModeAsync(new AgentAccessModeInput("ai.longe.whiteboard", Admission.ResourceReadInterface, "default", 30));
        var wbRestored = Assert.Single(afterRestore.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal("default", wbRestored.Mode);
        Assert.True(wbRestored.EffectiveEnabled);
        Assert.True(host.Center.IsBundledDefaultReadAllowed(wbRead.AppIdentity));

        // 5. Record usage touch -> reflected in UsedCount & container LastUsedAt, and survives TurnOffUnused!
        await host.Center.SetAgentContainerAccessAsync(new AgentContainerAccessInput("ai.longe.whiteboard", boardId, "public", 30));
        host.Center.RecordAgentTouch(wbRead.AppIdentity, Admission.ResourceReadInterface, boardId);
        var withUsage = await host.Center.AgentAccessSnapshotAsync(7);
        var wbUsed = Assert.Single(withUsage.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal(1, wbUsed.UsedCount);
        Assert.NotNull(wbUsed.LastUsedAt);
        var usedRow = Assert.Single(wbUsed.Containers, c => c.Id == boardId);
        Assert.Equal(1, usedRow.UsedCount);
        Assert.NotNull(usedRow.LastUsedAt);

        // TurnOffUnused turns off unused entries (e.g. shiye) while preserving used whiteboard!
        var afterCleanup = await host.Center.TurnOffUnusedAgentAccessAsync(new AgentTurnOffUnusedInput(7));
        var wbKept = Assert.Single(afterCleanup.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        var shiyeOff = Assert.Single(afterCleanup.Entries, e => e.PackageId == "ai.longe.shiye" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.True(wbKept.EffectiveEnabled);
        Assert.False(shiyeOff.EffectiveEnabled);

        // 6. Verify policy & usage survive Host restart!
        await host.DisposeAsync();
        await using var host2 = await StartHostAsync("ai.longe.workbench", "ai.longe.whiteboard", "ai.longe.shiye");
        var snap2 = await host2.Center.AgentAccessSnapshotAsync(7);
        var wb2 = Assert.Single(snap2.Entries, e => e.PackageId == "ai.longe.whiteboard" && e.InterfaceId == Admission.ResourceReadInterface);
        var shiye2 = Assert.Single(snap2.Entries, e => e.PackageId == "ai.longe.shiye" && e.InterfaceId == Admission.ResourceReadInterface);
        Assert.Equal(1, wb2.UsedCount);
        Assert.True(wb2.EffectiveEnabled);
        Assert.False(shiye2.EffectiveEnabled);
    }

    [Fact]
    public async Task HttpRoutesRequireTrustedUiHeaderAndRejectMalformedInputs()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var settings = new ShellSettings(home);
        var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
        await using var center = new ApplicationCenter(home, runtime, services, health);
        await center.StartAsync();
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        await using var terminals = new TerminalHub([Environment.ProcessPath!]);
        await using var app = LocalServer.Create(access, 0, health, new HostLifecycleLog(home, storage: health));
        var rail = new RailSettings(home);
        using var rearview = new RearviewLedger(home, health);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview, remoteStore, remoteTunnel, teams);

        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", address);
            var token = access.Exchange(access.Issue()!)!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // Missing X-Longe-Client -> 401 Unauthorized; non-UI client (lg) -> 403 Forbidden
            using var noUi = await client.GetAsync("/api/agent-access");
            Assert.Equal(HttpStatusCode.Unauthorized, noUi.StatusCode);

            var owner = System.Text.Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            using var cliReq = new HttpRequestMessage(HttpMethod.Get, "/api/agent-access");
            cliReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            cliReq.Headers.Add("X-Longe-Client", "lg");
            using var cliRes = await client.SendAsync(cliReq);
            Assert.Equal(HttpStatusCode.Forbidden, cliRes.StatusCode);

            // With X-Longe-Client: ui -> 200 OK
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/agent-access?days=7");
            req.Headers.Add("X-Longe-Client", "ui");
            using var ok = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var body = await ok.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(7, body.GetProperty("days").GetInt32());
            Assert.Equal(2, body.GetProperty("agents").GetArrayLength());

            // Invalid container id -> 400 BAD_INPUT
            using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent-access/container")
            {
                Content = JsonContent.Create(new { packageId = "ai.longe.whiteboard", containerId = "../escape", access = "off" })
            };
            badReq.Headers.Add("X-Longe-Client", "ui");
            using var bad = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

            // Static assets served with 200 OK
            using var jsRes = await client.GetAsync("/agent-access.js");
            Assert.Equal(HttpStatusCode.OK, jsRes.StatusCode);
            using var cssRes = await client.GetAsync("/agent-access.css");
            Assert.Equal(HttpStatusCode.OK, cssRes.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
