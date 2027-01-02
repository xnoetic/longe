using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Longe.Core;

namespace Longe.Host;

// D-138, Calendar R-1, R-7, R-8, S-10, A-12.
// Host-trusted GitHub Vibe Coding trace collector powered by local `gh` CLI:
// - Reads only the active `gh` CLI account credentials via `gh` subprocesses (zero token handling).
// - Dual-channel collection: GraphQL `search(type: ISSUE)` (5,000 pts/hr) + REST `search/commits`,
//   deduplicating commits across default branch & active PR branches and merging same-day PR/Issue actions.
// - Per-(date, login) SingleFlight deduplication, bounded concurrency (<= 3), two-tier memory + Host-private
//   disk cache (5-min TTL until the day is over, durable once fetched after it; skips disk writes on STORAGE_PAUSED).

internal sealed class CalendarVibeService
{
    internal const int MaxAccountsPerQuery = 20;
    internal const int MaxPeoplePerQuery = 30;
    internal const int MaxPagesPerBucket = 3; // 3 * 100 = 300 items max per channel bucket
    internal const int MaxCommitPages = 10; // GitHub search never serves more than 1000 results
    internal const int MaxPrPages = 10; // 10 * 50 = 500 pull requests scanned for branch commits
    internal const int MaxMemoryEntries = 256;
    internal const int CacheSchemaVersion = 2;
    private const int MaxConcurrency = 3;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TodayCacheTtl = TimeSpan.FromMinutes(5);
    // GitHub search indexes with a delay. A day read before this much time has passed since it ended is not final.
    private static readonly TimeSpan FinalizationDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NotFoundMemoryTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromSeconds(60);

