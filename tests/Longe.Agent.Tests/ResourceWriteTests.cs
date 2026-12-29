using System.Text;
using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

/// <summary>M15 #338, Shiye R-3 / R-14 / R-15, Workbench R-60.
/// Verifies write-side resource authorization, per-edit diff card staging, verbatim provider-fetched before-text,
/// reject leaves provider untouched, accept writes atomically with one-time receipt, digest drift voiding,
/// read-only isolation, all-4-access-mode confirmation, 64 KiB &amp; 10-card caps, revoke/generation invalidation,
/// unknown-outcome reconciliation without retry, and honest UI state against false model claims.</summary>
public sealed class ResourceWriteTests : IDisposable
{
    private readonly string root;

    public ResourceWriteTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-resource-write-" + Guid.NewGuid().ToString("N"));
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

    private sealed class MockNote
    {
        public required string Id { get; init; }
        public required string Title { get; set; }
        public required string Body { get; set; }
        public required string Digest { get; set; }
    }

    private sealed class MockWriteBridge : IExternalResourceBridge
    {
        public string AppKey { get; set; } = new('a', 64);
        public string AppIdentity { get; set; } = "ai.longe.shiye@" + new string('b', 64);
        public string AppName { get; set; } = "拾页笔记";
        public long Generation { get; set; } = 1;
        public string ConsentDigest { get; set; } = new('c', 64);
        public bool Usable { get; set; } = true;
        public bool ReadWired { get; set; } = true;
        public bool WriteWired { get; set; } = true;

        public Dictionary<string, Dictionary<string, MockNote>> Books { get; } = new(StringComparer.Ordinal)
        {
            ["bk_alpha"] = new(StringComparer.Ordinal)
            {
                ["nt_a1"] = new MockNote
                {
                    Id = "nt_a1",
                    Title = "冬季书单",
                    Body = "甲本记录：《山中来信》《纸上风物》《冬夜茶话》。本店周五晚举办读书会。",
                    Digest = "d_init_a1"
                }
            },
            ["bk_beta"] = new(StringComparer.Ordinal)
            {
                ["nt_b1"] = new MockNote
                {
                    Id = "nt_b1",
                    Title = "乙本密记",
                    Body = "乙本原文不应被修改。",
                    Digest = "d_init_b1"
                }
            }
        };

        public int ProposeCalls { get; set; }
        public int ApplyCalls { get; set; }
        public List<string> ReceivedApplyBodies { get; } = [];
        public HashSet<string> SpentReceipts { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource<ExternalResourceWriteProposeResult>? HoldNextPropose { get; set; }
        public TaskCompletionSource? ProposeEntered { get; set; }
        public Func<string, string, string, string, string, string, string, string, Task<ExternalResourceWriteApplyResult>>? CustomApply { get; set; }
        public bool FailReadProbe { get; set; }
        private int digestCounter;

        public string MutateOutside(string containerId, string itemId, string newTitle, string newBody)
        {
            var note = Books[containerId][itemId];
            note.Title = newTitle;
            note.Body = newBody;
            note.Digest = $"d_user_{++digestCounter}";
            return note.Digest;
        }

        public IReadOnlyList<ExternalResourceProvider> ListProviders() => ReadWired
            ? [new ExternalResourceProvider(AppKey, AppIdentity, AppName, "随附发布者", Generation,
                ConsentDigest, ResourceGrantPolicy.InterfaceId, Usable ? "OK" : "PROVIDER_STOPPED", Usable, Usable, true, true)]
            : [];

        public IReadOnlyList<ExternalResourceProvider> ListWriteProviders() => WriteWired
            ? [new ExternalResourceProvider(AppKey, AppIdentity, AppName, "随附发布者", Generation,
                ConsentDigest, ResourceWritePolicy.InterfaceId, Usable ? "OK" : "PROVIDER_STOPPED", Usable, Usable, true, true)]
            : [];

        public Task<ExternalResourceContainer[]> ListContainersAsync(string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token) =>
            Task.FromResult(new[]
            {
                new ExternalResourceContainer("bk_alpha", "山谷书店", Books["bk_alpha"].Count, "2026-12-27T09:00:00Z"),
                new ExternalResourceContainer("bk_beta", "山谷书店", Books["bk_beta"].Count, "2026-12-27T09:00:00Z")
            });

        public Task<ExternalResourceListResult> ListItemsAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (!Books.TryGetValue(containerId, out var book))
                return Task.FromResult(new ExternalResourceListResult(null, []));
            var items = book.Values.Select(n => new ExternalResourceItem(n.Id, n.Title, "2026-12-27T09:00:00Z", n.Digest)).ToArray();
            return Task.FromResult(new ExternalResourceListResult(new ExternalResourceContainer(containerId, "山谷书店", items.Length, "2026-12-27T09:00:00Z"), items));
        }

        public Task<ExternalResourceReadResult> ReadContainerAsync(string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (!Books.TryGetValue(containerId, out var book))
                return Task.FromResult(new ExternalResourceReadResult(null, [], ""));
            var items = book.Values.Select(n => new ExternalResourceItem(n.Id, n.Title, "2026-12-27T09:00:00Z", n.Digest, n.Body,
                ContentDigest: ResourceWriteTools.ContentDigest(n.Title, n.Body))).ToArray();
            return Task.FromResult(new ExternalResourceReadResult(new ExternalResourceContainer(containerId, "山谷书店", items.Length, "2026-12-27T09:00:00Z"), items, "book_digest"));
        }

        public Task<ExternalResourceItemResult> ReadItemAsync(string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token)
        {
            if (FailReadProbe) throw new DeskError("PROVIDER_FAILED");
            if (!Books.TryGetValue(containerId, out var book) || !book.TryGetValue(itemId, out var note))
                return Task.FromResult(new ExternalResourceItemResult(new ExternalResourceContainer(containerId, "山谷书店", 0, ""), null, ""));
            return Task.FromResult(new ExternalResourceItemResult(
                new ExternalResourceContainer(containerId, "山谷书店", book.Count, "2026-12-27T09:00:00Z"),
                new ExternalResourceItem(note.Id, note.Title, "2026-12-27T09:00:00Z", note.Digest, note.Body,
                    ContentDigest: ResourceWriteTools.ContentDigest(note.Title, note.Body)),
                note.Digest));
        }

