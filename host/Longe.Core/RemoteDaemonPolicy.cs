using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Longe.Core;

/// <summary>R-105..R-110, D-141 (#422, #425). Distinct caller origin matching Formal.RemoteDaemon.CallerKind.</summary>
public enum RemoteDaemonCallerKind
{
    LocalUi,
    LocalCliAdmin,
    LocalLg,
    RemoteDirect
}

/// <summary>The device ledger stores names such as "operator". A number would change its meaning when a member moves.</summary>
public sealed class RemoteNameJson<T>() : System.Text.Json.Serialization.JsonStringEnumConverter<T>(
    System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false) where T : struct, Enum;

/// <summary>T-119, T-120, R-107 (D-141). Paired device role matching Formal.RemoteDaemon.DeviceRole.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RemoteNameJson<RemoteDeviceRole>))]
public enum RemoteDeviceRole
{
    Viewer,
    Operator
}

/// <summary>T-121, Workbench R-74 (D-141). Access mode ordered strictly plan &lt; ask &lt; acceptEdits &lt; full.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RemoteNameJson<RemoteDaemonAccessMode>))]
public enum RemoteDaemonAccessMode
{
    Plan,
    Ask,
    AcceptEdits,
    Full
}

/// <summary>R-105 (D-141). Explicit single-enum listener lifecycle state machine.</summary>
public enum RemoteDaemonListenerState
{
    Disabled,
    Starting,
    Listening,
    Draining,
    Faulted
}

/// <summary>R-106 (D-141). Explicit single-enum pairing slot state machine matching Formal.RemoteDaemon.PairingSlotState.</summary>
public enum RemotePairingSlotState
{
    Pending,
    Handshaking,
    AwaitingConfirm,
    Completed,
    Cancelled,
    Expired,
    FailedClosed
}

public enum RemotePairingFinishOutcomeKind
{
    Completed,
    AwaitingConfirm,
    Rejected,
    FailedClosed
}

public readonly record struct RemotePairingFinishOutcome(RemotePairingFinishOutcomeKind Kind, string? DeviceId = null);

public sealed record RemotePairingSlotModel(
    RemotePairingSlotState State,
    int FailCount,
    bool RequireConfirm,
    string? FinishDigest,
    string? DeviceId,
    int CreatedCount);

/// <summary>R-107 (D-141). Device ledger state matching Formal.RemoteDaemon.DeviceState.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RemoteNameJson<RemoteDeviceLedgerState>))]
public enum RemoteDeviceLedgerState
{
    Active,
    Revoked
}

/// <summary>R-107 (D-141). Closed revocation reason enum.</summary>
public enum RemoteRevokeReason
{
    OwnerRevoked,
    EmergencyDisconnect
}

/// <summary>R-105 (D-141 Q4). TLS verification mode persisted per device from the pairing ticket.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(RemoteNameJson<RemoteTlsMode>))]
public enum RemoteTlsMode
{
    Pinned,
    Public,
    Untrusted
}

public sealed record RemoteDaemonDeviceModel(
    string DeviceId,
    long Gen,
    RemoteDeviceRole Role,
    RemoteDaemonAccessMode? MaxMode,
    bool WorkspaceAllowed,
    RemoteDeviceLedgerState State);

public sealed record RemoteDaemonSessionModel(
    string DeviceId,
    long SessionGen,
    bool Active);

public enum RemoteChallengeState
{
    Open,
    Consumed,
    Expired
}

public sealed record RemoteChallengeModel(
    string ChallengeId,
    string DeviceId,
    long SessionGen,
    long ExpiresAt,
    RemoteChallengeState State);

/// <summary>Workbench T-134, R-74 (D-141 Q8). Explicit remote turn clamping state.</summary>
public enum RemoteTurnStateKind
{
    LocalOnly,
    Clamped,
    Released
}

public sealed record RemoteTurnState(
    RemoteTurnStateKind Kind,
    string? DeviceId = null,
    long Gen = 0,
    RemoteDaemonAccessMode Cap = RemoteDaemonAccessMode.Ask,
    long Seq = 0)
{
    public static RemoteTurnState LocalOnly => new(RemoteTurnStateKind.LocalOnly);
    public static RemoteTurnState Clamped(string deviceId, long gen, RemoteDaemonAccessMode cap, long seq) =>
        new(RemoteTurnStateKind.Clamped, deviceId, gen, cap, seq);
    public static RemoteTurnState Released(long accessSeq) =>
        new(RemoteTurnStateKind.Released, Seq: accessSeq);
}

