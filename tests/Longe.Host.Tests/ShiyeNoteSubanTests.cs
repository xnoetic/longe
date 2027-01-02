using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Suban;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>D-143, Shiye S-33 / S-34 / R-25 / R-26 / A-78 / A-79 / A-80.
/// Pure LRU global Agent cache unit tests, profile persistence across restarts,
/// STORAGE_PAUSED refusal, and end-to-end one-click Agent Suban typesetting against
/// the real bundled <c>Longe.Shiye.Worker</c> and <c>Suban.Core</c>.</summary>
public sealed class ShiyeNoteSubanTests : IDisposable
{
    private readonly string home;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));

    public ShiyeNoteSubanTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-note-suban-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private sealed class HealthyVolume : IStorageVolume
    {
        public (long Free, long Total)? Space { get; set; } = (500_000_000_000, 1_000_000_000_000);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    private sealed class StubSubanExecutor : INoteSubanExecutor
    {
        public List<SubanAgentDescriptor> Catalog { get; set; } =
        [
            new("longe", "Longe Agent", "LG", "4", "workbench", "Longe 工作台", "默认路由", "工作台默认路由", true, null),
            new("liupei", "六辔 Agent", "辔", "5", "workbench", "Longe 工作台", "逐句核对", "逐句核对", true, null),
            new("claude", "Claude Code", "CC", "0", "local", "本机已装 Agent", "本机 CLI", "本机 Claude Code", true, null),
            new("codex", "Codex", "CX", "3", "local", "本机已装 Agent", "本机 CLI", "本机 Codex", true, null),
            new("pi", "pi", "pi", "2", "local", "本机已装 Agent", "未安装", "未检测到 pi", false, "本机未检测到 pi")
        ];

        public int Calls { get; private set; }
        public string? LastAgentId { get; private set; }
        public string? LastTitle { get; private set; }
        public string? LastBody { get; private set; }
        public Func<string, string, string, string>? Transform { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public SubanAgentDescriptor[] DescribeAgents() => [.. Catalog];

        public async Task<SubanAgentExecutionResult> ExecuteAsync(
            string agentId,
            string title,
            string body,
            string? profileHint,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastAgentId = agentId;
            LastTitle = title;
            LastBody = body;
            var label = Catalog.FirstOrDefault(a => a.Id == agentId)?.Label ?? agentId;
            var raw = Transform != null
                ? Transform(agentId, title, body)
                : $"PROFILE: ModernProse\n\n# {title}\n\n{body}";
            if (Hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
            return new SubanAgentExecutionResult(agentId, label, raw);
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o);

    private static async Task<string> InstallBundledShiyeAsync(ApplicationCenter center, BuiltinServices services)
    {
        var shiye = services.Included.First(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.shiye");
        var preview = center.Inspect(shiye.Bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, shiye.Bundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, shiye.Bundle, preview.Seal, new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    [Fact]
    public void R26_A79_GlobalAgentCache_LruOrder_Dedupe_CapFour_ClearRecent_AndFallback()
    {
        var t0 = new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero);
        var state = SubanAgentCacheState.Default;

        state = NoteSubanAgentCache.RecordUse(state, "claude", t0, incrementCount: true);
        Assert.Equal("claude", state.LastAgentId);
        Assert.Equal(1, state.LastCount);
        Assert.Equal(["longe"], state.RecentAgents!.Select(r => r.AgentId).ToArray());

        // Switching across 5 more Agents caps RecentAgents at 4 in strict LRU order without duplicates.
        state = NoteSubanAgentCache.RecordUse(state, "codex", t0.AddMinutes(1), incrementCount: true);
        state = NoteSubanAgentCache.RecordUse(state, "liupei", t0.AddMinutes(2), incrementCount: true);
        state = NoteSubanAgentCache.RecordUse(state, "route:a", t0.AddMinutes(3), incrementCount: true);
        state = NoteSubanAgentCache.RecordUse(state, "route:b", t0.AddMinutes(4), incrementCount: true);
        state = NoteSubanAgentCache.RecordUse(state, "route:c", t0.AddMinutes(5), incrementCount: true);
        Assert.Equal("route:c", state.LastAgentId);
        Assert.Equal(["route:b", "route:a", "liupei", "codex"], state.RecentAgents!.Select(r => r.AgentId).ToArray());

        // Re-using an agent already in RecentAgents promotes it to LastAgentId without duplicating it.
        state = NoteSubanAgentCache.RecordUse(state, "liupei", t0.AddMinutes(6), incrementCount: true);
        Assert.Equal("liupei", state.LastAgentId);
        Assert.Equal(2, state.LastCount);
        Assert.Equal(["route:c", "route:b", "route:a", "codex"], state.RecentAgents!.Select(r => r.AgentId).ToArray());

        // ClearRecent wipes RecentAgents while keeping LastAgentId intact.
        state = NoteSubanAgentCache.ClearRecent(state);
        Assert.Equal("liupei", state.LastAgentId);
        Assert.Empty(state.RecentAgents!);

        // SetAutoRun toggles autoRunOnPick cleanly.
        state = NoteSubanAgentCache.SetAutoRun(state, false);
        Assert.False(state.AutoRunOnPick);

        // ResolveEffectiveLast falls back to first ready catalog entry when LastAgentId is unavailable.
        var catalog = new SubanAgentDescriptor[]
        {
            new("liupei", "六辔 Agent", "辔", "5", "workbench", "Longe 工作台", "未就绪", "离线", false, "离线"),
            new("claude", "Claude Code", "CC", "0", "local", "本机已装 Agent", "本机 CLI", "就绪", true, null)
        };
        Assert.Equal("claude", NoteSubanAgentCache.ResolveEffectiveLast(state, catalog));

        // Invalid IDs are rejected.
        Assert.Throws<HostError>(() => NoteSubanAgentCache.RecordUse(state, "bad id", t0, true));
        Assert.Throws<HostError>(() => NoteSubanAgentCache.RecordUse(state, "", t0, true));
    }

    [Fact]
    public void R26_A79_GlobalAgentSettings_PersistsAcrossRestart_SeparateFromShellPreferences()
    {
        var t0 = new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var settings1 = new NoteSubanAgentSettings(home);
        settings1.Update(s => NoteSubanAgentCache.RecordUse(s, "claude", t0, incrementCount: true));
        settings1.Update(s => NoteSubanAgentCache.RecordUse(s, "codex", t0.AddMinutes(5), incrementCount: true));
        settings1.Update(s => NoteSubanAgentCache.SetAutoRun(s, false));

        // Independent additive file exists; shell-preferences-v1.json is untouched.
        Assert.True(File.Exists(Path.Combine(home, "shiye-suban-agents-v1.json")));
        Assert.False(File.Exists(Path.Combine(home, "shell-preferences-v1.json")));

        // Fresh reader simulates Host restart.
        var settings2 = new NoteSubanAgentSettings(home);
        var loaded = settings2.Read();
        Assert.Equal("codex", loaded.LastAgentId);
        Assert.Equal(1, loaded.LastCount);
        Assert.Equal(["claude", "longe"], loaded.RecentAgents!.Select(r => r.AgentId).ToArray());
        Assert.False(loaded.AutoRunOnPick);
    }

    [Fact]
    public void R25_ParseAgentOutput_StripsCodeFenceAndExtractsProfile()
    {
        var raw = "```markdown\nPROFILE: Classical\n---\n# 读书札记\n\n> 子曰学而时习之\n\n原注：此章言为学之要（亦见朱注）。\n```";
        var (profile, md) = NoteSubanService.ParseAgentOutput(raw, null);
        Assert.Equal(ReadingProfile.Classical, profile);
        Assert.StartsWith("# 读书札记", md);
        Assert.Contains("原注：", md);
    }

    [Theory]
    // Only marks were added, or the draft repeats the note title.
    [InlineData("甲乙丙。\n丁戊", "## 甲乙丙。\n\n> 丁戊", true)]
    [InlineData("甲乙丙。", "# 题目\n\n甲乙丙。", true)]
    [InlineData("床前明月光", "::: 诗\n床前明月光\n:::", true)]
    [InlineData("# 题目\n甲", "# 题目\n\n甲", true)]
    // Same length, different words. Counting characters used to call this unchanged.
    [InlineData("今天不去开会", "今天必去开会", false)]
    [InlineData("甲乙", "乙甲", false)]
    // Additions, losses and a foreign opening title.
    [InlineData("甲乙丙。", "## 核心结论\n\n甲乙丙。", false)]
    [InlineData("甲乙丙。\n丁", "甲乙丙。", false)]
    [InlineData("甲乙丙。", "# 别的题目\n\n甲乙丙。", false)]
    [InlineData("甲\n::: 重要", "甲", false)]
    [InlineData("甲，乙", "甲,乙", false)]
    public void R25_ComparesEveryCharacterNotTheCount(string source, string draft, bool exact) =>
        Assert.Equal(exact, NoteSubanService.CompareText("题目", source, draft).Exact);

    [Fact]
    public void R26_WithoutAWorkbenchNoAgentClaimsToBeReady()
    {
        // Running one needs the workbench, installed or not.
        var agents = new DeskNoteSubanExecutor(null).DescribeAgents();
        Assert.NotEmpty(agents);
        Assert.All(agents, a => { Assert.False(a.Ready); Assert.False(string.IsNullOrEmpty(a.UnavailableReason)); });
    }

    [Fact]
    public async Task A78_A79_A80_EndToEnd_OneClickSubanTypeset_GlobalCache_HansHant_AndStaleOnEdit()
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var services = new BuiltinServices(home);
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick };
        await center.StartAsync();
        await using var health = new StorageHealth(home, new HealthyVolume());
        var agentSettings = new NoteSubanAgentSettings(home);
        var stub = new StubSubanExecutor
        {
            Transform = (_, title, body) => title.Contains("古籍", StringComparison.Ordinal)
                ? $"PROFILE: Classical\n\n# {title}\n\n> {body.Split('\n')[0]}\n\n原注：此处留白见意（后世刊本略异）。"
                : $"PROFILE: ModernProse\n\n# {title}\n\n## 1.1 核心结论\n\n{body}\n\n### 思考与讨论\n\n如何让笔记既好写又好看？"
        };
        var subanService = new NoteSubanService(center, agentSettings, health, stub);
        var shiyeKey = await InstallBundledShiyeAsync(center, services);

        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            // Seed two notebooks and notes through the real Shiye worker.
            var rev = (await center.CallWorkerAsync(page, "state", Elem(new { from = 0 }))).GetProperty("revision").GetInt64();
            var b1Res = await center.CallWorkerAsync(page, "createBook", Elem(new { name = "研发随笔", revision = rev }));
            rev = b1Res.GetProperty("revision").GetInt64();
            var book1 = b1Res.GetProperty("book").GetProperty("id").GetString()!;

            var b2Res = await center.CallWorkerAsync(page, "createBook", Elem(new { name = "读书札记", revision = rev }));
            rev = b2Res.GetProperty("revision").GetInt64();
            var book2 = b2Res.GetProperty("book").GetProperty("id").GetString()!;

            var body1 = "这是一段随手写下的中文笔记，无需学习任何排版语法。";
            var n1Res = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId = book1, title = "素版笔记方案", chunk = body1, offset = 0, total = body1.Length, commit = true, revision = rev
            }));
            rev = n1Res.GetProperty("revision").GetInt64();
            var note1 = n1Res.GetProperty("note").GetProperty("id").GetString()!;

            var body2 = "子曰学而时习之不亦说乎";
            var n2Res = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId = book2, title = "古籍精读笔记", chunk = body2, offset = 0, total = body2.Length, commit = true, revision = rev
            }));
            rev = n2Res.GetProperty("revision").GetInt64();
            var note2 = n2Res.GetProperty("note").GetProperty("id").GetString()!;

            // R-25: Reading a note and reading noteSuban before typesetting triggers ZERO executor calls.
            var beforeSuban = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book1, noteId = note1, script = "hans", from = 0 }));
            Assert.False(beforeSuban.GetProperty("hasResult").GetBoolean());
            Assert.Equal(0, stub.Calls);

            // S-33 / A-78: One-click Suban typeset with chosen Agent ("claude").
            var res1 = await subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book1, note1, "claude"), CancellationToken.None);
            Assert.True(res1.Ok);
            Assert.False(res1.Stale);
            Assert.Equal(1, stub.Calls);
            Assert.Equal("claude", res1.Result.AgentId);
            Assert.Equal("Claude Code", res1.Result.AgentLabel);
            Assert.Equal("ModernProse", res1.Result.Profile);
            Assert.Contains("tb-think", res1.Result.HtmlHans);
            Assert.False(res1.Result.ExactTextPreserved); // The stub adds a heading and a question of its own.
            Assert.True(res1.Result.RenderedChars > res1.Result.SourceChars);
            Assert.Contains("核心結論", res1.Result.HtmlHant); // Real Suban Hans -> Hant conversion!
            Assert.Equal("claude", res1.AgentsState.Cache.LastAgentId);
            Assert.Equal(["longe"], res1.AgentsState.Cache.RecentAgents!.Select(r => r.AgentId).ToArray());

            // Reading Hans, Hant, and Markdown back from worker uses ZERO executor calls!
            var hansDoc = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book1, noteId = note1, script = "hans", from = 0 }));
            Assert.True(hansDoc.GetProperty("hasResult").GetBoolean());
            Assert.False(hansDoc.GetProperty("stale").GetBoolean());
            Assert.Contains("tb-think", hansDoc.GetProperty("html").GetString());

            var hantDoc = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book1, noteId = note1, script = "hant", from = 0 }));
            Assert.Contains("核心結論", hantDoc.GetProperty("html").GetString());

            var mdDoc = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book1, noteId = note1, script = "markdown", from = 0 }));
            Assert.Contains("## 1.1 核心结论", mdDoc.GetProperty("markdown").GetString());
            Assert.Equal(1, stub.Calls);

            // Book listing reflects subanState == "ready" and agent label.
            var bookList = await center.CallWorkerAsync(page, "book", Elem(new { bookId = book1, from = 0 }));
            var row1 = bookList.GetProperty("notes").EnumerateArray().First(n => n.GetProperty("id").GetString() == note1);
            Assert.Equal("ready", row1.GetProperty("subanState").GetString());
            Assert.Equal("Claude Code", row1.GetProperty("subanAgentLabel").GetString());

            // R-25 / A-80: Editing 1 character in original note preserves previous Suban output and marks it stale.
            var editedBody = body1 + "补充一字。";
            var edited = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId = book1, noteId = note1, title = "素版笔记方案", chunk = editedBody, offset = 0, total = editedBody.Length, commit = true, revision = rev
            }));
            rev = edited.GetProperty("revision").GetInt64();
            Assert.Equal("stale", edited.GetProperty("note").GetProperty("subanState").GetString());
            var staleRead = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book1, noteId = note1, script = "hans", from = 0 }));
            Assert.True(staleRead.GetProperty("hasResult").GetBoolean());
            Assert.True(staleRead.GetProperty("stale").GetBoolean());

            // S-34 / A-79: Switching to another notebook & note without passing agentId reuses global cached "claude"!
            var res2 = await subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book2, note2, null), CancellationToken.None);
            Assert.Equal("claude", res2.Result.AgentId);
            Assert.Equal("Classical", res2.Result.Profile);
            Assert.Contains("class=\"verse\"", res2.Result.HtmlHans);
            Assert.Contains("class=\"inote\"", res2.Result.HtmlHans);
            Assert.Equal(2, res2.AgentsState.Cache.LastCount);

            // Switching to "codex" updates global LRU: Last = codex, Recent = [claude, longe].
            var res3 = await subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book1, note1, "codex"), CancellationToken.None);
            Assert.Equal("codex", res3.AgentsState.Cache.LastAgentId);
            Assert.Equal(["claude", "longe"], res3.AgentsState.Cache.RecentAgents!.Select(r => r.AgentId).ToArray());

            // R-25: a second click while one is running is refused, and the note is free again afterwards.
            var transform = stub.Transform;
            stub.Transform = (_, _, body) => $"PROFILE: ModernProse\n---\n{body}";
            stub.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book2, note2, "codex"), CancellationToken.None);
            while (stub.Calls < 4) await Task.Delay(10);
            var again = await Assert.ThrowsAsync<HostError>(() =>
                subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book2, note2, "codex"), CancellationToken.None));
            Assert.Equal("SUBAN_BUSY", again.Code);
            Assert.Equal(4, stub.Calls);
            stub.Hold.SetResult();
            Assert.True((await first).Result.ExactTextPreserved);

            // Leaving the page cancels the run itself and keeps the earlier result.
            stub.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gone = new CancellationTokenSource())
            {
                var left = subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book2, note2, "claude"), gone.Token);
                gone.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
            }
            var kept = await center.CallWorkerAsync(page, "noteSuban", Elem(new { bookId = book2, noteId = note2, script = "hans", from = 0 }));
            Assert.Equal("codex", kept.GetProperty("agentId").GetString());
            Assert.Equal("codex", subanService.GetAgentsState().Cache.LastAgentId);
            stub.Hold = null;
            stub.Transform = transform;

            // Unavailable Agent fails clearly with SUBAN_AGENT_UNAVAILABLE without changing cache.
            var unavail = await Assert.ThrowsAsync<HostError>(() =>
                subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book1, note1, "pi"), CancellationToken.None));
            Assert.Equal("SUBAN_AGENT_UNAVAILABLE", unavail.Code);
            Assert.Equal("codex", subanService.GetAgentsState().Cache.LastAgentId);

            // Empty body note fails cleanly with SUBAN_NOTE_EMPTY without calling executor.
            var emptyNoteRes = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId = book1, title = "空白笔记", chunk = "", offset = 0, total = 0, commit = true, revision = rev
            }));
            var emptyNoteId = emptyNoteRes.GetProperty("note").GetProperty("id").GetString()!;
            var callsBeforeEmpty = stub.Calls;
            var emptyErr = await Assert.ThrowsAsync<HostError>(() =>
                subanService.TypesetNoteAsync(new NoteSubanTypesetInput(book1, emptyNoteId, "codex"), CancellationToken.None));
            Assert.Equal("SUBAN_NOTE_EMPTY", emptyErr.Code);
            Assert.Equal(callsBeforeEmpty, stub.Calls);
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    [Fact]
    public async Task R26_StoragePaused_RefusesPreferenceWrite()
    {
        var pausedVol = new HealthyVolume { Space = (1_000, 1_000_000_000) }; // Below 64 MB pause line
        await using var health = new StorageHealth(home, pausedVol);
        Assert.True(health.Snapshot.AdmissionPaused);

        var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, new BuiltinServices(home));
        var svc = new NoteSubanService(center, new NoteSubanAgentSettings(home), health, new StubSubanExecutor());

        var err = Assert.Throws<HostError>(() => svc.UpdatePreference(new SubanAgentPreferenceInput(SelectAgentId: "claude")));
        Assert.Equal("STORAGE_PAUSED", err.Code);
    }
}
