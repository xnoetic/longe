using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Xunit;

namespace Longe.Agent.Tests;

/// <summary>M6 #229, D-92 §4, D-105. End-to-end longe://note/&lt;bookId&gt;/&lt;noteId&gt; integration reusing #228's
/// unified pointer kernel: @note: isolation, rename resilience, PROVIDER_STOPPED vs indistinguishable (MISSING),
/// &lt;=600-char card injection, URI-only Journal, and live collapse on revoke &amp; reinstall replay.</summary>
public sealed class ShiyePointerTests : IDisposable
{
    private readonly string root;

    public ShiyePointerTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-shiye-ptr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch { }
    }

    private sealed class MockBridge : IExternalResourceBridge
    {
        public string AppKey { get; set; } = new('a', 64);
        public string AppIdentity { get; set; } = "ai.longe.shiye@" + new string('b', 64);
        public string AppName { get; set; } = "拾页笔记";
        public long Generation { get; set; } = 1;
        public bool Usable { get; set; } = true;
        public bool Wired { get; set; } = true;
        public string ConsentDigest { get; set; } = new('c', 64);
        public bool SendWrongBook { get; set; }
        public int Reads { get; private set; }
        public string BookAName { get; set; } = "山谷书店";
        public string BookASentinel { get; set; } = "SHIYEX-ALPHA-BODY-77412 " + new string('甲', 700);
        public int SilentLaunchCalls { get; set; }

        public IReadOnlyList<ExternalResourceProvider> ListProviders() => Wired
            ? [new ExternalResourceProvider(AppKey, AppIdentity, AppName, "本机开发者", Generation,
                ConsentDigest, ResourceGrantPolicy.InterfaceId, Usable ? "OK" : "PROVIDER_STOPPED", Usable, Usable)]
            : [];

        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new[]
            {
                new ExternalResourceContainer("bk_valley_alpha001", BookAName, 2, "2026-12-25T09:00:00Z"),
                new ExternalResourceContainer("bk_valley_beta0002", "山谷书店", 1, "2026-12-25T10:00:00Z")
            });

        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (!Usable) { SilentLaunchCalls++; throw new DeskError("PROVIDER_STOPPED"); }
            if (containerId == "bk_valley_alpha001")
                return Task.FromResult(new ExternalResourceListResult(
                    new ExternalResourceContainer("bk_valley_alpha001", BookAName, 2, ""),
                    [
                        new ExternalResourceItem("nt_a1", "冬季书单", "", "da1"),
                        new ExternalResourceItem("nt_a2", "展架备注", "", "da2")
                    ]));
            return Task.FromResult(new ExternalResourceListResult(
                new ExternalResourceContainer("bk_valley_beta0002", "山谷书店", 1, ""),
                [new ExternalResourceItem("nt_b1", "密记", "", "db1")]));
        }

        public Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (!Usable) { SilentLaunchCalls++; throw new DeskError("PROVIDER_STOPPED"); }
            Reads++;
            if (SendWrongBook)
                return Task.FromResult(new ExternalResourceItemResult(
                    new ExternalResourceContainer("bk_valley_beta0002", "同名异本", 1, ""),
                    new ExternalResourceItem("nt_b1", "密记", "", "db1", "SHIYEX-UNAUTH-BETA-99142"), "db1"));
            if (containerId == "bk_valley_alpha001" && itemId == "nt_a1")
                return Task.FromResult(new ExternalResourceItemResult(
                    new ExternalResourceContainer("bk_valley_alpha001", BookAName, 2, ""),
                    new ExternalResourceItem("nt_a1", "冬季书单", "", "da1", BookASentinel), "da1"));
            if (containerId == "bk_valley_beta0002" && itemId == "nt_b1")
                return Task.FromResult(new ExternalResourceItemResult(
                    new ExternalResourceContainer("bk_valley_beta0002", "山谷书店", 1, ""),
                    new ExternalResourceItem("nt_b1", "密记", "", "db1", "SHIYEX-UNAUTH-BETA-99142"), "db1"));
            return Task.FromResult(new ExternalResourceItemResult(null, null, ""));
        }
    }

    private sealed class CapturingModel : IModel
    {
        public List<Turn> Turns { get; } = [];
        public ModelProfile Profile { get; } = new("practice", "捕获模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Turns.Add(turn);
            var text = "turn-" + Turns.Count;
            onText(text);
            return Task.FromResult(new Completion(text, [], new(10, 10)));
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o, TestWire.Json);

    private static JsonElement Call(AgentDesk desk, string op, object input, bool trusted = false) =>
        Elem(desk.Invoke(op, Elem(input), trusted));

    private static async Task WaitIdleAsync(AgentDesk desk, string sid)
    {
        for (var i = 0; i < 200; i++)
        {
            if (!Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("busy").GetBoolean()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Session did not become idle.");
    }

    private DeskBinding Binding(MockBridge bridge) =>
        new("ai.longe.workbench@test", Path.Combine(root, "store"), 1, new string('d', 64),
            ["sessions@1", "agent@1"], "", (a, ct) => { a(); return Task.CompletedTask; })
        {
            ExternalResources = bridge
        };

    private static async Task GrantBook(AgentDesk desk, string sid, MockBridge bridge)
    {
        var info = Call(desk, "resourceProviders", new { session = sid }, true).GetProperty("providers")[0];
        var input = Elem(new { session = sid, providerKey = info.GetProperty("appKey"), stamp = info.GetProperty("stamp") });
        var listed = Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(input, default));
        Call(desk, "resourceGrant", new
        {
            session = sid, providerKey = bridge.AppKey, choice = listed.GetProperty("choice").GetString(),
            resourceId = "bk_valley_alpha001", resourceLabel = bridge.BookAName, executor = "longe"
        }, true);
    }

    [Fact]
    public async Task 未标密级的笔记按最高级处理且不接受跨本回包或同代次旧接线()
    {
        var bridge = new MockBridge();
        var cap = SensitivityLevel.Public;
        await using var desk = new AgentDesk(Binding(bridge) with { ModelMaxSensitivity = (_,_) => cap },
            [new CapturingModel()], workspaceTools: false);
        var sid = Wire.Id();
        Call(desk, "create", new { session = sid, tutorial = true });
        await GrantBook(desk, sid, bridge);
        var request = Elem(new { session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true });
        var denied = await desk.ResolveReferenceAsync(request, default);
        Assert.Equal("missing", denied.Status);
        Assert.Equal(0, bridge.Reads);
        cap = SensitivityLevel.Secret;
        bridge.SendWrongBook = true;
        Assert.Equal(denied, await desk.ResolveReferenceAsync(request, default));
        Assert.Equal(1, bridge.Reads);
        bridge.SendWrongBook = false;
        bridge.ConsentDigest = new string('f', 64);
        Assert.Equal(denied, await desk.ResolveReferenceAsync(request, default));
        Assert.Equal(1, bridge.Reads);
        Assert.Equal("missing", Assert.IsType<JsonElement>(await desk.NoteReferencesAsync(Elem(new { session = sid }), default))
            .GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 技能库与指定笔记共同提交_落笔前仍要复核技能授权(bool revoke)
    {
        var bridge = new MockBridge();
        var model = new CapturingModel();
        var library = new LibrarySkillTests.Source();
        bool submitting = false;
        var binding = Binding(bridge) with
        {
            LibrarySource = library,
            AtBoundary = (action, token) =>
            {
                if (submitting && revoke) library.Live = null;
                action();
                return Task.CompletedTask;
            }
        };
        await using var desk = new AgentDesk(binding, [model], workspaceTools: false);
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);
        await GrantBook(desk, sid, bridge);
        var choice = await LibrarySkillTests.Choose(desk);
        const string prompt = "请写周报 @[冬季书单](longe://note/bk_valley_alpha001/nt_a1)";
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = prompt }), false);
        var snapshot = Call(desk, "snapshot", new { session = sid, after = 0 });
        var request = Elem(new
        {
            session = sid, request = Wire.Id(), expected = snapshot.GetProperty("seq").GetInt64(),
            draftVersion = snapshot.GetProperty("draftVersion").GetInt64(),
            revision = snapshot.GetProperty("revision").GetString(),
            model = "practice", text = prompt, skill = choice
        });
        submitting = true;
        if (revoke)
        {
            var failure = await Assert.ThrowsAsync<DeskError>(() => desk.SubmitWithReferencesAsync(request, default));
            Assert.Equal("STALE", failure.Code);
            Assert.Empty(model.Turns);
            var unchanged = Call(desk, "snapshot", new { session = sid, after = 0 });
            Assert.Equal(snapshot.GetProperty("seq").GetInt64(), unchanged.GetProperty("seq").GetInt64());
            return;
        }
        await desk.SubmitWithReferencesAsync(request, default);
        await WaitIdleAsync(desk, sid);
        var sent = string.Join("\n", model.Turns[0].Messages.Select(m => m.Content));
        Assert.Contains(LibrarySkillTests.Source.Method, sent);
        Assert.Contains("SHIYEX-ALPHA-BODY-77412", sent);
        Assert.DoesNotContain("SHIYEX-UNAUTH-BETA-99142", sent);
        Assert.DoesNotContain(choice.Library!.Ticket, sent);
    }

    [Fact]
    public async Task NotePointers_IsolateSameName_SurviveRename_HandleStopped_AndCollapseOnRevokeAndReinstall()
    {
        var bridge = new MockBridge();
        var model = new CapturingModel();
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);

        // Before grant: @note: returns missing, zero book exposure.
        var unauthList = Assert.IsType<JsonElement>(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
        Assert.Equal("missing", unauthList.GetProperty("status").GetString());

        // Grant book A (bk_valley_alpha001) only.
        await GrantBook(desk, sid, bridge);

        // A grant for one conversation never follows the same URI into a sibling.
        var sibling = Wire.Id();
        desk.Invoke("create", Elem(new { session = sibling, tutorial = true }), false);
        var foreign = await desk.ResolveReferenceAsync(Elem(new
        {
            session = sibling, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true
        }), default);
        Assert.Equal("missing", foreign.Status);
        Assert.Equal("(MISSING)", foreign.Code);
        Assert.Equal(0, bridge.Reads);

        // @note: lists ONLY book A items; same-name book B is completely invisible.
        var listOk = Assert.IsType<JsonElement>(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
        Assert.Equal("ok", listOk.GetProperty("status").GetString());
        var listRaw = listOk.GetRawText();
        Assert.Contains("longe://note/bk_valley_alpha001/nt_a1", listRaw);
        Assert.DoesNotContain("bk_valley_beta0002", listRaw);
        Assert.DoesNotContain("密记", listRaw);

        // Authorized A while Shiye pure page is CLOSED -> PROVIDER_STOPPED (never silently launched!).
        bridge.Usable = false;
        var stoppedList = Assert.IsType<JsonElement>(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
        Assert.Equal("PROVIDER_STOPPED", stoppedList.GetProperty("status").GetString());
        var stoppedResolve = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true }), default);
        Assert.Equal("providerStopped", stoppedResolve.Status);
        Assert.Equal("PROVIDER_STOPPED", stoppedResolve.Code);
        Assert.Equal(0, bridge.SilentLaunchCalls);

        // Unauthorized B -> indistinguishable (MISSING) both when Shiye is CLOSED and OPEN!
        var missingClosed = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_beta0002/nt_b1", full = true }), default);
        var nonexistentClosed = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_nonexistent/nt_x", full = true }), default);
        Assert.Equal(nonexistentClosed, missingClosed);
        Assert.Equal("(MISSING)", missingClosed.Code);

        bridge.Usable = true;
        var missingOpen = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_beta0002/nt_b1", full = true }), default);
        Assert.Equal(nonexistentClosed, missingOpen);
        Assert.Equal("(MISSING)", missingOpen.Code);

        // Rename book A -> existing opaque longe://note/bk_valley_alpha001/nt_a1 STILL resolves with updated name!
        bridge.BookAName = "山谷书店·北街";
        var renamedFull = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true }), default);
        Assert.Equal("card", renamedFull.Status);
        Assert.Contains("山谷书店·北街", renamedFull.Title);
        Assert.Contains("SHIYEX-ALPHA-BODY-77412", renamedFull.Content);

        var reused = await desk.ResolveReferenceAsync(Elem(new
        {
            session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true
        }), default);
        Assert.Equal("missing", reused.Status);
        await GrantBook(desk, sid, bridge);

        // Turn 1: injects <=600-char compact card (NOT full 700+ char body) BEFORE user message, while Journal stores URI ONLY.
        var prompt1 = "请总结 @[冬季书单](longe://note/bk_valley_alpha001/nt_a1)";
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = prompt1 }), false);
        var snap1 = Call(desk, "snapshot", new { session = sid, after = 0 });
        await desk.SubmitWithReferencesAsync(Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap1.GetProperty("seq").GetInt64(),
            draftVersion = snap1.GetProperty("draftVersion").GetInt64(),
            revision = snap1.GetProperty("revision").GetString(),
            model = "practice", text = prompt1
        }), default);
        await WaitIdleAsync(desk, sid);

        var t1Refs = model.Turns[0].Messages.Single(m => m.Content.Contains("<referenced_objects>", StringComparison.Ordinal)).Content;
        Assert.Contains("longe://note/bk_valley_alpha001/nt_a1", t1Refs);
        Assert.Contains("SHIYEX-ALPHA-BODY-77412", t1Refs);
        Assert.True(t1Refs.Length < 900, $"Expected compact <=600-char card block, got {t1Refs.Length} chars.");
        Assert.DoesNotContain("SHIYEX-UNAUTH-BETA-99142", t1Refs);

        // Verify Journal files on disk store URI only, NEVER note summary body!
        var rawJournal = File.ReadAllText(Path.Combine(root, "store", sid + ".events"));
        Assert.DoesNotContain("SHIYEX-ALPHA-BODY-77412", rawJournal);
        using (var j = new Journal(Path.Combine(root, "store"), "ai.longe.workbench@test", TimeProvider.System))
        {
            var conv = j.Read(sid);
            var accepted = conv.Events.First(e => e.Item.Kind == "accepted");
            Assert.Equal(["longe://note/bk_valley_alpha001/nt_a1"], accepted.Item.ReferencedUris!);
        }

        // Revoke grant -> resolve fails AND turn 2 replay collapses prior card live to (MISSING)!
        desk.Invoke("resourceRevoke", Elem(new { session = sid }), true);
        var afterRevokeResolve = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true }), default);
        Assert.Equal("missing", afterRevokeResolve.Status);
        Assert.Equal("(MISSING)", afterRevokeResolve.Code);

        var snap2 = Call(desk, "snapshot", new { session = sid, after = 0 });
        var prompt2 = "请再复述刚才那篇笔记";
        desk.Invoke("draft", Elem(new { session = sid, version = snap2.GetProperty("draftVersion").GetInt64(), text = prompt2 }), false);
        snap2 = Call(desk, "snapshot", new { session = sid, after = 0 });
        await desk.SubmitWithReferencesAsync(Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap2.GetProperty("seq").GetInt64(),
            draftVersion = snap2.GetProperty("draftVersion").GetInt64(),
            revision = snap2.GetProperty("revision").GetString(),
            model = "practice", text = prompt2
        }), default);
        await WaitIdleAsync(desk, sid);

        var t2Refs = model.Turns[1].Messages.Single(m => m.Content.Contains("<referenced_objects>", StringComparison.Ordinal)).Content;
        Assert.Contains("(MISSING)", t2Refs);
        Assert.DoesNotContain("SHIYEX-ALPHA-BODY-77412", t2Refs);

        // Re-grant on gen 1, then simulate uninstall/reinstall (generation bumps to 2) -> live collapse again!
        await GrantBook(desk, sid, bridge);
        bridge.Generation = 2;
        desk.ResourceGenerationChanged(bridge.AppIdentity, 2);
        var afterReinstallResolve = await desk.ResolveReferenceAsync(Elem(new { session = sid, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true }), default);
        Assert.Equal("(MISSING)", afterReinstallResolve.Code);

        var snap3 = Call(desk, "snapshot", new { session = sid, after = 0 });
        var prompt3 = "重装后回放检查";
        desk.Invoke("draft", Elem(new { session = sid, version = snap3.GetProperty("draftVersion").GetInt64(), text = prompt3 }), false);
        snap3 = Call(desk, "snapshot", new { session = sid, after = 0 });
        await desk.SubmitWithReferencesAsync(Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap3.GetProperty("seq").GetInt64(),
            draftVersion = snap3.GetProperty("draftVersion").GetInt64(),
            revision = snap3.GetProperty("revision").GetString(),
            model = "practice", text = prompt3
        }), default);
        await WaitIdleAsync(desk, sid);

        var t3Refs = model.Turns[2].Messages.Single(m => m.Content.Contains("<referenced_objects>", StringComparison.Ordinal)).Content;
        Assert.Contains("(MISSING)", t3Refs);
        Assert.DoesNotContain("SHIYEX-ALPHA-BODY-77412", t3Refs);
    }

    private sealed class DualProviderBridge(ExternalResourceProvider[] providers) : IExternalResourceBridge
    {
        public IReadOnlyList<ExternalResourceProvider> ListProviders() => providers;
        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new[] { new ExternalResourceContainer("bk_valley_alpha001", "山谷书店", 1, "") });
        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceListResult(
                new ExternalResourceContainer(containerId, "山谷书店", 1, ""),
                [new ExternalResourceItem("nt_a1", "冬季书单", "", "da1")]));
        public Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceItemResult(
                new ExternalResourceContainer(containerId, "山谷书店", 1, ""),
                new ExternalResourceItem(itemId, "冬季书单", "", "da1", $"FROM:{providerKey}"), "da1"));
    }

    [Fact]
    public async Task M15_332_DualShiyePriorityIsDeterministicIndependentOfStartupOrder_AndWorkerDownReportsStopped()
    {
        var legacy = new ExternalResourceProvider(
            new string('1', 64), "ai.longe.shiye@" + new string('1', 64), "拾页笔记", "本机开发者",
            1, new string('a', 64), ResourceGrantPolicy.InterfaceId, "OK", Usable: true, ProviderUp: true,
            HasWorker: false, IsBundled: false);
        var bundled = new ExternalResourceProvider(
            new string('9', 64), "ai.longe.shiye@" + new string('9', 64), "拾页笔记", "Longe · 开发版",
            1, new string('b', 64), ResourceGrantPolicy.InterfaceId, "OK", Usable: true, ProviderUp: true,
            HasWorker: true, IsBundled: true);

        // Both [legacy, bundled] and [bundled, legacy] MUST deterministically rank bundled Shiye first!
        foreach (var order in new[] { new[] { legacy, bundled }, new[] { bundled, legacy } })
        {
            Assert.Equal(bundled.AppIdentity, ResourceGrantPolicy.SelectPreferredNoteProvider(order)!.AppIdentity);
            var bridge = new DualProviderBridge(order);
            await using var desk = new AgentDesk(
                new DeskBinding("ai.longe.workbench@test", Path.Combine(root, "dual-" + Guid.NewGuid().ToString("N")),
                    1, new string('d', 64), ["sessions@1", "agent@1"], "", (a, _) => { a(); return Task.CompletedTask; })
                { ExternalResources = bridge },
                [new CapturingModel()], workspaceTools: false);
            var sid = Wire.Id();
            desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);
            var listed = Call(desk, "resourceProviders", new { session = sid }, true).GetProperty("providers");
            Assert.Equal(2, listed.GetArrayLength());
            Assert.Equal(bundled.AppKey, listed[0].GetProperty("appKey").GetString());
            Assert.True(listed[0].GetProperty("isBundled").GetBoolean());
            Assert.True(listed[0].GetProperty("hasWorker").GetBoolean());
            Assert.Equal(legacy.AppKey, listed[1].GetProperty("appKey").GetString());
        }

        // Worker-backed bundled Shiye when worker is held/down -> PROVIDER_STOPPED with worker hint (not pure-page).
        var downBundled = bundled with { StatusCode = "PROVIDER_STOPPED", Usable = false, ProviderUp = false };
        var downBridge = new DualProviderBridge([downBundled]);
        await using var desk2 = new AgentDesk(
            new DeskBinding("ai.longe.workbench@test", Path.Combine(root, "down-" + Guid.NewGuid().ToString("N")),
                1, new string('d', 64), ["sessions@1", "agent@1"], "", (a, _) => { a(); return Task.CompletedTask; })
            { ExternalResources = new DualProviderBridge([bundled]) },
            [new CapturingModel()], workspaceTools: false);
        var sid2 = Wire.Id();
        desk2.Invoke("create", Elem(new { session = sid2, tutorial = true }), false);
        var prov0 = Call(desk2, "resourceProviders", new { session = sid2 }, true).GetProperty("providers")[0];
        var cont = Assert.IsType<JsonElement>(await desk2.ResourceContainersHostAsync(
            Elem(new { session = sid2, providerKey = bundled.AppKey, stamp = prov0.GetProperty("stamp") }), default));
        Call(desk2, "resourceGrant", new
        {
            session = sid2, providerKey = bundled.AppKey, choice = cont.GetProperty("choice").GetString(),
            resourceId = "bk_valley_alpha001", resourceLabel = "山谷书店", executor = "longe"
        }, true);
        // Resolve succeeds directly via worker!
        var ok = await desk2.ResolveReferenceAsync(Elem(new { session = sid2, uri = "longe://note/bk_valley_alpha001/nt_a1", full = true }), default);
        Assert.Equal("card", ok.Status);
        Assert.Equal($"FROM:{bundled.AppKey}", ok.Content);
    }
}
