using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Memory;

namespace Longe.Agent.Tests;

// M11 (#215), D-102, Memory R-1..R-8, A-1, A-3..A-12 (Desktop side).
public sealed class DesktopMemoryTests
{
    private sealed class ScriptedModel : IModel
    {
        private readonly Func<Turn, Completion>[] steps;
        private int index;
        internal readonly List<Turn> Seen = [];

        public ScriptedModel(
            string id,
            string label,
            bool external,
            string destination = "local",
            params Func<Turn, Completion>[] steps)
        {
            Profile = new ModelProfile(id, label, destination, external, 262144, 2048, Dialogue: true);
            this.steps = steps.Length > 0 ? steps : [_ => new Completion("ok", [], new Usage(10, 5))];
        }

        public ModelProfile Profile { get; }

        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Seen.Add(turn);
            var step = steps[Math.Min(index++, steps.Length - 1)];
            return Task.FromResult(step(turn));
        }
    }

    private sealed class ToggleStorageGate : IStorageGate
    {
        public bool Paused { get; set; }
        public bool AllowsRequest => !Paused;
        public bool AllowsAutomatic => !Paused;
        public bool AllowsChange => !Paused;
        public void RequireChange()
        {
            if (Paused) throw new DeskError(StorageRules.Code);
        }
        public bool Report(Exception error, string area) => Paused;
    }

    private sealed class DesktopHarness : IAsyncDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "longe-m11-desk-" + Wire.Id());
        internal string Store => Path.Combine(Root, "store");
        internal string ProjectA => Path.Combine(Root, "proj-a");
        internal string ProjectB => Path.Combine(Root, "proj-b");
        internal readonly ToggleStorageGate Gate = new();
        internal readonly DeskBinding Binding;
        internal AgentDesk Desk;

        internal DesktopHarness(params IModel[] models)
        {
            Directory.CreateDirectory(ProjectA);
            Directory.CreateDirectory(ProjectB);
            File.WriteAllText(Path.Combine(ProjectA, "readme.md"), "Project Alpha spec.");
            File.WriteAllText(Path.Combine(ProjectB, "readme.md"), "Project Beta spec.");
            Binding = new DeskBinding(
                "signed@owner",
                Store,
                1,
                "bundle",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
                "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
            {
                Storage = Gate
            };
            Desk = new AgentDesk(Binding, models, TimeProvider.System,
                journal: new Journal(Store, Binding.Identity, TimeProvider.System, storage: Gate),
                effects: new DocumentService(Path.Combine(Store, "effects"), Binding.Identity, TimeProvider.System));
        }

        internal JsonElement Call(string op, object input, bool owner = false) =>
            (JsonElement)Desk.Invoke(op, JsonSerializer.SerializeToElement(input, Wire.Json), owner);

        internal string CreateSession(bool incognito = false)
        {
            var id = Wire.Id();
            Call("create", new { session = id, tutorial = false, incognito });
            return id;
        }

        internal void BindProject(string sessionId, string folder)
        {
            var seq = Call("snapshot", new { session = sessionId }).GetProperty("seq").GetInt64();
            Call("project", new { session = sessionId, root = folder, expected = seq }, owner: true);
        }

        internal void RevokeProject(string sessionId)
        {
            Call("revoke", new { session = sessionId }, owner: true);
        }

        internal void RouteModel(string sessionId, string modelId, bool external = false)
        {
            var snap = Call("snapshot", new { session = sessionId });
            var seq = snap.GetProperty("seq").GetInt64();
            Call("route", new { session = sessionId, expected = seq, model = modelId, references = Array.Empty<long>(), external }, owner: true);
        }

        internal async Task<JsonElement> SendAndWaitAsync(string sessionId, string text)
        {
            var snap = Call("snapshot", new { session = sessionId });
            var ver = snap.GetProperty("draftVersion").GetInt64();
            Call("draft", new { session = sessionId, version = ver, text });
            snap = Call("snapshot", new { session = sessionId });
            var req = new Submission(
                sessionId,
                Wire.Id(),
                snap.GetProperty("seq").GetInt64(),
                snap.GetProperty("draftVersion").GetInt64(),
                snap.GetProperty("revision").GetString()!,
                snap.GetProperty("model").GetString()!,
                text,
                false);
            Assert.Equal("accepted", Call("submit", req).GetProperty("state").GetString());

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!cts.IsCancellationRequested)
            {
                var cur = Call("snapshot", new { session = sessionId });
                if (!cur.GetProperty("busy").GetBoolean()) return cur;
                await Task.Delay(10, cts.Token);
            }
            throw new TimeoutException("Turn did not finish in time.");
        }

        public async ValueTask DisposeAsync()
        {
            await Desk.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private static string ConcatTurnMessages(Turn turn) =>
        string.Join("\n---\n", turn.Messages.Select(m => $"{m.Role}:{m.Content}"));

    [Fact]
    public async Task A1_DesktopProjectIsolation_RevokeStopsAutoRecall_ReauthorizeReattaches_AndNeverWritesToWorkspace()
    {
        var localA = new ScriptedModel("local-a", "本机模型 A", external: false);
        var localB = new ScriptedModel("local-b", "本机模型 B", external: false);
        await using var h = new DesktopHarness(localA, localB);

        var sesA = h.CreateSession();
        h.BindProject(sesA, h.ProjectA);
        h.RouteModel(sesA, "local-a");

        var sesB = h.CreateSession();
        h.BindProject(sesB, h.ProjectB);
        h.RouteModel(sesB, "local-a");

        // Create Global + Project A + Project B memories.
        var gRes = h.Call("memorySave", new
        {
            action = "create",
            session = sesA,
            content = "全局偏好：所有回答先给三行摘要，使用简体中文",
            category = "preference",
            scopeKind = "global",
            pinned = true
        });
        Assert.True(gRes.GetProperty("ok").GetBoolean());

        var pARes = h.Call("memorySave", new
        {
            action = "create",
            session = sesA,
            content = "Alpha项目发布约定：订单服务版本号使用 alpha-2026-q4 标记",
            category = "context",
            scopeKind = "project"
        });
        Assert.True(pARes.GetProperty("ok").GetBoolean());

        var pBRes = h.Call("memorySave", new
        {
            action = "create",
            session = sesB,
            content = "Beta项目专属秘钥规则：支付服务部署在 beta-cluster-99",
            category = "context",
            scopeKind = "project"
        });
        Assert.True(pBRes.GetProperty("ok").GetBoolean());

        // 1. SQLite DB lives strictly in Host store, NEVER in ProjectA or ProjectB directories (R-8 §1).
        Assert.True(File.Exists(Path.Combine(h.Store, "memory", "memory-v1.db")));
        Assert.Single(Directory.GetFiles(h.ProjectA));
        Assert.Single(Directory.GetFiles(h.ProjectB));

        // 2. Project A sees Global + Project A, NEVER Project B (R-1 §2 / A-1).
        await h.SendAndWaitAsync(sesA, "请查一下订单服务版本号和支付服务部署配置");
        var seenA = ConcatTurnMessages(localA.Seen[^1]);
        Assert.Contains("所有回答先给三行摘要", seenA);
        Assert.Contains("alpha-2026-q4", seenA);
        Assert.DoesNotContain("beta-cluster-99", seenA);

        // 3. Project B sees Global + Project B, NEVER Project A (R-1 §2 / A-1).
        await h.SendAndWaitAsync(sesB, "请查一下订单服务版本号和支付服务部署配置");
        var seenB = ConcatTurnMessages(localA.Seen[^1]);
        Assert.Contains("所有回答先给三行摘要", seenB);
        Assert.Contains("beta-cluster-99", seenB);
        Assert.DoesNotContain("alpha-2026-q4", seenB);

        // 4. Switching model on Project A keeps Global + Project A memories seamlessly (A-1).
        h.RouteModel(sesA, "local-b");
        await h.SendAndWaitAsync(sesA, "再确认一次订单服务版本号");
        var seenSwitch = ConcatTurnMessages(localB.Seen[^1]);
        Assert.Contains("所有回答先给三行摘要", seenSwitch);
        Assert.Contains("alpha-2026-q4", seenSwitch);

        // 5. Revoking Project A directory stops Project A auto-recall immediately (R-1 §2 / A-1).
        var sesRevoke = h.CreateSession();
        h.BindProject(sesRevoke, h.ProjectA);
        var boundScopeId = h.Call("memoryList", new { session = sesRevoke }).GetProperty("activeScopeId").GetString()!;
        Assert.False(string.IsNullOrEmpty(boundScopeId));
        h.RevokeProject(sesRevoke);
        var afterRevoke = h.Call("memoryList", new { session = sesRevoke });
        Assert.Equal("global", afterRevoke.GetProperty("activeScopeKind").GetString());

        // An unbound session only receives Global memories, never Project A or Project B.
        var sesUnbound = h.CreateSession();
        h.RouteModel(sesUnbound, "local-a");
        await h.SendAndWaitAsync(sesUnbound, "请查一下订单服务版本号配置");
        var seenUnbound = ConcatTurnMessages(localA.Seen[^1]);
        Assert.Contains("所有回答先给三行摘要", seenUnbound);
        Assert.DoesNotContain("alpha-2026-q4", seenUnbound);

        // 6. Re-authorizing the exact same Project A folder re-attaches original memories via identical R-12 digest!
        var sesReauth = h.CreateSession();
        h.BindProject(sesReauth, h.ProjectA);
        Assert.Equal(boundScopeId, h.Call("memoryList", new { session = sesReauth }).GetProperty("activeScopeId").GetString());
        h.RouteModel(sesReauth, "local-a");
        await h.SendAndWaitAsync(sesReauth, "请核对订单服务版本号");
        var seenReauth = ConcatTurnMessages(localA.Seen[^1]);
        Assert.Contains("alpha-2026-q4", seenReauth);
    }

    [Fact]
    public async Task A5_A6_A7_SaveMemoryVerbatim_ZeroProseInJournal_OneClickUndo_AndLiveSensitivityEviction()
    {
        const string secretMemory = "绝密客户定价底线：大客户折扣绝不能低于 88 折";
        const string publicPref = "通用排版要求：所有代码评审结论都用三栏表格呈现";
        const string verbatimPref = "每次输出代码评审时请使用表格列出问题等级";

        DesktopHarness? harnessRef = null;
        string ses = "";
        var localModel = new ScriptedModel(
            "local-trusted",
            "本机受信模型",
            external: false,
            "local",
            turn =>
            {
                Assert.Contains(DesktopMemoryTools.SaveMemory, turn.Tools);
                Assert.Contains(DesktopMemoryTools.ProposeMemory, turn.Tools);
                Assert.Contains(DesktopMemoryTools.SearchPastSessions, turn.Tools);
                var hist = harnessRef!.Call("snapshot", new { session = ses }).GetProperty("history").EnumerateArray();
                var userSeq = hist.Last(e => e.GetProperty("item").GetProperty("kind").GetString() == "accepted")
                    .GetProperty("seq").GetInt64();
                return new Completion("", [
                    new ToolCall("c_save", DesktopMemoryTools.SaveMemory, JsonSerializer.Serialize(new
                    {
                        sourceSeq = userSeq,
                        content = verbatimPref,
                        category = "preference",
                        scope = "global"
                    }, Wire.Json)),
                    new ToolCall("c_hallucinate", DesktopMemoryTools.SaveMemory, JsonSerializer.Serialize(new
                    {
                        sourceSeq = userSeq,
                        content = "模型编造的未出现偏好：请用全英文回答",
                        category = "preference",
                        scope = "global"
                    }, Wire.Json))
                ], new Usage(10, 10));
            },
            _ => new Completion("已记住你的评审表格偏好。", [], new Usage(10, 10)),
            _ => new Completion("本机已使用高敏记忆完成答复。", [], new Usage(10, 10)));

        var remoteModel = new ScriptedModel("remote-ext", "外部公有云模型", external: true, "https://api.example.com/v1");
        await using var h = new DesktopHarness(localModel, remoteModel);
        harnessRef = h;

        ses = h.CreateSession();
        h.RouteModel(ses, "local-trusted");

        // Pre-seed a Public memory (before session watermark rises) and a Secret pinned memory.
        var publicCreate = h.Call("memorySave", new
        {
            action = "create",
            session = ses,
            content = publicPref,
            category = "preference",
            scopeKind = "global",
            sensitivityLevel = "Public",
            pinned = false
        });
        Assert.True(publicCreate.GetProperty("ok").GetBoolean());

        var secretCreate = h.Call("memorySave", new
        {
            action = "create",
            session = ses,
            content = secretMemory,
            category = "context",
            scopeKind = "global",
            sensitivityLevel = "Secret",
            pinned = true
        });
        var secretId = secretCreate.GetProperty("memory").GetProperty("memoryId").GetString()!;

        // Turn 1: User says verbatimPref, model calls save_memory (1 succeeds, 1 hallucinated rejected).
        var snap1 = await h.SendAndWaitAsync(ses, $"你好，记住一件事：{verbatimPref}。");
        var listAfterTurn1 = h.Call("memoryList", new { session = ses });
        var mems = listAfterTurn1.GetProperty("memories").EnumerateArray().ToArray();
        Assert.Contains(mems, m => m.GetProperty("content").GetString() == verbatimPref);
        Assert.DoesNotContain(mems, m => m.GetProperty("content").GetString()!.Contains("模型编造"));

        var savedMemId = mems.Single(m => m.GetProperty("content").GetString() == verbatimPref)
            .GetProperty("memoryId").GetString()!;

        // Verify .events hash-chain file on disk (both raw and decoded frames) contains ZERO memory prose for secretMemory,
        // and stores strictly reference-only `pinned_memory_snapshot` referencing secretId!
        var eventsFile = Path.Combine(h.Store, ses + ".events");
        var rawEvents = File.ReadAllText(eventsFile);
        var decodedFrames = string.Join("\n", File.ReadAllLines(eventsFile)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(JsonDocument.Parse(l).RootElement.GetProperty("payload").GetString()!))));
        Assert.DoesNotContain(secretMemory, rawEvents);
        Assert.DoesNotContain(secretMemory, decodedFrames);
        Assert.Contains(MemorySnapshotCodec.PinnedSnapshotEntryKind, decodedFrames);
        Assert.Contains(secretId, decodedFrames);

        // Turn 1 DID send secretMemory to local-trusted (InternalOnly).
        Assert.Contains(secretMemory, ConcatTurnMessages(localModel.Seen[0]));

        // Switch to remote ExternalByok model:
        // - secretMemory (Secret) MUST be evicted from pinned snapshot;
        // - verbatimPref (saved during Turn 1 after Secret injection -> inherited Secret watermark per R-4 §5) MUST ALSO be excluded;
        // - publicPref (Public) MUST still be recalled and delivered!
        h.RouteModel(ses, "remote-ext", external: true);
        await h.SendAndWaitAsync(ses, "现在帮我按代码评审三栏表格排版看看大客户折扣底线");
        var seenRemote = ConcatTurnMessages(remoteModel.Seen[^1]);
        Assert.DoesNotContain(secretMemory, seenRemote);
        Assert.DoesNotContain(verbatimPref, seenRemote);
        Assert.Contains(publicPref, seenRemote);

        var snapRemote = h.Call("snapshot", new { session = ses });
        Assert.Contains(snapRemote.GetProperty("history").EnumerateArray(),
            e => e.GetProperty("item").GetProperty("kind").GetString() == "memoryNotice");

        // One-click undo physically deletes savedMemId & leaves Journal hash-chain intact.
        var undo = h.Call("memoryDelete", new { action = "undo", session = ses, memoryId = savedMemId });
        Assert.True(undo.GetProperty("ok").GetBoolean());
        var listAfterUndo = h.Call("memoryList", new { session = ses });
        Assert.DoesNotContain(listAfterUndo.GetProperty("memories").EnumerateArray(),
            m => m.GetProperty("memoryId").GetString() == savedMemId);

        // Verify Journal integrity still reads cleanly after undo/delete.
        var snapVerify = h.Call("snapshot", new { session = ses });
        Assert.Equal(ses, snapVerify.GetProperty("session").GetString());
    }

    [Fact]
    public async Task A4_A7_A8_A10_A11_A12_Incognito_ProposePromoteFloor_CrossProjectSearch_ConsolidateRestore_AndStorageGate()
    {
        var model = new ScriptedModel(
            "local-a",
            "本机模型",
            external: false,
            "local",
            // Turn on Project A: propose a candidate derived from search_past_sessions (tool output -> external warning)
            _ => new Completion("", [
                new ToolCall("c_search", DesktopMemoryTools.SearchPastSessions, JsonSerializer.Serialize(new { query = "部署端口" }, Wire.Json))
            ], new Usage(10, 5)),
            _ => new Completion("", [
                new ToolCall("c_propose", DesktopMemoryTools.ProposeMemory, JsonSerializer.Serialize(new
                {
                    content = "避坑经验：测试环境部署端口统一用 8099",
                    category = "lesson",
                    reason = "从过往会话检索归纳",
                    scope = "project"
                }, Wire.Json))
            ], new Usage(10, 5)),
            _ => new Completion("已提交建议记住，等你确认。", [], new Usage(10, 5)));

        await using var h = new DesktopHarness(model);

        // Seed a past session in Project B containing "部署端口 8099"
        var sesB = h.CreateSession();
        h.BindProject(sesB, h.ProjectB);
        h.RouteModel(sesB, "local-a");
        var modelB = new ScriptedModel("local-plain", "普通本机", external: false);
        await h.Desk.DisposeAsync();
        h.Desk = new AgentDesk(h.Binding, [model, modelB], TimeProvider.System,
            journal: new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate),
            effects: new DocumentService(Path.Combine(h.Store, "effects"), h.Binding.Identity, TimeProvider.System));
        h.RouteModel(sesB, "local-plain");
        await h.SendAndWaitAsync(sesB, "记录：Beta 项目的测试环境部署端口为 8099");

        // Project A session: default crossProjectArchiveSearch=false -> search_past_sessions finds 0 hits from Project B!
        var sesA = h.CreateSession();
        h.BindProject(sesA, h.ProjectA);
        h.RouteModel(sesA, "local-a");
        await h.SendAndWaitAsync(sesA, "查一下以前提到的部署端口，然后总结一条建议记住");

        // Tool output of search_past_sessions must NOT leak Project B session when crossProjectArchiveSearch == false!
        var searchToolMsg = model.Seen[1].Messages.Last(m => m.Role == "tool").Content;
        Assert.DoesNotContain("Beta 项目的测试环境部署端口", searchToolMsg);

        // Candidate was created with external/tool warning (`requiresExternalOriginWarning == true`) & NOT auto-injected!
        var memList = h.Call("memoryList", new { session = sesA });
        var cand = Assert.Single(memList.GetProperty("candidates").EnumerateArray());
        Assert.True(cand.GetProperty("requiresExternalOriginWarning").GetBoolean());
        Assert.Equal(MemoryPolicyDecisions.ExternalOriginWarningText, cand.GetProperty("externalOriginWarningText").GetString());
        var candId = cand.GetProperty("candidateId").GetString()!;

        // Incognito session: 0 memory injected, memory tools not offered, excluded from past session search (A-4).
        var sesIncog = h.CreateSession(incognito: true);
        h.RouteModel(sesIncog, "local-plain");
        await h.SendAndWaitAsync(sesIncog, "无痕会话里的机密词：INCOGNITO_TOKEN_XYZ");
        var incogTurn = modelB.Seen[^1];
        Assert.DoesNotContain(DesktopMemoryTools.SaveMemory, incogTurn.Tools);
        Assert.DoesNotContain(DesktopMemoryTools.ProposeMemory, incogTurn.Tools);
        Assert.DoesNotContain("<personal_memory", ConcatTurnMessages(incogTurn));

        // Promote candidate via explicit user action -> succeeds and moves from candidates to active memories.
        var promoteRes = h.Call("memorySave", new
        {
            action = "promote",
            session = sesA,
            candidateId = candId,
            sensitivityLevel = "Internal"
        });
        Assert.True(promoteRes.GetProperty("ok").GetBoolean());
        Assert.Equal("Internal", promoteRes.GetProperty("memory").GetProperty("sensitivityLevel").GetString());

        // Consolidate duplicate active memories in Global & restore atomically (A-11).
        h.Call("memorySave", new { action = "create", session = sesA, content = "周会固定每周二上午十点召开", category = "context", scopeKind = "global" });
        h.Call("memorySave", new { action = "create", session = sesA, content = "周会固定每周二上午十点召开", category = "context", scopeKind = "global" });
        var consRes = h.Call("memoryMaintain", new { action = "consolidate", session = sesA, scopeKind = "global" });
        Assert.True(consRes.GetProperty("ok").GetBoolean());
        Assert.Equal(1, consRes.GetProperty("deduplicatedCount").GetInt32());
        var batchId = consRes.GetProperty("batchId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(batchId));

        var restoreRes = h.Call("memoryMaintain", new { action = "restore", session = sesA, batchId });
        Assert.True(restoreRes.GetProperty("ok").GetBoolean());
        Assert.Equal(2, restoreRes.GetProperty("restoredCount").GetInt32());

        // IStorageGate paused (A-12): writes/deletes/consolidations MUST be refused with STORAGE_PAUSED,
        // while reads (`memoryList`) and exports (`memoryMaintain` export) MUST remain open!
        h.Gate.Paused = true;
        Assert.Equal(StorageRules.Code, Assert.Throws<DeskError>(() =>
            h.Call("memorySave", new { action = "create", session = sesA, content = "暂停时不可写", scopeKind = "global" })).Code);
        Assert.Equal(StorageRules.Code, Assert.Throws<DeskError>(() =>
            h.Call("memoryMaintain", new { action = "consolidate", session = sesA, scopeKind = "global" })).Code);

        var pausedList = h.Call("memoryList", new { session = sesA });
        Assert.True(pausedList.GetProperty("memories").GetArrayLength() >= 2);
        var pausedExport = h.Call("memoryMaintain", new { action = "export", session = sesA, format = "markdown" });
        Assert.True(pausedExport.GetProperty("ok").GetBoolean());
        Assert.Contains("周会固定每周二上午十点召开", pausedExport.GetProperty("content").GetString());
    }

    [Fact]
    public void DesktopEgressTrustMapper_MapsLocalLoopbackRemoteAndOverridesDeterministically()
    {
        var json = """
        {
          "version": 2,
          "providers": {
            "ollama": { "kind": "openai-compatible", "api": "openai-completions", "baseURL": "http://127.0.0.1:11434/v1" },
            "openai": { "kind": "openai", "api": "openai-completions", "baseURL": "https://api.openai.com/v1" },
            "corp-cloud": { "kind": "openai-compatible", "api": "openai-completions", "baseURL": "https://llm.corp.example/v1", "egressTrustLevel": "standard-cloud" },
            "corp-private": { "kind": "openai-compatible", "api": "openai-completions", "baseURL": "https://intranet.corp.example/v1", "egressTrustLevel": "internal-only" }
          }
        }
        """;
        var parsed = ProviderSettings.Parse(System.Text.Encoding.UTF8.GetBytes(json));

        Assert.Equal(EgressTrustLevel.InternalOnly, DesktopEgressTrustMapper.ResolveForProfile(parsed.Profiles["ollama"]));
        Assert.Equal(EgressTrustLevel.ExternalByok, DesktopEgressTrustMapper.ResolveForProfile(parsed.Profiles["openai"]));
        Assert.Equal(EgressTrustLevel.StandardCloud, DesktopEgressTrustMapper.ResolveForProfile(parsed.Profiles["corp-cloud"]));
        Assert.Equal(EgressTrustLevel.InternalOnly, DesktopEgressTrustMapper.ResolveForProfile(parsed.Profiles["corp-private"]));

        Assert.Equal("external-byok", DesktopEgressTrustMapper.FormatWireTrust(EgressTrustLevel.ExternalByok));
        Assert.Equal("standard-cloud", DesktopEgressTrustMapper.FormatWireTrust(EgressTrustLevel.StandardCloud));
        Assert.Equal("internal-only", DesktopEgressTrustMapper.FormatWireTrust(EgressTrustLevel.InternalOnly));
    }
}
