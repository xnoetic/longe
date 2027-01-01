using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// Host R-99 · D-122 · #380. Replays all Formal.ReminderPolicy vectors against Longe.Core.ReminderPolicyDecisions & NotificationPolicyDecisions.
public sealed class ReminderPolicyFormalVectorTests
{
    private const string FileName = "reminder-policy-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static DeadlineKind ParseDeadlineKind(string s) => s switch
    {
        "date_only" => DeadlineKind.DateOnly,
        "date_time" => DeadlineKind.DateTime,
        "short_window" => DeadlineKind.ShortWindow,
        "already_expired" => DeadlineKind.AlreadyExpired,
        _ => throw new InvalidOperationException("unknown deadline kind: " + s),
    };

    private static ReminderColumnLite ParseCol(string s) => s switch
    {
        "todo" => ReminderColumnLite.Todo,
        "doing" => ReminderColumnLite.Doing,
        "review" => ReminderColumnLite.Review,
        "done" => ReminderColumnLite.Done,
        "voided" => ReminderColumnLite.Voided,
        _ => throw new InvalidOperationException("unknown col: " + s),
    };

    private static NotificationKind ParseNotifKind(string s) => s switch
    {
        "user_send_approval" => NotificationKind.UserSendApproval,
        "auto_dispatch_approval" => NotificationKind.AutoDispatchApproval,
        "remind" => NotificationKind.Remind,
        "ask" => NotificationKind.Ask,
        "proposal" => NotificationKind.Proposal,
        _ => throw new InvalidOperationException("unknown notif kind: " + s),
    };

    private static long? OptLong(FormalVector v, string key)
    {
        var el = v.Get(key);
        return el.ValueKind == JsonValueKind.Null ? null : el.GetInt64();
    }

    private static string BoolStr(bool b) => b ? "true" : "false";

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "scheduleTimes":
            {
                var (r, a) = ReminderPolicyDecisions.ScheduleTimes(
                    ParseDeadlineKind(v.GetString("kind")),
                    v.GetInt64("createdAt"), v.GetInt64("dueAt"),
                    v.GetInt64("dayBefore9am"), v.GetInt64("dayAfter9am"));
                var actual = $"{(r.HasValue ? r.Value.ToString() : "null")}/{a}";
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            case "stepReminder":
            {
                var st = new ReminderEvalState(
                    ParseCol(v.GetString("column")),
                    v.GetInt64("deadlineKey"),
                    OptLong(v, "remindAt"),
                    v.GetInt64("askAt"),
                    OptLong(v, "remindedKey"),
                    OptLong(v, "askedKey"),
                    v.GetBoolean("dailyAsk"),
                    OptLong(v, "lastDailyAskDay"));
                var r = ReminderPolicyDecisions.StepReminder(st, v.GetInt64("now"), v.GetInt64("todayDay"), v.GetBoolean("createdAlreadyExpired"));
                var actual = $"{BoolStr(r.EmittedRemind)}/{BoolStr(r.EmittedAsk)}/{BoolStr(r.SuppressNotification)}/{BoolStr(r.CallsModel)}/{BoolStr(r.AutoDispatches)}/{BoolStr(r.AutoVoids)}";
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            case "evalNotification":
            {
                var env = new NotificationEvalEnv(
                    v.GetBoolean("enabled"), v.GetBoolean("showTitles"), v.GetBoolean("quietHours"),
                    v.GetInt32("dailyBudgetUsed"), v.GetInt32("sinceLastUserSendMin"), v.GetBoolean("hasHigherPriorityQueued"));
                var d = NotificationPolicyDecisions.Evaluate(ParseNotifKind(v.GetString("kind")), env);
                var actual = d.Kind switch
                {
                    NotificationOutcomeKind.EmitImmediate => $"emit:{BoolStr(d.ConsumesBudget)}:{BoolStr(d.IncludeTitle)}",
                    NotificationOutcomeKind.DeferToMorning => "defer_to_morning",
                    NotificationOutcomeKind.InboxOnly => "inbox_only",
                    _ => throw new InvalidOperationException(),
                };
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            default:
                throw new InvalidOperationException("unknown op: " + op);
        }
    }
}
