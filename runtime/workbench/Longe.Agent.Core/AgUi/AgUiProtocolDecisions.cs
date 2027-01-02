namespace Longe.Agent.Core.AgUi;

// M17 (#399, #400, #401, #402, #404) — Worker R-15..R-17 & Workbench R-69.
// Pure decision kernel matching `formal/Formal/AgUiProtocol.lean` 1-to-1.
// Exhaustively verified against `formal/vectors/ag-ui-protocol-vectors.json` (329 vectors across 7 ops).

public enum AgUiReceiptLookup
{
    Missing = 0,
    SameFingerprint = 1,
    DiffFingerprint = 2
}

public enum AgUiAdmissionVerdict
{
    AcceptNew = 0,
    ReplayExisting = 1,
    DenyDisabled = 2,
    DenyUnsupportedVersion = 3,
    DenyUnauthorized = 4,
    DenyNotDedicated = 5,
    DenyUnsupportedInput = 6,
    DenyConflict = 7,
    DenyBusy = 8,
    DenyStaleOrHistoryMismatch = 9
}

public enum AgUiEntryChannel
{
    AgUiInitial = 0,
    AgUiResume = 1,
    AgUiRetry = 2,
    LegacyTurnEndpoint = 3,
    LegacyDecisionEndpoint = 4
}

public enum AgUiToolKind
{
    EnterpriseReadOnly = 0,
    AskUser = 1,
    EnterpriseWrite = 2,
    ConfirmationApprove = 3,
    PersonalMcp = 4,
    MemorySave = 5,
    MemoryPropose = 6,
    PastSessionSearch = 7,
    Routine = 8,
    FrontendTool = 9
}

public enum AgUiTerminalOutcome
{
    Completed = 0,
    WaitingInterview = 1,
    Cancelled = 2,
    Blocked = 3,
    ReauthRequired = 4,
    Failed = 5,
    UnknownAfterRestart = 6
}

public enum AgUiRunPhaseKind
{
    Idle = 0,
    Running = 1,
    Terminal = 2
}

public readonly record struct AgUiRunPhase(
    AgUiRunPhaseKind Kind,
    long TaskId = 0,
    AgUiTerminalOutcome Outcome = AgUiTerminalOutcome.Completed)
{
    public static AgUiRunPhase Idle => new(AgUiRunPhaseKind.Idle);
    public static AgUiRunPhase Running(long taskId) => new(AgUiRunPhaseKind.Running, taskId);
    public static AgUiRunPhase Terminal(long taskId, AgUiTerminalOutcome outcome) => new(AgUiRunPhaseKind.Terminal, taskId, outcome);
}

public enum AgUiRunEventKind
{
    StreamDisconnect = 0,
    StopRequest = 1,
    CommitTerminal = 2
}

public readonly record struct AgUiRunEvent(
    AgUiRunEventKind Kind,
    long TargetTaskId = 0,
    bool Authorized = false,
    AgUiTerminalOutcome Outcome = AgUiTerminalOutcome.Completed)
{
    public static AgUiRunEvent StreamDisconnect => new(AgUiRunEventKind.StreamDisconnect);
    public static AgUiRunEvent StopRequest(long targetTaskId, bool authorized) =>
        new(AgUiRunEventKind.StopRequest, targetTaskId, authorized);
    public static AgUiRunEvent CommitTerminal(long targetTaskId, AgUiTerminalOutcome outcome) =>
        new(AgUiRunEventKind.CommitTerminal, targetTaskId, false, outcome);
}

public enum AgUiInterruptStateKind
{
    None = 0,
    Pending = 1,
    Consumed = 2,
    Cancelled = 3,
    Expired = 4
}

public readonly record struct AgUiInterruptState(
    AgUiInterruptStateKind Kind,
    long InterruptId = 0,
    long ResumeRunId = 0,
    long Fingerprint = 0)
{
    public static AgUiInterruptState None => new(AgUiInterruptStateKind.None);
    public static AgUiInterruptState Pending(long interruptId) => new(AgUiInterruptStateKind.Pending, interruptId);
    public static AgUiInterruptState Consumed(long interruptId, long resumeRunId, long fingerprint) =>
        new(AgUiInterruptStateKind.Consumed, interruptId, resumeRunId, fingerprint);
    public static AgUiInterruptState Cancelled(long interruptId) => new(AgUiInterruptStateKind.Cancelled, interruptId);
    public static AgUiInterruptState Expired(long interruptId) => new(AgUiInterruptStateKind.Expired, interruptId);
}

public enum AgUiResumeStatus
{
    Resolved = 0,
    Cancelled = 1
}

