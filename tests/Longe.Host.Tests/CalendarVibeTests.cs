using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// D-138, Calendar A-12, S-10, R-1, R-7, R-8.
// Unit & Host integration tests for Calendar Vibe Coding traces (gh CLI collector, dual-channel merge,
// multi-account person aliases, filtering, two-tier caching, SingleFlight, STORAGE_PAUSED, URL whitelist,
// HTTP auth gates, and real Longe.Calendar.Worker `vibe-config.json` persistence).
// route: GET /api/calendar/vibe/status
// route: POST /api/calendar/vibe/query
// route: POST /api/calendar/vibe/open
public sealed class CalendarVibeTests : IDisposable
{
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));
    private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-vibe-test-" + Guid.NewGuid().ToString("N")[..12]);

    public CalendarVibeTests()
    {
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch { }
    }

    private sealed class FakeClock(DateTimeOffset utcNow, TimeZoneInfo? tz = null) : TimeProvider
    {
        private DateTimeOffset current = utcNow;
        private readonly TimeZoneInfo zone = tz ?? TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");

        public override DateTimeOffset GetUtcNow() => current;
        public override TimeZoneInfo LocalTimeZone => zone;
        public void Advance(TimeSpan delta) => current += delta;
    }

    private sealed class StubGhRunner(Func<IReadOnlyList<string>, Task<GhCommandResult>> handler) : IGhCliRunner
    {
        public ConcurrentQueue<string[]> Invocations { get; } = new();

        public Task<GhCommandResult> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Invocations.Enqueue([.. args]);
            return handler(args);
        }
    }

    private sealed class RecordingBrowserLauncher : ISystemBrowserLauncher
    {
        public List<Uri> Opened { get; } = [];

        public Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
        {
            Opened.Add(authorizeUri);
            return Task.CompletedTask;
        }
    }

    private static string? ArgValue(IReadOnlyList<string> args, string prefix)
    {
        foreach (var a in args)
        {
            if (a.StartsWith(prefix, StringComparison.Ordinal))
                return a[prefix.Length..];
        }
        return null;
    }

    [Fact]
    public async Task A12_Status_ParsesAccountsWithoutTokens_HandlesMissingAndLegacyGh()
    {
        // 1. Modern `gh auth status --json hosts` with 2 accounts (active + inactive).
        var runner = new StubGhRunner(args =>
        {
            if (args.SequenceEqual(["--version"]))
                return Task.FromResult(new GhCommandResult(0, "gh version 2.96.0 (2026-07-02)\n", ""));
            if (args.SequenceEqual(["auth", "status", "--json", "hosts"]))
            {
                return Task.FromResult(new GhCommandResult(0, """
                {
                  "hosts": {
                    "github.com": [
                      { "state": "success", "active": true, "host": "github.com", "login": "EanCuznaivy", "tokenSource": "keyring", "scopes": "gist, read:org, repo" },
                      { "state": "success", "active": false, "host": "github.com", "login": "eleven-1101", "tokenSource": "keyring", "scopes": "repo" }
                    ]
                  }
                }
                """, ""));
            }
            throw new InvalidOperationException("Unexpected args: " + string.Join(" ", args));
        });

        var svc = new CalendarVibeService(home, null, runner);
        var status = await svc.GetStatusAsync(CancellationToken.None);
        Assert.True(status.Installed);
        Assert.Equal("2.96.0", status.Version);
        Assert.True(status.Authenticated);
        Assert.Equal("EanCuznaivy", status.ActiveLogin);
        Assert.Equal(2, status.Accounts.Length);
        Assert.Contains("repo", status.Accounts[0].Scopes);
        var serialized = JsonSerializer.Serialize(status, HostJsonContext.Strict.CalendarVibeStatusView);
        Assert.DoesNotContain("token", serialized, StringComparison.OrdinalIgnoreCase);

        // 2. Missing `gh` binary.
        var missingRunner = new StubGhRunner(_ => Task.FromResult(new GhCommandResult(-1, "", "not found", NotFound: true)));
        var missingStatus = await new CalendarVibeService(home, null, missingRunner).GetStatusAsync(CancellationToken.None);
        Assert.False(missingStatus.Installed);
        Assert.False(missingStatus.Authenticated);
        Assert.Null(missingStatus.ActiveLogin);

        // 3. Legacy `gh` without `--json hosts` falls back to `gh api user --jq .login`.
        var legacyRunner = new StubGhRunner(args =>
        {
            if (args.SequenceEqual(["--version"]))
                return Task.FromResult(new GhCommandResult(0, "gh version 2.40.0\n", ""));
            if (args.SequenceEqual(["auth", "status", "--json", "hosts"]))
                return Task.FromResult(new GhCommandResult(1, "", "unknown flag: --json"));
            if (args.SequenceEqual(["api", "user", "--jq", ".login"]))
                return Task.FromResult(new GhCommandResult(0, "LegacyUser\n", ""));
            throw new InvalidOperationException("Unexpected args: " + string.Join(" ", args));
        });
        var legacyStatus = await new CalendarVibeService(home, null, legacyRunner).GetStatusAsync(CancellationToken.None);
        Assert.True(legacyStatus.Installed);
        Assert.True(legacyStatus.Authenticated);
        Assert.Equal("LegacyUser", legacyStatus.ActiveLogin);
        Assert.Single(legacyStatus.Accounts);
    }

    [Fact]
    public async Task A12_Query_DualChannelMerge_MultiAccountAlias_And_MultiDimensionalFilters()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero)); // 12:00 +08:00
        var runner = new StubGhRunner(args =>
        {
            if (args.Count >= 2 && args[0] == "api" && args[1] == "graphql")
            {
                var login = ArgValue(args, "login=");
                if (login == "EanCuznaivy")
                {
                    return Task.FromResult(new GhCommandResult(0, """
                    {
                      "data": {
                        "user": { "login": "EanCuznaivy", "name": "Yiqi", "avatarUrl": "https://avatars.githubusercontent.com/u/1" },
                        "created": {
                          "issueCount": 2,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [
                            {
                              "__typename": "PullRequest",
                              "number": 13,
                              "title": "排盘岁运取消改用朱笔勾消",
                              "state": "MERGED",
                              "url": "https://github.com/xnoetic/fatenomy/pull/13",
                              "createdAt": "2027-01-02T01:39:22Z",
                              "mergedAt": "2027-01-02T01:54:55Z",
                              "closedAt": "2027-01-02T01:54:55Z",
                              "updatedAt": "2027-01-02T01:55:00Z",
                              "isDraft": false,
                              "additions": 244,
                              "deletions": 57,
                              "changedFiles": 7,
                              "repository": { "nameWithOwner": "xnoetic/fatenomy", "isPrivate": true }
                            },
                            {
                              "__typename": "Issue",
                              "number": 430,
                              "title": "[M18] 08 双实例端到端验收",
                              "state": "OPEN",
                              "url": "https://github.com/xnoetic/longe/issues/430",
                              "createdAt": "2027-01-02T01:20:58Z",
                              "closedAt": null,
                              "updatedAt": "2027-01-02T02:25:52Z",
                              "repository": { "nameWithOwner": "xnoetic/longe", "isPrivate": false }
                            }
                          ]
                        },
                        "merged": {
                          "issueCount": 1,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [
                            {
                              "__typename": "PullRequest",
                              "number": 13,
                              "title": "排盘岁运取消改用朱笔勾消",
                              "state": "MERGED",
                              "url": "https://github.com/xnoetic/fatenomy/pull/13",
                              "createdAt": "2027-01-02T01:39:22Z",
                              "mergedAt": "2027-01-02T01:54:55Z",
                              "closedAt": "2027-01-02T01:54:55Z",
                              "updatedAt": "2027-01-02T01:55:00Z",
                              "isDraft": false,
                              "additions": 244,
                              "deletions": 57,
                              "changedFiles": 7,
                              "repository": { "nameWithOwner": "xnoetic/fatenomy", "isPrivate": true }
                            }
                          ]
                        },
                        "closed": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "updatedPrs": {
                          "issueCount": 1,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [
                            {
                              "number": 727,
                              "repository": { "nameWithOwner": "xnoetic/Xenda", "isPrivate": true },
                              "commits": {
                                "totalCount": 4,
                                "nodes": [
                                  {
                                    "commit": {
                                      "oid": "150d261fd307554956ebd9adb68610ccb7428246",
                                      "abbreviatedOid": "150d261",
                                      "authoredDate": "2027-01-02T02:20:55Z",
                                      "committedDate": "2027-01-02T02:20:55Z",
                                      "messageHeadline": "feat(performance): 目标评论领域模型",
                                      "url": "https://github.com/xnoetic/Xenda/commit/150d261fd307554956ebd9adb68610ccb7428246",
                                      "parents": { "totalCount": 1 },
                                      "author": { "user": null, "name": "eanzhao" }
                                    }
                                  },
                                  {
                                    "commit": {
                                      "oid": "aaa0000111122223333444455556666777788889",
                                      "abbreviatedOid": "aaa0000",
                                      "authoredDate": "2027-01-02T02:25:00Z",
                                      "committedDate": "2027-01-02T02:25:00Z",
                                      "messageHeadline": "chore: teammate commit should not attribute to EanCuznaivy",
                                      "url": "https://github.com/xnoetic/Xenda/commit/aaa0000111122223333444455556666777788889",
                                      "parents": { "totalCount": 1 },
                                      "author": { "user": { "login": "teammate" }, "name": "Teammate" }
                                    }
                                  },
                                  {
                                    "commit": {
                                      "oid": "bcb93ea2680d5666978db9e3742ad4da77946825",
                                      "abbreviatedOid": "bcb93ea",
                                      "authoredDate": "2027-01-02T02:47:24Z",
                                      "committedDate": "2027-01-02T02:47:24Z",
                                      "messageHeadline": "Merge pull request #386 from xnoetic/feat/calendar-ceramic-ui",
                                      "url": "https://github.com/xnoetic/Xenda/commit/bcb93ea2680d5666978db9e3742ad4da77946825",
                                      "parents": { "totalCount": 2 },
                                      "author": { "user": { "login": "EanCuznaivy" }, "name": "Yiqi" }
                                    }
                                  },
                                  {
                                    "commit": {
                                      "oid": "yesterday1111111111111111111111111111111",
                                      "abbreviatedOid": "yesterd",
                                      "authoredDate": "2027-01-01T15:30:00Z",
                                      "committedDate": "2027-01-01T15:30:00Z",
                                      "messageHeadline": "chore: yesterday commit outside CST day window",
                                      "url": "https://github.com/xnoetic/Xenda/commit/yesterday1111111111111111111111111111111",
                                      "parents": { "totalCount": 1 },
                                      "author": { "user": { "login": "EanCuznaivy" }, "name": "Yiqi" }
                                    }
                                  }
                                ]
                              }
                            }
                          ]
                        }
                      }
                    }
                    """, ""));
                }

                if (login == "Yiqi")
                {
                    return Task.FromResult(new GhCommandResult(0, """
                    {
                      "data": {
                        "user": { "login": "Yiqi", "name": "Yiqi Alt", "avatarUrl": null },
                        "created": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "merged": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "closed": {
                          "issueCount": 1,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [
                            {
                              "__typename": "Issue",
                              "number": 31,
                              "title": "古典文体注音括号修复",
                              "state": "CLOSED",
                              "url": "https://github.com/xnoetic/suban/issues/31",
                              "createdAt": "2027-01-01T12:30:44Z",
                              "closedAt": "2027-01-01T16:47:33Z",
                              "updatedAt": "2027-01-01T16:47:33Z",
                              "repository": { "nameWithOwner": "xnoetic/suban", "isPrivate": false }
                            }
                          ]
                        },
                        "updatedPrs": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }
                      }
                    }
                    """, ""));
                }

                if (login == "other-dev")
                {
                    return Task.FromResult(new GhCommandResult(0, """
                    {
                      "data": {
                        "user": { "login": "other-dev", "name": "Peer Dev", "avatarUrl": null },
                        "created": {
                          "issueCount": 1,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [
                            {
                              "__typename": "PullRequest",
                              "number": 99,
                              "title": "docs: polish readme",
                              "state": "OPEN",
                              "url": "https://github.com/xnoetic/longe/pull/99",
                              "createdAt": "2027-01-02T03:00:00Z",
                              "mergedAt": null,
                              "closedAt": null,
                              "updatedAt": "2027-01-02T03:00:00Z",
                              "isDraft": true,
                              "additions": 10,
                              "deletions": 2,
                              "changedFiles": 1,
                              "repository": { "nameWithOwner": "xnoetic/longe", "isPrivate": false }
                            }
                          ]
                        },
                        "merged": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "closed": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "updatedPrs": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }
                      }
                    }
                    """, ""));
                }
            }

            if (args.Contains("search/commits"))
            {
                var q = ArgValue(args, "q=") ?? "";
                if (q.Contains("author:EanCuznaivy", StringComparison.Ordinal))
                {
                    // Includes the same SHA as in PR #727 to verify (repo, sha) deduplication.
                    return Task.FromResult(new GhCommandResult(0, """
                    {
                      "total_count": 2,
                      "incomplete_results": false,
                      "items": [
                        {
                          "sha": "bcb93ea2680d5666978db9e3742ad4da77946825",
                          "html_url": "https://github.com/xnoetic/Xenda/commit/bcb93ea2680d5666978db9e3742ad4da77946825",
                          "parents": [{ "sha": "p1" }, { "sha": "p2" }],
                          "repository": { "full_name": "xnoetic/Xenda", "private": true },
                          "commit": {
                            "author": { "date": "2027-01-02T10:47:24.000+08:00" },
                            "message": "Merge pull request #386 from xnoetic/feat/calendar-ceramic-ui\n\ndetails"
                          }
                        },
                        {
                          "sha": "4e0bf08111111111111111111111111111111111",
                          "html_url": "https://github.com/xnoetic/wenmai/commit/4e0bf08111111111111111111111111111111111",
                          "parents": [{ "sha": "p1" }],
                          "repository": { "full_name": "xnoetic/wenmai", "private": true },
                          "commit": {
                            "author": { "date": "2027-01-02T09:14:43.000+08:00" },
                            "message": "feat(mai): 重构脉络检索分页"
                          }
                        }
                      ]
                    }
                    """, ""));
                }

                return Task.FromResult(new GhCommandResult(0, """{ "total_count": 0, "incomplete_results": false, "items": [] }""", ""));
            }

            throw new InvalidOperationException("Unexpected gh invocation: " + string.Join(" ", args));
        });

        var svc = new CalendarVibeService(home, null, runner, clock: clock);
        var people = new[]
        {
            new CalendarVibePersonInput("p_yiqi", "yiqi", ["EanCuznaivy", "Yiqi"]),
            new CalendarVibePersonInput("p_peer", "同事A", ["other-dev"])
        };

        var full = await svc.QueryAsync(new CalendarVibeQueryInput(
            Date: "2027-01-02",
            TzOffsetMinutes: 480,
            People: people), CancellationToken.None);

        Assert.False(full.FromCache);
        Assert.Empty(full.Warnings);
        Assert.Equal(3, full.AccountStatuses.Length);
        Assert.All(full.AccountStatuses, s => Assert.Equal("ok", s.Status));

        // Expected items:
        // EanCuznaivy: PR #13 (opened+merged merged into 1 item), Issue #430 (opened),
        //              Commit 150d261 (PR branch, author.user=null), Commit bcb93ea (deduped across PR + default branch, merge),
        //              Commit 4e0bf08 (default branch).
        //              Excluded: aaa0000 (teammate), yesterday111 (2027-01-01 23:30 +08:00).
        // Yiqi: Issue #31 (closed at 2027-01-02 00:47:33 +08:00).
        // other-dev: PR #99 (opened).
        Assert.Equal(7, full.Items.Length);
        Assert.Equal(3, full.Summary.CommitCount);
        Assert.Equal(2, full.Summary.PrOpenedCount);
        Assert.Equal(1, full.Summary.PrMergedCount);
        Assert.Equal(1, full.Summary.IssueOpenedCount);
        Assert.Equal(1, full.Summary.IssueClosedCount);
        Assert.Equal(254, full.Summary.Additions);
        Assert.Equal(59, full.Summary.Deletions);
        Assert.Equal(24, full.Summary.HourlyBuckets.Length);
        Assert.Equal(7, full.Summary.HourlyBuckets.Sum());

        // PR #13 collapsed into 1 item carrying both actions.
        var pr13 = Assert.Single(full.Items, i => i.Id == "pr:xnoetic/fatenomy#13");
        Assert.Equal("merged", pr13.Action);
        Assert.Equal(["opened", "merged"], pr13.Actions);
        Assert.Equal("09:54", pr13.Time);

        // PR branch commit (unlinked email) included; teammate commit & yesterday commit excluded; dedup preserved SourcePrNumber.
        Assert.Contains(full.Items, i => i.ShortSha == "150d261" && i.SourcePrNumber == 727);
        Assert.DoesNotContain(full.Items, i => i.ShortSha == "aaa0000");
        Assert.DoesNotContain(full.Items, i => i.ShortSha == "yesterd");
        var mergedCommit = Assert.Single(full.Items, i => i.ShortSha == "bcb93ea");
        Assert.True(mergedCommit.IsMergeCommit);
        Assert.Equal(727, mergedCommit.SourcePrNumber);

        // Person alias `yiqi` combines both EanCuznaivy (5) + Yiqi (1) = 6 items!
        var yiqiSummary = Assert.Single(full.Summary.ByPerson, p => p.PersonId == "p_yiqi");
        Assert.Equal("yiqi", yiqiSummary.PersonName);
        Assert.Equal(6, yiqiSummary.TotalItems);
        Assert.Equal(3, yiqiSummary.CommitCount);
        Assert.Equal(1, yiqiSummary.IssueClosedCount);

        var countAfterFirst = runner.Invocations.Count;

        // Filter by person `p_yiqi` + `hideMerges: true` + `visibility: "private"` -> hits cache (0 extra gh invocations!).
        var filtered = await svc.QueryAsync(new CalendarVibeQueryInput(
            Date: "2027-01-02",
            TzOffsetMinutes: 480,
            People: people,
            Filter: new CalendarVibeFilterInput(
                PersonIds: ["p_yiqi"],
                Visibility: "private",
                HideMerges: true)), CancellationToken.None);

        Assert.True(filtered.FromCache);
        Assert.Equal(countAfterFirst, runner.Invocations.Count);
        Assert.Equal(3, filtered.Items.Length); // PR #13 + 150d261 + 4e0bf08 (merge commit bcb93ea hidden)
        Assert.All(filtered.Items, i => Assert.True(i.IsPrivate && i.PersonId == "p_yiqi"));
        Assert.Single(filtered.Summary.ByPerson);

        // Filter by keyword + repo + kind.
        var byQuery = await svc.QueryAsync(new CalendarVibeQueryInput(
            Date: "2027-01-02",
            TzOffsetMinutes: 480,
            People: people,
            Filter: new CalendarVibeFilterInput(Kinds: ["issue"], Query: "注音")), CancellationToken.None);
        var onlyIssue = Assert.Single(byQuery.Items);
        Assert.Equal("Yiqi", onlyIssue.GithubLogin);
        Assert.Equal(31, onlyIssue.Number);
    }

    [Fact]
    public async Task A12_Query_PartialFailureIsolation_UserNotFound_And_RateLimitNeverFakesEmpty()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero));
        var restCallsForMissing = 0;

        var runner = new StubGhRunner(args =>
        {
            if (args.Count >= 2 && args[0] == "api" && args[1] == "graphql")
            {
                var login = ArgValue(args, "login=");
                if (login == "ghost-404")
                {
                    return Task.FromResult(new GhCommandResult(1, """
                    {
                      "data": { "user": null },
                      "errors": [{ "type": "NOT_FOUND", "path": ["user"], "message": "Could not resolve to a User with the login of 'ghost-404'." }]
                    }
                    """, "gh: Could not resolve to a User"));
                }
                if (login == "busy-dev")
                {
                    return Task.FromResult(new GhCommandResult(0, """
                    {
                      "data": {
                        "user": { "login": "busy-dev", "name": "Busy", "avatarUrl": null },
                        "created": {
                          "issueCount": 1,
                          "pageInfo": { "hasNextPage": false, "endCursor": null },
                          "nodes": [{
                            "__typename": "Issue",
                            "number": 7,
                            "title": "Keep this issue even when commits hit rate limit",
                            "state": "OPEN",
                            "url": "https://github.com/xnoetic/longe/issues/7",
                            "createdAt": "2027-01-02T01:00:00Z",
                            "closedAt": null,
                            "updatedAt": "2027-01-02T01:00:00Z",
                            "repository": { "nameWithOwner": "xnoetic/longe", "isPrivate": false }
                          }]
                        },
                        "merged": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "closed": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                        "updatedPrs": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }
                      }
                    }
                    """, ""));
                }
                return Task.FromResult(new GhCommandResult(0, """
                {
                  "data": {
                    "user": { "login": "good-dev", "name": "Good", "avatarUrl": null },
                    "created": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "merged": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "closed": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "updatedPrs": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }
                  }
                }
                """, ""));
            }

            if (args.Contains("search/commits"))
            {
                var q = ArgValue(args, "q=") ?? "";
                if (q.Contains("ghost-404")) Interlocked.Increment(ref restCallsForMissing);
                if (q.Contains("busy-dev"))
                    return Task.FromResult(new GhCommandResult(1, "", "gh: API rate limit exceeded (HTTP 403)\nRetry-After: 90"));
                return Task.FromResult(new GhCommandResult(0, """{ "total_count": 0, "incomplete_results": false, "items": [] }""", ""));
            }

            throw new InvalidOperationException("Unexpected args");
        });

        var svc = new CalendarVibeService(home, null, runner, clock: clock);
        var res = await svc.QueryAsync(new CalendarVibeQueryInput(
            Date: "2027-01-02",
            TzOffsetMinutes: 480,
            People:
            [
                new CalendarVibePersonInput("p1", "Good", ["good-dev"]),
                new CalendarVibePersonInput("p2", "Missing", ["ghost-404"]),
                new CalendarVibePersonInput("p3", "Busy", ["busy-dev"]),
            ]), CancellationToken.None);

        Assert.Equal(0, restCallsForMissing);
        Assert.Equal("ok", Assert.Single(res.AccountStatuses, s => s.Login == "good-dev").Status);
        Assert.Equal("user_not_found", Assert.Single(res.AccountStatuses, s => s.Login == "ghost-404").Status);

        var busy = Assert.Single(res.AccountStatuses, s => s.Login == "busy-dev");
        Assert.Equal("rate_limited", busy.Status);
        Assert.NotNull(busy.RateLimitResetAt);
        Assert.NotNull(busy.Warning);
        // Channel A issue from busy-dev is preserved rather than discarded!
        Assert.Single(res.Items, i => i.GithubLogin == "busy-dev" && i.Number == 7);
        Assert.True(res.Warnings.Length >= 2);
        // Rate-limited outcome must NOT be written to disk cache.
        Assert.False(File.Exists(Path.Combine(home, "cache", "calendar-vibe", "2027-01-02", "busy-dev.json")));
    }

    [Fact]
    public async Task A12_Cache_Ttl_HistoricalDiskHydration_SingleFlight_And_StoragePaused()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gqlCalls = 0;

        var runner = new StubGhRunner(async args =>
        {
            if (args.Count >= 2 && args[0] == "api" && args[1] == "graphql")
            {
                Interlocked.Increment(ref gqlCalls);
                await gate.Task;
                return new GhCommandResult(0, """
                {
                  "data": {
                    "user": { "login": "alice", "name": "Alice", "avatarUrl": null },
                    "created": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "merged": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "closed": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] },
                    "updatedPrs": { "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }
                  }
                }
                """, "");
            }
            return new GhCommandResult(0, """{ "total_count": 0, "incomplete_results": false, "items": [] }""", "");
        });

        var svc = new CalendarVibeService(home, null, runner, clock: clock);
        var qToday = new CalendarVibeQueryInput(
            Date: "2027-01-02",
            TzOffsetMinutes: 480,
            People: [new CalendarVibePersonInput("p_a", "Alice", ["alice"])]);

        // 1. SingleFlight: 6 concurrent queries for the exact same (date, login) trigger only 1 GraphQL call!
        var batch = Enumerable.Range(0, 6).Select(_ => svc.QueryAsync(qToday, CancellationToken.None)).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(batch);
        Assert.Equal(1, gqlCalls);
        Assert.All(results, r => Assert.Equal("ok", r.AccountStatuses[0].Status));

        // 2. Within 5-minute TTL -> cache hit; after 6 minutes -> refetch; ForceRefresh -> immediate refetch.
        clock.Advance(TimeSpan.FromMinutes(3));
        var hit = await svc.QueryAsync(qToday, CancellationToken.None);
        Assert.True(hit.FromCache);
        Assert.Equal(1, gqlCalls);

        clock.Advance(TimeSpan.FromMinutes(3));
        var miss = await svc.QueryAsync(qToday, CancellationToken.None);
        Assert.False(miss.FromCache);
        Assert.Equal(2, gqlCalls);

        var forced = await svc.QueryAsync(qToday with { ForceRefresh = true }, CancellationToken.None);
        Assert.False(forced.FromCache);
        Assert.Equal(3, gqlCalls);

        // 3. Historical date (2027-01-01 < 2027-01-02): survives fresh service restart purely from disk cache (offline)!
        var qYesterday = qToday with { Date = "2027-01-01" };
        var yFirst = await svc.QueryAsync(qYesterday, CancellationToken.None);
        Assert.False(yFirst.FromCache);
        Assert.Equal(4, gqlCalls);
        Assert.True(File.Exists(Path.Combine(home, "cache", "calendar-vibe", "2027-01-01", "alice.json")));

        var offlineRunner = new StubGhRunner(_ => throw new InvalidOperationException("Offline historical lookup must not call gh"));
        var restartedSvc = new CalendarVibeService(home, null, offlineRunner, clock: clock);
        var yOffline = await restartedSvc.QueryAsync(qYesterday, CancellationToken.None);
        Assert.True(yOffline.FromCache);
        Assert.Equal("ok", yOffline.AccountStatuses[0].Status);

        // 4. STORAGE_PAUSED: returns result in memory, writes ZERO files to disk!
        var pausedHome = Path.Combine(home, "paused-profile");
        DevelopmentProfile.InitializeHost(pausedHome);
        await using var pausedHealth = new StorageHealth(pausedHome);
        Assert.True(pausedHealth.Report(new IOException("No space left on device", 28), "applications"));
        Assert.True(pausedHealth.Snapshot.AdmissionPaused);

        var pausedSvc = new CalendarVibeService(pausedHome, pausedHealth, runner, clock: clock);
        var pausedRes = await pausedSvc.QueryAsync(qYesterday, CancellationToken.None);
        Assert.Equal("ok", pausedRes.AccountStatuses[0].Status);
        Assert.False(Directory.Exists(Path.Combine(pausedHome, "cache", "calendar-vibe")));
    }

    private const string EmptyBucket = """{ "issueCount": 0, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [] }""";
    private const string NoCommits = """{ "total_count": 0, "incomplete_results": false, "items": [] }""";

    private static string FirstAnswer(string? created = null, string? updatedPrs = null, string errors = "") =>
        $$"""{ "data": { "user": { "login": "alice", "name": "Alice", "avatarUrl": null }, "created": {{created ?? EmptyBucket}}, "merged": {{EmptyBucket}}, "closed": {{EmptyBucket}}, "updatedPrs": {{updatedPrs ?? EmptyBucket}} }{{errors}} }""";

    private static string PrBucket(int number, int totalCommits, string? nextCursor, params (string Sha, string AuthoredAt)[] commits) =>
        $$"""{ "issueCount": 2, "pageInfo": { "hasNextPage": {{(nextCursor is null ? "false" : "true")}}, "endCursor": {{(nextCursor is null ? "null" : $"\"{nextCursor}\"")}} }, "nodes": [{ "number": {{number}}, "repository": { "nameWithOwner": "xnoetic/longe", "isPrivate": false }, "commits": { "totalCount": {{totalCommits}}, "nodes": [{{string.Join(",", commits.Select(c => $$"""{ "commit": { "oid": "{{c.Sha}}", "authoredDate": "{{c.AuthoredAt}}", "messageHeadline": "work {{c.Sha}}", "parents": { "totalCount": 1 }, "author": { "user": { "login": "alice" } } } }"""))}}] } }] }""";

    private static CalendarVibeQueryInput AliceOn(string date) =>
        new(date, 480, [new CalendarVibePersonInput("p_a", "Alice", ["alice"])]);

    private static bool IsGraphQl(IReadOnlyList<string> args) => args.Count >= 2 && args[1] == "graphql";

    [Fact]
    public async Task A12_Cache_DayReadBeforeItEnded_IsNotHistoryTomorrow()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero)); // 12:00 on 01-02
        var reads = 0;
        var runner = new StubGhRunner(args =>
        {
            if (IsGraphQl(args)) Interlocked.Increment(ref reads);
            return Task.FromResult(new GhCommandResult(0, IsGraphQl(args) ? FirstAnswer() : NoCommits, ""));
        });
        var svc = new CalendarVibeService(home, null, runner, clock: clock);
        await svc.QueryAsync(AliceOn("2027-01-02"), CancellationToken.None);
        Assert.Equal(1, reads);

        // 00:05 the next day. Neither the memory nor the disk copy of the half day may answer.
        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(5));
        var restarted = new CalendarVibeService(home, null, runner, clock: clock);
        Assert.False((await restarted.QueryAsync(AliceOn("2027-01-02"), CancellationToken.None)).FromCache);
        Assert.Equal(2, reads);
        Assert.False((await svc.QueryAsync(AliceOn("2027-01-02") with { ForceRefresh = true }, CancellationToken.None)).FromCache);
        Assert.Equal(3, reads);

        // Read five minutes after midnight, the search index may still lag: that copy expires as well.
        clock.Advance(TimeSpan.FromMinutes(6));
        var before = reads;
        Assert.False((await svc.QueryAsync(AliceOn("2027-01-02"), CancellationToken.None)).FromCache);
        Assert.Equal(before + 1, reads);

        // Read after the day settled: final, however long ago.
        clock.Advance(TimeSpan.FromDays(30));
        Assert.True((await svc.QueryAsync(AliceOn("2027-01-02"), CancellationToken.None)).FromCache);
        Assert.Equal(before + 1, reads);
    }

    [Theory]
    [InlineData("commits-timeout")]
    [InlineData("commits-failed")]
    [InlineData("commits-incomplete")]
    [InlineData("graphql-partial")]
    [InlineData("page-timeout")]
    [InlineData("page-rate-limited")]
    public async Task A12_Query_IncompleteHistory_WarnsAndIsReadAgain(string fault)
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero));
        var broken = true;
        var morePages = """{ "issueCount": 101, "pageInfo": { "hasNextPage": true, "endCursor": "c1" }, "nodes": [] }""";
        var runner = new StubGhRunner(args =>
        {
            GhCommandResult answer;
            if (!IsGraphQl(args))
            {
                answer = !broken ? new(0, NoCommits, "") : fault switch
                {
                    "commits-timeout" => new(-1, "", "", TimedOut: true),
                    "commits-failed" => new(1, "", "gh: HTTP 502"),
                    "commits-incomplete" => new(0, """{ "total_count": 0, "incomplete_results": true, "items": [] }""", ""),
                    _ => new(0, NoCommits, ""),
                };
            }
            else if (ArgValue(args, "cursor=") is not null)
            {
                answer = fault == "page-timeout" ? new(-1, "", "", TimedOut: true) : new(1, "", "gh: API rate limit exceeded (HTTP 403)");
            }
            else
            {
                answer = !broken ? new(0, FirstAnswer(), "") : fault switch
                {
                    "graphql-partial" => new(1, FirstAnswer(created: "null", errors: """, "errors": [{ "type": "SERVICE_UNAVAILABLE", "path": ["created"], "message": "boom" }]"""), "gh: boom"),
                    "page-timeout" or "page-rate-limited" => new(0, FirstAnswer(created: morePages), ""),
                    _ => new(0, FirstAnswer(), ""),
                };
            }
            return Task.FromResult(answer);
        });
        var svc = new CalendarVibeService(home, null, runner, clock: clock);

        var first = await svc.QueryAsync(AliceOn("2027-01-01"), CancellationToken.None);
        Assert.NotEmpty(first.Warnings);
        Assert.False(File.Exists(Path.Combine(home, "cache", "calendar-vibe", "2027-01-01", "alice.json")));

        broken = false;
        var second = await svc.QueryAsync(AliceOn("2027-01-01"), CancellationToken.None);
        Assert.False(second.FromCache);
        Assert.Empty(second.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A12_Query_DiffSizes_AreReadApartFromTheSearch(bool fail)
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero));
        var prs = string.Join(",", Enumerable.Range(1, 45).Select(n => $$"""
            { "__typename": "PullRequest", "id": "PR_{{n}}", "number": {{n}}, "title": "t", "state": "OPEN", "url": "https://github.com/a/b/pull/{{n}}",
              "createdAt": "2027-01-01T04:00:00Z", "isDraft": false, "repository": { "nameWithOwner": "a/b", "isPrivate": false } }
            """));
        var created = $$"""{ "issueCount": 45, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [{{prs}}] }""";
        var batches = new ConcurrentQueue<int>();
        var runner = new StubGhRunner(args =>
        {
            if (!IsGraphQl(args)) return Task.FromResult(new GhCommandResult(0, NoCommits, ""));
            var ids = args.Where(x => x.StartsWith("ids[]=", StringComparison.Ordinal)).Select(x => x[6..]).ToArray();
            if (ids.Length == 0)
            {
                // GitHub answers a busy day with 502 when the search itself asks for diff sizes.
                Assert.DoesNotContain("additions", ArgValue(args, "query=")!, StringComparison.Ordinal);
                return Task.FromResult(new GhCommandResult(0, FirstAnswer(created: created), ""));
            }
            batches.Enqueue(ids.Length);
            if (fail && ids.Contains("PR_1")) return Task.FromResult(new GhCommandResult(1, "", "gh: HTTP 502"));
            var nodes = string.Join(",", ids.Select(id => $$"""{ "id": "{{id}}", "additions": 2, "deletions": 1, "changedFiles": 1 }"""));
            return Task.FromResult(new GhCommandResult(0, $$"""{ "data": { "nodes": [{{nodes}}] } }""", ""));
        });
        var svc = new CalendarVibeService(home, null, runner, clock: clock);

        var result = await svc.QueryAsync(AliceOn("2027-01-01"), CancellationToken.None);

        Assert.Equal([20, 20, 5], batches);
        Assert.Equal(45, result.Summary.PrOpenedCount);
        Assert.Equal(fail ? 50 : 90, result.Summary.Additions);
        Assert.Equal(fail, result.Warnings.Any());
        Assert.Equal(!fail, (await svc.QueryAsync(AliceOn("2027-01-01"), CancellationToken.None)).FromCache);
    }

    [Fact]
    public async Task A12_Query_PrCommits_SurviveLaterUpdates_AndFollowPages()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 4, 4, 0, 0, TimeSpan.Zero));
        var queries = new ConcurrentBag<string>();
        var runner = new StubGhRunner(args =>
        {
            if (!IsGraphQl(args)) return Task.FromResult(new GhCommandResult(0, NoCommits, ""));
            if (ArgValue(args, "cursor=") is { } cursor)
            {
                Assert.Equal("next-prs", cursor);
                queries.Add(ArgValue(args, "q=")!);
                return Task.FromResult(new GhCommandResult(0, $$"""{ "data": { "bucket": {{PrBucket(2, 1, null, ("bbb2222222", "2027-01-01T05:00:00Z"))}} } }""", ""));
            }
            queries.Add(ArgValue(args, "qUpdatedPrs=")!);
            return Task.FromResult(new GhCommandResult(0, FirstAnswer(updatedPrs: PrBucket(1, 2, "next-prs",
                ("aaa1111111", "2027-01-01T04:00:00Z"), ("ccc3333333", "2027-01-03T04:00:00Z"))), ""));
        });

        var res = await new CalendarVibeService(home, null, runner, clock: clock).QueryAsync(AliceOn("2027-01-01"), CancellationToken.None);

        Assert.Equal(["bbb2222222", "aaa1111111"], res.Items.Select(i => i.Sha));
        Assert.Equal([2, 1], res.Items.Select(i => i.SourcePrNumber));
        Assert.False(res.Truncated);
        // A PR worked on that day and touched again on 01-03 only matches an open-ended lower bound.
        Assert.Equal(2, queries.Count);
        Assert.All(queries, q =>
        {
            Assert.Contains("updated:>=2027-01-01T00:00:00+08:00", q);
            Assert.Contains("created:<=2027-01-01T23:59:59+08:00", q);
        });
    }

    [Fact]
    public async Task A12_Query_LongPr_WhoseVisibleCommitsAreAllLater_IsMarkedTruncated()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 4, 4, 0, 0, TimeSpan.Zero));
        var runner = new StubGhRunner(args => Task.FromResult(new GhCommandResult(0, IsGraphQl(args)
            ? FirstAnswer(updatedPrs: PrBucket(1, 51, null, ("ccc3333333", "2027-01-03T04:00:00Z")))
            : NoCommits, "")));

        var res = await new CalendarVibeService(home, null, runner, clock: clock).QueryAsync(AliceOn("2027-01-01"), CancellationToken.None);

        Assert.Empty(res.Items);
        Assert.True(res.Truncated);
    }

    [Fact]
    public async Task A12_GhRunner_AlwaysAsksGithubCom()
    {
        if (OperatingSystem.IsWindows()) return;
        var gh = Path.Combine(home, "fake-gh");
        await File.WriteAllTextAsync(gh, "#!/bin/sh\nprintf '%s' \"$GH_HOST\"\n");
        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var res = await new ProcessGhCliRunner(() => gh).RunAsync(["--version"], TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.Equal("github.com", res.Stdout);
    }

    [Fact]
    public async Task A12_HttpRoutes_AuthGate_UrlWhitelist_And_WorkerVibeConfigPersistence()
    {
        var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero));
        var runner = new StubGhRunner(args =>
        {
            if (args.SequenceEqual(["--version"]))
                return Task.FromResult(new GhCommandResult(0, "gh version 2.96.0\n", ""));
            if (args.SequenceEqual(["auth", "status", "--json", "hosts"]))
                return Task.FromResult(new GhCommandResult(0, """{"hosts":{"github.com":[{"state":"success","active":true,"host":"github.com","login":"EanCuznaivy","scopes":"repo"}]}}""", ""));
            return Task.FromResult(new GhCommandResult(0, """{"total_count":0,"incomplete_results":false,"items":[]}""", ""));
        });
        var launcher = new RecordingBrowserLauncher();
        var vibeSvc = new CalendarVibeService(home, null, runner, launcher, clock);

        await using var health = new StorageHealth(home);
        using var rearview = new RearviewLedger(home, health);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var settings = new ShellSettings(home);
        var services = new BuiltinServices(home, health);
        await using var center = new ApplicationCenter(home, runtime, services, health, rearview) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        await center.StartAsync();
        await using var terminals = new TerminalHub([Environment.ProcessPath!]);
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0, health);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        var rail = new RailSettings(home);

        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, calendarVibe: vibeSvc);
        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(address);
            var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            var uiToken = access.Exchange(access.Issue()!)!;
            using var client = new HttpClient { BaseAddress = uri };

            HttpRequestMessage Req(HttpMethod method, string path, string? json = null, string clientHeader = "ui")
            {
                var msg = new HttpRequestMessage(method, path);
                if (clientHeader == "ui")
                {
                    msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
                    msg.Headers.Add("X-Longe-Client", "ui");
                }
                else if (clientHeader == "lg")
                {
                    msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
                    msg.Headers.Add("X-Longe-Client", "lg");
                }
                if (method == HttpMethod.Post)
                {
                    msg.Headers.Add("Origin", address.TrimEnd('/'));
                    msg.Content = new StringContent(json ?? "{}", Encoding.UTF8, "application/json");
                }
                return msg;
            }

            // 1. Non-UI requests (e.g. `lg` CLI) are strictly denied with 403; missing client header is 401.
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Req(HttpMethod.Get, "/api/calendar/vibe/status", clientHeader: "lg"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/query", "{}", clientHeader: "lg"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/open", "{}", clientHeader: "lg"))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Req(HttpMethod.Get, "/api/calendar/vibe/status", clientHeader: ""))).StatusCode);

            // 2. UI status probe works.
            var stResp = await client.SendAsync(Req(HttpMethod.Get, "/api/calendar/vibe/status"));
            Assert.Equal(HttpStatusCode.OK, stResp.StatusCode);
            using (var stDoc = JsonDocument.Parse(await stResp.Content.ReadAsStringAsync()))
            {
                Assert.True(stDoc.RootElement.GetProperty("installed").GetBoolean());
                Assert.Equal("EanCuznaivy", stDoc.RootElement.GetProperty("activeLogin").GetString());
            }

            // 3. Invalid inputs (empty {}, bad date, injection login, duplicate login across people) -> 400 BAD_INPUT, zero runner calls.
            var beforeBad = runner.Invocations.Count;
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/query", "{}"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/query", """{"date":"not-a-date"}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/query",
                """{"date":"2027-01-02","people":[{"id":"p1","name":"Bad","logins":["a;whoami"]}]}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/query",
                """{"date":"2027-01-02","people":[{"id":"p1","name":"A","logins":["yiqi"]},{"id":"p2","name":"B","logins":["Yiqi"]}]}"""))).StatusCode);
            Assert.Equal(beforeBad, runner.Invocations.Count);

            // 4. URL whitelist strictly blocks non-github / http / spoofing / userinfo URLs, allows https://github.com/...
            foreach (var badUrl in new[]
            {
                "http://github.com/xnoetic/longe/pull/386",
                "https://github.com.evil.com/xnoetic/longe",
                "https://user:pass@github.com/xnoetic/longe",
                "javascript:alert(1)",
                "file:///etc/passwd"
            })
            {
                var badResp = await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/open",
                    JsonSerializer.Serialize(new CalendarVibeOpenInput(badUrl), HostJsonContext.Strict.CalendarVibeOpenInput)));
                Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            }
            Assert.Empty(launcher.Opened);

            var okOpen = await client.SendAsync(Req(HttpMethod.Post, "/api/calendar/vibe/open",
                """{"url":"https://github.com/xnoetic/longe/pull/386"}"""));
            Assert.Equal(HttpStatusCode.OK, okOpen.StatusCode);
            Assert.Equal("https://github.com/xnoetic/longe/pull/386", Assert.Single(launcher.Opened).AbsoluteUri);

            // 5. Real bundled Calendar Worker persistence for `vibe-config.json` (getVibeConfig / saveVibeConfig).
            var byKey = services.Included.ToDictionary(
                b => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Owner)),
                b => b.Bundle, StringComparer.Ordinal);
            if (center.State().Home is { Action: "prepare", Key: { } first })
                await InstallBundleAsync(center, byKey[first]);
            foreach (var item in center.State().Bundled.Where(b => b.Prepare))
                await InstallBundleAsync(center, byKey[item.Key]);
            var calKey = center.State().Applications.Single(a => a.Id == "ai.longe.calendar").Key;

            var opened = await center.OpenAsync(calKey);
            var page = center.AttendWiring(calKey, opened.Generation, opened.Token, _ => { });
            try
            {
                async Task<JsonElement> Ask(string op, object payload) =>
                    await center.CallWorkerAsync(page, op, JsonSerializer.SerializeToElement(payload, RelaxedJson));

                var initCfg = await Ask("getVibeConfig", new { });
                var rev = initCfg.GetProperty("revision").GetInt64();
                Assert.Empty(initCfg.GetProperty("people").EnumerateArray());

                var saved = await Ask("saveVibeConfig", new
                {
                    revision = rev,
                    defaultPersonId = "p_yiqi",
                    hideMerges = true,
                    people = new object[]
                    {
                        new { id = "p_yiqi", name = "yiqi", isSelf = true, logins = new[] { "EanCuznaivy", "Yiqi" } },
                        new { id = "p_peer", name = "同事A", isSelf = false, logins = new[] { "other-dev" } }
                    }
                });
                var rev2 = saved.GetProperty("revision").GetInt64();
                Assert.True(rev2 > rev);
                Assert.True(saved.GetProperty("hideMerges").GetBoolean());
                Assert.Equal("p_yiqi", saved.GetProperty("defaultPersonId").GetString());

                // Read back and verify persistence.
                var reloaded = await Ask("getVibeConfig", new { });
                Assert.Equal(2, reloaded.GetProperty("people").GetArrayLength());

                // Stale revision rejected without overwriting.
                var stale = await Ask("saveVibeConfig", new { revision = rev, hideMerges = false, people = Array.Empty<object>() });
                Assert.Equal("STALE", stale.GetProperty("refused").GetString());

                // Duplicate login across people (case-insensitive) rejected.
                var dupLogin = await Ask("saveVibeConfig", new
                {
                    revision = rev2,
                    hideMerges = false,
                    people = new object[]
                    {
                        new { id = "p1", name = "A", isSelf = true, logins = new[] { "eanzhao" } },
                        new { id = "p2", name = "B", isSelf = false, logins = new[] { "EanZhao" } }
                    }
                });
                Assert.Equal("duplicate_login", dupLogin.GetProperty("refused").GetString());

                // Duplicate name rejected.
                var dupName = await Ask("saveVibeConfig", new
                {
                    revision = rev2,
                    hideMerges = false,
                    people = new object[]
                    {
                        new { id = "p1", name = "yiqi", isSelf = true, logins = new[] { "eanzhao" } },
                        new { id = "p2", name = "YIQI", isSelf = false, logins = new[] { "other" } }
                    }
                });
                Assert.Equal("duplicate_name", dupName.GetProperty("refused").GetString());

                // Verify R-43 export zip keeps `vibe-config.json` out of `journal.txt`.
                using var zipStream = new MemoryStream();
                await center.ExportFilesAsync(calKey, () => zipStream);
                zipStream.Position = 0;
                using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
                Assert.Contains(zip.Entries, e => e.FullName.EndsWith("vibe-config.json", StringComparison.Ordinal));
                Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith("journal.txt", StringComparison.Ordinal));

                // Under STORAGE_PAUSED, getVibeConfig still works while saveVibeConfig is refused.
                Assert.True(health.Report(new IOException("No space left on device", 28), "applications"));
                var pausedRead = await Ask("getVibeConfig", new { });
                Assert.Equal(2, pausedRead.GetProperty("people").GetArrayLength());
                var pauseErr = await Assert.ThrowsAsync<HostError>(() => Ask("saveVibeConfig", new
                {
                    revision = rev2, hideMerges = false, people = Array.Empty<object>()
                }));
                Assert.Equal("STORAGE_PAUSED", pauseErr.Code);
            }
            finally
            {
                center.LeaveWiring(page);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var decision = new Decision(preview.Key, change, bundle, preview.Seal);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
    }
}
