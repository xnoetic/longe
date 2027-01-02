using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

// #60–#64 (R-2, R-3, R-5, R-6, R-7, R-10).
// Explicit state machines and versioned protocol records mirrored 1-to-1 by Formal.HarnessProtocol.
internal enum TurnStage { Empty, Accepted, Running, Waiting, Stopping, Terminal }
internal enum TurnEventKind { Accept, Start, Execute, Stop, Terminal, LateReconcile }
internal enum TurnVerdict { Allow, ReconcileOnly, Deny }

[System.Text.Json.Serialization.JsonConverter(typeof(ResourceStateJson))]
internal enum ResourceState
{
    Registered, Running, Stopping, CancelledBeforeStart, Completed, Failed, Stopped, Unknown
}
internal sealed class ResourceStateJson() : System.Text.Json.Serialization.JsonStringEnumConverter<ResourceState>(JsonNamingPolicy.CamelCase, false);
internal enum ResourceAction
{
    Start, Stop, Complete, Fail, Halt, LoseReceipt, CancelBeforeStart
}
internal enum ResourceOutcomeKind { Next, Replayed, Conflict, Denied }
internal readonly record struct ResourceOutcome(ResourceOutcomeKind Kind, ResourceState? State = null)
{
    internal static ResourceOutcome To(ResourceState state) => new(ResourceOutcomeKind.Next, state);
}

internal enum CursorRelation { Behind, InRange, Ahead }
internal enum AttachOutcome { Delta, SnapshotResync, RejectedGeneration }

internal enum GrantState { Pending, Approved, Rejected, Expired, Revoked, Consumed }
internal enum GrantAction { Approve, Reject, Consume, Revoke, Expire }
internal enum GrantOutcomeKind { Next, Replayed, Conflict, Denied }
internal readonly record struct GrantOutcome(GrantOutcomeKind Kind, GrantState? State = null)
{
    internal static GrantOutcome To(GrantState state) => new(GrantOutcomeKind.Next, state);
}

[System.Text.Json.Serialization.JsonConverter(typeof(CapabilityAvailabilityJson))]
internal enum CapabilityAvailability { Available, Limited, Unavailable }
internal sealed class CapabilityAvailabilityJson() : System.Text.Json.Serialization.JsonStringEnumConverter<CapabilityAvailability>(JsonNamingPolicy.CamelCase, false);
[System.Text.Json.Serialization.JsonConverter(typeof(VerificationStatusJson))]
internal enum VerificationStatus { Unverified, Verified, Failed }
internal sealed class VerificationStatusJson() : System.Text.Json.Serialization.JsonStringEnumConverter<VerificationStatus>(JsonNamingPolicy.CamelCase, false);
internal enum RequestedAction { PureChat, ReadMaterial, WriteDocument, Compact, Fork, Cancel }
internal enum DegradationOutcome { Allow, AllowDegraded, Deny }

internal enum CheckpointVerdict
{
    Commit, RejectBoundary, RejectStale, RejectLoopLimit, RejectNoGain, RejectCapacity
}

internal static class HarnessDecisions
{
    // #60: Formal.HarnessProtocol.stepTurnEvent
    public static TurnVerdict StepTurnEvent(TurnStage stage, TurnEventKind kind, bool sameGeneration)
    {
        if (kind == TurnEventKind.LateReconcile)
            return stage == TurnStage.Terminal ? TurnVerdict.ReconcileOnly : TurnVerdict.Deny;
        if (!sameGeneration) return TurnVerdict.Deny;
        return (stage, kind) switch
        {
            (TurnStage.Empty, TurnEventKind.Accept) => TurnVerdict.Allow,
            (TurnStage.Accepted, TurnEventKind.Start) => TurnVerdict.Allow,
            (TurnStage.Running, TurnEventKind.Execute) => TurnVerdict.Allow,
            (TurnStage.Accepted or TurnStage.Running or TurnStage.Waiting, TurnEventKind.Stop) => TurnVerdict.Allow,
            (TurnStage.Accepted or TurnStage.Running or TurnStage.Waiting or TurnStage.Stopping,
                TurnEventKind.Terminal) => TurnVerdict.Allow,
            _ => TurnVerdict.Deny
        };
    }

    // #61: Formal.HarnessProtocol.stepResource
    public static ResourceOutcome StepResource(ResourceState state, ResourceAction action,
        bool hasEvidence, bool sameGeneration)
    {
        if (!sameGeneration) return new(ResourceOutcomeKind.Denied);
        return (state, action) switch
        {
            (ResourceState.Registered, ResourceAction.Start) => ResourceOutcome.To(ResourceState.Running),
            (ResourceState.Registered, ResourceAction.CancelBeforeStart) => ResourceOutcome.To(ResourceState.CancelledBeforeStart),
            (ResourceState.Registered, ResourceAction.LoseReceipt) => ResourceOutcome.To(ResourceState.Unknown),
            (ResourceState.Running, ResourceAction.Stop) => ResourceOutcome.To(ResourceState.Stopping),
            (ResourceState.Running, ResourceAction.Complete) when hasEvidence => ResourceOutcome.To(ResourceState.Completed),
            (ResourceState.Running, ResourceAction.Fail) => ResourceOutcome.To(ResourceState.Failed),
            (ResourceState.Running, ResourceAction.LoseReceipt) => ResourceOutcome.To(ResourceState.Unknown),
            (ResourceState.Stopping, ResourceAction.Halt) => ResourceOutcome.To(
                hasEvidence ? ResourceState.Stopped : ResourceState.Unknown),
            (ResourceState.Stopping, ResourceAction.Complete) when hasEvidence => ResourceOutcome.To(ResourceState.Completed),
            (ResourceState.Stopping, ResourceAction.Fail) => ResourceOutcome.To(ResourceState.Failed),
            (ResourceState.Stopping, ResourceAction.LoseReceipt) => ResourceOutcome.To(ResourceState.Unknown),
            (ResourceState.Unknown, ResourceAction.Complete) when hasEvidence => ResourceOutcome.To(ResourceState.Completed),
            (ResourceState.Unknown, ResourceAction.Fail) when hasEvidence => ResourceOutcome.To(ResourceState.Failed),
            (ResourceState.Completed, ResourceAction.Complete) when hasEvidence => new(ResourceOutcomeKind.Replayed),
            (ResourceState.Completed, ResourceAction.Fail) when hasEvidence => new(ResourceOutcomeKind.Conflict),
            (ResourceState.Failed, ResourceAction.Fail) when hasEvidence => new(ResourceOutcomeKind.Replayed),
            (ResourceState.Failed, ResourceAction.Complete) when hasEvidence => new(ResourceOutcomeKind.Conflict),
            (ResourceState.Stopped or ResourceState.CancelledBeforeStart,
                ResourceAction.Complete or ResourceAction.Fail) when hasEvidence => new(ResourceOutcomeKind.Conflict),
            _ => new(ResourceOutcomeKind.Denied)
        };
    }

    // #61: Formal.HarnessProtocol.attachCursor
    public static AttachOutcome AttachCursor(CursorRelation relation, bool sameGeneration, bool sameAttempt)
    {
        if (!sameGeneration) return AttachOutcome.RejectedGeneration;
        if (!sameAttempt) return AttachOutcome.SnapshotResync;
        return relation == CursorRelation.InRange ? AttachOutcome.Delta : AttachOutcome.SnapshotResync;
    }

    // #62: Formal.HarnessProtocol.stepGrant
    public static GrantOutcome StepGrant(GrantState state, GrantAction action, bool bindingsValid) =>
        (state, action) switch
        {
            (GrantState.Pending, GrantAction.Approve) when bindingsValid => GrantOutcome.To(GrantState.Approved),
            (GrantState.Pending, GrantAction.Reject) when bindingsValid => GrantOutcome.To(GrantState.Rejected),
            (GrantState.Pending, GrantAction.Revoke) => GrantOutcome.To(GrantState.Revoked),
            (GrantState.Pending, GrantAction.Expire) => GrantOutcome.To(GrantState.Expired),
            (GrantState.Approved, GrantAction.Approve) when bindingsValid => new(GrantOutcomeKind.Replayed),
            (GrantState.Approved, GrantAction.Reject) => new(GrantOutcomeKind.Conflict),
            (GrantState.Approved, GrantAction.Consume) when bindingsValid => GrantOutcome.To(GrantState.Consumed),
            (GrantState.Approved, GrantAction.Revoke) => GrantOutcome.To(GrantState.Revoked),
            (GrantState.Approved, GrantAction.Expire) => GrantOutcome.To(GrantState.Expired),
            (GrantState.Rejected, GrantAction.Reject) when bindingsValid => new(GrantOutcomeKind.Replayed),
            (GrantState.Rejected, GrantAction.Approve) => new(GrantOutcomeKind.Conflict),
            (GrantState.Consumed, GrantAction.Approve) when bindingsValid => new(GrantOutcomeKind.Replayed),
            (GrantState.Consumed, GrantAction.Reject) => new(GrantOutcomeKind.Conflict),
            _ => new(GrantOutcomeKind.Denied)
        };