public readonly record struct AgUiResumeInput(
    bool EntryEnabled,
    bool PrincipalMatchesOwner,
    long TargetInterruptId,
    long ResumeRunId,
    long Fingerprint,
    AgUiResumeStatus Status,
    bool HasNewUserMessage,
    bool OptionValid,
    bool MultiInterrupt);

public enum AgUiResumeVerdict
{
    ConsumeAndContinue = 0,
    ReplaySameResume = 1,
    MarkCancelledNoRun = 2,
    Deny = 3
}

public readonly record struct AgUiResumeOutcome(
    AgUiResumeVerdict Verdict,
    AgUiInterruptState NextState,
    int ContinuationCount,
    int WriteApprovalCount);

public enum AgUiExternalHandoffVerdict
{
    AllowSend = 0,
    DenyNotRegistered = 1,
    DenyUnconfirmedOrRevoked = 2,
    DenyChangedNeedsReconfirm = 3,
    DenyUnconfirmedExtraMaterial = 4
}

public enum AgUiExternalEventKind
{
    TextDelta = 0,
    ActivityDisplay = 1,
    ToolCallRequest = 2,
    StatePatch = 3,
    RawEvent = 4,
    CustomEvent = 5,
    ForgedConfirmation = 6,
    UnknownEvent = 7
}

public readonly record struct AgUiLocalSideEffects(
    int LocalFileWrites,
    int LocalCommandRuns,
    int LocalApprovalsCreated,
    int LocalLedgerOrMemoryWrites);

public static class AgUiProtocolDecisions
{
    /// <summary>R-15 §1–§3: Admission verdict ordering. Receipt lookup precedes busy/seq/history checks.</summary>
    public static AgUiAdmissionVerdict EvaluateAdmission(
        bool entryEnabled,
        bool protocolVersionOk,
        bool principalMatchesOwner,
        bool isDedicatedSession,
        bool hasUnsupportedInput,
        AgUiReceiptLookup priorReceipt,
        bool sessionBusy,
        bool expectedSeqMatches,
        bool historyMatches)
    {
        if (!entryEnabled) return AgUiAdmissionVerdict.DenyDisabled;
        if (!protocolVersionOk) return AgUiAdmissionVerdict.DenyUnsupportedVersion;
        if (!principalMatchesOwner) return AgUiAdmissionVerdict.DenyUnauthorized;
        if (!isDedicatedSession) return AgUiAdmissionVerdict.DenyNotDedicated;
        if (hasUnsupportedInput) return AgUiAdmissionVerdict.DenyUnsupportedInput;
        if (priorReceipt == AgUiReceiptLookup.SameFingerprint) return AgUiAdmissionVerdict.ReplayExisting;
        if (priorReceipt == AgUiReceiptLookup.DiffFingerprint) return AgUiAdmissionVerdict.DenyConflict;
        if (sessionBusy) return AgUiAdmissionVerdict.DenyBusy;
        if (!expectedSeqMatches || !historyMatches) return AgUiAdmissionVerdict.DenyStaleOrHistoryMismatch;
        return AgUiAdmissionVerdict.AcceptNew;
    }

    /// <summary>R-15 §3: Number of new backend turns launched by an admission verdict (1 iff AcceptNew, else 0).</summary>
    public static int AdmissionExecDelta(AgUiAdmissionVerdict verdict) =>
        verdict == AgUiAdmissionVerdict.AcceptNew ? 1 : 0;

    /// <summary>R-15 §4: First-batch business read-only allowlist (enterprise read-only tools + ask_user).</summary>
    public static bool IsReadOnlyAllowlisted(AgUiToolKind tool) =>
        tool is AgUiToolKind.EnterpriseReadOnly or AgUiToolKind.AskUser;

    /// <summary>R-15 §4: Uniform read-only tool scope across initial, resume, retry, and legacy endpoints.</summary>
    public static bool IsToolAllowed(
        bool dedicatedAgUiReadOnly,
        AgUiEntryChannel channel,
        AgUiToolKind tool,
        bool toolAuthorizedByProfileAndGateway)
    {
        if (!dedicatedAgUiReadOnly) return false;
        if (channel == AgUiEntryChannel.LegacyDecisionEndpoint) return false;
        return toolAuthorizedByProfileAndGateway && IsReadOnlyAllowlisted(tool);
    }

