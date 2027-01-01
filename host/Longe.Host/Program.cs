using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;

// S-48. bash and fish start this briefly on Ctrl+G. It opens no listener, reads no profile,
// and must run before any production guard so LONGE_DEV_HOME / DOTNET_ENVIRONMENT in a user's
// .zshrc never breaks terminal smart completion (R-64).
if (args is ["_", "suggest", var directory])
    return await SuggestionClient.RunAsync(directory, Console.OpenStandardInput(), Console.OpenStandardOutput());

// Never fall back to the developer profile on a malformed shell launch.
var productionMode = args.Any(arg => arg is "--production" or "--shell-pipe" or "--pipe-out" or "--pipe-in" or "--entry");
ShellPipe? shellPipe = null;
FileStream? lease = null;

try
{
    string home;
    int port;
    LocalAccess access;
    var readOnlyMissingAppsEntry = false;

    if (productionMode)
    {
        var (verdict, options) = ProductionGuards.ParseProductionArgs(args);
        if (!verdict.Allowed || options is null)
        {
            Console.Error.WriteLine("Local Host unavailable: " + verdict.Code);
            return 1;
        }

        // Immediately set FD_CLOEXEC on both pipe FDs before starting anything (R-62 / workbench R-23).
        shellPipe = new ShellPipe(options.PipeOutFd, options.PipeInFd, ownsFds: true);
        var trust = MacHostTrust.Check();
        if (!trust.Allowed)
        {
            Console.Error.WriteLine("Local Host unavailable: " + trust.Code);
            return 1;
        }
        home = ProductionProfile.DefaultHome();

        try
        {
            if (ProductionProfile.ExistsAtPath(home))
            {
                lease = ProductionProfile.Acquire(home);
            }
            else if (options.Entry == "home")
            {
                ProductionProfile.InitializeIfAbsentForHome(home);
                lease = ProductionProfile.Acquire(home);
            }
            else
            {
                // R-61 / A-34: --apps never creates a profile or preinstalls the workbench.
                readOnlyMissingAppsEntry = true;
            }
        }
        catch (ProductionProfileException pex)
        {
            await WriteStartupErrorAsync(shellPipe, pex.Code, pex.ReadOnly, pex.Message);
            Console.Error.WriteLine("Local Host unavailable: " + pex.Code);
            return 1;
        }

        port = 0; // System-assigned loopback port; never pinned, never written to disk (R-61).
        access = new LocalAccess(TimeProvider.System);
    }
    else
    {
        home = DevelopmentProfile.Home();
        lease = DevelopmentProfile.Acquire(home);
        port = DevelopmentProfile.Port(home);
        access = new LocalAccess(home, TimeProvider.System);
    }

    if (readOnlyMissingAppsEntry)
    {
        // R-61. No profile handle, storage probe, disk observer, auto-cleanup or picker. Another
        // process may create the real profile after our check. This window never joins its lease.
        await using var empty = LocalServer.Create(access, port);
        empty.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path.StartsWithSegments("/api") &&
                !HttpMethods.IsGet(request.Method) &&
                !string.Equals(request.Path.Value?.TrimEnd('/'), "/api/session", StringComparison.OrdinalIgnoreCase))
            {
                await LocalServer.Error("READ_ONLY", 403).ExecuteAsync(context);
                return;
            }
            await next(context);
        });
        empty.MapGet("/api/state", () => Results.Json(new CenterView("management", [],
            new RuntimeView(true, 0, 0, 0, 0, [], []), false, "READ_ONLY", new LaunchPlan(null, "management"), [], []), HostJsonContext.Strict.CenterView));
        empty.MapGet("/api/preferences", () => Results.Json(new ShellPreferences(false, 0), HostJsonContext.Strict.ShellPreferences));
        empty.MapGet("/api/rail", () => Results.Json(new RailView("project", "updated", "hide", [], [], 0), HostJsonContext.Strict.RailView));
        empty.MapGet("/api/rail/groups", () => Results.Json(new RailGroupView([], 0), HostJsonContext.Strict.RailGroupView));
        empty.MapGet("/api/remote", () => Results.Json(RemoteAccessState.Default, HostJsonContext.Strict.RemoteAccessState));
        empty.MapGet("/api/developer", () => Results.Json(new DeveloperModeView(false, false, [], null), HostJsonContext.Strict.DeveloperModeView));
        empty.MapGet("/api/network/loopback", () => Results.Json(new LoopbackAllowlistView(false, []), HostJsonContext.Strict.LoopbackAllowlistView));
        empty.MapGet("/api/accounts", () => Results.Json(new AccountsStateView(true, false, 0, [], []), HostJsonContext.Strict.AccountsStateView));
        empty.MapGet("/api/catalogue", () => Results.Json(Array.Empty<CatalogueEntry>(), HostJsonContext.Strict.CatalogueEntryArray));
        // The desk requests this when it applies preferences, before it learns
        // that this --apps window has no profile. Do not discover local agents.
        empty.MapGet("/api/shelf", () => Results.Json(Array.Empty<ShelfItemPayload>(), HostJsonContext.Strict.ShelfItemPayloadArray));
        empty.MapGet("/api/inbox", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(new WaitingInboxSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0, [], [], false),
                HostJsonContext.Strict.WaitingInboxSnapshot);
        });
        empty.MapGet("/api/notifications/settings", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(new NotificationSettingsRecord(1, false, false, false, "unknown", null, 0, 0),
                HostJsonContext.Strict.NotificationSettingsRecord);
        });
        empty.MapGet("/api/notifications/poll", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(new NotificationPollView(new NotificationSettingsRecord(1, false, false, false, "unknown", null, 0, 0), 0, []),
                HostJsonContext.Strict.NotificationPollView);
        });
        empty.MapGet("/api/events/apps", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(Array.Empty<AppEventDiagnosticsView>(), HostJsonContext.Strict.AppEventDiagnosticsViewArray);
        });
        empty.MapGet("/api/proposals", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(new ProposalsSnapshotView([], []), HostJsonContext.Strict.ProposalsSnapshotView);
        });
        empty.MapGet("/api/taiwei/governance", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(new TaiweiGovernanceView(
                new TaiweiGovernanceLedger(1, 0, [], new ThinkingWindowConfig(false, [], null, 4, 50_000, null, 0, 0), []),
                false, false, null, false, []), HostJsonContext.Strict.TaiweiGovernanceView);
        });
        empty.MapGet("/api/storage", () => Results.Json(new StorageHealthSnapshot(StorageStatus.Unknown,
            null, null, null, "none", null, false, true, 0, 0, "READ_ONLY"), HostJsonContext.Strict.StorageHealthSnapshot));
        await LocalServer.RunWithPipeAsync(empty, access, shellPipe!, (frame, _) =>
            HandleControlRequestAsync(frame, access, null, null, null));
        return 0;
    }

    using var endpoint = productionMode ? null : new LocalEndpoint(home);
    await using var health = new StorageHealth(home);
    var lifecycle = new HostLifecycleLog(home, storage: health);
    using var lifecycleSignals = HostLifecycleSignals.Attach(lifecycle);
    lifecycle.RecordLaunch(HostLifecycleLog.ResolveLaunchReason(args, isDevelopment: !productionMode));
    var exitCode = 1;
    var serverStarted = false;
    using var exitRecord = lifecycle.DeferExit(() => (exitCode,
        exitCode == 0 ? HostLifecycleLog.ReasonExitNormal
        : serverStarted ? HostLifecycleLog.ReasonExitError : HostLifecycleLog.ReasonExitStartupFailed));
    using var rearview = new RearviewLedger(home, health);
    var bootTrail = rearview.Begin(RearviewWaypoint.HostBoot);
    try
    {
    await using var runtime = new HostRuntime();
    await runtime.StartAsync();
    var settings=new ShellSettings(home);
    var services = BuiltinServices.ForProduction(home,health,() => settings.Read().UserInstructionsDir,rearview);
    lifecycle.BindInFlightTasks(services.SnapshotInFlightTaskIds);
    services.Steward=()=>
    {
        try { return settings.Read().Steward; }
        catch (Exception ex) when (ex is HostError or IOException or JsonException or UnauthorizedAccessException) { return null; }
    };
    services.GuardSettings=()=>
    {
        try { return settings.Read().ToGuardSettings(); }
        catch (Exception ex) when (ex is HostError or IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return Longe.Agent.Core.AgentGuardSettings.Default; }
    };
    await using var center = new ApplicationCenter(home,runtime,services,health,rearview)
    {
        AccountSecretEntryFactory = PlatformAccountSecret.CreateFactory(productionMode),
        AccountLoopbackListener = new KestrelOAuthLoopbackListener(),
        AccountBrowserLauncher = new SystemBrowserLauncher(productionMode),
        DevOriginMap = ApplicationCenter.ParseDevOriginMap(productionMode)
    };
    services.RunningApps=center.RunningPackages;
    services.LibrarySource=(key,generation)=>new HostLibrarySource(center,key,generation);
    services.ResourceBridge=(userKey,userGeneration)=>new HostResourceBridge(center,userKey,userGeneration);
    services.CalendarBridge=(userKey,userGeneration)=>new HostCalendarBridge(center,userKey,userGeneration);
    // M15 #334 (R-56, R-87). Official Dengxia publisher fingerprint is not published yet; in developer mode
    // bind dengxia pointers to the active local developer fingerprint, otherwise fail closed with "".
    services.ReferenceRegistryProvider=()=>
    {
        var dev = center.DeveloperState();
        return Longe.Agent.Core.References.ReferenceRegistry.WithStandardExtensions(
            dev.Enabled && !string.IsNullOrEmpty(dev.Fingerprint) ? dev.Fingerprint : "");
    };
    center.OnPackageStopped=packageId=>
    {
        var (desk, deskLease) = services.BorrowWorkbenchDesk();
        using (deskLease) desk?.PackageStopped(packageId);
    };
    center.OnPackageGenerationChanged=(appIdentity,generation)=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.ResourceGenerationChanged(appIdentity,generation);
    };
    center.OnWorkbenchModuleChanged=(interfaceName,providerKey,isOwn,reason)=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.WorkbenchModuleChanged(interfaceName,providerKey,isOwn,reason);
    };
    var notifications = new NotificationCenter(home, TimeProvider.System, storage: health);
    var eventCatalog = new EventCatalogCenter(home, TimeProvider.System, storage: health, notifications: notifications);
    var taiweiGovernance = new TaiweiGovernanceCenter(home, TimeProvider.System, storage: health);
    HostTaskBoard? hostTaskBoardRef = null;
    using var hostTaskBoard = new HostTaskBoard(home, health, services.BorrowWorkbenchDesk, notifications,
        onBoardEvent: (_, cardId, originProp, originRound) =>
        {
            var card = hostTaskBoardRef?.FindCard(cardId);
            if (card == null) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            eventCatalog.EmitEvent(new HostEventEnvelope(
                EventId: "",
                Kind: "taskboard.changed",
                OccurredAtMs: nowMs,
                Pointer: $"longe://task_card/{card.Id}",
                BoardColumn: card.Column.ToString().ToLowerInvariant(),
                BoardDeadline: card.DueDate,
                BoardOwner: card.Owner.ToString().ToLowerInvariant(),
                BoardReminded: card.RemindedDeadlineKey != null && card.RemindedDeadlineKey == card.DeadlineKey,
                BoardOverdue: card.AskAtMs is { } askAt && nowMs >= askAt,
                OriginProposalId: originProp ?? card.OriginProposalId,
                OriginRound: originRound > 0 ? originRound : card.OriginRound), isIncognito: false);
        });
    hostTaskBoardRef = hostTaskBoard;
    services.ExternalTaskBoard = hostTaskBoard.Engine;
    services.TaskCardResolver = hostTaskBoard.FindCard;
    services.HostEventSignalSink = sig =>
    {
        if (sig.IsIncognito) return;
        eventCatalog.EmitEvent(EventCatalogRoutes.ToEnvelope(sig, "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), isIncognito: false);
    };
    eventCatalog.BindRuntime(
        invoker: (appKey, batch, ct) => center.DeliverEventsAsync(appKey, batch, ct),
        snapshotProvider: (_, excluded) => EventCatalogRoutes.BuildCurrentSnapshot(hostTaskBoard, services.BorrowWorkbenchDesk, excluded, TimeProvider.System),
        pointerOwnerCheck: center.DoesAppOwnPointer,
        runtimeCheck: center.DescribeAppEventRuntime);
    center.OnAppEventsDeclared = (appKey, appName, pkgId, evts) => eventCatalog.SyncAppDeclaration(appKey, appName, pkgId, evts);
    center.OnAppEventsStopped = (appKey, uninstalled) => eventCatalog.OnAppStopped(appKey, uninstalled);
    center.OnWorkerObjectChanged = (appKey, changes) =>
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var chg in changes)
        {
            if (!center.DoesAppOwnPointer(appKey, chg.Pointer)) continue;
            eventCatalog.EmitEvent(new HostEventEnvelope(
                EventId: "",
                Kind: "app.object_changed",
                OccurredAtMs: nowMs,
                Pointer: chg.Pointer,
                ObjectChangeKind: chg.ChangeKind), isIncognito: false);
        }
    };
    center.OnExternalPublishOutcome = (pointer, status) =>
    {
        eventCatalog.EmitEvent(new HostEventEnvelope(
            EventId: "",
            Kind: "publish.completed",
            OccurredAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Pointer: pointer,
            PublishStatus: status), isIncognito: false);
    };
    center.OnManuscriptTypesetOutcome = (pointer, passed, issueCount) =>
    {
        eventCatalog.EmitEvent(new HostEventEnvelope(
            EventId: "",
            Kind: "check.completed",
            OccurredAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Pointer: pointer,
            CheckKind: "typeset",
            CheckPassed: passed,
            UnresolvedFindingCount: issueCount), isIncognito: false);
    };
    using var eventFlushTimer = new Timer(_ => { _ = eventCatalog.FlushDueAsync(ignoreTimingWindows: false); },
        null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    using var externalGitWatchTimer = new Timer(_ =>
    {
        try
        {
            if (TaiweiRoutes.InspectTaiwei(center).Running)
                taiweiGovernance.ScanExternalGitProjects(eventCatalog, forceScan: false);
        }
        catch { /* Non-fatal background scan. */ }
    }, null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
    access.BindViewLiveness(center.IsViewLive);
    await center.StartAsync();
    EventCatalogRoutes.SyncAllDeclaredApps(center, eventCatalog);
    rearview.Mark(bootTrail, RearviewWaypoint.HostBoot,
        center.State().View == "diagnostics" ? RearviewSlotEvent.ObserveUnknown : RearviewSlotEvent.ObserveOk);
    rearview.Finish(bootTrail);
    bootTrail = null;
    await using var terminals = new TerminalHub([Environment.ProcessPath!,
        ..Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet" ? new[]{Path.Combine(AppContext.BaseDirectory,"Longe.Host.dll")} : []]);
    await using var cleaner=new StorageCleaner(home,health,settings,
        ()=>services.WorkbenchStore,()=>services.ActiveWorkbenchDesk,()=>services.WorkbenchOwners,
        borrowDesk:services.BorrowWorkbenchDesk,
        getActiveTerminalFolders:terminals.ActiveFolders);
    await using var app = LocalServer.Create(access,port,health,lifecycle);
    var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
    await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
    await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
    var rail = new RailSettings(home);
    HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
        remoteStore, remoteTunnel, teams, borrowDesk: services.BorrowWorkbenchDesk,
        hostTaskBoard: hostTaskBoard, notifications: notifications, eventCatalog: eventCatalog,
        taiweiGovernance: taiweiGovernance);

    if (shellPipe is not null)
    {
        var activePipe = shellPipe;
        ProjectPicker.BindShellPicker(async (prompt, token) =>
        {
            var result = await activePipe.RequestAsync("picker.open", new PickerPayload(prompt), token);
            return result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("folder", out var folderEl) &&
                folderEl.ValueKind == JsonValueKind.String
                ? folderEl.GetString() ?? ""
                : "";
        });
        notifications.BindShellSender(async (notif, token) =>
        {
            var result = await activePipe.RequestAsync("notify.send",
                new NotifySendPayload(notif.Id, notif.Title, notif.Body, notif.ClickTarget), token);
            return result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("permission", out var permEl) &&
                permEl.ValueKind == JsonValueKind.String
                ? permEl.GetString()
                : null;
        });
    }

    if (shellPipe is not null)
    {
        await LocalServer.RunWithPipeAsync(app, access, shellPipe, (frame, _) =>
            HandleControlRequestAsync(frame, access, center, services, terminals, lifecycle, hostTaskBoard, eventCatalog),
            lifecycleSignals, () => serverStarted = true);
    }
    else
    {
        await LocalServer.RunAsync(app,access,endpoint!,lifecycleSignals,() => serverStarted = true);
    }
    exitCode = 0;
    return 0;
    }
    catch
    {
        if (bootTrail != null)
        {
            rearview.Mark(bootTrail, RearviewWaypoint.HostBoot, RearviewSlotEvent.ObserveFail);
            rearview.Finish(bootTrail);
        }
        throw;
    }
}
catch (Exception ex)
{
    // Never log profile paths, arguments, credentials or user content.
    Console.Error.WriteLine("Local Host unavailable: " + ex.GetType().Name);
    return 1;
}
finally
{
    if (shellPipe is not null) await shellPipe.DisposeAsync();
    lease?.Dispose();
}

static Task WriteStartupErrorAsync(ShellPipe pipe, string code, bool readOnly, string message) =>
    pipe.SendEventAsync("startup.error", new StartupErrorPayload(code, readOnly, message));

static Task<object?> HandleControlRequestAsync(
    PipeFrame frame,
    LocalAccess access,
    ApplicationCenter? center,
    BuiltinServices? services,
    TerminalHub? terminals,
    HostLifecycleLog? lifecycle = null,
    HostTaskBoard? hostTaskBoard = null,
    EventCatalogCenter? eventCatalog = null)
{
    switch (frame.Method)
    {
        case "ticket.issue":
        {
            var ticket = access.Issue() ?? throw new HostError("UNAVAILABLE", 429);
            return Task.FromResult<object?>(new TicketPayload(ticket));
        }
        case "tasks.status":
        {
            if (services is null || center is null || terminals is null)
                return Task.FromResult<object?>(new TaskStatusPayload([], [], [], true, []));
            var (desk, deskLease) = services.BorrowWorkbenchDesk();
            Longe.Agent.ActiveTaskSummary[] activeTasks;
            using (deskLease) activeTasks = desk?.ActiveTasks().ToArray() ?? [];
            var pendingOps = center.State().Applications
                .Where(a => a.Installation.Pending is not null)
                .Select(a => new PendingOpPayload(a.Key, a.Name, a.Installation.Pending?.Action))
                .ToArray();
            var activeTerms = terminals.ActiveTerminals()
                .Select(t => new ActiveTerminalPayload(t.Id, t.Shell, t.Folder, t.Workspace))
                .ToArray();
            var inbox = WaitingInboxRoutes.BuildSnapshot(center, services.BorrowWorkbenchDesk,
                events: eventCatalog,
                hostBoardSource: hostTaskBoard != null ? hostTaskBoard.CollectForWaitingInbox : null);
            var waitingPipe = inbox.Items
                .Select(i => new WaitingPipeItemPayload(i.Id, i.Kind, i.CategoryLabel, i.SourceLabel, i.TargetId, i.ExpiresAtMs))
                .ToArray();
            var hasBlockingWaiting = waitingPipe.Any(w => w.Kind != "session_expired");
            return Task.FromResult<object?>(new TaskStatusPayload(activeTasks, pendingOps, activeTerms,
                activeTasks.Length == 0 && pendingOps.Length == 0 && activeTerms.Length == 0 && !hasBlockingWaiting,
                waitingPipe));
        }
        case "tasks.stop":
        {
            if (services is null) return Task.FromResult<object?>(new StopPayload(0,0));
            var reason = frame.Params is { ValueKind: JsonValueKind.Object } p &&
                p.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? "SHUTDOWN"
                : "SHUTDOWN";
            var requested = 0;
            var remaining = 0;
            var (desk, deskLease) = services.BorrowWorkbenchDesk();
            using (deskLease)
            {
                if (desk is not null)
                {
                    requested = desk.RequestStopAllTasks(reason);
                    remaining = desk.ActiveTasks().Count;
                }
            }
            // D-77 / workbench R-17: report cooperative request separately from confirmed termination.
            return Task.FromResult<object?>(new StopPayload(requested, remaining));
        }
        case "view.close":
        {
            if (frame.Params is not { ValueKind: JsonValueKind.Object } p ||
                !p.TryGetProperty("viewId", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                throw new HostError("BAD_INPUT", 400);
            if (center is null) throw new HostError("NO_APP", 404);
            var viewId = idEl.GetString()!;
            var reason = p.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()
                : "window_closed";
            access.RevokeViewTickets(viewId);
            return Task.FromResult<object?>(center.CloseView(viewId, reason));
        }
        case "host.shutdown":
        {
            var reason = frame.Params is { ValueKind: JsonValueKind.Object } p &&
                p.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? HostLifecycleLog.ShellQuitReason(r.GetString())
                : HostLifecycleLog.ReasonApi;
            lifecycle?.RecordQuitRequested(reason);
            // ShellPipe stops the application after writing this response.
            return Task.FromResult<object?>(new OkPayload(true));
        }
        default:
            throw new HostError("DENIED", 403);
    }
}