/// <summary>R-108, Workbench R-73..R-75 (D-141). Capability classification matching Formal.RemoteDaemon.Capability.</summary>
public enum RemoteDaemonCapability
{
    ReadHost,
    ReadProjects,
    ReadWorkbench,
    StreamEvents,
    CreateSession,
    MutateSession,
    SubmitTurn,
    SteerTurn,
    StopTurn,
    AnswerInterview,
    RouteModel,
    ChangeAccess,
    ApproveDecision,
    RejectDecision,
    TerminalHub,
    EditModelKey,
    AddFolderGrant,
    AppInstall,
    AppUninstall,
    DeveloperPack,
    RemoteSettingsAdmin
}

/// <summary>Workbench R-75 (D-141). Closed approval kind enum matching Formal.RemoteDaemon.ApprovalKind.</summary>
public enum RemoteApprovalKind
{
    FileWrite,
    FileCreate,
    Command,
    ProjectPlan,
    ProjectPlanAmend,
    NetworkOnce,
    NetworkSession,
    ResourceWrite,
    Liupei,
    TaskBoard
}

public enum RemoteDaemonDecisionKind
{
    Allow,
    AllowClamped,
    AllowConfirmed,
    DenyDisabled,
    DenyRevoked,
    DenyStaleSession,
    DenyRole,
    DenyWorkspace,
    DenyContent,
    DenyCapability,
    DenySandboxRelax,
    DenyExecutorRestricted,
    DenyNeedsConfirmation,
    DenyStaleDecision
}

public readonly record struct RemoteDaemonDecision(
    RemoteDaemonDecisionKind Kind,
    RemoteDaemonAccessMode? EffectiveMode = null)
{
    public bool Allowed => Kind is
        RemoteDaemonDecisionKind.Allow or
        RemoteDaemonDecisionKind.AllowClamped or
        RemoteDaemonDecisionKind.AllowConfirmed;
}

public sealed record RemoteLocalModeChangeResult(
    RemoteTurnState NextTurn,
    RemoteDaemonAccessMode NextStored,
    bool ReleasedPending,
    bool Stale);

public enum RemoteDecisionStateKind
{
    Pending,
    Approved,
    Rejected,
    Superseded
}

public sealed record RemoteDecisionState(
    RemoteDecisionStateKind Kind,
    string? ByDevice = null,
    long Gen = 0)
{
    public static RemoteDecisionState Pending => new(RemoteDecisionStateKind.Pending);
    public static RemoteDecisionState Approved(string byDevice, long gen) => new(RemoteDecisionStateKind.Approved, byDevice, gen);
    public static RemoteDecisionState Rejected(string byDevice, long gen) => new(RemoteDecisionStateKind.Rejected, byDevice, gen);
    public static RemoteDecisionState Superseded => new(RemoteDecisionStateKind.Superseded);
}

public sealed record RemoteDaemonAuthRequest(
    bool Enabled,
    bool StoragePaused,
    RemoteDaemonCallerKind Caller,
    RemoteDaemonCapability Capability,
    bool ContentRestricted,
    bool ExecutorRestricted,
    RemoteDaemonAccessMode StoredMode,
    RemoteTurnState TurnState,
    RemoteDaemonSessionModel Session,
    IReadOnlyList<RemoteDaemonDeviceModel> Devices);

/// <summary>
/// Host R-105..R-110, Workbench R-73..R-75 (D-141, #422, #424, #425).
/// Pure policy core matching <c>formal/Formal/RemoteDaemon.lean</c> 1-to-1.
/// Single authorization gate shared by routes, dispatcher, capability projection, and tests.
/// </summary>
public static class RemoteDaemonPolicy
{
    public const int DefaultPort = 17311;
    public const string ProtocolVersion = "remoteDaemon/v1";
    public const int MaxPairingFailures = 3;
    public static readonly TimeSpan PairingTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(15);

    public static int ModeRank(RemoteDaemonAccessMode mode) => mode switch
    {
        RemoteDaemonAccessMode.Plan => 0,
        RemoteDaemonAccessMode.Ask => 1,
        RemoteDaemonAccessMode.AcceptEdits => 2,
        RemoteDaemonAccessMode.Full => 3,
        _ => 1
    };

    public static bool ModeLe(RemoteDaemonAccessMode a, RemoteDaemonAccessMode b) =>
        ModeRank(a) <= ModeRank(b);

