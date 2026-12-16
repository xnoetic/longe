using System.Text.Json;

namespace Longe.Llm;

/// <summary>
/// 一条 route/model 的 wire 兼容开关集合（pi-ai compat 的 Longe 投影）。字段按
/// openai-completions / openai-responses / anthropic-messages / bedrock 四种协议分组
/// （<see cref="LlmCompatGates"/>）；未设置的字段继承 route 默认，全部未设置时使用
/// 每 kind 的内置默认。withheld 字段由已命名 vendor 的目录自动设置，手写路由不得覆盖。
/// </summary>
public sealed record LlmCompat
{
    /// <summary>Whether the protocol accepts a store/conversation id.</summary>
    public bool? SupportsStore { get; init; }

    /// <summary>Whether a developer-role system message is honored.</summary>
    public bool? SupportsDeveloperRole { get; init; }

    /// <summary>Whether <c>reasoning_effort</c> is accepted.</summary>
    public bool? SupportsReasoningEffort { get; init; }

    /// <summary>Whether streamed chunks carry usage.</summary>
    public bool? SupportsUsageInStreaming { get; init; }

    /// <summary>Output-cap field spelling: <c>max_tokens</c> or <c>max_completion_tokens</c>.</summary>
    public string? MaxTokensField { get; init; }

    /// <summary>Whether tool-result messages must repeat the tool name.</summary>
    public bool? RequiresToolResultName { get; init; }

    /// <summary>Whether an assistant message must follow each tool result.</summary>
    public bool? RequiresAssistantAfterToolResult { get; init; }

    /// <summary>
    /// Whether a tool-result tail must be followed by a user turn. Ollama 0.40 的
    /// <c>/v1/chat/completions</c>（qwen3.x renderer）要求最后一条消息是 user，标准
    /// tool-loop 续轮（assistant tool_calls + role=tool）会 500
    /// <c>no user query found in messages</c>；置 true 时 wire 追加一条 <c>(continue)</c> 用户占位。
    /// </summary>
    public bool? RequiresUserAfterToolResult { get; init; }

    /// <summary>Whether thinking is transported as plain text.</summary>
    public bool? RequiresThinkingAsText { get; init; }

    /// <summary>Whether assistant history must echo <c>reasoning_content</c> every turn.</summary>
    public bool? RequiresReasoningContentOnAssistantMessages { get; init; }

    /// <summary>Reasoning-dispatch wire format; one of <see cref="LlmCompatValues.ThinkingFormats"/>.</summary>
    public string? ThinkingFormat { get; init; }

    /// <summary>Chat-template variables injected with reasoning dispatch.</summary>
    public IReadOnlyDictionary<string, CompatChatTemplateKwarg>? ChatTemplateKwargs { get; init; }

    /// <summary>Whether strict schema mode is accepted.</summary>
    public bool? SupportsStrictMode { get; init; }

    /// <summary>Prompt-cache marker convention; one of <see cref="LlmCompatValues.CacheControlFormats"/>.</summary>
    public string? CacheControlFormat { get; init; }

    /// <summary>Whether long prompt-cache retention is accepted.</summary>
    public bool? SupportsLongCacheRetention { get; init; }

    /// <summary>Whether tool-input streaming can start eagerly.</summary>
    public bool? SupportsEagerToolInputStreaming { get; init; }

    /// <summary>Whether tool declarations accept cache-control markers.</summary>
    public bool? SupportsCacheControlOnTools { get; init; }

    /// <summary>Whether temperature is accepted; false omits it from the wire.</summary>
    public bool? SupportsTemperature { get; init; }

    /// <summary>Whether thinking must be forced adaptive.</summary>
    public bool? ForceAdaptiveThinking { get; init; }

    /// <summary>
    /// Whether the endpoint accepts <c>output_config.effort: "max"</c> in the adaptive-thinking
    /// branch. When false or unset, the top tier maps to <c>"high"</c> (pi-ai 语义：
    /// extrahigh/xhigh/max 一律收敛为 high）；magpie 网关原生接受 <c>"max"</c> 并自行夹到
    /// 上游支持的最近档位。
    /// </summary>
    public bool? SupportsMaxEffort { get; init; }

