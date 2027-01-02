using System.Text;

namespace Longe.Agent.Core.References;

// #228, #334, Host R-56, R-87, T-67, T-68, T-95, T-96. Zero-IO pure core URI syntax,
// extension pointer kind registry, publisher-fingerprint ownership binding, and inline token parser.
// Shared across Longe.Core/Host, Longe.Agent, Longe.Worker, and parity-tested against web/references.js
// and formal/Formal/References.lean.

public enum ReferenceScope
{
    Session = 0,
    Project = 1,
    Global = 2
}

/// <summary>R-87. Half-open Unicode code-point span <c>[Start, End)</c> inside a pointed volume/item.</summary>
public sealed record ReferenceSpan(int Start, int End);

/// <summary>R-87, T-95. Ownership binding for an extension pointer kind: only an application whose
/// Host-verified package ID and publisher public-key SHA-256 fingerprint match may resolve or open this kind.
/// An empty package ID or fingerprint fails closed.</summary>
public sealed record ReferenceKindOwner(
    string PackageId,
    string PublisherFingerprint,
    string DisplayName = "")
{
    public bool Matches(string? providerPackageId, string? providerFingerprint) =>
        !string.IsNullOrEmpty(PackageId) &&
        !string.IsNullOrEmpty(PublisherFingerprint) &&
        string.Equals(providerPackageId, PackageId, StringComparison.Ordinal) &&
        string.Equals(providerFingerprint, PublisherFingerprint, StringComparison.Ordinal);

    public bool MatchesIdentity(string? appIdentity)
    {
        if (string.IsNullOrEmpty(appIdentity)) return false;
        var at = appIdentity.LastIndexOf('@');
        if (at <= 0 || at == appIdentity.Length - 1) return false;
        return Matches(appIdentity[..at], appIdentity[(at + 1)..]);
    }
}

public sealed record ReferenceKindSpec(
    string Kind,
    string Label,
    string Prefix,
    ReferenceScope Scope,
    string ModelHint,
    bool BuiltIn = true,
    bool PublicOnly = false,
    bool AllowItemPath = false,
    bool RequireItemPath = false,
    bool AllowSpanSuffix = false,
    ReferenceKindOwner? Owner = null,
    bool UsesResourceGrant = false)
{
    /// <summary>R-87. True when the kind has no ownership restriction, or when the Host-verified
    /// <c>packageId@fingerprint</c> matches the registered owner.</summary>
    public bool MatchesProvider(string? appIdentity) =>
        Owner is null || Owner.MatchesIdentity(appIdentity);

    public bool MatchesProvider(string? providerPackageId, string? providerFingerprint) =>
        Owner is null || Owner.Matches(providerPackageId, providerFingerprint);
}

public sealed record ParsedReference(
    string Raw,
    string Kind,
    string Id,
    string? SlotId = null,
    string? ItemId = null,
    ReferenceSpan? Span = null)
{
    public bool IsSlotAddress => SlotId is not null;
    public bool IsItemAddress => ItemId is not null;
    public bool HasSpan => Span is not null;
}

public sealed record ReferenceParseResult(
    bool Ok,
    ParsedReference? Reference,
    string? Error);

public sealed record InlineReferenceToken(
    string Raw,
    string Label,
    ParsedReference Reference,
    int Start,
    int Length);

public sealed record RejectedReferenceToken(
    string Raw,
    string Error,
    int Start,
    int Length);

public sealed record InlineParseResult(
    IReadOnlyList<InlineReferenceToken> Tokens,
    IReadOnlyList<RejectedReferenceToken> Rejected,
    IReadOnlyList<string> UniqueUris);

public sealed class ReferenceRegistry
{
    /// <summary>R-56, #225. Rearview references may ONLY expose these four public columns.</summary>
    public static readonly IReadOnlyList<string> RearviewPublicFields =
        ["minute", "id", "chain", "mark"];

    public const string DengxiaPackageId = "ai.dengxia.reader";
    public const string GitHubPackageId = "ai.longe.github";

