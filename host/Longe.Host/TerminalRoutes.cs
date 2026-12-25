using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Terminal;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace Longe.Host;

internal sealed record TerminalPreferences(string? Shell,bool History,bool Completion);
internal sealed record TerminalProject(string Key,long Generation,string Token,string Session);
internal sealed record OpenTerminal(string Client,string? Shell,TerminalProject? Project,string? Folder,int Cols,int Rows,
    string? Workspace=null);
internal sealed record TerminalInput(string Client,string Id,byte[] Data);
internal sealed record TerminalSize(string Client,string Id,int Cols,int Rows);
internal sealed record TerminalClaim(string Client,string Id,bool Force);
internal sealed record TerminalRef(string Id);
internal sealed record TerminalSources(bool History,bool Completion);
internal sealed record TerminalShellChoice(string? Shell);
internal sealed record TerminalModel(string Action,string? Key=null,long Generation=0,string? Token=null,string? Model=null,
    string? Destination=null);

// R-23, S-45 to S-49. The only way to a user terminal. These routes sit behind the same loopback,
// origin and ticket checks as every other /api path and accept the trusted page alone. The app
// channel (/api/service, /api/authority) has no terminal operation at all.
internal static class TerminalRoutes
{
    private const string Settings="terminal-v1.json";

    private enum ConsentPhase { Unsettled, Disabled, Enabled }

    // Explicit terminal model-assist consent state machine shared between /api/terminal/model and SuggestAsync revocation.
    private sealed class ModelConsentState
    {
        private readonly Lock stateGate=new();
        private ConsentPhase phase=ConsentPhase.Unsettled;
        private ServiceRequest? consent;

        internal bool IsSettled { get { lock (stateGate) return phase!=ConsentPhase.Unsettled; } }
        internal ServiceRequest? Current { get { lock (stateGate) return phase==ConsentPhase.Enabled ? consent : null; } }

        internal ServiceRequest? Disable()
        {
            lock (stateGate)
            {
                var prior=phase==ConsentPhase.Enabled ? consent : null;
                phase=ConsentPhase.Disabled;
                consent=null;
                return prior;
            }
        }

        internal void Enable(ServiceRequest call)
        {
            lock (stateGate)
            {
                phase=ConsentPhase.Enabled;
                consent=call;
            }
        }

        internal bool RevokeIfMatches(ServiceRequest call)
        {
            lock (stateGate)
            {
                if (phase!=ConsentPhase.Enabled || !ReferenceEquals(consent,call)) return false;
                phase=ConsentPhase.Disabled;
                consent=null;
                return true;
            }
        }
    }

