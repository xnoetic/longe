using System.Text.Json;
using Microsoft.Extensions.AI;
using Longe.Core;

namespace Longe.Core.Session;

/// <summary>
/// Session 事件的外壳与配对检查（原 SessionInvariantPlugin 的断言逻辑，invariant 机制退役
/// 后保留为纯判定单元）：turn/step 编号、事件落进开放 turn/step、tool/call 与 tool/result
/// 配对、seq 严格递增。
/// </summary>
internal static class SessionEnclosure
{
    public static void Apply(SessionTrace trace, SessionEvent sessionEvent, Action<string> fail)
    {
        if (sessionEvent.Seq.Value <= trace.LastSeq)
        {
            fail($"seq must strictly increase: saw {sessionEvent.Seq} after {trace.LastSeq}");
        }

        switch (sessionEvent.Type)
        {
            case "turn/start":
                var start = sessionEvent.ReadData(SessionEventTypes.TurnStart);
                if (trace.OpenTurn is not null)
                {
                    fail($"turn/start {start.Turn} while turn {trace.OpenTurn} is still open");
                }

                if (start.Turn != trace.NextTurn)
                {
                    fail($"turn/start expected turn {trace.NextTurn}, got {start.Turn}");
                }

                trace.OpenTurn = start.Turn;
                trace.NextStep = 1;
                break;
            case "turn/end":
                var end = sessionEvent.ReadData(SessionEventTypes.TurnEnd);
                if (trace.OpenTurn != end.Turn)
                {
                    fail($"turn/end {end.Turn} does not match open turn {trace.OpenTurn}");
                }

                if (trace.OpenStep is not null)
                {
                    fail($"turn/end {end.Turn} while step {trace.OpenStep} is still open");
                }

                trace.OpenTurn = null;
                trace.NextTurn++;
                break;
            case "step/start":
                var stepStart = sessionEvent.ReadData(SessionEventTypes.StepStart);
                if (trace.OpenTurn != stepStart.Turn)
                {
                    fail($"step/start in turn {stepStart.Turn} but open turn is {trace.OpenTurn}");
                }

                if (trace.OpenStep is not null)
                {
                    fail($"step/start {stepStart.Step} while step {trace.OpenStep} is still open");
                }

                if (stepStart.Step != trace.NextStep)
                {
                    fail($"step/start expected step {trace.NextStep} in turn {stepStart.Turn}, got {stepStart.Step}");
                }

                trace.OpenStep = stepStart.Step;
                break;
            case "step/end":
                var stepEnd = sessionEvent.ReadData(SessionEventTypes.StepEnd);
                RequireOpenStep(trace, "step/end", stepEnd.Turn, stepEnd.Step, fail);
                trace.PendingCalls.Clear();
                trace.OpenStep = null;
                trace.NextStep++;
                break;
            case "system/message":
                var system = sessionEvent.ReadData(SessionEventTypes.SystemMessage);
                RequireOpenStep(trace, "system/message", system.Turn, system.Step, fail);
                break;
            case "request/failed":
                var failed = sessionEvent.ReadData(SessionEventTypes.RequestFailed);
                RequireOpenStep(trace, "request/failed", failed.Turn, failed.Step, fail);
                break;
            case "request/header":
            case "request/context":
                if (trace.OpenTurn is null)
                {
                    fail($"{sessionEvent.Type} appended outside any open turn");
                }

                break;
            case "assistant/message":
                if (sessionEvent.SurfaceOp?.Kind == SurfaceOpKind.Append && trace.OpenTurn is null)
                {
                    fail("assistant/message appended outside any open turn");
                }

                break;
            case "tool/call":
                var call = sessionEvent.ReadData(SessionEventTypes.ToolCall);
                RequireOpenStep(trace, "tool/call", call.Turn, call.Step, fail);
                _ = trace.PendingCalls.Add(call.CallId);
                break;
            case "tool/result":
                if (sessionEvent.SurfaceOp?.Kind != SurfaceOpKind.Append)
                {
                    break;
                }

                if (trace.OpenStep is null)
                {
                    fail("tool/result appended outside any open step");
                }

                var result = sessionEvent.ReadData(SessionEventTypes.ToolResult);
                var content = result.Contents.OfType<FunctionResultContent>().Single();
                if (!trace.PendingCalls.Remove(content.CallId) && !IsNotStartedCloser(sessionEvent, content))
                {
                    fail($"tool/result for {content.CallId} with no prior tool/call in this step");
                }

                break;
        }

        trace.LastSeq = (long)sessionEvent.Seq;
    }

    // 崩溃修复 / fork 截断为从未写出 tool/call 的 call 合成的结果（isError 且 durable
    // error.code 为 TOOL_NOT_STARTED）合法地没有前置 tool/call。
    private static bool IsNotStartedCloser(SessionEvent sessionEvent, FunctionResultContent content)
        => content.AdditionalProperties?.ContainsKey(ToolExecutionOutcome.FailureProperty) == true
            && sessionEvent.Data.TryGetProperty(SessionEventTypes.ToolResultErrorProperty, out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.String
            && code.ValueEquals(ToolFailureCodes.ToolNotStarted);

    private static void RequireOpenStep(SessionTrace trace, string kind, long turn, long step, Action<string> fail)
    {
        if (trace.OpenTurn != turn || trace.OpenStep != step)
        {
            fail($"{kind} names turn {turn}/step {step} but open is turn {trace.OpenTurn}/step {trace.OpenStep}");
        }
    }

    internal sealed class SessionTrace
    {
        public long LastSeq { get; set; } = -1;
        public long? OpenTurn { get; set; }
        public long? OpenStep { get; set; }
        public long NextTurn { get; set; } = 1;
        public long NextStep { get; set; } = 1;
        public HashSet<string> PendingCalls { get; } = new(StringComparer.Ordinal);
    }
}
