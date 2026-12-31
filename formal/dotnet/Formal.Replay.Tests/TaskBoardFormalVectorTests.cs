using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Collaboration CR-24..CR-28 · #234. Replay of TaskBoard Lean vectors against TaskBoardDecisions.</summary>
public sealed class TaskBoardFormalVectorTests
{
    private const string FileName = "taskboard-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static TaskBoardColumn ParseColumn(string s) => s switch
    {
        "todo" => TaskBoardColumn.Todo,
        "doing" => TaskBoardColumn.Doing,
        "review" => TaskBoardColumn.Review,
        "done" => TaskBoardColumn.Done,
        _ => throw new InvalidOperationException(s)
    };

    private static TaskBoardTurnEnd ParseTurnEnd(string s) => s switch
    {
        "completed" => TaskBoardTurnEnd.Completed,
        "failed" => TaskBoardTurnEnd.Failed,
        "stopped" => TaskBoardTurnEnd.Stopped,
        "interrupted" => TaskBoardTurnEnd.Interrupted,
        "declined" => TaskBoardTurnEnd.Declined,
        "step_limit" => TaskBoardTurnEnd.StepLimit,
        "budget_limit" => TaskBoardTurnEnd.BudgetLimit,
        _ => throw new InvalidOperationException(s)
    };