    /// <summary>Whether an empty thinking signature is legal.</summary>
    public bool? AllowEmptySignature { get; init; }

    /// <summary>Whether strict tool schemas are accepted.</summary>
    public bool? SupportsStrictTools { get; init; }

    /// <summary>把 route 与 model 的 compat 按字段合并（model 覆盖 route）。</summary>
    public LlmCompat Overlay(LlmCompat? overrides)
    {
        if (overrides is null)
        {
            return this;
        }

        return new LlmCompat
        {
            SupportsStore = overrides.SupportsStore ?? SupportsStore,
            SupportsDeveloperRole = overrides.SupportsDeveloperRole ?? SupportsDeveloperRole,
            SupportsReasoningEffort = overrides.SupportsReasoningEffort ?? SupportsReasoningEffort,
            SupportsUsageInStreaming = overrides.SupportsUsageInStreaming ?? SupportsUsageInStreaming,
            MaxTokensField = overrides.MaxTokensField ?? MaxTokensField,
            RequiresToolResultName = overrides.RequiresToolResultName ?? RequiresToolResultName,
            RequiresAssistantAfterToolResult =
                overrides.RequiresAssistantAfterToolResult ?? RequiresAssistantAfterToolResult,
            RequiresUserAfterToolResult =
                overrides.RequiresUserAfterToolResult ?? RequiresUserAfterToolResult,
            RequiresThinkingAsText = overrides.RequiresThinkingAsText ?? RequiresThinkingAsText,
            RequiresReasoningContentOnAssistantMessages =
                overrides.RequiresReasoningContentOnAssistantMessages
                    ?? RequiresReasoningContentOnAssistantMessages,
            ThinkingFormat = overrides.ThinkingFormat ?? ThinkingFormat,
            ChatTemplateKwargs = overrides.ChatTemplateKwargs ?? ChatTemplateKwargs,
            SupportsStrictMode = overrides.SupportsStrictMode ?? SupportsStrictMode,
            CacheControlFormat = overrides.CacheControlFormat ?? CacheControlFormat,
            SupportsLongCacheRetention =
                overrides.SupportsLongCacheRetention ?? SupportsLongCacheRetention,
            SupportsEagerToolInputStreaming =
                overrides.SupportsEagerToolInputStreaming ?? SupportsEagerToolInputStreaming,
            SupportsCacheControlOnTools =
                overrides.SupportsCacheControlOnTools ?? SupportsCacheControlOnTools,
            SupportsTemperature = overrides.SupportsTemperature ?? SupportsTemperature,
            ForceAdaptiveThinking = overrides.ForceAdaptiveThinking ?? ForceAdaptiveThinking,
            SupportsMaxEffort = overrides.SupportsMaxEffort ?? SupportsMaxEffort,
            AllowEmptySignature = overrides.AllowEmptySignature ?? AllowEmptySignature,
            SupportsStrictTools = overrides.SupportsStrictTools ?? SupportsStrictTools,
        };
    }
}

/// <summary>一个 chat-template 变量的注入值：字面布尔、空（off），或 <c>$var</c> 引用。</summary>
public sealed record CompatChatTemplateKwarg
{
    /// <summary>Creates a literal kwarg.</summary>
    public CompatChatTemplateKwarg(bool? literal)
    {
        Literal = literal;
        Var = null;
        OmitWhenOff = false;
    }

    /// <summary>Creates a request-state placeholder reference.</summary>
    public CompatChatTemplateKwarg(string variable, bool omitWhenOff)
    {
        ArgumentException.ThrowIfNullOrEmpty(variable);
        Literal = null;
        Var = variable;
        OmitWhenOff = omitWhenOff;
    }

    /// <summary>Gets the literal value, when this kwarg is one.</summary>
    public bool? Literal { get; }

    /// <summary>Gets the placeholder variable name, when this kwarg is one.</summary>
    public string? Var { get; }

    /// <summary>Gets whether an off-value omits the kwarg entirely.</summary>
    public bool OmitWhenOff { get; }
}

/// <summary>compat 枚举字段的合法取值。</summary>
public static class LlmCompatValues
{
    /// <summary>maxTokensField 的合法拼写。</summary>
    public static readonly IReadOnlyList<string> MaxTokensFields = ["max_tokens", "max_completion_tokens"];

