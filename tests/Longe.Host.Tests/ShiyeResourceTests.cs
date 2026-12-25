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
        shiyeDir = Path.Combine(root, "apps", "shiye");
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
}
