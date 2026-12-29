using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// Collaboration CR-1..CR-4, CR-12 · D-25 · D-105 · #71.
// Mirrors Formal.WorkOwnership 1-to-1. LeaseEpoch is a per-scope write-lease epoch,
// distinct from Host T-15 application instance Generation.
[System.Text.Json.Serialization.JsonConverter(typeof(LeaseStateJson))]
internal enum LeaseState { Free, Held, Expired, Released }
internal enum LeaseAction { Claim, Renew, Release, Expire, Transfer }
internal enum WorkActor { Exec1, Exec2, Supervisor }
internal enum WorkScope { ScopeA, ScopeB }
internal enum OpMatch { Fresh, SameArgs, DiffArgs }

internal readonly record struct LeaseStepResult(bool Accepted, LeaseState State, long Epoch, WorkActor? Holder);

internal enum WriteOutcome
{
    Committed,
    Replayed,
    RejectedConflict,
    RejectedStaleEpoch,
    RejectedUnheld,
    RejectedUnknownPending,
    RejectedRoleDenied
}

internal enum HandoffOutcome
{
    Accepted,
    DeniedTerminalReopen,
    DeniedMissingCheckpoint,
    DeniedMissingGrant,
    DeniedRole
}

internal static class WorkOwnershipDecisions
{
    internal static bool IsWriter(WorkActor actor) => actor is WorkActor.Exec1 or WorkActor.Exec2;

    // CR-1, CR-3: Formal.WorkOwnership.stepLease
    public static LeaseStepResult StepLease(
        LeaseState state, long epoch, WorkActor? holder,
        WorkActor reqActor, long reqEpoch, LeaseAction action,
        bool humanTakeover)
    {
        return (state, action) switch
        {
            (LeaseState.Free or LeaseState.Expired or LeaseState.Released, LeaseAction.Claim)
                when IsWriter(reqActor) => new(true, LeaseState.Held, epoch + 1, reqActor),
            (LeaseState.Held, LeaseAction.Renew)
                when IsWriter(reqActor) && holder == reqActor && reqEpoch == epoch =>
                    new(true, LeaseState.Held, epoch, holder),
            (LeaseState.Held, LeaseAction.Release)
                when holder == reqActor && reqEpoch == epoch =>
                    new(true, LeaseState.Released, epoch, null),
            (LeaseState.Held, LeaseAction.Expire) =>
                new(true, LeaseState.Expired, epoch, null),
            (LeaseState.Held, LeaseAction.Transfer)
                when humanTakeover && IsWriter(reqActor) && holder != reqActor && reqEpoch == epoch =>
                    new(true, LeaseState.Held, epoch + 1, reqActor),
            _ => new(false, state, epoch, holder)
        };
    }

    // CR-1, CR-2, R-7, D-25: Formal.WorkOwnership.evaluateLeaseWrite
    public static WriteOutcome EvaluateLeaseWrite(
        LeaseState state, long currentEpoch, long reqEpoch,
        bool holderMatches, bool hasPendingUnknown,
        OpMatch opMatch, bool actorCanWrite)
    {
        if (!actorCanWrite) return WriteOutcome.RejectedRoleDenied;
        return opMatch switch
        {
            OpMatch.SameArgs => WriteOutcome.Replayed,
            OpMatch.DiffArgs => WriteOutcome.RejectedConflict,
            OpMatch.Fresh =>
                hasPendingUnknown ? WriteOutcome.RejectedUnknownPending :
                state != LeaseState.Held || !holderMatches ? WriteOutcome.RejectedUnheld :
                reqEpoch != currentEpoch ? WriteOutcome.RejectedStaleEpoch :
                WriteOutcome.Committed,
            _ => throw new InvalidDataException("Unknown OpMatch.")
        };
    }

    // CR-3: Formal.WorkOwnership.canAccessScope
    public static bool CanAccessScope(WorkScope heldScope, LeaseState heldState, WorkScope targetScope) =>
        heldScope != targetScope || heldState != LeaseState.Held;

    // CR-4, CR-12, R-3: Formal.WorkOwnership.evaluateHandoff
    public static HandoffOutcome EvaluateHandoff(
        bool taskTerminal, bool isNewRequest, bool hasValidCheckpoint,
        bool hasFreshGrant, bool roleCanExecute)
    {
        if (!roleCanExecute) return HandoffOutcome.DeniedRole;
        if (!isNewRequest) return HandoffOutcome.DeniedTerminalReopen;
        if (!hasValidCheckpoint) return HandoffOutcome.DeniedMissingCheckpoint;
        if (!hasFreshGrant) return HandoffOutcome.DeniedMissingGrant;
        return HandoffOutcome.Accepted;
    }
}