    internal static void Map(WebApplication app,LocalAccess access,ApplicationCenter center,TerminalHub hub,string home,
        StorageHealth? storage=null)
    {
        var gate=new Lock();
        var kept=Load(home);
        hub.Choose(kept.History,kept.Completion);
        TerminalPreferences ReadKept() { lock (gate) return kept; }
        TerminalPreferences Keep(Func<TerminalPreferences,TerminalPreferences> update)
        {
            lock (gate)
            {
                var next=update(kept);
                if (next==kept) return kept;
                bool Store() { DevelopmentProfile.Store(home,Settings,next,HostJsonContext.Strict.TerminalPreferences); return true; }
                _=storage==null ? Store() : storage.Save(Store);
                kept=next;
                return kept;
            }
        }

        var group=app.MapGroup("/api/terminal");
        group.AddEndpointFilter(async (context,next)=>
        {
            // The debug key of lg never opens a shell.
            if (context.HttpContext.Request.Headers["X-Longe-Client"]!="ui") return LocalServer.Error("DENIED",403);
            try { return await next(context); }
            catch (TerminalError e) { return LocalServer.Error(e.Code,409); }
        });

        group.MapGet("",()=>Results.Json(new TerminalListPayload(hub.Shells,ReadKept().Shell,hub.Assist,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),HostJsonContext.Strict.TerminalListPayload));
        group.MapPost("/open",async (OpenTerminal input)=>
        {
            // D-42, R-23. Start straight in the bound project root, or fall back to user home (~)
            // when no project folder is available — never force an upfront folder-picker form.
            var fallbackHome=false;
            string? folder;
            if (input.Folder!=null)
            {
                folder=input.Folder;
            }
            else
            {
                folder=input.Project==null ? null : await FolderAsync(center,input.Project);
                if (folder==null)
                {
                    var userHome=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(userHome) && Directory.Exists(userHome))
                    {
                        folder=userHome;
                        fallbackHome=true;
                    }
                }
            }
            if (folder==null) throw new TerminalError("NO_FOLDER");
            var view=hub.Open(input.Client,input.Shell ?? Preferred(hub,ReadKept().Shell),folder,input.Cols,input.Rows,
                input.Workspace,fallbackHome);
            // Host R-27. The shell already runs. Not remembering the choice must not hide it from the user.
            if (input.Shell!=null)
                try { Keep(cur=>cur with {Shell=input.Shell}); }
                catch (HostError e) when (e.Code=="STORAGE_PAUSED") { }
            return Results.Json(view,HostJsonContext.Strict.TerminalView);
        });
        group.MapPost("/input",(TerminalInput input)=>Done(()=>hub.Input(input.Client,input.Id,input.Data)));
        group.MapPost("/resize",(TerminalSize input)=>Done(()=>hub.Resize(input.Client,input.Id,input.Cols,input.Rows)));
        group.MapPost("/claim",(TerminalClaim input)=>Done(()=>hub.Claim(input.Client,input.Id,input.Force)));
        group.MapPost("/close",async (TerminalRef input)=>
        {
            await hub.CloseAsync(input.Id);
            return Results.Json(new OkPayload(true),HostJsonContext.Strict.OkPayload);
        });
        group.MapPost("/sources",(TerminalSources input)=>
        {
            Keep(cur=>cur with {History=input.History,Completion=input.Completion});
            return Results.Json(hub.Choose(input.History,input.Completion),HostJsonContext.Strict.AssistView);
        });
        group.MapPost("/shell",(TerminalShellChoice input)=>
        {
            if (input.Shell!=null && !hub.Shells.Any(s=>s.Path==input.Shell)) throw new TerminalError("NO_SHELL");
            var updated=Keep(cur=>cur with {Shell=input.Shell});
            return Results.Json(new TerminalShellUpdatedPayload(updated.Shell,hub.Shells),HostJsonContext.Strict.TerminalShellUpdatedPayload);
        });
        // The consent stays bound to the exact workbench instance that gave it. The service remembers it
        // across restarts. This process asks once, then only the user or a revocation changes it.
        var consentState=new ModelConsentState();
        var turn=new SemaphoreSlim(1,1);
        app.Lifetime.ApplicationStopped.Register(()=>turn.Dispose());
        group.MapPost("/model",async (TerminalModel input)=>
        {
            await turn.WaitAsync();
            try
            {
                switch (input.Action)
                {
                    case "disable":
                    {
                        var prior=consentState.Disable();
                        var off=hub.DisableModel();
                        if (prior is { } given)
                        {
                            // A stopped workbench has already ended this generation, and the record with it.
                            try { await AskAsync(center,given,JsonSerializer.SerializeToElement(new TerminalActionPayload("disable"),HostJsonContext.Strict.TerminalActionPayload)); }
                            catch (Exception e) when (e is HostError or DeskError) { }
                        }
                        return Results.Json(off,HostJsonContext.Strict.AssistView);
                    }
                    case "check":
                    {
                        var current=consentState.Current;
                        if (current==null || hub.Assist.Label==null)
                        {
                            if (current!=null) consentState.RevokeIfMatches(current);
                            return Results.Json(hub.Assist,HostJsonContext.Strict.AssistView);
                        }
                        if (await AliveAsync(center,current)) return Results.Json(hub.Assist,HostJsonContext.Strict.AssistView);
                        consentState.RevokeIfMatches(current);
                        return Results.Json(hub.DisableModel("REVOKED"),HostJsonContext.Strict.AssistView);
                    }
                    case "resume" when consentState.IsSettled:
                        return Results.Json(hub.Assist,HostJsonContext.Strict.AssistView);
                    case "offer" or "enable" or "resume" when input.Key!=null && input.Token!=null:
                    {
                        var call=new ServiceRequest(input.Key,input.Generation,input.Token,"suggest",JsonSerializer.SerializeToElement(new TerminalActionPayload("state"),HostJsonContext.Strict.TerminalActionPayload));
                        if (input.Action=="offer") return Results.Json(await AskAsync(center,call,JsonSerializer.SerializeToElement(new TerminalActionPayload("offer"),HostJsonContext.Strict.TerminalActionPayload)),HostJsonContext.Strict.JsonElement);
                        var known=await AskAsync(center,call,input.Action=="resume"
                            ? JsonSerializer.SerializeToElement(new TerminalActionPayload("state"),HostJsonContext.Strict.TerminalActionPayload)
                            : JsonSerializer.SerializeToElement(new TerminalEnablePayload("enable",input.Model,input.Destination),HostJsonContext.Strict.TerminalEnablePayload));
                        if (!known.GetProperty("enabled").GetBoolean())
                        {
                            var hadPrior=consentState.Disable()!=null;
                            var why=known.TryGetProperty("issue",out var issueProp) ? issueProp.GetString() : null;
                            return Results.Json(why!=null || hadPrior || hub.Assist.Label!=null
                                ? hub.DisableModel(why)
                                : hub.Assist,HostJsonContext.Strict.AssistView);
                        }
                        consentState.Enable(call);
                        return Results.Json(Connect(center,hub,consentState,call,known),HostJsonContext.Strict.AssistView);
                    }
                    default: throw new TerminalError("BAD_INPUT");
                }
            }
            finally { turn.Release(); }
        });