        public async Task<ExternalResourceWriteProposeResult> ProposeWriteAsync(
            string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
            string expectedDigest, string proposedTitle, string proposedDigest,
            int proposedBytes, Func<bool>? stillAllowed, CancellationToken token)
        {
            ProposeCalls++;
            ProposeEntered?.TrySetResult();
            if (HoldNextPropose is { } hold)
            {
                var held = await hold.Task.ConfigureAwait(false);
                if (stillAllowed?.Invoke() == false || token.IsCancellationRequested) throw new DeskError("REVOKED");
                return held;
            }
            if (mode == "delete")
                return new ExternalResourceWriteProposeResult(false, "DELETE_FORBIDDEN", null, null, "", "禁止删除。");
            if (proposedBytes > ResourceWritePolicy.MaxWriteBytes)
                return new ExternalResourceWriteProposeResult(false, "PAYLOAD_TOO_LARGE", null, null, "", "超过 64 KiB。");
            if (!Books.TryGetValue(containerId, out var book))
                return new ExternalResourceWriteProposeResult(false, "NOT_FOUND", null, null, "", "容器不存在。");
            var container = new ExternalResourceContainer(containerId, "山谷书店", book.Count, "2026-12-27T09:00:00Z");
            if (mode == "create")
            {
                var id = string.IsNullOrWhiteSpace(itemId) ? "nt_new_" + (++digestCounter) : itemId;
                return new ExternalResourceWriteProposeResult(true, "OK", container,
                    new ExternalResourceItem(id, proposedTitle, "", ""), "");
            }
            if (string.IsNullOrWhiteSpace(itemId) || !book.TryGetValue(itemId, out var existing))
                return new ExternalResourceWriteProposeResult(false, "NOT_FOUND", container, null, "", "条目不存在。");
            if (existing.Digest != expectedDigest)
                return new ExternalResourceWriteProposeResult(false, "DIGEST_MISMATCH", container,
                    new ExternalResourceItem(existing.Id, existing.Title, "2026-12-27T09:00:00Z", existing.Digest), existing.Digest, "摘要已变化。");
            return new ExternalResourceWriteProposeResult(true, "OK", container,
                new ExternalResourceItem(existing.Id, existing.Title, "2026-12-27T09:00:00Z", existing.Digest), existing.Digest);
        }

        public async Task<ExternalResourceWriteApplyResult> ApplyWriteAsync(
            string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
            string expectedDigest, string proposedDigest, string receiptId, string title, string body,
            Func<bool>? stillAllowed, CancellationToken token)
        {
            ApplyCalls++;
            ReceivedApplyBodies.Add(body);
            if (CustomApply != null)
                return await CustomApply(containerId, mode, itemId, expectedDigest, receiptId, title, body, proposedDigest).ConfigureAwait(false);
            if (!SpentReceipts.Add(receiptId))
                return new ExternalResourceWriteApplyResult(false, "RECEIPT_SPENT", null, null, "", "", "", "回执已使用。");
            if (mode == "delete")
                return new ExternalResourceWriteApplyResult(false, "DELETE_FORBIDDEN", null, null, "", "", "", "禁止删除。");
            var book = Books[containerId];
            var container = new ExternalResourceContainer(containerId, "山谷书店", book.Count, "2026-12-27T09:00:00Z");
            if (mode == "create")
            {
                var digest = $"d_applied_{++digestCounter}";
                var created = new MockNote { Id = itemId, Title = title, Body = body, Digest = digest };
                book[itemId] = created;
                var cDigest = ResourceWriteTools.ContentDigest(title, body);
                return new ExternalResourceWriteApplyResult(true, "OK", container with { ItemCount = book.Count },
                    new ExternalResourceItem(itemId, title, "2026-12-27T09:05:00Z", digest, ContentDigest: cDigest), "", digest, cDigest);
            }
            var note = book[itemId];
            if (note.Digest != expectedDigest)
                return new ExternalResourceWriteApplyResult(false, "DIGEST_MISMATCH", container,
                    new ExternalResourceItem(note.Id, note.Title, "2026-12-27T09:00:00Z", note.Digest), note.Digest, note.Digest,
                    ResourceWriteTools.ContentDigest(note.Title, note.Body), "旧摘要不匹配。");
            var prev = note.Digest;
            note.Title = title;
            note.Body = body;
            note.Digest = $"d_applied_{++digestCounter}";
            var contentDigest = ResourceWriteTools.ContentDigest(title, body);
            return new ExternalResourceWriteApplyResult(true, "OK", container,
                new ExternalResourceItem(note.Id, note.Title, "2026-12-27T09:05:00Z", note.Digest, ContentDigest: contentDigest),
                prev, note.Digest, contentDigest);
        }
    }

    private static Completion Comp(string text, params ToolCall[] calls) => new(text, calls, new(12, 8));