    // #63: Formal.HarnessProtocol.evaluateCapability
    public static DegradationOutcome EvaluateCapability(CapabilityAvailability availability,
        VerificationStatus verification, RequestedAction action, bool contextKnown) =>
        action switch
        {
            RequestedAction.PureChat =>
                !contextKnown || verification == VerificationStatus.Failed ? DegradationOutcome.Deny :
                availability == CapabilityAvailability.Available ? DegradationOutcome.Allow :
                DegradationOutcome.AllowDegraded,
            RequestedAction.ReadMaterial =>
                !contextKnown || verification == VerificationStatus.Failed ||
                availability == CapabilityAvailability.Unavailable ? DegradationOutcome.Deny :
                availability == CapabilityAvailability.Available ? DegradationOutcome.Allow :
                DegradationOutcome.AllowDegraded,
            RequestedAction.WriteDocument =>
                contextKnown && availability == CapabilityAvailability.Available &&
                verification == VerificationStatus.Verified ? DegradationOutcome.Allow :
                DegradationOutcome.Deny,
            RequestedAction.Compact or RequestedAction.Fork =>
                verification == VerificationStatus.Failed ||
                availability == CapabilityAvailability.Unavailable ? DegradationOutcome.Deny :
                availability == CapabilityAvailability.Available ? DegradationOutcome.Allow :
                DegradationOutcome.AllowDegraded,
            RequestedAction.Cancel =>
                availability == CapabilityAvailability.Available &&
                verification != VerificationStatus.Failed ? DegradationOutcome.Allow :
                DegradationOutcome.AllowDegraded,
            _ => throw new InvalidDataException("Unknown requested action.")
        };

    // #64: Formal.HarnessProtocol.evaluateCheckpoint
    public static CheckpointVerdict EvaluateCheckpoint(bool toolsBalanced, bool noPendingApproval,
        bool noActiveIssuing, bool freshState, bool sufficientGain, bool fitsWindow, bool underLoopLimit)
    {
        if (!toolsBalanced || !noPendingApproval || !noActiveIssuing) return CheckpointVerdict.RejectBoundary;
        if (!freshState) return CheckpointVerdict.RejectStale;
        if (!underLoopLimit) return CheckpointVerdict.RejectLoopLimit;
        if (!sufficientGain) return CheckpointVerdict.RejectNoGain;
        if (!fitsWindow) return CheckpointVerdict.RejectCapacity;
        return CheckpointVerdict.Commit;
    }

    internal static TurnStage StageOf(JobState? phase) => phase switch
    {
        null => TurnStage.Empty,
        JobState.Accepted => TurnStage.Accepted,
        JobState.Running => TurnStage.Running,
        JobState.Waiting => TurnStage.Waiting,
        JobState.Stopping => TurnStage.Stopping,
        JobState.Completed or JobState.Declined or JobState.Failed or
            JobState.Stopped or JobState.Interrupted => TurnStage.Terminal,
        _ => throw new InvalidDataException("Unknown job state.")
    };
}

// #60. Authoritative per-turn ledger state derived deterministically from the journal.
internal sealed class TurnLedger(string taskId, string? requestId, string? fingerprint,
    long? generation, string? snapshotId, long acceptedSeq)
{
    internal string TaskId { get; } = taskId;
    internal string? RequestId { get; } = requestId;
    internal string? Fingerprint { get; } = fingerprint;
    internal long? Generation { get; } = generation;
    internal string? SnapshotId { get; } = snapshotId;
    internal long AcceptedSeq { get; } = acceptedSeq;
    internal long? StartedSeq { get; private set; }
    internal long? StoppingSeq { get; private set; }
    internal long? TerminalSeq { get; private set; }
    internal JobState Phase { get; private set; } = JobState.Accepted;
    internal string? TerminalCode { get; private set; }
    internal int SchemaVersion => 1;

    internal void Transition(JobState next, long seq, string? code)
    {
        Phase = next;
        if (next == JobState.Running && StartedSeq == null) StartedSeq = seq;
        if (next == JobState.Stopping && StoppingSeq == null) StoppingSeq = seq;
        if (Conversation.IsTerminal(next) && TerminalSeq == null)
        {
            TerminalSeq = seq;
            TerminalCode = code;
        }
    }
}

// #61. Controlled artifact reference & execution resource projection.
internal sealed record ArtifactRef(string ArtifactId, string Digest, string MediaType, int Bytes, int Lines,
    string SourceId, string SourceName, string SourceDigest, string PermissionRevision, string Summary,
    bool Truncated, string? Direction = null, int OmittedBytes = 0, int SchemaVersion = 1);

internal sealed record ExecutionResourceSnapshot(string ResourceId, string Kind, string SessionId,
    string TaskId, ResourceState State, long OutputCursor, bool ConflictDetected,
    string? Step = null, string? OperationId = null, long? Generation = null,
    string? CompletionEvidence = null, ArtifactRef[]? Artifacts = null, int SchemaVersion = 1);

internal sealed record ReattachInput(string Session, string ResourceId, long Generation, long Cursor);
internal sealed record ArtifactInput(string Session, string Revision, string ArtifactId);

// #62. Unified approval provenance persisted with decisions and checked at execution.
internal sealed record AuthorizationProvenance(string GrantId, string GrantFingerprint, string Subject,
    string Action, string SessionId, string TaskId, string Step, string ToolId, string ToolVersion,
    string ToolSchemaDigest, string SnapshotId, string PermissionRevision, long Generation,
    string? ToolCallId = null, string? OperationId = null, long? DecisionSeq = null,
    bool Consumed = false, int SchemaVersion = 1,
    // M6 #136, D-71 §7, D-105. Generalized bindings for app-agnostic external read-only resource tools.
    string? AppIdentity = null, long? AppGeneration = null, string? ResourceId = null,
    string? ResourceAction = null, string? Executor = null, string? InterfaceId = null,
    string? ProviderDigest = null);

internal sealed class GrantLedger(string grantId, string fingerprint, string taskId, string kind,
    GrantState state, bool? approved, long seq, string? operationId, AuthorizationProvenance? provenance)
{
    internal string GrantId { get; } = grantId;
    internal string Fingerprint { get; } = fingerprint;
    internal string TaskId { get; } = taskId;
    internal string Kind { get; } = kind;
    internal GrantState State { get; private set; } = state;
    internal bool? Approved { get; private set; } = approved;
    internal long Seq { get; private set; } = seq;
    internal string? OperationId { get; } = operationId;
    internal AuthorizationProvenance? Provenance { get; private set; } = provenance;

    internal bool TryApply(GrantAction action, long seq, AuthorizationProvenance provenance)
    {
        var stepped = HarnessDecisions.StepGrant(State, action, true);
        if (stepped.Kind != GrantOutcomeKind.Next) return false;
        State = stepped.State!.Value;
        if (action == GrantAction.Approve || action == GrantAction.Consume) Approved = true;
        else if (action == GrantAction.Reject) Approved = false;
        Seq = seq;
        Provenance = provenance with
        {
            DecisionSeq = seq,
            Consumed = State == GrantState.Consumed
        };
        return true;
    }
}

// #63. Versioned, immutable capability snapshot frozen before TurnStarted.
internal sealed record CapabilityEntry(CapabilityAvailability Availability, VerificationStatus Verification,
    string[]? Limitations = null);

