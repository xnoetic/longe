using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Collaboration CR-1..CR-6 · #71. Replay of WorkOwnership Lean vectors against real decisions.</summary>
public sealed class WorkOwnershipFormalVectorTests
{
    private const string FileName = "work-ownership-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static LeaseState ParseLeaseState(string s) => s switch
    {
        "free" => LeaseState.Free,
        "held" => LeaseState.Held,
        "expired" => LeaseState.Expired,
        "released" => LeaseState.Released,
        _ => throw new InvalidOperationException(s)
    };

    private static LeaseAction ParseLeaseAction(string s) => s switch
    {
        "claim" => LeaseAction.Claim,
        "renew" => LeaseAction.Renew,
        "release" => LeaseAction.Release,
        "expire" => LeaseAction.Expire,
        "transfer" => LeaseAction.Transfer,
        _ => throw new InvalidOperationException(s)
    };

    private static WorkActor ParseActor(string s) => s switch
    {
        "exec1" => WorkActor.Exec1,
        "exec2" => WorkActor.Exec2,
        "supervisor" => WorkActor.Supervisor,
        _ => throw new InvalidOperationException(s)
    };

    private static WorkScope ParseScope(string s) => s switch
    {
        "scopeA" => WorkScope.ScopeA,
        "scopeB" => WorkScope.ScopeB,
        _ => throw new InvalidOperationException(s)
    };

    private static OpMatch ParseOpMatch(string s) => s switch
    {
        "fresh" => OpMatch.Fresh,
        "sameArgs" => OpMatch.SameArgs,
        "diffArgs" => OpMatch.DiffArgs,
        _ => throw new InvalidOperationException(s)
    };

    private static BudgetChargeState ParseChargeState(string s) => s switch
    {
        "pending" => BudgetChargeState.Pending,
        "settled" => BudgetChargeState.Settled,
        "released_proven_absent" => BudgetChargeState.ReleasedProvenAbsent,
        "unknown_awaiting_human" => BudgetChargeState.UnknownAwaitingHuman,
        "assumed_by_human" => BudgetChargeState.AssumedByHuman,
        _ => throw new InvalidOperationException(s)
    };

    private static BudgetAction ParseBudgetAction(string s) => s switch
    {
        "settle_actual" => BudgetAction.SettleActual,
        "release_absent" => BudgetAction.ReleaseAbsent,
        "mark_unknown" => BudgetAction.MarkUnknown,
        "human_assume" => BudgetAction.HumanAssume,
        "auto_release_attempt" => BudgetAction.AutoReleaseAttempt,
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
            case "stepLease":
                var holderText = v.GetNullableString("holder");
                var step = WorkOwnershipDecisions.StepLease(
                    ParseLeaseState(v.GetString("state")),
                    v.GetInt64("epoch"),
                    holderText == null ? null : ParseActor(holderText),
                    ParseActor(v.GetString("reqActor")),
                    v.GetInt64("reqEpoch"),
                    ParseLeaseAction(v.GetString("action")),
                    v.GetBoolean("humanTakeover"));
                var actualHolder = step.Holder == null ? "none" : step.Holder.Value.ToString().ToLowerInvariant();
                var actualLease = $"{(step.Accepted ? "true" : "false")}/{step.State.ToString().ToLowerInvariant()}/{step.Epoch}/{actualHolder}";
                Assert.Equal(v.GetString("expected"), actualLease);
                break;
            case "evaluateLeaseWrite":
                var writeOutcome = WorkOwnershipDecisions.EvaluateLeaseWrite(
                    ParseLeaseState(v.GetString("state")),
                    v.GetInt64("currentEpoch"),
                    v.GetInt64("reqEpoch"),
                    v.GetBoolean("holderMatches"),
                    v.GetBoolean("hasPendingUnknown"),
                    ParseOpMatch(v.GetString("opMatch")),
                    v.GetBoolean("actorCanWrite"));
                Assert.Equal(v.GetString("expected"), Snake(writeOutcome.ToString()));
                break;
            case "canAccessScope":
                Assert.Equal(v.GetBoolean("expected"), WorkOwnershipDecisions.CanAccessScope(
                    ParseScope(v.GetString("heldScope")),
                    ParseLeaseState(v.GetString("heldState")),
                    ParseScope(v.GetString("targetScope"))));
                break;
            case "evaluateHandoff":
                var handoff = WorkOwnershipDecisions.EvaluateHandoff(
                    v.GetBoolean("taskTerminal"),
                    v.GetBoolean("isNewRequest"),
                    v.GetBoolean("hasValidCheckpoint"),
                    v.GetBoolean("hasFreshGrant"),
                    v.GetBoolean("roleCanExecute"));
                Assert.Equal(v.GetString("expected"), Snake(handoff.ToString()));
                break;
            case "atomicReserve":
                var res = CrossRoleBudgetDecisions.AtomicReserve(
                    v.GetInt64("reqLeft"),
                    v.GetInt64("tokenLeft"),
                    v.GetInt64("reqTokens"),
                    v.GetBoolean("roleOk"),
                    v.GetBoolean("watchdogOk"),
                    v.GetBoolean("paused"),
                    v.GetBoolean("validAttempt"));
                Assert.Equal(v.GetString("expected"), $"{Snake(res.Outcome.ToString())}/{res.RemRequests}/{res.RemTokens}");
                break;
            case "stepCharge":
                var cs = CrossRoleBudgetDecisions.StepCharge(
                    ParseChargeState(v.GetString("state")),
                    ParseBudgetAction(v.GetString("action")),
                    v.GetBoolean("withinReserve"),
                    v.GetBoolean("receiptMatches"),
                    v.GetBoolean("humanConfirmed"));
                Assert.Equal(v.GetString("expected"), Snake(cs.ToString()));
                break;
            case "isUnsettled":
                Assert.Equal(v.GetBoolean("expected"),
                    CrossRoleBudgetDecisions.IsUnsettled(ParseChargeState(v.GetString("state"))));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }
}
