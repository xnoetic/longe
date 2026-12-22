using Formal.Vectors;
using Longe.Worker.Policy;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// Worker R-9, R-11, D-88, D-90 Q1 (#184, #189). Exhaustive replay of all 201 Lean vectors in
/// <c>worker-lifecycle-vectors.json</c> against <see cref="WorkerLifecyclePolicy"/>.
/// </summary>
public sealed class WorkerLifecycleFormalVectorTests
{
    private const string FileName = "worker-lifecycle-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static WorkerAccountStatus ParseStatus(string text) => text switch
    {
        "active" => WorkerAccountStatus.Active,
        "suspended" => WorkerAccountStatus.Suspended,
        "offboarded" => WorkerAccountStatus.Offboarded,
        _ => throw new InvalidOperationException($"Unknown account status: {text}")
    };

    private static string FormatStatus(WorkerAccountStatus status) => status switch
    {
        WorkerAccountStatus.Active => "active",
        WorkerAccountStatus.Suspended => "suspended",
        WorkerAccountStatus.Offboarded => "offboarded",
        _ => throw new InvalidOperationException(status.ToString())
    };

    private static WorkerLifecycleAction ParseAction(string text) => text switch
    {
        "suspend" => WorkerLifecycleAction.Suspend,
        "restore" => WorkerLifecycleAction.Restore,
        "offboard" => WorkerLifecycleAction.Offboard,
        _ => throw new InvalidOperationException($"Unknown lifecycle action: {text}")
    };

    private static WorkerRuntimeOp ParseRuntimeOp(string text) => text switch
    {
        "new_turn" => WorkerRuntimeOp.NewTurn,
        "tool_read" => WorkerRuntimeOp.ToolRead,
        "tool_write" => WorkerRuntimeOp.ToolWrite,
        "model_call" => WorkerRuntimeOp.ModelCall,
        "approve_card" => WorkerRuntimeOp.ApproveCard,
        "routine_dispatch" => WorkerRuntimeOp.RoutineDispatch,
        _ => throw new InvalidOperationException($"Unknown runtime op: {text}")
    };

    private static string FormatLateCallback(WorkerLateCallbackOutcome outcome) => outcome switch
    {
        WorkerLateCallbackOutcome.ContinueTurn => "continue_turn",
        WorkerLateCallbackOutcome.AuditOnly => "audit_only",
        _ => throw new InvalidOperationException(outcome.ToString())
    };

    private static WorkerRoutineCheckStatus ParseRoutineStatus(string text) => text switch
    {
        "confirmed_active" => WorkerRoutineCheckStatus.ConfirmedActive,
        "confirmed_inactive" => WorkerRoutineCheckStatus.ConfirmedInactive,
        "unreachable_or_error" => WorkerRoutineCheckStatus.UnreachableOrError,
        _ => throw new InvalidOperationException($"Unknown routine check status: {text}")
    };

    private static string FormatRoutineDecision(WorkerRoutineDecision decision) => decision switch
    {
        WorkerRoutineDecision.Run => "run",
        WorkerRoutineDecision.DisableAndStop => "disable_and_stop",
        WorkerRoutineDecision.SkipFailClosedPreserveData => "skip_fail_closed_preserve_data",
        _ => throw new InvalidOperationException(decision.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "lifecycle_step":
                var record = new WorkerAccountRecord(
                    ParseStatus(v.GetString("status")),
                    v.GetInt64("authGen"),
                    v.GetBoolean("dataRetained"));
                var stepped = WorkerLifecyclePolicy.StepAccount(record, ParseAction(v.GetString("action")));
                var expStep = v.Expected;
                Assert.Equal(expStep.GetProperty("status").GetString(), FormatStatus(stepped.Status));
                Assert.Equal(expStep.GetProperty("authGen").GetInt64(), stepped.AuthGen);
                Assert.Equal(expStep.GetProperty("dataRetained").GetBoolean(), stepped.DataRetained);
                break;

            case "dispatch":
                var dispatchRec = new WorkerAccountRecord(
                    ParseStatus(v.GetString("status")),
                    v.GetInt64("authGen"),
                    v.GetBoolean("dataRetained"));
                var canDispatch = WorkerLifecyclePolicy.CanDispatch(
                    dispatchRec,
                    v.GetInt64("tokenGen"),
                    ParseRuntimeOp(v.GetString("runtimeOp")));
                Assert.Equal(v.GetBoolean("expected"), canDispatch);
                break;

            case "late_callback":
                var lateRec = new WorkerAccountRecord(
                    ParseStatus(v.GetString("status")),
                    v.GetInt64("authGen"),
                    v.GetBoolean("dataRetained"));
                var outcome = WorkerLifecyclePolicy.HandleLateWriteCallback(lateRec, v.GetInt64("callbackGen"));
                Assert.Equal(v.GetString("expected"), FormatLateCallback(outcome));
                break;

            case "routine_check":
                var routineDecision = WorkerLifecyclePolicy.EvaluateRoutineCheck(
                    ParseRoutineStatus(v.GetString("checkStatus")));
                Assert.Equal(v.GetString("expected"), FormatRoutineDecision(routineDecision));
                break;

            case "lifecycle_sequence":
                var initial = new WorkerAccountRecord(
                    ParseStatus(v.GetString("initialStatus")),
                    v.GetInt64("initialAuthGen"),
                    v.GetBoolean("initialDataRetained"));
                var actions = v.Get("actions")
                    .EnumerateArray()
                    .Select(e => ParseAction(e.GetString()!))
                    .ToArray();
                var finalRec = WorkerLifecyclePolicy.RunLifecycle(initial, actions);
                var expSeq = v.Expected;
                Assert.Equal(expSeq.GetProperty("status").GetString(), FormatStatus(finalRec.Status));
                Assert.Equal(expSeq.GetProperty("authGen").GetInt64(), finalRec.AuthGen);
                Assert.Equal(expSeq.GetProperty("dataRetained").GetBoolean(), finalRec.DataRetained);
                break;

            default:
                throw new InvalidOperationException($"Unknown worker-lifecycle op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(201, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            ["dispatch", "late_callback", "lifecycle_sequence", "lifecycle_step", "routine_check"],
            counts.Keys.Order());
        Assert.Equal(54, counts["lifecycle_step"]);
        Assert.Equal(108, counts["dispatch"]);
        Assert.Equal(18, counts["late_callback"]);
        Assert.Equal(3, counts["routine_check"]);
        Assert.Equal(18, counts["lifecycle_sequence"]);
        Assert.Equal(3, Enum.GetValues<WorkerAccountStatus>().Length);
        Assert.Equal(3, Enum.GetValues<WorkerLifecycleAction>().Length);
        Assert.Equal(6, Enum.GetValues<WorkerRuntimeOp>().Length);
        Assert.Equal(2, Enum.GetValues<WorkerLateCallbackOutcome>().Length);
        Assert.Equal(3, Enum.GetValues<WorkerRoutineCheckStatus>().Length);
        Assert.Equal(3, Enum.GetValues<WorkerRoutineDecision>().Length);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
