using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;
using Xunit;
using static Longe.Agent.Tests.LoopbackGo;

namespace Longe.Agent.Tests;

/// <summary>
/// Targeted regression tests for explicit state machines across Conversation, AnthropicMessagesWire,
/// ChatCompletionsWire, GoLedger, GoClient, LiupeiCase, and UsageService.
/// </summary>
public sealed class StateMachineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("longe-agent-sm-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static Entry Frame(long seq, Note note) =>
        new(seq, DateTimeOffset.UnixEpoch.AddSeconds(seq), note);

    private static Conversation ConversationWithTurn(out string taskId)
    {
        var c = new Conversation(Wire.Id());
        c.Apply(Frame(1, new("created", Model: "practice")), "h1");
        taskId = Wire.Id();
        c.Apply(Frame(2, new("accepted", "hello", Task: taskId, Phase: JobState.Accepted, Request: Wire.Id())), "h2");
        return c;
    }

    [Fact]
    public void Conversation_Validate_RejectsIllegalPhaseTransitions()
    {
        // Terminal -> Running resurrection is rejected.
        var c1 = ConversationWithTurn(out var t1);
        c1.Apply(Frame(3, new("running", Task: t1, Phase: JobState.Running)), "h3");
        c1.Apply(Frame(4, new("answer", "ok", Task: t1, Phase: JobState.Completed)), "h4");
        Assert.Equal("HISTORY_BROKEN",
            Assert.Throws<DeskError>(() => c1.Apply(Frame(5, new("running", Task: t1, Phase: JobState.Running)), "h5")).Code);

        // Stopping -> Completed is rejected (only Stopped or Interrupted are legal from Stopping).
        var c2 = ConversationWithTurn(out var t2);
        c2.Apply(Frame(3, new("running", Task: t2, Phase: JobState.Running)), "h3");
        c2.Apply(Frame(4, new("stopping", Task: t2, Phase: JobState.Stopping)), "h4");
        Assert.Equal("HISTORY_BROKEN",
            Assert.Throws<DeskError>(() => c2.Apply(Frame(5, new("answer", "late", Task: t2, Phase: JobState.Completed)), "h5")).Code);

        // Waiting -> Completed is rejected directly (must resume Running or decline/stop/fail).
        var c3 = ConversationWithTurn(out var t3);
        c3.Apply(Frame(3, new("running", Task: t3, Phase: JobState.Running)), "h3");
        c3.Apply(Frame(4, new("plan", "draft", Task: t3, Phase: JobState.Waiting)), "h4");
        Assert.Equal("HISTORY_BROKEN",
            Assert.Throws<DeskError>(() => c3.Apply(Frame(5, new("answer", "skip", Task: t3, Phase: JobState.Completed)), "h5")).Code);

        // Running -> Declined is rejected (Declined is only reachable from Waiting).
        var c4 = ConversationWithTurn(out var t4);
        c4.Apply(Frame(3, new("running", Task: t4, Phase: JobState.Running)), "h3");
        Assert.Equal("HISTORY_BROKEN",
            Assert.Throws<DeskError>(() => c4.Apply(Frame(4, new("declined", Task: t4, Phase: JobState.Declined)), "h4")).Code);

        // Running -> Running self-transition is rejected.
        var c5 = ConversationWithTurn(out var t5);
        c5.Apply(Frame(3, new("running", Task: t5, Phase: JobState.Running)), "h3");
        Assert.Equal("HISTORY_BROKEN",
            Assert.Throws<DeskError>(() => c5.Apply(Frame(4, new("running", Task: t5, Phase: JobState.Running)), "h4")).Code);
    }

    [Fact]
    public async Task AnthropicMessagesWire_EnforcesStreamAndBlockStateMachine()
    {
        static async Task<ModelError> ExpectBadStream(string sse)
        {
            await using var body = new MemoryStream(Wire.Utf8.GetBytes(sse));
            return await Assert.ThrowsAsync<ModelError>(() => AnthropicMessagesWire.ReadAsync(body, _ => { }, default));
        }

        // content_block_start before message_start
        var e1 = await ExpectBadStream(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n");
        Assert.Equal("BAD_STREAM", e1.Code);

        // duplicate message_start
        var e2 = await ExpectBadStream(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n" +
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n");
        Assert.Equal("BAD_STREAM", e2.Code);

        // content_block_delta after content_block_stop
        var e3 = await ExpectBadStream(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"hi\"}}\n\n" +
            "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"late\"}}\n\n");
        Assert.Equal("BAD_STREAM", e3.Code);

        // input_json_delta sent to a text block (block kind mismatch)
        var e4 = await ExpectBadStream(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}\n\n");
        Assert.Equal("BAD_STREAM", e4.Code);

        // text_delta sent to a tool_use block (block kind mismatch)
        var e5 = await ExpectBadStream(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"read_file\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"oops\"}}\n\n");
        Assert.Equal("BAD_STREAM", e5.Code);
    }

    [Fact]
    public async Task ChatCompletionsWire_KeepsWhatFollowsFinishAndMergesIndexlessIdThenName()
    {
        // Some compatible services repeat finish_reason on every chunk. The reply ends with the stream.
        var afterStop =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"late\"}}]}\n\n" +
            "data: [DONE]\n\n";
        await using (var body = new MemoryStream(Wire.Utf8.GetBytes(afterStop)))
        Assert.Equal("oklate", (await ChatCompletionsWire.ReadAsync(body, _ => { }, default)).Text);

        // Indexless tool_call header (id only), followed by name fragment, followed by arguments fragment -> 1 call.
        var indexless =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"id\":\"call_abc\"}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"function\":{\"name\":\"read_file\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"function\":{\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\n" +
            "data: [DONE]\n\n";
        await using (var body = new MemoryStream(Wire.Utf8.GetBytes(indexless)))
        {
            var completion = await ChatCompletionsWire.ReadAsync(body, _ => { }, default);
            var call = Assert.Single(completion.Calls);
            Assert.Equal("call_abc", call.Id);
            Assert.Equal("read_file", call.Name);
            Assert.Equal("{\"path\":\"a.txt\"}", call.Arguments);
        }
    }

    [Fact]
    public void GoLedger_CloseAtReserve_ClosesLegacyBlockedRow()
    {
        var dir = Path.Combine(_root, "ledger");
        Directory.CreateDirectory(dir);
        const string owner = "owner-ledger-test";
        var row = new Charge("c1", "j1", "normal", GoClient.First, "go", "s1",
            100, 50, 0.01m, 0.25m, State: "blocked", ReservedAt: DateTimeOffset.UnixEpoch);
        var data = new Charging(1, owner, [row]);
        var payload = new { data, digest = TestWire.Digest(data) };
        Wire.Write(Path.Combine(dir, "meter.json"), JsonSerializer.SerializeToUtf8Bytes(payload, TestWire.Json));

        var ledger = new GoLedger(dir, owner, TimeProvider.System);
        Assert.Equal("UNSETTLED", Assert.Throws<DeskError>(() => ledger.RequireSettled()).Code);

        ledger.CloseAtReserve(1);
        ledger.RequireSettled();
    }

    [Fact]
    public async Task GoClient_PreValidationFailurePreservesVerifiedState()
    {
        await using var server = new LoopbackGo();
        await using var t = new TestSession();
        var secret = new FixtureSecret();
        await t.Desk.DisposeAsync();
        var client = new GoClient(t.App, secret, server.Endpoint);
        t.Desk = new AgentDesk(t.App, [new PracticeModel(), .. client.Models()], connections: client);

        t.Call("credential", new { action = "save", secret = server.Expected }, true);
        t.Call("credential", new { action = "check", session = t.Id, plan = "go", balanceOff = true }, true);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonElement status;
        do
        {
            await Task.Delay(8, limit.Token);
            status = t.Call("connection", new { }, true);
        } while (status.GetProperty("status").GetString() == "checking");
        Assert.Equal("verified", status.GetProperty("status").GetString());

        // Invalid pre-check arguments (balanceOff=false) must fail before mutating verified state.
        Assert.Throws<DeskError>(() => t.Call("credential", new { action = "check", session = t.Id, plan = "go", balanceOff = false }, true));
        var after = t.Call("connection", new { }, true);
        Assert.Equal("verified", after.GetProperty("status").GetString());
        // The check itself is kept, not only its name: approving still works.
        Assert.Equal("go", after.GetProperty("plan").GetString());
        Assert.NotEqual(JsonValueKind.Null, after.GetProperty("windows").ValueKind);
        t.Call("credential", new { action = "arm", session = t.Id, plan = "go", balanceOff = true, confirmed = true, cap = .5m,
            model = GoClient.First, stage = "normal", rechecked = true }, true);
        Assert.Equal(GoClient.First, t.Call("connection", new { }, true).GetProperty("armed").GetString());
    }

    [Fact]
    public void LiupeiCase_WithdrawPreservesNonFactsConfirmedBumpsVersionAndStaleConvergedDelivers()
    {
        const string file = "docs/rules.md";
        var lines = new[] { new LiupeiProbeLine(file, 1, "rule alpha"), new LiupeiProbeLine(file, 2, "rule beta") };
        var probe = new LiupeiProbe("p1", ProjectTools.ReadFile, file, null, null, lines,
            new Dictionary<string, string> { [file] = "d1" }, lines.Length, true);

        // 1. Confirmed bumps Version for relations and explanations.
        var c = new LiupeiCase { ProjectBound = true };
        c.Stage(new(
            Factors: [new("f1", "因素一"), new("f2", "因素二")],
            Explanations: [new("e1", "解释一"), new("e2", "解释二")],
            Relations: [new("r1", "f1", LiupeiCase.Goal, "hinders", "因素一妨碍目标")]));
        var v0 = c.Version;
        c.Confirmed("r1", true);
        Assert.True(c.Version > v0);
        var v1 = c.Version;
        c.Confirmed("e1", true);
        Assert.True(c.Version > v1);

        // 2. A changed file never turns a refuted relation back into a hypothesis.
        var c2 = new LiupeiCase { ProjectBound = true };
        c2.Record(probe);
        var staged = c2.Stage(new(
            Factors: [new("f1", "因素一")],
            Quotes: [new("q1", "p1", "rule alpha")],
            Relations: [new("r1", "f1", LiupeiCase.Goal, "hinders", "主张", Quotes: ["q1"])],
            ColdRead: [new("r1", ["q1"])]));
        var job = Assert.Single(staged.ColdReads);
        c2.ColdReadAnswered(job, LiupeiColdAnswer.Fails);
        Assert.Equal("refuted", c2.Relations.Single(r => r.Id == "r1").Status);
        c2.CheckToday(_ => "d2");
        var afterWithdraw = c2.Relations.Single(r => r.Id == "r1");
        Assert.Equal("refuted", afterWithdraw.Status);
        Assert.True(afterWithdraw.ColdReadUsed);

        // 3. Stale files + exhausted exploration budget (Converged) returns Deliver instead of deadlocking on Reread.
        var c3 = new LiupeiCase { ProjectBound = true };
        c3.Stage(new(
            Factors: [new("f1", "因素一")],
            Covenant: new("核对规则", file, ["只读"], ["给出结论"], ["不改文件"], 3, null)));
        c3.Accept();
        // With budget=3, reserve=2 -> exploration budget is 1 probe.
        Assert.True(c3.ClaimProbe());
        c3.Record(probe);
        Assert.False(c3.ExploreAllowed);
        c3.CheckToday(_ => "d2");
        var (next, _, _) = c3.Compute();
        Assert.Equal(LiupeiMove.Deliver, next.Move);
        Assert.Equal([file], next.Files!);
    }

    private sealed class StaticVault : IDeviceSecret
    {
        private readonly ConcurrentDictionary<string, byte[]> _store;
        private readonly string _id;
        internal StaticVault(ConcurrentDictionary<string, byte[]> store, string id) { _store = store; _id = id; }
        public bool Available => true;
        public void Save(byte[] value) => _store[_id] = [.. value];
        public byte[] Resolve() => _store.TryGetValue(_id, out var d) ? [.. d] : throw new DeskError("NO_CREDENTIAL");
        public void Clear() => _store.TryRemove(_id, out _);
    }

    private sealed class ScriptedUsageProvider : IUsageProvider
    {
        public Func<UsageAccount, IReadOnlyDictionary<string, string>, CancellationToken, ValueTask<UsageReading>>? Handler { get; set; }
        public UsageProviderDefinition Definition { get; } = new(
            "test", "Test", "Test provider", [new("token", "Token", "Help")], "https://example.test/usage");
        public ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default)
            => Handler!(account, credentials, cancellation);
    }

    private sealed class SingleCatalog(IUsageProvider provider) : IUsageProviderCatalog
    {
        public IReadOnlyList<IUsageProvider> Providers { get; } = [provider];
    }

    [Fact]
    public async Task UsageService_MetadataEditAndReEnablePreserveErrorStatusConsistency()
    {
        var secrets = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var provider = new ScriptedUsageProvider
        {
            Handler = (_, _, _) => throw new UsageException("auth", "凭据失效")
        };
        var binding = new DeskBinding("ai.longe.workbench@sm", _root, 1, new string('b', 64),
            ["sessions@1", "agent@1", "models@1"], "", (action, _) => { action(); return Task.CompletedTask; });
        await using var service = new UsageService(binding, null, id => new StaticVault(secrets, id), new SingleCatalog(provider));

        var created = await service.SaveAsync(new("test", "原名", Credentials: new Dictionary<string, string> { ["token"] = "tok-1" }));
        await service.RefreshAsync(created.Id);
        var afterAuthFail = Assert.Single((await service.ReadAsync()).Accounts);
        Assert.Equal("auth", afterAuthFail.Status);

        // Metadata-only rename must keep "auth" status rather than resetting to "never" or "ok".
        var renamed = await service.SaveAsync(new("test", "新名", Enabled: true), created.Id, created.Revision);
        var afterRename = Assert.Single((await service.ReadAsync()).Accounts);
        Assert.Equal("auth", afterRename.Status);
        Assert.Equal("auth", afterRename.ErrorCode);

        // Pause -> Resume transitions "paused" back to consistent "auth" status.
        var paused = await service.SaveAsync(new("test", "新名", Enabled: false), created.Id, renamed.Revision);
        Assert.Equal("paused", Assert.Single((await service.ReadAsync()).Accounts).Status);
        await service.SaveAsync(new("test", "新名", Enabled: true), created.Id, paused.Revision);
        Assert.Equal("auth", Assert.Single((await service.ReadAsync()).Accounts).Status);
    }
}
