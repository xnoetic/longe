using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.AgUi;
using Longe.Worker.Auth;
using Longe.Worker.Byok;
using Longe.Worker.ColdReview;
using Longe.Worker.ControlPlane;
using Longe.Worker.Embed;
using Longe.Worker.Lifecycle;
using Longe.Worker.Mcp;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Longe.Worker;

// F-1..F-4, D-88, D-90, R-1..R-10, S-1..S-11, A-1..A-12, A-13a, A-14.
// DI registration and ASP.NET Core HTTP + SSE endpoint mapping for Longe.Worker Phase 1 (complete).
// Designed for clean extension by PR 5 (F-5 Routines, Personal MCP, BYOK, Embeddable Web UI).

public sealed class WorkerOptions
{
    public WorkerStorageOptions Storage { get; } = new();
    public WorkerAuthOptions Auth { get; } = new();
    public TokenExchangeClientOptions TokenExchange { get; } = new();
    public WorkerEventBusOptions EventBus { get; } = new();
    public WorkerKeyEncryptionOptions KeyEncryption { get; } = new();
    public WorkerModelOptions Models { get; } = new();
    public EmploymentStatusOptions EmploymentStatus { get; } = new();
    public RoutineSchedulerOptions Routines { get; } = new();
    public WorkerMemoryVectorOptions MemoryVector { get; } = new();
    public WorkerAgUiOptions AgUi { get; } = new();
}

public sealed record SetCrossClientSessionReadRequest(bool Enabled);
public sealed record CreateManualMemoryRequest(
    string Content,
    SensitivityLevel? SensitivityLevel = null,
    string? SourceSessionId = null,
    MemoryCategory? Category = null,
    bool Pinned = false,
    string? TimeZoneId = null);
public sealed record UpdateMemoryRequest(
    string? Content = null,
    MemoryCategory? Category = null,
    bool? Pinned = null,
    SensitivityLevel? SensitivityLevel = null,
    string? TimeZoneId = null);
public sealed record PromoteCandidateHttpRequest(
    string? Content = null,
    MemoryCategory? Category = null,
    bool? Pinned = null,
    SensitivityLevel? SensitivityLevel = null,
    string? TimeZoneId = null);
public sealed record ConsolidateMemoriesHttpRequest(string? ModelAlias = null);
public sealed record RestoreArchiveBatchHttpRequest(bool ConfirmModifiedDiff = false);
public sealed record UpdateMemoryPreferencesRequest(bool AutoSaveEnabled);
public sealed record WriteSecretRequest(string Value);
// R-9: Status and AuthGeneration are accepted only to be refused: lifecycle changes go through suspend/restore/offboard.
public sealed record UpsertAccountAdminRequest(bool? AutoSaveMemory = null, WorkerAccountStatus? Status = null, long? AuthGeneration = null);