internal sealed record ModelCapabilities(
    CapabilityEntry Streaming,
    CapabilityEntry Cancellation,
    CapabilityEntry Resume,
    CapabilityEntry ToolCalling,
    CapabilityEntry ApprovalBridge,
    CapabilityEntry Compaction,
    CapabilityEntry ContextWindow,
    CapabilityEntry UsageAccounting,
    CapabilityEntry FilePreview,
    CapabilityEntry BackgroundExecution,
    CapabilityEntry Fork,
    string ProtocolId = "longe-agent-v1",
    string ProtocolVersion = "1.0",
    string AdapterBuild = "builtin-1.0",
    string ProviderId = "local",
    string RuntimeVersion = "1.0.0")
{
    internal static ModelCapabilities DefaultFor(ModelProfile profile, bool hasDocumentsService, string editorVersion)
    {
        var hasEditor = hasDocumentsService && !string.IsNullOrEmpty(editorVersion);
        var hasContext = profile.Capacity > 0 && profile.Reserve > 0 && profile.MaxInput > 0;
        return new(
            Streaming: new(CapabilityAvailability.Available, VerificationStatus.Verified),
            Cancellation: new(CapabilityAvailability.Available, VerificationStatus.Verified),
            Resume: new(CapabilityAvailability.Limited, VerificationStatus.Verified,
                ["read-only-history-no-auto-dispatch"]),
            ToolCalling: new(profile.SupportsTools ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable,
                VerificationStatus.Verified, profile.SupportsTools ? null : ["no-tool-calling"]),
            ApprovalBridge: new(hasEditor ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable,
                hasEditor ? VerificationStatus.Verified : VerificationStatus.Unverified,
                hasEditor ? null : ["editor-unavailable"]),
            Compaction: new(CapabilityAvailability.Available, VerificationStatus.Verified,
                ["local-boundary-compaction"]),
            ContextWindow: new(hasContext ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable,
                VerificationStatus.Verified, hasContext ? null : ["unknown-capacity"]),
            UsageAccounting: new(CapabilityAvailability.Available, VerificationStatus.Verified,
                profile.External ? ["requires-final-usage"] : ["local-bytes"]),
            FilePreview: new(hasEditor ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable,
                hasEditor ? VerificationStatus.Verified : VerificationStatus.Unverified,
                hasEditor ? null : ["editor-unavailable"]),
            BackgroundExecution: new(CapabilityAvailability.Unavailable, VerificationStatus.Verified,
                ["m2-serial-turn-only"]),
            Fork: new(CapabilityAvailability.Available, VerificationStatus.Verified),
            ProtocolId: profile.ProtocolId ?? (profile.External ? "openai-chat-completions-sse" : "local-practice"),
            ProtocolVersion: "1.0",
            AdapterBuild: profile.AdapterBuild ?? (profile.External ? "opencode-go-1.0" : "practice-1.0"),
            ProviderId: profile.ProviderId ?? (profile.External ? "opencode-go" : "local"),
            RuntimeVersion: "1.0.0");
    }
}

internal sealed record CapabilityStamp(string SnapshotId, string RuntimeId, string RuntimeVersion,
    string ProviderId, string ModelId, string ProtocolId, string ProtocolVersion,
    string ToolCatalogDigest, int Capacity, int Reserve, int MaxInput, int SchemaVersion = 1);

internal sealed record RuntimeCapabilitySnapshot(
    string SnapshotId,
    string RuntimeId,
    string RuntimeVersion,
    long Generation,
    string ProviderId,
    string ModelId,
    string Label,
    string Destination,
    bool External,
    string ProtocolId,
    string ProtocolVersion,
    string AdapterBuild,
    string ContractDigest,
    string ToolCatalogDigest,
    int Capacity,
    int Reserve,
    int MaxInput,
    DateTimeOffset ResolvedAt,
    ModelCapabilities Capabilities,
    int SchemaVersion = 1,
    // M6 #136, D-71 §7, D-105. Frozen read-only external resource tool capabilities for this turn.
    ExternalToolCapability[]? ExternalTools = null,
    // D-111 (#299). Frozen dynamic per-request output ceiling flag from ModelProfile.
    bool DynamicOutputCeiling = false)
{
    internal bool ContextKnown =>
        Capacity > 0 && Reserve > 0 && MaxInput > 0 &&
        Capabilities.ContextWindow.Availability != CapabilityAvailability.Unavailable &&
        Capabilities.ContextWindow.Verification != VerificationStatus.Failed;

    internal CapabilityStamp ToStamp() => new(SnapshotId, RuntimeId, RuntimeVersion, ProviderId, ModelId,
        ProtocolId, ProtocolVersion, ToolCatalogDigest, Capacity, Reserve, MaxInput, SchemaVersion);

    internal static RuntimeCapabilitySnapshot Freeze(DeskBinding app, ModelProfile profile,
        bool hasDocumentsService, string editorVersion, string toolCatalogDigest, DateTimeOffset now)
    {
        var caps = profile.Capabilities ?? ModelCapabilities.DefaultFor(profile, hasDocumentsService, editorVersion);
        var contractDigest = Wire.Digest(new CapabilityContractDigestPayload(
            "longe-agent",
            caps.RuntimeVersion,
            caps.ProviderId,
            profile.Id,
            profile.Destination,
            profile.External,
            caps.ProtocolId,
            caps.ProtocolVersion,
            caps.AdapterBuild,
            toolCatalogDigest,
            profile.Capacity,
            profile.Reserve,
            profile.MaxInput,
            profile.DynamicOutputCeiling,
            caps.Streaming,
            caps.Cancellation,
            caps.Resume,
            caps.ToolCalling,
            caps.ApprovalBridge,
            caps.Compaction,
            caps.ContextWindow,
            caps.UsageAccounting,
            caps.FilePreview,
            caps.BackgroundExecution,
            caps.Fork));
        var snapshotId = Wire.Digest(new CapabilitySnapshotDigestPayload(app.Identity, app.Generation, app.PackageHash, contractDigest));
        return new(snapshotId, "longe-agent", caps.RuntimeVersion, app.Generation, caps.ProviderId,
            profile.Id, profile.Label, profile.Destination, profile.External, caps.ProtocolId,
            caps.ProtocolVersion, caps.AdapterBuild, contractDigest, toolCatalogDigest,
            profile.Capacity, profile.Reserve, profile.MaxInput, now, caps,
            DynamicOutputCeiling: profile.DynamicOutputCeiling);
    }

    internal static RuntimeCapabilitySnapshot FreezeWithExternal(RuntimeCapabilitySnapshot baseSnap,
        ExternalToolCapability[] externalTools)
    {
        if (externalTools.Length == 0) return baseSnap;
        var contractDigest = Wire.Digest(new ExternalContractDigest(baseSnap.ContractDigest, externalTools));
        var snapshotId = Wire.Digest(new ExternalCapabilityDigest(baseSnap.Generation, contractDigest, externalTools));
        return baseSnap with
        {
            ContractDigest = contractDigest,
            SnapshotId = snapshotId,
            ExternalTools = externalTools
        };
    }

    internal void RequireExecution(bool write, bool hasMaterials)
    {
        if (!ContextKnown) throw new DeskError("CAPACITY");
        if (HarnessDecisions.EvaluateCapability(Capabilities.Streaming.Availability,
            Capabilities.Streaming.Verification, RequestedAction.PureChat, ContextKnown) == DegradationOutcome.Deny)
            throw new DeskError("UNSUPPORTED");
        if (hasMaterials && HarnessDecisions.EvaluateCapability(Capabilities.ToolCalling.Availability,
            Capabilities.ToolCalling.Verification, RequestedAction.ReadMaterial, ContextKnown) == DegradationOutcome.Deny)
            throw new DeskError("UNSUPPORTED");
        if (write)
        {
            if (HarnessDecisions.EvaluateCapability(Capabilities.ToolCalling.Availability,
                Capabilities.ToolCalling.Verification, RequestedAction.WriteDocument, ContextKnown) != DegradationOutcome.Allow ||
                HarnessDecisions.EvaluateCapability(Capabilities.ApprovalBridge.Availability,
                Capabilities.ApprovalBridge.Verification, RequestedAction.WriteDocument, ContextKnown) != DegradationOutcome.Allow ||
                HarnessDecisions.EvaluateCapability(Capabilities.FilePreview.Availability,
                Capabilities.FilePreview.Verification, RequestedAction.WriteDocument, ContextKnown) != DegradationOutcome.Allow)
                throw new DeskError("UNSUPPORTED");
        }
    }

    internal bool HasProvenCancellation =>
        HarnessDecisions.EvaluateCapability(Capabilities.Cancellation.Availability,
            Capabilities.Cancellation.Verification, RequestedAction.Cancel, ContextKnown) == DegradationOutcome.Allow;

    internal bool AllowsCompaction =>
        HarnessDecisions.EvaluateCapability(Capabilities.Compaction.Availability,
            Capabilities.Compaction.Verification, RequestedAction.Compact, ContextKnown) != DegradationOutcome.Deny;

    internal bool AllowsFork =>
        HarnessDecisions.EvaluateCapability(Capabilities.Fork.Availability,
            Capabilities.Fork.Verification, RequestedAction.Fork, ContextKnown) != DegradationOutcome.Deny;
}

// #64. Intra-turn segmented checkpoint record persisted without overwriting original journal events.
internal sealed record TurnCheckpointRecord(
    string CheckpointId,
    string SessionId,
    string TaskId,
    long SourceStart,
    long SourceEnd,
    long SuffixStart,
    long BaseRevision,
    string BasePrefixDigest,
    long Generation,
    string SnapshotId,
    string PermissionRevision,
    long[] SourceRefs,
    string[] OpenOperations,
    string[] ArtifactRefs,
    string SummaryDigest,
    int BeforeBytes,
    int AfterBytes,
    string ContinuationAttemptId,
    int SchemaVersion = 1,
    Longe.Agent.Core.ContractLedgerSnapshot? ContractLedger = null);

