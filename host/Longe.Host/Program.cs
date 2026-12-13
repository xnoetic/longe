using Longe.Core;
using Longe.Host;

try
{
    var home = DevelopmentProfile.Home();
    using var lease = DevelopmentProfile.Acquire(home);
    var access = new LocalAccess(home, TimeProvider.System);
    await using var runtime = new HostRuntime();
    await runtime.StartAsync();
    await using var center = new ApplicationCenter(home,runtime);
    await center.StartAsync();
    await using var app = LocalServer.Create(access);

    // R-6/R-9. Startup only reconciles already accepted installations. GET cannot install.
    app.MapGet("/api/state", () => Results.Json(center.State()));
    app.MapGet("/api/receipt/{key}/{requestId}", (string key,string requestId) =>
        Results.Json(center.Find(key,requestId)));
    app.MapPost("/api/preview", (SignedBundle package) => Results.Json(center.Inspect(package)));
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

    await LocalServer.RunAsync(app,access,home);
    return 0;
}
catch (Exception ex)
{
    // Never log profile paths, arguments, credentials or user content.
    Console.Error.WriteLine("Local Host unavailable: " + ex.GetType().Name);
    return 1;
}
