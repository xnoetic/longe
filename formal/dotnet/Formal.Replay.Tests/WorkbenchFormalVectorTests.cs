using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

// Workbench R-2, R-3, R-6, R-7 and R-10. Include every denied pair and all invalid bindings.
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
            "compact" => ContextView.Balanced(v.GetString("edges").Select(symbol =>
                ((string?)char.ToUpperInvariant(symbol).ToString(),char.IsUpper(symbol)))) ? "paired" : "denied",
            "activeSource" => Longe.Agent.Core.ActiveWorkCompactor.MayCarry(
                long.Parse(v.GetString("seq"), System.Globalization.CultureInfo.InvariantCulture), 6, 13,
                v.GetBoolean("selected"), v.GetBoolean("matchesSource"), v.GetBoolean("erased"),
                v.GetBoolean("excluded")) ? "allow" : "deny",
            "resumeSources" => ContextView.CoveredSources(
                v.GetString("saved").Split(',',StringSplitOptions.RemoveEmptyEntries),
                v.GetString("live").Split(',',StringSplitOptions.RemoveEmptyEntries)) ? "allow" : "deny",
            "resumeChat" => ContextView.ResumeChat(v.GetBoolean("current"),v.GetString("saved"),v.GetString("live"))
                ? "allow" : "deny",
            "chatScope" => ReplayChatScope(v.GetBoolean("savedBundled"),v.GetBoolean("liveBundled"),v.GetBoolean("sameApp")),
            "restore" => ContextView.RecoverFrom(13,6,v.GetBoolean("external"),v.GetBoolean("bound"))
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException("Unknown workbench operation: " + op),
        };
        Assert.Equal(v.GetString("expected"), actual);
    }

    private static string ReplayChatScope(bool savedBundled,bool liveBundled,bool sameApp)
    {
        var saved=ProviderHub.ChatBinding(savedBundled,"ai.longe.workbench@aaa",1,"pkg-a","session-1","one/m");
        if (sameApp)
        {
            var live=ProviderHub.ChatBinding(liveBundled,"ai.longe.workbench@aaa",1,"pkg-a","session-1","one/m");
            return ContextView.ResumeChat(true,saved,live) ? "allow" : "deny";
        }
        // D-149. Identity rotation, generation bump, package hash change, or all three must agree with Lean.
        var variants=new[]
        {
            ProviderHub.ChatBinding(liveBundled,"ai.longe.workbench@bbb",1,"pkg-a","session-1","one/m"),
            ProviderHub.ChatBinding(liveBundled,"ai.longe.workbench@aaa",2,"pkg-a","session-1","one/m"),
            ProviderHub.ChatBinding(liveBundled,"ai.longe.workbench@aaa",1,"pkg-b","session-1","one/m"),
            ProviderHub.ChatBinding(liveBundled,"ai.longe.workbench@bbb",2,"pkg-b","session-1","one/m")
        };
        var results=variants.Select(live=>ContextView.ResumeChat(true,saved,live)).Distinct().ToArray();
        Assert.Single(results);
        return results[0] ? "allow" : "deny";
    }

    [Fact]
    public void EntireDomainsIncludingInvalidInputsAreReplayed()
    {
        var cases = FormalVectors.All(FileName);
        Assert.Equal(742, cases.Count);
        Assert.Equal(16, cases.Count(v => v.Op == "resumeSources"));
        Assert.Equal(18, cases.Count(v => v.Op == "resumeChat"));
        Assert.Equal(8, cases.Count(v => v.Op == "chatScope"));
        Assert.Equal(64, cases.Count(v => v.Op == "activeSource"));
        Assert.Equal(48, cases.Count(v => v.Op == "request"));
        Assert.Equal(81, cases.Count(v => v.Op == "job"));
        Assert.Equal(162, cases.Count(v => v.Op == "operation"));
        Assert.Equal(341, cases.Count(v => v.Op == "compact"));
        Assert.Equal(4, cases.Count(v => v.Op == "restore"));
        Assert.Equal(3, Enum.GetValues<RequestState>().Length);
        Assert.Equal(9, Enum.GetValues<JobState>().Length);
        Assert.Equal(9, Enum.GetValues<JobSignal>().Length);
        Assert.Equal(9, Enum.GetValues<OperationState>().Length);
        Assert.Equal(9, Enum.GetValues<OperationCommand>().Length);
        Assert.Equal(cases.Count, cases.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