        group.MapGet("/follow", (RequestDelegate)(async context =>
        {
            // A window may stop reading for as long as it likes. It only misses output.
            if (context.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate=null;
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                app.Lifetime.ApplicationStopping);
            context.Response.ContentType="application/x-ndjson";
            try
            {
                await foreach (var frame in hub.FollowAsync(stop.Token))
                {
                    if (!access.Authorize(context.Request)) return;
                    await JsonSerializer.SerializeAsync(context.Response.Body,frame,HostJsonContext.Strict.TerminalFrame,stop.Token);
                    await context.Response.Body.WriteAsync("\n"u8.ToArray(),stop.Token);
                    await context.Response.Body.FlushAsync(stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        }));
    }

    private static IResult Done(Action action)
    {
        action();
        return Results.Json(new OkPayload(true),HostJsonContext.Strict.OkPayload);
    }

    private static string? Preferred(TerminalHub hub,string? path)=>hub.Shells.Any(s=>s.Path==path) ? path : null;

    private static TerminalPreferences Load(string home)
    {
        var fallback=new TerminalPreferences(null,true,true);
        try
        {
            return File.Exists(Path.Combine(home,Settings)) ?
                DevelopmentProfile.Load(home,Settings,8192,HostJsonContext.Strict.TerminalPreferences) : fallback;
        }
        // A display preference cannot keep the Host from starting.
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return fallback; }
    }

    private static async Task<string?> FolderAsync(ApplicationCenter center,TerminalProject project)
    {
        if (string.IsNullOrEmpty(project.Session)) return null;
        try
        {
            var known=(JsonElement)await center.DecideAsync(new(project.Key,project.Generation,project.Token,"folder",
                JsonSerializer.SerializeToElement(new TerminalFolderQueryPayload(project.Session),HostJsonContext.Strict.TerminalFolderQueryPayload)));
            return known.TryGetProperty("root",out var root) ? root.GetString() : null;
        }
        catch (Exception e) when (e is HostError or DeskError) { return null; }
    }

    private static async Task<JsonElement> AskAsync(ApplicationCenter center,ServiceRequest call,JsonElement body)=>
        (JsonElement)await center.DecideAsync(call with {Input=body});

    // A stopped workbench or an edited provider ends it without waiting for the next key.
    private static async Task<bool> AliveAsync(ApplicationCenter center,ServiceRequest call)
    {
        try { return (await AskAsync(center,call,JsonSerializer.SerializeToElement(new TerminalActionPayload("state"),HostJsonContext.Strict.TerminalActionPayload))).GetProperty("enabled").GetBoolean(); }
        catch (Exception e) when (e is HostError or DeskError) { return false; }
    }

    // S-48, R-10. The service has compared the destination with the one the user saw.
    private static AssistView Connect(ApplicationCenter center,TerminalHub hub,ModelConsentState consentState,
        ServiceRequest call,JsonElement granted)
    {
        var grant=granted.GetProperty("grant").GetString()!;
        return hub.EnableModel(granted.GetProperty("label").GetString()!,granted.GetProperty("destination").GetString()!,
            async (line,token)=>
            {
                try { return await center.SuggestAsync(call,grant,line,token); }
                catch (DeskError e) { throw new TerminalError(e.Code); }
                catch (HostError)
                {
                    consentState.RevokeIfMatches(call);
                    throw new TerminalError("REVOKED");
                }
            });
    }
}
