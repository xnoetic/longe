using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent.Tests;

// #228, Host R-56..R-60, A-102..A-105. End-to-end integration tests over real AgentDesk + immutable Journal.
public sealed class ReferenceIntegrationTests
{
    private sealed class CapturingModel(string id, bool external = false) : IModel
    {
        public readonly List<Turn> Turns = [];
        public ModelProfile Profile { get; } = new(id, id, "loopback", external, 64 * 1024, 1024, SupportsTools: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            lock (Turns) Turns.Add(turn);
            onText("ok");
            return Task.FromResult(new Completion("ok", [], new Usage(10, 2)));
        }
    }

    private static ReferenceRegistry ExtendedRegistry() =>
        ReferenceRegistry.Default.WithExtensions([
            new ReferenceKindSpec("article", "文章", "longe://article/", ReferenceScope.Project, "文章扩展指针", BuiltIn: false)
        ]);

    private static (string Root, string Store, DeskBinding Binding, AgentDesk Desk, CapturingModel Model) CreateDesk(
        CapturingModel model,
        Func<ParsedReference, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>? resolver,
        Func<string, bool, SensitivityLevel>? sensitivityCap = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "longe-refs-" + Wire.Id());
        Directory.CreateDirectory(root);
        var store = Path.Combine(root, "journal");
        var binding = new DeskBinding("signed@owner", store, 1, "bundle",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        {
            ReferenceRegistry = ExtendedRegistry(),
            ReferenceResolver = resolver,
            ModelMaxSensitivity = sensitivityCap
        };
        var desk = new AgentDesk(binding, [model], TimeProvider.System,
            journal: new Journal(store, binding.Identity, TimeProvider.System),
            effects: new DocumentService(Path.Combine(store, "effects"), binding.Identity, TimeProvider.System));
        return (root, store, binding, desk, model);
    }

    private static JsonElement Call(AgentDesk desk, string op, object payload, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(payload, TestWire.Json), owner);

