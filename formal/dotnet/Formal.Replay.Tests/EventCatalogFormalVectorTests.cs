using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// Host R-100, R-101 · D-122 · #381. Replays all Formal.EventCatalog vectors against Longe.Core.EventCatalogDecisions.
public sealed class EventCatalogFormalVectorTests
{
    private const string FileName = "event-catalog-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string OutcomeName(ProposalValidationOutcome o) => o switch
    {
        ProposalValidationOutcome.Accepted => "accepted",
        ProposalValidationOutcome.RejectedInvalid => "rejected_invalid",
        ProposalValidationOutcome.RejectedDuplicate => "rejected_duplicate",
        ProposalValidationOutcome.RejectedLoopLimitWithAlert => "rejected_loop_limit_with_alert",
        _ => throw new InvalidOperationException(),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "canDeliver":
            {
                var kinds = v.Get("consentedKinds").EnumerateArray()
                    .Select(e => EventCatalogDecisions.NameToKind[e.GetString()!])
                    .ToHashSet();
                var excl = v.Get("excludedProjects").EnumerateArray()
                    .Select(e => e.GetInt32().ToString())
                    .ToHashSet(StringComparer.Ordinal);
                var consent = new EventConsentModel(
                    v.GetBoolean("appActive"), v.GetBoolean("revoked"), v.GetBoolean("needsReconfirm"), kinds, excl);
                var pidEl = v.Get("projectId");
                var pid = pidEl.ValueKind == JsonValueKind.Null ? null : pidEl.GetInt32().ToString();
                var kind = EventCatalogDecisions.NameToKind[v.GetString("kind")];
                Assert.Equal(v.GetBoolean("expected"), EventCatalogDecisions.CanDeliver(consent, kind, pid, v.GetBoolean("isIncognito")));
                break;
            }
            case "acceptEventId":
            {
                var seen = v.Get("seenIds").EnumerateArray().Select(e => e.GetInt64()).ToHashSet();
                Assert.Equal(v.GetBoolean("expected"), EventCatalogDecisions.AcceptEventId(seen, v.GetInt64("eventId")));
                break;
            }
            case "validateProposal":
            {
                var p = new ProposalCandidateModel(
                    v.GetBoolean("hasIdentityKey"), v.GetInt32("titleLen"), v.GetInt32("evidenceCount"),
                    v.GetBoolean("allPointersAuthorized"), v.GetInt32("draftLen"), v.GetInt32("consequenceLen"),
                    v.GetInt32("expiryDays"), v.GetBoolean("validDestination"), v.GetBoolean("alreadyRejectedSameKey"),
                    v.GetInt32("originRound"));
                Assert.Equal(v.GetString("expected"), OutcomeName(EventCatalogDecisions.ValidateProposal(p)));
                break;
            }
            case "recordRejection":
            {
                var next = EventCatalogDecisions.RecordRejection(new(v.GetInt32("consecutiveRejects"), v.GetBoolean("muted")));
                Assert.Equal(v.GetString("expected"), $"{next.ConsecutiveRejects}/{(next.Muted ? "true" : "false")}");
                break;
            }
            default:
                throw new InvalidOperationException("unknown op: " + op);
        }
    }
}