    public static RemoteDaemonAccessMode ModeMin(RemoteDaemonAccessMode a, RemoteDaemonAccessMode b) =>
        ModeRank(a) <= ModeRank(b) ? a : b;

    /// <summary>D-141: missing or invalid device maxMode defaults fail-closed to ask.</summary>
    public static RemoteDaemonAccessMode NormalizeCap(RemoteDaemonAccessMode? cap) => cap switch
    {
        RemoteDaemonAccessMode.AcceptEdits => RemoteDaemonAccessMode.AcceptEdits,
        RemoteDaemonAccessMode.Full => RemoteDaemonAccessMode.Full,
        _ => RemoteDaemonAccessMode.Ask
    };

    public static RemoteDaemonAccessMode? ParseOptionalAccessMode(string? raw) => raw switch
    {
        "plan" => RemoteDaemonAccessMode.Plan,
        "ask" => RemoteDaemonAccessMode.Ask,
        "acceptEdits" => RemoteDaemonAccessMode.AcceptEdits,
        "full" => RemoteDaemonAccessMode.Full,
        _ => null
    };

    public static string FormatAccessMode(RemoteDaemonAccessMode mode) => mode switch
    {
        RemoteDaemonAccessMode.Plan => "plan",
        RemoteDaemonAccessMode.Ask => "ask",
        RemoteDaemonAccessMode.AcceptEdits => "acceptEdits",
        RemoteDaemonAccessMode.Full => "full",
        _ => "ask"
    };

    public static RemoteDeviceRole? ParseRole(string? raw) => raw switch
    {
        "viewer" => RemoteDeviceRole.Viewer,
        "operator" => RemoteDeviceRole.Operator,
        _ => null
    };

    public static string FormatRole(RemoteDeviceRole role) => role switch
    {
        RemoteDeviceRole.Viewer => "viewer",
        RemoteDeviceRole.Operator => "operator",
        _ => "viewer"
    };

    public static RemoteTlsMode? ParseTlsMode(string? raw) => raw switch
    {
        "pinned" => RemoteTlsMode.Pinned,
        "public" => RemoteTlsMode.Public,
        "untrusted" => RemoteTlsMode.Untrusted,
        _ => null
    };

    public static string FormatTlsMode(RemoteTlsMode mode) => mode switch
    {
        RemoteTlsMode.Pinned => "pinned",
        RemoteTlsMode.Public => "public",
        RemoteTlsMode.Untrusted => "untrusted",
        _ => "pinned"
    };

    public static RemoteDeviceLedgerState? ParseLedgerState(string? raw) => raw switch
    {
        "Active" or "active" => RemoteDeviceLedgerState.Active,
        "Revoked" or "revoked" => RemoteDeviceLedgerState.Revoked,
        _ => null
    };

    public static bool IsListenerTransitionValid(RemoteDaemonListenerState from, RemoteDaemonListenerState to) => (from, to) switch
    {
        (RemoteDaemonListenerState.Disabled, RemoteDaemonListenerState.Starting) => true,
        (RemoteDaemonListenerState.Starting, RemoteDaemonListenerState.Listening) => true,
        (RemoteDaemonListenerState.Starting, RemoteDaemonListenerState.Faulted) => true,
        (RemoteDaemonListenerState.Faulted, RemoteDaemonListenerState.Disabled) => true,
        (RemoteDaemonListenerState.Faulted, RemoteDaemonListenerState.Starting) => true,
        (RemoteDaemonListenerState.Listening, RemoteDaemonListenerState.Draining) => true,
        (RemoteDaemonListenerState.Draining, RemoteDaemonListenerState.Disabled) => true,
        _ => false
    };

    // =========================================================================
    // 1. Pairing Slot State Machine (R-106)
    // =========================================================================

    public static bool IsPairingTerminal(RemotePairingSlotState state) => state is
        RemotePairingSlotState.Completed or
        RemotePairingSlotState.Cancelled or
        RemotePairingSlotState.Expired or
        RemotePairingSlotState.FailedClosed;

    public static RemotePairingSlotModel PairingHello(RemotePairingSlotModel slot, bool helloMacValid)
    {
        if (!helloMacValid) return slot;
        return slot.State == RemotePairingSlotState.Pending
            ? slot with { State = RemotePairingSlotState.Handshaking }
            : slot;
    }

