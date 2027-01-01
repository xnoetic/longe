using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal static class WindowRoutes
{
    internal static void Map(WebApplication app, ApplicationCenter center, string home, StorageHealth health,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk)
    {
        // S-11 / D-72 point 2. Additive layout records separated from shell-rail-v1.json and shell-rail-groups-v1.json.
        var layouts=new WorkspaceLayoutSettings(home);
        var presence=new WindowPresence();
        app.MapGet("/api/layout", () => Results.Json(layouts.ReadBundled(), HostJsonContext.Strict.LayoutDocument));
        app.MapPost("/api/layout", (LayoutSaveRequest input,HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            return Results.Json(health.Save(()=>layouts.SaveBundled(input)), HostJsonContext.Strict.LayoutDocument);
        });
        app.MapGet("/api/layout/apps/{key}", (string key) =>
        {
            var state=center.State();
            var match=state.Applications.FirstOrDefault(a=>a.Key==key) ?? throw new HostError("NO_APP",404);
            var identity=$"{match.Id}@{match.Installation.Fingerprint}";
            return Results.Json(layouts.ReadApp(identity), HostJsonContext.Strict.LayoutDocument);
        });
        app.MapPost("/api/layout/apps/{key}", (string key,LayoutSaveRequest input,HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            var state=center.State();
            var match=state.Applications.FirstOrDefault(a=>a.Key==key) ?? throw new HostError("NO_APP",404);
            var identity=$"{match.Id}@{match.Installation.Fingerprint}";
            return Results.Json(health.Save(()=>layouts.SaveApp(identity,input)), HostJsonContext.Strict.LayoutDocument);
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
                    return Results.Json(new LayoutRestoreResult(0,[],0,false,true,[LayoutRecovery.FocusManagement]), HostJsonContext.Strict.LayoutRestoreResult);
                doc=layouts.ReadApp($"{match.Id}@{match.Installation.Fingerprint}");
            }
            return Results.Json(layouts.ResolveRestore(doc,state,state.Home?.Key,req), HostJsonContext.Strict.LayoutRestoreResult);
        });
        // S-32 / R-17 / D-77. Ephemeral window presence and read-only leave summary.
        app.MapPost("/api/windows/register", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            var kind=request.Query["kind"].ToString();
            var id=presence.Register(kind=="detached" ? "detached" : "main");
            return Results.Json(new WindowRegistration(id,presence.Count), HostJsonContext.Strict.WindowRegistration);
        });
        app.MapPost("/api/windows/close", (WindowPresenceCloseRequest? input,HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            var remaining=presence.Close(input?.WindowId);
            return Results.Json(new WindowClosed(remaining), HostJsonContext.Strict.WindowClosed);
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

            var (desk,deskLease) = borrowDesk?.Invoke() ?? (null, null);
            using (deskLease)
            {
                foreach (var row in desk?.LeaveTasks() ?? [])
                {
                    var crossScope = scopeWs != row.Workspace;
                    var label = crossScope ? "另一工作区任务" : row.Title;
                    var workspace = crossScope ? null : row.Workspace;
                    // S-32. A stop request is only for the task the user saw, never its successor.
                    var task = crossScope ? null : row.Task;
                    if (row.Pending != null)
                        pending.Add(new WindowLeaveItem("approval",row.Session,label,"waiting",workspace,crossScope ? null : row.Pending,task));
                    else if (row.Busy)
                        running.Add(new WindowLeaveItem("session",row.Session,label,row.Stopping ? "stopping" : "running",workspace,Task:task));
                    foreach (var operation in row.Unresolved)
                        unresolved.Add(new WindowLeaveItem("operation",operation,label,"unknown",workspace));
                }
            }

            var windows=presence.Snapshot(windowId);
            return Results.Json(new WindowLeaveSummary(
                windows.Count, windows.Last, running.ToArray(), pending.ToArray(), unresolved.ToArray(), windows.HasMain), HostJsonContext.Strict.WindowLeaveSummary);
        });
    }
}
