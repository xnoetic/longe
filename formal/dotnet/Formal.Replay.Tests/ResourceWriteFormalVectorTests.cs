using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M15 #338, Shiye R-14 / R-15, Workbench R-60.
/// Exhaustive replay of Formal.ResourceWrite on ResourceWritePolicy (parallel to ResourceGrant.lean).</summary>
public sealed class ResourceWriteFormalVectorTests
{
    private const string FileName = "resource-write-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static ResourceGrantKind ParseGrantKind(string text) => text switch
    {
        "none" => ResourceGrantKind.None,
        "read_only" => ResourceGrantKind.ReadOnly,
        "write_grant" => ResourceGrantKind.WriteGrant,
        _ => throw new InvalidOperationException(text)
    };

    private static ResourceWriteGrantStatus ParseGrantStatus(string text) => text switch
    {
        "active" => ResourceWriteGrantStatus.Active,
        "revoked" => ResourceWriteGrantStatus.Revoked,
        "expired" => ResourceWriteGrantStatus.Expired,
        "stale_generation" => ResourceWriteGrantStatus.StaleGeneration,
        "wiring_void" => ResourceWriteGrantStatus.WiringVoid,
        _ => throw new InvalidOperationException(text)
    };

    private static AccessMode ParseAccessMode(string text) => text switch
    {
        "plan" => AccessMode.Plan,
        "ask" => AccessMode.Ask,
        "accept_edits" => AccessMode.AcceptEdits,
        "full" => AccessMode.Full,
        _ => throw new InvalidOperationException(text)
    };

    private static ResourceWriteOp ParseWriteOp(string text) => text switch
    {
        "update" => ResourceWriteOp.Update,
        "create" => ResourceWriteOp.Create,
        "delete" => ResourceWriteOp.Delete,
        _ => throw new InvalidOperationException(text)
    };

    private static ResourceWriteActor ParseActor(string text) => text switch
    {
        "user" => ResourceWriteActor.User,
        "agent" => ResourceWriteActor.Agent,
        "app_page" => ResourceWriteActor.AppPage,
        "executor" => ResourceWriteActor.Executor,
        _ => throw new InvalidOperationException(text)
    };

