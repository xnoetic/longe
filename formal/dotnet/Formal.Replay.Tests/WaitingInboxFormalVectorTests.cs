using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// Host R-98 · D-122 · #379. Replays all Formal.WaitingInbox vectors against Longe.Core.WaitingInboxDecisions.
public sealed class WaitingInboxFormalVectorTests
{
    private const string FileName = "waiting-inbox-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static WaitingInboxCaller ParseCaller(string s) => s switch
    {
        "trusted_ui" => WaitingInboxCaller.TrustedUi,
        "desktop_quit" => WaitingInboxCaller.DesktopQuit,
        "sandbox_app" => WaitingInboxCaller.SandboxApp,
        "workbench_page" => WaitingInboxCaller.WorkbenchPage,
        "remote_tunnel" => WaitingInboxCaller.RemoteTunnel,
        _ => throw new InvalidOperationException("unknown caller: " + s),
    };

    private static WaitingItemKind ParseKind(string s) => s switch
    {
        "session_question" => WaitingItemKind.SessionQuestion,
        "session_approval" => WaitingItemKind.SessionApproval,
        "resource_write_diff" => WaitingItemKind.ResourceWriteDiff,
        "session_expired" => WaitingItemKind.SessionExpired,
        "board_anomaly" => WaitingItemKind.BoardAnomaly,
        "board_review_group" => WaitingItemKind.BoardReviewGroup,
        "board_overdue_ask" => WaitingItemKind.BoardOverdueAsk,
        "app_pending_op" => WaitingItemKind.AppPendingOp,
        "wiring_reconfirm" => WaitingItemKind.WiringReconfirm,
        "publish_unknown" => WaitingItemKind.PublishUnknown,
        "app_proposal" => WaitingItemKind.AppProposal,
        "proposal_loop_alert" => WaitingItemKind.ProposalLoopAlert,
        _ => throw new InvalidOperationException("unknown kind: " + s),
    };

    private static long? OptLong(FormalVector v, string key)
    {
        var el = v.Get(key);
        return el.ValueKind == JsonValueKind.Null ? null : el.GetInt64();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "canRead":
                Assert.Equal(v.GetBoolean("expected"), WaitingInboxDecisions.CanRead(ParseCaller(v.GetString("caller"))));
                break;
            case "includeRawItem":
                Assert.Equal(v.GetBoolean("expected"),
                    WaitingInboxDecisions.IncludeRawItem(ParseKind(v.GetString("kind")), v.GetBoolean("hasMatchingSessionWait")));
                break;
            case "rankBefore":
                var a = new WaitingInboxDecisions.RawRankItem(
                    v.GetInt32("aId"), WaitingItemKind.SessionApproval, false,
                    OptLong(v, "aExpiresAt"),
                    v.GetInt64("aWaitingSince"), v.GetBoolean("aUnansweredAsk"), false);
                var b = new WaitingInboxDecisions.RawRankItem(
                    v.GetInt32("bId"), WaitingItemKind.SessionApproval, false,
                    OptLong(v, "bExpiresAt"),
                    v.GetInt64("bWaitingSince"), v.GetBoolean("bUnansweredAsk"), false);
                Assert.Equal(v.GetBoolean("expected"), WaitingInboxDecisions.RankBefore(a, b));
                break;
            case "reviewSummaryCount":
                var actual = WaitingInboxDecisions.ReviewSummaryCount(v.GetInt32("count"));
                var expRaw = v.Get("expected");
                if (expRaw.ValueKind == JsonValueKind.Null) Assert.Null(actual);
                else Assert.Equal(expRaw.GetInt32(), actual);
                break;
            default:
                throw new InvalidOperationException("unknown op: " + op);
        }
    }
}
