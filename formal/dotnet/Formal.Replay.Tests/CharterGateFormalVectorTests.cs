using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Collaboration CR-7..CR-11 · #67. Replay of CharterGate Lean vectors against real decisions.</summary>
public sealed class CharterGateFormalVectorTests
{
    private const string FileName = "charter-gate-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static T ParseSnake<T>(string snake) where T : struct, Enum
    {
        var normalized = string.Concat(snake.Split('_').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        return Enum.Parse<T>(normalized, false);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "isAuthoritativeSource":
                Assert.Equal(v.GetBoolean("expected"),
                    CharterGateDecisions.IsAuthoritativeSource(ParseSnake<CharterSourceKind>(v.GetString("source"))));
                break;
            case "roleCanRead":
                Assert.Equal(v.GetBoolean("expected"),
                    CharterGateDecisions.RoleCanRead(
                        ParseSnake<CharterRole>(v.GetString("role")),
                        ParseSnake<CharterResource>(v.GetString("resource"))));
                break;
            case "canMergeRoles":
                Assert.Equal(v.GetBoolean("expected"),
                    CharterGateDecisions.CanMergeRoles(
                        ParseSnake<CharterRole>(v.GetString("roleA")),
                        ParseSnake<CharterRole>(v.GetString("roleB"))));
                break;
            case "evaluateGate":
                var verdict = CharterGateDecisions.EvaluateGate(
                    ParseSnake<GateErrorState>(v.GetString("gateStatus")),
                    ParseSnake<CharterState>(v.GetString("charter")),
                    ParseSnake<CharterSourceKind>(v.GetString("source")),
                    ParseSnake<CharterRole>(v.GetString("role")),
                    ParseSnake<CharterAction>(v.GetString("action")),
                    v.GetBoolean("candidateDigestMatches"),
                    v.GetBoolean("policyIntact"),
                    v.GetBoolean("fixtureIntact"),
                    v.GetBoolean("hasEvidence"),
                    v.GetBoolean("isSelfApproval"),
                    v.GetBoolean("remotePublishAllowed"));
                Assert.Equal(v.GetString("expected"), Snake(verdict.ToString()));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }
}