    private static ResourceWriteCardStatus ParseCardStatus(string text) => text switch
    {
        "pending" => ResourceWriteCardStatus.Pending,
        "accepted" => ResourceWriteCardStatus.Accepted,
        "applied" => ResourceWriteCardStatus.Applied,
        "rejected" => ResourceWriteCardStatus.Rejected,
        "voided" => ResourceWriteCardStatus.Voided,
        "outcome_unknown" => ResourceWriteCardStatus.OutcomeUnknown,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatCardStatus(ResourceWriteCardStatus status) => status switch
    {
        ResourceWriteCardStatus.Pending => "pending",
        ResourceWriteCardStatus.Accepted => "accepted",
        ResourceWriteCardStatus.Applied => "applied",
        ResourceWriteCardStatus.Rejected => "rejected",
        ResourceWriteCardStatus.Voided => "voided",
        ResourceWriteCardStatus.OutcomeUnknown => "outcome_unknown",
        _ => throw new InvalidOperationException(status.ToString())
    };

    private static string FormatPropose(ResourceWriteProposeVerdict v) => v switch
    {
        ResourceWriteProposeVerdict.ShowCard => "show_card",
        ResourceWriteProposeVerdict.DenyReadOnly => "deny_read_only",
        ResourceWriteProposeVerdict.DenyNoWriteGrant => "deny_no_write_grant",
        ResourceWriteProposeVerdict.DenyDelete => "deny_delete",
        ResourceWriteProposeVerdict.DenyCrossContainer => "deny_cross_container",
        ResourceWriteProposeVerdict.DenyCrossExecutor => "deny_cross_executor",
        ResourceWriteProposeVerdict.DenyBinding => "deny_binding",
        ResourceWriteProposeVerdict.DenySizeLimit => "deny_size_limit",
        ResourceWriteProposeVerdict.DenyPendingLimit => "deny_pending_limit",
        ResourceWriteProposeVerdict.DenyStaleDigest => "deny_stale_digest",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static string FormatAccept(ResourceWriteAcceptVerdict v) => v switch
    {
        ResourceWriteAcceptVerdict.IssueReceipt => "issue_receipt",
        ResourceWriteAcceptVerdict.DenyNonUser => "deny_non_user",
        ResourceWriteAcceptVerdict.DenyCardState => "deny_card_state",
        ResourceWriteAcceptVerdict.DenyGrantInvalid => "deny_grant_invalid",
        ResourceWriteAcceptVerdict.DenyDigestDrift => "deny_digest_drift",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static string FormatApply(ResourceWriteApplyVerdict v) => v switch
    {
        ResourceWriteApplyVerdict.CommitWrite => "commit_write",
        ResourceWriteApplyVerdict.DenyNotAccepted => "deny_not_accepted",
        ResourceWriteApplyVerdict.DenyReceiptSpent => "deny_receipt_spent",
        ResourceWriteApplyVerdict.DenyGrantInvalid => "deny_grant_invalid",
        ResourceWriteApplyVerdict.DenyOldDigestMismatch => "deny_old_digest_mismatch",
        ResourceWriteApplyVerdict.DenyContentMismatch => "deny_content_mismatch",
        ResourceWriteApplyVerdict.DenyDelete => "deny_delete",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static string FormatReconcile(ResourceWriteReconcileOutcome o) => o switch
    {
        ResourceWriteReconcileOutcome.ConfirmedApplied => "confirmed_applied",
        ResourceWriteReconcileOutcome.ConfirmedUnchanged => "confirmed_unchanged",
        ResourceWriteReconcileOutcome.DriftedOther => "drifted_other",
        ResourceWriteReconcileOutcome.StillUnknown => "still_unknown",
        _ => throw new InvalidOperationException(o.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "writeGrantValid":
                Assert.Equal(v.GetBoolean("expected"), ResourceWritePolicy.WriteGrantValid(
                    ParseGrantKind(v.GetString("grantKind")),
                    ParseGrantStatus(v.GetString("grantStatus"))));
                break;
            case "writeBindingsMatch":
                Assert.Equal(v.GetBoolean("expected"), ResourceWritePolicy.WriteBindingsMatch(
                    v.GetBoolean("sameSession"),
                    v.GetBoolean("sameAppIdentity"),
                    v.GetBoolean("sameAppGeneration"),
                    v.GetBoolean("sameContainer"),
                    v.GetBoolean("sameExecutor"),
                    v.GetBoolean("wiringUsable")));
                break;
            case "evaluatePropose":
                Assert.Equal(v.GetString("expected"), FormatPropose(ResourceWritePolicy.EvaluatePropose(
                    ParseGrantKind(v.GetString("grantKind")),
                    v.GetBoolean("grantActive"),
                    ParseWriteOp(v.GetString("writeOp")),
                    v.GetBoolean("sameContainer"),
                    v.GetBoolean("sameExecutor"),
                    v.GetBoolean("bindingsOk"),
                    v.GetBoolean("withinSize"),
                    v.GetBoolean("underPending"),
                    v.GetBoolean("baseDigestOk"))));
                break;
            case "evaluateAccept":
                Assert.Equal(v.GetString("expected"), FormatAccept(ResourceWritePolicy.EvaluateAccept(
                    ParseActor(v.GetString("actor")),
                    ParseAccessMode(v.GetString("mode")),
                    ParseCardStatus(v.GetString("card")),
                    v.GetBoolean("grantStillValid"),
                    v.GetBoolean("sameGeneration"),
                    v.GetBoolean("digestMatches"))));
                break;
            case "evaluateApply":
                Assert.Equal(v.GetString("expected"), FormatApply(ResourceWritePolicy.EvaluateApply(
                    ParseCardStatus(v.GetString("card")),
                    ParseWriteOp(v.GetString("writeOp")),
                    v.GetBoolean("receiptFresh"),
                    v.GetBoolean("grantStillValid"),
                    v.GetBoolean("sameGeneration"),
                    v.GetBoolean("oldDigestMatches"),
                    v.GetBoolean("appliedContentMatches"))));
                break;
            case "invalidateInFlight":
                Assert.Equal(v.GetString("expected"), FormatCardStatus(ResourceWritePolicy.InvalidateInFlight(
                    ParseCardStatus(v.GetString("card")),
                    v.GetBoolean("revoked"),
                    v.GetBoolean("generationChanged"),
                    v.GetBoolean("wiringBroken"))));
                break;
            case "reconcileUnknown":
                Assert.Equal(v.GetString("expected"), FormatReconcile(ResourceWritePolicy.ReconcileUnknown(
                    v.GetBoolean("probeSucceeded"),
                    v.GetBoolean("matchesProposed"),
                    v.GetBoolean("matchesBefore"))));
                break;
            case "isAppliedReceipt":
                Assert.Equal(v.GetBoolean("expected"), ResourceWritePolicy.IsAppliedReceipt(
                    ParseCardStatus(v.GetString("card")),
                    v.GetBoolean("modelClaimsModified")));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["evaluateAccept", "evaluateApply", "evaluatePropose", "invalidateInFlight", "isAppliedReceipt", "reconcileUnknown", "writeBindingsMatch", "writeGrantValid"],
            counts.Keys.Order());
        Assert.Equal(3 * 5, counts["writeGrantValid"]);
        Assert.Equal(64, counts["writeBindingsMatch"]);
        Assert.Equal(3 * 2 * 3 * 64, counts["evaluatePropose"]);
        Assert.Equal(4 * 4 * 6 * 8, counts["evaluateAccept"]);
        Assert.Equal(6 * 3 * 32, counts["evaluateApply"]);
        Assert.Equal(6 * 8, counts["invalidateInFlight"]);
        Assert.Equal(8, counts["reconcileUnknown"]);
        Assert.Equal(6 * 2, counts["isAppliedReceipt"]);
        Assert.Equal(2643, counts.Values.Sum());
    }
}
