using System.Text.Json;

namespace Longe.Agent;

// D-30. Ported from longe-legacy 7d9f6a6 src/Longe.Llm/ModelDescriptor.cs and
// src/Longe.Llm.Providers/ProviderTypes.cs (MIT, see Legacy/LICENSE), trimmed to the fields
// this workbench sends. The built-in catalogue follows DSH bb6cdc3 packages/llm/llm-deepseek/src/models.ts.

/// <summary>One model's resolved descriptor.</summary>
internal sealed record ModelDescriptor(string Id,int ContextTokens,int MaxOutputTokens,
    IReadOnlyList<string> InputModalities,IReadOnlyList<string> ReasoningEfforts)
{
    public string Name { get; init; }=Id;
    public string? Description { get; init; }
    public string? DefaultReasoningEffort { get; init; }
    /// <summary>D-66: default picker visibility before the user's explicit override.</summary>
    public bool DefaultEnabled { get; init; }=true;
    /// <summary>D-114 (#304): optional per-model single-side image pixel limit (64..8192).</summary>
    public int? MaxImageDimension { get; init; }
}

/// <summary>Wire families the multi-provider adapter speaks.</summary>
internal enum ProviderKind { DeepSeek, OpenAi, Anthropic, OpenAiCompatible }

internal static class Protocols
{
    internal const string Chat="openai-completions", Messages="anthropic-messages";
    internal static bool Known(string api)=>api is Chat or Messages;
}

/// <summary>
/// Per-route and per-model wire switches (legacy LlmCompat, pi-ai compat). Unknown keys from the
/// shipped templates are accepted and ignored; only the listed ones change the request.
/// </summary>
internal sealed record LlmCompat
{
    public bool? SupportsDeveloperRole { get; init; }
    public bool? SupportsReasoningEffort { get; init; }

    // DeepSeek can still try effort when the thinking switch alone was refused.
    // Keep that protocol default distinct from an explicit user requirement.
    internal bool EffortWithoutThinking(ProviderKind kind)=>SupportsReasoningEffort ?? (kind==ProviderKind.DeepSeek);
    public bool? SupportsUsageInStreaming { get; init; }
    public bool? SupportsToolChoiceAuto { get; init; }
    public bool? SupportsCacheControl { get; init; }
    public bool? RequiresReasoningContentOnAssistantMessages { get; init; }
    public string? MaxTokensField { get; init; }
    public string? ThinkingFormat { get; init; }

    internal static readonly string[] Ignored=["supportsStore","supportsLongCacheRetention","supportsStrictMode",
        "forceAdaptiveThinking","cacheControlFormat","supportsEagerToolInputStreaming","supportsCacheControlOnTools",
        "supportsTemperature","allowEmptySignature","supportsMaxEffort","supportsStrictTools"];

    internal LlmCompat Overlay(LlmCompat? top)=>top==null ? this : new()
    {
        SupportsDeveloperRole=top.SupportsDeveloperRole ?? SupportsDeveloperRole,
        SupportsReasoningEffort=top.SupportsReasoningEffort ?? SupportsReasoningEffort,
        SupportsUsageInStreaming=top.SupportsUsageInStreaming ?? SupportsUsageInStreaming,
        SupportsToolChoiceAuto=top.SupportsToolChoiceAuto ?? SupportsToolChoiceAuto,
        SupportsCacheControl=top.SupportsCacheControl ?? SupportsCacheControl,
        RequiresReasoningContentOnAssistantMessages=top.RequiresReasoningContentOnAssistantMessages ??
            RequiresReasoningContentOnAssistantMessages,
        MaxTokensField=top.MaxTokensField ?? MaxTokensField,
        ThinkingFormat=top.ThinkingFormat ?? ThinkingFormat
    };

