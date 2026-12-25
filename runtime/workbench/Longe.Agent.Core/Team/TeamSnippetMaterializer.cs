using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.Team;

// M13 Team R-3, S-3, A-2.
// Allowlist-based local snippet materializer and host-side privacy validator.
// Strips local absolute paths, private sessionId/memoryId, sensitivity tags, and local tags.
// Always stamps honest attribution ("由 <成员> 从本机摘录提交").

public interface ITeamUriScanner
{
    IReadOnlyList<(string RawUri, string Kind)> ScanUris(string text);
}

public sealed record LocalSnippetSource(
    string? DisplayTitle,
    string? ExcerptText,
    string? RawUri = null,
    string? AbsolutePath = null,
    string? SessionId = null,
    string? MemoryId = null,
    string? SensitivityTag = null,
    IReadOnlyList<string>? LocalTags = null);

public sealed record MaterializedSnippet(
    string DisplayTitle,
    string ExcerptText,
    string OriginKind,
    string SourceLabel);

public sealed record MaterializationResult(
    MaterializedSnippet Snippet,
    IReadOnlyList<string> StrippedFields);

public sealed record TeamRefValidationResult(
    bool Ok,
    string? ErrorCode,
    string? Detail,
    IReadOnlyList<MaterializedSnippet> AcceptedSnippets);

public static partial class TeamSnippetMaterializer
{
    public const string LocalExcerptOriginKind = "local_excerpt";

