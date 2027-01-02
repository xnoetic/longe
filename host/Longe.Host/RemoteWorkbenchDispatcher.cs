using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record RemoteWorkbenchRequest(
    string Operation,
    JsonElement Input,
    string? RequestId = null,
    bool Confirmed = false);

internal sealed record RemoteProjectsReply(RemoteProjectSummary[] Projects);

internal sealed record RemotePendingReply(RemotePendingApprovalView? Pending, RemoteTurnClampView? Turn = null);

/// <summary>
/// M18 (D-141, Host R-108, Workbench R-73..R-75, #426, #427).
/// Transport-independent remote workbench dispatcher.
/// Invokes <see cref="AgentDesk"/> directly in-process (never via loopback HTTP or LocalAccess tickets),
/// enforces closed read/write verb allowlists, Q7 content filtering, allowedWorkspaces filtering,
/// (sessionId, requestId) / (deviceId, requestId) idempotency with payloadDigest+device comparison,
/// per-turn RemoteTurnState clamping (bounded by device maxMode), and dedicated atomic remote approval.
/// </summary>
internal sealed class RemoteWorkbenchDispatcher
{
    private sealed record IdempotencyEntry(string DeviceId, string PayloadDigest, JsonElement Result);

    private static readonly HashSet<string> QueryVerbs = new(StringComparer.Ordinal)
    {
        "list", "snapshot", "lookup", "search", "files", "attachment", "materialCard", "memoryList", "output"
    };

    private static readonly HashSet<string> CommandVerbs = new(StringComparer.Ordinal)
    {
        "create", "fork", "organize", "draft", "attach", "detach", "erase",
        "submit", "void", "steer", "stop", "answer", "route", "access",
        "compress", "memorySave", "memoryDelete"
    };

    private readonly Func<(AgentDesk? Desk, IDisposable? Lease)> borrowDesk;
    private readonly RemoteDaemonService daemon;
    private readonly bool enforceAskOnlyCap;
    private readonly RearviewLedger? rearview;
    private const int MaxIdempotencyEntries = 2048;
    private readonly Lock idempotencyGate = new();
    private readonly Dictionary<string, IdempotencyEntry> idempotency = new(StringComparer.Ordinal);
    private readonly Queue<string> idempotencyOrder = new();

    internal RemoteWorkbenchDispatcher(
        Func<(AgentDesk? Desk, IDisposable? Lease)> borrowDesk,
        RemoteDaemonService daemon,
        bool enforceAskOnlyCap = false,
        RearviewLedger? rearview = null)
    {
        this.borrowDesk = borrowDesk;
        this.daemon = daemon;
        this.enforceAskOnlyCap = enforceAskOnlyCap;
        this.rearview = rearview;
    }

    internal bool EnforceAskOnlyCap => enforceAskOnlyCap;

    internal RemoteCallerContext BuildCallerContext(LiveRemoteSession session)
    {
        var cap = enforceAskOnlyCap
            ? RemoteDaemonAccessMode.Ask
            : RemoteDaemonPolicy.NormalizeCap(session.MaxMode);
        return new RemoteCallerContext(
            DeviceId: session.DeviceId,
            DeviceName: session.DeviceName,
            SessionGen: session.SessionGen,
            IsOperator: session.Role == RemoteDeviceRole.Operator,
            EffectiveCap: RemoteDaemonPolicy.FormatAccessMode(cap),
            AllowedWorkspaces: session.AllowedWorkspaces);
    }

