// Unit tests and synthetic fault probes for RefusedFieldFallback (Issue #282, related to #227).
//
// Gateway phrasing test vectors adapted from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/refusedParamsFallback.test.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/refusedparams_test.go
//
// Upstream license: MIT License, Copyright (c) 2025-2026 yetone.

using System.Text;
using System.Text.Json.Nodes;
using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

public sealed class RefusedFieldFallbackTests
{
    public static TheoryData<string, RefusedFieldKind[]> PositiveGatewayVectors => new()
    {
        { "Unknown parameter: 'cacheControl'", [RefusedFieldKind.CacheControl] },
        { "Unsupported field 'messages[0].cacheControl'", [RefusedFieldKind.CacheControl] },
        { """{"error":{"code":"unsupported_parameter","param":"stream_options"}}""", [RefusedFieldKind.StreamOptions] },
        { """{"error":{"message":"Unknown field","field":"tool_choice"}}""", [RefusedFieldKind.ToolChoice] },
        // LiteLLM list and dict phrasings
        {
            """{"error":{"message":"litellm.UnsupportedParamsError: anthropic does not support parameters: ['stream_options'], for model=claude-sonnet-5-6. To drop these, set `litellm.drop_params=True`","code":"400"}}""",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "openai does not support parameters: ['tool_choice', 'reasoning_effort'], for model=gpt-6.3",
            [RefusedFieldKind.ToolChoice, RefusedFieldKind.ReasoningEffort]
        },
        {
            "ollama does not support parameters: {'tool_choice': 'auto'}, for model=q",
            [RefusedFieldKind.ToolChoice]
        },
        {
            "mistral does not support parameters: ['cache_control'], for model=mistral-large",
            [RefusedFieldKind.CacheControl]
        },
        // OpenAI / Anthropic / Gemini / Go / Rust / Groq / Python phrasings
        {
            """{"error":{"message":"Unsupported parameter: 'reasoning_effort' is not supported with this model.","param":"reasoning_effort","code":"unsupported_parameter"}}""",
            [RefusedFieldKind.ReasoningEffort]
        },
        {
            "Unsupported parameter: 'reasoning.summary' is not supported with this model.",
            [RefusedFieldKind.Reasoning]
        },
        {
            "Unrecognized request argument supplied: stream_options",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "Unsupported parameter(s): `stream_options`",
            [RefusedFieldKind.StreamOptions]
        },
        {
            """Invalid JSON payload received. Unknown name \"cache_control\": Cannot find field.""",
            [RefusedFieldKind.CacheControl]
        },
        {
            "json: unknown field \\\"stream_options\\\"",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "unknown field `enable_thinking`, expected one of `model`, `messages`",
            [RefusedFieldKind.EnableThinking]
        },
        {
            "unexpected keyword argument 'chat_template_kwargs'",
            [RefusedFieldKind.ChatTemplateKwargs]
        },
        {
            "property 'stream_options' is unsupported",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "\"thinking\" is not supported",
            [RefusedFieldKind.Thinking]
        },
        {
            """{"error":{"message":"\"output_config\" is not allowed"}}""",
            [RefusedFieldKind.OutputConfig]
        },
        // Pydantic extra_forbidden JSON & textual paths
        {
            """{"detail":[{"type":"extra_forbidden","loc":["body","stream_options"],"msg":"Extra inputs are not permitted","input":{"include_usage":true}}]}""",
            [RefusedFieldKind.StreamOptions]
        },
        {
            """{"detail":[{"type":"extra_forbidden","loc":["body","messages",0,"content",0,"cache_control"],"msg":"Extra inputs are not permitted"}]}""",
            [RefusedFieldKind.CacheControl]
        },
        {
            "stream_options: Extra inputs are not permitted",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "messages[0].system.cache_control — Extra inputs are not permitted",
            [RefusedFieldKind.CacheControl]
        },
        {
            "messages.0.content.0.cache_control: Extra inputs are not permitted",
            [RefusedFieldKind.CacheControl]
        },
        // JSON Schema / Zod / Chinese gateway phrasing
        {
            "Additional properties are not allowed ('stream_options' was unexpected)",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "Unrecognized key(s) in object: 'tool_choice', 'stream_options'",
            [RefusedFieldKind.ToolChoice, RefusedFieldKind.StreamOptions]
        },
        {
            "不支持参数 stream_options",
            [RefusedFieldKind.StreamOptions]
        },
        {
            "未知字段 \"cache_control\"",
            [RefusedFieldKind.CacheControl]
        },
    };

