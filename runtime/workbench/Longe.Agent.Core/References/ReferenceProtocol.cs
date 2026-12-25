using System.Text;

namespace Longe.Agent.Core.References;

// #228, Host R-51, T-61, T-62. Zero-IO pure core URI syntax, kind registry, and inline token parser.
// Shared across Longe.Core/Host, Longe.Agent, Longe.Worker, and parity-tested against web/references.js.

public enum ReferenceScope
{
    Session = 0,
    Project = 1,
    Global = 2
}

public sealed record ReferenceKindSpec(
    string Kind,
    string Label,
    string Prefix,
    ReferenceScope Scope,
    string ModelHint,
    bool BuiltIn = true,
    bool PublicOnly = false,
    bool AllowItemPath = false);

public sealed record ParsedReference(
    string Raw,
    string Kind,
    string Id,
    string? SlotId = null,
    string? ItemId = null)
{
    public bool IsSlotAddress => SlotId is not null;
    public bool IsItemAddress => ItemId is not null;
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
    /// <summary>R-51, #225. Rearview references may ONLY expose these four public columns.</summary>
    public static readonly IReadOnlyList<string> RearviewPublicFields =
        ["bucket", "kind", "code", "receipt"];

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
            "倒后镜公开记录；强制仅暴露公开四列（bucket/kind/code/receipt），不含本地关联列。",
            BuiltIn: true, PublicOnly: true),
        new("app", "应用", "longe://app/", ReferenceScope.Global,
            "已安装应用指针；按当前接线与代次实时鉴权。")
    ];

    /// <summary>M6 #229, D-105. Extension kind spec for single-book external note pointers
    /// <c>longe://note/&lt;bookId&gt;/&lt;noteId&gt;</c> using opaque stable IDs.</summary>
    public static readonly ReferenceKindSpec NoteKind = new(
        "note", "笔记", "longe://note/", ReferenceScope.Session,
        "授权单本笔记指针；longe://note/<bookId>/<noteId> 仅在已授权本会话内按实时授权与纯页面状态解析，严禁脑补未打开内容。",
        BuiltIn: false, PublicOnly: false, AllowItemPath: true);

    public static ReferenceRegistry Default { get; } = new(BuiltInKinds);
    public static ReferenceRegistry WithNoteExtension { get; } = Default.WithExtensions([NoteKind]);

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
    /// R-51. Register M4 wiring-declared extension object kinds (e.g. note, meeting, writing).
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

    /// <summary>R-51. Strictly parse a single <c>longe://&lt;kind&gt;/&lt;id&gt;</c> or
    /// <c>longe://session/&lt;sessionId&gt;/slot/&lt;slotId&gt;</c> URI with zero IO.</summary>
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
        if (parts.Length is not (2 or 3 or 4))
            return new(false, null, "INVALID_PATH");

        var kind = parts[0];
        if (!IsValidKindSyntax(kind))
            return new(false, null, "INVALID_KIND");

        var reg = registry ?? ReferenceRegistry.Default;
        if (!reg.TryGet(kind, out var spec) || spec is null)
            return new(false, null, "UNKNOWN_KIND");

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

        return new(true, new ParsedReference(raw, kind, parts[1], null), null);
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

    /// <summary>R-51. Linear single-pass tokenizer for inline <c>@[label](longe://...)</c> tokens.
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

    /// <summary>R-53. Ordered, deduplicated URI pointers to persist in Journal (never summary bodies).</summary>
    public static string[] ExtractReferencedUris(string? text, ReferenceRegistry? registry = null) =>
        [.. ParseInline(text, registry).UniqueUris];
}