    internal static LlmCompat Parse(JsonElement node,string where)
    {
        if (node.ValueKind!=JsonValueKind.Object) throw ProviderSettings.Invalid(where+" compat must be an object");
        bool? Flag(string name)=>node.TryGetProperty(name,out var v) ? v.ValueKind switch
        {
            JsonValueKind.True=>true, JsonValueKind.False=>false,
            _=>throw ProviderSettings.Invalid(where+" compat."+name+" must be a boolean")
        } : null;
        string? Text(string name)=>node.TryGetProperty(name,out var v) ? v.ValueKind==JsonValueKind.String ? v.GetString() :
            throw ProviderSettings.Invalid(where+" compat."+name+" must be a string") : null;
        foreach (var p in node.EnumerateObject())
            if (p.Name is not ("supportsDeveloperRole" or "supportsReasoningEffort" or "supportsUsageInStreaming" or
                "supportsToolChoiceAuto" or "supportsCacheControl" or
                "requiresReasoningContentOnAssistantMessages" or "maxTokensField" or "thinkingFormat") &&
                !Ignored.Contains(p.Name))
                throw ProviderSettings.Invalid(where+" compat has unknown key "+p.Name);
        var field=Text("maxTokensField");
        if (field is not (null or "max_tokens" or "max_completion_tokens"))
            throw ProviderSettings.Invalid(where+" compat.maxTokensField is not supported");
        return new()
        {
            SupportsDeveloperRole=Flag("supportsDeveloperRole"),SupportsReasoningEffort=Flag("supportsReasoningEffort"),
            SupportsUsageInStreaming=Flag("supportsUsageInStreaming"),
            SupportsToolChoiceAuto=Flag("supportsToolChoiceAuto"),
            SupportsCacheControl=Flag("supportsCacheControl"),
            RequiresReasoningContentOnAssistantMessages=Flag("requiresReasoningContentOnAssistantMessages"),
            MaxTokensField=field,ThinkingFormat=Text("thinkingFormat")
        };
    }

    internal object? Describe()=>this==new LlmCompat() ? null : new
    {
        supportsDeveloperRole=SupportsDeveloperRole,supportsReasoningEffort=SupportsReasoningEffort,
        supportsUsageInStreaming=SupportsUsageInStreaming,
        supportsToolChoiceAuto=SupportsToolChoiceAuto,
        supportsCacheControl=SupportsCacheControl,
        requiresReasoningContentOnAssistantMessages=RequiresReasoningContentOnAssistantMessages,
        maxTokensField=MaxTokensField,thinkingFormat=ThinkingFormat
    };

    internal System.Text.Json.Nodes.JsonObject ToJsonObject()
    {
        var obj=new System.Text.Json.Nodes.JsonObject();
        if (SupportsDeveloperRole!=null) obj["supportsDeveloperRole"]=SupportsDeveloperRole.Value;
        if (SupportsReasoningEffort!=null) obj["supportsReasoningEffort"]=SupportsReasoningEffort.Value;
        if (SupportsUsageInStreaming!=null) obj["supportsUsageInStreaming"]=SupportsUsageInStreaming.Value;
        if (SupportsToolChoiceAuto!=null) obj["supportsToolChoiceAuto"]=SupportsToolChoiceAuto.Value;
        if (SupportsCacheControl!=null) obj["supportsCacheControl"]=SupportsCacheControl.Value;
        if (RequiresReasoningContentOnAssistantMessages!=null)
            obj["requiresReasoningContentOnAssistantMessages"]=RequiresReasoningContentOnAssistantMessages.Value;
        if (MaxTokensField!=null) obj["maxTokensField"]=MaxTokensField;
        if (ThinkingFormat!=null) obj["thinkingFormat"]=ThinkingFormat;
        return obj;
    }
}

/// <summary>One route's provider settings. Credentials are never part of a profile (R-8).</summary>
internal sealed record ProviderProfile
{
    // Upstream pi-ai DEFAULT_CONTEXT_WINDOW / DEFAULT_MAX_TOKENS, as in longe-legacy and DSH.
    internal const int FallbackContextWindow=1_000_000;
    internal const int FallbackMaxOutputTokens=128_000;

