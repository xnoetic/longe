using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// D-106, R-56..R-58 (#261). End-to-end AgentDesk integration tests covering the `organization` verb,
// `list`/`search`/`reference`/`linkProject`/`fork`/`submit` semantics, crash fault injection + restart
// reconcile, `archiveGroup` pre-flight & partial failure, and `STORAGE_PAUSED`.
public sealed class SessionOrganizationDeskTests : IAsyncDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "longe-org-desk-" + Wire.Id());
    private string Store => Path.Combine(root, "store");
    private string ProjectA => Path.Combine(root, "project-alpha");
    private string ProjectB => Path.Combine(root, "project-beta");

    public SessionOrganizationDeskTests()
    {
        Directory.CreateDirectory(Store);
        Directory.CreateDirectory(ProjectA);
        Directory.CreateDirectory(ProjectB);
    }

    private sealed class DiskFull() : IOException("No space left on device", 28);

    internal sealed class ScriptModel(params Func<Turn, Completion>[] steps) : IModel
    {
        private int idx;
        public ModelProfile Profile { get; init; } = new("local-helper", "本地助手", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
            => Task.FromResult(steps[Math.Min(idx++, steps.Length - 1)](turn));
    }

    private sealed class BlockingModel(TaskCompletionSource<string> release, TaskCompletionSource started) : IModel
    {
        public ModelProfile Profile { get; } = new("local-helper", "本地助手", "local", false, 262144, 2048, Dialogue: true);
        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            started.TrySetResult();
            var text = await release.Task.WaitAsync(token);
            return new Completion(text, [], new(1, 1));
        }
    }

    private sealed class TestGate : IStorageGate
    {
        internal volatile bool Paused;
        public bool AllowsRequest => !Paused;
        public bool AllowsAutomatic => !Paused;
        public bool AllowsChange => !Paused;
        public bool Report(Exception error, string domain)
        {
            for (var e = error; e != null; e = e.InnerException)
                if (e is DiskFull) { Paused = true; return true; }
            return false;
        }
    }

    private AgentDesk NewDesk(
        IModel[]? models = null,
        IStorageGate? storage = null,
        Action<string>? logFault = null,
        Action<string>? orgFault = null)
    {
        var binding = new DeskBinding(
            "signed@owner",
            Store,
            1,
            "pkg-hash",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        {
            Storage = storage
        };
        var clock = TimeProvider.System;
        var journal = new Journal(Store, binding.Identity, clock, storage: storage) { Fault = logFault };
        return new AgentDesk(
            binding,
            models ?? [new PracticeModel(), new ScriptModel(_ => new Completion("收到。", [], new(1, 1)))],
            clock,
            journal: journal,
            orgFault: orgFault);
    }

    private static JsonElement Call(AgentDesk desk, string op, object input, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(input, TestWire.Json), owner);

    private static string ErrorCode(Action action) => Assert.Throws<DeskError>(action).Code;

    private static async Task<JsonElement> WaitIdle(AgentDesk desk, string sid)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var snap = Call(desk, "snapshot", new { session = sid });
            if (!snap.GetProperty("busy").GetBoolean()) return snap;
            await Task.Delay(10, cts.Token);
        }
    }

    internal static async Task<string> CreateCompletedSession(AgentDesk desk, string text, string? projectDir = null)
    {
        var sid = Wire.Id();
        Call(desk, "create", new { session = sid });
        if (projectDir != null)
        {
            var s0 = Call(desk, "snapshot", new { session = sid });
            Call(desk, "project", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), root = projectDir }, owner: true);
        }
        var s1 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "route", new { session = sid, expected = s1.GetProperty("seq").GetInt64(), model = "local-helper", references = Array.Empty<long>(), external = false }, owner: true);
        var s2 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "draft", new { session = sid, version = s2.GetProperty("draftVersion").GetInt64(), text });
        var s3 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "submit", new
        {
            session = sid,
            request = Wire.Id(),
            expected = s3.GetProperty("seq").GetInt64(),
            draftVersion = s3.GetProperty("draftVersion").GetInt64(),
            revision = s3.GetProperty("revision").GetString(),
            model = "local-helper",
            text,
            write = false
        });
        await WaitIdle(desk, sid);
        return sid;
    }

    private static JsonElement FindRow(JsonElement list, string sid) =>
        list.GetProperty("sessions").EnumerateArray().Single(r => r.GetProperty("session").GetString() == sid);

    private static bool IsNullOrMissing(JsonElement obj, string prop) =>
        !obj.TryGetProperty(prop, out var value) || value.ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task S91_AllOrganizationActionsListModelLabelAndSearchByGroupAndTag()
    {
        await using var desk = NewDesk();
        var s1 = await CreateCompletedSession(desk, "规划讨论");
        var s2 = await CreateCompletedSession(desk, "项目实现", ProjectA);

        var l0 = Call(desk, "list", new { });
        Assert.Equal(0, l0.GetProperty("orgRevision").GetInt64());
        Assert.False(l0.GetProperty("organizationBroken").GetBoolean());
        Assert.DoesNotContain(ProjectA, l0.GetRawText());
        Assert.Equal("本地助手", FindRow(l0, s1).GetProperty("modelLabel").GetString());

        // Tags: create, rename, reorder
        var t1Res = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = 0L, name = "设计" });
        var t1 = t1Res.GetProperty("tag").GetProperty("id").GetString()!;
        var rev = t1Res.GetProperty("orgRevision").GetInt64();

        var t2Res = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = rev, name = "实现" });
        var t2 = t2Res.GetProperty("tag").GetProperty("id").GetString()!;
        rev = t2Res.GetProperty("orgRevision").GetInt64();

        rev = Call(desk, "organization", new { action = "renameTag", expectedOrgRevision = rev, tagId = t1, name = "方案设计" })
            .GetProperty("orgRevision").GetInt64();
        rev = Call(desk, "organization", new { action = "reorderTags", expectedOrgRevision = rev, tagIds = new[] { t2, t1 } })
            .GetProperty("orgRevision").GetInt64();

        // Set tags on sessions (normalized in user catalog order)
        rev = Call(desk, "organization", new { action = "setSessionTags", expectedOrgRevision = rev, session = s1, tagIds = new[] { t1, t2 } })
            .GetProperty("orgRevision").GetInt64();

        // Group: create, rename, pin, setPreferredTag, remove, add, disband, restore
        var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = rev, name = "工作台重构", sessions = new[] { s1, s2 }, preferredTagId = t1 });
        var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;
        rev = gRes.GetProperty("orgRevision").GetInt64();
        Assert.False(string.IsNullOrEmpty(gRes.GetProperty("group").GetProperty("anchoredWorkspace").GetString()));

        rev = Call(desk, "organization", new { action = "renameGroup", expectedOrgRevision = rev, groupId = gid, name = "会话组改造" })
            .GetProperty("orgRevision").GetInt64();
        rev = Call(desk, "organization", new { action = "pinGroup", expectedOrgRevision = rev, groupId = gid, pinned = true })
            .GetProperty("orgRevision").GetInt64();
        rev = Call(desk, "organization", new { action = "setPreferredTag", expectedOrgRevision = rev, groupId = gid, tagId = t2 })
            .GetProperty("orgRevision").GetInt64();

        // Search matches group name & tag name
        var byGroup = Call(desk, "search", new { query = "会话组改造", tag = 1 }).GetProperty("matches").EnumerateArray()
            .Select(m => m.GetProperty("session").GetString()).ToHashSet();
        Assert.Contains(s1, byGroup);
        Assert.Contains(s2, byGroup);

        var byTag = Call(desk, "search", new { query = "方案设计", tag = 2 }).GetProperty("matches").EnumerateArray()
            .Select(m => m.GetProperty("session").GetString()).ToHashSet();
        Assert.Contains(s1, byTag);
        Assert.DoesNotContain(s2, byTag);

        // List surfaces normalized order [t2, t1], groupId, pinned, preferredTagId
        var l1 = Call(desk, "list", new { });
        Assert.Equal([t2, t1], FindRow(l1, s1).GetProperty("tagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(gid, FindRow(l1, s1).GetProperty("groupId").GetString());
        Assert.True(l1.GetProperty("groups").EnumerateArray().Single().GetProperty("pinned").GetBoolean());

        // Disband preserves tags; Restore restores group
        var disband = Call(desk, "organization", new { action = "disbandGroup", expectedOrgRevision = rev, groupId = gid });
        rev = disband.GetProperty("orgRevision").GetInt64();
        var snapshot = disband.GetProperty("snapshot");
        var lDisbanded = Call(desk, "list", new { });
        Assert.True(IsNullOrMissing(FindRow(lDisbanded, s1), "groupId"));
        Assert.Equal([t2, t1], FindRow(lDisbanded, s1).GetProperty("tagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());

        rev = Call(desk, "organization", new { action = "restoreGroup", expectedOrgRevision = rev, snapshot })
            .GetProperty("orgRevision").GetInt64();

        // DeleteTag cleans sessionTags and preferredTagId atomically
        var del = Call(desk, "organization", new { action = "deleteTag", expectedOrgRevision = rev, tagId = t2 });
        Assert.Equal(1, del.GetProperty("affectedSessions").GetInt32());
        var lAfterDel = Call(desk, "list", new { });
        Assert.Equal([t1], FindRow(lAfterDel, s1).GetProperty("tagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(IsNullOrMissing(lAfterDel.GetProperty("groups").EnumerateArray().Single(), "preferredTagId"));
    }

    [Fact]
    public async Task S92_ReferenceScopeBidirectionalAndAllFiveDenialConditions()
    {
        await using var desk = NewDesk();
        var unbound = await CreateCompletedSession(desk, "未绑定聊方案");
        var projA1 = await CreateCompletedSession(desk, "项目A实现", ProjectA);
        var projA2 = await CreateCompletedSession(desk, "项目A复核", ProjectA);
        var projB = await CreateCompletedSession(desk, "项目B任务", ProjectB);

        // Before grouping: unbound <-> projA denied; projA1 <-> projA2 allowed; projA <-> projB denied
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = unbound })));
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = unbound, source = projA1 })));
        Assert.NotEmpty(Call(desk, "reference", new { session = projA1, source = projA2 }).GetProperty("items").EnumerateArray());
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = projB })));

        // Group unbound + projA1: bidirectional `@` allowed!
        var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = 0L, name = "协作组", sessions = new[] { unbound, projA1 } });
        var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;
        var rev = gRes.GetProperty("orgRevision").GetInt64();

        Assert.NotEmpty(Call(desk, "reference", new { session = projA1, source = unbound }).GetProperty("items").EnumerateArray());
        Assert.NotEmpty(Call(desk, "reference", new { session = unbound, source = projA1 }).GetProperty("items").EnumerateArray());
        // Cross-project still denied
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = projB })));
        // Adding projB to group is rejected CROSS_PROJECT
        Assert.Equal("CROSS_PROJECT", ErrorCode(() => Call(desk, "organization", new { action = "addToGroup", expectedOrgRevision = rev, groupId = gid, sessions = new[] { projB } })));

        // Remove unbound from group -> immediately denied again
        rev = Call(desk, "organization", new { action = "removeFromGroup", expectedOrgRevision = rev, session = unbound })
            .GetProperty("orgRevision").GetInt64();
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = unbound })));
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = unbound, source = projA1 })));

        // Re-add, then disband -> immediately denied again
        rev = Call(desk, "organization", new { action = "addToGroup", expectedOrgRevision = rev, groupId = gid, sessions = new[] { unbound } })
            .GetProperty("orgRevision").GetInt64();
        Assert.NotEmpty(Call(desk, "reference", new { session = projA1, source = unbound }).GetProperty("items").EnumerateArray());
        var dis = Call(desk, "organization", new { action = "disbandGroup", expectedOrgRevision = rev, groupId = gid });
        rev = dis.GetProperty("orgRevision").GetInt64();
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = unbound })));

        // Restore group -> works again; then corrupt organization-v1.json -> tightens back to same-workspace only!
        Call(desk, "organization", new { action = "restoreGroup", expectedOrgRevision = rev, snapshot = dis.GetProperty("snapshot") });
        Assert.NotEmpty(Call(desk, "reference", new { session = projA1, source = unbound }).GetProperty("items").EnumerateArray());

        File.WriteAllText(Path.Combine(Store, SessionOrganization.FileName), "{ corrupt json !!!");
        var list = Call(desk, "list", new { });
        Assert.True(list.GetProperty("organizationBroken").GetBoolean());
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = projA1, source = unbound })));
        Assert.Equal("DENIED", ErrorCode(() => Call(desk, "reference", new { session = unbound, source = projA1 })));
        // Same-workspace reference still works even when catalog is broken!
        Assert.NotEmpty(Call(desk, "reference", new { session = projA1, source = projA2 }).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task S91_R56_LinkProjectDetachesCrossProjectAndCrashReconcilesOnRestart()
    {
        var injectOrgCrash = false;
        await using (var desk = NewDesk(orgFault: phase => { if (injectOrgCrash && phase == "before-org-write") throw new IOException("simulated crash"); }))
        {
            var u1 = await CreateCompletedSession(desk, "未绑定一");
            var u2 = await CreateCompletedSession(desk, "未绑定二");
            var a1 = await CreateCompletedSession(desk, "项目A会话", ProjectA);

            var tRes = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = 0L, name = "方案" });
            var tagId = tRes.GetProperty("tag").GetProperty("id").GetString()!;
            var rev = tRes.GetProperty("orgRevision").GetInt64();
            rev = Call(desk, "organization", new { action = "setSessionTags", expectedOrgRevision = rev, session = u1, tagIds = new[] { tagId } })
                .GetProperty("orgRevision").GetInt64();
            rev = Call(desk, "organization", new { action = "setSessionTags", expectedOrgRevision = rev, session = u2, tagIds = new[] { tagId } })
                .GetProperty("orgRevision").GetInt64();
            var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = rev, name = "A组", sessions = new[] { u1, u2, a1 } });
            var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;

            // Case 1: Clean cross-project rebind detaches u1 immediately while preserving its tags
            var seq1 = Call(desk, "snapshot", new { session = u1 }).GetProperty("seq").GetInt64();
            var link1 = Call(desk, "project", new { session = u1, expected = seq1, root = ProjectB }, owner: true);
            Assert.True(link1.GetProperty("detached").GetBoolean());
            Assert.Equal(gid, link1.GetProperty("detachedFromGroupId").GetString());
            Assert.Equal("A组", link1.GetProperty("detachedFromGroupName").GetString());
            Assert.False(link1.GetProperty("organizationSyncPending").GetBoolean());
            var l1 = Call(desk, "list", new { });
            Assert.True(IsNullOrMissing(FindRow(l1, u1), "groupId"));
            Assert.Equal([tagId], FindRow(l1, u1).GetProperty("tagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());

            // Case 2: Crash between primary .events write and secondary organization-v1.json write
            injectOrgCrash = true;
            var seq2 = Call(desk, "snapshot", new { session = u2 }).GetProperty("seq").GetInt64();
            var link2 = Call(desk, "project", new { session = u2, expected = seq2, root = ProjectB }, owner: true);
            // Primary LinkProject MUST still succeed!
            Assert.True(link2.GetProperty("organizationSyncPending").GetBoolean());
            Assert.False(string.IsNullOrEmpty(Call(desk, "snapshot", new { session = u2 }).GetProperty("workspace").GetString()));
        }

        // Restart clean AgentDesk -> deterministic reconcile detaches u2, preserves its tag, emits one-time notice
        await using (var restarted = NewDesk())
        {
            var lFirst = Call(restarted, "list", new { });
            Assert.False(lFirst.GetProperty("organizationBroken").GetBoolean());
            var detachments = lFirst.GetProperty("reconciledDetachments").EnumerateArray().ToArray();
            Assert.Single(detachments);
            Assert.Equal("A组", detachments[0].GetProperty("groupName").GetString());
            var u2Id = detachments[0].GetProperty("session").GetString()!;
            Assert.True(IsNullOrMissing(FindRow(lFirst, u2Id), "groupId"));
            Assert.Single(FindRow(lFirst, u2Id).GetProperty("tagIds").EnumerateArray());

            // Second list does not repeat the consumed one-time notice
            var lSecond = Call(restarted, "list", new { });
            Assert.Empty(lSecond.GetProperty("reconciledDetachments").EnumerateArray());
        }
    }

    [Fact]
    public async Task S93_ForkInheritsGroupWithoutTagsAndRespects50MemberCap()
    {
        await using var desk = NewDesk();
        var parent = await CreateCompletedSession(desk, "父会话", ProjectA);
        var tRes = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = 0L, name = "核心" });
        var tagId = tRes.GetProperty("tag").GetProperty("id").GetString()!;
        var rev = tRes.GetProperty("orgRevision").GetInt64();
        rev = Call(desk, "organization", new { action = "setSessionTags", expectedOrgRevision = rev, session = parent, tagIds = new[] { tagId } })
            .GetProperty("orgRevision").GetInt64();
        var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = rev, name = "分叉测试组", sessions = new[] { parent } });
        var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;
        rev = gRes.GetProperty("orgRevision").GetInt64();

        var child1 = Wire.Id();
        var pSeq = Call(desk, "snapshot", new { session = parent }).GetProperty("seq").GetInt64();
        var fork1 = Call(desk, "fork", new { session = parent, expected = pSeq, child = child1 });
        Assert.Equal(gid, fork1.GetProperty("groupId").GetString());
        Assert.True(IsNullOrMissing(fork1, "groupAttachSkipped"));

        var l1 = Call(desk, "list", new { });
        Assert.Equal(gid, FindRow(l1, child1).GetProperty("groupId").GetString());
        Assert.Empty(FindRow(l1, child1).GetProperty("tagIds").EnumerateArray());

        // Fill group to 50 members by forking 48 more times
        for (var i = 0; i < 48; i++)
        {
            var cid = Wire.Id();
            var f = Call(desk, "fork", new { session = parent, expected = pSeq, child = cid });
            Assert.Equal(gid, f.GetProperty("groupId").GetString());
        }

        // 51st fork succeeds as primary op, skips group attach with LIMIT
        var child51 = Wire.Id();
        var fork51 = Call(desk, "fork", new { session = parent, expected = pSeq, child = child51 });
        Assert.Equal(child51, fork51.GetProperty("session").GetString());
        Assert.True(IsNullOrMissing(fork51, "groupId"));
        Assert.Equal("LIMIT", fork51.GetProperty("groupAttachSkipped").GetString());
    }

    [Fact]
    public async Task S93_SubmitPromotesPendingIntentOnceAndReplayIsIdempotent()
    {
        await using var desk = NewDesk();
        var seed = await CreateCompletedSession(desk, "首条成员", ProjectA);
        var tRes = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = 0L, name = "Review" });
        var tagId = tRes.GetProperty("tag").GetProperty("id").GetString()!;
        var rev = tRes.GetProperty("orgRevision").GetInt64();
        var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = rev, name = "评审组", sessions = new[] { seed } });
        var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;
        rev = gRes.GetProperty("orgRevision").GetInt64();

        // Create blank session bound to ProjectA via projectSession and set pending intent
        var blank = Wire.Id();
        Call(desk, "create", new { session = blank, projectSession = seed });
        rev = Call(desk, "organization", new { action = "setPendingIntent", expectedOrgRevision = rev, session = blank, groupId = gid, tagIds = new[] { tagId } })
            .GetProperty("orgRevision").GetInt64();

        var lPending = Call(desk, "list", new { });
        Assert.Equal(gid, FindRow(lPending, blank).GetProperty("pendingGroupId").GetString());
        Assert.Equal([tagId], FindRow(lPending, blank).GetProperty("pendingTagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(IsNullOrMissing(FindRow(lPending, blank), "groupId"));

        // First Submit promotes pending intent into membership & sessionTags
        var s1 = Call(desk, "snapshot", new { session = blank });
        Call(desk, "route", new { session = blank, expected = s1.GetProperty("seq").GetInt64(), model = "local-helper", references = Array.Empty<long>(), external = false }, owner: true);
        var s2 = Call(desk, "snapshot", new { session = blank });
        Call(desk, "draft", new { session = blank, version = s2.GetProperty("draftVersion").GetInt64(), text = "请复核这份改动" });
        var s3 = Call(desk, "snapshot", new { session = blank });
        var submitReq = new
        {
            session = blank,
            request = Wire.Id(),
            expected = s3.GetProperty("seq").GetInt64(),
            draftVersion = s3.GetProperty("draftVersion").GetInt64(),
            revision = s3.GetProperty("revision").GetString(),
            model = "local-helper",
            text = "请复核这份改动",
            write = false
        };
        var subRes = Call(desk, "submit", submitReq);
        Assert.Equal("accepted", subRes.GetProperty("state").GetString());
        Assert.Equal(gid, subRes.GetProperty("promotedGroupId").GetString());
        await WaitIdle(desk, blank);

        var lAfter = Call(desk, "list", new { });
        Assert.Equal(gid, FindRow(lAfter, blank).GetProperty("groupId").GetString());
        Assert.Equal([tagId], FindRow(lAfter, blank).GetProperty("tagIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(IsNullOrMissing(FindRow(lAfter, blank), "pendingGroupId"));
        rev = lAfter.GetProperty("orgRevision").GetInt64();

        // Remove from group, then replay exact same submitReq -> idempotent replay must NOT re-add
        rev = Call(desk, "organization", new { action = "removeFromGroup", expectedOrgRevision = rev, session = blank })
            .GetProperty("orgRevision").GetInt64();
        var replay = Call(desk, "submit", submitReq);
        Assert.Equal("accepted", replay.GetProperty("state").GetString());
        Assert.True(IsNullOrMissing(FindRow(Call(desk, "list", new { }), blank), "groupId"));

        // If target group is disbanded before blank session submits, Submit still succeeds with GROUP_GONE
        var blank2 = Wire.Id();
        Call(desk, "create", new { session = blank2, projectSession = seed });
        rev = Call(desk, "organization", new { action = "setPendingIntent", expectedOrgRevision = rev, session = blank2, groupId = gid, tagIds = new[] { tagId } })
            .GetProperty("orgRevision").GetInt64();
        rev = Call(desk, "organization", new { action = "disbandGroup", expectedOrgRevision = rev, groupId = gid })
            .GetProperty("orgRevision").GetInt64();

        var b1 = Call(desk, "snapshot", new { session = blank2 });
        Call(desk, "route", new { session = blank2, expected = b1.GetProperty("seq").GetInt64(), model = "local-helper", references = Array.Empty<long>(), external = false }, owner: true);
        var b2 = Call(desk, "snapshot", new { session = blank2 });
        Call(desk, "draft", new { session = blank2, version = b2.GetProperty("draftVersion").GetInt64(), text = "组已解散照样发" });
        var b3 = Call(desk, "snapshot", new { session = blank2 });
        var sub2 = Call(desk, "submit", new
        {
            session = blank2,
            request = Wire.Id(),
            expected = b3.GetProperty("seq").GetInt64(),
            draftVersion = b3.GetProperty("draftVersion").GetInt64(),
            revision = b3.GetProperty("revision").GetString(),
            model = "local-helper",
            text = "组已解散照样发",
            write = false
        });
        Assert.Equal("accepted", sub2.GetProperty("state").GetString());
        await WaitIdle(desk, blank2);
    }

    [Theory]
    [InlineData("committed:archive")]
    [InlineData("projected:archive")]
    public async Task S94_写入后索引故障不把已归档的成员计入失败(string fault)
    {
        var hit = false;
        await using var desk = NewDesk(logFault: point =>
        {
            if (point != fault || hit) return;
            hit = true;
            throw new IOException("模拟索引失败");
        });
        var ids = new[] { await CreateCompletedSession(desk, "甲"), await CreateCompletedSession(desk, "乙") };
        var group = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = 0L, name = "检查故障", sessions = ids });
        var groupId = group.GetProperty("group").GetProperty("id").GetString()!;
        var expectedOrgRevision = group.GetProperty("orgRevision").GetInt64();
        Assert.Equal("BAD_INPUT", ErrorCode(() => Call(desk, "organization", new
        {
            action = "archiveGroup", groupId, expectedOrgRevision, members = new object?[] { null }
        })));
        var members = ids.Select(session => new { session, expected = Call(desk, "snapshot", new { session }).GetProperty("seq").GetInt64() }).ToArray();
        var result = Call(desk, "organization", new { action = "archiveGroup", groupId, expectedOrgRevision, members });
        Assert.True(hit);
        Assert.Equal("STORAGE", result.GetProperty("stopped").GetString());
        Assert.Empty(result.GetProperty("failed").EnumerateArray());
        var done = Assert.Single(result.GetProperty("archived").EnumerateArray()).GetString()!;
        var left = Assert.Single(result.GetProperty("remaining").EnumerateArray()).GetString()!;
        var list = Call(desk, "list", new { });
        Assert.True(FindRow(list, done).GetProperty("archived").GetBoolean());
        Assert.False(FindRow(list, left).GetProperty("archived").GetBoolean());
    }

    [Fact]
    public async Task S94_ArchiveGroupPreFlightStaleBusyAndMidFlightPartialFailure()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TestGate();
        var archiveWrites = 0;
        var failSecondArchive = false;

        await using (var desk = NewDesk(
            models: [new PracticeModel(), new ScriptModel(_ => new Completion("好。", [], new(1, 1)))],
            storage: gate,
            logFault: point =>
            {
                if (failSecondArchive && point == "writing:archive")
                {
                    if (++archiveWrites == 2) throw new DiskFull();
                }
            }))
        {
            var s1 = await CreateCompletedSession(desk, "成员一");
            var s2 = await CreateCompletedSession(desk, "成员二");
            var s3 = await CreateCompletedSession(desk, "成员三");
            var gRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = 0L, name = "批量归档组", sessions = new[] { s1, s2, s3 } });
            var gid = gRes.GetProperty("group").GetProperty("id").GetString()!;
            var rev = gRes.GetProperty("orgRevision").GetInt64();

            object[] CurrentMembers() => new[] { s1, s2, s3 }
                .Select(sid => (object)new { session = sid, expected = Call(desk, "snapshot", new { session = sid }).GetProperty("seq").GetInt64() })
                .ToArray();

            // Wrong orgRevision -> STALE, zero writes
            Assert.Equal("STALE", ErrorCode(() => Call(desk, "organization", new { action = "archiveGroup", expectedOrgRevision = rev + 99, groupId = gid, members = CurrentMembers() })));
            // Wrong member seq -> STALE, zero writes
            Assert.Equal("STALE", ErrorCode(() => Call(desk, "organization", new
            {
                action = "archiveGroup",
                expectedOrgRevision = rev,
                groupId = gid,
                members = new object[]
                {
                    new { session = s1, expected = 999L },
                    new { session = s2, expected = Call(desk, "snapshot", new { session = s2 }).GetProperty("seq").GetInt64() },
                    new { session = s3, expected = Call(desk, "snapshot", new { session = s3 }).GetProperty("seq").GetInt64() }
                }
            })));
            Assert.All(new[] { s1, s2, s3 }, sid => Assert.False(Call(desk, "snapshot", new { session = sid }).GetProperty("archived").GetBoolean()));

            // Mid-flight DiskFull on 2nd member -> returns exact { archived, failed, remaining }
            failSecondArchive = true;
            var partial = Call(desk, "organization", new { action = "archiveGroup", expectedOrgRevision = rev, groupId = gid, members = CurrentMembers() });
            var archived = partial.GetProperty("archived").EnumerateArray().Select(x => x.GetString()!).ToArray();
            var failed = partial.GetProperty("failed").EnumerateArray().ToArray();
            var remaining = partial.GetProperty("remaining").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Single(archived);
            Assert.Single(failed);
            Assert.Equal("STORAGE_PAUSED", failed[0].GetProperty("code").GetString());
            Assert.Single(remaining);
            Assert.True(gate.Paused);

            // Under STORAGE_PAUSED, organization writes throw STORAGE_PAUSED while list stays readable
            Assert.Equal("STORAGE_PAUSED", ErrorCode(() => Call(desk, "organization", new { action = "createTag", expectedOrgRevision = rev, name = "新标签" })));
            var readWhilePaused = Call(desk, "list", new { });
            Assert.True(FindRow(readWhilePaused, archived[0]).GetProperty("archived").GetBoolean());
            Assert.False(FindRow(readWhilePaused, remaining[0]).GetProperty("archived").GetBoolean());
        }

        // Separate desk with a busy member -> archiveGroup refuses with BUSY and zero writes
        await using var busyDesk = NewDesk(models: [new PracticeModel(), new BlockingModel(release, started)]);
        var busyId = Wire.Id();
        Call(busyDesk, "create", new { session = busyId });
        var b0 = Call(busyDesk, "snapshot", new { session = busyId });
        Call(busyDesk, "route", new { session = busyId, expected = b0.GetProperty("seq").GetInt64(), model = "local-helper", references = Array.Empty<long>(), external = false }, owner: true);
        var b1 = Call(busyDesk, "snapshot", new { session = busyId });
        Call(busyDesk, "draft", new { session = busyId, version = b1.GetProperty("draftVersion").GetInt64(), text = "执行中" });
        var b2 = Call(busyDesk, "snapshot", new { session = busyId });
        Call(busyDesk, "submit", new
        {
            session = busyId,
            request = Wire.Id(),
            expected = b2.GetProperty("seq").GetInt64(),
            draftVersion = b2.GetProperty("draftVersion").GetInt64(),
            revision = b2.GetProperty("revision").GetString(),
            model = "local-helper",
            text = "执行中",
            write = false
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Grouping a busy session is allowed (R-58)
        var bgRev0 = Call(busyDesk, "list", new { }).GetProperty("orgRevision").GetInt64();
        var bg = Call(busyDesk, "organization", new { action = "createGroup", expectedOrgRevision = bgRev0, name = "忙组", sessions = new[] { busyId } });
        var bgId = bg.GetProperty("group").GetProperty("id").GetString()!;
        var bgRev = bg.GetProperty("orgRevision").GetInt64();
        var busySeq = Call(busyDesk, "snapshot", new { session = busyId }).GetProperty("seq").GetInt64();
        Assert.Equal("BUSY", ErrorCode(() => Call(busyDesk, "organization", new
        {
            action = "archiveGroup",
            expectedOrgRevision = bgRev,
            groupId = bgId,
            members = new[] { new { session = busyId, expected = busySeq } }
        })));
        release.TrySetResult("完成。");
        await WaitIdle(busyDesk, busyId);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); } catch { }
        }
        return ValueTask.CompletedTask;
    }
}
