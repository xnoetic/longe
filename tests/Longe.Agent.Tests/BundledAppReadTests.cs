using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Xunit;

namespace Longe.Agent.Tests;

/// <summary>D-130 / Workbench R-67 / Host R-98. Verifies automatic bundled-app read-only discovery & read tools,
/// cloud vs local sensitivity boundaries, third-party isolation, incognito/LiuPei isolation, mid-flight mode/block
/// revocation, and non-incognito usage touch recording.</summary>
public sealed class BundledAppReadTests : IDisposable
{
    private readonly string root;

    public BundledAppReadTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-bundled-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch { }
    }

    private sealed class MockStorageGate : IStorageGate
    {
        public bool AllowsRequest { get; set; } = true;
        public bool AllowsAutomatic { get; set; } = true;
        public bool AllowsChange { get; set; } = true;
        public bool Report(Exception error, string domain) => false;
    }

    private sealed class FakeBundledBridge : IExternalResourceBridge
    {
        public bool WhiteboardBundled { get; set; } = true;
        public bool WhiteboardDefaultRead { get; set; } = true;
        public bool WhiteboardUsable { get; set; } = true;
        public long ReadRevision { get; set; }
        public long AgentReadRevision(string appIdentity) => ReadRevision;
        public bool IncludeThirdParty { get; set; }
        public HashSet<string> BlockedContainers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ContainerSensitivity { get; } = new(StringComparer.Ordinal)
        {
            ["wb_open"] = "public",
            ["wb_secret"] = "secret"
        };
        public List<(string App, string Iface, string? Container)> Touches { get; } = [];
        public TaskCompletionSource<ExternalResourceReadResult>? HoldNextRead { get; set; }
        public TaskCompletionSource? ReadEntered { get; set; }
        public int ThirdPartyCalls { get; private set; }

        public IReadOnlyList<ExternalResourceProvider> ListProviders()
        {
            var list = new List<ExternalResourceProvider>
            {
                new(
                    AppKey: new('1', 64),
                    AppIdentity: "ai.longe.whiteboard@" + new string('a', 64),
                    AppName: "思维白板",
                    Publisher: "Longe",
                    AppGeneration: 1,
                    ProviderDigest: new('d', 64),
                    InterfaceId: ResourceGrantPolicy.InterfaceId,
                    StatusCode: WhiteboardUsable ? "OK" : "PROVIDER_STOPPED",
                    Usable: WhiteboardUsable,
                    ProviderUp: WhiteboardUsable,
                    HasWorker: true,
                    IsBundled: WhiteboardBundled,
                    SupportsSearch: true,
                    SupportsRange: true,
                    DefaultReadEnabled: WhiteboardBundled && WhiteboardDefaultRead)
            };
            if (IncludeThirdParty)
            {
                list.Add(new ExternalResourceProvider(
                    AppKey: new('2', 64),
                    AppIdentity: "com.thirdparty.notes@" + new string('b', 64),
                    AppName: "第三方笔记",
                    Publisher: "External Dev",
                    AppGeneration: 1,
                    ProviderDigest: new('e', 64),
                    InterfaceId: ResourceGrantPolicy.InterfaceId,
                    StatusCode: "OK",
                    Usable: true,
                    ProviderUp: true,
                    HasWorker: true,
                    IsBundled: false,
                    SupportsSearch: true,
                    SupportsRange: true,
                    DefaultReadEnabled: true)); // Even if caller sets true, ExposeBundledRead MUST reject IsBundled=false!
            }
            return list;
        }

        public bool IsBundledDefaultReadEnabled(string appIdentity) =>
            appIdentity.StartsWith("ai.longe.whiteboard@", StringComparison.Ordinal) && WhiteboardBundled && WhiteboardDefaultRead;

        public bool IsContainerBlocked(string appIdentity, string containerId) =>
            BlockedContainers.Contains(containerId);

        public void RecordAppTouch(string appIdentity, string interfaceId, string? containerId = null) =>
            Touches.Add((appIdentity, interfaceId, containerId));

        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (providerKey == new string('2', 64))
            {
                ThirdPartyCalls++;
                return Task.FromResult(new[] { new ExternalResourceContainer("tp_1", "第三方私密本", 1, "2026-12-30T00:00:00Z", "public") });
            }
            return Task.FromResult(new[]
            {
                new ExternalResourceContainer("wb_open", "产品路线白板", 2, "2026-12-30T09:00:00Z", ContainerSensitivity["wb_open"]),
                new ExternalResourceContainer("wb_secret", "私人财务草稿_DO_NOT_LEAK", 1, "2026-12-30T10:00:00Z", ContainerSensitivity["wb_secret"])
            });
        }

        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceListResult(null, []));

        public async Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (providerKey == new string('2', 64)) ThirdPartyCalls++;
            ReadEntered?.TrySetResult();
            if (HoldNextRead is { } hold)
            {
                var held = await hold.Task.ConfigureAwait(false);
                if (stillAllowed?.Invoke() == false) throw new DeskError("WIRING_ENDED");
                return held;
            }
            if (containerId == "wb_open")
            {
                return new ExternalResourceReadResult(
                    new ExternalResourceContainer("wb_open", "产品路线白板", 1, "2026-12-30T09:00:00Z", ContainerSensitivity["wb_open"]),
                    [new ExternalResourceItem("c1", "里程碑卡片", "2026-12-30T09:00:00Z", "dg_open_1", "卡片：默认给 Agent 开放白板只读权限")],
                    "dg_board_open", ContainerSensitivity["wb_open"]);
            }
            if (containerId == "wb_secret")
            {
                return new ExternalResourceReadResult(
                    new ExternalResourceContainer("wb_secret", "私人财务草稿_DO_NOT_LEAK", 1, "2026-12-30T10:00:00Z", ContainerSensitivity["wb_secret"]),
                    [new ExternalResourceItem("s1", "账户", "2026-12-30T10:00:00Z", "dg_sec_1", "TOP_SECRET_BANK_42")],
                    "dg_board_sec", ContainerSensitivity["wb_secret"]);
            }
            return new ExternalResourceReadResult(null, [], "", "secret");
        }

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
            ReadItemAsync(providerKey, expectedGeneration, containerId, itemId, null, null, stillAllowed, token);

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, int? start, int? end, Func<bool>? stillAllowed, CancellationToken token)
        {
            var sens = ContainerSensitivity.GetValueOrDefault(containerId, "secret");
            if (containerId == "wb_open" && itemId == "c1")
            {
                return Task.FromResult(new ExternalResourceItemResult(
                    new ExternalResourceContainer("wb_open", "产品路线白板", 1, "2026-12-30T09:00:00Z", sens),
                    new ExternalResourceItem("c1", "里程碑卡片", "2026-12-30T09:00:00Z", "dg_item_1", "默认给 Agent 开放", Truncated: false, ContentDigest: "cd_1"),
                    "dg_item_1", new ExternalResourceRange(0, 12), 12, null, sens));
            }
            return Task.FromResult(new ExternalResourceItemResult(null, null, "", null, null, null, sens));
        }

        public Task<ExternalResourceSearchResult> SearchAsync(string providerKey, long expectedGeneration, string containerId, string query, string? cursor, Func<bool>? stillAllowed, CancellationToken token)
        {
            var sens = ContainerSensitivity.GetValueOrDefault(containerId, "secret");
            if (containerId == "wb_open")
            {
                return Task.FromResult(new ExternalResourceSearchResult(
                    new ExternalResourceContainer("wb_open", "产品路线白板", 1, "2026-12-30T09:00:00Z", sens),
                    [new ExternalResourceSearchHit("c1", "里程碑卡片", 0, 6, "默认给 Agent", "dg_open_1")],
                    null, sens));
            }
            return Task.FromResult(new ExternalResourceSearchResult(
                new ExternalResourceContainer("wb_secret", "私人财务草稿_DO_NOT_LEAK", 1, "2026-12-30T10:00:00Z", sens),
                [new ExternalResourceSearchHit("s1", "账户", 0, 5, "TOP_SECRET_BANK_42", "dg_sec_1")],
                null, sens));
        }
    }

    private sealed class ScriptedModel(ModelProfile profile, Func<Turn, Completion> respond) : IModel
    {
        public List<Turn> Turns { get; } = [];
        public ModelProfile Profile { get; } = profile;
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Turns.Add(turn);
            var c = respond(turn);
            if (!string.IsNullOrEmpty(c.Text)) onText(c.Text);
            return Task.FromResult(c);
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o, TestWire.Json);

    private static JsonElement Call(AgentDesk desk, string operation, object input, bool trusted = false) =>
        Elem(desk.Invoke(operation, Elem(input), trusted));

    private AgentDesk CreateDesk(FakeBundledBridge bridge, IModel model)
    {
        var binding = new DeskBinding(
            "ai.longe.workbench@" + new string('9', 64),
            Path.Combine(root, "store-" + Guid.NewGuid().ToString("N")[..8]),
            1,
            new string('8', 64),
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "",
            (a, _) => { a(); return Task.CompletedTask; })
        {
            ExternalResources = bridge,
            Storage = new MockStorageGate()
        };
        return new AgentDesk(binding, [model], workspaceTools: false);
    }

    private static async Task<JsonElement> WaitTurnDoneAsync(AgentDesk desk, string sessionId)
    {
        for (var i = 0; i < 200; i++)
        {
            var snap = Call(desk, "snapshot", new { session = sessionId, after = 0 });
            if (!snap.GetProperty("busy").GetBoolean()) return snap;
            await Task.Delay(25);
        }
        throw new TimeoutException("Agent turn did not finish in time.");
    }

    private static string CreateAndRouteSession(AgentDesk desk, ModelProfile profile, bool incognito = false)
    {
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = false, incognito }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("route", Elem(new
        {
            session = sid,
            expected = snap.GetProperty("seq").GetInt64(),
            model = profile.Id,
            references = Array.Empty<long>(),
            external = profile.External,
            all = true
        }), true);
        return sid;
    }

    private static void Submit(AgentDesk desk, string sessionId, string modelId, string text, string? executor = null)
    {
        var snap = Call(desk, "snapshot", new { session = sessionId, after = 0 });
        desk.Invoke("draft", Elem(new { session = sessionId, version = snap.GetProperty("draftVersion").GetInt64(), text }), false);
        snap = Call(desk, "snapshot", new { session = sessionId, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sessionId,
            request = Wire.Id(),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = modelId,
            text,
            executor
        }), false);
    }

    // R-54 / R-67 / R-98. Exercise the same owner choice and one-time receipt as the manual access UI.
    private static readonly ModelProfile Cloud = new("cloud", "云端模型", "https://api.example.com", true,
        128000, 8192, SupportsTools: true, Dialogue: true);

    private static async Task<JsonElement> Preview(AgentDesk desk, string session)
    {
        var info = Call(desk, "resourceProviders", new { session }, true).GetProperty("providers")[0];
        var input = Elem(new { session, providerKey = info.GetProperty("appKey"), stamp = info.GetProperty("stamp") });
        return Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(input, default));
    }

    private static JsonElement GrantOpenBoard(AgentDesk desk, string session, JsonElement preview) =>
        Call(desk, "resourceGrant", new
        {
            session, providerKey = preview.GetProperty("provider").GetProperty("appKey"),
            choice = preview.GetProperty("choice"), resourceId = "wb_open", resourceLabel = "产品路线白板"
        }, true);

    [Fact]
    public async Task BlockedContainerIsUnavailableForManualAuthorizationEvenWithAnEarlierPreview()
    {
        var bridge = new FakeBundledBridge { WhiteboardDefaultRead = false };
        await using var desk = CreateDesk(bridge, new ScriptedModel(Cloud, _ => throw new InvalidOperationException()));
        var sid = CreateAndRouteSession(desk, Cloud);
        var before = await Preview(desk, sid);
        bridge.BlockedContainers.Add("wb_open");
        Assert.Throws<DeskError>(() => GrantOpenBoard(desk, sid, before));
        var after = await Preview(desk, sid);
        Assert.Equal("wb_secret", Assert.Single(after.GetProperty("containers").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task BlockedContainerDisablesAlreadyIssuedManualReceipt()
    {
        var bridge = new FakeBundledBridge { WhiteboardDefaultRead = false };
        var model = new ScriptedModel(Cloud, _ => new Completion("完成。", [], new(10, 5)));
        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, Cloud);
        Assert.True(GrantOpenBoard(desk, sid, await Preview(desk, sid)).GetProperty("usable").GetBoolean());
        bridge.BlockedContainers.Add("wb_open");
        Submit(desk, sid, Cloud.Id, "看看白板");
        var snap = await WaitTurnDoneAsync(desk, sid);
        Assert.False(snap.GetProperty("resource").GetProperty("usable").GetBoolean());
        var sent = Assert.Single(model.Turns);
        Assert.DoesNotContain(sent.Tools, ResourceGrantPolicy.IsReadTool);
        Assert.DoesNotContain("wb_open", sent.Messages[0].Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalOnlyReadRefusesBeforeReturningDigestOrLength(bool manual)
    {
        var bridge = new FakeBundledBridge { WhiteboardDefaultRead = !manual };
        bridge.ContainerSensitivity["wb_open"] = "secret";
        var call = manual
            ? new ToolCall("i1", "read_resource_item", """{"resourceId":"wb_open","itemId":"c1","expectedDigest":"old"}""")
            : new ToolCall("i1", "read_app_item", """{"app":"ai.longe.whiteboard","containerId":"wb_open","itemId":"c1","expectedDigest":"old"}""");
        var model = new ScriptedModel(Cloud, t => t.Messages.Any(m => m.Role == "tool")
            ? new Completion("没有可读内容。", [], new(10, 5)) : new Completion("", [call], new(10, 5)));
        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, Cloud);
        if (manual) GrantOpenBoard(desk, sid, await Preview(desk, sid));
        Submit(desk, sid, Cloud.Id, "继续读上一段");
        await WaitTurnDoneAsync(desk, sid);
        var output = model.Turns[^1].Messages.Single(m => m.Role == "tool").Content;
        Assert.Contains("WATERMARK_EXCEEDED", output);
        Assert.DoesNotContain("dg_item_1", output);
        Assert.DoesNotContain("totalLength", output);
        Assert.Empty(bridge.Touches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SensitivityChangeInvalidatesAnInFlightPublicReply(bool manual)
    {
        var bridge = new FakeBundledBridge
        {
            WhiteboardDefaultRead = !manual,
            HoldNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var call = manual
            ? new ToolCall("r1", "read_resource", """{"resourceId":"wb_open"}""")
            : new ToolCall("r1", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_open"}""");
        var model = new ScriptedModel(Cloud, t => t.Messages.Any(m => m.Role == "tool")
            ? new Completion("已终止。", [], new(10, 5)) : new Completion("", [call], new(10, 5)));
        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, Cloud);
        if (manual) GrantOpenBoard(desk, sid, await Preview(desk, sid));
        Submit(desk, sid, Cloud.Id, "读白板");
        await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bridge.ContainerSensitivity["wb_open"] = "secret";
        bridge.ReadRevision++;
        bridge.HoldNextRead.SetResult(new ExternalResourceReadResult(
            new("wb_open", "产品路线白板", 1, "", "public"),
            [new("c1", "里程碑", "", "d1", "LATE_DATA_MUST_NOT_DELIVER")], "d1", "public"));
        await WaitTurnDoneAsync(desk, sid);
        var output = model.Turns[^1].Messages.Single(m => m.Role == "tool").Content;
        Assert.Contains("WIRING_ENDED", output);
        Assert.DoesNotContain("LATE_DATA_MUST_NOT_DELIVER", output);
        Assert.Empty(bridge.Touches);
    }

    [Fact]
    public async Task ManualReceiptAndBundledReadToolsShareTheLoggedCatalogue()
    {
        var bridge = new FakeBundledBridge();
        var model = new ScriptedModel(Cloud, _ => new Completion("完成。", [], new(10, 5)));
        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, Cloud);
        GrantOpenBoard(desk, sid, await Preview(desk, sid));
        Submit(desk, sid, Cloud.Id, "读白板");
        var snap = await WaitTurnDoneAsync(desk, sid);
        var sent = Assert.Single(model.Turns);
        Assert.Contains("read_resource", sent.Tools);
        Assert.Contains("read_app_container", sent.Tools);
        var intent = snap.GetProperty("history").EnumerateArray().Select(x => x.GetProperty("item"))
            .Single(item => item.GetProperty("kind").GetString() == "modelIntent");
        Assert.Equal(Contracts.ToolCatalogDigest(sent.Tools), intent.GetProperty("capability").GetProperty("toolCatalogDigest").GetString());
    }

    [Theory]
    [InlineData("list_app_containers", """{"app":"ai.longe.whiteboard"}""")]
    [InlineData("search_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_open","query":"默认"}""")]
    [InlineData("read_app_item", """{"app":"ai.longe.whiteboard","containerId":"wb_open","itemId":"c1"}""")]
    public async Task RevocationWhileAnotherCallIsPendingStopsEarlierResultsBeforeModelDispatch(string tool, string args)
    {
        var bridge = new FakeBundledBridge
        {
            HoldNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var model = new ScriptedModel(Cloud, t => t.Messages.Any(m => m.Role == "tool")
            ? new Completion("完成。", [], new(10, 5))
            : new Completion("", [new ToolCall("c1", tool, args),
                new ToolCall("c2", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"other"}""")], new(10, 5)));
        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, Cloud);
        Submit(desk, sid, Cloud.Id, "读白板");
        await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bridge.BlockedContainers.Add("wb_open");
        bridge.HoldNextRead.SetResult(new ExternalResourceReadResult(null, [], "", "public"));
        var snap = await WaitTurnDoneAsync(desk, sid);
        Assert.Single(model.Turns);
        Assert.Contains("REVOKED", snap.GetProperty("history").GetRawText());
    }

    [Fact]
    public async Task CloudModelReadsPublicWhiteboardAutomaticallyAndNeverSeesLocalOnlyBoard()
    {
        var bridge = new FakeBundledBridge { IncludeThirdParty = true };
        var cloudProfile = new ModelProfile("cloud", "云端模型", "https://api.example.com", External: true, 128000, 8192, SupportsTools: true, Dialogue: true);
        var model = new ScriptedModel(cloudProfile, turn =>
        {
            var toolMsgs = turn.Messages.Where(m => m.Role == "tool").ToArray();
            if (toolMsgs.Length == 0)
                return new Completion("", [new ToolCall("c1", "list_app_containers", """{"app":"ai.longe.whiteboard"}""")], new Usage(10, 5));
            if (toolMsgs.Length == 1)
                return new Completion("", [
                    new ToolCall("c2", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_open"}"""),
                    new ToolCall("c3", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_secret"}"""),
                    new ToolCall("c4", "list_app_containers", """{"app":"com.thirdparty.notes"}""")
                ], new Usage(20, 10));
            return new Completion("已读取产品路线白板内容。", [], new Usage(30, 15));
        });

        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, cloudProfile);
        Submit(desk, sid, cloudProfile.Id, "帮我看看思维白板里写了什么");
        await WaitTurnDoneAsync(desk, sid);

        // Step 1: Bundled tools automatically offered + dynamic system prompt mentions 思维白板 and NEVER mentions third-party app.
        Assert.NotEmpty(model.Turns);
        var t0 = model.Turns[0];
        Assert.Contains("list_app_containers", t0.Tools);
        Assert.Contains("read_app_container", t0.Tools);
        Assert.Contains("search_app_container", t0.Tools);
        Assert.Contains("read_app_item", t0.Tools);
        var sys = t0.Messages[0].Content;
        Assert.Contains("思维白板", sys);
        Assert.Contains("ai.longe.whiteboard", sys);
        Assert.DoesNotContain("com.thirdparty.notes", sys);

        // Step 2: Tool outputs verified: list hides secret board without leaking title/id; public board reads cleanly;
        // direct secret read blocked with WATERMARK_EXCEEDED; third-party never called.
        var finalMsgs = model.Turns[^1].Messages.Where(m => m.Role == "tool").ToArray();
        Assert.Equal(4, finalMsgs.Length);
        var listOut = finalMsgs[0].Content;
        Assert.Contains("wb_open", listOut);
        Assert.Contains("产品路线白板", listOut);
        Assert.DoesNotContain("wb_secret", listOut);
        Assert.DoesNotContain("DO_NOT_LEAK", listOut);
        Assert.Contains("\"skippedLocalOnly\":1", listOut);

        var openOut = finalMsgs[1].Content;
        Assert.Contains("默认给 Agent 开放白板只读权限", openOut);
        Assert.Contains("\"sensitivity\":\"public\"", openOut);

        var secretOut = finalMsgs[2].Content;
        Assert.Contains("WATERMARK_EXCEEDED", secretOut);
        Assert.DoesNotContain("TOP_SECRET_BANK_42", secretOut);

        var thirdPartyOut = finalMsgs[3].Content;
        Assert.Contains("(MISSING)", thirdPartyOut);
        Assert.Equal(0, bridge.ThirdPartyCalls);

        // Non-incognito touches recorded for list (null container) and wb_open only — never for denied wb_secret.
        Assert.Contains(bridge.Touches, t => t.Container == null && t.App.StartsWith("ai.longe.whiteboard@"));
        Assert.Contains(bridge.Touches, t => t.Container == "wb_open");
        Assert.DoesNotContain(bridge.Touches, t => t.Container == "wb_secret");

        // ReadsProject knows bundled read tools brought external app data into the session (web egress guard).
        Assert.True(AgentDesk.ReadsProject("list_app_containers"));
        Assert.True(AgentDesk.ReadsProject("read_app_container"));
        Assert.True(AgentDesk.ReadsProject("search_app_container"));
        Assert.True(AgentDesk.ReadsProject("read_app_item"));
    }

    [Fact]
    public async Task LocalModelReadsLocalOnlyBoardAndRaisesSessionWatermark()
    {
        var bridge = new FakeBundledBridge();
        var localProfile = new ModelProfile("local", "本机模型", "http://127.0.0.1:11434", External: false, 128000, 8192, SupportsTools: true, Dialogue: true);
        var model = new ScriptedModel(localProfile, turn =>
        {
            var toolMsgs = turn.Messages.Where(m => m.Role == "tool").ToArray();
            if (toolMsgs.Length == 0)
                return new Completion("", [new ToolCall("c1", "list_app_containers", """{"app":"思维白板"}""")], new Usage(10, 5));
            if (toolMsgs.Length == 1)
                return new Completion("", [new ToolCall("c2", "read_app_container", """{"app":"思维白板","containerId":"wb_secret"}""")], new Usage(10, 5));
            return new Completion("已在本机阅读私密白板。", [], new Usage(10, 5));
        });

        await using var desk = CreateDesk(bridge, model);
        var sid = CreateAndRouteSession(desk, localProfile);
        Submit(desk, sid, localProfile.Id, "读取我的私密白板");
        var snap = await WaitTurnDoneAsync(desk, sid);

        var finalMsgs = model.Turns[^1].Messages.Where(m => m.Role == "tool").ToArray();
        Assert.Contains("wb_secret", finalMsgs[0].Content);
        Assert.Contains("\"skippedLocalOnly\":0", finalMsgs[0].Content);
        Assert.Contains("TOP_SECRET_BANK_42", finalMsgs[1].Content);
        Assert.Contains("\"sensitivity\":\"secret\"", finalMsgs[1].Content);
        // Session watermark MUST rise to Secret after reading secret board.
        Assert.Equal("Secret", snap.GetProperty("memory").GetProperty("watermark").GetString());
    }

    [Fact]
    public async Task IncognitoLiupeiAndManualModeNeverExposeBundledReadTools()
    {
        var bridge = new FakeBundledBridge();
        var cloudProfile = new ModelProfile("cloud", "云端模型", "https://api.example.com", External: true, 128000, 8192, SupportsTools: true, Dialogue: true);
        var model = new ScriptedModel(cloudProfile, _ => new Completion("好的。", [], new Usage(10, 5)));
        await using var desk = CreateDesk(bridge, model);

        // 1. Incognito session -> NO bundled read tools, NO touch recorded.
        var incId = CreateAndRouteSession(desk, cloudProfile, incognito: true);
        Submit(desk, incId, cloudProfile.Id, "看看白板");
        await WaitTurnDoneAsync(desk, incId);
        Assert.DoesNotContain("list_app_containers", model.Turns[^1].Tools);
        Assert.DoesNotContain("思维白板", model.Turns[^1].Messages[0].Content);
        Assert.Empty(bridge.Touches);

        // 2. LiuPei executor -> NO bundled read tools.
        var lpId = CreateAndRouteSession(desk, cloudProfile);
        Submit(desk, lpId, cloudProfile.Id, "帮我看看白板", executor: "liupei");
        await WaitTurnDoneAsync(desk, lpId);
        Assert.DoesNotContain("list_app_containers", model.Turns[^1].Tools);

        // 3. Owner switched whiteboard to manual/off -> NO bundled read tools.
        bridge.WhiteboardDefaultRead = false;
        var manId = CreateAndRouteSession(desk, cloudProfile);
        Submit(desk, manId, cloudProfile.Id, "再看看白板");
        await WaitTurnDoneAsync(desk, manId);
        Assert.DoesNotContain("list_app_containers", model.Turns[^1].Tools);
        Assert.DoesNotContain("随附应用默认只读权限", model.Turns[^1].Messages[0].Content);
    }

    [Fact]
    public async Task BlockedContainerIsHiddenFromListAndRefusedOnDirectReadAndMidFlightRevokeDropsResult()
    {
        var bridge = new FakeBundledBridge();
        bridge.BlockedContainers.Add("wb_open");
        var cloudProfile = new ModelProfile("cloud", "云端模型", "https://api.example.com", External: true, 128000, 8192, SupportsTools: true, Dialogue: true);

        // Part A: Blocked container hidden in list & refused on direct read.
        var m1 = new ScriptedModel(cloudProfile, turn =>
        {
            var toolMsgs = turn.Messages.Where(m => m.Role == "tool").ToArray();
            if (toolMsgs.Length == 0)
                return new Completion("", [
                    new ToolCall("c1", "list_app_containers", """{"app":"ai.longe.whiteboard"}"""),
                    new ToolCall("c2", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_open"}""")
                ], new Usage(10, 5));
            return new Completion("看不到已关闭的白板。", [], new Usage(10, 5));
        });
        await using (var desk = CreateDesk(bridge, m1))
        {
            var sid = CreateAndRouteSession(desk, cloudProfile);
            Submit(desk, sid, cloudProfile.Id, "读白板");
            await WaitTurnDoneAsync(desk, sid);
            var toolMsgs = m1.Turns[^1].Messages.Where(m => m.Role == "tool").ToArray();
            Assert.DoesNotContain("wb_open", toolMsgs[0].Content);
            Assert.Contains("\"skippedBlocked\":1", toolMsgs[0].Content);
            Assert.Contains("(MISSING)", toolMsgs[1].Content);
            Assert.DoesNotContain("默认给 Agent 开放白板只读权限", toolMsgs[1].Content);
        }

        // Part B: Mid-flight mode revocation drops late provider answer before delivery.
        bridge.BlockedContainers.Clear();
        bridge.HoldNextRead = new TaskCompletionSource<ExternalResourceReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m2 = new ScriptedModel(cloudProfile, turn =>
        {
            var toolMsgs = turn.Messages.Where(m => m.Role == "tool").ToArray();
            if (toolMsgs.Length == 0)
                return new Completion("", [new ToolCall("c1", "read_app_container", """{"app":"ai.longe.whiteboard","containerId":"wb_open"}""")], new Usage(10, 5));
            return new Completion("读取已中止。", [], new Usage(10, 5));
        });
        await using (var desk = CreateDesk(bridge, m2))
        {
            var sid = CreateAndRouteSession(desk, cloudProfile);
            Submit(desk, sid, cloudProfile.Id, "读白板");
            await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Owner turns off default read while provider read is still in-flight!
            bridge.WhiteboardDefaultRead = false;
            bridge.HoldNextRead.SetResult(new ExternalResourceReadResult(
                new ExternalResourceContainer("wb_open", "产品路线白板", 1, "2026-12-30T09:00:00Z", "public"),
                [new ExternalResourceItem("c1", "里程碑", "2026-12-30T09:00:00Z", "d1", "LATE_DATA_MUST_NOT_DELIVER")],
                "dg_late", "public"));
            await WaitTurnDoneAsync(desk, sid);
            var toolOut = m2.Turns[^1].Messages.Single(m => m.Role == "tool").Content;
            Assert.Contains("WIRING_ENDED", toolOut);
            Assert.DoesNotContain("LATE_DATA_MUST_NOT_DELIVER", toolOut);
            Assert.DoesNotContain("list_app_containers", m2.Turns[^1].Tools);
            Assert.DoesNotContain("ai.longe.whiteboard", m2.Turns[^1].Messages[0].Content);
            Assert.DoesNotContain(bridge.Touches, t => t.Container == "wb_open");
        }
    }
}
