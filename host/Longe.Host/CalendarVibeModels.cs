namespace Longe.Host;

// D-138, Calendar R-8, S-10, A-12. Strict NativeAOT-compatible DTOs for Calendar Vibe Coding traces.

public sealed record CalendarVibeAccountInfo(
    string Login,
    string Host,
    bool Active,
    string[] Scopes);

public sealed record CalendarVibeStatusView(
    bool Installed,
    string? Version,
    bool Authenticated,
    string? ActiveLogin,
    CalendarVibeAccountInfo[] Accounts,
    string? RateLimitResetAt,
    string? Detail,
    string Source = "unavailable",
    bool GitHubAppAvailable = false,
    string? GitHubAppFetchedAt = null,
    string? SourceNotice = null);

public sealed record CalendarVibePersonInput(
    string? Id = null,
    string? Name = null,
    string[]? Logins = null);

public sealed record CalendarVibeFilterInput(
    string[]? PersonIds = null,
    string[]? Logins = null,
    string[]? Kinds = null,
    string? Repo = null,
    string? Visibility = null,
    bool HideMerges = false,
    string? Query = null);

public sealed record CalendarVibeQueryInput(
    string? Date = null,
    int? TzOffsetMinutes = null,
    CalendarVibePersonInput[]? People = null,
    bool ForceRefresh = false,
    bool IncludePrBranchCommits = true,
    CalendarVibeFilterInput? Filter = null);

public sealed record CalendarVibeOpenInput(string? Url = null);

public sealed record CalendarVibeOpenResult(bool Ok, string Url);

public sealed record CalendarVibeAccountStatus(
    string Login,
    string PersonId,
    string PersonName,
    string Status,
    bool FromCache,
    bool Truncated,
    string? DisplayName,
    string? AvatarUrl,
    string? Warning,
    string? RateLimitResetAt);

public sealed record CalendarVibeItem(
    string Id,
    string Kind,
    string Action,
    string[] Actions,
    string OccurredAt,
    string Time,
    string PersonId,
    string PersonName,
    string GithubLogin,
    string Repo,
    bool IsPrivate,
    string Title,
    string Url,
    int? Number,
    string? Sha,
    string? ShortSha,
    string? State,
    bool IsDraft,
    bool IsMergeCommit,
    int? SourcePrNumber,
    int? Additions,
    int? Deletions,
    int? ChangedFiles);

public sealed record CalendarVibePersonSummary(
    string PersonId,
    string PersonName,
    string[] Logins,
    int TotalItems,
    int CommitCount,
    int PrOpenedCount,
    int PrMergedCount,
    int IssueOpenedCount,
    int IssueClosedCount,
    int ActiveReposCount,
    int Additions,
    int Deletions);

public sealed record CalendarVibeRepoSummary(
    string Repo,
    bool IsPrivate,
    int TotalItems,
    int CommitCount,
    int PrCount,
    int IssueCount);

public sealed record CalendarVibeSummary(
    int TotalItems,
    int CommitCount,
    int PrOpenedCount,
    int PrMergedCount,
    int IssueOpenedCount,
    int IssueClosedCount,
    int ActiveReposCount,
    int Additions,
    int Deletions,
    int[] HourlyBuckets,
    CalendarVibePersonSummary[] ByPerson,
    CalendarVibeRepoSummary[] ByRepo);

public sealed record CalendarVibeQueryResult(
    string Date,
    int TzOffsetMinutes,
    string FetchedAt,
    bool FromCache,
    bool Truncated,
    string[] Warnings,
    CalendarVibeAccountStatus[] AccountStatuses,
    CalendarVibeSummary Summary,
    CalendarVibeItem[] Items,
    string Source = "gh_cli",
    string? SourceNotice = null);

internal sealed record CalendarVibeRawItem(
    string Id,
    string Kind,
    string Action,
    string[] Actions,
    string OccurredAtUtc,
    string GithubLogin,
    string Repo,
    bool IsPrivate,
    string Title,
    string Url,
    int? Number,
    string? Sha,
    string? ShortSha,
    string? State,
    bool IsDraft,
    bool IsMergeCommit,
    int? SourcePrNumber,
    int? Additions,
    int? Deletions,
    int? ChangedFiles);

internal sealed record CalendarVibeAccountCacheEntry(
    int Schema,
    string Date,
    int TzOffsetMinutes,
    bool IncludePrBranchCommits,
    string Login,
    string FetchedAtUtc,
    string Status,
    bool Truncated,
    string? DisplayName,
    string? AvatarUrl,
    string? Warning,
    CalendarVibeRawItem[] Items);
