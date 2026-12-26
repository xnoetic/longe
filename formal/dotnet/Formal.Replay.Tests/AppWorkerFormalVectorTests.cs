using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-38..R-40, R-43. Replay Formal.AppWorker on the shipped Longe.Core.WorkerMachine. Real
/// processes, timers and files are in tests/Longe.Host.Tests/AppWorkerScenarios.cs.</summary>
public sealed class AppWorkerFormalVectorTests
{
    private const string FileName = "app-worker-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static long[] Numbers(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
    private static string Text(IEnumerable<long> numbers) => string.Join(",", numbers);
    private static string Text(bool value) => value ? "true" : "false";

    private static WorkerState State(string text)
    {
        var parts = text.Split('/');
        var run = parts[4] == "none" ? null : parts[4].Split(':');
        return new WorkerState(parts[0] == "true", long.Parse(parts[1]), parts[2] == "true", int.Parse(parts[3]),
            run == null ? null : new WorkerRun(long.Parse(run[0]), long.Parse(run[1]),
                Enum.Parse<WorkerPhase>(run[2], ignoreCase: true), run[3] == "true", long.Parse(run[4]), Numbers(run[5])),
            Numbers(parts[5]), long.Parse(parts[6]), long.Parse(parts[7]));
    }

    private static string Text(WorkerState s) => string.Join("/", Text(s.Live), s.Generation, Text(s.Exporting), s.Fails,
        s.Run is { } r ? $"{r.Run}:{r.Generation}:{r.Phase.ToString().ToLowerInvariant()}:{Text(r.Answered)}:{r.Taken}:{Text(r.Calls)}" : "none",
        Text(s.Waiting), s.Runs, s.Calls);

    private static WorkerEvent Event(string text)
    {
        var parts = text.Split(' ');
        long N(int i) => long.Parse(parts[i]);
        return parts[0] switch
        {
            "on" => new WorkerEvent.On(N(1)),
            "off" => new WorkerEvent.Off(),
            "call" => new WorkerEvent.Call(),
            "ready" => new WorkerEvent.Ready(N(1)),
            "answer" => new WorkerEvent.Answer(N(1), N(2)),
            "exit" => new WorkerEvent.Exit(N(1)),
            "late" => new WorkerEvent.Late(N(1)),
            "idle" => new WorkerEvent.Idle(N(1), N(2)),
            "patience" => new WorkerEvent.Patience(N(1)),
            "expire" => new WorkerEvent.Expire(N(1)),
            "retry" => new WorkerEvent.Retry(),
            "hold" => new WorkerEvent.Hold(),
            "release" => new WorkerEvent.Release(),
            _ => throw new InvalidDataException(text)
        };
    }

    private static string Text(WorkerEffect effect) => effect switch
    {
        WorkerEffect.Start e => $"start {e.Run}",
        WorkerEffect.Send e => $"send {e.Run} {e.Number}",
        WorkerEffect.Stop e => $"stop {e.Run}",
        WorkerEffect.Kill e => $"kill {e.Run}",
        WorkerEffect.Deliver e => $"deliver {e.Number}",
        WorkerEffect.Lost e => $"lost {e.Number}",
        WorkerEffect.Refused e => $"refused {e.Number}",
        WorkerEffect.Dropped e => $"dropped {e.Number}",
        _ => throw new InvalidDataException(effect.ToString())
    };

    private static string Text(IEnumerable<WorkerEffect> effects) => string.Join(", ", effects.Select(Text));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "step":
                var (next, effects) = WorkerMachine.Step(State(v.GetString("state")), Event(v.GetString("event")));
                Assert.Equal(v.GetString("expected"), Text(next) + " | " + Text(effects));
                break;
            case "trace":
                var state = WorkerState.Initial;
                var seen = new List<string>();
                foreach (var e in v.Get("events").EnumerateArray())
                {
                    (state, var done) = WorkerMachine.Step(state, Event(e.GetString()!));
                    seen.Add(Text(done));
                }
                seen.Add(Text(state));
                Assert.Equal(v.Get("expected").EnumerateArray().Select(e => e.GetString()), seen);
                break;
            case "answers":
                var worker = v.Get("worker");
                var paged = v.GetBoolean("paged");
                Assert.Equal(v.Get("expected").GetBoolean(),
                    ApplicationCenter.Answers(worker.ValueKind == JsonValueKind.Null ? null : State(worker.GetString()!), paged));
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[] { "step", "trace", "answers" }, ops);
    }
}
