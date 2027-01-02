using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Terminal;

namespace Longe.Host;

/// <summary>
/// Single source of truth registering every HTTP, static-resource, NDJSON and WebSocket route
/// on <see cref="WebApplication"/>. Shared by <c>Program.cs</c> and the <c>EndpointDataSource</c>
/// runtime introspection route-contract gate (<c>contracts/ROUTES.md</c>).
/// </summary>
internal static class HostRoutes
{
    internal static void MapAll(
        WebApplication app,
        LocalAccess access,
        ApplicationCenter center,
        TerminalHub terminals,
        ShellSettings settings,
        RailSettings rail,
        StorageHealth health,
        StorageCleaner cleaner,
        RearviewLedger rearview,
        RemoteAccessStore remoteStore,
        RemoteTunnelService remoteTunnel,
        Team.TeamWorkspace teams,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk = null,
        RemoteDaemonService? remoteDaemon = null,
        RemoteClientBridge? remoteBridge = null,
        CalendarVibeService? calendarVibe = null,
        INoteSubanExecutor? noteSubanExecutor = null)
    {
        TerminalRoutes.Map(app, access, center, terminals, home: cleaner.Home, health);
        WindowRoutes.Map(app, center, cleaner.Home, health, borrowDesk);
        UsageRoutes.Map(app, center);
        WiringRoutes.Map(app, access, center);
        AppWorkerRoutes.Map(app, center);
        AppNetworkRoutes.Map(app, center);
        AppAccountRoutes.Map(app, center);
        GitHubActionRoutes.Map(app, center);
        ReferenceRoutes.Map(app, center);
        M3Routes.Map(app);
        DeskRoutes.Map(app, center);
        SurfaceRoutes.Map(app,center,cleaner.Home,health,borrowDesk);
        Team.TeamRoutes.Map(app, teams);
        RemoteAccessRoutes.Map(app, remoteStore, remoteTunnel);
        if (remoteDaemon is not null)
            RemoteDaemonRoutes.Map(app, remoteDaemon, borrowDesk, cleaner.Home);
        if (remoteBridge is not null)
            RemoteClientBridgeRoutes.Map(app, remoteBridge);
        CalendarVibeRoutes.Map(app, calendarVibe ?? new CalendarVibeService(
            cleaner.Home, health, new ProcessGhCliRunner(), center.AccountBrowserLauncher,
            resolveGitHubWorkerHome: center.GitHubWorkerHome));
        app.MapGet("/api/rearview/summary", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
            return Results.Json(rearview.Summary(), HostJsonContext.Strict.RearviewSummary);
        });
        app.MapGet("/api/rearview/freeze", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
            var text = rearview.ExportFreeze();
            return Results.Json(new FreezePayload(text, text.Count(c => c == '\n'),
                System.Text.Encoding.UTF8.GetByteCount(text)), HostJsonContext.Strict.FreezePayload);
        });

        // R-6/R-9. Startup only reconciles already accepted installations. GET cannot install.
        app.MapGet("/api/state", () => Results.Json(center.State(), HostJsonContext.Strict.CenterView));
        // S-26, S-27, R-28. Reading never probes or writes. Only the user's own click checks again.
        app.MapGet("/api/storage", () => Results.Json(health.Snapshot, HostJsonContext.Strict.StorageHealthSnapshot));
        app.MapPost("/api/storage/recheck", async (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            if (!(await health.RecheckAsync()).AdmissionPaused) await center.ResumeAsync();
            return Results.Json(health.Snapshot, HostJsonContext.Strict.StorageHealthSnapshot);
        });
        app.MapGet("/api/storage/worktrees/preview", () => Results.Json(
            new WorktreePreviewPayload(cleaner.PreviewWorktrees(), true), HostJsonContext.Strict.WorktreePreviewPayload));
        app.MapGet("/api/storage/overview", () => Results.Json(cleaner.GetOverview(), HostJsonContext.Strict.StorageOverview));
        app.MapPost("/api/storage/scan", (StorageScanInput? input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Scan(input), HostJsonContext.Strict.StorageScanResult);
        });
        app.MapPost("/api/storage/clean", (StorageCleanInput input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Execute(input), HostJsonContext.Strict.StorageCleanResult);
        });
        app.MapPost("/api/storage/audit", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Audit(), HostJsonContext.Strict.StorageAuditResult);
        });
        StorageCleaner.MapDeletionRoute(app, cleaner);
        app.MapGet("/api/preferences", () => Results.Json(settings.Read(), HostJsonContext.Strict.ShellPreferences));
        app.MapPost("/api/preferences", (ShellPreferencesPatch input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => settings.Apply(input)), HostJsonContext.Strict.ShellPreferences);
        });
        app.MapPost("/api/preferences/instructions-folder", async (HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(
                new FolderPayload(await ProjectPicker.RunAsync(ProjectPicker.InstructionsPrompt, token)),
                HostJsonContext.Strict.FolderPayload);
        });
        var appUiStyles = new AppUiStyleSettings(cleaner.Home);
        app.MapGet("/api/preferences/ui-styles", () => Results.Json(appUiStyles.Read(), HostJsonContext.Strict.AppUiStyleView));
        app.MapPost("/api/preferences/ui-styles", (AppUiStylePatch input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => appUiStyles.Set(input)), HostJsonContext.Strict.AppUiStyleView);
        });
        app.MapGet("/api/rail", () => Results.Json(rail.Read(), HostJsonContext.Strict.RailView));
        app.MapPost("/api/rail", (RailView input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => rail.Save(input)), HostJsonContext.Strict.RailView);
        });
        var railGroups = new RailGroupSettings(cleaner.Home);
        app.MapGet("/api/rail/groups", () => Results.Json(railGroups.Read(), HostJsonContext.Strict.RailGroupView));
        app.MapPost("/api/rail/groups", (RailGroupView input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => railGroups.Save(input)), HostJsonContext.Strict.RailGroupView);
        });
        app.MapGet("/api/catalogue", () => Results.Json(center.Catalogue(), HostJsonContext.Strict.CatalogueEntryArray));
        app.MapGet("/api/history/{key}", async (string key) =>
            Results.Json(new TextPayload(await center.ExportSessionsAsync(key) ?? throw new HostError("NO_DATA")),
                HostJsonContext.Strict.TextPayload));
        app.MapPost("/api/service", async (ServiceRequest call, CancellationToken token) =>
        {
            if (call.Operation == "noteReferences") return LocalServer.JsonValue(await center.NoteReferencesAsync(call, token));
            if (call.Operation == "submit") return LocalServer.JsonValue(await center.SubmitWithReferencesAsync(call, token));
            return LocalServer.JsonValue(await center.InvokeAsync(call, token));
        });
        app.MapPost("/api/authority", async (ServiceRequest call, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui" || call.Operation is "picker" or "usage")
                throw new HostError("DENIED", 403);
            if (call.Operation == "resourceContainers") return LocalServer.JsonValue(await center.ResourceContainersAsync(call, token));
            if (call.Operation == "resourceWriteContainers") return LocalServer.JsonValue(await center.ResourceWriteContainersAsync(call, token));
            if (call.Operation == "resourceWriteDecide") return LocalServer.JsonValue(await center.ResourceWriteDecideAsync(call, token));
            if (call.Operation == "resourceWriteReconcile") return LocalServer.JsonValue(await center.ResourceWriteReconcileAsync(call, token));
            return LocalServer.JsonValue(await center.DecideAsync(call, token));
        });
        app.MapPost("/api/picker", (ServiceRequest call, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return ProjectPicker.ChooseAsync(center, call, token);
        });
        app.MapGet("/api/receipt/{key}/{requestId}", (string key, string requestId) =>
            Results.Json(center.Find(key, requestId), HostJsonContext.Strict.Receipt));
        app.MapPost("/api/preview", (SignedBundle package) =>
            Results.Json(center.Inspect(package), HostJsonContext.Strict.Preview));
        // R-22, R-24. Only the trusted, local UI may pick and sign. Neither step installs a package.
        app.MapGet("/api/pack", () => Results.Json(center.PackState(), HostJsonContext.Strict.PackView));
        app.MapPost("/api/pack/folder", async (HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            if (!center.PackState().Available) throw new HostError("READ_ONLY", 403);
            return Results.Json(
                new FolderPayload(await ProjectPicker.RunAsync(ProjectPicker.PackPrompt, token)),
                HostJsonContext.Strict.FolderPayload);
        });
        app.MapPost("/api/pack", async (PackRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.PackAsync(input), HostJsonContext.Strict.Packed);
        });
        app.MapPost("/api/trial", (Decision input) =>
            Results.Json(center.PrepareTrial(input), HostJsonContext.Strict.TrialPage));
        app.MapPost("/api/actions", async (Decision input) =>
            Results.Json(await center.ApplyAsync(input), HostJsonContext.Strict.Receipt));
        // R-10. Void the window's own unanswered request; never resends it.
        app.MapPost("/api/void", async (VoidRequest input) =>
            Results.Json(await center.VoidAsync(input), HostJsonContext.Strict.Receipt));
        app.MapGet("/api/open/{key}", async (string key) =>
            Results.Json(await center.OpenAsync(key), HostJsonContext.Strict.OpenedApplication));
        app.MapPost("/api/call", async (AppCall input) =>
        {
            var data = await center.CallAsync(input);
            return Results.Json(new CallDataPayload(data.Text, data.Revision), HostJsonContext.Strict.CallDataPayload);
        });
        MapScratchpad(app, center);
        app.MapGet("/api/export/{key}", (string key) =>
            Results.Json(new TextPayload(center.Export(key).Text), HostJsonContext.Strict.TextPayload));
        app.MapGet("/api/previous", () =>
            Results.Json(new TextPayload(center.PreviousContent().Text), HostJsonContext.Strict.TextPayload));
        MapShiyeMigration(app, center);
        MapShiyeCapture(app, center, borrowDesk);
        MapShiyeTypeset(app, center);
        NoteSubanRoutes.Map(app, new NoteSubanService(
            center,
            new NoteSubanAgentSettings(cleaner.Home),
            health,
            noteSubanExecutor ?? new DeskNoteSubanExecutor(borrowDesk)));
        MapExternalPublish(app, center);
        MapCalendar(app, center, borrowDesk);
        MapAgentAccess(app, center);

        // S-10 / R-15. Host-tracked system views. Registering metadata leaves the view pending until
        // the detached window redeems its one-time ticket and attaches; closing revokes unused tickets.
        app.MapGet("/api/views", () => Results.Json(center.Views(), HostJsonContext.Strict.ViewsSnapshot));
        app.MapGet("/api/views/{viewId}", (string viewId) =>
            Results.Json(center.GetView(viewId), HostJsonContext.Strict.ViewSummary));
        app.MapPost("/api/views", (ViewOpenRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            var view = center.RegisterView(input);
            var ticket = access.IssueForView(view.ViewId);
            if (ticket == null)
            {
                center.CloseView(view.ViewId, "ticket_limit");
                throw new HostError("UNAVAILABLE", 429);
            }
            return Results.Json(new ViewRegisteredPayload(view, ticket), HostJsonContext.Strict.ViewRegisteredPayload);
        });
        app.MapPost("/api/views/{viewId}/attach", (string viewId, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.AttachView(viewId), HostJsonContext.Strict.ViewSummary);
        });
        app.MapPost("/api/views/{viewId}/close", (string viewId, ViewCloseRequest? input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            access.RevokeViewTickets(viewId);
            return Results.Json(center.CloseView(viewId, input?.Reason), HostJsonContext.Strict.ViewSummary);
        });
    }

    // D-127, R-103. Host-isolated per-application temporary UI draft scratchpad.
    // Allow JSON escaping and metadata. ApplicationCenter enforces the exact UTF-8 payload limit.
    internal static void MapScratchpad(WebApplication app, ApplicationCenter center)
    {
        app.MapPost("/api/draft", async (HttpContext context, CancellationToken token) =>
        {
            if (context.Request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = ApplicationCenter.ScratchpadRequestMaxBytes;
            AppScratchpadRequest? input;
            try
            {
                input = await context.Request.ReadFromJsonAsync(HostJsonContext.Strict.AppScratchpadRequest, token)
                    .ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                throw new HostError("DRAFT_TOO_LARGE", 413);
            }
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.ScratchpadAsync(input).ConfigureAwait(false),
                HostJsonContext.Strict.AppScratchpadResult);
        });
    }

    // M15 #332, Shiye R-9. Trusted owner-only cross-identity migration from legacy pure-page Shiye to bundled Shiye.
    internal static void MapShiyeMigration(WebApplication app, ApplicationCenter center)
    {
        app.MapGet("/api/shiye/migration", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.ShiyeMigrationStatus(), HostJsonContext.Strict.ShiyeMigrationStatusView);
        });
        app.MapPost("/api/shiye/migrate", async (ShiyeMigrateRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.MigrateLegacyShiyeAsync(input, token), HostJsonContext.Strict.ShiyeMigrateResult);
        });
    }

    // M15 #333, M15-8, M15-9, Shiye R-11..R-13, Workbench R-61.
    // Trusted owner-only preparation and execution of one-click Q&A capture from bundled Workbench into bundled Shiye.
    // Never trusts client-provided text or sourceKey; reads authoritative Q&A + material provenance from AgentDesk.
    internal static void MapShiyeCapture(
        WebApplication app,
        ApplicationCenter center,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        static bool ValidSessionId(string? id) =>
            id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

        app.MapPost("/api/shiye/capture/prepare", (NoteCapturePrepareInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null || !ValidSessionId(input.Session) || input.AnswerSeq <= 0)
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk == null) throw new HostError("NO_APP", 409);
            var (desk, lease) = borrowDesk();
            if (desk == null) throw new HostError("NO_APP", 409);
            using (lease)
            {
                PreparedNoteCapture prepared;
                try { prepared = desk.PrepareNoteCapture(input.Session, input.AnswerSeq, center.BundledShiyeAppIdentity()); }
                catch (DeskError err) { throw new HostError(err.Code, err.Code == "BAD_INPUT" ? 400 : 409); }

                var shiye = center.ShiyeCaptureStatus();
                var unshared = prepared.UnsharedSources.Select(src =>
                {
                    var (appName, publisher) = center.DescribeAppIdentity(src.ProviderIdentity);
                    var displayName = !string.IsNullOrWhiteSpace(src.ProviderName) ? src.ProviderName : appName;
                    return new NoteCaptureSourceAppView(src.ProviderIdentity, displayName, publisher);
                }).ToArray();

                var payload = BuildCapturePayload(prepared);
                var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, CoreJsonContext.Strict.NoteCapturePayload).Length;
                var tooLarge = prepared.TooLarge || payloadBytes > 64 * 1024;

                return Results.Json(new NoteCapturePrepareResponse(
                    Ok: !tooLarge && shiye.State != "unavailable",
                    TooLarge: tooLarge,
                    ShiyeState: shiye.State,
                    ShiyeKey: shiye.ShiyeKey,
                    ShiyeName: shiye.ShiyeName,
                    ShiyePublisher: shiye.ShiyePublisher,
                    Incognito: prepared.Incognito,
                    TargetBookLabel: string.IsNullOrWhiteSpace(prepared.BookTitle) ? "未归类" : prepared.BookTitle,
                    SourceKey: prepared.SourceKey,
                    UnsharedSources: unshared), HostJsonContext.Strict.NoteCapturePrepareResponse);
            }
        });

        app.MapPost("/api/shiye/capture", async (NoteCaptureExecuteInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null || !ValidSessionId(input.Session) || input.AnswerSeq <= 0)
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk == null) throw new HostError("NO_APP", 409);
            PreparedNoteCapture prepared;
            var (desk, lease) = borrowDesk();
            if (desk == null) throw new HostError("NO_APP", 409);
            using (lease)
            {
                try { prepared = desk.PrepareNoteCapture(input.Session, input.AnswerSeq, center.BundledShiyeAppIdentity()); }
                catch (DeskError err) { throw new HostError(err.Code, err.Code == "BAD_INPUT" ? 400 : 409); }
            }

            var payload = BuildCapturePayload(prepared);
            var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, CoreJsonContext.Strict.NoteCapturePayload);
            if (prepared.TooLarge || payloadBytes.Length > 64 * 1024)
                throw new HostError("CAPTURE_TOO_LARGE", 400);

            if (prepared.Incognito && !input.ConfirmIncognito)
                throw new HostError("CONFIRM_REQUIRED", 409);
            if (prepared.UnsharedSources.Length > 0 && !input.ConfirmUnsharedSources)
                throw new HostError("CONFIRM_REQUIRED", 409);

            var (wbKey, wbGen, shiyeKey) = await center.EnsureShiyeReadyForCaptureAsync(
                input.ConfirmInstall, input.ConfirmEnable, input.ConfirmWire, token).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(payloadBytes);
            var reply = await center.CallNoteCaptureWiringAsync(
                wbKey, wbGen, shiyeKey, doc.RootElement.Clone(), incognito: prepared.Incognito, token).ConfigureAwait(false);

            var status = reply.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
                ? stEl.GetString() ?? ""
                : "";
            if (status == "refused")
            {
                var refused = reply.TryGetProperty("refused", out var rEl) && rEl.ValueKind == JsonValueKind.String
                    ? rEl.GetString() ?? ""
                    : "";
                throw refused switch
                {
                    "too_large" => new HostError("CAPTURE_TOO_LARGE", 400),
                    "forbidden_source_key" or "denied" => new HostError("DENIED", 403),
                    "bad_input" or "bad_source_key" => new HostError("BAD_INPUT", 400),
                    _ => new HostError("PROVIDER_FAILED", 502)
                };
            }
            var pointer = reply.TryGetProperty("pointer", out var ptrEl) && ptrEl.ValueKind == JsonValueKind.String
                ? ptrEl.GetString() ?? ""
                : "";
            if (status is not ("created" or "existing" or "updated") || string.IsNullOrEmpty(pointer))
                throw new HostError("PROVIDER_FAILED", 502);

            return Results.Json(new NoteCaptureExecuteResponse(status, pointer, shiyeKey),
                HostJsonContext.Strict.NoteCaptureExecuteResponse);
        });

        static NoteCapturePayload BuildCapturePayload(PreparedNoteCapture prepared) => new(
            SourceKey: prepared.SourceKey,
            BookTitle: prepared.BookTitle,
            SourcePointers: prepared.SourcePointers.Length > 0 ? prepared.SourcePointers : null,
            Entries: prepared.Entries.Select(e => new NoteCaptureEntryPayload(e.Role, e.Text)).ToArray(),
            SessionPointer: prepared.SessionPointer,
            DedupeKey: prepared.DedupeKey);
    }

    // M15-11 (#339 Part 2), Host R-94, Shiye R-21 / R-22. Trusted owner-only manuscript typeset consent & file-based relay.
    internal static void MapShiyeTypeset(WebApplication app, ApplicationCenter center)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapPost("/api/shiye/typeset/status", (ManuscriptTypesetStatusInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(center.ManuscriptTypesetStatus(input.ManuscriptId),
                HostJsonContext.Strict.ManuscriptTypesetStatusView);
        });
        app.MapPost("/api/shiye/typeset/consent", (ManuscriptTypesetConsentInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(center.GrantManuscriptTypesetConsent(input),
                HostJsonContext.Strict.ManuscriptTypesetStatusView);
        });
        app.MapPost("/api/shiye/typeset/revoke", (ManuscriptTypesetConsentInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(center.RevokeManuscriptTypesetConsent(input),
                HostJsonContext.Strict.ManuscriptTypesetStatusView);
        });
        app.MapPost("/api/shiye/typeset", async (ManuscriptTypesetRunInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            var result = await center.TypesetManuscriptAsync(
                input.ManuscriptId,
                TypesetInitiator.User,
                agentHasWriteGrant: false,
                agentTurnCount: 0,
                confirmConsentFromTrustedUi: input.ConfirmConsent,
                destinationId: input.DestinationId,
                accountSlotId: input.AccountSlotId,
                cancellationToken: token).ConfigureAwait(false);
            return Results.Json(result, HostJsonContext.Strict.ManuscriptTypesetResult);
        });
    }

    // M15-12 / M15-13 (#340), Host R-95..R-97, Shiye R-23..R-24. Generic trusted owner-only external publish
    // preflight, one-time confirmed execution, read-only reconciliation, group change, and withdraw.
    internal static void MapExternalPublish(WebApplication app, ApplicationCenter center)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapPost("/api/publish/preflight", async (PublishPreflightInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.PreflightPublishAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishPreflightView);
        });
        app.MapPost("/api/publish/execute", async (PublishExecuteInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.ExecutePublishAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishExecuteResult);
        });
        app.MapPost("/api/publish/reconcile", async (PublishReconcileInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.ReconcilePublishAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishReconcileResult);
        });
        app.MapPost("/api/publish/cancel", (PublishCancelInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(new OkPayload(center.CancelPublishTicket(input)),
                HostJsonContext.Strict.OkPayload);
        });
        app.MapPost("/api/publish/groups/prepare", async (PublishGroupsPrepareInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.PrepareChangeGroupsAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishGroupsPrepareView);
        });
        app.MapPost("/api/publish/groups/execute", async (PublishGroupsExecuteInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.ExecuteChangeGroupsAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishActionResult);
        });
        app.MapPost("/api/publish/withdraw/prepare", async (PublishWithdrawPrepareInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.PrepareWithdrawPublishAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishWithdrawPrepareView);
        });
        app.MapPost("/api/publish/withdraw/execute", async (PublishWithdrawExecuteInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(await center.ExecuteWithdrawPublishAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.PublishActionResult);
        });
    }

    // D-121, Calendar R-4, R-5, R-6. Trusted owner-only Host routes for bundled Calendar:
    // zero-spawn due/inbox summary, non-incognito day footprint, journal-to-memory save, and reminder confirmation.
    internal static void MapCalendar(
        WebApplication app,
        ApplicationCenter center,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/calendar/summary", (string? date, HttpRequest request) =>
        {
            Trusted(request);
            return Results.Json(center.ReadCalendarSummaryNoSpawn(date), HostJsonContext.Strict.CalendarSummaryView);
        });

        app.MapGet("/api/calendar/footprint", (string? date, HttpRequest request) =>
        {
            Trusted(request);
            var targetDate = string.IsNullOrWhiteSpace(date)
                ? DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                : date.Trim();
            if (borrowDesk == null)
                return Results.Json(new CalendarFootprintView(targetDate, [], []), HostJsonContext.Strict.CalendarFootprintView);
            var (desk, lease) = borrowDesk();
            if (desk == null)
                return Results.Json(new CalendarFootprintView(targetDate, [], []), HostJsonContext.Strict.CalendarFootprintView);
            using (lease)
            {
                return Results.Json(desk.CollectCalendarFootprint(targetDate), HostJsonContext.Strict.CalendarFootprintView);
            }
        });

        app.MapPost("/api/calendar/memory", async (CalendarMemoryCreateInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null || string.IsNullOrWhiteSpace(input.Date) || string.IsNullOrWhiteSpace(input.Content))
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk == null) throw new HostError("NO_APP", 409);
            // Calendar R-4 §4. A local-only day stays local after it is remembered, whatever the page or the form says.
            if (center.IsCalendarDayLocalOnly(input.Date.Trim()))
                input = input with { SensitivityLevel = "Secret" };
            CalendarMemoryCreateResult result;
            var (desk, lease) = borrowDesk();
            if (desk == null) throw new HostError("NO_APP", 409);
            using (lease)
            {
                try { result = desk.CreateMemoryFromCalendar(input); }
                catch (DeskError err) { throw new HostError(err.Code, err.Code == "BAD_INPUT" ? 400 : 409); }
            }
            if (result.Ok && !string.IsNullOrEmpty(result.MemoryId))
            {
                var status = center.CalendarStatus();
                if (status.State == "ready" && status.WorkbenchKey != null)
                {
                    try
                    {
                        var excerpt = input.Content.Trim();
                        if (excerpt.Length > 180) excerpt = excerpt[..180] + "…";
                        var linkWire = new CalendarRecordMemoryLinkWire(
                            input.Date.Trim(), result.MemoryId, excerpt, result.Category ?? "context",
                            string.IsNullOrWhiteSpace(input.MomentId) ? null : input.MomentId.Trim());
                        var payload = JsonSerializer.SerializeToElement(linkWire, HostJsonContext.Compact.CalendarRecordMemoryLinkWire);
                        await center.CallCalendarWiringAsync(
                            status.WorkbenchKey, status.WorkbenchGeneration, "recordMemoryLink",
                            payload, callerTrustedProxy: true, incognito: false, token).ConfigureAwait(false);
                    }
                    catch (HostError) { /* Best-effort stamp; memory is already safely saved. */ }
                }
            }
            return Results.Json(result, HostJsonContext.Strict.CalendarMemoryCreateResult);
        });

        app.MapPost("/api/calendar/reminder/resolve", async (CalendarReminderResolveInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null || string.IsNullOrWhiteSpace(input.Id) || input.Action is not ("accept" or "dismiss"))
                throw new HostError("BAD_INPUT", 400);
            var status = center.CalendarStatus();
            if (status.State != "ready" || status.WorkbenchKey == null)
                throw new HostError(status.State == "provider_stopped" ? "PROVIDER_STOPPED" : "UNAVAILABLE", 409);
            var wire = new CalendarResolveReminderWire(input.Id.Trim(), input.Action);
            var payload = JsonSerializer.SerializeToElement(wire, HostJsonContext.Compact.CalendarResolveReminderWire);
            var reply = await center.CallCalendarWiringAsync(
                status.WorkbenchKey, status.WorkbenchGeneration, "resolveReminder",
                payload, callerTrustedProxy: true, incognito: false, token).ConfigureAwait(false);
            var st = reply.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            var ok = st is "accepted" or "dismissed";
            var rem = reply.TryGetProperty("reminder", out var rEl) ? HostCalendarBridge.ParseReminder(rEl) : null;
            var errCode = !ok && reply.TryGetProperty("refused", out var rfEl) && rfEl.ValueKind == JsonValueKind.String ? rfEl.GetString() : null;
            var detail = !ok && reply.TryGetProperty("detail", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
            return Results.Json(new CalendarResolveResult(ok, st, rem, errCode, detail), HostJsonContext.Strict.CalendarResolveResult);
        });

        // D-150 / Ledger R-10 / Calendar R-9. Host-trusted status & managed reminder sync from bundled Ledger to Calendar.
        app.MapGet("/api/ledger/calendar/status", (HttpRequest request) =>
        {
            Trusted(request);
            return Results.Json(center.LedgerCalendarStatus(), HostJsonContext.Strict.LedgerCalendarStatusView);
        });

        app.MapPost("/api/ledger/calendar/sync", async (HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            JsonElement payload;
            try
            {
                using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: token).ConfigureAwait(false);
                payload = doc.RootElement.Clone();
            }
            catch (JsonException) { throw new HostError("BAD_INPUT", 400); }
            var result = await center.SyncLedgerCalendarRemindersAsync(payload, token).ConfigureAwait(false);
            return Results.Json(result, HostJsonContext.Strict.LedgerCalendarSyncResult);
        });
    }

    // D-130, Host R-98. Trusted owner-only Agent Access policy, usage snapshot, and per-app/container toggles.
    internal static void MapAgentAccess(WebApplication app, ApplicationCenter center)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/agent-access", async (HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            int? days = int.TryParse(request.Query["days"], out var d) ? d : null;
            return Results.Json(await center.AgentAccessSnapshotAsync(days, token), HostJsonContext.Strict.AgentAccessSnapshotView);
        });

        app.MapPost("/api/agent-access/mode", async (AgentAccessModeInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            return Results.Json(await center.SetAgentAccessModeAsync(input, token), HostJsonContext.Strict.AgentAccessSnapshotView);
        });

        app.MapPost("/api/agent-access/container", async (AgentContainerAccessInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            return Results.Json(await center.SetAgentContainerAccessAsync(input, token), HostJsonContext.Strict.AgentAccessSnapshotView);
        });

        app.MapPost("/api/agent-access/turn-off-unused", async (AgentTurnOffUnusedInput? input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            return Results.Json(await center.TurnOffUnusedAgentAccessAsync(input ?? new AgentTurnOffUnusedInput(), token), HostJsonContext.Strict.AgentAccessSnapshotView);
        });
    }
}
