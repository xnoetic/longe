using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// Workbench R-2, R-3, R-6 and R-7. Include every denied pair and all invalid bindings.
public sealed class WorkbenchFormalVectorTests
{
    private const string FileName = "workbench-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Label<T>(T? item) where T : struct, Enum =>
        item.HasValue ? JsonNamingPolicy.CamelCase.ConvertName(item.Value.ToString()) : "denied";

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        T Read<T>(string key) where T : struct, Enum =>
            Enum.GetValues<T>().Single(value => Label<T>(value) == v.GetString(key));

        var actual = op switch
        {
            "request" => Label<Admission>(Decisions.Request(Read<RequestState>("seen"), v.GetBoolean("same"),
                v.GetBoolean("valid"), v.GetBoolean("busy"), v.GetBoolean("retire"))),
            "job" => Label(Decisions.Advance(Read<JobState>("job"), Read<JobSignal>("signal"))),
            "operation" => Label(Decisions.Step(Read<OperationState>("phase"),
                Read<OperationCommand>("command"), v.GetBoolean("valid"))),
            _ => throw new InvalidDataException("Unknown workbench operation: " + op),
        };
        Assert.Equal(v.GetString("expected"), actual);
    }

    [Fact]
    public void EntireDomainsIncludingInvalidInputsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(291, cases.Count);
        Assert.Equal(48, cases.Count(v => v.Op == "request"));
        Assert.Equal(81, cases.Count(v => v.Op == "job"));
        Assert.Equal(162, cases.Count(v => v.Op == "operation"));
        Assert.Equal(3, Enum.GetValues<RequestState>().Length);
        Assert.Equal(9, Enum.GetValues<JobState>().Length);
        Assert.Equal(9, Enum.GetValues<JobSignal>().Length);
        Assert.Equal(9, Enum.GetValues<OperationState>().Length);
        Assert.Equal(9, Enum.GetValues<OperationCommand>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
