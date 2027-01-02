using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;

namespace Longe.Agent.Tests;

// #224 & #227 integration tests on real desktop AgentDesk, ContextView, ActiveWorkSidecar,
// Journal, ProviderHub, AnthropicMessagesWire, and ChatCompletionsWire.
public sealed class M2RobustnessTests
{
    private sealed class CapturingModel : IModel
    {
        internal int Window = 100_000;
        internal readonly List<Turn> Turns = [];
        public ModelProfile Profile => new("practice", "cap", "local", false, Window, 512, true, Window - 512);
        public Task<Completion> BeginAsync(Turn input, Action<string> display, CancellationToken token)
        {
            Turns.Add(input);
            return Task.FromResult(new Completion("ok " + input.Question[..Math.Min(4, input.Question.Length)], [], new(12, 8)));
        }
    }

    private sealed class SwitchableStorageGate : IStorageGate
    {
        internal bool Paused;
        public bool AllowsRequest => !Paused;
        public bool AllowsAutomatic => !Paused;
        public bool AllowsChange => !Paused;
        public bool Report(Exception error, string domain) => Paused;
    }

    [Fact]
    public void Issue224_ShortSessionEmptyFoldingAvoidsFalseNoSaving()
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch, n), Wire.Id());
        Add(new("created"));
        Add(new("accepted", "Task branch: feat/short " + new string('a', 180), Request: Wire.Id()));
        Add(new("answer", "Working " + new string('b', 180)));
        Add(new("accepted", "Status?", Request: Wire.Id()));
        Add(new("answer", "Almost done"));
        Add(new("accepted", "Latest question", Request: Wire.Id()));
        Add(new("answer", "Latest answer"));

        var rows = ContextView.Authorized(s, 0, []);
        var condensed = ContextView.Compact(s, rows);
        Assert.True(condensed.After < condensed.Before);
        Assert.Contains("## Active work", condensed.Text);
        Assert.DoesNotContain("### Waiting on", condensed.Text);
        Assert.DoesNotContain("### Promised, not yet delivered", condensed.Text);
    }

    [Fact]
    public void Issue224_SidecarRevokeForkErasedAndExcludedKindsZeroResurrection()
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch, n), Wire.Id());
        Add(new("created"));
        Add(new("accepted", "OLD_REVOKED branch: feat/revoked " + new string('x', 200), Request: Wire.Id()));
        Add(new("answer", "old answer " + new string('y', 200)));
        Add(new("revoke"));
        Add(new("accepted", "NEW_TASK branch: feat/clean " + new string('z', 200), Request: Wire.Id(),
            Attachments: [new("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "secret.txt", "text/plain", 10, Wire.Hash([1]))]));
        Add(new("erased", "removed", Attachments: [new("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "secret.txt", "text/plain", 10, Wire.Hash([1]))]));
        Add(new("answer", "clean answer " + new string('w', 200)));
        Add(new("coldReviewResult", "COLD_REVIEW_LEAK branch: feat/cr-leak"));
        Add(new("coldReviewTriage", "TRIAGE_LEAK"));
        Add(new("deviationAttribution", "DEVIATION_LEAK"));
        Add(new("normsCheckupResult", "NORMS_LEAK"));
        Add(new("coldRead", "LIUPEI_COLD_READ_LEAK"));
        Add(new("accepted", "follow up 1 " + new string('m', 120), Request: Wire.Id()));
        Add(new("answer", "reply 1 " + new string('n', 120)));
        Add(new("accepted", "latest user", Request: Wire.Id()));
        Add(new("answer", "latest reply"));

        var staleSidecar = new ActiveWorkSnapshot(
            ThroughSeq: 99,
            RedactedThroughSeq: 0,
            OriginalRequest: new("OLD_REVOKED", 2),
            Done: [], InProgress: [], NotDone: [new("FUTURE_FORK_LEAK", 99)],
            PromisedNotDelivered: [], WaitingOn: [], FirstNextAction: null,
            HardFacts: [new("branch: feat/revoked", 2), new("branch: feat/erased-att", 5, ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"])]);

        var rows = ContextView.Authorized(s, 0, []);
        var condensed = ContextView.Compact(s, rows, previousSidecar: staleSidecar);
        Assert.DoesNotContain("OLD_REVOKED", condensed.Text);
        Assert.DoesNotContain("feat/revoked", condensed.Text);
        Assert.DoesNotContain("FUTURE_FORK_LEAK", condensed.Text);
        Assert.DoesNotContain("feat/erased-att", condensed.Text);
        Assert.DoesNotContain("COLD_REVIEW_LEAK", condensed.Text);
        Assert.DoesNotContain("TRIAGE_LEAK", condensed.Text);
        Assert.DoesNotContain("DEVIATION_LEAK", condensed.Text);
        Assert.DoesNotContain("NORMS_LEAK", condensed.Text);
        Assert.DoesNotContain("LIUPEI_COLD_READ_LEAK", condensed.Text);
        Assert.Contains("feat/clean", condensed.Text);
    }

    [Fact]
    public void Issue224_StoragePausedSkipsSidecarWriteAndDeleteSessionRemovesCompanion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "longe-aw-" + Wire.Id());
        Directory.CreateDirectory(dir);
        try
        {
            var sid = Wire.Id();
            var gate = new SwitchableStorageGate { Paused = true };
            var snap = ActiveWorkSnapshot.Empty(5, 0) with { OriginalRequest = new("hello", 2) };
            Assert.False(ActiveWorkSidecar.TrySave(dir, sid, snap, gate));
            Assert.False(File.Exists(ActiveWorkSidecar.PathFor(dir, sid)));

            gate.Paused = false;
            Assert.True(ActiveWorkSidecar.TrySave(dir, sid, snap, gate));
            Assert.True(File.Exists(ActiveWorkSidecar.PathFor(dir, sid)));
            Assert.True(ActiveWorkSidecar.IsCompanionFile(ActiveWorkSidecar.FileName(sid)));

            using (var journal = new Journal(dir, "owner", TimeProvider.System))
            {
                journal.Append(journal.Create(sid), new Note("archive"));
                var offline = AgentDesk.InspectStoreOffline(dir, ["owner"]);
                var live = Assert.Single(offline.Sessions);
                Assert.Contains(ActiveWorkSidecar.FileName(sid), live.CompanionFiles ?? []);
                journal.DeleteSession(sid);
            }
            Assert.False(File.Exists(ActiveWorkSidecar.PathFor(dir, sid)));
            Assert.False(File.Exists(Path.Combine(dir, sid + ".events")));
            Assert.False(File.Exists(Path.Combine(dir, sid + ".head")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Issue224_AdmissionAndIdleManualCompactionNeverHijackNewTopic()
    {
        var model = new CapturingModel();
        await using var t = new TestSession([model]);
        for (int i = 0; i < 6; i++)
        {
            t.Send($"step-{i} " + new string('a', 900));
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        }

        // Idle manual compress -> next turn with new topic must NOT inject continuation hint.
        var manualSeq = t.Seq;
        t.Call("compress", new SessionVersion(t.Id, manualSeq));
        t.Send("Brand new unrelated topic");
        Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        Assert.DoesNotContain(model.Turns[^1].Messages, m => m.Content.Contains("不要重新开始已完成步骤", StringComparison.Ordinal));

        // Add more bulky messages, then shrink window so Prepare() auto-compacts.
        for (int i = 0; i < 5; i++)
        {
            t.Send($"bulk-{i} " + new string('b', 900));
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        }
        model.Window = 6000;
        var previousSummaries=t.Notes("summary").Count();
        t.Send("New topic after automatic compaction");
        Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        Assert.True(t.Notes("summary").Count() > previousSummaries);
        Assert.DoesNotContain(model.Turns[^1].Messages, m => m.Role == "system" && m.Content.Contains("不要重新开始已完成步骤", StringComparison.Ordinal));
        // Continuation hint MUST NEVER enter the Journal or snapshot history.
        Assert.DoesNotContain("不要重新开始已完成步骤", t.Snapshot().GetRawText());
    }

    [Fact]
    public void Issue224_AHandoffDoesNotSendUnselectedTasksOrCacheRowsWithinTheSequenceRange()
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch, n), Wire.Id());
        var hidden=Wire.Id();
        Add(new("created"));
        Add(new("accepted", "HIDDEN", hidden, JobState.Accepted, Request: Wire.Id()));
        Add(new("running", Task:hidden, Phase:JobState.Running));
        Add(new("tool", "hidden", hidden, Step:"step", Todos:[new("HIDDEN_TODO","pending")]));
        Add(new("toolResult", "hidden", hidden, Step:"step"));
        Add(new("answer", "HIDDEN_RESULT", hidden, JobState.Completed));
        for (var i=0;i<4;i++)
        {
            Add(new("accepted", "selected " + i + new string('a', 800), Request: Wire.Id()));
            Add(new("answer", "answer " + i + new string('b', 800)));
        }
        var rows=ContextView.Authorized(s, s.Seq, [7,8,9,10,11,12,13,14]);
        var stale=ActiveWorkSnapshot.Empty(8) with
        {
            OriginalRequest = new("HIDDEN",2),
            HardFacts = [new("branch: feat/hidden", 7)]
        };
        var actual=ContextView.Compact(s,rows,previousSidecar:stale,authorizedAfter:s.Seq);
        Assert.DoesNotContain("HIDDEN",actual.Text);
        Assert.DoesNotContain("feat/hidden",actual.Text);
        Assert.NotNull(actual.ActiveWork?.OriginalRequest);
        Assert.StartsWith("selected 0",actual.ActiveWork!.OriginalRequest!.Text);
    }

    [Fact]
    public async Task Issue224_IncognitoNeverWritesAnActiveWorkCache()
    {
        var model = new CapturingModel();
        await using var t = new TestSession([model]);
        t.Id = Wire.Id();
        t.Call("create", new {session=t.Id,tutorial=true,incognito=true});
        for (var i=0;i<4;i++)
        {
            t.Send("task " + i + new string('a', 900));
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        }
        t.Call("compress",new SessionVersion(t.Id,t.Seq));
        Assert.Single(t.Notes("summary"));
        Assert.False(File.Exists(ActiveWorkSidecar.PathFor(t.Store,t.Id)));
    }

    [Fact]
    public async Task Issue227_WireOutputsCacheControlBreakpointsAndStripsOnFallback()
    {
        var s = ProviderSettings.Parse(Wire.Utf8.GetBytes(TestWire.Text(new
        {
            version = 1,
            providers = new Dictionary<string, object>
            {
                ["anthropic"] = new { },
                ["gw"] = new { kind = "openai-compatible", baseURL = "https://g.example/v1", models = new object[] { new { id = "m1" } } }
            }
        })));
        var turn = new Turn(Wire.Id(), Wire.Id(), "1/1/x", Stage.Answer, "hi",
            [new("system", "fixed policy"), new("user", "memory snapshot", CacheBreakpoint: true), new("user", "hi")],
            [], null, []);

        var anthProfile = s.Profiles["anthropic"];
        var anthModel = ModelCatalog.Resolve(anthProfile, "claude-sonnet-4-5")!;
        using var anthOn = JsonDocument.Parse(AnthropicMessagesWire.Serialize(
            new WireCall(anthProfile, anthModel, "claude-sonnet-4-5", anthProfile.ResolveCompat("claude-sonnet-4-5"), null, 1024, true), turn));
        Assert.Equal(JsonValueKind.Array, anthOn.RootElement.GetProperty("system").ValueKind);
        Assert.Equal("ephemeral", anthOn.RootElement.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());

        using var anthOff = JsonDocument.Parse(AnthropicMessagesWire.Serialize(
            new WireCall(anthProfile, anthModel, "claude-sonnet-4-5", anthProfile.ResolveCompat("claude-sonnet-4-5"), null, 1024, false), turn));
        Assert.Equal(JsonValueKind.String, anthOff.RootElement.GetProperty("system").ValueKind);
        Assert.DoesNotContain("cache_control", anthOff.RootElement.GetRawText());

        var gwProfile = s.Profiles["gw"];
        var gwModel = ModelCatalog.Resolve(gwProfile, "m1")!;
        using var chatOn = JsonDocument.Parse(ChatCompletionsWire.Serialize(
            new WireCall(gwProfile, gwModel, "m1", gwProfile.ResolveCompat("m1"), null, 1024, true), turn));
        Assert.Equal(JsonValueKind.Array, chatOn.RootElement.GetProperty("messages")[0].GetProperty("content").ValueKind);
        Assert.Equal("ephemeral", chatOn.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("cache_control").GetProperty("type").GetString());

        using var chatOff = JsonDocument.Parse(ChatCompletionsWire.Serialize(
            new WireCall(gwProfile, gwModel, "m1", gwProfile.ResolveCompat("m1"), null, 1024, false), turn));
        Assert.Equal(JsonValueKind.String, chatOff.RootElement.GetProperty("messages")[0].GetProperty("content").ValueKind);
        Assert.DoesNotContain("cache_control", chatOff.RootElement.GetRawText());

        // Contracts.Tools must never contain load_skill/Skill and always returns a fresh array.
        var emptyGrant = AccessGrant.Empty("root", "practice");
        var tools1 = Contracts.Tools(Stage.Answer, emptyGrant);
        var tools2 = Contracts.Tools(Stage.Answer, emptyGrant);
        Assert.False(TurnSkillGate.ContainsForbiddenSkillLoader(tools1));
        if (tools1.Length > 0) Assert.False(ReferenceEquals(tools1, tools2));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Issue227_ProviderHubFallsBackOn400And422AndSseFirstEventWithoutCooldown()
    {
        var calls = new List<(string Body, string Path)>();
        var mode = "reject-422";
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string firstFrame = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"";
        var boundaryText = new string('x',4095-firstFrame.Length)+"文";
        var endpoint = LoopbackHttpFixture.Start();
        using var listener = endpoint.Listener;
        var prefix = endpoint.Address.AbsoluteUri;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (calls) calls.Add((body, ctx.Request.Url!.AbsolutePath));
                var hasCache = body.Contains("cache_control", StringComparison.Ordinal);
                if (mode == "boundary")
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";
                    var frame = firstFrame + boundaryText +
                        "\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(frame));
                }
                else if (mode == "changed" && hasCache)
                {
                    ready.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    ctx.Response.StatusCode = 422;
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                        """{"detail":"extra fields not permitted: cache_control"}"""));
                }
                else if (mode == "reject-422" && hasCache)
                {
                    ctx.Response.StatusCode = 422;
                    var err = Encoding.UTF8.GetBytes("""{"detail":"extra fields not permitted: cache_control"}""");
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(err);
                }
                else if (mode == "reject-400" && hasCache)
                {
                    ctx.Response.StatusCode = 400;
                    var err = Encoding.UTF8.GetBytes("""{"error":{"message":"unknown parameter: cache_control"}}""");
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(err);
                }
                else if (mode == "reject-sse" && hasCache)
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";
                    var err = Encoding.UTF8.GetBytes("event: error\ndata: {\"type\":\"error\",\"error\":{\"message\":\"cache_control is unsupported\"}}\n\n");
                    await ctx.Response.OutputStream.WriteAsync(err);
                }
                else
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";
                    var sse = Encoding.UTF8.GetBytes(
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"HELLO_\"}}]}\n\n" +
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"WORLD\"},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n");
                    await ctx.Response.OutputStream.WriteAsync(sse);
                }
                ctx.Response.Close();
            }
        });

        var dir = Path.Combine(Path.GetTempPath(), "longe-hub-" + Wire.Id());
        Directory.CreateDirectory(dir);
        try
        {
            var binding = new DeskBinding("id", dir, 1, "pkg", ["models@1"], "ed", (a, _) => { a(); return Task.CompletedTask; });
            var hub = new ProviderHub(binding, _ => new MemorySecret("sk-test"));
            await using var _ = hub;
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "strict",
                profile = new
                {
                    kind = "openai-compatible",
                    baseURL = prefix + "v1",
                    models = new object[] { new { id = "m1" }, new { id = "m2" } }
                },
                secret = "sk-test"
            }, TestWire.Json));

            var m1 = (RouteModel)hub.Find("strict/m1")!;
            var m2 = (RouteModel)hub.Find("strict/m2")!;
            var turn = new Turn(Wire.Id(), Wire.Id(), "1/1/s", Stage.Answer, "hi",
                [new("system", "sys"), new("user", "hi")], [], null, [])
                { CacheRetryWatermark = Longe.Agent.Core.Ports.SensitivityLevel.Public };

            // 1. 422 fallback retries once transparently, remembers (fingerprint, m1), zero Health.Failures.
            var r1 = await m1.BeginAsync(turn, _ => { }, default);
            Assert.Equal("HELLO_WORLD", r1.Text);
            Assert.Equal(2, calls.Count);
            Assert.Contains("cache_control", calls[0].Body);
            Assert.DoesNotContain("cache_control", calls[1].Body);
            Assert.Null(hub.BlockOf(m1));

            // 2. Subsequent call to m1 skips cache_control directly (1 request only).
            var r2 = await m1.BeginAsync(turn, _ => { }, default);
            Assert.Equal("HELLO_WORLD", r2.Text);
            Assert.Equal(3, calls.Count);
            Assert.DoesNotContain("cache_control", calls[2].Body);

            // 3. Another model m2 on the same endpoint is unaffected and still sends cache_control.
            mode = "ok";
            var r3 = await m2.BeginAsync(turn, _ => { }, default);
            Assert.Equal("HELLO_WORLD", r3.Text);
            Assert.Equal(4, calls.Count);
            Assert.Contains("cache_control", calls[3].Body);

            // 4. Updating the provider config invalidates the rejection cache so m1 sends cache_control again.
            mode = "reject-400";
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "strict",
                profile = new
                {
                    kind = "openai-compatible",
                    baseURL = prefix + "v1",
                    displayName = "updated-label",
                    models = new object[] { new { id = "m1" }, new { id = "m2" } }
                }
            }, TestWire.Json));
            var m1b = (RouteModel)hub.Find("strict/m1")!;
            var r4 = await m1b.BeginAsync(turn, _ => { }, default);
            Assert.Equal("HELLO_WORLD", r4.Text);
            Assert.Equal(6, calls.Count);
            Assert.Contains("cache_control", calls[4].Body);
            Assert.DoesNotContain("cache_control", calls[5].Body);

            // 5. SSE first-event error fallback retries once with !emitted and loses zero bytes on retry.
            mode = "reject-sse";
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "strict",
                profile = new
                {
                    kind = "openai-compatible",
                    baseURL = prefix + "v1",
                    displayName = "sse-test",
                    models = new object[] { new { id = "m1" }, new { id = "m2" } }
                }
            }, TestWire.Json));
            var m1c = (RouteModel)hub.Find("strict/m1")!;
            var streamed = new StringBuilder();
            var r5 = await m1c.BeginAsync(turn, s => streamed.Append(s), default);
            Assert.Equal("HELLO_WORLD", r5.Text);
            Assert.Equal("HELLO_WORLD", streamed.ToString());
            Assert.Equal(8, calls.Count);
            Assert.Null(hub.BlockOf(m1c));

            // The first UTF-8 rune spans the sniff limit. It must reach the parser intact.
            mode = "boundary";
            var m2c = (RouteModel)hub.Find("strict/m2")!;
            var boundary = await m2c.BeginAsync(turn, _ => { }, default);
            Assert.Equal(boundaryText,boundary.Text);
            Assert.Equal(9,calls.Count);

            // A route edit between rejection and fallback revokes the old destination.
            mode = "changed";
            var pending = m2c.BeginAsync(turn, _ => { }, default);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save", route = "strict",
                profile = new { kind = "openai-compatible", baseURL = prefix+"v2",
                    models = new object[] { new { id = "m2" } } }
            }, TestWire.Json));
            release.TrySetResult();
            Assert.Equal("REVOKED",(await Assert.ThrowsAsync<DeskError>(() => pending)).Code);
            Assert.Equal(10,calls.Count);

            // Explicit trust beats loopback default. An unbound or over-limit turn must not be replayed.
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save", route = "strict",
                profile = new { kind = "openai-compatible", baseURL = prefix+"v3", egressTrustLevel = "external-byok",
                    models = new object[] { new { id = "m2" } } }
            }, TestWire.Json));
            var external = (RouteModel)hub.Find("strict/m2")!;
            var restricted = turn with { CacheRetryWatermark = Longe.Agent.Core.Ports.SensitivityLevel.Secret };
            Assert.Equal(Wire.Digest(turn),Wire.Digest(restricted));
            Assert.Equal("WATERMARK_EXCEEDED",(await Assert.ThrowsAsync<DeskError>(()=>
                external.BeginAsync(restricted,_=>{},default))).Code);
            Assert.Equal(10,calls.Count);
            foreach (var reject in new[] { "reject-422", "reject-sse" })
            {
                var request=turn with {CacheRetryWatermark=null};
                mode = reject;
                var before=calls.Count;
                var denied=await Assert.ThrowsAsync<DeskError>(()=>external.BeginAsync(request,_=>{},default));
                Assert.Equal("WATERMARK_EXCEEDED",denied.Code);
                Assert.Equal(before+1,calls.Count);
                Assert.Contains("cache_control",calls[^1].Body);
            }
            mode="reject-400";
            Assert.Equal("HELLO_WORLD",(await external.BeginAsync(turn,_=>{},default)).Text);
            Assert.Equal(14,calls.Count);
            Assert.Contains("cache_control",calls[^2].Body);
            Assert.DoesNotContain("cache_control",calls[^1].Body);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed class MemorySecret(string value) : IDeviceSecret
    {
        private byte[]? bytes = Encoding.UTF8.GetBytes(value);
        public bool Available => true;
        public byte[] Resolve() => bytes is null ? throw new DeskError("NO_CREDENTIAL") : [.. bytes];
        public void Save(byte[] secret) => bytes = [.. secret];
        public void Clear() => bytes = null;
    }
}