    public RemoteProjectSummary[] ListProjects(LiveRemoteSession session)
    {
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            return desk.ListAuthorizedProjects(session.AllowedWorkspaces);
        }
    }

    /// <summary>Pure-read remote query endpoint. Zero journal, receipt, or model-call side effects.</summary>
    public JsonElement Query(LiveRemoteSession session, RemoteWorkbenchRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Operation) || !QueryVerbs.Contains(req.Operation))
            throw new HostError("REMOTE_CAPABILITY_FORBIDDEN", 403);

        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            try
            {
                return desk.InvokeRemoteQuery(req.Operation, req.Input, BuildCallerContext(session));
            }
            catch (DeskError ex)
            {
                throw MapDeskError(ex);
            }
        }
    }

    /// <summary>Operator-only remote command endpoint with strict idempotency &amp; payload/device conflict checks.</summary>
    public JsonElement Command(LiveRemoteSession session, RemoteWorkbenchRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Operation))
            throw new HostError("BAD_INPUT", 400);
        if (!CommandVerbs.Contains(req.Operation))
            throw new HostError("REMOTE_CAPABILITY_FORBIDDEN", 403);
        if (session.Role != RemoteDeviceRole.Operator)
            throw new HostError("REMOTE_ROLE_FORBIDDEN", 403);

        var op = req.Operation;
        var cap = MapCommandCapability(op);
        // Re-verify single policy gate for this command capability.
        var models = daemon.Store.SnapshotPolicyModels();
        var authDecision = RemoteDaemonPolicy.Authorize(new RemoteDaemonAuthRequest(
            Enabled: daemon.Store.Read().Config.Enabled,
            StoragePaused: daemon.Store.IsCircuitOpen,
            Caller: RemoteDaemonCallerKind.RemoteDirect,
            Capability: cap,
            ContentRestricted: false,
            ExecutorRestricted: false,
            StoredMode: RemoteDaemonAccessMode.Ask,
            TurnState: RemoteTurnState.LocalOnly,
            Session: new RemoteDaemonSessionModel(session.DeviceId, session.SessionGen, Active: true),
            Devices: models));
        if (!authDecision.Allowed)
        {
            var (status, code) = RemoteDaemonPolicy.ToHttpError(authDecision);
            throw new HostError(code, status);
        }

        // Enforce remote access mode change policy via RemoteDaemonPolicy.ApplyRemoteModeChange.
        if (op == "access")
            ValidateRemoteAccessChange(session, req);

        // Compute idempotency key for submit/steer/answer/create.
        var (idemKey, payloadDigest) = ComputeIdempotencyKey(session, op, req);
        if (idemKey is null || payloadDigest is null) return RunCommand(session, op, req);

        // Look up, run and record as one step, or two copies of one request both miss and both run.
        // The desk runs commands one at a time anyway, so this does not slow different requests down.
        lock (idempotencyGate)
        {
            if (idempotency.TryGetValue(idemKey, out var prior))
            {
                if (string.Equals(prior.DeviceId, session.DeviceId, StringComparison.Ordinal) &&
                    string.Equals(prior.PayloadDigest, payloadDigest, StringComparison.Ordinal))
                    return prior.Result;
                throw new HostError("CONFLICT", 409);
            }
            var result = RunCommand(session, op, req);
            idempotency[idemKey] = new IdempotencyEntry(session.DeviceId, payloadDigest, result.Clone());
            idempotencyOrder.Enqueue(idemKey);
            while (idempotencyOrder.Count > MaxIdempotencyEntries) idempotency.Remove(idempotencyOrder.Dequeue());
            return result;
        }
    }

    private JsonElement RunCommand(LiveRemoteSession session, string op, RemoteWorkbenchRequest req)
    {
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            try
            {
                return desk.InvokeRemoteCommand(op, req.Input, BuildCallerContext(session),
                    allowElevatedAccess: !enforceAskOnlyCap);
            }
            catch (DeskError ex)
            {
                throw MapDeskError(ex);
            }
        }
    }

    private void ValidateRemoteAccessChange(LiveRemoteSession session, RemoteWorkbenchRequest req)
    {
        if (req.Input.ValueKind != JsonValueKind.Object ||
            !req.Input.TryGetProperty("mode", out var modeEl) ||
            modeEl.ValueKind != JsonValueKind.String)
            throw new HostError("BAD_INPUT", 400);
        var target = RemoteDaemonPolicy.ParseOptionalAccessMode(modeEl.GetString())
            ?? throw new HostError("BAD_INPUT", 400);
        if (enforceAskOnlyCap && target is RemoteDaemonAccessMode.AcceptEdits or RemoteDaemonAccessMode.Full)
            throw new HostError("REMOTE_CAPABILITY_FORBIDDEN", 403);

        var cap = enforceAskOnlyCap ? RemoteDaemonAccessMode.Ask : session.MaxMode;
        var decision = RemoteDaemonPolicy.ApplyRemoteModeChange(
            session.Role, cap, target, confirmed: req.Confirmed, seqMatch: true);
        if (!decision.Allowed)
        {
            var (status, code) = RemoteDaemonPolicy.ToHttpError(decision);
            throw new HostError(code, status);
        }
    }

    private static (string? Key, string? Digest) ComputeIdempotencyKey(
        LiveRemoteSession session, string op, RemoteWorkbenchRequest req)
    {
        if (op == "create")
        {
            var rid = req.RequestId ?? TryGetString(req.Input, "request");
            if (string.IsNullOrWhiteSpace(rid)) return (null, null);
            var digest = RemoteDaemonPolicy.Sha256Hex(op + "\0" + req.Input.GetRawText());
            return ($"create:{session.DeviceId}:{rid}", digest);
        }
        if (op is "submit" or "steer" or "answer")
        {
            var sessionId = TryGetString(req.Input, "session");
            var rid = req.RequestId ?? TryGetString(req.Input, "request") ?? TryGetString(req.Input, "decision");
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(rid)) return (null, null);
            var digest = RemoteDaemonPolicy.Sha256Hex(op + "\0" + req.Input.GetRawText());
            return ($"{op}:{sessionId}:{rid}", digest);
        }
        return (null, null);
    }

    private static string? TryGetString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(prop, out var v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static RemoteDaemonCapability MapCommandCapability(string op) => op switch
    {
        "create" => RemoteDaemonCapability.CreateSession,
        "submit" or "void" => RemoteDaemonCapability.SubmitTurn,
        "steer" => RemoteDaemonCapability.SteerTurn,
        "stop" => RemoteDaemonCapability.StopTurn,
        "answer" => RemoteDaemonCapability.AnswerInterview,
        "route" => RemoteDaemonCapability.RouteModel,
        "access" => RemoteDaemonCapability.ChangeAccess,
        _ => RemoteDaemonCapability.MutateSession
    };

    /// <summary>M18 (#427). Pure read of current pending approval metadata including canonical payloadSha256.</summary>
    public RemotePendingReply GetPendingApproval(LiveRemoteSession session, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new HostError("BAD_INPUT", 400);
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            try
            {
                // Reading the approval first also refuses a conversation this device may not see.
                var pending = desk.GetPendingApproval(sessionId, BuildCallerContext(session));
                return new RemotePendingReply(pending, desk.GetRemoteTurnView(sessionId));
            }
            catch (DeskError ex)
            {
                throw MapDeskError(ex);
            }
        }
    }

    /// <summary>M18 (#427). Dedicated remote approval endpoint (never deserializes ReviewInput directly).</summary>
    public RemoteApproveResultView Approve(LiveRemoteSession session, RemoteApproveInput input)
    {
        if (input is null)
            throw new HostError("REMOTE_CONFIRMATION_REQUIRED", 400);
        if (session.Role != RemoteDeviceRole.Operator)
            throw new HostError("REMOTE_ROLE_FORBIDDEN", 403);

        var cap = input.Approve ? RemoteDaemonCapability.ApproveDecision : RemoteDaemonCapability.RejectDecision;
        var models = daemon.Store.SnapshotPolicyModels();
        var authDecision = RemoteDaemonPolicy.Authorize(new RemoteDaemonAuthRequest(
            Enabled: daemon.Store.Read().Config.Enabled,
            StoragePaused: daemon.Store.IsCircuitOpen,
            Caller: RemoteDaemonCallerKind.RemoteDirect,
            Capability: cap,
            ContentRestricted: false,
            ExecutorRestricted: false,
            StoredMode: RemoteDaemonAccessMode.Ask,
            TurnState: RemoteTurnState.LocalOnly,
            Session: new RemoteDaemonSessionModel(session.DeviceId, session.SessionGen, Active: true),
            Devices: models));
        if (!authDecision.Allowed)
        {
            var (status, code) = RemoteDaemonPolicy.ToHttpError(authDecision);
            throw new HostError(code, status);
        }

        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            RemoteApproveResultView result;
            try
            {
                result = desk.InvokeRemoteApprove(input, BuildCallerContext(session));
            }
            catch (DeskError ex)
            {
                throw MapDeskError(ex);
            }

            if (!result.Replayed)
            {
                // R-51..R-55 (#225) & #427: Write Rearview local correlation entry using strictly closed public waypoint
                // (never putting device names, paths, or private content into the 4 public columns).
                rearview?.RecordOnce(
                    RearviewWaypoint.ToolWrite,
                    input.Approve ? RearviewReceipt.Ok : RearviewReceipt.Failed,
                    new RearviewLocalColumns(SessionId: input.SessionId, OperationId: input.DecisionId));
            }
            return result;
        }
    }

    internal static HostError MapDeskError(DeskError ex) => ex.Code switch
    {
        "REMOTE_ROLE_FORBIDDEN" => new HostError("REMOTE_ROLE_FORBIDDEN", 403),
        "REMOTE_WORKSPACE_FORBIDDEN" => new HostError("REMOTE_WORKSPACE_FORBIDDEN", 403),
        "REMOTE_CONTENT_FORBIDDEN" => new HostError("REMOTE_CONTENT_FORBIDDEN", 403),
        "REMOTE_CAPABILITY_FORBIDDEN" => new HostError("REMOTE_CAPABILITY_FORBIDDEN", 403),
        "REMOTE_SANDBOX_RELAX_FORBIDDEN" => new HostError("REMOTE_SANDBOX_RELAX_FORBIDDEN", 403),
        "REMOTE_EXECUTOR_RESTRICTED" => new HostError("REMOTE_EXECUTOR_RESTRICTED", 403),
        "REMOTE_CONFIRMATION_REQUIRED" => new HostError("REMOTE_CONFIRMATION_REQUIRED", 400),
        "STALE_DECISION" => new HostError("STALE_DECISION", 409),
        "DENIED" or "READ_ONLY" => new HostError(ex.Code, 403, ex.Detail),
        "BAD_INPUT" or "BAD_PATH" => new HostError(ex.Code, 400, ex.Detail),
        "NOT_FOUND" => new HostError(ex.Code, 404, ex.Detail),
        "CONFLICT" or "STALE" or "BUSY" => new HostError(ex.Code, 409, ex.Detail),
        "STORAGE_PAUSED" => new HostError("STORAGE_PAUSED", 503, ex.Detail),
        _ => new HostError(ex.Code, 409, ex.Detail)
    };
}
