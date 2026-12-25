using Longe.Core;
using Longe.Terminal;

namespace Longe.Host;

/// <summary>
/// Single source of truth registering every HTTP, static-resource, NDJSON and WebSocket route
/// on <see cref="WebApplication"/>. Shared by <c>Program.cs</c> and the <c>EndpointDataSource</c>
/// runtime introspection route-contract gate (<c>contracts/ROUTES.md</c>).
/// </summary>
internal static class HostRoutes
{
    internal static void MapAll(
        WebApplication app,
        LocalAccess access,
        ApplicationCenter center,
        TerminalHub terminals,
        ShellSettings settings,
        RailSettings rail,
        StorageHealth health,
        StorageCleaner cleaner)
    {
        TerminalRoutes.Map(app, access, center, terminals, home: cleaner.Home, health);
        UsageRoutes.Map(app, center);
        WiringRoutes.Map(app, access, center);
        DeskRoutes.Map(app, center);

        // R-6/R-9. Startup only reconciles already accepted installations. GET cannot install.
        app.MapGet("/api/state", () => Results.Json(center.State(), HostJsonContext.Strict.CenterView));
        // S-26, S-27, R-28. Reading never probes or writes. Only the user's own click checks again.
        app.MapGet("/api/storage", () => Results.Json(health.Snapshot, HostJsonContext.Strict.StorageHealthSnapshot));
        app.MapPost("/api/storage/recheck", async (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            if (!(await health.RecheckAsync()).AdmissionPaused) await center.ResumeAsync();
            return Results.Json(health.Snapshot, HostJsonContext.Strict.StorageHealthSnapshot);
        });
        app.MapGet("/api/storage/overview", () => Results.Json(cleaner.GetOverview(), HostJsonContext.Strict.StorageOverview));
        app.MapPost("/api/storage/scan", (StorageScanInput? input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Scan(input), HostJsonContext.Strict.StorageScanResult);
        });
        app.MapPost("/api/storage/clean", (StorageCleanInput input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Execute(input), HostJsonContext.Strict.StorageCleanResult);
        });
        app.MapPost("/api/storage/audit", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(cleaner.Audit(), HostJsonContext.Strict.StorageAuditResult);
        });
        app.MapGet("/api/preferences", () => Results.Json(settings.Read(), HostJsonContext.Strict.ShellPreferences));
        app.MapPost("/api/preferences", (ShellPreferencesPatch input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => settings.Apply(input)), HostJsonContext.Strict.ShellPreferences);
        });
        app.MapPost("/api/preferences/instructions-folder", async (HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(
                new FolderPayload(await ProjectPicker.RunAsync(ProjectPicker.InstructionsPrompt, token)),
                HostJsonContext.Strict.FolderPayload);
        });
        app.MapGet("/api/rail", () => Results.Json(rail.Read(), HostJsonContext.Strict.RailView));
        app.MapPost("/api/rail", (RailView input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => rail.Save(input)), HostJsonContext.Strict.RailView);
        });
        app.MapGet("/api/catalogue", () => Results.Json(center.Catalogue(), HostJsonContext.Strict.CatalogueEntryArray));
        app.MapGet("/api/history/{key}", async (string key) =>
            Results.Json(new TextPayload(await center.ExportSessionsAsync(key) ?? throw new HostError("NO_DATA")),
                HostJsonContext.Strict.TextPayload));
        app.MapPost("/api/service", async (ServiceRequest call) =>
            LocalServer.JsonValue(await center.InvokeAsync(call)));
        app.MapPost("/api/authority", async (ServiceRequest call, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui" || call.Operation is "picker" or "usage")
                throw new HostError("DENIED", 403);
            return LocalServer.JsonValue(await center.DecideAsync(call));
        });
        app.MapPost("/api/picker", (ServiceRequest call, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return ProjectPicker.ChooseAsync(center, call, token);
        });
        app.MapGet("/api/receipt/{key}/{requestId}", (string key, string requestId) =>
            Results.Json(center.Find(key, requestId), HostJsonContext.Strict.Receipt));
        app.MapPost("/api/preview", (SignedBundle package) =>
            Results.Json(center.Inspect(package), HostJsonContext.Strict.Preview));
        // R-22..R-24. Developer mode and packing belong to the owner's trusted management UI only: never lg,
        // an application page, an Agent or an executor. The confirmation itself is the UI's dialog.
        app.MapGet("/api/developer", () => Results.Json(center.DeveloperState(), HostJsonContext.Strict.DeveloperModeView));
        app.MapPost("/api/developer", async (DeveloperSwitch input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.SwitchDeveloperModeAsync(input), HostJsonContext.Strict.DeveloperModeView);
        });
        app.MapPost("/api/developer/folder", async (HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            if (!center.DeveloperState().Enabled) throw new HostError("DENIED", 403);
            return Results.Json(
                new FolderPayload(await ProjectPicker.RunAsync(ProjectPicker.PackPrompt, token)),
                HostJsonContext.Strict.FolderPayload);
        });
        app.MapPost("/api/developer/pack", async (PackRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.PackAsync(input), HostJsonContext.Strict.Packed);
        });
        app.MapPost("/api/trial", (Decision input) =>
            Results.Json(center.PrepareTrial(input), HostJsonContext.Strict.TrialPage));
        app.MapPost("/api/actions", async (Decision input) =>
            Results.Json(await center.ApplyAsync(input), HostJsonContext.Strict.Receipt));
        // R-10. Void the window's own unanswered request; never resends it.
        app.MapPost("/api/void", async (VoidRequest input) =>
            Results.Json(await center.VoidAsync(input), HostJsonContext.Strict.Receipt));
        app.MapGet("/api/open/{key}", async (string key) =>
            Results.Json(await center.OpenAsync(key), HostJsonContext.Strict.OpenedApplication));
        app.MapPost("/api/call", async (AppCall input) =>
        {
            var data = await center.CallAsync(input);
            return Results.Json(new CallDataPayload(data.Text, data.Revision), HostJsonContext.Strict.CallDataPayload);
        });
        app.MapGet("/api/export/{key}", (string key) =>
            Results.Json(new TextPayload(center.Export(key).Text), HostJsonContext.Strict.TextPayload));
        app.MapGet("/api/previous", () =>
            Results.Json(new TextPayload(center.PreviousContent().Text), HostJsonContext.Strict.TextPayload));

        // S-10 / R-15. Host-tracked system views. Registering metadata leaves the view pending until
        // the detached window redeems its one-time ticket and attaches; closing revokes unused tickets.
        app.MapGet("/api/views", () => Results.Json(center.Views(), HostJsonContext.Strict.ViewsSnapshot));
        app.MapGet("/api/views/{viewId}", (string viewId) =>
            Results.Json(center.GetView(viewId), HostJsonContext.Strict.ViewSummary));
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
            return Results.Json(new ViewRegisteredPayload(view, ticket), HostJsonContext.Strict.ViewRegisteredPayload);
        });
        app.MapPost("/api/views/{viewId}/attach", (string viewId, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.AttachView(viewId), HostJsonContext.Strict.ViewSummary);
        });
        app.MapPost("/api/views/{viewId}/close", (string viewId, ViewCloseRequest? input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            access.RevokeViewTickets(viewId);
            return Results.Json(center.CloseView(viewId, input?.Reason), HostJsonContext.Strict.ViewSummary);
        });
    }
}
