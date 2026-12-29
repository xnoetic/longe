using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// D-113, R-12, R-58 (#303). Trusted Host-only single archived-session permanent deletion route
// (`/api/storage/sessions/delete`), confirmation & STORAGE_PAUSED enforcement, #160 storage audit
// zero-orphan verification (live & offline), and Layer 4 protection of `.deleting` markers.
public sealed class SessionDeletionHostTests : IAsyncDisposable
{
    private const long TB = 1_000_000_000_000;
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-del-host-" + Guid.NewGuid().ToString("N"));

    public SessionDeletionHostTests() => DevelopmentProfile.InitializeHost(home);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(home))
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
        return ValueTask.CompletedTask;
    }

    private sealed class FakeVolume : IStorageVolume
    {
        public (long Free, long Total)? Measure() => (TB / 2, TB);
        public void TryWrite() { }
    }

    private sealed class DiskFull() : IOException("/tmp/disk: No space left on device", 28);

    private sealed class HostGate(StorageHealth h) : IStorageGate
    {
        public bool AllowsRequest => h.Admits(StorageWork.Request);
        public bool AllowsAutomatic => h.Admits(StorageWork.Automatic);
        public bool AllowsChange => h.Admits(StorageWork.Change);
        public bool Report(Exception error, string domain) => h.Report(error, domain);
    }

    private sealed class EchoModel(params Func<Turn, Completion>[] steps) : IModel
    {
        private int at;
        public ModelProfile Profile { get; } = new("helper", "本地模型", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token) =>
            Task.FromResult(steps[Math.Min(at++, steps.Length - 1)](turn));
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);

    private static async Task<JsonElement> WaitIdle(AgentDesk desk, string sid)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var snap = Call(desk, "snapshot", new { session = sid });
            if (!snap.GetProperty("busy").GetBoolean()) return snap;
            await Task.Delay(10, cts.Token);
        }
    }

    private static string AttachText(AgentDesk desk, string sid, string name, string body)
    {
        var attId = Guid.NewGuid().ToString("N");
        var raw = Encoding.UTF8.GetBytes(body);
        var snap = Call(desk, "snapshot", new { session = sid });
        Call(desk, "attach", new
        {
            session = sid,
            id = attId,
            version = snap.GetProperty("draftVersion").GetInt64(),
            name,
            type = "text/plain",
            size = raw.Length,
            offset = 0,
            data = Convert.ToBase64String(raw)
        });
        return attId;
    }

    [Fact]
    public async Task HostTrustedRoute_RequiresUiClientConfirmationArchivedIdleAndLeavesZeroAuditOrphans()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var projectDir = Directory.CreateDirectory(Path.Combine(home, "proj")).FullName;

        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);

        var model = new EchoModel(
            _ => new Completion("", [new ToolCall("c1", "run_command",
                JsonSerializer.Serialize(new { command = "python3 -c \"for i in range(900): print(f'HOST_DEL_{i:04d}_' + 'Q'*60)\"", timeoutSeconds = 20 }))], new(10, 5)),
            _ => new Completion("命令完成。", [], new(10, 5)),
            _ => new Completion("第二条完成。", [], new(10, 5)));

        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        { Storage = new HostGate(health) };

        await using var desk = new AgentDesk(binding, [new PracticeModel(), model]);

        // Create parent session with shared attachment (forked to child), exclusive attachment, and exclusive command artifact.
        var parentId = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = parentId });
        var snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "project", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), root = projectDir }, owner: true);
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "route", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "access", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), mode = "full" }, owner: true);

        var sharedAttId = AttachText(desk, parentId, "shared.txt", "HOST_SHARED_ATTACHMENT");
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "draft", new { session = parentId, version = snap.GetProperty("draftVersion").GetInt64(), text = "第一轮" });
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "submit", new
        {
            session = parentId,
            request = Guid.NewGuid().ToString("N"),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "helper",
            text = "第一轮",
            write = false,
            attachments = new[] { sharedAttId }
        });
        var done1 = await WaitIdle(desk, parentId);
        var forkSeq = done1.GetProperty("seq").GetInt64();

        var childId = Guid.NewGuid().ToString("N");
        Call(desk, "fork", new { session = parentId, expected = forkSeq, child = childId });

        var exclAttId = AttachText(desk, parentId, "only-parent.txt", "HOST_EXCLUSIVE_ATTACHMENT");
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "draft", new { session = parentId, version = snap.GetProperty("draftVersion").GetInt64(), text = "第二轮" });
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "submit", new
        {
            session = parentId,
            request = Guid.NewGuid().ToString("N"),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "helper",
            text = "第二轮",
            write = false,
            attachments = new[] { exclAttId }
        });
        var done2 = await WaitIdle(desk, parentId);

        // Add sidecar + group + tag
        var sidecarSnap = ActiveWorkSnapshot.Empty(done2.GetProperty("seq").GetInt64(), 0)
            with { OriginalRequest = new("host sidecar", 2) };
        Assert.True(ActiveWorkSidecar.TrySave(store, parentId, sidecarSnap, storage: null));
        Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = 0L, name = "宿主待删组", sessions = new[] { parentId } });

        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => desk, () => ["signed@owner"], enableAutoTimer: false);

        // Start real LocalServer and map the production deletion route.
        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0, health);
        StorageCleaner.MapDeletionRoute(app, cleaner);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uiToken = access.Exchange(access.Issue()!)!;
            var lgToken = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            async Task<HttpResponseMessage> PostDelete(object payload, string? clientHeader = "ui", string? bearer = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/storage/sessions/delete")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                else if (clientHeader != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
                req.Headers.Add("Origin", address);
                if (clientHeader != null) req.Headers.Add("X-Longe-Client", clientHeader);
                return await client.SendAsync(req);
            }

            var unarchSeq = Call(desk, "snapshot", new { session = parentId }).GetProperty("seq").GetInt64();

            // 1. Missing X-Longe-Client -> 401 UNAUTHORIZED
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDelete(new { session = parentId, expected = unarchSeq, confirmed = true }, clientHeader: null)).StatusCode);

            // 2. lg CLI bearer -> 403 DENIED (must come from trusted UI)
            Assert.Equal(HttpStatusCode.Forbidden, (await PostDelete(new { session = parentId, expected = unarchSeq, confirmed = true }, clientHeader: "lg", bearer: lgToken)).StatusCode);

            // 3. Trusted UI without second confirmation (`confirmed: false`) -> 409 BAD_INPUT
            var noConfirm = await PostDelete(new { session = parentId, expected = unarchSeq, confirmed = false });
            Assert.Equal(HttpStatusCode.Conflict, noConfirm.StatusCode);
            Assert.Contains("BAD_INPUT", await noConfirm.Content.ReadAsStringAsync());

            // 4. Trusted UI on unarchived session -> 409 NOT_ARCHIVED
            var notArch = await PostDelete(new { session = parentId, expected = unarchSeq, confirmed = true });
            Assert.Equal(HttpStatusCode.Conflict, notArch.StatusCode);
            Assert.Contains("NOT_ARCHIVED", await notArch.Content.ReadAsStringAsync());

            // 5. Archive parentId, test STORAGE_PAUSED rejection -> 409 STORAGE_PAUSED
            Call(desk, "organize", new { session = parentId, expected = unarchSeq, action = "archive" });
            var archSeq = Call(desk, "snapshot", new { session = parentId }).GetProperty("seq").GetInt64();
            Assert.True(health.Report(new DiskFull(), "sessions"));
            var pausedResp = await PostDelete(new { session = parentId, expected = archSeq, confirmed = true });
            Assert.Equal(HttpStatusCode.Conflict, pausedResp.StatusCode);
            Assert.Contains("STORAGE_PAUSED", await pausedResp.Content.ReadAsStringAsync());
            await health.RecheckAsync();
            Assert.False(health.Snapshot.AdmissionPaused);

            // 6. Trusted UI with confirmed=true on archived idle session -> 200 OK & Audit healthy with 0 issues!
            var okResp = await PostDelete(new { session = parentId, expected = archSeq, confirmed = true });
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
            var rootEl = doc.RootElement;
            Assert.True(rootEl.GetProperty("deleted").GetBoolean());
            Assert.Equal(parentId, rootEl.GetProperty("sessionId").GetString());
            Assert.True(rootEl.GetProperty("removedSidecar").GetBoolean());
            Assert.Equal(1, rootEl.GetProperty("removedAttachments").GetInt32());
            Assert.Equal(1, rootEl.GetProperty("keptSharedAttachments").GetInt32());
            Assert.True(rootEl.GetProperty("groupDisbanded").GetBoolean());
            var audit = rootEl.GetProperty("audit");
            Assert.True(audit.GetProperty("healthy").GetBoolean());
            Assert.Equal(0, audit.GetProperty("issuesCount").GetInt32());
            Assert.Equal(0, audit.GetProperty("orphanArtifactBlobs").GetInt32());
            Assert.Equal(0, audit.GetProperty("missingArtifactBlobs").GetInt32());
            Assert.Equal(0, audit.GetProperty("brokenArtifactMetas").GetInt32());
            Assert.Equal(0, audit.GetProperty("orphanAttachments").GetInt32());
            Assert.Equal(0, audit.GetProperty("missingAttachments").GetInt32());
            Assert.Equal(0, audit.GetProperty("tempResiduals").GetInt32());

            // Child session & shared attachment stay intact; exclusive attachment & .deleting are gone
            Assert.False(File.Exists(Path.Combine(store, "attachments", exclAttId + ".bin")));
            Assert.True(File.Exists(Path.Combine(store, "attachments", sharedAttId + ".bin")));
            Assert.Empty(Directory.GetFiles(store, "*.deleting"));
            var live = desk.InspectLiveStorage();
            Assert.Single(live.Sessions);
            Assert.Equal(childId, live.Sessions[0].SessionId);
            Assert.False(live.Sessions[0].Damaged);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task OfflineDeletionViaStorageCleaner_CleansSessionAndPassesAuditWithZeroOrphans()
    {
        var store = Path.Combine(home, "workbench-sessions-offline");
        Directory.CreateDirectory(store);
        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);

        var sid = Guid.NewGuid().ToString("N");
        var attId = Guid.NewGuid().ToString("N");
        var attBytes = Encoding.UTF8.GetBytes("OFFLINE_EXCLUSIVE_ATT");
        var attDir = Directory.CreateDirectory(Path.Combine(store, "attachments")).FullName;
        File.WriteAllBytes(Path.Combine(attDir, attId + ".bin"), attBytes);
        long archSeq;

        using (var j = new Journal(store, "signed@owner", TimeProvider.System))
        {
            var s = j.Create(sid);
            var stamp = new AttachmentStamp(attId, "a.txt", "text/plain", attBytes.Length, Wire.Hash(attBytes));
            j.Append(s, new Note("draft", "hi", Attachments: [stamp]));
            j.Append(s, new Note("archive"));
            archSeq = s.Seq;
        }
        Assert.True(ActiveWorkSidecar.TrySave(store, sid, ActiveWorkSnapshot.Empty(archSeq, 0), storage: null));

        // Desk is null -> StorageCleaner routes to AgentDesk.DeleteArchivedSessionOffline.
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => null, () => ["signed@owner"], enableAutoTimer: false);

        var res = cleaner.DeleteArchivedSession(new StorageDeleteSessionInput(sid, archSeq, Confirmed: true));
        Assert.True(res.Deleted);
        Assert.True(res.RemovedSidecar);
        Assert.Equal(1, res.RemovedAttachments);
        Assert.True(res.Audit.Healthy);
        Assert.Equal(0, res.Audit.IssuesCount);
        Assert.False(File.Exists(Path.Combine(attDir, attId + ".bin")));
        Assert.False(File.Exists(Path.Combine(store, sid + ".events")));
        Assert.Empty(Directory.GetFiles(store, "*.deleting"));
        Assert.True(StorageCleaner.IsLayer4ProtectedStoreFile(Path.Combine(store, sid + ".deleting")));
    }
}
