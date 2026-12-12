using Longe.Core;
using Longe.Host;

try
{
    var home = DevelopmentProfile.Home();
    using var lease = DevelopmentProfile.Acquire(home);
    var access = new LocalAccess(home, TimeProvider.System);
    var packages = Path.Combine(AppContext.BaseDirectory, "packages");
    var service = new HostService(home, packages, new NodeProbe());
    await using var app = LocalServer.Create(access);

    // R-6. Only this explicit process startup may bootstrap. Reading a route never installs anything.
    await service.StartAsync();

    app.MapGet("/api/state", () => Results.Json(service.State()));
    app.MapGet("/api/receipt/{requestId}", (string requestId) => Results.Json(service.Find(requestId)));
    app.MapGet("/api/workbench", () => Results.Json(service.Open()));
    app.MapGet("/api/export", () => Results.Json(new { service.Export().Text }));
    app.MapPost("/api/actions", async (Command input) => Results.Json(await service.ApplyAsync(input)));
    app.MapPost("/api/draft", (DraftEdit input) => Results.Json(new { service.Save(input).Revision }));
    app.MapPost("/api/seed", (HttpRequest request) =>
    {
        if (!access.Authorize(request, ownerOnly: true)) return LocalServer.Error("UNAUTHORIZED", 403);
        return Results.Json(new { created = service.Seed() });
    });

    await LocalServer.RunAsync(app, access, home);
    return 0;
}
catch (Exception ex)
{
    // Do not log data paths, arguments or exception messages that could contain user data.
    Console.Error.WriteLine("Local Host unavailable: " + ex.GetType().Name);
    return 1;
}
