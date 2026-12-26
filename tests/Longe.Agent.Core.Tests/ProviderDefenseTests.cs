using System.Text;
using System.Text.Json.Nodes;
using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

// #227, R-8, R-9, R-13, D-70, D-78, D-88:
// Unit tests for CacheControlFallback, CacheControlRejectionCache, TurnToolGate, and TurnSkillGate.
public sealed class ProviderDefenseTests
{
    [Theory]
    [InlineData(400, """{"error":{"message":"Unknown parameter: cache_control"}}""", true)]
    [InlineData(422, """{"detail":"extra fields not permitted: cache_control"}""", true)]
    [InlineData(400, """{"error":"cacheControl is unsupported on this model"}""", true)]
    [InlineData(422, """{"error":"invalid cache control directive"}""", true)]
    [InlineData(400, """{"error":"context_length_exceeded"}""", false)]
    [InlineData(422, """{"error":"missing required field: model"}""", false)]
    [InlineData(500, """{"error":"unknown field cache_control"}""", false)]
    [InlineData(401, """{"error":"unknown field cache_control"}""", false)]
    public void DetectsOnly400And422CacheControlRejections(int status, string body, bool expected)
    {
        Assert.Equal(expected, CacheControlFallback.IsCacheControlRejection(status, body));
        Assert.Equal(expected, CacheControlFallback.IsCacheControlRejection(status, Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void CapsBodyReadAtFourKiBAndReturnsBoolOnly()
    {
        var oversized = new string('x', CacheControlFallback.MaxErrorBodyBytes + 64) + "unknown parameter cache_control";
        Assert.False(CacheControlFallback.IsCacheControlRejection(400, oversized));
        Assert.False(CacheControlFallback.IsCacheControlRejection(422, Encoding.UTF8.GetBytes(oversized)));
    }

    [Fact]
    public void DetectsSseFirstEventCacheControlError()
    {
        Assert.True(CacheControlFallback.IsCacheControlSseErrorEvent(
            "error", """{"type":"error","error":{"type":"invalid_request_error","message":"cache_control is not supported"}}"""));
        Assert.True(CacheControlFallback.IsCacheControlSseErrorEvent(
            null, """{"error":{"message":"Extra inputs are not permitted: cache_control"}}"""));
        Assert.False(CacheControlFallback.IsCacheControlSseErrorEvent(
            null, """{"choices":[{"delta":{"content":"hello cache_control is unsupported"}}]}"""));
        Assert.False(CacheControlFallback.IsCacheControlSseErrorEvent("error", "not-json"));
    }

    [Fact]
    public void CacheErrorsCannotBeSynthesizedByEchoedInputOrPartialGeneration()
    {
        Assert.False(CacheControlFallback.IsCacheControlRejection(400,
            """{"error":{"message":"invalid model"},"input":{"cache_control":"unknown"}}"""));
        Assert.False(CacheControlFallback.IsCacheControlRejection(422,
            """{"detail":[{"loc":["model"],"msg":"invalid","input":"cache_control"}]}"""));
        Assert.False(CacheControlFallback.IsCacheControlRejection(400, new string('文',1600)+" invalid cache_control"));
        Assert.False(CacheControlFallback.IsCacheControlSseErrorEvent("error",
            """{"error":{"message":"unsupported cache_control"},"choices":[{"delta":{"reasoning":"started"}}]}"""));
        Assert.True(CacheControlFallback.IsCacheControlRejection(422,
            """{"detail":[{"loc":["body","messages",0,"cache_control"],"msg":"extra inputs not permitted"}]}"""));
        var schema=JsonNode.Parse("""{"tools":[{"input_schema":{"properties":{"cache_control":{"type":"string"}}}}]}""");
        Assert.Contains("cache_control",CacheControlFallback.StripCacheControl(schema)!.ToJsonString());
    }

    [Fact]
    public void StripCacheControlRemovesNestedBreakpointsWithoutTouchingText()
    {
        var node = JsonNode.Parse("""
            {
              "model": "m1",
              "system": [{"type":"text","text":"sys","cache_control":{"type":"ephemeral"}}],
              "messages": [
                {"role":"user","content":[{"type":"text","text":"hi","cache_control":{"type":"ephemeral"}}]}
              ]
            }
            """);
        var stripped = CacheControlFallback.StripCacheControl(node)!.ToJsonString();
        Assert.DoesNotContain("cache_control", stripped);
        Assert.Contains("sys", stripped);
        Assert.Contains("hi", stripped);
    }

    [Fact]
    public void RejectionCacheIsScopedAndInvalidatesCleanly()
    {
        var cache = new CacheControlRejectionCache();
        cache.MarkRejected("fp-a", "model-1");
        Assert.True(cache.IsRejected("fp-a", "model-1"));
        Assert.False(cache.IsRejected("fp-a", "model-2"));
        Assert.False(cache.IsRejected("fp-b", "model-1"));
        Assert.Equal(1, cache.InvalidateScope("fp-a"));
        Assert.False(cache.IsRejected("fp-a", "model-1"));
    }

    [Fact]
    public void TurnToolGateReturnsNewCopyAndStripsDisallowedAndDiscoveryTools()
    {
        var shared = new[] { "read_file", "search_text", "write_file", "run_command", "discover_tools", "load_skill" };
        var filtered = TurnToolGate.FilterCatalog(
            shared,
            x => x,
            allowedToolNames: new HashSet<string>(["read_file", "search_text", "discover_tools", "load_skill"], StringComparer.Ordinal),
            discoveryToolNames: new HashSet<string>(["discover_tools"], StringComparer.Ordinal));

        Assert.Equal(new[] { "read_file", "search_text" }, filtered);
        // Shared catalog must never be mutated in place.
        Assert.Equal(6, shared.Length);
        Assert.Contains("write_file", shared);
        Assert.False(ReferenceEquals(shared, filtered));
        Assert.True(TurnToolGate.IsAllowed(filtered, "read_file"));
        Assert.False(TurnToolGate.IsAllowed(filtered, "write_file"));
        Assert.False(TurnToolGate.IsAllowed(filtered, "load_skill"));
    }

    [Fact]
    public void TurnSkillGateForbidsLoaderToolsFiltersUnselectedAndHidesRestrictedPaths()
    {
        Assert.True(TurnSkillGate.ContainsForbiddenSkillLoader(["read_file", "load_skill"]));
        Assert.True(TurnSkillGate.ContainsForbiddenSkillLoader(["read_file", "Skill"]));
        Assert.Throws<InvalidOperationException>(() => TurnSkillGate.AssertNoSkillLoaderTools(["load_skill"]));
        Assert.Equal(["read_file"], TurnSkillGate.StripForbiddenSkillLoaderTools(["read_file", "load_skill", "Skill", "use_skill"]));

        var skills = new[]
        {
            (Id: "s-always", Enabled: true),
            (Id: "s-selected", Enabled: true),
            (Id: "s-unselected", Enabled: true),
            (Id: "s-disabled", Enabled: false)
        };
        var active = TurnSkillGate.FilterSkills(
            skills,
            s => s.Id,
            s => s.Enabled,
            selectedIds: new HashSet<string>(["s-selected", "s-disabled"], StringComparer.Ordinal),
            alwaysOnIds: new HashSet<string>(["s-always"], StringComparer.Ordinal));

        Assert.Equal(new[] { "s-always", "s-selected" }, active.Select(s => s.Id).ToArray());
        Assert.False(TurnSkillGate.ShouldExposeSkillFilePaths(restrictedMode: true));
        Assert.True(TurnSkillGate.ShouldExposeSkillFilePaths(restrictedMode: false));
    }
}