// CR-12 (#71): Handoff strictly references #64 checkpointId, owning Turn/Task, source & permission revision,
// and open operations. Never carries a free-form summary or inherits prior grants.
internal sealed record HandoffRef(
    string CheckpointId,
    string OwningTurnTaskId,
    long SourceRevision,
    string PermissionRevision,
    string[] OpenOperations,
    int SchemaVersion = 1);

internal sealed record LeaseRecord(
    int Version,
    string Owner,
    string WorkItemId,
    string TargetKey,
    LeaseState State,
    long Epoch,
    DateTimeOffset UpdatedAt,
    string? Holder = null,
    DateTimeOffset? ExpiresAt = null);

internal sealed record OperationReceipt(
    int Version,
    string Owner,
    string WorkItemId,
    string OperationId,
    string TargetKey,
    string ArgsDigest,
    string Holder,
    long Epoch,
    string Status,
    DateTimeOffset RecordedAt,
    string? ResultDigest = null,
    string? Code = null);

internal sealed record WriteAttemptRequest(
    string WorkItemId,
    string TargetKey,
    string OperationId,
    string ArgsDigest,
    string ActorId,
    bool ActorCanWrite,
    long LeaseEpoch);

internal sealed record WriteAttemptResult(WriteOutcome Outcome, OperationReceipt? Receipt, string? Code = null);

internal sealed record TaskSnapshot(string TaskId, JobState Phase, string? SnapshotId, string? PermissionRevision);

internal sealed record HandoffResult(
    HandoffOutcome Outcome,
    TaskSnapshot PreviousTask,
    TaskSnapshot? NewTask = null,
    HandoffRef? Reference = null);

// CR-1..CR-4, R-7, D-25 (#71): Extends DocumentService's single-file lock directory (`store`) with
// per-scope write leases, monotonic fencing epochs, idempotent operation receipts, and R-3 handoffs.
// Uses per-scope lock files (`<targetKey>.lease.lock`) — never a global lock.
internal sealed class WorkItemOwnership(string store, string identity, TimeProvider clock)
{
    // Matches DocumentService's exact R-7/D-25 on-disk reservation & sealed proof shape so both
    // layers share ONE publish lock per target key without duplicating locks or touching DocumentService.cs.
    internal sealed record PendingReservation(int Format, string Owner, string Operation, string Binding, string Target);
    internal sealed record PublishedProof(PendingReservation Claim, string Before, string After, string PublishedIdentity, DateTimeOffset At);
    internal sealed record SealedPublishedProof(PublishedProof Proof, string Digest);

    private readonly string root = Wire.Absolute(store);

    private string LeaseFile(string targetKey) => Path.Combine(root, targetKey + ".lease.json");
    private string LeaseLock(string targetKey) => Path.Combine(root, targetKey + ".lease.lock");
    private string PendingFile(string targetKey) => Path.Combine(root, targetKey + ".pending");
    private string ProofFile(string operationId) => Path.Combine(root, operationId + ".proof");
    private string OpFile(string operationId) => Path.Combine(root, operationId + ".op.json");
    private string OpLock(string operationId) => Path.Combine(root, operationId + ".op.lock");

    private static string RequireKey(string key) =>
        key is { Length: 64 } && key.All(char.IsAsciiHexDigitLower)
            ? key
            : throw new DeskError("BAD_INPUT");

    private static bool IsValidActor(string? actor) =>
        actor is { Length: > 0 and <= 96 } && !actor.Any(char.IsControl) && !string.IsNullOrWhiteSpace(actor);

    private LeaseRecord ReadLease(string targetKey, DateTimeOffset now)
    {
        var path = LeaseFile(targetKey);
        if (LocalPathProbe.InspectKind(path) == null)
            return new(1, identity, "", targetKey, LeaseState.Free, 0, now);
        var record = JsonSerializer.Deserialize<LeaseRecord>(Wire.Read(path, 16 * 1024), Wire.Json);
        if (record is not { Version: 1 } || record.Owner != identity || record.TargetKey != targetKey ||
            record.Epoch < 0 || record.Epoch == long.MaxValue ||
            record.State == LeaseState.Held && (!IsValidActor(record.Holder) ||
                record.ExpiresAt == null || string.IsNullOrWhiteSpace(record.WorkItemId)))
            throw new DeskError("LEDGER");
        if (record.State == LeaseState.Held && record.ExpiresAt is { } exp && now >= exp)
            return record with { State = LeaseState.Expired, Holder = null };
        return record;
    }

