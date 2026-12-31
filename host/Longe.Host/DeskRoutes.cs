using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>D-101, R-48, R-49. The desk's own requests: the applications whose source comes with Longe, and what is
/// inside an installed one. Installing, updating and confirming stay on the ordinary path.</summary>
internal static class DeskRoutes
{
    internal sealed record Pick(string Id);
    // Applications first, then the Agents as the desk lists them.
    private static readonly string[] Order=["notes","tasks",..LocalAgents.All.Select(k=>k.Id)];

    internal static void Map(WebApplication app,ApplicationCenter center)
    {
        // Built once from the files this Longe was built with. Iterate the explicit allowlist only.
        var root=Path.Combine(AppContext.BaseDirectory,"web","shelf");
        var shelf=Order.Select(id=>(Id:id,
            Manifest:JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(root,id,"longe-plugin.json")),
                HostJsonContext.Strict.ApplicationManifest)!)).ToArray();
        // S-41. Capture once during startup. Only the trusted settings page needs the search paths.
        CommandRuntime.Initialize();
        app.MapGet("/api/command-environment",(HttpRequest request)=>
        {
            Trusted(request);
            return Results.Json(CommandRuntime.Describe(),HostJsonContext.Strict.CommandEnvironmentView);
        });
        app.MapGet("/api/shelf",(HttpRequest request)=>
        {
            Trusted(request);
            return Results.Json(shelf.Select(entry=>
            {
                var agent=LocalAgents.All.FirstOrDefault(k=>k.Package==entry.Manifest.PackageId);
                return new ShelfItemPayload(entry.Id,entry.Manifest.PackageId,entry.Manifest.Name,entry.Manifest.Version,entry.Manifest.Capabilities,
                    agent?.Id,agent==null ? null : LocalAgents.Find(agent.Program)!=null,agent?.Destination);
            }).ToArray(),HostJsonContext.Strict.ShelfItemPayloadArray);
        });
        app.MapPost("/api/shelf",async (Pick input,HttpRequest request)=>
        {
            Trusted(request);
            var id=shelf.FirstOrDefault(entry=>entry.Id==input.Id).Id ?? throw new HostError("NO_APP",404);
            return Results.Json(await center.PackAsync(new(Path.Combine(root,id))),HostJsonContext.Strict.Packed);
        });
        app.MapGet("/api/source/{key}",(string key,HttpRequest request)=>
        {
            Trusted(request);
            return Results.Json(center.Source(key),HostJsonContext.Strict.AppSource);
        });
        app.MapPost("/api/source/{key}",async (string key,AppRewrite input,HttpRequest request)=>
        {
            Trusted(request);
            return Results.Json(await center.RewriteAsync(key,input),HostJsonContext.Strict.Packed);
        });
    }

    // Behind LocalServer's loopback, origin and bearer checks. Application frames never carry this header.
    private static void Trusted(HttpRequest request)
    {
        if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
    }
}