    public required string Route { get; init; }
    public string? DisplayName { get; init; }
    public ProviderKind Kind { get; init; }
    public required string Api { get; init; }
    public string? BaseUrl { get; init; }
    public IReadOnlyDictionary<string,string> Headers { get; init; }=new Dictionary<string,string>(StringComparer.Ordinal);
    /// <summary>Models listed by this route's settings; null falls back to the template, then the kind.</summary>
    public IReadOnlyList<ModelDescriptor>? Models { get; init; }
    public IReadOnlyDictionary<string,string> ModelMap { get; init; }=new Dictionary<string,string>(StringComparer.Ordinal);
    public int? DefaultMaxOutputTokens { get; init; }
    public int? DefaultContextWindow { get; init; }
    /// <summary>D-114 (#304): optional provider-level default single-side image pixel limit (64..8192).</summary>
    public int? DefaultMaxImageDimension { get; init; }
    public LlmCompat? Compat { get; init; }
    public IReadOnlyDictionary<string,LlmCompat> ModelCompat { get; init; }=new Dictionary<string,LlmCompat>(StringComparer.Ordinal);
    /// <summary>R-9: normal mode only; zero disables automatic retries for this route.</summary>
    public int MaxRetries { get; init; }=5;
    public string? Template { get; init; }
    /// <summary>M11 R-1 §2 (#215): Optional explicit egress trust tier for private/enterprise cloud endpoints.</summary>
    public Longe.Agent.Core.Ports.EgressTrustLevel? EgressTrustLevel { get; init; }
    /// <summary>Paused by the user: nothing new is sent to it, the saved key stays.</summary>
    public bool Suspended { get; init; }
    /// <summary>D-66: blocked from every new route, including groups; existing tasks keep working.</summary>
    public IReadOnlyList<string> DisabledModels { get; init; }=[];
    /// <summary>Explicit picker-visibility overrides; absent entries follow DefaultEnabled.</summary>
    public IReadOnlyDictionary<string,bool> ModelVisibility { get; init; }=
        new Dictionary<string,bool>(StringComparer.Ordinal);
    public bool IsVisible(ModelDescriptor model)=>
        !ModelVisibility.TryGetValue(model.Id,out var visible) ? model.DefaultEnabled : visible;
    /// <summary>Digest of the route's own settings entry; a change revokes tasks bound to it.</summary>
    public string Fingerprint { get; init; }="";

    /// <summary>
    /// R-8. OpenCode Go answers 400 MissingSessionID to any inference without a conversation id,
    /// on both wires. OpenCode Zen and the other providers do not ask for one, so none is sent there.
    /// </summary>
    internal bool NeedsConversationId=>Template=="opencode-go" || EffectiveBaseUrl() is {Host:"opencode.ai"} url &&
        (url.AbsolutePath.StartsWith("/zen/go/",StringComparison.Ordinal) ||
            url.AbsolutePath.StartsWith("/inference/go/",StringComparison.Ordinal));

    public string Label=>DisplayName ?? ProviderTemplates.Find(Route)?.Name ?? ProviderDefaults.DisplayNameOf(Kind,Route);

    public LlmCompat ResolveCompat(string model)
    {
        var resolved=KindDefaults().Overlay(Compat);
        return ModelCompat.TryGetValue(model,out var modelCompat) ? resolved.Overlay(modelCompat) : resolved;
    }

    /// <summary>
    /// Explicitly declared compat from user settings and/or shipped template (excludes implicit KindDefaults).
    /// Used by RefusedFieldFallback (#282) so explicit compat choices are never automatically overridden.
    /// </summary>
    public LlmCompat ExplicitCompat(string model)
    {
        var resolved=Compat ?? new LlmCompat();
        return ModelCompat.TryGetValue(model,out var modelCompat) ? resolved.Overlay(modelCompat) : resolved;
    }

    private LlmCompat KindDefaults()=>Kind switch
    {
        ProviderKind.OpenAi=>new() { ThinkingFormat="openai",MaxTokensField="max_completion_tokens" },
        ProviderKind.DeepSeek when Api==Protocols.Chat=>new() { ThinkingFormat="deepseek" },
        _=>new()
    };

    /// <summary>
    /// An absolute HTTPS URL, or plain HTTP only to this machine (local inference). No userinfo,
    /// query or fragment, so credentials can never be encoded into the address (R-8).
    /// </summary>
    public Uri EffectiveBaseUrl()
    {
        var value=BaseUrl ?? ProviderDefaults.BaseUrlFor(Kind) ??
            throw ProviderSettings.Invalid("route "+Route+" requires baseURL");
        return CheckUrl(value,Route);
    }

    internal static Uri CheckUrl(string value,string route)
    {
        if (!Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.UserInfo.Length!=0 || uri.Query.Length!=0 ||
            uri.Fragment.Length!=0 || value.Contains('{'))
            throw ProviderSettings.Invalid("route "+route+" has an invalid baseURL");
        if (uri.Scheme==Uri.UriSchemeHttps || uri.Scheme==Uri.UriSchemeHttp && uri.IsLoopback) return uri;
        throw ProviderSettings.Invalid("route "+route+" must use HTTPS unless it is on this machine");
    }
}

