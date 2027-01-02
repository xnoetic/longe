using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Longe.Host.Tests;

// M19 #437 & #438 (R-112..R-114, D-144 Q2/Q5, A-208..A-214).
// Real loopback Kestrel fake GitHub OAuth + API integration tests covering:
// - Official package binding for https://github.com (third-party ACCOUNT_PROVIDER_APP_FORBIDDEN, unconfigured GITHUB_APP_UNCONFIGURED)
// - RFC 8628 Device Flow (authorization_pending, slow_down monotonic interval, access_denied, expired_token,
//   unverified_user_email, missing refresh_token/expires_in/numeric id, phishing verification_uri refusal,
//   zero secret/device_code exposure, rename @login preserves numeric id)
// - Single-flight zero-secret refresh rotation sharing ONE ghu_, HTTP 200 bad_refresh_token sign-out,
//   network/5xx/truncated/incorrect_client_credentials master preservation, vault write failure warning
// - Honest sign-out (RemoteRevoked=false + revokeUrl) & /user/installations (0-install + X-GitHub-SSO)
// - Manifest GraphQL AST/lexer validation (mutation/subscription/multiOp/comment/string/fragment)
// - Runtime /graphql queryId-only assembly & raw POST refusal (zero outbound)
// - Controlled If-None-Match (GET/HEAD valid ETag, 304 empty delivery, CRLF/POST refusal, 304 without If-None-Match or with body refused, 304 echo refused)
// - Closed response headers (link, x-ratelimit-*, retry-after allowed; set-cookie stripped) & fixed User-Agent / GitHub-only Accept+Api-Version
//
// route: POST /api/accounts/login/{loginId}/open-browser
// route: POST /api/accounts/github/installations
public sealed class GitHubDeviceFlowAndNetworkTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-gh-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public GitHubDeviceFlowAndNetworkTests()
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
        string packageId,
        string name,
        string version = "1.0.0",
        NetworkDestination[]? network = null,
        AccountSlot[]? accounts = null,
        ECDsa? signer = null)
    {
        var manifest = new ApplicationManifest(
            packageId, name, version, "bundle", "index.html", ">=1.0.0 <2.0.0",
            ["data.read"], Network: network, Accounts: accounts);
        var json = JsonSerializer.Serialize(manifest, DevelopmentProfile.Json);
        return SignRaw(json, manifest.Entry, "<!doctype html><html><body>" + name + "</body></html>", signer ?? author);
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

    private static async Task<string> InstallAsync(ApplicationCenter center, SignedBundle pkg)
    {
        var preview = center.Inspect(pkg);
        var decision = new Decision(
            preview.Key,
            new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest),
            pkg, preview.Seal);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task<(string Key, OpenedApplication Lease)> InstallAndOpenAsync(ApplicationCenter center, SignedBundle pkg)
    {
        var key = await InstallAsync(center, pkg);
        var lease = await center.OpenAsync(key);
        return (key, lease);
    }

    // ---- R-112 Admission binding ----

    [Fact]
    public void BuiltInGitHubProviderRejectsNonOfficialAndThirdPartyPackagesAtAdmission()
    {
        var net = new[]
        {
            new NetworkDestination("gh", "https://api.github.com", ["/repos/", "/graphql"], ["GET", "POST"])
        };
        var acc = new[]
        {
            new AccountSlot("github", "https://github.com", "Iv23liTestClient", "gh", "https://api.github.com", ["profile"], ["/repos/"], ["GET"])
        };

        // 1. Third-party package ID signed by local key -> ACCOUNT_PROVIDER_APP_FORBIDDEN (403)
        var evilLocal = MakeApp("com.evil.clone", "EvilClone", network: net, accounts: acc);
        var err1 = Assert.Throws<HostError>(() =>
            VerifiedPackage.Inspect(evilLocal, author.ExportSubjectPublicKeyInfo(), Signer.Local, HostFacts.Current));
        Assert.Equal("ACCOUNT_PROVIDER_APP_FORBIDDEN", err1.Code);
        Assert.Equal(403, err1.HttpStatus);

        // 2. Spoofed package ID even with bundled signer -> ACCOUNT_PROVIDER_APP_FORBIDDEN
        var evilBundled = MakeApp("com.evil.clone", "EvilClone", network: net, accounts: acc);
        var err2 = Assert.Throws<HostError>(() =>
            VerifiedPackage.Inspect(evilBundled, author.ExportSubjectPublicKeyInfo(), Signer.Bundled, HostFacts.Current));
        Assert.Equal("ACCOUNT_PROVIDER_APP_FORBIDDEN", err2.Code);

        // 3. Official package ID signed by local key (not bundled) -> ACCOUNT_PROVIDER_APP_FORBIDDEN
        var spoofedLocal = MakeApp("ai.longe.github", "GitHub", network: net, accounts: acc);
        var err3 = Assert.Throws<HostError>(() =>
            VerifiedPackage.Inspect(spoofedLocal, author.ExportSubjectPublicKeyInfo(), Signer.Local, HostFacts.Current));
        Assert.Equal("ACCOUNT_PROVIDER_APP_FORBIDDEN", err3.Code);

        // 4. Official bundled ai.longe.github -> admitted!
        var official = MakeApp("ai.longe.github", "GitHub", network: net, accounts: acc);
        var verified = VerifiedPackage.Inspect(official, author.ExportSubjectPublicKeyInfo(), Signer.Bundled, HostFacts.Current);
        Assert.Equal("ai.longe.github", verified.Application!.PackageId);

        // 5. Shipped bundled ai.longe.github manifest carries the official registered clientId!
        var services = new BuiltinServices(home);
        var bundledGitHub = services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey, Signer.Bundled, HostFacts.Current).Application!.PackageId == WellKnownAccountProviders.OfficialGitHubPackageId);
        var bundledManifest = VerifiedPackage.Inspect(bundledGitHub.Bundle, bundledGitHub.PublicKey, Signer.Bundled, HostFacts.Current).Application!;
        Assert.Equal(WellKnownAccountProviders.OfficialGitHubClientId, Assert.Single(bundledManifest.Accounts!).ClientId);
        Assert.NotEqual(WellKnownAccountProviders.UnconfiguredClientIdPlaceholder, WellKnownAccountProviders.OfficialGitHubClientId);
    }

    // ---- R-112 Device Flow: full lifecycle, slow_down, errors, phishing refusal, no secret leakage ----

    [Fact]
    public async Task DeviceFlowHandlesSlowDownSuccessRenameHonestSignOutAndZeroSecretLeakage()
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        mock.EnqueueDevicePoll(200, """{"error":"authorization_pending"}""");
        mock.EnqueueDevicePoll(200, """{"error":"slow_down","interval":12}""");
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_live_001","refresh_token":"ghr_master_001","expires_in":28800,"token_type":"bearer"}""");
        mock.UserId = 17485381;
        mock.UserLogin = "octocat";

        var vault = new FakeVault();
        var browser = new RecordingBrowser();
        var provider = WellKnownAccountProviders.ForDevLoopback(mock.Origin, mock.Origin);

        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = browser,
            DevGitHubProviders = new Dictionary<string, WellKnownAccountProvider>(StringComparer.Ordinal) { [mock.Origin] = provider },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(20)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("dev.longe.gh.test", "GH测试",
            network: [new NetworkDestination("gh", mock.Origin, ["/repos/", "/graphql"], ["GET", "POST"],
                Queries: [new ManifestGraphQlQuery("inbox", "query Inbox($first: Int!) { viewer { login } }")])],
            accounts: [new AccountSlot("github", mock.Origin, "Iv23liDevTest", "gh", mock.Origin, ["profile", "pull_requests:read"],
                ["/repos/", "/graphql"], ["GET", "POST"])]);

        var (key, lease) = await InstallAndOpenAsync(center, pkg);

        // Preview exposes github_device_code flow and honest Longe-local scopesNotice
        var preview = center.AccountConsentPreview(new AccountTargetRequest(key, "github"));
        Assert.Equal("github_device_code", preview.AuthFlow);
        Assert.NotNull(preview.ScopesNotice);
        Assert.Contains("不会作为 OAuth 范围发送给 GitHub", preview.ScopesNotice);

        // Start Device Flow: must NOT hijack window focus by auto-launching the OS browser before UI shows user_code
        var started = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "github"));
        Assert.Equal("pending", started.Phase);
        Assert.Equal("github_device_code", started.AuthFlow);
        Assert.Equal("WDJB-MJHT", started.UserCode);
        Assert.Equal(mock.Origin + "/login/device", started.VerificationUri);
        Assert.Equal(5, started.IntervalSec);
        Assert.False(started.BrowserOpened);
        Assert.Empty(browser.Launched);

        // Explicit trusted UI action ("复制验证码并打开 GitHub") launches the host-validated verification_uri
        await center.OpenAccountLoginBrowserAsync(started.LoginId!);
        Assert.Single(browser.Launched);
        Assert.Equal(mock.Origin + "/login/device", browser.Launched[0].AbsoluteUri);

        // Check device_code request carried ONLY client_id + scope=offline_access (NO client_secret, NO manifest scopes)
        Assert.Single(mock.DeviceAuthForms);
        Assert.Equal("Iv23liDevTest", mock.DeviceAuthForms[0]["client_id"]);
        Assert.Equal("offline_access", mock.DeviceAuthForms[0]["scope"]);
        Assert.False(mock.DeviceAuthForms[0].ContainsKey("client_secret"));

        // Verify device_code NEVER appears in JSON of login status or AccountsState
        var statusBeforeJson = JsonSerializer.Serialize(center.GetAccountLoginStatus(started.LoginId!), HostJsonContext.Strict.AccountLoginStatusView);
        Assert.DoesNotContain("dc_secret_device_code", statusBeforeJson, StringComparison.Ordinal);

        var done = await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10));
        Assert.Equal("completed", done.Phase);
        Assert.True(done.SlowedDown);
        Assert.Equal(12, done.IntervalSec); // monotonic max(12, 5+5)

        // AccountsState shows immutable numeric subject "17485381" and "@octocat", zero token/device_code leaks
        var accountsJson = JsonSerializer.Serialize(center.AccountsState(), HostJsonContext.Strict.AccountsStateView);
        Assert.Contains("17485381", accountsJson);
        Assert.Contains("@octocat", accountsJson);
        Assert.DoesNotContain("ghu_live_001", accountsJson);
        Assert.DoesNotContain("ghr_master_001", accountsJson);
        Assert.DoesNotContain("dc_secret_device_code", accountsJson);

        // App status returns @octocat
        var appStatus = center.QueryAppAccountStatus(new AccountStatusRequest(key, lease.Generation, lease.Token, "github"));
        Assert.True(appStatus.Available);
        Assert.Equal("@octocat", appStatus.DisplayName);

        // Installations query (0 installations + SSO 403)
        mock.InstallationsPayload = """{"total_count":0,"installations":[]}""";
        var installs0 = await center.GetGitHubInstallationsAsync(new AccountTargetRequest(key, "github"));
        Assert.Equal(0, installs0.InstallationCount);
        Assert.Empty(installs0.Installations);
        Assert.False(installs0.SamlSsoRequired);
        Assert.Equal(WellKnownAccountProviders.GitHubInstallUrl, installs0.InstallUrl);
        Assert.Equal("https://github.com/apps/xnoetic-longe/installations/new", installs0.InstallUrl);

        mock.InstallationsSso403 = "required; url=https://github.com/orgs/xnoetic/sso?authorization_request=abc";
        var installsSso = await center.GetGitHubInstallationsAsync(new AccountTargetRequest(key, "github"));
        Assert.True(installsSso.SamlSsoRequired);
        Assert.NotNull(installsSso.Warning);
        Assert.Equal("https://github.com/orgs/xnoetic/sso?authorization_request=abc", installsSso.SamlSsoUrl);
        mock.InstallationsSso403 = null;

        // Rename @login on GitHub while keeping immutable numeric id=17485381 -> re-login updates @login, no duplicate account!
        mock.UserLogin = "octocat-renamed";
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_live_002","refresh_token":"ghr_master_002","expires_in":28800}""");
        var relogin = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "github", ChooseAccount: true));
        var reloginDone = await center.WaitAccountLoginAsync(relogin.LoginId!, TimeSpan.FromSeconds(10));
        Assert.Equal("completed", reloginDone.Phase);
        var groupAfterRename = Assert.Single(center.AccountsState().Groups);
        Assert.Single(groupAfterRename.SavedAccounts!);
        Assert.Equal("17485381", groupAfterRename.Subject);
        Assert.Equal("@octocat-renamed", groupAfterRename.DisplayName);

        // Honest sign-out: clears local ghr_/ghu_, returns RemoteRevoked=false and GitHub revoke settings URL
        var signOut = await center.SignOutAccountAsync(new AccountSignOutRequest(mock.Origin, "Iv23liDevTest"));
        Assert.True(signOut.LocalCleared);
        Assert.False(signOut.RemoteRevoked);
        Assert.Equal(WellKnownAccountProviders.GitHubRevokeSettingsUrl, signOut.RevokeUrl);
        Assert.Empty(vault.NonEmptyValues());
    }

    [Theory]
    [InlineData("access_denied", "cancelled", "ACCOUNT_LOGIN_CANCELLED")]
    [InlineData("expired_token", "timeout", "ACCOUNT_LOGIN_TIMEOUT")]
    [InlineData("unverified_user_email", "failed", "ACCOUNT_EMAIL_UNVERIFIED")]
    [InlineData("incorrect_device_code", "failed", "ACCOUNT_LOGIN_FAILED")]
    [InlineData("missing_refresh", "failed", "ACCOUNT_LOGIN_FAILED")]
    [InlineData("missing_expires", "failed", "ACCOUNT_LOGIN_FAILED")]
    [InlineData("missing_numeric_id", "failed", "ACCOUNT_LOGIN_FAILED")]
    public async Task DeviceFlowFailureOutcomesPersistZeroSecretsAndZeroConsents(
        string scenario, string expectedPhase, string expectedCode)
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        switch (scenario)
        {
            case "missing_refresh":
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_no_ref","expires_in":28800}""");
                break;
            case "missing_expires":
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_no_exp","refresh_token":"ghr_no_exp"}""");
                break;
            case "missing_numeric_id":
                mock.UserId = null;
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_no_id","refresh_token":"ghr_no_id","expires_in":28800}""");
                break;
            default:
                mock.EnqueueDevicePoll(200, $"{{\"error\":\"{scenario}\"}}");
                break;
        }

        var vault = new FakeVault();
        var provider = WellKnownAccountProviders.ForDevLoopback(mock.Origin, mock.Origin);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new RecordingBrowser(),
            DevGitHubProviders = new Dictionary<string, WellKnownAccountProvider>(StringComparer.Ordinal) { [mock.Origin] = provider },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("dev.longe.gh.fail", "GH失败测试",
            network: [new NetworkDestination("gh", mock.Origin, ["/repos/"], ["GET"])],
            accounts: [new AccountSlot("github", mock.Origin, "Iv23liDevFail", "gh", mock.Origin, ["profile"], ["/repos/"], ["GET"])]);
        var key = await InstallAsync(center, pkg);

        var started = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "github"));
        var done = await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10));
        Assert.Equal(expectedPhase, done.Phase);
        Assert.Equal(expectedCode, done.ErrorCode);
        Assert.Empty(vault.NonEmptyValues());
        Assert.All(center.AccountsState().Groups, g => Assert.False(g.SignedIn));
    }

    [Fact]
    public async Task DeviceFlowRejectsPhishingVerificationUriAndNeverOpensBrowser()
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        mock.OverrideVerificationUri = "https://evil-phishing.example/login/device";

        var vault = new FakeVault();
        var browser = new RecordingBrowser();
        var provider = WellKnownAccountProviders.ForDevLoopback(mock.Origin, mock.Origin);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = browser,
            DevGitHubProviders = new Dictionary<string, WellKnownAccountProvider>(StringComparer.Ordinal) { [mock.Origin] = provider }
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("dev.longe.gh.phish", "GH钓鱼拦截",
            network: [new NetworkDestination("gh", mock.Origin, ["/repos/"], ["GET"])],
            accounts: [new AccountSlot("github", mock.Origin, "Iv23liPhish", "gh", mock.Origin, ["profile"], ["/repos/"], ["GET"])]);
        var key = await InstallAsync(center, pkg);

        var err = await Assert.ThrowsAsync<HostError>(() => center.StartAccountConnectAsync(new AccountTargetRequest(key, "github")));
        Assert.Equal("ACCOUNT_DISCOVERY_INVALID", err.Code);
        Assert.Empty(browser.Launched);
        Assert.Empty(vault.NonEmptyValues());
    }

    // ---- R-113 Single-flight rotation, HTTP 200 bad_refresh_token, network/5xx/credentials preservation, vault failure ----

    [Fact]
    public async Task SingleFlightRefreshDeduplicatesConcurrent401AndDistinguishesRotationErrors()
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_expired_1","refresh_token":"ghr_v1","expires_in":28800}""");
        mock.ActiveAccessToken = "ghu_rotated_2"; // forces initial ghu_expired_1 to receive 401!
        mock.RefreshDelay = TimeSpan.FromMilliseconds(120);
        mock.EnqueueRefresh(200, """{"access_token":"ghu_rotated_2","refresh_token":"ghr_v2","expires_in":28800}""");

        var vault = new FakeVault();
        var provider = WellKnownAccountProviders.ForDevLoopback(mock.Origin, mock.Origin);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new RecordingBrowser(),
            DevGitHubProviders = new Dictionary<string, WellKnownAccountProvider>(StringComparer.Ordinal) { [mock.Origin] = provider },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("dev.longe.gh.rot", "GH轮换测试",
            network: [new NetworkDestination("gh", mock.Origin, ["/repos/"], ["GET"])],
            accounts: [new AccountSlot("github", mock.Origin, "Iv23liRot", "gh", mock.Origin, ["profile"], ["/repos/"], ["GET"])]);
        var (key, lease) = await InstallAndOpenAsync(center, pkg);

        var started = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "github"));
        Assert.Equal("completed", (await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10))).Phase);

        // Two concurrent requests hit 401 on ghu_expired_1 -> single-flight sends EXACTLY 1 refresh!
        var t1 = center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None);
        var t2 = center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None);
        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.Equal(200, r.Status));
        Assert.Single(mock.RefreshForms);
        Assert.Equal("refresh_token", mock.RefreshForms[0]["grant_type"]);
        Assert.Equal("Iv23liRot", mock.RefreshForms[0]["client_id"]);
        Assert.Equal("ghr_v1", mock.RefreshForms[0]["refresh_token"]);
        Assert.False(mock.RefreshForms[0].ContainsKey("client_secret"));
        Assert.False(mock.RefreshForms[0].ContainsKey("resource"));
        Assert.False(mock.RefreshForms[0].ContainsKey("scope"));

        // Transient 503 on next refresh MUST preserve master credential!
        mock.ActiveAccessToken = "ghu_rotated_3";
        mock.EnqueueRefresh(503, """{"message":"upstream down"}""");
        var err503 = await Assert.ThrowsAsync<HostError>(() =>
            center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None));
        Assert.Equal("NETWORK_UNREACHABLE", err503.Code);
        Assert.True(Assert.Single(center.AccountsState().Groups).SignedIn);

        // incorrect_client_credentials MUST preserve master credential!
        mock.EnqueueRefresh(200, """{"error":"incorrect_client_credentials"}""");
        var errCreds = await Assert.ThrowsAsync<HostError>(() =>
            center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None));
        Assert.Equal("ACCOUNT_LOGIN_FAILED", errCreds.Code);
        Assert.True(Assert.Single(center.AccountsState().Groups).SignedIn);

        // Keychain write failure during rotation surfaces ACCOUNT_VAULT_UNAVAILABLE and preserves master!
        vault.FailNextSave = true;
        mock.EnqueueRefresh(200, """{"access_token":"ghu_rotated_3","refresh_token":"ghr_v3","expires_in":28800}""");
        var errVault = await Assert.ThrowsAsync<HostError>(() =>
            center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None));
        Assert.Equal("ACCOUNT_VAULT_UNAVAILABLE", errVault.Code);
        Assert.True(Assert.Single(center.AccountsState().Groups).SignedIn);

        // HTTP 200 bad_refresh_token IMMEDIATELY clears master credential and signs out!
        mock.ActiveAccessToken = "ghu_rotated_4";
        mock.EnqueueRefresh(200, """{"error":"bad_refresh_token"}""");
        var errBad = await Assert.ThrowsAsync<HostError>(() =>
            center.ProxyNetworkRequestAsync(new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/a/b", Method: "GET", Account: "github"), CancellationToken.None));
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", errBad.Code);
        Assert.False(Assert.Single(center.AccountsState().Groups).SignedIn);
        Assert.Empty(vault.NonEmptyValues());
    }

    // ---- R-114 GraphQL parser, manifest rejection, runtime queryId-only assembly, If-None-Match/304 & headers ----

    [Theory]
    [InlineData("query Inbox { viewer { login } }", GraphQlOpKind.SingleQuery)]
    [InlineData("{ viewer { login } }", GraphQlOpKind.SingleQuery)]
    [InlineData("# mutation comment\nfragment F on User { login name }\nquery Q($x: String = \"mutation { x }\") { a: viewer { ...F } }", GraphQlOpKind.SingleQuery)]
    [InlineData("query Q { viewer { bio(note: \"\"\"mutation { deleteRepo }\"\"\") } }", GraphQlOpKind.SingleQuery)]
    [InlineData("mutation AddComment { addComment(input: {}) { clientMutationId } }", GraphQlOpKind.Mutation)]
    [InlineData("# comment\nfragment F on User { id }\nmutation M { deleteRepo }", GraphQlOpKind.Mutation)]
    [InlineData("subscription OnEvent { events { id } }", GraphQlOpKind.Subscription)]
    [InlineData("query A { viewer { login } } query B { viewer { id } }", GraphQlOpKind.MultiOp)]
    [InlineData("query Broken { viewer {", GraphQlOpKind.ParseError)]
    [InlineData("query Q { a(x: { ) } mutation M { boom ( } ) }", GraphQlOpKind.ParseError)]
    [InlineData("query Q($a: [Int)] { viewer { login } }", GraphQlOpKind.ParseError)]
    public void GraphQlClassifierAccuratelyClassifiesDocuments(string doc, GraphQlOpKind expected)
    {
        Assert.Equal(expected, GraphQlPolicy.ClassifyDocument(doc));
    }

    [Fact]
    public void AdmissionRejectsManifestWithGraphQlMutationOrSubscription()
    {
        var mutPkg = MakeApp("dev.longe.gql.mut", "GQL写测试",
            network: [new NetworkDestination("gh", "https://api.github.com", ["/graphql"], ["POST"],
                Queries: [new ManifestGraphQlQuery("bad", "mutation { closeIssue(id: \"1\") { id } }")])]);
        var err = Assert.Throws<HostError>(() =>
            VerifiedPackage.Inspect(mutPkg, author.ExportSubjectPublicKeyInfo(), Signer.Local, HostFacts.Current));
        Assert.Equal("GRAPHQL_MUTATION_FORBIDDEN", err.Code);
    }

    [Fact]
    public async Task GraphQlRuntimeQueryIdConditional304HeadersAndEchoGuardWorkEndToEnd()
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        mock.EnqueueDevicePoll(200, """{"access_token":"ghu_net_test_secret","refresh_token":"ghr_net_master_secret","expires_in":28800}""");
        mock.ActiveAccessToken = "ghu_net_test_secret";

        var vault = new FakeVault();
        var provider = WellKnownAccountProviders.ForDevLoopback(mock.Origin, mock.Origin);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new RecordingBrowser(),
            DevGitHubProviders = new Dictionary<string, WellKnownAccountProvider>(StringComparer.Ordinal) { [mock.Origin] = provider },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15)
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));

        var pkg = MakeApp("dev.longe.gh.net", "GH网络测试",
            network: [new NetworkDestination("gh", mock.Origin, ["/repos/", "/graphql"], ["GET", "POST"],
                Queries: [new ManifestGraphQlQuery("inbox", "query Inbox($n: Int!) { viewer { login } }")])],
            accounts: [new AccountSlot("github", mock.Origin, "Iv23liNet", "gh", mock.Origin, ["profile"], ["/repos/", "/graphql"], ["GET", "POST"])]);
        var (key, lease) = await InstallAndOpenAsync(center, pkg);

        var started = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "github"));
        Assert.Equal("completed", (await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10))).Phase);

        // 1. Valid GraphQL queryId + variables -> Host assembles JSON body + fixed UA + GitHub headers
        using var varsDoc = JsonDocument.Parse("""{"n":20}""");
        var gqlOk = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(
            key, lease.Generation, lease.Token, "gh", "/graphql", Method: "POST", Account: "github",
            QueryId: "inbox", Variables: varsDoc.RootElement.Clone()), CancellationToken.None);
        Assert.Equal(200, gqlOk.Status);
        Assert.Contains("query Inbox($n: Int!)", mock.LastGraphQlBody);
        Assert.Contains("\"n\":20", mock.LastGraphQlBody);
        Assert.Equal(AppNetworkClient.FixedUserAgent, mock.LastUserAgent);
        Assert.Equal(WellKnownAccountProviders.GitHubAcceptHeader, mock.LastAccept);
        Assert.Equal(WellKnownAccountProviders.GitHubApiVersion, mock.LastApiVersion);

        // 2. Undeclared queryId & raw POST body to /graphql -> GRAPHQL_QUERY_UNDECLARED with ZERO outbound calls!
        var countBefore = mock.GraphQlCalls;
        var errUnknown = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/graphql", Method: "POST", Account: "github", QueryId: "evil"),
            CancellationToken.None));
        Assert.Equal("GRAPHQL_QUERY_UNDECLARED", errUnknown.Code);

        var errRawPost = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/graphql", Method: "POST", Account: "github",
                Body: """{"query":"mutation { boom }"}"""),
            CancellationToken.None));
        Assert.Equal("GRAPHQL_QUERY_UNDECLARED", errRawPost.Code);
        Assert.Equal(countBefore, mock.GraphQlCalls);

        // 2b. The manifest allows POST on /repos/, yet a page still cannot write REST: with or without a queryId.
        var restWrites = mock.RestCalls;
        foreach (var queryId in new[] { null, "inbox" })
        {
            var errWrite = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/x/y/issues", Method: "POST", Account: "github",
                    Body: queryId == null ? """{"title":"boom"}""" : null, QueryId: queryId),
                CancellationToken.None));
            Assert.Equal("NETWORK_CONFIRMATION_REQUIRED", errWrite.Code);
        }
        Assert.Equal(restWrites, mock.RestCalls);
        Assert.Equal(countBefore, mock.GraphQlCalls);

        // 3. Controlled If-None-Match: invalid CRLF / POST rejected with ZERO outbound calls
        var restBefore = mock.RestCalls;
        var errCrlf = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/x/y", Method: "GET", Account: "github",
                IfNoneMatch: "\"abc\"\r\nX-Injected: 1"),
            CancellationToken.None));
        Assert.Equal("BAD_INPUT", errCrlf.Code);
        var errPostInm = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/graphql", Method: "POST", Account: "github",
                QueryId: "inbox", IfNoneMatch: "\"abc\""),
            CancellationToken.None));
        Assert.Equal("BAD_INPUT", errPostInm.Code);
        Assert.Equal(restBefore, mock.RestCalls);

        // 4. Valid GET returns Link + X-RateLimit-* + ETag and strips Set-Cookie!
        var res200 = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(
            key, lease.Generation, lease.Token, "gh", "/repos/x/y", Method: "GET", Account: "github"), CancellationToken.None);
        Assert.Equal(200, res200.Status);
        Assert.Equal("\"etag-v1\"", res200.Headers["etag"]);
        Assert.Equal("<https://api.github.com/repos/x/y?page=2>; rel=\"next\"", res200.Headers["link"]);
        Assert.Equal("5000", res200.Headers["x-ratelimit-limit"]);
        Assert.Equal("4999", res200.Headers["x-ratelimit-remaining"]);
        Assert.Equal("1700000000", res200.Headers["x-ratelimit-reset"]);
        Assert.Equal("1", res200.Headers["x-ratelimit-used"]);
        Assert.Equal("core", res200.Headers["x-ratelimit-resource"]);
        Assert.False(res200.Headers.ContainsKey("set-cookie"));
        Assert.False(res200.Headers.ContainsKey("x-secret-debug"));

        // 5. Conditional GET with matching If-None-Match receives empty 304 without Content-Type -> delivered!
        var res304 = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(
            key, lease.Generation, lease.Token, "gh", "/repos/x/y", Method: "GET", Account: "github",
            IfNoneMatch: "\"etag-v1\""), CancellationToken.None);
        Assert.Equal(304, res304.Status);
        Assert.Equal("", res304.Body);
        Assert.Equal("4999", res304.Headers["x-ratelimit-remaining"]);

        // 6. Unsolicited 304 (no If-None-Match) -> NETWORK_CONTENT_TYPE_REFUSED
        mock.ForceUnsolicited304 = true;
        var errUnsolicited = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/x/y", Method: "GET", Account: "github"),
            CancellationToken.None));
        Assert.Equal("NETWORK_CONTENT_TYPE_REFUSED", errUnsolicited.Code);
        mock.ForceUnsolicited304 = false;

        // 7. 304 echoing access token in a response header -> ACCOUNT_TOKEN_ECHO_REFUSED (echoGuard never bypassed!)
        mock.EchoTokenIn304Header = true;
        var errEcho = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, lease.Generation, lease.Token, "gh", "/repos/x/y", Method: "GET", Account: "github",
                IfNoneMatch: "\"etag-v1\""),
            CancellationToken.None));
        Assert.Equal("ACCOUNT_TOKEN_ECHO_REFUSED", errEcho.Code);
        mock.EchoTokenIn304Header = false;
    }

    // ---- R-45 / A-94 Bundled development-key rotation account consent carryover ----

    private static string FingerprintOf(ECDsa key) => VerifiedPackage.Hash(key.ExportSubjectPublicKeyInfo());
    private static string KeyOf(string identity) => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(identity));
    private static Stream JsonStream(object value) => new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(value, TestPackages.FixtureJson));

    private SignedBundle MakeBundledWorkbench(ECDsa deskKey) => MakeApp("ai.longe.workbench", "工作台", "1.0.0", signer: deskKey);

    private SignedBundle MakeBundledGitHub(
        ECDsa key,
        string version = "1.0.0",
        string? clientId = null,
        string[]? scopes = null,
        string[]? paths = null,
        string[]? methods = null)
    {
        var cid = clientId ?? WellKnownAccountProviders.OfficialGitHubClientId;
        var sc = scopes ?? ["profile", "pull_requests:read", "issues:read"];
        var pa = paths ?? ["/repos/", "/graphql"];
        var me = methods ?? ["GET", "POST"];
        return MakeApp(
            WellKnownAccountProviders.OfficialGitHubPackageId,
            "GitHub",
            version,
            network: [new NetworkDestination("github-api", WellKnownAccountProviders.GitHubApiOrigin, pa, me)],
            accounts: [new AccountSlot("github", WellKnownAccountProviders.GitHubIssuer, cid, "github-api", WellKnownAccountProviders.GitHubApiOrigin, sc, pa, me)],
            signer: key);
    }

    private static BuiltinServices MakeBundledServices(
        string profileHome,
        ECDsa deskKey,
        SignedBundle deskBundle,
        ECDsa appKey,
        SignedBundle appBundle,
        params string[] earlierIdentities) =>
        new(
            profileHome,
            () => JsonStream(new
            {
                publicKey = deskKey.ExportSubjectPublicKeyInfo(),
                bundle = deskBundle,
                editor = "",
                editorSignature = Array.Empty<byte>()
            }),
            supplies:
            [
                new(
                    () => JsonStream(new { publicKey = appKey.ExportSubjectPublicKeyInfo(), bundle = appBundle }),
                    null,
                    () => JsonStream(earlierIdentities))
            ]);

    private static async Task<ApplicationCenter> StartBundledGitHubCenterAsync(
        string profileHome,
        HostRuntime runtime,
        BuiltinServices services,
        FakeVault vault,
        FakeGitHubServer mock,
        Action<string, string>? onAccountStateChanged = null)
    {
        mock.OverrideVerificationUri = "https://github.com/login/device";
        var center = new ApplicationCenter(profileHome, runtime, services)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountBrowserLauncher = new RecordingBrowser(),
            DevOriginMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WellKnownAccountProviders.GitHubIssuer] = mock.Origin,
                [WellKnownAccountProviders.GitHubApiOrigin] = mock.Origin
            },
            AccountDeviceFlowPollIntervalOverride = TimeSpan.FromMilliseconds(15),
            OnAccountStateChanged = onAccountStateChanged
        };
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));
        return center;
    }

    private static AccountLedgerRecord ReadLedgerFromDisk(string profileHome) =>
        DevelopmentProfile.Load<AccountLedgerRecord>(profileHome, AccountLedgerRecord.File, 2 * 1024 * 1024);

    [Fact]
    public async Task A94_BundledGitHubKeyRotation_CarriesOverActiveAndDormantConsentsAndPrunesStale()
    {
        await using var mock = await FakeGitHubServer.StartAsync();
        var vault = new FakeVault();
        using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ghKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ghKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var deskBundle = MakeBundledWorkbench(deskKey);
        var ghBundle1 = MakeBundledGitHub(ghKey1);
        var ghBundle2 = MakeBundledGitHub(ghKey2);
        var ghId1 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey1);
        var ghId2 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey2);
        var ghAppKey1 = KeyOf(ghId1);
        var ghAppKey2 = KeyOf(ghId2);

        // Edition 1: install workbench + bundled GitHub (key1), sign in Account A (octocat) then Account B (hubot).
        var services1 = MakeBundledServices(home, deskKey, deskBundle, ghKey1, ghBundle1);
        await using (var rt1 = new HostRuntime())
        {
            await rt1.StartAsync();
            await using var center1 = await StartBundledGitHubCenterAsync(home, rt1, services1, vault, mock);
            await InstallAsync(center1, deskBundle);
            var (k1, lease1) = await InstallAndOpenAsync(center1, ghBundle1);
            Assert.Equal(ghAppKey1, k1);

            // Account A
            mock.UserId = 101;
            mock.UserLogin = "octocat";
            mock.ActiveAccessToken = "ghu_acct_a_1";
            mock.EnqueueDevicePoll(200, """{"access_token":"ghu_acct_a_1","refresh_token":"ghr_acct_a","expires_in":28800,"token_type":"bearer"}""");
            var startA = await center1.StartAccountConnectAsync(new AccountTargetRequest(k1, "github"));
            Assert.Equal("completed", (await center1.WaitAccountLoginAsync(startA.LoginId!, TimeSpan.FromSeconds(10))).Phase);

            // Account B (becomes active; Account A becomes dormant)
            mock.UserId = 202;
            mock.UserLogin = "hubot";
            mock.ActiveAccessToken = "ghu_acct_b_1";
            mock.EnqueueDevicePoll(200, """{"access_token":"ghu_acct_b_1","refresh_token":"ghr_acct_b","expires_in":28800,"token_type":"bearer"}""");
            var startB = await center1.StartAccountConnectAsync(new AccountTargetRequest(k1, "github", ChooseAccount: true));
            Assert.Equal("completed", (await center1.WaitAccountLoginAsync(startB.LoginId!, TimeSpan.FromSeconds(10))).Phase);

            var statusBefore = center1.QueryAppAccountStatus(new AccountStatusRequest(k1, lease1.Generation, lease1.Token, "github"));
            Assert.True(statusBefore.Available);
            Assert.Equal("@hubot", statusBefore.DisplayName);
        }

        // Edition 2 (longe update): bundled GitHub rotated to key2 with ghId1 retired.
        var services2 = MakeBundledServices(home, deskKey, deskBundle, ghKey2, ghBundle2, ghId1);
        var stateChangedEvents = new List<(string Issuer, string ClientId)>();
        await using (var rt2 = new HostRuntime())
        {
            await rt2.StartAsync();
            await using var center2 = await StartBundledGitHubCenterAsync(home, rt2, services2, vault, mock,
                (iss, cid) => stateChangedEvents.Add((iss, cid)));

            // R-44 auto-install is scheduled for ghKey2, and StartAsync MUST NOT prematurely prune ghKey1's consents!
            var bundledView = Assert.Single(center2.State().Bundled, b => b.Key == ghAppKey2);
            Assert.True(bundledView.Prepare);
            Assert.Equal(2, ReadLedgerFromDisk(home).Consents.Count(c => c.AppKey == ghAppKey1));

            // R-44 installs ghKey2; R-45 immediately carries over consents for BOTH active & dormant accounts and prunes ghKey1.
            var (k2, lease2) = await InstallAndOpenAsync(center2, ghBundle2);
            Assert.Equal(ghAppKey2, k2);
            Assert.Contains((WellKnownAccountProviders.GitHubIssuer, WellKnownAccountProviders.OfficialGitHubClientId), stateChangedEvents);

            // Active account (@hubot) is immediately available without re-login or re-consent!
            var statusAfter = center2.QueryAppAccountStatus(new AccountStatusRequest(k2, lease2.Generation, lease2.Token, "github"));
            Assert.True(statusAfter.Available);
            Assert.Equal("@hubot", statusAfter.DisplayName);
            Assert.Contains("pull_requests:read", statusAfter.Scopes);

            // Settings view reports Consented=true and both saved accounts intact.
            var accounts = center2.AccountsState();
            var group = Assert.Single(accounts.Groups, g => g.Issuer == WellKnownAccountProviders.GitHubIssuer);
            Assert.True(group.SignedIn);
            Assert.Equal("@hubot", group.DisplayName);
            Assert.Equal(2, group.SavedAccounts.Length);
            var appGrant = Assert.Single(group.Apps, a => a.AppKey == k2);
            Assert.True(appGrant.Consented);

            // Outbound GitHub API request succeeds transparently by refreshing hubot's master credential.
            mock.ActiveAccessToken = "ghu_acct_b_2";
            mock.EnqueueRefresh(200, """{"access_token":"ghu_acct_b_2","refresh_token":"ghr_acct_b_2","expires_in":28800,"token_type":"bearer"}""");
            var resB = await center2.ProxyNetworkRequestAsync(new AppNetworkRequest(
                k2, lease2.Generation, lease2.Token, "github-api", "/repos/x/y", Method: "GET", Account: "github"), CancellationToken.None);
            Assert.Equal(200, resB.Status);

            // On-disk ledger has zero leftover retired ghAppKey1 consents and exactly 2 consents on ghAppKey2.
            var diskLedger = ReadLedgerFromDisk(home);
            Assert.DoesNotContain(diskLedger.Consents, c => c.AppKey == ghAppKey1);
            Assert.Equal(2, diskLedger.Consents.Count(c => c.AppKey == ghAppKey2));

            // Switching to dormant Account A (@octocat) ALSO retains consent under ghAppKey2!
            var dormantA = Assert.Single(group.SavedAccounts, a => a.DisplayName == "@octocat");
            mock.ActiveAccessToken = "ghu_acct_a_2";
            mock.EnqueueRefresh(200, """{"access_token":"ghu_acct_a_2","refresh_token":"ghr_acct_a_2","expires_in":28800,"token_type":"bearer"}""");
            var switchRes = await center2.StartAccountConnectAsync(new AccountTargetRequest(k2, "github", SavedAccountId: dormantA.Id));
            Assert.Equal("completed", switchRes.Phase);

            var statusA = center2.QueryAppAccountStatus(new AccountStatusRequest(k2, lease2.Generation, lease2.Token, "github"));
            Assert.True(statusA.Available);
            Assert.Equal("@octocat", statusA.DisplayName);

            // Revoking ghAppKey2 removes consent permanently — restarting must NEVER resurrect ghAppKey1's pruned consent.
            center2.RevokeAppAccount(new AccountTargetRequest(k2, "github"));
            Assert.False(center2.QueryAppAccountStatus(new AccountStatusRequest(k2, lease2.Generation, lease2.Token, "github")).Available);
        }

        // Restart Edition 2 after revoke: consent remains revoked.
        await using (var rt3 = new HostRuntime())
        {
            await rt3.StartAsync();
            await using var center3 = await StartBundledGitHubCenterAsync(home, rt3, services2, vault, mock);
            var lease3 = await center3.OpenAsync(ghAppKey2);
            Assert.False(center3.QueryAppAccountStatus(new AccountStatusRequest(ghAppKey2, lease3.Generation, lease3.Token, "github")).Available);
        }
    }

    [Theory]
    [InlineData("narrowed", true)]
    [InlineData("widened_scope", false)]
    [InlineData("widened_path", false)]
    [InlineData("widened_method", false)]
    [InlineData("changed_client_id", false)]
    public async Task A94_BundledGitHubKeyRotation_ZeroWideningGuard(string mode, bool shouldCarryOver)
    {
        var profile = Path.Combine(Path.GetTempPath(), "longe-gh-r45-widen-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(profile);
        File.WriteAllBytes(Path.Combine(profile, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        try
        {
            await using var mock = await FakeGitHubServer.StartAsync();
            var vault = new FakeVault();
            using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var deskBundle = MakeBundledWorkbench(deskKey);
            var ghBundle1 = MakeBundledGitHub(ghKey1,
                scopes: ["profile", "pull_requests:read", "issues:read"],
                paths: ["/repos/", "/graphql"],
                methods: ["GET"]);
            var ghBundle2 = mode switch
            {
                "narrowed" => MakeBundledGitHub(ghKey2, scopes: ["profile", "pull_requests:read"], paths: ["/repos/"], methods: ["GET"]),
                "widened_scope" => MakeBundledGitHub(ghKey2, scopes: ["profile", "pull_requests:read", "issues:write"], paths: ["/repos/", "/graphql"], methods: ["GET"]),
                "widened_path" => MakeBundledGitHub(ghKey2, scopes: ["profile", "pull_requests:read"], paths: ["/repos/", "/search/"], methods: ["GET"]),
                "widened_method" => MakeBundledGitHub(ghKey2, scopes: ["profile", "pull_requests:read"], paths: ["/repos/"], methods: ["GET", "POST"]),
                _ => MakeBundledGitHub(ghKey2, clientId: "Iv23liOtherClientId", scopes: ["profile", "pull_requests:read"], paths: ["/repos/"], methods: ["GET"])
            };
            var ghId1 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey1);
            var ghAppKey1 = KeyOf(ghId1);
            var ghAppKey2 = KeyOf(WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey2));

            await using (var rt1 = new HostRuntime())
            {
                await rt1.StartAsync();
                await using var c1 = await StartBundledGitHubCenterAsync(profile, rt1, MakeBundledServices(profile, deskKey, deskBundle, ghKey1, ghBundle1), vault, mock);
                await InstallAsync(c1, deskBundle);
                var k1 = await InstallAsync(c1, ghBundle1);
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_w_1","refresh_token":"ghr_w_1","expires_in":28800,"token_type":"bearer"}""");
                var s1 = await c1.StartAccountConnectAsync(new AccountTargetRequest(k1, "github"));
                Assert.Equal("completed", (await c1.WaitAccountLoginAsync(s1.LoginId!, TimeSpan.FromSeconds(10))).Phase);
            }

            await using (var rt2 = new HostRuntime())
            {
                await rt2.StartAsync();
                await using var c2 = await StartBundledGitHubCenterAsync(profile, rt2, MakeBundledServices(profile, deskKey, deskBundle, ghKey2, ghBundle2, ghId1), vault, mock);
                var (k2, lease2) = await InstallAndOpenAsync(c2, ghBundle2);
                Assert.Equal(ghAppKey2, k2);

                var status = c2.QueryAppAccountStatus(new AccountStatusRequest(k2, lease2.Generation, lease2.Token, "github"));
                Assert.Equal(shouldCarryOver, status.Available);
                if (shouldCarryOver)
                {
                    Assert.Equal(["profile", "pull_requests:read"], status.Scopes);
                }

                // Stale retired consent is always pruned once ghAppKey2 is active.
                var disk = ReadLedgerFromDisk(profile);
                Assert.DoesNotContain(disk.Consents, c => c.AppKey == ghAppKey1);
                Assert.Equal(shouldCarryOver ? 1 : 0, disk.Consents.Count(c => c.AppKey == ghAppKey2));
            }
        }
        finally
        {
            if (Directory.Exists(profile)) Directory.Delete(profile, true);
        }
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("disabled")]
    [InlineData("uninstalled")]
    public async Task A94_BundledGitHubKeyRotation_StoppedOrRevokedPredecessorNeverCarriesOver(string action)
    {
        var profile = Path.Combine(Path.GetTempPath(), "longe-gh-r45-stop-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(profile);
        File.WriteAllBytes(Path.Combine(profile, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        try
        {
            await using var mock = await FakeGitHubServer.StartAsync();
            var vault = new FakeVault();
            using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var deskBundle = MakeBundledWorkbench(deskKey);
            var ghBundle1 = MakeBundledGitHub(ghKey1);
            var ghBundle2 = MakeBundledGitHub(ghKey2);
            var ghId1 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey1);
            var ghAppKey1 = KeyOf(ghId1);
            var ghAppKey2 = KeyOf(WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey2));

            await using (var rt1 = new HostRuntime())
            {
                await rt1.StartAsync();
                await using var c1 = await StartBundledGitHubCenterAsync(profile, rt1, MakeBundledServices(profile, deskKey, deskBundle, ghKey1, ghBundle1), vault, mock);
                await InstallAsync(c1, deskBundle);
                var k1 = await InstallAsync(c1, ghBundle1);
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_s_1","refresh_token":"ghr_s_1","expires_in":28800,"token_type":"bearer"}""");
                var s1 = await c1.StartAccountConnectAsync(new AccountTargetRequest(k1, "github"));
                Assert.Equal("completed", (await c1.WaitAccountLoginAsync(s1.LoginId!, TimeSpan.FromSeconds(10))).Phase);

                if (action == "revoked")
                {
                    c1.RevokeAppAccount(new AccountTargetRequest(k1, "github"));
                }
                else
                {
                    var app = c1.State().Applications.Single(a => a.Key == k1);
                    var target = action == "disabled" ? "disable" : "uninstall";
                    var offer = app.Installation.Actions.Single(a => a.Allowed && a.Action == target);
                    var rec = await c1.ApplyAsync(new Decision(k1,
                        new Command(Guid.NewGuid().ToString("N"), target, app.Installation.Revision!.Value, app.Installation.Generation!.Value, offer.Digest)));
                    Assert.Equal("applied", rec.Phase);
                }
            }

            await using (var rt2 = new HostRuntime())
            {
                await rt2.StartAsync();
                await using var c2 = await StartBundledGitHubCenterAsync(profile, rt2, MakeBundledServices(profile, deskKey, deskBundle, ghKey2, ghBundle2, ghId1), vault, mock);

                if (action is "disabled" or "uninstalled")
                    Assert.False(Assert.Single(c2.State().Bundled, b => b.Key == ghAppKey2).Prepare);

                // Even after the owner manually installs ghBundle2, consent MUST NOT carry over.
                var (k2, lease2) = await InstallAndOpenAsync(c2, ghBundle2);
                Assert.False(c2.QueryAppAccountStatus(new AccountStatusRequest(k2, lease2.Generation, lease2.Token, "github")).Available);
                Assert.DoesNotContain(ReadLedgerFromDisk(profile).Consents, c => c.AppKey == ghAppKey1 || c.AppKey == ghAppKey2);
            }
        }
        finally
        {
            if (Directory.Exists(profile)) Directory.Delete(profile, true);
        }
    }

    [Fact]
    public async Task A94_BundledKeyRotation_FileInstalledSamePackageNeverCarriesOver_AndStartupHealsPreExistingUpgrade()
    {
        var profile = Path.Combine(Path.GetTempPath(), "longe-gh-r45-heal-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(profile);
        File.WriteAllBytes(Path.Combine(profile, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        try
        {
            await using var mock = await FakeGitHubServer.StartAsync();
            var vault = new FakeVault();
            using var deskKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var ghKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var deskBundle = MakeBundledWorkbench(deskKey);
            var ghBundle1 = MakeBundledGitHub(ghKey1);
            var ghBundle2 = MakeBundledGitHub(ghKey2);
            var ghId1 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey1);
            var ghId2 = WellKnownAccountProviders.OfficialGitHubPackageId + "@" + FingerprintOf(ghKey2);
            var ghAppKey1 = KeyOf(ghId1);
            var ghAppKey2 = KeyOf(ghId2);

            // Part 1: Startup self-healing & stale consent pruning (simulating a profile upgraded BEFORE this fix).
            await using (var rt1 = new HostRuntime())
            {
                await rt1.StartAsync();
                await using var c1 = await StartBundledGitHubCenterAsync(profile, rt1, MakeBundledServices(profile, deskKey, deskBundle, ghKey1, ghBundle1), vault, mock);
                await InstallAsync(c1, deskBundle);
                var k1 = await InstallAsync(c1, ghBundle1);
                mock.EnqueueDevicePoll(200, """{"access_token":"ghu_h_1","refresh_token":"ghr_h_1","expires_in":28800,"token_type":"bearer"}""");
                var s1 = await c1.StartAccountConnectAsync(new AccountTargetRequest(k1, "github"));
                Assert.Equal("completed", (await c1.WaitAccountLoginAsync(s1.LoginId!, TimeSpan.FromSeconds(10))).Phase);
            }

            // Simulate pre-fix upgrade state: ghBundle2 installed while ghBundle1's consent was never migrated on disk.
            var ledgerBeforeFix = ReadLedgerFromDisk(profile);
            await using (var rtMid = new HostRuntime())
            {
                await rtMid.StartAsync();
                await using var cMid = await StartBundledGitHubCenterAsync(profile, rtMid, MakeBundledServices(profile, deskKey, deskBundle, ghKey2, ghBundle2, ghId1), vault, mock);
                await InstallAsync(cMid, ghBundle2);
            }
            // Restore the pre-fix ledger (only ghAppKey1 consent present, ghAppKey2 missing consent) and restart Host.
            DevelopmentProfile.Store(profile, AccountLedgerRecord.File, ledgerBeforeFix);

            await using (var rtHeal = new HostRuntime())
            {
                await rtHeal.StartAsync();
                await using var cHeal = await StartBundledGitHubCenterAsync(profile, rtHeal, MakeBundledServices(profile, deskKey, deskBundle, ghKey2, ghBundle2, ghId1), vault, mock);
                var lease2 = await cHeal.OpenAsync(ghAppKey2);
                Assert.True(cHeal.QueryAppAccountStatus(new AccountStatusRequest(ghAppKey2, lease2.Generation, lease2.Token, "github")).Available);
                var healed = ReadLedgerFromDisk(profile);
                Assert.DoesNotContain(healed.Consents, c => c.AppKey == ghAppKey1);
                Assert.Single(healed.Consents, c => c.AppKey == ghAppKey2);
            }

            // Part 2: Pre-fix state where user ALREADY manually re-consented ghAppKey2 AND stale ghAppKey1 consent remained on disk.
            var currentLedger = ReadLedgerFromDisk(profile);
            var existingGrant2 = Assert.Single(currentLedger.Consents, c => c.AppKey == ghAppKey2);
            var staleGrant1 = Assert.Single(ledgerBeforeFix.Consents, c => c.AppKey == ghAppKey1);
            DevelopmentProfile.Store(profile, AccountLedgerRecord.File,
                currentLedger with { Consents = [staleGrant1, existingGrant2] });

            await using (var rtPrune = new HostRuntime())
            {
                await rtPrune.StartAsync();
                await using var cPrune = await StartBundledGitHubCenterAsync(profile, rtPrune, MakeBundledServices(profile, deskKey, deskBundle, ghKey2, ghBundle2, ghId1), vault, mock);
                var pruned = ReadLedgerFromDisk(profile);
                Assert.DoesNotContain(pruned.Consents, c => c.AppKey == ghAppKey1);
                var kept = Assert.Single(pruned.Consents, c => c.AppKey == ghAppKey2);
                Assert.Equal(existingGrant2.GrantedAt, kept.GrantedAt);
            }

            // Part 3: File-installed (Signer.Local) package sharing the exact same packageId as a retired bundled app NEVER carries over consent.
            var localProfile = Path.Combine(Path.GetTempPath(), "longe-r45-local-" + Guid.NewGuid().ToString("N"));
            DevelopmentProfile.InitializeHost(localProfile);
            File.WriteAllBytes(Path.Combine(localProfile, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
            try
            {
                using var svcKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using var svcKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var net = new[] { new NetworkDestination("api", "https://api.example.com", ["/v1/"], ["GET"]) };
                var acc = new[] { new AccountSlot("main", "https://id.example.com", "cid-demo", "api", "https://api.example.com", ["profile"], ["/v1/"], ["GET"]) };
                var bundledV1 = MakeApp("ai.longe.demo.acct", "演示", "1.0.0", net, acc, svcKey1);
                var bundledV2 = MakeApp("ai.longe.demo.acct", "演示", "1.0.0", net, acc, svcKey2);
                var localSpoof = MakeApp("ai.longe.demo.acct", "演示", "1.0.0", net, acc, author);
                var id1 = "ai.longe.demo.acct@" + FingerprintOf(svcKey1);
                var appKey1 = KeyOf(id1);

                // Install bundledV1 and seed an active master + consent for bundledV1 in app-accounts.json & vault.
                var localVault = new FakeVault();
                await using (var rt = new HostRuntime())
                {
                    await rt.StartAsync();
                    await using var c = new ApplicationCenter(localProfile, rt, MakeBundledServices(localProfile, deskKey, deskBundle, svcKey1, bundledV1))
                    {
                        AccountSecretEntryFactory = localVault.Open
                    };
                    await c.StartAsync();
                    await InstallAsync(c, deskBundle);
                    await InstallAsync(c, bundledV1);

                    var credId = Guid.NewGuid().ToString("N");
                    new ChunkedAccountSecretStore(localVault.Open).Save(
                        new AccountTriple(c.ProfileId, "https://id.example.com", "cid-demo", credId), "rt_secret_001");
                    DevelopmentProfile.Store(localProfile, AccountLedgerRecord.File, new AccountLedgerRecord(
                        1, 1,
                        [new PersistedAccountMaster("https://id.example.com", "cid-demo", "u1", "Alice", ["https://api.example.com"], ["profile"], "2027-01-01T00:00:00.0000000+00:00", credId)],
                        [new PersistedAccountConsent(appKey1, id1, FingerprintOf(svcKey1), "main", "https://id.example.com", "cid-demo", "api", "https://api.example.com", ["profile"], ["/v1/"], ["GET"], "2027-01-01T00:00:00.0000000+00:00", credId)]));
                }

                // Rotate bundled key to svcKey2 (id1 retired), but install the LOCAL file-signed package (author) instead.
                await using (var rt = new HostRuntime())
                {
                    await rt.StartAsync();
                    await using var c = new ApplicationCenter(localProfile, rt, MakeBundledServices(localProfile, deskKey, deskBundle, svcKey2, bundledV2, id1))
                    {
                        AccountSecretEntryFactory = localVault.Open
                    };
                    await c.StartAsync();
                    var (localKey, localLease) = await InstallAndOpenAsync(c, localSpoof);
                    Assert.False(c.QueryAppAccountStatus(new AccountStatusRequest(localKey, localLease.Generation, localLease.Token, "main")).Available);
                    Assert.DoesNotContain(ReadLedgerFromDisk(localProfile).Consents, x => x.AppKey == localKey);
                }
            }
            finally
            {
                if (Directory.Exists(localProfile)) Directory.Delete(localProfile, true);
            }
        }
        finally
        {
            if (Directory.Exists(profile)) Directory.Delete(profile, true);
        }
    }

    // ---- Test fixtures ----

    private sealed class RecordingBrowser : ISystemBrowserLauncher
    {
        public List<Uri> Launched { get; } = [];
        public Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
        {
            Launched.Add(authorizeUri);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVault
    {
        private readonly ConcurrentDictionary<string, byte[]> store = new(StringComparer.Ordinal);
        public bool FailNextSave { get; set; }

        public IAccountSecretEntry Open(string name) => new Entry(this, name);
        public byte[][] NonEmptyValues() => store.Values.Where(v => v.Length > 0).ToArray();

        private sealed class Entry(FakeVault owner, string name) : IAccountSecretEntry
        {
            public bool Available => true;
            public void Save(byte[] value)
            {
                if (owner.FailNextSave)
                {
                    owner.FailNextSave = false;
                    throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
                }
                owner.store[name] = value.ToArray();
            }
            public byte[]? TryResolve() => owner.store.TryGetValue(name, out var v) ? v.ToArray() : null;
            public void Clear() => owner.store.TryRemove(name, out _);
        }
    }

    private sealed class FakeGitHubServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        public string Origin { get; }
        public string? OverrideVerificationUri { get; set; }
        public long? UserId { get; set; } = 17485381;
        public string UserLogin { get; set; } = "octocat";
        public string ActiveAccessToken { get; set; } = "ghu_live_001";
        public TimeSpan RefreshDelay { get; set; } = TimeSpan.Zero;
        public string InstallationsPayload { get; set; } = """{"total_count":1,"installations":[{"id":99,"account":{"login":"xnoetic","type":"Organization"},"repository_selection":"selected","html_url":"https://github.com/settings/installations/99"}]}""";
        public string? InstallationsSso403 { get; set; }
        public bool ForceUnsolicited304 { get; set; }
        public bool EchoTokenIn304Header { get; set; }
        public int GraphQlCalls;
        public int RestCalls;
        public string LastGraphQlBody { get; private set; } = "";
        public string? LastUserAgent { get; private set; }
        public string? LastAccept { get; private set; }
        public string? LastApiVersion { get; private set; }
        public List<Dictionary<string, string>> DeviceAuthForms { get; } = [];
        public List<Dictionary<string, string>> RefreshForms { get; } = [];
        private readonly ConcurrentQueue<(int Status, string Body)> devicePolls = new();
        private readonly ConcurrentQueue<(int Status, string Body)> refreshReplies = new();

        private FakeGitHubServer(WebApplication app, string origin)
        {
            this.app = app;
            Origin = origin;
        }

        public void EnqueueDevicePoll(int status, string body) => devicePolls.Enqueue((status, body));
        public void EnqueueRefresh(int status, string body) => refreshReplies.Enqueue((status, body));

        public static async Task<FakeGitHubServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeGitHubServer? server = null;

            app.MapPost("/login/device/code", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync();
                server!.DeviceAuthForms.Add(form.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal));
                var verifyUri = server.OverrideVerificationUri ?? (server.Origin + "/login/device");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    device_code = "dc_secret_device_code_999",
                    user_code = "WDJB-MJHT",
                    verification_uri = verifyUri,
                    expires_in = 900,
                    interval = 5
                }));
            });

            app.MapPost("/login/oauth/access_token", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync();
                var dict = form.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
                var grant = dict.GetValueOrDefault("grant_type");
                if (grant == "refresh_token")
                {
                    if (server!.RefreshDelay > TimeSpan.Zero)
                        await Task.Delay(server.RefreshDelay);
                    server.RefreshForms.Add(dict);
                    if (server.refreshReplies.TryDequeue(out var rep))
                    {
                        ctx.Response.StatusCode = rep.Status;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync(rep.Body);
                        return;
                    }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"error":"bad_refresh_token"}""");
                    return;
                }
                if (server!.devicePolls.TryDequeue(out var poll))
                {
                    ctx.Response.StatusCode = poll.Status;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(poll.Body);
                    return;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"error":"authorization_pending"}""");
            });

            app.MapGet("/user", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "application/json";
                if (server!.UserId is { } id)
                    await ctx.Response.WriteAsync($"{{\"id\":{id},\"login\":\"{server.UserLogin}\"}}");
                else
                    await ctx.Response.WriteAsync($"{{\"login\":\"{server.UserLogin}\"}}");
            });

            app.MapGet("/user/installations", async (HttpContext ctx) =>
            {
                if (!string.IsNullOrEmpty(server!.InstallationsSso403))
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.Headers["X-GitHub-SSO"] = server.InstallationsSso403;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"message":"Resource protected by organization SAML enforcement."}""");
                    return;
                }
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(server.InstallationsPayload);
            });

            app.MapPost("/graphql", async (HttpContext ctx) =>
            {
                Interlocked.Increment(ref server!.GraphQlCalls);
                server.LastUserAgent = ctx.Request.Headers.UserAgent.ToString();
                server.LastAccept = ctx.Request.Headers.Accept.ToString();
                server.LastApiVersion = ctx.Request.Headers["X-GitHub-Api-Version"].ToString();
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                server.LastGraphQlBody = await reader.ReadToEndAsync();
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"data":{"viewer":{"login":"octocat"}}}""");
            });

            app.MapGet("/repos/{owner}/{repo}", async (HttpContext ctx) =>
            {
                Interlocked.Increment(ref server!.RestCalls);
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (auth != "Bearer " + server.ActiveAccessToken)
                {
                    ctx.Response.StatusCode = 401;
                    return;
                }
                var inm = ctx.Request.Headers.IfNoneMatch.ToString();
                ctx.Response.Headers["ETag"] = "\"etag-v1\"";
                ctx.Response.Headers["Link"] = "<https://api.github.com/repos/x/y?page=2>; rel=\"next\"";
                ctx.Response.Headers["X-RateLimit-Limit"] = "5000";
                ctx.Response.Headers["X-RateLimit-Remaining"] = "4999";
                ctx.Response.Headers["X-RateLimit-Reset"] = "1700000000";
                ctx.Response.Headers["X-RateLimit-Used"] = "1";
                ctx.Response.Headers["X-RateLimit-Resource"] = "core";
                ctx.Response.Headers["Set-Cookie"] = "gh_sess=must_be_stripped; HttpOnly";
                ctx.Response.Headers["X-Secret-Debug"] = "must_be_stripped";

                if (server.ForceUnsolicited304 || inm == "\"etag-v1\"")
                {
                    if (server.EchoTokenIn304Header)
                        ctx.Response.Headers["X-Request-Id"] = "leaked-" + server.ActiveAccessToken;
                    ctx.Response.StatusCode = 304;
                    return;
                }

                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"full_name":"x/y","private":false}""");
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            server = new FakeGitHubServer(app, addr.TrimEnd('/'));
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