    internal static readonly Regex DatePattern = new(@"^(20\d{2})-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$", RegexOptions.Compiled);
    internal static readonly Regex GithubLoginPattern = new(@"^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,38})$", RegexOptions.Compiled);
    private static readonly Regex GhVersionPattern = new(@"gh version\s+([0-9]+\.[0-9]+\.[0-9]+[^\s]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RetryAfterSecondsPattern = new(@"retry[- ]after[:\s]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResetEpochPattern = new(@"x-ratelimit-reset[:\s]+(\d{9,12})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string InitialGraphQlQuery = """
        query($login: String!, $qCreated: String!, $qMerged: String!, $qClosed: String!, $qUpdatedPrs: String!, $includePrCommits: Boolean!) {
          user(login: $login) {
            login
            name
            avatarUrl
          }
          created: search(query: $qCreated, type: ISSUE, first: 100) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on Issue {
                __typename
                number
                title
                state
                url
                createdAt
                closedAt
                updatedAt
                repository { nameWithOwner isPrivate }
              }
              ... on PullRequest {
                __typename
                number
                title
                state
                url
                createdAt
                mergedAt
                closedAt
                updatedAt
                isDraft
                id
                repository { nameWithOwner isPrivate }
              }
            }
          }
          merged: search(query: $qMerged, type: ISSUE, first: 100) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on PullRequest {
                __typename
                number
                title
                state
                url
                createdAt
                mergedAt
                closedAt
                updatedAt
                isDraft
                id
                repository { nameWithOwner isPrivate }
              }
            }
          }
          closed: search(query: $qClosed, type: ISSUE, first: 100) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on Issue {
                __typename
                number
                title
                state
                url
                createdAt
                closedAt
                updatedAt
                repository { nameWithOwner isPrivate }
              }
            }
          }
          updatedPrs: search(query: $qUpdatedPrs, type: ISSUE, first: 50) @include(if: $includePrCommits) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on PullRequest {
                number
                repository { nameWithOwner isPrivate }
                commits(last: 50) {
                  totalCount
                  nodes {
                    commit {
                      oid
                      abbreviatedOid
                      authoredDate
                      committedDate
                      messageHeadline
                      url
                      parents(first: 2) { totalCount }
                      author {
                        user { login }
                        name
                      }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    private const string PrCommitsPageGraphQlQuery = """
        query($q: String!, $cursor: String!) {
          bucket: search(query: $q, type: ISSUE, first: 50, after: $cursor) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on PullRequest {
                number
                repository { nameWithOwner isPrivate }
                commits(last: 50) {
                  totalCount
                  nodes {
                    commit {
                      oid
                      abbreviatedOid
                      authoredDate
                      committedDate
                      messageHeadline
                      url
                      parents(first: 2) { totalCount }
                      author {
                        user { login }
                        name
                      }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    private const string PageGraphQlQuery = """
        query($q: String!, $cursor: String!) {
          bucket: search(query: $q, type: ISSUE, first: 100, after: $cursor) {
            issueCount
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on Issue {
                __typename
                number
                title
                state
                url
                createdAt
                closedAt
                updatedAt
                repository { nameWithOwner isPrivate }
              }
              ... on PullRequest {
                __typename
                number
                title
                state
                url
                createdAt
                mergedAt
                closedAt
                updatedAt
                isDraft
                id
                repository { nameWithOwner isPrivate }
              }
            }
          }
        }
        """;

    // GitHub computes diff sizes on demand. Asking for a busy day's worth inside the searches above runs into its
    // ten-second limit and loses the whole answer (HTTP 502), so they are read afterwards in small batches.
    private const string DiffStatsGraphQlQuery = """
        query($ids: [ID!]!) {
          nodes(ids: $ids) {
            ... on PullRequest { id additions deletions changedFiles }
          }
        }
        """;
    private const int DiffStatsBatchSize = 20;

    private sealed record AccountFetchOutcome(
        string Login,
        string Status,
        bool FromCache,
        bool Truncated,
        string? DisplayName,
        string? AvatarUrl,
        string? Warning,
        string? RateLimitResetAt,
        DateTimeOffset FetchedAtUtc,
        CalendarVibeRawItem[] Items);

    private sealed class MutableIssueOrPr
    {
        public required string Kind { get; init; }
        public required string Repo { get; init; }
        public bool IsPrivate { get; set; }
        public required int Number { get; init; }
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        public string State { get; set; } = "";
        public bool IsDraft { get; set; }
        public string? NodeId { get; set; }
        public int? Additions { get; set; }
        public int? Deletions { get; set; }
        public int? ChangedFiles { get; set; }
        public DateTimeOffset? CreatedAtUtc { get; set; }
        public DateTimeOffset? MergedAtUtc { get; set; }
        public DateTimeOffset? ClosedAtUtc { get; set; }
    }

    private sealed class MutableCommit
    {
        public required string Sha { get; init; }
        public required string ShortSha { get; init; }
        public required string Repo { get; init; }
        public bool IsPrivate { get; set; }
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        public DateTimeOffset AuthoredAtUtc { get; set; }
        public bool IsMergeCommit { get; set; }
        public int? SourcePrNumber { get; set; }
    }

    private readonly string hostHome;
    private readonly string cacheRoot;
    private readonly StorageHealth? health;
    private readonly IGhCliRunner runner;
    private readonly ISystemBrowserLauncher? browserLauncher;
    private readonly TimeProvider clock;
    private readonly Func<string?>? resolveGitHubWorkerHome;
    private readonly SemaphoreSlim fetchConcurrency = new(MaxConcurrency, MaxConcurrency);
    private readonly ConcurrentDictionary<string, AccountFetchOutcome> memoryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<AccountFetchOutcome>>> inFlight = new(StringComparer.Ordinal);
    private readonly Lock rateLimitLock = new();
    private DateTimeOffset? rateLimitResetUtc;

    private const string GitHubAppSourceNotice = "只含已授权仓库，日历可见私有仓名称与标题；打开 GitHub 应用刷新";

    private sealed record GitHubAppActivitySnapshot(
        bool Available,
        string? LatestFetchedAt,
        string[] Accounts,
        CalendarVibeRawItem[] Items);

    internal CalendarVibeService(
        string hostHome,
        StorageHealth? health,
        IGhCliRunner runner,
        ISystemBrowserLauncher? browserLauncher = null,
        TimeProvider? clock = null,
        Func<string?>? resolveGitHubWorkerHome = null)
    {
        this.hostHome = hostHome;
        cacheRoot = Path.Combine(hostHome, "cache", "calendar-vibe");
        this.health = health;
        this.runner = runner;
        this.browserLauncher = browserLauncher;
        this.clock = clock ?? TimeProvider.System;
        this.resolveGitHubWorkerHome = resolveGitHubWorkerHome;
    }

    public async Task<CalendarVibeStatusView> GetStatusAsync(CancellationToken token)
    {
        var ghApp = ReadGitHubAppActivitySnapshot(filterDate: null);
        var versionRes = await runner.RunAsync(["--version"], StatusTimeout, token).ConfigureAwait(false);
        if (versionRes.NotFound)
        {
            if (ghApp.Available)
                return BuildGitHubAppFallbackStatus(ghApp);
            return new CalendarVibeStatusView(
                Installed: false,
                Version: null,
                Authenticated: false,
                ActiveLogin: null,
                Accounts: [],
                RateLimitResetAt: ActiveRateLimitResetIso(),
                Detail: "未检测到本机 gh CLI，请先安装并执行 gh auth login。",
                Source: "unavailable",
                GitHubAppAvailable: false,
                GitHubAppFetchedAt: null,
                SourceNotice: null);
        }

        var version = ExtractGhVersion(versionRes.Stdout);
        var authRes = await runner.RunAsync(["auth", "status", "--json", "hosts"], StatusTimeout, token).ConfigureAwait(false);
        var accounts = ParseAuthStatusJson(authRes.Stdout);

        if (accounts is not null)
        {
            var active = accounts.FirstOrDefault(a => a.Active)?.Login;
            var authenticated = !string.IsNullOrEmpty(active);
            if (!authenticated && ghApp.Available)
                return BuildGitHubAppFallbackStatus(ghApp);
            return new CalendarVibeStatusView(
                Installed: true,
                Version: version,
                Authenticated: authenticated,
                ActiveLogin: active,
                Accounts: accounts,
                RateLimitResetAt: ActiveRateLimitResetIso(),
                Detail: authenticated ? null : "gh CLI 已安装但尚未登录 github.com，请运行 gh auth login。",
                Source: authenticated ? "gh_cli" : "unavailable",
                GitHubAppAvailable: ghApp.Available,
                GitHubAppFetchedAt: ghApp.LatestFetchedAt,
                SourceNotice: authenticated && ghApp.Available ? "优先使用本机 gh CLI，并与 GitHub 应用本地缓存去重合并。" : null);
        }

        // Fallback for older gh CLI releases that do not support `gh auth status --json hosts`.
        var userRes = await runner.RunAsync(["api", "user", "--jq", ".login"], StatusTimeout, token).ConfigureAwait(false);
        if (userRes.ExitCode == 0 && !userRes.TimedOut)
        {
            var login = userRes.Stdout.Trim();
            if (IsValidLogin(login))
            {
                return new CalendarVibeStatusView(
                    Installed: true,
                    Version: version,
                    Authenticated: true,
                    ActiveLogin: login,
                    Accounts: [new CalendarVibeAccountInfo(login, "github.com", true, [])],
                    RateLimitResetAt: ActiveRateLimitResetIso(),
                    Detail: null,
                    Source: "gh_cli",
                    GitHubAppAvailable: ghApp.Available,
                    GitHubAppFetchedAt: ghApp.LatestFetchedAt,
                    SourceNotice: ghApp.Available ? "优先使用本机 gh CLI，并与 GitHub 应用本地缓存去重合并。" : null);
            }
        }

        if (ghApp.Available)
            return BuildGitHubAppFallbackStatus(ghApp);

        var detail = userRes.TimedOut || authRes.TimedOut
            ? "检测本机 gh 登录状态超时。"
            : "gh CLI 未登录 github.com，请先运行 gh auth login。";
        return new CalendarVibeStatusView(
            Installed: true,
            Version: version,
            Authenticated: false,
            ActiveLogin: null,
            Accounts: [],
            RateLimitResetAt: ActiveRateLimitResetIso(),
            Detail: detail,
            Source: "unavailable",
            GitHubAppAvailable: false,
            GitHubAppFetchedAt: null,
            SourceNotice: null);
    }

    private CalendarVibeStatusView BuildGitHubAppFallbackStatus(GitHubAppActivitySnapshot ghApp)
    {
        var active = ghApp.Accounts.FirstOrDefault() ?? "github";
        var accs = ghApp.Accounts.Length > 0
            ? ghApp.Accounts.Select((a, idx) => new CalendarVibeAccountInfo(a, "github.com", idx == 0, ["github_app_cache"])).ToArray()
            : [new CalendarVibeAccountInfo(active, "github.com", true, ["github_app_cache"])];
        return new CalendarVibeStatusView(
            Installed: true,
            Version: "github-app-cache",
            Authenticated: true,
            ActiveLogin: active,
            Accounts: accs,
            RateLimitResetAt: ActiveRateLimitResetIso(),
            Detail: $"本机未登录 gh CLI，当前使用 GitHub 应用关窗缓存（{GitHubAppSourceNotice}）。",
            Source: "github_app_cache",
            GitHubAppAvailable: true,
            GitHubAppFetchedAt: ghApp.LatestFetchedAt,
            SourceNotice: GitHubAppSourceNotice);
    }

    public async Task<CalendarVibeQueryResult> QueryAsync(CalendarVibeQueryInput input, CancellationToken token)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Date))
            throw new HostError("BAD_INPUT", 400);

        var dateStr = input.Date.Trim();
        if (!TryParseDate(dateStr, out var dateOnly))
            throw new HostError("BAD_INPUT", 400);

        var tzOffsetMinutes = ResolveTzOffsetMinutes(dateOnly, input.TzOffsetMinutes);
        var offset = TimeSpan.FromMinutes(tzOffsetMinutes);

        var normalizedPeople = await ResolvePeopleAsync(input.People, token).ConfigureAwait(false);
        var nowUtc = clock.GetUtcNow();

        if (normalizedPeople.UnavailableReason is not null)
        {
            return new CalendarVibeQueryResult(
                Date: dateStr,
                TzOffsetMinutes: tzOffsetMinutes,
                FetchedAt: nowUtc.ToOffset(offset).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                FromCache: false,
                Truncated: false,
                Warnings: [normalizedPeople.UnavailableReason],
                AccountStatuses: [],
                Summary: EmptySummary([]),
                Items: [],
                Source: "unavailable",
                SourceNotice: null);
        }

        // M19 #441 (D-144 Q4): When `gh` CLI is absent/unauthenticated and GitHub app cache is available,
        // serve closed-window activity snapshots directly without opening the GitHub app window.
        if (normalizedPeople.UseGitHubAppOnly)
            return QueryFromGitHubAppCache(dateStr, tzOffsetMinutes, offset, normalizedPeople.People, input.Filter, nowUtc);

        var accountSpecs = new List<(string Login, string PersonId, string PersonName)>();
        foreach (var p in normalizedPeople.People)
        {
            foreach (var login in p.Logins!)
                accountSpecs.Add((login, p.Id!, p.Name!));
        }

        var tasks = accountSpecs.Select(spec =>
            FetchAccountWithDedupAsync(dateOnly, dateStr, tzOffsetMinutes, spec.Login, input.IncludePrBranchCommits, input.ForceRefresh, token));
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        // If every gh CLI call failed because gh is unavailable/unauthenticated and GitHub app cache exists, fall back cleanly.
        var ghApp = ReadGitHubAppActivitySnapshot(dateStr);
        if (outcomes.Length > 0 &&
            outcomes.All(o => o.Status is "gh_unavailable" or "unauthenticated") &&
            ghApp.Available)
        {
            return QueryFromGitHubAppCache(dateStr, tzOffsetMinutes, offset, normalizedPeople.People, input.Filter, nowUtc, ghApp);
        }

        var accountStatuses = new List<CalendarVibeAccountStatus>(outcomes.Length);
        var warnings = new List<string>();
        var allItems = new List<CalendarVibeItem>();
        var anyTruncated = false;
        var allFromCache = outcomes.Length > 0;
        var latestFetchedUtc = DateTimeOffset.MinValue;

        for (var i = 0; i < outcomes.Length; i++)
        {
            var outcome = outcomes[i];
            var spec = accountSpecs[i];
            if (!outcome.FromCache) allFromCache = false;
            if (outcome.Truncated) anyTruncated = true;
            if (outcome.FetchedAtUtc > latestFetchedUtc) latestFetchedUtc = outcome.FetchedAtUtc;

            accountStatuses.Add(new CalendarVibeAccountStatus(
                Login: outcome.Login,
                PersonId: spec.PersonId,
                PersonName: spec.PersonName,
                Status: outcome.Status,
                FromCache: outcome.FromCache,
                Truncated: outcome.Truncated,
                DisplayName: outcome.DisplayName,
                AvatarUrl: outcome.AvatarUrl,
                Warning: outcome.Warning,
                RateLimitResetAt: outcome.RateLimitResetAt));

            if (!string.IsNullOrWhiteSpace(outcome.Warning))
                warnings.Add($"{outcome.Login}: {outcome.Warning}");

            foreach (var raw in outcome.Items)
            {
                if (!DateTimeOffset.TryParse(raw.OccurredAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var occurredUtc))
                    continue;
                var local = occurredUtc.ToOffset(offset);
                allItems.Add(ToVibeItem(raw, local, spec.PersonId, spec.PersonName, outcome.Login));
            }
        }

        // M19 #441 (D-144 Q4): Dual-source coexistence — merge same-day GitHub app cached activity for matching
        // requested accounts and deduplicate by (host, repo, sha) and (host, repo, kind, number), preserving gh_cli detail.
        string? sourceNotice = null;
        if (ghApp.Available && ghApp.Items.Length > 0)
        {
            var specByLogin = accountSpecs.ToDictionary(s => s.Login, StringComparer.OrdinalIgnoreCase);
            foreach (var raw in ghApp.Items)
            {
                if (!specByLogin.TryGetValue(raw.GithubLogin, out var spec)) continue;
                if (!DateTimeOffset.TryParse(raw.OccurredAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var occurredUtc))
                    continue;
                var local = occurredUtc.ToOffset(offset);
                allItems.Add(ToVibeItem(raw, local, spec.PersonId, spec.PersonName, raw.GithubLogin));
            }
            sourceNotice = "已与 GitHub 应用本地缓存按 (host, repo, sha)/(host, repo, number) 去重合并。";
        }

        var deduplicated = DeduplicateVibeItems(allItems);
        var filtered = ApplyFilter(deduplicated, input.Filter)
            .OrderByDescending(item => item.OccurredAt, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        var summaryPeople = FilterPeopleForSummary(normalizedPeople.People, input.Filter);
        var summary = BuildSummary(filtered, summaryPeople, offset);
        var fetchedDisplay = (latestFetchedUtc == DateTimeOffset.MinValue ? nowUtc : latestFetchedUtc)
            .ToOffset(offset)
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        return new CalendarVibeQueryResult(
            Date: dateStr,
            TzOffsetMinutes: tzOffsetMinutes,
            FetchedAt: fetchedDisplay,
            FromCache: allFromCache,
            Truncated: anyTruncated,
            Warnings: [.. warnings.Distinct(StringComparer.Ordinal)],
            AccountStatuses: [.. accountStatuses],
            Summary: summary,
            Items: filtered,
            Source: "gh_cli",
            SourceNotice: sourceNotice);
    }

    private CalendarVibeQueryResult QueryFromGitHubAppCache(
        string dateStr,
        int tzOffsetMinutes,
        TimeSpan offset,
        CalendarVibePersonInput[] people,
        CalendarVibeFilterInput? filter,
        DateTimeOffset nowUtc,
        GitHubAppActivitySnapshot? preloaded = null)
    {
        var ghApp = preloaded ?? ReadGitHubAppActivitySnapshot(dateStr);
        var accountSpecs = new List<(string Login, string PersonId, string PersonName)>();
        foreach (var p in people)
        {
            foreach (var login in p.Logins ?? [])
                accountSpecs.Add((login, p.Id!, p.Name!));
        }

        var specByLogin = accountSpecs.ToDictionary(s => s.Login, StringComparer.OrdinalIgnoreCase);
        var items = new List<CalendarVibeItem>();
        foreach (var raw in ghApp.Items)
        {
            if (!specByLogin.TryGetValue(raw.GithubLogin, out var spec)) continue;
            if (!DateTimeOffset.TryParse(raw.OccurredAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var occurredUtc))
                continue;
            items.Add(ToVibeItem(raw, occurredUtc.ToOffset(offset), spec.PersonId, spec.PersonName, raw.GithubLogin));
        }

        var deduplicated = DeduplicateVibeItems(items);
        var filtered = ApplyFilter(deduplicated, filter)
            .OrderByDescending(item => item.OccurredAt, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        var summaryPeople = FilterPeopleForSummary(people, filter);
        var summary = BuildSummary(filtered, summaryPeople, offset);
        var accountStatuses = accountSpecs.Select(spec => new CalendarVibeAccountStatus(
            Login: spec.Login,
            PersonId: spec.PersonId,
            PersonName: spec.PersonName,
            Status: "ok",
            FromCache: true,
            Truncated: false,
            DisplayName: spec.Login,
            AvatarUrl: null,
            Warning: null,
            RateLimitResetAt: null)).ToArray();

        var fetchedAt = TryParseIso(ghApp.LatestFetchedAt, out var parsedFetched)
            ? parsedFetched.ToOffset(offset).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
            : nowUtc.ToOffset(offset).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        return new CalendarVibeQueryResult(
            Date: dateStr,
            TzOffsetMinutes: tzOffsetMinutes,
            FetchedAt: fetchedAt,
            FromCache: true,
            Truncated: false,
            Warnings: [],
            AccountStatuses: accountStatuses,
            Summary: summary,
            Items: filtered,
            Source: "github_app_cache",
            SourceNotice: GitHubAppSourceNotice);
    }

    private static CalendarVibeItem ToVibeItem(
        CalendarVibeRawItem raw,
        DateTimeOffset local,
        string personId,
        string personName,
        string login) =>
        new(
            Id: raw.Id,
            Kind: raw.Kind,
            Action: raw.Action,
            Actions: raw.Actions,
            OccurredAt: local.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            Time: local.ToString("HH:mm", CultureInfo.InvariantCulture),
            PersonId: personId,
            PersonName: personName,
            GithubLogin: login,
            Repo: raw.Repo,
            IsPrivate: raw.IsPrivate,
            Title: raw.Title,
            Url: raw.Url,
            Number: raw.Number,
            Sha: raw.Sha,
            ShortSha: raw.ShortSha,
            State: raw.State,
            IsDraft: raw.IsDraft,
            IsMergeCommit: raw.IsMergeCommit,
            SourcePrNumber: raw.SourcePrNumber,
            Additions: raw.Additions,
            Deletions: raw.Deletions,
            ChangedFiles: raw.ChangedFiles);

    /// <summary>M19 #441 (D-144 Q4, Calendar R-9). Deduplicates commits by (host, repo, sha) and PR/Issues by
    /// (host, repo, kind, number), preserving the first occurrence (so gh_cli details win over lightweight cache).</summary>
    internal static CalendarVibeItem[] DeduplicateVibeItems(IEnumerable<CalendarVibeItem> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CalendarVibeItem>();
        foreach (var item in items)
        {
            var host = ExtractHost(item.Url);
            string key;
            if (string.Equals(item.Kind, "commit", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Sha))
                key = $"commit|{host}|{item.Repo}|{item.Sha}";
            else if ((string.Equals(item.Kind, "pr", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(item.Kind, "issue", StringComparison.OrdinalIgnoreCase)) && item.Number is > 0)
                key = $"{item.Kind}|{host}|{item.Repo}|{item.Number.Value}";
            else
                key = item.Id;

            if (seen.Add(key))
                result.Add(item);
        }
        return [.. result];
    }

    private static string ExtractHost(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host;
        return "github.com";
    }

    /// <summary>M19 #441 (D-144 Q4, Host R-115). Reads closed-window activity snapshots from Longe.GitHub.Worker's
    /// private partitions directory, strictly skipping any partition with a pending erase marker.</summary>
    private GitHubAppActivitySnapshot ReadGitHubAppActivitySnapshot(string? filterDate)
    {
        var workerHomes = new List<string>();
        var resolved = resolveGitHubWorkerHome?.Invoke();
        if (!string.IsNullOrWhiteSpace(resolved) && Directory.Exists(resolved))
        {
            workerHomes.Add(resolved);
        }
        else
        {
            foreach (var scanRoot in new[] { hostHome, Path.Combine(hostHome, "applications") })
            {
                if (!Directory.Exists(scanRoot)) continue;
                try
                {
                    foreach (var appDir in Directory.EnumerateDirectories(scanRoot))
                    {
                        var priv = Path.Combine(appDir, "private");
                        if (Directory.Exists(Path.Combine(priv, "partitions")) && !workerHomes.Contains(priv, StringComparer.Ordinal))
                            workerHomes.Add(priv);
                    }
                }
                catch { }
            }
        }

        var accounts = new List<string>();
        var seenAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<CalendarVibeRawItem>();
        string? latestFetched = null;
        var foundAnySnapshot = false;

        foreach (var homeDir in workerHomes)
        {
            var partitionsDir = Path.Combine(homeDir, "partitions");
            var markersDir = Path.Combine(homeDir, "erase-markers");
            if (!Directory.Exists(partitionsDir)) continue;

            IEnumerable<string> partDirs;
            try { partDirs = Directory.EnumerateDirectories(partitionsDir); }
            catch { continue; }

            foreach (var partDir in partDirs)
            {
                var pid = Path.GetFileName(partDir);
                if (string.IsNullOrEmpty(pid)) continue;
                // R-115: never read a partition being erased!
                if (File.Exists(Path.Combine(markersDir, pid + ".erasing"))) continue;

                var actPath = Path.Combine(partDir, "activity.json");
                if (!File.Exists(actPath)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(actPath));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foundAnySnapshot = true;

                    var fetchedAt = OptStr(doc.RootElement, "fetchedAt");
                    if (!string.IsNullOrEmpty(fetchedAt) &&
                        (latestFetched == null || string.CompareOrdinal(fetchedAt, latestFetched) > 0))
                    {
                        latestFetched = fetchedAt;
                    }

                    var login = OptStr(doc.RootElement, "accountLogin") ?? "";
                    if (IsValidLogin(login) && seenAccounts.Add(login))
                        accounts.Add(login);

                    if (filterDate is null) continue;
                    if (!doc.RootElement.TryGetProperty("days", out var daysEl) || daysEl.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var day in daysEl.EnumerateArray())
                    {
                        if (day.ValueKind != JsonValueKind.Object) continue;
                        var d = OptStr(day, "date");
                        if (!string.Equals(d, filterDate, StringComparison.Ordinal)) continue;
                        if (!day.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var e in entriesEl.EnumerateArray())
                        {
                            if (e.ValueKind != JsonValueKind.Object) continue;
                            var rawKind = (OptStr(e, "kind") ?? "commit").ToLowerInvariant();
                            var kind = rawKind is "pr" or "pull" ? "pr" : rawKind == "issue" ? "issue" : "commit";
                            var host = OptStr(e, "host") ?? "github.com";
                            var repo = OptStr(e, "repo") ?? "";
                            if (string.IsNullOrWhiteSpace(repo)) continue;
                            var title = OptStr(e, "title") ?? "";
                            var sha = OptStr(e, "sha");
                            int? number = e.TryGetProperty("number", out var numEl) && numEl.ValueKind == JsonValueKind.Number
                                ? numEl.GetInt32() : null;
                            var state = OptStr(e, "state");
                            var vis = (OptStr(e, "visibility") ?? "unknown").ToLowerInvariant();
                            var isPrivate = vis != "public";
                            var ts = OptStr(e, "timestamp");
                            if (string.IsNullOrWhiteSpace(ts))
                                ts = filterDate + "T12:00:00Z";

                            var shortSha = !string.IsNullOrEmpty(sha) ? (sha.Length > 7 ? sha[..7] : sha) : null;
                            var id = kind == "commit"
                                ? $"commit:{repo}:{sha ?? title}"
                                : $"{kind}:{repo}#{number ?? 0}";
                            var url = kind == "commit" && !string.IsNullOrEmpty(sha)
                                ? $"https://{host}/{repo}/commit/{sha}"
                                : kind == "pr" && number is > 0
                                    ? $"https://{host}/{repo}/pull/{number.Value}"
                                    : kind == "issue" && number is > 0
                                        ? $"https://{host}/{repo}/issues/{number.Value}"
                                        : $"https://{host}/{repo}";
                            var action = kind == "commit" ? "committed"
                                : string.Equals(state, "merged", StringComparison.OrdinalIgnoreCase) ? "merged"
                                : string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase) ? "closed"
                                : "opened";

                            items.Add(new CalendarVibeRawItem(
                                Id: id,
                                Kind: kind,
                                Action: action,
                                Actions: [action],
                                OccurredAtUtc: ts,
                                GithubLogin: IsValidLogin(login) ? login : "github",
                                Repo: repo,
                                IsPrivate: isPrivate,
                                Title: title,
                                Url: url,
                                Number: number,
                                Sha: sha,
                                ShortSha: shortSha,
                                State: state?.ToUpperInvariant(),
                                IsDraft: false,
                                IsMergeCommit: false,
                                SourcePrNumber: null,
                                Additions: null,
                                Deletions: null,
                                ChangedFiles: null));
                        }
                    }
                }
                catch { }
            }
        }

        return new GitHubAppActivitySnapshot(foundAnySnapshot, latestFetched, [.. accounts], [.. items]);
    }

    public async Task<CalendarVibeOpenResult> OpenGithubUrlAsync(string? rawUrl, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 2048)
            throw new HostError("BAD_INPUT", 400);

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            throw new HostError("BAD_INPUT", 400);

        // Calendar R-8 §5: strictly allow https://github.com/... only, no userinfo, no custom port.
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new HostError("BAD_INPUT", 400);
        }

        if (browserLauncher is null)
            throw new HostError("UNAVAILABLE", 503);

        await browserLauncher.LaunchAsync(uri, token).ConfigureAwait(false);
        return new CalendarVibeOpenResult(true, uri.AbsoluteUri);
    }

    private sealed record ResolvedPeople(CalendarVibePersonInput[] People, string? UnavailableReason, bool UseGitHubAppOnly = false);

    private async Task<ResolvedPeople> ResolvePeopleAsync(CalendarVibePersonInput[]? people, CancellationToken token)
    {
        if (people is null || people.Length == 0)
        {
            var status = await GetStatusAsync(token).ConfigureAwait(false);
            if (!status.Installed)
                return new ResolvedPeople([], status.Detail ?? "未检测到本机 gh CLI。");
            if (!status.Authenticated || string.IsNullOrEmpty(status.ActiveLogin))
                return new ResolvedPeople([], status.Detail ?? "本机 gh CLI 尚未登录 github.com。");
            if (string.Equals(status.Source, "github_app_cache", StringComparison.Ordinal))
            {
                var logins = status.Accounts.Select(a => a.Login).Where(IsValidLogin).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (logins.Length == 0) logins = [status.ActiveLogin];
                return new ResolvedPeople([new CalendarVibePersonInput("self", status.ActiveLogin, logins)], null, UseGitHubAppOnly: true);
            }
            return new ResolvedPeople([new CalendarVibePersonInput("self", status.ActiveLogin, [status.ActiveLogin])], null);
        }

        if (people.Length > MaxPeoplePerQuery)
            throw new HostError("BAD_INPUT", 400);

        var normalized = new List<CalendarVibePersonInput>(people.Length);
        var seenLogins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var totalLogins = 0;

        foreach (var p in people)
        {
            if (p is null) throw new HostError("BAD_INPUT", 400);
            var id = (p.Id ?? "").Trim();
            var name = (p.Name ?? "").Trim();
            if (string.IsNullOrEmpty(id) || id.Length > 64 || !seenIds.Add(id))
                throw new HostError("BAD_INPUT", 400);
            if (string.IsNullOrEmpty(name) || name.Length > 40)
                throw new HostError("BAD_INPUT", 400);
            if (p.Logins is null || p.Logins.Length == 0 || p.Logins.Length > 10)
                throw new HostError("BAD_INPUT", 400);

            var cleanLogins = new List<string>(p.Logins.Length);
            var personLocalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLogin in p.Logins)
            {
                var login = (rawLogin ?? "").Trim();
                if (!IsValidLogin(login))
                    throw new HostError("BAD_INPUT", 400);
                if (!personLocalSeen.Add(login))
                    continue;
                // Disallow binding the same GitHub login to two distinct people to prevent double counting.
                if (!seenLogins.Add(login))
                    throw new HostError("BAD_INPUT", 400);
                cleanLogins.Add(login);
                totalLogins++;
                if (totalLogins > MaxAccountsPerQuery)
                    throw new HostError("BAD_INPUT", 400);
            }

            if (cleanLogins.Count == 0)
                throw new HostError("BAD_INPUT", 400);

            normalized.Add(new CalendarVibePersonInput(id, name, [.. cleanLogins]));
        }

        return new ResolvedPeople([.. normalized], null);
    }

    private async Task<AccountFetchOutcome> FetchAccountWithDedupAsync(
        DateOnly dateOnly,
        string dateStr,
        int tzOffsetMinutes,
        string login,
        bool includePrBranchCommits,
        bool forceRefresh,
        CancellationToken token)
    {
        var cacheKey = BuildCacheKey(dateStr, tzOffsetMinutes, login, includePrBranchCommits);
        if (!forceRefresh && TryGetCached(dateOnly, dateStr, tzOffsetMinutes, login, includePrBranchCommits, cacheKey, out var cached))
            return cached;

        var flightKey = forceRefresh ? cacheKey + ":refresh" : cacheKey;
        var lazy = inFlight.GetOrAdd(flightKey, _ => new Lazy<Task<AccountFetchOutcome>>(
            () => RunAndCleanupFlightAsync(flightKey, dateOnly, dateStr, tzOffsetMinutes, login, includePrBranchCommits, cacheKey),
            LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<AccountFetchOutcome> RunAndCleanupFlightAsync(
        string flightKey,
        DateOnly dateOnly,
        string dateStr,
        int tzOffsetMinutes,
        string login,
        bool includePrBranchCommits,
        string cacheKey)
    {
        try
        {
            return await FetchAccountCoreAsync(dateOnly, dateStr, tzOffsetMinutes, login, includePrBranchCommits, cacheKey)
                .ConfigureAwait(false);
        }
        finally
        {
            inFlight.TryRemove(flightKey, out _);
        }
    }

    private async Task<AccountFetchOutcome> FetchAccountCoreAsync(
        DateOnly dateOnly,
        string dateStr,
        int tzOffsetMinutes,
        string login,
        bool includePrBranchCommits,
        string cacheKey)
    {
        await fetchConcurrency.WaitAsync().ConfigureAwait(false);
        try
        {
            var offset = TimeSpan.FromMinutes(tzOffsetMinutes);
            var dayStart = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue), offset);
            var dayEnd = new DateTimeOffset(dateOnly.ToDateTime(new TimeOnly(23, 59, 59)), offset);
            var dayEndExclusive = dayStart.AddDays(1);
            var rangeExpr = $"{dayStart:yyyy-MM-ddTHH:mm:sszzz}..{dayEnd:yyyy-MM-ddTHH:mm:sszzz}";

            var qCreated = $"author:{login} created:{rangeExpr}";
            var qMerged = $"author:{login} is:pr merged:{rangeExpr}";
            var qClosed = $"author:{login} is:issue closed:{rangeExpr}";
            // `updated` only matches the latest update, so a same-day range would lose every PR touched again later.
            var qUpdatedPrs = $"author:{login} is:pr updated:>={dayStart:yyyy-MM-ddTHH:mm:sszzz} created:<={dayEnd:yyyy-MM-ddTHH:mm:sszzz} sort:updated-asc";

            var issuesAndPrs = new Dictionary<string, MutableIssueOrPr>(StringComparer.OrdinalIgnoreCase);
            var commits = new Dictionary<string, MutableCommit>(StringComparer.OrdinalIgnoreCase);
            var truncated = false;
            var warnings = new List<string>();
            string? displayName = null;
            string? avatarUrl = null;
            var canonicalLogin = login;

            // Channel A: GraphQL batch query (Issues + PRs + optional active PR branch commits).
            var gqlArgs = new List<string>
            {
                "api", "graphql",
                "-f", $"query={InitialGraphQlQuery}",
                "-f", $"login={login}",
                "-f", $"qCreated={qCreated}",
                "-f", $"qMerged={qMerged}",
                "-f", $"qClosed={qClosed}",
                "-f", $"qUpdatedPrs={qUpdatedPrs}",
                "-F", $"includePrCommits={(includePrBranchCommits ? "true" : "false")}",
            };

            var gqlRes = await runner.RunAsync(gqlArgs, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
            var nowUtc = clock.GetUtcNow();

            if (gqlRes.NotFound)
            {
                return new AccountFetchOutcome(login, "gh_unavailable", false, false, null, null,
                    "未检测到本机 gh CLI。", null, nowUtc, []);
            }

            if (gqlRes.TimedOut)
            {
                return new AccountFetchOutcome(login, "error", false, false, null, null,
                    "查询 GitHub 超时。", null, nowUtc, []);
            }

            if (gqlRes.ExitCode != 0 && IsRateLimited(gqlRes.Stderr, gqlRes.Stdout, out var gqlResetAt))
            {
                RecordRateLimit(gqlResetAt);
                return new AccountFetchOutcome(login, "rate_limited", false, false, null, null,
                    "GitHub API 触发限流，请稍后重试。", gqlResetAt, nowUtc, []);
            }

            JsonDocument? gqlDoc = TryParseJson(gqlRes.Stdout);
            if (gqlDoc is null)
            {
                var errMsg = IsUnauthenticated(gqlRes.Stderr)
                    ? "本机 gh CLI 未登录或登录已失效，请重新运行 gh auth login。"
                    : "读取 GitHub 数据失败。";
                return new AccountFetchOutcome(login, IsUnauthenticated(gqlRes.Stderr) ? "gh_unavailable" : "error",
                    false, false, null, null, errMsg, null, nowUtc, []);
            }

            using (gqlDoc)
            {
                var root = gqlDoc.RootElement;
                if (HasGraphQlRateLimit(root))
                {
                    var resetIso = FormatDefaultReset();
                    RecordRateLimit(resetIso);
                    return new AccountFetchOutcome(login, "rate_limited", false, false, null, null,
                        "GitHub GraphQL 触发限流，请稍后重试。", resetIso, nowUtc, []);
                }

                if (HasGraphQlUserNotFound(root))
                {
                    var notFoundOutcome = new AccountFetchOutcome(login, "user_not_found", false, false, null, null,
                        $"GitHub 用户 {login} 不存在或无权查看。", null, nowUtc, []);
                    Remember(cacheKey, notFoundOutcome);
                    return notFoundOutcome;
                }

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    // A partial answer must never read as "nothing happened".
                    if (HasGraphQlErrors(root))
                        warnings.Add("GitHub 只返回了部分数据，结果可能不完整。");

                    if (data.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
                    {
                        canonicalLogin = OptStr(userEl, "login") ?? login;
                        displayName = OptStr(userEl, "name");
                        avatarUrl = OptStr(userEl, "avatarUrl");
                    }

                    foreach (var (bucketName, bucketQuery) in new[]
                    {
                        ("created", qCreated),
                        ("merged", qMerged),
                        ("closed", qClosed)
                    })
                    {
                        if (!data.TryGetProperty(bucketName, out var bucketEl) || bucketEl.ValueKind != JsonValueKind.Object)
                        {
                            warnings.Add(PartialPagesWarning);
                            continue;
                        }
                        CollectGraphQlIssuesAndPrs(bucketEl, issuesAndPrs);
                        if (TryGetNextCursor(bucketEl, out var cursor))
                        {
                            truncated |= await FetchAdditionalGraphQlPagesAsync(PageGraphQlQuery, bucketQuery, cursor, MaxPagesPerBucket,
                                bucket => { CollectGraphQlIssuesAndPrs(bucket, issuesAndPrs); return false; }, warnings).ConfigureAwait(false);
                        }
                    }

                    await FetchDiffStatsAsync(issuesAndPrs.Values, warnings).ConfigureAwait(false);

                    if (includePrBranchCommits)
                    {
                        if (data.TryGetProperty("updatedPrs", out var prsEl) && prsEl.ValueKind == JsonValueKind.Object)
                        {
                            truncated |= CollectPrBranchCommits(prsEl, canonicalLogin, dayStart, dayEndExclusive, commits);
                            if (TryGetNextCursor(prsEl, out var cursor))
                            {
                                truncated |= await FetchAdditionalGraphQlPagesAsync(PrCommitsPageGraphQlQuery, qUpdatedPrs, cursor, MaxPrPages,
                                    bucket => CollectPrBranchCommits(bucket, canonicalLogin, dayStart, dayEndExclusive, commits), warnings).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            warnings.Add("PR 分支提交查询失败，结果可能不完整。");
                        }
                    }
                }
                else
                {
                    return new AccountFetchOutcome(login, "error", false, false, null, null,
                        "GitHub 返回格式异常。", null, nowUtc, []);
                }
            }

            // Channel B: REST `search/commits` for default-branch commits (direct push / merge / squash).
            var commitsChannelRateLimited = false;
            string? commitsRateLimitReset = null;
            for (var page = 1; page <= MaxCommitPages; page++)
            {
                var restArgs = new List<string>
                {
                    "api", "-X", "GET", "search/commits",
                    "-f", $"q=author:{canonicalLogin} author-date:{rangeExpr}",
                    "-f", "sort=author-date",
                    "-f", "order=desc",
                    "-f", "per_page=100",
                    "-f", $"page={page}",
                };
                var restRes = await runner.RunAsync(restArgs, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
                if (restRes.TimedOut)
                {
                    warnings.Add("默认分支提交查询超时，已保留 PR 与 Issue 数据。");
                    break;
                }
                if (restRes.ExitCode != 0 && IsRateLimited(restRes.Stderr, restRes.Stdout, out var restResetAt))
                {
                    RecordRateLimit(restResetAt);
                    commitsChannelRateLimited = true;
                    commitsRateLimitReset = restResetAt;
                    warnings.Add("默认分支 commits 搜索触发限流，已保留 PR 与 Issue 数据。");
                    break;
                }
                if (restRes.ExitCode != 0)
                {
                    warnings.Add("默认分支 commits 查询失败，已保留 PR 与 Issue 数据。");
                    break;
                }

                using var restDoc = TryParseJson(restRes.Stdout);
                if (restDoc is null)
                {
                    warnings.Add("默认分支 commits 响应无法解析。");
                    break;
                }

                var root = restDoc.RootElement;
                if (root.TryGetProperty("incomplete_results", out var incEl) && incEl.ValueKind == JsonValueKind.True)
                {
                    truncated = true;
                    warnings.Add("GitHub 未搜完全部提交，结果可能不完整。");
                }
                var totalCount = root.TryGetProperty("total_count", out var tcEl) && tcEl.TryGetInt32(out var tc) ? tc : 0;
                var pageItemCount = CollectRestCommits(root, dayStart, dayEndExclusive, commits);
                if (pageItemCount < 100 || page * 100 >= totalCount)
                {
                    if (totalCount > MaxCommitPages * 100) truncated = true;
                    break;
                }
                if (page == MaxCommitPages && totalCount > MaxCommitPages * 100)
                    truncated = true;
            }

            var rawItems = MaterializeRawItems(canonicalLogin, dayStart, dayEndExclusive, issuesAndPrs, commits);
            var status = commitsChannelRateLimited ? "rate_limited" : "ok";
            var warningText = warnings.Count > 0 ? string.Join("；", warnings.Distinct(StringComparer.Ordinal)) : null;
            var fetchedAt = clock.GetUtcNow();

            var outcome = new AccountFetchOutcome(
                Login: canonicalLogin,
                Status: status,
                FromCache: false,
                Truncated: truncated,
                DisplayName: displayName,
                AvatarUrl: avatarUrl,
                Warning: warningText,
                RateLimitResetAt: commitsRateLimitReset,
                FetchedAtUtc: fetchedAt,
                Items: rawItems);

            // Only cache complete outcomes: a failed or partial channel must be retried, not frozen into history.
            if (warnings.Count == 0)
            {
                Remember(cacheKey, outcome);
                TryWriteDiskCache(dateStr, tzOffsetMinutes, includePrBranchCommits, login, outcome);
            }

            return outcome;
        }
        finally
        {
            fetchConcurrency.Release();
        }
    }

    private const string DiffStatsWarning = "部分 PR 的增删行数没能读取，行数合计可能偏少。";
    private const string PartialPagesWarning = "部分 PR 与 Issue 查询失败，结果可能不完整。";

    // Returns whether the result is known to be cut short. Failures also add a warning, which keeps it out of the cache.
    private async Task<bool> FetchAdditionalGraphQlPagesAsync(
        string document,
        string query,
        string initialCursor,
        int maxPages,
        Func<JsonElement, bool> collect,
        List<string> warnings)
    {
        var cursor = initialCursor;
        var truncated = false;
        for (var page = 2; page <= maxPages; page++)
        {
            var args = new List<string>
            {
                "api", "graphql",
                "-f", $"query={document}",
                "-f", $"q={query}",
                "-f", $"cursor={cursor}",
            };
            var res = await runner.RunAsync(args, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
            string? resetAt = null;
            using var doc = res.TimedOut ? null : TryParseJson(res.Stdout);
            var limited = res.ExitCode != 0 && IsRateLimited(res.Stderr, res.Stdout, out resetAt);
            if (!limited && doc is not null && HasGraphQlRateLimit(doc.RootElement))
            {
                limited = true;
                resetAt = FormatDefaultReset();
            }
            if (limited)
            {
                RecordRateLimit(resetAt);
                warnings.Add("部分分页查询触发限流，结果可能不完整。");
                return true;
            }
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("bucket", out var bucket) || bucket.ValueKind != JsonValueKind.Object)
            {
                warnings.Add(res.TimedOut ? "部分分页查询超时，结果可能不完整。" : PartialPagesWarning);
                return true;
            }
            if (HasGraphQlErrors(doc.RootElement))
                warnings.Add(PartialPagesWarning);

            truncated |= collect(bucket);
            if (!TryGetNextCursor(bucket, out var next))
                return truncated;
            cursor = next;
        }

        return true;
    }

    private async Task FetchDiffStatsAsync(IEnumerable<MutableIssueOrPr> items, List<string> warnings)
    {
        var pending = items.Where(x => x.Kind == "pr" && x.NodeId is not null && x.Additions is null).ToArray();
        foreach (var batch in pending.Chunk(DiffStatsBatchSize))
        {
            var args = new List<string> { "api", "graphql", "-f", $"query={DiffStatsGraphQlQuery}" };
            foreach (var item in batch)
            {
                args.Add("-f");
                args.Add($"ids[]={item.NodeId}");
            }
            var res = await runner.RunAsync(args, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
            string? resetAt = null;
            using var doc = res.TimedOut ? null : TryParseJson(res.Stdout);
            var limited = res.ExitCode != 0 && IsRateLimited(res.Stderr, res.Stdout, out resetAt);
            if (!limited && doc is not null && HasGraphQlRateLimit(doc.RootElement))
            {
                limited = true;
                resetAt = FormatDefaultReset();
            }
            if (limited)
            {
                RecordRateLimit(resetAt);
                warnings.Add(DiffStatsWarning);
                return;
            }
            if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                var byId = batch.ToDictionary(x => x.NodeId!, StringComparer.Ordinal);
                foreach (var node in nodes.EnumerateArray())
                {
                    if (OptStr(node, "id") is { } id && byId.TryGetValue(id, out var item))
                        CollectDiffStats(node, item);
                }
            }
            if (batch.Any(x => x.Additions is null))
                warnings.Add(DiffStatsWarning);
        }
    }

    private static void CollectDiffStats(JsonElement node, MutableIssueOrPr item)
    {
        if (node.TryGetProperty("additions", out var addEl) && addEl.TryGetInt32(out var add))
            item.Additions = add;
        if (node.TryGetProperty("deletions", out var delEl) && delEl.TryGetInt32(out var del))
            item.Deletions = del;
        if (node.TryGetProperty("changedFiles", out var cfEl) && cfEl.TryGetInt32(out var cf))
            item.ChangedFiles = cf;
    }

    private static void CollectGraphQlIssuesAndPrs(JsonElement bucket, Dictionary<string, MutableIssueOrPr> target)
    {
        if (!bucket.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return;

        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            var typeName = OptStr(node, "__typename");
            var kind = typeName switch
            {
                "PullRequest" => "pr",
                "Issue" => "issue",
                _ => null
            };
            if (kind is null) continue;
            if (!node.TryGetProperty("number", out var numEl) || !numEl.TryGetInt32(out var number)) continue;
            if (!node.TryGetProperty("repository", out var repoEl) || repoEl.ValueKind != JsonValueKind.Object) continue;
            var repo = OptStr(repoEl, "nameWithOwner");
            if (string.IsNullOrEmpty(repo)) continue;

            var key = $"{kind}:{repo}#{number}";
            if (!target.TryGetValue(key, out var item))
            {
                item = new MutableIssueOrPr { Kind = kind, Repo = repo, Number = number };
                target[key] = item;
            }

            item.IsPrivate = repoEl.TryGetProperty("isPrivate", out var privEl) && privEl.ValueKind == JsonValueKind.True;
            item.Title = OptStr(node, "title") ?? item.Title;
            item.Url = OptStr(node, "url") ?? item.Url;
            item.State = (OptStr(node, "state") ?? item.State).ToLowerInvariant();
            if (node.TryGetProperty("isDraft", out var draftEl) && draftEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                item.IsDraft = draftEl.GetBoolean();
            item.NodeId = OptStr(node, "id") ?? item.NodeId;
            CollectDiffStats(node, item);

            if (TryParseIso(OptStr(node, "createdAt"), out var created)) item.CreatedAtUtc = created;
            if (TryParseIso(OptStr(node, "mergedAt"), out var merged)) item.MergedAtUtc = merged;
            if (TryParseIso(OptStr(node, "closedAt"), out var closed)) item.ClosedAtUtc = closed;
        }
    }

    private static bool CollectPrBranchCommits(
        JsonElement updatedPrs,
        string targetLogin,
        DateTimeOffset dayStart,
        DateTimeOffset dayEndExclusive,
        Dictionary<string, MutableCommit> commits)
    {
        var truncated = false;
        if (!updatedPrs.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var pr in nodes.EnumerateArray())
        {
            if (pr.ValueKind != JsonValueKind.Object) continue;
            if (!pr.TryGetProperty("number", out var numEl) || !numEl.TryGetInt32(out var prNumber)) continue;
            if (!pr.TryGetProperty("repository", out var repoEl) || repoEl.ValueKind != JsonValueKind.Object) continue;
            var repo = OptStr(repoEl, "nameWithOwner");
            if (string.IsNullOrEmpty(repo)) continue;
            var isPrivate = repoEl.TryGetProperty("isPrivate", out var privEl) && privEl.ValueKind == JsonValueKind.True;

            if (!pr.TryGetProperty("commits", out var commitsObj) || commitsObj.ValueKind != JsonValueKind.Object)
                continue;
            var totalCommitsInPr = commitsObj.TryGetProperty("totalCount", out var tcEl) && tcEl.TryGetInt32(out var tc) ? tc : 0;
            if (!commitsObj.TryGetProperty("nodes", out var commitNodes) || commitNodes.ValueKind != JsonValueKind.Array)
                continue;

            var earliestSeen = DateTimeOffset.MaxValue;
            foreach (var cNode in commitNodes.EnumerateArray())
            {
                if (cNode.ValueKind != JsonValueKind.Object || !cNode.TryGetProperty("commit", out var c) || c.ValueKind != JsonValueKind.Object)
                    continue;
                var sha = OptStr(c, "oid");
                if (string.IsNullOrEmpty(sha)) continue;
                if (!TryParseIso(OptStr(c, "authoredDate") ?? OptStr(c, "committedDate"), out var authored))
                    continue;
                if (authored < earliestSeen) earliestSeen = authored;
                if (authored < dayStart || authored >= dayEndExclusive)
                    continue;

                // If GitHub linked a different user account as commit author, skip it; if author.user is null
                // (unlinked local git email), attribute to the PR author since the PR belongs to targetLogin.
                if (c.TryGetProperty("author", out var authEl) && authEl.ValueKind == JsonValueKind.Object &&
                    authEl.TryGetProperty("user", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
                {
                    var commitUserLogin = OptStr(uEl, "login");
                    if (!string.IsNullOrEmpty(commitUserLogin) &&
                        !string.Equals(commitUserLogin, targetLogin, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                var headline = (OptStr(c, "messageHeadline") ?? "").Trim();
                var parentCount = c.TryGetProperty("parents", out var pEl) && pEl.ValueKind == JsonValueKind.Object &&
                    pEl.TryGetProperty("totalCount", out var pcEl) && pcEl.TryGetInt32(out var pc) ? pc : 1;
                var isMerge = parentCount > 1 || headline.StartsWith("Merge ", StringComparison.Ordinal);

                var key = $"{repo}:{sha}";
                if (commits.TryGetValue(key, out var existing))
                {
                    existing.SourcePrNumber ??= prNumber;
                }
                else
                {
                    commits[key] = new MutableCommit
                    {
                        Sha = sha,
                        ShortSha = OptStr(c, "abbreviatedOid") ?? (sha.Length > 7 ? sha[..7] : sha),
                        Repo = repo,
                        IsPrivate = isPrivate,
                        Title = headline,
                        Url = OptStr(c, "url") ?? $"https://github.com/{repo}/commit/{sha}",
                        AuthoredAtUtc = authored,
                        IsMergeCommit = isMerge,
                        SourcePrNumber = prNumber,
                    };
                }
            }

            if (totalCommitsInPr > 50 && earliestSeen >= dayStart)
                truncated = true;
        }

        return truncated;
    }

    private static int CollectRestCommits(
        JsonElement root,
        DateTimeOffset dayStart,
        DateTimeOffset dayEndExclusive,
        Dictionary<string, MutableCommit> commits)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return 0;

        var count = 0;
        foreach (var entry in items.EnumerateArray())
        {
            count++;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var sha = OptStr(entry, "sha");
            if (string.IsNullOrEmpty(sha)) continue;
            if (!entry.TryGetProperty("repository", out var repoEl) || repoEl.ValueKind != JsonValueKind.Object) continue;
            var repo = OptStr(repoEl, "full_name");
            if (string.IsNullOrEmpty(repo)) continue;
            var isPrivate = repoEl.TryGetProperty("private", out var privEl) && privEl.ValueKind == JsonValueKind.True;

            if (!entry.TryGetProperty("commit", out var commitEl) || commitEl.ValueKind != JsonValueKind.Object) continue;
            string? dateStr = null;
            if (commitEl.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
                dateStr = OptStr(authorEl, "date");
            if (!TryParseIso(dateStr, out var authored)) continue;
            if (authored < dayStart || authored >= dayEndExclusive) continue;

            var message = OptStr(commitEl, "message") ?? "";
            var nl = message.IndexOf('\n');
            var headline = (nl >= 0 ? message[..nl] : message).Trim();
            var parentCount = entry.TryGetProperty("parents", out var pEl) && pEl.ValueKind == JsonValueKind.Array
                ? pEl.GetArrayLength()
                : 1;
            var isMerge = parentCount > 1 || headline.StartsWith("Merge ", StringComparison.Ordinal);

            var key = $"{repo}:{sha}";
            if (commits.TryGetValue(key, out var existing))
            {
                // Keep default-branch metadata while preserving PR association if discovered.
                existing.IsMergeCommit = existing.IsMergeCommit || isMerge;
                if (string.IsNullOrEmpty(existing.Title)) existing.Title = headline;
            }
            else
            {
                commits[key] = new MutableCommit
                {
                    Sha = sha,
                    ShortSha = sha.Length > 7 ? sha[..7] : sha,
                    Repo = repo,
                    IsPrivate = isPrivate,
                    Title = headline,
                    Url = OptStr(entry, "html_url") ?? $"https://github.com/{repo}/commit/{sha}",
                    AuthoredAtUtc = authored,
                    IsMergeCommit = isMerge,
                    SourcePrNumber = null,
                };
            }
        }

        return count;
    }

    private static CalendarVibeRawItem[] MaterializeRawItems(
        string login,
        DateTimeOffset dayStart,
        DateTimeOffset dayEndExclusive,
        Dictionary<string, MutableIssueOrPr> issuesAndPrs,
        Dictionary<string, MutableCommit> commits)
    {
        var list = new List<CalendarVibeRawItem>(issuesAndPrs.Count + commits.Count);

        foreach (var obj in issuesAndPrs.Values)
        {
            var actions = new List<string>(3);
            var anchor = DateTimeOffset.MinValue;

            if (obj.CreatedAtUtc is { } c && c >= dayStart && c < dayEndExclusive)
            {
                actions.Add("opened");
                if (c > anchor) anchor = c;
            }
            if (obj.Kind == "pr" && obj.MergedAtUtc is { } m && m >= dayStart && m < dayEndExclusive)
            {
                actions.Add("merged");
                if (m > anchor) anchor = m;
            }
            else if (obj.ClosedAtUtc is { } cl && cl >= dayStart && cl < dayEndExclusive)
            {
                actions.Add("closed");
                if (cl > anchor) anchor = cl;
            }

            if (actions.Count == 0) continue;

            var primaryAction = actions.Contains("merged") ? "merged"
                : actions.Contains("closed") ? "closed"
                : "opened";
            var state = obj.Kind == "pr" && obj.MergedAtUtc is not null ? "merged" : obj.State;

            list.Add(new CalendarVibeRawItem(
                Id: $"{obj.Kind}:{obj.Repo}#{obj.Number}",
                Kind: obj.Kind,
                Action: primaryAction,
                Actions: [.. actions],
                OccurredAtUtc: anchor.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                GithubLogin: login,
                Repo: obj.Repo,
                IsPrivate: obj.IsPrivate,
                Title: obj.Title,
                Url: obj.Url,
                Number: obj.Number,
                Sha: null,
                ShortSha: null,
                State: state,
                IsDraft: obj.IsDraft,
                IsMergeCommit: false,
                SourcePrNumber: null,
                Additions: obj.Additions,
                Deletions: obj.Deletions,
                ChangedFiles: obj.ChangedFiles));
        }

        foreach (var c in commits.Values)
        {
            list.Add(new CalendarVibeRawItem(
                Id: $"commit:{c.Repo}:{c.Sha}",
                Kind: "commit",
                Action: "committed",
                Actions: ["committed"],
                OccurredAtUtc: c.AuthoredAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                GithubLogin: login,
                Repo: c.Repo,
                IsPrivate: c.IsPrivate,
                Title: c.Title,
                Url: c.Url,
                Number: null,
                Sha: c.Sha,
                ShortSha: c.ShortSha,
                State: null,
                IsDraft: false,
                IsMergeCommit: c.IsMergeCommit,
                SourcePrNumber: c.SourcePrNumber,
                Additions: null,
                Deletions: null,
                ChangedFiles: null));
        }

        return [.. list];
    }

    private static IEnumerable<CalendarVibeItem> ApplyFilter(IEnumerable<CalendarVibeItem> items, CalendarVibeFilterInput? filter)
    {
        if (filter is null) return items;

        HashSet<string>? personSet = filter.PersonIds is { Length: > 0 }
            ? new HashSet<string>(filter.PersonIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.Ordinal)
            : null;
        HashSet<string>? loginSet = filter.Logins is { Length: > 0 }
            ? new HashSet<string>(filter.Logins.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? kindSet = filter.Kinds is { Length: > 0 }
            ? new HashSet<string>(filter.Kinds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()), StringComparer.Ordinal)
            : null;
        var repoFilter = string.IsNullOrWhiteSpace(filter.Repo) ? null : filter.Repo.Trim();
        var visFilter = string.IsNullOrWhiteSpace(filter.Visibility) ? null : filter.Visibility.Trim().ToLowerInvariant();
        var query = string.IsNullOrWhiteSpace(filter.Query) ? null : filter.Query.Trim();

        return items.Where(item =>
        {
            if (personSet is not null && !personSet.Contains(item.PersonId)) return false;
            if (loginSet is not null && !loginSet.Contains(item.GithubLogin)) return false;
            if (kindSet is not null && !kindSet.Contains(item.Kind)) return false;
            if (repoFilter is not null && !string.Equals(item.Repo, repoFilter, StringComparison.OrdinalIgnoreCase)) return false;
            if (visFilter == "public" && item.IsPrivate) return false;
            if (visFilter == "private" && !item.IsPrivate) return false;
            if (filter.HideMerges && item.Kind == "commit" && item.IsMergeCommit) return false;
            if (query is not null)
            {
                var matches = item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.GithubLogin.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.PersonName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (item.ShortSha is not null && item.ShortSha.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (item.Sha is not null && item.Sha.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (item.Number is { } num && ($"#{num}").Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!matches) return false;
            }
            return true;
        });
    }

    private static CalendarVibePersonInput[] FilterPeopleForSummary(CalendarVibePersonInput[] people, CalendarVibeFilterInput? filter)
    {
        if (filter?.PersonIds is not { Length: > 0 }) return people;
        var set = new HashSet<string>(filter.PersonIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.Ordinal);
        return people.Where(p => p.Id is not null && set.Contains(p.Id)).ToArray();
    }

    private static CalendarVibeSummary BuildSummary(
        CalendarVibeItem[] items,
        CalendarVibePersonInput[] people,
        TimeSpan offset)
    {
        var hourly = new int[24];
        var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byRepoMap = new Dictionary<string, (bool IsPrivate, int Total, int Commits, int Prs, int Issues)>(StringComparer.OrdinalIgnoreCase);
        var byPersonItems = people.ToDictionary(p => p.Id!, _ => new List<CalendarVibeItem>(), StringComparer.Ordinal);

        int commits = 0, prOpened = 0, prMerged = 0, issueOpened = 0, issueClosed = 0, additions = 0, deletions = 0;

        foreach (var item in items)
        {
            repos.Add(item.Repo);
            if (DateTimeOffset.TryParse(item.OccurredAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                var h = dto.ToOffset(offset).Hour;
                if (h is >= 0 and < 24) hourly[h]++;
            }

            if (item.Kind == "commit") commits++;
            else if (item.Kind == "pr")
            {
                if (item.Actions.Contains("opened")) prOpened++;
                if (item.Actions.Contains("merged")) prMerged++;
                additions += item.Additions ?? 0;
                deletions += item.Deletions ?? 0;
            }
            else if (item.Kind == "issue")
            {
                if (item.Actions.Contains("opened")) issueOpened++;
                if (item.Actions.Contains("closed")) issueClosed++;
            }

            byRepoMap.TryGetValue(item.Repo, out var r);
            byRepoMap[item.Repo] = (
                IsPrivate: r.IsPrivate || item.IsPrivate,
                Total: r.Total + 1,
                Commits: r.Commits + (item.Kind == "commit" ? 1 : 0),
                Prs: r.Prs + (item.Kind == "pr" ? 1 : 0),
                Issues: r.Issues + (item.Kind == "issue" ? 1 : 0));

            if (byPersonItems.TryGetValue(item.PersonId, out var list))
                list.Add(item);
        }

        var byPerson = people.Select(p =>
        {
            var list = byPersonItems[p.Id!];
            var pRepos = new HashSet<string>(list.Select(x => x.Repo), StringComparer.OrdinalIgnoreCase);
            return new CalendarVibePersonSummary(
                PersonId: p.Id!,
                PersonName: p.Name!,
                Logins: p.Logins!,
                TotalItems: list.Count,
                CommitCount: list.Count(x => x.Kind == "commit"),
                PrOpenedCount: list.Count(x => x.Kind == "pr" && x.Actions.Contains("opened")),
                PrMergedCount: list.Count(x => x.Kind == "pr" && x.Actions.Contains("merged")),
                IssueOpenedCount: list.Count(x => x.Kind == "issue" && x.Actions.Contains("opened")),
                IssueClosedCount: list.Count(x => x.Kind == "issue" && x.Actions.Contains("closed")),
                ActiveReposCount: pRepos.Count,
                Additions: list.Where(x => x.Kind == "pr").Sum(x => x.Additions ?? 0),
                Deletions: list.Where(x => x.Kind == "pr").Sum(x => x.Deletions ?? 0));
        }).ToArray();

        var byRepo = byRepoMap
            .OrderByDescending(kv => kv.Value.Total)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new CalendarVibeRepoSummary(kv.Key, kv.Value.IsPrivate, kv.Value.Total, kv.Value.Commits, kv.Value.Prs, kv.Value.Issues))
            .ToArray();

        return new CalendarVibeSummary(
            TotalItems: items.Length,
            CommitCount: commits,
            PrOpenedCount: prOpened,
            PrMergedCount: prMerged,
            IssueOpenedCount: issueOpened,
            IssueClosedCount: issueClosed,
            ActiveReposCount: repos.Count,
            Additions: additions,
            Deletions: deletions,
            HourlyBuckets: hourly,
            ByPerson: byPerson,
            ByRepo: byRepo);
    }

    private static CalendarVibeSummary EmptySummary(CalendarVibePersonInput[] people) =>
        BuildSummary([], people, TimeSpan.Zero);

    private bool TryGetCached(
        DateOnly dateOnly,
        string dateStr,
        int tzOffsetMinutes,
        string login,
        bool includePrBranchCommits,
        string cacheKey,
        out AccountFetchOutcome outcome)
    {
        var nowUtc = clock.GetUtcNow();
        // Judge by when the data was read, not by what day it is now: yesterday's half-day snapshot is not history.
        var finalFrom = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue), TimeSpan.FromMinutes(tzOffsetMinutes))
            .AddDays(1) + FinalizationDelay;

        if (memoryCache.TryGetValue(cacheKey, out var mem))
        {
            var ttl = mem.Status == "user_not_found" ? NotFoundMemoryTtl : TodayCacheTtl;
            if ((mem.Status == "ok" && mem.FetchedAtUtc >= finalFrom) || nowUtc - mem.FetchedAtUtc < ttl)
            {
                outcome = mem with { FromCache = true };
                return true;
            }
        }

        // Fall back to Host-private disk cache.
        var path = DiskCachePath(dateStr, login, includePrBranchCommits);
        if (File.Exists(path))
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                var entry = JsonSerializer.Deserialize(bytes, HostJsonContext.Strict.CalendarVibeAccountCacheEntry);
                if (entry is not null &&
                    entry.Schema == CacheSchemaVersion &&
                    entry.Date == dateStr &&
                    entry.TzOffsetMinutes == tzOffsetMinutes &&
                    entry.IncludePrBranchCommits == includePrBranchCommits &&
                    entry.Status == "ok" &&
                    TryParseIso(entry.FetchedAtUtc, out var fetchedUtc))
                {
                    if (fetchedUtc >= finalFrom || nowUtc - fetchedUtc < TodayCacheTtl)
                    {
                        var hydrated = new AccountFetchOutcome(
                            Login: entry.Login,
                            Status: entry.Status,
                            FromCache: true,
                            Truncated: entry.Truncated,
                            DisplayName: entry.DisplayName,
                            AvatarUrl: entry.AvatarUrl,
                            Warning: entry.Warning,
                            RateLimitResetAt: null,
                            FetchedAtUtc: fetchedUtc,
                            Items: entry.Items);
                        Remember(cacheKey, hydrated);
                        outcome = hydrated;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Corrupt or unreadable cache file: ignore and refetch cleanly.
            }
        }

        outcome = null!;
        return false;
    }

    private void Remember(string cacheKey, AccountFetchOutcome outcome)
    {
        memoryCache[cacheKey] = outcome;
        if (memoryCache.Count <= MaxMemoryEntries) return;
        // Complete days are still on disk; dropping the oldest reads only costs a file read.
        foreach (var stale in memoryCache.OrderBy(kv => kv.Value.FetchedAtUtc).Take(memoryCache.Count - MaxMemoryEntries * 3 / 4).ToArray())
            memoryCache.TryRemove(stale);
    }

    private void TryWriteDiskCache(
        string dateStr,
        int tzOffsetMinutes,
        bool includePrBranchCommits,
        string requestedLogin,
        AccountFetchOutcome outcome)
    {
        // Calendar R-7 & R-8 §4: never write cache files to disk when STORAGE_PAUSED is active.
        if (health?.Snapshot.AdmissionPaused == true)
            return;

        var entry = new CalendarVibeAccountCacheEntry(
            Schema: CacheSchemaVersion,
            Date: dateStr,
            TzOffsetMinutes: tzOffsetMinutes,
            IncludePrBranchCommits: includePrBranchCommits,
            Login: outcome.Login,
            FetchedAtUtc: outcome.FetchedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Status: outcome.Status,
            Truncated: outcome.Truncated,
            DisplayName: outcome.DisplayName,
            AvatarUrl: outcome.AvatarUrl,
            Warning: outcome.Warning,
            Items: outcome.Items);

        var path = DiskCachePath(dateStr, requestedLogin, includePrBranchCommits);
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, HostJsonContext.Strict.CalendarVibeAccountCacheEntry);
            var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..12];
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache persistence is best-effort; memory cache already holds the result.
        }
    }

    private string DiskCachePath(string dateStr, string login, bool includePrBranchCommits) =>
        Path.Combine(cacheRoot, dateStr, login.ToLowerInvariant() + (includePrBranchCommits ? ".json" : ".nopr.json"));

    private static string BuildCacheKey(string dateStr, int tzOffsetMinutes, string login, bool includePrBranchCommits) =>
        $"{dateStr}|{tzOffsetMinutes}|{(includePrBranchCommits ? "1" : "0")}|{login.ToLowerInvariant()}";

    private int ResolveTzOffsetMinutes(DateOnly dateOnly, int? requested)
    {
        if (requested is { } minutes)
        {
            if (minutes is < -720 or > 840)
                throw new HostError("BAD_INPUT", 400);
            return minutes;
        }
        var localOffset = clock.LocalTimeZone.GetUtcOffset(dateOnly.ToDateTime(new TimeOnly(12, 0)));
        return (int)localOffset.TotalMinutes;
    }

    private string? ActiveRateLimitResetIso()
    {
        lock (rateLimitLock)
        {
            if (rateLimitResetUtc is { } reset && reset > clock.GetUtcNow())
                return reset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            rateLimitResetUtc = null;
            return null;
        }
    }

    private void RecordRateLimit(string? resetIso)
    {
        var reset = TryParseIso(resetIso, out var parsed) ? parsed : clock.GetUtcNow() + DefaultRateLimitCooldown;
        lock (rateLimitLock)
        {
            if (rateLimitResetUtc is null || reset > rateLimitResetUtc)
                rateLimitResetUtc = reset;
        }
    }

    private string FormatDefaultReset() =>
        (clock.GetUtcNow() + DefaultRateLimitCooldown).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    internal static bool TryParseDate(string value, out DateOnly date)
    {
        date = default;
        return DatePattern.IsMatch(value) &&
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    internal static bool IsValidLogin(string? value) =>
        !string.IsNullOrWhiteSpace(value) && GithubLoginPattern.IsMatch(value.Trim());

    private static string? ExtractGhVersion(string stdout)
    {
        var match = GhVersionPattern.Match(stdout ?? "");
        return match.Success ? match.Groups[1].Value : null;
    }

    private static CalendarVibeAccountInfo[]? ParseAuthStatusJson(string stdout)
    {
        using var doc = TryParseJson(stdout);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!doc.RootElement.TryGetProperty("hosts", out var hosts) || hosts.ValueKind != JsonValueKind.Object)
            return null;

        var list = new List<CalendarVibeAccountInfo>();
        if (hosts.TryGetProperty("github.com", out var ghAccounts) && ghAccounts.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ghAccounts.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var state = OptStr(item, "state");
                if (!string.Equals(state, "success", StringComparison.OrdinalIgnoreCase)) continue;
                var login = OptStr(item, "login");
                if (!IsValidLogin(login)) continue;
                var host = OptStr(item, "host") ?? "github.com";
                var active = item.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True;
                var rawScopes = OptStr(item, "scopes") ?? "";
                var scopes = rawScopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                list.Add(new CalendarVibeAccountInfo(login!, host, active, scopes));
            }
        }
        return [.. list];
    }

    private static bool TryGetNextCursor(JsonElement searchObj, out string cursor)
    {
        cursor = "";
        if (!searchObj.TryGetProperty("pageInfo", out var pi) || pi.ValueKind != JsonValueKind.Object) return false;
        if (!pi.TryGetProperty("hasNextPage", out var hn) || hn.ValueKind != JsonValueKind.True) return false;
        var end = OptStr(pi, "endCursor");
        if (string.IsNullOrEmpty(end)) return false;
        cursor = end;
        return true;
    }

    private static bool HasGraphQlErrors(JsonElement root) =>
        root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0;

    private static bool HasGraphQlUserNotFound(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array) return false;
        foreach (var err in errors.EnumerateArray())
        {
            if (err.ValueKind != JsonValueKind.Object) continue;
            var type = OptStr(err, "type");
            if (!string.Equals(type, "NOT_FOUND", StringComparison.OrdinalIgnoreCase)) continue;
            if (err.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.Array &&
                pathEl.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.String && p.ValueEquals("user")))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasGraphQlRateLimit(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array) return false;
        foreach (var err in errors.EnumerateArray())
        {
            if (err.ValueKind != JsonValueKind.Object) continue;
            var type = OptStr(err, "type") ?? "";
            var msg = OptStr(err, "message") ?? "";
            if (type.Contains("RATE_LIMITED", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsRateLimited(string stderr, string stdout, out string? resetAtIso)
    {
        resetAtIso = null;
        // Only inspect stderr and top-level error message (never issue/PR/commit titles in `data`/`items`).
        var topMessage = "";
        using (var doc = TryParseJson(stdout))
        {
            if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                topMessage = OptStr(doc.RootElement, "message") ?? "";
        }
        var combined = (stderr ?? "") + "\n" + topMessage;
        if (!combined.Contains("rate limit", StringComparison.OrdinalIgnoreCase) &&
            !combined.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) &&
            !combined.Contains("secondary rate", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var epochMatch = ResetEpochPattern.Match(combined);
        if (epochMatch.Success && long.TryParse(epochMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
        {
            resetAtIso = DateTimeOffset.FromUnixTimeSeconds(epoch).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            return true;
        }

        var retryMatch = RetryAfterSecondsPattern.Match(combined);
        if (retryMatch.Success && int.TryParse(retryMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            resetAtIso = (clock.GetUtcNow() + TimeSpan.FromSeconds(seconds)).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            return true;
        }

        resetAtIso = FormatDefaultReset();
        return true;
    }

    private static bool IsUnauthenticated(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return false;
        return stderr.Contains("gh auth login", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("not logged into", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonDocument? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonDocument.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static string? OptStr(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool TryParseIso(string? value, out DateTimeOffset dto) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dto);
}