internal static class ProviderDefaults
{
    public static string? BaseUrlFor(ProviderKind kind)=>kind switch
    {
        ProviderKind.DeepSeek=>"https://api.deepseek.com/anthropic",
        ProviderKind.OpenAi=>"https://api.openai.com/v1",
        ProviderKind.Anthropic=>"https://api.anthropic.com",
        _=>null
    };

    public static string NameOf(ProviderKind kind)=>kind switch
    {
        ProviderKind.DeepSeek=>"deepseek", ProviderKind.OpenAi=>"openai", ProviderKind.Anthropic=>"anthropic",
        _=>"openai-compatible"
    };

    public static string DisplayNameOf(ProviderKind kind,string route)=>kind switch
    {
        ProviderKind.DeepSeek=>"DeepSeek", ProviderKind.OpenAi=>"OpenAI", ProviderKind.Anthropic=>"Anthropic",
        _=>route
    };

    public static string ApiOf(ProviderKind kind)=>kind is ProviderKind.DeepSeek or ProviderKind.Anthropic ?
        Protocols.Messages : Protocols.Chat;

    public static ProviderKind? Parse(string? text)=>text?.ToLowerInvariant() switch
    {
        "deepseek"=>ProviderKind.DeepSeek, "openai"=>ProviderKind.OpenAi, "anthropic"=>ProviderKind.Anthropic,
        "openai-compatible" or "custom"=>ProviderKind.OpenAiCompatible,
        null=>null,
        _=>throw ProviderSettings.Invalid("unknown kind "+text)
    };

    public static IReadOnlyList<ProviderKind> All { get; }=
        [ProviderKind.DeepSeek,ProviderKind.OpenAi,ProviderKind.Anthropic,ProviderKind.OpenAiCompatible];
}

/// <summary>Built-in catalogues. OpenAI-compatible routes list only the models they declare.</summary>
internal static class ModelCatalog
{
    private static readonly ModelDescriptor[] DeepSeekModels=
    [
        new("deepseek-flash",1_048_576,256_000,["text","image"],["off","low","high","max"])
            { Name="DeepSeek-V4.1-Flash",DefaultReasoningEffort="high" },
        new("deepseek-v4-pro",1_048_576,256_000,["text"],["off","low","high","max"])
        {
            Name="DeepSeek-V4-Pro",DefaultReasoningEffort="high",
            Description="Stronger agentic coding, knowledge, and difficult reasoning; suited to complex or quality-critical tasks at higher cost."
        }
    ];

    // D-114 (#304): above 2048 px a side OpenAI does not refuse, it shrinks. Longe refuses instead of losing detail silently
    // (https://developers.openai.com/api/docs/guides/images-vision).
    private static readonly ModelDescriptor[] OpenAiModels=
    [
        new("gpt-4o",128_000,16_384,["text","image"],[]) { MaxImageDimension=2048 },
        new("gpt-4o-mini",128_000,16_384,["text","image"],[]) { MaxImageDimension=2048 },
        new("o3",200_000,100_000,["text","image"],["low","medium","high"]) { DefaultReasoningEffort="medium",MaxImageDimension=2048 }
    ];

    // D-114 (#304): Anthropic Claude vision single-side limit 8000 px within 20 images/request
    // (https://platform.claude.com/docs/en/build-with-claude/vision).
    private static readonly ModelDescriptor[] AnthropicModels=
    [
        new("claude-sonnet-4-5",200_000,64_000,["text","image"],["low","medium","high"]) { MaxImageDimension=8000 },
        new("claude-opus-5",200_000,64_000,["text","image"],["low","medium","high"]) { MaxImageDimension=8000 },
        new("claude-haiku-4-5",200_000,16_000,["text","image"],[]) { MaxImageDimension=8000 }
    ];

    public static IReadOnlyList<ModelDescriptor>? CatalogFor(ProviderKind kind)=>kind switch
    {
        ProviderKind.DeepSeek=>DeepSeekModels, ProviderKind.OpenAi=>OpenAiModels,
        ProviderKind.Anthropic=>AnthropicModels, _=>null
    };

