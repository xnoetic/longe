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
    var port = DevelopmentProfile.Port(home);
    var access = new LocalAccess(home, TimeProvider.System);
    await using var health = new StorageHealth(home);
    using var rearview = new RearviewLedger(home, health);
    var bootTrail = rearview.Begin(RearviewWaypoint.HostBoot);
    try
    {
    await using var runtime = new HostRuntime();
    await runtime.StartAsync();
    var settings=new ShellSettings(home);
    var services = BuiltinServices.ForProduction(home,health,() => settings.Read().UserInstructionsDir,rearview);
    services.Steward=()=>
    {
        try { return settings.Read().Steward; }
        catch (Exception ex) when (ex is HostError or IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    };
    await using var center = new ApplicationCenter(home,runtime,services,health,rearview);
    services.RunningApps=center.RunningPackages;
    services.ResourceBridge=(userKey,userGeneration)=>new HostResourceBridge(center,userKey,userGeneration);
    center.OnPackageStopped=packageId=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.PackageStopped(packageId);
    };
    center.OnPackageGenerationChanged=(appIdentity,generation)=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.ResourceGenerationChanged(appIdentity,generation);
    };
    access.BindViewLiveness(center.IsViewLive);
    await center.StartAsync();
    rearview.Mark(bootTrail, RearviewWaypoint.HostBoot,
        center.State().View == "diagnostics" ? RearviewSlotEvent.ObserveUnknown : RearviewSlotEvent.ObserveOk);
    rearview.Finish(bootTrail);
    bootTrail = null;
    await using var terminals = new TerminalHub([Environment.ProcessPath!,
        ..Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet" ? new[]{typeof(LocalServer).Assembly.Location} : []]);
    await using var cleaner=new StorageCleaner(home,health,settings,
        ()=>services.WorkbenchStore,()=>services.ActiveWorkbenchDesk,()=>services.WorkbenchOwners,
        borrowDesk:services.BorrowWorkbenchDesk,
        getActiveTerminalFolders:terminals.ActiveFolders);
    await using var app = LocalServer.Create(access,port,health);
    TerminalRoutes.Map(app,access,center,terminals,home,health);
    UsageRoutes.Map(app,center);
    WiringRoutes.Map(app,access,center);
    AppWorkerRoutes.Map(app,center);
    ReferenceRoutes.Map(app,center);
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
    // R-55 (#230). Read-only dry-run preview of Longe-managed worktrees (for ./lg worktree preview).
    app.MapGet("/api/storage/worktrees/preview", () => Results.Json(new { worktrees=cleaner.PreviewWorktrees(), dryRun=true }));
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
    var railGroups=new RailGroupSettings(home);
    app.MapGet("/api/rail/groups", () => Results.Json(railGroups.Read()));
    app.MapPost("/api/rail/groups", (RailGroupView input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(health.Save(()=>railGroups.Save(input)));
    });
    // S-11 / D-72 point 2. Additive layout records separated from shell-rail-v1.json and shell-rail-groups-v1.json.
    var layouts=new WorkspaceLayoutSettings(home);
    var presence=new WindowPresence();
    app.MapGet("/api/layout", () => Results.Json(layouts.ReadBundled()));
    app.MapPost("/api/layout", (LayoutSaveRequest input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        return Results.Json(health.Save(()=>layouts.SaveBundled(input)));
    });
    app.MapGet("/api/layout/apps/{key}", (string key) =>
    {
        var state=center.State();
        var match=state.Applications.FirstOrDefault(a=>a.Key==key) ?? throw new HostError("NO_APP",404);
        var identity=$"{match.Id}@{match.Installation.Fingerprint}";
        return Results.Json(layouts.ReadApp(identity));
    });
    app.MapPost("/api/layout/apps/{key}", (string key,LayoutSaveRequest input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        var state=center.State();
        var match=state.Applications.FirstOrDefault(a=>a.Key==key) ?? throw new HostError("NO_APP",404);
        var identity=$"{match.Id}@{match.Installation.Fingerprint}";
        return Results.Json(health.Save(()=>layouts.SaveApp(identity,input)));
    });
    app.MapPost("/api/layout/restore", (LayoutRestoreRequest? input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        var req=input ?? new LayoutRestoreRequest();
        var state=center.State();
        LayoutDocument doc;
        if (string.IsNullOrEmpty(req.Scope) || req.Scope=="bundled")
        {
            doc=layouts.ReadBundled();
        }
        else
        {
            var match=state.Applications.FirstOrDefault(a=>a.Key==req.Scope);
            if (match==null)
                return Results.Json(new LayoutRestoreResult(0,[],0,false,true,[LayoutRecovery.FocusManagement]));
            doc=layouts.ReadApp($"{match.Id}@{match.Installation.Fingerprint}");
        }
        return Results.Json(layouts.ResolveRestore(doc,state,state.Home?.Key,req));
    });
    // S-32 / R-17 / D-77. Ephemeral window presence and read-only leave summary.
    app.MapPost("/api/windows/register", (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        var kind=request.Query["kind"].ToString();
        var id=presence.Register(kind=="detached" ? "detached" : "main");
        return Results.Json(new { windowId=id, windowCount=presence.Count });
    });
    app.MapPost("/api/windows/close", (WindowPresenceCloseRequest? input,HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        var remaining=presence.Close(input?.WindowId);
        return Results.Json(new { windowCount=remaining });
    });
    app.MapGet("/api/windows/leave-summary", (HttpRequest request) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
        var windowId=request.Query["windowId"].ToString();
        var scopeWs=request.Query["workspace"].ToString();
        var running=new List<WindowLeaveItem>();
        var pending=new List<WindowLeaveItem>();
        var unresolved=new List<WindowLeaveItem>();

        var state=center.State();
        foreach (var appSummary in state.Applications)
        {
            if (appSummary.Installation.Pending is { } op)
                pending.Add(new WindowLeaveItem("host_operation",op.RequestId,appSummary.Name,op.Phase,Detail:op.Action));
        }

        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease)
        {
            if (desk!=null)
            {
                try
                {
                    var empty=System.Text.Json.JsonSerializer.SerializeToElement(new { },DevelopmentProfile.Json);
                    var listed=System.Text.Json.JsonSerializer.SerializeToElement(desk.Invoke("list",empty,trusted:false),DevelopmentProfile.Json);
                    if (listed.TryGetProperty("sessions",out var sessions) && sessions.ValueKind==System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var row in sessions.EnumerateArray())
                        {
                            var sid=row.TryGetProperty("session",out var sEl) ? sEl.GetString() : null;
                            if (string.IsNullOrEmpty(sid)) continue;
                            var ws=row.TryGetProperty("workspace",out var wsEl) ? wsEl.GetString() ?? "" : "";
                            var crossScope=!string.IsNullOrEmpty(scopeWs) && !string.IsNullOrEmpty(ws) && ws!=scopeWs;
                            var isBusy=row.TryGetProperty("busy",out var bEl) && bEl.ValueKind==System.Text.Json.JsonValueKind.True;
                            var isOrphan=row.TryGetProperty("orphan",out var oEl) && oEl.ValueKind==System.Text.Json.JsonValueKind.True;
                            var pendKind=row.TryGetProperty("pending",out var pEl) && pEl.ValueKind==System.Text.Json.JsonValueKind.String ? pEl.GetString() : null;
                            // D-77 / S-11: never leak another workspace's session title or body text!
                            var rawTitle=row.TryGetProperty("title",out var tEl) && tEl.ValueKind==System.Text.Json.JsonValueKind.String ? tEl.GetString() ?? "会话" : "会话";
                            var safeLabel=crossScope ? "另一工作区任务" : rawTitle;
                            if (isBusy && pendKind==null)
                                running.Add(new WindowLeaveItem("session",sid,safeLabel,"running",crossScope ? null : ws));
                            if (pendKind!=null)
                                pending.Add(new WindowLeaveItem("approval",sid,safeLabel,"waiting",crossScope ? null : ws,pendKind));
                            if (isBusy || isOrphan || pendKind!=null)
                            {
                                var snapInput=System.Text.Json.JsonSerializer.SerializeToElement(new { session=sid, after=0 },DevelopmentProfile.Json);
                                var snap=System.Text.Json.JsonSerializer.SerializeToElement(desk.Invoke("snapshot",snapInput,trusted:false),DevelopmentProfile.Json);
                                if (snap.TryGetProperty("unresolved",out var uArr) && uArr.ValueKind==System.Text.Json.JsonValueKind.Array)
                                {
                                    foreach (var u in uArr.EnumerateArray())
                                    {
                                        var opId=u.TryGetProperty("id",out var idEl) ? idEl.GetString() ?? "" : "";
                                        var opState=u.TryGetProperty("state",out var stEl) ? stEl.GetString() ?? "unknown" : "unknown";
                                        unresolved.Add(new WindowLeaveItem("operation",opId,safeLabel,opState,crossScope ? null : ws));
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is Longe.Agent.DeskError or HostError or System.Text.Json.JsonException or IOException) { }
            }
        }

        return Results.Json(new WindowLeaveSummary(
            presence.Count,
            presence.IsLastWindow(string.IsNullOrEmpty(windowId) ? null : windowId),
            running.ToArray(),
            pending.ToArray(),
            unresolved.ToArray()));
    });
    app.MapGet("/api/catalogue", () => Results.Json(center.Catalogue()));
    app.MapGet("/api/history/{key}", async (string key) =>
        Results.Json(new { text=await center.ExportSessionsAsync(key) ?? throw new HostError("NO_DATA") }));
    app.MapPost("/api/service",async (ServiceRequest call,CancellationToken token) =>
    {
        if (call.Operation=="noteReferences") return Results.Json(await center.NoteReferencesAsync(call,token));
        if (call.Operation=="submit") return Results.Json(await center.SubmitWithReferencesAsync(call,token));
        return Results.Json(await center.InvokeAsync(call));
    });
    app.MapPost("/api/authority",async (ServiceRequest call,HttpRequest request,CancellationToken token) =>
    {
        if (request.Headers["X-Longe-Client"]!="ui" || call.Operation is "picker" or "usage") throw new HostError("DENIED",403);
        if (call.Operation=="resourceContainers") return Results.Json(await center.ResourceContainersAsync(call,token));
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

    await LocalServer.RunAsync(app,access,endpoint);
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