    [Theory]
    [MemberData(nameof(PositiveGatewayVectors))]
    public void DetectUnsupportedFields_MatchesKnownGatewayPhrasings_On400And422(string body, RefusedFieldKind[] expected)
    {
        Assert.Equal(expected, RefusedFieldFallback.DetectUnsupportedFields(400, body));
        Assert.Equal(expected, RefusedFieldFallback.DetectUnsupportedFields(422, body));
    }

    public static TheoryData<string> NegativeGatewayVectors => new()
    {
        """{"error":{"code":"invalid_value","param":"reasoning_effort"}}""",
        """{"error":{"field":"stream_options","message":"bad request"}}""",
        // Refused values must remain user-visible errors
        "Value 'xhigh' for parameter 'reasoning_effort' is not supported",
        "Value 'a long custom value exceeding the previous prefix window' for field 'tool_choice' is unsupported",
        "Unsupported value: 'reasoning_effort' does not support 'xhigh' with this model. Supported values are: 'low', 'medium', and 'high'.",
        """{"error":{"message":"Unsupported value: 'reasoning_effort' is not supported with this model.","code":"invalid_value"}}""",
        "Value 'xhigh' for 'reasoning_effort' is not supported",
        "temperature must be 1",
        "Unknown parameter: temperature; cache_control is valid",
        "Invalid model for cache_control",
        """{"error":{"input":"Unsupported parameter: stream_options","message":"bad request"}""",
        """[{"input":"Unsupported parameter: stream_options"}]""",
        "Invalid value for 'tool_choice': must be 'auto' or 'none'",
        "Invalid parameter: 'reasoning_effort' must be one of low, medium, high",
        // Fields outside Longe's closed vocabulary
        "anthropic does not support parameters: ['tools', 'temperature', 'messages'], for model=x",
        "Unsupported parameter: 'temperature'",
        "Unknown parameter: 'store'",
        "Unknown parameter: 'prompt_cache_key'",
        // Unrelated field in extra inputs while droppable word appears only in prose
        "messages[0].content: Extra inputs are not permitted; stream_options was fine",
        // Deeply nested message content thinking field is NOT top-level thinking
        """{"detail":[{"type":"extra_forbidden","loc":["body","messages",1,"content",0,"thinking"],"msg":"Extra inputs are not permitted"}]}""",
        // Context overflow or generic 400
        "This model's maximum context length is 8192 tokens.",
        "Bad Request",
        """{"error":{"message":"Invalid JSON"}}""",
        "",
    };