    private void SaveLease(LeaseRecord record) =>
        Wire.Write(LeaseFile(record.TargetKey), JsonSerializer.SerializeToUtf8Bytes(record, Wire.Json));

    private OperationReceipt? ReadReceipt(string operationId)
    {
        var path = OpFile(operationId);
        if (LocalPathProbe.InspectKind(path) == null) return null;
        var receipt = JsonSerializer.Deserialize<OperationReceipt>(Wire.Read(path, 16 * 1024), Wire.Json);
        if (receipt is not { Version: 1 } || receipt.Owner != identity || receipt.OperationId != operationId)
            throw new DeskError("LEDGER");
        return receipt;
    }

    private void SaveReceipt(OperationReceipt receipt) =>
        Wire.Write(OpFile(receipt.OperationId), JsonSerializer.SerializeToUtf8Bytes(receipt, Wire.Json));

    // R-7, D-25: A target `.pending` lock freezes the target unless its own operation left a valid `.proof`.
    // If a valid sealed proof exists, auto-release the stale `.pending` lock and return false.
    private bool HasUnresolvedPendingLock(string targetKey)
    {
        if (LocalPathProbe.InspectKind(root) == null) return false;
        var pendingPath = PendingFile(targetKey);
        var kind = LocalPathProbe.InspectKind(pendingPath);
        if (kind == null) return false;
        if (kind != LocalPathEntryKind.RegularFile) return true;
        var held = OwnerOnlyPath.CaptureFile(pendingPath, false);
        try
        {
            var claim = JsonSerializer.Deserialize<PendingReservation>(Wire.Read(pendingPath, 4096), Wire.Json);
            if (claim is not { Format: 1 } || claim.Owner != identity || claim.Target != targetKey ||
                !Wire.ValidId(claim.Operation))
                return true;
            var receiptPath = ProofFile(claim.Operation);
            if (LocalPathProbe.InspectKind(receiptPath) != LocalPathEntryKind.RegularFile) return true;
            var sealedProof = JsonSerializer.Deserialize<SealedPublishedProof>(Wire.Read(receiptPath, 8192), Wire.Json);
            var valid = sealedProof?.Proof?.Claim == claim &&
                sealedProof.Proof.PublishedIdentity is { Length: 64 } &&
                Wire.Digest(sealedProof.Proof) == sealedProof.Digest;
            if (!valid) return true;
            OwnerOnlyPath.DeleteFileStrict(pendingPath, held);
            return false;
        }
        catch (Exception ex) when (ex is JsonException or DeskError)
        {
            return true;
        }
    }