// #64 / R-10. Zero-model host projection of active frozen plan contract, post-write verify state,
// unverified modified files, out-of-scope hits, and open operations from the authoritative Journal.
internal static class ContractLedgerBuilder
{
    internal static Longe.Agent.Core.ContractLedgerSnapshot? BuildFromSession(
        Conversation session,
        string? taskId,
        ProjectPlanRecord? activePlan = null,
        IReadOnlyList<string>? openOperations = null,
        IReadOnlyList<Longe.Agent.Core.UnresolvedDefectAnchor>? unresolvedDefects = null,
        long? throughSeq = null,
        string? projectRoot = null)
    {
        var maxSeq = throughSeq ?? session.Seq;
        var projected = TurnCheck.Project(session, projectRoot: projectRoot, includeRunning: true, throughSeq: maxSeq);
        var summary = string.IsNullOrEmpty(taskId)
            ? projected.LastOrDefault()
            : projected.LastOrDefault(t => t.Task == taskId);
        return Build(session, summary, activePlan, openOperations, unresolvedDefects, maxSeq);
    }

    // `tasks` runs from newest to oldest. Stops at the first turn that used tools, or that carries a plan not yet run.
    internal static Longe.Agent.Core.ContractLedgerSnapshot? BuildFromLatest(
        Conversation session, IReadOnlyList<string> tasks, long throughSeq, string? projectRoot = null)
    {
        if (tasks.Count == 0) return null;
        var projected = TurnCheck.Project(session, projectRoot: projectRoot, includeRunning: true, throughSeq: throughSeq)
            .ToDictionary(t => t.Task, StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            projected.TryGetValue(task, out var summary);
            var plan = summary != null ? null : session.Events.LastOrDefault(e => e.Seq <= throughSeq && e.Item.Task == task &&
                e.Item.Kind is "accepted" or "projectPlanAmended" && e.Item.ProjectPlan != null)?.Item.ProjectPlan;
            if (summary != null || plan != null) return Build(session, summary, plan, null, null, throughSeq);
        }
        return null;
    }

    private static Longe.Agent.Core.ContractLedgerSnapshot? Build(
        Conversation session, TurnCheckSummary? summary, ProjectPlanRecord? activePlan, IReadOnlyList<string>? openOperations,
        IReadOnlyList<Longe.Agent.Core.UnresolvedDefectAnchor>? unresolvedDefects, long maxSeq)
    {
        var effectivePlanSeq = activePlan?.PlanSeq ?? summary?.PlanSeq;
        var verifyItems = new List<Longe.Agent.Core.ContractVerifyItem>();
        var plannedVerifyCmds = activePlan?.VerifyCommands is { Length: > 0 } pv
            ? pv
            : summary?.PlanVerifyCommands;
        if (plannedVerifyCmds is { Length: > 0 })
        {
            // Passed needs a check of this exact command. A plan newer than the projection has none yet.
            var checkedSet = new HashSet<string>(summary?.PlanVerifyCommands ?? [], StringComparer.Ordinal);
            var missingSet = new HashSet<string>(summary?.MissingVerifyCommands ?? [], StringComparer.Ordinal);
            var failedSet = new HashSet<string>(summary?.FailedVerifyCommands ?? [], StringComparer.Ordinal);
            var variantByPlanned = (summary?.VariantVerifyCommands ?? [])
                .GroupBy(v => v.Planned, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);

            foreach (var cmd in plannedVerifyCmds.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal))
            {
                Longe.Agent.Core.ContractVerifyStatus status;
                string? detail = null;
                if (variantByPlanned.TryGetValue(cmd, out var variantReason))
                {
                    status = Longe.Agent.Core.ContractVerifyStatus.Bypassed;
                    detail = variantReason;
                }
                else if (failedSet.Contains(cmd))
                {
                    status = Longe.Agent.Core.ContractVerifyStatus.Failed;
                    detail = "末次写入后执行失败";
                }
                else if (missingSet.Contains(cmd))
                {
                    status = Longe.Agent.Core.ContractVerifyStatus.Missing;
                    detail = "末次写入后尚未运行";
                }
                else if (checkedSet.Contains(cmd))
                {
                    status = Longe.Agent.Core.ContractVerifyStatus.Passed;
                }
                else
                {
                    status = Longe.Agent.Core.ContractVerifyStatus.Missing;
                    detail = "尚未运行";
                }
                verifyItems.Add(new(cmd, status, detail));
            }
        }

        string[]? outOfScope = null;
        string[]? unverifiedFiles = null;
        if (summary != null && summary.Files.Length > 0)
        {
            var oos = summary.Files.Where(f => f.OutOfScopeHit).Select(f => f.Path).Distinct(StringComparer.Ordinal).ToArray();
            if (oos.Length > 0) outOfScope = oos;

            // Touching an out-of-scope path is its own finding. It does not undo a check that ran after the last write.
            var afterWrite = summary.Commands.Where(c => c.HostVerified || c.AfterLastWrite).ToArray();
            if (afterWrite.Length == 0 || afterWrite.Any(c => c.Failed) ||
                verifyItems.Any(v => v.Status != Longe.Agent.Core.ContractVerifyStatus.Passed))
                unverifiedFiles = summary.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).ToArray();
        }

        var ops = openOperations is { Count: > 0 } ? openOperations.Distinct(StringComparer.Ordinal).ToArray() : null;
        var defects = unresolvedDefects is { Count: > 0 } ? unresolvedDefects.ToArray() : null;
        // Head names the newest event only. An earlier boundary has no revision of its own to quote.
        var baseRev = maxSeq != session.Seq || string.IsNullOrEmpty(session.Head)
            ? null
            : session.Head[..Math.Min(12, session.Head.Length)];

        var snapshot = new Longe.Agent.Core.ContractLedgerSnapshot(
            CapturedAtSeq: maxSeq,
            BaseRevision: baseRev,
            PlanSeq: effectivePlanSeq,
            VerifyCommands: verifyItems.Count > 0 ? [.. verifyItems] : null,
            UnverifiedModifiedFiles: unverifiedFiles,
            OutOfScopeTouchedFiles: outOfScope,
            OpenOperations: ops,
            UnresolvedDefects: defects,
            Sensitivity: session.WatermarkLevel);

        return snapshot.HasAnyState ? snapshot : null;
    }
}

// #61, #152. Owner-only content-addressed artifact store enforcing source authorization, revocation,
// storage pause fallback, and cleaned tombstone distinction.
internal sealed class ArtifactStore(string root, string identity, IReadOnlyList<string>? owners=null)
{
    private const int DefaultInlineMaxBytes = 8 * 1024;
    private const int DefaultInlineMaxLines = 200;
    private const int MaxCommandArtifactBytes = 4 * 1024 * 1024;
    internal sealed record Meta(int SchemaVersion, string Owner, string ArtifactId, string SessionId,
        string Digest, string MediaType, int Bytes, int Lines, string SourceId, string SourceName,
        string SourceDigest, string PermissionRevision,
        string? Kind=null, string? Workspace=null, long DroppedBeyondCapBytes=0, bool Cleaned=false);

    private enum ArtifactSlotState { Absent, Stored, Cleaned }

    private readonly string directory = Wire.Absolute(root);
    private readonly HashSet<string> accepted = new(owners ?? new[]{identity}, StringComparer.Ordinal) { identity };

    private string BlobPath(string digest) => Path.Combine(directory, digest + ".blob");
    private string MetaPath(string artifactId) => Path.Combine(directory, Wire.RequireId(artifactId) + ".meta");
    private string CleanedPath(string artifactId) => Path.Combine(directory, Wire.RequireId(artifactId) + ".cleaned");

    private ArtifactSlotState InspectState(string artifactId)
    {
        if (!Wire.ValidId(artifactId)) return ArtifactSlotState.Absent;
        if (LocalPathProbe.InspectKind(CleanedPath(artifactId)) == LocalPathEntryKind.RegularFile)
            return ArtifactSlotState.Cleaned;
        if (LocalPathProbe.InspectKind(MetaPath(artifactId)) == LocalPathEntryKind.RegularFile)
            return ArtifactSlotState.Stored;
        return ArtifactSlotState.Absent;
    }

    internal bool IsCleaned(string artifactId) => InspectState(artifactId) == ArtifactSlotState.Cleaned;

    private void ClearCleanedTombstone(string artifactId)
    {
        var cleaned = CleanedPath(artifactId);
        if (LocalPathProbe.InspectKind(cleaned) == LocalPathEntryKind.RegularFile)
            File.Delete(cleaned);
    }