    [Theory]
    [MemberData(nameof(NegativeGatewayVectors))]
    public void DetectUnsupportedFields_DoesNotTriggerOnNegativeVectors(string body)
    {
        Assert.Empty(RefusedFieldFallback.DetectUnsupportedFields(400, body));
        Assert.Empty(RefusedFieldFallback.DetectUnsupportedFields(422, body));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public void DetectUnsupportedFields_IgnoresNon400AndNon422StatusCodes(int status)
    {
        var body = "Unsupported parameter: 'stream_options'";
        Assert.Empty(RefusedFieldFallback.DetectUnsupportedFields(status, body));
    }

    [Fact]
    public void DetectHttpRefusal_RespectsBounded4KiBWindow()
    {
        var padding = new string('x', RefusedFieldFallback.MaxErrorBodyBytes + 128);
        var lateBody = padding + " Unsupported parameter: 'stream_options'";
        var ctx = new RefusedFieldContext(new HashSet<RefusedFieldKind> { RefusedFieldKind.StreamOptions });

        var decision = RefusedFieldFallback.DetectHttpRefusal(400, Encoding.UTF8.GetBytes(lateBody), ctx);
        Assert.False(decision.ShouldFallback);
        Assert.Empty(decision.Fields);

        var earlyBody = "Unsupported parameter: 'stream_options' " + padding;
        var earlyDecision = RefusedFieldFallback.DetectHttpRefusal(400, Encoding.UTF8.GetBytes(earlyBody), ctx);
        Assert.True(earlyDecision.ShouldFallback);
        Assert.Equal([RefusedFieldKind.StreamOptions], earlyDecision.Fields);
    }

    [Fact]
    public void DetectHttpRefusal_NeverOverridesExplicitCompatLocksOrDropsUnsentFields()
    {
        var sentAll = new HashSet<RefusedFieldKind>
        {
            RefusedFieldKind.StreamOptions,
            RefusedFieldKind.ToolChoice,
            RefusedFieldKind.ReasoningEffort,
            RefusedFieldKind.Reasoning,
            RefusedFieldKind.CacheControl,
        };

        var locked = new RefusedFieldExplicitLocks(
            StreamOptionsLocked: true,
            ToolChoiceAutoLocked: true,
            ReasoningEffortLocked: true,
            ThinkingFormatLocked: true,
            CacheControlLocked: true);

        Assert.False(RefusedFieldFallback.DetectHttpRefusal(
            400,
            "does not support parameters: ['stream_options', 'tool_choice', 'reasoning_effort', 'reasoning', 'cache_control']",
            new RefusedFieldContext(sentAll, locked)).ShouldFallback);

        // Unsent field must not be dropped
        var onlyStreamSent = new RefusedFieldContext(new HashSet<RefusedFieldKind> { RefusedFieldKind.StreamOptions });
        Assert.False(RefusedFieldFallback.DetectHttpRefusal(
            400,
            "Unsupported parameter: 'tool_choice'",
            onlyStreamSent).ShouldFallback);

        // ReasoningEffort -> Reasoning alias when only Reasoning was sent and unlocked
        var onlyReasoningSent = new RefusedFieldContext(new HashSet<RefusedFieldKind> { RefusedFieldKind.Reasoning });
        var aliased = RefusedFieldFallback.DetectHttpRefusal(400, "Unsupported parameter: 'reasoning_effort'", onlyReasoningSent);
        Assert.Equal([RefusedFieldKind.Reasoning], aliased.Fields);

        // Alias still respects ThinkingFormatLocked
        var lockedReasoning = new RefusedFieldContext(
            new HashSet<RefusedFieldKind> { RefusedFieldKind.Reasoning },
            new RefusedFieldExplicitLocks(ThinkingFormatLocked: true));
        Assert.False(RefusedFieldFallback.DetectHttpRefusal(400, "Unsupported parameter: 'reasoning_effort'", lockedReasoning).ShouldFallback);
    }

    [Fact]
    public void StripDroppedFields_PreservesNonAutoToolChoiceAndStripsNestedCacheControl()
    {
        var body = JsonNode.Parse("""
        {
          "model": "m1",
          "stream_options": { "include_usage": true },
          "tool_choice": "required",
          "reasoning_effort": "high",
          "system": [{ "type": "text", "text": "sys", "cache_control": { "type": "ephemeral" } }],
          "messages": [
            {
              "role": "user",
              "cache_control": { "type": "ephemeral" },
              "content": [{ "type": "text", "text": "hi", "cache_control": { "type": "ephemeral" } }]
            }
          ],
          "tools": [{ "name": "read", "cache_control": { "type": "ephemeral" } }]
        }
        """)!.AsObject();

        Assert.True(RefusedFieldFallback.ContainsCacheControl(body));

        var removed = RefusedFieldFallback.StripDroppedFields(body, [
            RefusedFieldKind.StreamOptions,
            RefusedFieldKind.ToolChoice,
            RefusedFieldKind.ReasoningEffort,
            RefusedFieldKind.CacheControl,
        ]);

        Assert.Equal([RefusedFieldKind.StreamOptions, RefusedFieldKind.ReasoningEffort, RefusedFieldKind.CacheControl], removed);
        Assert.False(body.ContainsKey("stream_options"));
        Assert.False(body.ContainsKey("reasoning_effort"));
        Assert.Equal("required", body["tool_choice"]!.GetValue<string>());
        Assert.False(RefusedFieldFallback.ContainsCacheControl(body));

        // Explicit function tool_choice is also preserved
        body["tool_choice"] = JsonNode.Parse("""{"type":"function","function":{"name":"read"}}""");
        Assert.Empty(RefusedFieldFallback.StripDroppedFields(body, [RefusedFieldKind.ToolChoice]));
        Assert.True(body.ContainsKey("tool_choice"));

        // tool_choice == "auto" IS dropped
        body["tool_choice"] = "auto";
        Assert.Equal([RefusedFieldKind.ToolChoice], RefusedFieldFallback.StripDroppedFields(body, [RefusedFieldKind.ToolChoice]));
        Assert.False(body.ContainsKey("tool_choice"));
    }

    [Fact]
    public void DetectSseErrorRefusal_OnlyTriggersOnErrorEvents()
    {
        var ctx = new RefusedFieldContext(new HashSet<RefusedFieldKind> { RefusedFieldKind.CacheControl });

        // Normal delta mentioning cache_control in model text must NEVER trigger
        var normalDelta = """{"choices":[{"index":0,"delta":{"content":"Unknown parameter: 'cache_control'"}}]}""";
        Assert.False(RefusedFieldFallback.DetectSseErrorRefusal(normalDelta, ctx).ShouldFallback);

        // SSE error event naming cache_control triggers
        var sseError = """{"error":{"message":"messages[0].system.cache_control — Extra inputs are not permitted","type":"invalid_request_error"}}""";
        var decision = RefusedFieldFallback.DetectSseErrorRefusal(sseError, ctx);
        Assert.Equal([RefusedFieldKind.CacheControl], decision.Fields);
    }

    [Fact]
    public void BuildCompatPatch_MapsClosedFieldsAndFlagsUnreportedUsage()
    {
        var patch = RefusedFieldFallback.BuildCompatPatch([
            RefusedFieldKind.StreamOptions,
            RefusedFieldKind.ToolChoice,
            RefusedFieldKind.ReasoningEffort,
            RefusedFieldKind.Thinking,
            RefusedFieldKind.CacheControl,
        ]);

        Assert.False(patch.IsEmpty);
        Assert.Equal(false, patch.SupportsUsageInStreaming);
        Assert.Equal(false, patch.SupportsToolChoiceAuto);
        Assert.Equal(false, patch.SupportsReasoningEffort);
        Assert.Equal("none", patch.ThinkingFormat);
        Assert.Equal(false, patch.SupportsCacheControl);
        Assert.True(patch.UsageUnreported);

        var withoutStream = RefusedFieldFallback.BuildCompatPatch([RefusedFieldKind.ToolChoice]);
        Assert.False(withoutStream.UsageUnreported);
        Assert.Equal(false, withoutStream.SupportsToolChoiceAuto);
        Assert.Null(withoutStream.SupportsUsageInStreaming);
    }

    [Fact]
    public void RefusedFieldMemory_IsolatesByFingerprintAndWireModel_AndInvalidatesOnForgetOrSolidify()
    {
        var memory = new RefusedFieldMemory();
        memory.Record("gw", "fp-1", "model-a", "wire-a", [RefusedFieldKind.StreamOptions]);
        memory.Record("gw", "fp-1", "model-b", "wire-b", [RefusedFieldKind.ToolChoice]);

        Assert.Equal([RefusedFieldKind.StreamOptions], memory.GetDropped("gw", "fp-1", "wire-a").ToArray());
        Assert.Equal([RefusedFieldKind.ToolChoice], memory.GetDropped("gw", "fp-1", "wire-b").ToArray());
        Assert.Empty(memory.GetDropped("gw", "fp-2", "wire-a"));
        Assert.Empty(memory.GetDropped("gw", "fp-1", "wire-c"));

        Assert.Empty(memory.GetDropped("other", "fp-1", "wire-a"));
        memory.Record("other", "fp-1", "model-a", "wire-a", [RefusedFieldKind.CacheControl]);

        // Solidifying wire-a removes wire-a and rebinds untouched sibling wire-b to new fingerprint
        memory.RebindRouteAfterSolidify("gw", "fp-1", "fp-2", "wire-a");
        Assert.Empty(memory.GetDropped("gw", "fp-1", "wire-a"));
        Assert.Empty(memory.GetDropped("gw", "fp-2", "wire-a"));
        Assert.Equal([RefusedFieldKind.ToolChoice], memory.GetDropped("gw", "fp-2", "wire-b").ToArray());
        var snap = Assert.Single(memory.SnapshotForRoute("gw", "fp-2"));
        Assert.Equal("model-b", snap.ModelId);

        // ForgetRoute clears everything for that route
        memory.ForgetRoute("gw");
        Assert.Empty(memory.GetDropped("gw", "fp-2", "wire-b"));
        Assert.Empty(memory.SnapshotForRoute("gw", "fp-2"));
        Assert.Equal([RefusedFieldKind.CacheControl], memory.GetDropped("other", "fp-1", "wire-a").ToArray());
    }

    [Fact]
    public void SyntheticFaultProbe_AdversarialErrorBodyCompletesFastAndNeverLeaksText()
    {
        // Adversarial repetitive quotes/brackets designed to catch catastrophic regex backtracking
        var adversarial = new string('"', 1500) + new string('[', 1500) + "not support parameters: " + new string('\'', 1500);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var fields = RefusedFieldFallback.DetectUnsupportedFields(400, adversarial);
        sw.Stop();

        Assert.Empty(fields);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Regex took too long: {sw.Elapsed}");
    }
}
