using System.IO.Pipes;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

public sealed class ProductionProfileAndPipeTests : IDisposable
{
    private readonly string sandbox = Directory.CreateTempSubdirectory("longe-prod-tests-").FullName;

    [Fact]
    public void A109_正式包启动前校验本进程签名且拒绝缺失或可注入的身份()
    {
        const string executable = "/tmp/Longe.app/Contents/Helpers/longe-host";
        const string team = "TEST123456";
        Assert.Equal("DEV_CERT_FORBIDDEN",MacHostTrust.Check(null,executable,"/",_ => true).Code);
        Assert.False(MacHostTrust.Check("A B C D EF",executable,"/",_ => true).Allowed);
        Assert.False(MacHostTrust.Check(team,"/tmp/longe-host","/",_ => true).Allowed);
        Assert.False(MacHostTrust.Check(team,executable,"/",_ => false).Allowed);
        Assert.True(MacHostTrust.Check(team,executable,"/",t => t == team).Allowed);
        Assert.False(MacHostTrust.Check(null,"/tmp/other","/Longe.app/Contents/Resources/runtime/",_ => true).Allowed);
        Assert.True(MacHostTrust.Check(null,"/tmp/local","/",_ => false).Allowed);
        // This test runner is not the signed Longe helper.
        Assert.False(MacHostTrust.SignedBy(team));
    }

    public void Dispose()
    {
        if (Directory.Exists(sandbox))
            Directory.Delete(sandbox, recursive: true);
    }

