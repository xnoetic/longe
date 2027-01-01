using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M6 #136, D-64 third point, D-69, D-92 §4, D-99, D-105.
/// Host admission, pure-page contract, iframe direct-call blocking and trusted resource wiring lifecycle.</summary>
public sealed class ShiyeResourceTests : IDisposable
{
    private readonly string home;
    private readonly string shiyeDir;
    private readonly string workbenchDir;

    public ShiyeResourceTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-shiye-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(false, []));
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        shiyeDir = Path.Combine(root, "tests", "applications", "legacy-shiye");
        workbenchDir = Path.Combine(root, "apps", "workbench");
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private static SignedBundle SignFolder(ECDsa key, string dir)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (fileName is "longe-plugin.json" or "shiye.html")
                files[fileName] = File.ReadAllBytes(path);
        }
        var snap = LocalContentSnapshot.FromFiles(files);
        var archive = PluginArtifactArchive.Encode(snap);
        var sig = key.SignData(archive, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(snap.ReadText("longe-plugin.json"), Convert.ToBase64String(sig), Archive: Convert.ToBase64String(archive));
    }

    private sealed class TestServices(params BundledPackage[] packages) : IApplicationServices
    {
        public IReadOnlyList<BundledPackage> Included => packages;
        public IScopedServices Bind(ServiceBinding binding) => throw new NotSupportedException();
        public string? Export(AppOwner owner) => null;
    }

    private static async Task<string> InstallActiveAsync(ApplicationCenter center, SignedBundle bundle, string expectedId)
    {
        var preview = center.Inspect(bundle);
        Assert.Equal(expectedId, preview.Application.PackageId);
        var req = Guid.NewGuid().ToString("N");
        var change = new Command(req, "install", preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, bundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, bundle, preview.Seal,
            new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static SignedBundle SignSyntheticWorkbench(ECDsa key)
    {
        const string manifest = """
        {
          "packageId": "ai.longe.workbench.test",
          "name": "测试工作台",
          "version": "1.0.0",
          "kind": "bundle",
          "entry": "index.html",
          "contract": ">=1.0.0 <2.0.0",
          "capabilities": ["data.read"],
          "consumes": [
            {
              "interface": "longe.resource.read@1",
              "scope": ["listContainers", "listItems", "readContainer", "readItem"],
              "providers": "many"
            }
          ]
        }
        """;
        const string html = "<!doctype html><html><body>workbench</body></html>";
        var snap = LocalContentSnapshot.FromFiles(new Dictionary<string, byte[]>
        {
            ["longe-plugin.json"] = Encoding.UTF8.GetBytes(manifest),
            ["index.html"] = Encoding.UTF8.GetBytes(html)
        });
        var archive = PluginArtifactArchive.Encode(snap);
        var sig = key.SignData(archive, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(manifest, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(archive));
    }

    [Fact]
    public void D64_ShiyePassesClosedHostAdmissionWithoutDeveloperModeAndHasNoWorker()
    {
        var manifestText = File.ReadAllText(Path.Combine(shiyeDir, "longe-plugin.json"));
        var html = File.ReadAllText(Path.Combine(shiyeDir, "shiye.html"));
        using var doc = JsonDocument.Parse(manifestText);
        Assert.False(doc.RootElement.TryGetProperty("experimental", out _));
        Assert.False(doc.RootElement.TryGetProperty("worker", out _));
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.True(Encoding.UTF8.GetByteCount(html) < VerifiedPackage.MaxPayload);

        using var pubKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bundle = SignFolder(pubKey, shiyeDir);
        // Developer mode strictly OFF (HostFacts.Closed): formal interface longe.resource.read@1 must pass!
        var pkg = VerifiedPackage.Inspect(bundle, pubKey.ExportSubjectPublicKeyInfo(), Signer.Bundled, HostFacts.Closed);
        Assert.Equal("ai.longe.shiye", pkg.Application!.PackageId);
        Assert.Empty(pkg.Experimental);
        var provides = Assert.Single(pkg.Application.Provides!);
        Assert.Equal(Longe.Core.Admission.ResourceReadInterface, provides.Interface);
        Assert.All(provides.Operations, op => Assert.Equal("read", op.Effect));
    }

    [Fact]
    public async Task R4_R6_IframeDirectCallDenied_ClosedPageReturnsStopped_LateResultDroppedOnRevoke()
    {
        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = author.ExportSubjectPublicKeyInfo();
        var shiyeBundle = SignFolder(author, shiyeDir);
        var wbBundle = SignSyntheticWorkbench(author);

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, new TestServices(
            new BundledPackage(spki, "受信测试", shiyeBundle),
            new BundledPackage(spki, "受信测试", wbBundle)));
        await center.StartAsync();
        // Keep developer mode explicitly OFF!
        if (center.DeveloperState().Enabled)
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false, true));
        Assert.False(center.DeveloperState().Enabled);

        var shiyeKey = await InstallActiveAsync(center, shiyeBundle, "ai.longe.shiye");
        var wbKey = await InstallActiveAsync(center, wbBundle, "ai.longe.workbench.test");
        var wbState = center.State().Applications.Single(a => a.Key == wbKey).Installation;
        var shiyeState = center.State().Applications.Single(a => a.Key == shiyeKey).Installation;
        center.ConfirmWiring(new WiringChange(wbKey, shiyeKey, Longe.Core.Admission.ResourceReadInterface,
            wbState.Revision!.Value, shiyeState.Revision!.Value));

        var wbOpen = await center.OpenAsync(wbKey);
        var wbPage = center.AttendWiring(wbKey, wbOpen.Generation, wbOpen.Token, _ => { });
        // Unprivileged iframe call MUST be blocked with DENIED even when wired!
        var directEx = await Assert.ThrowsAsync<HostError>(() =>
            center.CallWiringAsync(wbPage, Longe.Core.Admission.ResourceReadInterface, "listContainers",
                JsonDocument.Parse("{}").RootElement));
        Assert.Equal("DENIED", directEx.Code);

        // Provider active & wired, but pure-page NOT opened -> MUST return PROVIDER_STOPPED (R-31 / D-92 §4).
        var stoppedEx = await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "listContainers",
                JsonDocument.Parse("{}").RootElement));
        Assert.Equal("PROVIDER_STOPPED", stoppedEx.Code);

        // Now open provider page and hold a slow answer in flight.
        var arrived = new TaskCompletionSource<WiringRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shiyeOpen = await center.OpenAsync(shiyeKey);
        var shiyePage = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, req => arrived.TrySetResult(req));
        center.ReadyWiring(shiyePage);

        var allowed = true;
        var inflight = center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readContainer",
            JsonDocument.Parse("""{"containerId":"bk_a"}""").RootElement, () => allowed);
        var req = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Revoke BEFORE provider answers!
        allowed = false;
        center.AnswerWiring(shiyePage, req.Id, JsonDocument.Parse("""{"container":{"id":"bk_a"},"items":[],"digest":"abc"}""").RootElement);
        var endedEx = await Assert.ThrowsAsync<HostError>(() => inflight);
        Assert.Contains(endedEx.Code, new[] { "WIRING_ENDED", "REVOKED" });

        // Normal call succeeds when allowed and page is open.
        var arrived2 = new TaskCompletionSource<WiringRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        center.LeaveWiring(shiyePage);
        shiyePage = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, r => arrived2.TrySetResult(r));
        center.ReadyWiring(shiyePage);
        var okCall = center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readContainer",
            JsonDocument.Parse("""{"containerId":"bk_a"}""").RootElement, () => true);
        var req2 = await arrived2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        center.AnswerWiring(shiyePage, req2.Id, JsonDocument.Parse("""{"container":{"id":"bk_a","name":"山谷书店"},"items":[],"digest":"d1"}""").RootElement);
        var okJson = await okCall;
        Assert.Equal("bk_a", okJson.GetProperty("container").GetProperty("id").GetString());

        center.LeaveWiring(shiyePage);
        center.LeaveWiring(wbPage);
    }

    private static SignedBundle SignCustomBundle(ECDsa key, string manifest, string html = "<!doctype html><html><body>app</body></html>")
    {
        var snap = LocalContentSnapshot.FromFiles(new Dictionary<string, byte[]>
        {
            ["longe-plugin.json"] = Encoding.UTF8.GetBytes(manifest),
            ["index.html"] = Encoding.UTF8.GetBytes(html)
        });
        var archive = PluginArtifactArchive.Encode(snap);
        var sig = key.SignData(archive, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(manifest, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(archive));
    }

    private static async Task UpgradeActiveAsync(ApplicationCenter center, string appKey, SignedBundle nextBundle)
    {
        var preview = center.Inspect(nextBundle);
        Assert.Equal(appKey, preview.Key);
        var req = Guid.NewGuid().ToString("N");
        var change = new Command(req, "upgrade", preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, nextBundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, nextBundle, preview.Seal,
            new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
    }

    [Fact]
    public async Task M15_08_UpgradeSchemaDigestRequiresSingleReconfirm_LegacyProviderCompatible_UnknownFieldsRejected()
    {
        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = author.ExportSubjectPublicKeyInfo();

        const string oldProviderManifest = """
        {
          "packageId": "ai.test.reader",
          "name": "测试资料库",
          "version": "1.0.0",
          "kind": "bundle",
          "entry": "index.html",
          "contract": ">=1.0.0 <2.0.0",
          "capabilities": [],
          "provides": [
            {
              "interface": "longe.resource.read@1",
              "operations": [
                { "name": "listContainers", "effect": "read", "input": [], "output": ["containers"] },
                { "name": "listItems", "effect": "read", "input": ["containerId"], "output": ["container", "items"] },
                { "name": "readContainer", "effect": "read", "input": ["containerId"], "output": ["container", "items", "digest"] },
                { "name": "readItem", "effect": "read", "input": ["containerId", "itemId"], "output": ["container", "item", "digest"] }
              ]
            }
          ]
        }
        """;

        const string newProviderManifest = """
        {
          "packageId": "ai.test.reader",
          "name": "测试资料库",
          "version": "1.1.0",
          "kind": "bundle",
          "entry": "index.html",
          "contract": ">=1.0.0 <2.0.0",
          "capabilities": [],
          "provides": [
            {
              "interface": "longe.resource.read@1",
              "operations": [
                { "name": "listContainers", "effect": "read", "input": [], "output": ["containers"] },
                { "name": "listItems", "effect": "read", "input": ["containerId"], "output": ["container", "items", "sensitivity"] },
                { "name": "readContainer", "effect": "read", "input": ["containerId"], "output": ["container", "items", "digest", "sensitivity"] },
                { "name": "readItem", "effect": "read", "input": ["containerId", "itemId", "start", "end"], "output": ["container", "item", "digest", "range", "totalLength", "nextStart", "sensitivity"] },
                { "name": "search", "effect": "read", "input": ["containerId", "query", "cursor"], "output": ["container", "hits", "nextCursor", "sensitivity"] }
              ]
            }
          ]
        }
        """;

        const string newWbManifest = """
        {
          "packageId": "ai.longe.workbench.test",
          "name": "测试工作台",
          "version": "1.1.0",
          "kind": "bundle",
          "entry": "index.html",
          "contract": ">=1.0.0 <2.0.0",
          "capabilities": ["data.read"],
          "consumes": [
            {
              "interface": "longe.resource.read@1",
              "scope": ["listContainers", "listItems", "readContainer", "readItem", "search"],
              "providers": "many"
            }
          ]
        }
        """;

        var oldProviderBundle = SignCustomBundle(author, oldProviderManifest);
        var newProviderBundle = SignCustomBundle(author, newProviderManifest);
        var oldWbBundle = SignSyntheticWorkbench(author);
        var newWbBundle = SignCustomBundle(author, newWbManifest);
        var legacyShiyeBundle = SignFolder(author, shiyeDir);

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, new TestServices(
            new BundledPackage(spki, "受信测试", oldProviderBundle),
            new BundledPackage(spki, "受信测试", newProviderBundle),
            new BundledPackage(spki, "受信测试", oldWbBundle),
            new BundledPackage(spki, "受信测试", newWbBundle),
            new BundledPackage(spki, "受信测试", legacyShiyeBundle)));
        await center.StartAsync();
        if (center.DeveloperState().Enabled)
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false, true));

        var wbKey = await InstallActiveAsync(center, oldWbBundle, "ai.longe.workbench.test");
        var readerKey = await InstallActiveAsync(center, oldProviderBundle, "ai.test.reader");
        var legacyKey = await InstallActiveAsync(center, legacyShiyeBundle, "ai.longe.shiye");

        // Confirm initial old wirings (4 operations each).
        long Rev(string k) => center.State().Applications.Single(a => a.Key == k).Installation.Revision!.Value;
        center.ConfirmWiring(new WiringChange(wbKey, readerKey, Longe.Core.Admission.ResourceReadInterface, Rev(wbKey), Rev(readerKey)));
        center.ConfirmWiring(new WiringChange(wbKey, legacyKey, Longe.Core.Admission.ResourceReadInterface, Rev(wbKey), Rev(legacyKey)));

        var initialProviders = center.ResourceProviders(wbKey);
        Assert.Equal(2, initialProviders.Length);
        Assert.All(initialProviders, p => { Assert.False(p.SupportsSearch); Assert.False(p.SupportsRange); });

        // 1) Upgrade workbench scope (adds "search") while legacy-shiye stays on v1 (4 ops, no search/range).
        await UpgradeActiveAsync(center, wbKey, newWbBundle);
        var wbOpen = await center.OpenAsync(wbKey);
        // Before reconfirm, old wiring for legacy-shiye MUST require reconfirmation (old grant unusable).
        var legacyBeforeReconfirm = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == legacyKey);
        Assert.False(legacyBeforeReconfirm.Usable);
        Assert.Equal("WIRING_RECONFIRM", legacyBeforeReconfirm.StatusCode);
        var blockedBefore = await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, legacyKey, "readItem",
                JsonDocument.Parse("""{"containerId":"bk_a","itemId":"nt_1"}""").RootElement));
        Assert.Equal("WIRING_RECONFIRM", blockedBefore.Code);

        // Reconfirm legacy-shiye ONCE -> works as legacy provider without search/range!
        center.ConfirmWiring(new WiringChange(wbKey, legacyKey, Longe.Core.Admission.ResourceReadInterface, Rev(wbKey), Rev(legacyKey)));
        var legacyAfterReconfirm = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == legacyKey);
        Assert.False(legacyAfterReconfirm.SupportsSearch);
        Assert.False(legacyAfterReconfirm.SupportsRange);

        // Open legacy pure page: plain readItem works; search & range fields & unknown fields are rejected!
        var legacyOpen = await center.OpenAsync(legacyKey);
        WiringPage? legacyPage = null;
        legacyPage = center.AttendWiring(legacyKey, legacyOpen.Generation, legacyOpen.Token, req =>
        {
            center.AnswerWiring(legacyPage!, req.Id, JsonDocument.Parse(
                """{"container":{"id":"bk_a","name":"旧书"},"item":{"id":"nt_1","title":"旧卷","body":"旧文","digest":"d1"},"digest":"d1"}""").RootElement);
        });
        center.ReadyWiring(legacyPage);
        var legacyReadOk = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, legacyKey, "readItem",
            JsonDocument.Parse("""{"containerId":"bk_a","itemId":"nt_1"}""").RootElement);
        Assert.Equal("旧文", legacyReadOk.GetProperty("item").GetProperty("body").GetString());
        Assert.Equal("INTERFACE_NOT_DECLARED", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, legacyKey, "search",
                JsonDocument.Parse("""{"containerId":"bk_a","query":"旧"}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, legacyKey, "readItem",
                JsonDocument.Parse("""{"containerId":"bk_a","itemId":"nt_1","start":0,"end":1}""").RootElement))).Code);
        center.LeaveWiring(legacyPage);

        // 2) Upgrade reader to v1.1.0 (adds search + readItem range in ONE schema digest change, staying on @1).
        await UpgradeActiveAsync(center, readerKey, newProviderBundle);
        // Before reconfirm: old wiring consent is VOIDED by schema digest change -> old grant MUST NOT work!
        Assert.DoesNotContain(center.ResourceProviders(wbKey), p => p.AppKey == readerKey);
        var voidEx = await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "search",
                JsonDocument.Parse("""{"containerId":"bk_a","query":"词"}""").RootElement));
        Assert.Equal("WIRING_MISSING", voidEx.Code);

        // Reconfirm ONCE -> supports both search and ranged readItem!
        center.ConfirmWiring(new WiringChange(wbKey, readerKey, Longe.Core.Admission.ResourceReadInterface, Rev(wbKey), Rev(readerKey)));
        var readerInfo = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == readerKey);
        Assert.True(readerInfo.SupportsSearch);
        Assert.True(readerInfo.SupportsRange);

        var readerOpen = await center.OpenAsync(readerKey);
        WiringPage? readerPage = null;
        readerPage = center.AttendWiring(readerKey, readerOpen.Generation, readerOpen.Token, req =>
        {
            if (req.Operation == "search")
                center.AnswerWiring(readerPage!, req.Id, JsonDocument.Parse(
                    """{"container":{"id":"bk_a","name":"古籍"},"hits":[{"itemId":"v1","itemTitle":"卷一","start":0,"end":2,"snippet":"命中句","digest":"d1"}],"nextCursor":null,"sensitivity":"public"}""").RootElement);
            else
                center.AnswerWiring(readerPage!, req.Id, JsonDocument.Parse(
                    """{"container":{"id":"bk_a","name":"古籍"},"item":{"id":"v1","title":"卷一","body":"原文","digest":"d1"},"digest":"d1","range":{"start":0,"end":2},"totalLength":2,"nextStart":null,"sensitivity":"public"}""").RootElement);
        });
        center.ReadyWiring(readerPage);

        // Unknown fields, negative start, reversed range, and empty query MUST all be rejected with BAD_INPUT!
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "search",
                JsonDocument.Parse("""{"containerId":"bk_a","query":"词","unknownField":1}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "search",
                JsonDocument.Parse("""{"containerId":"bk_a","query":"   "}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "readItem",
                JsonDocument.Parse("""{"containerId":"bk_a","itemId":"v1","start":-1}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "readItem",
                JsonDocument.Parse("""{"containerId":"bk_a","itemId":"v1","start":10,"end":5}""").RootElement))).Code);

        // Valid search and ranged readItem succeed!
        var searchOk = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "search",
            JsonDocument.Parse("""{"containerId":"bk_a","query":"命中"}""").RootElement);
        Assert.Single(searchOk.GetProperty("hits").EnumerateArray());
        var rangeOk = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, readerKey, "readItem",
            JsonDocument.Parse("""{"containerId":"bk_a","itemId":"v1","start":0,"end":2}""").RootElement);
        Assert.Equal("原文", rangeOk.GetProperty("item").GetProperty("body").GetString());
        center.LeaveWiring(readerPage);
    }

    [Fact]
    public async Task M15_08_BundledShiyeWorker_300kNoteWithCjkExtensionRunes_Search25HitsPagedAndRangedReadWhole()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var services = new BuiltinServices(home);
        await using var center = new ApplicationCenter(home, runtime, services);
        await center.StartAsync();

        // Install bundled workbench and bundled Shiye (which auto-wires longe.resource.read@1 via R-35).
        string InstallKey(string pkgId)
        {
            var entry = services.Included.Single(p => VerifiedPackage.Inspect(p.Bundle, p.PublicKey).Application!.PackageId == pkgId);
            return InstallActiveAsync(center, entry.Bundle, pkgId).GetAwaiter().GetResult();
        }
        var wbKey = InstallKey("ai.longe.workbench");
        var shiyeKey = InstallKey("ai.longe.shiye");

        var provInfo = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == shiyeKey);
        Assert.True(provInfo.SupportsSearch);
        Assert.True(provInfo.SupportsRange);

        // Create a 300,000-code-point note containing CJK Extension B surrogate pairs (\uD840\uDC00 = 𠀀) and 25 keyword hits!
        var shiyeOpen = await center.OpenAsync(shiyeKey);
        var shiyePage = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        var st0 = await center.CallWorkerAsync(shiyePage, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
        var rev = st0.GetProperty("revision").GetInt64();
        var bk = await center.CallWorkerAsync(shiyePage, "createBook", JsonSerializer.SerializeToElement(new { name = "古籍笔记", revision = rev }));
        rev = bk.GetProperty("revision").GetInt64();
        var bookId = bk.GetProperty("book").GetProperty("id").GetString()!;

        // Build ~300,000 code points mixing regular CJK, CJK Extension B surrogate pair "𠀀", and 25 hits of "灯下考据".
        const string extChar = "\U00020000"; // 1 Unicode code point, 2 UTF-16 chars, 4 UTF-8 bytes
        const string needle = "灯下考据";
        var sb = new StringBuilder(340_000);
        for (var i = 0; i < 25; i++)
        {
            sb.Append($"第{i + 1:D2}则：{extChar}{needle}记事。");
            // Pad ~12,000 code points per section (including extension surrogate pairs near chunk boundaries).
            for (var k = 0; k < 6000; k++)
            {
                sb.Append(k % 50 == 0 ? extChar : "墨");
                sb.Append('文');
            }
        }
        var fullBody = sb.ToString();
        var expectedTotalCodePoints = fullBody.EnumerateRunes().Count();
        Assert.True(expectedTotalCodePoints >= 300_000, $"Expected >= 300k code points, got {expectedTotalCodePoints}");

        // Save in <= 10,000-char UTF-16 chunks without splitting surrogate pairs.
        string? uploadId = null;
        string? noteId = null;
        var pos = 0;
        while (pos < fullBody.Length)
        {
            var len = Math.Min(10_000, fullBody.Length - pos);
            if (pos + len < fullBody.Length && char.IsHighSurrogate(fullBody[pos + len - 1])) len--;
            var chunk = fullBody.Substring(pos, len);
            var isLast = pos + len == fullBody.Length;
            var payload = new Dictionary<string, object?>
            {
                ["bookId"] = bookId,
                ["chunk"] = chunk,
                ["offset"] = pos,
                ["total"] = fullBody.Length,
                ["commit"] = isLast,
                ["revision"] = rev
            };
            if (uploadId != null) payload["uploadId"] = uploadId;
            if (isLast) payload["title"] = "三十万字考据长稿";
            var res = await center.CallWorkerAsync(shiyePage, "saveNote", JsonSerializer.SerializeToElement(payload));
            rev = res.GetProperty("revision").GetInt64();
            if (!isLast) uploadId = res.GetProperty("uploadId").GetString()!;
            else noteId = res.GetProperty("note").GetProperty("id").GetString()!;
            pos += len;
        }
        Assert.NotNull(noteId);
        // Close Shiye page -> worker answers with ZERO open Shiye pages!
        center.LeaveWiring(shiyePage);

        var wbOpen = await center.OpenAsync(wbKey);
        var bridge = new HostResourceBridge(center, wbKey, wbOpen.Generation);

        // 1) Search 25 hits across pages: page 1 MUST have <= 20 hits + non-null nextCursor; page 2 has remaining 5 + null nextCursor!
        var page1 = await bridge.SearchAsync(shiyeKey, provInfo.AppGeneration, bookId, needle, null, () => true, default);
        Assert.NotNull(page1.Container);
        Assert.Equal(20, page1.Hits.Length);
        Assert.False(string.IsNullOrEmpty(page1.NextCursor));
        Assert.Equal("public", page1.Sensitivity);
        var page2 = await bridge.SearchAsync(shiyeKey, provInfo.AppGeneration, bookId, needle, page1.NextCursor, () => true, default);
        Assert.Equal(5, page2.Hits.Length);
        Assert.Null(page2.NextCursor);
        var allHits = page1.Hits.Concat(page2.Hits).ToArray();
        Assert.Equal(25, allHits.Length);
        // Verify code-point ranges of first and last hits read back the exact needle!
        foreach (var h in new[] { allHits[0], allHits[19], allHits[24] })
        {
            var slice = await bridge.ReadItemAsync(shiyeKey, provInfo.AppGeneration, bookId, h.ItemId, h.Start, h.End, () => true, default);
            Assert.Equal(needle, slice.Item!.Body);
            Assert.Equal(h.Start, slice.Range!.Start);
            Assert.Equal(h.End, slice.Range.End);
        }

        // 2) Ranged readItem reads the entire 300,000+ code point note chunk by chunk without breaking ANY surrogate pair!
        var reconstructed = new StringBuilder(fullBody.Length);
        int? nextStart = 0;
        string? wholeDigest = null;
        string? wholeContentDigest = null;
        var chunkCount = 0;
        while (nextStart is { } curStart)
        {
            chunkCount++;
            var chunkRes = await bridge.ReadItemAsync(shiyeKey, provInfo.AppGeneration, bookId, noteId!, curStart, null, () => true, default);
            Assert.NotNull(chunkRes.Item);
            Assert.NotNull(chunkRes.Range);
            Assert.Equal(curStart, chunkRes.Range!.Start);
            Assert.Equal(expectedTotalCodePoints, chunkRes.TotalLength);
            var text = chunkRes.Item!.Body!;
            // Every chunk MUST have valid UTF-16 surrogates (zero split extension CJK chars!).
            for (var i = 0; i < text.Length; i++)
            {
                if (char.IsHighSurrogate(text[i]))
                {
                    Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]), "Broken high surrogate at chunk boundary!");
                    i++;
                }
                else
                {
                    Assert.False(char.IsLowSurrogate(text[i]), "Broken low surrogate at chunk boundary!");
                }
            }
            wholeDigest ??= chunkRes.Digest;
            wholeContentDigest ??= chunkRes.Item.ContentDigest;
            Assert.Equal(wholeDigest, chunkRes.Digest);
            reconstructed.Append(text);
            nextStart = chunkRes.NextStart;
        }
        Assert.True(chunkCount >= 10, $"Expected multi-chunk read for 300k note, got {chunkCount} chunks");
        Assert.Equal(fullBody, reconstructed.ToString());
        // Verify reconstructed full-text content digest matches provider's whole-item contentDigest!
        var recomputedContentDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("三十万字考据长稿\0" + reconstructed)));
        Assert.Equal(wholeContentDigest, recomputedContentDigest);
    }

    [Fact]
    public async Task M15_08_DengxiaReaderManifest_DeclaresSearchAndRangedRead_EnforcesPurePageStoppedAndRejectsUnknownFields()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dengxiaDir = Path.Combine(root, "tests", "applications", "dengxia-reader");
        var manifestText = File.ReadAllText(Path.Combine(dengxiaDir, "longe-plugin.json"));
        var readerHtml = File.ReadAllText(Path.Combine(dengxiaDir, "reader.html"));

        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = author.ExportSubjectPublicKeyInfo();
        var snap = LocalContentSnapshot.FromFiles(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["longe-plugin.json"] = Encoding.UTF8.GetBytes(manifestText),
            ["reader.html"] = Encoding.UTF8.GetBytes(readerHtml)
        });
        var archive = PluginArtifactArchive.Encode(snap);
        var sig = author.SignData(archive, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var dengxiaBundle = new SignedBundle(manifestText, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(archive));

        const string wbManifest = """
        {
          "packageId": "ai.longe.workbench.dengxia.test",
          "name": "测试工作台",
          "version": "1.0.0",
          "kind": "bundle",
          "entry": "index.html",
          "contract": ">=1.0.0 <2.0.0",
          "capabilities": ["data.read"],
          "consumes": [
            {
              "interface": "longe.resource.read@1",
              "scope": ["listContainers", "listItems", "readContainer", "readItem", "search"],
              "providers": "many"
            }
          ]
        }
        """;
        var wbBundle = SignCustomBundle(author, wbManifest);

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, new TestServices(
            new BundledPackage(spki, "受信测试", dengxiaBundle),
            new BundledPackage(spki, "受信测试", wbBundle)));
        await center.StartAsync();
        if (center.DeveloperState().Enabled)
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false, true));

        var dengxiaKey = await InstallActiveAsync(center, dengxiaBundle, "ai.dengxia.reader");
        var wbKey = await InstallActiveAsync(center, wbBundle, "ai.longe.workbench.dengxia.test");
        long Rev(string k) => center.State().Applications.Single(a => a.Key == k).Installation.Revision!.Value;
        center.ConfirmWiring(new WiringChange(wbKey, dengxiaKey, Longe.Core.Admission.ResourceReadInterface, Rev(wbKey), Rev(dengxiaKey)));

        var info = Assert.Single(center.ResourceProviders(wbKey), p => p.AppKey == dengxiaKey);
        Assert.False(info.HasWorker);
        Assert.True(info.SupportsSearch);
        Assert.True(info.SupportsRange);
        Assert.Equal("PROVIDER_STOPPED", info.StatusCode);

        var wbOpen = await center.OpenAsync(wbKey);
        // Closed pure-page Dengxia MUST return PROVIDER_STOPPED without launching anything.
        Assert.Equal("PROVIDER_STOPPED", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, dengxiaKey, "search",
                JsonDocument.Parse("""{"containerId":"shanlin-jia","query":"松岗"}""").RootElement))).Code);
        Assert.Equal("PROVIDER_STOPPED", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, dengxiaKey, "readItem",
                JsonDocument.Parse("""{"containerId":"shanlin-jia","itemId":"v1","start":0,"end":8}""").RootElement))).Code);

        // Open pure-page -> unknown fields and invalid ranges MUST be rejected with BAD_INPUT.
        var dxOpen = await center.OpenAsync(dengxiaKey);
        WiringPage? dxPage = null;
        dxPage = center.AttendWiring(dengxiaKey, dxOpen.Generation, dxOpen.Token, req =>
        {
            center.AnswerWiring(dxPage!, req.Id, JsonDocument.Parse(
                """{"container":{"id":"shanlin-jia","name":"山林考略","itemCount":2,"updatedAt":""},"hits":[],"nextCursor":null,"sensitivity":"public"}""").RootElement);
        });
        center.ReadyWiring(dxPage);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, dengxiaKey, "search",
                JsonDocument.Parse("""{"containerId":"shanlin-jia","query":"松岗","unknownField":true}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, dengxiaKey, "readItem",
                JsonDocument.Parse("""{"containerId":"shanlin-jia","itemId":"v1","start":0,"end":8,"unknownField":1}""").RootElement))).Code);
        Assert.Equal("BAD_INPUT", (await Assert.ThrowsAsync<HostError>(() =>
            center.CallResourceWiringAsync(wbKey, wbOpen.Generation, dengxiaKey, "readItem",
                JsonDocument.Parse("""{"containerId":"shanlin-jia","itemId":"v1","start":12,"end":4}""").RootElement))).Code);
        center.LeaveWiring(dxPage);
    }
}
