using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

// D-28, D-100. The applications that come with Longe. Their sources stay reviewable, and what is delivered is exactly
// the two signed files of each, plus the program of the one that brings one.
//   dotnet run --project build/PrepareBundledApp
//     compares what is signed with the sources. Ordinary builds do this and never sign.
//   dotnet run --project build/PrepareBundledApp -- workbench|skills|shiye|calendar --write [--rotate-development-fixture]
//     signs one of them. Development fixtures only: the private part of the key exists only in this process, so
//     signing again changes the publisher, and that has to be asked for.
var (which,write,rotate) = args switch
{
    [] => ((string?)null,false,false),
    ["workbench" or "skills" or "shiye" or "calendar" or "whiteboard" or "github","--write"] => (args[0],true,false),
    ["workbench" or "skills" or "shiye" or "calendar" or "whiteboard" or "github","--write","--rotate-development-fixture"] => (args[0],true,true),
    _ => throw new ArgumentException("Expected nothing, or: workbench|skills|shiye|calendar|whiteboard|github --write [--rotate-development-fixture]"),
};
if (which is null or "workbench") await WorkbenchAsync();
if (which is null or "skills") await SkillLibraryAsync();
if (which is null or "shiye") await ShiyeAsync();
if (which is null or "calendar") await CalendarAsync();
if (which is null or "whiteboard") await WhiteboardAsync();
if (which is null or "github") await GitHubAsync();

async Task WorkbenchAsync()
{
    const string file = "apps/development-catalog.json";
    var (snapshot,manifest) = await AssembleAsync("apps/workbench",["workbench.css","trajectory.css","liupei.css","files.css","attachments.css","memory.css","taskboard.css","collaboration.css","thread-state-ledger.js","render.js","projection.js","trajectory.js",
    "baici.generated.js","generated-ui.js","conversation.js","dialogue.js","project.js","attachments.js","navigation.js","controls.js","files.js","skills.js","liupei.js","memory.js","taskboard.js","collaboration.js","workbench.js"]);
    var editor = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes("runtime/workbench/Longe.Agent/DocumentService.cs")));
    var descriptor = Encoding.UTF8.GetBytes("documents@1/" + editor);
    if (write)
    {
        using var signer = Signer(file);
        var (package,bundle) = Seal(signer,snapshot,manifest);
        Retire(file,"apps/retired-workbench-identities.json",package.Owner);
        Save(file,new Distribution(signer.ExportSubjectPublicKeyInfo(),bundle,editor,Sign(signer,descriptor),
            Sign(signer,AgentDesk.BundledSkillDescriptor(package.Digest))));
    }
    var expected = Load<Distribution>(file);
    var actual = Compare(expected.Bundle,expected.PublicKey,snapshot,manifest,file);
    using var verifier = ECDsa.Create();
    verifier.ImportSubjectPublicKeyInfo(expected.PublicKey,out _);
    bool Signed(byte[] value,byte[]? signature) => signature != null &&
        verifier.VerifyData(value,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    if (expected.Editor != editor || !Signed(descriptor,expected.EditorSignature)) throw new InvalidDataException("Stale bundled editor.");
    if (!Signed(AgentDesk.BundledSkillDescriptor(actual.Digest),expected.SkillsSignature)) throw new InvalidDataException("Stale bundled skills.");
    Console.WriteLine("Verified bundled application, skills and document service");
}

// D-78, D-99, R-37. Its page and its background program. The program is compiled once, when it is signed: compiling it
// again need not give the same bytes, and the manifest names the ones that were signed. What it was compiled from is
// recorded beside it, so sources that moved on are noticed.
async Task SkillLibraryAsync()
{
    const string file = "apps/skills-catalog.json", archive = "apps/skills-program.zip";
    const string project = "runtime/reuse/src/Longe.Skill.Worker/Longe.Skill.Worker.csproj";
    string[] wanted = ["Longe.AppWorker.dll","Longe.Core.Contracts.dll","Longe.Http.dll","Longe.LocalStorage.dll","Longe.Skill.dll","Longe.Skill.Library.dll",
        "Longe.Skill.Library.Local.dll","Longe.Skill.Worker.dll","Longe.Subprocess.dll","Longe.Workspace.Contracts.dll","Microsoft.Extensions.AI.Abstractions.dll","YamlDotNet.dll"];
    await WorkerBundledAsync("skill library","apps/skills",["skills.css","compare.js","skills.js"],
        file,archive,"apps/retired-skills-identities.json",project,wanted);
}