    /// <summary>The route's own list, else its template's, else its kind's built-in list.</summary>
    public static IReadOnlyList<ModelDescriptor> ConfiguredCatalog(ProviderProfile profile)
    {
        var template=profile.Template==null ? null : ProviderTemplates.Find(profile.Template);
        return profile.Models ?? (template is {Models.Count:>0} ? template.Models : null) ??
            CatalogFor(profile.Kind) ?? [];
    }

    private static bool SwitchOnly(ProviderKind kind,LlmCompat compat)=>
        kind==ProviderKind.DeepSeek && compat.SupportsReasoningEffort==false &&
        compat.ThinkingFormat is null or "deepseek";

    // An existing positive effort means enabled, even if its numeric nearest neighbour is off.
    public static string? EffectiveEffort(ProviderProfile profile,ModelDescriptor model,string wanted)
    {
        if (SwitchOnly(profile.Kind,profile.ResolveCompat(model.Id)))
        {
            var disabled=wanted is "off" or "none";
            return model.ReasoningEfforts.FirstOrDefault(level=>(level is "off" or "none")==disabled)
                ?? model.ReasoningEfforts.FirstOrDefault();
        }
        return ModelGroup.Nearest(wanted,model.ReasoningEfforts);
    }

    // Capability overrides affect routing and presentation only. Persist the original descriptors.
    public static IReadOnlyList<ModelDescriptor> CatalogFor(ProviderProfile profile)
    {
        return ConfiguredCatalog(profile).Select(model=>{
            var compat=profile.ResolveCompat(model.Id);
            // With only a binary switch left, expose at most one configured level for each state.
            if (SwitchOnly(profile.Kind,compat))
            {
                var levels=model.ReasoningEfforts;
                var off=levels.FirstOrDefault(level=>level is "off" or "none");
                var on=model.DefaultReasoningEffort is not (null or "off" or "none")
                    ? model.DefaultReasoningEffort : levels.FirstOrDefault(level=>level is not ("off" or "none"));
                var choices=levels.Where(level=>level==off || level==on).ToArray();
                return model with
                {
                    ReasoningEfforts=choices,
                    DefaultReasoningEffort=choices.Length==1 ? choices[0] : model.DefaultReasoningEffort
                };
            }
            var effortDisabled=profile.Api==Protocols.Chat && compat.SupportsReasoningEffort==false &&
                compat.ThinkingFormat is null or "" or "none" or "openai";
            var thinkingDisabled=compat.ThinkingFormat=="none" && !compat.EffortWithoutThinking(profile.Kind);
            return effortDisabled || thinkingDisabled
                ? model with { ReasoningEfforts=[],DefaultReasoningEffort=null } : model;
        }).ToArray();
    }

    /// <summary>Resolves a listed model. An unlisted model is not routable.</summary>
    public static ModelDescriptor? Resolve(ProviderProfile profile,string model)=>
        CatalogFor(profile).FirstOrDefault(m=>m.Id==model);

    /// <summary>The provider's own id after the route's logical replacement.</summary>
    public static string WireId(ProviderProfile profile,string model)=>
        profile.ModelMap.TryGetValue(model,out var replacement) ? replacement : model;

    /// <summary>
    /// D-114 (#304). Resolves the effective single-side image pixel limit for one model on one route:
    /// 1) model.MaxImageDimension -> 2) profile.DefaultMaxImageDimension ->
    /// 3) template/provider built-in default (Anthropic 8000, OpenAI 2048, Gemini 3072) ->
    /// 4) conservative default 2048.
    /// </summary>
    public static int EffectiveMaxImageDimension(ProviderProfile profile,ModelDescriptor model)
    {
        if (model.MaxImageDimension is { } modelLimit) return modelLimit;
        if (profile.DefaultMaxImageDimension is { } profileLimit) return profileLimit;
        if (profile.Template!=null && ProviderTemplates.Find(profile.Template)?.DefaultMaxImageDimension is { } templateLimit)
            return templateLimit;
        if (profile.Kind==ProviderKind.Anthropic) return 8000;
        if (profile.Kind==ProviderKind.OpenAi) return 2048;
        if (profile.Template=="google-gemini-api") return 3072;
        return Attachments.DefaultMaxImageDimension;
    }
}
