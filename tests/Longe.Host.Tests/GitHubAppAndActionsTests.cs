using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.AppWorker;
using Longe.Core;
using Longe.GitHub.Worker;
using Longe.Host;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Longe.Host.Tests;

// M19 #439 & #440 (R-115, R-116, D-144 Q1/Q7/Q8, A-213..A-214).
// Covers zero-network Longe.GitHub.Worker (partition isolation, Q8 private/internal/unknown body refusal,
// visibility downgrade purge, drafts persistence, 403/404 repo purge, closed-window activity@1 & pr@1),
// Host crash-safe partition erase (GITHUB_CACHE_ERASING), and Host closed 7-action write channel
// (tiered confirmation, ticket drift/headSha invalidation, serial writes, unknownOutcome persistence & reconcile).
//
// route: POST /api/github/action/execute
// route: POST /api/github/action/propose
// route: POST /api/github/action/confirm
// route: POST /api/github/action/cancel
// route: POST /api/github/action/reconcile
// route: GET /api/github/action/pending
// route: POST /api/accounts/github/draft-count
public sealed class GitHubAppAndActionsTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-ghact-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public GitHubAppAndActionsTests()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
    }

    public void Dispose()
    {
        author.Dispose();
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    // ---- #439 Zero-network Longe.GitHub.Worker tests (Q8, partition isolation, erase markers, closed-window interfaces) ----

    [Fact]
    public async Task WorkerEnforcesQ8BodyPrivacyDraftPersistenceEraseMarkersAndClosedWindowInterfaces()
    {
        var workerHome = Path.Combine(home, "worker-unit");
        var store = new GitHubCacheStore(workerHome);
        var partA = ApplicationCenter.ComputeGitHubPartitionId("prof1", "https://github.com", "cid", "1001");
        var partB = ApplicationCenter.ComputeGitHubPartitionId("prof1", "https://github.com", "cid", "2002");

        static JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

        // 1. Public repo persists body/comments/diff
        var savePub = await store.AnswerAsync(new WorkerRequest(null, "savePrCache", J(new
        {
            partitionId = partA, owner = "xnoetic", repo = "longe", kind = "pull", number = 433,
            visibility = "public", title = "Public PR", state = "open", etag = "\"e1\"",
            bodyMarkdown = "Public secretless body",
            comments = new[] { new { id = "1", author = "alice", createdAt = "2027-01-01T00:00:00Z", bodyMarkdown = "LGTM" } },
            diffSummary = new[] { new { filename = "a.cs", status = "modified", additions = 2, deletions = 1, patch = "+ok" } }
        })), CancellationToken.None);
        Assert.True(savePub.GetProperty("bodyPersisted").GetBoolean());

        var readPub = await store.AnswerAsync(new WorkerRequest(null, "getPrCache", J(new
        {
            partitionId = partA, owner = "xnoetic", repo = "longe", kind = "pull", number = 433
        })), CancellationToken.None);
        Assert.True(readPub.GetProperty("found").GetBoolean());
        Assert.Equal("Public secretless body", readPub.GetProperty("item").GetProperty("bodyMarkdown").GetString());

        // 2. Public -> Private visibility downgrade strips body/comments/diff on disk!
        var saveDowngraded = await store.AnswerAsync(new WorkerRequest(null, "savePrCache", J(new
        {
            partitionId = partA, owner = "xnoetic", repo = "longe", kind = "pull", number = 433,
            visibility = "private", title = "Now Private PR", state = "open",
            bodyMarkdown = "CONFIDENTIAL CODE MUST NOT HIT DISK",
            comments = new[] { new { id = "2", author = "bob", createdAt = "2027-01-01T00:00:00Z", bodyMarkdown = "SECRET" } },
            diffSummary = new[] { new { filename = "s.cs", status = "modified", additions = 1, deletions = 0, patch = "+secret" } }
        })), CancellationToken.None);
        Assert.False(saveDowngraded.GetProperty("bodyPersisted").GetBoolean());

        var diskFiles = Directory.GetFiles(Path.Combine(workerHome, "partitions", partA, "details"), "*.json");
        Assert.Single(diskFiles);
        var rawDisk = File.ReadAllText(diskFiles[0]);
        Assert.DoesNotContain("CONFIDENTIAL CODE MUST NOT HIT DISK", rawDisk);
        Assert.DoesNotContain("Public secretless body", rawDisk);
        Assert.Contains("Now Private PR", rawDisk);

        // 3. Unknown visibility ALSO refuses body persistence; user unsent draft STILL persists!
        var saveUnknown = await store.AnswerAsync(new WorkerRequest(null, "savePrCache", J(new
        {
            partitionId = partA, owner = "org", repo = "mystery", kind = "issues", number = 9,
            visibility = "unknown", title = "Mystery", bodyMarkdown = "SHOULD_NOT_PERSIST"
        })), CancellationToken.None);
        Assert.False(saveUnknown.GetProperty("bodyPersisted").GetBoolean());

        var saveDraft = await store.AnswerAsync(new WorkerRequest(null, "saveDraft", J(new
        {
            partitionId = partA, targetKey = "xnoetic/longe/pull/433", kind = "comment", body = "Unsent draft survives reload"
        })), CancellationToken.None);
        Assert.True(saveDraft.GetProperty("ok").GetBoolean());
        var gotDraft = await store.AnswerAsync(new WorkerRequest(null, "getDraft", J(new
        {
            partitionId = partA, targetKey = "xnoetic/longe/pull/433"
        })), CancellationToken.None);
        Assert.Equal("Unsent draft survives reload", gotDraft.GetProperty("draft").GetProperty("body").GetString());

        // 4. Activity snapshot & closed-window ai.longe.github.activity@1
        await store.AnswerAsync(new WorkerRequest(null, "saveActivitySnapshot", J(new
        {
            partitionId = partA, fetchedAt = "2027-01-02T08:00:00Z", accountLogin = "@alice",
            days = new[]
            {
                new { date = "2027-01-02", entries = new[] { new { kind = "pr", host = "github.com", repo = "xnoetic/longe", number = 433, title = "M19", visibility = "public", timestamp = "2027-01-02T07:00:00Z" } } }
            }
        })), CancellationToken.None);
        await store.AnswerAsync(new WorkerRequest(null, "saveActivitySnapshot", J(new
        {
            partitionId = partB, fetchedAt = "2027-01-02T09:00:00Z", accountLogin = "@bob",
            days = new[]
            {
                new { date = "2027-01-02", entries = new[] { new { kind = "commit", host = "github.com", repo = "xnoetic/other", title = "3 commits", visibility = "private", timestamp = "2027-01-02T08:30:00Z" } } }
            }
        })), CancellationToken.None);

        var actStatus = await store.AnswerAsync(new WorkerRequest("ai.longe.github.activity@1", "status", J(new { })), CancellationToken.None);
        Assert.True(actStatus.GetProperty("available").GetBoolean());
        Assert.Equal(2, actStatus.GetProperty("accountCount").GetInt32());

        // 5. Pending-erase marker blocks ONLY partA with GITHUB_CACHE_ERASING while partB keeps working!
        File.WriteAllText(Path.Combine(workerHome, "erase-markers", partA + ".erasing"), "erasing");
        var blockedA = await store.AnswerAsync(new WorkerRequest(null, "getInbox", J(new { partitionId = partA })), CancellationToken.None);
        Assert.Equal("GITHUB_CACHE_ERASING", blockedA.GetProperty("refused").GetString());
        var allowedB = await store.AnswerAsync(new WorkerRequest(null, "getActivitySnapshot", J(new { partitionId = partB })), CancellationToken.None);
        Assert.Equal(JsonValueKind.Null, allowedB.GetProperty("refused").ValueKind);
        Assert.Equal("@bob", allowedB.GetProperty("accountLogin").GetString());

        // 6. 403/404 purgeRepoCache removes only that repo's files
        File.Delete(Path.Combine(workerHome, "erase-markers", partA + ".erasing"));
        var purged = await store.AnswerAsync(new WorkerRequest(null, "purgeRepoCache", J(new
        {
            partitionId = partA, owner = "xnoetic", repo = "longe"
        })), CancellationToken.None);
        Assert.Equal(1, purged.GetProperty("removed").GetInt32());
    }

    // ---- #440 Host closed GitHub write action channel, Q1 tiered confirmation, drift invalidation, unknownOutcome & reconcile ----

    [Fact]
    public async Task GitHubActionChannelEnforcesTieredConfirmationHeadShaDriftSerialWritesAndUnknownOutcomeReconcile()
    {
        await using var mock = await FakeGitHubActionServer.StartAsync();
        mock.UserId = 17485381;
        mock.UserLogin = "octocat";
        mock.ActiveToken = "ghu_actions_001";
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_actions_001","refresh_token":"ghr_actions_001","expires_in":28800}""");

        var vault = new FakeVault();
        var services = new BuiltinServices(home);
        var ghBundled = services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.github");

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var devMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WellKnownAccountProviders.GitHubIssuer] = mock.Origin,
            [WellKnownAccountProviders.GitHubApiOrigin] = mock.Origin
        };

        string ghKey;
        string unknownRecordId;
        await using (var center = new ApplicationCenter(home, runtime, services)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new NoOpBrowser(),
            DevOriginMap = devMap,
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15),
            GitHubWriteMinIntervalOverride = TimeSpan.FromMilliseconds(10)
        })
        {
            await center.StartAsync();
            await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

            // Install bundled ai.longe.github + a non-github app to verify caller isolation
            var preview = center.Inspect(ghBundled.Bundle);
            var dec = new Decision(preview.Key, new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest), ghBundled.Bundle, preview.Seal);
            var trial = center.PrepareTrial(dec);
            Assert.Equal("applied", (await center.ApplyAsync(dec with { Trial = new TrialResult(trial.Stamp, true) })).Phase);
            ghKey = preview.Key;

            var otherPkg = MakeOtherApp("dev.longe.other");
            var op = center.Inspect(otherPkg);
            var od = new Decision(op.Key, new Command(Guid.NewGuid().ToString("N"), op.Action, op.Revision, op.Generation, op.Digest), otherPkg, op.Seal);
            var ot = center.PrepareTrial(od);
            Assert.Equal("applied", (await center.ApplyAsync(od with { Trial = new TrialResult(ot.Stamp, true) })).Phase);
            var otherOpen = await center.OpenAsync(op.Key);
            var ghOpen = await center.OpenAsync(ghKey);

            // Connect GitHub account via Device Flow
            var started = await center.StartAccountConnectAsync(new AccountTargetRequest(ghKey, "github"));
            Assert.Equal("completed", (await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10))).Phase);

            // 1. Non-github app calling githubAction -> DENIED with ZERO outbound writes!
            var deniedErr = await Assert.ThrowsAsync<HostError>(() => center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(op.Key, otherOpen.Generation, otherOpen.Token, "comment",
                    new GitHubActionInput("xnoetic", "longe", Number: 10, Body: "hijack"))));
            Assert.Equal("DENIED", deniedErr.Code);

            // 2. Undeclared action (e.g. mergePullRequest) -> GITHUB_ACTION_UNDECLARED with ZERO outbound writes!
            var undeclErr = await Assert.ThrowsAsync<HostError>(() => center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "mergePullRequest",
                    new GitHubActionInput("xnoetic", "longe", Number: 10))));
            Assert.Equal("GITHUB_ACTION_UNDECLARED", undeclErr.Code);
            Assert.Equal(0, mock.WriteCalls);

            // 3. Tier 1: explicit page comment & closing own Issue proceed directly!
            var commentRes = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "comment",
                    new GitHubActionInput("xnoetic", "longe", Number: 10, Body: "Looks clean")));
            Assert.Equal("settled", commentRes.Phase);
            Assert.Equal(1, mock.WriteCalls);

            mock.IssueMeta[10] = (IsPr: false, AuthorId: 17485381); // own issue
            var ownClose = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "setIssueState",
                    new GitHubActionInput("xnoetic", "longe", Number: 10, State: "closed")));
            Assert.Equal("settled", ownClose.Phase);
            Assert.Equal(2, mock.WriteCalls);

            // 4. Tier 2: closing someone else's Issue, closing a PR, submitReview, and Agent propose ALL require host confirmation!
            mock.IssueMeta[11] = (IsPr: false, AuthorId: 999999); // other's issue
            var otherClose = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "setIssueState",
                    new GitHubActionInput("xnoetic", "longe", Number: 11, State: "closed")));
            Assert.Equal("confirmation_required", otherClose.Phase);
            Assert.Equal("GITHUB_CONFIRMATION_REQUIRED", otherClose.ErrorCode);
            Assert.Equal(2, mock.WriteCalls); // zero write before confirm!

            mock.IssueMeta[12] = (IsPr: true, AuthorId: 17485381); // even own PR requires confirmation!
            var prClose = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "setIssueState",
                    new GitHubActionInput("xnoetic", "longe", Number: 12, State: "closed")));
            Assert.Equal("confirmation_required", prClose.Phase);
            Assert.Equal(2, mock.WriteCalls);

            // submitReview requires confirmation AND validates live headSha!
            mock.PullHeadSha[433] = "aaaa1111bbbb2222";
            var revReq = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "submitReview",
                    new GitHubActionInput("xnoetic", "longe", Number: 433, ReviewEvent: "APPROVE", HeadSha: "aaaa1111bbbb2222", Body: "Ship it")));
            Assert.Equal("confirmation_required", revReq.Phase);
            var revTicket = revReq.Confirmation!;

            // Simulate remote branch update (headSha drift) -> confirm MUST fail GITHUB_CONFIRMATION_INVALID with ZERO writes!
            mock.PullHeadSha[433] = "cccc3333dddd4444";
            var driftErr = await Assert.ThrowsAsync<HostError>(() => center.ConfirmGitHubActionAsync(
                new GitHubActionConfirmRequest(revTicket.TicketId, revTicket.Digest)));
            Assert.Equal("GITHUB_CONFIRMATION_INVALID", driftErr.Code);
            Assert.Equal(2, mock.WriteCalls);

            // Fresh review ticket with matching headSha -> confirm succeeds once; re-using ticket fails!
            var revReq2 = await center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "submitReview",
                    new GitHubActionInput("xnoetic", "longe", Number: 433, ReviewEvent: "APPROVE", HeadSha: "cccc3333dddd4444", Body: "Ship it v2")));
            var confirmedRev = await center.ConfirmGitHubActionAsync(
                new GitHubActionConfirmRequest(revReq2.Confirmation!.TicketId, revReq2.Confirmation.Digest));
            Assert.Equal("settled", confirmedRev.Phase);
            Assert.Equal(3, mock.WriteCalls);
            var replayErr = await Assert.ThrowsAsync<HostError>(() => center.ConfirmGitHubActionAsync(
                new GitHubActionConfirmRequest(revReq2.Confirmation.TicketId, revReq2.Confirmation.Digest)));
            Assert.Equal("GITHUB_CONFIRMATION_INVALID", replayErr.Code);
            Assert.Equal(3, mock.WriteCalls);

            // Agent write proposal (even simple comment) ALWAYS requires confirmation
            var agentTicket = center.ProposeGitHubAction(new GitHubActionProposeRequest("comment",
                new GitHubActionInput("xnoetic", "longe", Number: 433, Body: "Agent suggested comment"), "工作台审阅"));
            Assert.Equal("Pending", agentTicket.State);
            Assert.Equal(3, mock.WriteCalls);
            // Wrong digest rejected with zero write
            await Assert.ThrowsAsync<HostError>(() => center.ConfirmGitHubActionAsync(
                new GitHubActionConfirmRequest(agentTicket.TicketId, "00000000")));
            Assert.Equal(3, mock.WriteCalls);

            // 5. Upstream 502 after write -> GITHUB_WRITE_OUTCOME_UNKNOWN, ZERO auto-retry, survives restart, single read-only reconcile!
            mock.FailNextWriteWith502 = true;
            var writesBefore502 = mock.WriteCalls;
            var unkErr = await Assert.ThrowsAsync<HostError>(() => center.ExecuteGitHubPageActionAsync(
                new GitHubActionExecuteRequest(ghKey, ghOpen.Generation, ghOpen.Token, "comment",
                    new GitHubActionInput("xnoetic", "longe", Number: 433, Body: "Uncertain comment body"))));
            Assert.Equal("GITHUB_WRITE_OUTCOME_UNKNOWN", unkErr.Code);
            Assert.Equal(writesBefore502 + 1, mock.WriteCalls); // EXACTLY 1 write attempt, ZERO auto-retry!
            unknownRecordId = Assert.IsType<string>(unkErr.Detail);
        }

        // Restart Host: unknownOutcome record MUST persist and be reconcilable with a single read-only check!
        await using (var restarted = new ApplicationCenter(home, runtime, services)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new NoOpBrowser(),
            DevOriginMap = devMap
        })
        {
            await restarted.StartAsync();
            var pending = restarted.GetGitHubPendingActions();
            Assert.Contains(pending.UnknownOutcomes, u => u.RecordId == unknownRecordId && u.State == "unknownOutcome");

            // Case A: Not found on GitHub -> notFoundUncertain ("没有查到，可能仍会出现"), NEVER claims it was not sent!
            var writesBeforeRec = mock.WriteCalls;
            var recNotFound = await restarted.ReconcileGitHubActionAsync(new GitHubActionReconcileRequest(unknownRecordId));
            Assert.Equal("notFoundUncertain", recNotFound.Phase);
            Assert.Contains("没有查到，可能仍会出现", recNotFound.Message);
            Assert.Equal(writesBeforeRec, mock.WriteCalls); // ZERO write calls during reconcile!

            // Case B: Suppose comment did appear on GitHub -> next reconcile settles cleanly!
            mock.IssueComments.Add((433, 17485381, "Uncertain comment body", DateTimeOffset.UtcNow.ToString("O"), "https://github.com/xnoetic/longe/issues/433#issuecomment-777"));
            var recFound = await restarted.ReconcileGitHubActionAsync(new GitHubActionReconcileRequest(unknownRecordId));
            Assert.Equal("settled", recFound.Phase);
            Assert.Equal("https://github.com/xnoetic/longe/issues/433#issuecomment-777", recFound.HtmlUrl);
            Assert.Equal(writesBeforeRec, mock.WriteCalls);

            // R-116: Host partition erase with crash-restart simulation + pre-sign-out draft count!
            var pid = ApplicationCenter.ComputeGitHubPartitionId(restarted.ProfileId, WellKnownAccountProviders.GitHubIssuer, "unconfigured-official-longe-github-app", "17485381");
            var ghSlotDir = Path.Combine(home, "bundled-ai.longe.github-v1", "private", "partitions", pid, "drafts");
            Directory.CreateDirectory(ghSlotDir);
            File.WriteAllText(Path.Combine(ghSlotDir, "d1.json"), """{"body":"unsent"}""");
            var draftsBefore = restarted.GetGitHubDraftCount(new AccountSignOutRequest(WellKnownAccountProviders.GitHubIssuer, "unconfigured-official-longe-github-app"));
            Assert.Equal(1, draftsBefore.DraftCount);

            // Simulate crash right after writing pending-erase marker -> IsGitHubPartitionErasing stays true!
            await restarted.EraseGitHubPartitionAsync(WellKnownAccountProviders.GitHubIssuer, "unconfigured-official-longe-github-app", "17485381", simulateCrashBeforeDelete: true);
            Assert.True(restarted.IsGitHubPartitionErasing(pid));
            // Completing sweep physically removes partition & clears marker!
            await restarted.SweepPendingGitHubPartitionErasuresAsync();
            Assert.False(restarted.IsGitHubPartitionErasing(pid));
            Assert.False(Directory.Exists(Path.Combine(home, "bundled-ai.longe.github-v1", "private", "partitions", pid)));
        }
    }

    // docs/postmortems/464-github-app-review.md: what the first version of the write channel got wrong.
    [Fact]
    public async Task WriteChannelTellsARefusalFromAnUnknownOutcomeAndLeavesNothingAfterSignOut()
    {
        await using var mock = await FakeGitHubActionServer.StartAsync();
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_actions_001","refresh_token":"ghr_actions_001","expires_in":28800}""");
        var vault = new FakeVault();
        var services = new BuiltinServices(home);
        var bundled = services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.github");
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var ledger = Path.Combine(home, GitHubActionLedgerRecord.File);
        ApplicationCenter Center() => new(home, runtime, services)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new NoOpBrowser(),
            DevOriginMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WellKnownAccountProviders.GitHubIssuer] = mock.Origin,
                [WellKnownAccountProviders.GitHubApiOrigin] = mock.Origin
            },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15),
            GitHubWriteMinIntervalOverride = TimeSpan.FromMilliseconds(10)
        };

        await using (var center = Center())
        {
            await center.StartAsync();
            await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));
            var preview = center.Inspect(bundled.Bundle);
            var dec = new Decision(preview.Key, new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest), bundled.Bundle, preview.Seal);
            var trial = center.PrepareTrial(dec);
            Assert.Equal("applied", (await center.ApplyAsync(dec with { Trial = new TrialResult(trial.Stamp, true) })).Phase);
            var open = await center.OpenAsync(preview.Key);
            var started = await center.StartAccountConnectAsync(new AccountTargetRequest(preview.Key, "github"));
            Assert.Equal("completed", (await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10))).Phase);

            Task<GitHubActionResultView> Act(string action, GitHubActionInput input, CancellationToken ct = default) =>
                center.ExecuteGitHubPageActionAsync(
                    new GitHubActionExecuteRequest(preview.Key, open.Generation, open.Token, action, input), ct);
            Task<GitHubActionResultView> Comment(string body, CancellationToken ct = default) =>
                Act("comment", new GitHubActionInput("xnoetic", "longe", Number: 10, Body: body), ct);

            // An expired token: GitHub did nothing, so one refresh and one more try are safe.
            mock.WriteAnswers.Enqueue((401, null, null));
            Assert.Equal("settled", (await Comment("after refresh")).Phase);
            Assert.Equal(2, mock.WriteCalls);
            Assert.Equal("Bearer ghu_actions_002", mock.LastWriteAuthorization);

            // A renamed repository answers with a redirect and performs nothing.
            mock.WriteAnswers.Enqueue((301, "location", "https://api.github.com/repositories/1/issues/10/comments"));
            Assert.Equal("NETWORK_REDIRECT_REFUSED", (await Assert.ThrowsAsync<HostError>(() => Comment("moved"))).Code);
            Assert.Empty(center.GetGitHubPendingActions().UnknownOutcomes);

            // Cancelled before it was sent: no request, no record claiming otherwise.
            var writes = mock.WriteCalls;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Comment("never sent", cancelled.Token));
            }
            Assert.Equal(writes, mock.WriteCalls);
            Assert.Empty(center.GetGitHubPendingActions().UnknownOutcomes);

            // Inputs that would change another address, or that the action does not use, are refused before any request.
            foreach (var label in new[] { ".", ".." })
                Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
                    Act("removeLabel", new GitHubActionInput("xnoetic", "longe", Number: 10, Label: label)))).Code);
            Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
                Act("comment", new GitHubActionInput("xnoetic", "longe", Number: 10, Body: "x", State: "closed")))).Code);
            Assert.Equal(writes, mock.WriteCalls);

            // The owner confirms the whole text, not a shortened one.
            var whole = new string('长', 2000) + "结尾";
            var review = await Act("submitReview", new GitHubActionInput("xnoetic", "longe", Number: 433,
                ReviewEvent: "COMMENT", HeadSha: "aaaa1111bbbb2222", Body: whole));
            Assert.Equal(whole, review.Confirmation!.Input.Body);

            // An unknown outcome keeps a short preview for the owner to recognise, never the whole text.
            mock.FailNextWriteWith502 = true;
            Assert.Equal("GITHUB_WRITE_OUTCOME_UNKNOWN", (await Assert.ThrowsAsync<HostError>(() => Comment(whole))).Code);
            Assert.DoesNotContain("结尾", string.Concat(
                center.GetGitHubPendingActions().UnknownOutcomes.Select(u => u.BodyPreview)));
            Assert.DoesNotContain("结尾", System.Text.RegularExpressions.Regex.Unescape(File.ReadAllText(ledger)));

            // Told to wait for a minute: refused now and not sent later behind the owner's back.
            mock.WriteAnswers.Enqueue((429, "retry-after", "60"));
            Assert.Equal("NETWORK_RATE_LIMITED", (await Assert.ThrowsAsync<HostError>(() => Comment("limited"))).Code);
            writes = mock.WriteCalls;
            Assert.Equal("NETWORK_RATE_LIMITED", (await Assert.ThrowsAsync<HostError>(() => Comment("still limited"))).Code);
            Assert.Equal(writes, mock.WriteCalls);

            // Sign-out takes tickets, write records and the cached partition with it.
            var account = (Issuer: WellKnownAccountProviders.GitHubIssuer, ClientId: "unconfigured-official-longe-github-app");
            await center.SignOutAccountAsync(new AccountSignOutRequest(account.Issuer, account.ClientId));
            var left = center.GetGitHubPendingActions();
            Assert.Empty(left.Tickets);
            Assert.Empty(left.UnknownOutcomes);
            Assert.DoesNotContain("17485381", File.ReadAllText(ledger));
            Assert.False(center.IsGitHubPartitionErasing(
                ApplicationCenter.ComputeGitHubPartitionId(center.ProfileId, account.Issuer, account.ClientId, "17485381")));
        }

        // A damaged record file is set aside; it neither stops the Host nor is overwritten.
        File.WriteAllText(ledger, "{ not json");
        await using (var restarted = Center())
        {
            await restarted.StartAsync();
            Assert.Empty(restarted.GetGitHubPendingActions().UnknownOutcomes);
            Assert.Contains(Directory.GetFiles(home), f => Path.GetFileName(f).StartsWith(GitHubActionLedgerRecord.File + ".", StringComparison.Ordinal));
        }
    }

    private SignedBundle MakeOtherApp(string packageId)
    {
        var manifest = new ApplicationManifest(packageId, "Other", "1.0.0", "bundle", "index.html", ">=1.0.0 <2.0.0", ["data.read"]);
        var json = JsonSerializer.Serialize(manifest, DevelopmentProfile.Json);
        var files = new Dictionary<string, byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(json),
            ["index.html"] = Encoding.UTF8.GetBytes("<!doctype html><html><body>other</body></html>")
        };
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var sig = author.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(json, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(bytes));
    }

    private sealed class NoOpBrowser : ISystemBrowserLauncher
    {
        public Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeVault
    {
        private readonly ConcurrentDictionary<string, byte[]> store = new(StringComparer.Ordinal);
        public IAccountSecretEntry Open(string name) => new Entry(this, name);
        private sealed class Entry(FakeVault owner, string name) : IAccountSecretEntry
        {
            public bool Available => true;
            public void Save(byte[] value) => owner.store[name] = value.ToArray();
            public byte[]? TryResolve() => owner.store.TryGetValue(name, out var v) ? v.ToArray() : null;
            public void Clear() => owner.store.TryRemove(name, out _);
        }
    }

    private sealed class FakeGitHubActionServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        public string Origin { get; }
        public long UserId { get; set; } = 17485381;
        public string UserLogin { get; set; } = "octocat";
        public string ActiveToken { get; set; } = "ghu_actions_001";
        public int WriteCalls;
        public bool FailNextWriteWith502 { get; set; }
        public ConcurrentQueue<(int Status, string? Header, string? Value)> WriteAnswers { get; } = new();
        public string? LastWriteAuthorization { get; private set; }
        public ConcurrentDictionary<int, (bool IsPr, long AuthorId)> IssueMeta { get; } = new();
        public ConcurrentDictionary<int, string> PullHeadSha { get; } = new();
        public ConcurrentBag<(int Number, long AuthorId, string Body, string CreatedAt, string Url)> IssueComments { get; } = [];
        private readonly ConcurrentQueue<(int Status, string Body)> devicePolls = new();

        private FakeGitHubActionServer(WebApplication app, string origin) { this.app = app; Origin = origin; }
        public void EnqueueDevicePoll(int status, string body) => devicePolls.Enqueue((status, body));

        public static async Task<FakeGitHubActionServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeGitHubActionServer? srv = null;

            app.MapPost("/login/device/code", async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    device_code = "dc_act_001",
                    user_code = "ACTN-1234",
                    verification_uri = "https://github.com/login/device",
                    expires_in = 900,
                    interval = 5
                }));
            });

            app.MapPost("/login/oauth/access_token", async ctx =>
            {
                var form = await ctx.Request.ReadFormAsync();
                ctx.Response.ContentType = "application/json";
                if (form["grant_type"] == "refresh_token")
                {
                    await ctx.Response.WriteAsync("""{"access_token":"ghu_actions_002","refresh_token":"ghr_actions_002","expires_in":28800}""");
                    return;
                }
                if (srv!.devicePolls.TryDequeue(out var poll))
                {
                    ctx.Response.StatusCode = poll.Status;
                    await ctx.Response.WriteAsync(poll.Body);
                    return;
                }
                await ctx.Response.WriteAsync("""{"error":"authorization_pending"}""");
            });

            app.MapGet("/user", async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($"{{\"id\":{srv!.UserId},\"login\":\"{srv.UserLogin}\"}}");
            });

            app.MapGet("/repos/{owner}/{repo}/issues/{number:int}", async (HttpContext ctx, string owner, string repo, int number) =>
            {
                var meta = srv!.IssueMeta.GetValueOrDefault(number, (IsPr: false, AuthorId: srv.UserId));
                ctx.Response.ContentType = "application/json";
                var prField = meta.IsPr ? ",\"pull_request\":{\"url\":\"https://api.github.com/pr\"}" : "";
                await ctx.Response.WriteAsync($"{{\"id\":{number},\"state\":\"open\",\"user\":{{\"id\":{meta.AuthorId},\"login\":\"user\"}}{prField}}}");
            });

            app.MapGet("/repos/{owner}/{repo}/pulls/{number:int}", async (HttpContext ctx, string owner, string repo, int number) =>
            {
                var sha = srv!.PullHeadSha.GetValueOrDefault(number, "aaaa1111bbbb2222");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($"{{\"id\":{number},\"number\":{number},\"head\":{{\"sha\":\"{sha}\"}}}}");
            });

            app.MapGet("/repos/{owner}/{repo}/issues/{number:int}/comments", async (HttpContext ctx, string owner, string repo, int number) =>
            {
                var list = srv!.IssueComments.Where(c => c.Number == number).Select(c => new
                {
                    id = 777,
                    body = c.Body,
                    created_at = c.CreatedAt,
                    html_url = c.Url,
                    user = new { id = c.AuthorId, login = srv.UserLogin }
                }).ToArray();
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(list));
            });

            async Task HandleWrite(HttpContext ctx, string url)
            {
                Interlocked.Increment(ref srv!.WriteCalls);
                srv.LastWriteAuthorization = ctx.Request.Headers.Authorization;
                if (srv.WriteAnswers.TryDequeue(out var answer))
                {
                    ctx.Response.StatusCode = answer.Status;
                    if (answer.Header != null) ctx.Response.Headers[answer.Header] = answer.Value;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("{}");
                    return;
                }
                if (srv.FailNextWriteWith502)
                {
                    srv.FailNextWriteWith502 = false;
                    ctx.Response.StatusCode = 502;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"message":"bad gateway"}""");
                    return;
                }
                ctx.Response.StatusCode = 201;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { id = 1001, html_url = url }));
            }

            app.MapPost("/repos/{owner}/{repo}/issues/{number:int}/comments", (HttpContext ctx, string owner, string repo, int number) =>
                HandleWrite(ctx, $"https://github.com/{owner}/{repo}/issues/{number}#issuecomment-1001"));
            app.MapPatch("/repos/{owner}/{repo}/issues/{number:int}", (HttpContext ctx, string owner, string repo, int number) =>
                HandleWrite(ctx, $"https://github.com/{owner}/{repo}/issues/{number}"));
            app.MapPost("/repos/{owner}/{repo}/pulls/{number:int}/reviews", (HttpContext ctx, string owner, string repo, int number) =>
                HandleWrite(ctx, $"https://github.com/{owner}/{repo}/pull/{number}#pullrequestreview-1001"));

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            srv = new FakeGitHubActionServer(app, addr.TrimEnd('/'));
            return srv;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
