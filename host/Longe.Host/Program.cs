using Longe.Core;
using Longe.Host;
using Longe.Terminal;

// S-48. bash and fish start this briefly on Ctrl+G. It opens no listener and reads no profile.
if (args is ["_","suggest",var directory])
    return await SuggestionClient.RunAsync(directory,Console.OpenStandardInput(),Console.OpenStandardOutput());

try
{
    var home = DevelopmentProfile.Home();
    using var lease = DevelopmentProfile.Acquire(home);
    using var endpoint = new LocalEndpoint(home);
    await using var health = new StorageHealth(home);
    var lifecycle = new HostLifecycleLog(home, storage: health);
    using var lifecycleSignals = HostLifecycleSignals.Attach(lifecycle);
    lifecycle.RecordLaunch(HostLifecycleLog.ResolveLaunchReason(args));
    var exitCode = 1;
    var serverStarted = false;
    using var exitRecord = lifecycle.DeferExit(() => (exitCode,
        exitCode == 0 ? HostLifecycleLog.ReasonExitNormal
        : serverStarted ? HostLifecycleLog.ReasonExitError : HostLifecycleLog.ReasonExitStartupFailed));
    var port = DevelopmentProfile.Port(home);
    var access = new LocalAccess(home, TimeProvider.System);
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
        catch (Exception ex) when (ex is HostError or IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    };
    await using var center = new ApplicationCenter(home,runtime,services,health,rearview);
    services.RunningApps=center.RunningPackages;
    center.OnPackageStopped=packageId=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.PackageStopped(packageId);
    };
    access.BindViewLiveness(center.IsViewLive);
    await center.StartAsync();
    rearview.Mark(bootTrail, RearviewWaypoint.HostBoot,
        center.State().View == "diagnostics" ? RearviewSlotEvent.ObserveUnknown : RearviewSlotEvent.ObserveOk);
    rearview.Finish(bootTrail);
    bootTrail = null;
    await using var cleaner=new StorageCleaner(home,health,settings,
        ()=>services.WorkbenchStore,()=>services.ActiveWorkbenchDesk,()=>services.WorkbenchOwners,
        borrowDesk:services.BorrowWorkbenchDesk);
    await using var terminals = new TerminalHub([Environment.ProcessPath!,
        ..Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet" ? new[]{typeof(LocalServer).Assembly.Location} : []]);
    await using var app = LocalServer.Create(access,port,health,lifecycle);
    TerminalRoutes.Map(app,access,center,terminals,home,health);
    UsageRoutes.Map(app,center);
    WiringRoutes.Map(app,access,center);
    AppWorkerRoutes.Map(app,center);
    DeskRoutes.Map(app,center);

    // R-6/R-9. Startup only reconciles already accepted installations. GET cannot install.
    app.MapGet("/api/state", () => Results.Json(center.State()));
    // S-26, S-27, R-28. Reading never probes or writes. Only the user's own click checks again.
    app.MapGet("/api/storage", () => Results.Json(health.Snapshot));
    app.MapPost("/api/storage/recheck", async (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        if (!(await health.RecheckAsync()).AdmissionPaused) await center.ResumeAsync();
        return Results.Json(health.Snapshot);
    });
    app.MapGet("/api/storage/overview", () => Results.Json(cleaner.GetOverview()));
    app.MapPost("/api/storage/scan", (StorageScanInput? input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(cleaner.Scan(input));
    });
    app.MapPost("/api/storage/clean", (StorageCleanInput input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(cleaner.Execute(input));
    });
    app.MapPost("/api/storage/audit", (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(cleaner.Audit());
    });
    // R-54, R-55 (#225). Read-only Rearview summary and 4-column freeze snapshot (allowed during STORAGE_PAUSED).
    app.MapGet("/api/rearview/summary", (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
        return Results.Json(rearview.Summary());
    });
    app.MapGet("/api/rearview/freeze", (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
        var text = rearview.ExportFreeze();
        var lines = text.Length == 0 ? 0 : text.Count(c => c == '\n');
        return Results.Json(new { text, lines, bytes = System.Text.Encoding.UTF8.GetByteCount(text) });
    });
    app.MapGet("/api/preferences", () => Results.Json(settings.Read()));
    app.MapPost("/api/preferences", (ShellPreferencesPatch input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(health.Save(()=>settings.Apply(input)));
    });
    app.MapPost("/api/preferences/instructions-folder", async (HttpRequest request,CancellationToken token) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(new { folder=await ProjectPicker.RunAsync(ProjectPicker.InstructionsPrompt,token) });
    });
    var rail=new RailSettings(home);
    app.MapGet("/api/rail", () => Results.Json(rail.Read()));
    app.MapPost("/api/rail", (RailView input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(health.Save(()=>rail.Save(input)));
    });
    app.MapGet("/api/catalogue", () => Results.Json(center.Catalogue()));
    app.MapGet("/api/history/{key}", async (string key) =>
        Results.Json(new { text=await center.ExportSessionsAsync(key) ?? throw new HostError("NO_DATA") }));
    app.MapPost("/api/service",async (ServiceRequest call) => Results.Json(await center.InvokeAsync(call)));
    app.MapPost("/api/authority",async (ServiceRequest call,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui" || call.Operation is "picker" or "usage") throw new HostError("DENIED",403);
        return Results.Json(await center.DecideAsync(call));
    });
    app.MapPost("/api/picker", (ServiceRequest call,HttpRequest request,CancellationToken token) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return ProjectPicker.ChooseAsync(center,call,token);
    });
    app.MapGet("/api/receipt/{key}/{requestId}", (string key,string requestId) =>
        Results.Json(center.Find(key,requestId)));
    app.MapPost("/api/preview", (SignedBundle package) => Results.Json(center.Inspect(package)));
    // R-22..R-24. Developer mode and packing belong to the owner's trusted management UI only: never lg,
    // an application page, an Agent or an executor. The confirmation itself is the UI's dialog.
    app.MapGet("/api/developer", () => Results.Json(center.DeveloperState()));
    app.MapPost("/api/developer", async (DeveloperSwitch input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(await center.SwitchDeveloperModeAsync(input));
    });
    app.MapPost("/api/developer/folder", async (HttpRequest request,CancellationToken token) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        if (!center.DeveloperState().Enabled) throw new HostError("DENIED",403);
        return Results.Json(new { folder=await ProjectPicker.RunAsync(ProjectPicker.PackPrompt,token) });
    });
    app.MapPost("/api/developer/pack", async (PackRequest input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(await center.PackAsync(input));
    });
    app.MapPost("/api/trial", (Decision input) => Results.Json(center.PrepareTrial(input)));
    app.MapPost("/api/actions", async (Decision input) => Results.Json(await center.ApplyAsync(input)));
    // R-10. Void the window's own unanswered request; never resends it.
    app.MapPost("/api/void", async (VoidRequest input) => Results.Json(await center.VoidAsync(input)));
    app.MapGet("/api/open/{key}", async (string key) => Results.Json(await center.OpenAsync(key)));
    app.MapPost("/api/call", async (AppCall input) =>
    {
        var data = await center.CallAsync(input);
        return Results.Json(new { data.Text,data.Revision });
    });
    app.MapGet("/api/export/{key}", (string key) => Results.Json(new { center.Export(key).Text }));
    app.MapGet("/api/previous", () => Results.Json(new { center.PreviousContent().Text }));

    // S-10 / R-15. Host-tracked system views. Registering metadata leaves the view pending until
    // the detached window redeems its one-time ticket and attaches; closing revokes unused tickets.
    app.MapGet("/api/views", () => Results.Json(center.Views()));
    app.MapGet("/api/views/{viewId}", (string viewId) => Results.Json(center.GetView(viewId)));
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
        return Results.Json(new { view, ticket });
    });
    app.MapPost("/api/views/{viewId}/attach", (string viewId, HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        return Results.Json(center.AttachView(viewId));
    });
    app.MapPost("/api/views/{viewId}/close", (string viewId, ViewCloseRequest? input, HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        access.RevokeViewTickets(viewId);
        return Results.Json(center.CloseView(viewId, input?.Reason));
    });

    await LocalServer.RunAsync(app,access,endpoint,lifecycleSignals,() => serverStarted = true);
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
