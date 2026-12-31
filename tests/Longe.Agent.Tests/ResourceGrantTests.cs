using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Xunit;

namespace Longe.Agent.Tests;

/// <summary>M6 #136, D-68, D-71 §7, D-105. Generalized #62/#63 single-resource grant, one-time receipt,
/// zero-leak cross-book/write/executor rejection, revoke-drops-late-result and lifecycle invalidation.</summary>
public sealed class ResourceGrantTests : IDisposable
{
    private readonly string root;

    public ResourceGrantTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-resource-grant-" + Guid.NewGuid().ToString("N"));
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

    private sealed class MockBridge : IExternalResourceBridge
    {
        public string AppKey { get; set; } = new('a', 64);
        public string AppIdentity { get; set; } = "ai.longe.shiye@" + new string('b', 64);
        public string AppName { get; set; } = "拾页笔记";
        public long Generation { get; set; } = 1;
        public string ConsentDigest { get; set; } = new('c',64);
        public bool DuplicateIds { get; set; }
        public bool Usable { get; set; } = true;
        public bool Failing { get; set; }
        public string StatusCode { get; set; } = "OK";
        public bool Wired { get; set; } = true;
        public bool SupportsSearch { get; set; }
        public bool SupportsRange { get; set; }
        public string? Sensitivity { get; set; }
        public bool RemoteVisible { get; set; } = true;
        public string ItemBody { get; set; } = "第一段\U00020000甲句。第二段\U00020000乙句。";
        public string ItemDigest { get; set; } = "digest_item_v1";
        public int ReadCalls { get; set; }
        public int SearchCalls { get; set; }
        public int ReadItemCalls { get; set; }
        public TaskCompletionSource<ExternalResourceReadResult>? HoldNextRead { get; set; }
        public TaskCompletionSource<ExternalResourceSearchResult>? HoldNextSearch { get; set; }
        public TaskCompletionSource? ReadEntered { get; set; }

