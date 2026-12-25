using Formal.Vectors;
using Longe.Agent.Core.Team;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// M13 Team R-1..R-5, R-7, R-8, R-10, R-11, R-12, D-104 Candidate A (#242).
/// Exhaustive replay of all 412 Lean vectors in <c>team-host-vectors.json</c>
/// against <see cref="TeamHostPolicy"/>.
/// </summary>
public sealed class TeamHostFormalVectorTests
{
    private const string FileName = "team-host-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static TeamLocalAction ParseAction(string s) => s switch
    {
        "save_draft" => TeamLocalAction.SaveDraft,
        "local_chat_turn" => TeamLocalAction.LocalChatTurn,
        "select_snippet" => TeamLocalAction.SelectSnippet,
        "preview_draft" => TeamLocalAction.PreviewDraft,
        "discard_draft" => TeamLocalAction.DiscardDraft,
        "explicit_submit" => TeamLocalAction.ExplicitSubmit,
        "public_mention_submit" => TeamLocalAction.PublicMentionSubmit,
        "agent_auto_submit" => TeamLocalAction.AgentAutoSubmit,
        _ => throw new InvalidOperationException($"Unknown action: {s}")
    };

    private static TeamActorKind ParseActor(string s) => s switch
    {
        "member" => TeamActorKind.Member,
        "organizer" => TeamActorKind.Organizer,
        "team_agent" => TeamActorKind.TeamAgent,
        _ => throw new InvalidOperationException($"Unknown actor: {s}")
    };

    private static string FormatDraftDecision(TeamDraftDecision d) => d switch
    {
        TeamDraftDecision.StayLocal => "stay_local",
        TeamDraftDecision.PrivateDisabled => "private_disabled",
        TeamDraftDecision.OutboundExplicitSubmit => "outbound_explicit_submit",
        TeamDraftDecision.OutboundPublicMention => "outbound_public_mention",
        TeamDraftDecision.DenyAgentSubmit => "deny_agent_submit",
        _ => throw new InvalidOperationException(d.ToString())
    };

    private static TeamRefOrigin ParseOrigin(string s) => s switch
    {
        "host_object" => TeamRefOrigin.HostObject,
        "local_file" => TeamRefOrigin.LocalFile,
        "local_session" => TeamRefOrigin.LocalSession,
        "local_memory" => TeamRefOrigin.LocalMemory,
        "local_unknown" => TeamRefOrigin.LocalUnknown,
        _ => throw new InvalidOperationException($"Unknown origin: {s}")
    };

    private static TeamMaterialization ParseMat(string s) => s switch
    {
        "unmaterialized" => TeamMaterialization.Unmaterialized,
        "materialized_sanitized" => TeamMaterialization.MaterializedSanitized,
        "materialized_unsanitized" => TeamMaterialization.MaterializedUnsanitized,
        _ => throw new InvalidOperationException($"Unknown materialization: {s}")
    };

    private static string FormatRefDecision(TeamSubmitRefDecision d) => d switch
    {
        TeamSubmitRefDecision.AllowHostRef => "allow_host_ref",
        TeamSubmitRefDecision.AllowExcerptMemberLabeled => "allow_excerpt_member_labeled",
        TeamSubmitRefDecision.RejectUnmaterialized => "reject_unmaterialized",
        TeamSubmitRefDecision.RejectUnsanitizedMetadata => "reject_unsanitized_metadata",
        _ => throw new InvalidOperationException(d.ToString())
    };

    private static TeamMemberStatus ParseStatus(string s) => s switch
    {
        "active" => TeamMemberStatus.Active,
        "revoked" => TeamMemberStatus.Revoked,
        "unknown" => TeamMemberStatus.Unknown,
        _ => throw new InvalidOperationException($"Unknown status: {s}")
    };

    private static TeamHostOp ParseOp(string s) => s switch
    {
        "read_feed" => TeamHostOp.ReadFeed,
        "read_object" => TeamHostOp.ReadObject,
        "submit_message" => TeamHostOp.SubmitMessage,
        "revise_slot" => TeamHostOp.ReviseSlot,
        "manage_policy" => TeamHostOp.ManagePolicy,
        "issue_invite" => TeamHostOp.IssueInvite,
        "revoke_member" => TeamHostOp.RevokeMember,
        _ => throw new InvalidOperationException($"Unknown teamOp: {s}")
    };

    private static string FormatAuth(TeamAuthDecision d) => d switch
    {
        TeamAuthDecision.Allow => "allow",
        TeamAuthDecision.DenyUnauthorized => "deny_unauthorized",
        TeamAuthDecision.DenyForbidden => "deny_forbidden",
        _ => throw new InvalidOperationException(d.ToString())
    };

    private static TeamHostCommand ParseCommand(string s) => s switch
    {
        "redeem_invite" => TeamHostCommand.RedeemInvite,
        "serve_feed" => TeamHostCommand.ServeFeed,
        "serve_object" => TeamHostCommand.ServeObject,
        "accept_submit" => TeamHostCommand.AcceptSubmit,
        "accept_revise" => TeamHostCommand.AcceptRevise,
        "update_policy" => TeamHostCommand.UpdatePolicy,
        "manage_members" => TeamHostCommand.ManageMembers,
        "read_member_thread" => TeamHostCommand.ReadMemberThread,
        "read_member_file" => TeamHostCommand.ReadMemberFile,
        "invoke_member_tool" => TeamHostCommand.InvokeMemberTool,
        "trigger_member_turn" => TeamHostCommand.TriggerMemberTurn,
        "pull_member_memory" => TeamHostCommand.PullMemberMemory,
        "connect_member_port" => TeamHostCommand.ConnectMemberPort,
        _ => throw new InvalidOperationException($"Unknown command: {s}")
    };