    public static (RemotePairingSlotModel Next, RemotePairingFinishOutcome Outcome) PairingFinish(
        RemotePairingSlotModel slot,
        bool confirmValid,
        bool popSigValid,
        bool persisted,
        string digest,
        string deviceId)
    {
        switch (slot.State)
        {
            case RemotePairingSlotState.Handshaking:
                if (!confirmValid || !popSigValid)
                {
                    var nf = slot.FailCount + 1;
                    if (nf >= MaxPairingFailures)
                        return (slot with { State = RemotePairingSlotState.FailedClosed, FailCount = nf },
                            new(RemotePairingFinishOutcomeKind.FailedClosed));
                    return (slot with { FailCount = nf }, new(RemotePairingFinishOutcomeKind.Rejected));
                }
                if (slot.RequireConfirm)
                {
                    return (slot with
                    {
                        State = RemotePairingSlotState.AwaitingConfirm,
                        FinishDigest = digest,
                        DeviceId = deviceId
                    }, new(RemotePairingFinishOutcomeKind.AwaitingConfirm));
                }
                if (persisted)
                {
                    return (slot with
                    {
                        State = RemotePairingSlotState.Completed,
                        FinishDigest = digest,
                        DeviceId = deviceId,
                        CreatedCount = slot.CreatedCount + 1
                    }, new(RemotePairingFinishOutcomeKind.Completed, deviceId));
                }
                return (slot, new(RemotePairingFinishOutcomeKind.Rejected));

            case RemotePairingSlotState.AwaitingConfirm:
                return string.Equals(slot.FinishDigest, digest, StringComparison.Ordinal)
                    ? (slot, new(RemotePairingFinishOutcomeKind.AwaitingConfirm))
                    : (slot, new(RemotePairingFinishOutcomeKind.Rejected));

            case RemotePairingSlotState.Completed:
                return string.Equals(slot.FinishDigest, digest, StringComparison.Ordinal) && slot.DeviceId is not null
                    ? (slot, new(RemotePairingFinishOutcomeKind.Completed, slot.DeviceId))
                    : (slot, new(RemotePairingFinishOutcomeKind.Rejected));

            default:
                return (slot, new(RemotePairingFinishOutcomeKind.Rejected));
        }
    }

    public static (RemotePairingSlotModel Next, RemotePairingFinishOutcome Outcome) PairingOwnerConfirm(
        RemotePairingSlotModel slot,
        bool approved,
        bool persisted)
    {
        if (slot.State != RemotePairingSlotState.AwaitingConfirm)
            return (slot, new(RemotePairingFinishOutcomeKind.Rejected));
        if (!approved)
            return (slot with { State = RemotePairingSlotState.Cancelled }, new(RemotePairingFinishOutcomeKind.Rejected));
        if (!persisted)
            return (slot, new(RemotePairingFinishOutcomeKind.Rejected));
        if (slot.DeviceId is not null)
        {
            return (slot with
            {
                State = RemotePairingSlotState.Completed,
                CreatedCount = slot.CreatedCount + 1
            }, new(RemotePairingFinishOutcomeKind.Completed, slot.DeviceId));
        }
        return (slot with { State = RemotePairingSlotState.FailedClosed }, new(RemotePairingFinishOutcomeKind.FailedClosed));
    }

    public static RemotePairingSlotModel PairingCancel(RemotePairingSlotModel slot) =>
        IsPairingTerminal(slot.State) ? slot : slot with { State = RemotePairingSlotState.Cancelled };

    public static RemotePairingSlotModel PairingExpire(RemotePairingSlotModel slot) =>
        IsPairingTerminal(slot.State) ? slot : slot with { State = RemotePairingSlotState.Expired };

    // =========================================================================
    // 2. Device Ledger State Machine (R-107)
    // =========================================================================

    public static bool DeviceLive(IReadOnlyList<RemoteDaemonDeviceModel> devices, RemoteDaemonSessionModel session) =>
        session.Active && devices.Any(d =>
            string.Equals(d.DeviceId, session.DeviceId, StringComparison.Ordinal) &&
            d.State == RemoteDeviceLedgerState.Active &&
            d.Gen == session.SessionGen);

    public static IReadOnlyList<RemoteDaemonDeviceModel> UpdateDevice(
        IReadOnlyList<RemoteDaemonDeviceModel> devices,
        string targetId,
        RemoteDeviceRole newRole,
        RemoteDaemonAccessMode? newCap,
        bool newWsAllowed) =>
        devices.Select(d =>
            string.Equals(d.DeviceId, targetId, StringComparison.Ordinal) && d.State == RemoteDeviceLedgerState.Active
                ? d with { Gen = d.Gen + 1, Role = newRole, MaxMode = newCap, WorkspaceAllowed = newWsAllowed }
                : d).ToArray();