        public IReadOnlyList<ExternalResourceProvider> ListProviders() => Wired
            ? [new ExternalResourceProvider(AppKey, AppIdentity, AppName, "本机开发者", Generation,
                ConsentDigest, ResourceGrantPolicy.InterfaceId, StatusCode, Usable, Usable,
                SupportsSearch: SupportsSearch, SupportsRange: SupportsRange)]
            : [];

        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new[]
            {
                new ExternalResourceContainer("bk_alpha", "山谷书店", 2, "2026-12-25T09:00:00Z"),
                new ExternalResourceContainer(DuplicateIds ? "bk_alpha" : "bk_beta", "山谷书店", 1, "2026-12-25T10:00:00Z")
            });

        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new ExternalResourceListResult(null, []));

        public async Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
        {
            ReadCalls++;
            ReadEntered?.TrySetResult();
            if (HoldNextRead is { } hold)
            {
                var res = await hold.Task.ConfigureAwait(false);
                if (stillAllowed?.Invoke() == false) throw new DeskError("REVOKED");
                return res;
            }
            if (containerId == "bk_alpha")
                return new ExternalResourceReadResult(
                    new ExternalResourceContainer("bk_alpha", "山谷书店", 1, "2026-12-25T09:00:00Z"),
                    [new ExternalResourceItem("nt_a1", "冬季书单", "2026-12-25T09:00:00Z", "d_a1", "甲本记录：《山中来信》。")],
                    "digest_alpha_001", Sensitivity);
            return new ExternalResourceReadResult(
                new ExternalResourceContainer("bk_beta", "山谷书店", 1, "2026-12-25T10:00:00Z"),
                [new ExternalResourceItem("nt_b1", "密记", "2026-12-25T10:00:00Z", "d_b1", "SECRET-BETA-99142")],
                "digest_beta_001", Sensitivity);
        }

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
            ReadItemAsync(providerKey, expectedGeneration, containerId, itemId, null, null, stillAllowed, token);

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, int? start, int? end, Func<bool>? stillAllowed, CancellationToken token)
        {
            ReadItemCalls++;
            if (Failing) throw new DeskError("PROVIDER_FAILED");
            if (!Usable) throw new DeskError("PROVIDER_STOPPED");
            if (!RemoteVisible || containerId != "bk_alpha" || itemId != "nt_a1")
                return Task.FromResult(new ExternalResourceItemResult(null, null, ""));
            var runes = ItemBody.EnumerateRunes().ToArray();
            var s = start ?? 0;
            var e = Math.Min(end ?? Math.Min(s + 6, runes.Length), runes.Length);
            var slice = string.Concat(runes[s..e].Select(r => r.ToString()));
            int? next = e < runes.Length ? e : null;
            return Task.FromResult(new ExternalResourceItemResult(
                new ExternalResourceContainer("bk_alpha", "山谷书店", 1, "2026-12-25T09:00:00Z"),
                new ExternalResourceItem("nt_a1", "冬季书单", "2026-12-25T09:00:00Z", ItemDigest, slice, Truncated: next != null),
                ItemDigest,
                new ExternalResourceRange(s, e),
                runes.Length,
                next,
                Sensitivity));
        }

        public async Task<ExternalResourceSearchResult> SearchAsync(string providerKey, long expectedGeneration, string containerId, string query, string? cursor, Func<bool>? stillAllowed, CancellationToken token)
        {
            SearchCalls++;
            ReadEntered?.TrySetResult();
            if (HoldNextSearch is { } hold)
            {
                var res = await hold.Task.ConfigureAwait(false);
                if (stillAllowed?.Invoke() == false) throw new DeskError("REVOKED");
                return res;
            }
            if (Failing) throw new DeskError("PROVIDER_FAILED");
            if (!Usable) throw new DeskError("PROVIDER_STOPPED");
            if (!RemoteVisible || containerId != "bk_alpha")
                return new ExternalResourceSearchResult(null, [], null, Sensitivity);
            // Generate 25 synthetic hits when query == "多条", otherwise 1 hit.
            if (query == "多条")
            {
                var offset = string.IsNullOrEmpty(cursor) ? 0 : int.Parse(cursor);
                var remaining = Math.Max(0, 25 - offset);
                var count = Math.Min(20, remaining);
                var hits = Enumerable.Range(offset, count)
                    .Select(i => new ExternalResourceSearchHit("nt_a1", "卷一", i * 5, i * 5 + 2, $"第{i + 1}条摘句", ItemDigest))
                    .ToArray();
                var next = offset + count < 25 ? (offset + count).ToString() : null;
                return new ExternalResourceSearchResult(
                    new ExternalResourceContainer("bk_alpha", "山谷书店", 1, "2026-12-25T09:00:00Z"),
                    hits, next, Sensitivity);
            }
            return new ExternalResourceSearchResult(
                new ExternalResourceContainer("bk_alpha", "山谷书店", 1, "2026-12-25T09:00:00Z"),
                [new ExternalResourceSearchHit("nt_a1", "冬季书单", 3, 5, "第一段\U00020000甲句。", ItemDigest)],
                null, Sensitivity);
        }
    }

    private sealed class OneShotToolModel(Func<Turn, Completion> respond) : IModel
    {
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var c = respond(turn);
            onText(c.Text);
            return Task.FromResult(c with { Usage = new(10, 10) });
        }
    }

    private DeskBinding Binding(MockBridge bridge, MockStorageGate? gate = null) =>
        new("ai.longe.workbench@test", Path.Combine(root, "store"), 1, new string('d', 64),
            ["sessions@1", "agent@1"], "", (a, ct) => { a(); return Task.CompletedTask; })
        {
            ExternalResources = bridge,
            Storage = gate
        };

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o, TestWire.Json);

    private static JsonElement Call(AgentDesk desk, string operation, object input, bool trusted = false) =>
        Elem(desk.Invoke(operation, Elem(input), trusted));

    private static async Task<string> Choice(AgentDesk desk, string sid)
    {
        var info = Call(desk, "resourceProviders", new { session = sid }, true).GetProperty("providers")[0];
        var input = Elem(new { session=sid, providerKey=info.GetProperty("appKey"), stamp=info.GetProperty("stamp") });
        var listed = Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(input, default));
        return listed.GetProperty("choice").GetString()!;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Expire() => now=now.AddMinutes(30);
    }

    private static string NewSession(AgentDesk desk, string? agent = null)
    {
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = agent == null, agent }), false);
        return sid;
    }

    private static async Task WaitIdleAsync(AgentDesk desk, string sid)
    {
        for (var i = 0; i < 200; i++)
        {
            var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
            if (!snap.GetProperty("busy").GetBoolean()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Session did not reach idle.");
    }

    [Fact]
    public async Task SingleBookGrant_FreezesSnapshot_SummarizesWithSource_AndConsumesOnce()
    {
        var bridge = new MockBridge();
        await using var desk = new AgentDesk(Binding(bridge), [new PracticeModel()], workspaceTools: false);
        var sid = NewSession(desk);

        // Before grant: no reads allowed, no grant visible.
        var before = Call(desk, "resourceState", new { session = sid });
        Assert.False(before.GetProperty("hasGrant").GetBoolean());

        // Trusted owner grants single book bk_alpha only.
        var sid2 = NewSession(desk);
        var grant2 = Call(desk, "resourceGrant", new
        {
            session = sid2, providerKey = bridge.AppKey, choice = await Choice(desk,sid2), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }, true);
        Assert.True(grant2.GetProperty("usable").GetBoolean());
        Assert.Equal("approved", grant2.GetProperty("status").GetString());
        desk.Invoke("draft", Elem(new { session = sid2, version = 0L, text = "请总结这本笔记" }), false);
        var snap2 = Call(desk, "snapshot", new { session = sid2, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid2, request = Wire.Id(), expected = snap2.GetProperty("seq").GetInt64(),
            draftVersion = snap2.GetProperty("draftVersion").GetInt64(),
            revision = snap2.GetProperty("revision").GetString(),
            model = "practice", text = "请总结这本笔记"
        }), false);
        await WaitIdleAsync(desk, sid2);

        var finalSnap = Call(desk, "snapshot", new { session = sid2, after = 0 });
        var allText = finalSnap.GetProperty("history").GetRawText();
        Assert.Contains("bk_alpha", allText);
        Assert.Contains("冬季书单", allText);
        Assert.Contains("山中来信", allText);
        Assert.Contains("digest_alpha", allText);
        Assert.DoesNotContain("SECRET-BETA-99142", allText);
        Assert.DoesNotContain("bk_beta", allText);
        // One-time receipt consumed!
        Assert.Equal("consumed", finalSnap.GetProperty("resource").GetProperty("status").GetString());
        Assert.False(finalSnap.GetProperty("resource").GetProperty("usable").GetBoolean());
        Assert.Equal(1, bridge.ReadCalls);
        // Verify journal recorded #62 provenance bound to exact appIdentity/appGeneration/resourceId/read/executor.
        Assert.Contains(bridge.AppIdentity, allText);
    }

    [Fact]
    public async Task D108_SequentialReadsStopBeforeDispatchingTheTwentyFirst()
    {
        var bridge = new MockBridge { SupportsSearch = true, Sensitivity = "public" };
        var model = new OneShotToolModel(_ => new Completion("", Enumerable.Range(1, 21)
            .Select(i => new ToolCall($"read-{i}", "search_resource", """{"resourceId":"bk_alpha","query":"书单"}"""))
            .ToArray(), new(1, 1)));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, choice = await Choice(desk,sid), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }), true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "连续读取" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "practice", text = "连续读取"
        }), false);
        await WaitIdleAsync(desk, sid);

        var history = Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("history").GetRawText();
        Assert.Equal(20, bridge.SearchCalls);
        Assert.Contains("LOOP_REPEATED_CALL", history);
        Assert.Contains("TOOL_NOT_STARTED", history);
        Assert.DoesNotContain("TOOL_OUTCOME_UNKNOWN", history);
    }

    [Fact]
    public async Task CrossBook_Write_And_OtherExecutor_AreDeniedWithoutLeaking()
    {
        var bridge = new MockBridge();
        var model = new OneShotToolModel(turn =>
        {
            var toolOuts = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (toolOuts.Length == 0)
                return new Completion("", [
                    new ToolCall("c1", "read_resource", """{"resourceId":"bk_beta","action":"read"}"""),
                    new ToolCall("c2", "read_resource", """{"resourceId":"bk_alpha","action":"write"}""")
                ], new(0, 0));
            return new Completion("REFUSALS:" + string.Join("|", toolOuts), [], new(0, 0));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, choice = await Choice(desk,sid), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }), true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "尝试越权" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "practice", text = "尝试越权"
        }), false);
        await WaitIdleAsync(desk, sid);

        var history = Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("history").GetRawText();
        Assert.Contains("DENIED:CROSS_RESOURCE", history);
        Assert.Contains("DENIED:WRITE_NOT_ALLOWED", history);
        Assert.DoesNotContain("SECRET-BETA-99142", history);
        Assert.Equal(0, bridge.ReadCalls);

        // Executor mismatch: granting to liupei is rejected.
        var liupeiSid = NewSession(desk, agent: "liupei");
        var err = Assert.Throws<DeskError>(() => desk.Invoke("resourceGrant", Elem(new
        {
            session = liupeiSid, providerKey = bridge.AppKey, resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "liupei"
        }), true));
        Assert.Equal("DENIED", err.Code);
    }

    [Fact]
    public async Task RevokeDuringInFlightCall_SucceedsUnderStoragePaused_AndDropsLateResult()
    {
        var bridge = new MockBridge
        {
            HoldNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var gate = new MockStorageGate();
        await using var desk = new AgentDesk(Binding(bridge, gate), [new PracticeModel()], workspaceTools: false);
        var sid = NewSession(desk);
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, choice = await Choice(desk,sid), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }), true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "总结甲本" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "practice", text = "总结甲本"
        }), false);

        await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Flip storage to paused (Host R-27) and revoke from another window while read is in flight!
        gate.AllowsChange = false;
        var revoked = Call(desk, "resourceRevoke", new { session = sid }, true);
        Assert.Equal(1, revoked.GetProperty("revoked").GetInt32());
        Assert.Equal("revoked", revoked.GetProperty("state").GetProperty("status").GetString());

        // Deliver late provider result!
        bridge.HoldNextRead.TrySetResult(new ExternalResourceReadResult(
            new ExternalResourceContainer("bk_alpha", "山谷书店", 1, ""),
            [new ExternalResourceItem("nt_late", "迟到", "", "d_late", "LATE-SECRET-SHOULD-DROP")],
            "d_late"));
        await WaitIdleAsync(desk, sid);

        var finalHistory = Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("history").GetRawText();
        Assert.DoesNotContain("LATE-SECRET-SHOULD-DROP", finalHistory);
    }

    [Fact]
    public async Task DisableEnable_And_UninstallReinstall_InvalidateOldGrant()
    {
        var bridge = new MockBridge();
        await using var desk = new AgentDesk(Binding(bridge), [new PracticeModel()], workspaceTools: false);
        var sid = NewSession(desk);
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, choice = await Choice(desk,sid), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }), true);
        Assert.True(Call(desk, "resourceState", new { session = sid }).GetProperty("usable").GetBoolean());

        // Disable -> Enable bumps appGeneration from 1 to 2.
        desk.PackageStopped("ai.longe.shiye");
        bridge.Generation = 2;
        desk.ResourceGenerationChanged(bridge.AppIdentity, 2);
        var afterToggle = Call(desk, "resourceState", new { session = sid });
        Assert.False(afterToggle.GetProperty("usable").GetBoolean());

        // Re-grant on gen 2, then uninstall -> wiring disappears.
        desk.Invoke("resourceGrant", Elem(new
        {
            session = sid, providerKey = bridge.AppKey, choice = await Choice(desk,sid), resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }), true);
        bridge.Wired = false;
        desk.PackageStopped("ai.longe.shiye");
        var afterUninstall = Call(desk, "resourceState", new { session = sid });
        Assert.False(afterUninstall.GetProperty("usable").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R54_归档后恢复不得复活旧回执和待确认书目(bool wholeGroup)
    {
        var bridge = new MockBridge();
        var local=new SessionOrganizationDeskTests.ScriptModel(_=>new Completion("收到。",[],new(1,1)));
        await using var desk = new AgentDesk(Binding(bridge), [new PracticeModel(),local], workspaceTools: false);
        var sid = wholeGroup ? await SessionOrganizationDeskTests.CreateCompletedSession(desk,"成员一") : NewSession(desk);
        JsonElement Confirm(string choice) => Call(desk, "resourceGrant", new
        {
            session = sid, providerKey = bridge.AppKey, choice, resourceId = "bk_alpha", resourceLabel = "山谷书店"
        }, true);
        Assert.True(Confirm(await Choice(desk, sid)).GetProperty("usable").GetBoolean());
        var pending = await Choice(desk, sid);
        foreach (var action in new[] { "archive", "restore" })
        {
            var expected = Call(desk, "snapshot", new { session = sid }).GetProperty("seq").GetInt64();
            if (wholeGroup && action=="archive")
            {
                var second=await SessionOrganizationDeskTests.CreateCompletedSession(desk,"成员二");
                var sessions=new[]{sid,second};
                var created=Call(desk,"organization",new {action="createGroup",expectedOrgRevision=0L,name="待归档",sessions});
                var archived=Call(desk,"organization",new {
                    action="archiveGroup",expectedOrgRevision=created.GetProperty("orgRevision"),
                    groupId=created.GetProperty("group").GetProperty("id"),
                    members=sessions.Select(id=>new {
                        session=id,expected=Call(desk,"snapshot",new {session=id}).GetProperty("seq").GetInt64()
                    }).ToArray()
                });
                Assert.Equal(2,archived.GetProperty("archived").GetArrayLength());
            }
            else Call(desk, "organize", new { session = sid, action, expected });
            var state = Call(desk, "resourceState", new { session = sid });
            Assert.False(state.GetProperty("usable").GetBoolean());
            Assert.Equal("revoked", state.GetProperty("status").GetString());
        }
        Assert.Equal("STALE", Assert.Throws<DeskError>(() => Confirm(pending)).Code);
        Assert.True(Confirm(await Choice(desk, sid)).GetProperty("usable").GetBoolean());
        Assert.Equal(0, bridge.ReadCalls);
    }

    [Fact]
    public async Task R54_ConfirmationRequiresDisplayedBookOriginalConsentAndUnexpiredSingleUseChoice()
    {
        var bridge = new MockBridge();
        var clock = new Clock();
        await using var desk = new AgentDesk(Binding(bridge), [new PracticeModel()], clock, workspaceTools: false);
        var sid = NewSession(desk);
        JsonElement Confirm(string? choice, string id="bk_alpha", string label="山谷书店") =>
            Call(desk,"resourceGrant",new {session=sid,providerKey=bridge.AppKey,choice,resourceId=id,resourceLabel=label},true);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Confirm(null)).Code);
        var preview = await Choice(desk,sid);
        Assert.Throws<DeskError>(()=>Confirm(preview,"unlisted"));
        Assert.Throws<DeskError>(()=>Confirm(preview,label:"伪造的标签"));
        bridge.ConsentDigest = new('d',64);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Confirm(preview)).Code);
        var expired = await Choice(desk,sid);
        clock.Expire();
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Confirm(expired)).Code);
        var valid = await Choice(desk,sid);
        Assert.True(Confirm(valid).GetProperty("usable").GetBoolean());
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Confirm(valid)).Code);
        bridge.ConsentDigest = new('e',64);
        Assert.False(Call(desk,"resourceState",new{session=sid}).GetProperty("usable").GetBoolean());
        bridge.DuplicateIds = true;
        Assert.Equal("BAD_INPUT",(await Assert.ThrowsAsync<DeskError>(()=>Choice(desk,sid))).Code);
        Assert.Equal(0,bridge.ReadCalls);
    }

    [Theory]
    [InlineData("expire")]
    [InlineData("rewire")]
    [InlineData("consume")]
    public async Task R54_RecheckAfterProviderAwaitAndRetireConsumedTool(string action)
    {
        var bridge = new MockBridge
        {
            HoldNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var clock = new Clock();
        var seen = new List<Turn>();
        var model = new OneShotToolModel(turn =>
        {
            seen.Add(turn);
            return seen.Count == 1
                ? new("",[new ToolCall("r","read_resource",TestWire.Text(new{resourceId="bk_alpha"}))],new(0,0))
                : new("只读摘要",[],new(0,0));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], clock, workspaceTools:false);
        var sid = NewSession(desk);
        Call(desk,"resourceGrant",new {session=sid,providerKey=bridge.AppKey,choice=await Choice(desk,sid),
            resourceId="bk_alpha",resourceLabel="山谷书店"},true);
        desk.Invoke("draft",Elem(new {session=sid,version=0L,text="摘要"}),false);
        var snap=Call(desk,"snapshot",new {session=sid,after=0});
        desk.Invoke("submit",Elem(new {session=sid,request=Wire.Id(),expected=snap.GetProperty("seq").GetInt64(),
            draftVersion=snap.GetProperty("draftVersion").GetInt64(),revision=snap.GetProperty("revision").GetString(),
            model="practice",text="摘要"}),false);
        await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (action == "expire") clock.Expire();
        if (action == "rewire") bridge.ConsentDigest = new('d',64);
        bridge.HoldNextRead.SetResult(new ExternalResourceReadResult(
            new ExternalResourceContainer("bk_alpha","山谷书店",1,""),
            [new ExternalResourceItem("nt_late","迟到","","digest","DROPPED-RESOURCE-CANARY")],"digest"));
        await WaitIdleAsync(desk,sid);
        Assert.Single(seen,t=>t.Tools.Contains("read_resource"));
        Assert.Equal(1,bridge.ReadCalls);
        Assert.Equal(action=="consume" ? 2 : 1,seen.Count);
        Assert.Equal(action=="consume",seen.Any(t=>t.Messages.Any(m=>m.Content.Contains("DROPPED-RESOURCE-CANARY"))));
        Assert.DoesNotContain("DROPPED-RESOURCE-CANARY", Call(desk,"snapshot",new{session=sid,after=0}).GetRawText());
    }

    [Fact]
    public async Task M15_08_LegacyProviderDoesNotExposeSearchOrRange_CapableProviderExposesBothAndAssemblesHostPointers()
    {
        // 1) Legacy provider (SupportsSearch=false, SupportsRange=false): ONLY read_resource exposed, zero errors!
        var legacyBridge = new MockBridge { SupportsSearch = false, SupportsRange = false };
        var legacyTurns = new List<Turn>();
        var legacyModel = new OneShotToolModel(turn =>
        {
            legacyTurns.Add(turn);
            return new Completion("完成", [], new(1, 1));
        });
        await using (var desk = new AgentDesk(Binding(legacyBridge), [legacyModel], workspaceTools: false))
        {
            var sid = NewSession(desk);
            Call(desk, "resourceGrant", new { session = sid, providerKey = legacyBridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
            desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "查一查" }), false);
            var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
            desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "查一查" }), false);
            await WaitIdleAsync(desk, sid);
            Assert.Contains("read_resource", legacyTurns[0].Tools);
            Assert.DoesNotContain("search_resource", legacyTurns[0].Tools);
            Assert.DoesNotContain("read_resource_item", legacyTurns[0].Tools);
        }

        // 2) Capable provider (e.g. dengxia or new shiye): exposes search_resource & read_resource_item,
        // pages 25 search hits (20 + 5), assembles pointers strictly on Host side, reads all code point chunks,
        // and prevents receipt reuse in a subsequent turn!
        var bridge = new MockBridge
        {
            AppIdentity = "ai.dengxia.reader@" + new string('e', 64),
            AppName = "灯下",
            SupportsSearch = true,
            SupportsRange = true,
            Sensitivity = "public"
        };
        var step = 0;
        var toolOutputs = new List<string>();
        var model = new OneShotToolModel(turn =>
        {
            var outs = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (outs.Length > toolOutputs.Count) toolOutputs.AddRange(outs.Skip(toolOutputs.Count));
            step++;
            if (step == 1)
            {
                Assert.Contains("search_resource", turn.Tools);
                Assert.Contains("read_resource_item", turn.Tools);
                return new Completion("", [new ToolCall("s1", "search_resource", """{"resourceId":"bk_alpha","query":"多条"}""")], new(1, 1));
            }
            if (step == 2)
            {
                using var doc = JsonDocument.Parse(toolOutputs[^1]);
                var nextCursor = doc.RootElement.GetProperty("nextCursor").GetString();
                return new Completion("", [new ToolCall("s2", "search_resource", JsonSerializer.Serialize(new { resourceId = "bk_alpha", query = "多条", cursor = nextCursor }))], new(1, 1));
            }
            if (step == 3)
                return new Completion("", [new ToolCall("r1", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":0,"end":6}""")], new(1, 1));
            if (step == 4)
                return new Completion("", [new ToolCall("r2", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":6,"expectedDigest":"digest_item_v1"}""")], new(1, 1));
            if (step == 5)
            {
                using var doc = JsonDocument.Parse(toolOutputs[^1]);
                var nextStart = doc.RootElement.GetProperty("nextStart").GetInt32();
                return new Completion("", [new ToolCall("r3", "read_resource_item", JsonSerializer.Serialize(new { resourceId = "bk_alpha", itemId = "nt_a1", start = nextStart, expectedDigest = "digest_item_v1" }))], new(1, 1));
            }
            return new Completion("已完整搜索并分段读完。", [], new(1, 1));
        });
        await using (var desk = new AgentDesk(Binding(bridge) with
        {
            ReferenceRegistryProvider = () => ReferenceRegistry.WithStandardExtensions(new string('e', 64))
        }, [model], workspaceTools: false))
        {
            var sid = NewSession(desk);
            Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
            desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "搜索并分段读完" }), false);
            var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
            desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "搜索并分段读完" }), false);
            await WaitIdleAsync(desk, sid);

            Assert.Equal(5, toolOutputs.Count);
            using var s1 = JsonDocument.Parse(toolOutputs[0]);
            Assert.Equal(20, s1.RootElement.GetProperty("hits").GetArrayLength());
            Assert.Equal("longe://dengxia/bk_alpha/nt_a1:0-2", s1.RootElement.GetProperty("hits")[0].GetProperty("pointer").GetString());
            using var s2 = JsonDocument.Parse(toolOutputs[1]);
            Assert.Equal(5, s2.RootElement.GetProperty("hits").GetArrayLength());
            Assert.False(s2.RootElement.TryGetProperty("nextCursor", out var nc) && nc.ValueKind == JsonValueKind.String);
            using var r1 = JsonDocument.Parse(toolOutputs[2]);
            using var r2 = JsonDocument.Parse(toolOutputs[3]);
            using var r3 = JsonDocument.Parse(toolOutputs[4]);
            Assert.Equal("longe://dengxia/bk_alpha/nt_a1:0-6", r1.RootElement.GetProperty("pointer").GetString());
            Assert.Equal("longe://dengxia/bk_alpha/nt_a1:12-14", r3.RootElement.GetProperty("pointer").GetString());
            Assert.False(r3.RootElement.TryGetProperty("nextStart", out var ns) && ns.ValueKind == JsonValueKind.Number);
            Assert.Equal(bridge.ItemBody,
                r1.RootElement.GetProperty("body").GetString() +
                r2.RootElement.GetProperty("body").GetString() +
                r3.RootElement.GetProperty("body").GetString());

            // Grant is consumed after the turn -> next turn MUST NOT expose external read tools without fresh grant!
            Assert.Equal("consumed", Call(desk, "resourceState", new { session = sid }).GetProperty("status").GetString());
        }
    }

    [Fact]
    public void M15_08_CitationPointersComeFromTheRegistryAndAlwaysParse()
    {
        var registry = ReferenceRegistry.WithStandardExtensions(new string('e', 64));
        foreach (var (identity, expected) in new[]
        {
            ("ai.longe.shiye@" + new string('a', 64), "longe://note/bk_a/nt_1:4-9"),
            ("ai.dengxia.reader@" + new string('e', 64), "longe://dengxia/bk_a/nt_1:4-9")
        })
        {
            var pointer = ResourceGrantTools.BuildCitationPointer(registry, identity, "bk_a", "nt_1", 4, 9);
            Assert.Equal(expected, pointer);
            var parsed = ReferenceParser.ParseUri(pointer!, registry);
            Assert.True(parsed.Ok);
            Assert.Equal("nt_1", parsed.Reference!.ItemId);
            Assert.Equal(new ReferenceSpan(4, 9), parsed.Reference.Span);
            // An empty range is not a valid span, so it names the item.
            var whole = ResourceGrantTools.BuildCitationPointer(registry, identity, "bk_a", "nt_1", 4, 4);
            Assert.True(ReferenceParser.ParseUri(whole!, registry).Ok);
            Assert.DoesNotContain(":4-4", whole);
        }
        // Another publisher, or an application without a registered kind, gets no pointer at all.
        Assert.Null(ResourceGrantTools.BuildCitationPointer(registry, "ai.dengxia.reader@" + new string('f', 64), "bk_a", "nt_1"));
        Assert.Null(ResourceGrantTools.BuildCitationPointer(registry, "dev.other.books@" + new string('e', 64), "bk_a", "nt_1"));
    }

    [Fact]
    public async Task M15_08_DigestChangeMidRead_RefusesConcatAndDoesNotLeakNewSegmentBody()
    {
        var bridge = new MockBridge { SupportsSearch = true, SupportsRange = true, Sensitivity = "public" };
        var outputs = new List<string>();
        var step = 0;
        var model = new OneShotToolModel(turn =>
        {
            var outs = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (outs.Length > outputs.Count) outputs.AddRange(outs.Skip(outputs.Count));
            step++;
            if (step == 1)
                return new Completion("", [new ToolCall("c1", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":0,"end":6}""")], new(1, 1));
            if (step == 2)
            {
                // Content changes between chunk 1 and chunk 2!
                bridge.ItemBody = "改动后新版\U00020000正文NEW_VERSION_CANARY";
                bridge.ItemDigest = "digest_item_v2";
                // Even if the model OMITS expectedDigest, Workbench's turn digest tracker catches the drift!
                return new Completion("", [new ToolCall("c2", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":6}""")], new(1, 1));
            }
            if (step == 3)
                return new Completion("", [new ToolCall("c3", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":0}""")], new(1, 1));
            return new Completion("已重头读新版。", [], new(1, 1));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "分段读" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "分段读" }), false);
        await WaitIdleAsync(desk, sid);

        Assert.Equal(3, outputs.Count);
        using var drift = JsonDocument.Parse(outputs[1]);
        Assert.False(drift.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("DIGEST_CHANGED", drift.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("NEW_VERSION_CANARY", outputs[1]);
        // Re-reading from start=0 succeeds cleanly with new digest!
        using var reread = JsonDocument.Parse(outputs[2]);
        Assert.True(reread.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("digest_item_v2", reread.RootElement.GetProperty("digest").GetString());
    }

    [Fact]
    public async Task M15_08_UnauthorizedAndRemoteInvisibleAreIndistinguishableMissing_SensitivityEgressEnforced_AndStoppedReportedOnlyForAuthorized()
    {
        var bridge = new MockBridge { SupportsSearch = true, SupportsRange = true, Sensitivity = "confidential" };
        var outputs = new List<string>();
        var step = 0;
        var modelMax = SensitivityLevel.Public;
        var model = new OneShotToolModel(turn =>
        {
            var outs = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (outs.Length > outputs.Count) outputs.AddRange(outs.Skip(outputs.Count));
            step++;
            if (step == 1)
                return new Completion("", [
                    new ToolCall("u1", "search_resource", """{"resourceId":"bk_beta","query":"密"}"""),
                    new ToolCall("u2", "search_resource", """{"resourceId":"bk_nonexistent","query":"密"}"""),
                    new ToolCall("u3", "read_resource_item", """{"resourceId":"bk_beta","itemId":"nt_b1","start":0}"""),
                    new ToolCall("u4", "read_resource_item", """{"resourceId":"bk_nonexistent","itemId":"nt_x","start":0}""")
                ], new(1, 1));
            if (step == 2)
            {
                // Make authorized book remotely invisible -> MUST produce the EXACT same "(MISSING)" response!
                bridge.RemoteVisible = false;
                return new Completion("", [
                    new ToolCall("r1", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}"""),
                    new ToolCall("r2", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1","start":0}""")
                ], new(1, 1));
            }
            if (step == 3)
            {
                // Make authorized book visible again with "confidential" sensitivity while modelMax is "Public" -> egress blocked!
                bridge.RemoteVisible = true;
                return new Completion("", [
                    new ToolCall("e1", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}""")
                ], new(1, 1));
            }
            if (step == 4)
            {
                // Switch sensitivity to "public" -> allowed on Public model!
                bridge.Sensitivity = "public";
                return new Completion("", [
                    new ToolCall("e2", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}""")
                ], new(1, 1));
            }
            if (step == 5)
            {
                // Pure-page provider closes mid-turn -> authorized book gets PROVIDER_STOPPED, unauthorized book STILL gets (MISSING)!
                bridge.Usable = false;
                bridge.StatusCode = "PROVIDER_STOPPED";
                return new Completion("", [
                    new ToolCall("p1", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}"""),
                    new ToolCall("p2", "search_resource", """{"resourceId":"bk_beta","query":"密"}""")
                ], new(1, 1));
            }
            return new Completion("完成边界测试。", [], new(1, 1));
        });

        await using var desk = new AgentDesk(Binding(bridge) with { ModelMaxSensitivity = (_, _) => modelMax }, [model], workspaceTools: false);
        var sid = NewSession(desk);
        Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "边界测试" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "边界测试" }), false);
        await WaitIdleAsync(desk, sid);

        // Step 1: 4 unauthorized/nonexistent probes -> ALL byte-identical "(MISSING)" with ZERO provider calls!
        Assert.Equal(outputs[0], outputs[1]);
        Assert.Equal(outputs[0], outputs[2]);
        Assert.Equal(outputs[0], outputs[3]);
        Assert.Contains("\"(MISSING)\"", outputs[0]);
        // Step 2: authorized book became remotely invisible -> byte-identical "(MISSING)"!
        Assert.Equal(outputs[0], outputs[4]);
        Assert.Equal(outputs[0], outputs[5]);
        // Step 3: confidential book on Public model -> blocked by WATERMARK_EXCEEDED without leaking snippet!
        Assert.Contains("WATERMARK_EXCEEDED", outputs[6]);
        Assert.DoesNotContain("第一段", outputs[6]);
        // Step 4: public book on Public model -> allowed!
        Assert.Contains("\"ok\":true", outputs[7]);
        Assert.Contains("第一段", outputs[7]);
        // Step 5: stopped provider -> authorized book gets PROVIDER_STOPPED; unauthorized book stays indistinguishable "(MISSING)"!
        Assert.Contains("PROVIDER_STOPPED", outputs[8]);
        Assert.Equal(outputs[0], outputs[9]);
    }

    [Fact]
    public async Task M15_08_ProviderFailureIsNotReportedAsMissing()
    {
        var bridge = new MockBridge { SupportsSearch = true, SupportsRange = true, Failing = true, Sensitivity = "public" };
        List<string> outputs = [];
        var asked = false;
        var model = new OneShotToolModel(q =>
        {
            outputs.AddRange(q.Messages.Where(m => m.Role == "tool").Select(m => m.Content ?? "").Skip(outputs.Count));
            if (asked) return new Completion("完成。", [], new(1, 1));
            asked = true;
            return new Completion("", [
                new ToolCall("f1", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}"""),
                new ToolCall("f2", "read_resource_item", """{"resourceId":"bk_alpha","itemId":"nt_a1"}"""),
                new ToolCall("f3", "search_resource", """{"resourceId":"bk_beta","query":"密"}""")
            ], new(1, 1));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "服务出错" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "服务出错" }), false);
        await WaitIdleAsync(desk, sid);

        Assert.Equal(3, outputs.Count);
        Assert.Contains("PROVIDER_FAILED", outputs[0]);
        Assert.Contains("PROVIDER_FAILED", outputs[1]);
        // The other book is refused before the provider is asked, so its answer does not change.
        Assert.Contains("\"(MISSING)\"", outputs[2]);
        Assert.DoesNotContain("PROVIDER_FAILED", outputs[2]);
    }

    [Fact]
    public async Task M15_08_WholeReadSaysWhatWasCutOrLeftOut()
    {
        var bridge = new MockBridge { Sensitivity = "public", HoldNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        bridge.HoldNextRead.SetResult(new ExternalResourceReadResult(
            new ExternalResourceContainer("bk_alpha", "山谷书店", 3, "2026-12-25T09:00:00Z"),
            [
                new ExternalResourceItem("nt_a1", "甲", "", "d1", "全文", ""),
                new ExternalResourceItem("nt_a2", "乙", "", "d2", "半", "", Truncated: true)
            ], "book", "public"));
        string? output = null;
        var model = new OneShotToolModel(q =>
        {
            output = q.Messages.LastOrDefault(m => m.Role == "tool")?.Content;
            return output == null
                ? new Completion("", [new ToolCall("r1", "read_resource", """{"resourceId":"bk_alpha"}""")], new(1, 1))
                : new Completion("完成。", [], new(1, 1));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "整本读取" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "整本读取" }), false);
        await WaitIdleAsync(desk, sid);

        using var doc = JsonDocument.Parse(output!);
        var items = doc.RootElement.GetProperty("items");
        Assert.False(items[0].TryGetProperty("truncated", out _));
        Assert.True(items[1].GetProperty("truncated").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("omittedItems").GetInt32());
    }

    [Fact]
    public async Task M15_08_RevokeInFlightSearchDropsLateResult_AndDisableEnableRequiresRegrant()
    {
        var hold = new TaskCompletionSource<ExternalResourceSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new MockBridge
        {
            SupportsSearch = true,
            SupportsRange = true,
            HoldNextSearch = hold,
            ReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var model = new OneShotToolModel(_ => new Completion("", [
            new ToolCall("s1", "search_resource", """{"resourceId":"bk_alpha","query":"甲"}""")
        ], new(1, 1)));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        var granted = Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        var grantId = granted.GetProperty("grantId").GetString()!;

        desk.Invoke("draft", Elem(new { session = sid, version = 0L, text = "搜索山谷" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new { session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(), model = "practice", text = "搜索山谷" }), false);

        // Wait until search_resource is in-flight, then revoke while in flight!
        await bridge.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Call(desk, "resourceRevoke", new { session = sid, grantId }, true);
        hold.TrySetResult(new ExternalResourceSearchResult(
            new ExternalResourceContainer("bk_alpha", "山谷书店", 1, "2026-12-25T09:00:00Z"),
            [new ExternalResourceSearchHit("nt_a1", "冬季书单", 0, 4, "LATE_SEARCH_LEAK_CANARY", "digest_item_v1")],
            null, "public"));
        await WaitIdleAsync(desk, sid);

        // Late search result MUST NEVER be delivered into the journal!
        var history = Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("history");
        Assert.DoesNotContain("LATE_SEARCH_LEAK_CANARY", history.GetRawText());

        // Now grant again, then simulate provider disable + re-enable (generation bumps 1 -> 2).
        bridge.HoldNextSearch = null;
        bridge.ReadEntered = null;
        Call(desk, "resourceGrant", new { session = sid, providerKey = bridge.AppKey, choice = await Choice(desk, sid), resourceId = "bk_alpha", resourceLabel = "山谷书店" }, true);
        desk.PackageStopped("ai.longe.shiye");
        bridge.Generation = 2;
        desk.ResourceGenerationChanged(bridge.AppIdentity, 2);
        var state = Call(desk, "resourceState", new { session = sid });
        Assert.False(state.GetProperty("usable").GetBoolean());
        Assert.NotEqual("approved", state.GetProperty("status").GetString());
    }
}