public static class WorkerApplication
{
    public static IServiceCollection AddLongeWorker(
        this IServiceCollection services,
        Action<WorkerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new WorkerOptions();
        configure?.Invoke(options);
        // R-1: production hosts fail at startup without an explicitly configured signing key.
        options.Auth.ValidateForStartup();

        services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNameCaseInsensitive = true;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
        });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton(options.Storage);
        services.AddSingleton(options.Auth);
        services.AddSingleton(options.TokenExchange);
        services.AddSingleton(options.EventBus);
        services.AddSingleton(options.KeyEncryption);
        services.AddSingleton(options.Models);
        services.AddSingleton(options.MemoryVector);
        services.AddSingleton(options.AgUi);

        services.TryAddSingleton<IOperationAuthorizer>(DefaultOperationWhitelistAuthorizer.Instance);
        services.TryAddSingleton<IPromptAssemblerPort>(_ => new LayeredPromptAssembler());
        services.TryAddSingleton<IColdReviewPackageExtractor>(_ => new ServerColdReviewPackageExtractor());
        services.TryAddSingleton<IToolGatewayPort>(_ => new DefaultToolGateway());
        services.TryAddSingleton<IWorkerModelRegistry>(_ => new WorkerModelRegistry(options.Models.GlobalTrustLevel));

        services.TryAddSingleton<IWorkerStore>(sp =>
        {
            var storage = sp.GetRequiredService<WorkerStorageOptions>();
            var clock = sp.GetRequiredService<TimeProvider>();
            return storage.Provider switch
            {
                WorkerDatabaseProvider.Sqlite => new SqliteWorkerStore(storage, clock),
                WorkerDatabaseProvider.PostgreSql => new PostgresWorkerStoreAdapter(
                    sp.GetRequiredService<IPostgresConnectionFactory>(), clock),
                _ => throw new InvalidOperationException("Unsupported Worker storage provider.")
            };
        });
        services.TryAddSingleton<IAgentStoragePort>(sp =>
            new WorkerCoreStorageAdapter(sp.GetRequiredService<IWorkerStore>(), sp.GetRequiredService<TimeProvider>()));

        // F-3 Blind Secret Vault & Active Call Coordinator (R-4, R-8, R-9)
        services.TryAddSingleton<WorkerActiveCallRegistry>();
        services.TryAddSingleton<IKekProvider>(sp =>
            WorkerKekProviderFactory.ResolveFromOptions(sp.GetRequiredService<WorkerKeyEncryptionOptions>()));
        services.TryAddSingleton<EnvelopeSecretVault>();
        services.TryAddSingleton<ISecretVaultPort>(sp => sp.GetRequiredService<EnvelopeSecretVault>());

        // Auth & Model client
        services.TryAddSingleton<JwtTokenService>();
        services.TryAddSingleton<WorkerTokenAuthenticator>();
        services.TryAddSingleton<ITokenExchangeClient>(sp =>
            new HttpTokenExchangeClient(sp.GetRequiredService<TokenExchangeClientOptions>(), null, sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IRoutedModelClient, HttpRoutedModelClient>();
        services.TryAddSingleton<ICoreModelClient>(sp => options.Models.GlobalEndpoint is { } endpoint
            ? new HttpCoreModelClient(endpoint, sp.GetRequiredService<IRoutedModelClient>())
            : new UnconfiguredCoreModelClient());

        // F-3 Control Plane services (Model Pool, Unified Skills Catalog, Layered System Prompt Profiles)
        services.TryAddSingleton<WorkerModelPoolService>();
        services.TryAddSingleton<WorkerSkillCatalogService>();
        services.TryAddSingleton<WorkerProfileService>();

        // F-4 Enterprise Controlled MCP Gateway, Confirmation Cards & Two-State Account Lifecycle
        services.TryAddSingleton<IEnterpriseMcpHttpClient>(_ => new HttpEnterpriseMcpClient());
        services.TryAddSingleton<EnterpriseMcpGateway>();
        services.TryAddSingleton<WorkerEventBus>(sp =>
            new WorkerEventBus(sp.GetRequiredService<WorkerEventBusOptions>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<WorkerConfirmationCardService>();
        services.TryAddSingleton<WorkerAccessChangeSignal>();
        services.TryAddSingleton<SessionOccupancy>();
        services.AddHostedService<WorkerStartupRecoveryService>();
        services.AddHostedService<WorkerEventBusSweeper>();
        services.AddHostedService<WorkerMemoryArchiveSweeper>();

        // F-5 Phase 2: Personal MCP Governance (connect-time IP check), Optional BYOK, Scheduled Routines & Embed Auth
        services.TryAddSingleton<IDnsResolver, SystemDnsResolver>();
        services.TryAddSingleton<ITcpSocketConnector, SystemTcpSocketConnector>();
        services.TryAddSingleton<PersonalMcpGateway>();
        services.TryAddSingleton<WorkerByokService>();
        services.TryAddSingleton<IEmploymentStatusClient>(sp => options.EmploymentStatus.CreateClient(sp.GetRequiredService<IWorkerStore>()));
        services.TryAddSingleton<WorkerEmbedAuthService>();

        // F-1 / F-2 / M11 Runtime services (with optional sensitivity-gated vector provider, disabled by default)
        services.TryAddSingleton<IEmbeddingProviderPort>(sp =>
            new HttpEmbeddingProvider(sp.GetRequiredService<WorkerMemoryVectorOptions>()));
        services.TryAddSingleton<WorkerMemoryService>(sp => new WorkerMemoryService(
            sp.GetRequiredService<IWorkerStore>(),
            sp.GetRequiredService<WorkerEventBus>(),
            sp.GetService<IEmbeddingProviderPort>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<WorkerMemoryVectorOptions>(),
            sp.GetService<WorkerModelPoolService>(),
            sp.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default,
            sp.GetRequiredService<WorkerActiveCallRegistry>()));
        services.TryAddSingleton<WorkerSessionService>();
        services.TryAddSingleton<WorkerAgUiService>();
        services.TryAddSingleton<WorkerColdReviewService>();
        services.TryAddSingleton<WorkerLifecycleService>();
        services.TryAddSingleton(options.Routines);
        services.TryAddSingleton<WorkerRoutineService>();
        services.AddHostedService<WorkerRoutineScheduler>();

        return services;
    }

    public static IEndpointRouteBuilder MapLongeWorkerEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Eagerly resolve WorkerProfileService so skill catalog capacity callback is wired at startup.
        _ = app.ServiceProvider.GetRequiredService<WorkerProfileService>();
        // R-8 §1: Resolve the master key now, so an unusable or forbidden one stops startup rather than the first secret.
        _ = app.ServiceProvider.GetRequiredService<IKekProvider>();

        // R-9: the account was suspended or offboarded after the request was authorized; the store refused the late write.
        var routes = app.MapGroup(string.Empty);
        routes.AddEndpointFilter(async (ctx, next) =>
        {
            try
            {
                return await next(ctx).ConfigureAwait(false);
            }
            catch (AgentCoreException ex) when (ex.Code == "SECRET_SHAPE_BLOCKED")
            {
                return Results.Json(new { errorCode = ex.Code, message = ex.Message }, CoreDigest.Json, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (AgentCoreException ex) when (ex.Code == SqliteWorkerStore.AccountInactiveCode)
            {
                return Results.Json(new { errorCode = ex.Code, message = ex.Message }, CoreDigest.Json, statusCode: StatusCodes.Status401Unauthorized);
            }
        });

        app.MapGet("/healthz", (IWorkerStore store) =>
            Results.Ok(new { status = "ok", provider = store.Provider.ToString().ToLowerInvariant() }));

        MapDataPlaneEndpoints(routes);
        MapAdminPlaneEndpoints(app);
        MapEmbeddableWorkbenchEndpoints(app);
        return app;
    }

    private static IResult ProfileNotFound() =>
        Results.Json(new { errorCode = "PROFILE_NOT_FOUND", message = "配置不存在。" }, CoreDigest.Json, statusCode: StatusCodes.Status404NotFound);

    private static void MapDataPlaneEndpoints(IEndpointRouteBuilder app)
    {
        // M17 (#400, #401, R-15..R-17): Optional AG-UI 1.0 read-only protocol entry (default disabled -> 503 AGUI_DISABLED).
        app.MapPost("/v1/ag-ui", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerAgUiService agUi,
            CancellationToken ct) =>
        {
            await agUi.HandleRunAsync(ctx, auth, ct).ConfigureAwait(false);
        });

        app.MapGet("/v1/ag-ui/runs/{threadId}/{runId}", async (
            HttpContext ctx,
            string threadId,
            string runId,
            WorkerTokenAuthenticator auth,
            WorkerAgUiService agUi,
            CancellationToken ct) =>
        {
            await agUi.HandleGetRunReceiptAsync(ctx, threadId, runId, auth, ct).ConfigureAwait(false);
        });

        app.MapPost("/v1/ag-ui/runs/{threadId}/{runId}/stop", async (
            HttpContext ctx,
            string threadId,
            string runId,
            WorkerTokenAuthenticator auth,
            WorkerAgUiService agUi,
            CancellationToken ct) =>
        {
            await agUi.HandleStopRunAsync(ctx, threadId, runId, auth, ct).ConfigureAwait(false);
        });

        // Sessions
        app.MapPost("/v1/sessions", async (
            HttpContext ctx,
            CreateSessionRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionCreate, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.CreateSessionAsync(a.Principal!, body ?? new CreateSessionRequest(), ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionList, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.ListSessionsAsync(a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions/search", async (
            HttpContext ctx,
            string? q,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionSearch, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.SearchSessionsAsync(a.Principal!, q ?? string.Empty, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions/{id}", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionRead, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.GetSessionAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions/{id}/export", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionExport, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.ExportSessionAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapPut("/v1/sessions/{id}/draft", async (
            HttpContext ctx,
            string id,
            SaveDraftRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionSaveDraft, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.SaveDraftAsync(a.Principal!, id, body, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/turns", async (
            HttpContext ctx,
            string id,
            SubmitTurnRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionSubmitTurn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.SubmitTurnAsync(a.Principal!, id, body, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/stop", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionStop, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);

            StopTurnRequest? body = null;
            if (ctx.Request.ContentLength is > 0 || !string.IsNullOrWhiteSpace(ctx.Request.ContentType))
            {
                try
                {
                    body = await JsonSerializer.DeserializeAsync<StopTurnRequest>(
                        ctx.Request.Body,
                        new JsonSerializerOptions(CoreDigest.Json) { PropertyNameCaseInsensitive = true },
                        ct).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    body = null;
                }
            }

            return ToHttpResult(await sessions.StopTurnAsync(a.Principal!, id, body?.TaskId, body?.RunId, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/fork", async (
            HttpContext ctx,
            string id,
            ForkSessionRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionFork, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.ForkSessionAsync(a.Principal!, id, body ?? new ForkSessionRequest(), ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/compact", async (
            HttpContext ctx,
            string id,
            CompactSessionRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionSubmitTurn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.CompactSessionAsync(a.Principal!, id, body ?? new CompactSessionRequest(), ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/archive", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionArchive, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.ArchiveSessionAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions/{id}/decisions", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionRead, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.ListSessionDecisionsAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/sessions/{id}/decisions/{decisionId}", async (
            HttpContext ctx,
            string id,
            string decisionId,
            SubmitDecisionRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.DecisionApproveOrReject, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.SubmitDecisionAsync(a.Principal!, id, decisionId, body, ct).ConfigureAwait(false));
        });

        // F-5, S-14, A-18: Structured `ask_user` choice interview answer
        app.MapPost("/v1/sessions/{id}/interviews/{interviewId}/answer", async (
            HttpContext ctx,
            string id,
            string interviewId,
            SubmitInterviewAnswerRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.InterviewAnswer, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.SubmitInterviewAnswerAsync(a.Principal!, id, interviewId, body, ct).ConfigureAwait(false));
        });

        // SSE event stream with HarnessProtocol AttachCursor (`Delta` vs `SnapshotResync`, R-2 §2, S-2, A-2)
        app.MapGet("/v1/sessions/{id}/events", async (
            HttpContext ctx,
            string id,
            string? afterSeq,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            WorkerAccessChangeSignal accessChanges,
            WorkerMemoryService memories,
            WorkerEventBusOptions busOptions,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionRead, ct).ConfigureAwait(false);
            if (!a.Succeeded)
            {
                await WriteJsonErrorAsync(ctx, a.Failure!.StatusCode, a.Failure.ErrorCode, a.Failure.Message, ct).ConfigureAwait(false);
                return;
            }

            // R-2 §2: cursor is `epoch:seq` from the standard `Last-Event-ID` header (EventSource auto-reconnect,
            // takes precedence) or the `afterSeq` query. Malformed cursors are rejected explicitly.
            var lastEventId = ctx.Request.Headers["Last-Event-ID"].ToString();
            var rawCursor = string.IsNullOrWhiteSpace(lastEventId) ? afterSeq : lastEventId;
            if (!WorkerEventCursor.TryParse(rawCursor, out var cursor))
            {
                await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "INVALID_EVENT_CURSOR", "事件游标格式应为 `epoch:seq`（R-2）。", ct).ConfigureAwait(false);
                return;
            }

            var attached = await sessions.AttachEventStreamAsync(a.Principal!, id, cursor, ct).ConfigureAwait(false);
            if (!attached.Succeeded || attached.Subscription is null)
            {
                await WriteJsonErrorAsync(ctx, attached.StatusCode, attached.ErrorCode ?? "NOT_FOUND", attached.ErrorMessage ?? "会话不存在。", ct).ConfigureAwait(false);
                return;
            }

            using var subscription = attached.Subscription;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            // R-1, R-9: Opening the stream proves nothing about later. The right to read is checked again before every frame;
            // false ends the stream, and the page reconnects with its cursor after renewing its token.
            async Task<bool> SendAsync(long? seq, string eventType, string dataJson, WorkerSessionEvent? evt = null)
            {
                Task<bool> MayReadAsync() => clock.GetUtcNow() > a.ValidUntilUtc
                    ? Task.FromResult(false)
                    : sessions.MayReadAsync(a.Principal!, id, ct);

                async Task<bool> StartWriteAsync(string payload)
                {
                    if (clock.GetUtcNow() > a.ValidUntilUtc)
                        return false;
                    await WriteSseFrameAsync(ctx.Response, subscription.Epoch, seq, eventType, payload, ct).ConfigureAwait(false);
                    return true;
                }

                return evt?.MemoryReference is not null
                    ? await memories.SendNoticeAsync(a.Principal!, evt, MayReadAsync, StartWriteAsync, ct).ConfigureAwait(false)
                    : await MayReadAsync().ConfigureAwait(false) && await StartWriteAsync(dataJson).ConfigureAwait(false);
            }

            try
            {
                long lastSentSeq = 0;
                if (subscription.Mode == WorkerCursorMode.SnapshotResync)
                {
                    var resyncJson = JsonSerializer.Serialize(new
                    {
                        mode = "SnapshotResync",
                        epoch = subscription.Epoch,
                        headEventSeq = subscription.CurrentHeadSeq,
                        snapshot = attached.Snapshot
                    }, CoreDigest.Json);
                    if (!await SendAsync(subscription.CurrentHeadSeq, "snapshot.resync", resyncJson).ConfigureAwait(false))
                        return;
                    lastSentSeq = subscription.CurrentHeadSeq;
                }
                else
                {
                    var attachJson = JsonSerializer.Serialize(new
                    {
                        mode = "Delta",
                        epoch = subscription.Epoch,
                        afterSeq = cursor.Seq,
                        headEventSeq = subscription.CurrentHeadSeq
                    }, CoreDigest.Json);
                    if (!await SendAsync(null, "cursor.attached", attachJson).ConfigureAwait(false))
                        return;

                    foreach (var evt in subscription.BackfillEvents)
                    {
                        if (!await SendAsync(evt.EventSeq, evt.EventType, evt.DataJson, evt).ConfigureAwait(false))
                            return;
                        lastSentSeq = evt.EventSeq;
                        if (evt.EventSeq == subscription.CurrentHeadSeq && IsTerminalPhishingBlockEvent(evt.EventType, evt.DataJson))
                            return;
                    }
                }

                while (true)
                {
                    // Taken before the checks below, so a change during them ends the wait at once.
                    var accessChanged = accessChanges.Next;
                    while (subscription.LiveEvents.TryRead(out var evt))
                    {
                        if (evt.EventSeq <= lastSentSeq)
                            continue;
                        if (!await SendAsync(evt.EventSeq, evt.EventType, evt.DataJson, evt).ConfigureAwait(false))
                            return;
                        lastSentSeq = evt.EventSeq;
                        if (IsTerminalPhishingBlockEvent(evt.EventType, evt.DataJson))
                            return;
                    }
                    var remaining = a.ValidUntilUtc - clock.GetUtcNow();
                    if (remaining < TimeSpan.Zero || !await sessions.MayReadAsync(a.Principal!, id, ct).ConfigureAwait(false))
                        return;

                    // Wakes for the next event, an access change, the heartbeat or the end of the token, whichever is first.
                    var heartbeat = busOptions.StreamHeartbeatInterval;
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var hasEvent = subscription.LiveEvents.WaitToReadAsync(wait.Token).AsTask();
                    var timer = Task.Delay(remaining < heartbeat ? remaining + TimeSpan.FromMilliseconds(10) : heartbeat, wait.Token);
                    var woken = await Task.WhenAny(hasEvent, accessChanged, timer).ConfigureAwait(false);
                    var ended = woken == hasEvent && !await hasEvent.ConfigureAwait(false);
                    await wait.CancelAsync().ConfigureAwait(false);
                    if (ended)
                        return;
                    if (woken == timer)
                    {
                        ct.ThrowIfCancellationRequested();
                        await ctx.Response.Body.WriteAsync(": ping\n\n"u8.ToArray(), ct).ConfigureAwait(false);
                        await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // S-2: Client SSE disconnect cleanly terminates ONLY this HTTP stream; background turn keeps running.
            }
        });

        // Attachments
        app.MapPost("/v1/sessions/{id}/attachments", async (
            HttpContext ctx,
            string id,
            UploadAttachmentRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.AttachmentUpload, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.UploadAttachmentAsync(a.Principal!, id, body, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/sessions/{id}/attachments/{attId}", async (
            HttpContext ctx,
            string id,
            string attId,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.AttachmentRead, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var outcome = await sessions.GetAttachmentAsync(a.Principal!, id, attId, ct).ConfigureAwait(false);
            if (!outcome.Succeeded || outcome.Value is null)
                return Results.Json(new { errorCode = outcome.ErrorCode, message = outcome.ErrorMessage }, CoreDigest.Json, statusCode: outcome.StatusCode);

            var att = outcome.Value;
            return Results.Json(new
            {
                attachmentId = att.AttachmentId,
                sessionId = att.SessionId,
                fileName = att.FileName,
                contentType = att.ContentType,
                sha256 = att.Sha256,
                sensitivityLevel = att.SensitivityLevel,
                contentBase64 = Convert.ToBase64String(att.ContentBytes)
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapDelete("/v1/sessions/{id}/attachments/{attId}", async (
            HttpContext ctx,
            string id,
            string attId,
            WorkerTokenAuthenticator auth,
            WorkerSessionService sessions,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.AttachmentErase, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await sessions.EraseAttachmentAsync(a.Principal!, id, attId, ct).ConfigureAwait(false));
        });

        // Server Independent Cold Review (F-2, D-90 Q3 A, R-3 §4, R-7, A-6)
        app.MapPost("/v1/sessions/{id}/cold-review", async (
            HttpContext ctx,
            string id,
            WorkerColdReviewRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerColdReviewService coldReview,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.ColdReviewTrigger, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var outcome = await coldReview.RunColdReviewAsync(a.Principal!, id, body ?? new WorkerColdReviewRequest(), ct).ConfigureAwait(false);
            if (!outcome.Succeeded)
                return Results.Json(new { errorCode = outcome.ErrorCode, message = outcome.ErrorMessage }, CoreDigest.Json, statusCode: outcome.StatusCode);

            return Results.Json(new
            {
                reviewText = outcome.ReviewText,
                reviewerModelAlias = outcome.ReviewerModelAlias,
                effectiveWatermark = outcome.EffectiveWatermark,
                package = outcome.Package
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // Personal Memory (F-2, R-1 §4, R-3, A-4, A-5, A-6)
        app.MapGet("/v1/memories", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryList, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var items = await memories.ListAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(items, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/memories", async (
            HttpContext ctx,
            CreateManualMemoryRequest body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.CreateManualAsync(
                a.Principal!,
                body.Content,
                body.SensitivityLevel,
                body.SourceSessionId,
                body.Category,
                body.Pinned,
                body.TimeZoneId,
                ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(res.Memory, CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapPatch("/v1/memories/{id}", async (
            HttpContext ctx,
            string id,
            UpdateMemoryRequest body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.UpdateAsync(
                a.Principal!,
                id,
                body.Content,
                body.Category,
                body.Pinned,
                body.SensitivityLevel,
                body.TimeZoneId,
                ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(res.Memory, CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapDelete("/v1/memories/{id}", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryDelete, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.UndoOrDeleteAsync(a.Principal!, id, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(new { deleted = true, memoryId = id }, CoreDigest.Json, statusCode: StatusCodes.Status200OK)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapPost("/v1/memories/{id}/undo", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryDelete, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.UndoOrDeleteAsync(a.Principal!, id, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(new { undone = true, memoryId = id }, CoreDigest.Json, statusCode: StatusCodes.Status200OK)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapGet("/v1/memories/export", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryExport, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var pkg = await memories.ExportAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(pkg, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/v1/memories/preferences", async (
            HttpContext ctx,
            UpdateMemoryPreferencesRequest body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var updated = await memories.SetAutoSavePreferenceAsync(a.Principal!, body.AutoSaveEnabled, ct).ConfigureAwait(false);
            return Results.Json(new { autoSaveEnabled = updated.AutoSaveMemory }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // M11 (#216): Pending candidate queue, conservative consolidation, and 30-day soft archive restore (strictly (T, C, A)).
        app.MapGet("/v1/memories/candidates", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryList, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await memories.ListCandidatesAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/memories/candidates/{id}/promote", async (
            HttpContext ctx,
            string id,
            PromoteCandidateHttpRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var req = body ?? new PromoteCandidateHttpRequest();
            var res = await memories.PromoteCandidateAsync(
                a.Principal!, id, req.Content, req.Category, req.Pinned, req.SensitivityLevel, req.TimeZoneId, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(res.PromotedMemory, CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapDelete("/v1/memories/candidates/{id}", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryDelete, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.IgnoreCandidateAsync(a.Principal!, id, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(new { ignored = true, candidateId = id }, CoreDigest.Json, statusCode: StatusCodes.Status200OK)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapPost("/v1/memories/consolidate", async (
            HttpContext ctx,
            ConsolidateMemoriesHttpRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.ConsolidateAsync(a.Principal!, body?.ModelAlias, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(res, CoreDigest.Json, statusCode: StatusCodes.Status200OK)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: StatusCodes.Status400BadRequest);
        });

        app.MapGet("/v1/memories/archive", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryList, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var batches = await memories.ListArchivedBatchesAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(batches, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/memories/archive/{batchId}/restore", async (
            HttpContext ctx,
            string batchId,
            RestoreArchiveBatchHttpRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerMemoryService memories,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.MemoryWrite, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await memories.RestoreBatchAsync(a.Principal!, batchId, body?.ConfirmModifiedDiff == true, ct).ConfigureAwait(false);
            return res.Succeeded
                ? Results.Json(res, CoreDigest.Json, statusCode: StatusCodes.Status200OK)
                : Results.Json(res, CoreDigest.Json, statusCode: StatusCodes.Status409Conflict);
        });

        // Visible logical model catalog (R-1, R-7, R-8, A-10 — NEVER exposes upstream keys or internal URLs!)
        app.MapGet("/v1/models", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService modelPool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SelectLogicalModelAlias, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await modelPool.ListVisibleAliasesForDataPlaneAsync(a.Principal!.Principal.TenantId, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // Visible Skills catalog (F-3, R-4, R-6, S-8, A-8 — exposes resident always_on + manual '/' skills & revision/digest)
        app.MapGet("/v1/skills", async (
            HttpContext ctx,
            string? profileId,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SelectLogicalModelAlias, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var profile = await profiles.FindEffectiveProfileAsync(a.Principal!.Principal.TenantId, profileId, ct).ConfigureAwait(false);
            if (profile is null)
                return ProfileNotFound();
            var view = await skills.GetDataPlaneCatalogViewAsync(profile, ct).ConfigureAwait(false);
            return Results.Json(view, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // --- F-5 Phase 2: Cookieless Cross-Site One-Time Embed Ticket Exchange (S-14, A-18) ---
        app.MapPost("/v1/embed/exchange", async (
            HttpContext ctx,
            EmbedExchangeRequest body,
            WorkerEmbedAuthService embedAuth,
            CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Pragma = "no-cache";
            var outcome = await embedAuth.ExchangeTicketAsync(ctx, body, ct).ConfigureAwait(false);
            return ToHttpResult(outcome);
        });

        // --- F-5 Phase 2: Scheduled Routines (S-12, R-11, A-15, A-16) ---
        app.MapPost("/v1/routines/draft", async (
            HttpContext ctx,
            DraftRoutineRequest body,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.DraftAsync(a.Principal!, body, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/routines/{id}/confirm", async (
            HttpContext ctx,
            string id,
            ConfirmRoutineRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.ConfirmAsync(a.Principal!, id, body, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/routines", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await routines.ListAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/routines/{id}/pause", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.PauseAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/routines/{id}/resume", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.ResumeAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapDelete("/v1/routines/{id}", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.DeleteAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        app.MapGet("/v1/routines/{id}/runs", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.RoutineManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.ListRunsAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        // --- F-5 Phase 2: Employee Self-Service Personal MCP (S-13, R-12, D-90 Q5 A, A-17) ---
        app.MapGet("/v1/personal-mcp/servers", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await personalMcp.ListServersAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/personal-mcp/servers", async (
            HttpContext ctx,
            RegisterPersonalMcpServerRequest body,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await personalMcp.RegisterServerAsync(a.Principal!, body, ct).ConfigureAwait(false));
        });

        app.MapDelete("/v1/personal-mcp/servers/{serverId}", async (
            HttpContext ctx,
            string serverId,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await personalMcp.DeleteServerAsync(a.Principal!, serverId, ct).ConfigureAwait(false));
        });

        app.MapPost("/v1/personal-mcp/servers/{serverId}/invoke", async (
            HttpContext ctx,
            string serverId,
            InvokePersonalMcpRequest body,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await personalMcp.InvokeAsync(a.Principal!, serverId, body, explicitWatermark: null, ct).ConfigureAwait(false));
        });

        // --- F-5 Phase 2: Optional Employee BYOK (S-13, R-12, A-17, A-13b) ---
        app.MapGet("/v1/byok", async (
            HttpContext ctx,
            WorkerTokenAuthenticator auth,
            WorkerByokService byok,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await byok.ListForAccountAsync(a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/v1/byok", async (
            HttpContext ctx,
            RegisterByokModelRequest body,
            WorkerTokenAuthenticator auth,
            WorkerByokService byok,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await byok.RegisterAsync(a.Principal!, body, ct).ConfigureAwait(false));
        });

        app.MapDelete("/v1/byok/{id}", async (
            HttpContext ctx,
            string id,
            WorkerTokenAuthenticator auth,
            WorkerByokService byok,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.PersonalMcpManageOwn, ct).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await byok.DeleteAsync(a.Principal!, id, ct).ConfigureAwait(false));
        });

        // Explicit data-plane whitelist denial gates for desktop-host-only / provider / secret ops (A-1, R-1 §5)
        app.MapPost("/v1/desktop/directory-grant", async (HttpContext ctx, WorkerTokenAuthenticator auth, CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.DesktopProjectDirectoryGrant, ct).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "OPERATION_DENIED", "禁止操作。"));
        });

        app.MapPut("/v1/providers", async (HttpContext ctx, WorkerTokenAuthenticator auth, CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.AdminModelPoolManage, ct).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "OPERATION_DENIED", "禁止操作。"));
        });

        app.MapPut("/v1/secrets", async (HttpContext ctx, WorkerTokenAuthenticator auth, CancellationToken ct) =>
        {
            var a = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.AdminSecretWrite, ct).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "OPERATION_DENIED", "禁止操作。"));
        });
    }

    private static void MapAdminPlaneEndpoints(IEndpointRouteBuilder app)
    {
        // --- Policies: crossClientSessionRead (R-1 §4 / R-4 / D-90 Q2) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/policies/cross-client-session-read", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            IWorkerStore store,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            // R-4 / R-10: reads never create tenant rows; an unseen tenant reports the minimal-exposure default
            // (crossClientSessionRead = false, D-90 engineering default ①) with configRevision 0.
            var tenant = await store.GetTenantAsync(tenantId, ct).ConfigureAwait(false);
            if (tenant is null)
            {
                return Results.Json(new
                {
                    tenantId,
                    crossClientSessionRead = false,
                    configRevision = 0L,
                    updatedAtUtc = (DateTimeOffset?)null
                }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
            }

            return Results.Json(new
            {
                tenantId = tenant.TenantId,
                crossClientSessionRead = tenant.CrossClientSessionRead,
                configRevision = tenant.ConfigRevision,
                updatedAtUtc = tenant.UpdatedAtUtc
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/policies/cross-client-session-read", async (
            HttpContext ctx,
            string tenantId,
            SetCrossClientSessionReadRequest body,
            WorkerTokenAuthenticator auth,
            IWorkerStore store,
            WorkerAccessChangeSignal accessChanges,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var tenant = await store.SetCrossClientSessionReadAsync(tenantId, body.Enabled, ct).ConfigureAwait(false);
            accessChanges.Raise();
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: a.Principal!.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: a.Principal.AdminId,
                Action: "policy.cross_client_session_read.set",
                TargetRef: $"tenant:{tenantId}",
                Outcome: body.Enabled ? "enabled" : "disabled",
                DetailsJson: JsonSerializer.Serialize(new { enabled = body.Enabled, configRevision = tenant.ConfigRevision }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

            return Results.Json(new
            {
                tenantId = tenant.TenantId,
                crossClientSessionRead = tenant.CrossClientSessionRead,
                configRevision = tenant.ConfigRevision,
                updatedAtUtc = tenant.UpdatedAtUtc
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // --- F-3 Blind Secret Vault (write-only, zero plaintext echo, immediate cancel on rotate, R-8, A-10) ---
        app.MapPut("/admin/v1/tenants/{tenantId}/secrets/{slot}", async (
            HttpContext ctx,
            string tenantId,
            string slot,
            WriteSecretRequest body,
            WorkerTokenAuthenticator auth,
            EnvelopeSecretVault vault,
            IWorkerStore store,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSecretWrite).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            if (string.IsNullOrWhiteSpace(body.Value))
                return Results.Json(new { errorCode = "EMPTY_SECRET", message = "凭据内容不能为空。" }, CoreDigest.Json, statusCode: StatusCodes.Status400BadRequest);

            var scope = new SecretScope(tenantId, EnvelopeSecretVault.TenantSystemAccountId, slot);
            // R-4 §2, R-8: Overwriting a key in use counts as rotating it; calls still using the old one stop.
            var cancelled = await vault.RotateSecretAsync(scope, CoreDigest.Utf8.GetBytes(body.Value), ct).ConfigureAwait(false);

            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: a.Principal!.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: a.Principal.AdminId,
                Action: "secret.write",
                TargetRef: $"secret:{slot}",
                Outcome: "stored",
                DetailsJson: JsonSerializer.Serialize(new { slot, stored = true, cancelledActiveCalls = cancelled }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

            return Results.Json(new { slot, configured = true }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/secrets/{slot}/rotate", async (
            HttpContext ctx,
            string tenantId,
            string slot,
            WriteSecretRequest body,
            WorkerTokenAuthenticator auth,
            EnvelopeSecretVault vault,
            IWorkerStore store,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSecretWrite).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            if (string.IsNullOrWhiteSpace(body.Value))
                return Results.Json(new { errorCode = "EMPTY_SECRET", message = "新凭据内容不能为空。" }, CoreDigest.Json, statusCode: StatusCodes.Status400BadRequest);

            var scope = new SecretScope(tenantId, EnvelopeSecretVault.TenantSystemAccountId, slot);
            var cancelled = await vault.RotateSecretAsync(scope, CoreDigest.Utf8.GetBytes(body.Value), ct).ConfigureAwait(false);

            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: a.Principal!.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: a.Principal.AdminId,
                Action: "secret.rotate",
                TargetRef: $"secret:{slot}",
                Outcome: "rotated",
                DetailsJson: JsonSerializer.Serialize(new { slot, cancelledActiveCalls = cancelled }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

            return Results.Json(new { slot, rotated = true, cancelledActiveCalls = cancelled }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapDelete("/admin/v1/tenants/{tenantId}/secrets/{slot}", async (
            HttpContext ctx,
            string tenantId,
            string slot,
            WorkerTokenAuthenticator auth,
            EnvelopeSecretVault vault,
            IWorkerStore store,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSecretWrite).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var scope = new SecretScope(tenantId, EnvelopeSecretVault.TenantSystemAccountId, slot);
            await vault.DeleteSecretAsync(scope, ct).ConfigureAwait(false);
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: a.Principal!.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: a.Principal.AdminId,
                Action: "secret.delete",
                TargetRef: $"secret:{slot}",
                Outcome: "deleted",
                DetailsJson: JsonSerializer.Serialize(new { slot }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
            return Results.Json(new { slot, deleted = true }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/secrets/{slot}/status", async (
            HttpContext ctx,
            string tenantId,
            string slot,
            WorkerTokenAuthenticator auth,
            EnvelopeSecretVault vault,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSecretWrite).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var exists = await vault.HasSecretAsync(new SecretScope(tenantId, EnvelopeSecretVault.TenantSystemAccountId, slot), ct).ConfigureAwait(false);
            return Results.Json(new { slot, configured = exists }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // --- F-3 Layered System Prompt & Agent Profiles (R-4, R-5, A-7) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/profiles", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminProfileManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await profiles.ListProfilesAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/profiles/{profileId}", async (
            HttpContext ctx,
            string tenantId,
            string profileId,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminProfileManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var profile = await profiles.FindEffectiveProfileAsync(tenantId, profileId, ct).ConfigureAwait(false);
            if (profile is null)
                return ProfileNotFound();
            return Results.Json(profile, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/profiles/{profileId}/revisions", async (
            HttpContext ctx,
            string tenantId,
            string profileId,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminProfileManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var revs = await profiles.ListRevisionsAsync(tenantId, profileId, ct).ConfigureAwait(false);
            return Results.Json(revs, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/profiles/{profileId}/preview", async (
            HttpContext ctx,
            string tenantId,
            string profileId,
            ProfileProposalRequest body,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSystemPromptPublish).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await profiles.PreviewDiffAsync(tenantId, profileId, body, ct).ConfigureAwait(false));
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/profiles/{profileId}/publish", async (
            HttpContext ctx,
            string tenantId,
            string profileId,
            ProfileProposalRequest body,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSystemPromptPublish).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await profiles.PublishAsync(tenantId, profileId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/profiles/{profileId}/rollback", async (
            HttpContext ctx,
            string tenantId,
            string profileId,
            RollbackProfileRequest? body,
            WorkerTokenAuthenticator auth,
            WorkerProfileService profiles,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSystemPromptPublish).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await profiles.RollbackAsync(tenantId, profileId, body?.TargetRevision, a.Principal!, ct).ConfigureAwait(false));
        });

        // --- F-3 Unified Skills Catalog (R-4, R-6, A-8, A-9) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/skills", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSkillCatalogManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var snap = await skills.GetActiveCatalogSnapshotAsync(tenantId, ct).ConfigureAwait(false);
            var all = await skills.ListAllPackagesAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(new { revision = snap.Revision, digest = snap.Digest, skills = all }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/skills", async (
            HttpContext ctx,
            string tenantId,
            ImportSkillRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSkillCatalogManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await skills.ImportOrUpdateSkillAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/skills/{skillId}/enabled", async (
            HttpContext ctx,
            string tenantId,
            string skillId,
            SetSkillEnabledRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSkillCatalogManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await skills.SetSkillEnabledAsync(tenantId, skillId, body.Enabled, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapDelete("/admin/v1/tenants/{tenantId}/skills/{skillId}", async (
            HttpContext ctx,
            string tenantId,
            string skillId,
            WorkerTokenAuthenticator auth,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSkillCatalogManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await skills.RemoveSkillAsync(tenantId, skillId, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/skills/rollback", async (
            HttpContext ctx,
            string tenantId,
            RollbackSkillCatalogRequest body,
            WorkerTokenAuthenticator auth,
            WorkerSkillCatalogService skills,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminSkillCatalogManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await skills.RollbackCatalogAsync(tenantId, body.TargetRevision, a.Principal!, ct).ConfigureAwait(false));
        });

        // --- F-3 Unified Model Pool (R-7, R-8, A-10 — NEVER echoes raw secrets or raw internal endpoint URLs!) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/model-pool/providers", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var providers = await pool.ListProvidersAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(providers.Select(SanitizeProviderView).ToArray(), CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/model-pool/providers/{providerId}", async (
            HttpContext ctx,
            string tenantId,
            string providerId,
            UpsertModelProviderRequest body,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await pool.UpsertProviderAsync(tenantId, providerId, body, a.Principal!, ct).ConfigureAwait(false);
            return res.Succeeded && res.Value is not null
                ? Results.Json(SanitizeProviderView(res.Value), CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/model-pool/providers/{providerId}/disable", async (
            HttpContext ctx,
            string tenantId,
            string providerId,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await pool.SetProviderEnabledAsync(tenantId, providerId, enabled: false, a.Principal!, ct).ConfigureAwait(false);
            return res.Succeeded && res.Value is not null
                ? Results.Json(SanitizeProviderView(res.Value), CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/model-pool/providers/{providerId}/enable", async (
            HttpContext ctx,
            string tenantId,
            string providerId,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var res = await pool.SetProviderEnabledAsync(tenantId, providerId, enabled: true, a.Principal!, ct).ConfigureAwait(false);
            return res.Succeeded && res.Value is not null
                ? Results.Json(SanitizeProviderView(res.Value), CoreDigest.Json, statusCode: res.StatusCode)
                : Results.Json(new { errorCode = res.ErrorCode, message = res.ErrorMessage }, CoreDigest.Json, statusCode: res.StatusCode);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/model-pool/sources", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var sources = await pool.ListSourcesAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(sources, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/model-pool/sources/{sourceId}", async (
            HttpContext ctx,
            string tenantId,
            string sourceId,
            UpsertModelSourceRequest body,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await pool.UpsertSourceAsync(tenantId, sourceId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/model-pool/aliases", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var aliases = await pool.ListAliasesAdminAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(aliases, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/model-pool/aliases/{aliasId}", async (
            HttpContext ctx,
            string tenantId,
            string aliasId,
            UpsertModelAliasRequest body,
            WorkerTokenAuthenticator auth,
            WorkerModelPoolService pool,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminModelPoolManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await pool.UpsertAliasAsync(tenantId, aliasId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        // --- F-4 Enterprise Controlled MCP Gateway (R-2, R-7, R-8, A-11, A-12) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/enterprise-mcp/tools", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            EnterpriseMcpGateway gateway,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminEnterpriseMcpManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var tools = await gateway.ListToolsAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(tools, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/enterprise-mcp/tools", async (
            HttpContext ctx,
            string tenantId,
            RegisterEnterpriseMcpToolRequest body,
            WorkerTokenAuthenticator auth,
            EnterpriseMcpGateway gateway,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminEnterpriseMcpManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await gateway.RegisterOrUpdateToolAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/enterprise-mcp/tools/{toolName}/enabled", async (
            HttpContext ctx,
            string tenantId,
            string toolName,
            SetEnterpriseMcpToolEnabledRequest body,
            WorkerTokenAuthenticator auth,
            EnterpriseMcpGateway gateway,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminEnterpriseMcpManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await gateway.SetToolEnabledAsync(tenantId, toolName, body.Enabled, a.Principal!, ct).ConfigureAwait(false));
        });

        // --- F-4 Two-State Account Lifecycle (Suspend / Restore / Offboard, R-9, D-90 Q1 A, A-13a, A-13b) ---
        app.MapPut("/admin/v1/tenants/{tenantId}/accounts/{accountId}", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            UpsertAccountAdminRequest? body,
            WorkerTokenAuthenticator auth,
            IWorkerStore store,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.AccountManage, AgentOperationKind.AdminAccountSuspendOrRestore).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var req = body ?? new UpsertAccountAdminRequest();
            if (req.Status.HasValue || req.AuthGeneration.HasValue)
            {
                return Results.Json(new
                {
                    errorCode = "ACCOUNT_LIFECYCLE_READONLY",
                    message = "账号状态与代次不能在此填写，请使用停用、恢复或离职操作（R-9）。"
                }, CoreDigest.Json, statusCode: StatusCodes.Status400BadRequest);
            }

            var (outcome, account) = await store.ProvisionAccountAsync(tenantId, accountId, req.AutoSaveMemory, ct).ConfigureAwait(false);
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: a.Principal!.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: a.Principal.AdminId,
                Action: outcome == AccountProvisionOutcome.Created ? "account.create" : "account.update",
                TargetRef: $"account:{accountId}",
                Outcome: outcome == AccountProvisionOutcome.RefusedOffboarded ? "refused_offboarded" : "ok",
                DetailsJson: JsonSerializer.Serialize(new { accountId, autoSaveMemory = req.AutoSaveMemory }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

            if (outcome == AccountProvisionOutcome.RefusedOffboarded)
            {
                return Results.Json(new
                {
                    errorCode = "ACCOUNT_OFFBOARDED",
                    message = "账号已离职，离职不可撤销（R-9）。"
                }, CoreDigest.Json, statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(new
            {
                tenantId = account.TenantId,
                accountId = account.AccountId,
                status = account.Status.ToString().ToLowerInvariant(),
                authGeneration = account.AuthGeneration,
                dataRetained = account.DataRetained,
                updatedAtUtc = account.UpdatedAtUtc
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/accounts/{accountId}", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            WorkerTokenAuthenticator auth,
            IWorkerStore store,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.AccountManage, AgentOperationKind.AdminAccountSuspendOrRestore).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var account = await store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
            if (account is null)
                return Results.Json(new { errorCode = "NOT_FOUND", message = "账号不存在。" }, CoreDigest.Json, statusCode: StatusCodes.Status404NotFound);

            return Results.Json(new
            {
                tenantId = account.TenantId,
                accountId = account.AccountId,
                status = account.Status.ToString().ToLowerInvariant(),
                authGeneration = account.AuthGeneration,
                dataRetained = account.DataRetained,
                updatedAtUtc = account.UpdatedAtUtc
            }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/accounts/{accountId}/suspend", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            WorkerTokenAuthenticator auth,
            WorkerLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.AccountManage, AgentOperationKind.AdminAccountSuspendOrRestore).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await lifecycle.SuspendAccountAsync(tenantId, accountId, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/accounts/{accountId}/restore", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            WorkerTokenAuthenticator auth,
            WorkerLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.AccountManage, AgentOperationKind.AdminAccountSuspendOrRestore).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await lifecycle.RestoreAccountAsync(tenantId, accountId, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/accounts/{accountId}/offboard", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            WorkerTokenAuthenticator auth,
            WorkerLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.AccountManage, AgentOperationKind.AdminAccountOffboard).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await lifecycle.OffboardAccountAsync(tenantId, accountId, a.Principal!, ct).ConfigureAwait(false));
        });

        // --- F-5 Phase 2 Admin Policies: Routines, Personal MCP, BYOK, Embed Origins (R-4, R-11, R-12, S-12..S-14) ---
        app.MapGet("/admin/v1/tenants/{tenantId}/policies/routines", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var policy = await routines.GetPolicyAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(policy, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/policies/routines", async (
            HttpContext ctx,
            string tenantId,
            SetTenantRoutinePolicyRequest body,
            WorkerTokenAuthenticator auth,
            WorkerRoutineService routines,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await routines.SetPolicyAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/policies/personal-mcp", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var policy = await personalMcp.GetPolicyAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(policy, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/policies/personal-mcp", async (
            HttpContext ctx,
            string tenantId,
            SetPersonalMcpPolicyRequest body,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var updated = await personalMcp.SetPolicyAsync(tenantId, body.Enabled, a.Principal!, ct).ConfigureAwait(false);
            return Results.Json(updated, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/personal-mcp/exceptions", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var list = await personalMcp.ListExceptionsAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(list, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/admin/v1/tenants/{tenantId}/personal-mcp/exceptions", async (
            HttpContext ctx,
            string tenantId,
            AddPersonalMcpExceptionRequest body,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await personalMcp.AddExceptionAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapDelete("/admin/v1/tenants/{tenantId}/personal-mcp/exceptions/{exceptionId}", async (
            HttpContext ctx,
            string tenantId,
            string exceptionId,
            WorkerTokenAuthenticator auth,
            PersonalMcpGateway personalMcp,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await personalMcp.DeleteExceptionAsync(tenantId, exceptionId, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/policies/byok", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerByokService byok,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var policy = await byok.GetPolicyAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(policy, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/policies/byok", async (
            HttpContext ctx,
            string tenantId,
            SetByokPolicyRequest body,
            WorkerTokenAuthenticator auth,
            WorkerByokService byok,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await byok.SetPolicyAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/policies/embed-origins", async (
            HttpContext ctx,
            string tenantId,
            WorkerTokenAuthenticator auth,
            WorkerEmbedAuthService embedAuth,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var origins = await embedAuth.ListOriginsAsync(tenantId, ct).ConfigureAwait(false);
            return Results.Json(new { tenantId, origins }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        app.MapPut("/admin/v1/tenants/{tenantId}/policies/embed-origins", async (
            HttpContext ctx,
            string tenantId,
            SetEmbedOriginsRequest body,
            WorkerTokenAuthenticator auth,
            WorkerEmbedAuthService embedAuth,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminBoundarySwitchManage).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            return ToHttpResult(await embedAuth.ReplaceOriginsAsync(tenantId, body, a.Principal!, ct).ConfigureAwait(false));
        });

        // R-1 §2 / R-10 / A-14: Sanitized tenant-scoped audit metadata ONLY
        app.MapGet("/admin/v1/tenants/{tenantId}/audit", async (
            HttpContext ctx,
            string tenantId,
            int? limit,
            WorkerTokenAuthenticator auth,
            IWorkerStore store,
            CancellationToken ct) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ConfigManage, AgentOperationKind.AdminAuditRead).ConfigureAwait(false);
            if (!a.Succeeded) return FailResult(a.Failure!);
            var logs = await store.ListAuditLogsAsync(tenantId, limit ?? 100, ct).ConfigureAwait(false);
            return Results.Json(logs, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });

        // R-10 / A-14: Explicit admin privacy denial endpoints (user session content, drafts, and personal memories ALWAYS 403)
        app.MapGet("/admin/v1/tenants/{tenantId}/sessions/{id}", async (
            HttpContext ctx,
            string tenantId,
            string id,
            WorkerTokenAuthenticator auth) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ReadUserSessionContent).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "ADMIN_PRIVACY_DENIED", "禁止管理员读取用户会话正文（R-10）。"));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/sessions/{id}/draft", async (
            HttpContext ctx,
            string tenantId,
            string id,
            WorkerTokenAuthenticator auth) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ReadUserSessionContent).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "ADMIN_PRIVACY_DENIED", "禁止管理员读取用户草稿（R-10）。"));
        });

        app.MapGet("/admin/v1/tenants/{tenantId}/accounts/{accountId}/memories", async (
            HttpContext ctx,
            string tenantId,
            string accountId,
            WorkerTokenAuthenticator auth) =>
        {
            var a = await auth.AuthenticateAdminPlaneAsync(ctx, tenantId, WorkerAdminOp.ReadUserMemory).ConfigureAwait(false);
            return FailResult(a.Failure ?? new AuthFailure(StatusCodes.Status403Forbidden, "ADMIN_PRIVACY_DENIED", "禁止管理员读取用户个人记忆（R-10）。"));
        });
    }

    // --- F-5, S-14, A-18: Embeddable Browser Workbench static UI + strict CSP + zero Set-Cookie ---
    private static void MapEmbeddableWorkbenchEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/workbench", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
            await ServeWorkbenchAssetAsync(ctx, "index.html", "text/html; charset=utf-8", tenantId, embedAuth, ct).ConfigureAwait(false));

        app.MapGet("/workbench/index.html", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
            await ServeWorkbenchAssetAsync(ctx, "index.html", "text/html; charset=utf-8", tenantId, embedAuth, ct).ConfigureAwait(false));

        app.MapGet("/workbench/workbench.css", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
            await ServeWorkbenchAssetAsync(ctx, "workbench.css", "text/css; charset=utf-8", tenantId, embedAuth, ct).ConfigureAwait(false));

        app.MapGet("/workbench/workbench.js", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
            await ServeWorkbenchAssetAsync(ctx, "workbench.js", "application/javascript; charset=utf-8", tenantId, embedAuth, ct).ConfigureAwait(false));

        // DESIGN.md: decoration only; plus shared #226 ThreadStateLedger classic script.
        foreach (var script in new[] { "season.js", "landscape.js", "thread-state-ledger.js" })
        {
            app.MapGet($"/workbench/{script}", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
                await ServeWorkbenchAssetAsync(ctx, script, "application/javascript; charset=utf-8", tenantId, embedAuth, ct).ConfigureAwait(false));
        }

        app.MapGet("/workbench/embed-config", async (HttpContext ctx, string? tenantId, WorkerEmbedAuthService embedAuth, CancellationToken ct) =>
        {
            if (WorkerEmbedAuthService.HasForbiddenTicketInQuery(ctx.Request.Query))
            {
                return Results.Json(
                    new { errorCode = "TICKET_IN_URL_FORBIDDEN", message = "严禁将嵌入票据或令牌放入 URL 查询串（S-14、A-18）。" },
                    CoreDigest.Json,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";

            // S-14, A-18: without tenantId no tenant origins are returned (never the union of all tenants). The
            // self origin comes from the configured public origin only; the page adds its own location.origin.
            var origins = await embedAuth.GetAllowedHostOriginsForConfigAsync(tenantId, ct).ConfigureAwait(false);
            var selfOrigin = embedAuth.ConfiguredPublicOrigin;
            var allAllowed = (selfOrigin is null ? origins : origins.Append(selfOrigin))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Results.Json(new { tenantId, allowedHostOrigins = allAllowed }, CoreDigest.Json, statusCode: StatusCodes.Status200OK);
        });
    }

    private static async Task<IResult> ServeWorkbenchAssetAsync(
        HttpContext ctx,
        string fileName,
        string contentType,
        string? tenantId,
        WorkerEmbedAuthService embedAuth,
        CancellationToken ct)
    {
        // S-14, A-18: Strictly reject `?ticket=` or `?token=` in URL query string!
        if (WorkerEmbedAuthService.HasForbiddenTicketInQuery(ctx.Request.Query))
        {
            return Results.Json(
                new { errorCode = "TICKET_IN_URL_FORBIDDEN", message = "严禁将嵌入票据或令牌放入 URL 查询串（S-14、A-18）。" },
                CoreDigest.Json,
                statusCode: StatusCodes.Status400BadRequest);
        }

        var path = ResolveWorkbenchAssetPath(fileName);
        if (path is null || !File.Exists(path))
            return Results.NotFound(new { errorCode = "ASSET_NOT_FOUND", message = $"静态资源 {fileName} 未找到。" });

        var csp = await embedAuth.BuildWorkbenchCspAsync(tenantId, ct).ConfigureAwait(false);
        ctx.Response.Headers["Content-Security-Policy"] = csp;
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers.CacheControl = "no-store";

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return Results.Bytes(bytes, contentType);
    }

    internal static string? ResolveWorkbenchAssetPath(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot", "workbench", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "workbench", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "runtime", "worker", "Longe.Worker", "wwwroot", "workbench", fileName)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    // R-8 / A-10: Never echo upstream secrets OR raw internal endpoint URLs in admin API responses.
    private static object SanitizeProviderView(WorkerModelProviderRecord p) => new
    {
        tenantId = p.TenantId,
        providerId = p.ProviderId,
        templateId = p.TemplateId,
        displayName = p.DisplayName,
        endpointConfigured = !string.IsNullOrWhiteSpace(p.EndpointUrl),
        endpointDigest = CoreDigest.Sha256Hex(p.EndpointUrl)[..16],
        secretSlotConfigured = !string.IsNullOrWhiteSpace(p.SecretSlot),
        enabled = p.Enabled,
        updatedAtUtc = p.UpdatedAtUtc
    };

    private static IResult FailResult(AuthFailure failure) =>
        Results.Json(new { errorCode = failure.ErrorCode, message = failure.Message }, CoreDigest.Json, statusCode: failure.StatusCode);

    private static IResult ToHttpResult<T>(ServiceOutcome<T> outcome) =>
        outcome.Succeeded
            ? Results.Json(outcome.Value, CoreDigest.Json, statusCode: outcome.StatusCode)
            : Results.Json(new { errorCode = outcome.ErrorCode, message = outcome.ErrorMessage }, CoreDigest.Json, statusCode: outcome.StatusCode);

    private static async Task WriteJsonErrorAsync(HttpContext ctx, int statusCode, string errorCode, string message, CancellationToken ct)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { errorCode, message }, CoreDigest.Json);
        await ctx.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    // #237 / R-14 §3: Close the SSE stream immediately after flushing a terminal assistant phishing block.
    private static bool IsTerminalPhishingBlockEvent(string eventType, string dataJson)
    {
        if (!string.Equals(eventType, "turn.phishingBlocked", StringComparison.Ordinal))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("terminal", out var el) &&
                   el.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteSseFrameAsync(HttpResponse response, string epoch, long? id, string eventType, string dataJson, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (id.HasValue)
            sb.Append("id: ").Append(WorkerEventCursor.Format(epoch, id.Value)).Append('\n');
        sb.Append("event: ").Append(eventType).Append('\n');
        foreach (var line in dataJson.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            sb.Append("data: ").Append(line).Append('\n');
        sb.Append('\n');

        var bytes = CoreDigest.Utf8.GetBytes(sb.ToString());
        await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class UnconfiguredCoreModelClient : ICoreModelClient
    {
        public Task<CoreModelResponse> CompleteAsync(
            CoreModelRequest request,
            Func<string, CancellationToken, Task> onTextDelta,
            CancellationToken ct = default) =>
            throw new AgentCoreException("MODEL_CLIENT_NOT_CONFIGURED", "尚未配置服务端模型池客户端。");
    }
}