    public static IReadOnlyList<RemoteDaemonDeviceModel> RevokeDevice(
        IReadOnlyList<RemoteDaemonDeviceModel> devices,
        string targetId) =>
        devices.Select(d =>
            string.Equals(d.DeviceId, targetId, StringComparison.Ordinal)
                ? d with { State = RemoteDeviceLedgerState.Revoked, Gen = d.Gen + 1 }
                : d).ToArray();

    public static IReadOnlyList<RemoteDaemonDeviceModel> EmergencyDisconnect(
        IReadOnlyList<RemoteDaemonDeviceModel> devices) =>
        devices.Select(d => d with { State = RemoteDeviceLedgerState.Revoked, Gen = d.Gen + 1 }).ToArray();

    // =========================================================================
    // 3. Single-Use Challenge Pool (R-107)
    // =========================================================================

    public static (IReadOnlyList<RemoteChallengeModel> Pool, bool Consumed) ConsumeChallenge(
        IReadOnlyList<RemoteChallengeModel> pool,
        string challengeId,
        long now)
    {
        var list = pool.ToArray();
        for (var i = 0; i < list.Length; i++)
        {
            if (string.Equals(list[i].ChallengeId, challengeId, StringComparison.Ordinal))
            {
                if (list[i].State == RemoteChallengeState.Open && now < list[i].ExpiresAt)
                {
                    list[i] = list[i] with { State = RemoteChallengeState.Consumed };
                    return (list, true);
                }
                return (list, false);
            }
        }
        return (list, false);
    }

    // =========================================================================
    // 4. Capabilities, Turn Clamping, Local Release, Approve & Authorize Gate
    // =========================================================================

    public static bool IsForbiddenHostCap(RemoteDaemonCapability cap) => cap is
        RemoteDaemonCapability.TerminalHub or
        RemoteDaemonCapability.EditModelKey or
        RemoteDaemonCapability.AddFolderGrant or
        RemoteDaemonCapability.AppInstall or
        RemoteDaemonCapability.AppUninstall or
        RemoteDaemonCapability.DeveloperPack or
        RemoteDaemonCapability.RemoteSettingsAdmin;

    public static bool IsMutatingCap(RemoteDaemonCapability cap) => cap is
        RemoteDaemonCapability.CreateSession or
        RemoteDaemonCapability.MutateSession or
        RemoteDaemonCapability.SubmitTurn or
        RemoteDaemonCapability.SteerTurn or
        RemoteDaemonCapability.StopTurn or
        RemoteDaemonCapability.AnswerInterview or
        RemoteDaemonCapability.RouteModel or
        RemoteDaemonCapability.ChangeAccess or
        RemoteDaemonCapability.ApproveDecision or
        RemoteDaemonCapability.RejectDecision;

    public static bool IsAllowedRemoteApproveKind(RemoteApprovalKind kind) => kind is
        RemoteApprovalKind.FileWrite or
        RemoteApprovalKind.FileCreate or
        RemoteApprovalKind.Command or
        RemoteApprovalKind.ProjectPlan or
        RemoteApprovalKind.ProjectPlanAmend or
        RemoteApprovalKind.NetworkOnce;

    public static RemoteDaemonAccessMode EffectiveTurnMode(RemoteDaemonAccessMode stored, RemoteTurnState turn) =>
        turn.Kind == RemoteTurnStateKind.Clamped
            ? ModeMin(stored, NormalizeCap(turn.Cap))
            : stored;

    public static RemoteTurnState ApplyRemoteInstruction(
        RemoteTurnState turn,
        string deviceId,
        long gen,
        RemoteDaemonAccessMode? capOpt,
        long seq)
    {
        var nextCap = NormalizeCap(capOpt);
        if (turn.Kind == RemoteTurnStateKind.Clamped)
            return RemoteTurnState.Clamped(deviceId, gen, ModeMin(NormalizeCap(turn.Cap), nextCap), seq);
        return RemoteTurnState.Clamped(deviceId, gen, nextCap, seq);
    }

