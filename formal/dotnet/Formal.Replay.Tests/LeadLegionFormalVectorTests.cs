using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Collaboration CR-30..CR-38 · #232 · #233. Replay of LeadLegion Lean vectors against real decisions.</summary>
public sealed class LeadLegionFormalVectorTests
{
    private const string FileName = "lead-legion-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static LeadTool ParseLeadTool(string s) => s switch
    {
        "decompose" => LeadTool.Decompose,
        "dispatch" => LeadTool.Dispatch,
        "read_child_status" => LeadTool.ReadChildStatus,
        "follow_up" => LeadTool.FollowUp,
        "summarize" => LeadTool.Summarize,
        "write_file" => LeadTool.WriteFile,
        "edit_file" => LeadTool.EditFile,
        "run_command" => LeadTool.RunCommand,
        "git_push" => LeadTool.GitPush,
        _ => throw new InvalidOperationException(s)
    };

    private static AccessMode ParseAccessTier(string s) => s switch
    {
        "plan" => AccessMode.Plan,
        "ask" => AccessMode.Ask,
        "acceptEdits" => AccessMode.AcceptEdits,
        "full" => AccessMode.Full,
        _ => throw new InvalidOperationException(s)
    };

    private static string FormatAccessTier(AccessMode m) => m switch
    {
        AccessMode.Plan => "plan",
        AccessMode.Ask => "ask",
        AccessMode.AcceptEdits => "acceptEdits",
        AccessMode.Full => "full",
        _ => throw new InvalidOperationException(m.ToString())
    };

    private static LeadChildState ParseChildState(string s) => s switch
    {
        "starting" => LeadChildState.Starting,
        "working" => LeadChildState.Working,
        "needs_you" => LeadChildState.NeedsYou,
        "done" => LeadChildState.Done,
        "idle" => LeadChildState.Idle,
        "error" => LeadChildState.Error,
        "stopped" => LeadChildState.Stopped,
        "missing" => LeadChildState.Missing,
        "cascade_cancelled" => LeadChildState.CascadeCancelled,
        "stale_upstream" => LeadChildState.StaleUpstream,
        _ => throw new InvalidOperationException(s)
    };

    private static LeadCascadeTrigger ParseTrigger(string s) => s switch
    {
        "lead_stop" => LeadCascadeTrigger.LeadStop,
        "budget_exhausted" => LeadCascadeTrigger.BudgetExhausted,
        "watchdog_halt" => LeadCascadeTrigger.WatchdogHalt,
        _ => throw new InvalidOperationException(s)
    };

    private static LegionFormation ParseFormation(string s) => s switch
    {
        "relay" => LegionFormation.Relay,
        "pincer" => LegionFormation.Pincer,
        "race" => LegionFormation.Race,
        "cover" => LegionFormation.Cover,
        _ => throw new InvalidOperationException(s)
    };

    private static LegionRole ParseRole(string s) => s switch
    {
        "cmd" => LegionRole.Cmd,
        "eng" => LegionRole.Eng,
        "rev" => LegionRole.Rev,
        "sco" => LegionRole.Sco,
        "blind_tester" => LegionRole.BlindTester,
        _ => throw new InvalidOperationException(s)
    };

