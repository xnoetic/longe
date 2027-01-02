using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>R-95. One manifest rule marking a destination path pattern and HTTP methods as requiring
/// trusted user confirmation (refused on ordinary <c>window.Longe.request</c>).</summary>
public sealed record ConfirmRule(string Path, string[] Methods);

/// <summary>R-77, R-95, R-114. One network destination declared in an application manifest.</summary>
public sealed record NetworkDestination(
    string Id,
    string Origin,
    string[] Paths,
    string[] Methods,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfirmRule[]? RequiresConfirmation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ConfirmNotice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManifestGraphQlQuery[]? Queries = null);

/// <summary>R-78. Path prefixes widened on an existing destination during upgrade or replace.</summary>
public sealed record WidenedPathItem(string DestinationId, string Origin, string[] AddedPaths);

/// <summary>R-78. Methods added on an existing destination during upgrade or replace.</summary>
public sealed record WidenedMethodItem(string DestinationId, string Origin, string[] AddedMethods);

/// <summary>R-95. Confirmation rules removed or weakened on an existing destination during upgrade or replace.</summary>
public sealed record WeakenedConfirmItem(string DestinationId, string Origin, ConfirmRule[] RemovedOrWeakened);

/// <summary>R-78, R-95. Itemized network widening diff shown in preview and confirmed by digest on commit.</summary>
public sealed record NetworkWidening(
    string Digest,
    NetworkDestination[] AddedDestinations,
    WidenedPathItem[] WidenedPaths,
    WidenedMethodItem[] AddedMethods,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WeakenedConfirmItem[]? WeakenedConfirmations = null);

/// <summary>R-79, R-85, R-114. Page request forwarded by the shell over the host proxy endpoint.
/// Unknown properties such as <c>url</c> or <c>headers</c> are rejected by strict JSON deserialization.</summary>
public sealed record AppNetworkRequest(
    string Key,
    long Generation,
    string Token,
    string Destination,
    string Path,
    JsonElement? Query = null,
    string Method = "GET",
    string? Body = null,
    string? ContentType = null,
    string? Account = null,
    string? IfNoneMatch = null,
    string? QueryId = null,
    JsonElement? Variables = null);

/// <summary>R-80. Sanitized single-hop response returned to the application page.</summary>
public sealed record AppNetworkResponse(int Status, string Body, Dictionary<string, string> Headers);

/// <summary>R-6, R-79..R-81. Sanitized per-request diagnostic record (no request/response body, query values,
/// cookies, or credentials) surfaced to <c>lg why request</c>.</summary>
public sealed record NetworkDiagnosticRecord(
    string Timestamp,
    string AppKey,
    string AppId,
    string AppName,
    string? Destination,
    string? Origin,
    string? Path,
    string? Method,
    string Code,
    string Route,
    string Detail);

/// <summary>R-6. Recent outbound request diagnostics for the debug CLI.</summary>
public sealed record NetworkDiagnosticsView(NetworkDiagnosticRecord[] Recent);

/// <summary>R-77. Per-profile developer-mode loopback origin allowlist state.</summary>
public sealed record LoopbackAllowlistView(bool DeveloperMode, string[] Origins);

/// <summary>R-77. Trusted UI update to the per-origin developer-mode loopback allowlist.</summary>
public sealed record LoopbackAllowlistChange(string Origin, bool Allowed);

/// <summary>R-79, R-80. Hard caps for application proxied network requests (1 MiB verified by #329).</summary>
public readonly record struct NetworkLimits(
    int MaxRequestBytes = AppNetworkPolicy.DefaultMaxRequestBytes,
    int MaxResponseBytes = AppNetworkPolicy.DefaultMaxResponseBytes,
    int MaxRequestsPerMinute = AppNetworkPolicy.DefaultMaxRequestsPerMinute);

public enum NetworkRouteKind { Direct, Proxy }

public enum NetworkIpClass { Public, Loopback, Private, LinkLocal, Reserved }

public enum NetworkRunState { Active, Disabled, Repair, Removed, Pending }

public sealed record NetworkRequestCheck(
    NetworkRunState AppState,
    long AppGen,
    long CallerGen,
    bool IsWorker,
    bool IsTrial,
    bool DevMode,
    Signer Signer,
    IReadOnlyCollection<string> AllowedLoopback,
    IReadOnlyList<NetworkDestination> Manifest,
    int RecentCount,
    string DestId,
    string RawPath,
    string Method,
    long BodyBytes);

public sealed record NetworkAdmitVerdict(NetworkDestination? Allowed, string Code)
{
    public static NetworkAdmitVerdict Allow(NetworkDestination dest) => new(dest, "OK");
    public static NetworkAdmitVerdict Reject(string code) => new(null, code);
}

public sealed record NetworkTransportVerdict(string Kind, string Code)
{
    public static readonly NetworkTransportVerdict Direct = new("direct", "OK");
    public static readonly NetworkTransportVerdict Proxy = new("proxy", "OK");
    public static NetworkTransportVerdict Reject(string code) => new("reject", code);
}

