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
        public string BookAName { get; set; } = "山谷书店";
        public string BookASentinel { get; set; } = "SHIYEX-ALPHA-BODY-77412 " + new string('甲', 700);
        public int SilentLaunchCalls { get; set; }

        public IReadOnlyList<ExternalResourceProvider> ListProviders() => Wired
            ? [new ExternalResourceProvider(AppKey, AppIdentity, AppName, "本机开发者", Generation,
                new string('c', 64), ResourceGrantPolicy.InterfaceId, Usable ? "OK" : "PROVIDER_STOPPED", Usable, Usable)]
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

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o, Wire.Json);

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

    [Fact]
    public async Task NotePointers_IsolateSameName_SurviveRename_HandleStopped_AndCollapseOnRevokeAndReinstall()
    {
        var bridge = new MockBridge();
        var model = new CapturingModel();
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);

        // Before grant: @note: returns missing, zero book exposure.
        var unauthList = Elem(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
        Assert.Equal("missing", unauthList.GetProperty("status").GetString());

        // Grant book A (bk_valley_alpha001) only.
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, resourceId = "bk_valley_alpha001", resourceLabel = "山谷书店", executor = "longe"
        }), true);

        // @note: lists ONLY book A items; same-name book B is completely invisible.
        var listOk = Elem(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
        Assert.Equal("ok", listOk.GetProperty("status").GetString());
        var listRaw = listOk.GetRawText();
        Assert.Contains("longe://note/bk_valley_alpha001/nt_a1", listRaw);
        Assert.DoesNotContain("bk_valley_beta0002", listRaw);
        Assert.DoesNotContain("密记", listRaw);

        // Authorized A while Shiye pure page is CLOSED -> PROVIDER_STOPPED (never silently launched!).
        bridge.Usable = false;
        var stoppedList = Elem(await desk.NoteReferencesAsync(Elem(new { session = sid }), default));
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
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, resourceId = "bk_valley_alpha001", resourceLabel = "山谷书店·北街", executor = "longe"
        }), true);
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
}