    internal (ArtifactRef? Reference, bool StoragePaused) MaterializeCommandOutput(
        Conversation session, AccessGrant grant, string stepKey, string command, string fullText,
        long droppedBeyondCapBytes, long inlineOmittedBytes, IStorageGate? storage=null)
    {
        if (storage?.AllowsChange == false)
            return (null, true);

        var rawBytes = Wire.Utf8.GetBytes(fullText);
        if (rawBytes.Length > MaxCommandArtifactBytes)
            rawBytes = rawBytes[..MaxCommandArtifactBytes];
        var lineCount = fullText.Length == 0 ? 0 : fullText.Count(ch => ch == '\n') + 1;
        var digest = Wire.Hash(rawBytes);
        var artifactId = Wire.Digest(new CommandArtifactIdPayload(
            identity, session.Id, stepKey, command, digest))[..32];

        try
        {
            OwnerOnlyPath.EnsureDirectory(directory);
            var blob = BlobPath(digest);
            if (LocalPathProbe.InspectKind(blob) == null)
                Wire.Write(blob, rawBytes, false);
            var meta = new Meta(1, identity, artifactId, session.Id, digest, "text/plain; charset=utf-8",
                rawBytes.Length, lineCount, "cmd:" + stepKey, command, digest, grant.Revision,
                Kind: "command_output", Workspace: session.Workspace, DroppedBeyondCapBytes: droppedBeyondCapBytes, Cleaned: false);
            Wire.Write(MetaPath(artifactId), JsonSerializer.SerializeToUtf8Bytes(meta, AgentJsonContext.Strict.Meta), false);
            ClearCleanedTombstone(artifactId);
        }
        catch (IOException ex) when (storage?.Report(ex, "artifacts") == true)
        {
            return (null, true);
        }

        // Saturate instead of overflowing: a runaway command can print gigabytes before its timeout.
        var totalOmitted = (int)Math.Min(int.MaxValue, Math.Max(0, inlineOmittedBytes) + Math.Max(0, droppedBeyondCapBytes));
        var summary = $"{command}（{rawBytes.Length} 字节，{lineCount} 行，摘要 {digest[..12]}）";
        var reference = new ArtifactRef(artifactId, digest, "text/plain; charset=utf-8", rawBytes.Length,
            lineCount, "cmd:" + stepKey, command, digest, grant.Revision, summary, true, "head+tail", totalOmitted);
        return (reference, false);
    }