    public static readonly IReadOnlyList<ReferenceKindSpec> BuiltInKinds =
    [
        new("session", "会话", "longe://session/", ReferenceScope.Session,
            "会话指针；用 resolve 按需读取授权摘要。slotId 仅定位同 sessionId 内逻辑轮次。"),
        new("message", "消息", "longe://message/", ReferenceScope.Session,
            "消息指针；用 resolve 按需读取授权正文。"),
        new("file", "文件", "longe://file/", ReferenceScope.Project,
            "项目文件指针；仅限当前已授权项目范围。"),
        new("project", "项目", "longe://project/", ReferenceScope.Project,
            "项目指针；用 resolve 按需读取项目范围与元信息。"),
        new("memory", "记忆", "longe://memory/", ReferenceScope.Project,
            "记忆条目指针；渲染与解析均受 EffectiveMaxSensitivity 水位限制。"),
        new("rearview", "足迹", "longe://rearview/", ReferenceScope.Global,
            "倒后镜公开记录；强制仅暴露公开四列（minute/id/chain/mark），不含本地关联列。",
            BuiltIn: true, PublicOnly: true),
        new("app", "应用", "longe://app/", ReferenceScope.Global,
            "已安装应用指针；按当前接线与代次实时鉴权。")
    ];

    /// <summary>M6 #229, D-105, #334 R-56. Registered extension kind for single-book external note pointers
    /// <c>longe://note/&lt;bookId&gt;/&lt;noteId&gt;</c> using opaque stable IDs.</summary>
    public static readonly ReferenceKindSpec NoteKind = new(
        "note", "笔记", "longe://note/", ReferenceScope.Session,
        "授权单本笔记指针；longe://note/<bookId>/<noteId>（可带 :<起>-<止> 码点范围，左闭右开）仅在已授权本会话内按实时授权与纯页面状态解析，严禁脑补未打开内容。",
        BuiltIn: false, PublicOnly: false, AllowItemPath: true, RequireItemPath: false, AllowSpanSuffix: true,
        Owner: null, UsesResourceGrant: true);

    /// <summary>M15 #334, R-87, T-96. Registered extension kind for Dengxia pointers
    /// <c>longe://dengxia/&lt;book&gt;/&lt;volume&gt;</c> and <c>longe://dengxia/&lt;book&gt;/&lt;volume&gt;:&lt;start&gt;-&lt;end&gt;</c>.
    /// Bound strictly to package ID <c>ai.dengxia.reader</c> + registered publisher fingerprint (empty fingerprint fails closed).</summary>
    public static ReferenceKindSpec CreateDengxiaKind(string publisherFingerprint = "") => new(
        "dengxia", "灯下", "longe://dengxia/", ReferenceScope.Session,
        "灯下书目指针；longe://dengxia/<书>/<卷> 或 longe://dengxia/<书>/<卷>:<起>-<止>（Unicode 码点左闭右开），仅包 ID 为 ai.dengxia.reader 且发布者指纹匹配的应用可解析。",
        BuiltIn: false, PublicOnly: false, AllowItemPath: true, RequireItemPath: true, AllowSpanSuffix: true,
        Owner: new ReferenceKindOwner(DengxiaPackageId, publisherFingerprint ?? "", "灯下"),
        UsesResourceGrant: true);

    public static readonly ReferenceKindSpec DengxiaKind = CreateDengxiaKind("");

    /// <summary>M19 #441 (R-87, R-116). Registered extension kind for GitHub PR/Issue pointers
    /// <c>longe://github/&lt;owner&gt;/&lt;repo&gt;/(pull|issues)/&lt;n&gt;</c>. Bound strictly to official
    /// <c>ai.longe.github</c> + publisher fingerprint (empty fingerprint fails closed).</summary>
    public static ReferenceKindSpec CreateGitHubKind(string publisherFingerprint = "") => new(
        "github", "GitHub", "longe://github/", ReferenceScope.Session,
        "GitHub PR/Issue 指针；longe://github/<owner>/<repo>/pull/<n> 或 issues/<n>，仅官方随附 ai.longe.github（发布者指纹匹配）可解析与打开。",
        BuiltIn: false, PublicOnly: false, AllowItemPath: true, RequireItemPath: true, AllowSpanSuffix: false,
        Owner: new ReferenceKindOwner(GitHubPackageId, publisherFingerprint ?? "", "GitHub"),
        UsesResourceGrant: false);

    public static readonly ReferenceKindSpec GitHubKind = CreateGitHubKind("");

    public static ReferenceRegistry Default { get; } = new(BuiltInKinds);
    public static ReferenceRegistry WithNoteExtension { get; } = Default.WithExtensions([NoteKind]);
    public static ReferenceRegistry Standard { get; } = WithStandardExtensions("", "");

    public static ReferenceRegistry WithStandardExtensions(
        string dengxiaPublisherFingerprint = "",
        string githubPublisherFingerprint = "") =>
        Default.WithExtensions([NoteKind, CreateDengxiaKind(dengxiaPublisherFingerprint), CreateGitHubKind(githubPublisherFingerprint)]);

