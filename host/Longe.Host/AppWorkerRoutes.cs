using Longe.Core;
using Microsoft.AspNetCore.Http.Features;

namespace Longe.Host;

// F-12, R-40, R-43. The owner's side of an application's worker. An application's own page reaches it through the
// wiring socket (WiringRoutes), and no page can restart it or take its files.
internal static class AppWorkerRoutes
{
    internal sealed record WorkerRetry(string Key);

    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        // R-40. Only the owner's own click. The answer says whether it came up.
        app.MapPost("/api/worker/retry", async (WorkerRetry input,HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
            return Results.Json(await center.RetryWorkerAsync(input.Key), HostJsonContext.Strict.WorkerView);
        });
        // R-43. The headers go out when the files are at rest, so the window can tell waiting from packing.
        // A failure after that breaks the connection: half an archive never looks like a whole one.
        app.MapGet("/api/files/{key}", async (string key,HttpContext context) =>
        {
            // Closing Longe does not wait for a long one.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,app.Lifetime.ApplicationStopping);
            await center.ExportFilesAsync(key,async () =>
            {
                // ZipArchive still ends each entry with a synchronous write, also when it is disposed asynchronously.
                context.Features.GetRequiredFeature<IHttpBodyControlFeature>().AllowSynchronousIO = true;
                context.Response.ContentType = "application/zip";
                await context.Response.StartAsync(stop.Token);
                return context.Response.Body;
            },stop.Token);
        });
    }
}