    private sealed class ScriptedModel(Func<Turn, Completion> respond) : IModel
    {
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var c = respond(turn);
            if (!string.IsNullOrEmpty(c.Text)) onText(c.Text);
            return Task.FromResult(c);
        }
    }

    private DeskBinding Binding(MockWriteBridge bridge, MockStorageGate? gate = null, string? sub = null) =>
        new("ai.longe.workbench@test", Path.Combine(root, sub ?? ("store-" + Guid.NewGuid().ToString("N")[..8])), 1, new string('d', 64),
            ["sessions@1", "agent@1"], "", (a, ct) => { a(); return Task.CompletedTask; })
        {
            ExternalResources = bridge,
            Storage = gate
        };

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o, TestWire.Json);

    /// <summary>What the trusted dialog sends: the decision together with the digest of the text it is showing.</summary>
    private static JsonElement AcceptInput(AgentDesk desk, string session, string cardId)
    {
        var shown = Call(desk, "resourceWriteCard", new { session, cardId }, true);
        return Elem(new { session, cardId, accept = true, proposedDigest = shown.GetProperty("proposedDigest").GetString() });
    }

    private static JsonElement Call(AgentDesk desk, string operation, object input, bool trusted = false) =>
        Elem(desk.Invoke(operation, Elem(input), trusted));

    private static async Task<string> WriteChoiceAsync(AgentDesk desk, string sid)
    {
        var info = Call(desk, "resourceWriteProviders", new { session = sid }, true).GetProperty("providers")[0];
        var input = Elem(new { session = sid, providerKey = info.GetProperty("appKey"), stamp = info.GetProperty("stamp") });
        var listed = Assert.IsType<JsonElement>(await desk.ResourceWriteContainersHostAsync(input, default));
        return listed.GetProperty("choice").GetString()!;
    }

    private static async Task<string> ReadChoiceAsync(AgentDesk desk, string sid)
    {
        var info = Call(desk, "resourceProviders", new { session = sid }, true).GetProperty("providers")[0];
        var input = Elem(new { session = sid, providerKey = info.GetProperty("appKey"), stamp = info.GetProperty("stamp") });
        var listed = Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(input, default));
        return listed.GetProperty("choice").GetString()!;
    }

    private static async Task GrantWriteAsync(AgentDesk desk, MockWriteBridge bridge, string sid, string containerId = "bk_alpha")
    {
        var choice = await WriteChoiceAsync(desk, sid);
        var res = Call(desk, "resourceWriteGrant", new
        {
            session = sid,
            providerKey = bridge.AppKey,
            choice,
            resourceId = containerId,
            resourceLabel = "山谷书店",
            executor = "longe"
        }, true);
        Assert.True(res.GetProperty("usable").GetBoolean());
    }

    private static string NewSession(AgentDesk desk, string? agent = null)
    {
        var sid = Wire.Id();
        desk.Invoke("create", Elem(new { session = sid, tutorial = agent == null, agent }), false);
        return sid;
    }

    private static async Task SubmitAndWaitAsync(AgentDesk desk, string sid, string prompt)
    {
        var snap0 = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("draft", Elem(new { session = sid, version = snap0.GetProperty("draftVersion").GetInt64(), text = prompt }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid,
            request = Wire.Id(),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "practice",
            text = prompt
        }), false);
        for (var i = 0; i < 200; i++)
        {
            var cur = Call(desk, "snapshot", new { session = sid, after = 0 });
            if (!cur.GetProperty("busy").GetBoolean()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Session did not reach idle.");
    }

    [Fact]
    public async Task RejectLeavesProviderVerbatimUntouched_AcceptWritesAndUpdatesDigest_AndCreatesNewNote()
    {
        var bridge = new MockWriteBridge();
        var originalBody = bridge.Books["bk_alpha"]["nt_a1"].Body;
        var originalDigest = bridge.Books["bk_alpha"]["nt_a1"].Digest;
        var round = 0;
        var model = new ScriptedModel(turn =>
        {
            var tools = turn.Messages.Where(m => m.Role == "tool").ToArray();
            if (tools.Length > 0) return Comp("已提交差异卡供你确认。");
            round++;
            return round switch
            {
                1 => Comp("", new ToolCall("w1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = originalDigest,
                    title = "冬季书单", body = "被拒绝的草稿内容，绝不应传给提供方。"
                }))),
                2 => Comp("", new ToolCall("w2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = originalDigest,
                    title = "冬季书单（修订）", body = "甲本记录：《山中来信》《纸上风物》《冬夜茶话》。本店周六晚举办读书会。"
                }))),
                _ => Comp("", new ToolCall("w3", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "create",
                    title = "春日新书单", body = "新增笔记内容：《青苔集》《野草笔记》。"
                })))
            };
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);

        // 1. Propose + Reject: provider NEVER receives rejected text, note stays verbatim unchanged.
        await SubmitAndWaitAsync(desk, sid, "改一下冬季书单");
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Equal(originalBody, bridge.Books["bk_alpha"]["nt_a1"].Body);
        var state1 = Call(desk, "resourceWriteState", new { session = sid });
        var card1 = state1.GetProperty("cards")[0];
        var card1Id = card1.GetProperty("cardId").GetString()!;
        Assert.Equal("pending", card1.GetProperty("status").GetString());
        Assert.False(card1.GetProperty("applied").GetBoolean());

        // Host card detail contains verbatim provider-fetched beforeBody and proposer/digests.
        var detail1 = Call(desk, "resourceWriteCard", new { session = sid, cardId = card1Id }, true);
        Assert.Equal(originalBody, detail1.GetProperty("beforeBody").GetString());
        Assert.Equal("被拒绝的草稿内容，绝不应传给提供方。", detail1.GetProperty("afterBody").GetString());
        Assert.True(detail1.GetProperty("majorChange").GetBoolean());

        var rejectRes = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            Elem(new { session = sid, cardId = card1Id, accept = false }), default));
        Assert.True(rejectRes.GetProperty("ok").GetBoolean());
        Assert.Equal("rejected", rejectRes.GetProperty("status").GetString());
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Empty(bridge.ReceivedApplyBodies);
        Assert.Equal(originalBody, bridge.Books["bk_alpha"]["nt_a1"].Body);
        Assert.Equal(originalDigest, bridge.Books["bk_alpha"]["nt_a1"].Digest);

        // 2. Propose small edit (<=50% changed) + Accept: writes atomically, updates digest, records receipt.
        await SubmitAndWaitAsync(desk, sid, "把周五改成周六");
        var state2 = Call(desk, "resourceWriteState", new { session = sid });
        var card2 = state2.GetProperty("cards")[1];
        var card2Id = card2.GetProperty("cardId").GetString()!;
        var detail2 = Call(desk, "resourceWriteCard", new { session = sid, cardId = card2Id }, true);
        Assert.False(detail2.GetProperty("majorChange").GetBoolean());

        var acceptRes = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            AcceptInput(desk, sid, card2Id), default));
        Assert.True(acceptRes.GetProperty("ok").GetBoolean());
        Assert.Equal("applied", acceptRes.GetProperty("status").GetString());
        Assert.Equal(1, bridge.ApplyCalls);
        Assert.Equal("冬季书单（修订）", bridge.Books["bk_alpha"]["nt_a1"].Title);
        Assert.Contains("周六晚", bridge.Books["bk_alpha"]["nt_a1"].Body);
        Assert.NotEqual(originalDigest, bridge.Books["bk_alpha"]["nt_a1"].Digest);
        var newDigest = acceptRes.GetProperty("card").GetProperty("newDigest").GetString();
        Assert.Equal(bridge.Books["bk_alpha"]["nt_a1"].Digest, newDigest);
        Assert.False(string.IsNullOrWhiteSpace(acceptRes.GetProperty("card").GetProperty("receiptId").GetString()));

        // Re-deciding an already applied card must fail (one-time receipt cannot be reused).
        var replayEx = await Assert.ThrowsAsync<DeskError>(() =>
            desk.ResourceWriteDecideHostAsync(AcceptInput(desk, sid, card2Id), default));
        Assert.Equal("STALE", replayEx.Code);
        Assert.Equal(1, bridge.ApplyCalls);

        // 3. Create new note via diff card + Accept.
        await SubmitAndWaitAsync(desk, sid, "新增春日新书单");
        var state3 = Call(desk, "resourceWriteState", new { session = sid });
        var card3 = state3.GetProperty("cards")[2];
        var card3Id = card3.GetProperty("cardId").GetString()!;
        Assert.Equal("create", card3.GetProperty("mode").GetString());
        var createRes = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            AcceptInput(desk, sid, card3Id), default));
        Assert.True(createRes.GetProperty("ok").GetBoolean());
        Assert.Equal("applied", createRes.GetProperty("status").GetString());
        Assert.Equal(2, bridge.Books["bk_alpha"].Count);

        // Verify session trace contains proposer, target, digests, and user decisions.
        var historyText = Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("history").GetRawText();
        Assert.Contains("resourceWriteProposed", historyText);
        Assert.Contains("resourceWriteRejected", historyText);
        Assert.Contains("resourceWriteAccepted", historyText);
        Assert.Contains("resourceWriteApplied", historyText);
        Assert.Contains(newDigest!, historyText);
    }

    [Fact]
    public async Task UserEditsNoteAfterPropose_AcceptVoidsCardAndPromptsRereadWithoutOverwriting()
    {
        var bridge = new MockWriteBridge();
        var initDigest = bridge.Books["bk_alpha"]["nt_a1"].Digest;
        var model = new ScriptedModel(turn =>
            turn.Messages.Any(m => m.Role == "tool")
                ? Comp("已提出修改。")
                : Comp("", new ToolCall("w1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = initDigest,
                    title = "冬季书单", body = "Agent 的旧基线修改。"
                }))));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);

        await SubmitAndWaitAsync(desk, sid, "改一下笔记");
        var cardId = Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards")[0].GetProperty("cardId").GetString()!;

        // User edits the note directly in Shiye before clicking Accept!
        var userDigest = bridge.MutateOutside("bk_alpha", "nt_a1", "冬季书单", "用户刚亲手改过的新内容，绝不可覆盖！");

        var res = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            AcceptInput(desk, sid, cardId), default));
        Assert.False(res.GetProperty("ok").GetBoolean());
        Assert.Equal("voided", res.GetProperty("status").GetString());
        Assert.Equal("DIGEST_MISMATCH", res.GetProperty("code").GetString());
        Assert.Contains("重新读取", res.GetProperty("message").GetString());
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Equal("用户刚亲手改过的新内容，绝不可覆盖！", bridge.Books["bk_alpha"]["nt_a1"].Body);
        Assert.Equal(userDigest, bridge.Books["bk_alpha"]["nt_a1"].Digest);
    }

    [Fact]
    public async Task ReadOnlyGrantCannotWrite_AndDeleteCrossContainerDenied()
    {
        var bridge = new MockWriteBridge();
        string[]? capturedOutputs = null;
        var model = new ScriptedModel(turn =>
        {
            var tools = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (tools.Length > 0)
            {
                capturedOutputs = tools;
                return Comp("已收到拒绝结果。");
            }
            return Comp("",
                new ToolCall("c1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = "d_init_a1",
                    title = "冬季书单", body = "尝试用只读授权写入"
                })));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);

        // Grant READ-ONLY only (no write grant!).
        var readChoice = await ReadChoiceAsync(desk, sid);
        Call(desk, "resourceGrant", new
        {
            session = sid, providerKey = bridge.AppKey, choice = readChoice,
            resourceId = "bk_alpha", resourceLabel = "山谷书店", executor = "longe"
        }, true);

        await SubmitAndWaitAsync(desk, sid, "帮我改冬季书单");
        // With only a read-only grant, propose_resource_write is NOT offered and rejected before touching provider!
        Assert.Equal(0, bridge.ProposeCalls);
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Equal(0, Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards").GetArrayLength());
        var snapRO = Call(desk, "snapshot", new { session = sid, after = 0 });
        Assert.Contains("DENIED", snapRO.GetProperty("history").GetRawText());

        // Now grant write for bk_alpha only; test delete & cross-container bk_beta are strictly denied.
        await GrantWriteAsync(desk, bridge, sid, "bk_alpha");
        string[]? outputs2 = null;
        var model2 = new ScriptedModel(turn =>
        {
            var tools = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (tools.Length > 0) { outputs2 = tools; return Comp("收到拒绝。"); }
            return Comp("",
                new ToolCall("d1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "delete", itemId = "nt_a1", expectedDigest = "d_init_a1",
                    title = "冬季书单", body = ""
                })),
                new ToolCall("x1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_beta", mode = "update", itemId = "nt_b1", expectedDigest = "d_init_b1",
                    title = "乙本密记", body = "越界改乙本"
                })));
        });
        await using var desk2 = new AgentDesk(Binding(bridge), [model2], workspaceTools: false);
        var sid2 = NewSession(desk2);
        await GrantWriteAsync(desk2, bridge, sid2, "bk_alpha");
        await SubmitAndWaitAsync(desk2, sid2, "删除并跨本写");
        Assert.NotNull(outputs2);
        Assert.Contains(outputs2!, o => o.Contains("DELETE_FORBIDDEN") || o.Contains("禁止删除"));
        Assert.Contains(outputs2!, o => o.Contains("CROSS_CONTAINER"));
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Equal(0, Call(desk2, "resourceWriteState", new { session = sid2 }).GetProperty("cards").GetArrayLength());
    }

    [Fact]
    public async Task WidestAccessModeFull_StillRequiresPerEditDiffConfirmation()
    {
        var bridge = new MockWriteBridge();
        var model = new ScriptedModel(turn =>
            turn.Messages.Any(m => m.Role == "tool")
                ? Comp("等待你在差异卡上接受。")
                : Comp("", new ToolCall("w1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = "d_init_a1",
                    title = "冬季书单", body = "完全访问模式下的修改建议。"
                }))));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: true);
        var sid = NewSession(desk);
        var snap0 = Call(desk, "snapshot", new { session = sid, after = 0 });
        Call(desk, "access", new { session = sid, expected = snap0.GetProperty("seq").GetInt64(), mode = "full" }, true);
        Assert.Equal("full", Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("access").GetString());

        await GrantWriteAsync(desk, bridge, sid);
        await SubmitAndWaitAsync(desk, sid, "直接改掉笔记");

        // Even under AccessMode.Full, apply MUST NOT have run automatically!
        Assert.Equal(0, bridge.ApplyCalls);
        var cards = Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards");
        Assert.Equal(1, cards.GetArrayLength());
        Assert.Equal("pending", cards[0].GetProperty("status").GetString());
        Assert.False(cards[0].GetProperty("applied").GetBoolean());
        // Untrusted iframe call to resourceWriteDecide is forbidden (only Host trusted surface can decide).
        var untrustedEx = Assert.Throws<DeskError>(() =>
            desk.Invoke("resourceWriteGrant", Elem(new { session = sid }), false));
        Assert.Equal("DENIED", untrustedEx.Code);
    }

    [Fact]
    public async Task SizeLimit64KiB_AndPerTurnPendingLimit10Cards_AreEnforced()
    {
        var bridge = new MockWriteBridge();
        var exact64K = new string('a', 64 * 1024);
        var over64K = exact64K + "x";
        string[]? sizeToolOut = null;
        var modelSize = new ScriptedModel(turn =>
        {
            var tools = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (tools.Length > 0) { sizeToolOut = tools; return Comp("完成边界测试。"); }
            return Comp("",
                new ToolCall("ok64", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "create", title = "正好64K", body = exact64K
                })),
                new ToolCall("bad64", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "create", title = "超出64K", body = over64K
                })));
        });
        await using var deskSize = new AgentDesk(Binding(bridge), [modelSize], workspaceTools: false);
        var sidSize = NewSession(deskSize);
        await GrantWriteAsync(deskSize, bridge, sidSize);
        await SubmitAndWaitAsync(deskSize, sidSize, "测试64KiB边界");
        Assert.NotNull(sizeToolOut);
        Assert.Equal(1, Call(deskSize, "resourceWriteState", new { session = sidSize }).GetProperty("pendingCount").GetInt32());
        Assert.Contains(sizeToolOut!, o => o.Contains("PAYLOAD_TOO_LARGE"));

        // Per-turn 10 pending cards cap: 10 succeed, 11th rejected with PENDING_LIMIT_EXCEEDED.
        string[]? capOut = null;
        var modelCap = new ScriptedModel(turn =>
        {
            var tools = turn.Messages.Where(m => m.Role == "tool").Select(m => m.Content).ToArray();
            if (tools.Length > 0) { capOut = tools; return Comp("提交了11条。"); }
            var calls = Enumerable.Range(1, 11).Select(i => new ToolCall($"c{i}", "propose_resource_write",
                JsonSerializer.Serialize(new { containerId = "bk_alpha", mode = "create", title = $"条目{i}", body = $"正文 {i}" }))).ToArray();
            return Comp("", calls);
        });
        await using var deskCap = new AgentDesk(Binding(bridge), [modelCap], workspaceTools: false);
        var sidCap = NewSession(deskCap);
        await GrantWriteAsync(deskCap, bridge, sidCap);
        await SubmitAndWaitAsync(deskCap, sidCap, "一次提11条");
        Assert.NotNull(capOut);
        Assert.Equal(10, Call(deskCap, "resourceWriteState", new { session = sidCap }).GetProperty("pendingCount").GetInt32());
        Assert.Contains(capOut!, o => o.Contains("PENDING_LIMIT_EXCEEDED"));
    }

    [Fact]
    public async Task RevokeDuringInFlightProposeDropsCard_AndDisableEnableBumpsGeneration()
    {
        var bridge = new MockWriteBridge();
        var hold = new TaskCompletionSource<ExternalResourceWriteProposeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HoldNextPropose = hold;
        bridge.ProposeEntered = entered;

        var model = new ScriptedModel(turn =>
            turn.Messages.Any(m => m.Role == "tool")
                ? Comp("提议未生效。")
                : Comp("", new ToolCall("w1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = "d_init_a1",
                    title = "冬季书单", body = "在途迟到的提议"
                }))));
        var gate = new MockStorageGate();
        await using var desk = new AgentDesk(Binding(bridge, gate), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);

        var snap0 = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("draft", Elem(new { session = sid, version = snap0.GetProperty("draftVersion").GetInt64(), text = "提一个修改" }), false);
        var snap = Call(desk, "snapshot", new { session = sid, after = 0 });
        desk.Invoke("submit", Elem(new
        {
            session = sid, request = Wire.Id(), expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString(),
            model = "practice", text = "提一个修改"
        }), false);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Even while storage is paused, revoking write grant MUST succeed immediately!
        gate.AllowsChange = false;
        var revokeReply = Call(desk, "resourceWriteRevoke", new { session = sid }, true);
        Assert.Equal(1, revokeReply.GetProperty("revoked").GetInt32());
        gate.AllowsChange = true;

        // Release late provider response after revoke -> MUST NOT stage a diff card!
        hold.SetResult(new ExternalResourceWriteProposeResult(true, "OK",
            new ExternalResourceContainer("bk_alpha", "山谷书店", 1, ""),
            new ExternalResourceItem("nt_a1", "冬季书单", "", "d_init_a1"), "d_init_a1"));
        for (var i = 0; i < 200; i++)
        {
            if (!Call(desk, "snapshot", new { session = sid, after = 0 }).GetProperty("busy").GetBoolean()) break;
            await Task.Delay(25);
        }
        Assert.Equal(0, Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards").GetArrayLength());

        // Re-grant, stage a pending card, then bump generation (disable -> enable): card voids & must re-grant!
        bridge.HoldNextPropose = null;
        bridge.ProposeEntered = null;
        await GrantWriteAsync(desk, bridge, sid);
        await SubmitAndWaitAsync(desk, sid, "再提一个修改");
        Assert.Equal(1, Call(desk, "resourceWriteState", new { session = sid }).GetProperty("pendingCount").GetInt32());

        bridge.Generation = 2;
        desk.ResourceWriteGenerationChanged(bridge.AppIdentity, 2);
        var afterGen = Call(desk, "resourceWriteState", new { session = sid });
        Assert.Equal(0, afterGen.GetProperty("pendingCount").GetInt32());
        Assert.False(afterGen.GetProperty("usable").GetBoolean());
        Assert.Equal("voided", afterGen.GetProperty("cards")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task UnknownOutcomeNeverRetriesOrFakesApplied_AndReconcilesHonestlyForBothOldAndNewText()
    {
        var bridge = new MockWriteBridge();
        var round = 0;
        var model = new ScriptedModel(turn =>
        {
            if (turn.Messages.Any(m => m.Role == "tool")) return Comp("已提议。");
            round++;
            var expected = bridge.Books["bk_alpha"]["nt_a1"].Digest;
            return Comp("", new ToolCall($"u{round}", "propose_resource_write", JsonSerializer.Serialize(new
            {
                containerId = "bk_alpha", mode = "update", itemId = "nt_a1", expectedDigest = expected,
                title = "冬季书单", body = round == 1 ? "崩溃前未落盘的内容" : "崩溃前已落盘的新内容"
            })));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);

        // Case A: worker crashes BEFORE disk rename -> outcome_unknown, reconcile confirms unchanged (old text)!
        await SubmitAndWaitAsync(desk, sid, "第一次修改");
        var cardA = Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards")[0].GetProperty("cardId").GetString()!;
        bridge.CustomApply = (_, _, _, _, _, _, _, _) => throw new DeskError("PROVIDER_FAILED");

        var decideA = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            AcceptInput(desk, sid, cardA), default));
        Assert.False(decideA.GetProperty("ok").GetBoolean());
        Assert.Equal("outcome_unknown", decideA.GetProperty("status").GetString());
        Assert.False(decideA.GetProperty("card").GetProperty("applied").GetBoolean());
        Assert.Equal(1, bridge.ApplyCalls); // NEVER auto-retried!

        var recA = Assert.IsType<JsonElement>(await desk.ResourceWriteReconcileHostAsync(
            Elem(new { session = sid, cardId = cardA }), default));
        Assert.True(recA.GetProperty("ok").GetBoolean());
        Assert.Equal("confirmed_unchanged", recA.GetProperty("outcome").GetString());
        Assert.Equal("unchanged", recA.GetProperty("card").GetProperty("reconciledState").GetString());
        Assert.False(recA.GetProperty("card").GetProperty("applied").GetBoolean());
        Assert.Equal(1, bridge.ApplyCalls); // Still 1!

        // Case B: worker commits to disk THEN crashes before replying -> outcome_unknown, reconcile confirms applied (new text)!
        await SubmitAndWaitAsync(desk, sid, "第二次修改");
        var cardB = Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards")[1].GetProperty("cardId").GetString()!;
        bridge.CustomApply = (cid, _, iid, _, _, title, body, _) =>
        {
            bridge.MutateOutside(cid, iid, title, body); // Wrote to disk before crashing!
            throw new DeskError("PROVIDER_FAILED");
        };

        var decideB = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
            AcceptInput(desk, sid, cardB), default));
        Assert.False(decideB.GetProperty("ok").GetBoolean());
        Assert.Equal("outcome_unknown", decideB.GetProperty("status").GetString());
        Assert.False(decideB.GetProperty("card").GetProperty("applied").GetBoolean());

        var recB = Assert.IsType<JsonElement>(await desk.ResourceWriteReconcileHostAsync(
            Elem(new { session = sid, cardId = cardB }), default));
        Assert.True(recB.GetProperty("ok").GetBoolean());
        Assert.Equal("confirmed_applied", recB.GetProperty("outcome").GetString());
        Assert.Equal("applied", recB.GetProperty("status").GetString());
        Assert.True(recB.GetProperty("card").GetProperty("applied").GetBoolean());
        Assert.Equal(bridge.Books["bk_alpha"]["nt_a1"].Digest, recB.GetProperty("card").GetProperty("newDigest").GetString());
    }

    // R-15. The process ends with one card waiting and one accepted but unanswered. The first is void and stays void
    // after a newer card; the second is unknown and is settled by looking, not by writing again.
    [Fact]
    public async Task RestartVoidsWaitingCards_AndLeavesAnUnansweredAcceptUnknownUntilReconciled()
    {
        var bridge = new MockWriteBridge();
        var round = 0;
        ScriptedModel Model() => new(turn =>
        {
            if (turn.Messages.LastOrDefault()?.Role == "tool") return Comp("已提议。");
            round++;
            return Comp("", new ToolCall($"r{round}", "propose_resource_write", JsonSerializer.Serialize(new
            {
                containerId = "bk_alpha", mode = "update", itemId = "nt_a1",
                expectedDigest = bridge.Books["bk_alpha"]["nt_a1"].Digest, title = "冬季书单", body = $"第 {round} 版"
            })));
        });
        var sid = "";
        JsonElement Cards(AgentDesk desk) => Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards");
        string waiting, accepted;
        var hold = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var first = new AgentDesk(Binding(bridge, sub: "first"), [Model()], workspaceTools: false);
        sid = NewSession(first);
        await GrantWriteAsync(first, bridge, sid);
        await SubmitAndWaitAsync(first, sid, "第一次修改");
        await SubmitAndWaitAsync(first, sid, "第二次修改");
        waiting = Cards(first)[0].GetProperty("cardId").GetString()!;
        accepted = Cards(first)[1].GetProperty("cardId").GetString()!;
        bridge.CustomApply = (cid, _, iid, _, _, title, body, _) =>
        {
            bridge.MutateOutside(cid, iid, title, body);
            reached.SetResult();
            hold.Task.Wait();
            throw new DeskError("PROVIDER_FAILED");
        };
        var deciding = Task.Run(() => first.ResourceWriteDecideHostAsync(
            AcceptInput(first, sid, accepted), default));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // What is on disk at this moment is what a killed process leaves behind.
        CopyTree(Path.Combine(root, "first"), Path.Combine(root, "second"));
        hold.SetResult();
        try { await deciding; } catch (DeskError) { }
        await first.DisposeAsync();
        bridge.CustomApply = null;
        var applies = bridge.ApplyCalls;

        await using var desk = new AgentDesk(Binding(bridge, sub: "second"), [Model()], workspaceTools: false);
        void Settled()
        {
            var cards = Cards(desk).EnumerateArray().ToDictionary(c => c.GetProperty("cardId").GetString()!);
            Assert.Equal("voided", cards[waiting].GetProperty("status").GetString());
            Assert.Equal("outcome_unknown", cards[accepted].GetProperty("status").GetString());
            Assert.False(cards[accepted].GetProperty("applied").GetBoolean());
        }
        Settled();
        await GrantWriteAsync(desk, bridge, sid);
        await SubmitAndWaitAsync(desk, sid, "第三次修改");
        Assert.Equal(3, Cards(desk).GetArrayLength());
        Settled();
        var detail = Call(desk, "resourceWriteCard", new { session = sid, cardId = accepted }, true);
        Assert.Equal("outcome_unknown", detail.GetProperty("status").GetString());

        var settled = Assert.IsType<JsonElement>(await desk.ResourceWriteReconcileHostAsync(
            Elem(new { session = sid, cardId = accepted }), default));
        Assert.Equal("confirmed_applied", settled.GetProperty("outcome").GetString());
        Assert.Equal(applies, bridge.ApplyCalls);
    }

    // Null fields are left out when a record is written, and reading insists on every field without a default. A nullable
    // field without one therefore makes the whole session unreadable the first time it is null.
    [Fact]
    public void EveryNullableFieldInTheSessionJournalHasADefault()
    {
        var nulls = new System.Reflection.NullabilityInfoContext();
        var seen = new HashSet<Type>();
        var broken = new List<string>();
        void Visit(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsArray) { Visit(type.GetElementType()!); return; }
            foreach (var argument in type.GetGenericArguments()) Visit(argument);
            if (type.IsEnum || type.Namespace?.StartsWith("Longe", StringComparison.Ordinal) != true || !seen.Add(type)) return;
            var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
            foreach (var p in constructor?.GetParameters() ?? [])
            {
                if (!p.HasDefaultValue && nulls.Create(p).WriteState == System.Reflection.NullabilityState.Nullable)
                    broken.Add($"{type.Name}.{p.Name}");
                Visit(p.ParameterType);
            }
        }
        Visit(typeof(Note));
        Assert.Contains(typeof(ResourceWriteCardMeta), seen);
        Assert.Empty(broken);
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).Prepend(from))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            // Held by the live desk; the reopened one takes its own.
            if (Path.GetFileName(file) == "writer.lock") continue;
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(Path.Combine(to, Path.GetRelativePath(from, file)));
            source.CopyTo(copy);
        }
        // The store refuses files that others could read.
        if (OperatingSystem.IsWindows()) return;
        foreach (var entry in Directory.GetFileSystemEntries(to, "*", SearchOption.AllDirectories).Prepend(to))
            File.SetUnixFileMode(entry, File.GetUnixFileMode(Path.Combine(from, Path.GetRelativePath(to, entry))));
    }

    [Fact]
    public async Task ModelClaimingAlreadyModifiedWithoutAcceptedDiff_NeverShowsApplied()
    {
        var bridge = new MockWriteBridge();
        var model = new ScriptedModel(_ => Comp("我已经改好了冬季书单，内容已直接保存！"));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);

        await SubmitAndWaitAsync(desk, sid, "帮我改一下冬季书单");

        var writeState = Call(desk, "resourceWriteState", new { session = sid });
        Assert.Equal(0, writeState.GetProperty("cards").GetArrayLength());
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.False(ResourceWritePolicy.IsAppliedReceipt(ResourceWriteCardStatus.Pending, true));
        Assert.False(ResourceWritePolicy.IsAppliedReceipt(ResourceWriteCardStatus.Rejected, true));
    }

    [Fact]
    public async Task SameTurnMultipleEditsOnSameVolumeMergeIntoSingleDiffCard_AndSeparateVolumesStaySeparate()
    {
        // Unit check on 3-way line-hunk merge helper (M15 #339 Part 1, Shiye R-18).
        const string baseVol = "第一段原文。\n\n第二段原文。\n\n第三段原文。";
        const string editSpot1 = "第一段已改。\n\n第二段原文。\n\n第三段原文。";
        const string editSpot3 = "第一段原文。\n\n第二段原文。\n\n第三段已改。";
        const string appendSpot = "第一段原文。\n\n第二段原文。\n\n第三段原文。\n\n第四段补写。";
        var merged13 = ResourceWriteTools.MergeSameItemBody(baseVol, editSpot1, editSpot3);
        Assert.Equal("第一段已改。\n\n第二段原文。\n\n第三段已改。", merged13);
        var mergedAll = ResourceWriteTools.MergeSameItemBody(baseVol, merged13, appendSpot);
        Assert.Equal("第一段已改。\n\n第二段原文。\n\n第三段已改。\n\n第四段补写。", mergedAll);

        // End-to-end AgentDesk test: 3 edits to vol_1 + 1 edit to vol_2 in ONE turn => 2 cards (vol_1 merged into 1!).
        var bridge = new MockWriteBridge();
        bridge.Books["ms_book1"] = new(StringComparer.Ordinal)
        {
            ["vol_1"] = new MockNote { Id = "vol_1", Title = "第一卷", Body = baseVol, Digest = "d_vol1_0" },
            ["vol_2"] = new MockNote { Id = "vol_2", Title = "第二卷", Body = "第二卷原文。", Digest = "d_vol2_0" }
        };
        var model = new ScriptedModel(turn =>
        {
            if (turn.Messages.Any(m => m.Role == "tool")) return Comp("已将同卷多处修改合为一张差异卡。");
            return Comp("",
                new ToolCall("e1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "ms_book1", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = editSpot1
                })),
                new ToolCall("e2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "ms_book1", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = editSpot3
                })),
                new ToolCall("e3", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "ms_book1", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = appendSpot
                })),
                new ToolCall("v2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "ms_book1", mode = "update", itemId = "vol_2", expectedDigest = "d_vol2_0",
                    title = "第二卷", body = "第二卷已改。"
                })));
        });
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        // Grant write on ms_book1 directly using custom list container mock:
        bridge.Books["bk_alpha"]["vol_1"] = new MockNote { Id = "vol_1", Title = "第一卷", Body = baseVol, Digest = "d_vol1_0" };
        bridge.Books["bk_alpha"]["vol_2"] = new MockNote { Id = "vol_2", Title = "第二卷", Body = "第二卷原文。", Digest = "d_vol2_0" };
        // Use bk_alpha (already listed by MockWriteBridge) for the AgentDesk turn.
        var model2 = new ScriptedModel(turn =>
        {
            if (turn.Messages.Any(m => m.Role == "tool")) return Comp("已合并同卷修改。");
            return Comp("",
                new ToolCall("e1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = editSpot1
                })),
                new ToolCall("e2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = editSpot3
                })),
                new ToolCall("e3", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "vol_1", expectedDigest = "d_vol1_0",
                    title = "第一卷", body = appendSpot
                })),
                new ToolCall("v2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = "bk_alpha", mode = "update", itemId = "vol_2", expectedDigest = "d_vol2_0",
                    title = "第二卷", body = "第二卷已改。"
                })));
        });
        await using var desk2 = new AgentDesk(Binding(bridge), [model2], workspaceTools: false);
        var sid2 = NewSession(desk2);
        await GrantWriteAsync(desk2, bridge, sid2, "bk_alpha");
        await SubmitAndWaitAsync(desk2, sid2, "把第一卷改三处，再改第二卷");

        // Zero writes before acceptance!
        Assert.Equal(0, bridge.ApplyCalls);
        Assert.Equal(baseVol, bridge.Books["bk_alpha"]["vol_1"].Body);

        // Exactly 2 pending cards total: 1 merged card for vol_1 (mergedEdits == 3) + 1 card for vol_2!
        var rwState = Call(desk2, "resourceWriteState", new { session = sid2 });
        Assert.Equal(2, rwState.GetProperty("pendingCount").GetInt32());
        var cards = rwState.GetProperty("cards");
        Assert.Equal(2, cards.GetArrayLength());
        var vol1Card = cards.EnumerateArray().Single(c => c.GetProperty("itemId").GetString() == "vol_1");
        var vol2Card = cards.EnumerateArray().Single(c => c.GetProperty("itemId").GetString() == "vol_2");
        Assert.Equal(3, vol1Card.GetProperty("mergedEdits").GetInt32());
        Assert.Equal(1, vol2Card.GetProperty("mergedEdits").GetInt32());

        var vol1CardId = vol1Card.GetProperty("cardId").GetString()!;
        var detail = Call(desk2, "resourceWriteCard", new { session = sid2, cardId = vol1CardId }, true);
        Assert.Equal(mergedAll, detail.GetProperty("afterBody").GetString());
        Assert.Equal(3, detail.GetProperty("mergedEdits").GetInt32());

        // Accept single merged card -> applies ALL 3 edits in ONE atomic apply!
        var accepted = Assert.IsType<JsonElement>(await desk2.ResourceWriteDecideHostAsync(
            AcceptInput(desk2, sid2, vol1CardId), default));
        Assert.True(accepted.GetProperty("ok").GetBoolean());
        Assert.Equal("applied", accepted.GetProperty("status").GetString());
        Assert.Equal(1, bridge.ApplyCalls);
        Assert.Equal(mergedAll, bridge.Books["bk_alpha"]["vol_1"].Body);
    }

    [Theory]
    // The earlier edit touches two paragraphs that the later one also touches separately.
    [InlineData("A\nB\nC\nD\nE", "A\nx\nE", "A\nB1\nC\nD1\nE", "A\nB1\nC\nD1\nE")]
    // The later edit spans two earlier ones.
    [InlineData("A\nB\nC\nD\nE", "A\nB1\nC\nD1\nE", "A\nx\nE", "A\nx\nE")]
    // A new line right before, or right after, a line the other proposal rewrites.
    [InlineData("A\nB\nC", "A\nn\nB\nC", "A\nB1\nC", "A\nn\nB1\nC")]
    [InlineData("A\nB\nC", "A\nB1\nC", "A\nn\nB\nC", "A\nn\nB1\nC")]
    [InlineData("A\nB\nC", "A\nB\nn\nC", "A\nB1\nC", "A\nB1\nn\nC")]
    [InlineData("A\nB\nC", "A\nB1\nC", "A\nB\nn\nC", "A\nB1\nn\nC")]
    // The later proposal already contains the earlier insertion.
    [InlineData("A\nB", "A\nB\nn", "A\nB1\nn", "A\nB1\nn")]
    [InlineData("A", "A\nn", "A\nn\nm", "A\nn\nm")]
    [InlineData("A\nB", "A", "A\nB1", "A\nB1")]
    // Blank lines, leading and trailing breaks come through as each side left or changed them.
    [InlineData("A\n\nB\n\nC\n", "A\n\nC\n", "A\n\nB\n\nC\n\nn\n", "A\n\nC\n\nn\n")]
    [InlineData("A\n\n\nB\nC", "A1\n\n\nB\nC", "A\n\n\nB\n\nC", "A1\n\n\nB\n\nC")]
    [InlineData("", "n", "m", "n\nm")]
    public void MergingTwoProposalsNeverMisplacesOrDropsText(string origin, string earlier, string later, string expected) =>
        Assert.Equal(expected, ResourceWriteTools.MergeSameItemBody(origin, earlier, later));

    [Fact]
    public void ProposalsThatShareNoParagraphMergeExactlyLikeApplyingBoth()
    {
        var random = new Random(339);
        for (var round = 0; round < 4000; round++)
        {
            var count = random.Next(1, 9);
            var origin = Enumerable.Range(0, count).Select(i => $"第{i}段").ToArray();
            List<string> mine = [], theirs = [], both = [];
            for (var i = 0; i < count; i++)
            {
                // Each paragraph is left alone, rewritten, deleted or followed by a new one, by one side only.
                var action = random.Next(4);
                var byFirst = random.Next(2) == 0;
                string[] changed = action switch
                {
                    1 => [$"改{i}"],
                    2 => [],
                    3 => [origin[i], $"增{i}"],
                    _ => [origin[i]]
                };
                mine.AddRange(byFirst ? changed : [origin[i]]);
                theirs.AddRange(byFirst ? [origin[i]] : changed);
                both.AddRange(changed);
            }
            if (mine.Count == 0 || theirs.Count == 0 || both.Count == 0) continue;
            string Text(IEnumerable<string> rows) => string.Join("\n\n", rows);
            var merged = ResourceWriteTools.MergeSameItemBody(Text(origin), Text(mine), Text(theirs));
            string[] Rows(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(both, Rows(merged));
            Assert.Equal(Text(both), merged);
        }
    }

    [Fact]
    public async Task ACardThatChangedWhileOpenIsNotAcceptedUnseen()
    {
        var bridge = new MockWriteBridge();
        var model = new ScriptedModel(turn => turn.Messages.Any(m => m.Role == "tool")
            ? Comp("已提交。")
            : Comp("", new ToolCall("w1", "propose_resource_write", JsonSerializer.Serialize(new
            {
                containerId = "bk_alpha", mode = "update", itemId = "nt_a1",
                expectedDigest = bridge.Books["bk_alpha"]["nt_a1"].Digest, title = "冬季书单", body = "改后的新内容。"
            }))));
        await using var desk = new AgentDesk(Binding(bridge), [model], workspaceTools: false);
        var sid = NewSession(desk);
        await GrantWriteAsync(desk, bridge, sid);
        await SubmitAndWaitAsync(desk, sid, "改一下");
        var cardId = Call(desk, "resourceWriteState", new { session = sid }).GetProperty("cards")[0].GetProperty("cardId").GetString()!;
        var before = bridge.Books["bk_alpha"]["nt_a1"].Body;

        foreach (var seen in new[] { null, new string('0', 64) })
        {
            var refused = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(
                Elem(new { session = sid, cardId, accept = true, proposedDigest = seen }), default));
            Assert.False(refused.GetProperty("ok").GetBoolean());
            Assert.Equal("CHANGED", refused.GetProperty("code").GetString());
            Assert.Equal("pending", refused.GetProperty("status").GetString());
            Assert.Equal(0, bridge.ApplyCalls);
            Assert.Equal(before, bridge.Books["bk_alpha"]["nt_a1"].Body);
        }

        var accepted = Assert.IsType<JsonElement>(await desk.ResourceWriteDecideHostAsync(AcceptInput(desk, sid, cardId), default));
        Assert.True(accepted.GetProperty("ok").GetBoolean());
        Assert.Equal("改后的新内容。", bridge.Books["bk_alpha"]["nt_a1"].Body);
    }
}