// M15-5 (#332), D-116, R-37, R-44, R-45, M15-11 (#339 Part 2). Shiye Notes with its background worker,
// private directory, and single-source fragment sanitizer (`web/fragment-sanitizer.js`).
async Task ShiyeAsync()
{
    const string file = "apps/shiye-catalog.json", archive = "apps/shiye-program.zip";
    const string project = "runtime/app-worker/Longe.Shiye.Worker/Longe.Shiye.Worker.csproj";
    string[] wanted = ["Longe.AppWorker.dll","Longe.Shiye.Worker.dll"];
    await WorkerBundledAsync("shiye","apps/shiye",["shiye.css","provenance.js","shiye.js"],
        file,archive,"apps/retired-shiye-identities.json",project,wanted,
        [("/* @fragment-sanitizer.js */","web/fragment-sanitizer.js",WrapFragmentSanitizer)]);
}

// D-121, R-37, R-44, R-45. Bundled Calendar app with its background worker & private directory.
async Task CalendarAsync()
{
    const string file = "apps/calendar-catalog.json", archive = "apps/calendar-program.zip";
    const string project = "runtime/app-worker/Longe.Calendar.Worker/Longe.Calendar.Worker.csproj";
    string[] wanted = ["Longe.AppWorker.dll","Longe.Calendar.Worker.dll"];
    await WorkerBundledAsync("calendar","apps/calendar",["calendar.css","almanac.js","scenes.js","controls.js","vibe.js","calendar.js"],
        file,archive,"apps/retired-calendar-identities.json",project,wanted);
}

// D-128. The whiteboard: one page made of small modules that share one function scope, and its background program.
async Task WhiteboardAsync()
{
    const string file = "apps/whiteboard-catalog.json", archive = "apps/whiteboard-program.zip";
    const string project = "runtime/app-worker/Longe.Whiteboard.Worker/Longe.Whiteboard.Worker.csproj";
    string[] wanted = ["Longe.AppWorker.dll","Longe.Whiteboard.Worker.dll"];
    await WorkerBundledAsync("whiteboard","apps/whiteboard",["whiteboard.css","dom.js","markdown.js","board.js","office.js","store.js",
        "surface.js","cards.js","canvas.js","panels.js","whiteboard.js"],
        file,archive,"apps/retired-whiteboard-identities.json",project,wanted,
        [("/* @baici.generated.js */","apps/workbench/baici.generated.js",null)]);
}

// M19 #439 (D-144 Q7, R-37, R-112, R-116). Bundled Porcelain GitHub app with zero-network cache worker
// and strict GitHub DOM fragment sanitizer (`web/fragment-sanitizer.js`).
async Task GitHubAsync()
{
    const string file = "apps/github-catalog.json", archive = "apps/github-program.zip";
    const string project = "runtime/app-worker/Longe.GitHub.Worker/Longe.GitHub.Worker.csproj";
    string[] wanted = ["Longe.AppWorker.dll","Longe.GitHub.Worker.dll"];
    await WorkerBundledAsync("github","apps/github",["github.css","github.js"],
        file,archive,"apps/retired-github-identities.json",project,wanted,
        [("/* @fragment-sanitizer.js */","web/fragment-sanitizer.js",WrapGitHubFragmentSanitizer)]);
}

