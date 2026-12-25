using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-106, R-56, R-57, R-58 (#261). Core SessionOrganization engine tests:
// invariants, limits, optimistic concurrency (STALE), broken-member protection,
// structural corruption read-only fallback, STORAGE_PAUSED, cross-file crash fault-injection & reconcile.
public sealed class SessionOrganizationTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("longe-org-unit-").FullName;
    private readonly Dictionary<string, OrganizationSessionFact> sessions = new(StringComparer.Ordinal);
    private readonly TestGate gate = new();

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private sealed class TestGate : IStorageGate
    {
        public bool AllowsRequest { get; set; } = true;
        public bool AllowsAutomatic { get; set; } = true;
        public bool AllowsChange { get; set; } = true;
        public int ReportedErrors { get; private set; }
        public bool Report(Exception error, string domain) { ReportedErrors++; return false; }
    }

    private SessionOrganization Open(Action<string>? fault = null) =>
        new(dir, () => { }, gate, TimeProvider.System) { Fault = fault };

    private string AddSession(string workspace = "", bool archived = false, bool tutorial = false,
        bool broken = false, bool blank = false, bool busy = false, bool pending = false,
        int updatedOffsetSec = 0, DateTimeOffset? boundAt = null)
    {
        var id = Wire.Id();
        sessions[id] = new OrganizationSessionFact(
            id, workspace, archived, tutorial, broken, blank, busy, pending,
            DateTimeOffset.UnixEpoch.AddSeconds(1000 + updatedOffsetSec), boundAt);
        return id;
    }

    [Fact]
    public void TagLifecycle_Limits_CaseInsensitiveDedup_Reorder_AndCascadeDelete()
    {
        var org = Open();
        var s1 = AddSession("ws-a");
        var s2 = AddSession("ws-a");
        var blank = AddSession("ws-a", blank: true);

        var (t1, rev) = org.CreateTag(0, "  设计 ", sessions);
        Assert.Equal("设计", t1.Name);
        Assert.Equal(0, t1.Order);

        var (t2, rev2) = org.CreateTag(rev, "Review", sessions);
        Assert.Throws<DeskError>(() => org.CreateTag(rev2, "review", sessions)); // case-insensitive CONFLICT
        Assert.Throws<DeskError>(() => org.CreateTag(rev2, "   ", sessions)); // empty BAD_INPUT
        Assert.Throws<DeskError>(() => org.CreateTag(rev2, new string('a', 25), sessions)); // >24 runes BAD_INPUT
        Assert.Throws<DeskError>(() => org.CreateTag(rev2, "bad\nname", sessions)); // control char BAD_INPUT

        var (g, rev3) = org.CreateGroup(rev2, "需求组", [s1, s2], t1.Id, sessions);
        var rev4 = org.SetSessionTags(rev3, s1, [t2.Id, t1.Id], sessions);
        var rev5 = org.SetPendingIntent(rev4, blank, g.Id, [t1.Id, t2.Id], sessions);

        // Session tags stored in global tag order (t1 before t2)
        var snap = org.ReadSnapshot(sessions);
        Assert.Equal([t1.Id, t2.Id], snap.SessionTags[s1]);

        // Reorder tags reverses both catalog order and normalized session tag order
        var rev6 = org.ReorderTags(rev5, [t2.Id, t1.Id], sessions);
        Assert.Throws<DeskError>(() => org.ReorderTags(rev6, [t2.Id], sessions)); // incomplete permutation
        snap = org.ReadSnapshot(sessions);
        Assert.Equal([t2.Id, t1.Id], snap.Tags.Select(t => t.Id).ToArray());
        Assert.Equal([t2.Id, t1.Id], snap.SessionTags[s1]);

        // Delete t1: removes from sessionTags, pendingIntents, and clears group.PreferredTagId
        var (rev7, affected) = org.DeleteTag(rev6, t1.Id, sessions);
        Assert.Equal(1, affected);
        snap = org.ReadSnapshot(sessions);
        Assert.Single(snap.Tags);
        Assert.Equal([t2.Id], snap.SessionTags[s1]);
        Assert.Equal([t2.Id], snap.PendingIntents[blank].TagIds);
        Assert.Null(snap.Groups[0].PreferredTagId);
        Assert.Equal(rev7, snap.OrgRevision);
    }

    [Fact]
    public void Limits_Max64Tags_Max5TagsPerSession_Max50MembersPerGroup()
    {
        var org = Open();
        var s = AddSession("ws-a");
        long rev = 0;
        var tagIds = new List<string>();
        for (var i = 0; i < 64; i++)
        {
            var (t, next) = org.CreateTag(rev, $"t{i}", sessions);
            tagIds.Add(t.Id);
            rev = next;
        }
        var limTag = Assert.Throws<DeskError>(() => org.CreateTag(rev, "t64", sessions));
        Assert.Equal("LIMIT", limTag.Code);

        var limSessionTags = Assert.Throws<DeskError>(() =>
            org.SetSessionTags(rev, s, tagIds.Take(6).ToArray(), sessions));
        Assert.Equal("LIMIT", limSessionTags.Code);

        rev = org.SetSessionTags(rev, s, tagIds.Take(5).ToArray(), sessions);

        var fifty = Enumerable.Range(0, 50).Select(_ => AddSession("ws-a")).ToArray();
        var extra = AddSession("ws-a");
        var (g, nextRev) = org.CreateGroup(rev, "满员组", fifty, null, sessions);
        var limMembers = Assert.Throws<DeskError>(() => org.AddToGroup(nextRev, g.Id, [extra], sessions));
        Assert.Equal("LIMIT", limMembers.Code);
    }

    [Fact]
    public void OptimisticConcurrency_StaleRevisionRejected()
    {
        var org = Open();
        var s1 = AddSession("ws-a");
        var (_, rev1) = org.CreateTag(0, "实现", sessions);
        var (g, rev2) = org.CreateGroup(rev1, "组1", [s1], null, sessions);

        // Two concurrent callers holding rev2: first wins, second gets STALE
        var (_, rev3) = org.RenameGroup(rev2, g.Id, "组1-窗口A", sessions);
        var stale = Assert.Throws<DeskError>(() => org.RenameGroup(rev2, g.Id, "组1-窗口B", sessions));
        Assert.Equal("STALE", stale.Code);

        var snap = org.ReadSnapshot(sessions);
        Assert.Equal(rev3, snap.OrgRevision);
        Assert.Equal("组1-窗口A", snap.Groups[0].Name);
    }

    [Fact]
    public void BrokenMemberProtection_AnchoredAndUnanchored()
    {
        var org = Open();
        var sUnbound = AddSession("");
        var sA = AddSession("ws-a");
        var sA2 = AddSession("ws-a");
        var sB = AddSession("ws-b");

        // Case 1: Anchored to ws-a; sA becomes broken. Anchor MUST stay ws-a; sB refused; removing sA2 must NOT clear anchor.
        var (g1, rev) = org.CreateGroup(0, "项目A组", [sUnbound, sA, sA2], null, sessions);
        Assert.Equal("ws-a", g1.AnchoredWorkspace);
        sessions[sA] = sessions[sA] with { Broken = true };

        var cross = Assert.Throws<DeskError>(() => org.AddToGroup(rev, g1.Id, [sB], sessions));
        Assert.Equal("CROSS_PROJECT", cross.Code);

        var (rev2, disbanded, _) = org.RemoveFromGroup(rev, sA2, sessions);
        Assert.False(disbanded);
        var snap = org.ReadSnapshot(sessions);
        Assert.Equal("ws-a", snap.Groups.Single(x => x.Id == g1.Id).AnchoredWorkspace);

        // Case 2: Unanchored group with a broken member conservatively refuses ANY bound project session.
        var sU2 = AddSession("");
        var (g2, rev3) = org.CreateGroup(rev2, "纯对话组", [sU2], null, sessions);
        Assert.Null(g2.AnchoredWorkspace);
        sessions[sU2] = sessions[sU2] with { Broken = true };

        var ambig = Assert.Throws<DeskError>(() => org.AddToGroup(rev3, g2.Id, [sB], sessions));
        Assert.Equal("CROSS_PROJECT", ambig.Code);
    }

    [Fact]
    public void CrashAfterLinkProject_ReconcileDetachesConflictingMember_PreservesTags_NotBroken()
    {
        var org = Open();
        var sUnbound = AddSession("");
        var sA = AddSession("ws-a");

        var (tag, rev1) = org.CreateTag(0, "设计", sessions);
        var rev2 = org.SetSessionTags(rev1, sUnbound, [tag.Id], sessions);
        var (g, _) = org.CreateGroup(rev2, "联合组", [sUnbound, sA], tag.Id, sessions);

        // Inject fault during secondary org write in SyncAfterLinkProject: primary .events already wrote ws-b.
        sessions[sUnbound] = sessions[sUnbound] with { Workspace = "ws-b" };
        var faulty = Open(point => { if (point == "before-org-write") throw new IOException("simulated crash"); });
        var sync = faulty.SyncAfterLinkProject(sUnbound, "ws-b", sessions);
        Assert.True(sync.OrganizationSyncPending); // primary LinkProject does NOT fail!

        // Restart with healthy instance: deterministic reconcile detaches sUnbound, keeps tag, does NOT mark catalog broken.
        var restarted = Open();
        var snap = restarted.ReadSnapshot(sessions, persistReconcile: true, consumeDetachNotice: true);
        Assert.False(snap.OrganizationBroken);
        Assert.Single(snap.ReconciledDetachments);
        Assert.Equal(sUnbound, snap.ReconciledDetachments[0].SessionId);
        Assert.Equal(g.Id, snap.ReconciledDetachments[0].GroupId);
        Assert.False(snap.Memberships.ContainsKey(sUnbound));
        Assert.Equal(g.Id, snap.Memberships[sA]);
        Assert.Equal([tag.Id], snap.SessionTags[sUnbound]); // tag preserved!
        Assert.Equal("ws-a", snap.Groups.Single().AnchoredWorkspace);
    }

    [Fact]
    public void StructuralCorruption_ReadOnlyFallback_NeverOverwrites_TightensReference()
    {
        var org = Open();
        var sUnbound = AddSession("");
        var sA = AddSession("ws-a");
        var sA2 = AddSession("ws-a");
        org.CreateGroup(0, "组", [sUnbound, sA], null, sessions);

        // Before corruption: same-group unbound <-> anchored-project @ reference allowed
        Assert.True(org.CanReference(sessions, sessions[sUnbound], sessions[sA]));
        Assert.True(org.CanReference(sessions, sessions[sA], sessions[sUnbound]));

        // Corrupt organization-v1.json structurally
        const string corruptPayload = """{"version":1,"revision":1,"tags":[],"groups":[],"memberships":{"dead":"missing"}}""";
        File.WriteAllText(org.FilePath, corruptPayload);

        var snap = org.ReadSnapshot(sessions);
        Assert.True(snap.OrganizationBroken);
        Assert.Equal(corruptPayload, File.ReadAllText(org.FilePath)); // original file never overwritten!

        // Writes refused with READ_ONLY
        var err = Assert.Throws<DeskError>(() => org.CreateTag(0, "新标签", sessions));
        Assert.Equal("READ_ONLY", err.Code);

        // Cross-workspace @ reference immediately tightened to same-workspace only!
        Assert.False(org.CanReference(sessions, sessions[sUnbound], sessions[sA]));
        Assert.False(org.CanReference(sessions, sessions[sA], sessions[sUnbound]));
        Assert.True(org.CanReference(sessions, sessions[sA], sessions[sA2]));

        // Secondary hooks on LinkProject / Fork / Submit still never fail primary operations
        sessions[sUnbound] = sessions[sUnbound] with { Workspace = "ws-b" };
        var linkRes = org.SyncAfterLinkProject(sUnbound, "ws-b", sessions);
        Assert.True(linkRes.OrganizationSyncPending);
        var forkRes = org.SyncAfterFork(sA, sA2, sessions);
        Assert.Equal("ORGANIZATION_BROKEN", forkRes.GroupAttachSkipped);
    }

    [Fact]
    public void StoragePaused_BlocksWrites_AllowsReadsAndReference()
    {
        var org = Open();
        var sU = AddSession("");
        var sA = AddSession("ws-a");
        var (tag, rev1) = org.CreateTag(0, "实现", sessions);
        var rev2 = org.SetSessionTags(rev1, sA, [tag.Id], sessions);
        var (g, rev3) = org.CreateGroup(rev2, "组", [sU, sA], tag.Id, sessions);

        gate.AllowsChange = false;

        // Reads, preferred resolution, and @ reference still work
        var snap = org.ReadSnapshot(sessions);
        Assert.False(snap.OrganizationBroken);
        Assert.Single(snap.Groups);
        Assert.Equal(sA, org.ResolvePreferred(sessions, g.Id));
        Assert.True(org.CanReference(sessions, sessions[sU], sessions[sA]));

        // Organization writes blocked with STORAGE_PAUSED
        var err = Assert.Throws<DeskError>(() => org.RenameGroup(rev3, g.Id, "改名", sessions));
        Assert.Equal(StorageRules.Code, err.Code);
    }

    [Fact]
    public void DisbandAndRestoreGroup_ValidatesSingleMembershipAndCrossProject()
    {
        var org = Open();
        var sU = AddSession("");
        var sA = AddSession("ws-a");
        var sArch = AddSession("ws-a", archived: true);
        var sB = AddSession("ws-b");

        var (tag, rev1) = org.CreateTag(0, "设计", sessions);
        var rev2 = org.SetSessionTags(rev1, sU, [tag.Id], sessions);
        var (g, rev3) = org.CreateGroup(rev2, "原组", [sU, sA], tag.Id, sessions);
        // Simulate sArch already being a member before it was archived
        sessions[sArch] = sessions[sArch] with { Archived = false };
        var (_, rev4) = org.AddToGroup(rev3, g.Id, [sArch], sessions);
        sessions[sArch] = sessions[sArch] with { Archived = true };

        var (rev5, disbandSnap) = org.DisbandGroup(rev4, g.Id, sessions);
        var afterDisband = org.ReadSnapshot(sessions);
        Assert.Empty(afterDisband.Groups);
        Assert.Equal([tag.Id], afterDisband.SessionTags[sU]); // tags preserved

        // Undo restore succeeds including the already-archived member
        var (restored, rev6) = org.RestoreGroup(rev5, disbandSnap, sessions);
        Assert.Equal(g.Id, restored.Id);
        Assert.Equal("ws-a", restored.AnchoredWorkspace);
        Assert.Equal(3, org.ReadSnapshot(sessions).Memberships.Count);

        // Disband again, then rebind sU to ws-b -> RestoreGroup must reject CROSS_PROJECT!
        var (rev7, disbandSnap2) = org.DisbandGroup(rev6, g.Id, sessions);
        sessions[sU] = sessions[sU] with { Workspace = "ws-b" };
        var cross = Assert.Throws<DeskError>(() => org.RestoreGroup(rev7, disbandSnap2, sessions));
        Assert.Equal("CROSS_PROJECT", cross.Code);

        // Put sA in another group -> RestoreGroup rejects CONFLICT (single membership)
        sessions[sU] = sessions[sU] with { Workspace = "" };
        var (_, rev8) = org.CreateGroup(rev7, "别组", [sA], null, sessions);
        var conflict = Assert.Throws<DeskError>(() => org.RestoreGroup(rev8, disbandSnap2, sessions));
        Assert.Equal("CONFLICT", conflict.Code);
        Assert.NotNull(sB);
    }

    [Fact]
    public void ValidateArchiveGroup_ChecksRevision_ExactMembers_Seqs_AndBusyOrOrphan()
    {
        var org = Open();
        var s1 = AddSession("ws-a", busy: false);
        var s2 = AddSession("ws-a", busy: true);
        var sArch = AddSession("ws-a", archived: false);
        var (g, rev) = org.CreateGroup(0, "归档组", [s1, s2, sArch], null, sessions);
        sessions[sArch] = sessions[sArch] with { Archived = true };

        var seqs = new Dictionary<string, long> { [s1] = 3, [s2] = 5, [sArch] = 2 };
        var noOrphans = new HashSet<string>(StringComparer.Ordinal);

        // Wrong orgRevision -> STALE
        var v1 = org.ValidateArchiveGroup(rev - 1, g.Id, [new(s1, 3), new(s2, 5)], sessions, seqs, noOrphans);
        Assert.Equal("STALE", v1.ErrorCode);

        // Missing active member -> STALE
        var v2 = org.ValidateArchiveGroup(rev, g.Id, [new(s1, 3)], sessions, seqs, noOrphans);
        Assert.Equal("STALE", v2.ErrorCode);

        // Wrong member seq -> STALE
        var v3 = org.ValidateArchiveGroup(rev, g.Id, [new(s1, 2), new(s2, 5)], sessions, seqs, noOrphans);
        Assert.Equal("STALE", v3.ErrorCode);

        // Busy member -> BUSY with conflict list
        var v4 = org.ValidateArchiveGroup(rev, g.Id, [new(s1, 3), new(s2, 5)], sessions, seqs, noOrphans);
        Assert.Equal("BUSY", v4.ErrorCode);
        Assert.Equal([s2], v4.BusySessions);

        // Orphan member -> BUSY
        sessions[s2] = sessions[s2] with { Busy = false };
        var v5 = org.ValidateArchiveGroup(rev, g.Id, [new(s1, 3), new(s2, 5)], sessions, seqs, new HashSet<string> { s1 });
        Assert.Equal("BUSY", v5.ErrorCode);
        Assert.Equal([s1], v5.BusySessions);

        // All clear -> returns exact active non-archived non-broken targets (excludes sArch!)
        var v6 = org.ValidateArchiveGroup(rev, g.Id, [new(s1, 3), new(s2, 5)], sessions, seqs, noOrphans);
        Assert.True(v6.Ok);
        Assert.Equal(2, v6.TargetSessions.Length);
        Assert.DoesNotContain(sArch, v6.TargetSessions);
    }
}
