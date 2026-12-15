using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Terminal;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace Longe.Host;

internal sealed record TerminalPreferences(string? Shell,bool History,bool Completion);
internal sealed record TerminalProject(string Key,long Generation,string Token,string Session);
internal sealed record OpenTerminal(string Client,string? Shell,TerminalProject? Project,string? Folder,int Cols,int Rows);
internal sealed record TerminalInput(string Client,string Id,byte[] Data);
internal sealed record TerminalSize(string Client,string Id,int Cols,int Rows);
internal sealed record TerminalClaim(string Client,string Id,bool Force);
internal sealed record TerminalRef(string Id);
internal sealed record TerminalSources(bool History,bool Completion);
internal sealed record TerminalModel(string Action,string? Key=null,long Generation=0,string? Token=null,string? Model=null,
    string? Destination=null);

// R-23, S-45 to S-49. The only way to a user terminal. These routes sit behind the same loopback,
// origin and ticket checks as every other /api path and accept the trusted page alone. The app
// channel (/api/service, /api/authority) has no terminal operation at all.
internal static class TerminalRoutes
{
    private const string Settings="terminal-v1.json";

    internal static void Map(WebApplication app,LocalAccess access,ApplicationCenter center,TerminalHub hub,string home)
    {
        var gate=new Lock();
        var kept=Load(home);
        hub.Choose(kept.History,kept.Completion);
        void Keep(TerminalPreferences next)
        {
            lock (gate)
            {
                if (next==kept) return;
                DevelopmentProfile.Store(home,Settings,next);
                kept=next;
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

        group.MapGet("",()=>Results.Json(new {shells=hub.Shells,shell=kept.Shell,assist=hub.Assist,
            home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}));
        group.MapPost("/open",async (OpenTerminal input)=>
        {
            // The page names a project, the service remembers where it is. Only a folder the user
            // typed or picked in this trusted page is taken as given.
            var folder=input.Project==null ? input.Folder : await FolderAsync(center,input.Project);
            if (folder==null) throw new TerminalError("NO_FOLDER");
            var view=hub.Open(input.Client,input.Shell ?? Preferred(hub,kept.Shell),folder,input.Cols,input.Rows);
            if (input.Shell!=null) Keep(kept with {Shell=input.Shell});
            return Results.Json(view);
        });
        group.MapPost("/input",(TerminalInput input)=>Done(()=>hub.Input(input.Client,input.Id,input.Data)));
        group.MapPost("/resize",(TerminalSize input)=>Done(()=>hub.Resize(input.Client,input.Id,input.Cols,input.Rows)));
        group.MapPost("/claim",(TerminalClaim input)=>Done(()=>hub.Claim(input.Client,input.Id,input.Force)));
        group.MapPost("/close",async (TerminalRef input)=>
        {
            await hub.CloseAsync(input.Id);
            return Results.Json(new {ok=true});
        });
        group.MapPost("/sources",(TerminalSources input)=>
        {
            Keep(kept with {History=input.History,Completion=input.Completion});
            return Results.Json(hub.Choose(input.History,input.Completion));
        });
        // The consent stays bound to the exact workbench instance that gave it.
        ServiceRequest? consent=null;
        group.MapPost("/model",async (TerminalModel input)=>
        {
            switch (input.Action)
            {
                case "disable":
                    consent=null;
                    return Results.Json(hub.DisableModel());
                case "check":
                    return Results.Json(consent==null || hub.Assist.Label==null || await AliveAsync(center,consent) ?
                        hub.Assist : hub.DisableModel("REVOKED"));
                case "offer" or "enable" when input.Key!=null && input.Token!=null:
                    var call=new ServiceRequest(input.Key,input.Generation,input.Token,"suggest",Json(new {}));
                    if (input.Action=="offer") return Results.Json(await AskAsync(center,call,new {action="offer"}));
                    var view=await EnableAsync(center,hub,call,input);
                    consent=call;
                    return Results.Json(view);
                default: throw new TerminalError("BAD_INPUT");
            }
        });

        group.MapGet("/follow",async (HttpContext context)=>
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
                    await JsonSerializer.SerializeAsync(context.Response.Body,frame,DevelopmentProfile.Json,stop.Token);
                    await context.Response.Body.WriteAsync("\n"u8.ToArray(),stop.Token);
                    await context.Response.Body.FlushAsync(stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private static IResult Done(Action action)
    {
        action();
        return Results.Json(new {ok=true});
    }

    private static string? Preferred(TerminalHub hub,string? path)=>hub.Shells.Any(s=>s.Path==path) ? path : null;

    private static TerminalPreferences Load(string home)
    {
        var fallback=new TerminalPreferences(null,true,true);
        try
        {
            return File.Exists(Path.Combine(home,Settings)) ?
                DevelopmentProfile.Load<TerminalPreferences>(home,Settings,8192) : fallback;
        }
        // A display preference cannot keep the Host from starting.
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return fallback; }
    }

    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,DevelopmentProfile.Json);

    private static async Task<string?> FolderAsync(ApplicationCenter center,TerminalProject project)
    {
        var known=(JsonElement)await center.DecideAsync(new(project.Key,project.Generation,project.Token,"folder",
            Json(new {session=project.Session})));
        return known.TryGetProperty("root",out var root) ? root.GetString() : null;
    }

    private static async Task<JsonElement> AskAsync(ApplicationCenter center,ServiceRequest call,object body)=>
        (JsonElement)await center.DecideAsync(call with {Input=Json(body)});

    // A stopped workbench or an edited provider ends it without waiting for the next key.
    private static async Task<bool> AliveAsync(ApplicationCenter center,ServiceRequest call)
    {
        try { return (await AskAsync(center,call,new {action="state"})).GetProperty("enabled").GetBoolean(); }
        catch (Exception e) when (e is HostError or DeskError) { return false; }
    }

    // S-48, R-10. The service compares the destination with the one the user saw before it agrees.
    private static async Task<AssistView> EnableAsync(ApplicationCenter center,TerminalHub hub,ServiceRequest call,
        TerminalModel input)
    {
        var granted=await AskAsync(center,call,new {action="enable",model=input.Model,destination=input.Destination});
        var grant=granted.GetProperty("grant").GetString()!;
        return hub.EnableModel(granted.GetProperty("label").GetString()!,granted.GetProperty("destination").GetString()!,
            async (line,token)=>
            {
                try { return await center.SuggestAsync(call,grant,line,token); }
                catch (DeskError e) { throw new TerminalError(e.Code); }
                catch (HostError) { throw new TerminalError("REVOKED"); }
            });
    }
}