    /// <summary>thinkingFormat 的合法取值。</summary>
    public static readonly IReadOnlyList<string> ThinkingFormats =
    [
        "openai", "deepseek", "openrouter", "together", "zai", "qwen",
        "chat-template", "qwen-chat-template", "string-thinking", "ant-ling",
    ];

    /// <summary>cacheControlFormat 的合法取值。</summary>
    public static readonly IReadOnlyList<string> CacheControlFormats = ["anthropic"];

    /// <summary>chatTemplateKwargs 可引用的请求状态占位符。</summary>
    public static readonly IReadOnlyList<string> ChatTemplateVars =
        ["messages", "tools", "thinking_level"];
}

/// <summary>compat 字段在每种 wire 协议上的处置：offered 或 withheld。</summary>
public enum LlmCompatDisposition
{
    /// <summary>手写 route/model 可以设置。</summary>
    Offer,

    /// <summary>已命名 vendor 的目录自动设置；手写路由不得覆盖。</summary>
    Withhold,
}

/// <summary>
/// 四种协议分组的 compat gate（与固定基线 pi-ai 的 disposition 表一致）。
/// 拒绝值缺失（null）字段、withheld 字段与未知字段；model 级 compat 只接受其协议
/// offered 的字段。
/// </summary>
public static class LlmCompatGates
{
    private const LlmCompatDisposition Offer = LlmCompatDisposition.Offer;
    private const LlmCompatDisposition Withhold = LlmCompatDisposition.Withhold;

    /// <summary>openai-completions 协议分组。</summary>
    public static readonly IReadOnlyDictionary<string, LlmCompatDisposition> OpenAiCompletions =
        new Dictionary<string, LlmCompatDisposition>
        {
            ["supportsStore"] = Offer,
            ["supportsDeveloperRole"] = Offer,
            ["supportsReasoningEffort"] = Offer,
            ["supportsUsageInStreaming"] = Offer,
            ["maxTokensField"] = Offer,
            ["requiresToolResultName"] = Offer,
            ["requiresAssistantAfterToolResult"] = Offer,
            ["requiresUserAfterToolResult"] = Offer,
            ["requiresThinkingAsText"] = Offer,
            ["requiresReasoningContentOnAssistantMessages"] = Offer,
            ["thinkingFormat"] = Offer,
            ["chatTemplateKwargs"] = Offer,
            ["supportsStrictMode"] = Offer,
            ["cacheControlFormat"] = Offer,
            ["supportsLongCacheRetention"] = Offer,
            ["openRouterRouting"] = Withhold,
            ["vercelGatewayRouting"] = Withhold,
            ["zaiToolStream"] = Withhold,
            ["supportsOpenAIGrammarTools"] = Withhold,
            ["sendSessionAffinityHeaders"] = Withhold,
            ["deferredToolsMode"] = Withhold,
            ["sessionAffinityFormat"] = Withhold,
        };

    /// <summary>openai-responses 协议分组（三种 Responses 变体共享）。</summary>
    public static readonly IReadOnlyDictionary<string, LlmCompatDisposition> OpenAiResponses =
        new Dictionary<string, LlmCompatDisposition>
        {
            ["supportsDeveloperRole"] = Offer,
            ["supportsStrictMode"] = Offer,
            ["supportsLongCacheRetention"] = Offer,
            ["sessionAffinityFormat"] = Withhold,
            ["supportsOpenAIGrammarTools"] = Withhold,
            ["supportsToolSearch"] = Withhold,
            ["supportsExplicitPromptCacheMode"] = Withhold,
        };

    /// <summary>anthropic-messages 协议分组。</summary>
    public static readonly IReadOnlyDictionary<string, LlmCompatDisposition> AnthropicMessages =
        new Dictionary<string, LlmCompatDisposition>
        {
            ["supportsEagerToolInputStreaming"] = Offer,
            ["supportsLongCacheRetention"] = Offer,
            ["supportsCacheControlOnTools"] = Offer,
            ["supportsReasoningEffort"] = Offer,
            ["supportsTemperature"] = Offer,
            ["forceAdaptiveThinking"] = Offer,
            ["supportsMaxEffort"] = Offer,
            ["allowEmptySignature"] = Offer,
            ["supportsStrictTools"] = Offer,
            ["sendSessionAffinityHeaders"] = Withhold,
            ["supportsToolReferences"] = Withhold,
        };

