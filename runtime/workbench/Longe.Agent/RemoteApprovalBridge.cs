using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;

namespace Longe.Agent;

/// <summary>M18 (#427, D-141, Workbench R-75). Dedicated remote approval payload — never deserializes ReviewInput directly.</summary>
public sealed record RemoteApproveInput(
    string RequestId,
    string SessionId,
    string TaskId,
    string DecisionId,
    bool Approve,
    string ExpectedKind,
    long ExpectedSeq,
    string PayloadSha256,
    string? Mode = null,
    bool Confirmed = false,
    string? Revise = null);

public sealed record RemotePendingApprovalView(
    string SessionId,
    string TaskId,
    string DecisionId,
    string Kind,
    long ExpectedSeq,
    string PayloadSha256,
    string Summary,
    bool SandboxRelax,
    bool ContinueInBackground,
    string? TargetPath = null,
    string? Command = null,
    string? Workdir = null,
    string? PlanDigest = null,
    long? PlanSeq = null,
    string? NetworkTarget = null,
    string? StoredMode = null,
    string? EffectiveMode = null,
    string? Before = null,
    string? After = null,
    bool ContentTruncated = false,
    string? EscalationReason = null);

public sealed record RemoteApproveResultView(
    long Seq,
    string Status,
    bool Replayed,
    string DecisionId,
    string Kind,
    string? ByDeviceId,
    string? ByDeviceName,
    string? ExecutionRequestId = null,
    string? ExecutionTaskId = null,
    string? EffectiveMode = null);

public sealed record RemoteRevokeImpactView(
    string DeviceId,
    int VoidedSteers,
    string[] StoppedSessions,
    string[] SupersededDecisions,
    string[] PreservedCommandIds);

public sealed partial class AgentDesk
{
    private sealed record RemoteDecisionRecord(
        string Status, // "approved" | "rejected" | "superseded"
        string Kind,
        string? ByDeviceId,
        string? ByDeviceName,
        long Seq,
        string? ExecutionRequestId = null,
        string? ExecutionTaskId = null,
        string? EffectiveMode = null,
        string SessionId = "");

    private const int MaxDecisionRecords = 2048;
    /// <summary>A change longer than this cannot be reviewed in full on a remote screen, so it is approved locally.</summary>
    internal const int MaxRemoteReviewChars = 256 * 1024;
    private readonly Dictionary<string, RemoteDecisionRecord> remoteDecisionRecords = new(StringComparer.Ordinal);
    private readonly Queue<string> remoteDecisionOrder = new();

    private void RememberRemoteDecisionLocked(string decisionId, RemoteDecisionRecord record)
    {
        if (!remoteDecisionRecords.ContainsKey(decisionId)) remoteDecisionOrder.Enqueue(decisionId);
        remoteDecisionRecords[decisionId] = record;
        while (remoteDecisionOrder.Count > MaxDecisionRecords)
            remoteDecisionRecords.Remove(remoteDecisionOrder.Dequeue());
    }

    private static bool ExceedsRemoteReview(Decision wait) =>
        wait.Action is { } act && act.Tool != ProjectTools.Run &&
        (act.Before?.Length ?? 0) + (act.After?.Length ?? 0) > MaxRemoteReviewChars;

    private static string? Head(string? text, int limit) =>
        text is null || text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    /// <summary>M18 (#427). Fired after a pending approval settles so RemoteStreamHub can notify sibling devices.</summary>
    public event Action<string, string, string, string>? OnRemoteDecisionResolved;

    private static string ClassifyRemoteApprovalKind(Decision wait)
    {
        if (wait.Action is { } act)
        {
            if (act.Tool == ProjectTools.Run) return "command";
            return act.Create ? "fileCreate" : "fileWrite";
        }
        if (wait.Kind == ProjectPlan.DecisionKind) return "projectPlan";
        if (wait.Kind == ProjectPlan.AmendDecisionKind) return "projectPlanAmend";
        if (wait.Web is { } net)
            return net.Scope == WebDecision.AskOnce ? "networkOnce" : "networkSession";
        if (wait.Card is not null) return "liupei";
        if (string.Equals(wait.Kind, "taskBoard", StringComparison.OrdinalIgnoreCase)) return "taskBoard";
        return "resourceWrite";
    }