static string WrapFragmentSanitizer(string esmSource)
{
    // Keep Shiye's signed bundle byte-identical by slicing before the M19 GitHub extension section (preserving trailing LF).
    const string splitMarker = "\n\n// ---- M19 #439";
    var idx = esmSource.IndexOf(splitMarker, StringComparison.Ordinal);
    var coreSource = idx >= 0 ? esmSource[..(idx + 1)] : esmSource;
    var stripped = coreSource
        .Replace("export const ", "const ", StringComparison.Ordinal)
        .Replace("export function ", "function ", StringComparison.Ordinal);
    // shiye.js reads it off globalThis. A top-level const is never a property of globalThis.
    return "globalThis.LongeFragmentSanitizer = (() => {\n" + stripped +
        "\nreturn { ALLOWED_TAGS, DROP_SUBTREE_TAGS, ALLOWED_CLASSES, ALLOWED_ATTRS_BY_TAG, FRAGMENT_WHITELIST, sanitizeFragment, sanitizeFragmentHtml };\n})();";
}

static string WrapGitHubFragmentSanitizer(string esmSource)
{
    var stripped = esmSource
        .Replace("export const ", "const ", StringComparison.Ordinal)
        .Replace("export function ", "function ", StringComparison.Ordinal);
    return "globalThis.LongeFragmentSanitizer = (() => {\n" + stripped +
        "\nreturn { GITHUB_ALLOWED_TAGS, GITHUB_DROP_SUBTREE_TAGS, GITHUB_FRAGMENT_WHITELIST, normalizeSafeExternalUrl, sanitizeGitHubFragment, sanitizeGitHubFragmentHtml, renderGitHubMarkdown };\n})();";
}

async Task WorkerBundledAsync(string label,string folder,string[] modules,string file,string archive,
    string retiredFile,string project,string[] wanted,(string Marker,string Path,Func<string,string>? Transform)[]? shared = null)
{
    var (source,manifest) = await AssembleAsync(folder,modules,shared);
    var sources = Sources(project);
    if (write)
    {
        using var signer = Signer(file);
        var program = await CompileAsync(project,wanted);
        var (snapshot,named) = Name(source,manifest,program);
        var (package,bundle) = Seal(signer,snapshot,named);
        Retire(file,retiredFile,package.Owner);
        File.WriteAllBytes(archive,program);
        Save(file,new Parcel(signer.ExportSubjectPublicKeyInfo(),bundle,sources));
    }
    var expected = Load<Parcel>(file);
    var (delivered,stated) = Name(source,manifest,File.ReadAllBytes(archive));
    Compare(expected.Bundle,expected.PublicKey,delivered,stated,file);
    if (expected.Source != sources) throw new InvalidDataException($"The program of the {label} is older than its sources. Sign it again.");
    Console.WriteLine($"Verified {label} and its program");

    // The digest belongs to one archive, so it is not in the reviewed manifest.
    static (LocalContentSnapshot,string) Name(LocalContentSnapshot page,string manifest,byte[] program)
    {
        var node = JsonNode.Parse(manifest)!;
        node["worker"]!["digest"] = Convert.ToHexStringLower(SHA256.HashData(program));
        var text = node.ToJsonString(new() { Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return (LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(text),["index.html"] = page.ReadBytes("index.html")
        }),text);
    }
}

