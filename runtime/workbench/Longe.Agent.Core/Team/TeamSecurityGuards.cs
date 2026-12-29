using System.Text.RegularExpressions;
using Longe.Agent.Core.Security;

namespace Longe.Agent.Core.Team;

// M13 Team #243, R-9, R-12.
// - M11 (#217) bidirectional memory isolation guard:
//     1) Blocks <pinned_memory> / <personal_memory> blocks from entering team submits or team Agent prompts.
//     2) Deterministically rejects any team-scoped event/message from writing local auto-memory or PendingCandidate.
// - Wave 1 #237 integration: delegates outbound secret-shape screening directly to
//   Longe.Agent.Core.Security.CredentialPhishingScreener.ScreenOutboundShapes (zero duplication).
// - Wave 1 #228 integration: declares exact team host object kinds ready for ReferenceRegistry.WithExtensions.

public sealed record TeamMemoryIsolationVerdict(
    bool Allowed,
    string? ErrorCode,
    string? Message);

public sealed record TeamReferenceKindDescriptor(
    string Kind,
    string Label,
    string Prefix,
    string Scope,
    string ModelHint);

public static partial class TeamMemoryIsolationGuard
{
    public const string LocalScope = "local";
    public const string TeamScope = "team";

    public static bool ContainsLocalMemoryFence(string? text) =>
        !string.IsNullOrEmpty(text) && LocalMemoryFenceRegex().IsMatch(text);

    /// <summary>R-9, M11 (#217): Rejects any outbound team submission or team Agent prompt containing
    /// local &lt;pinned_memory&gt; or &lt;personal_memory&gt; recall blocks.</summary>
    public static TeamMemoryIsolationVerdict ValidateNoLocalMemoryForTeam(
        string? bodyText,
        IEnumerable<MaterializedSnippet>? snippets = null)
    {
        if (ContainsLocalMemoryFence(bodyText))
        {
            return new TeamMemoryIsolationVerdict(
                Allowed: false,
                ErrorCode: "LOCAL_MEMORY_LEAK_BLOCKED",
                Message: "已拦截：向团队公域提交或 @ 团队 Agent 时禁止注入本机 <pinned_memory> 或 <personal_memory>。");
        }
        if (snippets is not null)
        {
            foreach (var snippet in snippets)
            {
                if (ContainsLocalMemoryFence(snippet.DisplayTitle) || ContainsLocalMemoryFence(snippet.ExcerptText))
                {
                    return new TeamMemoryIsolationVerdict(
                        Allowed: false,
                        ErrorCode: "LOCAL_MEMORY_LEAK_BLOCKED",
                        Message: "已拦截：本机摘录中禁止携带 <pinned_memory> 或 <personal_memory> 块。");
                }
            }
        }
        return new TeamMemoryIsolationVerdict(true, null, null);
    }

    /// <summary>R-9, M11 (#217): Team public feed content can NEVER enter local auto-memory or PendingCandidate.</summary>
    public static bool CanWriteToLocalMemory(string? sourceBaseScope) =>
        string.Equals(sourceBaseScope, LocalScope, StringComparison.Ordinal);

    /// <summary>R-9, M11 (#217): Filters out every item originating from the team domain before local memory ingestion.</summary>
    public static IReadOnlyList<(string BaseScope, string Content)> FilterForLocalMemoryQueue(
        IEnumerable<(string BaseScope, string Content)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Where(i => CanWriteToLocalMemory(i.BaseScope)).ToArray();
    }

    [GeneratedRegex(@"<\s*/?\s*(?:pinned_memory|personal_memory)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalMemoryFenceRegex();
}

public static class TeamOutboundGuard
{
    public const string SecretBlockedCode = "OUTBOUND_SECRET_BLOCKED";

    /// <summary>R-12, #237: Screens outbound team submission text and materialized snippets using the
    /// shared zero-dependency CredentialPhishingScreener. Returned metadata NEVER includes raw secret values.</summary>
    public static ScreeningResult ScreenSubmission(
        string? bodyText,
        IEnumerable<MaterializedSnippet>? snippets = null)
    {
        var matches = new List<ScreeningMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Merge(ScreeningResult result)
        {
            foreach (var m in result.Matches)
            {
                if (seen.Add(m.RuleId)) matches.Add(m);
            }
        }

        Merge(CredentialPhishingScreener.ScreenOutboundShapes(bodyText));
        if (snippets is not null)
        {
            foreach (var s in snippets)
            {
                Merge(CredentialPhishingScreener.ScreenOutboundShapes(s.DisplayTitle));
                Merge(CredentialPhishingScreener.ScreenOutboundShapes(s.ExcerptText));
            }
        }

        return matches.Count == 0
            ? ScreeningResult.Clean
            : new ScreeningResult(ScreeningSeverity.Terminate, matches);
    }

    public static void EnsureSafeForTeam(
        string? bodyText,
        IEnumerable<MaterializedSnippet>? snippets = null)
    {
        var memoryCheck = TeamMemoryIsolationGuard.ValidateNoLocalMemoryForTeam(bodyText, snippets);
        if (!memoryCheck.Allowed)
            throw new TeamProtocolException(memoryCheck.ErrorCode!, 400, memoryCheck.Message!);

        var result = ScreenSubmission(bodyText, snippets);
        if (result.IsBlocked)
        {
            var summaries = string.Join("；", result.Matches.Select(m => m.Summary));
            throw new TeamProtocolException(
                SecretBlockedCode,
                400,
                $"已拦截提交：{summaries}。草稿已保留，请删除或脱敏后再提交。");
        }
    }
}

public static class TeamReferenceAdapter
{
    // Matches #228 ReferenceRegistry.WithExtensions schema for host-resolvable team object kinds.
    public static readonly IReadOnlyList<TeamReferenceKindDescriptor> TeamHostExtensions =
    [
        new("team-message", "团队消息", "longe://team-message/", "Global",
            "团队主机已提交消息槽位指针；可原样提交并在团队主机解析。"),
        new("team-file", "团队文件", "longe://team-file/", "Global",
            "团队主机共享文件指针；按团队边界与成员角色双重裁剪。"),
        new("team-project", "团队项目", "longe://team-project/", "Global",
            "团队主机公共项目指针；不包含任何成员本机路径。")
    ];

    public static bool IsHostResolvableKind(string? kind) =>
        kind is not null && TeamSnippetMaterializer.HostObjectKinds.Contains(kind);
}