    [Theory]
    [InlineData("endpoint.json")]
    [InlineData("applications")]
    [InlineData(".longe-profile-v1")]
    [InlineData("host.lock")]
    public void R61_拒绝开发端点和档案内不安全的入口且不改写(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Path.Combine(sandbox, "guarded");
        ProductionProfile.InitializeIfAbsentForHome(home);
        var path = Path.Combine(home, name);
        if (name == "applications")
        {
            Directory.Delete(path);
            Directory.CreateSymbolicLink(path, sandbox);
        }
        else
        {
            if (!File.Exists(path)) File.WriteAllText(path, "fixture");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }
        var before = File.ReadAllBytes(Path.Combine(home, ProductionProfile.Marker));
        var ex = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(home));
        Assert.True(ex.ReadOnly);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(home, ProductionProfile.Marker)));
        if (name != "host.lock") Assert.False(File.Exists(Path.Combine(home, "host.lock")));
    }

    [Fact]
    public async Task R62_过大应答保留请求编号且后续换票可用()
    {
        if (OperatingSystem.IsWindows()) return;
        using var toHost = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromHost = new AnonymousPipeServerStream(PipeDirection.In);
        await using var channel = new ShellPipe((int)fromHost.ClientSafePipeHandle.DangerousGetHandle(),
            (int)toHost.ClientSafePipeHandle.DangerousGetHandle(), ownsFds: false);
        channel.Start((frame, _) => Task.FromResult<object?>(frame.Method == "tasks.status"
            ? new string('本', ShellPipe.MaxFrameBytes) : "ok"), () => { });
        using var reader = new StreamReader(fromHost);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var method in new[] { "tasks.status", "ticket.issue" })
        {
            var request = JsonSerializer.Serialize(new { id = method, kind = "request", method });
            await toHost.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request + "\n"), limit.Token);
            var line = await reader.ReadLineAsync(limit.Token);
            Assert.NotNull(line);
            var response = JsonSerializer.Deserialize<JsonElement>(line);
            Assert.Equal(method, response.GetProperty("id").GetString());
            if (method == "tasks.status")
            {
                Assert.False(response.GetProperty("ok").GetBoolean());
                Assert.Equal("FRAME_TOO_LARGE", response.GetProperty("error").GetString());
            }
            else Assert.Equal("ok", response.GetProperty("result").GetString());
        }
    }

    [Fact]
    public void DefaultHomeMatchesPlatformConvention()
    {
        Assert.Equal("/Users/alice/Library/Application Support/Longe",
            ProductionProfile.ResolveDefaultHome("/Users/alice", isMacOs: true));
        Assert.Equal("/home/alice/.local/share/longe",
            ProductionProfile.ResolveDefaultHome("/home/alice", isMacOs: false));
    }

    [Fact]
    public void R61_ProductionProfileInitializes0700WithoutOwnerKeyOrEndpointAndCoexistsWithDev()
    {
        if (OperatingSystem.IsWindows()) return;
        var prodHome = Path.Combine(sandbox, "prod", "Longe");
        var devHome = Path.Combine(sandbox, "dev");

        ProductionProfile.InitializeIfAbsentForHome(prodHome);
        DevelopmentProfile.InitializeHost(devHome);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            new DirectoryInfo(prodHome).UnixFileMode);
        Assert.True(File.Exists(Path.Combine(prodHome, ProductionProfile.Marker)));
        Assert.False(File.Exists(Path.Combine(prodHome, DevelopmentProfile.Marker)));
        Assert.False(File.Exists(Path.Combine(prodHome, DevelopmentProfile.OwnerKey)));
        Assert.False(File.Exists(Path.Combine(prodHome, DevelopmentProfile.Endpoint)));

        // Both profiles hold independent locks concurrently without interfering.
        using var prodLease = ProductionProfile.Acquire(prodHome);
        using var devLease = DevelopmentProfile.Acquire(devHome);
        Assert.NotNull(prodLease);
        Assert.NotNull(devLease);
    }

    [Fact]
    public void R61_R64_MutualExclusionBetweenProductionAndDevelopmentMarkers()
    {
        if (OperatingSystem.IsWindows()) return;
        var devHome = Path.Combine(sandbox, "dev-marker");
        DevelopmentProfile.InitializeHost(devHome);
        var exProd = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(devHome));
        Assert.Equal("INVALID_PROFILE", exProd.Code);

        var prodHome = Path.Combine(sandbox, "prod-marker");
        ProductionProfile.InitializeIfAbsentForHome(prodHome);
        File.WriteAllText(Path.Combine(prodHome, DevelopmentProfile.Marker), "longe-dev-v1\n");
        var exMixed = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(prodHome));
        Assert.Equal("INVALID_PROFILE", exMixed.Code);

        // Reverse exclusion: DevelopmentProfile refuses a directory carrying .longe-profile-v1.
        var prodInDev = Path.Combine(sandbox, "prod-in-dev");
        DevelopmentProfile.InitializeHost(prodInDev);
        ProductionProfile.WriteMarker(prodInDev, new ProductionProfileMarker(1, ProductionProfile.KindProduction));
        Assert.Throws<IOException>(() => DevelopmentProfile.Acquire(prodInDev));

        // owner.key inside production profile is also rejected.
        var ownerInProd = Path.Combine(sandbox, "owner-in-prod");
        ProductionProfile.InitializeIfAbsentForHome(ownerInProd);
        File.WriteAllText(Path.Combine(ownerInProd, DevelopmentProfile.OwnerKey), DevelopmentProfile.Secret());
        var exOwner = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(ownerInProd));
        Assert.Equal("INVALID_PROFILE", exOwner.Code);
    }

    [Fact]
    public void R61_ExistingCorruptOrNewerFormatProfileIsNeverReinitializedOrModified()
    {
        if (OperatingSystem.IsWindows()) return;
        var emptyExisting = Path.Combine(sandbox, "existing-empty");
        Directory.CreateDirectory(emptyExisting,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Throws<ProductionProfileException>(() => ProductionProfile.InitializeIfAbsentForHome(emptyExisting));
        var missingMarker = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(emptyExisting));
        Assert.Equal("READ_ONLY", missingMarker.Code);

        var badPerms = Path.Combine(sandbox, "bad-perms");
        ProductionProfile.InitializeIfAbsentForHome(badPerms);
        File.SetUnixFileMode(badPerms, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var permEx = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(badPerms));
        Assert.Equal("INVALID_PROFILE", permEx.Code);

        // D-103 §9 #3 / D-16: future format version is read-only and never overwritten or lock-created.
        var futureHome = Path.Combine(sandbox, "future-format");
        ProductionProfile.InitializeIfAbsentForHome(futureHome);
        ProductionProfile.WriteMarker(futureHome, new ProductionProfileMarker(99, ProductionProfile.KindProduction));
        var markerPath = Path.Combine(futureHome, ProductionProfile.Marker);
        var before = File.ReadAllBytes(markerPath);
        var futureEx = Assert.Throws<ProductionProfileException>(() => ProductionProfile.Acquire(futureHome));
        Assert.Equal("PROFILE_TOO_NEW", futureEx.Code);
        Assert.True(futureEx.ReadOnly);
        Assert.Equal(before, File.ReadAllBytes(markerPath));
        Assert.False(File.Exists(Path.Combine(futureHome, "host.lock")));
    }

    [Fact]
    public async Task R61_BoundedLockWaitTimesOutCleanlyAndRecoversWhenReleased()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Path.Combine(sandbox, "lock-wait");
        ProductionProfile.InitializeIfAbsentForHome(home);
        using (var first = ProductionProfile.Acquire(home))
        {
            var ex = Assert.Throws<ProductionProfileException>(
                () => ProductionProfile.Acquire(home, TimeSpan.FromMilliseconds(150)));
            Assert.Equal("HOST_LOCKED", ex.Code);

            // Release on another thread within the wait window -> second Acquire succeeds.
            var release = Task.Run(async () =>
            {
                await Task.Delay(120);
                first.Dispose();
            });
            using var second = ProductionProfile.Acquire(home, TimeSpan.FromSeconds(2));
            await release;
            Assert.NotNull(second);
        }
    }

    [Fact]
    public void R64_ProductionGuardsRejectDebugArgsHeadersRoutesCertsAndDirtyEnv()
    {
        foreach (var bad in new[]
        {
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--dev" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--development" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--debug" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--dev-home", "/tmp/x" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--port", "17310" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--profile", "/tmp/x" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--allow-dev-cert" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--no-guard" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "1", "--pipe-in", "4" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "3" },
            new[] { "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--entry", "apps", "--entry", "home" },
            new[] { "--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--pipe-out", "5" },
            new[] { "--production" }
        })
        {
            var (verdict, _) = ProductionGuards.ParseProductionArgs(bad);
            Assert.False(verdict.Allowed);
        }

        var (okVerdict, okOpts) = ProductionGuards.ParseProductionArgs(
            ["--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--entry", "apps"]);
        Assert.True(okVerdict.Allowed);
        Assert.Equal(3, okOpts!.PipeOutFd);
        Assert.Equal(4, okOpts.PipeInFd);
        Assert.Equal("apps", okOpts.Entry);

        Assert.Equal("LG_FORBIDDEN", ProductionGuards.CheckRequestHeaders("lg", null, null, null).Code);
        Assert.Equal("DEBUG_HEADER_FORBIDDEN", ProductionGuards.CheckRequestHeaders("ui", "abc", null, null).Code);
        Assert.Equal("DEBUG_HEADER_FORBIDDEN", ProductionGuards.CheckRequestHeaders("ui", null, "1", null).Code);
        Assert.Equal("DEBUG_HEADER_FORBIDDEN", ProductionGuards.CheckRequestHeaders("ui", null, null, "1").Code);
        Assert.True(ProductionGuards.CheckRequestHeaders("ui", null, null, null).Allowed);

        Assert.Equal("LG_ROUTE_FORBIDDEN", ProductionGuards.CheckRouteAccess("/api/ticket", isProduction: true).Code);
        Assert.Equal("LG_ROUTE_FORBIDDEN", ProductionGuards.CheckRouteAccess("/api/shutdown", isProduction: true).Code);
        Assert.True(ProductionGuards.CheckRouteAccess("/api/state", isProduction: true).Allowed);
        Assert.True(ProductionGuards.CheckRouteAccess("/api/ticket", isProduction: false).Allowed);

        Assert.Equal("DEV_CERT_FORBIDDEN", ProductionGuards.CheckHostSigningTrust(isProduction: true, isDevelopmentCertificate: true).Code);
        Assert.True(ProductionGuards.CheckHostSigningTrust(isProduction: true, isDevelopmentCertificate: false).Allowed);

        var dirty = new Dictionary<string, string?>
        {
            ["HOME"] = "/Users/alice",
            ["LONGE_DEV_HOME"] = "/tmp/dev",
            ["DOTNET_ENVIRONMENT"] = "Development",
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["LONGE_TEST_FILE"] = "/tmp/t"
        };
        Assert.False(ProductionGuards.CheckEnvironmentClean(dirty).Allowed);

        var scrubbed = ProductionGuards.ScrubEnvironment(dirty.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value!)));
        Assert.Equal("/Users/alice", scrubbed["HOME"]);
        Assert.DoesNotContain("LONGE_DEV_HOME", scrubbed.Keys);
        Assert.DoesNotContain("DOTNET_ENVIRONMENT", scrubbed.Keys);
        Assert.DoesNotContain("ASPNETCORE_ENVIRONMENT", scrubbed.Keys);
        Assert.DoesNotContain("LONGE_TEST_FILE", scrubbed.Keys);
        Assert.True(ProductionGuards.CheckEnvironmentClean(scrubbed.ToDictionary(k => k.Key, v => (string?)v.Value)).Allowed);
    }

    [Fact]
    public void R61_R64_ProductionLocalAccessDisablesOwnerProofAndIssuesExpiringSessions()
    {
        var access = new LocalAccess(TimeProvider.System, TimeSpan.FromMinutes(30));
        Assert.True(access.IsProduction);
        Assert.Null(access.Proof(new string('a', 48)));

        var ticket = access.Issue();
        Assert.NotNull(ticket);
        var grant = access.ExchangeSession(ticket);
        Assert.NotNull(grant);
        Assert.InRange(grant!.ExpiresInSeconds, 1790, 1800);
        Assert.True(access.Admits(grant.Session));
        // One-use ticket cannot be redeemed twice.
        Assert.Null(access.ExchangeSession(ticket));
    }

    [Fact]
    public void R63_ShellSettingsPersistsLayoutAndRightPanelWidthWithLegacyCompatibility()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Path.Combine(sandbox, "prefs");
        Directory.CreateDirectory(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Legacy file written before R-63 still loads cleanly with defaults.
        File.WriteAllText(Path.Combine(home, "shell-preferences-v1.json"),
            JsonSerializer.Serialize(new { showTutorial = true, revision = 2 }));

        var settings = new ShellSettings(home);
        var legacy = settings.Read();
        Assert.True(legacy.ShowTutorial);
        Assert.Equal("left", legacy.LayoutNav);
        Assert.Equal("right", legacy.LayoutSide);
        Assert.Null(legacy.LayoutNavWidth);
        Assert.Null(legacy.LayoutSideWidth);
        Assert.Equal(330, legacy.LayoutSideHeight);
        Assert.True(legacy.LayoutRail);
        Assert.True(legacy.LayoutTabs);
        Assert.Equal(0, legacy.RightPanelWidth);

        var updated = settings.Apply(new ShellPreferencesPatch(
            Revision: 2,
            LayoutNav: "right",
            LayoutSide: "left",
            LayoutNavWidth: 268,
            LayoutSideWidth: 408,
            LayoutSideHeight: 372,
            LayoutRail: false,
            LayoutTabs: false,
            RightPanelWidth: 420));
        Assert.Equal(3, updated.Revision);
        Assert.Equal("right", updated.LayoutNav);
        Assert.Equal("left", updated.LayoutSide);
        Assert.Equal(268, updated.LayoutNavWidth);
        Assert.Equal(408, updated.LayoutSideWidth);
        Assert.Equal(420, updated.RightPanelWidth);

        var cleared = settings.Apply(new ShellPreferencesPatch(Revision: 3, ClearLayoutNavWidth: true, ClearLayoutSideWidth: true, RightPanelWidth: 0));
        Assert.Null(cleared.LayoutNavWidth);
        Assert.Null(cleared.LayoutSideWidth);
        Assert.Equal(0, cleared.RightPanelWidth);

        Assert.Throws<HostError>(() => settings.Apply(new ShellPreferencesPatch(Revision: 4, LayoutNav: "top")));
        Assert.Throws<HostError>(() => settings.Apply(new ShellPreferencesPatch(Revision: 4, LayoutNavWidth: 50)));
        Assert.Throws<HostError>(() => settings.Apply(new ShellPreferencesPatch(Revision: 4, LayoutSideWidth: 50)));
        Assert.Throws<HostError>(() => settings.Apply(new ShellPreferencesPatch(Revision: 4, LayoutSideWidth: 2401)));
        Assert.Throws<HostError>(() => settings.Apply(new ShellPreferencesPatch(Revision: 4, RightPanelWidth: 120)));

        // D-103 §9 #10 / R-72: Update switches default ON and persist cleanly in the Host profile.
        Assert.True(cleared.AutoCheckUpdates);
        Assert.True(cleared.AutoDownloadUpdates);
        var noUpdates = settings.Apply(new ShellPreferencesPatch(Revision: 4, AutoCheckUpdates: false, AutoDownloadUpdates: false));
        Assert.False(noUpdates.AutoCheckUpdates);
        Assert.False(noUpdates.AutoDownloadUpdates);
        var reloaded = settings.Read();
        Assert.False(reloaded.AutoCheckUpdates);
        Assert.False(reloaded.AutoDownloadUpdates);
    }
}