    /// <summary>bedrock-converse-stream 协议分组。</summary>
    public static readonly IReadOnlyDictionary<string, LlmCompatDisposition> BedrockConverseStream =
        new Dictionary<string, LlmCompatDisposition>
        {
            ["supportsStrictMode"] = Offer,
        };

    /// <summary>按协议名取 gate；未知协议返回 null（不接受任何 compat）。</summary>
    public static IReadOnlyDictionary<string, LlmCompatDisposition>? For(string protocol)
        => protocol switch
        {
            "openai-completions" => OpenAiCompletions,
            "openai-responses" => OpenAiResponses,
            "anthropic-messages" => AnthropicMessages,
            "bedrock-converse-stream" => BedrockConverseStream,
            _ => null,
        };
}

/// <summary>从 Settings/composition JSON 解析并校验 compat；拒绝未知、null 与 withheld 字段。</summary>
public static class LlmCompatParser
{
    /// <summary>解析 route 或 model 级 compat。未知协议字段直接报错。</summary>
    public static LlmCompat Parse(string protocol, JsonElement node, string route, string? model)
    {
        var gate = LlmCompatGates.For(protocol)
            ?? throw new LlmException(
                $"route \"{route}\" uses protocol \"{protocol}\" which takes no compat",
                LlmErrorCodes.InvalidRequest);
        if (node.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException(
                $"route \"{route}\" compat must be an object", LlmErrorCodes.InvalidRequest);
        }

        var where = model is null ? $"route \"{route}\"" : $"route \"{route}\" model \"{model}\"";
        var compat = new LlmCompat();
        foreach (var property in node.EnumerateObject())
        {
            if (!gate.TryGetValue(property.Name, out var disposition))
            {
                throw new LlmException(
                    $"{where} sets unknown compat field \"{property.Name}\" for protocol \"{protocol}\"",
                    LlmErrorCodes.InvalidRequest);
            }

            if (disposition == LlmCompatDisposition.Withhold)
            {
                throw new LlmException(
                    $"{where} sets withheld compat field \"{property.Name}\"; named-vendor routes "
                        + "carry it in the installed catalog",
                    LlmErrorCodes.InvalidRequest);
            }

            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                throw new LlmException(
                    $"{where} sets compat field \"{property.Name}\" without a value",
                    LlmErrorCodes.InvalidRequest);
            }

            compat = Apply(compat, property.Name, property.Value, where);
        }

