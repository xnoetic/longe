using System.Net.Http.Headers;

namespace Longe.Agent;

/// <summary>
/// D-112, R-8, R-12 (#302). Bounded, sanitized provider request and trace identifiers extracted
/// from a closed per-provider allowlist of HTTP response headers.
/// </summary>
internal readonly record struct ProviderIds(string? RequestId,string? TraceId)
{
    internal bool Any=>RequestId!=null || TraceId!=null;
}

internal static class ProviderResponseIds
{
    internal const int MaxLength=128;

    private static readonly string[] DeepSeekRequestHeaders=["x-ds-request-id"];
    private static readonly string[] DeepSeekTraceHeaders=["x-ds-trace-id"];
    private static readonly string[] AnthropicRequestHeaders=["request-id"];
    private static readonly string[] OpenAiRequestHeaders=["x-request-id"];
    private static readonly string[] CompatibleMessagesRequestHeaders=["request-id","x-request-id"];
    private static readonly string[] EmptyHeaders=[];

    internal static (IReadOnlyList<string> RequestIdHeaders,IReadOnlyList<string> TraceIdHeaders)
        Allowlist(ProviderKind kind,string api)=>kind switch
        {
            ProviderKind.DeepSeek=>(DeepSeekRequestHeaders,DeepSeekTraceHeaders),
            ProviderKind.Anthropic=>(AnthropicRequestHeaders,EmptyHeaders),
            ProviderKind.OpenAi=>(OpenAiRequestHeaders,EmptyHeaders),
            ProviderKind.OpenAiCompatible=>(
                string.Equals(api,Protocols.Messages,StringComparison.Ordinal)
                    ? CompatibleMessagesRequestHeaders
                    : OpenAiRequestHeaders,
                EmptyHeaders),
            _ => (EmptyHeaders,EmptyHeaders)
        };

    internal static ProviderIds Extract(ProviderProfile profile,HttpResponseMessage response)=>
        Extract(profile.Kind,profile.Api,response.Headers);

    // Never enumerate or retain the full response header collection; query only the closed allowlist.
    internal static ProviderIds Extract(ProviderKind kind,string api,HttpResponseHeaders headers)
    {
        var (reqNames,traceNames)=Allowlist(kind,api);
        return new ProviderIds(FirstValid(headers,reqNames),FirstValid(headers,traceNames));
    }

    private static string? FirstValid(HttpResponseHeaders headers,IReadOnlyList<string> allowlist)
    {
        foreach (var name in allowlist)
        {
            if (!headers.TryGetValues(name,out var values)) continue;
            foreach (var raw in values)
            {
                if (Sanitize(raw) is { } clean) return clean;
            }
        }
        return null;
    }

    /// <summary>
    /// Trims leading/trailing HTTP linear whitespace (' ', '\t'), enforces length 1..128, and
    /// admits only printable non-whitespace ASCII characters in [A-Za-z0-9._:/+-=].
    /// Any oversized or non-conforming value (including CR/LF, spaces, HTML, or non-ASCII) is discarded as null.
    /// </summary>
    internal static string? Sanitize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var trimmed=raw.Trim(' ','\t');
        if (trimmed.Length is 0 or >MaxLength) return null;
        foreach (var ch in trimmed)
        {
            if (!IsAllowedChar(ch)) return null;
        }
        return trimmed;
    }

    private static bool IsAllowedChar(char ch)=>
        (ch>='A' && ch<='Z') ||
        (ch>='a' && ch<='z') ||
        (ch>='0' && ch<='9') ||
        ch is '.' or '_' or ':' or '/' or '+' or '-' or '=';
}