    public static RemoteLocalModeChangeResult ApplyLocalModeChange(
        RemoteTurnState turn,
        RemoteDaemonAccessMode stored,
        RemoteDaemonAccessMode target,
        long actionSeq,
        long expectedSeq,
        long latestRemoteSeq,
        bool sourceDeviceRevoked)
    {
        if (expectedSeq != latestRemoteSeq)
            return new(turn, stored, ReleasedPending: false, Stale: true);
        if (target == RemoteDaemonAccessMode.Plan)
            return new(turn, RemoteDaemonAccessMode.Plan, ReleasedPending: false, Stale: false);
        if (target == RemoteDaemonAccessMode.Ask)
            return new(turn, RemoteDaemonAccessMode.Ask, ReleasedPending: false, Stale: false);
        return turn.Kind switch
        {
            RemoteTurnStateKind.Clamped =>
                turn.Seq < actionSeq && !sourceDeviceRevoked
                    ? new(RemoteTurnState.Released(actionSeq), target, ReleasedPending: true, Stale: false)
                    : new(turn, target, ReleasedPending: false, Stale: false),
            RemoteTurnStateKind.LocalOnly =>
                new(RemoteTurnState.LocalOnly, target, ReleasedPending: true, Stale: false),
            RemoteTurnStateKind.Released =>
                new(turn, target, ReleasedPending: true, Stale: false),
            _ => new(turn, target, ReleasedPending: false, Stale: false)
        };
    }

    public static RemoteDaemonDecision ApplyRemoteModeChange(
        RemoteDeviceRole role,
        RemoteDaemonAccessMode? capOpt,
        RemoteDaemonAccessMode target,
        bool confirmed,
        bool seqMatch)
    {
        if (role == RemoteDeviceRole.Viewer)
            return new(RemoteDaemonDecisionKind.DenyRole);
        var cap = NormalizeCap(capOpt);
        if (target is RemoteDaemonAccessMode.Plan or RemoteDaemonAccessMode.Ask)
            return new(RemoteDaemonDecisionKind.Allow);
        if (!ModeLe(target, cap))
            return new(RemoteDaemonDecisionKind.DenyCapability);
        if (!confirmed)
            return new(RemoteDaemonDecisionKind.DenyNeedsConfirmation);
        if (!seqMatch)
            return new(RemoteDaemonDecisionKind.DenyStaleDecision);
        return new(RemoteDaemonDecisionKind.AllowConfirmed);
    }

    public static RemoteDaemonDecision CheckApproveKind(
        RemoteDeviceRole role,
        RemoteDaemonAccessMode? capOpt,
        bool approve,
        RemoteApprovalKind kind,
        RemoteDaemonAccessMode? planExecMode,
        RemoteDaemonAccessMode? carryMode,
        bool sandboxRelax,
        bool continueInBackground,
        bool revise,
        bool confirmed)
    {
        if (role == RemoteDeviceRole.Viewer)
            return new(RemoteDaemonDecisionKind.DenyRole);
        if (!approve)
            return new(RemoteDaemonDecisionKind.AllowConfirmed);
        if (revise)
            return new(RemoteDaemonDecisionKind.DenyCapability);
        if (!IsAllowedRemoteApproveKind(kind))
            return new(RemoteDaemonDecisionKind.DenyCapability);
        var cap = NormalizeCap(capOpt);
        if (sandboxRelax && cap != RemoteDaemonAccessMode.Full)
            return new(RemoteDaemonDecisionKind.DenySandboxRelax);
        if (continueInBackground && cap != RemoteDaemonAccessMode.Full)
            return new(RemoteDaemonDecisionKind.DenyCapability);

        switch (kind)
        {
            case RemoteApprovalKind.ProjectPlan:
                if (planExecMode is not { } pm)
                    return new(RemoteDaemonDecisionKind.DenyNeedsConfirmation);
                if (!ModeLe(pm, cap))
                    return new(RemoteDaemonDecisionKind.DenyCapability);
                if (carryMode.HasValue)
                    return new(RemoteDaemonDecisionKind.DenyCapability);
                return new(RemoteDaemonDecisionKind.AllowConfirmed);

            case RemoteApprovalKind.FileWrite:
            case RemoteApprovalKind.FileCreate:
            case RemoteApprovalKind.Command:
                if (carryMode is not { } cm)
                    return new(RemoteDaemonDecisionKind.AllowConfirmed);
                if (!ModeLe(cm, cap))
                    return new(RemoteDaemonDecisionKind.DenyCapability);
                if (cm is RemoteDaemonAccessMode.AcceptEdits or RemoteDaemonAccessMode.Full && !confirmed)
                    return new(RemoteDaemonDecisionKind.DenyNeedsConfirmation);
                return new(RemoteDaemonDecisionKind.AllowConfirmed);

            default:
                return carryMode.HasValue
                    ? new(RemoteDaemonDecisionKind.DenyCapability)
                    : new(RemoteDaemonDecisionKind.AllowConfirmed);
        }
    }