public sealed record NetworkResponseVerdict(int? Status, string Code)
{
    public static NetworkResponseVerdict Deliver(int status) => new(status, "OK");
    public static NetworkResponseVerdict Reject(string code) => new(null, code);
}

public sealed record NetworkInFlight(long ReqId, long Gen, string DestId);

public sealed record NetworkMachineState(NetworkRunState AppState, long CurrentGen, IReadOnlyList<NetworkInFlight> InFlight);

public abstract record NetworkMachineEvent
{
    public sealed record Start(long ReqId, long CallerGen, bool IsWorker, bool IsTrial, bool PolicyOk, string DestId) : NetworkMachineEvent;
    public sealed record Disable : NetworkMachineEvent;
    public sealed record EnterRepair : NetworkMachineEvent;
    public sealed record Uninstall : NetworkMachineEvent;
    public sealed record BeginPending : NetworkMachineEvent;
    public sealed record ChangeGeneration : NetworkMachineEvent;
    public sealed record ClosePage(long ReqId) : NetworkMachineEvent;
    public sealed record Complete(long ReqId, int Status, bool HasLocation, string MediaType, long BodyBytes, bool TimedOut) : NetworkMachineEvent;
}

public sealed record NetworkStepOutcome(string Kind, long? ReqId = null, int? Status = null, string? Code = null)
{
    public string Render() => Kind switch
    {
        "started" => $"started:{ReqId}",
        "rejected" => $"rejected:{Code}",
        "cancelledAll" => "cancelledAll",
        "closedOne" => $"closedOne:{ReqId}",
        "delivered" => $"delivered:{ReqId}:{Status}",
        "dropped" => $"dropped:{ReqId}:{Code}",
        _ => Kind
    };
}

/// <summary>R-77..R-81. Pure admission, widening, request policy, transport validation, response validation
/// and lifecycle cancellation rules. Mapping: Formal.Admission (network) and Formal.AppNetwork.</summary>
public static class AppNetworkPolicy
{
    // #329 real-corpus measurement confirmed 1 MiB suffices for paginated content and per-volume drafts.
    public const int DefaultMaxRequestBytes = 1024 * 1024;
    public const int DefaultMaxResponseBytes = 1024 * 1024;
    public const int DefaultMaxRequestsPerMinute = 60;
    public const int MaxManifestPathLength = 256;
    public const int MaxRequestPathLength = 2048;
    public const int MaxQueryLength = 4096;
    public const int MaxQueryParams = 64;
    public const int MaxDestinations = 32;
    public const int MaxPathsPerDestination = 32;
    public const int MaxConfirmRulesPerDestination = 16;
    public const int MaxConfirmNoticeItems = 8;
    public const int MaxConfirmNoticeLength = 200;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly NetworkLimits DefaultLimits =
        new(DefaultMaxRequestBytes, DefaultMaxResponseBytes, DefaultMaxRequestsPerMinute);

    public static readonly IReadOnlyList<string> AllowedMethods =
        ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"];

    public static readonly IReadOnlyList<string> AllowedResponseHeaders =
        ["content-type", "content-length", "etag", "last-modified", "cache-control", "retry-after", "date", "x-request-id",
         "link", "x-ratelimit-limit", "x-ratelimit-remaining", "x-ratelimit-reset", "x-ratelimit-used", "x-ratelimit-resource"];

    private static readonly HashSet<string> AllowedMethodSet = new(AllowedMethods, StringComparer.Ordinal);
    private static readonly HashSet<string> AllowedResponseHeaderSet = new(AllowedResponseHeaders, StringComparer.Ordinal);

    private static bool IsAsciiLower(char c) => c is >= 'a' and <= 'z';
    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    private static bool IsAsciiHex(char c) => IsAsciiDigit(c) || c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
    private static char ToLowerAscii(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    /// <summary>R-77 (validDestId). 1..64 chars of lowercase ASCII, digit, '-' or '_', starting/ending alphanumeric.</summary>
    public static bool IsValidDestId(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 64) return false;
        if (!(IsAsciiLower(s[0]) || IsAsciiDigit(s[0]))) return false;
        if (!(IsAsciiLower(s[^1]) || IsAsciiDigit(s[^1]))) return false;
        foreach (var c in s)
        {
            if (!(IsAsciiLower(c) || IsAsciiDigit(c) || c == '-' || c == '_')) return false;
        }
        return true;
    }

    private static bool IsHostLabel(string s)
    {
        if (s.Length is 0 or > 63 || s[0] == '-' || s[^1] == '-') return false;
        foreach (var c in s)
        {
            if (!(IsAsciiLower(c) || IsAsciiDigit(c) || c == '-')) return false;
        }
        return true;
    }

