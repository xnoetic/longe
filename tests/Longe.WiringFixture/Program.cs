using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Longe.Core;
using Longe.Host;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

// Only a loopback relay, without starting or opening any Host profile.
if (args is ["--test-relay"])
{
    await using var relay = await Longe.Relay.Tests.LoopbackRelayServer.StartAsync();
    Console.WriteLine(relay.WebSocketUri);
    await Console.In.ReadLineAsync();
    return;
}

// The real Host, journals, consent file and trusted page, with a catalogue the product does not have yet. Only
// tests/browser starts this, on a throwaway profile.
//   dotnet Longe.WiringFixture.dll <user identity> <provider identity> <interface>
//     S-38, A-75 / R-35. A bundled plan of one wiring.
//   dotnet Longe.WiringFixture.dll <folder>
//     F-12, A-80 to A-85. Applications that came with Longe and bring a worker. Each subfolder has a
//     longe-plugin.json, the page it names and program/*.dll.
//   dotnet Longe.WiringFixture.dll <folder> beside
//     F-13, A-91 to A-93. The same ones after everything this build of Longe brings.
//   dotnet Longe.WiringFixture.dll --team-tests local|none
//     A-15. Use the ordinary catalogue with an isolated member profile.
// Distinguish by mode, not argument count. Never treat an option as a directory.
var teamTests = args is ["--team-tests", "local" or "none"];
var beside = args is [_, "beside"];
var fromFolder = args.Length == 1 || beside;
if (args.Length == 2 && !teamTests && !beside ||
    fromFolder && (args[0].StartsWith("--", StringComparison.Ordinal) || !Directory.Exists(args[0])))
    throw new ArgumentException("Expected a fixture directory, a wiring plan or a team test mode.");
var home = DevelopmentProfile.Home();
using var lease = DevelopmentProfile.Acquire(home);
using var endpoint = new LocalEndpoint(home);
var access = new LocalAccess(home,TimeProvider.System);
await using var health = new StorageHealth(home);
await using var runtime = new HostRuntime();
await runtime.StartAsync();
await using var center = new ApplicationCenter(home,runtime,new Supplied(new BuiltinServices(home,health),
    fromFolder ? Shelf(args[0]) : [],beside,
    args.Length == 3 ? [new WiringLink(args[0],args[1],args[2])] : []),health);
access.BindViewLiveness(center.IsViewLive);
await center.StartAsync();
await using var app = LocalServer.Create(access,DevelopmentProfile.Port(home),health);
WiringRoutes.Map(app,access,center);
AppWorkerRoutes.Map(app,center);
DeskRoutes.Map(app,center);
await using var teams = teamTests
    ? new TestTeamDesk(args[1] == "local").Open(app, home) : null;
var (settings,rail) = (new ShellSettings(home),new RailSettings(home));
app.MapGet("/api/state",() => Results.Json(center.State()));
app.MapGet("/api/storage",() => Results.Json(health.Snapshot));
app.MapGet("/api/preferences",() => Results.Json(settings.Read()));
app.MapGet("/api/rail",() => Results.Json(rail.Read()));
var groups = new RailGroupSettings(home);
app.MapGet("/api/rail/groups",() => Results.Json(groups.Read()));
app.MapGet("/api/remote",() => Results.Json(RemoteAccessState.Default));
app.MapGet("/api/developer",() => Results.Json(center.DeveloperState()));
app.MapGet("/api/catalogue",() => Results.Json(center.Catalogue()));
app.MapPost("/api/preview",(SignedBundle package) => Results.Json(center.Inspect(package)));
app.MapPost("/api/trial",(Decision input) => Results.Json(center.PrepareTrial(input)));
app.MapPost("/api/actions",async (Decision input) => Results.Json(await center.ApplyAsync(input)));
app.MapGet("/api/open/{key}",async (string key) => Results.Json(await center.OpenAsync(key)));
app.MapPost("/api/call",async (AppCall input) =>
{
    var data = await center.CallAsync(input);
    return Results.Json(new { data.Text,data.Revision });
});
// The workbench page.
app.MapPost("/api/service",async (ServiceRequest call) => Results.Json(await center.InvokeAsync(call)));
await LocalServer.RunAsync(app,access,endpoint);

static BundledPackage[] Shelf(string folder)
{
    // The same publisher and the same bytes after a restart.
    using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var file = Path.Combine(folder,"publisher.key");
    if (File.Exists(file)) signer.ImportPkcs8PrivateKey(File.ReadAllBytes(file),out _);
    else File.WriteAllBytes(file,signer.ExportPkcs8PrivateKey());
    return Directory.GetDirectories(folder).Order(StringComparer.Ordinal).Select(source =>
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
            foreach (var path in Directory.GetFiles(Path.Combine(source,"program")).Order(StringComparer.Ordinal))
            {
                var item = zip.CreateEntry(Path.GetFileName(path));
                item.LastWriteTime = new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero);
                using var target = item.Open();
                target.Write(File.ReadAllBytes(path));
            }
        var program = bytes.ToArray();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source,"longe-plugin.json")))!;
        manifest["worker"]!["digest"] = Convert.ToHexStringLower(SHA256.HashData(program));
        var (text,entry) = (manifest.ToJsonString(),(string)manifest["entry"]!);
        var archive = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(text),
            [entry] = File.ReadAllBytes(Path.Combine(source,entry))
        }));
        var signature = signer.SignData(archive,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new BundledPackage(signer.ExportSubjectPublicKeyInfo(),"随附发布者",
            new SignedBundle(text,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(archive)),Program:program);
    }).ToArray();
}

internal sealed class Supplied(BuiltinServices current, BundledPackage[] shelf, bool beside, WiringLink[] plan) : IApplicationServices
{
    // Alone on the shelf nothing installs itself: that waits for the workbench (R-44).
    public IReadOnlyList<BundledPackage> Included { get; } = shelf.Length == 0 ? current.Included :
        beside ? [..current.Included,..shelf] : shelf;
    public IReadOnlyList<WiringLink> DefaultWirings => plan;
    public bool Retired(string identity) => current.Retired(identity);
    public string Store(string home, string identity, string fallback) => current.Store(home,identity,fallback);
    public string Place(string home, string identity, string fallback) => current.Place(home,identity,fallback);
    public IScopedServices Bind(ServiceBinding binding) => current.Bind(binding);
    public string? Export(AppOwner owner) => current.Export(owner);
}