    private static TaskBoardOp ParseOp(string s)
    {
        if (s == "start_dispatch") return new(TaskBoardOpKind.StartDispatch);
        if (s == "confirm_started") return new(TaskBoardOpKind.ConfirmStarted);
        if (s == "abort_start_failed") return new(TaskBoardOpKind.AbortStartFailed);
        if (s == "debounce_tick") return new(TaskBoardOpKind.DebounceTick);
        if (s == "set_blocked") return new(TaskBoardOpKind.SetBlocked);
        if (s == "clear_blocked") return new(TaskBoardOpKind.ClearBlocked);
        if (s == "human_follow_up") return new(TaskBoardOpKind.HumanFollowUp);
        if (s.StartsWith("turn_ended:", StringComparison.Ordinal))
            return new(TaskBoardOpKind.TurnEnded, TurnEnd: ParseTurnEnd(s["turn_ended:".Length..]));
        if (s.StartsWith("human_move:", StringComparison.Ordinal))
            return new(TaskBoardOpKind.HumanMove, Target: ParseColumn(s["human_move:".Length..]));
        if (s.StartsWith("agent_move:", StringComparison.Ordinal))
            return new(TaskBoardOpKind.AgentMove, Target: ParseColumn(s["agent_move:".Length..]));
        throw new InvalidOperationException(s);
    }

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "stepCard":
            {
                var pendingEl = v.Get("pendingReviewSeq");
                long? pendingSeq = pendingEl.ValueKind == System.Text.Json.JsonValueKind.Null ? null : pendingEl.GetInt64();
                var card = new TaskBoardCardModel(
                    Column: ParseColumn(v.GetString("column")),
                    Revision: v.GetInt64("revision"),
                    Dispatching: v.GetBoolean("dispatching"),
                    HasActiveSession: v.GetBoolean("hasActiveSession"),
                    PendingReviewSeq: pendingSeq,
                    NeedsYou: v.GetBoolean("needsYou"),
                    Anomaly: v.GetBoolean("anomaly"),
                    ErrorReceipt: v.GetBoolean("errorReceipt"));
                var env = new TaskBoardDispatchEnv(
                    Preauthorized: v.GetBoolean("preauthorized"),
                    SilentFullAccess: v.GetBoolean("silentFullAccess"),
                    AutoFill: v.GetBoolean("autoFill"),
                    DoingCount: (int)v.GetInt64("doingCount"),
                    EffectiveParallel: (int)v.GetInt64("effectiveParallel"),
                    ExpectedRev: v.GetInt64("expectedRev"),
                    SessionHeadSeq: v.GetInt64("sessionHeadSeq"),
                    TurnRunning: v.GetBoolean("turnRunning"));
                var r = TaskBoardDecisions.StepCard(card, ParseOp(v.GetString("cardOp")), env);
                var pending = r.Card.PendingReviewSeq == null ? "none" : r.Card.PendingReviewSeq.Value.ToString();
                var actual = string.Join("/",
                    Snake(r.Outcome.ToString()),
                    r.Card.Column.ToString().ToLowerInvariant(),
                    r.Card.Revision,
                    r.Card.Dispatching ? "true" : "false",
                    r.Card.HasActiveSession ? "true" : "false",
                    pending,
                    r.Card.NeedsYou ? "true" : "false",
                    r.Card.Anomaly ? "true" : "false",
                    r.Card.ErrorReceipt ? "true" : "false",
                    r.TriggersAutoFill ? "true" : "false");
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            case "effectiveParallel":
            {
                var actual = TaskBoardDecisions.EffectiveParallel(
                    (int)v.GetInt64("requested"),
                    v.GetBoolean("isGitRepo"),
                    v.GetBoolean("canCreateWorktree"),
                    v.GetBoolean("isWriteTask"));
                Assert.Equal(v.GetInt64("expected"), actual);
                break;
            }
            case "isAbnormalTurnEnd":
            {
                var actual = TaskBoardDecisions.IsAbnormalTurnEnd(ParseTurnEnd(v.GetString("endKind")));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }
            case "stepOwnedCard":
            {
                var owner = v.GetString("owner") switch
                {
                    "user" => TaskBoardCardOwner.User,
                    "agent" => TaskBoardCardOwner.Agent,
                    "external" => TaskBoardCardOwner.External,
                    var x => throw new InvalidOperationException(x),
                };
                var pendingEl = v.Get("pendingReviewSeq");
                long? pendingSeq = pendingEl.ValueKind == System.Text.Json.JsonValueKind.Null ? null : pendingEl.GetInt64();
                var card = new TaskBoardCardModel(
                    Column: ParseColumn(v.GetString("column")),
                    Revision: v.GetInt64("revision"),
                    Dispatching: v.GetBoolean("dispatching"),
                    HasActiveSession: v.GetBoolean("hasActiveSession"),
                    PendingReviewSeq: pendingSeq,
                    NeedsYou: v.GetBoolean("needsYou"),
                    Anomaly: v.GetBoolean("anomaly"),
                    ErrorReceipt: v.GetBoolean("errorReceipt"));
                var env = new TaskBoardDispatchEnv(
                    Preauthorized: v.GetBoolean("preauthorized"),
                    SilentFullAccess: v.GetBoolean("silentFullAccess"),
                    AutoFill: v.GetBoolean("autoFill"),
                    DoingCount: (int)v.GetInt64("doingCount"),
                    EffectiveParallel: (int)v.GetInt64("effectiveParallel"),
                    ExpectedRev: v.GetInt64("expectedRev"),
                    SessionHeadSeq: v.GetInt64("sessionHeadSeq"),
                    TurnRunning: v.GetBoolean("turnRunning"));
                var r = TaskBoardDecisions.StepOwnedCard(owner, card, ParseOp(v.GetString("cardOp")), env, v.GetBoolean("projectMatches"));
                var pending = r.Card.PendingReviewSeq == null ? "none" : r.Card.PendingReviewSeq.Value.ToString();
                var actual = string.Join("/",
                    Snake(r.Outcome.ToString()),
                    r.Card.Column.ToString().ToLowerInvariant(),
                    r.Card.Revision,
                    r.Card.Dispatching ? "true" : "false",
                    r.Card.HasActiveSession ? "true" : "false",
                    pending,
                    r.Card.NeedsYou ? "true" : "false",
                    r.Card.Anomaly ? "true" : "false",
                    r.Card.ErrorReceipt ? "true" : "false",
                    r.TriggersAutoFill ? "true" : "false");
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            case "includeSiblingTitle":
            {
                var owner = v.GetString("owner") switch
                {
                    "user" => TaskBoardCardOwner.User,
                    "agent" => TaskBoardCardOwner.Agent,
                    "external" => TaskBoardCardOwner.External,
                    var x => throw new InvalidOperationException(x),
                };
                var actual = TaskBoardDecisions.IncludeSiblingTitle(owner, ParseColumn(v.GetString("column")));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }
            default:
                throw new InvalidOperationException(op);
        }
    }
}
