using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-105..R-110, Workbench R-73..R-75 (D-141, #424, #425). Replay Formal.RemoteDaemon on Longe.Core.RemoteDaemonPolicy.</summary>
public sealed class RemoteDaemonFormalVectorTests
{
    private const string FileName = "remote-daemon-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select((v, index) => new object[] { index, v.Op, v.Name });

    private static RemoteDaemonCallerKind ParseCaller(string s) => s switch
    {
        "localUi" => RemoteDaemonCallerKind.LocalUi,
        "localCliAdmin" => RemoteDaemonCallerKind.LocalCliAdmin,
        "localLg" => RemoteDaemonCallerKind.LocalLg,
        "remoteDirect" => RemoteDaemonCallerKind.RemoteDirect,
        _ => throw new InvalidDataException("Unknown caller: " + s)
    };

    private static RemoteDeviceRole ParseRole(string s) => s switch
    {
        "viewer" => RemoteDeviceRole.Viewer,
        "operator" => RemoteDeviceRole.Operator,
        _ => throw new InvalidDataException("Unknown role: " + s)
    };

    private static RemoteDaemonAccessMode ParseMode(string s) => s switch
    {
        "plan" => RemoteDaemonAccessMode.Plan,
        "ask" => RemoteDaemonAccessMode.Ask,
        "acceptEdits" => RemoteDaemonAccessMode.AcceptEdits,
        "full" => RemoteDaemonAccessMode.Full,
        _ => throw new InvalidDataException("Unknown mode: " + s)
    };

    private static RemoteDaemonAccessMode? ParseOptMode(string s) =>
        s == "missing" ? null : ParseMode(s);

    private static RemoteDaemonCapability ParseCap(string s) => s switch
    {
        "readHost" => RemoteDaemonCapability.ReadHost,
        "readProjects" => RemoteDaemonCapability.ReadProjects,
        "readWorkbench" => RemoteDaemonCapability.ReadWorkbench,
        "streamEvents" => RemoteDaemonCapability.StreamEvents,
        "createSession" => RemoteDaemonCapability.CreateSession,
        "mutateSession" => RemoteDaemonCapability.MutateSession,
        "submitTurn" => RemoteDaemonCapability.SubmitTurn,
        "steerTurn" => RemoteDaemonCapability.SteerTurn,
        "stopTurn" => RemoteDaemonCapability.StopTurn,
        "answerInterview" => RemoteDaemonCapability.AnswerInterview,
        "routeModel" => RemoteDaemonCapability.RouteModel,
        "changeAccess" => RemoteDaemonCapability.ChangeAccess,
        "approveDecision" => RemoteDaemonCapability.ApproveDecision,
        "rejectDecision" => RemoteDaemonCapability.RejectDecision,
        "terminalHub" => RemoteDaemonCapability.TerminalHub,
        "editModelKey" => RemoteDaemonCapability.EditModelKey,
        "addFolderGrant" => RemoteDaemonCapability.AddFolderGrant,
        "appInstall" => RemoteDaemonCapability.AppInstall,
        "appUninstall" => RemoteDaemonCapability.AppUninstall,
        "developerPack" => RemoteDaemonCapability.DeveloperPack,
        "remoteSettingsAdmin" => RemoteDaemonCapability.RemoteSettingsAdmin,
        _ => throw new InvalidDataException("Unknown capability: " + s)
    };

    private static RemoteApprovalKind ParseKind(string s) => s switch
    {
        "fileWrite" => RemoteApprovalKind.FileWrite,
        "fileCreate" => RemoteApprovalKind.FileCreate,
        "command" => RemoteApprovalKind.Command,
        "projectPlan" => RemoteApprovalKind.ProjectPlan,
        "projectPlanAmend" => RemoteApprovalKind.ProjectPlanAmend,
        "networkOnce" => RemoteApprovalKind.NetworkOnce,
        "networkSession" => RemoteApprovalKind.NetworkSession,
        "resourceWrite" => RemoteApprovalKind.ResourceWrite,
        "liupei" => RemoteApprovalKind.Liupei,
        "taskBoard" => RemoteApprovalKind.TaskBoard,
        _ => throw new InvalidDataException("Unknown approval kind: " + s)
    };

    private static RemoteTurnState ParseTurnState(string s, long seq = 0)
    {
        if (s == "localOnly") return RemoteTurnState.LocalOnly;
        if (s.StartsWith("clamped:", StringComparison.Ordinal))
            return RemoteTurnState.Clamped("dev-1", 1, ParseMode(s[8..]), seq);
        if (s.StartsWith("released:", StringComparison.Ordinal))
            return RemoteTurnState.Released(long.Parse(s[9..]));
        throw new InvalidDataException("Unknown turnState: " + s);
    }

    private static RemoteDecisionState ParseDecisionState(string s)
    {
        if (s == "pending") return RemoteDecisionState.Pending;
        if (s == "superseded") return RemoteDecisionState.Superseded;
        var parts = s.Split(':');
        if (parts.Length == 3 && parts[0] == "approved")
            return RemoteDecisionState.Approved(parts[1], long.Parse(parts[2]));
        if (parts.Length == 3 && parts[0] == "rejected")
            return RemoteDecisionState.Rejected(parts[1], long.Parse(parts[2]));
        throw new InvalidDataException("Unknown decisionState: " + s);
    }

    private static string TurnStateName(RemoteTurnState t) => t.Kind switch
    {
        RemoteTurnStateKind.LocalOnly => "localOnly",
        RemoteTurnStateKind.Clamped => "clamped:" + RemoteDaemonPolicy.FormatAccessMode(t.Cap),
        RemoteTurnStateKind.Released => "released:" + t.Seq,
        _ => throw new InvalidDataException("Unknown turn state")
    };

    private static string DecisionName(RemoteDaemonDecision d) => d.Kind switch
    {
        RemoteDaemonDecisionKind.Allow => "allow",
        RemoteDaemonDecisionKind.AllowClamped => "allowClamped:" + RemoteDaemonPolicy.FormatAccessMode(d.EffectiveMode!.Value),
        RemoteDaemonDecisionKind.AllowConfirmed => "allowConfirmed",
        RemoteDaemonDecisionKind.DenyDisabled => "denyDisabled",
        RemoteDaemonDecisionKind.DenyRevoked => "denyRevoked",
        RemoteDaemonDecisionKind.DenyStaleSession => "denyStaleSession",
        RemoteDaemonDecisionKind.DenyRole => "denyRole",
        RemoteDaemonDecisionKind.DenyWorkspace => "denyWorkspace",
        RemoteDaemonDecisionKind.DenyContent => "denyContent",
        RemoteDaemonDecisionKind.DenyCapability => "denyCapability",
        RemoteDaemonDecisionKind.DenySandboxRelax => "denySandboxRelax",
        RemoteDaemonDecisionKind.DenyExecutorRestricted => "denyExecutorRestricted",
        RemoteDaemonDecisionKind.DenyNeedsConfirmation => "denyNeedsConfirmation",
        RemoteDaemonDecisionKind.DenyStaleDecision => "denyStaleDecision",
        _ => throw new InvalidDataException("Unknown decision: " + d.Kind)
    };

    private static string SlotStateName(RemotePairingSlotState s) => s switch
    {
        RemotePairingSlotState.Pending => "pending",
        RemotePairingSlotState.Handshaking => "handshaking",
        RemotePairingSlotState.AwaitingConfirm => "awaitingConfirm",
        RemotePairingSlotState.Completed => "completed",
        RemotePairingSlotState.Cancelled => "cancelled",
        RemotePairingSlotState.Expired => "expired",
        RemotePairingSlotState.FailedClosed => "failedClosed",
        _ => throw new InvalidDataException("Unknown slot state")
    };

    private static string FinishOutcomeName(RemotePairingFinishOutcome o) => o.Kind switch
    {
        RemotePairingFinishOutcomeKind.Completed => "completed:" + o.DeviceId,
        RemotePairingFinishOutcomeKind.AwaitingConfirm => "awaitingConfirm",
        RemotePairingFinishOutcomeKind.Rejected => "rejected",
        RemotePairingFinishOutcomeKind.FailedClosed => "failedClosed",
        _ => throw new InvalidDataException("Unknown finish outcome")
    };

    private static string DecisionStateName(RemoteDecisionState s) => s.Kind switch
    {
        RemoteDecisionStateKind.Pending => "pending",
        RemoteDecisionStateKind.Approved => $"approved:{s.ByDevice}:{s.Gen}",
        RemoteDecisionStateKind.Rejected => $"rejected:{s.ByDevice}:{s.Gen}",
        RemoteDecisionStateKind.Superseded => "superseded",
        _ => throw new InvalidDataException("Unknown decision state")
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(int index, string op, string name)
    {
        var v = FormalVectors.All(FileName)[index];
        Assert.Equal(op, v.Op);
        Assert.Equal(name, v.Name);
        switch (op)
        {
            case "effectiveTurnMode":
            {
                var stored = ParseMode(v.GetString("storedMode"));
                var cap = ParseOptMode(v.GetString("cap"));
                var clamped = RemoteDaemonPolicy.ApplyRemoteInstruction(RemoteTurnState.LocalOnly, "dev-1", 1, cap, 10);
                var eff = RemoteDaemonPolicy.EffectiveTurnMode(stored, clamped);
                Assert.Equal(v.GetString("expected"), RemoteDaemonPolicy.FormatAccessMode(eff));
                break;
            }
            case "multiDeviceClamp":
            {
                var stored = ParseMode(v.GetString("storedMode"));
                var t1 = RemoteDaemonPolicy.ApplyRemoteInstruction(RemoteTurnState.LocalOnly, "dev-a", 1, ParseOptMode(v.GetString("cap1")), 10);
                var t2 = RemoteDaemonPolicy.ApplyRemoteInstruction(t1, "dev-b", 1, ParseOptMode(v.GetString("cap2")), 12);
                Assert.Equal(v.GetString("expected"), RemoteDaemonPolicy.FormatAccessMode(RemoteDaemonPolicy.EffectiveTurnMode(stored, t2)));
                break;
            }
            case "localModeChange":
            {
                var turn = ParseTurnState(v.GetString("turnState"), v.Get("remoteSeq").GetInt64());
                var res = RemoteDaemonPolicy.ApplyLocalModeChange(
                    turn,
                    ParseMode(v.GetString("storedMode")),
                    ParseMode(v.GetString("targetMode")),
                    v.Get("actionSeq").GetInt64(),
                    v.Get("expectedSeq").GetInt64(),
                    v.Get("latestRemoteSeq").GetInt64(),
                    v.GetBoolean("sourceRevoked"));
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("nextTurn").GetString(), TurnStateName(res.NextTurn));
                Assert.Equal(exp.GetProperty("nextStored").GetString(), RemoteDaemonPolicy.FormatAccessMode(res.NextStored));
                Assert.Equal(exp.GetProperty("releasedPending").GetBoolean(), res.ReleasedPending);
                Assert.Equal(exp.GetProperty("stale").GetBoolean(), res.Stale);
                break;
            }
            case "remoteModeChange":
            {
                var actual = RemoteDaemonPolicy.ApplyRemoteModeChange(
                    ParseRole(v.GetString("role")),
                    ParseOptMode(v.GetString("cap")),
                    ParseMode(v.GetString("target")),
                    v.GetBoolean("confirmed"),
                    v.GetBoolean("seqMatch"));
                Assert.Equal(v.GetString("expected"), DecisionName(actual));
                break;
            }
            case "approveKind":
            {
                var actual = RemoteDaemonPolicy.CheckApproveKind(
                    ParseRole(v.GetString("role")),
                    ParseOptMode(v.GetString("cap")),
                    v.GetBoolean("approve"),
                    ParseKind(v.GetString("kind")),
                    ParseOptMode(v.GetString("planExecMode")),
                    ParseOptMode(v.GetString("carryMode")),
                    v.GetBoolean("sandboxRelax"),
                    v.GetBoolean("continueInBackground"),
                    v.GetBoolean("revise"),
                    v.GetBoolean("confirmed"));
                Assert.Equal(v.GetString("expected"), DecisionName(actual));
                break;
            }
            case "pairingTrace":
            {
                var s0 = new RemotePairingSlotModel(RemotePairingSlotState.Pending, 0, false, null, null, 0);
                var sFlood = RemoteDaemonPolicy.PairingHello(RemoteDaemonPolicy.PairingHello(s0, false), false);
                var sHs = RemoteDaemonPolicy.PairingHello(sFlood, true);
                var (sFail1, oFail1) = RemoteDaemonPolicy.PairingFinish(sHs, false, true, true, "d1", "dev-1");
                var (sFail2, oFail2) = RemoteDaemonPolicy.PairingFinish(sFail1, true, false, true, "d1", "dev-1");
                var (sFail3, oFail3) = RemoteDaemonPolicy.PairingFinish(sFail2, false, false, true, "d1", "dev-1");
                var (sDone, oDone) = RemoteDaemonPolicy.PairingFinish(sHs, true, true, true, "d-ok", "dev-ok");
                var (sReplaySame, oReplaySame) = RemoteDaemonPolicy.PairingFinish(sDone, true, true, true, "d-ok", "dev-new");
                var (sReplayDiff, oReplayDiff) = RemoteDaemonPolicy.PairingFinish(sDone, true, true, true, "d-other", "dev-new");
                var sConf0 = new RemotePairingSlotModel(RemotePairingSlotState.Handshaking, 0, true, null, null, 0);
                var (sAwait, oAwait) = RemoteDaemonPolicy.PairingFinish(sConf0, true, true, true, "d-c", "dev-c");
                var (sAwaitReplay, oAwaitReplay) = RemoteDaemonPolicy.PairingFinish(sAwait, true, true, true, "d-c", "dev-c");
                var (sConfDone, oConfDone) = RemoteDaemonPolicy.PairingOwnerConfirm(sAwait, true, true);
                var (sConfCancel, oConfCancel) = RemoteDaemonPolicy.PairingOwnerConfirm(sAwait, false, true);

                var (st, outcome) = v.GetString("case") switch
                {
                    "unauth-hello-flood" => (sFlood, "noop"),
                    "valid-hello" => (sHs, "handshaking"),
                    "fail-1" => (sFail1, FinishOutcomeName(oFail1)),
                    "fail-2" => (sFail2, FinishOutcomeName(oFail2)),
                    "fail-3-closed" => (sFail3, FinishOutcomeName(oFail3)),
                    "finish-ok" => (sDone, FinishOutcomeName(oDone)),
                    "finish-idempotent-replay" => (sReplaySame, FinishOutcomeName(oReplaySame)),
                    "finish-diff-digest-rejected" => (sReplayDiff, FinishOutcomeName(oReplayDiff)),
                    "confirm-await" => (sAwait, FinishOutcomeName(oAwait)),
                    "confirm-await-replay" => (sAwaitReplay, FinishOutcomeName(oAwaitReplay)),
                    "confirm-approved" => (sConfDone, FinishOutcomeName(oConfDone)),
                    "confirm-rejected" => (sConfCancel, FinishOutcomeName(oConfCancel)),
                    var c => throw new InvalidDataException("Unknown pairingTrace case: " + c)
                };
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("state").GetString(), SlotStateName(st.State));
                Assert.Equal(exp.GetProperty("failCount").GetInt32(), st.FailCount);
                Assert.Equal(exp.GetProperty("createdCount").GetInt32(), st.CreatedCount);
                Assert.Equal(exp.GetProperty("outcome").GetString(), outcome);
                break;
            }
            case "challenge":
            {
                IReadOnlyList<RemoteChallengeModel> pool0 = [new("c-1", "dev-1", 1, 100, RemoteChallengeState.Open)];
                var (pool1, ok1) = RemoteDaemonPolicy.ConsumeChallenge(pool0, "c-1", 50);
                var (_, okReplay) = RemoteDaemonPolicy.ConsumeChallenge(pool1, "c-1", 51);
                var (_, okExpired) = RemoteDaemonPolicy.ConsumeChallenge(pool0, "c-1", 100);
                var (_, okMissing) = RemoteDaemonPolicy.ConsumeChallenge(pool0, "c-9", 50);
                var actual = v.GetString("case") switch
                {
                    "first-consume" => ok1,
                    "replay-denied" => okReplay,
                    "expired-denied" => okExpired,
                    "missing-denied" => okMissing,
                    var c => throw new InvalidDataException("Unknown challenge case: " + c)
                };
                Assert.Equal(v.Get("expected").GetBoolean(), actual);
                break;
            }
            case "authorize":
            {
                var devices = v.Get("devices").EnumerateArray().Select(d => new RemoteDaemonDeviceModel(
                    d.GetProperty("deviceId").GetString()!,
                    d.GetProperty("gen").GetInt64(),
                    ParseRole(d.GetProperty("role").GetString()!),
                    ParseOptMode(d.GetProperty("maxMode").GetString()!),
                    d.GetProperty("workspaceAllowed").GetBoolean(),
                    d.GetProperty("state").GetString() == "active"
                        ? RemoteDeviceLedgerState.Active
                        : RemoteDeviceLedgerState.Revoked)).ToArray();
                var req = new RemoteDaemonAuthRequest(
                    v.GetBoolean("enabled"),
                    v.GetBoolean("storagePaused"),
                    ParseCaller(v.GetString("caller")),
                    ParseCap(v.GetString("cap")),
                    v.GetBoolean("contentRestricted"),
                    v.GetBoolean("executorRestricted"),
                    ParseMode(v.GetString("storedMode")),
                    ParseTurnState(v.GetString("turnState")),
                    new RemoteDaemonSessionModel(
                        v.GetString("sessionDeviceId"),
                        v.Get("sessionGen").GetInt64(),
                        v.GetBoolean("sessionActive")),
                    devices);
                Assert.Equal(v.GetString("expected"), DecisionName(RemoteDaemonPolicy.Authorize(req)));
                break;
            }
            case "decisionCas":
            {
                var (next, won) = RemoteDaemonPolicy.ResolveDecision(
                    ParseDecisionState(v.GetString("cur")),
                    v.GetBoolean("approve"),
                    v.GetBoolean("bindingMatch"),
                    v.GetBoolean("live"),
                    v.GetString("deviceId"),
                    v.Get("gen").GetInt64());
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("state").GetString(), DecisionStateName(next));
                Assert.Equal(exp.GetProperty("won").GetBoolean(), won);
                break;
            }
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(
            new[]
            {
                "effectiveTurnMode",
                "multiDeviceClamp",
                "localModeChange",
                "remoteModeChange",
                "approveKind",
                "pairingTrace",
                "challenge",
                "authorize",
                "decisionCas"
            },
            FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());
}