    /// <summary>R-16: Pure run lifecycle step (SSE disconnect != stop; task-bound stop; absorbing terminal state).</summary>
    public static (AgUiRunPhase NextPhase, bool Applied) StepRun(AgUiRunPhase phase, AgUiRunEvent ev)
    {
        if (ev.Kind == AgUiRunEventKind.StreamDisconnect)
            return (phase, false);

        if (phase.Kind == AgUiRunPhaseKind.Running)
        {
            if (ev.Kind == AgUiRunEventKind.StopRequest)
            {
                return ev.Authorized && ev.TargetTaskId == phase.TaskId
                    ? (AgUiRunPhase.Terminal(phase.TaskId, AgUiTerminalOutcome.Cancelled), true)
                    : (phase, false);
            }

            if (ev.Kind == AgUiRunEventKind.CommitTerminal)
            {
                return ev.TargetTaskId == phase.TaskId
                    ? (AgUiRunPhase.Terminal(phase.TaskId, ev.Outcome), true)
                    : (phase, false);
            }
        }

        return (phase, false);
    }

    /// <summary>R-16 §3, R-1, R-9: Per-frame stream authorization check.</summary>
    public static bool CanDeliverStreamFrame(
        bool accountActive,
        bool genMatches,
        bool tokenNotExpired,
        bool mayReadSession) =>
        accountActive && genMatches && tokenNotExpired && mayReadSession;

    /// <summary>R-17: Single-consumption interview resume with structural zero write-approval isolation.</summary>
    public static AgUiResumeOutcome EvaluateInterviewResume(AgUiInterruptState state, AgUiResumeInput req)
    {
        if (!req.EntryEnabled || !req.PrincipalMatchesOwner || req.HasNewUserMessage || req.MultiInterrupt)
            return new AgUiResumeOutcome(AgUiResumeVerdict.Deny, state, 0, 0);

        switch (state.Kind)
        {
            case AgUiInterruptStateKind.Consumed:
                return req.TargetInterruptId == state.InterruptId &&
                       req.ResumeRunId == state.ResumeRunId &&
                       req.Fingerprint == state.Fingerprint &&
                       req.Status == AgUiResumeStatus.Resolved
                    ? new AgUiResumeOutcome(AgUiResumeVerdict.ReplaySameResume, state, 0, 0)
                    : new AgUiResumeOutcome(AgUiResumeVerdict.Deny, state, 0, 0);

            case AgUiInterruptStateKind.Pending:
                if (req.TargetInterruptId != state.InterruptId)
                    return new AgUiResumeOutcome(AgUiResumeVerdict.Deny, state, 0, 0);

                if (req.Status == AgUiResumeStatus.Cancelled)
                {
                    return new AgUiResumeOutcome(
                        AgUiResumeVerdict.MarkCancelledNoRun,
                        AgUiInterruptState.Cancelled(state.InterruptId),
                        0,
                        0);
                }

                if (req.OptionValid)
                {
                    return new AgUiResumeOutcome(
                        AgUiResumeVerdict.ConsumeAndContinue,
                        AgUiInterruptState.Consumed(state.InterruptId, req.ResumeRunId, req.Fingerprint),
                        1,
                        0);
                }

                return new AgUiResumeOutcome(AgUiResumeVerdict.Deny, state, 0, 0);

            default:
                return new AgUiResumeOutcome(AgUiResumeVerdict.Deny, state, 0, 0);
        }
    }

    /// <summary>Workbench R-69 §1: Per-turn explicit confirmation gate for outbound external AG-UI handoff.</summary>
    public static AgUiExternalHandoffVerdict EvaluateExternalHandoff(
        bool registered,
        bool ownerConfirmed,
        bool revoked,
        bool targetChanged,
        bool materialChanged,
        bool includesExtraUnconfirmedMaterial)
    {
        if (!registered) return AgUiExternalHandoffVerdict.DenyNotRegistered;
        if (!ownerConfirmed || revoked) return AgUiExternalHandoffVerdict.DenyUnconfirmedOrRevoked;
        if (targetChanged || materialChanged) return AgUiExternalHandoffVerdict.DenyChangedNeedsReconfirm;
        if (includesExtraUnconfirmedMaterial) return AgUiExternalHandoffVerdict.DenyUnconfirmedExtraMaterial;
        return AgUiExternalHandoffVerdict.AllowSend;
    }

    /// <summary>Workbench R-69 §1: Outbound request count (1 iff AllowSend, else 0).</summary>
    public static int HandoffOutboundCount(AgUiExternalHandoffVerdict verdict) =>
        verdict == AgUiExternalHandoffVerdict.AllowSend ? 1 : 0;

    /// <summary>Workbench R-69 §2: External AG-UI stream events produce structurally zero local side effects.</summary>
    public static AgUiLocalSideEffects ApplyExternalEvent(AgUiExternalEventKind _) =>
        new(0, 0, 0, 0);
}