    private static bool IsClosedRemoteApproveKind(string kind) => kind is
        "fileWrite" or "fileCreate" or "command" or "projectPlan" or "projectPlanAmend" or "networkOnce";

    private static string ComputeCanonicalSha256(params string[] fields)
    {
        var parts = new byte[fields.Length][];
        var total = 0;
        for (var i = 0; i < fields.Length; i++)
        {
            parts[i] = Encoding.UTF8.GetBytes(fields[i] ?? "");
            total += 4 + parts[i].Length;
        }
        var buf = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), p.Length);
            offset += 4;
            p.CopyTo(buf, offset);
            offset += p.Length;
        }
        return Convert.ToHexStringLower(SHA256.HashData(buf));
    }

    private static string ComputeDecisionPayloadSha256(Decision wait, string remoteKind)
    {
        if (wait.Action is { } act)
        {
            if (act.Tool == ProjectTools.Run)
            {
                return ComputeCanonicalSha256(
                    "remote-approve/v1",
                    "command",
                    act.Tool,
                    act.Command ?? "",
                    act.Execution?.Directory.Path ?? "",
                    act.Execution?.Shell ?? "",
                    act.EscalationReason ?? "",
                    act.ContinueInBackground ? "bg" : "fg");
            }
            return ComputeCanonicalSha256(
                "remote-approve/v1",
                remoteKind,
                act.Tool,
                act.Path ?? "",
                act.Create ? "create" : "write",
                act.Before ?? "",
                act.After ?? "");
        }
        if (wait.ProjectPlan is not null)
        {
            return ComputeCanonicalSha256(
                "remote-approve/v1",
                remoteKind,
                wait.Kind,
                wait.ProjectPlanDigest ?? "",
                wait.PlanSeq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (wait.Web is { } net)
        {
            return ComputeCanonicalSha256(
                "remote-approve/v1",
                remoteKind,
                net.Scope.ToString(),
                net.Request.Tool,
                net.Request.Value,
                net.Service ?? "");
        }
        return ComputeCanonicalSha256("remote-approve/v1", remoteKind, wait.Kind, wait.Id, wait.Text);
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static AccessMode? ParseOptionalMode(string? raw) => raw switch
    {
        null or "" => null,
        "plan" => AccessMode.Plan,
        "ask" => AccessMode.Ask,
        "acceptEdits" => AccessMode.AcceptEdits,
        "full" => AccessMode.Full,
        _ => throw new DeskError("BAD_INPUT")
    };

    /// <summary>M18 (#427). Pure read of current pending approval metadata including exact payloadSha256 and expectedSeq.</summary>
    public RemotePendingApprovalView? GetPendingApproval(string sessionId, RemoteCallerContext caller)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(Wire.RequireId(sessionId));
            RequireRemoteSessionVisibleLocked(s, caller);
            if (!active.TryGetValue(s.Id, out var job) || job.Pending is not { } wait || wait.Questions is not null)
                return null;
            if (wait.State != GrantState.Pending) return null;

            var kind = ClassifyRemoteApprovalKind(wait);
            var digest = ComputeDecisionPayloadSha256(wait, kind);
            var eff = EffectiveModeForSession(s);
            var file = wait.Action is { } act && act.Tool != ProjectTools.Run ? act : null;
            var cut = ExceedsRemoteReview(wait);
            return new RemotePendingApprovalView(
                SessionId: s.Id,
                TaskId: job.Id,
                DecisionId: wait.Id,
                Kind: kind,
                ExpectedSeq: s.Seq,
                PayloadSha256: digest,
                Summary: wait.Text,
                SandboxRelax: wait.Action?.EscalationReason is not null,
                ContinueInBackground: wait.Action?.ContinueInBackground == true,
                TargetPath: wait.Action?.Path,
                Command: wait.Action?.Command,
                Workdir: wait.Action?.Execution?.Directory.Path,
                PlanDigest: wait.ProjectPlanDigest,
                PlanSeq: wait.ProjectPlan is not null ? wait.PlanSeq : null,
                NetworkTarget: wait.Web?.Request.Value,
                StoredMode: FormatAccessMode(s.Mode),
                EffectiveMode: FormatAccessMode(eff),
                Before: cut ? Head(file?.Before, MaxRemoteReviewChars / 2) : file?.Before,
                After: cut ? Head(file?.After, MaxRemoteReviewChars / 2) : file?.After,
                ContentTruncated: cut,
                EscalationReason: wait.Action?.EscalationReason);
        }
    }

    /// <summary>
    /// M18 (#427, D-141, Workbench R-75).
    /// Dedicated remote approval entry point with strict field binding, closed approval kinds,
    /// constant-time payloadSha256 verification, atomic CAS against local/concurrent remote decisions,
    /// projectPlan clamping inheritance, and full audit trail.
    /// </summary>
    public RemoteApproveResultView InvokeRemoteApprove(RemoteApproveInput input, RemoteCallerContext caller)
    {
        if (!caller.IsOperator)
            throw new DeskError("REMOTE_ROLE_FORBIDDEN");
        if (input is null ||
            string.IsNullOrWhiteSpace(input.RequestId) ||
            string.IsNullOrWhiteSpace(input.SessionId) ||
            string.IsNullOrWhiteSpace(input.TaskId) ||
            string.IsNullOrWhiteSpace(input.DecisionId) ||
            string.IsNullOrWhiteSpace(input.ExpectedKind) ||
            string.IsNullOrWhiteSpace(input.PayloadSha256) ||
            input.ExpectedSeq <= 0)
            throw new DeskError("REMOTE_CONFIRMATION_REQUIRED");
        if (input.Revise is not null)
            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");

        AuthorizeRemoteOperation("decide", caller);
        var requestedMode = ParseOptionalMode(input.Mode);

        string? notifySession = null;
        string? notifyDecision = null;
        string? notifyStatus = null;
        string? notifyBy = null;
        RemoteApproveResultView result;

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(Wire.RequireId(input.SessionId));
            RequireRemoteSessionVisibleLocked(s, caller);
            RequireRemoteExecutor(s);

            // 1. Check already-settled decision (atomic idempotency for same-direction replay; STALE_DECISION for opposite/superseded).
            if (remoteDecisionRecords.TryGetValue(input.DecisionId, out var priorRec))
            {
                // A decision id settled in another conversation says nothing about this one.
                if (!string.Equals(priorRec.SessionId, s.Id, StringComparison.Ordinal))
                    throw new DeskError("STALE_DECISION");
                if ((input.Approve && priorRec.Status == "approved") ||
                    (!input.Approve && priorRec.Status == "rejected"))
                {
                    return new RemoteApproveResultView(
                        priorRec.Seq, priorRec.Status, Replayed: true, input.DecisionId, priorRec.Kind,
                        priorRec.ByDeviceId, priorRec.ByDeviceName, priorRec.ExecutionRequestId,
                        priorRec.ExecutionTaskId, priorRec.EffectiveMode);
                }
                throw new DeskError("STALE_DECISION");
            }
            if (s.Grants.TryGetValue(input.DecisionId, out var priorGrant) && priorGrant.State != GrantState.Pending)
            {
                var wasApproved = priorGrant.State is GrantState.Approved or GrantState.Consumed;
                var wasRejected = priorGrant.State == GrantState.Rejected;
                if ((input.Approve && wasApproved) || (!input.Approve && wasRejected))
                {
                    return new RemoteApproveResultView(
                        s.Seq, wasApproved ? "approved" : "rejected", Replayed: true, input.DecisionId,
                        input.ExpectedKind, ByDeviceId: null, ByDeviceName: "本机");
                }
                throw new DeskError("STALE_DECISION");
            }

            // 2. Verify active pending wait matches session + task + decisionId.
            if (!active.TryGetValue(s.Id, out var job) || job.Id != input.TaskId ||
                job.Pending is not { } wait || wait.Id != input.DecisionId ||
                wait.Questions is not null || s.Phase != JobState.Waiting ||
                wait.State != GrantState.Pending)
                throw new DeskError("STALE_DECISION");

            var actualKind = ClassifyRemoteApprovalKind(wait);
            var actualDigest = ComputeDecisionPayloadSha256(wait, actualKind);
            var capMode = ParseCapMode(caller.EffectiveCap);

            // 3. Policy checks on closed kind, sandboxRelax, continueInBackground, and mode elevation BEFORE mutation.
            if (input.Approve)
            {
                if (!IsClosedRemoteApproveKind(actualKind))
                    throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                if (ExceedsRemoteReview(wait))
                    throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                if (wait.Action?.EscalationReason is not null && capMode != AccessMode.Full)
                    throw new DeskError("REMOTE_SANDBOX_RELAX_FORBIDDEN");
                if (wait.Action?.ContinueInBackground == true && capMode != AccessMode.Full)
                    throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");

                if (actualKind == "projectPlan")
                {
                    if (requestedMode is not { } pm || pm is not (AccessMode.Ask or AccessMode.AcceptEdits or AccessMode.Full))
                        throw new DeskError("REMOTE_CONFIRMATION_REQUIRED");
                    if (AccessRank(pm) > AccessRank(capMode))
                        throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                }
                else if (actualKind is "fileWrite" or "fileCreate" or "command")
                {
                    if (requestedMode is { } cm)
                    {
                        if (AccessRank(cm) > AccessRank(capMode))
                            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                        if (cm is AccessMode.AcceptEdits or AccessMode.Full && !input.Confirmed)
                            throw new DeskError("REMOTE_CONFIRMATION_REQUIRED");
                        if (wait.Action!.ContinueInBackground || wait.Action.EscalationReason is not null ||
                            !projectTools || !ProjectTools.AllowsWithoutAsking(cm, wait.Action.Tool) ||
                            job.Project is null || !job.Project.AllowsAction(cm, wait.Action))
                            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                    }
                }
                else if (requestedMode is not null)
                {
                    throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                }
            }
            else if (requestedMode is not null)
            {
                throw new DeskError("BAD_INPUT");
            }

            // 4. Constant-time binding verification (kind, seq, sha256) — zero mutation on mismatch.
            if (!string.Equals(input.ExpectedKind, actualKind, StringComparison.Ordinal) ||
                input.ExpectedSeq != s.Seq ||
                !FixedTimeEqualsAscii(input.PayloadSha256, actualDigest))
                throw new DeskError("STALE_DECISION");

            if (Now >= wait.Until)
            {
                wait.ExpireGrant();
                throw new DeskError("STALE_DECISION");
            }

            if (input.Approve) binding.Space.RequireChange();

            var auditTag = $"（远端设备：{caller.DeviceName} [{caller.DeviceId} · gen={caller.SessionGen} · decision={wait.Id} · sha256={actualDigest}]）";

            // 5. Execute atomic CAS decision by kind.
            currentRemoteCaller = caller;
            try
            {
                Check(job, false);
                var expectedToolId = wait.Proposal != null ? Contracts.Propose : wait.Web?.Request.Tool ?? wait.Action?.Tool ??
                    (wait.Card != null ? Contracts.Covenant :
                     wait.Kind == ProjectPlan.AmendDecisionKind ? ProjectPlan.AmendTool :
                     wait.ProjectPlan != null ? ProjectPlan.Tool : "plan_approval");
                var expectedToolVersion = wait.Proposal != null ? binding.EditorVersion : job.Snapshot.RuntimeVersion;
                var expectedSchemaDigest = wait.Proposal != null ? Contracts.ToolSchemaDigest(Contracts.Propose) :
                    wait.Web != null ? Contracts.ToolSchemaDigest(wait.Web.Request.Tool) :
                    wait.Action != null ? Contracts.ToolSchemaDigest(wait.Action.Tool) :
                    wait.Kind == ProjectPlan.AmendDecisionKind ? Contracts.ToolSchemaDigest(ProjectPlan.AmendTool) :
                    wait.ProjectPlan != null ? Contracts.ToolSchemaDigest(ProjectPlan.Tool) : job.Snapshot.ToolCatalogDigest;
                var provenance = wait.Provenance ?? throw new DeskError("STALE_DECISION");
                ApprovalVerifier.VerifyForExecution(binding, s, job.Grant, job.Snapshot, provenance,
                    expectedToolId, expectedToolVersion, expectedSchemaDigest, wait.Proposal, wait.Until,
                    Now, wait.State, input.Approve);

                if (wait.Kind == ProjectPlan.DecisionKind && wait.ProjectPlan is { } planDraft)
                {
                    CancelColdReview(s.Id);
                    if (!input.Approve)
                    {
                        if (!wait.TryStepGrant(GrantAction.Reject)) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        Move(job, JobSignal.Decline, "declined", "未采纳计划契约" + auditTag, provenance: provenance);
                        wait.Answer.TrySetResult(new(Course.End));
                        result = RecordAndBuildResult(wait.Id, actualKind, "rejected", caller, s);
                    }
                    else
                    {
                        Check(job);
                        binding.Space.RequireRequest();
                        // ProjectPlan approval derives a new execution turn -> counts as a remote instruction and clamps!
                        var nextMode = requestedMode!.Value == AccessMode.Full ? AccessMode.AcceptEdits : requestedMode.Value;
                        var planExecReqId = ProjectPlan.ExecutionRequestId(wait.Id);
                        if (s.Requests.ContainsKey(planExecReqId)) throw new DeskError("CONFLICT");
                        var view = View(s);
                        var execModel = Resolve(s) ?? throw new DeskError("MODEL");
                        var editor = ReadEditor();
                        job.Grant.Check();
                        var planRemoteStamp = ComputeClampedStamp(s, caller, s.Seq + 3);
                        var effectiveExecMode = EffectiveModeFor(requestedMode.Value, planRemoteStamp);
                        var execProject = ProjectFor(s, execModel, job.Grant, excluded: false, probesOnly: false, modeOverride: effectiveExecMode)
                            ?? throw new DeskError("FOLDER");
                        var execWeb = WebFor(s, execModel, "longe", null);
                        var execSnapshot = ResolveSnapshot(execModel, job.Grant, write: false, editor,
                            project: execProject, executor: "longe", hasActivePlan: true, webTools: execWeb != null, uiSession: s);
                        ValidateModel(execModel, execSnapshot, job.Grant, write: false, s.Id);
                        var acceptedPlanRecord = new ProjectPlanRecord(wait.Id, wait.ProjectPlanDigest!, wait.PlanSeq,
                            planDraft.Goal, planDraft.Criteria, planDraft.OutOfScope, planDraft.PlannedFiles,
                            planDraft.VerifyCommands, requestedMode.Value, planExecReqId,
                            planDraft.EffectiveCriteria(), planDraft.OutOfScopePaths);
                        var execText = ProjectPlan.ExecutionText(wait.PlanSeq, planDraft.Goal);
                        var execUserDir = !s.Tutorial && execModel.Profile.Dialogue ? ReadUserInstructionsDir() : null;
                        var execPinned = !s.Tutorial && execModel.Profile.Dialogue
                            ? PinnedInstructions.Discover(execProject.Root, execUserDir, EffectiveMaxInputOf(execSnapshot))
                            : null;
                        RequireMemoryEgress(s, execModel);
                        var execFingerprint = Wire.Digest(new PlanExecFingerprintPayload(
                            s.Id, planExecReqId, wait.Id, wait.ProjectPlanDigest, requestedMode.Value, s.Model));
                        var execJob = new Job(s, Wire.Id(), job.Grant, execModel, execSnapshot, execText, write: false, editor.Revision,
                            project: execProject, executor: "longe", pinnedInstructions: execPinned, activePlan: acceptedPlanRecord,
                            guardSettings: binding.GuardSettings?.Invoke()) { Web = execWeb, DesktopUi = DesktopUi };
                        var execSummary = Prepare(execJob, view, ignoreBusy: true);
                        execModel.Preflight(execJob.NextTurn());

                        if (!wait.TryApproveAndConsume()) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        var (nextCode, nextLabel) = ProjectTools.AccessMeta(requestedMode.Value);
                        var consumedProvenance = provenance with { Consumed = true };
                        Move(job, JobSignal.Resume, "projectPlanAccepted",
                            $"已接受计划契约（#{wait.PlanSeq}），切换至{nextLabel}并开始执行" + auditTag,
                            provenance: consumedProvenance, projectPlan: acceptedPlanRecord);
                        Move(job, JobSignal.Finish, "answer", "已确认计划契约，开始按计划执行。");
                        var finalRemoteStamp = ComputeClampedStamp(s, caller, s.Seq + 2);
                        log.Append(s, new Note("access", "访问权限改为" + nextLabel + auditTag, Code: nextCode, RemoteTurn: finalRemoteStamp));
                        if (execSummary != null) Summarize(s, execSummary);
                        var accepted = log.Append(s, new Note("accepted", execText, execJob.Id, JobState.Accepted, planExecReqId, execFingerprint,
                            Model: s.Model, Sources: job.Grant.Materials.Select(m => m.Source).ToArray(),
                            Generation: binding.Generation, Capability: execJob.Snapshot.ToStamp(),
                            ProjectInput: execJob.PinnedInstructions is { PinnedBlock.Length: > 0 } ? true : null,
                            ProjectPlan: acceptedPlanRecord, RemoteTurn: finalRemoteStamp));
                        execJob.AcceptedUserSeq = accepted.Seq;
                        if (execJob.PinnedInstructions != null) lockedInstructions[s.Id] = execJob.PinnedInstructions;
                        else lockedInstructions.Remove(s.Id);
                        freshGroups.Remove(s.Id);
                        active[s.Id] = execJob;
                        wait.Answer.TrySetResult(new(Course.End));
                        var worker = Task.Run(() => DriveAsync(execJob));
                        workers.Add(worker);
                        _ = worker.ContinueWith(t => { lock (sync) workers.Remove(t); }, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                        result = RecordAndBuildResult(wait.Id, actualKind, "approved", caller, s,
                            planExecReqId, execJob.Id, FormatAccessMode(effectiveExecMode));
                    }
                }
                else if (wait.Kind == ProjectPlan.AmendDecisionKind && wait.ProjectPlan is { } amendDraft && wait.PreviousPlan is { } prevPlan)
                {
                    if (!input.Approve)
                    {
                        if (!wait.TryStepGrant(GrantAction.Reject)) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        Move(job, JobSignal.Resume, "projectPlanAmendDeclined",
                            $"未采纳计划修订，原计划（#{prevPlan.PlanSeq}）保持不变" + auditTag, provenance: provenance);
                        wait.Answer.TrySetResult(new(Course.Denied));
                        result = RecordAndBuildResult(wait.Id, actualKind, "rejected", caller, s);
                    }
                    else
                    {
                        Check(job);
                        if (!wait.TryApproveAndConsume()) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        var amendedRecord = new ProjectPlanRecord(wait.Id, wait.ProjectPlanDigest!, wait.PlanSeq,
                            amendDraft.Goal, amendDraft.Criteria, amendDraft.OutOfScope, amendDraft.PlannedFiles,
                            amendDraft.VerifyCommands, job.Project!.Mode, prevPlan.ExecutionRequestId,
                            amendDraft.EffectiveCriteria(), amendDraft.OutOfScopePaths,
                            SupersedesPlanSeq: prevPlan.PlanSeq, AmendReason: amendDraft.AmendReason);
                        job.ActivePlan = amendedRecord;
                        Move(job, JobSignal.Resume, "projectPlanAmended",
                            $"已批准计划修订（#{wait.PlanSeq}，修订自 #{prevPlan.PlanSeq}；理由：{amendDraft.AmendReason}）" + auditTag,
                            provenance: provenance with { Consumed = true }, projectPlan: amendedRecord);
                        wait.Answer.TrySetResult(new(Course.Approved));
                        result = RecordAndBuildResult(wait.Id, actualKind, "approved", caller, s);
                    }
                }
                else if (wait.Web is { } net)
                {
                    job.Pending = null;
                    DecideWeb(job, wait, net, input.Approve, provenance, auditTag);
                    result = RecordAndBuildResult(wait.Id, actualKind, input.Approve ? "approved" : "rejected", caller, s);
                }
                else if (wait.Action is not null)
                {
                    if (input.Approve)
                    {
                        Check(job);
                        if (job.Project is null || (job.Project.Mode == AccessMode.Plan && requestedMode is null))
                            throw new DeskError("STALE_DECISION");
                        if (!wait.TryApproveAndConsume()) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        if (requestedMode is { } nextMode)
                        {
                            var (code, label) = ProjectTools.AccessMeta(nextMode);
                            var keepStamp = s.RemoteTurn is { Kind: "clamped" }
                                ? ComputeClampedStamp(s, caller, s.Seq + 1)
                                : s.RemoteTurn;
                            log.Append(s, new Note("access", "访问权限改为" + label + auditTag, Code: code, RemoteTurn: keepStamp));
                            job.Project.SetMode(EffectiveModeFor(nextMode, keepStamp));
                        }
                        Move(job, JobSignal.Resume, "actionApproved", "已批准：" + wait.Text + auditTag,
                            provenance: provenance with { Consumed = true });
                        wait.Answer.TrySetResult(new(Course.Approved));
                        result = RecordAndBuildResult(wait.Id, actualKind, "approved", caller, s,
                            effectiveMode: FormatAccessMode(job.Project.Mode));
                    }
                    else
                    {
                        if (!wait.TryStepGrant(GrantAction.Reject)) throw new DeskError("STALE_DECISION");
                        job.Pending = null;
                        Move(job, JobSignal.Resume, "actionDenied", "已拒绝：" + wait.Text + auditTag, provenance: provenance);
                        wait.Answer.TrySetResult(new(Course.Denied));
                        result = RecordAndBuildResult(wait.Id, actualKind, "rejected", caller, s);
                    }
                }
                else
                {
                    // Non-approvable kinds (liupei / proposal / plan / resourceWrite): only Reject is allowed remotely.
                    if (input.Approve) throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
                    if (!wait.TryStepGrant(GrantAction.Reject)) throw new DeskError("STALE_DECISION");
                    job.Pending = null;
                    if (wait.Card is not null)
                    {
                        Move(job, JobSignal.Resume, "covenantReturned", "已从远端拒绝约定卡" + auditTag, provenance: provenance);
                        wait.Answer.TrySetResult(new(Course.Revise, "远端设备拒绝了本次约定卡。"));
                    }
                    else
                    {
                        var rejected = wait.Proposal is null ? null : DocumentService.Change(wait.Proposal.Fact, OperationCommand.Reject);
                        Move(job, JobSignal.Decline, "declined", "已从远端拒绝修改，文件未变" + auditTag,
                            document: rejected, provenance: provenance);
                        wait.Answer.TrySetResult(new(Course.End));
                    }
                    result = RecordAndBuildResult(wait.Id, actualKind, "rejected", caller, s);
                }

                notifySession = s.Id;
                notifyDecision = wait.Id;
                notifyStatus = result.Status;
                notifyBy = caller.DeviceName;
            }
            finally
            {
                currentRemoteCaller = null;
            }
        }

        if (notifySession is not null && notifyDecision is not null && notifyStatus is not null)
            OnRemoteDecisionResolved?.Invoke(notifySession, notifyDecision, notifyStatus, notifyBy ?? caller.DeviceName);

        return result;
    }

    private RemoteApproveResultView RecordAndBuildResult(
        string decisionId,
        string kind,
        string status,
        RemoteCallerContext caller,
        Conversation s,
        string? execReqId = null,
        string? execTaskId = null,
        string? effectiveMode = null)
    {
        var seq = s.Seq;
        RememberRemoteDecisionLocked(decisionId, new RemoteDecisionRecord(
            status, kind, caller.DeviceId, caller.DeviceName, seq, execReqId, execTaskId, effectiveMode, s.Id));
        return new RemoteApproveResultView(seq, status, Replayed: false, decisionId, kind,
            caller.DeviceId, caller.DeviceName, execReqId, execTaskId, effectiveMode);
    }

    /// <summary>
    /// M18 (#427, Spec 5.2). Called immediately when a remote device is revoked:
    /// 1) Voids all queued steers submitted by the revoked device;
    /// 2) Stops any active turn whose latest remote instruction came from the revoked device,
    ///    superseding its pending decision (DeviceRevoked) so subsequent local mode changes cannot release it;
    /// 3) Preserves already-started background commands instead of force-killing them, returning their IDs for manual stop.
    /// </summary>
    public RemoteRevokeImpactView OnRemoteDeviceRevoked(string deviceId)
    {
        var voidedSteers = 0;
        var stoppedSessions = new List<string>();
        var supersededDecisions = new List<string>();
        var preservedCmdIds = new List<string>();
        var notifications = new List<(string SessionId, string DecisionId)>();

        lock (sync)
        {
            if (closed) return new RemoteRevokeImpactView(deviceId, 0, [], [], []);

            foreach (var job in active.Values.ToArray())
            {
                var s = job.Session;

                // 1. Void queued steers from this revoked device.
                for (var i = job.SteerQueue.Count - 1; i >= 0; i--)
                {
                    var st = job.SteerQueue[i];
                    if (string.Equals(st.SourceDeviceId, deviceId, StringComparison.Ordinal))
                    {
                        job.SteerQueue.RemoveAt(i);
                        voidedSteers++;
                        try
                        {
                            log.Append(s, new Note("steerNotDelivered", "来源设备已被吊销，排队插话已作废。",
                                job.Id, Request: st.Request, Code: "REMOTE_DEVICE_REVOKED", Generation: binding.Generation));
                        }
                        catch { }
                    }
                }

                // 2. If the latest remote instruction in this session came from the revoked device, stop the turn & supersede pending.
                if (s.RemoteTurn is { } rt && string.Equals(rt.DeviceId, deviceId, StringComparison.Ordinal))
                {
                    job.PreserveRunningCommandsOnStop = true;
                    foreach (var cmd in job.Commands.Values)
                    {
                        if (!cmd.Run.Result.IsCompleted)
                        {
                            preservedCommandsAfterRevoke[cmd.Id] = cmd;
                            preservedCmdIds.Add(cmd.Id);
                        }
                    }

                    if (job.Pending is { } wait && wait.State == GrantState.Pending)
                    {
                        var waitKind = ClassifyRemoteApprovalKind(wait);
                        wait.RevokeGrant();
                        RememberRemoteDecisionLocked(wait.Id, new RemoteDecisionRecord(
                            "superseded", waitKind, deviceId, rt.DeviceName, s.Seq + 1, SessionId: s.Id));
                        supersededDecisions.Add(wait.Id);
                        notifications.Add((s.Id, wait.Id));
                        try
                        {
                            Move(job, JobSignal.Resume, "actionDenied",
                                $"来源设备（{rt.DeviceName ?? deviceId}）已被吊销，待审项已作废：{wait.Text}",
                                code: "REMOTE_DEVICE_REVOKED", provenance: wait.Provenance);
                        }
                        catch { }
                        wait.Answer.TrySetResult(new(Course.Denied, "来源设备已被吊销，待审项已作废，未执行。"));
                        job.Pending = null;
                    }

                    Cancel(job, "REMOTE_DEVICE_REVOKED");
                    stoppedSessions.Add(s.Id);
                }
            }
        }

        foreach (var (sid, did) in notifications)
            OnRemoteDecisionResolved?.Invoke(sid, did, "superseded", "设备已吊销");

        return new RemoteRevokeImpactView(
            deviceId,
            voidedSteers,
            [.. stoppedSessions],
            [.. supersededDecisions],
            [.. preservedCmdIds]);
    }

    /// <summary>M18 (#427). List already-started commands preserved when a revoked device's turn was stopped.</summary>
    internal BackgroundCommandView[] ListRevokedPreservedCommands()
    {
        lock (sync)
        {
            return preservedCommandsAfterRevoke.Values
                .Select(c => new BackgroundCommandView(
                    c.Id, c.Command, c.Started, c.Status,
                    CommandRuntime.Label(c.Run.Scope), !c.Run.Result.IsCompleted))
                .ToArray();
        }
    }

    /// <summary>M18 (#427). Allow the local owner to manually stop a preserved command after remote device revocation.</summary>
    public async Task<bool> StopRevokedPreservedCommandAsync(string resourceId)
    {
        BackgroundCommand? entry;
        lock (sync)
        {
            if (!preservedCommandsAfterRevoke.TryGetValue(resourceId, out entry)) return false;
        }
        if (!entry.Run.Result.IsCompleted)
        {
            entry.Status = "正在停止";
            await entry.Run.StopAsync().ConfigureAwait(false);
        }
        try { await entry.Settlement.ConfigureAwait(false); } catch { }
        return true;
    }

    private async Task StopAllPreservedCommandsOnDisposeAsync()
    {
        BackgroundCommand[] all;
        lock (sync)
        {
            all = preservedCommandsAfterRevoke.Values.ToArray();
            preservedCommandsAfterRevoke.Clear();
        }
        foreach (var c in all)
        {
            try { if (!c.Run.Result.IsCompleted) await c.Run.StopAsync().ConfigureAwait(false); } catch { }
        }
    }
}
