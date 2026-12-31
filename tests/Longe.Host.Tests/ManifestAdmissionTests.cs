using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// M4 acceptance at the Host boundary: A-40..A-43, A-50, A-51, A-53, A-54, A-58 (single package),
// with real signatures, archives and journals. The UI half is in tests/browser.
public sealed partial class CenterScenarios
{
    private static string Fp(ECDsa key) => VerifiedPackage.Hash(key.ExportSubjectPublicKeyInfo());
    private static string AppKey(string identity) => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(identity));

    // A package with exactly the given manifest text, signed by `signer` (the profile's development key by default).
    private SignedBundle Raw(string manifest, string entry, ECDsa? signer = null, string? html = null)
    {
        var files = new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifest),
            [entry] = Encoding.UTF8.GetBytes(html ?? "<!doctype html><html><body>raw</body></html>")
        };
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var signature = (signer ?? author).SignData(bytes,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(manifest,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(bytes));
    }

    private static string Manifest(string id, string tail = "", string contract = ">=1.0.0 <2.0.0",
        string capabilities = """["data.read","data.write"]""", string version = "1.0.0") =>
        $$"""{"packageId":"test.{{id}}","name":"{{id}}","version":"{{version}}","kind":"bundle","entry":"{{id}}.html","contract":"{{contract}}","capabilities":{{capabilities}}{{tail}}}""";

    private static HostError Refused(Func<object> action) => Assert.Throws<HostError>(() => action());

    private string[] Written() => Directory.EnumerateFileSystemEntries(Path.Combine(home,"applications"),"*",
        SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

    private async Task<(HostRuntime Runtime, ApplicationCenter Center)> Open(IApplicationServices? services = null,
        IReadOnlyCollection<string>? registered = null)
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,services) { Registered = registered ?? Admission.Registered };
        await center.StartAsync();
        return (runtime,center);
    }

    private static async Task Close((HostRuntime Runtime, ApplicationCenter Center) host)
    {
        await host.Center.DisposeAsync();
        await host.Runtime.DisposeAsync();
    }

    private void Mode(bool on) => DevelopmentProfile.Store(home,DeveloperModeRecord.File,new DeveloperModeRecord(on,[]));

    // R-11, D-69. A page may unpack to 1 MiB, but the archive that carries it stays within 512 KiB.
    [Fact]
    public void R11_PageAndArchiveHaveSeparateLimits()
    {
        var key = author.ExportSubjectPublicKeyInfo();
        var manifest = Manifest("big");
        var room = VerifiedPackage.MaxPayload - Encoding.UTF8.GetByteCount(manifest);
        Assert.Equal(room,VerifiedPackage.Inspect(Raw(manifest,"big.html",html:new string('a',room)),key).Html.Length);
        Assert.Equal("BAD_PACKAGE",Refused(() => VerifiedPackage.Inspect(Raw(manifest,"big.html",html:new string('a',room + 1)),key)).Code);
        var noise = Convert.ToHexString(RandomNumberGenerator.GetBytes((VerifiedPackage.MaxPayload - 1024) / 2));
        var dense = Raw(manifest,"big.html",html:noise + "é");
        Assert.InRange(Convert.FromBase64String(dense.Archive!).Length,VerifiedPackage.MaxArchive,VerifiedPackage.MaxPayload);
        Assert.Throws<HostError>(() => VerifiedPackage.Inspect(dense,key));
    }

    [Fact]
    public async Task A40_UnsupportedDeclarationsAreListedInOrderWhateverTheModeOrOtherFaults()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cases = new (SignedBundle Package, string[] Expected)[]
        {
            (Raw(Manifest("one",""","bundle":{"patches":[]},"replaces":["editor"],"themes":[{}]"""),"one.html"),
                ["patches","replaces","themes"]),
            (Raw("""{"packageId":"test.two","name":"two","version":"1.0.0","kind":"assembly","entry":"two.html","sensorPresets":[],"api":1}""","two.html"),
                ["assembly","sensorPresets"]),
            (Raw(Manifest("three",""","catalog":{},"blueprintTemplates":[]""",contract:"^1.0.0"),"three.html"),
                ["assembly","blueprintTemplates"]),
            (Raw("""{"packageId":"test.four","entry":"four.dll","patches":[],"name":7}""","four.dll"),["patches","assembly"])
        };
        // Developer mode on: signed by this profile's development key.
        var (runtime,center) = await Open();
        foreach (var (package,expected) in cases)
        {
            var error = Refused(() => center.Inspect(package));
            Assert.Equal("UNSUPPORTED_DECLARATION",error.Code);
            Assert.Equal(expected,(string[])error.Detail!);
            // Skipping the preview and confirming directly is refused the same way.
            var direct = new Decision(AppKey("test.x@" + Fp(author)),new Command(Guid.NewGuid().ToString("N"),"install",0,0,
                new string('0',64)),package,"seal");
            Assert.Equal("UNSUPPORTED_DECLARATION",(await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(direct))).Code);
        }
        Assert.Empty(Written());
        await Close((runtime,center));

        // Developer mode off: the same packages from a trusted publisher in the bundled catalogue.
        Mode(false);
        var bundled = cases.Select(c => Raw(c.Package.Manifest,
            JsonDocument.Parse(c.Package.Manifest).RootElement.GetProperty("entry").GetString()!,publisher)).ToArray();
        var provider = new ExampleProvider
        {
            Included = bundled.Select(b => new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"另一位发布者",b)).ToArray()
        };
        (runtime,center) = await Open(provider);
        for (var i = 0; i < bundled.Length; i++)
        {
            var error = Refused(() => center.Inspect(bundled[i]));
            Assert.Equal("UNSUPPORTED_DECLARATION",error.Code);
            Assert.Equal(cases[i].Expected,(string[])error.Detail!);
        }
        // The bundled catalogue treats them as unavailable; management still opens.
        Assert.Empty(center.Catalogue());
        Assert.Equal("management",center.State().View);
        // Not a Longe package at all: the legacy format is only a bad package, nothing itemized.
        var legacy = Refused(() => center.Inspect(cases[0].Package with { Runtime = "module.exports = {}" }));
        Assert.Equal(("BAD_PACKAGE",(object?)null),(legacy.Code,legacy.Detail));
        Assert.Empty(Written());
        await Close((runtime,center));
    }

    [Theory]
    [InlineData(">=1.0.0 <2.0.0","""["data.read"]""","OK")]
    [InlineData(">=2.0.0 <3.0.0","""["sessions@1"]""","OK")]
    [InlineData(">=1.2.0 <2.0.0","""["data.read"]""","INCOMPATIBLE")]
    [InlineData(">=3.0.0 <4.0.0","""["sessions@1"]""","INCOMPATIBLE")]
    [InlineData(">=2.1.0 <3.0.0","""["sessions@1"]""","INCOMPATIBLE")]
    [InlineData(">=1.0.0","""["data.read"]""","BAD_PACKAGE")]
    [InlineData(">=2.0.0 <2.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData(">=1.0.0 <3.0.0","""["data.read"]""","BAD_PACKAGE")]
    [InlineData(">=2.0.0 <3.0.1","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData(">=2.0.0-beta <3.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData(">=02.0.0 <3.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData("^2.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData("~2.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData("=2.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData(">=2.0.0  <3.0.0","""["sessions@1"]""","BAD_PACKAGE")]
    [InlineData(">=1.0.0 <2.0.0","""["sessions@1"]""","UNSUPPORTED_PERMISSION")]
    [InlineData(">=2.0.0 <3.0.0","""["data.read"]""","UNSUPPORTED_PERMISSION")]
    public async Task A41_ContractRangeSelectsOneSupportedContract(string contract, string capabilities, string expected)
    {
        var (runtime,center) = await Open();
        var package = Raw(Manifest("range",contract:contract,capabilities:capabilities),"range.html");
        if (expected == "OK")
        {
            var preview = center.Inspect(package);
            Assert.Equal(contract.StartsWith(">=1",StringComparison.Ordinal) ? "1.0.0" : "2.0.0",preview.Contract);
        }
        else
        {
            var error = Refused(() => center.Inspect(package));
            Assert.Equal(expected,error.Code);
            if (expected == "INCOMPATIBLE")
                Assert.Equal(JsonSerializer.Serialize(new { required = contract, supported = new[] { "1.0.0","2.0.0" } }),
                    JsonSerializer.Serialize(error.Detail));
        }
        Assert.Empty(Written());
        await Close((runtime,center));
    }

    [Fact]
    public async Task A42_OutdatedManifestFieldsAreRefusedBeforeConfirmation()
    {
        var (runtime,center) = await Open();
        foreach (var manifest in new[]
        {
            """{"packageId":"test.old","name":"old","version":"1.0.0","kind":"bundle","entry":"old.html","api":1,"capabilities":["data.read"]}""",
            """{"packageId":"test.old","name":"old","version":"1.0.0","kind":"bundle","entry":"old.html","data":1,"capabilities":["data.read"]}""",
            """{"packageId":"test.old","name":"old","version":"1.0.0","kind":"bundle","entry":"old.html","api":1,"data":1,"capabilities":["data.read"]}""",
            Manifest("old",""","api":1,"data":1""")
        })
            Assert.Equal("OUTDATED_MANIFEST",Refused(() => center.Inspect(Raw(manifest,"old.html"))).Code);
        // R-11. Unknown, repeated or mistyped fields.
        foreach (var manifest in new[]
        {
            Manifest("odd",""","extra":true"""),
            Manifest("odd",""","dependencies":null"""),
            Manifest("odd",""","experimental":"one" """.Trim()),
            Manifest("odd",capabilities:"\"data.read\""),
            """{"packageId":"test.odd","Name":"odd","version":"1.0.0","kind":"bundle","entry":"odd.html","contract":">=1.0.0 <2.0.0","capabilities":["data.read"]}""",
            """{"packageId":"test.odd","name":"odd","name":"odd","version":"1.0.0","kind":"bundle","entry":"odd.html","contract":">=1.0.0 <2.0.0","capabilities":["data.read"]}""",
            Manifest("odd",version:"1.0")
        })
            Assert.Equal("BAD_PACKAGE",Refused(() => center.Inspect(Raw(manifest,"odd.html"))).Code);
        Assert.Empty(Written());
        await Close((runtime,center));
    }

    // D-51. The package-ID rule the Host keeps from the legacy admission (VerifiedPackage.PackageId): labels
    // separated by dots, at least two, each non-empty, made of a-z, 0-9 and '-', not starting or ending with
    // '-', at most 128 characters in all. The legacy rule allowed 214; the Host's limit stays. The first
    // groups are the cases of the reuse packages batch (Longe.PluginPackages.Tests and the Lean model
    // Packages/Admission), moved here before #111 removed it; the rest put each clause at its edge.
    public static TheoryData<string,bool> PackageIds => new()
    {
        // The IDs the legacy tests admitted.
        { "dev.example.notify",true }, { "dev.example.team",true }, { "dev.example.teampkg",true },
        { "dev.example.channel-tg",true }, { "dev.example.channels",true }, { "dev.example.memory",true },
        { "dev.example.dep",true }, { "dev.example.multi",true },
        // Packages/Admission: a label may start with a digit (new_digit_pkgid_bundle_ok); the media-library IDs.
        { "9lives.tools",true }, { "dev.longe.plugin.media-library",true }, { "dev.longe.plugin.media-library-web",true },
        // ParseManifest_InvalidPackageIdRejected, Requires_rejects_invalid_package_id, isValidPackageId_nonempty.
        { "single",false }, { "Dev.Example.Notify",false }, { "-dev.example",false }, { "BAD_ID",false }, { "",false },
        // The clauses at their edges.
        { "a.b",true }, { "dev..example",false }, { ".dev.example",false }, { "dev.example.",false },
        { "dev-.example",false }, { "dev.example-",false }, { "dev.ex_ample",false }, { "dev.exämple",false },
        { new string('a',126) + ".b",true }, { new string('a',127) + ".b",false }
    };

    // R-11, R-16. The ID of the package itself and the ID a dependency names. A bad one is a bad package
    // before confirmation; a good dependency ID gets as far as the presence check (R-17).
    [Theory]
    [MemberData(nameof(PackageIds))]
    public async Task R11_R16_PackageIdsFollowTheHostRule(string packageId, bool valid)
    {
        var (runtime,center) = await Open();
        var own = Raw($$"""{"packageId":{{JsonSerializer.Serialize(packageId)}},"name":"rule","version":"1.0.0","kind":"bundle","entry":"rule.html","contract":">=1.0.0 <2.0.0","capabilities":["data.read"]}""",
            "rule.html");
        var dependent = Make("dependent",dependencies:[new Dependency(Fp(author),packageId,">=1.0.0 <2.0.0")]);
        if (valid)
        {
            var preview = center.Inspect(own);
            Assert.Equal(("install",packageId),(preview.Action,preview.Application.PackageId));
            Assert.Equal("DEPENDENCY_UNMET",Refused(() => center.Inspect(dependent)).Code);
        }
        else
        {
            Assert.Equal("BAD_PACKAGE",Refused(() => center.Inspect(own)).Code);
            Assert.Equal("BAD_PACKAGE",Refused(() => center.Inspect(dependent)).Code);
        }
        Assert.Empty(Written());
        await Close((runtime,center));
    }

    // A pre-M4 installation: a package in the former api/data form, recorded as installed by an
    // earlier Longe, with saved content. `disabled` adds the user's later stop.
    private string Seed(string id, string text, bool disabled, ECDsa? signer = null)
    {
        signer ??= author;
        var manifest = $$"""{"packageId":"test.{{id}}","name":"{{id}}","version":"1.0.0","kind":"bundle","entry":"{{id}}.html","api":1,"data":1,"capabilities":["data.read","data.write"]}""";
        var old = Raw(manifest,id + ".html",signer);
        var identity = "test." + id + "@" + Fp(signer);
        var path = Path.Combine(home,"applications",AppKey(identity));
        DevelopmentProfile.InitializeApp(path,new AppLabel(identity,id));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(old.Archive!)));
        var receipts = new List<Receipt>
        {
            new("user",Guid.NewGuid().ToString("N"),new string('a',64),"install","applied","OK","1.0.0",digest,1,1)
        };
        if (disabled) receipts.Add(new("user",Guid.NewGuid().ToString("N"),new string('b',64),"disable","applied","OK",null,null,1,2));
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,new Registry(1,identity,disabled ? "disabled" : "active",
            receipts.Count,1,old,null,receipts.ToArray(),old));
        DevelopmentProfile.Store(path,DevelopmentProfile.Draft,new Draft(1,identity,text,1));
        return AppKey(identity);
    }

    private static AppSummary App(ApplicationCenter center, string key) =>
        Assert.Single(center.State().Applications,a => a.Key == key);

    [Fact]
    public async Task A43_OutdatedInstallationsGoToRepairOrStayStoppedAndRecoverWithTheirContent()
    {
        var notes = Seed("notes","第一章",disabled:false);
        var counter = Seed("counter","两千字",disabled:true);
        var (runtime,center) = await Open();
        var fresh = Choose(center,Make("fresh"));
        await center.ApplyAsync(fresh);
        var before = App(center,fresh.Key).Installation;
        await Close((runtime,center));

        for (var start = 0; start < 2; start++)
        {
            (runtime,center) = await Open();
            var repaired = App(center,notes).Installation;
            Assert.Equal(("repair","OUTDATED_MANIFEST"),(repaired.State,repaired.Diagnostic));
            Assert.Equal("第一章",center.Export(notes).Text);
            var stopped = App(center,counter).Installation;
            Assert.Equal("disabled",stopped.State);
            Assert.Equal("OUTDATED_MANIFEST",Assert.Single(stopped.Actions,a => a.Action == "enable").Code);
            var other = App(center,fresh.Key).Installation;
            Assert.Equal((before.State,before.Generation,before.ReceiptCount),(other.State,other.Generation,other.ReceiptCount));
            if (start == 0) await Close((runtime,center));
        }

        // Recover with a new-form package by the same publisher: content kept, a new generation.
        var restore = Choose(center,Make("notes","1.0.1"));
        Assert.Equal("restore",restore.Change.Action);
        Assert.Equal("applied",(await center.ApplyAsync(restore)).Phase);
        Assert.Equal(("active",2L),(App(center,notes).Installation.State,App(center,notes).Installation.Generation!.Value));
        Assert.Equal("第一章",center.Export(notes).Text);
        // A stopped one only leaves by uninstalling; uninstalling keeps content for the reinstall.
        await center.ApplyAsync(Request(center,counter,"uninstall"));
        var again = Choose(center,Make("counter","1.0.1"));
        Assert.Equal("reinstall",again.Change.Action);
        await center.ApplyAsync(again);
        Assert.Equal("两千字",center.Export(counter).Text);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A54_LocallySignedAppsFromAnEarlierDebugBuildWaitForDeveloperMode()
    {
        var notes = Seed("notes","第一章",disabled:false);
        Mode(false);
        var (runtime,center) = await Open();
        var state = App(center,notes).Installation;
        Assert.Equal(("repair","BAD_SIGNATURE"),(state.State,state.Diagnostic));
        // Not even a new-form package is trusted while the mode is closed, and nothing hints at the mode.
        Assert.Equal("BAD_SIGNATURE",Refused(() => center.Inspect(Make("notes","1.0.1"))).Code);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
        var restore = Choose(center,Make("notes","1.0.1"));
        Assert.Equal(Fp(author),center.Inspect(Make("notes","1.0.2")).Fingerprint);
        await center.ApplyAsync(restore);
        Assert.Equal(("active",2L),(App(center,notes).Installation.State,App(center,notes).Installation.Generation!.Value));
        Assert.Equal("第一章",center.Export(notes).Text);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A58_DataVersionNeverChangesAcrossUpgradeOrRestore()
    {
        var (runtime,center) = await Open();
        var installed = Choose(center,Make("notes","1.2.0"));
        await center.ApplyAsync(installed);
        var crossing = Make("notes","2.0.0",scopes:["sessions@1"],api:2,data:2);
        var error = Refused(() => center.Inspect(crossing));
        Assert.Equal("DATA_VERSION_CHANGED",error.Code);
        Assert.Equal(JsonSerializer.Serialize(new { current = 1, candidate = 2 }),JsonSerializer.Serialize(error.Detail));
        Assert.Equal("1.2.0",App(center,installed.Key).Installation.Version);
        await Close((runtime,center));

        // A fresh profile installs 2.0.0 as usual.
        var other = home + "-fresh";
        DevelopmentProfile.InitializeHost(other);
        File.WriteAllBytes(Path.Combine(other,VerifiedPackage.TrustFile),author.ExportSubjectPublicKeyInfo());
        DevelopmentProfile.Store(other,DeveloperModeRecord.File,new DeveloperModeRecord(true,[]));
        try
        {
            await using var engine = new HostRuntime();
            await engine.StartAsync();
            await using var elsewhere = new ApplicationCenter(other,engine);
            await elsewhere.StartAsync();
            Assert.Equal("install",elsewhere.Inspect(crossing).Action);
        }
        finally { Directory.Delete(other,true); }

        // Under repair, restoring from a 2.x copy is refused the same way.
        var path = Path.Combine(home,"applications",installed.Key);
        var record = DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,1 << 24);
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,record with { Active = Make("notes","1.2.0",html:"<p>tampered</p>") });
        (runtime,center) = await Open();
        Assert.Equal("repair",App(center,installed.Key).Installation.State);
        Assert.Equal("DATA_VERSION_CHANGED",Refused(() => center.Inspect(crossing)).Code);
        await Close((runtime,center));
    }

    // R-15, D-74 second point. A removed application whose uninstall receipt may lack the recorded data version.
    private string SeedRemoved(string id, SignedBundle used, int? data, long saved)
    {
        var identity = "test." + id + "@" + Fp(author);
        var path = Path.Combine(home,"applications",AppKey(identity));
        DevelopmentProfile.InitializeApp(path,new AppLabel(identity,id));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(used.Archive!)));
        Receipt[] receipts =
        [
            new("user",Guid.NewGuid().ToString("N"),new string('a',64),"install","applied","OK","1.0.0",digest,1,1),
            new("user",Guid.NewGuid().ToString("N"),new string('b',64),"uninstall","applied","OK",null,null,1,2,Data:data)
        ];
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,new Registry(1,identity,"removed",2,1,null,null,receipts));
        DevelopmentProfile.Store(path,DevelopmentProfile.Draft,new Draft(1,identity,saved > 0 ? "第一章" : "",saved));
        return AppKey(identity);
    }

    [Fact]
    public async Task A58_ReinstallAfterUninstallKeepsTheDataVersion()
    {
        var (runtime,center) = await Open();
        var original = Make("notes","1.2.0");
        var key = await Install(center,original);
        var page = await center.OpenAsync(key);
        await center.CallAsync(new AppCall(key,page.Generation,page.Token,"data.write",new DraftEdit("第一章",0,page.Generation)));
        await center.ApplyAsync(Request(center,key,"uninstall"));
        var path = Path.Combine(home,"applications",key);
        var removed = DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,1 << 24);
        Assert.Equal(("uninstall",1),(removed.Receipts[^1].Action,removed.Receipts[^1].Data));
        // Another data version is refused before confirmation; the content can still be exported.
        var crossing = Make("notes","2.0.0",scopes:["sessions@1"],api:2,data:2);
        var error = Refused(() => center.Inspect(crossing));
        Assert.Equal("DATA_VERSION_CHANGED",error.Code);
        Assert.Equal(JsonSerializer.Serialize(new { current = 1, candidate = 2 }),JsonSerializer.Serialize(error.Detail));
        Assert.Equal("第一章",center.Export(key).Text);
        // The same data version reinstalls, content kept.
        var again = Choose(center,original);
        Assert.Equal("reinstall",again.Change.Action);
        await center.ApplyAsync(again);
        Assert.Equal("第一章",center.Export(key).Text);
        await Close((runtime,center));

        // Uninstalled before the record existed: only the very package in use before tells the data version.
        var used = Make("diary");
        var unknown = SeedRemoved("diary",used,data:null,saved:1);
        var empty = SeedRemoved("journal",Make("journal"),data:null,saved:0);
        (runtime,center) = await Open();
        var rebuilt = Make("diary",html:"<!doctype html><html><body>rebuilt</body></html>");
        var refused = Refused(() => center.Inspect(rebuilt));
        Assert.Equal(JsonSerializer.Serialize(new { current = (int?)null, candidate = 1 }),JsonSerializer.Serialize(refused.Detail));
        Assert.Equal("DATA_VERSION_CHANGED",refused.Code);
        Assert.Equal("reinstall",center.Inspect(used).Action);
        // Nothing saved, nothing to keep.
        Assert.Equal("reinstall",center.Inspect(Make("journal",html:"<!doctype html><html><body>other</body></html>")).Action);
        Assert.Equal(unknown,center.Inspect(used).Key);
        Assert.NotNull(empty);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A50_SameVersionReinstallOnlyInDeveloperMode()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = Make("diary","0.1.0");
        var (runtime,center) = await Open();
        var install = Choose(center,first);
        await center.ApplyAsync(install);
        var page = await center.OpenAsync(install.Key);
        var rebuilt = Make("diary","0.1.0",html:"<!doctype html><html><body>diary 2</body></html>");
        var replace = Choose(center,rebuilt);
        Assert.Equal("replace",replace.Change.Action);
        var receipt = await center.ApplyAsync(replace);
        Assert.Equal(("replace","applied",2L),(receipt.Action,receipt.Phase,receipt.Generation));
        Assert.Equal(replace.Change.Digest,receipt.Digest);
        // The old page lost its permission; the same content again is not another package.
        await Assert.ThrowsAsync<HostError>(() => center.CallAsync(new AppCall(page.Key,page.Generation,page.Token,"data.read")));
        Assert.Equal("VERSION_CONFLICT",Refused(() => center.Inspect(rebuilt)).Code);
        await Close((runtime,center));

        // A trusted publisher's formal-only package: same version refused while the mode is closed,
        // reinstalled while it is open, and closing the mode leaves it enabled.
        var v1 = Make("weekly","1.0.0",other:publisher);
        var v1b = Make("weekly","1.0.0",other:publisher,html:"<!doctype html><html><body>weekly 2</body></html>");
        var provider = new ExampleProvider
        {
            Included = [new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",v1),
                new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",v1b)]
        };
        Mode(false);
        (runtime,center) = await Open(provider);
        var weekly = Choose(center,v1);
        await center.ApplyAsync(weekly);
        Assert.Equal("VERSION_CONFLICT",Refused(() => center.Inspect(v1b)).Code);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
        await center.ApplyAsync(Choose(center,v1b));
        Assert.DoesNotContain(center.DeveloperState().Relying,a => a.Key == weekly.Key);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
        Assert.Equal("active",App(center,weekly.Key).Installation.State);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A51_ExperimentalInterfacesOnlyWhenRegisteredAndInDeveloperMode()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trial = Make("trial",experimental:["longe.test.preview"],other:publisher);
        var unregistered = Make("trial",experimental:["longe.test.unknown"],other:publisher);
        var provider = new ExampleProvider
        {
            Included = [new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",trial),
                new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",unregistered)]
        };
        Mode(false);
        var (runtime,center) = await Open(provider,["longe.test.preview"]);
        Assert.Equal("UNSUPPORTED_PERMISSION",Refused(() => center.Inspect(trial)).Code);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
        Assert.Equal("UNSUPPORTED_PERMISSION",Refused(() => center.Inspect(unregistered)).Code);
        var preview = center.Inspect(trial);
        Assert.Equal(new[] { "longe.test.preview" },preview.Experimental!);
        var choice = Choose(center,trial);
        await center.ApplyAsync(choice);
        Assert.True(App(center,choice.Key).Developer);
        await Close((runtime,center));

        // R-25. The interface is published or withdrawn: the next start moves the app to repair.
        (runtime,center) = await Open(provider,[]);
        var state = App(center,choice.Key).Installation;
        Assert.Equal(("repair","UNSUPPORTED_PERMISSION"),(state.State,state.Diagnostic));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A49_A52_DeveloperModeSwitchClosesWhatReliesOnIt()
    {
        Mode(false);
        var (runtime,center) = await Open();
        Assert.False(center.DeveloperState().Enabled);
        Assert.Equal("BAD_SIGNATURE",Refused(() => center.Inspect(Make("diary"))).Code);
        await Assert.ThrowsAsync<HostError>(() => center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,false)));
        Assert.False(center.DeveloperState().Enabled);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
        await Close((runtime,center));

        (runtime,center) = await Open();
        Assert.True(center.DeveloperState().Enabled);
        var diary = Choose(center,Make("diary"));
        await center.ApplyAsync(diary);
        var notes = Choose(center,Make("notes"));
        await center.ApplyAsync(notes);
        Assert.Equal(new[] { diary.Key,notes.Key }.Order(StringComparer.Ordinal),
            center.DeveloperState().Relying.Select(a => a.Key).Order(StringComparer.Ordinal));
        var page = await center.OpenAsync(diary.Key);
        var generations = center.State().Applications.ToDictionary(a => a.Key,a => a.Installation.Generation);
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
        foreach (var key in new[] { diary.Key,notes.Key })
        {
            var state = App(center,key).Installation;
            Assert.Equal(("disabled","disable"),(state.State,state.Latest!.Action));
            Assert.Equal(generations[key],state.Generation);
        }
        await Assert.ThrowsAsync<HostError>(() => center.CallAsync(new AppCall(page.Key,page.Generation,page.Token,"data.read")));
        Assert.NotNull(center.Export(diary.Key));
        await Close((runtime,center));

        // Restarts and reopening the mode never enable them; enabling is refused while closed.
        for (var start = 0; start < 2; start++)
        {
            (runtime,center) = await Open();
            Assert.Equal("disabled",App(center,diary.Key).Installation.State);
            Assert.Equal("BAD_SIGNATURE",Assert.Single(App(center,diary.Key).Installation.Actions,a => a.Action == "enable").Code);
            await Close((runtime,center));
        }
        (runtime,center) = await Open();
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
        Assert.Equal("disabled",App(center,diary.Key).Installation.State);
        await center.ApplyAsync(Request(center,diary.Key,"enable"));
        Assert.Equal(("active",2L),(App(center,diary.Key).Installation.State,App(center,diary.Key).Installation.Generation!.Value));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A52_AnInterruptedCloseFinishesAtTheNextStart()
    {
        var (runtime,center) = await Open();
        var diary = Choose(center,Make("diary"));
        await center.ApplyAsync(diary);
        await Close((runtime,center));
        // The journal was written and the process stopped before the application was disabled.
        DevelopmentProfile.Store(home,DeveloperModeRecord.File,new DeveloperModeRecord(true,[diary.Key]));
        (runtime,center) = await Open();
        Assert.False(center.DeveloperState().Enabled);
        var state = App(center,diary.Key).Installation;
        Assert.Equal(("disabled","disable","user"),(state.State,state.Latest!.Action,state.Latest.Actor));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A53_PackingSignsOnlyWhatPassesWithOneKeyPerProfile()
    {
        File.Delete(Path.Combine(home,VerifiedPackage.TrustFile));
        var source = Path.Combine(home + "-source");
        Directory.CreateDirectory(source);
        try
        {
            void Folder(string manifest, string html = "<!doctype html><html><body>diary</body></html>")
            {
                foreach (var file in Directory.GetFiles(source)) File.Delete(file);
                File.WriteAllText(Path.Combine(source,PluginArtifactArchive.ManifestPath),manifest);
                File.WriteAllText(Path.Combine(source,"diary.html"),html);
            }
            Mode(false);
            var (runtime,center) = await Open();
            Folder(Manifest("diary"));
            Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.PackAsync(new PackRequest(source)))).Code);
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true,true));
            foreach (var (manifest,code) in new[]
            {
                (Manifest("diary",""","api":1"""),"OUTDATED_MANIFEST"),
                (Manifest("diary",contract:">=1.0.0 <3.0.0"),"BAD_PACKAGE"),
                (Manifest("diary",capabilities:"""["sessions@1"]"""),"UNSUPPORTED_PERMISSION"),
                (Manifest("diary",""","themes":[]"""),"UNSUPPORTED_DECLARATION")
            })
            {
                Folder(manifest);
                Assert.Equal(code,(await Assert.ThrowsAsync<HostError>(() => center.PackAsync(new PackRequest(source)))).Code);
                Assert.False(File.Exists(Path.Combine(home,LocalKey.PrivateFile)));
            }
            Folder(Manifest("diary"));
            var packed = await center.PackAsync(new PackRequest(source));
            Assert.Equal((VerifiedPackage.LocalPublisher,"install",Signer.Local),
                (packed.Preview.Publisher,packed.Preview.Action,packed.Preview.Signer));
            Assert.Empty(center.State().Applications);
            var fingerprint = packed.Preview.Fingerprint;
            Assert.Equal(fingerprint,LocalKey.Fingerprint(home));
            Folder(Manifest("diary",version:"0.2.0"));
            Assert.Equal(fingerprint,(await center.PackAsync(new PackRequest(source))).Preview.Fingerprint);
            // lg pack in the debug build: the same key and decision.
            var lg = LocalKey.Pack(home,await PluginArtifactArchive.ReadDirectoryAsync(source),
                new HostFacts(true,Admission.Registered,Admission.Registry),owner:true);
            Assert.Equal(fingerprint,center.Inspect(lg).Fingerprint);
            // Closing the mode keeps the key.
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
            Assert.Equal(fingerprint,LocalKey.Fingerprint(home));
            await Close((runtime,center));
        }
        finally { Directory.Delete(source,true); }
    }
}
