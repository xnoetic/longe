using Longe.Core;
using Longe.Host;

// S-38, A-75 / R-35. The real Host, journals, consent file and trusted page, with a bundled plan of one wiring.
// The product's own catalogue has none yet, so its composition root cannot show one. Only tests/browser starts
// this, on a throwaway profile: dotnet Longe.WiringFixture.dll <user identity> <provider identity> <interface>
var home = DevelopmentProfile.Home();
using var lease = DevelopmentProfile.Acquire(home);
var access = new LocalAccess(home,TimeProvider.System);
await using var health = new StorageHealth(home);
await using var runtime = new HostRuntime();
await runtime.StartAsync();
await using var center = new ApplicationCenter(home,runtime,
    new Planned(new BuiltinServices(home,health),new WiringLink(args[0],args[1],args[2])),health);
access.BindViewLiveness(center.IsViewLive);
await center.StartAsync();
await using var app = LocalServer.Create(access,DevelopmentProfile.Port(home),health);
WiringRoutes.Map(app,access,center);
var (settings,rail) = (new ShellSettings(home),new RailSettings(home));
app.MapGet("/api/state",() => Results.Json(center.State()));
app.MapGet("/api/storage",() => Results.Json(health.Snapshot));
app.MapGet("/api/preferences",() => Results.Json(settings.Read()));
app.MapGet("/api/rail",() => Results.Json(rail.Read()));
app.MapGet("/api/developer",() => Results.Json(center.DeveloperState()));
app.MapPost("/api/preview",(SignedBundle package) => Results.Json(center.Inspect(package)));
app.MapPost("/api/trial",(Decision input) => Results.Json(center.PrepareTrial(input)));
app.MapPost("/api/actions",async (Decision input) => Results.Json(await center.ApplyAsync(input)));
app.MapGet("/api/open/{key}",async (string key) => Results.Json(await center.OpenAsync(key)));
app.MapPost("/api/call",async (AppCall input) =>
{
    var data = await center.CallAsync(input);
    return Results.Json(new { data.Text,data.Revision });
});
await LocalServer.RunAsync(app,access,home);

internal sealed class Planned(BuiltinServices current, params WiringLink[] plan) : IApplicationServices
{
    public IReadOnlyList<BundledPackage> Included => current.Included;
    public IReadOnlyList<WiringLink> DefaultWirings => plan;
    public bool Retired(string identity) => current.Retired(identity);
    public string Store(string home, string identity, string fallback) => current.Store(home,identity,fallback);
    public IScopedServices Bind(ServiceBinding binding) => current.Bind(binding);
    public string? Export(AppOwner owner) => current.Export(owner);
}