    private static LegionArtifact ParseArtifact(string s) => s switch
    {
        "candidate_code" => LegionArtifact.CandidateCode,
        "diff" => LegionArtifact.Diff,
        "acceptance_criteria" => LegionArtifact.AcceptanceCriteria,
        "executor_history" => LegionArtifact.ExecutorHistory,
        "executor_justification" => LegionArtifact.ExecutorJustification,
        _ => throw new InvalidOperationException(s)
    };

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "leadToolAllowed":
                Assert.Equal(v.GetBoolean("expected"),
                    LeadLegionDecisions.LeadToolAllowed(ParseLeadTool(v.GetString("tool"))));
                break;
            case "parallelWriteAllowed":
                Assert.Equal(v.GetBoolean("expected"),
                    LeadLegionDecisions.ParallelWriteAllowed(
                        v.GetInt64("concurrentWriters"),
                        v.GetBoolean("hasIsolatedWorktree"),
                        v.GetBoolean("hasDisjointLease")));
                break;
            case "evaluateDispatch":
                var verdict = LeadLegionDecisions.EvaluateDispatch(
                    v.GetBoolean("isLead"),
                    ParseAccessTier(v.GetString("ceiling")),
                    ParseAccessTier(v.GetString("requested")),
                    v.GetBoolean("destAuthorized"),
                    v.GetBoolean("hasVisibleBrief"),
                    v.GetBoolean("isWrite"),
                    v.GetInt64("concurrentWriters"),
                    v.GetBoolean("hasIsolatedWorktree"),
                    v.GetBoolean("hasDisjointLease"));
                var actualDispatch = verdict.Kind == DispatchVerdictKind.Allow
                    ? "allow:" + FormatAccessTier(verdict.EffectiveMode!.Value)
                    : Snake(verdict.Kind.ToString());
                Assert.Equal(v.GetString("expected"), actualDispatch);
                break;
            case "cascadeChild":
                var casc = LeadLegionDecisions.CascadeChild(
                    ParseTrigger(v.GetString("trigger")),
                    ParseChildState(v.GetString("state")),
                    v.GetBoolean("hasPendingNeedsYou"));
                var actualCasc = $"{Snake(casc.State.ToString())}:{(casc.HasPendingNeedsYou ? "true" : "false")}";
                Assert.Equal(v.GetString("expected"), actualCasc);
                break;
            case "evaluateRaceStart":
                var race = LeadLegionDecisions.EvaluateRaceStart(
                    ParseFormation(v.GetString("formation")),
                    v.GetInt64("lanes"),
                    v.GetInt64("perLaneBudget"),
                    v.GetInt64("availableBudget"),
                    v.GetBoolean("confirmedOrders"));
                var actualRace = race.Kind == RaceStartVerdictKind.Allow
                    ? $"allow:{race.ReservedBudget}"
                    : Snake(race.Kind.ToString());
                Assert.Equal(v.GetString("expected"), actualRace);
                break;
            case "evaluateDependencyDispatch":
                var dep = LeadLegionDecisions.EvaluateDependencyDispatch(
                    v.GetBoolean("hasDependencies"),
                    v.GetBoolean("allUpstreamsExist"),
                    v.GetBoolean("hasCycle"),
                    v.GetBoolean("allUpstreamsDoneVerified"));
                Assert.Equal(v.GetString("expected"), Snake(dep.ToString()));
                break;
            case "invalidateDownstream":
                var inv = LeadLegionDecisions.InvalidateDownstream(
                    v.GetBoolean("dependsOnReworkedUpstream"),
                    ParseChildState(v.GetString("state")));
                Assert.Equal(v.GetString("expected"), Snake(inv.ToString()));
                break;
            case "evaluateGateDiff":
                var gate = LeadLegionDecisions.EvaluateGateDiff(
                    v.GetBoolean("touchedGateScript"),
                    v.GetBoolean("touchedTestExpectation"),
                    v.GetBoolean("touchedStandingOrders"),
                    v.GetBoolean("hostExitZero"),
                    v.GetBoolean("modelClaimedPass"));
                Assert.Equal(v.GetString("expected"), Snake(gate.ToString()));
                break;
            case "evaluateVersionBoundVerify":
                var vb = LeadLegionDecisions.EvaluateVersionBoundVerify(
                    v.GetBoolean("touchedGateScript"),
                    v.GetBoolean("touchedTestExpectation"),
                    v.GetBoolean("touchedStandingOrders"),
                    v.GetBoolean("candidateShaMatches"),
                    v.GetBoolean("upstreamVersionsMatch"),
                    v.GetBoolean("hostExitZero"),
                    v.GetBoolean("modelClaimedPass"));
                Assert.Equal(v.GetString("expected"), Snake(vb.ToString()));
                break;
            case "evaluateRemotePush":
                var push = LeadLegionDecisions.EvaluateRemotePush(
                    v.GetBoolean("autoExecActive"),
                    v.GetBoolean("isRemoteTarget"),
                    v.GetBoolean("targetIsProtected"));
                Assert.Equal(v.GetString("expected"), Snake(push.ToString()));
                break;
            case "legionRoleCanRead":
                Assert.Equal(v.GetBoolean("expected"),
                    LeadLegionDecisions.LegionRoleCanRead(
                        ParseRole(v.GetString("role")),
                        ParseArtifact(v.GetString("artifact"))));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }
}