    public static (RemoteDecisionState Next, bool Won) ResolveDecision(
        RemoteDecisionState current,
        bool approve,
        bool bindingMatch,
        bool live,
        string deviceId,
        long gen)
    {
        if (current.Kind != RemoteDecisionStateKind.Pending)
            return (current, false);
        if (!live || !bindingMatch)
            return (RemoteDecisionState.Pending, false);
        return approve
            ? (RemoteDecisionState.Approved(deviceId, gen), true)
            : (RemoteDecisionState.Rejected(deviceId, gen), true);
    }

    public static RemoteDaemonDecision Authorize(RemoteDaemonAuthRequest req)
    {
        switch (req.Caller)
        {
            case RemoteDaemonCallerKind.LocalUi:
            case RemoteDaemonCallerKind.LocalCliAdmin:
                return new(RemoteDaemonDecisionKind.Allow);

            case RemoteDaemonCallerKind.LocalLg:
                return req.Capability == RemoteDaemonCapability.RemoteSettingsAdmin
                    ? new(RemoteDaemonDecisionKind.DenyCapability)
                    : new(RemoteDaemonDecisionKind.Allow);

            case RemoteDaemonCallerKind.RemoteDirect:
                if (!req.Enabled || req.StoragePaused)
                    return new(RemoteDaemonDecisionKind.DenyDisabled);
                if (IsForbiddenHostCap(req.Capability))
                    return new(RemoteDaemonDecisionKind.DenyCapability);
                RemoteDaemonDeviceModel? matched = null;
                foreach (var d in req.Devices)
                {
                    if (string.Equals(d.DeviceId, req.Session.DeviceId, StringComparison.Ordinal))
                    {
                        matched = d;
                        break;
                    }
                }
                if (matched is null || matched.State == RemoteDeviceLedgerState.Revoked)
                    return new(RemoteDaemonDecisionKind.DenyRevoked);
                if (!req.Session.Active || matched.Gen != req.Session.SessionGen)
                    return new(RemoteDaemonDecisionKind.DenyStaleSession);
                if (!matched.WorkspaceAllowed)
                    return new(RemoteDaemonDecisionKind.DenyWorkspace);
                if (req.ContentRestricted)
                    return new(RemoteDaemonDecisionKind.DenyContent);
                if (matched.Role == RemoteDeviceRole.Viewer && IsMutatingCap(req.Capability))
                    return new(RemoteDaemonDecisionKind.DenyRole);
                if (req.ExecutorRestricted && IsMutatingCap(req.Capability) && req.Capability != RemoteDaemonCapability.StopTurn)
                    return new(RemoteDaemonDecisionKind.DenyExecutorRestricted);

                if (req.TurnState.Kind == RemoteTurnStateKind.Clamped)
                    return new(RemoteDaemonDecisionKind.AllowClamped, EffectiveTurnMode(req.StoredMode, req.TurnState));
                return new(RemoteDaemonDecisionKind.Allow);

            default:
                return new(RemoteDaemonDecisionKind.DenyCapability);
        }
    }

    public static (int Status, string Code) ToHttpError(RemoteDaemonDecision decision) => decision.Kind switch
    {
        RemoteDaemonDecisionKind.DenyDisabled => (403, "REMOTE_ACCESS_DISABLED"),
        RemoteDaemonDecisionKind.DenyRevoked => (403, "REMOTE_DEVICE_REVOKED"),
        RemoteDaemonDecisionKind.DenyStaleSession => (401, "REMOTE_SESSION_STALE"),
        RemoteDaemonDecisionKind.DenyRole => (403, "REMOTE_ROLE_FORBIDDEN"),
        RemoteDaemonDecisionKind.DenyWorkspace => (403, "REMOTE_WORKSPACE_FORBIDDEN"),
        RemoteDaemonDecisionKind.DenyContent => (403, "REMOTE_CONTENT_FORBIDDEN"),
        RemoteDaemonDecisionKind.DenyCapability => (403, "REMOTE_CAPABILITY_FORBIDDEN"),
        RemoteDaemonDecisionKind.DenySandboxRelax => (403, "REMOTE_SANDBOX_RELAX_FORBIDDEN"),
        RemoteDaemonDecisionKind.DenyExecutorRestricted => (403, "REMOTE_EXECUTOR_RESTRICTED"),
        RemoteDaemonDecisionKind.DenyNeedsConfirmation => (400, "REMOTE_CONFIRMATION_REQUIRED"),
        RemoteDaemonDecisionKind.DenyStaleDecision => (409, "STALE_DECISION"),
        _ => (403, "DENIED")
    };

