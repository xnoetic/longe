using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M19 #440 (R-114, D-144 Q1, A-209).
// Host-owned closed GitHub write action channel (`comment`, `reviewComment`, `createIssue`,
// `setIssueState`, `addLabels`, `removeLabel`, `submitReview`), tiered host confirmation,
// single-use bound confirmation tickets, serial rate-throttled writes (>=1s & Retry-After),
// persistent in-flight `unknownOutcome` tracking (zero auto-retry), and single read-only reconciliation.

public sealed record GitHubActionInput(
    string Owner,
    string Repo,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Number = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Body = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Labels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewEvent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HeadSha = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Line = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Side = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReplyToCommentId = null);

public sealed record GitHubActionExecuteRequest(
    string Key,
    long Generation,
    string Token,
    string Action,
    GitHubActionInput Input,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TicketId = null);

public sealed record GitHubActionProposeRequest(
    string Action,
    GitHubActionInput Input,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceLabel = null);

public sealed record GitHubActionConfirmRequest(
    string TicketId,
    string ExpectedDigest);

public sealed record GitHubActionCancelRequest(string TicketId);

public sealed record GitHubActionReconcileRequest(string RecordId);

public sealed record GitHubActionTicketView(
    string TicketId,
    string State,
    string Caller,
    string Action,
    string Owner,
    string Repo,
    int? Number,
    string TargetLabel,
    string AccountSubject,
    string AccountDisplayName,
    string Digest,
    string? HeadSha,
    string? SummaryText,
    string? BodyPreview,
    string CreatedAt);

public sealed record GitHubActionResultView(
    string Phase,
    string Action,
    string TargetLabel,
    string? RecordId = null,
    string? TicketId = null,
    GitHubActionTicketView? Confirmation = null,
    string? HtmlUrl = null,
    long? RemoteId = null,
    string? ErrorCode = null,
    string? Message = null);

public sealed record GitHubActionRecordView(
    string RecordId,
    string State,
    string Action,
    string Owner,
    string Repo,
    int? Number,
    string AccountSubject,
    string AccountDisplayName,
    string Digest,
    string? HeadSha,
    string? BodyPreview,
    string CreatedAt,
    string? SettledUrl = null,
    string? Note = null);

public sealed record GitHubActionPendingView(
    GitHubActionTicketView[] Tickets,
    GitHubActionRecordView[] UnknownOutcomes);

public sealed record PersistedGitHubActionRecord(
    string RecordId,
    string State,
    string Action,
    string Issuer,
    string ClientId,
    string ApiOrigin,
    string AccountSubject,
    string AccountDisplayName,
    string Owner,
    string Repo,
    int? Number,
    string Digest,
    string? HeadSha,
    string? BodyText,
    string? TitleText,
    string? StateTarget,
    string? ReviewEvent,
    string[]? Labels,
    string? Label,
    string CreatedAt,
    string? SettledUrl = null,
    string? Note = null);

public sealed record GitHubActionLedgerRecord(int Schema, PersistedGitHubActionRecord[] Records)
{
    public const string File = "github-actions-v1.json";
    public static readonly GitHubActionLedgerRecord Empty = new(1, []);
}

public sealed partial class ApplicationCenter
{
    public static readonly TimeSpan DefaultGitHubWriteMinInterval = TimeSpan.FromSeconds(1);

    private readonly Lock githubActionGate = new();
    private readonly SemaphoreSlim githubWriteQueueGate = new(1, 1);
    private readonly Dictionary<string, ActiveGitHubTicket> githubTickets = new(StringComparer.Ordinal);
    private List<PersistedGitHubActionRecord> githubActionLedger = [];
    private DateTimeOffset lastGitHubWriteSentUtc = DateTimeOffset.MinValue;
    private DateTimeOffset githubRetryAfterUtc = DateTimeOffset.MinValue;

    /// <summary>Test-only override for minimum delay between serial GitHub writes (default 1s per R-114).</summary>
    internal TimeSpan? GitHubWriteMinIntervalOverride { get; init; }

    private sealed class ActiveGitHubTicket(
        string ticketId,
        GitHubActionCaller caller,
        string appIdentity,
        string action,
        GitHubActionKind kind,
        GitHubActionInput input,
        string issuer,
        string clientId,
        string apiOrigin,
        string accountSubject,
        string accountDisplayName,
        string digest,
        string? headSha,
        string summaryText,
        DateTimeOffset createdAt)
    {
        public string TicketId { get; } = ticketId;
        public GitHubActionCaller Caller { get; } = caller;
        public string AppIdentity { get; } = appIdentity;
        public string Action { get; } = action;
        public GitHubActionKind Kind { get; } = kind;
        public GitHubActionInput Input { get; } = input;
        public string Issuer { get; } = issuer;
        public string ClientId { get; } = clientId;
        public string ApiOrigin { get; } = apiOrigin;
        public string AccountSubject { get; } = accountSubject;
        public string AccountDisplayName { get; } = accountDisplayName;
        public string Digest { get; } = digest;
        public string? HeadSha { get; } = headSha;
        public string SummaryText { get; } = summaryText;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public GitHubActionTicketState State { get; set; } = GitHubActionTicketState.Pending;

        public string TargetLabel => Input.Number is { } n ? $"{Input.Owner}/{Input.Repo}#{n}" : $"{Input.Owner}/{Input.Repo}";

        public GitHubActionTicketView View() => new(
            TicketId, State.ToString(), Caller.ToString(), Action,
            Input.Owner, Input.Repo, Input.Number, TargetLabel,
            AccountSubject, AccountDisplayName, Digest, HeadSha,
            SummaryText, TruncateText(Input.Body ?? Input.Title, 400), CreatedAt.ToString("O"));
    }

