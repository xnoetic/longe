using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Memory;
using Xunit;

namespace Longe.Agent.Tests;

// D-113, R-12, R-58 (#303). Two-phase session deletion reservation, concurrent op blocks,
// precondition enforcement, cross-session handle misuse, step-by-step crash recovery, clean
// shutdown draining, subordinate data cascade (sidecar, exclusive/shared attachments & artifacts,
// forked child independence, organization-v1.json cleanup & empty group disband, M11 archive search
// cleanup with personal memory retention), and signed-page / model exclusion.
public sealed class SessionDeletionReservationTests : IAsyncDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "longe-del-" + Wire.Id());
    private const string Owner = "signed@owner";

    public SessionDeletionReservationTests() => Directory.CreateDirectory(root);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
        return ValueTask.CompletedTask;
    }

    private sealed class SwitchableStorageGate : IStorageGate
    {
        public bool Paused { get; set; }
        public Action? BeforeChangeCheck { get; init; }
        public bool AllowsRequest => !Paused;
        public bool AllowsAutomatic => !Paused;
        public bool AllowsChange { get { BeforeChangeCheck?.Invoke(); return !Paused; } }
        public bool Report(Exception error, string domain) => false;
    }

    private sealed class ScriptModel(params Func<Turn, CancellationToken, Task<Completion>>[] steps) : IModel
    {
        private int at;
        public ModelProfile Profile { get; } = new("helper", "本地模型", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token) =>
            steps[Math.Min(at++, steps.Length - 1)](turn, token);
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, TestWire.Json), owner);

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

    private DeskBinding MakeBinding(string store, IStorageGate? storage = null) =>
        new(Owner, store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        { Storage = storage };

    private static string AttachText(AgentDesk desk, string sid, string name, string body)
    {
        var attId = Wire.Id();
        var raw = Encoding.UTF8.GetBytes(body);
        var snap = Call(desk, "snapshot", new { session = sid });
        Call(desk, "attach", new
        {
            session = sid,
            id = attId,
            version = snap.GetProperty("draftVersion").GetInt64(),
            name,
            type = "text/plain",
            size = raw.Length,
            offset = 0,
            data = Convert.ToBase64String(raw)
        });
        return attId;
    }

    // D-113 / R-12. A second writer can finish between the offline pre-read and lease acquisition.
    [Fact]
    public void OfflineDeletion_RejectsNewerArchivedRevisionBeforePublishingMarker()
    {
        var sid = Wire.Id();
        long confirmed;
        using (var seed = new Journal(root, Owner, TimeProvider.System))
        {
            var session = seed.Create(sid);
            seed.Append(session, new Note("archive"));
            confirmed = session.Seq;
        }
        var checks = 0;
        var gate = new SwitchableStorageGate
        {
            BeforeChangeCheck = () =>
            {
                // The first check precedes the read. At the full eligibility check, finish another edit.
                if (++checks != 2) return;
                using var writer = new Journal(root, Owner, TimeProvider.System);
                writer.Append(writer.Read(sid), new Note("draft", "另一处刚更新的草稿"));
            }
        };
        Assert.Equal("STALE", Assert.Throws<DeskError>(() =>
            AgentDesk.DeleteArchivedSessionOffline(root, sid, confirmed, [Owner], gate)).Code);
        using var observed = new Journal(root, Owner, TimeProvider.System);
        Assert.False(observed.IsDeletionReserved(sid));
        Assert.Equal("另一处刚更新的草稿", observed.Read(sid).Draft);
    }

    // D-113 / R-12, T15. The readable prefix alone cannot authorize deleting the torn tail.
    [Fact]
    public void Journal_RejectsReadOnlyArchiveWithoutRemovingTail()
    {
        var sid = Wire.Id();
        using (var seed = new Journal(root, Owner, TimeProvider.System))
            seed.Append(seed.Create(sid), new Note("archive"));
        var events = Path.Combine(root, sid + ".events");
        File.AppendAllText(events, "partial");
        var before = File.ReadAllBytes(events);
        using var journal = new Journal(root, Owner, TimeProvider.System);
        Assert.Equal("READ_ONLY", Assert.Throws<DeskError>(() => journal.ReserveDeletion(sid)).Code);
        Assert.False(journal.IsDeletionReserved(sid));
        Assert.Equal(before, File.ReadAllBytes(events));
    }

    // D-113 / R-12. A newer completed turn does not settle an earlier unknown result.
    [Fact]
    public void Journal_RejectsUnresolvedOperationFromEarlierTurn()
    {
        using var journal = new Journal(root, Owner, TimeProvider.System);
        var s = journal.Create(Wire.Id());
        var doc = new DocumentFact("previous", "a.md", "key", "old", "new", "b1", "utf8-lf", OperationState.Unknown);
        journal.Append(s, new Note("accepted", "edit", Wire.Id(), JobState.Accepted, Wire.Id(), Wire.Id()));
        journal.Append(s, new Note("interrupt", "interrupted", s.Task, JobState.Interrupted, Document: doc));
        journal.Append(s, new Note("accepted", "read", Wire.Id(), JobState.Accepted, Wire.Id(), Wire.Id()));
        journal.Append(s, new Note("answer", "done", s.Task, JobState.Completed));
        journal.Append(s, new Note("archive"));
        Assert.Null(s.Document);
        Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => journal.ReserveDeletion(s.Id)).Code);
        Assert.False(journal.IsDeletionReserved(s.Id));
    }

    [Fact]
    public void Journal_ReservationBlocksWritesAllowsReadAndRejectsMisuseOrDuplicateCommit()
    {
        var store = Path.Combine(root, "journal-basic");
        using var log = new Journal(store, Owner, TimeProvider.System);
        Assert.True(log.Capabilities.CanDelete);

        var s1Id = Wire.Id();
        var s2Id = Wire.Id();
        var s1 = log.Create(s1Id);
        log.Append(s1, new Note("accepted", "第一轮", Wire.Id(), JobState.Accepted, Wire.Id(), Wire.Id()));
        log.Append(s1, new Note("answer", "完成", s1.Task, JobState.Completed));
        log.Append(s1, new Note("archive"));
        var s2 = log.Create(s2Id);

        using var reservation = log.ReserveDeletion(s1Id);
        Assert.True(reservation.IsActive);
        Assert.Equal(s1Id, reservation.SessionId);
        Assert.True(File.Exists(Path.Combine(store, s1Id + ".deleting")));
        Assert.Equal(1, log.ActiveReservationCount);

        // Concurrent Read and Exists MUST still succeed while reserved (before Commit starts removing files).
        Assert.True(log.Exists(s1Id));
        var readWhileReserved = log.Read(s1Id);
        Assert.Equal(s1.Seq, readWhileReserved.Seq);

        // Concurrent writes targeting reserved session MUST all be rejected with DELETING.
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => log.ReserveDeletion(s1Id)).Code);
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => log.Create(s1Id)).Code);
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => log.Append(s1, new Note("draft", "blocked"))).Code);
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => log.Fork(s1, Wire.Id(), s1.Seq)).Code);

        // Forking an unrelated session into a reserved child ID MUST also be rejected.
        log.Append(s2, new Note("accepted", "s2", Wire.Id(), JobState.Accepted, Wire.Id(), Wire.Id()));
        log.Append(s2, new Note("answer", "s2 done", s2.Task, JobState.Completed));
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => log.Fork(s2, s1Id, s2.Seq)).Code);

        // Cross-session reservation handle misuse MUST be rejected and leave both sessions untouched.
        Assert.Equal("DENIED", Assert.Throws<DeskError>(() => reservation.Commit(s2Id)).Code);
        Assert.Equal("DENIED", Assert.Throws<DeskError>(() => log.CommitDeletion(reservation, s2Id)).Code);
        Assert.True(log.Exists(s1Id));
        Assert.True(log.Exists(s2Id));

        // Cross-Journal instance misuse MUST be rejected.
        using (var otherJournal = new Journal(Path.Combine(root, "other-journal"), Owner, TimeProvider.System))
        {
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => otherJournal.CommitDeletion(reservation, s1Id)).Code);
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => otherJournal.ReleaseDeletion(reservation)).Code);
        }

        // Release frees the reservation and makes s1 writable again.
        reservation.Release();
        Assert.True(reservation.IsReleased);
        Assert.False(File.Exists(Path.Combine(store, s1Id + ".deleting")));
        Assert.Equal(0, log.ActiveReservationCount);
        Assert.Equal("STALE", Assert.Throws<DeskError>(() => reservation.Commit()).Code);

        log.Append(s1, new Note("draft", "writable again"));
        Assert.Equal("writable again", log.Read(s1Id).Draft);

        // Re-reserve and commit cleanly; duplicate commit and post-commit release are rejected.
        using var commitHandle = log.ReserveDeletion(s1Id);
        commitHandle.Commit();
        Assert.True(commitHandle.IsCommitted);
        Assert.Equal("STALE", Assert.Throws<DeskError>(() => commitHandle.Commit()).Code);
        Assert.Equal("DELETING", Assert.Throws<DeskError>(() => commitHandle.Release()).Code);
        Assert.False(log.Exists(s1Id));
        Assert.Equal("NO_SESSION", Assert.Throws<DeskError>(() => log.Read(s1Id)).Code);
        Assert.False(File.Exists(Path.Combine(store, s1Id + ".deleting")));
    }

    [Fact]
    public async Task AgentDesk_BlocksOrganizeForkCompressCreateDuringActiveReservationAndAllowsSnapshotRead()
    {
        var store = Path.Combine(root, "desk-concurrent");
        var model = new ScriptModel((_, _) => Task.FromResult(new Completion("回复内容", [], new(10, 5))));
        var journal = new Journal(store, Owner, TimeProvider.System);
        await using var desk = new AgentDesk(MakeBinding(store), [new PracticeModel(), model], journal: journal);

        var sid = Wire.Id();
        Call(desk, "create", new { session = sid });
        var snap = Call(desk, "snapshot", new { session = sid });
        Call(desk, "route", new { session = sid, expected = snap.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        snap = Call(desk, "snapshot", new { session = sid });
        Call(desk, "draft", new { session = sid, version = snap.GetProperty("draftVersion").GetInt64(), text = "hello" });
        snap = Call(desk, "snapshot", new { session = sid });
        Call(desk, "submit", new
        {
            session = sid,
            request = Wire.Id(),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "helper",
            text = "hello",
            write = false
        });
        var done = await WaitIdle(desk, sid);
        var seq = done.GetProperty("seq").GetInt64();

        Call(desk, "organize", new { session = sid, expected = seq, action = "archive" });
        seq = Call(desk, "snapshot", new { session = sid }).GetProperty("seq").GetInt64();
        using (var res = journal.ReserveDeletion(sid))
        {
            // Read-only snapshot stays available before Commit begins removing files.
            var readSnap = Call(desk, "snapshot", new { session = sid });
            Assert.Equal(seq, readSnap.GetProperty("seq").GetInt64());

            // Organize, organization, fork, compress, create all reject with DELETING.
            Assert.Equal("DELETING", Assert.Throws<DeskError>(() =>
                Call(desk, "organize", new { session = sid, expected = seq, action = "rename", text = "新名字" })).Code);
            Assert.Equal("DELETING", Assert.Throws<DeskError>(() =>
                Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = 0L, name = "组", sessions = new[] { sid } })).Code);
            Assert.Equal("DELETING", Assert.Throws<DeskError>(() =>
                Call(desk, "fork", new { session = sid, expected = seq, child = Wire.Id(), through = seq })).Code);
            Assert.Equal("DELETING", Assert.Throws<DeskError>(() =>
                Call(desk, "compress", new { session = sid, expected = seq })).Code);
            Assert.Equal("DELETING", Assert.Throws<DeskError>(() =>
                Call(desk, "create", new { session = sid })).Code);

            res.Release();
        }
    }

    [Theory]
    [InlineData("delete:reserve", true)]
    [InlineData("delete:afterReserve", false)]
    [InlineData("delete:beforeSidecar", false)]
    [InlineData("delete:beforeHead", false)]
    [InlineData("delete:beforeEvents", false)]
    [InlineData("delete:beforeMarker", false)]
    public void CrashAtEveryDeletionStep_RecoversCleanlyWithZeroCorruption(string faultPoint, bool expectPresent)
    {
        var store = Path.Combine(root, "crash-" + faultPoint.Replace(':', '-'));
        var sid = Wire.Id();
        var sidecarSnap = ActiveWorkSnapshot.Empty(2, 0) with { OriginalRequest = new("keep me", 2) };

        using (var setup = new Journal(store, Owner, TimeProvider.System))
        {
            var s = setup.Create(sid);
            setup.Append(s, new Note("draft", "persisted draft"));
            setup.Append(s, new Note("archive"));
            Assert.True(ActiveWorkSidecar.TrySave(store, sid, sidecarSnap, storage: null));
        }

        // Inject one-shot crash at the exact fault point.
        var tripped = false;
        using (var crashing = new Journal(store, Owner, TimeProvider.System)
        {
            Fault = point =>
            {
                if (point == faultPoint && !tripped)
                {
                    tripped = true;
                    throw new IOException("simulated crash at " + point);
                }
            }
        })
        {
            if (faultPoint is "delete:reserve" or "delete:afterReserve")
            {
                Assert.Throws<IOException>(() => crashing.ReserveDeletion(sid));
            }
            else
            {
                using var res = crashing.ReserveDeletion(sid);
                Assert.Throws<IOException>(() => res.Commit());
            }
        }

        // Before recovery: read-only observer NEVER sees HISTORY_BROKEN at any crash point!
        using (var readOnlyObserver = new Journal(store, Owner, TimeProvider.System))
        {
            if (faultPoint == "delete:beforeMarker")
            {
                Assert.DoesNotContain(sid, readOnlyObserver.List());
                Assert.Equal("NO_SESSION", Assert.Throws<DeskError>(() => readOnlyObserver.Read(sid)).Code);
            }
            else
            {
                var seen = readOnlyObserver.Read(sid);
                Assert.Equal("persisted draft", seen.Draft);
            }
        }

        // Restart recovery via writer Own() / CompletePendingDeletions().
        using (var recovered = new Journal(store, Owner, TimeProvider.System))
        {
            var count = recovered.CompletePendingDeletions();
            Assert.Equal(expectPresent ? 0 : 1, count);
            Assert.False(File.Exists(Path.Combine(store, sid + ".deleting")));

            if (expectPresent)
            {
                Assert.Contains(sid, recovered.List());
                var intact = recovered.Read(sid);
                Assert.Equal("persisted draft", intact.Draft);
                Assert.True(File.Exists(ActiveWorkSidecar.PathFor(store, sid)));
            }
            else
            {
                Assert.DoesNotContain(sid, recovered.List());
                Assert.Equal("NO_SESSION", Assert.Throws<DeskError>(() => recovered.Read(sid)).Code);
                Assert.False(File.Exists(Path.Combine(store, sid + ".events")));
                Assert.False(File.Exists(Path.Combine(store, sid + ".head")));
                Assert.False(File.Exists(ActiveWorkSidecar.PathFor(store, sid)));
            }
        }
    }

    [Fact]
    public async Task OrphanHeadWithDeletingMarker_ReadOnlyReturnsNoSessionAndAgentDeskBootRecoversCleanly()
    {
        var store = Path.Combine(root, "orphan-head");
        var sid = Wire.Id();
        using (var setup = new Journal(store, Owner, TimeProvider.System))
        {
            setup.Create(sid);
        }
        // Simulate crash state where .events is gone, orphan .head remains, and .deleting is present.
        File.Delete(Path.Combine(store, sid + ".events"));
        File.WriteAllText(Path.Combine(store, sid + ".deleting"), """{"version":1}""");

        using (var reader = new Journal(store, Owner, TimeProvider.System))
        {
            Assert.DoesNotContain(sid, reader.List());
            Assert.Equal("NO_SESSION", Assert.Throws<DeskError>(() => reader.Read(sid)).Code);
        }

        // Booting AgentDesk automatically sweeps *.deleting + orphan .head without reporting broken rows.
        await using var desk = new AgentDesk(MakeBinding(store), [new PracticeModel()]);
        var list = Call(desk, "list", new { });
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        Assert.False(File.Exists(Path.Combine(store, sid + ".head")));
        Assert.False(File.Exists(Path.Combine(store, sid + ".deleting")));
    }

    [Fact]
    public async Task Shutdown_JournalAndAgentDeskDisposeDrainReservationsWithoutLeavingDeletingMarkers()
    {
        var store = Path.Combine(root, "shutdown-drain");
        var sid = Wire.Id();

        using (var log = new Journal(store, Owner, TimeProvider.System))
        {
            log.Append(log.Create(sid), new Note("archive"));
            var leaked = log.ReserveDeletion(sid); // deliberately not disposed before Journal.Dispose()
            Assert.True(leaked.IsActive);
            Assert.True(File.Exists(Path.Combine(store, sid + ".deleting")));
            Assert.Equal(1, log.ActiveReservationCount);
        }

        // After Journal.Dispose(): zero *.deleting files remain, and session is intact!
        Assert.Empty(Directory.GetFiles(store, "*.deleting"));
        using (var reopen = new Journal(store, Owner, TimeProvider.System))
        {
            Assert.True(reopen.Exists(sid));
            Assert.Equal(2, reopen.Read(sid).Seq);
            Assert.True(reopen.Read(sid).Archived);
            Assert.Equal(0, reopen.ActiveReservationCount);
        }

        // Same via AgentDesk.DisposeAsync()
        var journal2 = new Journal(store, Owner, TimeProvider.System);
        var desk = new AgentDesk(MakeBinding(store), [new PracticeModel()], journal: journal2);
        var res2 = journal2.ReserveDeletion(sid);
        Assert.True(File.Exists(Path.Combine(store, sid + ".deleting")));
        await desk.DisposeAsync();
        Assert.True(res2.IsReleased);
        Assert.Empty(Directory.GetFiles(store, "*.deleting"));
    }

    [Fact]
    public async Task Preconditions_RejectUnarchivedBusyUnresolvedPendingAndStoragePausedWithoutStoppingTasks()
    {
        var store = Path.Combine(root, "preconditions");
        var gate = new SwitchableStorageGate();
        var modelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var model = new ScriptModel(async (_, ct) =>
        {
            modelStarted.TrySetResult();
            await releaseModel.Task.WaitAsync(ct);
            return new Completion("任务正常结束。", [], new(10, 5));
        });

        await using var desk = new AgentDesk(MakeBinding(store, gate), [new PracticeModel(), model]);

        // 1. Unarchived session -> NOT_ARCHIVED
        var sUnarchived = Wire.Id();
        Call(desk, "create", new { session = sUnarchived });
        var snapUnarch = Call(desk, "snapshot", new { session = sUnarchived });
        Assert.Equal("NOT_ARCHIVED", Assert.Throws<DeskError>(() =>
            desk.DeleteArchivedSession(sUnarchived, snapUnarch.GetProperty("seq").GetInt64())).Code);

        // 2. Running task -> BUSY (and MUST NOT stop the running task!)
        var sBusy = Wire.Id();
        Call(desk, "create", new { session = sBusy });
        var snapBusy = Call(desk, "snapshot", new { session = sBusy });
        Call(desk, "route", new { session = sBusy, expected = snapBusy.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        snapBusy = Call(desk, "snapshot", new { session = sBusy });
        Call(desk, "draft", new { session = sBusy, version = snapBusy.GetProperty("draftVersion").GetInt64(), text = "running" });
        snapBusy = Call(desk, "snapshot", new { session = sBusy });
        Call(desk, "submit", new
        {
            session = sBusy,
            request = Wire.Id(),
            expected = snapBusy.GetProperty("seq").GetInt64(),
            draftVersion = snapBusy.GetProperty("draftVersion").GetInt64(),
            revision = snapBusy.GetProperty("revision").GetString(),
            model = "helper",
            text = "running",
            write = false
        });
        await modelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var busySeq = Call(desk, "snapshot", new { session = sBusy }).GetProperty("seq").GetInt64();
        // Even if not archived yet, we also check an archived+busy session via raw journal below;
        // here verifying unarchived running task is refused and stays running.
        Assert.Throws<DeskError>(() => desk.DeleteArchivedSession(sBusy, busySeq));
        Assert.True(Call(desk, "snapshot", new { session = sBusy }).GetProperty("busy").GetBoolean());
        releaseModel.SetResult();
        var doneBusy = await WaitIdle(desk, sBusy);
        Assert.Equal("completed", doneBusy.GetProperty("phase").GetString());

        // 3. STORAGE_PAUSED -> STORAGE_PAUSED on archived idle session
        Call(desk, "organize", new { session = sBusy, expected = doneBusy.GetProperty("seq").GetInt64(), action = "archive" });
        var archivedSeq = Call(desk, "snapshot", new { session = sBusy }).GetProperty("seq").GetInt64();
        gate.Paused = true;
        Assert.Equal("STORAGE_PAUSED", Assert.Throws<DeskError>(() =>
            desk.DeleteArchivedSession(sBusy, archivedSeq)).Code);
        gate.Paused = false;

        // 4. Stale expectedSeq -> STALE
        Assert.Equal("STALE", Assert.Throws<DeskError>(() =>
            desk.DeleteArchivedSession(sBusy, archivedSeq - 1)).Code);

        // 5. Missing session -> NO_SESSION
        Assert.Equal("NO_SESSION", Assert.Throws<DeskError>(() =>
            desk.DeleteArchivedSession(Wire.Id(), 1)).Code);

        // 6. Archived session with unresolved Issuing/Unknown op -> RESULT_UNKNOWN;
        //    Archived session with pending Review decision -> PENDING;
        //    Archived session with orphan busy phase -> BUSY.
        await desk.DisposeAsync();

        var sUnknown = Wire.Id();
        var sIssuing = Wire.Id();
        var sPendingDoc = Wire.Id();
        var sOrphanBusy = Wire.Id();
        long seqUnknown, seqIssuing, seqPendingDoc, seqOrphanBusy;
        using (var j = new Journal(store, Owner, TimeProvider.System))
        {
            var docUnknown = new DocumentFact("op-unk", "a.md", "k1", "h0", "h1", "b1", "utf8-lf", OperationState.Unknown);
            var u = j.Create(sUnknown);
            var t1 = Wire.Id();
            j.Append(u, new Note("accepted", "edit", t1, JobState.Accepted, Wire.Id(), Wire.Id()));
            j.Append(u, new Note("interrupt", "interrupted", t1, JobState.Interrupted, Document: docUnknown));
            j.Append(u, new Note("archive"));
            seqUnknown = u.Seq;

            var docIssuing = new DocumentFact("op-iss", "a.md", "k1", "h0", "h1", "b1", "utf8-lf", OperationState.Issuing);
            var iss = j.Create(sIssuing);
            var t2 = Wire.Id();
            j.Append(iss, new Note("accepted", "edit", t2, JobState.Accepted, Wire.Id(), Wire.Id()));
            j.Append(iss, new Note("interrupt", "interrupted", t2, JobState.Interrupted, Document: docIssuing));
            j.Append(iss, new Note("archive"));
            seqIssuing = iss.Seq;

            var docReview = new DocumentFact("op-rev", "a.md", "k1", "h0", "h1", "b1", "utf8-lf", OperationState.Review);
            var p = j.Create(sPendingDoc);
            var t3 = Wire.Id();
            j.Append(p, new Note("accepted", "edit", t3, JobState.Accepted, Wire.Id(), Wire.Id()));
            j.Append(p, new Note("review", "pending approval", t3, JobState.Stopped, Document: docReview));
            j.Append(p, new Note("archive"));
            seqPendingDoc = p.Seq;

            var b = j.Create(sOrphanBusy);
            var t4 = Wire.Id();
            j.Append(b, new Note("accepted", "still busy", t4, JobState.Accepted, Wire.Id(), Wire.Id()));
            j.Append(b, new Note("archive"));
            seqOrphanBusy = b.Seq;

            // D-113 / R-12. Check Journal directly, before the desk's own admission checks.
            var unarchived = j.Create(Wire.Id());
            var cases = new[]
            {
                (unarchived, "NOT_ARCHIVED"), (b, "BUSY"), (u, "RESULT_UNKNOWN"),
                (iss, "RESULT_UNKNOWN"), (p, "PENDING")
            };
            using var observer = new Journal(store, Owner, TimeProvider.System);
            foreach (var (session, code) in cases)
            {
                var head = session.Head;
                Assert.Equal(code, Assert.Throws<DeskError>(() => j.ReserveDeletion(session.Id)).Code);
                Assert.False(j.IsDeletionReserved(session.Id));
                Assert.Equal(head, observer.Read(session.Id).Head);
            }
            Assert.Equal(0, j.ActiveReservationCount);
        }

        await using var desk2 = new AgentDesk(MakeBinding(store, gate), [new PracticeModel()]);
        Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => desk2.DeleteArchivedSession(sUnknown, seqUnknown)).Code);
        Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => desk2.DeleteArchivedSession(sIssuing, seqIssuing)).Code);
        Assert.Equal("PENDING", Assert.Throws<DeskError>(() => desk2.DeleteArchivedSession(sPendingDoc, seqPendingDoc)).Code);
        Assert.Equal("BUSY", Assert.Throws<DeskError>(() => desk2.DeleteArchivedSession(sOrphanBusy, seqOrphanBusy)).Code);

        // Signed page Invoke() and trusted authority Invoke() CANNOT trigger session deletion; no model tool exists.
        foreach (var op in new[] { "deleteSession", "deleteArchivedSession", "delete", "removeSession" })
        {
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() =>
                Call(desk2, op, new { session = sBusy, expected = archivedSeq }, owner: false)).Code);
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() =>
                Call(desk2, op, new { session = sBusy, expected = archivedSeq }, owner: true)).Code);
        }
        var toolNames = Call(desk2, "snapshot", new { session = sBusy })
            .GetProperty("toolSchemas").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToArray();
        Assert.DoesNotContain(toolNames, n => n != null && n.Contains("delete", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteArchivedSession_CascadesAllSubordinatesProtectsForkSharedAndRetainsPersonalMemory()
    {
        var store = Path.Combine(root, "cascade");
        var projectDir = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
        var uniqueKeyword = "UNIQUE_CASCADE_TOKEN_987654";

        var model = new ScriptModel(
            // Turn 1 in parent: run_command producing a large output artifact (materialized to artifacts/)
            (_, _) => Task.FromResult(new Completion("", [
                new ToolCall("c1", "run_command", JsonSerializer.Serialize(new
                {
                    command = "python3 -c \"for i in range(900): print(f'DEL_ART_{i:04d}_' + 'Z'*60)\"",
                    timeoutSeconds = 20
                }))
            ], new(10, 5))),
            (_, _) => Task.FromResult(new Completion($"已处理 {uniqueKeyword} 并生成产物。", [], new(10, 5))),
            // Turn 2 in parent: second message with exclusive attachment
            (_, _) => Task.FromResult(new Completion("收到独占附件。", [], new(10, 5))));

        await using var desk = new AgentDesk(MakeBinding(store), [new PracticeModel(), model]);

        // Create parent session with project + full access + model
        var parentId = Wire.Id();
        Call(desk, "create", new { session = parentId });
        var snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "project", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), root = projectDir }, owner: true);
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "route", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "access", new { session = parentId, expected = snap.GetProperty("seq").GetInt64(), mode = "full" }, owner: true);

        // Turn 1: send shared attachment + generate command output artifact
        var sharedAttId = AttachText(desk, parentId, "shared.txt", "SHARED_FORK_ATTACHMENT_BODY");
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "draft", new { session = parentId, version = snap.GetProperty("draftVersion").GetInt64(), text = $"请记住 {uniqueKeyword}" });
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "submit", new
        {
            session = parentId,
            request = Wire.Id(),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "helper",
            text = $"请记住 {uniqueKeyword}",
            write = false,
            attachments = new[] { sharedAttId }
        });
        var done1 = await WaitIdle(desk, parentId);
        var forkExpected = done1.GetProperty("seq").GetInt64();
        var sharedArtifactId = done1.GetProperty("history").EnumerateArray()
            .Select(e => e.GetProperty("item"))
            .Where(e => e.GetProperty("kind").GetString() == "toolResult" && e.TryGetProperty("artifacts", out _))
            .Select(e => e.GetProperty("artifacts")[0].GetProperty("artifactId").GetString()!)
            .Single();

        // Fork self-contained child session (inherits sharedAttId & sharedArtifactId)
        var childId = Wire.Id();
        var forkRes = Call(desk, "fork", new { session = parentId, expected = forkExpected, child = childId });
        var forkBoundary = forkRes.GetProperty("seq").GetInt64();

        // Turn 2 in parent ONLY: exclusive sent attachment + exclusive command artifact (different content)
        var exclusiveSentAttId = AttachText(desk, parentId, "exclusive-sent.txt", "EXCLUSIVE_SENT_BODY");
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "draft", new { session = parentId, version = snap.GetProperty("draftVersion").GetInt64(), text = "第二轮独占消息" });
        snap = Call(desk, "snapshot", new { session = parentId });
        Call(desk, "submit", new
        {
            session = parentId,
            request = Wire.Id(),
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "helper",
            text = "第二轮独占消息",
            write = false,
            attachments = new[] { exclusiveSentAttId }
        });
        var done2 = await WaitIdle(desk, parentId);

        // Also attach an exclusive unsent draft attachment to parent before archiving
        var exclusiveDraftAttId = AttachText(desk, parentId, "exclusive-draft.txt", "EXCLUSIVE_DRAFT_BODY");

        // Write an ActiveWorkSidecar for parent
        var sidecarSnap = ActiveWorkSnapshot.Empty(done2.GetProperty("seq").GetInt64(), 0)
            with { OriginalRequest = new("sidecar", 2) };
        Assert.True(ActiveWorkSidecar.TrySave(store, parentId, sidecarSnap, storage: null));
        Assert.True(File.Exists(ActiveWorkSidecar.PathFor(store, parentId)));

        // Also seed an exclusive controlled artifact directly owned by parentId (not in childId)
        var artStore = new ArtifactStore(Path.Combine(store, "artifacts"), Owner);
        string exclusiveArtId, exclusiveArtDigest;
        using (var jRead = new Journal(store, Owner, TimeProvider.System))
        {
            var parentConv = jRead.Read(parentId);
            var (exRef, _) = artStore.MaterializeCommandOutput(
                parentConv, AccessGrant.Empty(parentConv.Workspace, parentConv.Model),
                "exclusive-step", "echo exclusive", new string('E', 12000), 0, 0);
            exclusiveArtId = exRef!.ArtifactId;
            exclusiveArtDigest = exRef.Digest;
        }
        Assert.True(File.Exists(Path.Combine(store, "artifacts", exclusiveArtId + ".meta")));
        Assert.True(File.Exists(Path.Combine(store, "artifacts", exclusiveArtDigest + ".blob")));

        // Organization: create tag + tag parent + create a solo group for parent (so deleting parent auto-disbands it!)
        var tagRes = Call(desk, "organization", new { action = "createTag", expectedOrgRevision = 0L, name = "待清理" });
        var tagId = tagRes.GetProperty("tag").GetProperty("id").GetString()!;
        var orgRev = tagRes.GetProperty("orgRevision").GetInt64();

        var setTagRes = Call(desk, "organization", new { action = "setSessionTags", expectedOrgRevision = orgRev, session = parentId, tagIds = new[] { tagId } });
        orgRev = setTagRes.GetProperty("orgRevision").GetInt64();

        var grpRes = Call(desk, "organization", new { action = "createGroup", expectedOrgRevision = orgRev, name = "单成员组", sessions = new[] { parentId } });
        var soloGroupId = grpRes.GetProperty("group").GetProperty("id").GetString()!;

        // M11: create a personal memory sourced from parentId, AND verify parentId is hittable by archive search
        var memCreate = Call(desk, "memorySave", new
        {
            action = "create",
            session = parentId,
            scopeKind = "global",
            category = "preference",
            content = "我偏好简洁的中文回复风格"
        });
        Assert.True(memCreate.GetProperty("ok").GetBoolean());
        var memoryId = memCreate.GetProperty("memory").GetProperty("memoryId").GetString()!;
        Assert.Equal(parentId, memCreate.GetProperty("memory").GetProperty("sourceSessionId").GetString());

        // Confirm parentId appears in M11 past-session search BEFORE deletion (excluding childId and probing from a 3rd session)
        var probeId = Wire.Id();
        Call(desk, "create", new { session = probeId });
        var beforeFeed = desk.CollectPastSessionsForArchiveSearch(probeId);
        Assert.Contains(beforeFeed, r => r.SessionId == parentId);

        // Archive parentId, then permanently delete via trusted Host method!
        var preArchiveSeq = Call(desk, "snapshot", new { session = parentId }).GetProperty("seq").GetInt64();
        Call(desk, "organize", new { session = parentId, expected = preArchiveSeq, action = "archive" });
        var deleteSeq = Call(desk, "snapshot", new { session = parentId }).GetProperty("seq").GetInt64();

        var result = Assert.IsType<SessionDeletionResult>(desk.DeleteArchivedSession(parentId, deleteSeq));
        Assert.True(result.Deleted);
        Assert.Equal(parentId, result.SessionId);
        Assert.True(result.RemovedSidecar);
        Assert.Equal(2, result.RemovedAttachments); // exclusiveSentAttId + exclusiveDraftAttId
        Assert.Equal(1, result.KeptSharedAttachments); // sharedAttId
        Assert.Equal(1, result.RemovedArtifacts); // exclusiveArtId
        Assert.Equal(1, result.KeptSharedArtifacts); // sharedArtifactId (inherited by childId)
        Assert.True(result.RemovedFromOrganization);
        Assert.True(result.GroupDisbanded);
        Assert.Equal(soloGroupId, result.DisbandedGroupId);

        // Verify journal + sidecar + marker files of parentId are completely gone
        Assert.False(File.Exists(Path.Combine(store, parentId + ".events")));
        Assert.False(File.Exists(Path.Combine(store, parentId + ".head")));
        Assert.False(File.Exists(Path.Combine(store, parentId + ".deleting")));
        Assert.False(File.Exists(ActiveWorkSidecar.PathFor(store, parentId)));

        // Verify exclusive attachments & artifacts are gone, while shared attachment & artifact survive
        Assert.False(File.Exists(Path.Combine(store, "attachments", exclusiveSentAttId + ".bin")));
        Assert.False(File.Exists(Path.Combine(store, "attachments", exclusiveDraftAttId + ".bin")));
        Assert.True(File.Exists(Path.Combine(store, "attachments", sharedAttId + ".bin")));
        Assert.False(File.Exists(Path.Combine(store, "artifacts", exclusiveArtId + ".meta")));
        Assert.False(File.Exists(Path.Combine(store, "artifacts", exclusiveArtDigest + ".blob")));
        Assert.True(File.Exists(Path.Combine(store, "artifacts", sharedArtifactId + ".meta")));

        // Verify forked child session is self-contained, intact, and still reads the shared attachment!
        var childSnap = Call(desk, "snapshot", new { session = childId });
        Assert.Equal(forkBoundary, childSnap.GetProperty("seq").GetInt64());
        var childAtt = Call(desk, "attachment", new { session = childId, id = sharedAttId, offset = 0L });
        Assert.Equal("SHARED_FORK_ATTACHMENT_BODY",
            Encoding.UTF8.GetString(Convert.FromBase64String(childAtt.GetProperty("data").GetString()!)));

        // Verify organization catalog removed parentId and auto-disbanded soloGroupId
        var listAfter = Call(desk, "list", new { });
        Assert.Empty(listAfter.GetProperty("groups").EnumerateArray());
        var sessionsAfter = listAfter.GetProperty("sessions").EnumerateArray().ToArray();
        Assert.DoesNotContain(sessionsAfter, s => s.GetProperty("session").GetString() == parentId);
        Assert.DoesNotContain(sessionsAfter, s => s.TryGetProperty("broken", out var b) && b.GetBoolean());

        // Verify M11 past-session search NO LONGER returns parentId, while personal memory is RETAINED and readable!
        var afterFeed = desk.CollectPastSessionsForArchiveSearch(probeId);
        Assert.DoesNotContain(afterFeed, r => r.SessionId == parentId);
        var searchService = new SessionArchiveSearchService(new DesktopSessionArchiveSource(desk.CollectPastSessionsForArchiveSearch));
        var searchRes = await searchService.SearchAsync(new PastSessionSearchRequest(
            ActorPartition: MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, projectDir),
            Query: "第二轮独占消息",
            Limit: 5,
            CurrentSessionIncognito: false,
            TargetModelMaxLevel: SensitivityLevel.Secret,
            CrossClientSessionRead: false,
            AllowCrossProjectFromHostPolicy: true,
            CurrentSessionId: probeId));
        Assert.DoesNotContain(searchRes.Matches, m => m.SessionId == parentId);

        var memList = Call(desk, "memoryList", new { session = probeId });
        var survivingMem = Assert.Single(memList.GetProperty("memories").EnumerateArray());
        Assert.Equal(memoryId, survivingMem.GetProperty("memoryId").GetString());
        Assert.Equal("我偏好简洁的中文回复风格", survivingMem.GetProperty("content").GetString());
        Assert.Equal(parentId, survivingMem.GetProperty("sourceSessionId").GetString());

        // InspectLiveStorage reports zero damaged rows and zero references to parentId
        var live = desk.InspectLiveStorage();
        Assert.DoesNotContain(live.Sessions, s => s.SessionId == parentId);
        Assert.DoesNotContain(live.Sessions, s => s.Damaged);
    }
}
