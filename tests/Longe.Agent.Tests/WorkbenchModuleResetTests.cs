using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// M5 #135, R-92, D-17, D-71. Verifies that switching or falling back the workbench models module
// cancels in-flight turns, requires explicit model reselection before submitting again,
// and never alters or exposes built-in provider settings or credentials.
public sealed class WorkbenchModuleResetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-m5-agent-" + Guid.NewGuid().ToString("N"));
    private const string SentinelSecret = "sk-m5-sentinel-never-expose-9f8e7d6c";

    public WorkbenchModuleResetTests()
    {
        Directory.CreateDirectory(_root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class BlockingModel(string id) : IModel
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCancelled { get; private set; }
        public ModelProfile Profile { get; } = new(id, "Blocking " + id, "https://example.invalid", false, 64000, 1024, false, Dialogue: true);
        public void Check(string session, string? task) { }
        public void Preflight(Turn turn) { }
        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Started.TrySetResult();
            using var reg = token.Register(() => WasCancelled = true);
            try
            {
                var text = await Gate.Task.WaitAsync(token);
                onText(text);
                return new Completion(text, [], new Usage(1, 1, 2));
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
        }
    }

    private DeskBinding Binding() => new(
        "ai.longe.workbench@m5test",
        _root,
        1,
        new string('a', 64),
        ["sessions@1", "agent@1", "models@1"],
        "",
        (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });

    private static JsonElement Arg(object value) => TestWire.Element(value);

    [Fact]
    public async Task R92_ModelModuleSwitchCancelsInFlightRequiresReselectAndPreservesSettings()
    {
        // Place a sentinel built-in provider config on disk (D-17: untouched across module switches).
        var settingsPath = Path.Combine(_root, "builtin-providers-sentinel.json");
        var originalSettings = JsonSerializer.Serialize(new { provider = "builtin", keyRef = SentinelSecret });
        await File.WriteAllTextAsync(settingsPath, originalSettings);

        var model = new BlockingModel("m5-model");
        var sid = Guid.NewGuid().ToString("N");
        await using var desk = new AgentDesk(Binding(), [new PracticeModel(), model], workspaceTools: false);

        desk.Invoke("create", Arg(new { session = sid }), false);
        var snap0 = desk.Invoke("snapshot", Arg(new { session = sid }), false) as JsonElement? ?? Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
        var seq0 = snap0.GetProperty("seq").GetInt64();
        var rev0 = snap0.GetProperty("revision").GetString()!;

        // Explicitly select the model (trusted UI route).
        desk.Invoke("route", Arg(new
        {
            session = sid,
            expected = seq0,
            model = model.Profile.Id,
            references = Array.Empty<long>(),
            external = false
        }), true);

        var snap1 = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
        var seq1 = snap1.GetProperty("seq").GetInt64();
        var rev1 = snap1.GetProperty("revision").GetString()!;
        Assert.False(snap1.GetProperty("modelReselectRequired").GetBoolean());

        desk.Invoke("draft", Arg(new { session = sid, version = snap1.GetProperty("draftVersion").GetInt64(), text = "测试在途作废" }), false);
        var snap2 = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));

        // Start an in-flight turn.
        var submitRes = Arg(desk.Invoke("submit", Arg(new
        {
            session = sid,
            request = Guid.NewGuid().ToString("N"),
            expected = snap2.GetProperty("seq").GetInt64(),
            draftVersion = snap2.GetProperty("draftVersion").GetInt64(),
            revision = rev1,
            model = model.Profile.Id,
            text = "测试在途作废"
        }), false));
        Assert.Equal("accepted", submitRes.GetProperty("state").GetString());
        await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch models module to an external replacement app: cancels in-flight & marks reselect required.
        desk.WorkbenchModuleChanged("longe.workbench.models@1", "taker-a-key", isOwn: false, reason: "lifecycle");
        Assert.True(desk.IsModelReselectRequired(sid));

        // Wait briefly for cancellation token to fire on the in-flight model call.
        for (var i = 0; i < 40 && !model.WasCancelled; i++) await Task.Delay(25);
        Assert.True(model.WasCancelled, "Snapshot after module switch: " + Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false)).GetRawText());
        model.Gate.TrySetResult("late-result-must-never-land");
        for (var i = 0; i < 40; i++)
        {
            var cur = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
            if (!cur.GetProperty("busy").GetBoolean()) break;
            await Task.Delay(25);
        }

        var afterCancel = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
        Assert.False(afterCancel.GetProperty("busy").GetBoolean());
        Assert.Equal("stopped", afterCancel.GetProperty("phase").GetString());
        Assert.Equal("", afterCancel.GetProperty("model").GetString());
        Assert.True(afterCancel.GetProperty("modelReselectRequired").GetBoolean());
        Assert.Equal("cancelled", afterCancel.GetProperty("resources")[0].GetProperty("completionEvidence").GetString());
        Assert.DoesNotContain("late-result-must-never-land", afterCancel.GetRawText());

        // Attempting to submit again without reselecting model is rejected with MODEL_RESELECT_REQUIRED.
        desk.Invoke("draft", Arg(new { session = sid, version = afterCancel.GetProperty("draftVersion").GetInt64(), text = "未重选发送" }), false);
        var snapDraft = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
        var err = Assert.Throws<DeskError>(() => desk.Invoke("submit", Arg(new
        {
            session = sid,
            request = Guid.NewGuid().ToString("N"),
            expected = snapDraft.GetProperty("seq").GetInt64(),
            draftVersion = snapDraft.GetProperty("draftVersion").GetInt64(),
            revision = snapDraft.GetProperty("revision").GetString()!,
            model = model.Profile.Id,
            text = "未重选发送"
        }), false));
        Assert.Equal("MODEL_RESELECT_REQUIRED", err.Code);

        // Reselecting in trusted Route clears the requirement.
        desk.Invoke("route", Arg(new
        {
            session = sid,
            expected = snapDraft.GetProperty("seq").GetInt64(),
            model = model.Profile.Id,
            references = Array.Empty<long>(),
            external = false
        }), true);
        Assert.False(desk.IsModelReselectRequired(sid));

        // Usage module switch bumps epoch without affecting model reselection or settings.
        var beforeEpoch = desk.UsageModuleEpoch;
        desk.WorkbenchModuleChanged("longe.workbench.usage@1", "usage-a-key", isOwn: false, reason: "lifecycle");
        Assert.Equal(beforeEpoch + 1, desk.UsageModuleEpoch);
        Assert.False(desk.IsModelReselectRequired(sid));

        // D-17: built-in settings sentinel file is completely untouched byte-for-byte.
        Assert.Equal(originalSettings, await File.ReadAllTextAsync(settingsPath));
    }

    // The task board starts sessions by itself, so its saved destination must be chosen again too.
    [Fact]
    public async Task R92_ModelModuleSwitchWithdrawsTheTaskBoardAuthorization()
    {
        await using var desk = new AgentDesk(Binding(), [new PracticeModel()], workspaceTools: false);
        JsonElement Board(object input, string action = "taskBoard") =>
            Arg(desk.Invoke(action, Arg(input), action == "taskBoardAuth"));
        long Rev(JsonElement board) => board.GetProperty("boardRevision").GetInt64();
        var board = Board(new { expectedBoardRevision = 0, modelId = "practice", accessMode = "plan" }, "taskBoardAuth");
        Assert.True(board.GetProperty("auth").GetProperty("configuredByOwner").GetBoolean());

        desk.WorkbenchModuleChanged("longe.workbench.usage@1", "usage-key", isOwn: false, reason: "lifecycle");
        Assert.True(Board(new { action = "snapshot" }).GetProperty("auth").GetProperty("configuredByOwner").GetBoolean());

        desk.WorkbenchModuleChanged("longe.workbench.models@1", "taker-key", isOwn: false, reason: "lifecycle");
        board = Board(new { action = "snapshot" });
        Assert.False(board.GetProperty("auth").GetProperty("configuredByOwner").GetBoolean());
        // Host R-99 (#380): untrusted workbench taskBoard mutations are denied; Host-owned ActiveTaskBoard creates/starts cards.
        Assert.Equal("DENIED", Assert.Throws<DeskError>(() =>
            Board(new { action = "createCard", expectedBoardRevision = Rev(board), title = "等重新选择模型" })).Code);
        var created = desk.ActiveTaskBoard.CreateCard(Rev(board), "等重新选择模型", owner: TaskBoardCardOwner.Agent);
        var card = created.Cards[0];
        Assert.Equal(TaskBoardColumn.Todo, card.Column);
        var refused = Assert.Throws<DeskError>(() => desk.ActiveTaskBoard.StartCard(created.BoardRevision, card.Id, card.Revision));
        Assert.Equal("PREAUTH_REQUIRED", refused.Code);
    }

    [Fact]
    public async Task R92_IdleSessionPersistsModelResetAcrossReload()
    {
        var model = new BlockingModel("m5-model");
        var sid = Guid.NewGuid().ToString("N");
        await using (var desk = new AgentDesk(Binding(), [new PracticeModel(), model], workspaceTools: false))
        {
            desk.Invoke("create", Arg(new { session = sid }), false);
            var snap0 = Arg(desk.Invoke("snapshot", Arg(new { session = sid }), false));
            desk.Invoke("route", Arg(new
            {
                session = sid,
                expected = snap0.GetProperty("seq").GetInt64(),
                model = model.Profile.Id,
                references = Array.Empty<long>(),
                external = false
            }), true);

            // Switch module while idle: persists route reset with MODULE_CHANGED code.
            desk.WorkbenchModuleChanged("longe.workbench.models@1", null, isOwn: true, reason: "revoked");
            Assert.True(desk.IsModelReselectRequired(sid));
        }

        // Reload a fresh AgentDesk from the same store: session still requires explicit reselection.
        await using (var reloaded = new AgentDesk(Binding(), [new PracticeModel(), model], workspaceTools: false))
        {
            Assert.True(reloaded.IsModelReselectRequired(sid));
        }
    }
}
