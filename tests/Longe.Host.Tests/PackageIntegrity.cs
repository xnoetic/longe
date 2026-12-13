using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed class PackageIntegrity : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "longe-package-" + Guid.NewGuid().ToString("N"));

    private sealed class Counter : IStartupProbe
    {
        public int Started { get; private set; }
        public Task<bool> StartAsync(VerifiedPackage candidate, Draft copy)
        {
            Started++;
            return Task.FromResult(true);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData("script")]
    [InlineData("html")]
    [InlineData("signer")]
    [InlineData("manifest")]
    [InlineData("duplicate")]
    [InlineData("signature")]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("candidate")]
    public async Task R1AndR2_RejectionHappensBeforeAStartupAttempt(string fault)
    {
        var home = Path.Combine(folder,"home");
        var packages = Path.Combine(folder,"packages");
        Directory.CreateDirectory(packages);
        DevelopmentProfile.Initialize(home, Registry.NewProfile(TestPackages.Identity), Draft.Empty(TestPackages.Identity));

        var source = Path.Combine(AppContext.BaseDirectory,"packages","bundled.json");
        var target = Path.Combine(packages,"bundled.json");
        var json = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
        var manifest = json["manifest"]!.GetValue<string>();
        switch (fault)
        {
            case "script": json["runtime"] = "throw 0"; break;
            case "html": json["html"] = "<script>throw 0</script>"; break;
            case "manifest": json["manifest"] = manifest.Replace("1.0","2.0",StringComparison.Ordinal); break;
            case "signer":
                using (var other = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                {
                    json["signature"] = Convert.ToBase64String(other.SignData(Encoding.UTF8.GetBytes(manifest),
                        HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
                }
                break;
            case "signature": json["signature"] = "invalid base64"; break;
        }
        if (fault == "candidate")
            File.Copy(Path.Combine(AppContext.BaseDirectory,"packages","candidate.json"),target);
        else if (fault != "missing")
            File.WriteAllText(target, fault switch
            {
                "empty" => "",
                "duplicate" => "{\"runtime\":\"injected\"," + json.ToJsonString()[1..],
                _ => json.ToJsonString()
            });

        var counter = new Counter();
        var host = new HostService(home,TestPackages.From(packages),counter);
        await host.StartAsync();
        await host.StartAsync();
        var current = host.State();
        Assert.Equal(0,counter.Started);
        Assert.Equal("fresh",current.State);
        Assert.Null(current.Latest);
        Assert.Equal(0,current.ReceiptCount);
        Assert.False(Assert.Single(current.Actions, item => item.Action == "install").Allowed);
        var denied = await Assert.ThrowsAsync<HostError>(() => host.ApplyAsync(
            new Command(Guid.NewGuid().ToString("N"),"install",0,0,null)));
        Assert.Equal("BAD_PACKAGE",denied.Code);
        Assert.Equal(0,counter.Started);
        Assert.Equal(0L,current.Generation);
        Assert.Throws<HostError>(() => host.Active());
    }

    [Fact]
    public async Task R3_ReplacingTheConfirmedPackageRequiresFreshConsent()
    {
        var home = Path.Combine(folder,"home");
        var packages = Path.Combine(folder,"packages");
        Directory.CreateDirectory(packages);
        DevelopmentProfile.Initialize(home,Registry.NewProfile(TestPackages.Identity),Draft.Empty(TestPackages.Identity));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory,"packages"),"*.json"))
            File.Copy(file,Path.Combine(packages,Path.GetFileName(file)));
        var counter = new Counter();
        var host = new HostService(home,TestPackages.From(packages),counter);
        await host.StartAsync();
        var install = Assert.Single(host.State().Actions, a => a.Action == "install" && a.Allowed);
        await host.ApplyAsync(new Command(Guid.NewGuid().ToString("N"),"install",0,0,install.Digest));
        var snapshot = host.State();
        var offer = Assert.Single(snapshot.Actions,a => a.Action == "upgrade" && a.Allowed);
        var cmd = new Command(Guid.NewGuid().ToString("N"),"upgrade",snapshot.Revision!.Value,
            snapshot.Generation!.Value,offer.Digest);
        // A different, still valid and compatible signed artifact must not replace the one displayed.
        File.Copy(Path.Combine(AppContext.BaseDirectory,"fixtures","exits-before-ready.json"),
            Path.Combine(packages,"candidate.json"),true);
        var stale = await Assert.ThrowsAsync<HostError>(() => host.ApplyAsync(cmd));
        Assert.Equal("STALE",stale.Code);
        Assert.Equal(1,counter.Started);
        Assert.Equal(1L,host.State().Generation);
        Assert.Equal("1.0",host.State().Version);
    }
}
