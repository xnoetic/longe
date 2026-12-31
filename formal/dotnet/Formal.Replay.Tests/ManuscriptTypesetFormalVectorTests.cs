using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M15-11 (#339 Part 2), Host R-94, Shiye R-21 / R-22, Workbench R-65.
/// Exhaustive replay of <c>Formal.ManuscriptTypeset</c> (328 vectors) against the real C#
/// decision core <see cref="ManuscriptTypesetPolicy"/>.</summary>
public sealed class ManuscriptTypesetFormalVectorTests
{
    private const string FileName = "manuscript-typeset-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static TypesetActionKind ParseAction(string s) => s switch
    {
        "typeset" => TypesetActionKind.Typeset,
        "publish" => TypesetActionKind.Publish,
        _ => throw new InvalidOperationException(s)
    };

    private static TypesetInitiator ParseInitiator(string s) => s switch
    {
        "user" => TypesetInitiator.User,
        "agent" => TypesetInitiator.Agent,
        _ => throw new InvalidOperationException(s)
    };

    private static TypesetStagedFileKind ParseFileKind(string s) => s switch
    {
        "regular_in_private_dir" => TypesetStagedFileKind.RegularInPrivateDir,
        "outside_private_dir" => TypesetStagedFileKind.OutsidePrivateDir,
        "path_traversal" => TypesetStagedFileKind.PathTraversal,
        "symlink" => TypesetStagedFileKind.Symlink,
        "hardlink" => TypesetStagedFileKind.Hardlink,
        "special_or_missing" => TypesetStagedFileKind.SpecialOrMissing,
        _ => throw new InvalidOperationException(s)
    };

    private static string FormatFileVerdict(TypesetStagedFileVerdict v) => v switch
    {
        TypesetStagedFileVerdict.AdmitFile => "admit_file",
        TypesetStagedFileVerdict.RejectOutside => "reject_outside",
        TypesetStagedFileVerdict.RejectTraversal => "reject_traversal",
        TypesetStagedFileVerdict.RejectSymlink => "reject_symlink",
        TypesetStagedFileVerdict.RejectHardlink => "reject_hardlink",
        TypesetStagedFileVerdict.RejectMissing => "reject_missing",
        TypesetStagedFileVerdict.RejectDigestMismatch => "reject_digest_mismatch",
        TypesetStagedFileVerdict.RejectSizeLimit => "reject_size_limit",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static string FormatVerdict(TypesetVerdict v) => v switch
    {
        TypesetVerdict.Allow => "allow",
        TypesetVerdict.DenyPublishNotAllowed => "deny_publish_not_allowed",
        TypesetVerdict.DenyAppInactive => "deny_app_inactive",
        TypesetVerdict.DenyAccountNotSignedIn => "deny_account_not_signed_in",
        TypesetVerdict.DenyAccountSlotNotConsented => "deny_account_slot_not_consented",
        TypesetVerdict.DenyConsentMissingOrMismatch => "deny_consent_missing_or_mismatch",
        TypesetVerdict.DenyAgentWriteGrantMissing => "deny_agent_write_grant_missing",
        TypesetVerdict.DenyTurnLimitExceeded => "deny_turn_limit_exceeded",
        TypesetVerdict.DenyRateLimited => "deny_rate_limited",
        TypesetVerdict.DenyFileInvalid => "deny_file_invalid",
        TypesetVerdict.DenyDigestMismatch => "deny_digest_mismatch",
        TypesetVerdict.DenySizeLimit => "deny_size_limit",
        _ => throw new InvalidOperationException(v.ToString())
    };

    private static TypesetConsentRecord? ParseConsent(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Null) return null;
        return new TypesetConsentRecord(
            new TypesetConsentBinding(
                el.GetProperty("manuscriptId").GetInt32().ToString(),
                el.GetProperty("destinationId").GetInt32().ToString(),
                el.GetProperty("accountId").GetInt32().ToString()),
            el.GetProperty("revoked").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "consentMatches":
            {
                var consent = ParseConsent(v.Get("consent"));
                var target = new TypesetConsentBinding(
                    v.GetInt32("targetManuscriptId").ToString(),
                    v.GetInt32("targetDestinationId").ToString(),
                    v.GetInt32("targetAccountId").ToString());
                var actual = ManuscriptTypesetPolicy.ConsentMatches(consent, target);
                Assert.Equal(v.Expected.GetBoolean(), actual);
                break;
            }
            case "validateStagedFile":
            {
                var actual = ManuscriptTypesetPolicy.ValidateStagedFile(
                    ParseFileKind(v.GetString("fileKind")),
                    v.GetBoolean("digestMatches"),
                    v.GetBoolean("withinSize"));
                Assert.Equal(v.Expected.GetString(), FormatFileVerdict(actual));
                break;
            }
            case "resultFreshness":
            {
                var actual = ManuscriptTypesetPolicy.ResultFreshness(v.GetBoolean("digestMatches"));
                Assert.Equal(v.Expected.GetString(), actual == TypesetStaleStatus.Fresh ? "fresh" : "stale");
                break;
            }
            case "admitAction":
            {
                var consent = ParseConsent(v.Get("consent"));
                var target = new TypesetConsentBinding(
                    v.GetInt32("targetManuscriptId").ToString(),
                    v.GetInt32("targetDestinationId").ToString(),
                    v.GetInt32("targetAccountId").ToString());
                var verdict = ManuscriptTypesetPolicy.AdmitAction(
                    ParseAction(v.GetString("action")),
                    ParseInitiator(v.GetString("initiator")),
                    v.GetBoolean("appActive"),
                    v.GetBoolean("accountSignedIn"),
                    v.GetBoolean("accountSlotConsented"),
                    consent,
                    target,
                    v.GetBoolean("agentHasWriteGrant"),
                    v.GetInt32("turnTypesetCount"),
                    v.GetBoolean("withinRateLimit"),
                    ParseFileKind(v.GetString("fileKind")),
                    v.GetBoolean("fileDigestMatches"),
                    v.GetBoolean("fileWithinSize"));
                var sent = ManuscriptTypesetPolicy.OutboundRequestsSent(verdict);
                Assert.Equal(v.Expected.GetProperty("verdict").GetString(), FormatVerdict(verdict));
                Assert.Equal(v.Expected.GetProperty("outboundSent").GetBoolean(), sent);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown op: {op}");
        }
    }
}