    private void LoadGitHubActionLedger()
    {
        var path = Path.Combine(home, GitHubActionLedgerRecord.File);
        if (!File.Exists(path)) return;
        try
        {
            var loaded = DevelopmentProfile.Load<GitHubActionLedgerRecord>(home, GitHubActionLedgerRecord.File, 1024 * 1024);
            lock (githubActionGate)
            {
                // Any record left inFlight across Host restart deterministically becomes unknownOutcome (R-114).
                githubActionLedger = (loaded.Records ?? [])
                    .Select(r => r.State == "inFlight" ? r with { State = "unknownOutcome" } : r)
                    .ToList();
                SaveGitHubActionLedgerLocked();
            }
        }
        catch { }
    }

    private void SaveGitHubActionLedgerLocked()
    {
        var trimmed = githubActionLedger.Count > 128
            ? githubActionLedger.Skip(githubActionLedger.Count - 128).ToArray()
            : githubActionLedger.ToArray();
        DevelopmentProfile.Store(home, GitHubActionLedgerRecord.File, new GitHubActionLedgerRecord(1, trimmed));
    }

    /// <summary>R-114. Lists pending confirmation tickets and unresolved unknownOutcome records for trusted UI.</summary>
    public GitHubActionPendingView GetGitHubPendingActions()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        lock (githubActionGate)
        {
            var tickets = githubTickets.Values
                .Where(t => t.State == GitHubActionTicketState.Pending)
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => t.View())
                .ToArray();
            var unknowns = githubActionLedger
                .Where(r => r.State is "unknownOutcome" or "notFoundUncertain")
                .OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal)
                .Select(r => new GitHubActionRecordView(
                    r.RecordId, r.State, r.Action, r.Owner, r.Repo, r.Number,
                    r.AccountSubject, r.AccountDisplayName, r.Digest, r.HeadSha,
                    TruncateText(r.BodyText ?? r.TitleText, 240), r.CreatedAt, r.SettledUrl, r.Note))
                .ToArray();
            return new GitHubActionPendingView(tickets, unknowns);
        }
    }

    /// <summary>R-114. Executes a GitHub write action requested directly by the active ai.longe.github page.
    /// Applies D-144 Q1 tiered confirmation: low-impact explicit clicks proceed directly;
    /// closing another user's Issue, closing/reopening any PR, and ALL submitReview actions return
    /// a pending host confirmation ticket (GITHUB_CONFIRMATION_REQUIRED) with zero outbound write.</summary>
    public async Task<GitHubActionResultView> ExecuteGitHubPageActionAsync(
        GitHubActionExecuteRequest req, CancellationToken ct = default)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (req == null || !IsKey(req.Key) || string.IsNullOrEmpty(req.Action) || req.Input == null)
            throw new HostError("BAD_INPUT", 400);

        // 1. Verify active lease AND enforce strict ai.longe.github caller identity!
        var slot = Resolve(req.Key);
        var appId = slot.Label.Identity.Split('@')[0];
        if (!string.Equals(appId, WellKnownAccountProviders.OfficialGitHubPackageId, StringComparison.Ordinal))
            throw new HostError("DENIED", 403);

        var state = slot.Service.State();
        var lease = CurrentLease(req.Key, slot, state);
        var tokenOk = lease != null && req.Token is { Length: 64 } &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(lease.Token), Encoding.ASCII.GetBytes(req.Token));
        if (lease == null || state.State != "active" || state.Pending != null ||
            lease.Info.Generation != req.Generation || state.Generation != req.Generation)
            throw new HostError("NETWORK_CANCELLED", 409);
        if (!tokenOk) throw new HostError("DENIED", 403);

        // 2. Parse & validate closed 7-action table + arguments (zero custom paths/fields!).
        var kind = ParseAndValidateGitHubAction(req.Action, req.Input);
        var (master, triple, provider) = RequireActiveGitHubMasterForApp(req.Key, slot.Label.Identity, lease);
        var digest = ComputeGitHubActionDigest(req.Action, req.Input);

        // 3. Determine whether D-144 Q1 requires host confirmation.
        var isPullRequest = false;
        var isSelfAuthoredIssue = false;
        if (kind == GitHubActionKind.SetIssueState)
        {
            var meta = await FetchGitHubIssueMetaAsync(provider, triple, req.Input.Owner, req.Input.Repo, req.Input.Number!.Value, ct)
                .ConfigureAwait(false);
            isPullRequest = meta.IsPullRequest;
            isSelfAuthoredIssue = !meta.IsPullRequest && string.Equals(meta.AuthorId, master.Subject, StringComparison.Ordinal);
        }

        var needsConfirm = GitHubAppPolicy.ActionRequiresHostConfirm(
            GitHubActionCaller.GitHubAppPage, kind, isSelfAuthoredIssue, isPullRequest);

        if (needsConfirm)
        {
            var summary = DescribeGitHubAction(req.Action, req.Input, isPullRequest, isSelfAuthoredIssue, master.DisplayName ?? master.Subject!);
            var ticket = CreatePendingTicket(
                GitHubActionCaller.GitHubAppPage, slot.Label.Identity, req.Action, kind, req.Input,
                master.Issuer, master.ClientId, provider.ApiOrigin, master.Subject!, master.DisplayName ?? master.Subject!,
                digest, req.Input.HeadSha, summary);
            return new GitHubActionResultView(
                Phase: "confirmation_required",
                Action: req.Action,
                TargetLabel: ticket.TargetLabel,
                TicketId: ticket.TicketId,
                Confirmation: ticket.View(),
                ErrorCode: "GITHUB_CONFIRMATION_REQUIRED",
                Message: "该操作影响他人或涉及审查提交，请在宿主确认弹窗中核对后确认。");
        }

        // Direct execution for allowed Tier-1 explicit app page clicks.
        return await DispatchSerialGitHubWriteAsync(
            provider, triple, master, req.Action, kind, req.Input, digest, req.Input.HeadSha, ct)
            .ConfigureAwait(false);
    }

    /// <summary>R-114, D-144 Q1. Creates a mandatory host-confirmation ticket for an Agent or Workbench write proposal.
    /// NEVER dispatches directly.</summary>
    public GitHubActionTicketView ProposeGitHubAction(GitHubActionProposeRequest req)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (req == null || string.IsNullOrEmpty(req.Action) || req.Input == null)
            throw new HostError("BAD_INPUT", 400);

        var kind = ParseAndValidateGitHubAction(req.Action, req.Input);
        var (master, _, provider) = RequireActiveGitHubMasterAny();
        var digest = ComputeGitHubActionDigest(req.Action, req.Input);
        var prefix = string.IsNullOrWhiteSpace(req.SourceLabel) ? "Agent 提议" : req.SourceLabel!.Trim();
        var summary = $"{prefix}：{DescribeGitHubAction(req.Action, req.Input, isPullRequest: false, isSelfAuthoredIssue: false, master.DisplayName ?? master.Subject!)}";
        var ticket = CreatePendingTicket(
            GitHubActionCaller.AgentPropose, WellKnownAccountProviders.OfficialGitHubPackageId,
            req.Action, kind, req.Input, master.Issuer, master.ClientId, provider.ApiOrigin,
            master.Subject!, master.DisplayName ?? master.Subject!, digest, req.Input.HeadSha, summary);
        return ticket.View();
    }

    /// <summary>R-114. Trusted UI only. Confirms a pending ticket, checks account/digest/PR headSha drift,
    /// atomically consumes the ticket once, and executes the serial write.</summary>
    public async Task<GitHubActionResultView> ConfirmGitHubActionAsync(
        GitHubActionConfirmRequest req, CancellationToken ct = default)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (req == null || string.IsNullOrEmpty(req.TicketId) || string.IsNullOrEmpty(req.ExpectedDigest))
            throw new HostError("BAD_INPUT", 400);

        ActiveGitHubTicket ticket;
        lock (githubActionGate)
        {
            if (!githubTickets.TryGetValue(req.TicketId, out ticket!))
                throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
            if (ticket.State != GitHubActionTicketState.Pending)
                throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
            if (!string.Equals(ticket.Digest, req.ExpectedDigest, StringComparison.Ordinal))
            {
                ticket.State = GitHubActionTicketState.Invalidated;
                throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
            }
            // Atomically reserve single-use consumption BEFORE any network call!
            ticket.State = GitHubActionTicketState.Consumed;
        }

        // Re-verify active GitHub account matches ticket's bound subject (account switch invalidates ticket!).
        PersistedAccountMaster master;
        AccountTriple triple;
        WellKnownAccountProvider provider;
        try
        {
            (master, triple, provider) = RequireActiveGitHubMasterAny(ticket.Issuer, ticket.ClientId);
        }
        catch (HostError)
        {
            lock (githubActionGate) ticket.State = GitHubActionTicketState.Invalidated;
            throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
        }

        if (!string.Equals(master.Subject, ticket.AccountSubject, StringComparison.Ordinal))
        {
            lock (githubActionGate) ticket.State = GitHubActionTicketState.Invalidated;
            throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
        }

        // R-114: For submitReview, verify live PR head.sha has NOT drifted since confirmation opened!
        if (ticket.Kind == GitHubActionKind.SubmitReview)
        {
            var liveHeadSha = await FetchGitHubPullHeadShaAsync(
                provider, triple, ticket.Input.Owner, ticket.Input.Repo, ticket.Input.Number!.Value, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(liveHeadSha) ||
                !string.Equals(liveHeadSha, ticket.HeadSha, StringComparison.Ordinal))
            {
                lock (githubActionGate) ticket.State = GitHubActionTicketState.Invalidated;
                throw new HostError("GITHUB_CONFIRMATION_INVALID", 409);
            }
        }

        return await DispatchSerialGitHubWriteAsync(
            provider, triple, master, ticket.Action, ticket.Kind, ticket.Input, ticket.Digest, ticket.HeadSha, ct)
            .ConfigureAwait(false);
    }

    /// <summary>R-114. Trusted UI cancels a pending confirmation ticket (zero outbound calls).</summary>
    public GitHubActionTicketView CancelGitHubAction(GitHubActionCancelRequest req)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (req == null || string.IsNullOrEmpty(req.TicketId)) throw new HostError("BAD_INPUT", 400);
        lock (githubActionGate)
        {
            if (!githubTickets.TryGetValue(req.TicketId, out var ticket))
                throw new HostError("BAD_INPUT", 404);
            if (ticket.State == GitHubActionTicketState.Pending)
                ticket.State = GitHubActionTicketState.Invalidated;
            return ticket.View();
        }
    }

    /// <summary>R-114. Performs EXACTLY ONE read-only query using the original sending account to check whether
    /// an unknownOutcome write landed on GitHub. If not found, marks notFoundUncertain and NEVER claims it was not sent.</summary>
    public async Task<GitHubActionResultView> ReconcileGitHubActionAsync(
        GitHubActionReconcileRequest req, CancellationToken ct = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (req == null || string.IsNullOrEmpty(req.RecordId)) throw new HostError("BAD_INPUT", 400);

        PersistedGitHubActionRecord rec;
        lock (githubActionGate)
        {
            rec = githubActionLedger.FirstOrDefault(r => string.Equals(r.RecordId, req.RecordId, StringComparison.Ordinal))
                ?? throw new HostError("BAD_INPUT", 404);
        }

        var (master, triple, provider) = RequireActiveGitHubMasterAny(rec.Issuer, rec.ClientId);
        if (!string.Equals(master.Subject, rec.AccountSubject, StringComparison.Ordinal))
            throw new HostError("DENIED", 403);

        var (matched, htmlUrl, remoteId) = await CheckRemoteActionOutcomeOnceAsync(provider, triple, rec, ct)
            .ConfigureAwait(false);

        var target = rec.Number is { } n ? $"{rec.Owner}/{rec.Repo}#{n}" : $"{rec.Owner}/{rec.Repo}";
        lock (githubActionGate)
        {
            var idx = githubActionLedger.FindIndex(r => r.RecordId == rec.RecordId);
            if (idx >= 0)
            {
                githubActionLedger[idx] = matched
                    ? rec with { State = "settled", SettledUrl = htmlUrl, Note = "已在 GitHub 核对到该操作结果。" }
                    : rec with { State = "notFoundUncertain", Note = "没有查到，可能仍会出现；请勿盲目重复提交，由你决定是否重发。" };
                SaveGitHubActionLedgerLocked();
            }
        }

        return matched
            ? new GitHubActionResultView("settled", rec.Action, target, rec.RecordId, HtmlUrl: htmlUrl, RemoteId: remoteId,
                Message: "已在 GitHub 核对到该条记录，可以安全清除本地草稿。")
            : new GitHubActionResultView("notFoundUncertain", rec.Action, target, rec.RecordId,
                ErrorCode: "GITHUB_WRITE_OUTCOME_UNKNOWN",
                Message: "没有查到，可能仍会出现；草稿已为你保留，请确认后再决定是否重发。");
    }

    // ---- Internal Write Dispatch & Read-Only Verification ----

    private async Task<GitHubActionResultView> DispatchSerialGitHubWriteAsync(
        WellKnownAccountProvider provider,
        AccountTriple triple,
        PersistedAccountMaster master,
        string action,
        GitHubActionKind kind,
        GitHubActionInput input,
        string digest,
        string? headSha,
        CancellationToken ct)
    {
        var recordId = Guid.NewGuid().ToString("N");
        var now = NetworkClock.GetUtcNow();
        var targetLabel = input.Number is { } n ? $"{input.Owner}/{input.Repo}#{n}" : $"{input.Owner}/{input.Repo}";

        // R-114: Persist inFlight/unknownOutcome record BEFORE sending the HTTP write request!
        var persisted = new PersistedGitHubActionRecord(
            recordId, "inFlight", action, master.Issuer, master.ClientId, provider.ApiOrigin,
            master.Subject!, master.DisplayName ?? master.Subject!,
            input.Owner, input.Repo, input.Number, digest, headSha,
            input.Body, input.Title, input.State, input.ReviewEvent, input.Labels, input.Label,
            now.ToString("O"));
        lock (githubActionGate)
        {
            githubActionLedger.Add(persisted);
            SaveGitHubActionLedgerLocked();
        }

        await githubWriteQueueGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Serial throttle: >= 1s between writes + respect upstream Retry-After!
            var minGap = GitHubWriteMinIntervalOverride ?? DefaultGitHubWriteMinInterval;
            var current = NetworkClock.GetUtcNow();
            var earliest = lastGitHubWriteSentUtc + minGap;
            if (githubRetryAfterUtc > earliest) earliest = githubRetryAfterUtc;
            var delay = earliest - current;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct).ConfigureAwait(false);

            var exchange = TokenExchange();
            var acquired = await exchange.AcquireAccessTokenAsync(
                triple, WellKnownAccountProviders.OfficialGitHubPackageId, "github",
                provider.ApiOrigin, [], forceRefresh: false, ct).ConfigureAwait(false);
            if (acquired.AccessToken == null)
            {
                if (acquired.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(triple);
                UpdateActionRecordState(recordId, "failed", null, acquired.ErrorCode);
                throw new HostError(acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED",
                    StatusForNetworkError(acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED"));
            }

            var (httpMethod, path, jsonPayload) = BuildGitHubWritePayload(kind, input);
            var bodyBytes = jsonPayload != null ? Encoding.UTF8.GetBytes(jsonPayload) : null;
            var dest = new NetworkDestination("github-action", provider.ApiOrigin, [path], [httpMethod]);
            var client = new AppNetworkClient(NetworkEgressPolicy, NetworkEgressNetwork, ResolveDevTransportOrigin);

            lastGitHubWriteSentUtc = NetworkClock.GetUtcNow();
            AppNetworkSendResult sent;
            try
            {
                sent = await client.SendAsync(
                    dest, path, "", httpMethod, bodyBytes, bodyBytes != null ? "application/json" : null,
                    NetworkCaps, NetworkTimeout, ct,
                    authorizationBearer: acquired.AccessToken,
                    echoGuard: (body, rawHeaders) => exchange.ContainsMasterOrAccessEcho(triple, acquired.AccessToken, body, rawHeaders),
                    isGitHubApiDestination: true).ConfigureAwait(false);
            }
            catch (AppNetworkTransportException)
            {
                // Network drop / timeout / connection reset after write attempt -> UNKNOWN OUTCOME (NEVER auto-retry!)
                UpdateActionRecordState(recordId, "unknownOutcome", null, "请求发出后网络异常或超时，结果不明。");
                throw new HostError("GITHUB_WRITE_OUTCOME_UNKNOWN", 502, recordId);
            }
            catch (OperationCanceledException)
            {
                UpdateActionRecordState(recordId, "unknownOutcome", null, "请求在途中被中断，结果不明。");
                throw new HostError("GITHUB_WRITE_OUTCOME_UNKNOWN", 502, recordId);
            }

            if (sent.Response.Headers.TryGetValue("retry-after", out var retryAfterStr) &&
                int.TryParse(retryAfterStr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var retrySecs) &&
                retrySecs > 0)
            {
                githubRetryAfterUtc = NetworkClock.GetUtcNow().AddSeconds(Math.Min(retrySecs, 120));
            }

            var status = sent.Response.Status;
            if (status >= 500)
            {
                // 5xx -> server may still have committed the write; NEVER auto-retry!
                UpdateActionRecordState(recordId, "unknownOutcome", null, $"远端返回 HTTP {status}，结果不明。");
                throw new HostError("GITHUB_WRITE_OUTCOME_UNKNOWN", 502, recordId);
            }
            if (status >= 400)
            {
                // Explicit 4xx refusal -> did not land; mark failed so user can fix and retry.
                UpdateActionRecordState(recordId, "failed", null, $"远端拒绝 HTTP {status}");
                throw new HostError(status == 401 ? "ACCOUNT_SIGNIN_REQUIRED" : "BAD_INPUT", status);
            }

            string? htmlUrl = null;
            long? remoteId = null;
            if (!string.IsNullOrWhiteSpace(sent.Response.Body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(sent.Response.Body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String)
                            htmlUrl = u.GetString();
                        if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var idVal))
                            remoteId = idVal;
                    }
                }
                catch (JsonException)
                {
                    UpdateActionRecordState(recordId, "unknownOutcome", null, "远端答复不完整，结果不明。");
                    throw new HostError("GITHUB_WRITE_OUTCOME_UNKNOWN", 502, recordId);
                }
            }

            UpdateActionRecordState(recordId, "settled", htmlUrl, "已成功提交到 GitHub。");
            return new GitHubActionResultView("settled", action, targetLabel, recordId, HtmlUrl: htmlUrl, RemoteId: remoteId,
                Message: "已提交到 GitHub。");
        }
        finally
        {
            githubWriteQueueGate.Release();
        }
    }

    private void UpdateActionRecordState(string recordId, string state, string? url, string? note)
    {
        lock (githubActionGate)
        {
            var idx = githubActionLedger.FindIndex(r => r.RecordId == recordId);
            if (idx >= 0)
            {
                githubActionLedger[idx] = githubActionLedger[idx] with
                {
                    State = state,
                    SettledUrl = url ?? githubActionLedger[idx].SettledUrl,
                    Note = note
                };
                SaveGitHubActionLedgerLocked();
            }
        }
    }

    private async Task<(bool IsPullRequest, string? AuthorId)> FetchGitHubIssueMetaAsync(
        WellKnownAccountProvider provider, AccountTriple triple, string owner, string repo, int number, CancellationToken ct)
    {
        var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{owner}/{repo}/issues/{number}", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var isPr = root.TryGetProperty("pull_request", out _);
        string? authorId = null;
        if (root.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object &&
            userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var numId))
            authorId = numId.ToString(CultureInfo.InvariantCulture);
        return (isPr, authorId);
    }

    private async Task<string?> FetchGitHubPullHeadShaAsync(
        WellKnownAccountProvider provider, AccountTriple triple, string owner, string repo, int number, CancellationToken ct)
    {
        var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{owner}/{repo}/pulls/{number}", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("head", out var headEl) && headEl.ValueKind == JsonValueKind.Object &&
            headEl.TryGetProperty("sha", out var shaEl) && shaEl.ValueKind == JsonValueKind.String)
            return shaEl.GetString();
        return null;
    }

    private async Task<(bool Matched, string? HtmlUrl, long? RemoteId)> CheckRemoteActionOutcomeOnceAsync(
        WellKnownAccountProvider provider, AccountTriple triple, PersistedGitHubActionRecord rec, CancellationToken ct)
    {
        var createdAt = DateTimeOffset.TryParse(rec.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.AddMinutes(-2) : DateTimeOffset.MinValue;
        var expectedBody = rec.BodyText?.Trim() ?? "";

        try
        {
            switch (rec.Action)
            {
                case "comment":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/issues/{rec.Number}/comments?per_page=30", ct).ConfigureAwait(false);
                    return MatchItemInArray(body, rec.AccountSubject, expectedBody, createdAt);
                }
                case "reviewComment":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/pulls/{rec.Number}/comments?per_page=30", ct).ConfigureAwait(false);
                    return MatchItemInArray(body, rec.AccountSubject, expectedBody, createdAt);
                }
                case "submitReview":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/pulls/{rec.Number}/reviews?per_page=30", ct).ConfigureAwait(false);
                    return MatchItemInArray(body, rec.AccountSubject, expectedBody, createdAt, rec.HeadSha);
                }
                case "createIssue":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/issues?state=all&per_page=20", ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return (false, null, null);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (!AuthorMatches(el, rec.AccountSubject)) continue;
                        var title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                        if (string.Equals(title?.Trim(), rec.TitleText?.Trim(), StringComparison.Ordinal))
                            return (true, ReadOptionalString(el, "html_url"), ReadOptionalLong(el, "id"));
                    }
                    return (false, null, null);
                }
                case "setIssueState":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/issues/{rec.Number}", ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    var st = ReadOptionalString(doc.RootElement, "state");
                    if (string.Equals(st, rec.StateTarget, StringComparison.OrdinalIgnoreCase))
                        return (true, ReadOptionalString(doc.RootElement, "html_url"), ReadOptionalLong(doc.RootElement, "id"));
                    return (false, null, null);
                }
                case "addLabels":
                case "removeLabel":
                {
                    var body = await SendGitHubHostReadAsync(provider, triple, $"/repos/{rec.Owner}/{rec.Repo}/issues/{rec.Number}/labels", ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return (false, null, null);
                    var names = doc.RootElement.EnumerateArray()
                        .Select(e => ReadOptionalString(e, "name"))
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.Ordinal);
                    var ok = rec.Action == "addLabels"
                        ? (rec.Labels ?? []).All(l => names.Contains(l))
                        : !string.IsNullOrEmpty(rec.Label) && !names.Contains(rec.Label);
                    return (ok, null, null);
                }
                default:
                    return (false, null, null);
            }
        }
        catch (HostError)
        {
            throw;
        }
        catch
        {
            return (false, null, null);
        }
    }

    private static (bool Matched, string? HtmlUrl, long? RemoteId) MatchItemInArray(
        string json, string expectedAuthorId, string expectedBody, DateTimeOffset notBefore, string? expectedCommitId = null)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return (false, null, null);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (!AuthorMatches(el, expectedAuthorId)) continue;
            var ts = ReadOptionalString(el, "submitted_at") ?? ReadOptionalString(el, "created_at");
            if (DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var itemTime) &&
                itemTime < notBefore)
                continue;
            if (!string.IsNullOrEmpty(expectedCommitId))
            {
                var cid = ReadOptionalString(el, "commit_id");
                if (!string.Equals(cid, expectedCommitId, StringComparison.Ordinal)) continue;
            }
            var body = (ReadOptionalString(el, "body") ?? "").Trim();
            if (string.Equals(body, expectedBody, StringComparison.Ordinal))
                return (true, ReadOptionalString(el, "html_url"), ReadOptionalLong(el, "id"));
        }
        return (false, null, null);
    }

    private static bool AuthorMatches(JsonElement el, string expectedAuthorId) =>
        el.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object &&
        u.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number &&
        idEl.TryGetInt64(out var idVal) &&
        string.Equals(idVal.ToString(CultureInfo.InvariantCulture), expectedAuthorId, StringComparison.Ordinal);

    private static string? ReadOptionalString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? ReadOptionalLong(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    internal async Task<string> SendGitHubHostReadAsync(
        WellKnownAccountProvider provider, AccountTriple triple, string pathAndQuery, CancellationToken ct)
    {
        var exchange = TokenExchange();
        var acquired = await exchange.AcquireAccessTokenAsync(
            triple, WellKnownAccountProviders.OfficialGitHubPackageId, "github",
            provider.ApiOrigin, [], forceRefresh: false, ct).ConfigureAwait(false);
        if (acquired.AccessToken == null)
        {
            if (acquired.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(triple);
            throw new HostError(acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED",
                StatusForNetworkError(acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED"));
        }
        var qIdx = pathAndQuery.IndexOf('?');
        var path = qIdx >= 0 ? pathAndQuery[..qIdx] : pathAndQuery;
        var query = qIdx >= 0 ? pathAndQuery[(qIdx + 1)..] : "";
        var dest = new NetworkDestination("github-host-read", provider.ApiOrigin, [path], ["GET"]);
        var client = new AppNetworkClient(NetworkEgressPolicy, NetworkEgressNetwork, ResolveDevTransportOrigin);
        var sent = await client.SendAsync(
            dest, path, query, "GET", null, null, NetworkCaps, NetworkTimeout, ct,
            authorizationBearer: acquired.AccessToken,
            echoGuard: (b, h) => exchange.ContainsMasterOrAccessEcho(triple, acquired.AccessToken, b, h),
            isGitHubApiDestination: true).ConfigureAwait(false);
        if (sent.Response.Status < 200 || sent.Response.Status >= 300)
            throw new HostError(sent.Response.Status == 401 ? "ACCOUNT_SIGNIN_REQUIRED" : "NETWORK_UNREACHABLE", sent.Response.Status);
        return sent.Response.Body;
    }

    private (PersistedAccountMaster Master, AccountTriple Triple, WellKnownAccountProvider Provider)
        RequireActiveGitHubMasterForApp(string appKey, string appIdentity, AppLease lease)
    {
        var declaredSlot = lease.Accounts.FirstOrDefault(a => string.Equals(a.Id, "github", StringComparison.Ordinal))
            ?? throw new HostError("ACCOUNT_SLOT_UNDECLARED", 403);
        var provider = ResolveBuiltInProvider(declaredSlot.Issuer)
            ?? throw new HostError("ACCOUNT_PROVIDER_APP_FORBIDDEN", 403);
        PersistedAccountConsent? consent;
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            consent = FindValidConsentLocked(appKey, appIdentity, lease.KeyFingerprint, declaredSlot);
            master = consent == null ? null : ActiveMaster(accountLedger, consent.Issuer, consent.ClientId);
        }
        if (consent == null) throw new HostError("ACCOUNT_CONSENT_REQUIRED", 403);
        if (master == null || string.IsNullOrEmpty(master.Subject)) throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        var triple = TripleFor(master.Issuer, master.ClientId, master.CredentialId);
        if (!TokenExchange().HasMasterSecret(triple)) throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        return (master, triple, provider);
    }

    internal (PersistedAccountMaster Master, AccountTriple Triple, WellKnownAccountProvider Provider)
        RequireActiveGitHubMasterAny(string? issuer = null, string? clientId = null)
    {
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            master = accountLedger.Masters.FirstOrDefault(m =>
                !m.Dormant &&
                !string.IsNullOrEmpty(m.Subject) &&
                (issuer != null ? string.Equals(m.Issuer, issuer, StringComparison.Ordinal) : ResolveBuiltInProvider(m.Issuer) != null) &&
                (clientId == null || string.Equals(m.ClientId, clientId, StringComparison.Ordinal)));
        }
        if (master == null || string.IsNullOrEmpty(master.Subject))
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        var provider = ResolveBuiltInProvider(master.Issuer)
            ?? throw new HostError("ACCOUNT_PROVIDER_APP_FORBIDDEN", 403);
        var triple = TripleFor(master.Issuer, master.ClientId, master.CredentialId);
        if (!TokenExchange().HasMasterSecret(triple))
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        return (master, triple, provider);
    }

    private ActiveGitHubTicket CreatePendingTicket(
        GitHubActionCaller caller, string appIdentity, string action, GitHubActionKind kind, GitHubActionInput input,
        string issuer, string clientId, string apiOrigin, string subject, string displayName,
        string digest, string? headSha, string summary)
    {
        var ticketId = Guid.NewGuid().ToString("N");
        var ticket = new ActiveGitHubTicket(
            ticketId, caller, appIdentity, action, kind, input,
            issuer, clientId, apiOrigin, subject, displayName, digest, headSha, summary, NetworkClock.GetUtcNow());
        lock (githubActionGate)
        {
            githubTickets[ticketId] = ticket;
        }
        return ticket;
    }

    private static GitHubActionKind ParseAndValidateGitHubAction(string action, GitHubActionInput input)
    {
        static bool ValidSeg(string? s) =>
            s is { Length: >= 1 and <= 128 } && s is not ("." or "..") &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
        static bool ValidSha(string? s) =>
            s is { Length: >= 7 and <= 64 } && s.All(char.IsAsciiHexDigit);

        var kind = action switch
        {
            "comment" => GitHubActionKind.Comment,
            "reviewComment" => GitHubActionKind.ReviewComment,
            "createIssue" => GitHubActionKind.CreateIssue,
            "setIssueState" => GitHubActionKind.SetIssueState,
            "addLabels" => GitHubActionKind.AddLabels,
            "removeLabel" => GitHubActionKind.RemoveLabel,
            "submitReview" => GitHubActionKind.SubmitReview,
            _ => throw new HostError("GITHUB_ACTION_UNDECLARED", 400)
        };

        if (!ValidSeg(input.Owner) || !ValidSeg(input.Repo))
            throw new HostError("BAD_INPUT", 400);

        switch (kind)
        {
            case GitHubActionKind.Comment:
                if (input.Number is not > 0 || string.IsNullOrWhiteSpace(input.Body) || input.Body.Length > 65536)
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.ReviewComment:
                if (input.Number is not > 0 || string.IsNullOrWhiteSpace(input.Body) || input.Body.Length > 65536)
                    throw new HostError("BAD_INPUT", 400);
                if (input.ReplyToCommentId is not > 0 && (string.IsNullOrWhiteSpace(input.Path) || !ValidSha(input.HeadSha) || input.Line is not > 0))
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.CreateIssue:
                if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 256 || (input.Body?.Length ?? 0) > 65536)
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.SetIssueState:
                if (input.Number is not > 0 || input.State is not ("open" or "closed"))
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.AddLabels:
                if (input.Number is not > 0 || input.Labels is not { Length: >= 1 and <= 20 } ||
                    input.Labels.Any(l => string.IsNullOrWhiteSpace(l) || l.Length > 64))
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.RemoveLabel:
                if (input.Number is not > 0 || string.IsNullOrWhiteSpace(input.Label) || input.Label.Length > 64 ||
                    input.Label.Contains('/') || input.Label.Contains(".."))
                    throw new HostError("BAD_INPUT", 400);
                break;
            case GitHubActionKind.SubmitReview:
                if (input.Number is not > 0 || !ValidSha(input.HeadSha) ||
                    input.ReviewEvent is not ("COMMENT" or "APPROVE" or "REQUEST_CHANGES"))
                    throw new HostError("BAD_INPUT", 400);
                if (input.ReviewEvent is "COMMENT" or "REQUEST_CHANGES" && string.IsNullOrWhiteSpace(input.Body))
                    throw new HostError("BAD_INPUT", 400);
                break;
        }
        return kind;
    }

    private static (string Method, string Path, string? JsonBody) BuildGitHubWritePayload(GitHubActionKind kind, GitHubActionInput input)
    {
        using var ms = new MemoryStream();
        switch (kind)
        {
            case GitHubActionKind.Comment:
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("body", input.Body);
                    w.WriteEndObject();
                }
                return ("POST", $"/repos/{input.Owner}/{input.Repo}/issues/{input.Number}/comments", Encoding.UTF8.GetString(ms.ToArray()));

            case GitHubActionKind.ReviewComment:
                if (input.ReplyToCommentId is { } replyId)
                {
                    using (var w = new Utf8JsonWriter(ms))
                    {
                        w.WriteStartObject();
                        w.WriteString("body", input.Body);
                        w.WriteEndObject();
                    }
                    return ("POST", $"/repos/{input.Owner}/{input.Repo}/pulls/{input.Number}/comments/{replyId}/replies", Encoding.UTF8.GetString(ms.ToArray()));
                }
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("body", input.Body);
                    w.WriteString("commit_id", input.HeadSha);
                    w.WriteString("path", input.Path);
                    w.WriteNumber("line", input.Line!.Value);
                    w.WriteString("side", input.Side is "LEFT" or "RIGHT" ? input.Side : "RIGHT");
                    w.WriteEndObject();
                }
                return ("POST", $"/repos/{input.Owner}/{input.Repo}/pulls/{input.Number}/comments", Encoding.UTF8.GetString(ms.ToArray()));

            case GitHubActionKind.CreateIssue:
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("title", input.Title);
                    if (!string.IsNullOrEmpty(input.Body)) w.WriteString("body", input.Body);
                    if (input.Labels is { Length: > 0 })
                    {
                        w.WriteStartArray("labels");
                        foreach (var l in input.Labels) w.WriteStringValue(l);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                return ("POST", $"/repos/{input.Owner}/{input.Repo}/issues", Encoding.UTF8.GetString(ms.ToArray()));

            case GitHubActionKind.SetIssueState:
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("state", input.State);
                    w.WriteEndObject();
                }
                return ("PATCH", $"/repos/{input.Owner}/{input.Repo}/issues/{input.Number}", Encoding.UTF8.GetString(ms.ToArray()));

            case GitHubActionKind.AddLabels:
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteStartArray("labels");
                    foreach (var l in input.Labels!) w.WriteStringValue(l);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                return ("POST", $"/repos/{input.Owner}/{input.Repo}/issues/{input.Number}/labels", Encoding.UTF8.GetString(ms.ToArray()));

            case GitHubActionKind.RemoveLabel:
                return ("DELETE", $"/repos/{input.Owner}/{input.Repo}/issues/{input.Number}/labels/{Uri.EscapeDataString(input.Label!)}", null);

            case GitHubActionKind.SubmitReview:
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("commit_id", input.HeadSha);
                    w.WriteString("event", input.ReviewEvent);
                    if (!string.IsNullOrEmpty(input.Body)) w.WriteString("body", input.Body);
                    w.WriteEndObject();
                }
                return ("POST", $"/repos/{input.Owner}/{input.Repo}/pulls/{input.Number}/reviews", Encoding.UTF8.GetString(ms.ToArray()));

            default:
                throw new HostError("GITHUB_ACTION_UNDECLARED", 400);
        }
    }

    public static string ComputeGitHubActionDigest(string action, GitHubActionInput input)
    {
        var canonical = string.Join('\0',
            action, input.Owner, input.Repo, input.Number?.ToString(CultureInfo.InvariantCulture) ?? "",
            input.Body ?? "", input.Title ?? "", input.State ?? "",
            string.Join(',', input.Labels ?? []), input.Label ?? "",
            input.ReviewEvent ?? "", input.HeadSha ?? "", input.Path ?? "",
            input.Line?.ToString(CultureInfo.InvariantCulture) ?? "", input.Side ?? "",
            input.ReplyToCommentId?.ToString(CultureInfo.InvariantCulture) ?? "");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string DescribeGitHubAction(string action, GitHubActionInput input, bool isPullRequest, bool isSelfAuthoredIssue, string displayName)
    {
        var target = input.Number is { } n ? $"{input.Owner}/{input.Repo}#{n}" : $"{input.Owner}/{input.Repo}";
        return action switch
        {
            "submitReview" => $"以 {displayName} 身份在 {target} 提交审查（{input.ReviewEvent}，提交 {TruncateText(input.HeadSha, 7)}）",
            "setIssueState" => $"以 {displayName} 身份将{(isPullRequest ? " PR " : isSelfAuthoredIssue ? "本人 Issue " : "他人 Issue ")}{target} 设为 {input.State}",
            "comment" => $"以 {displayName} 身份在 {target} 发表评论",
            "reviewComment" => $"以 {displayName} 身份在 {target} 发表行内审阅评论",
            "createIssue" => $"以 {displayName} 身份在 {target} 新建 Issue「{TruncateText(input.Title, 60)}」",
            "addLabels" => $"以 {displayName} 身份给 {target} 添加标签：{string.Join("、", input.Labels ?? [])}",
            "removeLabel" => $"以 {displayName} 身份从 {target} 移除标签：{input.Label}",
            _ => $"以 {displayName} 身份在 {target} 执行 {action}"
        };
    }

    private static string? TruncateText(string? s, int max) =>
        s == null ? null : s.Length <= max ? s : s[..max];
}
