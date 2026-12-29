using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M15 #338, Shiye R-3 / R-14 / R-15, Host R-29.
/// End-to-end Host + real bundled Longe.Shiye.Worker process tests for longe.resource.write@1:
/// 1) Closed developer mode admission &amp; default wiring for longe.resource.write@1; iframe direct call blocked.
/// 2) Real Shiye worker propose (zero disk write), apply (atomic temp+fsync+rename, digest update), create,
///    delete forbidden, exact 64 KiB allowed &amp; 64 KiB + 1 rejected, receipt replay blocked even after worker kill/restart.
/// 3) Real mid-apply OS worker kill + automatic worker restart + honest Host reconciliation (both old text &amp; new text).
/// 4) Disable -> enable bumps generation and voids pending write cards &amp; write grant.</summary>
public sealed class ResourceWriteHostTests : IDisposable
{
    private readonly string home;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    public ResourceWriteHostTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-rw-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(false, []));
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private static Completion Comp(string text, params ToolCall[] calls) => new(text, calls, new(10, 5));

    private sealed class StubModel(Func<Turn, Completion> respond) : IModel
    {
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var c = respond(turn);
            if (!string.IsNullOrEmpty(c.Text)) onText(c.Text);
            return Task.FromResult(c);
        }
    }

    private static async Task<string> InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, bundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, bundle, preview.Seal, new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task DoActionAsync(ApplicationCenter center, string key, string action)
    {
        var st = center.State().Applications.Single(a => a.Key == key).Installation;
        var digest = action is "enable" or "restore" ? st.Digest : null;
        var change = new Command(Guid.NewGuid().ToString("N"), action, st.Revision!.Value, st.Generation!.Value, digest);
        TrialResult? trial = null;
        if (action is "enable" or "restore")
        {
            var copy = center.PrepareTrial(new Decision(key, change));
            trial = new TrialResult(copy.Stamp, true);
        }
        var receipt = await center.ApplyAsync(new Decision(key, change, Trial: trial));
        Assert.Equal("applied", receipt.Phase);
    }

    private static async Task<(string WbKey, string ShiyeKey)> InstallBundledWorkbenchAndShiyeAsync(
        ApplicationCenter center, IApplicationServices services)
    {
        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        var wbKey = await InstallBundleAsync(center, byId["ai.longe.workbench"]);
        var shiyeKey = await InstallBundleAsync(center, byId["ai.longe.shiye"]);
        return (wbKey, shiyeKey);
    }

    private static async Task<(string BookId, string NoteId, string NoteDigest)> SeedShiyeBookAndNoteAsync(
        ApplicationCenter center, string wbKey, string shiyeKey, string bookName, string title, string body)
    {
        var open = await center.OpenAsync(shiyeKey);
        var shiyePage = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            var st = await center.CallWorkerAsync(shiyePage, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
            var rev = st.GetProperty("revision").GetInt64();
            var bookReply = await center.CallWorkerAsync(shiyePage, "createBook",
                JsonSerializer.SerializeToElement(new { name = bookName, revision = rev }));
            rev = bookReply.GetProperty("revision").GetInt64();
            var bookId = bookReply.GetProperty("book").GetProperty("id").GetString()!;
            var noteReply = await center.CallWorkerAsync(shiyePage, "saveNote",
                JsonSerializer.SerializeToElement(new
                {
                    bookId, title, chunk = body, offset = 0, total = body.Length, commit = true, revision = rev
                }));
            var noteId = noteReply.GetProperty("note").GetProperty("id").GetString()!;

            var wbOpen = await center.OpenAsync(wbKey);
            var read = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
                JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = noteId }));
            return (bookId, noteId, read.GetProperty("digest").GetString()!);
        }
        finally
        {
            center.LeaveWiring(shiyePage);
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o);

    /// <summary>What the trusted dialog sends: the decision together with the digest of the text it is showing.</summary>
    private static JsonElement AcceptInput(AgentDesk desk, string session, string cardId)
    {
        var shown = AsJson(desk.Invoke("resourceWriteCard", Elem(new { session, cardId }), true));
        return Elem(new { session, cardId, accept = true, proposedDigest = shown.GetProperty("proposedDigest").GetString() });
    }

    private static JsonElement AsJson(object value) =>
        value is JsonElement je ? je : JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static int FindShiyeWorkerPid(string profileHome)
    {
        if (OperatingSystem.IsWindows()) return -1;
        using var proc = Process.Start(new ProcessStartInfo("/bin/ps", "-eo pid=,command=")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        });
        if (proc == null) return -1;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(3000);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Longe.Shiye.Worker", StringComparison.Ordinal)) continue;
            if (!line.Contains(profileHome, StringComparison.Ordinal)) continue;
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], out var pid) && pid != Environment.ProcessId)
                return pid;
        }
        return -1;
    }

    [Fact]
    public async Task BundledShiye_DefaultWiredForResourceWrite_BlocksIframe_Enforces64KiB_Delete_AndReceiptReplayAcrossRestart()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        Assert.False(center.DeveloperState().Enabled);

        var (wbKey, shiyeKey) = await InstallBundledWorkbenchAndShiyeAsync(center, services);

        // 1. Default wiring for BOTH longe.resource.read@1 and longe.resource.write@1 is active with developer mode OFF!
        var wiring = center.WiringState();
        var writeRow = Assert.Single(wiring.Rows, r =>
            r.Interface == Longe.Core.Admission.ResourceWriteInterface && r.User.Key == wbKey && r.Provider?.Key == shiyeKey);
        Assert.True(writeRow.Default);
        Assert.Contains(writeRow.Code, new[] { "OK", "NO_APP" });

        // 2. Unprivileged iframe CallWiringAsync to longe.resource.write@1 MUST be blocked with DENIED!
        var wbOpen = await center.OpenAsync(wbKey);
        var wbPage = center.AttendWiring(wbKey, wbOpen.Generation, wbOpen.Token, _ => { });
        var directEx = await Assert.ThrowsAsync<HostError>(() =>
            center.CallWiringAsync(wbPage, Longe.Core.Admission.ResourceWriteInterface, "propose",
                JsonDocument.Parse("""{"containerId":"bk","mode":"create","title":"x","proposedDigest":"abc","proposedBytes":1}""").RootElement));
        Assert.Equal("DENIED", directEx.Code);
        center.LeaveWiring(wbPage);

        // 3. Seed real book & note via real Shiye worker.
        var (bookId, noteId, digest0) = await SeedShiyeBookAndNoteAsync(center, wbKey, shiyeKey, "山谷书店", "冬季书单", "原文第一版。");

        // 4. Delete MUST be refused by Shiye worker.
        var delRes = await center.CallResourceWriteWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "propose",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "delete", itemId = noteId, expectedDigest = digest0,
                title = "冬季书单", proposedDigest = "00", proposedBytes = 0
            }));
        Assert.False(delRes.GetProperty("ok").GetBoolean());
        Assert.Equal("DELETE_FORBIDDEN", delRes.GetProperty("code").GetString());

        // 5. Propose NEVER mutates disk; exact 64 KiB succeeds while 64 KiB + 1 fails with PAYLOAD_TOO_LARGE.
        var exact64K = new string('B', 64 * 1024);
        var exactDigest = ResourceWriteTools.ContentDigest("大文档", exact64K);
        var okProp = await center.CallResourceWriteWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "propose",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "create", itemId = "nt_exact64k", title = "大文档",
                proposedDigest = exactDigest, proposedBytes = 64 * 1024
            }));
        Assert.True(okProp.GetProperty("ok").GetBoolean());
        var newId = okProp.GetProperty("item").GetProperty("id").GetString()!;

        var overProp = await center.CallResourceWriteWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "propose",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "create", itemId = "nt_over64k", title = "超大文档",
                proposedDigest = "deadbeef", proposedBytes = 64 * 1024 + 1
            }));
        Assert.False(overProp.GetProperty("ok").GetBoolean());
        Assert.Equal("PAYLOAD_TOO_LARGE", overProp.GetProperty("code").GetString());

        // Apply exact 64 KiB note with one-time receipt -> succeeds, and ReadItem returns exact contentDigest even when truncated!
        var receipt1 = Guid.NewGuid().ToString("N");
        var applied64K = await center.CallResourceWriteWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "apply",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "create", itemId = newId, expectedDigest = "",
                receiptId = receipt1, title = "大文档", body = exact64K, proposedDigest = exactDigest
            }));
        Assert.True(applied64K.GetProperty("ok").GetBoolean());
        Assert.Equal(exactDigest, applied64K.GetProperty("contentDigest").GetString());

        var readBack64K = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
            JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = newId }));
        Assert.True(readBack64K.GetProperty("item").GetProperty("truncated").GetBoolean());
        Assert.Equal(exactDigest, readBack64K.GetProperty("item").GetProperty("contentDigest").GetString());

        // 6. Verify same receipt1 CANNOT be replayed even after killing and restarting the Shiye worker process!
        var workerPid = FindShiyeWorkerPid(home);
        if (workerPid > 0)
        {
            using var wp = Process.GetProcessById(workerPid);
            wp.Kill();
            await wp.WaitForExitAsync();
            await Task.Delay(250);
        }
        var replayRes = await center.CallResourceWriteWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "apply",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "create", itemId = newId, expectedDigest = "",
                receiptId = receipt1, title = "大文档", body = exact64K, proposedDigest = exactDigest
            }));
        Assert.False(replayRes.GetProperty("ok").GetBoolean());
        Assert.Equal("RECEIPT_SPENT", replayRes.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AcceptedWriteToCapturedNote_IsNotOverwrittenByALaterCapture()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        var (wbKey, shiyeKey) = await InstallBundledWorkbenchAndShiyeAsync(center, services);
        var generation = (await center.OpenAsync(wbKey)).Generation;

        JsonElement Capture(string answer) => JsonSerializer.SerializeToElement(new NoteCapturePayload(
            SourceKey: null, BookTitle: null, SourcePointers: null,
            Entries: [new("question", "冬天读什么？"), new("answer", answer)],
            SessionPointer: "longe://session/cccccccccccccccccccccccccccccccc",
            DedupeKey: "longe://session/cccccccccccccccccccccccccccccccc#2"), CoreJsonContext.Strict.NoteCapturePayload);

        var created = await center.CallNoteCaptureWiringAsync(wbKey, generation, shiyeKey, Capture("先读第一版。"));
        Assert.Equal("created", created.GetProperty("status").GetString());
        var pointer = created.GetProperty("pointer").GetString()!;
        var (bookId, noteId) = (pointer.Split('/')[3], pointer.Split('/')[4]);

        async Task<JsonElement> ReadAsync() => await center.CallResourceWiringAsync(wbKey, generation, shiyeKey, "readItem",
            JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = noteId }));

        const string title = "冬季书单", body = "我接受的修改。";
        var applied = await center.CallResourceWriteWiringAsync(wbKey, generation, shiyeKey, "apply",
            JsonSerializer.SerializeToElement(new
            {
                containerId = bookId, mode = "update", itemId = noteId,
                expectedDigest = (await ReadAsync()).GetProperty("digest").GetString(),
                receiptId = Guid.NewGuid().ToString("N"), title, body,
                proposedDigest = ResourceWriteTools.ContentDigest(title, body)
            }));
        Assert.True(applied.GetProperty("ok").GetBoolean(), applied.GetRawText());

        var again = await center.CallNoteCaptureWiringAsync(wbKey, generation, shiyeKey, Capture("后来重写的答案。"));
        Assert.Equal("existing", again.GetProperty("status").GetString());
        Assert.Equal(pointer, again.GetProperty("pointer").GetString());
        Assert.Equal(body, (await ReadAsync()).GetProperty("item").GetProperty("body").GetString());
    }

    private sealed class KillOnApplyBridge(IExternalResourceBridge inner, Func<int> findPid) : IExternalResourceBridge
    {
        public bool KillNextApply { get; set; }
        public IReadOnlyList<ExternalResourceProvider> ListProviders() => inner.ListProviders();
        public IReadOnlyList<ExternalResourceProvider> ListWriteProviders() => inner.ListWriteProviders();
        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            inner.ListContainersAsync(providerKey, expectedGeneration, stillAllowed, token);
        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            inner.ListItemsAsync(providerKey, expectedGeneration, containerId, stillAllowed, token);
        public Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            inner.ReadContainerAsync(providerKey, expectedGeneration, containerId, stillAllowed, token);
        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
            inner.ReadItemAsync(providerKey, expectedGeneration, containerId, itemId, stillAllowed, token);
        public Task<ExternalResourceWriteProposeResult> ProposeWriteAsync(string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
            string expectedDigest, string title, string proposedDigest, int proposedBytes, Func<bool>? stillAllowed, CancellationToken token) =>
            inner.ProposeWriteAsync(providerKey, expectedGeneration, containerId, itemId, mode, expectedDigest, title, proposedDigest, proposedBytes, stillAllowed, token);
        public Task<ExternalResourceWriteApplyResult> ApplyWriteAsync(string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
            string expectedDigest, string proposedDigest, string receiptId, string title, string body, Func<bool>? stillAllowed, CancellationToken token)
        {
            var task = inner.ApplyWriteAsync(providerKey, expectedGeneration, containerId, itemId, mode, expectedDigest, proposedDigest, receiptId, title, body, stillAllowed, token);
            if (KillNextApply)
            {
                KillNextApply = false;
                var pid = findPid();
                if (pid > 0)
                {
                    try { using var wp = Process.GetProcessById(pid); wp.Kill(); } catch { }
                }
            }
            return task;
        }
    }

    [Fact]
    public async Task RealShiyeWorker_EndToEndProposeAccept_GenerationInvalidation_AndKillWorkerReconcile()
    {
        string? targetBookId = null, targetNoteId = null, targetDigest = null;
        var nextBody = "由真实拾页工作进程原子落盘的新正文。";
        var model = new StubModel(turn =>
        {
            if (turn.Messages.Any(m => m.Role == "tool")) return Comp("差异卡已提交。");
            return Comp("", new ToolCall("rw1", "propose_resource_write", JsonSerializer.Serialize(new
            {
                containerId = targetBookId!,
                mode = "update",
                itemId = targetNoteId!,
                expectedDigest = targetDigest!,
                title = "冬季书单",
                body = nextBody
            })));
        });

        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();

        var (wbKey, shiyeKey) = await InstallBundledWorkbenchAndShiyeAsync(center, services);
        var (bookId, noteId, digest0) = await SeedShiyeBookAndNoteAsync(center, wbKey, shiyeKey, "山谷书店", "冬季书单", "真实磁盘原文。");
        targetBookId = bookId;
        targetNoteId = noteId;
        targetDigest = digest0;

        var wbOpen = await center.OpenAsync(wbKey);
        var shiyeIdentity = center.ResourceWriteProviders(wbKey).Single(p => p.AppKey == shiyeKey).AppIdentity;
        var killBridge = new KillOnApplyBridge(new HostResourceBridge(center, wbKey, wbOpen.Generation), () => FindShiyeWorkerPid(home));
        var deskBinding = new DeskBinding(
            "ai.longe.workbench@" + wbKey,
            Path.Combine(home, "desk-e2e"), wbOpen.Generation, new string('d', 64),
            ["sessions@1", "agent@1"], "", (a, ct) => { a(); return Task.CompletedTask; })
        {
            ExternalResources = killBridge
        };
        await using var desk = new AgentDesk(deskBinding, [model], workspaceTools: false);

        var sid = Guid.NewGuid().ToString("N");
        desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);

        async Task GrantWriteAsync()
        {
            var providers = AsJson(desk.Invoke("resourceWriteProviders", Elem(new { session = sid }), true));
            var prov = providers.GetProperty("providers")[0];
            var containers = AsJson(await desk.ResourceWriteContainersHostAsync(
                Elem(new { session = sid, providerKey = prov.GetProperty("appKey").GetString(), stamp = prov.GetProperty("stamp").GetString() }), CancellationToken.None));
            var choice = containers.GetProperty("choice").GetString()!;
            desk.Invoke("resourceWriteGrant", Elem(new
            {
                session = sid,
                providerKey = prov.GetProperty("appKey").GetString(),
                choice,
                resourceId = bookId,
                resourceLabel = "山谷书店",
                executor = "longe"
            }), true);
        }

        await GrantWriteAsync();

        async Task SubmitTurnAsync(string text)
        {
            var snap0 = AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false));
            desk.Invoke("draft", Elem(new { session = sid, version = snap0.GetProperty("draftVersion").GetInt64(), text }), false);
            var snap = AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false));
            desk.Invoke("submit", Elem(new
            {
                session = sid,
                request = Guid.NewGuid().ToString("N"),
                expected = snap.GetProperty("seq").GetInt64(),
                draftVersion = snap.GetProperty("draftVersion").GetInt64(),
                revision = snap.GetProperty("revision").GetString(),
                model = "practice",
                text
            }), false);
            for (var i = 0; i < 200; i++)
            {
                var cur = AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false));
                if (!cur.GetProperty("busy").GetBoolean()) return;
                await Task.Delay(30);
            }
            throw new TimeoutException("Workbench turn did not settle.");
        }

        await SubmitTurnAsync("帮我改冬季书单");
        var rw1 = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        var card1Id = rw1.GetProperty("cards")[0].GetProperty("cardId").GetString()!;
        Assert.Equal("pending", rw1.GetProperty("cards")[0].GetProperty("status").GetString());

        // Accept -> real Shiye worker writes atomically and Host verifies disk digest!
        var decide1 = AsJson(await desk.ResourceWriteDecideHostAsync(AcceptInput(desk, sid, card1Id), CancellationToken.None));
        Assert.True(decide1.GetProperty("ok").GetBoolean());
        Assert.Equal("applied", decide1.GetProperty("status").GetString());
        var digest1 = decide1.GetProperty("card").GetProperty("newDigest").GetString()!;
        Assert.NotEqual(digest0, digest1);

        // Verify real Shiye disk note matches verbatim.
        var verifyRead = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
            JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = noteId }));
        Assert.Equal(nextBody, verifyRead.GetProperty("item").GetProperty("body").GetString());
        Assert.Equal(digest1, verifyRead.GetProperty("digest").GetString());

        // Stage a second card, then disable -> enable Shiye: generation bumps -> card voids, must re-grant!
        targetDigest = digest1;
        nextBody = "代次变化前提出的差异。";
        await SubmitTurnAsync("再改一次");
        var rw2 = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        Assert.Equal(1, rw2.GetProperty("pendingCount").GetInt32());

        await DoActionAsync(center, shiyeKey, "disable");
        desk.StopResourceWritesForPackage("ai.longe.shiye");
        var afterDisable = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        Assert.Equal(0, afterDisable.GetProperty("pendingCount").GetInt32());
        Assert.Equal("voided", afterDisable.GetProperty("cards")[1].GetProperty("status").GetString());

        await DoActionAsync(center, shiyeKey, "enable");
        var newGen = center.State().Applications.Single(a => a.Key == shiyeKey).Installation.Generation!.Value;
        desk.ResourceWriteGenerationChanged(shiyeIdentity, newGen);
        var afterEnable = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        Assert.False(afterEnable.GetProperty("usable").GetBoolean());

        // Re-grant after enable, stage card 3, and SIGKILL the live Shiye worker OS process during apply!
        await GrantWriteAsync();
        var oldBodyBeforeKill = "由真实拾页工作进程原子落盘的新正文。";
        var newBodyOnKill = "杀工作进程时正在原子落盘的新文。";
        targetDigest = digest1;
        nextBody = newBodyOnKill;
        await SubmitTurnAsync("第三次修改用于模拟杀进程");
        var rw3 = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        var card3Id = rw3.GetProperty("cards")[2].GetProperty("cardId").GetString()!;

        killBridge.KillNextApply = true;
        var decide3 = AsJson(await desk.ResourceWriteDecideHostAsync(AcceptInput(desk, sid, card3Id), CancellationToken.None));
        var st3 = decide3.GetProperty("status").GetString();
        Assert.Contains(st3, new[] { "applied", "outcome_unknown" });

        // Wait briefly for supervisor to reset crashed worker, then verify disk holds EITHER verbatim oldBody OR verbatim newBody (never torn!).
        await Task.Delay(300);
        if (st3 == "outcome_unknown")
        {
            var rec = AsJson(await desk.ResourceWriteReconcileHostAsync(Elem(new { session = sid, cardId = card3Id }), CancellationToken.None));
            Assert.True(rec.GetProperty("ok").GetBoolean());
            var outcome = rec.GetProperty("outcome").GetString();
            Assert.Contains(outcome, new[] { "confirmed_applied", "confirmed_unchanged" });
            var diskAfterKill = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
                JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = noteId }));
            var diskBody = diskAfterKill.GetProperty("item").GetProperty("body").GetString();
            Assert.Equal(outcome == "confirmed_applied" ? newBodyOnKill : oldBodyBeforeKill, diskBody);
        }
        else
        {
            var diskAfterKill = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
                JsonSerializer.SerializeToElement(new { containerId = bookId, itemId = noteId }));
            Assert.Equal(newBodyOnKill, diskAfterKill.GetProperty("item").GetProperty("body").GetString());
        }
    }
}