    // The exclusive create is shared with DocumentService. Checking a path and then
    // publishing without taking it would let the two writers race.
    private void ReleaseOwnClaim(PendingReservation claim)
    {
        var path = PendingFile(claim.Target);
        if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile) return;
        var held = OwnerOnlyPath.CaptureFile(path, false);
        if (JsonSerializer.Deserialize<PendingReservation>(Wire.Read(path, 4096), Wire.Json) != claim)
            return;
        OwnerOnlyPath.DeleteFileStrict(path, held);
    }

    private FileStream LockFile(string path)
    {
        OwnerOnlyPath.EnsureDirectory(root);
        var deadline = Environment.TickCount64 + 5_000;
        while (true)
        {
            try { return OwnerOnlyPath.OpenExclusiveLease(path); }
            catch (LocalPathLeaseException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(5);
            }
        }
    }

    internal LeaseRecord InspectLease(string targetKey)
    {
        RequireKey(targetKey);
        return ReadLease(targetKey, clock.GetUtcNow());
    }

    internal OperationReceipt? LookupReceipt(string operationId)
    {
        Wire.RequireId(operationId);
        return ReadReceipt(operationId);
    }

    internal (bool Accepted, LeaseRecord Lease) Claim(
        string workItemId, string targetKey, string actorId, bool actorCanWrite, TimeSpan ttl)
    {
        Wire.Plain(workItemId, 96);
        RequireKey(targetKey);
        if (!IsValidActor(actorId) || ttl <= TimeSpan.Zero) throw new DeskError("BAD_INPUT");
        using var scopeLease = LockFile(LeaseLock(targetKey));
        var now = clock.GetUtcNow();
        var current = ReadLease(targetKey, now);
        var holderEnum = current.Holder == null ? (WorkActor?)null : WorkActor.Exec1;
        var reqEnum = !actorCanWrite ? WorkActor.Supervisor :
            current.Holder == actorId ? WorkActor.Exec1 : WorkActor.Exec2;
        var step = WorkOwnershipDecisions.StepLease(
            current.State, current.Epoch, holderEnum, reqEnum, current.Epoch, LeaseAction.Claim, false);
        if (!step.Accepted) return (false, current);
        var updated = new LeaseRecord(1, identity, workItemId, targetKey,
            LeaseState.Held, step.Epoch, now, actorId, now + ttl);
        SaveLease(updated);
        return (true, updated);
    }

    internal (bool Accepted, LeaseRecord Lease) Renew(
        string targetKey, string actorId, long epoch, TimeSpan ttl)
    {
        RequireKey(targetKey);
        if (!IsValidActor(actorId) || ttl <= TimeSpan.Zero) throw new DeskError("BAD_INPUT");
        using var scopeLease = LockFile(LeaseLock(targetKey));
        var now = clock.GetUtcNow();
        var current = ReadLease(targetKey, now);
        var matches = current.Holder == actorId;
        var step = WorkOwnershipDecisions.StepLease(
            current.State, current.Epoch, current.Holder == null ? null : WorkActor.Exec1,
            matches ? WorkActor.Exec1 : WorkActor.Exec2, epoch, LeaseAction.Renew, false);
        if (!step.Accepted) return (false, current);
        var updated = current with { ExpiresAt = now + ttl, UpdatedAt = now };
        SaveLease(updated);
        return (true, updated);
    }

    internal (bool Accepted, LeaseRecord Lease) Release(string targetKey, string actorId, long epoch)
    {
        RequireKey(targetKey);
        if (!IsValidActor(actorId)) throw new DeskError("BAD_INPUT");
        using var scopeLease = LockFile(LeaseLock(targetKey));
        var now = clock.GetUtcNow();
        var current = ReadLease(targetKey, now);
        var matches = current.Holder == actorId;
        var step = WorkOwnershipDecisions.StepLease(
            current.State, current.Epoch, current.Holder == null ? null : WorkActor.Exec1,
            matches ? WorkActor.Exec1 : WorkActor.Exec2, epoch, LeaseAction.Release, false);
        if (!step.Accepted) return (false, current);
        var updated = current with { State = LeaseState.Released, Holder = null, ExpiresAt = null, UpdatedAt = now };
        SaveLease(updated);
        return (true, updated);
    }

    internal (bool Accepted, LeaseRecord Lease) Transfer(
        string workItemId, string targetKey, string newActorId, bool newActorCanWrite,
        long expectedEpoch, bool humanApproved, TimeSpan ttl)
    {
        Wire.Plain(workItemId, 96);
        RequireKey(targetKey);
        if (!IsValidActor(newActorId) || ttl <= TimeSpan.Zero) throw new DeskError("BAD_INPUT");
        using var scopeLease = LockFile(LeaseLock(targetKey));
        var now = clock.GetUtcNow();
        var current = ReadLease(targetKey, now);
        var holderEnum = current.Holder == null ? (WorkActor?)null : WorkActor.Exec1;
        if (current.WorkItemId != workItemId) return (false, current);
        var reqEnum = !newActorCanWrite ? WorkActor.Supervisor :
            current.Holder == newActorId ? WorkActor.Exec1 : WorkActor.Exec2;
        var step = WorkOwnershipDecisions.StepLease(
            current.State, current.Epoch, holderEnum, reqEnum, expectedEpoch, LeaseAction.Transfer, humanApproved);
        if (!step.Accepted) return (false, current);
        var updated = new LeaseRecord(1, identity, workItemId, targetKey,
            LeaseState.Held, step.Epoch, now, newActorId, now + ttl);
        SaveLease(updated);
        return (true, updated);
    }

    // CR-1, CR-2: Lock ordering is ALWAYS op.lock -> scope.lease.lock to avoid deadlocks and catch
    // same OperationId reused across disjoint target scopes with different parameters.
    internal WriteAttemptResult CommitWrite(
        WriteAttemptRequest request,
        Func<CancellationToken, string> publishAction,
        CancellationToken ct = default)
    {
        Wire.Plain(request.WorkItemId, 96);
        RequireKey(request.TargetKey);
        Wire.RequireId(request.OperationId);
        RequireKey(request.ArgsDigest);
        if (!IsValidActor(request.ActorId)) throw new DeskError("BAD_INPUT");

        using var opGuard = LockFile(OpLock(request.OperationId));
        using var scopeGuard = LockFile(LeaseLock(request.TargetKey));

        var now = clock.GetUtcNow();
        var existing = ReadReceipt(request.OperationId);
        var opMatch = existing == null
            ? OpMatch.Fresh
            : (existing.TargetKey == request.TargetKey &&
               existing.WorkItemId == request.WorkItemId &&
               existing.ArgsDigest == request.ArgsDigest
                ? OpMatch.SameArgs
                : OpMatch.DiffArgs);

        var current = ReadLease(request.TargetKey, now);
        var pendingUnknown = existing == null && HasUnresolvedPendingLock(request.TargetKey);
        var outcome = WorkOwnershipDecisions.EvaluateLeaseWrite(
            current.State, current.Epoch, request.LeaseEpoch,
            current.Holder == request.ActorId && current.WorkItemId == request.WorkItemId,
            pendingUnknown, opMatch, request.ActorCanWrite);

        if (outcome == WriteOutcome.Replayed)
            return new(WriteOutcome.Replayed, existing, existing?.Status);
        if (outcome != WriteOutcome.Committed)
            return new(outcome, null, outcome.ToString());

        ct.ThrowIfCancellationRequested();

        // Persist intent (`unknown` if process crashes or publish reply is lost before commit record lands).
        var issuing = new OperationReceipt(
            1, identity, request.WorkItemId, request.OperationId, request.TargetKey,
            request.ArgsDigest, request.ActorId, request.LeaseEpoch, "unknown", now,
            ResultDigest: null, Code: "ISSUING");
        SaveReceipt(issuing);
        var claim = new PendingReservation(1, identity, request.OperationId, request.ArgsDigest, request.TargetKey);
        try
        {
            Wire.Write(PendingFile(request.TargetKey), JsonSerializer.SerializeToUtf8Bytes(claim, Wire.Json), true);
        }
        catch (AtomicFileExpectationException)
        {
            var rejected = issuing with { Status = "not_executed", Code = "TARGET_OCCUPIED", RecordedAt = clock.GetUtcNow() };
            SaveReceipt(rejected);
            return new(WriteOutcome.RejectedUnknownPending, rejected, rejected.Code);
        }

        // Publish-point re-check of live lease & epoch right before executing the side effect.
        var recheck = ReadLease(request.TargetKey, clock.GetUtcNow());
        if (recheck.State != LeaseState.Held || recheck.Holder != request.ActorId ||
            recheck.Epoch != request.LeaseEpoch || recheck.WorkItemId != request.WorkItemId ||
            ct.IsCancellationRequested)
        {
            var rejected = issuing with { Status = "not_executed", Code = "STALE_EPOCH", RecordedAt = clock.GetUtcNow() };
            SaveReceipt(rejected);
            ReleaseOwnClaim(claim);
            return new(WriteOutcome.RejectedStaleEpoch, rejected, "STALE_EPOCH");
        }

        OperationReceipt committed;
        try
        {
            var resultDigest = RequireKey(publishAction(ct));
            committed = issuing with
            {
                Status = "committed",
                ResultDigest = resultDigest,
                Code = null,
                RecordedAt = clock.GetUtcNow()
            };
            SaveReceipt(committed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Result is unknown — keep target frozen until reconciled by the original OperationId receipt.
            var unknown = issuing with { Status = "unknown", Code = "RESULT_UNKNOWN", RecordedAt = clock.GetUtcNow() };
            SaveReceipt(unknown);
            return new(WriteOutcome.RejectedUnknownPending, unknown, "RESULT_UNKNOWN");
        }
        // Cleanup cannot turn an already committed operation back into an unknown one.
        ReleaseOwnClaim(claim);
        return new(WriteOutcome.Committed, committed);
    }

    // Reconcile an unknown operation strictly by authoritative proof matching the original OperationId.
    internal (bool Resolved, OperationReceipt? Receipt) ReconcileByProof(string operationId, string? targetKey = null)
    {
        Wire.RequireId(operationId);
        using var opGuard = LockFile(OpLock(operationId));
        var existing = ReadReceipt(operationId);
        if (existing == null || existing.Status != "unknown") return (false, existing);
        if (targetKey != null && targetKey != existing.TargetKey) return (false, existing);
        var key = existing.TargetKey;
        RequireKey(key);
        using var scopeGuard = LockFile(LeaseLock(key));
        var proofPath = ProofFile(operationId);
        if (LocalPathProbe.InspectKind(proofPath) != LocalPathEntryKind.RegularFile) return (false, existing);
        var sealedProof = JsonSerializer.Deserialize<SealedPublishedProof>(Wire.Read(proofPath, 8192), Wire.Json);
        if (sealedProof?.Proof?.Claim is not { Format: 1 } claim ||
            claim.Owner != identity || claim.Operation != operationId || claim.Target != existing.TargetKey ||
            claim.Binding != existing.ArgsDigest ||
            sealedProof.Proof.PublishedIdentity is not { Length: 64 } ||
            sealedProof.Proof.After is not { Length: 64 } || !sealedProof.Proof.After.All(char.IsAsciiHexDigitLower) ||
            Wire.Digest(sealedProof.Proof) != sealedProof.Digest)
            return (false, existing);
        var committed = existing with
        {
            Status = "committed",
            ResultDigest = sealedProof.Proof.After,
            Code = null,
            RecordedAt = clock.GetUtcNow()
        };
        SaveReceipt(committed);
        // Release matching pending lock under R-7/D-25.
        ReleaseOwnClaim(claim);
        return (true, committed);
    }

    // CR-4, CR-12, R-3: Previous task terminal state is NEVER mutated. Takeover requires a new request,
    // a valid #64 checkpoint reference, a freshly frozen #63 capability snapshot, and a fresh grant.
    internal static HandoffResult HandoffWorkItem(
        TaskSnapshot previousTask,
        string newTaskId,
        HandoffRef? handoffRef,
        IReadOnlyList<TurnCheckpointRecord> authorizedCheckpoints,
        string? freshSnapshotId,
        string? freshPermissionRevision,
        bool roleCanExecute)
    {
        var isTerminal = Conversation.IsTerminal(previousTask.Phase);
        var isNewRequest = !string.IsNullOrWhiteSpace(newTaskId) &&
            !string.Equals(newTaskId, previousTask.TaskId, StringComparison.Ordinal);
        // Resolve the reference from the original, currently authorized checkpoint rows.
        // Knowing a checkpoint id alone grants neither visibility nor the right to replay.
        var matching = handoffRef == null ? [] : authorizedCheckpoints.Where(
            row => row.CheckpointId == handoffRef.CheckpointId).Take(2).ToArray();
        var checkpoint = matching.Length == 1 ? matching[0] : null;
        var validCheckpoint = handoffRef is { SchemaVersion: 1, OpenOperations: not null } &&
            checkpoint is { SchemaVersion: 1, OpenOperations: not null } &&
            !string.IsNullOrWhiteSpace(handoffRef.CheckpointId) &&
            checkpoint.TaskId == previousTask.TaskId && handoffRef.OwningTurnTaskId == previousTask.TaskId &&
            checkpoint.SnapshotId == previousTask.SnapshotId && checkpoint.BaseRevision == handoffRef.SourceRevision &&
            !string.IsNullOrWhiteSpace(handoffRef.PermissionRevision) &&
            checkpoint.PermissionRevision == previousTask.PermissionRevision &&
            checkpoint.PermissionRevision == handoffRef.PermissionRevision &&
            checkpoint.OpenOperations.SequenceEqual(handoffRef.OpenOperations, StringComparer.Ordinal);
        var validGrant = !string.IsNullOrWhiteSpace(freshSnapshotId) && freshSnapshotId != previousTask.SnapshotId &&
            !string.IsNullOrWhiteSpace(freshPermissionRevision) && freshPermissionRevision != previousTask.PermissionRevision;

        var outcome = WorkOwnershipDecisions.EvaluateHandoff(
            isTerminal, isNewRequest, validCheckpoint, validGrant, roleCanExecute);
        if (outcome != HandoffOutcome.Accepted)
            return new(outcome, previousTask);

        // New task starts Accepted with its own freshly frozen #63 snapshot and permission revision.
        var next = new TaskSnapshot(newTaskId, JobState.Accepted, freshSnapshotId, freshPermissionRevision);
        return new(HandoffOutcome.Accepted, previousTask, next, handoffRef);
    }
}