    // =========================================================================
    // 5. Canonical Length-Prefixed Transcripts, TLS Binding & Endpoint Checks
    // =========================================================================

    /// <summary>R-106, R-107. Length-prefixed canonical binary encoding (4-byte BE length per item).</summary>
    public static byte[] EncodeCanonical(params ReadOnlySpan<byte[]> parts)
    {
        var total = 0;
        foreach (var p in parts) total += 4 + p.Length;
        var buf = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), p.Length);
            offset += 4;
            p.CopyTo(buf, offset);
            offset += p.Length;
        }
        return buf;
    }

    public static byte[] EncodeCanonicalUtf8(params string[] fields)
    {
        var parts = new byte[fields.Length][];
        for (var i = 0; i < fields.Length; i++)
            parts[i] = Encoding.UTF8.GetBytes(fields[i]);
        return EncodeCanonical(parts);
    }

    /// <summary>R-105 / Spec 2.2. Per-mode TLS channel binding string (never uses tls-exporter).</summary>
    public static string ComputeTlsBinding(RemoteTlsMode mode, string? certSpkiSha256Hex, string? normalizedOrigin) => mode switch
    {
        RemoteTlsMode.Pinned =>
            certSpkiSha256Hex is { Length: 64 } && certSpkiSha256Hex.All(char.IsAsciiHexDigitLower)
                ? "spki:" + certSpkiSha256Hex
                : throw new HostError("REMOTE_TLS_BINDING_MISMATCH", 403),
        RemoteTlsMode.Public or RemoteTlsMode.Untrusted =>
            !string.IsNullOrEmpty(normalizedOrigin)
                ? "origin:" + normalizedOrigin
                : throw new HostError("REMOTE_TLS_BINDING_MISMATCH", 403),
        _ => throw new HostError("BAD_INPUT", 400)
    };

    /// <summary>Normalize an https:// origin string to canonical lowercase scheme://host[:port] without trailing slash.</summary>
    public static string? NormalizeHttpsOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 512 || raw.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;
        if (uri.AbsolutePath is not ("" or "/")) return null;
        var host = uri.Host.ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host is "0.0.0.0" or "::" or "[::]") return null;
        var hostFormatted = uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('[')
            ? $"[{host}]"
            : host;
        return uri.IsDefaultPort ? $"https://{hostFormatted}" : $"https://{hostFormatted}:{uri.Port}";
    }

    /// <summary>R-105. Validate advertise host:port; 0.0.0.0 and wildcard addresses are strictly forbidden in pairing links.</summary>
    public static bool TryParseHostPort(string? raw, bool allowWildcard, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256 || raw.Any(char.IsControl) ||
            raw.IndexOfAny(['/', '?', '#', '@', '\\', ' ']) != -1)
            return false;
        var trimmed = raw.Trim();
        string rawHost;
        string rawPort;
        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            if (close < 2 || close + 2 > trimmed.Length || trimmed[close + 1] != ':') return false;
            rawHost = trimmed[1..close];
            rawPort = trimmed[(close + 2)..];
        }
        else
        {
            var colon = trimmed.LastIndexOf(':');
            if (colon <= 0 || colon == trimmed.Length - 1) return false;
            rawHost = trimmed[..colon];
            rawPort = trimmed[(colon + 1)..];
        }
        if (!int.TryParse(rawPort, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out port) || port < 0 || port > 65535)
            return false;
        if (port == 0 && !allowWildcard) return false;
        if (IPAddress.TryParse(rawHost, out var ip))
        {
            if (!allowWildcard && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)))
                return false;
            host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
            return true;
        }
        if (rawHost is "0.0.0.0" or "::" or "*") return false;
        if (Uri.CheckHostName(rawHost) != UriHostNameType.Dns) return false;
        host = rawHost.ToLowerInvariant();
        return true;
    }

    public static bool IsLoopbackHost(string host)
    {
        var unbracketed = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        if (string.Equals(unbracketed, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(unbracketed, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Sha256Hex(string utf8) =>
        Sha256Hex(Encoding.UTF8.GetBytes(utf8));
}
