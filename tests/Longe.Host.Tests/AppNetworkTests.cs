using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// M15 #330 (R-77..R-81, A-122..A-128). End-to-end admission, widening reconfirm,
// path/method/query validation, redirect refusal, direct DNS IP pinning, real TLS cert validation,
// local HTTP CONNECT proxy tunnel without downgrade, cookieless/identity-free headers,
// 1 MiB body caps, timeout, rate limit, lifecycle/generation cancellation, and HTTP routes.
public sealed class AppNetworkTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-net-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public AppNetworkTests()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
    }

    public void Dispose()
    {
        author.Dispose();
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    private SignedBundle MakeApp(
        string id,
        string version = "1.0.0",
        NetworkDestination[]? network = null,
        ProvidedInterface[]? provides = null,
        ConsumedInterface[]? consumes = null,
        string[]? capabilities = null,
        ECDsa? signer = null)
    {
        var manifest = new ApplicationManifest(
            "test." + id, id, version, "bundle", id + ".html", ">=1.0.0 <2.0.0",
            capabilities ?? ["data.read"],
            Provides: provides, Consumes: consumes, Network: network);
        var json = JsonSerializer.Serialize(manifest, DevelopmentProfile.Json);
        return SignRaw(json, manifest.Entry, "<!doctype html><html><body>" + id + "</body></html>", signer ?? author);
    }

    private static SignedBundle SignRaw(string manifestJson, string entry, string html, ECDsa signer)
    {
        var files = new Dictionary<string, byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifestJson),
            [entry] = Encoding.UTF8.GetBytes(html)
        };
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var sig = signer.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(manifestJson, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(bytes));
    }

    private static async Task<string> InstallOrUpgradeAsync(ApplicationCenter center, SignedBundle pkg, bool confirmWidening = false)
    {
        var preview = center.Inspect(pkg);
        var decision = new Decision(
            preview.Key,
            new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest),
            pkg, preview.Seal,
            NetworkWideningDigest: confirmWidening ? preview.NetworkWidened?.Digest : null);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static JsonElement QueryOf(object obj) =>
        JsonDocument.Parse(JsonSerializer.Serialize(obj)).RootElement.Clone();

    [Fact]
    public async Task A122_ManifestAdmission_RejectsInvalidOriginsAndEnforcesLoopbackRules()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        // Wildcard, IP literal, userinfo, non-default port, plain http, path in origin, traversal path, bad method.
        var badOrigins = new[]
        {
            "https://*.dengxia.ai",
            "https://1.2.3.4",
            "https://[::1]",
            "https://user:pass@dengxia.ai",
            "https://dengxia.ai:8443",
            "http://dengxia.ai",
            "https://dengxia.ai/open",
            "https://localhost",
        };
        foreach (var bad in badOrigins)
        {
            var pkg = MakeApp("bad", network: [new("d", bad, ["/open/v1/"], ["GET"])]);
            var err = Assert.Throws<HostError>(() => center.Inspect(pkg));
            Assert.Equal("BAD_PACKAGE", err.Code);
        }

        // Bad manifest paths / methods / duplicate IDs.
        var badPaths = new[] { "/open/v1/../admin", "/open/v1/%2fadmin", "/open/v1\\admin", "open/v1/", "/open/v1?x=1" };
        foreach (var path in badPaths)
        {
            var pkg = MakeApp("badpath", network: [new("d", "https://dengxia.ai", [path], ["GET"])]);
            Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() => center.Inspect(pkg)).Code);
        }
        var badMethodPkg = MakeApp("badmethod", network: [new("d", "https://dengxia.ai", ["/open/v1/"], ["TRACE"])]);
        Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() => center.Inspect(badMethodPkg)).Code);

        var dupIdPkg = MakeApp("dupid", network:
        [
            new("api", "https://dengxia.ai", ["/open/v1/"], ["GET"]),
            new("api", "https://other.example", ["/v1/"], ["GET"])
        ]);
        Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() => center.Inspect(dupIdPkg)).Code);

        // Bundled signer with loopback origin is ALWAYS refused, even when the origin is allowlisted.
        var lbOrigin = "http://127.0.0.1:17399";
        var listedLb = MakeApp("lblisted", network: [new("mock", lbOrigin, ["/open/v1/"], ["GET"])]);
        Assert.Equal("NETWORK_LOOPBACK_NOT_ALLOWED", Assert.Throws<HostError>(() => center.Inspect(listedLb)).Code);
        Assert.Equal([lbOrigin], (await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(lbOrigin, true))).Origins);
        var bundledFacts = new HostFacts(Admission.Registered, Admission.Registry) { LoopbackOrigins = [lbOrigin] };
        var bundledPkg = new PackageFacts(true, Signer.Bundled, [], false, true, ">=1.0.0 <2.0.0", ["data.read"], [])
        {
            Network = [new("mock", lbOrigin, ["/open/v1/"], ["GET"])]
        };
        Assert.Equal("NETWORK_LOOPBACK_NOT_ALLOWED", Admission.Inspect(bundledFacts, bundledPkg).Code);

        // Local-key package with unlisted loopback origin is refused with NETWORK_LOOPBACK_NOT_ALLOWED and exact origin detail.
        var unlistedLb = MakeApp("lbunlisted", network: [new("mock", "http://127.0.0.1:17400", ["/open/v1/"], ["GET"])]);
        var lbErr = Assert.Throws<HostError>(() => center.Inspect(unlistedLb));
        Assert.Equal("NETWORK_LOOPBACK_NOT_ALLOWED", lbErr.Code);
        Assert.Equal(["http://127.0.0.1:17400"], Assert.IsType<string[]>(lbErr.Detail));

        // Local-key package with allowlisted loopback origin is admitted.
        var preview = center.Inspect(listedLb);
        Assert.Single(preview.Application.Network!);
        Assert.Empty((await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(lbOrigin, false))).Origins);
        Assert.Equal("NETWORK_LOOPBACK_NOT_ALLOWED", Assert.Throws<HostError>(() => center.Inspect(listedLb)).Code);
        Assert.Empty(center.State().Applications);
        Assert.Equal(lbOrigin, preview.Application.Network![0].Origin);
    }

    [Fact]
    public async Task A123_WhitelistPathMethodQueryAndTraversalVariants()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("reader", network: [new("mock", mock.Origin, ["/open/v1/", "/health"], ["GET", "POST"])]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // Undeclared destination -> NETWORK_DESTINATION_UNDECLARED.
        var undeclared = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "other", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_DESTINATION_UNDECLARED", undeclared.Code);
        Assert.Equal(0, mock.Hits);

        // Whitelisted path + method + structured query encoding.
        var ok = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books",
                Query: QueryOf(new { q = "黄帝内经", page = 2, tag = new[] { "a", "b" } }), Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, ok.Status);
        var last = mock.LastRequest!;
        Assert.Equal("/open/v1/books?q=%E9%BB%84%E5%B8%9D%E5%86%85%E7%BB%8F&page=2&tag=a&tag=b", last.RawTarget);

        // Exact segment match & sub-segment match.
        var healthOk = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/health", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, healthOk.Status);

        var hitsBeforeBad = mock.Hits;
        // Traversal, encoding variants, prefix boundary bypass, query/fragment smuggling -> all refused with 0 server hits.
        var refusedPaths = new[]
        {
            "/admin", "/open/v1", "/healthcheck",
            "/open/v1/../admin", "/open/v1/./books", "/open/v1//books",
            "/open/v1/%2fadmin", "/open/v1/%2Fadmin",
            "/open/v1\\admin", "/open/v1/%5cadmin", "/open/v1/%5Cadmin",
            "/open/v1/%2e%2e/admin", "/open/v1/%2E%2E/admin",
            "/open/v1/books%00.txt", "/open/v1/books?x=1", "/open/v1/books#frag", "open/v1/books"
        };
        foreach (var badPath in refusedPaths)
        {
            var err = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(key, open.Generation, open.Token, "mock", badPath, Method: "GET"),
                CancellationToken.None));
            Assert.Equal("NETWORK_PATH_REFUSED", err.Code);
        }

        // Unlisted method -> NETWORK_METHOD_REFUSED.
        var badMethod = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "DELETE"),
            CancellationToken.None));
        Assert.Equal("NETWORK_METHOD_REFUSED", badMethod.Code);

        // GET with body -> BAD_INPUT.
        var badBody = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET", Body: "{}"),
            CancellationToken.None));
        Assert.Equal("BAD_INPUT", badBody.Code);

        Assert.Equal(hitsBeforeBad, mock.Hits);
    }

    [Fact]
    public async Task A124_RedirectNeverFollowed_SingleHopOnly()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("redir", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        foreach (var code in new[] { 301, 302, 303, 307, 308 })
        {
            var before = mock.Hits;
            var err = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(key, open.Generation, open.Token, "mock", $"/open/v1/redirect/{code}", Method: "GET"),
                CancellationToken.None));
            Assert.Equal("NETWORK_REDIRECT_REFUSED", err.Code);
            // Server received strictly 1 request; redirect target was never requested.
            Assert.Equal(before + 1, mock.Hits);
        }
    }

    [Fact]
    public async Task A125_DirectDnsPrivateLoopbackLinkLocalRefused_ZeroConnections()
    {
        var blockedSets = new IPAddress[][]
        {
            [IPAddress.Loopback],
            [IPAddress.IPv6Loopback],
            [IPAddress.Parse("10.0.0.5")],
            [IPAddress.Parse("192.168.1.10")],
            [IPAddress.Parse("172.16.0.1")],
            [IPAddress.Parse("169.254.169.254")],
            [IPAddress.Parse("100.64.0.1")],
            [IPAddress.Parse("198.18.0.57")],
            [IPAddress.Parse("2001:2::45")],
            [IPAddress.Parse("fc00::1")],
            [IPAddress.Parse("fd7a:115c:a1e0::1")],
            [IPAddress.Parse("fe80::1")],
            // Mixed public + private MUST still be rejected before connecting.
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.1")]
        };

        foreach (var ips in blockedSets)
        {
            var net = new StubDnsNetwork(ips);
            await using var runtime = new HostRuntime();
            await runtime.StartAsync();
            await using var center = new ApplicationCenter(home, runtime)
            {
                NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
                NetworkEgressNetwork = net
            };
            await center.StartAsync();

            var pkg = MakeApp("ssrf" + ips[0].ToString().Replace('.', 'd').Replace(':', 'c'),
                network: [new("dengxia", "https://dengxia.ai", ["/open/v1/"], ["GET"])]);
            var key = await InstallOrUpgradeAsync(center, pkg);
            var open = await center.OpenAsync(key);

            var err = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(key, open.Generation, open.Token, "dengxia", "/open/v1/books", Method: "GET"),
                CancellationToken.None));
            Assert.Equal("NETWORK_ADDRESS_REFUSED", err.Code);
            Assert.Equal(0, net.ConnectAttempts);
        }
    }

    [Fact]
    public void A124_TunFakeIpPolicy_AdmitsActiveVirtualTunAndRejectsPhysicalLocalAndNonFakeRanges()
    {
        // AppPublicAddress.IsPublic MUST remain strictly false for Fake-IP pools.
        Assert.False(AppPublicAddress.IsPublic(IPAddress.Parse("198.18.0.57")));
        Assert.False(AppPublicAddress.IsPublic(IPAddress.Parse("2001:2::45")));
        Assert.False(AppPublicAddress.IsPublic(IPAddress.Parse("fc00::1")));

        // Candidate range boundaries (R-80).
        Assert.True(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse("198.18.0.57")));
        Assert.True(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse("198.19.255.254")));
        Assert.True(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse("2001:2::45")));
        Assert.True(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse("fc00::1")));
        Assert.True(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse("fc00:3fff::1")));

        foreach (var nonCandidate in new[]
        {
            "198.18.0.0", "198.19.255.255", "198.20.0.1", "2001:2::", "2001:3::1",
            "fc00::", "fc00:4000::1", "fd00::1", "fd7a:115c:a1e0::1",
            "::ffff:198.18.0.57", "127.0.0.1", "::1", "10.0.0.1",
            "172.16.0.1", "192.168.1.1", "169.254.169.254", "100.64.0.1", "fe80::1",
        })
        {
            Assert.False(AppPublicAddress.IsTunFakeIpCandidate(IPAddress.Parse(nonCandidate)));
        }
        var scopedFakeV6 = IPAddress.Parse("2001:2::45");
        scopedFakeV6.ScopeId = 5;
        Assert.False(AppPublicAddress.IsTunFakeIpCandidate(scopedFakeV6));

        var macClashUtun = new LocalInterfaceInfo(
            NetworkInterfaceType.Unknown,
            OperationalStatus.Up,
            [],
            [IPAddress.Parse("198.18.0.1"), IPAddress.Parse("fdfe:dcba:9876::1"), IPAddress.Parse("fe80::1")]);
        var linuxSingBoxTun = new LocalInterfaceInfo(
            NetworkInterfaceType.Unknown,
            OperationalStatus.Unknown, // Linux IFF_TUN operstate="unknown"
            [],
            [IPAddress.Parse("172.19.0.1"), IPAddress.Parse("fdfe:dcba:9876::2")]);
        var windowsWintun = new LocalInterfaceInfo(
            (NetworkInterfaceType)53, // IF_TYPE_PROP_VIRTUAL
            OperationalStatus.Up,
            [],
            [IPAddress.Parse("198.18.0.2")]);
        var physicalWifi = new LocalInterfaceInfo(
            NetworkInterfaceType.Wireless80211,
            OperationalStatus.Up,
            [0x02, 0x00, 0x00, 0x00, 0x00, 0x01],
            [IPAddress.Parse("192.168.31.207"), IPAddress.Parse("240e:346::1")]);
        var downTun = new LocalInterfaceInfo(
            NetworkInterfaceType.Tunnel,
            OperationalStatus.Down,
            [],
            [IPAddress.Parse("198.18.0.3")]);
        var loopback = new LocalInterfaceInfo(
            NetworkInterfaceType.Loopback,
            OperationalStatus.Up,
            [],
            [IPAddress.Loopback, IPAddress.IPv6Loopback]);

        LocalInterfaceInfo[] allNics = [macClashUtun, linuxSingBoxTun, windowsWintun, physicalWifi, downTun, loopback];

        // Active virtual TUN adapters admit Fake-IPv4 and Fake-IPv6.
        Assert.True(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Parse("198.18.0.1"), allNics));
        Assert.True(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("2001:2::45"), IPAddress.Parse("fdfe:dcba:9876::1"), allNics));
        Assert.True(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Parse("172.19.0.1"), allNics));
        Assert.True(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("fc00::45"), IPAddress.Parse("fdfe:dcba:9876::2"), allNics));
        Assert.True(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Parse("198.18.0.2"), allNics));

        // Targeting any local interface's own IP (e.g. TUN gateway 198.18.0.1) is ALWAYS refused.
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.1"), IPAddress.Parse("198.18.0.1"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.2"), IPAddress.Parse("198.18.0.1"), allNics));

        // Physical adapter, down TUN, loopback source, link-local source, or non-Fake-IP ranges are ALWAYS refused.
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Parse("192.168.31.207"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("2001:2::45"), IPAddress.Parse("240e:346::1"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Parse("198.18.0.3"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("198.18.0.57"), IPAddress.Loopback, allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("2001:2::45"), IPAddress.Parse("fe80::1"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("100.64.0.1"), IPAddress.Parse("198.18.0.1"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("10.0.0.5"), IPAddress.Parse("198.18.0.1"), allNics));
        Assert.False(TunFakeIpPolicy.IsAdmittedTunFakeIp(IPAddress.Parse("fd7a:115c:a1e0::1"), IPAddress.Parse("fdfe:dcba:9876::1"), allNics));
    }

    [Fact]
    public async Task A124_TunFakeIpDirectHttps_ValidCertPassesAndInvalidCertMixedPrivateLoopbackRefused()
    {
        using var ca = TestTlsCerts.CreateCa("Longe TUN Fake-IP Test CA");
        using var goodCert = TestTlsCerts.CreateServerCert(ca, "api.github.test");
        using var issuerCert = TestTlsCerts.CreateServerCert(ca, "github.test");
        using var wrongCert = TestTlsCerts.CreateServerCert(ca, "other.example.test");

        await using var goodServer = await LocalMockServer.StartAsync(goodCert);
        await using var issuerServer = await LocalMockServer.StartAsync(issuerCert);
        await using var wrongServer = await LocalMockServer.StartAsync(wrongCert);

        var trustStore = new X509Certificate2Collection { ca };
        var fakeV4 = IPAddress.Parse("198.18.0.57");
        var fakeV6 = IPAddress.Parse("2001:2::45");
        var inactiveFakeV4 = IPAddress.Parse("198.18.0.99");
        var tunNet = new StubTunFakeIpNetwork(
            trustStore,
            dnsMap: new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["api.github.test"] = [fakeV4, fakeV6],
                ["github.test"] = [fakeV4, fakeV6],
                ["badcert.github.test"] = [fakeV4],
                ["mixed-private.github.test"] = [fakeV4, IPAddress.Parse("10.0.0.1")],
                ["mixed-inactive.github.test"] = [fakeV4, inactiveFakeV4],
                ["localhost"] = [fakeV4],
            },
            activeFakeIps: [fakeV4, fakeV6],
            backendPortByHost: new Dictionary<IPAddress, int>
            {
                [fakeV4] = goodServer.Port,
                [fakeV6] = goodServer.Port,
            });

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            NetworkEgressNetwork = tunNet
        };
        await center.StartAsync();
        var loopbackOrigin = $"https://localhost:{goodServer.Port}";
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(loopbackOrigin, true));

        var pkg = MakeApp("tunfakeipapp", network:
        [
            new("api", "https://api.github.test", ["/open/v1/"], ["GET"]),
            new("badcert", "https://badcert.github.test", ["/open/v1/"], ["GET"]),
            new("mixedpriv", "https://mixed-private.github.test", ["/open/v1/"], ["GET"]),
            new("mixedinactive", "https://mixed-inactive.github.test", ["/open/v1/"], ["GET"]),
            new("loopback", loopbackOrigin, ["/open/v1/"], ["GET"]),
        ]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // 1. Valid HTTPS domain resolving to active dual-stack TUN Fake-IPs succeeds with strict TLS verification.
        var ok = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "api", "/open/v1/repos", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, ok.Status);
        Assert.Equal(1, tunNet.ConnectAttempts);

        // 2. Wrong TLS cert over TUN Fake-IP is STILL rejected with NETWORK_CERT_INVALID.
        tunNet.SetBackendPort(fakeV4, wrongServer.Port);
        var badCertErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "badcert", "/open/v1/repos", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CERT_INVALID", badCertErr.Code);

        // 3. Mixed [active TUN Fake-IP, private IP] is refused with zero connect attempts.
        var beforeMixed = tunNet.ConnectAttempts;
        var mixedPrivErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mixedpriv", "/open/v1/repos", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_ADDRESS_REFUSED", mixedPrivErr.Code);
        Assert.Equal(beforeMixed, tunNet.ConnectAttempts);

        // 4. Mixed [active TUN Fake-IP, unrouted/inactive Fake-IP] is refused with zero connect attempts.
        var mixedInactiveErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mixedinactive", "/open/v1/repos", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_ADDRESS_REFUSED", mixedInactiveErr.Code);
        Assert.Equal(beforeMixed, tunNet.ConnectAttempts);

        // 5. Loopback origin resolving to a TUN Fake-IP is ALWAYS refused with zero connect attempts.
        var loopbackErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "loopback", "/open/v1/repos", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_ADDRESS_REFUSED", loopbackErr.Code);
        Assert.Equal(beforeMixed, tunNet.ConnectAttempts);

        // 6. Trusted issuer flow (Device Flow / token exchange path) succeeds over TUN Fake-IPs with TLS check.
        tunNet.SetBackendPort(fakeV4, issuerServer.Port);
        tunNet.SetBackendPort(fakeV6, issuerServer.Port);
        var client = new AppNetworkClient(AppEgressPolicy.DirectOnly(), tunNet);
        var issuerRes = await client.SendIssuerHttpAsync(
            new Uri("https://github.test/login/device/code"),
            isLoopback: false,
            HttpMethod.Post,
            [new KeyValuePair<string, string>("client_id", "Iv23liTest")],
            bearerToken: null,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);
        Assert.Equal(200, issuerRes.Status);
    }

    [Fact]
    public async Task A125_HttpsTlsCertValidation_ValidPassesInvalidAndWrongHostRefused()
    {
        using var ca = TestTlsCerts.CreateCa("Longe Test CA");
        using var goodCert = TestTlsCerts.CreateServerCert(ca, "localhost");
        using var wrongHostCert = TestTlsCerts.CreateServerCert(ca, "wrong.example.test");
        using var untrustedCa = TestTlsCerts.CreateCa("Untrusted CA");
        using var untrustedCert = TestTlsCerts.CreateServerCert(untrustedCa, "localhost");

        await using var goodServer = await LocalMockServer.StartAsync(goodCert);
        await using var wrongHostServer = await LocalMockServer.StartAsync(wrongHostCert);
        await using var untrustedServer = await LocalMockServer.StartAsync(untrustedCert);

        var trustStore = new X509Certificate2Collection { ca };
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            NetworkEgressNetwork = new TestCaNetwork(trustStore)
        };
        await center.StartAsync();

        var goodOrigin = $"https://localhost:{goodServer.Port}";
        var wrongOrigin = $"https://localhost:{wrongHostServer.Port}";
        var untrustedOrigin = $"https://localhost:{untrustedServer.Port}";
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(goodOrigin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(wrongOrigin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(untrustedOrigin, true));

        var pkg = MakeApp("tlsapp", network:
        [
            new("good", goodOrigin, ["/open/v1/"], ["GET"]),
            new("wrong", wrongOrigin, ["/open/v1/"], ["GET"]),
            new("untrusted", untrustedOrigin, ["/open/v1/"], ["GET"]),
        ]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // Valid cert signed by test CA for matching hostname -> 200 OK.
        var ok = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "good", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, ok.Status);

        // Wrong hostname SAN -> NETWORK_CERT_INVALID.
        var wrongErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "wrong", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CERT_INVALID", wrongErr.Code);

        // Untrusted issuer -> NETWORK_CERT_INVALID.
        var untrustedErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "untrusted", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CERT_INVALID", untrustedErr.Code);
    }

    [Fact]
    public async Task A125_ProxyConnectTunnel_OnlySeesDomain_AndProxyDownNeverDowngrades()
    {
        using var ca = TestTlsCerts.CreateCa("Longe Proxy Test CA");
        using var domainCert = TestTlsCerts.CreateServerCert(ca, "api.dengxia.test");
        using var wrongCert = TestTlsCerts.CreateServerCert(ca, "other.example.test");

        await using var tlsBackend = await LocalMockServer.StartAsync(domainCert);
        await using var badCertBackend = await LocalMockServer.StartAsync(wrongCert);
        await using var loopbackMock = await LocalMockServer.StartAsync();

        await using var proxy = await LocalConnectProxy.StartAsync(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["api.dengxia.test:443"] = tlsBackend.Port,
            ["badcert.dengxia.test:443"] = badCertBackend.Port,
        });

        var directTracker = new CountingTestCaNetwork(new X509Certificate2Collection { ca });
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.FixedProxy(new Uri($"http://127.0.0.1:{proxy.Port}")),
            NetworkEgressNetwork = directTracker
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(loopbackMock.Origin, true));

        var pkg = MakeApp("proxyapp", network:
        [
            new("dengxia", "https://api.dengxia.test", ["/open/v1/"], ["GET", "POST"]),
            new("badcert", "https://badcert.dengxia.test", ["/open/v1/"], ["GET"]),
            new("mock", loopbackMock.Origin, ["/open/v1/"], ["GET"]),
        ]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // 1. HTTPS over CONNECT tunnel passes with real TLS validation; proxy only sees domain:443, never path/query/body!
        var ok = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "dengxia", "/open/v1/secret-chapter",
                Query: QueryOf(new { secretQuery = "SENTINEL-Q-991" }), Method: "POST",
                Body: "{\"secretBody\":\"SENTINEL-B-773\"}"),
            CancellationToken.None);
        Assert.Equal(200, ok.Status);
        Assert.Single(proxy.ConnectLines);
        Assert.Contains("CONNECT api.dengxia.test:443", proxy.ConnectLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("secret-chapter", proxy.AllCleartextHeaders, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL-Q-991", proxy.AllCleartextHeaders, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL-B-773", proxy.AllCleartextHeaders, StringComparison.Ordinal);
        // Proxy route never called direct DNS/Connect.
        Assert.Equal(0, directTracker.ResolveCalls);
        Assert.Equal(0, directTracker.ConnectCalls);

        // 2. Wrong cert through proxy tunnel -> NETWORK_CERT_INVALID (never skips cert validation).
        var badCertErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "badcert", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CERT_INVALID", badCertErr.Code);

        // 3. Loopback destination ignores system proxy completely and connects directly!
        var proxyHitsBeforeLb = proxy.ConnectLines.Length;
        var lbOk = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, lbOk.Status);
        Assert.Equal(proxyHitsBeforeLb, proxy.ConnectLines.Length);
        Assert.Equal(1, loopbackMock.Hits);

        // 4. Stop the proxy -> immediate NETWORK_PROXY_FAILED with ZERO direct DNS or direct TCP fallback!
        await proxy.DisposeAsync();
        var directConnectsBeforeDown = directTracker.ConnectCalls;
        var directResolvesBeforeDown = directTracker.ResolveCalls;
        var proxyDownErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "dengxia", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_PROXY_FAILED", proxyDownErr.Code);
        Assert.Equal(directResolvesBeforeDown, directTracker.ResolveCalls);
        Assert.Equal(directConnectsBeforeDown, directTracker.ConnectCalls);
    }

    [Fact]
    public async Task A126_IsolatedCookielessNoIdentityHeadersAndClosedResponseHeaders()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("cleanhdr", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // First call returns Set-Cookie, Set-Cookie2, custom header, Location-like custom, and allowed headers.
        var r1 = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/cookies", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, r1.Status);
        Assert.True(r1.Headers.ContainsKey("content-type"));
        Assert.True(r1.Headers.ContainsKey("etag"));
        Assert.True(r1.Headers.ContainsKey("x-request-id"));
        Assert.False(r1.Headers.ContainsKey("set-cookie"));
        Assert.False(r1.Headers.ContainsKey("set-cookie2"));
        Assert.False(r1.Headers.ContainsKey("x-secret-server"));

        // Second call verifies server receives NO Cookie, NO Authorization, NO X-Longe-*, NO GitHub headers,
        // and ONLY the fixed fingerprint-free proxy User-Agent (R-80, R-114).
        var r2 = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, r2.Status);
        var lowerKeys = mock.LastRequest!.Headers.Keys.Select(k => k.ToLowerInvariant()).ToArray();
        Assert.DoesNotContain("cookie", lowerKeys);
        Assert.Equal(AppNetworkClient.FixedUserAgent, mock.LastRequest!.Headers["User-Agent"]);
        Assert.DoesNotContain("authorization", lowerKeys);
        Assert.DoesNotContain("x-github-api-version", lowerKeys);
        Assert.DoesNotContain(lowerKeys, k => k.StartsWith("x-longe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A126_BodyLimitsContentTypeTimeoutAndRateLimit()
    {
        await using var mock = await LocalMockServer.StartAsync();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            NetworkClock = clock,
            NetworkTimeout = TimeSpan.FromMilliseconds(300)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("caps", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET", "POST"])]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var open = await center.OpenAsync(key);

        // Exact 1 MiB request body passes; 1 MiB + 1 byte fails with NETWORK_REQUEST_TOO_LARGE.
        var exact1MiB = new string('a', AppNetworkPolicy.DefaultMaxRequestBytes);
        var reqOk = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/echo",
                Method: "POST", Body: exact1MiB, ContentType: "text/plain"),
            CancellationToken.None);
        Assert.Equal(200, reqOk.Status);

        var reqOver = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/echo",
                Method: "POST", Body: exact1MiB + "b", ContentType: "text/plain"),
            CancellationToken.None));
        Assert.Equal("NETWORK_REQUEST_TOO_LARGE", reqOver.Code);

        // Exact 1 MiB response passes; 1 MiB + 1 byte response (Content-Length and chunked) fails with NETWORK_RESPONSE_TOO_LARGE.
        var respExact = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/size/1048576", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, respExact.Status);
        Assert.Equal(1048576, respExact.Body.Length);

        var respOver = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/size/1048577", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_RESPONSE_TOO_LARGE", respOver.Code);

        var respChunkedOver = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/chunked-over", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_RESPONSE_TOO_LARGE", respChunkedOver.Code);

        // Binary / image content types refused; 204 empty passes.
        var binaryErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/binary", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CONTENT_TYPE_REFUSED", binaryErr.Code);

        var noContent = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/empty204", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(204, noContent.Status);
        Assert.Equal("", noContent.Body);

        // Timeout (server sleeps > 300ms).
        var timeoutErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/slow", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_TIMEOUT", timeoutErr.Code);

        // Rate limit: advance window cleanly, then send 60 requests -> all succeed; 61st -> NETWORK_RATE_LIMITED; +61s -> succeeds!
        clock.Advance(TimeSpan.FromSeconds(65));
        for (var i = 0; i < 60; i++)
        {
            var r = await center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET"),
                CancellationToken.None);
            Assert.Equal(200, r.Status);
        }
        var limited = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_RATE_LIMITED", limited.Code);

        clock.Advance(TimeSpan.FromSeconds(61));
        var afterWindow = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, afterWindow.Status);
    }

    [Fact]
    public async Task A127_UpgradeWideningRequiresReconfirm_OldVersionKeepsRunning_AndWiringReconfirms()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var opRead = new ProvidedInterface("test.provider.read@1",
            [new InterfaceOperation("get", "read", ["id"], ["value"])]);
        var useRead = new ConsumedInterface("test.provider.read@1", ["get"], "one");

        var providerV1 = MakeApp("provider", "1.0.0",
            network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])],
            provides: [opRead]);
        var consumerPkg = MakeApp("consumer", "1.0.0", consumes: [useRead]);

        var provKey = await InstallOrUpgradeAsync(center, providerV1);
        var consKey = await InstallOrUpgradeAsync(center, consumerPkg);

        // Confirm wiring between consumer and provider v1.
        var wiringView = center.WiringState();
        var row = Assert.Single(wiringView.Rows);
        center.ConfirmWiring(new WiringChange(row.User.Key!, provKey, "test.provider.read@1",
            row.User.Revision, row.Candidates.Single().Revision));

        var openV1 = await center.OpenAsync(provKey);

        // Upgrade to v1.1.0 widening method (+POST), path (+/open/v2/), and adding destination.
        var providerV2 = MakeApp("provider", "1.1.0",
            network:
            [
                new("mock", mock.Origin, ["/open/v1/", "/open/v2/"], ["GET", "POST"]),
                new("dengxia", "https://dengxia.ai", ["/open/v1/"], ["GET"]),
            ],
            provides: [opRead]);

        var preview = center.Inspect(providerV2);
        Assert.NotNull(preview.NetworkWidened);
        Assert.Single(preview.NetworkWidened!.AddedDestinations);
        Assert.Single(preview.NetworkWidened.WidenedPaths);
        Assert.Single(preview.NetworkWidened.AddedMethods);

        // Submitting without NetworkWideningDigest (or with wrong digest) is rejected with NETWORK_RECONFIRM.
        var unconfirmed = new Decision(preview.Key,
            new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest),
            providerV2, preview.Seal);
        var trialErr = Assert.Throws<HostError>(() => center.PrepareTrial(unconfirmed));
        Assert.Equal("NETWORK_RECONFIRM", trialErr.Code);

        // Old version v1.0.0 MUST still be active on same generation and serving requests!
        var stateAfterReject = Assert.Single(center.State().Applications, a => a.Key == provKey);
        Assert.Equal("1.0.0", stateAfterReject.Installation.Version);
        Assert.Equal(openV1.Generation, stateAfterReject.Installation.Generation);
        Assert.True(stateAfterReject.Running);
        var v1Req = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(provKey, openV1.Generation, openV1.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, v1Req.Status);

        // Confirming with exact NetworkWideningDigest succeeds!
        await InstallOrUpgradeAsync(center, providerV2, confirmWidening: true);
        var openV2 = await center.OpenAsync(provKey);
        Assert.Equal("1.1.0", openV2.Version);
        Assert.True(openV2.Generation > openV1.Generation);
        var v2Post = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(provKey, openV2.Generation, openV2.Token, "mock", "/open/v2/items",
                Method: "POST", Body: "{\"ok\":true}"),
            CancellationToken.None);
        Assert.Equal(200, v2Post.Status);

        // R-32: wiring also enters WIRING_RECONFIRM with reason "network"!
        var afterWire = Assert.Single(center.WiringState().Rows);
        Assert.Equal("WIRING_RECONFIRM", afterWire.Code);
        Assert.Contains(afterWire.Reasons, r => r.Side == "provider" && r.Reason == "network");

        // Narrowed v1.2.0 does NOT trigger NetworkWidened and upgrades without NetworkWideningDigest.
        var providerV3 = MakeApp("provider", "1.2.0",
            network: [new("mock", mock.Origin, ["/open/v1/books"], ["GET"])],
            provides: [opRead]);
        var previewV3 = center.Inspect(providerV3);
        Assert.Null(previewV3.NetworkWidened);
        await InstallOrUpgradeAsync(center, providerV3, confirmWidening: false);
    }

    // R-81. A request can be between taking the policy snapshot and joining the in-flight list.
    [Fact]
    public async Task A126_RevokeBeforeRegistrationPreventsSending()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(), NetworkClock = clock
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new(mock.Origin, true));
        var key = await InstallOrUpgradeAsync(center, MakeApp("revoked", network:
            [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]));
        var open = await center.OpenAsync(key);

        // The rate clock is read after taking the allowlist snapshot. Pause this one read, not the server.
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        clock.OnNextRead = () =>
        {
            snapshotTaken.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Revoke did not finish");
        };
        var request = Task.Run(() => center.ProxyNetworkRequestAsync(
            new(key, open.Generation, open.Token, "mock", "/open/v1/books"), CancellationToken.None));
        try
        {
            await snapshotTaken.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await center.SetLoopbackOriginAsync(new(mock.Origin, false));
        }
        finally { resume.Set(); }
        var error = await Assert.ThrowsAsync<HostError>(() => request);
        Assert.Equal(0, mock.Hits);
        Assert.Equal("NETWORK_CANCELLED", error.Code);
    }

    // R-81. Revoking and granting again cannot revive a request or cancel a different origin's flight.
    [Fact]
    public async Task A126_RevokeCancelsOnlyTheMatchingOrigin()
    {
        await using var first = await LocalMockServer.StartAsync();
        await using var second = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new(first.Origin, true));
        await center.SetLoopbackOriginAsync(new(second.Origin, true));
        var key = await InstallOrUpgradeAsync(center, MakeApp("twoorigins", network:
            [new("one", first.Origin, ["/open/v1/"], ["GET"]), new("two", second.Origin, ["/open/v1/"], ["GET"])]));
        var open = await center.OpenAsync(key);
        Task<AppNetworkResponse> Hold(string id) => center.ProxyNetworkRequestAsync(
            new(key, open.Generation, open.Token, id, "/open/v1/hold"), CancellationToken.None);
        var revoked = Hold("one");
        var other = Hold("two");
        await Task.WhenAll(first.HoldArrived, second.HoldArrived).WaitAsync(TimeSpan.FromSeconds(10));
        await center.SetLoopbackOriginAsync(new(first.Origin, false));
        await center.SetLoopbackOriginAsync(new(first.Origin, true));
        first.ReleaseHold();
        second.ReleaseHold();
        Assert.Equal("NETWORK_CANCELLED", (await Assert.ThrowsAsync<HostError>(() => revoked)).Code);
        Assert.Equal(200, (await other).Status);
    }

    [Fact]
    public async Task A128_LifecycleAndGenerationChangeCancelInFlightAndDropLateResponse()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            NetworkTimeout = TimeSpan.FromSeconds(15)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        // 1. Disable cancels in-flight request and drops late response.
        var pkg1 = MakeApp("canceldisable", "1.0.0", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var key1 = await InstallOrUpgradeAsync(center, pkg1);
        var open1 = await center.OpenAsync(key1);

        mock.ResetHold();
        var inFlightDisable = center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key1, open1.Generation, open1.Token, "mock", "/open/v1/hold", Method: "GET"),
            CancellationToken.None);
        await mock.HoldArrived.WaitAsync(TimeSpan.FromSeconds(5));

        var s1 = Assert.Single(center.State().Applications, a => a.Key == key1).Installation;
        await center.ApplyAsync(new Decision(key1,
            new Command(Guid.NewGuid().ToString("N"), "disable", s1.Revision!.Value, s1.Generation!.Value, null)));
        mock.ReleaseHold();

        var cancelErr = await Assert.ThrowsAsync<HostError>(() => inFlightDisable);
        Assert.Equal("NETWORK_CANCELLED", cancelErr.Code);

        // Subsequent call while disabled also refused with NETWORK_CANCELLED.
        var afterDisable = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key1, open1.Generation, open1.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CANCELLED", afterDisable.Code);

        // 2. Uninstall cancels in-flight request.
        var pkg2 = MakeApp("canceluninstall", "1.0.0", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var key2 = await InstallOrUpgradeAsync(center, pkg2);
        var open2 = await center.OpenAsync(key2);

        mock.ResetHold();
        var inFlightUninstall = center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key2, open2.Generation, open2.Token, "mock", "/open/v1/hold", Method: "GET"),
            CancellationToken.None);
        await mock.HoldArrived.WaitAsync(TimeSpan.FromSeconds(5));

        var s2 = Assert.Single(center.State().Applications, a => a.Key == key2).Installation;
        await center.ApplyAsync(new Decision(key2,
            new Command(Guid.NewGuid().ToString("N"), "uninstall", s2.Revision!.Value, s2.Generation!.Value, null)));
        mock.ReleaseHold();

        Assert.Equal("NETWORK_CANCELLED", (await Assert.ThrowsAsync<HostError>(() => inFlightUninstall)).Code);

        // 3. Generation change (upgrade) cancels gen 1 in-flight request; old gen token rejected; gen 2 works!
        var pkg3v1 = MakeApp("cancelgen", "1.0.0", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var pkg3v2 = MakeApp("cancelgen", "1.1.0", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET"])]);
        var key3 = await InstallOrUpgradeAsync(center, pkg3v1);
        var open3v1 = await center.OpenAsync(key3);

        mock.ResetHold();
        var inFlightUpgrade = center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key3, open3v1.Generation, open3v1.Token, "mock", "/open/v1/hold", Method: "GET"),
            CancellationToken.None);
        await mock.HoldArrived.WaitAsync(TimeSpan.FromSeconds(5));

        await InstallOrUpgradeAsync(center, pkg3v2);
        mock.ReleaseHold();
        Assert.Equal("NETWORK_CANCELLED", (await Assert.ThrowsAsync<HostError>(() => inFlightUpgrade)).Code);

        // Stale gen 1 call fails; gen 2 call succeeds.
        Assert.Equal("NETWORK_CANCELLED", (await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key3, open3v1.Generation, open3v1.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None))).Code);
        var open3v2 = await center.OpenAsync(key3);
        var gen2Ok = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key3, open3v2.Generation, open3v2.Token, "mock", "/open/v1/books", Method: "GET"),
            CancellationToken.None);
        Assert.Equal(200, gen2Ok.Status);

        // 4. Removing loopback origin cancels in-flight request to that origin.
        mock.ResetHold();
        var inFlightRevoke = center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key3, open3v2.Generation, open3v2.Token, "mock", "/open/v1/hold", Method: "GET"),
            CancellationToken.None);
        await mock.HoldArrived.WaitAsync(TimeSpan.FromSeconds(5));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, false));
        mock.ReleaseHold();
        Assert.Equal("NETWORK_CANCELLED", (await Assert.ThrowsAsync<HostError>(() => inFlightRevoke)).Code);
    }

    [Fact]
    public async Task A128_HttpRoutes_AuthStrictJsonEnvelopeCapAndSanitizedDiagnostics()
    {
        await using var mock = await LocalMockServer.StartAsync();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime) { NetworkEgressPolicy = AppEgressPolicy.DirectOnly() };
        await center.StartAsync();

        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home);
        var app = LocalServer.Create(access, 0, health);
        AppNetworkRoutes.Map(app, center);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var ownerToken = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));

            // Exchange UI session token.
            var ticketReq = new HttpRequestMessage(HttpMethod.Post, "/api/ticket");
            ticketReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
            ticketReq.Headers.Add("X-Longe-Client", "lg");
            ticketReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            var ticketResp = await http.SendAsync(ticketReq);
            ticketResp.EnsureSuccessStatusCode();
            var ticket = JsonDocument.Parse(await ticketResp.Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString()!;

            var sessReq = new HttpRequestMessage(HttpMethod.Post, "/api/session");
            sessReq.Headers.Add("X-Longe-Client", "ui");
            sessReq.Headers.Add("Origin", address);
            sessReq.Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json");
            var sessResp = await http.SendAsync(sessReq);
            sessResp.EnsureSuccessStatusCode();
            var uiToken = JsonDocument.Parse(await sessResp.Content.ReadAsStringAsync()).RootElement.GetProperty("session").GetString()!;

            // POST /api/network/loopback from lg client is DENIED (UI-only!).
            var lgLbReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/loopback");
            lgLbReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
            lgLbReq.Headers.Add("X-Longe-Client", "lg");
            lgLbReq.Content = new StringContent(JsonSerializer.Serialize(new { origin = mock.Origin, allowed = true }), Encoding.UTF8, "application/json");
            var lgLbResp = await http.SendAsync(lgLbReq);
            Assert.Equal(HttpStatusCode.Forbidden, lgLbResp.StatusCode);

            // POST /api/network/loopback from UI succeeds.
            var uiLbReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/loopback");
            uiLbReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            uiLbReq.Headers.Add("X-Longe-Client", "ui");
            uiLbReq.Headers.Add("Origin", address);
            uiLbReq.Content = new StringContent(JsonSerializer.Serialize(new { origin = mock.Origin, allowed = true }), Encoding.UTF8, "application/json");
            var uiLbResp = await http.SendAsync(uiLbReq);
            uiLbResp.EnsureSuccessStatusCode();

            var pkg = MakeApp("httproute", network: [new("mock", mock.Origin, ["/open/v1/"], ["GET", "POST"])]);
            var key = await InstallOrUpgradeAsync(center, pkg);
            var open = await center.OpenAsync(key);

            // Reject raw `url` or `headers` fields via strict JSON on POST /api/network/request.
            foreach (var badJson in new[]
            {
                JsonSerializer.Serialize(new { key, generation = open.Generation, token = open.Token, destination = "mock", path = "/open/v1/books", url = mock.Origin + "/open/v1/books" }),
                JsonSerializer.Serialize(new { key, generation = open.Generation, token = open.Token, destination = "mock", path = "/open/v1/books", headers = new { Cookie = "a=b" } })
            })
            {
                var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/request");
                badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
                badReq.Headers.Add("X-Longe-Client", "ui");
                badReq.Headers.Add("Origin", address);
                badReq.Content = new StringContent(badJson, Encoding.UTF8, "application/json");
                var badResp = await http.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
                Assert.Equal("BAD_INPUT", JsonDocument.Parse(await badResp.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            }

            // 1 MiB body succeeds over HTTP route (2 MiB envelope allows 1 MiB UTF-8 body).
            var big1MiB = new string('z', AppNetworkPolicy.DefaultMaxRequestBytes);
            var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/request");
            okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            okReq.Headers.Add("X-Longe-Client", "ui");
            okReq.Headers.Add("Origin", address);
            okReq.Content = new StringContent(JsonSerializer.Serialize(new
            {
                key, generation = open.Generation, token = open.Token,
                destination = "mock", path = "/open/v1/echo", method = "POST",
                body = big1MiB, contentType = "text/plain"
            }), Encoding.UTF8, "application/json");
            var okResp = await http.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

            // 1 MiB + 1 byte returns 413 NETWORK_REQUEST_TOO_LARGE over HTTP route.
            var overReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/request");
            overReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            overReq.Headers.Add("X-Longe-Client", "ui");
            overReq.Headers.Add("Origin", address);
            overReq.Content = new StringContent(JsonSerializer.Serialize(new
            {
                key, generation = open.Generation, token = open.Token,
                destination = "mock", path = "/open/v1/echo", method = "POST",
                body = big1MiB + "!", contentType = "text/plain"
            }), Encoding.UTF8, "application/json");
            var overResp = await http.SendAsync(overReq);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overResp.StatusCode);
            Assert.Equal("NETWORK_REQUEST_TOO_LARGE", JsonDocument.Parse(await overResp.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

            // Secret query/body sent on a successful request must NEVER appear in GET /api/network/diagnostics!
            var secReq = new HttpRequestMessage(HttpMethod.Post, "/api/network/request");
            secReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            secReq.Headers.Add("X-Longe-Client", "ui");
            secReq.Headers.Add("Origin", address);
            secReq.Content = new StringContent(JsonSerializer.Serialize(new
            {
                key, generation = open.Generation, token = open.Token,
                destination = "mock", path = "/open/v1/books", method = "POST",
                query = new { secret = "SECRET-DIAG-QUERY" },
                body = "{\"secret\":\"SECRET-DIAG-BODY\"}"
            }), Encoding.UTF8, "application/json");
            (await http.SendAsync(secReq)).EnsureSuccessStatusCode();

            var diagReq = new HttpRequestMessage(HttpMethod.Get, "/api/network/diagnostics");
            diagReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
            diagReq.Headers.Add("X-Longe-Client", "lg");
            var diagResp = await http.SendAsync(diagReq);
            diagResp.EnsureSuccessStatusCode();
            var diagText = await diagResp.Content.ReadAsStringAsync();
            Assert.Contains("NETWORK_REQUEST_TOO_LARGE", diagText);
            Assert.DoesNotContain("SECRET-DIAG-QUERY", diagText);
            Assert.DoesNotContain("SECRET-DIAG-BODY", diagText);
            Assert.DoesNotContain(open.Token, diagText);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // --- Test Helpers ---

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public Action? OnNextRead;
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref OnNextRead, null)?.Invoke();
            return _now;
        }
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubDnsNetwork(IPAddress[] resolved) : AppEgressNetwork
    {
        public int ConnectAttempts { get; private set; }
        internal override bool IsActiveTunFakeIp(IPAddress address) => false;
        internal override ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellation) =>
            ValueTask.FromResult(resolved);
        internal override ValueTask<AppEgressConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellation)
        {
            ConnectAttempts++;
            throw new InvalidOperationException("ConnectAsync should not have been reached.");
        }
    }

    private sealed class StubTunFakeIpNetwork(
        X509Certificate2Collection trustRoots,
        Dictionary<string, IPAddress[]> dnsMap,
        IPAddress[] activeFakeIps,
        Dictionary<IPAddress, int> backendPortByHost) : AppEgressNetwork
    {
        public int ConnectAttempts { get; private set; }
        internal override X509Certificate2Collection? AdditionalTestTrustRoots => trustRoots;
        internal override bool IsActiveTunFakeIp(IPAddress address) =>
            AppPublicAddress.IsTunFakeIpCandidate(address) && activeFakeIps.Any(a => AppPublicAddress.SameAddressBytes(a, address));
        internal override ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellation) =>
            ValueTask.FromResult(dnsMap.TryGetValue(host, out var ips) ? ips : []);

        public void SetBackendPort(IPAddress fakeIp, int port) => backendPortByHost[fakeIp] = port;

        internal override async ValueTask<AppEgressConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellation)
        {
            ConnectAttempts++;
            if (!backendPortByHost.TryGetValue(endpoint.Address, out var port))
                throw new SocketException((int)SocketError.HostUnreachable);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port, cancellation).ConfigureAwait(false);
                // Preserve the pinned Fake-IP as peer endpoint, matching kernel TUN forwarding semantics.
                return new AppEgressConnection(new NetworkStream(socket, ownsSocket: true), endpoint);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private sealed class TestCaNetwork(X509Certificate2Collection trustRoots) : AppEgressNetwork
    {
        internal override X509Certificate2Collection? AdditionalTestTrustRoots => trustRoots;
    }

    private sealed class CountingTestCaNetwork(X509Certificate2Collection trustRoots) : AppEgressNetwork
    {
        public int ResolveCalls { get; private set; }
        public int ConnectCalls { get; private set; }
        internal override X509Certificate2Collection? AdditionalTestTrustRoots => trustRoots;
        internal override ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellation)
        {
            ResolveCalls++;
            return base.ResolveAsync(host, cancellation);
        }
        internal override ValueTask<AppEgressConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellation)
        {
            ConnectCalls++;
            return base.ConnectAsync(endpoint, cancellation);
        }
    }

    private static class TestTlsCerts
    {
        internal static X509Certificate2 CreateCa(string subject)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        }

        internal static X509Certificate2 CreateServerCert(X509Certificate2 ca, string dnsName)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            req.CertificateExtensions.Add(san.Build());
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var now = DateTimeOffset.UtcNow;
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7f;
            using var signed = req.Create(ca, now.AddDays(-1), now.AddDays(7), serial);
            using var withKey = signed.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        }
    }

    private sealed record CapturedHttpRequest(string Method, string RawTarget, Dictionary<string, string> Headers, string Body);

    /// <summary>Minimal zero-dependency HTTP/1.1 &amp; TLS local mock server for exact raw header,
    /// redirect, chunked body, slow hold, and certificate tests.</summary>
    private sealed class LocalMockServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2? _tlsCert;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _disposed;
        private int _hits;
        private TaskCompletionSource _holdArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _holdRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Port { get; }
        public string Origin => $"{(_tlsCert != null ? "https" : "http")}://127.0.0.1:{Port}";
        public int Hits => Volatile.Read(ref _hits);
        public CapturedHttpRequest? LastRequest { get; private set; }
        public Task HoldArrived => _holdArrived.Task;

        public void ResetHold()
        {
            _holdArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _holdRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseHold() => _holdRelease.TrySetResult();

        private LocalMockServer(TcpListener listener, X509Certificate2? tlsCert)
        {
            _listener = listener;
            _tlsCert = tlsCert;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _acceptLoop = AcceptLoopAsync();
        }

        public static Task<LocalMockServer> StartAsync(X509Certificate2? tlsCert = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LocalMockServer(listener, tlsCert));
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    Stream stream = client.GetStream();
                    if (_tlsCert != null)
                    {
                        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(_tlsCert, clientCertificateRequired: false, checkCertificateRevocation: false)
                            .ConfigureAwait(false);
                        stream = ssl;
                    }
                    await using (stream)
                    {
                        var req = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                        if (req == null) return;
                        Interlocked.Increment(ref _hits);
                        LastRequest = req;
                        await WriteResponseAsync(stream, req, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch { /* expected on client abort/TLS rejection */ }
            }
        }

        private static async Task<CapturedHttpRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
        {
            var buf = new MemoryStream();
            var b = new byte[1];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(b, ct).ConfigureAwait(false);
                if (read == 0) return null;
                buf.WriteByte(b[0]);
                var arr = buf.GetBuffer();
                var len = (int)buf.Length;
                if (len >= 4 && arr[len - 4] == '\r' && arr[len - 3] == '\n' && arr[len - 2] == '\r' && arr[len - 1] == '\n')
                    headerEnd = len;
            }
            var headText = Encoding.ASCII.GetString(buf.ToArray());
            var lines = headText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            var parts = lines[0].Split(' ');
            var method = parts[0];
            var target = parts.Length > 1 ? parts[1] : "/";
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var idx = lines[i].IndexOf(':');
                if (idx > 0) headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
            }
            var body = "";
            if (headers.TryGetValue("Content-Length", out var clText) && int.TryParse(clText, out var cl) && cl > 0)
            {
                var bodyBuf = new byte[cl];
                var got = 0;
                while (got < cl)
                {
                    var n = await stream.ReadAsync(bodyBuf.AsMemory(got, cl - got), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    got += n;
                }
                body = Encoding.UTF8.GetString(bodyBuf, 0, got);
            }
            return new CapturedHttpRequest(method, target, headers, body);
        }

        private async Task WriteResponseAsync(Stream stream, CapturedHttpRequest req, CancellationToken ct)
        {
            var path = req.RawTarget.Split('?')[0];
            if (path.StartsWith("/open/v1/redirect/", StringComparison.Ordinal) &&
                int.TryParse(path["/open/v1/redirect/".Length..], out var redirCode))
            {
                var resp = $"HTTP/1.1 {redirCode} Redirect\r\nLocation: {Origin}/open/v1/books\r\nContent-Type: text/plain\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct).ConfigureAwait(false);
                return;
            }
            if (path == "/open/v1/cookies")
            {
                var payload = Encoding.UTF8.GetBytes("{\"cookieTest\":true}");
                var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nSet-Cookie: sid=secret123; HttpOnly\r\nSet-Cookie2: a=b\r\nETag: \"v1\"\r\nX-Request-Id: req-99\r\nX-Secret-Server: hidden\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                return;
            }
            if (path.StartsWith("/open/v1/size/", StringComparison.Ordinal) &&
                int.TryParse(path["/open/v1/size/".Length..], out var size))
            {
                var payload = new byte[size];
                Array.Fill(payload, (byte)'x');
                var head = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                return;
            }
            if (path == "/open/v1/chunked-over")
            {
                var head = "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                var chunkData = new byte[65536];
                Array.Fill(chunkData, (byte)'y');
                var chunkHead = Encoding.ASCII.GetBytes($"{chunkData.Length:x}\r\n");
                var crlf = Encoding.ASCII.GetBytes("\r\n");
                for (var i = 0; i < 18; i++)
                {
                    await stream.WriteAsync(chunkHead, ct).ConfigureAwait(false);
                    await stream.WriteAsync(chunkData, ct).ConfigureAwait(false);
                    await stream.WriteAsync(crlf, ct).ConfigureAwait(false);
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"), ct).ConfigureAwait(false);
                return;
            }
            if (path == "/open/v1/binary")
            {
                var payload = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
                var head = $"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                return;
            }
            if (path == "/open/v1/empty204")
            {
                var head = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                return;
            }
            if (path == "/open/v1/slow")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            if (path == "/open/v1/hold")
            {
                _holdArrived.TrySetResult();
                await _holdRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true, path = req.RawTarget, bodyLen = req.Body.Length }));
            var okHead = $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(okHead), ct).ConfigureAwait(false);
            await stream.WriteAsync(json, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    /// <summary>Minimal local HTTP CONNECT tunnel proxy that logs cleartext CONNECT requests
    /// and forwards raw encrypted bytes to mapped local TLS backends.</summary>
    private sealed class LocalConnectProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Dictionary<string, int> _routes;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _disposed;
        private readonly ConcurrentBag<string> _connectLines = [];
        private readonly StringBuilder _cleartext = new();
        private readonly Lock _logLock = new();

        public int Port { get; }
        public string[] ConnectLines => _connectLines.ToArray();
        public string AllCleartextHeaders { get { lock (_logLock) return _cleartext.ToString(); } }

        private LocalConnectProxy(TcpListener listener, Dictionary<string, int> routes)
        {
            _listener = listener;
            _routes = routes;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _acceptLoop = AcceptLoopAsync();
        }

        public static Task<LocalConnectProxy> StartAsync(Dictionary<string, int> routes)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LocalConnectProxy(listener, routes));
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleTunnelAsync(client));
            }
        }

        private async Task HandleTunnelAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var clientStream = client.GetStream();
                    var buf = new MemoryStream();
                    var b = new byte[1];
                    while (true)
                    {
                        var n = await clientStream.ReadAsync(b, _cts.Token).ConfigureAwait(false);
                        if (n == 0) return;
                        buf.WriteByte(b[0]);
                        var arr = buf.GetBuffer();
                        var len = (int)buf.Length;
                        if (len >= 4 && arr[len - 4] == '\r' && arr[len - 3] == '\n' && arr[len - 2] == '\r' && arr[len - 1] == '\n')
                            break;
                    }
                    var headerBlock = Encoding.ASCII.GetString(buf.ToArray());
                    lock (_logLock) _cleartext.Append(headerBlock);
                    var firstLine = headerBlock.Split("\r\n")[0];
                    _connectLines.Add(firstLine);
                    var parts = firstLine.Split(' ');
                    if (parts.Length < 2 || parts[0] != "CONNECT" || !_routes.TryGetValue(parts[1], out var backendPort))
                    {
                        await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n"), _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    using var upstream = new TcpClient();
                    await upstream.ConnectAsync(IPAddress.Loopback, backendPort, _cts.Token).ConfigureAwait(false);
                    await using var upstreamStream = upstream.GetStream();
                    await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), _cts.Token).ConfigureAwait(false);
                    var t1 = clientStream.CopyToAsync(upstreamStream, _cts.Token);
                    var t2 = upstreamStream.CopyToAsync(clientStream, _cts.Token);
                    await Task.WhenAny(t1, t2).ConfigureAwait(false);
                }
                catch { /* client closed or cancelled */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