    private readonly Dictionary<string, ReferenceKindSpec> specs;

    private ReferenceRegistry(IEnumerable<ReferenceKindSpec> items)
    {
        specs = new Dictionary<string, ReferenceKindSpec>(StringComparer.Ordinal);
        foreach (var item in items)
            specs[item.Kind] = item;
    }

    public IReadOnlyCollection<ReferenceKindSpec> All => specs.Values;

    public bool TryGet(string kind, out ReferenceKindSpec? spec) =>
        specs.TryGetValue(kind, out spec);

    /// <summary>
    /// R-56 / T-95. Register extension pointer kinds (e.g. note, dengxia, meeting, writing).
    /// Built-in kinds cannot be overridden or weakened (in particular rearview stays PublicOnly).
    /// </summary>
    public ReferenceRegistry WithExtensions(IEnumerable<ReferenceKindSpec> extensions)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        var next = new Dictionary<string, ReferenceKindSpec>(specs, StringComparer.Ordinal);
        foreach (var ext in extensions)
        {
            if (ext is null || !ReferenceParser.IsValidKindSyntax(ext.Kind))
                throw new ArgumentException($"Invalid reference extension kind: '{ext?.Kind}'.", nameof(extensions));
            if (next.TryGetValue(ext.Kind, out var existing) && existing.BuiltIn)
                throw new ArgumentException($"Built-in reference kind cannot be overridden: '{ext.Kind}'.", nameof(extensions));
            next[ext.Kind] = ext with { BuiltIn = false, Prefix = $"longe://{ext.Kind}/" };
        }
        return new ReferenceRegistry(next.Values);
    }
}

public static class ReferenceParser
{
    public const string Scheme = "longe://";
    public const int MaxKindLength = 32;
    public const int MaxSegmentLength = 128;
    public const int MaxLabelLength = 200;
    public const int MaxSpanDigits = 9;