        return compat;
    }

    private static LlmCompat Apply(LlmCompat compat, string field, JsonElement value, string where)
    {
        switch (field)
        {
            case "supportsStore":
                return compat with { SupportsStore = RequireBool(value, field, where) };
            case "supportsDeveloperRole":
                return compat with { SupportsDeveloperRole = RequireBool(value, field, where) };
            case "supportsReasoningEffort":
                return compat with { SupportsReasoningEffort = RequireBool(value, field, where) };
            case "supportsUsageInStreaming":
                return compat with { SupportsUsageInStreaming = RequireBool(value, field, where) };
            case "maxTokensField":
                return compat with
                {
                    MaxTokensField = RequireMember(value, field, LlmCompatValues.MaxTokensFields, where),
                };
            case "requiresToolResultName":
                return compat with { RequiresToolResultName = RequireBool(value, field, where) };
            case "requiresAssistantAfterToolResult":
                return compat with
                {
                    RequiresAssistantAfterToolResult = RequireBool(value, field, where),
                };
            case "requiresUserAfterToolResult":
                return compat with
                {
                    RequiresUserAfterToolResult = RequireBool(value, field, where),
                };
            case "requiresThinkingAsText":
                return compat with { RequiresThinkingAsText = RequireBool(value, field, where) };
            case "requiresReasoningContentOnAssistantMessages":
                return compat with
                {
                    RequiresReasoningContentOnAssistantMessages = RequireBool(value, field, where),
                };
            case "thinkingFormat":
                return compat with
                {
                    ThinkingFormat = RequireMember(value, field, LlmCompatValues.ThinkingFormats, where),
                };
            case "chatTemplateKwargs":
                return compat with { ChatTemplateKwargs = ParseKwargs(value, where) };
            case "supportsStrictMode":
                return compat with { SupportsStrictMode = RequireBool(value, field, where) };
            case "cacheControlFormat":
                return compat with
                {
                    CacheControlFormat = RequireMember(
                        value, field, LlmCompatValues.CacheControlFormats, where),
                };
            case "supportsLongCacheRetention":
                return compat with { SupportsLongCacheRetention = RequireBool(value, field, where) };
            case "supportsEagerToolInputStreaming":
                return compat with
                {
                    SupportsEagerToolInputStreaming = RequireBool(value, field, where),
                };
            case "supportsCacheControlOnTools":
                return compat with { SupportsCacheControlOnTools = RequireBool(value, field, where) };
            case "supportsTemperature":
                return compat with { SupportsTemperature = RequireBool(value, field, where) };
            case "forceAdaptiveThinking":
                return compat with { ForceAdaptiveThinking = RequireBool(value, field, where) };
            case "supportsMaxEffort":
                return compat with { SupportsMaxEffort = RequireBool(value, field, where) };
            case "allowEmptySignature":
                return compat with { AllowEmptySignature = RequireBool(value, field, where) };
            case "supportsStrictTools":
                return compat with { SupportsStrictTools = RequireBool(value, field, where) };
            default:
                throw new LlmException(
                    $"{where} sets unhandled compat field \"{field}\"", LlmErrorCodes.InvalidRequest);
        }
    }

    private static bool RequireBool(JsonElement value, string field, string where)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        throw new LlmException($"{where} compat \"{field}\" must be a boolean", LlmErrorCodes.InvalidRequest);
    }

    private static string RequireMember(
        JsonElement value, string field, IReadOnlyList<string> allowed, string where)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (text is null || !allowed.Contains(text, StringComparer.Ordinal))
        {
            throw new LlmException(
                $"{where} compat \"{field}\" must be one of [{string.Join(", ", allowed)}]",
                LlmErrorCodes.InvalidRequest);
        }

        return text;
    }

    private static IReadOnlyDictionary<string, CompatChatTemplateKwarg> ParseKwargs(
        JsonElement value, string where)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException(
                $"{where} compat \"chatTemplateKwargs\" must be an object",
                LlmErrorCodes.InvalidRequest);
        }

        var result = new Dictionary<string, CompatChatTemplateKwarg>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            result[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.True => new CompatChatTemplateKwarg(true),
                JsonValueKind.False => new CompatChatTemplateKwarg(false),
                JsonValueKind.Null => new CompatChatTemplateKwarg(literal: null),
                JsonValueKind.Object => ParseKwargObject(property.Value, where),
                _ => throw new LlmException(
                    $"{where} chatTemplateKwargs[\"{property.Name}\"] must be a boolean, null, "
                        + "or a $var object",
                    LlmErrorCodes.InvalidRequest),
            };
        }

        return result;
    }

    private static CompatChatTemplateKwarg ParseKwargObject(JsonElement value, string where)
    {
        string? variable = null;
        var omitWhenOff = false;
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "$var" when property.Value.ValueKind == JsonValueKind.String:
                    variable = property.Value.GetString();
                    break;
                case "omitWhenOff" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    omitWhenOff = property.Value.GetBoolean();
                    break;
                default:
                    throw new LlmException(
                        $"{where} chatTemplateKwargs $var objects take \"$var\" and \"omitWhenOff\"",
                        LlmErrorCodes.InvalidRequest);
            }
        }

        if (variable is null
            || !LlmCompatValues.ChatTemplateVars.Contains(variable, StringComparer.Ordinal))
        {
            throw new LlmException(
                $"{where} chatTemplateKwargs \"$var\" must be one of "
                    + $"[{string.Join(", ", LlmCompatValues.ChatTemplateVars)}]",
                LlmErrorCodes.InvalidRequest);
        }

        return new CompatChatTemplateKwarg(variable, omitWhenOff);
    }
}
