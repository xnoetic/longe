using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-50, R-51, R-53 (D-101). Replay Formal.LocalAgent: <c>judge</c> and <c>start</c> on the shipped
/// LocalAgentRules, and <c>flow</c> on a real AgentDesk with its journal, where stand-in programs show who answered.</summary>
public sealed class LocalAgentFormalVectorTests(LocalAgentFormalVectorTests.Programs programs)
    : IClassFixture<LocalAgentFormalVectorTests.Programs>
{
    private const string FileName = "local-agent-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "judge":
                var seat = v.GetString("seat") is "own" ? null : v.GetString("seat");
                Assert.Equal(v.GetString("expected"), LocalAgentRules.Judge(seat, v.GetNullableString("consent"),
                    v.GetNullableString("named"), v.GetBoolean("write"), v.GetBoolean("skill"), v.GetBoolean("rules"),
                    v.GetBoolean("plan"), _ => !v.GetBoolean("away"), _ => !v.GetBoolean("missing")) ?? seat ?? "own");
                break;
            case "start":
                var opened = LocalAgentRules.Open(v.GetNullableString("steward"), v.GetNullableString("nod"),
                    v.GetNullableString("named"), _ => !v.GetBoolean("away"));
                Assert.Equal(v.GetString("expected"), opened.Refused ?? opened.Seat ?? "own");
                break;
            case "flow":
                await using (var stage = new Stage(programs.Folder))
                {
                    var seen = new List<string>();
                    foreach (var e in v.Get("events").EnumerateArray()) seen.Add(await stage.Do(e));
                    seen.Add(stage.End());
                    Assert.Equal(v.Get("expected").EnumerateArray().Select(x => x.GetString()), seen);
                }
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(new[] { "judge", "start", "flow" }, FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());

    // The three programs, replaced by scripts that answer with their own name. Written once: the system looks at each
    // new program before its first start, and that takes longer than everything else here.
    public sealed class Programs : IDisposable
    {
        internal string Folder { get; } = Directory.CreateTempSubdirectory("longe-stand-ins-").FullName;
        public Programs()
        {
            Write("codex", """{"type":"item.completed","item":{"type":"agent_message","text":"codex"}}""");
            Write("claude", """{"type":"result","is_error":false,"result":"claude"}""");
            Write("pi", """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"pi"}]}}""");
        }
        private void Write(string name, string line)
        {
            var path = Path.Combine(Folder, name);
            File.WriteAllText(path, "#!/bin/sh\ncat >/dev/null\necho '" + line + "'\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)0b111_000_000);
        }
        public void Dispose() => Directory.Delete(Folder, true);
    }

    private sealed class Own : IModel
    {
        public ModelProfile Profile { get; } = new("own-test", "测试模型", "本机", false, 65536, 4096, false, 48 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token) =>
            Task.FromResult(new Completion("own", [], new(1, 1)));
    }

    // One desk with its store on disk.
    private sealed class Stage : IAsyncDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("longe-local-agent-").FullName, programs;
        private readonly DeskBinding app;
        private AgentDesk desk;
        private string? session, steward;
        private string[] away = [], missing = [];

        internal Stage(string programs)
        {
            this.programs = programs;
            app = new("signed@owner", Path.Combine(root, "journal"), 1, "bundle", ["sessions@1", "agent@1", "materials@1",
                "documents@1", "models@1"], "doc-v1", (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
            { Steward = () => steward };
            desk = Open();
        }

        private AgentDesk Open() => new(app, [new Own(), ..LocalAgents.All.Select(k => new LocalAgent(k,
            () => LocalAgents.All.Where(x => !away.Contains(x.Id)).Select(x => x.Package).ToArray(),
            program => missing.Contains(program) ? null : Path.Combine(programs, program)))]);

        private JsonElement Call(string operation, object input, bool owner = false) =>
            (JsonElement)desk.Invoke(operation, JsonSerializer.SerializeToElement(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);
        private JsonElement Now => Call("snapshot", new { session });
        private static string? Name(JsonElement e, string field) => e.GetProperty(field).GetString();
        private static string[] Names(JsonElement e, string field) =>
            [..e.GetProperty(field).EnumerateArray().Select(x => x.GetString()!)];

        private string Seat() => session == null ? "own" : Name(Now, "agent") is "longe" or "liupei" ? "own" : Name(Now, "agent")!;

        private static string Try(Action act)
        {
            try { act(); return "done"; }
            catch (DeskError e) when (e.Code is "DENIED" or "NO_ROUTE") { return "refused"; }
        }

        internal async Task<string> Do(JsonElement e)
        {
            var owner = e.TryGetProperty("who", out var who) && who.GetString() == "owner";
            switch (Name(e, "do"))
            {
                case "choose":
                    // Replays the exact production steward rule called by ShellSettings.Apply (R-53).
                    var (nextSteward, chooseRefused) = LocalAgentRules.Choose(steward, owner,
                        e.GetProperty("confirmed").GetBoolean(), Name(e, "agent"));
                    if (chooseRefused != null) return "refused";
                    steward = nextSteward;
                    return "done";
                case "nod":
                    return Try(() => Call("nod", new { agent = Name(e, "agent") }, owner));
                case "start":
                    away = Names(e, "away");
                    var id = Wire.Id();
                    try { Call("create", new { session = id, agent = Name(e, "named") }); }
                    catch (DeskError x) { return "start:" + x.Code; }
                    session = id;
                    return "start:" + Seat();
                case "hand":
                    return Try(() => Route(LocalAgents.Prefix + Name(e, "agent"), owner, e.GetProperty("confirmed").GetBoolean()));
                case "back":
                    Call("organize", new { session, expected = Now.GetProperty("seq").GetInt64(), action = "agent", text = "longe" });
                    return "done";
                case "lapse":
                    await desk.DisposeAsync();
                    desk = Open();
                    return "done";
                case "send":
                    away = Names(e, "away");
                    missing = Names(e, "missing");
                    // R-8. Longe's own agent needs a model the owner picked. That is not what this model is about.
                    if (Seat() == "own" && Name(Now, "model") != "own-test") Route("own-test", true, false);
                    return "turn:" + await Send(e);
                default: throw new InvalidDataException("Unknown event.");
            }
        }

        private void Route(string model, bool owner, bool external) => Call("route",
            new { session, expected = Now.GetProperty("seq").GetInt64(), model, references = Array.Empty<long>(), external }, owner);

        private async Task<string> Send(JsonElement e)
        {
            Call("draft", new { session, version = Now.GetProperty("draftVersion").GetInt64(), text = "看一眼" });
            var s = Now;
            bool Wants(string what) => e.GetProperty(what).GetBoolean();
            try
            {
                Call("submit", new Submission(session!, Wire.Id(), s.GetProperty("seq").GetInt64(), s.GetProperty("draftVersion").GetInt64(),
                    Name(s, "revision")!, Name(s, "model")!, "看一眼", Wants("write"),
                    Skill: Wants("skill") ? new("any", "any", "any") : null,
                    Method: Wants("rules") ? DependencyKernel.Id : null, Executor: Name(e, "named"),
                    ContinuePlanSeq: Wants("plan") ? 1 : null));
            }
            catch (DeskError x) { return x.Code; }
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Now.GetProperty("busy").GetBoolean()) await Task.Delay(5, stop.Token);
            return Now.GetProperty("history").EnumerateArray().Select(x => x.GetProperty("item"))
                .Last(x => Name(x, "kind") is "answer" or "failed").GetProperty("text").GetString()!;
        }

        internal string End() => $"end:{Seat()}|{(session != null && Now.GetProperty("authorized").GetBoolean() ? Seat() : "none")}|{steward ?? "none"}";

        public async ValueTask DisposeAsync()
        {
            await desk.DisposeAsync();
            Directory.Delete(root, true);
        }
    }
}