    private static async Task WaitIdleAsync(AgentDesk desk, string session)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var snap = Call(desk, "snapshot", new { session });
            if (!snap.GetProperty("busy").GetBoolean()) return;
            await Task.Delay(10, cts.Token);
        }
    }

    private static void SendTurn(AgentDesk desk, string session, string text)
    {
        var snap = Call(desk, "snapshot", new { session });
        var ver = snap.GetProperty("draftVersion").GetInt64();
        Call(desk, "draft", new { session, version = ver, text });
        var after = Call(desk, "snapshot", new { session });
        var req = new Submission(session, Wire.Id(), after.GetProperty("seq").GetInt64(),
            after.GetProperty("draftVersion").GetInt64(), after.GetProperty("revision").GetString()!,
            after.GetProperty("model").GetString()!, text, false);
        Assert.Equal("accepted", Call(desk, "submit", req).GetProperty("state").GetString());
    }

    [Fact]
    public async Task JournalStoresOnlyUris_RevokeAndWatermarkLowerCollapseCards_SystemPromptStable_A103()
    {
        var secretSummary = "机密摘要正文-绝不能落盘到Journal-XYZ987";
        var wiringState = WiringAuthState.Active;
        var modelCap = SensitivityLevel.Confidential;
        var model = new CapturingModel("practice");
        var (root, store, binding, desk, _) = CreateDesk(
            model,
            parsed =>
            {
                var ctx = new ReferenceAccessContext("", "any", false, modelCap, SensitivityLevel.Public,
                    true, wiringState, ProviderRunState.Running, true);
                if (parsed.Kind == "rearview")
                {
                    return (ctx, new ReferenceTargetObject(true, "rearview", "other", "other", false, SensitivityLevel.Public,
                        Fields: new Dictionary<string, string>
                        {
                            ["minute"] = "2026-12-25T10:40Z",
                            ["id"] = "abcdef012345",
                            ["chain"] = "app_wire->reference",
                            ["mark"] = "✓",
                            ["sessionId"] = "LEAK-SESSION-ID",
                            ["operationId"] = "LEAK-OP-ID"
                        },
                        HasLocalCorrelation: true));
                }
                return (ctx, new ReferenceTargetObject(true, parsed.Kind, "", "any", false,
                    SensitivityLevel.Confidential, "周会纪要", secretSummary));
            },
            (_, _) => modelCap);

        try
        {
            var s0 = Wire.Id();
            var s1 = Wire.Id();
            Call(desk, "create", new { session = s0, tutorial = true });
            Call(desk, "create", new { session = s1, tutorial = true });

            // Baseline turn without references captures the exact System Prompt.
            SendTurn(desk, s0, "普通问题");
            await WaitIdleAsync(desk, s0);
            var baselineSystem = model.Turns[^1].Messages[0].Content;

            // Turn 1 with article + rearview references injects <referenced_objects> BEFORE user message
            // and leaves System Prompt byte-identical (KV Cache protected).
            SendTurn(desk, s1, "请结合 @[周会纪要](longe://article/n-101) 和 @[足迹](longe://rearview/abcdef012345)");
            await WaitIdleAsync(desk, s1);

            var turn1 = model.Turns[^1];
            Assert.Equal(baselineSystem, turn1.Messages[0].Content);
            Assert.Equal("user", turn1.Messages[^2].Role);
            Assert.StartsWith("<referenced_objects>", turn1.Messages[^2].Content);
            Assert.Contains(secretSummary, turn1.Messages[^2].Content);
            Assert.DoesNotContain("LEAK-SESSION-ID", turn1.Messages[^2].Content);
            Assert.DoesNotContain("LEAK-OP-ID", turn1.Messages[^2].Content);
            Assert.Contains("minute=2026-12-25T10:40Z", turn1.Messages[^2].Content);
            Assert.Equal("user", turn1.Messages[^1].Role);

            // Journal persists ONLY ordered URI pointers + watermark tag — ZERO summary body on disk.
            var rawJournal = File.ReadAllText(Path.Combine(store, s1 + ".events"));
            Assert.DoesNotContain(secretSummary, rawJournal);
            using (var journal = new Journal(store, binding.Identity, TimeProvider.System))
            {
                var conv = journal.Read(s1);
                var accepted = conv.Events.First(e => e.Item.Kind == "accepted");
                Assert.Equal(["longe://article/n-101", "longe://rearview/abcdef012345"], accepted.Item.ReferencedUris!);
                Assert.Equal(SensitivityLevel.Confidential, conv.ReferenceWatermark);
            }

            // Revoke wiring before Turn 2: historical card collapses IMMEDIATELY to (MISSING) with zero stale text.
            wiringState = WiringAuthState.Revoked;
            SendTurn(desk, s1, "继续分析");
            await WaitIdleAsync(desk, s1);
            var turn2 = model.Turns[^1];
            Assert.DoesNotContain(secretSummary, turn2.Messages[^2].Content);
            Assert.Contains("(MISSING)", turn2.Messages[^2].Content);
            Assert.DoesNotContain("minute=",turn2.Messages[^2].Content);
            Assert.DoesNotContain("rearview",turn2.Messages[^2].Content);

            // The next re-projection drops both the high card and any prior public ledger card.
            // The model itself may not see even the prior replies on a lower-trust route.
            wiringState = WiringAuthState.Active;
            modelCap = SensitivityLevel.Public;
            var sent=model.Turns.Count;
            Assert.Equal("WATERMARK_EXCEEDED",Assert.Throws<DeskError>(()=>SendTurn(desk,s1,"切到低信任模型再问")).Message);
            Assert.Equal(sent,model.Turns.Count);
            using (var journal = new Journal(store,binding.Identity,TimeProvider.System))
            {
                var conv=journal.Read(s1);
                Assert.Equal(SensitivityLevel.Confidential,conv.ReferenceWatermark);
                Assert.Equal(SensitivityLevel.Confidential,conv.WatermarkLevel);
                var projected=ReferenceContext.BuildForTurn(conv,[],modelCap,binding.ReferenceResolver,binding.ReferenceRegistry);
                Assert.DoesNotContain(secretSummary,projected.BlockText);
                Assert.Contains("(MISSING)",projected.BlockText);
                Assert.Single(projected.Entries);
            }
        }
        finally
        {
            await desk.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SingleWriterSlotIdStableUnderRetryAndCompaction_NeverCrossesFork_A105()
    {
        var model = new CapturingModel("practice");
        var root = Path.Combine(Path.GetTempPath(), "longe-refs-" + Wire.Id());
        Directory.CreateDirectory(root);
        var store = Path.Combine(root, "journal");
        var binding = new DeskBinding("signed@owner", store, 1, "bundle",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        {
            ReferenceRegistry = ExtendedRegistry()
        };
        AgentDesk NewDesk() => new(binding, [model], TimeProvider.System,
            journal: new Journal(store, binding.Identity, TimeProvider.System),
            effects: new DocumentService(Path.Combine(store, "effects"), binding.Identity, TimeProvider.System));

        var desk = NewDesk();
        try
        {
            var parent = Wire.Id();
            var child = Wire.Id();
            Call(desk, "create", new { session = parent, tutorial = true });

            SendTurn(desk, parent, "第一轮问题");
            await WaitIdleAsync(desk, parent);

            // Release the single-writer lease cleanly, then append retry, attemptFailed, and summary
            // inside the same parent sessionId (preserving the immutable single-chain hash).
            await desk.DisposeAsync();
            using (var journal = new Journal(store, binding.Identity, TimeProvider.System))
            {
                var conv = journal.Read(parent);
                journal.Append(conv, new Note("retry", "重试", Code: "TRANSIENT"));
                journal.Append(conv, new Note("attemptFailed", "失败", Code: "TIMEOUT"));
                journal.Append(conv, new Note("summary", "压缩摘要", Code: "LOCAL_BYTES", References: [3]));
            }

            // Reopen a fresh desk against the same store (simulating restart persistence).
            desk = NewDesk();
            SendTurn(desk, parent, "第二轮问题");
            await WaitIdleAsync(desk, parent);

            var snap = Call(desk, "snapshot", new { session = parent });
            Call(desk, "fork", new { session = parent, expected = snap.GetProperty("seq").GetInt64(), child });

            // Resolving parent's slot 1 and slot 2 inside parent works and skips retry/attemptFailed/summary.
            var r1 = Call(desk, "resolveReference", new { session = parent, uri = $"longe://session/{parent}/slot/1" }, owner: true);
            var r2 = Call(desk, "resolveReference", new { session = parent, uri = $"longe://session/{parent}/slot/2" }, owner: true);
            Assert.Equal("card", r1.GetProperty("status").GetString());
            Assert.Equal("card", r2.GetProperty("status").GetString());
            Assert.Contains($"session={parent}", r1.GetProperty("content").GetString());
            Assert.Contains($"session={parent}", r2.GetProperty("content").GetString());

            // Cross-fork lookup from parent to child (or child to parent) strictly collapses to (MISSING).
            var cross1 = Call(desk, "resolveReference", new { session = parent, uri = $"longe://session/{child}/slot/1" }, owner: true);
            var cross2 = Call(desk, "resolveReference", new { session = child, uri = $"longe://session/{parent}/slot/1" }, owner: true);
            Assert.Equal("(MISSING)", cross1.GetProperty("code").GetString());
            Assert.Equal("(MISSING)", cross2.GetProperty("code").GetString());

            // Journal integrity check passes cleanly (S-11 / S-12 immutable single-chain hash intact).
            using (var journal = new Journal(store, binding.Identity, TimeProvider.System))
            {
                var p = journal.Read(parent);
                var c = journal.Read(child);
                Assert.False(p.ReadOnly);
                Assert.False(c.ReadOnly);
                Assert.Equal(parent, c.Origin!.Parent);
            }
        }
        finally
        {
            await desk.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ResolveReferenceEnforcesProviderStoppedVsMissingAndRearviewPublicOnly_A104()
    {
        var model = new CapturingModel("practice");
        var granted = true;
        var wiring = WiringAuthState.Active;
        var run = ProviderRunState.PageClosed;
        var (root, _, _, desk, _) = CreateDesk(model, parsed =>
        {
            var ctx = new ReferenceAccessContext("", "s1", false, SensitivityLevel.Secret, SensitivityLevel.Public,
                granted, wiring, run, true);
            if (parsed.Kind == "rearview")
                return (ctx with { ProviderRun = ProviderRunState.Running }, new ReferenceTargetObject(
                    true, "rearview", "other", "other", false, SensitivityLevel.Public,
                    Fields: new Dictionary<string, string>
                    {
                        ["minute"] = "2026-12-25T10:40Z",
                        ["id"] = "abcdef012345",
                        ["chain"] = "app_wire->reference",
                        ["mark"] = "✓",
                        ["sessionId"] = "HIDE-ME",
                        ["operationId"] = "HIDE-OP"
                    },
                    HasLocalCorrelation: true));
            return (ctx, new ReferenceTargetObject(parsed.Id != "missing", parsed.Kind, "", "s1", false, SensitivityLevel.Public, "文章标题", "文章正文"));
        });

        try
        {
            var sid = Wire.Id();
            Call(desk, "create", new { session = sid, tutorial = true });

            // Authorized pure-page provider closed -> PROVIDER_STOPPED with action="open", zero content leaked.
            Assert.Throws<DeskError>(()=>Call(desk,"resolveReference",new { session = sid, uri = "longe://article/n1" }));
            var absent = Call(desk,"resolveReference",new {session=sid,uri="longe://article/missing"},owner:true);
            Assert.Equal("(MISSING)",absent.GetProperty("code").GetString());
            var stopped = Call(desk, "resolveReference", new { session = sid, uri = "longe://article/n1" }, owner: true);
            Assert.Equal("providerStopped", stopped.GetProperty("status").GetString());
            Assert.Equal("PROVIDER_STOPPED", stopped.GetProperty("code").GetString());
            Assert.Equal("open", stopped.GetProperty("action").GetString());
            Assert.False(stopped.TryGetProperty("title", out _));
            Assert.False(stopped.TryGetProperty("content", out _));

            // Unauthorized -> byte-identical (MISSING) for existing vs missing targets.
            granted = false;
            var u1 = Call(desk, "resolveReference", new { session = sid, uri = "longe://article/n1" }, owner: true).GetRawText();
            var u2 = Call(desk, "resolveReference", new { session = sid, uri = "longe://article/missing" }, owner: true).GetRawText();
            Assert.Equal(u1, u2);
            Assert.Contains("(MISSING)", u1);

            // Revoked wiring -> (MISSING).
            granted = true;
            wiring = WiringAuthState.Revoked;
            Assert.Equal("(MISSING)", Call(desk, "resolveReference", new { session = sid, uri = "longe://article/n1" }, owner: true).GetProperty("code").GetString());

            // Rearview -> public four columns only.
            wiring = WiringAuthState.Active;
            var rv = Call(desk, "resolveReference", new { session = sid, uri = "longe://rearview/rv-9" }, owner: true);
            Assert.True(rv.GetProperty("publicOnly").GetBoolean());
            var fields = rv.GetProperty("publicFields");
            Assert.Equal(new[] { "chain", "id", "mark", "minute" }, fields.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal));
            Assert.Equal("✓",fields.GetProperty("mark").GetString());
            Assert.False(rv.TryGetProperty("content",out _));
            Assert.False(fields.TryGetProperty("sessionId", out _));
            Assert.False(fields.TryGetProperty("operationId", out _));
        }
        finally
        {
            await desk.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class StubResourceBridge(ExternalResourceProvider provider, string bookId, string volId, string body)
        : IExternalResourceBridge
    {
        public IReadOnlyList<ExternalResourceProvider> ListProviders() => [provider];
        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new[] { new ExternalResourceContainer(bookId, "山林考略", 1, "2026-12-28T00:00:00Z") });
        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceListResult(
                new ExternalResourceContainer(bookId, "山林考略", 1, ""),
                [new ExternalResourceItem(volId, "上卷", "", "dg-1")]));
        public Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceItemResult(
                new ExternalResourceContainer(bookId, "山林考略", 1, ""),
                new ExternalResourceItem(volId, "上卷", "", "dg-1", body), "dg-1"));
    }

    [Fact]
    public async Task DengxiaPointerRegistryEnforcesOwnerBindingAndCodePointSpanSlicing_R87_A144()
    {
        var genuineFp = new string('a', 64);
        var otherFp = new string('b', 64);
        var body = "甲𠀀乙丙丁戊己庚";
        var uri = "longe://dengxia/shanlin-jia/v1:1-4";

        async Task<ReferenceResolveResponse> RunWithProvider(string pkgId, string providerFp, string registeredFp)
        {
            var identity = $"{pkgId}@{providerFp}";
            var appKey = new string('1', 64);
            var consentDigest = new string('c', 64);
            var provider = new ExternalResourceProvider(appKey, identity, "灯下", "本机开发者", 1,
                consentDigest, ResourceGrantPolicy.InterfaceId, "OK", true, true);
            var root = Path.Combine(Path.GetTempPath(), "longe-dx-" + Wire.Id());
            Directory.CreateDirectory(root);
            var store = Path.Combine(root, "journal");
            var binding = new DeskBinding("signed@owner", store, 1, "bundle",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
            {
                ReferenceRegistryProvider = () => ReferenceRegistry.WithStandardExtensions(registeredFp),
                ExternalResources = new StubResourceBridge(provider, "shanlin-jia", "v1", body),
                ModelMaxSensitivity = (_, _) => SensitivityLevel.Secret
            };
            await using var desk = new AgentDesk(binding, [new CapturingModel("practice")], TimeProvider.System,
                journal: new Journal(store, binding.Identity, TimeProvider.System),
                effects: new DocumentService(Path.Combine(store, "effects"), binding.Identity, TimeProvider.System));
            try
            {
                var sid = Wire.Id();
                Call(desk, "create", new { session = sid, tutorial = true });
                var info = Call(desk, "resourceProviders", new { session = sid }, owner: true).GetProperty("providers")[0];
                var listed = Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(
                    JsonSerializer.SerializeToElement(new
                    {
                        session = sid,
                        providerKey = info.GetProperty("appKey").GetString(),
                        stamp = info.GetProperty("stamp").GetString()
                    }, TestWire.Json), CancellationToken.None));
                Call(desk, "resourceGrant", new
                {
                    session = sid,
                    providerKey = appKey,
                    choice = listed.GetProperty("choice").GetString(),
                    resourceId = "shanlin-jia",
                    resourceLabel = "山林考略",
                    executor = "longe"
                }, owner: true);

                // The picker names items by the kind whose owner answered, never a note for a book.
                // It comes first because a full read uses up the one-time grant.
                var picked = Assert.IsType<JsonElement>(await desk.NoteReferencesAsync(
                    JsonSerializer.SerializeToElement(new { session = sid }, TestWire.Json), CancellationToken.None));
                var owned = pkgId == "ai.dengxia.reader" && providerFp == registeredFp;
                Assert.Equal(owned ? "longe://dengxia/shanlin-jia/v1" : "longe://note/shanlin-jia/v1",
                    picked.GetProperty("items")[0].GetProperty("uri").GetString());
                var res = await desk.ResolveReferenceAsync(
                    JsonSerializer.SerializeToElement(new { session = sid, uri, full = true }, TestWire.Json),
                    CancellationToken.None);
                return res;
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        // Genuine ai.dengxia.reader with matching registered publisher fingerprint resolves exact code-point span [1, 4).
        var ok = await RunWithProvider("ai.dengxia.reader", genuineFp, genuineFp);
        Assert.Equal("card", ok.Status);
        Assert.Equal("OK", ok.Code);
        Assert.Equal("dengxia", ok.Kind);
        Assert.Equal("𠀀乙丙", ok.Content);

        // Spoofed package ID with same fingerprint collapses to indistinguishable (MISSING).
        var spoofPkg = await RunWithProvider("dev.fake.dengxia", genuineFp, genuineFp);
        Assert.Equal("missing", spoofPkg.Status);
        Assert.Equal("(MISSING)", spoofPkg.Code);
        Assert.Null(spoofPkg.Content);

        // Same package ID with mismatched fingerprint collapses to (MISSING).
        var spoofFp = await RunWithProvider("ai.dengxia.reader", otherFp, genuineFp);
        Assert.Equal("missing", spoofFp.Status);
        Assert.Equal("(MISSING)", spoofFp.Code);

        // Unregistered publisher fingerprint (empty) fails closed to (MISSING).
        var failClosed = await RunWithProvider("ai.dengxia.reader", genuineFp, "");
        Assert.Equal("missing", failClosed.Status);
        Assert.Equal("(MISSING)", failClosed.Code);
    }
}
