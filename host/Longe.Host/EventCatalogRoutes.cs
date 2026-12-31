using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record EventConsentResultView(
    PersistedEventConsent Consent,
    bool SnapshotDelivered);

internal sealed record ProposalsSnapshotView(
    PersistedProposal[] Proposals,
    LoopAlertRecord[] LoopAlerts);

internal sealed record ProposalApproveResponse(
    ProposalDecisionResult Decision,
    string? CreatedCardId = null,
    string? NavigateAction = null,
    string? TargetPointer = null,
    string? PrefillDraft = null);

internal sealed record EventFlushResponse(int DeliveredBatches);

/// <summary>Host R-100 &amp; R-101 · D-122 · #381. Trusted owner-only HTTP routes for Event Catalog consent,
/// diagnostics, deterministic flush, and Proposal atomic review/approval into the 5 trusted Host destinations.</summary>
internal static class EventCatalogRoutes
{
    internal static void Map(
        WebApplication app,
        ApplicationCenter center,
        EventCatalogCenter events,
        HostTaskBoard board)
    {
        static void RequireTrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/events/apps", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            SyncAllDeclaredApps(center, events);
            return Results.Json(events.Diagnostics(), HostJsonContext.Strict.AppEventDiagnosticsViewArray);
        });

        app.MapPost("/api/events/consent", async (EventConsentInput input, HttpRequest request, CancellationToken token) =>
        {
            RequireTrustedUi(request);
            if (input == null || string.IsNullOrWhiteSpace(input.AppKey))
                throw new HostError("BAD_INPUT", 400);
            var declared = center.DescribeAppDeclaredEvents(input.AppKey);
            string appName;
            string pkgId;
            string[] declaredKinds;
            if (declared != null)
            {
                (pkgId, appName, declaredKinds) = declared.Value;
            }
            else
            {
                var existing = events.Diagnostics().FirstOrDefault(d => d.AppKey == input.AppKey)
                    ?? throw new HostError("NO_APP", 404);
                pkgId = existing.PackageId;
                appName = existing.AppName;
                declaredKinds = existing.DeclaredKinds;
            }
            var (consent, snapDelivered) = await events.GrantConsentAsync(
                input.AppKey, appName, pkgId, declaredKinds,
                input.ConsentedKinds ?? [], input.ExcludedProjects, token).ConfigureAwait(false);
            return Results.Json(new EventConsentResultView(consent, snapDelivered),
                HostJsonContext.Strict.EventConsentResultView);
        });

        app.MapPost("/api/events/revoke", (EventRevokeInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (input == null || string.IsNullOrWhiteSpace(input.AppKey))
                throw new HostError("BAD_INPUT", 400);
            var updated = events.RevokeConsent(input.AppKey, voidOpenProposals: true)
                ?? throw new HostError("NO_APP", 404);
            return Results.Json(updated, HostJsonContext.Strict.PersistedEventConsent);
        });

        app.MapPost("/api/events/unmute-rule", (EventUnmuteRuleInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (input == null || string.IsNullOrWhiteSpace(input.AppKey) || string.IsNullOrWhiteSpace(input.RuleId))
                throw new HostError("BAD_INPUT", 400);
            if (!events.UnmuteRule(input.AppKey, input.RuleId))
                throw new HostError("NO_APP", 404);
            return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
        });

        app.MapPost("/api/events/flush", async (HttpRequest request, CancellationToken token) =>
        {
            RequireTrustedUi(request);
            var count = await events.FlushDueAsync(ignoreTimingWindows: true, token).ConfigureAwait(false);
            return Results.Json(new EventFlushResponse(count), HostJsonContext.Strict.EventFlushResponse);
        });

        app.MapGet("/api/proposals", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            return Results.Json(new ProposalsSnapshotView(events.ListOpenProposals(), events.ListLoopAlerts()),
                HostJsonContext.Strict.ProposalsSnapshotView);
        });

        app.MapPost("/api/proposals/{proposalId}/approve", async (string proposalId, ProposalApproveInput? input, HttpRequest request, CancellationToken token) =>
        {
            RequireTrustedUi(request);
            if (string.IsNullOrWhiteSpace(proposalId))
                throw new HostError("BAD_INPUT", 400);

            var openBefore = events.ListOpenProposals().FirstOrDefault(p => p.ProposalId == proposalId);
            var decision = events.ApproveProposal(proposalId, input?.EditedDraft);
            if (!decision.Ok)
            {
                if (decision.ErrorCode == "NOT_FOUND") throw new HostError("NOT_FOUND", 404);
                throw new HostError(decision.ErrorCode ?? "ALREADY_HANDLED", 409);
            }

            // Execute strictly one of the 5 trusted Host destinations (R-101).
            string? createdCardId = null;
            string? navigateAction = null;
            switch (decision.Destination)
            {
                case "create_board_card":
                {
                    var snap = board.SnapshotView();
                    var cardTitle = openBefore?.Title ?? "来自应用呈报的任务";
                    var after = await board.ExecuteOpAsync(new TaskBoardInput(
                        Action: "createCard",
                        ExpectedBoardRevision: snap.BoardRevision,
                        Title: cardTitle,
                        Body: decision.Draft,
                        Owner: "user",
                        OriginProposalId: decision.OriginProposalId,
                        OriginRound: decision.NextOriginRound), token).ConfigureAwait(false);
                    createdCardId = after.Cards.LastOrDefault()?.Id;
                    navigateAction = "open_taskboard";
                    break;
                }
                case "open_new_session":
                    // Never auto-clicks send: trusted UI opens a new session with prefilled draft for user review.
                    navigateAction = "open_new_session";
                    break;
                case "start_cold_review":
                    navigateAction = "start_cold_review";
                    break;
                case "start_host_verify":
                    navigateAction = "start_host_verify";
                    break;
                case "open_pointer":
                    navigateAction = "open_pointer";
                    break;
            }

            return Results.Json(new ProposalApproveResponse(
                decision,
                CreatedCardId: createdCardId,
                NavigateAction: navigateAction,
                TargetPointer: decision.TargetPointer,
                PrefillDraft: decision.Draft), HostJsonContext.Strict.ProposalApproveResponse);
        });

        app.MapPost("/api/proposals/{proposalId}/reject", (string proposalId, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (string.IsNullOrWhiteSpace(proposalId))
                throw new HostError("BAD_INPUT", 400);
            var decision = events.RejectProposal(proposalId);
            if (!decision.Ok)
            {
                if (decision.ErrorCode == "NOT_FOUND") throw new HostError("NOT_FOUND", 404);
                throw new HostError(decision.ErrorCode ?? "ALREADY_HANDLED", 409);
            }
            return Results.Json(decision, HostJsonContext.Strict.ProposalDecisionResult);
        });

        app.MapPost("/api/proposals/alerts/{alertId}/dismiss", (string alertId, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (string.IsNullOrWhiteSpace(alertId))
                throw new HostError("BAD_INPUT", 400);
            if (!events.DismissLoopAlert(alertId))
                throw new HostError("NOT_FOUND", 404);
            return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
        });
    }

    internal static void SyncAllDeclaredApps(ApplicationCenter center, EventCatalogCenter events)
    {
        try
        {
            var state = center.State();
            foreach (var app in state.Applications)
            {
                if (app.Events is { Length: > 0 } declared)
                    events.SyncAppDeclaration(app.Key, app.Name, app.Id, declared);
            }
        }
        catch { /* Non-fatal if center is in diagnostics mode. */ }
    }

    /// <summary>Builds a strictly content-free current-state snapshot for initial subscription consent (R-100).</summary>
    internal static EventSnapshotState BuildCurrentSnapshot(
        HostTaskBoard board,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk,
        string[] excludedProjects,
        TimeProvider clock)
    {
        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var excludedSet = new HashSet<string>(excludedProjects ?? [], StringComparer.Ordinal);
        var openCards = new List<HostEventEnvelope>();
        try
        {
            var snap = board.Engine.Snapshot();
            if (!snap.Broken)
            {
                foreach (var c in snap.Cards)
                {
                    if (c.Voided || c.Column == TaskBoardColumn.Done) continue;
                    openCards.Add(new HostEventEnvelope(
                        EventId: $"snap-card-{c.Id}",
                        Kind: "taskboard.changed",
                        OccurredAtMs: nowMs,
                        Pointer: $"longe://task_card/{c.Id}",
                        BoardColumn: c.Column.ToString().ToLowerInvariant(),
                        BoardDeadline: c.DueDate,
                        BoardOwner: c.Owner.ToString().ToLowerInvariant(),
                        BoardReminded: c.RemindedDeadlineKey != null && c.RemindedDeadlineKey == c.DeadlineKey,
                        BoardOverdue: c.AskAtMs is { } a && nowMs >= a,
                        OriginProposalId: c.OriginProposalId,
                        OriginRound: c.OriginRound));
                }
            }
        }
        catch { }

        var waiting = new List<HostEventEnvelope>();
        var uncheckedEdited = new List<HostEventEnvelope>();
        var unresolvedChecks = new List<HostEventEnvelope>();
        if (borrowDesk != null)
        {
            try
            {
                var (desk, lease) = borrowDesk();
                using (lease)
                {
                    if (desk != null)
                    {
                        var wb = desk.CollectEventSnapshotSignals(excludedSet);
                        waiting.AddRange(wb.WaitingSessions.Select((s, i) => ToEnvelope(s, $"snap-wait-{i}", nowMs)));
                        uncheckedEdited.AddRange(wb.UncheckedEditedSessions.Select((s, i) => ToEnvelope(s, $"snap-unck-{i}", nowMs)));
                        unresolvedChecks.AddRange(wb.UnresolvedChecks.Select((s, i) => ToEnvelope(s, $"snap-chk-{i}", nowMs)));
                    }
                }
            }
            catch { }
        }

        return new EventSnapshotState(
            GeneratedAtMs: nowMs,
            OpenBoardCards: [.. openCards],
            WaitingSessions: [.. waiting],
            UncheckedEditedSessions: [.. uncheckedEdited],
            UnresolvedChecks: [.. unresolvedChecks]);
    }

    internal static HostEventEnvelope ToEnvelope(AgentDeskEventSignal s, string eventId, long nowMs) => new(
        EventId: eventId,
        Kind: s.Kind,
        OccurredAtMs: nowMs,
        Pointer: s.Pointer,
        ProjectKey: s.ProjectKey,
        TerminalState: s.TerminalState,
        ChangedFiles: s.ChangedFiles,
        RanCheckAfterWrite: s.RanCheckAfterWrite,
        WaitingKind: s.WaitingKind,
        ChangedFileCount: s.ChangedFileCount,
        ChangeSource: s.ChangeSource,
        CheckKind: s.CheckKind,
        CheckPassed: s.CheckPassed,
        UnresolvedFindingCount: s.UnresolvedFindingCount);
}
