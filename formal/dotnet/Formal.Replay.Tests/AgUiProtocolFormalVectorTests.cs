using System.Text.Json;
using Formal.Vectors;
using Longe.Agent.Core.AgUi;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// M17 (#399, #400) — Worker R-15..R-17 & Workbench R-69.
/// Exhaustive replay of all 329 Lean vectors in <c>ag-ui-protocol-vectors.json</c>
/// against <see cref="AgUiProtocolDecisions"/> across all 7 ops.
/// </summary>
public sealed class AgUiProtocolFormalVectorTests
{
    private const string FileName = "ag-ui-protocol-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static AgUiReceiptLookup ParseReceiptLookup(string text) => text switch
    {
        "missing" => AgUiReceiptLookup.Missing,
        "same_fingerprint" => AgUiReceiptLookup.SameFingerprint,
        "diff_fingerprint" => AgUiReceiptLookup.DiffFingerprint,
        _ => throw new InvalidOperationException($"Unknown receiptLookup: {text}")
    };

    private static string FormatAdmissionVerdict(AgUiAdmissionVerdict v) => v switch
    {
        AgUiAdmissionVerdict.AcceptNew => "accept_new",
        AgUiAdmissionVerdict.ReplayExisting => "replay_existing",
        AgUiAdmissionVerdict.DenyDisabled => "deny_disabled",
        AgUiAdmissionVerdict.DenyUnsupportedVersion => "deny_unsupported_version",
        AgUiAdmissionVerdict.DenyUnauthorized => "deny_unauthorized",
        AgUiAdmissionVerdict.DenyNotDedicated => "deny_not_dedicated",
        AgUiAdmissionVerdict.DenyUnsupportedInput => "deny_unsupported_input",
        AgUiAdmissionVerdict.DenyConflict => "deny_conflict",
        AgUiAdmissionVerdict.DenyBusy => "deny_busy",
        AgUiAdmissionVerdict.DenyStaleOrHistoryMismatch => "deny_stale_or_history_mismatch",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static AgUiEntryChannel ParseChannel(string text) => text switch
    {
        "ag_ui_initial" => AgUiEntryChannel.AgUiInitial,
        "ag_ui_resume" => AgUiEntryChannel.AgUiResume,
        "ag_ui_retry" => AgUiEntryChannel.AgUiRetry,
        "legacy_turn_endpoint" => AgUiEntryChannel.LegacyTurnEndpoint,
        "legacy_decision_endpoint" => AgUiEntryChannel.LegacyDecisionEndpoint,
        _ => throw new InvalidOperationException($"Unknown channel: {text}")
    };

    private static AgUiToolKind ParseToolKind(string text) => text switch
    {
        "enterprise_read_only" => AgUiToolKind.EnterpriseReadOnly,
        "ask_user" => AgUiToolKind.AskUser,
        "enterprise_write" => AgUiToolKind.EnterpriseWrite,
        "confirmation_approve" => AgUiToolKind.ConfirmationApprove,
        "personal_mcp" => AgUiToolKind.PersonalMcp,
        "memory_save" => AgUiToolKind.MemorySave,
        "memory_propose" => AgUiToolKind.MemoryPropose,
        "past_session_search" => AgUiToolKind.PastSessionSearch,
        "routine" => AgUiToolKind.Routine,
        "frontend_tool" => AgUiToolKind.FrontendTool,
        _ => throw new InvalidOperationException($"Unknown toolKind: {text}")
    };

    private static AgUiTerminalOutcome ParseTerminalOutcome(string text) => text switch
    {
        "completed" => AgUiTerminalOutcome.Completed,
        "waiting_interview" => AgUiTerminalOutcome.WaitingInterview,
        "cancelled" => AgUiTerminalOutcome.Cancelled,
        "blocked" => AgUiTerminalOutcome.Blocked,
        "reauth_required" => AgUiTerminalOutcome.ReauthRequired,
        "failed" => AgUiTerminalOutcome.Failed,
        "unknown_after_restart" => AgUiTerminalOutcome.UnknownAfterRestart,
        _ => throw new InvalidOperationException($"Unknown terminalOutcome: {text}")
    };

    private static AgUiRunPhase ParseRunPhase(JsonElement el) => el.GetProperty("kind").GetString() switch
    {
        "idle" => AgUiRunPhase.Idle,
        "running" => AgUiRunPhase.Running(el.GetProperty("taskId").GetInt64()),
        "terminal" => AgUiRunPhase.Terminal(
            el.GetProperty("taskId").GetInt64(),
            ParseTerminalOutcome(el.GetProperty("outcome").GetString()!)),
        var other => throw new InvalidOperationException($"Unknown runPhase kind: {other}")
    };

    private static AgUiRunEvent ParseRunEvent(JsonElement el) => el.GetProperty("kind").GetString() switch
    {
        "stream_disconnect" => AgUiRunEvent.StreamDisconnect,
        "stop_request" => AgUiRunEvent.StopRequest(
            el.GetProperty("targetTaskId").GetInt64(),
            el.GetProperty("authorized").GetBoolean()),
        "commit_terminal" => AgUiRunEvent.CommitTerminal(
            el.GetProperty("targetTaskId").GetInt64(),
            ParseTerminalOutcome(el.GetProperty("outcome").GetString()!)),
        var other => throw new InvalidOperationException($"Unknown runEvent kind: {other}")
    };

    private static AgUiInterruptState ParseInterruptState(JsonElement el) => el.GetProperty("kind").GetString() switch
    {
        "none" => AgUiInterruptState.None,
        "pending" => AgUiInterruptState.Pending(el.GetProperty("interruptId").GetInt64()),
        "consumed" => AgUiInterruptState.Consumed(
            el.GetProperty("interruptId").GetInt64(),
            el.GetProperty("resumeRunId").GetInt64(),
            el.GetProperty("fingerprint").GetInt64()),
        "cancelled" => AgUiInterruptState.Cancelled(el.GetProperty("interruptId").GetInt64()),
        "expired" => AgUiInterruptState.Expired(el.GetProperty("interruptId").GetInt64()),
        var other => throw new InvalidOperationException($"Unknown interruptState kind: {other}")
    };

    private static AgUiResumeStatus ParseResumeStatus(string text) => text switch
    {
        "resolved" => AgUiResumeStatus.Resolved,
        "cancelled" => AgUiResumeStatus.Cancelled,
        _ => throw new InvalidOperationException($"Unknown resumeStatus: {text}")
    };

    private static string FormatResumeVerdict(AgUiResumeVerdict v) => v switch
    {
        AgUiResumeVerdict.ConsumeAndContinue => "consume_and_continue",
        AgUiResumeVerdict.ReplaySameResume => "replay_same_resume",
        AgUiResumeVerdict.MarkCancelledNoRun => "mark_cancelled_no_run",
        AgUiResumeVerdict.Deny => "deny",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static string FormatExternalHandoffVerdict(AgUiExternalHandoffVerdict v) => v switch
    {
        AgUiExternalHandoffVerdict.AllowSend => "allow_send",
        AgUiExternalHandoffVerdict.DenyNotRegistered => "deny_not_registered",
        AgUiExternalHandoffVerdict.DenyUnconfirmedOrRevoked => "deny_unconfirmed_or_revoked",
        AgUiExternalHandoffVerdict.DenyChangedNeedsReconfirm => "deny_changed_needs_reconfirm",
        AgUiExternalHandoffVerdict.DenyUnconfirmedExtraMaterial => "deny_unconfirmed_extra_material",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static AgUiExternalEventKind ParseExternalEventKind(string text) => text switch
    {
        "text_delta" => AgUiExternalEventKind.TextDelta,
        "activity_display" => AgUiExternalEventKind.ActivityDisplay,
        "tool_call_request" => AgUiExternalEventKind.ToolCallRequest,
        "state_patch" => AgUiExternalEventKind.StatePatch,
        "raw_event" => AgUiExternalEventKind.RawEvent,
        "custom_event" => AgUiExternalEventKind.CustomEvent,
        "forged_confirmation" => AgUiExternalEventKind.ForgedConfirmation,
        "unknown_event" => AgUiExternalEventKind.UnknownEvent,
        _ => throw new InvalidOperationException($"Unknown externalEventKind: {text}")
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "admission":
            {
                var verdict = AgUiProtocolDecisions.EvaluateAdmission(
                    v.GetBoolean("entryEnabled"),
                    v.GetBoolean("protocolVersionOk"),
                    v.GetBoolean("principalMatchesOwner"),
                    v.GetBoolean("isDedicatedSession"),
                    v.GetBoolean("hasUnsupportedInput"),
                    ParseReceiptLookup(v.GetString("priorReceipt")),
                    v.GetBoolean("sessionBusy"),
                    v.GetBoolean("expectedSeqMatches"),
                    v.GetBoolean("historyMatches"));
                var exp = v.Expected;
                Assert.Equal(exp.GetProperty("verdict").GetString(), FormatAdmissionVerdict(verdict));
                Assert.Equal(exp.GetProperty("execDelta").GetInt32(), AgUiProtocolDecisions.AdmissionExecDelta(verdict));
                break;
            }

            case "tool_scope":
            {
                var allowed = AgUiProtocolDecisions.IsToolAllowed(
                    v.GetBoolean("dedicatedAgUiReadOnly"),
                    ParseChannel(v.GetString("channel")),
                    ParseToolKind(v.GetString("toolKind")),
                    v.GetBoolean("toolAuthorized"));
                Assert.Equal(v.Expected.GetBoolean(), allowed);
                break;
            }

            case "run_lifecycle":
            {
                var phase = ParseRunPhase(v.Get("phase"));
                var ev = ParseRunEvent(v.Get("event"));
                var (nextPhase, applied) = AgUiProtocolDecisions.StepRun(phase, ev);
                var exp = v.Expected;
                Assert.Equal(ParseRunPhase(exp.GetProperty("nextPhase")), nextPhase);
                Assert.Equal(exp.GetProperty("applied").GetBoolean(), applied);
                break;
            }

            case "stream_frame":
            {
                var allowed = AgUiProtocolDecisions.CanDeliverStreamFrame(
                    v.GetBoolean("accountActive"),
                    v.GetBoolean("genMatches"),
                    v.GetBoolean("tokenNotExpired"),
                    v.GetBoolean("mayReadSession"));
                Assert.Equal(v.Expected.GetBoolean(), allowed);
                break;
            }

            case "interview_resume":
            {
                var state = ParseInterruptState(v.Get("state"));
                var req = new AgUiResumeInput(
                    EntryEnabled: v.GetBoolean("entryEnabled"),
                    PrincipalMatchesOwner: v.GetBoolean("principalMatchesOwner"),
                    TargetInterruptId: v.GetInt64("targetInterruptId"),
                    ResumeRunId: v.GetInt64("resumeRunId"),
                    Fingerprint: v.GetInt64("fingerprint"),
                    Status: ParseResumeStatus(v.GetString("status")),
                    HasNewUserMessage: v.GetBoolean("hasNewUserMessage"),
                    OptionValid: v.GetBoolean("optionValid"),
                    MultiInterrupt: v.GetBoolean("multiInterrupt"));
                var actual = AgUiProtocolDecisions.EvaluateInterviewResume(state, req);
                var exp = v.Expected;
                Assert.Equal(exp.GetProperty("verdict").GetString(), FormatResumeVerdict(actual.Verdict));
                Assert.Equal(ParseInterruptState(exp.GetProperty("nextState")), actual.NextState);
                Assert.Equal(exp.GetProperty("continuationCount").GetInt32(), actual.ContinuationCount);
                Assert.Equal(exp.GetProperty("writeApprovalCount").GetInt32(), actual.WriteApprovalCount);
                break;
            }

            case "external_handoff":
            {
                var verdict = AgUiProtocolDecisions.EvaluateExternalHandoff(
                    v.GetBoolean("registered"),
                    v.GetBoolean("ownerConfirmed"),
                    v.GetBoolean("revoked"),
                    v.GetBoolean("targetChanged"),
                    v.GetBoolean("materialChanged"),
                    v.GetBoolean("includesExtraUnconfirmedMaterial"));
                var exp = v.Expected;
                Assert.Equal(exp.GetProperty("verdict").GetString(), FormatExternalHandoffVerdict(verdict));
                Assert.Equal(exp.GetProperty("outboundCount").GetInt32(), AgUiProtocolDecisions.HandoffOutboundCount(verdict));
                break;
            }

            case "external_event":
            {
                var eff = AgUiProtocolDecisions.ApplyExternalEvent(ParseExternalEventKind(v.GetString("eventKind")));
                var exp = v.Expected;
                Assert.Equal(exp.GetProperty("localFileWrites").GetInt32(), eff.LocalFileWrites);
                Assert.Equal(exp.GetProperty("localCommandRuns").GetInt32(), eff.LocalCommandRuns);
                Assert.Equal(exp.GetProperty("localApprovalsCreated").GetInt32(), eff.LocalApprovalsCreated);
                Assert.Equal(exp.GetProperty("localLedgerOrMemoryWrites").GetInt32(), eff.LocalLedgerOrMemoryWrites);
                break;
            }

            default:
                throw new InvalidOperationException($"Unknown ag-ui-protocol op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(329, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["admission", "external_event", "external_handoff", "interview_resume", "run_lifecycle", "stream_frame", "tool_scope"],
            counts.Keys.Order());
        Assert.Equal(14, counts["admission"]);
        Assert.Equal(200, counts["tool_scope"]);
        Assert.Equal(13, counts["run_lifecycle"]);
        Assert.Equal(16, counts["stream_frame"]);
        Assert.Equal(14, counts["interview_resume"]);
        Assert.Equal(64, counts["external_handoff"]);
        Assert.Equal(8, counts["external_event"]);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