    public static readonly FrozenSet<string> HostObjectKinds = new[]
    {
        "team-message",
        "team-file",
        "team-project"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly FrozenSet<string> AllowedSnippetJsonFields = new[]
    {
        "displayTitle",
        "excerptText",
        "originKind",
        "sourceLabel"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly FrozenSet<string> ForbiddenMetadataFields = new[]
    {
        "absolutePath",
        "localPath",
        "path",
        "filePath",
        "sessionId",
        "memoryId",
        "sensitivity",
        "sensitivityLevel",
        "sensitivityTag",
        "watermark",
        "localTags",
        "tags",
        "rawUri",
        "uri",
        "hostVerified",
        "verified",
        "callbackUrl",
        "reversePort",
        "memberEndpoint",
        "draft",
        "privateChat"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly ITeamUriScanner DefaultUriScanner = new BasicTeamUriScanner();

    private sealed class BasicTeamUriScanner : ITeamUriScanner
    {
        public IReadOnlyList<(string RawUri, string Kind)> ScanUris(string text)
        {
            if (string.IsNullOrEmpty(text)) return [];
            var list = new List<(string RawUri, string Kind)>();
            foreach (Match m in LongeUriRegex().Matches(text))
            {
                list.Add((m.Value, m.Groups["kind"].Value));
            }
            return list;
        }
    }

    public static TeamRefOrigin ClassifyKind(string? kind)
    {
        if (string.IsNullOrEmpty(kind)) return TeamRefOrigin.LocalUnknown;
        if (HostObjectKinds.Contains(kind)) return TeamRefOrigin.HostObject;
        return kind switch
        {
            "file" => TeamRefOrigin.LocalFile,
            "session" or "message" => TeamRefOrigin.LocalSession,
            "memory" => TeamRefOrigin.LocalMemory,
            _ => TeamRefOrigin.LocalUnknown
        };
    }

    public static bool ContainsAbsoluteLocalPath(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return PosixHomePathRegex().IsMatch(text) ||
               PosixTempPathRegex().IsMatch(text) ||
               WindowsUserPathRegex().IsMatch(text) ||
               FileUriRegex().IsMatch(text);
    }

    public static string ExtractRelativeDisplayTitle(string? rawTitle, string? fallbackAbsolutePath = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(rawTitle) ? rawTitle.Trim() : (fallbackAbsolutePath ?? "").Trim();
        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            candidate = candidate["file://".Length..];
        if (candidate.StartsWith("longe://", StringComparison.OrdinalIgnoreCase))
        {
            var slash = candidate.IndexOf('/', "longe://".Length);
            candidate = slash >= 0 ? candidate[(slash + 1)..] : "excerpt";
        }
        candidate = candidate.Replace('\\', '/');
        var lastSlash = candidate.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash < candidate.Length - 1)
            candidate = candidate[(lastSlash + 1)..];
        else if (lastSlash >= 0)
            candidate = candidate.Trim('/');
        if (candidate.Length >= 2 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':')
            candidate = candidate[2..].TrimStart('/');
        candidate = RedactLocalPathsAndUris(candidate);
        if (candidate.Length > 120) candidate = candidate[..120];
        return string.IsNullOrWhiteSpace(candidate) ? "本机摘录" : candidate;
    }

    public static string RedactLocalPathsAndUris(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var clean = PosixHomePathRegex().Replace(text, "[已剥离本机路径]");
        clean = PosixTempPathRegex().Replace(clean, "[已剥离本机路径]");
        clean = WindowsUserPathRegex().Replace(clean, "[已剥离本机路径]");
        clean = FileUriRegex().Replace(clean, "[已剥离本机路径]");
        clean = LongeUriRegex().Replace(clean, m =>
            HostObjectKinds.Contains(m.Groups["kind"].Value) ? m.Value : "[本机引用已摘录]");
        return clean;
    }

    /// <summary>
    /// Member-side allowlist materializer (R-3). Drops all private metadata fields and returns
    /// both the sanitized wire snippet and the list of stripped metadata field names for preview UI.
    /// </summary>
    public static MaterializationResult Materialize(LocalSnippetSource source, string memberDisplayName)
    {
        ArgumentNullException.ThrowIfNull(source);
        var stripped = new List<string>();
        if (!string.IsNullOrEmpty(source.AbsolutePath) || ContainsAbsoluteLocalPath(source.DisplayTitle) || ContainsAbsoluteLocalPath(source.ExcerptText))
            stripped.Add("absolutePath");
        if (!string.IsNullOrEmpty(source.RawUri))
            stripped.Add("rawUri");
        if (!string.IsNullOrEmpty(source.SessionId))
            stripped.Add("sessionId");
        if (!string.IsNullOrEmpty(source.MemoryId))
            stripped.Add("memoryId");
        if (!string.IsNullOrEmpty(source.SensitivityTag))
            stripped.Add("sensitivityTag");
        if (source.LocalTags is { Count: > 0 })
            stripped.Add("localTags");

        var title = ExtractRelativeDisplayTitle(source.DisplayTitle, source.AbsolutePath);
        var body = RedactLocalPathsAndUris((source.ExcerptText ?? "").Trim());
        if (body.Length > 8000) body = body[..8000];
        var label = TeamHostPolicy.FormatHonestExcerptLabel(memberDisplayName);
        return new MaterializationResult(
            new MaterializedSnippet(title, body, LocalExcerptOriginKind, label),
            stripped);
    }

    /// <summary>
    /// Serializes a materialized snippet strictly via allowlist fields (never emits private metadata).
    /// </summary>
    public static string SerializeAllowlistJson(MaterializedSnippet snippet)
    {
        ArgumentNullException.ThrowIfNull(snippet);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("displayTitle", snippet.DisplayTitle);
            writer.WriteString("excerptText", snippet.ExcerptText);
            writer.WriteString("originKind", LocalExcerptOriginKind);
            writer.WriteString("sourceLabel", snippet.SourceLabel);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Host-side strict validation (R-3). Rejects unmaterialized local URIs anywhere in the text
    /// or snippet body, rejects non-allowlist metadata fields, and overwrites sourceLabel from
    /// the authenticated author identity.
    /// </summary>
    public static TeamRefValidationResult ValidateSubmission(
        string? bodyText,
        IReadOnlyList<JsonElement>? snippetObjects,
        string authenticatedAuthorName,
        ITeamUriScanner? scanner = null)
    {
        var uriScanner = scanner ?? DefaultUriScanner;
        if (!string.IsNullOrEmpty(bodyText))
        {
            foreach (var (rawUri, kind) in uriScanner.ScanUris(bodyText))
            {
                var origin = ClassifyKind(kind);
                if (TeamHostPolicy.CheckReference(origin, TeamMaterialization.Unmaterialized) != TeamSubmitRefDecision.AllowHostRef)
                {
                    return new TeamRefValidationResult(
                        Ok: false,
                        ErrorCode: "UNMATERIALIZED_LOCAL_URI",
                        Detail: $"提交包含未物化的本机引用：{rawUri}",
                        AcceptedSnippets: []);
                }
            }
        }

        var accepted = new List<MaterializedSnippet>();
        if (snippetObjects is { Count: > 0 })
        {
            foreach (var el in snippetObjects)
            {
                if (el.ValueKind != JsonValueKind.Object)
                    return new TeamRefValidationResult(false, "UNSANITIZED_SNIPPET", "摘录必须是 JSON 对象。", []);

                string? displayTitle = null;
                string? excerptText = null;
                foreach (var prop in el.EnumerateObject())
                {
                    if (!AllowedSnippetJsonFields.Contains(prop.Name) || ForbiddenMetadataFields.Contains(prop.Name))
                    {
                        return new TeamRefValidationResult(
                            Ok: false,
                            ErrorCode: "UNSANITIZED_SNIPPET",
                            Detail: $"摘录包含禁止上送的本机私有字段：{prop.Name}",
                            AcceptedSnippets: []);
                    }
                    if (prop.Name == "displayTitle" && prop.Value.ValueKind == JsonValueKind.String)
                        displayTitle = prop.Value.GetString();
                    if (prop.Name == "excerptText" && prop.Value.ValueKind == JsonValueKind.String)
                        excerptText = prop.Value.GetString();
                    if (prop.Name == "originKind" && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var origin = prop.Value.GetString();
                        if (!string.Equals(origin, LocalExcerptOriginKind, StringComparison.Ordinal))
                            return new TeamRefValidationResult(false, "UNSANITIZED_SNIPPET", "摘录来源类型只能为 local_excerpt。", []);
                    }
                }

                if (string.IsNullOrWhiteSpace(displayTitle) || string.IsNullOrWhiteSpace(excerptText))
                    return new TeamRefValidationResult(false, "UNSANITIZED_SNIPPET", "摘录必须包含可见标题与正文。", []);

                if (ContainsAbsoluteLocalPath(displayTitle) || ContainsAbsoluteLocalPath(excerptText))
                {
                    return new TeamRefValidationResult(
                        Ok: false,
                        ErrorCode: "UNSANITIZED_SNIPPET",
                        Detail: "摘录中仍包含本机绝对路径，已拒收。",
                        AcceptedSnippets: []);
                }

                foreach (var (_, kind) in uriScanner.ScanUris(displayTitle))
                {
                    if (ClassifyKind(kind) != TeamRefOrigin.HostObject)
                        return new TeamRefValidationResult(false, "UNMATERIALIZED_LOCAL_URI", "摘录标题包含未物化的本机引用。", []);
                }
                foreach (var (_, kind) in uriScanner.ScanUris(excerptText))
                {
                    if (ClassifyKind(kind) != TeamRefOrigin.HostObject)
                        return new TeamRefValidationResult(false, "UNMATERIALIZED_LOCAL_URI", "摘录正文包含未物化的本机引用。", []);
                }

                // Always stamp honest attribution server-side from the authenticated member identity.
                accepted.Add(new MaterializedSnippet(
                    displayTitle.Trim(),
                    excerptText.Trim(),
                    LocalExcerptOriginKind,
                    TeamHostPolicy.FormatHonestExcerptLabel(authenticatedAuthorName)));
            }
        }

        return new TeamRefValidationResult(true, null, null, accepted);
    }

    [GeneratedRegex(@"longe://(?<kind>[a-z][a-z0-9-]{0,31})/[^\s\]\)\>\""']+")]
    private static partial Regex LongeUriRegex();

    [GeneratedRegex(@"(?<!\w)/(?:Users|home)/[^\s\""'<>\\]+")]
    private static partial Regex PosixHomePathRegex();

    [GeneratedRegex(@"(?<!\w)/(?:private/var|private/tmp|var/folders)/[^\s\""'<>\\]+")]
    private static partial Regex PosixTempPathRegex();

    [GeneratedRegex(@"[A-Za-z]:\\(?:Users|Documents and Settings)\\[^\s\""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"file://[^\s\""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex FileUriRegex();
}