    // #152 / #160 (D-86). Mark an artifact as cleaned by user storage cleanup without breaking history
    // and WITHOUT allocating new disk blocks so cleanup succeeds even during STORAGE_PAUSED / ENOSPC:
    // renames <id>.meta -> <id>.cleaned in place (same directory POSIX rename) and truncates to 0 bytes,
    // then unlinks the .blob if no remaining uncleaned .meta references that digest.
    internal void MarkCleaned(string artifactId)
    {
        Wire.RequireId(artifactId);
        var metaPath = MetaPath(artifactId);
        var cleanedPath = CleanedPath(artifactId);
        var slot = InspectState(artifactId);
        string? digestToDrop = null;
        if (LocalPathProbe.InspectKind(metaPath) == LocalPathEntryKind.RegularFile)
        {
            try
            {
                var meta = JsonSerializer.Deserialize(Wire.Read(metaPath, 8192), AgentJsonContext.Strict.Meta);
                digestToDrop = meta?.Digest;
            }
            catch { }
            // Step 1 (reference first, zero new blocks): atomic same-directory rename .meta -> .cleaned, then truncate.
            File.Move(metaPath, cleanedPath, overwrite: true);
            try
            {
                using var fs = new FileStream(cleanedPath, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.SetLength(0);
            }
            catch { }
        }
        else if (slot == ArtifactSlotState.Absent)
        {
            OwnerOnlyPath.EnsureDirectory(directory);
            Wire.Write(cleanedPath, [], false);
        }
        if (!string.IsNullOrEmpty(digestToDrop))
        {
            var stillReferenced = Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.meta")
                .Any(path =>
                {
                    try
                    {
                        var m = JsonSerializer.Deserialize(Wire.Read(path, 8192), AgentJsonContext.Strict.Meta);
                        return m != null && !m.Cleaned && m.Digest == digestToDrop;
                    }
                    catch { return true; }
                });
            if (!stillReferenced)
            {
                var blob = BlobPath(digestToDrop);
                if (LocalPathProbe.InspectKind(blob) == LocalPathEntryKind.RegularFile) File.Delete(blob);
            }
        }
    }

    // D-113 (#303). Enumerates artifact IDs whose .meta belongs to the given session.
    internal string[] ListSessionArtifactIds(string sessionId)
    {
        Wire.RequireId(sessionId);
        if (!Directory.Exists(directory)) return [];
        var list = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.meta"))
        {
            try
            {
                if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile) continue;
                var m = JsonSerializer.Deserialize(Wire.Read(path, 8192), AgentJsonContext.Strict.Meta);
                if (m != null && string.Equals(m.SessionId, sessionId, StringComparison.Ordinal) &&
                    Wire.ValidId(m.ArtifactId))
                    list.Add(m.ArtifactId);
            }
            catch { }
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    // D-113 (#303). Permanently deletes an artifact exclusive to a deleted session (.meta, .cleaned,
    // and content-addressed .blob only when no remaining uncleaned .meta references that digest).
    internal bool DeleteExclusiveArtifact(string artifactId)
    {
        Wire.RequireId(artifactId);
        var metaPath = MetaPath(artifactId);
        var cleanedPath = CleanedPath(artifactId);
        string? digestToDrop = null;
        var removed = false;
        if (LocalPathProbe.InspectKind(metaPath) == LocalPathEntryKind.RegularFile)
        {
            try
            {
                var meta = JsonSerializer.Deserialize(Wire.Read(metaPath, 8192), AgentJsonContext.Strict.Meta);
                digestToDrop = meta?.Digest;
            }
            catch { }
            OwnerOnlyPath.DeleteFile(metaPath, OwnerOnlyPath.CaptureFile(metaPath, false));
            removed = true;
        }
        if (LocalPathProbe.InspectKind(cleanedPath) == LocalPathEntryKind.RegularFile)
        {
            OwnerOnlyPath.DeleteFile(cleanedPath, OwnerOnlyPath.CaptureFile(cleanedPath, false));
            removed = true;
        }
        if (!string.IsNullOrEmpty(digestToDrop))
        {
            var stillReferenced = Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.meta")
                .Any(path =>
                {
                    try
                    {
                        var m = JsonSerializer.Deserialize(Wire.Read(path, 8192), AgentJsonContext.Strict.Meta);
                        return m != null && !m.Cleaned && m.Digest == digestToDrop;
                    }
                    catch { return true; }
                });
            if (!stillReferenced)
            {
                var blob = BlobPath(digestToDrop);
                if (LocalPathProbe.InspectKind(blob) == LocalPathEntryKind.RegularFile)
                    OwnerOnlyPath.DeleteFile(blob, OwnerOnlyPath.CaptureFile(blob, false));
            }
        }
        return removed;
    }

    internal (ArtifactRef Reference, string Text) ResolveCommandOutput(
        Conversation session, AccessGrant grant, string artifactId, bool requireWritableSession = true)
    {
        Wire.RequireId(artifactId);
        if (requireWritableSession && (session.Archived || session.ReadOnly)) throw new DeskError("READ_ONLY");
        var revokeSeq = Math.Max(session.Origin?.RedactedThrough ?? 0,
            session.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
        var entry = session.Events
            .Where(e => e.Seq > revokeSeq && e.Item.Artifacts is { Length: > 0 })
            .SelectMany(e => e.Item.Artifacts!)
            .LastOrDefault(a => a.ArtifactId == artifactId && a.SourceId.StartsWith("cmd:", StringComparison.Ordinal));
        if (entry == null)
        {
            var existedBeforeRevoke = session.Events
                .Any(e => e.Seq <= revokeSeq && e.Item.Artifacts?.Any(a => a.ArtifactId == artifactId) == true);
            if (existedBeforeRevoke) throw new DeskError("REVOKED");
            var probeMeta = MetaPath(artifactId);
            if (LocalPathProbe.InspectKind(probeMeta) == LocalPathEntryKind.RegularFile)
                throw new DeskError("DENIED");
            throw new DeskError("NOT_FOUND");
        }

        var slot = InspectState(artifactId);
        if (slot == ArtifactSlotState.Cleaned)
            throw new DeskError("CLEANED");
        if (slot != ArtifactSlotState.Stored)
            throw new DeskError("NOT_FOUND");
        var metaPath = MetaPath(artifactId);
        var meta = JsonSerializer.Deserialize(Wire.Read(metaPath, 8192), AgentJsonContext.Strict.Meta);
        if (meta is not { SchemaVersion: 1 } || !accepted.Contains(meta.Owner) ||
            meta.ArtifactId != artifactId || meta.Kind != "command_output")
            throw new DeskError("DENIED");
        if (meta.SessionId != session.Id)
            throw new DeskError("DENIED");
        if (!string.IsNullOrEmpty(meta.Workspace) && !string.IsNullOrEmpty(session.Workspace) &&
            meta.Workspace != session.Workspace)
            throw new DeskError("REVOKED");
        if (meta.Cleaned)
            throw new DeskError("CLEANED");
        if (meta.Digest != entry.Digest)
            throw new DeskError("DENIED");

        var blobPath = BlobPath(meta.Digest);
        if (LocalPathProbe.InspectKind(blobPath) != LocalPathEntryKind.RegularFile)
            throw new DeskError("NOT_FOUND");
        var bytes = Wire.Read(blobPath, MaxCommandArtifactBytes);
        if (Wire.Hash(bytes) != meta.Digest) throw new DeskError("HISTORY_BROKEN");
        return (entry, Wire.Utf8.GetString(bytes));
    }

    internal (string Text, ArtifactRef? Artifact, bool Truncated) Materialize(
        Conversation session, AccessGrant grant, Material material, int maxInputBudget,
        int? inlineByteOverride = null, int? inlineLineOverride = null)
    {
        var raw = material.Text;
        var rawBytes = Wire.Utf8.GetBytes(raw);
        var lineCount = material.Parts.Length;
        var budgetBytes = inlineByteOverride ??
            Math.Min(DefaultInlineMaxBytes, maxInputBudget > 0 ? Math.Max(1024, maxInputBudget / 2) : DefaultInlineMaxBytes);
        var budgetLines = inlineLineOverride ?? DefaultInlineMaxLines;
        if (rawBytes.Length <= budgetBytes && lineCount <= budgetLines)
            return (raw, null, false);

        var digest = Wire.Hash(rawBytes);
        var artifactId = Wire.Digest(new MaterialArtifactIdPayload(
            identity, session.Id, grant.Revision, material.Source.Id, material.Source.Digest, digest))[..32];

        OwnerOnlyPath.EnsureDirectory(directory);
        var blob = BlobPath(digest);
        if (LocalPathProbe.InspectKind(blob) == null)
            Wire.Write(blob, rawBytes, false);
        var meta = new Meta(1, identity, artifactId, session.Id, digest, "text/plain; charset=utf-8",
            rawBytes.Length, lineCount, material.Source.Id, material.Source.Name,
            material.Source.Digest, grant.Revision);
        Wire.Write(MetaPath(artifactId), JsonSerializer.SerializeToUtf8Bytes(meta, AgentJsonContext.Strict.Meta), false);
        ClearCleanedTombstone(artifactId);

        // Clip head + tail using surrogate-safe clipping without splitting UTF-16 pairs or UTF-8 runes.
        var targetChars = Math.Max(64, Math.Min(raw.Length / 2, Math.Max(64, (budgetBytes - 256) / 3)));
        var headChars = Math.Max(32, (targetChars * 2) / 3);
        var tailChars = Math.Max(32, targetChars - headChars);
        var head = SurrogateSafeClip.KeepHead(raw, headChars);
        var tail = SurrogateSafeClip.KeepTail(raw, tailChars);
        var keptBytes = Wire.Utf8.GetByteCount(head) + Wire.Utf8.GetByteCount(tail);
        var omittedBytes = Math.Max(0, rawBytes.Length - keptBytes);
        var note = $"\n[已截断 · 方向=head+tail · 总字节={rawBytes.Length} · 省略字节={omittedBytes} · 总行数={lineCount} · 产物={artifactId} · 摘要={digest[..12]}]\n";
        var inline = head + note + tail;
        var summary = $"{material.Source.Name}（{rawBytes.Length} 字节，{lineCount} 行，摘要 {digest[..12]}）";
        var reference = new ArtifactRef(artifactId, digest, "text/plain; charset=utf-8", rawBytes.Length,
            lineCount, material.Source.Id, material.Source.Name, material.Source.Digest,
            grant.Revision, summary, true, "head+tail", omittedBytes);
        return (inline, reference, true);
    }

    // R-5 / R05. Resolving an artifact strictly inherits the current material grant and revocation state.
    internal (ArtifactRef Reference, string Text) Resolve(Conversation session, AccessGrant grant, string artifactId)
    {
        Wire.RequireId(artifactId);
        if (session.Archived || session.ReadOnly) throw new DeskError("READ_ONLY");
        var revokeSeq = Math.Max(session.Origin?.RedactedThrough ?? 0,
            session.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
        var entry = session.Events
            .Where(e => e.Seq > revokeSeq && e.Item.Artifacts is { Length: > 0 })
            .SelectMany(e => e.Item.Artifacts!)
            .LastOrDefault(a => a.ArtifactId == artifactId);
        if (entry == null)
        {
            var existedBeforeRevoke = session.Events
                .Any(e => e.Seq <= revokeSeq && e.Item.Artifacts?.Any(a => a.ArtifactId == artifactId) == true);
            throw new DeskError(existedBeforeRevoke ? "REVOKED" : "DENIED");
        }
        if (entry.PermissionRevision != grant.Revision) throw new DeskError("REVOKED");
        var material = grant.Read(entry.SourceId);
        if (material.Source.Digest != entry.SourceDigest) throw new DeskError("CHANGED");
        var slot = InspectState(artifactId);
        if (slot == ArtifactSlotState.Cleaned)
            throw new DeskError("CLEANED");
        if (slot != ArtifactSlotState.Stored)
            throw new DeskError("DENIED");
        var metaPath = MetaPath(artifactId);
        var meta = JsonSerializer.Deserialize(Wire.Read(metaPath, 8192), AgentJsonContext.Strict.Meta);
        if (meta is not { SchemaVersion: 1 } || !accepted.Contains(meta.Owner) || meta.SessionId != session.Id ||
            meta.ArtifactId != artifactId || meta.Digest != entry.Digest ||
            meta.SourceId != entry.SourceId || meta.SourceDigest != entry.SourceDigest ||
            meta.PermissionRevision != grant.Revision)
            throw new DeskError("DENIED");

        var blobPath = BlobPath(meta.Digest);
        if (LocalPathProbe.InspectKind(blobPath) != LocalPathEntryKind.RegularFile)
            throw new DeskError("DENIED");
        var bytes = Wire.Read(blobPath, 2 * 1024 * 1024);
        if (Wire.Hash(bytes) != meta.Digest) throw new DeskError("HISTORY_BROKEN");
        return (entry, Wire.Utf8.GetString(bytes));
    }
}

// #62. Centralized trusted verification of approval grants and provenance.
internal static class ApprovalVerifier
{
    internal static string Fingerprint(DeskBinding app, Conversation session, AccessGrant grant,
        RuntimeCapabilitySnapshot snapshot, string grantId, string action, string step,
        string? toolCallId, string? operationId, string toolId, string toolVersion,
        string toolSchemaDigest, string? originalVersion, string? originalDigest,
        string? candidateDigest, DateTimeOffset until) => Wire.Digest(new ApprovalFingerprintPayload(
        1,
        "local-owner",
        app.Identity,
        app.Generation,
        app.PackageHash,
        session.Id,
        session.Task,
        step,
        toolCallId,
        operationId,
        toolId,
        toolVersion,
        toolSchemaDigest,
        action,
        session.Workspace,
        grant.Target?.RootIdentity,
        originalVersion,
        originalDigest,
        candidateDigest,
        grant.Revision,
        snapshot.SnapshotId,
        grantId,
        until));

    internal static string ResourceFingerprint(DeskBinding app, Conversation session, AccessGrant grant,
        RuntimeCapabilitySnapshot snapshot, string grantId, string appIdentity, long appGeneration,
        string resourceId, string resourceAction, string executor, string interfaceId, string providerDigest,
        string toolId, string toolVersion, string toolSchemaDigest, DateTimeOffset until) => Wire.Digest(new ExternalGrantDigest(
        2, "local-owner", app.Identity, app.Generation, session.Id, appIdentity, appGeneration, resourceId,
        resourceAction, executor, interfaceId, providerDigest, toolId, toolVersion, toolSchemaDigest,
        grant.Revision, snapshot.SnapshotId, grantId, until));

    internal static AuthorizationProvenance CreateResourceProvenance(DeskBinding app, Conversation session,
        AccessGrant grant, RuntimeCapabilitySnapshot snapshot, string grantId, string appIdentity,
        long appGeneration, string resourceId, string resourceAction, string executor, string interfaceId,
        string providerDigest, string toolId, string toolVersion, string toolSchemaDigest, DateTimeOffset until)
    {
        var fp = ResourceFingerprint(app, session, grant, snapshot, grantId, appIdentity, appGeneration,
            resourceId, resourceAction, executor, interfaceId, providerDigest, toolId, toolVersion,
            toolSchemaDigest, until);
        return new(grantId, fp, "local-owner", "read_resource", session.Id, session.Task ?? "", "resource",
            toolId, toolVersion, toolSchemaDigest, snapshot.SnapshotId, grant.Revision, app.Generation,
            SchemaVersion: 2, AppIdentity: appIdentity, AppGeneration: appGeneration, ResourceId: resourceId,
            ResourceAction: resourceAction, Executor: executor, InterfaceId: interfaceId, ProviderDigest: providerDigest);
    }

    internal static AuthorizationProvenance CreateProvenance(DeskBinding app, Conversation session,
        AccessGrant grant, RuntimeCapabilitySnapshot snapshot, string grantId, string action,
        string step, string? toolCallId, string? operationId, string toolId, string toolVersion,
        string toolSchemaDigest, Proposal? proposal, DateTimeOffset until)
    {
        var fp = Fingerprint(app, session, grant, snapshot, grantId, action, step, toolCallId, operationId,
            toolId, toolVersion, toolSchemaDigest, proposal?.File.Version, proposal?.File.Digest,
            proposal?.Fact.After, until);
        return new(grantId, fp, "local-owner", action, session.Id, session.Task ?? "", step,
            toolId, toolVersion, toolSchemaDigest, snapshot.SnapshotId, grant.Revision,
            app.Generation, toolCallId, operationId);
    }

    internal static void VerifyForExecution(DeskBinding app, Conversation session, AccessGrant grant,
        RuntimeCapabilitySnapshot snapshot, AuthorizationProvenance provenance, string expectedToolId,
        string expectedToolVersion, string expectedToolSchemaDigest, Proposal? proposal,
        DateTimeOffset until, DateTimeOffset now, GrantState currentState, bool approve)
    {
        if (provenance.SchemaVersion != 1 || provenance.Subject != "local-owner")
            throw new DeskError("DENIED");
        if (now >= until) throw new DeskError("EXPIRED");
        if (provenance.Generation != app.Generation ||
            provenance.SessionId != session.Id ||
            provenance.TaskId != session.Task ||
            provenance.SnapshotId != snapshot.SnapshotId ||
            provenance.PermissionRevision != grant.Revision ||
            provenance.ToolId != expectedToolId ||
            provenance.ToolVersion != expectedToolVersion ||
            provenance.ToolSchemaDigest != expectedToolSchemaDigest)
            throw new DeskError("STALE");

        var expectedFp = Fingerprint(app, session, grant, snapshot, provenance.GrantId, provenance.Action,
            provenance.Step, provenance.ToolCallId, provenance.OperationId, expectedToolId,
            expectedToolVersion, expectedToolSchemaDigest, proposal?.File.Version,
            proposal?.File.Digest, proposal?.Fact.After, until);
        if (provenance.GrantFingerprint != expectedFp)
            throw new DeskError("STALE");

        if (proposal != null)
        {
            if (provenance.OperationId != proposal.Fact.Id) throw new DeskError("STALE");
            proposal.Verify(app, session, grant, now);
        }

        var action = approve ? GrantAction.Approve : GrantAction.Reject;
        var outcome = HarnessDecisions.StepGrant(currentState, action, true);
        if (outcome.Kind == GrantOutcomeKind.Denied) throw new DeskError("STALE");
        if (outcome.Kind == GrantOutcomeKind.Conflict) throw new DeskError("STALE");
    }
}

// #64. Intra-turn segmented checkpointer operating strictly at closed tool & approval boundaries.
internal static class TurnCheckpointer
{
    internal const int MaxConsecutiveIneffective = 2;
    internal const int MinSavingBytes = 64;

    internal sealed record Candidate(string Text, TurnCheckpointRecord Record, Line[] NewMessages, int PrefixUnits);

    // Group intra-turn messages into indivisible units: an assistant tool_calls message plus all
    // its matching tool results form ONE unit so a checkpoint never splits a call from its result.
    internal static List<List<Line>> PartitionTurnUnits(IReadOnlyList<Line> turnMessages)
    {
        var units = new List<List<Line>>();
        for (var i = 0; i < turnMessages.Count;)
        {
            var msg = turnMessages[i];
            if (msg.Role == "assistant" && msg.Calls is { Length: > 0 })
            {
                var unit = new List<Line> { msg };
                var expected = msg.Calls.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
                i++;
                while (i < turnMessages.Count && turnMessages[i].Role == "tool" &&
                    turnMessages[i].Correlation != null && expected.Contains(turnMessages[i].Correlation!))
                {
                    unit.Add(turnMessages[i]);
                    expected.Remove(turnMessages[i].Correlation!);
                    i++;
                }
                units.Add(unit);
            }
            else
            {
                units.Add([msg]);
                i++;
            }
        }
        return units;
    }

    internal const int MinGoalBudgetBytes = 160;
    internal const int MaxGoalBudgetBytes = 4096;

    // #154 / R-10. Preserve original user goal proportionally to the effective input window.
    internal static int GoalBudgetBytes(int effectiveMaxInput) =>
        effectiveMaxInput <= 0 ? MinGoalBudgetBytes : Math.Clamp(effectiveMaxInput / 5, MinGoalBudgetBytes, MaxGoalBudgetBytes);

    private static string KeepHeadBytes(string text, int maxBytes)
    {
        int usedBytes = 0, usedChars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (usedBytes + rune.Utf8SequenceLength > maxBytes) break;
            usedBytes += rune.Utf8SequenceLength;
            usedChars += rune.Utf16SequenceLength;
        }
        return text[..usedChars];
    }

    private static string KeepTailBytes(string text, int maxBytes)
    {
        var runes = text.EnumerateRunes().ToArray();
        int usedBytes = 0, usedChars = 0;
        for (int i = runes.Length - 1; i >= 0; i--)
        {
            if (usedBytes + runes[i].Utf8SequenceLength > maxBytes) break;
            usedBytes += runes[i].Utf8SequenceLength;
            usedChars += runes[i].Utf16SequenceLength;
        }
        return usedChars == 0 ? "" : text[^usedChars..];
    }

    internal static string FormatGoal(string goal, int effectiveMaxInput, long acceptedSeq)
    {
        var clean = goal.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var budget = GoalBudgetBytes(effectiveMaxInput);
        var rawBytes = Wire.Utf8.GetByteCount(clean);
        if (rawBytes <= budget) return clean;
        var headBudget = Math.Max(48, (budget * 3) / 5);
        var tailBudget = Math.Max(48, budget - headBudget);
        var head = KeepHeadBytes(clean, headBudget);
        var tail = KeepTailBytes(clean, tailBudget);
        var keptBytes = Wire.Utf8.GetByteCount(head) + Wire.Utf8.GetByteCount(tail);
        var omittedBytes = Math.Max(0, rawBytes - keptBytes);
        var seqNote = acceptedSeq > 0 ? $"，原文见 #{acceptedSeq}" : "";
        return $"{head}…（目标按窗口上限截断，省略 {omittedBytes} 字节{seqNote}）…{tail}";
    }

    internal const int MaxCompletedFacts = 24;
    internal const int MaxFailedFacts = 12;
    internal const int MaxTruncatedArtifacts = 8;
    internal const int MaxTodos = 20;
    internal const int MaxWorkingNotesBytes = 4096;
    internal const string WorkingNotesHeading = "## Working Notes（模型推论·待核实，不代表权威事实）";

    // #154 / R-10. Keep runtime-authoritative facts immutable when an external/model summarizer is attached.
    // The summarizer only contributes notes: every line is quoted so it cannot open a sibling section that
    // impersonates an authoritative one, and the notes are clipped so they cannot crowd out the window.
    internal static string ComposeWithSummarizer(string authoritativeSummary, string? summarizerOutput)
    {
        var auth = authoritativeSummary.TrimEnd();
        if (string.IsNullOrWhiteSpace(summarizerOutput)) return auth;
        var raw = summarizerOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (raw.StartsWith(auth, StringComparison.Ordinal)) raw = raw[auth.Length..].Trim();
        var lines = raw.Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => !l.TrimStart().StartsWith("[单回合分段检查点", StringComparison.Ordinal))
            .ToArray();
        var notes = string.Join('\n', lines).Trim();
        if (notes.Length == 0) return auth;
        var clipped = KeepHeadBytes(notes, MaxWorkingNotesBytes);
        if (clipped.Length < notes.Length) clipped += "\n…（模型笔记超出上限，已截断）";
        var quoted = string.Join('\n', clipped.Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l));
        return auth + "\n\n" + WorkingNotesHeading + "\n" + quoted;
    }

    internal static string BuildStructuredSummary(string goal, AccessGrant grant, Conversation session,
        string taskId, IReadOnlyList<List<Line>> prefixUnits, IReadOnlyList<ArtifactRef> artifacts,
        IReadOnlyList<string> openOperations, int effectiveMaxInput = 0, AccessMode? accessMode = null,
        Longe.Agent.Core.ContractLedgerSnapshot? contractLedger = null, bool egressAllowed = true)
    {
        var acceptedSeq = session.Turns.GetValueOrDefault(taskId)?.AcceptedSeq
            ?? session.OwnEvents.FirstOrDefault(e => e.Item.Task == taskId && e.Item.Kind == "accepted")?.Seq ?? 0;
        var ledger = contractLedger ?? ContractLedgerBuilder.BuildFromSession(session, taskId, openOperations: openOperations);
        var renderedLedger = Longe.Agent.Core.ContractLedgerRenderer.RenderBlock(
            ledger, grantValid: true, egressAllowed: egressAllowed);
        // Facts come from every authoritative receipt of this task, not only from the units being folded now:
        // a second checkpoint must not drop what the first one already folded away (R-10).
        var taskEvents = session.OwnEvents.Where(e => e.Item.Task == taskId).ToArray();
        var toolRegistrations = new Dictionary<string, Note>(StringComparer.Ordinal);
        var completedFacts = new List<string>();
        var failedFacts = new List<string>();
        foreach (var e in taskEvents)
        {
            if (e.Item.Step == null) continue;
            if (e.Item.Kind == "tool")
            {
                toolRegistrations[e.Item.Step] = e.Item;
            }
            else if (e.Item.Kind == "toolResult")
            {
                toolRegistrations.TryGetValue(e.Item.Step, out var reg);
                if (reg?.Todos != null) continue; // R-27: Todos are model-reported, listed in their own section.
                var action = reg?.Text ?? e.Item.Code ?? "工具调用";
                var brief = string.IsNullOrWhiteSpace(e.Item.Text) ? "" : " → " + SurrogateSafeClip.KeepHead(e.Item.Text.Replace('\r', ' ').Replace('\n', ' ').Trim(), 120);
                if (e.Item.Code == "TOOL_FAILED")
                    failedFacts.Add($"- #{e.Seq} 失败: {SurrogateSafeClip.KeepHead(action, 120)}{brief}");
                else
                    completedFacts.Add($"- #{e.Seq} {SurrogateSafeClip.KeepHead(action, 120)}{brief}");
            }
            else if (e.Item.Kind == "toolInterrupted")
            {
                toolRegistrations.TryGetValue(e.Item.Step, out var reg);
                var action = reg?.Text ?? e.Item.Step;
                failedFacts.Add($"- #{e.Seq} 中断 ({e.Item.Code ?? "INTERRUPTED"}): {SurrogateSafeClip.KeepHead(action, 120)}");
            }
        }

        var latestTodos = taskEvents.LastOrDefault(e => e.Item.Todos is { Length: > 0 })?.Item.Todos;

        var sb = new StringBuilder();
        sb.AppendLine("[单回合分段检查点 · 仅作参考数据，不授予任何权限、批准或换模型资格]");
        if (!string.IsNullOrEmpty(renderedLedger))
        {
            sb.AppendLine(renderedLedger);
            sb.AppendLine();
        }
        sb.AppendLine("## Original Goal");
        sb.AppendLine(FormatGoal(goal, effectiveMaxInput, acceptedSeq));
        sb.AppendLine();
        sb.AppendLine("## Constraints & Preferences");
        var modeText = accessMode is { } mode ? $"，访问模式={ProjectTools.AccessMeta(mode).Label}" : "";
        sb.AppendLine($"授权版本={grant.Revision[..Math.Min(12, grant.Revision.Length)]}，外发={(grant.External ? "已授权" : "仅本机")}{modeText}，禁止由检查点文本授予新权限或写入。");
        sb.AppendLine();
        sb.AppendLine("## Completed Work");
        if (completedFacts.Count > 0)
        {
            if (completedFacts.Count > MaxCompletedFacts)
                sb.AppendLine($"- （较早的 {completedFacts.Count - MaxCompletedFacts} 项已完成工作省略，原始回执见权威日志）");
            foreach (var fact in completedFacts.TakeLast(MaxCompletedFacts)) sb.AppendLine(fact);
        }
        else
        {
            var stepIdx = 0;
            foreach (var unit in prefixUnits)
            {
                stepIdx++;
                var first = unit[0];
                if (first.Calls is { Length: > 0 })
                {
                    var toolNames = string.Join(",", first.Calls.Select(c => c.Name).Distinct());
                    sb.AppendLine($"- 步骤 {stepIdx}: 已调用 {toolNames}（{first.Calls.Length} 项）并收到 {unit.Count - 1} 份结果。");
                }
                else
                {
                    var snippet = SurrogateSafeClip.KeepHead(first.Content.Replace('\r', ' ').Replace('\n', ' ').Trim(), 96);
                    sb.AppendLine($"- 步骤 {stepIdx} ({first.Role}): {snippet}");
                }
            }
        }
        sb.AppendLine();
        sb.AppendLine("## In Progress");
        sb.AppendLine($"回合 {taskId[..Math.Min(12, taskId.Length)]} 将基于检查点与近期后缀继续未完成推理，不重复执行已完成工具。");
        sb.AppendLine();
        sb.AppendLine("## Blocked / Unknown");
        if (openOperations.Count == 0 && failedFacts.Count == 0 && !artifacts.Any(a => a.Truncated))
        {
            sb.AppendLine("无未决操作或失败工具。");
        }
        else
        {
            foreach (var op in openOperations) sb.AppendLine($"- 待核对操作: {op}");
            if (failedFacts.Count > MaxFailedFacts)
                sb.AppendLine($"- （较早的 {failedFacts.Count - MaxFailedFacts} 项失败或中断省略，原始回执见权威日志）");
            foreach (var fail in failedFacts.TakeLast(MaxFailedFacts)) sb.AppendLine(fail);
            var truncated = artifacts.Where(a => a.Truncated).ToArray();
            if (truncated.Length > MaxTruncatedArtifacts)
                sb.AppendLine($"- （较早的 {truncated.Length - MaxTruncatedArtifacts} 份截断产物省略）");
            foreach (var trunc in truncated.TakeLast(MaxTruncatedArtifacts))
                sb.AppendLine($"- 截断产物: {trunc.ArtifactId}（{trunc.SourceName}，省略 {trunc.OmittedBytes} 字节）");
        }
        if (latestTodos is { Length: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Model-Reported Progress");
            sb.AppendLine("（以下为模型填写的待办清单，按 R-27 不作为完成证据）");
            foreach (var item in latestTodos.Take(MaxTodos))
                sb.AppendLine($"- [{item.Status}] {SurrogateSafeClip.KeepHead(item.Text.Replace('\r', ' ').Replace('\n', ' ').Trim(), 120)}");
            if (latestTodos.Length > MaxTodos) sb.AppendLine($"- （另有 {latestTodos.Length - MaxTodos} 项待办省略）");
        }
        sb.AppendLine();
        sb.AppendLine("## Key Decisions");
        var decisions = taskEvents
            .Where(e => e.Item.Kind is "plan" or "approvedPlan" or "revisePlan" or "answered" or "declined" or "receipt")
            .Select(e =>
            {
                if (e.Item.Kind == "answered" && !string.IsNullOrWhiteSpace(e.Item.Text))
                {
                    var ans = SurrogateSafeClip.KeepHead(e.Item.Text.Replace('\r', ' ').Replace('\n', ' ').Trim(), 160);
                    return $"#{e.Seq} answered: {ans}";
                }
                return $"#{e.Seq} {e.Item.Kind}";
            }).ToArray();
        sb.AppendLine(decisions.Length == 0 ? "尚无已确认文档决定。" : string.Join("；", decisions));
        sb.AppendLine();
        sb.AppendLine("## Next Steps");
        sb.AppendLine("结合近期后缀与关键引用完成当前回合的目标。");
        sb.AppendLine();
        sb.AppendLine("## Critical References");
        var refs = taskEvents
            .Where(e => e.Item.Kind is "toolResult" or "receipt" && e.Item.Sources != null)
            .SelectMany(e => e.Item.Sources!.Select(s => $"#{e.Seq}:{s.Name}({s.Digest[..Math.Min(8, s.Digest.Length)]})"))
            .Distinct().Take(16).ToArray();
        if (refs.Length > 0) sb.AppendLine("来源: " + string.Join(", ", refs));
        if (artifacts.Count > 0)
            sb.AppendLine("产物: " + string.Join(", ", artifacts.Select(a => $"{a.ArtifactId}({a.Digest[..Math.Min(8, a.Digest.Length)]})").Distinct()));
        if (refs.Length == 0 && artifacts.Count == 0) sb.AppendLine("无外部文件引用。");
        return sb.ToString().TrimEnd();
    }
}