    public static bool IsValidKindSyntax(string? kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > MaxKindLength) return false;
        if (kind[0] is < 'a' or > 'z') return false;
        for (var i = 1; i < kind.Length; i++)
        {
            var c = kind[i];
            if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c == '-'))
                return false;
        }
        return true;
    }

    private static bool IsSegmentChar(char c) =>
        c is >= 'A' and <= 'Z' || c is >= 'a' and <= 'z' || c is >= '0' and <= '9' ||
        c is '.' or '_' or ':' or '-';

    private static bool HasControlChar(string text)
    {
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    private static bool HasForbiddenUriChar(string rest)
    {
        foreach (var c in rest)
        {
            if (c is '?' or '#' or '\\' or '%' or '@' or ' ' || char.IsWhiteSpace(c))
                return true;
        }
        return false;
    }

    private static string? ValidateIdSegment(string segment)
    {
        if (segment.Length == 0) return "EMPTY_SEGMENT";
        if (segment is "." or "..") return "PATH_TRAVERSAL";
        if (segment.Length > MaxSegmentLength) return "INVALID_ID";
        foreach (var c in segment)
        {
            if (!IsSegmentChar(c)) return "FORBIDDEN_CHAR";
        }
        return null;
    }

    /// <summary>R-87. Mirror of <c>Formal.References.parseCanonicalNat</c>: non-empty ASCII digits,
    /// max 9 digits, no leading zeros except <c>"0"</c>.</summary>
    private static bool TryParseCanonicalNat(string text, out int value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > MaxSpanDigits) return false;
        if (text.Length > 1 && text[0] == '0') return false;
        var acc = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '9') return false;
            acc = acc * 10 + (c - '0');
        }
        value = acc;
        return true;
    }

    /// <summary>R-87. Mirror of <c>Formal.References.parseSpanSuffix</c>: split at the LAST colon;
    /// parse half-open <c>[start, end)</c> with strict <c>start &lt; end</c>.</summary>
    private static (string? Error, string Volume, ReferenceSpan? Span) ParseSpanSuffix(string segment)
    {
        var lastColon = segment.LastIndexOf(':');
        if (lastColon < 0) return (null, segment, null);
        var vol = segment[..lastColon];
        var rangeStr = segment[(lastColon + 1)..];
        if (vol.Length == 0) return ("INVALID_RANGE", "", null);
        if (vol is "." or "..") return ("PATH_TRAVERSAL", "", null);
        var bounds = rangeStr.Split('-');
        if (bounds.Length != 2) return ("INVALID_RANGE", "", null);
        if (!TryParseCanonicalNat(bounds[0], out var start) ||
            !TryParseCanonicalNat(bounds[1], out var end) ||
            start >= end)
            return ("INVALID_RANGE", "", null);
        return (null, vol, new ReferenceSpan(start, end));
    }

    /// <summary>R-56 / R-87. Strictly parse a single <c>longe://</c> URI via the kind registry with zero IO.
    /// Exact mirror of <c>Formal.References.parsePointerUri</c> and <c>web/references.js</c>.</summary>
    public static ReferenceParseResult ParseUri(string? raw, ReferenceRegistry? registry = null)
    {
        if (string.IsNullOrEmpty(raw))
            return new(false, null, "EMPTY");
        if (HasControlChar(raw))
            return new(false, null, "CONTROL_CHAR");
        if (!raw.StartsWith(Scheme, StringComparison.Ordinal))
            return new(false, null, "INVALID_SCHEME");

        var rest = raw[Scheme.Length..];
        if (rest.Length == 0)
            return new(false, null, "EMPTY_SEGMENT");
        if (HasForbiddenUriChar(rest))
            return new(false, null, "FORBIDDEN_CHAR");

        var parts = rest.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0) return new(false, null, "EMPTY_SEGMENT");
        }
        if (parts.Length is not (2 or 3 or 4 or 5))
            return new(false, null, "INVALID_PATH");

        var kind = parts[0];
        if (!IsValidKindSyntax(kind))
            return new(false, null, "INVALID_KIND");

        var reg = registry ?? ReferenceRegistry.Default;
        if (!reg.TryGet(kind, out var spec) || spec is null)
            return new(false, null, "UNKNOWN_KIND");

        // R-116: longe://github/<owner>/<repo>/(pull|issues)/<n> (strictly 5 segments, positive canonical integer)
        if (kind == "github")
        {
            if (parts.Length != 5) return new(false, null, "INVALID_PATH");
            var ownerErr = ValidateIdSegment(parts[1]);
            if (ownerErr is not null) return new(false, null, ownerErr);
            var repoErr = ValidateIdSegment(parts[2]);
            if (repoErr is not null) return new(false, null, repoErr);
            if (parts[3] is not ("pull" or "issues")) return new(false, null, "INVALID_PATH");
            if (!TryParseCanonicalNat(parts[4], out var num) || num <= 0) return new(false, null, "INVALID_ID");
            return new(true, new ParsedReference(raw, kind, $"{parts[1]}/{parts[2]}", SlotId: null, ItemId: $"{parts[3]}/{num}", Span: null), null);
        }

        if (parts.Length == 5)
            return new(false, null, "INVALID_PATH");

        var idError = ValidateIdSegment(parts[1]);
        if (idError is not null)
            return new(false, null, idError);

        if (parts.Length == 3)
        {
            if (!spec.AllowItemPath)
                return new(false, null, "INVALID_PATH");
            var itemError = ValidateIdSegment(parts[2]);
            if (itemError is not null)
                return new(false, null, itemError);
            if (spec.AllowSpanSuffix)
            {
                var (spanError, vol, span) = ParseSpanSuffix(parts[2]);
                if (spanError is not null)
                    return new(false, null, spanError);
                return new(true, new ParsedReference(raw, kind, parts[1], SlotId: null, ItemId: vol, Span: span), null);
            }
            return new(true, new ParsedReference(raw, kind, parts[1], SlotId: null, ItemId: parts[2]), null);
        }

        if (parts.Length == 4)
        {
            if (kind != "session" || parts[2] != "slot")
                return new(false, null, "INVALID_PATH");
            var slotError = ValidateIdSegment(parts[3]);
            if (slotError is not null)
                return new(false, null, slotError);
            return new(true, new ParsedReference(raw, kind, parts[1], parts[3]), null);
        }

        if (spec.RequireItemPath)
            return new(false, null, "INVALID_PATH");

        return new(true, new ParsedReference(raw, kind, parts[1], null), null);
    }

    /// <summary>R-87. Slice a string by Unicode scalar values (code points) using half-open <c>[start, end)</c>.
    /// Clamps safely to the string's code-point length without splitting surrogate pairs.</summary>
    public static string SliceCodePoints(string? text, int start, int end)
    {
        if (string.IsNullOrEmpty(text) || start < 0 || end <= start) return "";
        var sb = new StringBuilder();
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (index >= end) break;
            if (index >= start) sb.Append(rune.ToString());
            index++;
        }
        return sb.ToString();
    }

    private static int CountCodePoints(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            count++;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
        }
        return count;
    }

    private static bool IsPrecededByOddBackslashes(string text, int index)
    {
        var count = 0;
        for (var pos = index - 1; pos >= 0 && text[pos] == '\\'; pos--)
            count++;
        return (count & 1) == 1;
    }

    /// <summary>R-56. Linear single-pass tokenizer for inline <c>@[label](longe://...)</c> tokens.
    /// Escapes <c>\[</c>, <c>\]</c>, <c>\\</c> inside labels; an odd run of <c>\</c> before <c>@[</c>
    /// escapes the entire token as literal text.</summary>
    public static InlineParseResult ParseInline(string? text, ReferenceRegistry? registry = null)
    {
        if (string.IsNullOrEmpty(text))
            return new([], [], []);

        var reg = registry ?? ReferenceRegistry.Default;
        var tokens = new List<InlineReferenceToken>();
        var rejected = new List<RejectedReferenceToken>();
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '@' || i + 1 >= text.Length || text[i + 1] != '[' ||
                IsPrecededByOddBackslashes(text, i))
            {
                i++;
                continue;
            }

            var labelBuilder = new StringBuilder();
            var j = i + 2;
            string? labelError = null;
            var closedLabel = false;

            while (j < text.Length)
            {
                var ch = text[j];
                if (ch == '\\')
                {
                    if (j + 1 >= text.Length)
                    {
                        labelError = "UNCLOSED_TOKEN";
                        break;
                    }
                    var next = text[j + 1];
                    if (next is '\\' or '[' or ']')
                    {
                        labelBuilder.Append(next);
                        j += 2;
                        continue;
                    }
                    labelError = "FORBIDDEN_CHAR";
                    j += 2;
                    break;
                }
                if (ch < 0x20 || ch == 0x7F)
                {
                    labelError = "UNESCAPED_CONTROL";
                    break;
                }
                if (ch == '[')
                {
                    labelError = "FORBIDDEN_CHAR";
                    break;
                }
                if (ch == ']')
                {
                    closedLabel = true;
                    break;
                }
                labelBuilder.Append(ch);
                j++;
            }

            if (labelError is not null)
            {
                if (j < text.Length && text[j] == '\n') j++;
                var end = Math.Min(text.Length, Math.Max(j, i + 2));
                rejected.Add(new(text[i..end], labelError, i, end - i));
                i = end;
                continue;
            }

            if (!closedLabel)
            {
                rejected.Add(new(text[i..], "UNCLOSED_TOKEN", i, text.Length - i));
                break;
            }

            if (j + 1 >= text.Length || text[j + 1] != '(')
            {
                // Bare @[label] without (uri) is ordinary text.
                i = j + 1;
                continue;
            }

            var k = j + 2;
            var closeParen = -1;
            while (k < text.Length)
            {
                var c = text[k];
                if (c == ')')
                {
                    closeParen = k;
                    break;
                }
                if (c is '\n' or '\r')
                    break;
                k++;
            }

            if (closeParen < 0)
            {
                rejected.Add(new(text[i..k], "UNCLOSED_TOKEN", i, k - i));
                i = k;
                continue;
            }

            var rawToken = text[i..(closeParen + 1)];
            var label = labelBuilder.ToString();
            var uriText = text[(j + 2)..closeParen];

            if (string.IsNullOrWhiteSpace(label))
            {
                rejected.Add(new(rawToken, "EMPTY_LABEL", i, rawToken.Length));
                i = closeParen + 1;
                continue;
            }

            if (CountCodePoints(label) > MaxLabelLength)
            {
                rejected.Add(new(rawToken, "LABEL_TOO_LONG", i, rawToken.Length));
                i = closeParen + 1;
                continue;
            }

            var parsed = ParseUri(uriText, reg);
            if (!parsed.Ok || parsed.Reference is null)
            {
                rejected.Add(new(rawToken, parsed.Error ?? "INVALID_PATH", i, rawToken.Length));
                i = closeParen + 1;
                continue;
            }

            tokens.Add(new(rawToken, label, parsed.Reference, i, rawToken.Length));
            if (seen.Add(parsed.Reference.Raw))
                unique.Add(parsed.Reference.Raw);
            i = closeParen + 1;
        }

        return new(tokens, rejected, unique);
    }

    /// <summary>R-58. Ordered, deduplicated URI pointers to persist in Journal (never summary bodies).</summary>
    public static string[] ExtractReferencedUris(string? text, ReferenceRegistry? registry = null) =>
        [.. ParseInline(text, registry).UniqueUris];
}