    /// <summary>R-77 (validHttpsOrigin). Canonical HTTPS domain origin: no wildcard, no IP literal,
    /// no userinfo, no non-default port, no path/query/fragment, no localhost.</summary>
    public static bool IsValidHttpsOrigin(string? s)
    {
        if (s == null || !s.StartsWith("https://", StringComparison.Ordinal)) return false;
        var host = s[8..];
        if (host.Length is 0 or > 253) return false;
        var labels = host.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels)
        {
            if (!IsHostLabel(label)) return false;
        }
        var last = labels[^1];
        return !last.All(IsAsciiDigit) && !string.Equals(last, "localhost", StringComparison.Ordinal);
    }

    private static bool IsValidPort(string s)
    {
        if (s.Length is 0 or > 9 || !s.All(IsAsciiDigit) || (s.Length > 1 && s[0] == '0')) return false;
        return int.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 65535;
    }

    private static bool IsLoopbackAuthority(string auth)
    {
        if (auth.StartsWith("127.0.0.1:", StringComparison.Ordinal)) return IsValidPort(auth[10..]);
        if (auth.StartsWith("localhost:", StringComparison.Ordinal)) return IsValidPort(auth[10..]);
        if (auth.StartsWith("[::1]:", StringComparison.Ordinal)) return IsValidPort(auth[6..]);
        return false;
    }

    /// <summary>R-77 (isLoopbackOrigin). Explicit loopback origin with port for developer-mode mock servers.</summary>
    public static bool IsLoopbackOrigin(string? s)
    {
        if (s == null) return false;
        if (s.StartsWith("http://", StringComparison.Ordinal)) return IsLoopbackAuthority(s[7..]);
        if (s.StartsWith("https://", StringComparison.Ordinal)) return IsLoopbackAuthority(s[8..]);
        return false;
    }

    public static bool IsValidOrigin(string? s) => IsValidHttpsOrigin(s) || IsLoopbackOrigin(s);

    private static bool IsForbiddenEscape(char a, char b)
    {
        var lb = ToLowerAscii(b);
        return (a == '2' && (lb == 'f' || lb == 'e')) || (a == '5' && lb == 'c') || (a == '0' && b == '0');
    }

    /// <summary>R-77, R-79 (validPath). Canonical normalized path rejecting '..', '.', '//', '\',
    /// '%2f'/'%2F', '%5c'/'%5C', '%2e'/'%2E', '%00', '?', '#' and whitespace/control chars.</summary>
    public static bool IsValidPath(int maxLen, string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > maxLen || s[0] != '/') return false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') return false;
            if (c == '%')
            {
                if (i + 2 >= s.Length) return false;
                var a = s[i + 1];
                var b = s[i + 2];
                if (!IsAsciiHex(a) || !IsAsciiHex(b) || IsForbiddenEscape(a, b)) return false;
                i += 2;
                continue;
            }
            if (c is '\\' or '?' or '#' || c < 0x21 || c > 0x7e) return false;
        }
        var segments = s[1..].Split('/');
        foreach (var seg in segments)
        {
            if (seg is "." or "..") return false;
        }
        return true;
    }

    /// <summary>R-77, R-78, R-79 (pathCovers). Segment-boundary prefix match.</summary>
    public static bool PathCovers(string pref, string target)
    {
        if (pref == "/") return target.StartsWith("/", StringComparison.Ordinal);
        if (pref.EndsWith('/')) return target.StartsWith(pref, StringComparison.Ordinal);
        return string.Equals(target, pref, StringComparison.Ordinal) ||
            target.StartsWith(pref + "/", StringComparison.Ordinal);
    }

    private static bool IsValidConfirmSegment(string seg) =>
        seg == "*" || (seg.Length > 0 && seg != "." && seg != ".." && !seg.Contains('*'));

    /// <summary>R-95 (validConfirmPath). Canonical path pattern allowing whole-segment <c>*</c> wildcards.</summary>
    public static bool IsValidConfirmPath(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > MaxManifestPathLength || s[0] != '/') return false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') return false;
            if (c == '%')
            {
                if (i + 2 >= s.Length) return false;
                var a = s[i + 1];
                var b = s[i + 2];
                if (!IsAsciiHex(a) || !IsAsciiHex(b) || IsForbiddenEscape(a, b)) return false;
                i += 2;
                continue;
            }
            if (c is '\\' or '?' or '#' || c < 0x21 || c > 0x7e) return false;
        }
        var body = s[1..];
        var trimmed = body.EndsWith('/') ? body[..^1] : body;
        return trimmed.Length == 0 || trimmed.Split('/').All(IsValidConfirmSegment);
    }

    private static string[] ConfirmSegments(string s)
    {
        var body = s.Length > 0 && s[0] == '/' ? s[1..] : s;
        var trimmed = body.EndsWith('/') ? body[..^1] : body;
        return trimmed.Length == 0 ? [] : trimmed.Split('/');
    }

    /// <summary>R-95 (confirmPathMatches). Segment-boundary prefix match where <c>*</c> matches any single segment.</summary>
    public static bool ConfirmPathMatches(string pattern, string target)
    {
        var ps = ConfirmSegments(pattern);
        var ts = ConfirmSegments(target);
        if (ps.Length > ts.Length) return false;
        for (var i = 0; i < ps.Length; i++)
        {
            if (ps[i] != "*" && !string.Equals(ps[i], ts[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>R-95 (validConfirmRule).</summary>
    public static bool IsValidConfirmRule(string[] destPaths, string[] destMethods, ConfirmRule? r) =>
        r != null &&
        IsValidConfirmPath(r.Path) &&
        r.Methods is { Length: > 0 } &&
        r.Methods.Distinct(StringComparer.Ordinal).Count() == r.Methods.Length &&
        r.Methods.All(m => destMethods.Contains(m, StringComparer.Ordinal)) &&
        destPaths.Any(dp => ConfirmPathMatches(dp, r.Path));

    /// <summary>R-95 (validConfirmNotice).</summary>
    public static bool IsValidConfirmNotice(string[]? notices) =>
        notices == null ||
        (notices.Length <= MaxConfirmNoticeItems &&
         notices.All(s => !string.IsNullOrEmpty(s) && s.Length <= MaxConfirmNoticeLength &&
                          !s.Any(c => c < 0x20 || c == 0x7f)));

    /// <summary>R-95 (confirmRuleCoveredBy).</summary>
    public static bool ConfirmRuleCoveredBy(ConfirmRule oldR, ConfirmRule newR) =>
        oldR.Methods.All(m => newR.Methods.Contains(m, StringComparer.Ordinal)) &&
        ConfirmPathMatches(newR.Path, oldR.Path);

    /// <summary>R-95 (destRequiresConfirmation). True if <paramref name="path"/> + <paramref name="method"/>
    /// matches any confirmation-required rule on <paramref name="d"/>.</summary>
    public static bool DestRequiresConfirmation(NetworkDestination d, string path, string method) =>
        d.RequiresConfirmation is { Length: > 0 } rules &&
        rules.Any(r => r.Methods.Contains(method, StringComparer.Ordinal) && ConfirmPathMatches(r.Path, path));

    /// <summary>R-77, R-95, R-114 (validDest).</summary>
    public static bool IsValidDestination(NetworkDestination? d)
    {
        if (d == null || !IsValidDestId(d.Id) || !IsValidOrigin(d.Origin)) return false;
        if (d.Paths is null || d.Paths.Length is 0 or > MaxPathsPerDestination) return false;
        if (d.Paths.Distinct(StringComparer.Ordinal).Count() != d.Paths.Length) return false;
        if (!d.Paths.All(p => IsValidPath(MaxManifestPathLength, p))) return false;
        if (d.Methods is null || d.Methods.Length == 0) return false;
        if (d.Methods.Distinct(StringComparer.Ordinal).Count() != d.Methods.Length) return false;
        if (!d.Methods.All(AllowedMethodSet.Contains)) return false;
        var rules = d.RequiresConfirmation ?? [];
        if (rules.Length > MaxConfirmRulesPerDestination) return false;
        if (rules.Select(r => r?.Path).Distinct(StringComparer.Ordinal).Count() != rules.Length) return false;
        if (!rules.All(r => IsValidConfirmRule(d.Paths, d.Methods, r))) return false;
        if (!GraphQlPolicy.AdmitManifestQueries(d.Queries)) return false;
        return IsValidConfirmNotice(d.ConfirmNotice);
    }

    /// <summary>R-77 (networkFormed).</summary>
    public static bool NetworkFormed(IReadOnlyList<NetworkDestination>? ns)
    {
        if (ns == null || ns.Count == 0) return true;
        if (ns.Count > MaxDestinations) return false;
        if (ns.Select(d => d?.Id).Distinct(StringComparer.Ordinal).Count() != ns.Count) return false;
        return ns.All(IsValidDestination);
    }

    /// <summary>R-78, R-95, R-114 (destCoveredBy).</summary>
    public static bool DestCoveredBy(NetworkDestination oldD, NetworkDestination newD) =>
        string.Equals(oldD.Id, newD.Id, StringComparison.Ordinal) &&
        string.Equals(oldD.Origin, newD.Origin, StringComparison.Ordinal) &&
        newD.Paths.All(np => oldD.Paths.Any(op => PathCovers(op, np))) &&
        newD.Methods.All(m => oldD.Methods.Contains(m, StringComparer.Ordinal)) &&
        (oldD.RequiresConfirmation ?? []).All(or =>
            (newD.RequiresConfirmation ?? []).Any(nr => ConfirmRuleCoveredBy(or, nr))) &&
        (newD.Queries ?? []).All(nq =>
            (oldD.Queries ?? []).Any(oq =>
                string.Equals(oq.Id, nq.Id, StringComparison.Ordinal) &&
                string.Equals(oq.Document, nq.Document, StringComparison.Ordinal)));

    /// <summary>R-78, R-95 (networkWidened). True if upgrade/replace adds a destination, changes an origin,
    /// widens a path prefix, adds a method, or removes/weakens a confirmation rule.</summary>
    public static bool IsWidened(IReadOnlyList<NetworkDestination>? current, IReadOnlyList<NetworkDestination>? candidate)
    {
        if (candidate is null || candidate.Count == 0) return false;
        var existing = current ?? [];
        return !candidate.All(newD => existing.Any(oldD => DestCoveredBy(oldD, newD)));
    }

    /// <summary>R-78, R-95. Computes itemized network widening diff and canonical confirmation digest,
    /// or null when the candidate does not widen network access.</summary>
    public static NetworkWidening? ComputeWidening(
        IReadOnlyList<NetworkDestination>? current,
        IReadOnlyList<NetworkDestination>? candidate)
    {
        if (!IsWidened(current, candidate)) return null;
        var existing = current ?? [];
        var addedDests = new List<NetworkDestination>();
        var widenedPaths = new List<WidenedPathItem>();
        var addedMethods = new List<WidenedMethodItem>();
        var weakenedConfirms = new List<WeakenedConfirmItem>();

        foreach (var next in candidate!)
        {
            var matched = existing.FirstOrDefault(old =>
                string.Equals(old.Id, next.Id, StringComparison.Ordinal) &&
                string.Equals(old.Origin, next.Origin, StringComparison.Ordinal));
            if (matched == null)
            {
                addedDests.Add(next);
                continue;
            }
            var newPaths = next.Paths.Where(np => !matched.Paths.Any(op => PathCovers(op, np))).ToArray();
            if (newPaths.Length > 0) widenedPaths.Add(new WidenedPathItem(next.Id, next.Origin, newPaths));
            var newMethods = next.Methods.Where(m => !matched.Methods.Contains(m, StringComparer.Ordinal)).ToArray();
            if (newMethods.Length > 0) addedMethods.Add(new WidenedMethodItem(next.Id, next.Origin, newMethods));
            var nextRules = next.RequiresConfirmation ?? [];
            var lostRules = (matched.RequiresConfirmation ?? [])
                .Where(or => !nextRules.Any(nr => ConfirmRuleCoveredBy(or, nr)))
                .ToArray();
            if (lostRules.Length > 0) weakenedConfirms.Add(new WeakenedConfirmItem(next.Id, next.Origin, lostRules));
        }

        // Canonical digest over the exact candidate network declaration and widening items.
        var sb = new StringBuilder();
        foreach (var d in candidate.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            sb.Append(d.Id).Append('|').Append(d.Origin).Append('|')
              .Append(string.Join(',', d.Paths.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
              .Append(string.Join(',', d.Methods.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
              .Append(string.Join(';', (d.RequiresConfirmation ?? []).OrderBy(x => x.Path, StringComparer.Ordinal)
                  .Select(r => r.Path + ":" + string.Join(',', r.Methods.OrderBy(m => m, StringComparer.Ordinal)))))
              .Append('\n');
        }
        sb.Append("--\n");
        foreach (var a in addedDests.OrderBy(x => x.Id, StringComparer.Ordinal))
            sb.Append('+').Append(a.Id).Append('@').Append(a.Origin).Append('\n');
        foreach (var p in widenedPaths.OrderBy(x => x.DestinationId, StringComparer.Ordinal))
            sb.Append('p').Append(p.DestinationId).Append(':').Append(string.Join(',', p.AddedPaths)).Append('\n');
        foreach (var m in addedMethods.OrderBy(x => x.DestinationId, StringComparer.Ordinal))
            sb.Append('m').Append(m.DestinationId).Append(':').Append(string.Join(',', m.AddedMethods)).Append('\n');
        foreach (var w in weakenedConfirms.OrderBy(x => x.DestinationId, StringComparer.Ordinal))
            sb.Append('c').Append(w.DestinationId).Append(':')
              .Append(string.Join(';', w.RemovedOrWeakened.Select(r => r.Path + ":" + string.Join(',', r.Methods))))
              .Append('\n');

        var digest = VerifiedPackage.Hash(Encoding.UTF8.GetBytes(sb.ToString()));
        return new NetworkWidening(
            digest,
            addedDests.ToArray(),
            widenedPaths.ToArray(),
            addedMethods.ToArray(),
            weakenedConfirms.Count > 0 ? weakenedConfirms.ToArray() : null);
    }

    /// <summary>R-79. Encodes separate structured query parameters safely without allowing path/host injection.</summary>
    public static bool TryBuildQueryString(JsonElement? query, out string encoded)
    {
        encoded = "";
        if (query is null || query.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        if (query.Value.ValueKind != JsonValueKind.Object) return false;

        var parts = new List<string>();
        foreach (var prop in query.Value.EnumerateObject())
        {
            var key = prop.Name;
            if (string.IsNullOrEmpty(key) || key.Length > 256 || key.Any(c => c < 0x20 || c == 0x7f))
                return false;
            var encodedKey = Uri.EscapeDataString(key);
            if (!AppendQueryValue(encodedKey, prop.Value, parts)) return false;
            if (parts.Count > MaxQueryParams) return false;
        }
        if (parts.Count == 0) return true;
        encoded = string.Join('&', parts);
        return encoded.Length <= MaxQueryLength;
    }

    private static bool AppendQueryValue(string encodedKey, JsonElement value, List<string> parts)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var s = value.GetString()!;
                if (s.Length > 2048 || s.Any(c => c == '\0')) return false;
                parts.Add(encodedKey + "=" + Uri.EscapeDataString(s));
                return true;
            case JsonValueKind.Number:
                parts.Add(encodedKey + "=" + Uri.EscapeDataString(value.GetRawText()));
                return true;
            case JsonValueKind.True:
                parts.Add(encodedKey + "=true");
                return true;
            case JsonValueKind.False:
                parts.Add(encodedKey + "=false");
                return true;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array) return false;
                    if (!AppendQueryValue(encodedKey, item, parts)) return false;
                    if (parts.Count > MaxQueryParams) return false;
                }
                return true;
            default:
                return false;
        }
    }

    /// <summary>R-79, R-81 (admitRequest). Mapping: Formal.AppNetwork.admitRequest.</summary>
    public static NetworkAdmitVerdict AdmitRequest(NetworkLimits limits, NetworkRequestCheck req)
    {
        if (req.IsWorker || req.IsTrial) return NetworkAdmitVerdict.Reject("DENIED");
        if (req.AppState != NetworkRunState.Active || req.CallerGen != req.AppGen)
            return NetworkAdmitVerdict.Reject("NETWORK_CANCELLED");

        var dest = req.Manifest.FirstOrDefault(d => string.Equals(d.Id, req.DestId, StringComparison.Ordinal));
        if (dest == null) return NetworkAdmitVerdict.Reject("NETWORK_DESTINATION_UNDECLARED");

        if (IsLoopbackOrigin(dest.Origin) &&
            !(req.DevMode && req.Signer == Signer.Local && req.AllowedLoopback.Contains(dest.Origin)))
            return NetworkAdmitVerdict.Reject("NETWORK_ADDRESS_REFUSED");

        if (!IsValidPath(MaxRequestPathLength, req.RawPath) || !dest.Paths.Any(pref => PathCovers(pref, req.RawPath)))
            return NetworkAdmitVerdict.Reject("NETWORK_PATH_REFUSED");

        if (!dest.Methods.Contains(req.Method, StringComparer.Ordinal))
            return NetworkAdmitVerdict.Reject("NETWORK_METHOD_REFUSED");

        // R-95: ordinary window.Longe.request can NEVER hit a path/method marked requiresConfirmation.
        if (DestRequiresConfirmation(dest, req.RawPath, req.Method))
            return NetworkAdmitVerdict.Reject("NETWORK_CONFIRMATION_REQUIRED");

        if (req.BodyBytes > limits.MaxRequestBytes)
            return NetworkAdmitVerdict.Reject("NETWORK_REQUEST_TOO_LARGE");

        if (req.RecentCount >= limits.MaxRequestsPerMinute)
            return NetworkAdmitVerdict.Reject("NETWORK_RATE_LIMITED");

        return NetworkAdmitVerdict.Allow(dest);
    }

    /// <summary>R-80 (selectRoute). Loopback destinations never use a proxy. Mapping: Formal.AppNetwork.selectRoute.</summary>
    public static NetworkRouteKind SelectRoute(NetworkDestination dest, bool systemProxyConfigured) =>
        IsLoopbackOrigin(dest.Origin) ? NetworkRouteKind.Direct :
        systemProxyConfigured ? NetworkRouteKind.Proxy : NetworkRouteKind.Direct;

    /// <summary>R-80 (checkTransport). Mapping: Formal.AppNetwork.checkTransport.</summary>
    public static NetworkTransportVerdict CheckTransport(
        NetworkDestination dest,
        NetworkRouteKind route,
        IReadOnlyList<NetworkIpClass> resolvedIps,
        bool proxyAvailable,
        bool certValid)
    {
        var needsTls = dest.Origin.StartsWith("https://", StringComparison.Ordinal);
        if (route == NetworkRouteKind.Direct)
        {
            if (IsLoopbackOrigin(dest.Origin))
            {
                if (resolvedIps.Count == 0 || !resolvedIps.All(ip => ip == NetworkIpClass.Loopback))
                    return NetworkTransportVerdict.Reject("NETWORK_ADDRESS_REFUSED");
                return needsTls && !certValid
                    ? NetworkTransportVerdict.Reject("NETWORK_CERT_INVALID")
                    : NetworkTransportVerdict.Direct;
            }
            if (!needsTls) return NetworkTransportVerdict.Reject("NETWORK_ADDRESS_REFUSED");
            if (resolvedIps.Count == 0 || !resolvedIps.All(ip => ip == NetworkIpClass.Public))
                return NetworkTransportVerdict.Reject("NETWORK_ADDRESS_REFUSED");
            return !certValid ? NetworkTransportVerdict.Reject("NETWORK_CERT_INVALID") : NetworkTransportVerdict.Direct;
        }

        if (IsLoopbackOrigin(dest.Origin) || !needsTls)
            return NetworkTransportVerdict.Reject("NETWORK_ADDRESS_REFUSED");
        if (!proxyAvailable) return NetworkTransportVerdict.Reject("NETWORK_PROXY_FAILED");
        return !certValid ? NetworkTransportVerdict.Reject("NETWORK_CERT_INVALID") : NetworkTransportVerdict.Proxy;
    }

    /// <summary>R-80 (isRedirectStatus). Mapping: Formal.AppNetwork.isRedirectStatus.</summary>
    public static bool IsRedirectStatus(int status, bool hasLocation) =>
        status is 300 or 301 or 302 or 303 or 305 or 307 or 308 ||
        (status is >= 300 and < 400 && hasLocation);

    /// <summary>Normalizes a raw Content-Type header value to its lowercase media type without parameters.</summary>
    public static string NormalizeMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return "";
        var semi = contentType.IndexOf(';');
        return (semi >= 0 ? contentType[..semi] : contentType).Trim().ToLowerInvariant();
    }

    /// <summary>R-114 (validEtag). Strict RFC 9110 entity-tag validation (1..256 chars, optional W/,
    /// double-quoted visible ASCII 0x21..0x7E excluding '"' and '\', zero CR/LF/whitespace/control chars).</summary>
    public static bool IsValidEtag(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 256) return false;
        var span = s.StartsWith("W/", StringComparison.Ordinal) ? s.AsSpan(2) : s.AsSpan();
        if (span.Length < 2 || span[0] != '"' || span[^1] != '"') return false;
        for (var i = 1; i < span.Length - 1; i++)
        {
            var c = span[i];
            if (c < 0x21 || c > 0x7E || c == '"' || c == '\\') return false;
        }
        return true;
    }

    /// <summary>R-114 (admitIfNoneMatch). Only GET/HEAD may carry a valid RFC 9110 If-None-Match header.</summary>
    public static bool AdmitIfNoneMatch(string method, string? ifNoneMatch) =>
        ifNoneMatch == null || ((method is "GET" or "HEAD") && IsValidEtag(ifNoneMatch));

    /// <summary>R-80, R-114 (allowedContentType). Closed JSON and text media types plus empty 204
    /// (and empty 304 when explicitly allowed for conditional If-None-Match requests).</summary>
    public static bool AllowedContentType(int status, long bodyBytes, string? rawMediaType, bool hadIfNoneMatch = false)
    {
        var mediaType = NormalizeMediaType(rawMediaType);
        return (status == 204 && bodyBytes == 0) ||
            (status == 304 && hadIfNoneMatch && bodyBytes == 0) ||
            mediaType == "application/json" ||
            (mediaType.StartsWith("application/", StringComparison.Ordinal) && mediaType.EndsWith("+json", StringComparison.Ordinal)) ||
            mediaType is "text/plain" or "text/html" or "text/css" or "text/csv" or "text/markdown" or "text/xml";
    }

    /// <summary>R-80 (filterResponseHeaders). Closed response header allowlist; never Set-Cookie or Location.
    /// Mapping: Formal.AppNetwork.filterResponseHeaders.</summary>
    public static IReadOnlyList<(string Name, string Value)> FilterResponseHeaders(
        IEnumerable<(string Name, string Value)> headers)
    {
        var result = new List<(string Name, string Value)>();
        foreach (var (name, value) in headers)
        {
            var lower = name.Trim().ToLowerInvariant();
            if (AllowedResponseHeaderSet.Contains(lower))
            {
                result.Add((lower, value));
            }
        }
        return result;
    }

    /// <summary>R-80, R-114 (evaluateResponse). Mapping: Formal.AppNetwork.evaluateResponse and Formal.GitHubApp.evaluateConditionalResponse.</summary>
    public static NetworkResponseVerdict EvaluateResponse(
        NetworkLimits limits,
        int status,
        bool hasLocation,
        string mediaType,
        long bodyBytes,
        bool timedOut,
        bool hadIfNoneMatch = false)
    {
        if (timedOut) return NetworkResponseVerdict.Reject("NETWORK_TIMEOUT");
        if (IsRedirectStatus(status, hasLocation)) return NetworkResponseVerdict.Reject("NETWORK_REDIRECT_REFUSED");
        if (!AllowedContentType(status, bodyBytes, mediaType, hadIfNoneMatch))
            return NetworkResponseVerdict.Reject("NETWORK_CONTENT_TYPE_REFUSED");
        if (bodyBytes > limits.MaxResponseBytes)
            return NetworkResponseVerdict.Reject("NETWORK_RESPONSE_TOO_LARGE");
        return NetworkResponseVerdict.Deliver(status);
    }

    /// <summary>R-114. Pure replay helper mirroring Formal.GitHubApp.evaluateConditionalResponse.</summary>
    public static string EvaluateConditionalResponse(
        bool appActive, bool genMatch, bool hadIfNoneMatch,
        int status, long bodyBytes, string mediaType,
        bool containsAccessToken, bool containsRefreshToken)
    {
        if (!appActive || !genMatch) return "reject:NETWORK_CANCELLED";
        if (containsAccessToken || containsRefreshToken) return "reject:ACCOUNT_TOKEN_ECHO_REFUSED";
        if (status == 304)
            return !hadIfNoneMatch || bodyBytes != 0 ? "reject:NETWORK_CONTENT_TYPE_REFUSED" : "deliver:304";
        return AllowedContentType(status, bodyBytes, mediaType, hadIfNoneMatch)
            ? $"deliver:{status}"
            : "reject:NETWORK_CONTENT_TYPE_REFUSED";
    }

    /// <summary>R-81 (step). Lifecycle and generation cancellation transition replayed against Formal.AppNetwork.</summary>
    public static (NetworkMachineState State, NetworkStepOutcome Outcome) Step(
        NetworkLimits limits,
        NetworkMachineState s,
        NetworkMachineEvent ev)
    {
        switch (ev)
        {
            case NetworkMachineEvent.Start start:
                if (start.IsWorker || start.IsTrial) return (s, new NetworkStepOutcome("rejected", Code: "DENIED"));
                if (s.AppState != NetworkRunState.Active || start.CallerGen != s.CurrentGen)
                    return (s, new NetworkStepOutcome("rejected", Code: "NETWORK_CANCELLED"));
                if (!start.PolicyOk)
                    return (s, new NetworkStepOutcome("rejected", Code: "NETWORK_PATH_REFUSED"));
                if (s.InFlight.Any(r => r.ReqId == start.ReqId))
                    return (s, new NetworkStepOutcome("rejected", Code: "NETWORK_CANCELLED"));
                return (s with { InFlight = [.. s.InFlight, new NetworkInFlight(start.ReqId, start.CallerGen, start.DestId)] },
                    new NetworkStepOutcome("started", ReqId: start.ReqId));

            case NetworkMachineEvent.Disable:
                return (s with { AppState = NetworkRunState.Disabled, InFlight = [] },
                    new NetworkStepOutcome("cancelledAll"));

            case NetworkMachineEvent.EnterRepair:
                return (s with { AppState = NetworkRunState.Repair, InFlight = [] },
                    new NetworkStepOutcome("cancelledAll"));

            case NetworkMachineEvent.Uninstall:
                return (s with { AppState = NetworkRunState.Removed, InFlight = [] },
                    new NetworkStepOutcome("cancelledAll"));

            case NetworkMachineEvent.BeginPending:
                return (s with { AppState = NetworkRunState.Pending, InFlight = [] },
                    new NetworkStepOutcome("cancelledAll"));

            case NetworkMachineEvent.ChangeGeneration:
                return (s with { CurrentGen = s.CurrentGen + 1, InFlight = [] },
                    new NetworkStepOutcome("cancelledAll"));

            case NetworkMachineEvent.ClosePage close:
                return (s with { InFlight = s.InFlight.Where(r => r.ReqId != close.ReqId).ToArray() },
                    new NetworkStepOutcome("closedOne", ReqId: close.ReqId));

            case NetworkMachineEvent.Complete done:
                var remaining = s.InFlight.Where(r => r.ReqId != done.ReqId).ToArray();
                if (s.AppState != NetworkRunState.Active)
                    return (s with { InFlight = remaining },
                        new NetworkStepOutcome("dropped", ReqId: done.ReqId, Code: "NETWORK_CANCELLED"));
                var found = s.InFlight.FirstOrDefault(r => r.ReqId == done.ReqId);
                if (found == null)
                    return (s, new NetworkStepOutcome("dropped", ReqId: done.ReqId, Code: "NETWORK_CANCELLED"));
                if (found.Gen != s.CurrentGen)
                    return (s with { InFlight = remaining },
                        new NetworkStepOutcome("dropped", ReqId: done.ReqId, Code: "NETWORK_CANCELLED"));
                var verdict = EvaluateResponse(limits, done.Status, done.HasLocation, done.MediaType, done.BodyBytes, done.TimedOut);
                return verdict.Status is { } status
                    ? (s with { InFlight = remaining }, new NetworkStepOutcome("delivered", ReqId: done.ReqId, Status: status))
                    : (s with { InFlight = remaining }, new NetworkStepOutcome("dropped", ReqId: done.ReqId, Code: verdict.Code));

            default:
                throw new ArgumentOutOfRangeException(nameof(ev));
        }
    }

    public static (NetworkMachineState State, IReadOnlyList<NetworkStepOutcome> Outcomes) Run(
        NetworkLimits limits,
        NetworkMachineState initial,
        IEnumerable<NetworkMachineEvent> events)
    {
        var state = initial;
        var outcomes = new List<NetworkStepOutcome>();
        foreach (var ev in events)
        {
            var (next, outcome) = Step(limits, state, ev);
            state = next;
            outcomes.Add(outcome);
        }
        return (state, outcomes);
    }
}