    private static string FormatProtocol(TeamProtocolDecision d) => d switch
    {
        TeamProtocolDecision.AllowMemberInitiated => "allow_member_initiated",
        TeamProtocolDecision.DenyReverseCall => "deny_reverse_call",
        _ => throw new InvalidOperationException(d.ToString())
    };

    private static TeamInviteState ParseInviteState(string s) => s switch
    {
        "unused" => TeamInviteState.Unused,
        "redeemed" => TeamInviteState.Redeemed,
        "expired" => TeamInviteState.Expired,
        "unknown" => TeamInviteState.Unknown,
        _ => throw new InvalidOperationException($"Unknown invite state: {s}")
    };

    private static string FormatInviteState(TeamInviteState s) => s switch
    {
        TeamInviteState.Unused => "unused",
        TeamInviteState.Redeemed => "redeemed",
        TeamInviteState.Expired => "expired",
        TeamInviteState.Unknown => "unknown",
        _ => throw new InvalidOperationException(s.ToString())
    };

    private static string FormatInviteDecision(TeamInviteDecision d) => d switch
    {
        TeamInviteDecision.IssuedToken => "issued_token",
        TeamInviteDecision.RejectBadCode => "reject_bad_code",
        TeamInviteDecision.RejectExpired => "reject_expired",
        TeamInviteDecision.RejectReused => "reject_reused",
        TeamInviteDecision.RejectRateLimited => "reject_rate_limited",
        TeamInviteDecision.RejectLockedOut => "reject_locked_out",
        _ => throw new InvalidOperationException(d.ToString())
    };

    private static string FormatCas(TeamCasDecision d) => d switch
    {
        TeamCasDecision.Accepted => "accepted",
        TeamCasDecision.Conflict => "conflict",
        TeamCasDecision.ForbiddenOtherAuthor => "forbidden_other_author",
        _ => throw new InvalidOperationException(d.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "action_gate":
                var actionResult = TeamHostPolicy.CheckAction(
                    ParseAction(v.GetString("action")),
                    ParseActor(v.GetString("actor")),
                    v.GetBoolean("hasLocalModel"),
                    v.GetBoolean("humanConfirmed"));
                Assert.Equal(v.GetString("expected"), FormatDraftDecision(actionResult));
                break;

            case "reference_gate":
                var refResult = TeamHostPolicy.CheckReference(
                    ParseOrigin(v.GetString("origin")),
                    ParseMat(v.GetString("materialization")));
                Assert.Equal(v.GetString("expected"), FormatRefDecision(refResult));
                break;

            case "member_access":
                var authResult = TeamHostPolicy.CheckMemberAccess(
                    ParseStatus(v.GetString("status")),
                    v.GetBoolean("tokenHashMatches"),
                    v.GetInt64("tokenGen"),
                    v.GetInt64("currentGen"),
                    ParseActor(v.GetString("actor")),
                    ParseOp(v.GetString("teamOp")));
                Assert.Equal(v.GetString("expected"), FormatAuth(authResult));
                break;

            case "protocol_command":
                var protoResult = TeamHostPolicy.CheckProtocolCommand(
                    ParseCommand(v.GetString("command")));
                Assert.Equal(v.GetString("expected"), FormatProtocol(protoResult));
                break;

            case "event_trigger":
                var triggerResult = TeamHostPolicy.CheckTeamEventTriggersLocalTurn(
                    v.GetBoolean("isTeamEvent"),
                    v.GetBoolean("hasPromptInjection"),
                    v.GetBoolean("isManualLocalClick"));
                Assert.Equal(v.GetBoolean("expected"), triggerResult);
                break;

            case "invite_redeem":
                var (invDec, nextState) = TeamHostPolicy.CheckInviteRedeem(
                    ParseInviteState(v.GetString("state")),
                    v.GetBoolean("rateLimited"),
                    v.GetBoolean("lockedOut"));
                Assert.Equal(v.GetString("expected"), $"{FormatInviteDecision(invDec)}:{FormatInviteState(nextState)}");
                break;

            case "slot_revision":
                var (casDec, nextVer) = TeamHostPolicy.CheckSlotRevision(
                    v.GetInt64("expectedVersion"),
                    v.GetInt64("currentVersion"),
                    v.GetBoolean("isSameAuthor"),
                    v.GetBoolean("allowOtherRevision"));
                Assert.Equal(v.GetString("expected"), $"{FormatCas(casDec)}:{nextVer}");
                break;

            default:
                throw new InvalidOperationException($"Unknown team-host op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(412, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["action_gate", "event_trigger", "invite_redeem", "member_access", "protocol_command", "reference_gate", "slot_revision"],
            counts.Keys.Order());
        Assert.Equal(96, counts["action_gate"]);
        Assert.Equal(15, counts["reference_gate"]);
        Assert.Equal(252, counts["member_access"]);
        Assert.Equal(13, counts["protocol_command"]);
        Assert.Equal(8, counts["event_trigger"]);
        Assert.Equal(16, counts["invite_redeem"]);
        Assert.Equal(12, counts["slot_revision"]);
    }
}