// Only named local modules are allowed. No runtime loader or extra sandbox origin.
static async Task<(LocalContentSnapshot,string)> AssembleAsync(string folder,string[] modules,
    (string Marker,string Path,Func<string,string>? Transform)[]? shared = null)
{
    var source = await PluginArtifactArchive.ReadDirectoryAsync(folder);
    var html = source.ReadText("index.html");
    if (source.Paths.Count != modules.Length + 2) throw new InvalidDataException("Unexpected source in " + folder + ".");
    foreach (var name in modules)
    {
        var marker = "/* @" + name + " */";
        var module = source.ReadText(name);
        if (html.Split(marker,StringSplitOptions.None).Length != 2 ||
            module.Contains("</script",StringComparison.OrdinalIgnoreCase) ||
            module.Contains("</style",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid inline module: " + name);
        html = html.Replace(marker,module,StringComparison.Ordinal);
    }
    if (shared != null)
    {
        foreach (var (marker,path,transform) in shared)
        {
            var raw = File.ReadAllText(path,Encoding.UTF8);
            var module = transform != null ? transform(raw) : raw;
            if (html.Split(marker,StringSplitOptions.None).Length != 2 ||
                module.Contains("</script",StringComparison.OrdinalIgnoreCase) ||
                module.Contains("</style",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid shared inline module: " + path);
            html = html.Replace(marker,module,StringComparison.Ordinal);
        }
    }
    var snapshot = LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
    {
        [PluginArtifactArchive.ManifestPath] = source.ReadBytes(PluginArtifactArchive.ManifestPath),
        ["index.html"] = Encoding.UTF8.GetBytes(html)
    });
    return (snapshot,snapshot.ReadText(PluginArtifactArchive.ManifestPath));
}

ECDsa Signer(string file) => File.Exists(file) && !rotate ? throw new InvalidOperationException("A new fixture changes the development publisher.") :
    ECDsa.Create(ECCurve.NamedCurves.nistP256);

static byte[] Sign(ECDsa signer,byte[] value) => signer.SignData(value,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

static (VerifiedPackage,SignedBundle) Seal(ECDsa signer,LocalContentSnapshot snapshot,string manifest)
{
    var bytes = PluginArtifactArchive.Encode(snapshot);
    var bundle = new SignedBundle(manifest,Convert.ToBase64String(Sign(signer,bytes)),Archive:Convert.ToBase64String(bytes));
    return (VerifiedPackage.Inspect(bundle,signer.ExportSubjectPublicKeyInfo()),bundle);
}

static VerifiedPackage Compare(SignedBundle bundle,byte[] publicKey,LocalContentSnapshot snapshot,string manifest,string file)
{
    var actual = VerifiedPackage.Inspect(bundle,publicKey);
    if (bundle.Manifest != manifest || actual.Html != snapshot.ReadText(actual.Application!.Entry))
        throw new InvalidDataException("Stale bundled application: " + file);
    return actual;
}

// D-27, D-59. Who signed it before is kept, so what that one saved can still be exported.
static void Retire(string file,string retiredFile,string owner)
{
    var retired = File.Exists(retiredFile) ? Load<List<string>>(retiredFile) : [];
    if (File.Exists(file))
    {
        using var previous = JsonDocument.Parse(File.ReadAllBytes(file));
        var key = Convert.FromBase64String(previous.RootElement.GetProperty("publicKey").GetString()!);
        var bundle = previous.RootElement.GetProperty("bundle").Deserialize<SignedBundle>(CatalogueJson.Options)!;
        // R-13. The previous fixture may use a manifest form this build no longer admits. Its owner is
        // still its package ID and publisher key.
        using var manifest = JsonDocument.Parse(bundle.Manifest);
        var earlier = manifest.RootElement.GetProperty("packageId").GetString() + "@" + Convert.ToHexStringLower(SHA256.HashData(key));
        if (earlier != owner && !retired.Contains(earlier)) retired.Add(earlier);
    }
    retired.Sort(StringComparer.Ordinal);
    File.WriteAllText(retiredFile,JsonSerializer.Serialize(retired,new JsonSerializerOptions(CatalogueJson.Options) { WriteIndented=true }) + "\n");
}

static T Load<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(file),CatalogueJson.Options)!;
static void Save<T>(string file,T value) => File.WriteAllText(file,JsonSerializer.Serialize(value,CatalogueJson.Options) + "\n");

// R-37. A program archive holds assemblies and nothing else, all at the top level.
static async Task<byte[]> CompileAsync(string project,string[] wanted)
{
    var output = Directory.CreateTempSubdirectory("longe-program-");
    try
    {
        // No symbols and no paths of this computer in what is committed, and no commit either: that would make every
        // commit a different program.
        var root = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar;
        var info = new ProcessStartInfo(Environment.ProcessPath is { } own && Path.GetFileNameWithoutExtension(own) == "dotnet" ? own : "dotnet")
        {
            UseShellExecute=false
        };
        foreach (var argument in new[] { "build",project,"--nologo","--no-incremental","-c","Release","-o",output.FullName,"-v","quiet","-p:DebugType=none",
            "-p:DebugSymbols=false","-p:PathMap=" + root + "=/_/","-p:IncludeSourceRevisionInInformationalVersion=false" }) info.ArgumentList.Add(argument);
        using var build = Process.Start(info)!;
        await build.WaitForExitAsync();
        if (build.ExitCode != 0) throw new InvalidOperationException("The program does not compile.");
        var built = output.GetFiles("*.dll").Select(f => f.Name).ToArray();
        if (!built.ToHashSet(StringComparer.Ordinal).SetEquals(wanted))
            throw new InvalidDataException("Unexpected assemblies: " + string.Join(", ",built.Order(StringComparer.Ordinal)));
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
            foreach (var name in wanted.Order(StringComparer.Ordinal))
            {
                var content = File.ReadAllBytes(Path.Combine(output.FullName,name));
                if (Mentions(content,root) || Mentions(content,Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
                    throw new InvalidDataException("A path of this computer is in " + name);
                var item = zip.CreateEntry(name,CompressionLevel.SmallestSize);
                item.LastWriteTime = new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero);
                using var target = item.Open();
                target.Write(content);
            }
        return bytes.ToArray();
    }
    finally { output.Delete(recursive:true); }

    static bool Mentions(byte[] content,string path) =>
        content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(path)) >= 0 || content.AsSpan().IndexOf(Encoding.Unicode.GetBytes(path)) >= 0;
}

// Everything the program is compiled from: the projects it refers to, with every source in their folders, and the
// settings that apply to them.
static string Sources(string project)
{
    var root = Directory.GetCurrentDirectory();
    var files = new SortedSet<string>(StringComparer.Ordinal);
    var projects = new HashSet<string>(StringComparer.Ordinal);
    void Visit(string path)
    {
        if (!projects.Add(path)) return;
        files.Add(path);
        var folder = Path.GetDirectoryName(path)!;
        foreach (var file in Directory.EnumerateFiles(folder,"*.cs",SearchOption.AllDirectories))
            if (!Path.GetRelativePath(folder,file).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")) files.Add(file);
        for (var above = folder; above.Length >= root.Length; above = Path.GetDirectoryName(above)!)
            foreach (var name in new[] { "Directory.Build.props","Directory.Build.targets","Directory.Packages.props" })
                if (File.Exists(Path.Combine(above,name))) files.Add(Path.Combine(above,name));
        foreach (var item in XDocument.Load(path).Descendants().Where(e => e.Name.LocalName is "ProjectReference" or "Compile" or "EmbeddedResource" && e.Attribute("Include") != null))
        {
            var target = Path.GetFullPath(Path.Combine(folder,item.Attribute("Include")!.Value.Replace('\\','/')));
            // runtime/reuse/Directory.Build.targets sends these to runtime/cordis.
            if (!File.Exists(target)) target = Path.Combine(root,"runtime/cordis/src",Path.GetFileNameWithoutExtension(target),Path.GetFileName(target));
            if (!File.Exists(target)) throw new InvalidDataException("Unknown reference in " + path + ": " + item.Attribute("Include")!.Value);
            if (item.Name.LocalName == "ProjectReference") Visit(target);
            else files.Add(target);
        }
    }
    Visit(Path.GetFullPath(project));
    using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var file in files)
        all.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root,file).Replace('\\','/') + "\n" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))) + "\n"));
    return Convert.ToHexStringLower(all.GetHashAndReset());
}

internal sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature,byte[] SkillsSignature);
internal sealed record Parcel(byte[] PublicKey,SignedBundle Bundle,string Source);

// The development packer reads public catalogue DTOs from both applications.
// Do not put its reflection resolver into the runtime's AOT context.
file static class CatalogueJson
{
    internal static readonly JsonSerializerOptions Options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive=false,
        RespectRequiredConstructorParameters=true,
        AllowDuplicateProperties=false,
        NumberHandling=System.Text.Json.Serialization.JsonNumberHandling.Strict,
        Converters={new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase,allowIntegerValues:false)}
    };
}
