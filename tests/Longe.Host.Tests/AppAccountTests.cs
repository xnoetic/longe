using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Longe.Terminal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Longe.Host.Tests;

// M15 #331 (R-82..R-86, D-118, D-119, A-129..A-140).
// Full end-to-end verification of remote account slots: manifest admission & omitted issuer/audience,
// decoupled (profile, issuer, clientId) master refresh tokens, 4,096 B chunked vault ceiling,
// audience-isolated in-memory access tokens, Kestrel IPv4/IPv6 ephemeral loopback OAuth callback,
// PKCE S256 & state validation, single-flight refresh rotation, passwordless incremental consent,
// invalid_target / invalid_scope / invalid_grant / network error routing, token echo refusal,
// minimal unconsented status hiding, single-app revoke / key rotation / sign-out / uninstall cleanup,
// upgrade changing clientId, and HTTP route authorization boundaries.
//
// route: GET /api/accounts
// route: POST /api/accounts/consent-preview
// route: POST /api/accounts/connect
// route: GET /api/accounts/login/{loginId}
// route: POST /api/accounts/login/{loginId}/cancel
// route: POST /api/accounts/revoke-app
// route: POST /api/accounts/sign-out
// route: POST /api/accounts/status
public sealed class AppAccountTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-acc-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public AppAccountTests()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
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
        AccountSlot[]? accounts = null,
        ECDsa? signer = null)
    {
        var manifest = new ApplicationManifest(
            "test." + id, id, version, "bundle", id + ".html", ">=1.0.0 <2.0.0",
            ["data.read"], Network: network, Accounts: accounts);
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

    private static async Task<string> InstallOrUpgradeAsync(
        ApplicationCenter center, SignedBundle pkg, bool confirmNetwork = false, bool confirmAccount = false)
    {
        var preview = center.Inspect(pkg);
        var decision = new Decision(
            preview.Key,
            new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest),
            pkg, preview.Seal,
            NetworkWideningDigest: confirmNetwork ? preview.NetworkWidened?.Digest : null,
            AccountWideningDigest: confirmAccount ? preview.AccountsWidened?.Digest : null);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task UninstallAsync(ApplicationCenter center, string key)
    {
        var app = center.State().Applications.Single(a => a.Key == key);
        var offer = app.Installation.Actions.Single(a => a.Allowed && a.Action == "uninstall");
        var decision = new Decision(
            key,
            new Command(Guid.NewGuid().ToString("N"), "uninstall", app.Installation.Revision!.Value, app.Installation.Generation!.Value, offer.Digest));
        var receipt = await center.ApplyAsync(decision);
        Assert.Equal("applied", receipt.Phase);
    }

    private ApplicationCenter CreateCenter(
        HostRuntime runtime,
        InMemoryAccountSecretVault vault,
        ISystemBrowserLauncher? browser = null,
        IOAuthLoopbackListener? listener = null,
        TimeSpan? loginTimeout = null) =>
        new(home, runtime)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountLoopbackListener = listener ?? new KestrelOAuthLoopbackListener(),
            AccountBrowserLauncher = browser ?? new AutoApprovingBrowserLauncher(),
            AccountLoginTimeout = loginTimeout ?? TimeSpan.FromSeconds(15)
        };

    private static async Task CompleteConnectAsync(ApplicationCenter center, string appKey, string slotId = "main")
    {
        var start = await center.StartAccountConnectAsync(new AccountTargetRequest(appKey, slotId));
        if (start.Phase == "pending")
        {
            Assert.NotNull(start.LoginId);
            var done = await center.WaitAccountLoginAsync(start.LoginId!, TimeSpan.FromSeconds(10));
            Assert.Equal("completed", done.Phase);
        }
        else
        {
            Assert.Equal("completed", start.Phase);
        }
    }

    [Fact]
    public async Task A129_Admission_ManifestAccountValidationAndOmittedIssuerDefault()
    {
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        var dest = new NetworkDestination("svc", "https://svc.example", ["/open/v1/"], ["GET"]);

        // Missing/blank/whitespace/too-long/non-ASCII clientId -> BAD_PACKAGE.
        foreach (var badCid in new[] { "", "   ", "bad client", "a\tb", "中文id", new string('c', 129) })
        {
            var pkg = MakeApp("badcid", network: [dest],
                accounts: [new("main", "https://id.example.com", badCid, "svc", null, ["books:read"], ["/open/v1/"], ["GET"])]);
            Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() => center.Inspect(pkg)).Code);
        }

        // Unknown destination, mismatched audience, empty scopes, path/method outside destination, dup slot id.
        var badCases = new[]
        {
            new AccountSlot("main", "https://id.example.com", "cid", "missing", "https://svc.example", ["books:read"], ["/open/v1/"], ["GET"]),
            new AccountSlot("main", "https://id.example.com", "cid", "svc", "https://other.example", ["books:read"], ["/open/v1/"], ["GET"]),
            new AccountSlot("main", "https://id.example.com", "cid", "svc", null, [], ["/open/v1/"], ["GET"]),
            new AccountSlot("main", "https://id.example.com", "cid", "svc", null, ["books:read"], ["/open/v2/"], ["GET"]),
            new AccountSlot("main", "https://id.example.com", "cid", "svc", null, ["books:read"], ["/open/v1/"], ["POST"]),
            new AccountSlot("main", "http://id.example.com", "cid", "svc", null, ["books:read"], ["/open/v1/"], ["GET"]),
        };
        foreach (var bad in badCases)
        {
            var pkg = MakeApp("badslot", network: [dest], accounts: [bad]);
            Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() => center.Inspect(pkg)).Code);
        }

        // Duplicate slot IDs rejected.
        var dupSlot = new AccountSlot("main", "https://id.example.com", "cid", "svc", null, ["books:read"], ["/open/v1/"], ["GET"]);
        Assert.Equal("BAD_PACKAGE", Assert.Throws<HostError>(() =>
            center.Inspect(MakeApp("dupslot", network: [dest], accounts: [dupSlot, dupSlot]))).Code);

        // Omitted issuer & omitted audience default to destination.origin (single-site compatibility, criterion #5).
        var singleSite = MakeApp("single", network: [dest],
            accounts: [new("main", null, "single-client", "svc", null, ["books:read"], ["/open/v1/"], ["GET"])]);
        var preview = center.Inspect(singleSite);
        var key = await InstallOrUpgradeAsync(center, singleSite);
        var summary = center.State().Applications.Single(a => a.Key == key);
        Assert.NotNull(summary.Accounts);
        var norm = Assert.Single(summary.Accounts!);
        Assert.Equal("https://svc.example", norm.Issuer);
        Assert.Equal("https://svc.example", norm.Audience);
        Assert.Equal("single-client", norm.ClientId);

        // Unlisted loopback issuer rejected with NETWORK_LOOPBACK_NOT_ALLOWED.
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange("http://127.0.0.1:17490", true));
        var lbDest = new NetworkDestination("svc", "http://127.0.0.1:17490", ["/open/v1/"], ["GET"]);
        var unlistedIssuer = MakeApp("lbiss", network: [lbDest],
            accounts: [new("main", "http://127.0.0.1:17491", "cid", "svc", null, ["books:read"], ["/open/v1/"], ["GET"])]);
        var lbErr = Assert.Throws<HostError>(() => center.Inspect(unlistedIssuer));
        Assert.Equal("NETWORK_LOOPBACK_NOT_ALLOWED", lbErr.Code);
        Assert.Contains("http://127.0.0.1:17491", Assert.IsType<string[]>(lbErr.Detail));
    }

    private static AccountTriple CurrentKey(ApplicationCenter center, string issuer, string clientId)
    {
        var group = center.AccountsState().Groups.Single(g => g.Issuer == issuer && g.ClientId == clientId);
        var account = Assert.Single(group.SavedAccounts, item => item.Current);
        return new AccountTriple(center.ProfileId, issuer, clientId, account.Id == "legacy" ? null : account.Id);
    }

    // S-81, R-83..R-86. Two real callback exchanges, a saved switch, restart, and independent revocation.
    [Fact]
    public async Task Switch_UsesSeparateCredentialsAndConsents_AndNeverFallsBackAfterSignOut()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var service = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        var browser = new AutoApprovingBrowserLauncher();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var secrets = new ChunkedAccountSecretStore(vault.Open);
        string key;
        string other;
        AccountTriple alice;
        AccountTriple bob;
        await using (var center = CreateCenter(runtime, vault, browser))
        {
            await center.StartAsync();
            await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
            await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(service.Origin, true));
            async Task<string> Install(string name) => await InstallOrUpgradeAsync(center, MakeApp(name,
                network: [new("svc-a", service.Origin, ["/open/v1/"], ["GET"])],
                accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["profile", "books:read"], ["/open/v1/books/"], ["GET"])]));
            key = await Install("first");
            other = await Install("second");
            idp.Subject = "alice";
            await CompleteConnectAsync(center, key);
            await CompleteConnectAsync(center, other);
            alice = CurrentKey(center, idp.Origin, "client-a");
            var choose = new AccountTargetRequest(key, "main", ChooseAccount: true);
            Assert.False(center.AccountConsentPreview(choose).BorrowingExistingLogin);
            idp.Subject = "bob";
            var started = await center.StartAccountConnectAsync(choose);
            Assert.Equal("completed", (await center.WaitAccountLoginAsync(started.LoginId!, TimeSpan.FromSeconds(10))).Phase);
            Assert.Equal(2, browser.LaunchedUris.Count);
            Assert.Contains("prompt=select_account", browser.LaunchedUris[1].Query);
            bob = CurrentKey(center, idp.Origin, "client-a");
            Assert.NotEqual(alice, bob);
            Assert.True(secrets.TryResolve(alice, out var a));
            Assert.True(secrets.TryResolve(bob, out var b));
            Assert.NotEqual(a, b);
            var state = Assert.Single(center.AccountsState().Groups);
            Assert.Equal("bob", state.Subject);
            Assert.Equal(2, state.SavedAccounts.Length);
            Assert.False(state.Apps.Single(x => x.AppKey == other).Consented);
            Assert.True(state.Apps.Single(x => x.AppKey == key).Consented);
            var text = File.ReadAllText(Path.Combine(home, AccountLedgerRecord.File));
            Assert.DoesNotContain(a, text);
            Assert.DoesNotContain(b, text);
        }
        await using var again = CreateCenter(runtime, vault, browser);
        await again.StartAsync();
        Assert.Equal("bob", Assert.Single(again.AccountsState().Groups).Subject);
        var resume = new AccountTargetRequest(key, "main", SavedAccountId: alice.CredentialId);
        idp.SimulateTokenNetworkAbort = true;
        await Assert.ThrowsAsync<HostError>(() => again.StartAccountConnectAsync(resume));
        Assert.Equal("bob", Assert.Single(again.AccountsState().Groups).Subject);
        idp.SimulateTokenNetworkAbort = false;
        var restored = await again.StartAccountConnectAsync(resume);
        Assert.False(restored.BrowserOpened);
        Assert.Equal(2, browser.LaunchedUris.Count);
        var activated = Assert.Single(again.AccountsState().Groups);
        Assert.Equal("alice", activated.Subject);
        Assert.All(activated.Apps, app => Assert.True(app.Consented));
        var open = await again.OpenAsync(key);
        var hit = await again.ProxyNetworkRequestAsync(new AppNetworkRequest(key, open.Generation, open.Token, "svc-a",
            "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None);
        Assert.Equal(200, hit.Status);
        Assert.Equal("alice", idp.ValidateAccessToken(Assert.Single(service.Captured).RawBearerToken!)!.Subject);
        await again.SignOutAccountAsync(new AccountSignOutRequest(idp.Origin, "client-a"));
        var after = Assert.Single(again.AccountsState().Groups);
        Assert.False(after.SignedIn);
        Assert.Equal("bob", Assert.Single(after.SavedAccounts).Subject);
        Assert.False(secrets.TryResolve(alice, out _));
        Assert.True(secrets.TryResolve(bob, out _));
        await again.StartAccountConnectAsync(resume with { SavedAccountId = bob.CredentialId });
        Assert.Equal("bob", Assert.Single(again.AccountsState().Groups).Subject);
        Assert.False(Assert.Single(again.AccountsState().Groups).Apps.Single(a => a.AppKey == other).Consented);
        await UninstallAsync(again, key);
        await UninstallAsync(again, other);
        Assert.False(secrets.TryResolve(bob, out _));
    }

    // S-81. A failed refresh of an inactive account must not replace the selected account.
    [Fact]
    public async Task Switch_ExpiredSavedLoginRemovesOnlyItsOwnCredentials()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var service = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(service.Origin, true));
        var key = await InstallOrUpgradeAsync(center, MakeApp("reader",
            network: [new("svc-a", service.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["profile"], ["/open/v1/books/"], ["GET"])]));
        await CompleteConnectAsync(center, key);
        var old = CurrentKey(center, idp.Origin, "client-a");
        idp.Subject = "current";
        var connect = await center.StartAccountConnectAsync(new(key, "main", ChooseAccount: true));
        Assert.Equal("completed", (await center.WaitAccountLoginAsync(connect.LoginId!, TimeSpan.FromSeconds(10))).Phase);
        idp.OverrideNextRefreshError = "invalid_grant";
        var err = await Assert.ThrowsAsync<HostError>(() => center.StartAccountConnectAsync(new(key, "main", SavedAccountId: old.CredentialId)));
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", err.Code);
        var group = Assert.Single(center.AccountsState().Groups);
        Assert.Equal("current", group.Subject);
        Assert.True(Assert.Single(group.SavedAccounts).Current);
        Assert.False(new ChunkedAccountSecretStore(vault.Open).TryResolve(old, out _));
    }

    [Fact]
    public async Task A130_SharedIssuerClientId_SameServiceAndCrossServiceAudienceIsolation()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        await using var svcB = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        var browser = new AutoApprovingBrowserLauncher();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault, browser);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcB.Origin, true));

        // Criterion #1 & #2: App 1 & App 2 share (issuer, client-a) on Service A; App 3 shares (issuer, client-a) on Service B.
        var app1Key = await InstallOrUpgradeAsync(center, MakeApp("app1",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["profile", "books:read"], ["/open/v1/books/"], ["GET"])]));
        var app2Key = await InstallOrUpgradeAsync(center, MakeApp("app2",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        var app3Key = await InstallOrUpgradeAsync(center, MakeApp("app3",
            network: [new("svc-b", svcB.Origin, ["/open/v1/"], ["POST"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-b", null, ["works:write"], ["/open/v1/works/"], ["POST"])]));

        // Single clientId on issuer -> ShowClientId MUST be false (D-119 #3).
        var beforeState = center.AccountsState();
        var group = Assert.Single(beforeState.Groups);
        Assert.False(group.ShowClientId);
        Assert.False(group.SignedIn);

        // App 1 fresh login opens system browser with PKCE S256 & resource=svcA.Origin.
        var preview1 = center.AccountConsentPreview(new AccountTargetRequest(app1Key, "main"));
        Assert.False(preview1.BorrowingExistingLogin);
        Assert.True(preview1.NeedsBrowserConsent);
        await CompleteConnectAsync(center, app1Key);
        Assert.Single(browser.LaunchedUris);
        Assert.Contains("code_challenge_method=S256", browser.LaunchedUris[0].Query);
        Assert.Contains("client_id=client-a", browser.LaunchedUris[0].Query);
        Assert.Contains("prompt=select_account", browser.LaunchedUris[0].Query);

        // App 2 on same (issuer, client-a) & Service A -> BorrowingExistingLogin=true, NeedsBrowserConsent=false (no browser!).
        var preview2 = center.AccountConsentPreview(new AccountTargetRequest(app2Key, "main"));
        Assert.True(preview2.BorrowingExistingLogin);
        Assert.False(preview2.NeedsBrowserConsent);
        Assert.Equal("Reader Demo", preview2.AccountDisplayName);
        var start2 = await center.StartAccountConnectAsync(new AccountTargetRequest(app2Key, "main"));
        Assert.Equal("completed", start2.Phase);
        Assert.True(start2.ReusedSession);
        Assert.False(start2.BrowserOpened);
        Assert.Single(browser.LaunchedUris);

        // App 3 on same (issuer, client-a) but Service B -> BorrowingExistingLogin=true, NeedsBrowserConsent=true (passwordless incremental consent!).
        var preview3 = center.AccountConsentPreview(new AccountTargetRequest(app3Key, "main"));
        Assert.True(preview3.BorrowingExistingLogin);
        Assert.True(preview3.NeedsBrowserConsent);
        Assert.Equal([svcB.Origin], preview3.MissingAudiences);
        await CompleteConnectAsync(center, app3Key);
        Assert.Equal(2, browser.LaunchedUris.Count);
        Assert.Contains("prompt=consent", browser.LaunchedUris[1].Query);

        // Execute calls: App 1 & App 2 hit Service A with aud==svcA.Origin; App 3 hits Service B with aud==svcB.Origin.
        var open1 = await center.OpenAsync(app1Key);
        var open2 = await center.OpenAsync(app2Key);
        var open3 = await center.OpenAsync(app3Key);

        var r1 = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(app1Key, open1.Generation, open1.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None);
        var r2 = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(app2Key, open2.Generation, open2.Token, "svc-a", "/open/v1/books/2", Method: "GET", Account: "main"), CancellationToken.None);
        var r3 = await center.ProxyNetworkRequestAsync(new AppNetworkRequest(app3Key, open3.Generation, open3.Token, "svc-b", "/open/v1/works/pub", Method: "POST", Body: "{\"ok\":1}", Account: "main"), CancellationToken.None);

        Assert.Equal(200, r1.Status);
        Assert.Equal(200, r2.Status);
        Assert.Equal(200, r3.Status);

        // Packet-level assertions: audience strictly isolated, master refresh token NEVER sent to business services!
        Assert.Equal(2, svcA.Captured.Count);
        Assert.All(svcA.Captured, cap =>
        {
            Assert.Equal(svcA.Origin, cap.TokenAud);
            Assert.Equal("client-a", cap.TokenClientId);
            Assert.False(idp.IsAnyRefreshToken(cap.RawBearerToken ?? ""));
        });
        var capB = Assert.Single(svcB.Captured);
        Assert.Equal(svcB.Origin, capB.TokenAud);
        Assert.Equal("client-a", capB.TokenClientId);
        Assert.False(idp.IsAnyRefreshToken(capB.RawBearerToken ?? ""));
        Assert.NotEqual(svcA.Captured[0].RawBearerToken, capB.RawBearerToken);
        Assert.Equal(0, svcA.AudienceMismatchCount);
        Assert.Equal(0, svcB.AudienceMismatchCount);
    }

    [Fact]
    public async Task A131_SameIssuerDifferentClientId_IsolatedMastersAndWrongClientIdRevokesChain()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        var browser = new AutoApprovingBrowserLauncher();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault, browser);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var appAKey = await InstallOrUpgradeAsync(center, MakeApp("clienta",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        var appBKey = await InstallOrUpgradeAsync(center, MakeApp("clientb",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-b", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));

        // Two distinct clientIds under same issuer -> ShowClientId MUST be true for both groups (D-119 #3).
        var state = center.AccountsState();
        Assert.Equal(2, state.Groups.Length);
        Assert.All(state.Groups, g => Assert.True(g.ShowClientId));

        // Login client-a -> client-b must remain unsigned-in and cannot borrow client-a's master!
        await CompleteConnectAsync(center, appAKey);
        var previewB = center.AccountConsentPreview(new AccountTargetRequest(appBKey, "main"));
        Assert.False(previewB.BorrowingExistingLogin);
        Assert.True(previewB.NeedsBrowserConsent);

        // Login client-b independently.
        await CompleteConnectAsync(center, appBKey);
        Assert.Equal(2, browser.LaunchedUris.Count);

        // Sign out client-a -> client-a fails with ACCOUNT_SIGNIN_REQUIRED, client-b keeps working!
        var signOut = await center.SignOutAccountAsync(new AccountSignOutRequest(idp.Origin, "client-a"));
        Assert.True(signOut.LocalCleared);
        Assert.True(signOut.RemoteRevoked);

        var openA = await center.OpenAsync(appAKey);
        var openB = await center.OpenAsync(appBKey);
        var errA = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appAKey, openA.Generation, openA.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", errA.Code);

        var okB = await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appBKey, openB.Generation, openB.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None);
        Assert.Equal(200, okB.Status);

        // Verify Fake IdP strict RFC 9700 rule: using client-b's refresh token with wrong client_id="client-a"
        // returns invalid_grant AND revokes client-b's entire chain!
        var tripleB = CurrentKey(center, idp.Origin, "client-b");
        var store = new ChunkedAccountSecretStore(vault.Open);
        Assert.True(store.TryResolve(tripleB, out var rtB));

        using var http = new HttpClient();
        using var badReq = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "client-a",
            ["refresh_token"] = rtB,
            ["resource"] = svcA.Origin,
            ["scope"] = "books:read"
        });
        using var badRes = await http.PostAsync(idp.Origin + "/token", badReq);
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        Assert.Contains("invalid_grant", await badRes.Content.ReadAsStringAsync());

        // Now even with the RIGHT client_id="client-b", the chain has been revoked!
        using var retryReq = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "client-b",
            ["refresh_token"] = rtB,
            ["resource"] = svcA.Origin,
            ["scope"] = "books:read"
        });
        using var retryRes = await http.PostAsync(idp.Origin + "/token", retryReq);
        Assert.Equal(HttpStatusCode.BadRequest, retryRes.StatusCode);
        Assert.Contains("invalid_grant", await retryRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A132_UpgradeChangingClientId_RequiresReconfirmAndCleansOldMaster()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var v1 = MakeApp("upgrader", "1.0.0",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-old", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]);
        var key = await InstallOrUpgradeAsync(center, v1);
        await CompleteConnectAsync(center, key);

        var tripleOld = CurrentKey(center, idp.Origin, "client-old");
        var store = new ChunkedAccountSecretStore(vault.Open);
        Assert.True(store.TryResolve(tripleOld, out _));

        // Upgrade changing clientId: client-old -> client-new.
        var v2 = MakeApp("upgrader", "2.0.0",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-new", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]);
        var preview = center.Inspect(v2);
        Assert.NotNull(preview.AccountsWidened);
        var changed = Assert.Single(preview.AccountsWidened!.ChangedIdentities);
        Assert.Equal("client-old", changed.OldClientId);
        Assert.Equal("client-new", changed.NewClientId);

        // Commit WITHOUT AccountWideningDigest -> refused with ACCOUNT_RECONFIRM; v1 keeps working!
        var badDecision = new Decision(
            preview.Key,
            new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest),
            v2, preview.Seal);
        var err = Assert.Throws<HostError>(() => center.PrepareTrial(badDecision));
        Assert.Equal("ACCOUNT_RECONFIRM", err.Code);
        Assert.Equal("1.0.0", center.State().Applications.Single(a => a.Key == key).Installation.Version);

        // Commit WITH AccountWideningDigest -> succeeds, deletes orphaned client-old master AND remotely revokes it!
        var revokesBefore = idp.RevokeCount;
        await InstallOrUpgradeAsync(center, v2, confirmAccount: true);
        Assert.Equal("2.0.0", center.State().Applications.Single(a => a.Key == key).Installation.Version);
        Assert.False(store.TryResolve(tripleOld, out _));
        Assert.Equal(revokesBefore + 1, idp.RevokeCount);

        // Upgraded app must re-consent/login on client-new before requests carry a token.
        var open = await center.OpenAsync(key);
        var needConsent = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key, open.Generation, open.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", needConsent.Code);
    }

    [Fact]
    public async Task A133_ReadOnlyAppAndSpoofAppEnforcement_MinimalStatusHidesLogin()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        // Read-only app declares network allowing GET+POST /open/v1/, but account slot restricts to GET /open/v1/books/.
        var roKey = await InstallOrUpgradeAsync(center, MakeApp("readonly",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET", "POST"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["profile", "books:read"], ["/open/v1/books/"], ["GET"])]));
        // Third spoof app declares the EXACT same (issuer, client-a) but never receives user consent!
        var spoofKey = await InstallOrUpgradeAsync(center, MakeApp("spoof",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["profile", "books:read"], ["/open/v1/books/"], ["GET"])]));

        var openSpoof = await center.OpenAsync(spoofKey);
        var statusBeforeLogin = center.QueryAppAccountStatus(new AccountStatusRequest(spoofKey, openSpoof.Generation, openSpoof.Token, "main"));
        Assert.False(statusBeforeLogin.Available);
        Assert.Null(statusBeforeLogin.DisplayName);
        Assert.Empty(statusBeforeLogin.Scopes);

        // Login ONLY roKey.
        await CompleteConnectAsync(center, roKey);

        // Spoof app STILL gets identical (false, null, []) — cannot distinguish "not logged in" vs "not consented"!
        var statusAfterLogin = center.QueryAppAccountStatus(new AccountStatusRequest(spoofKey, openSpoof.Generation, openSpoof.Token, "main"));
        Assert.False(statusAfterLogin.Available);
        Assert.Null(statusAfterLogin.DisplayName);
        Assert.Empty(statusAfterLogin.Scopes);

        // Spoof app calling authenticated endpoint is refused with ACCOUNT_CONSENT_REQUIRED and 0 hits on svcA.
        var spoofErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(spoofKey, openSpoof.Generation, openSpoof.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", spoofErr.Code);
        Assert.Empty(svcA.Captured);

        // Consented roKey sees DisplayName (has "profile" scope) and allowed scopes.
        var openRo = await center.OpenAsync(roKey);
        var roStatus = center.QueryAppAccountStatus(new AccountStatusRequest(roKey, openRo.Generation, openRo.Token, "main"));
        Assert.True(roStatus.Available);
        Assert.Equal("Reader Demo", roStatus.DisplayName);
        Assert.Equal(["books:read", "profile"], roStatus.Scopes.OrderBy(x => x).ToArray());

        // Read-only app calling write method POST or write path /open/v1/works/1 -> refused with 0 hits!
        var methodErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(roKey, openRo.Generation, openRo.Token, "svc-a", "/open/v1/books/1", Method: "POST", Body: "{}", Account: "main"), CancellationToken.None));
        Assert.Equal("NETWORK_METHOD_REFUSED", methodErr.Code);

        var pathErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(roKey, openRo.Generation, openRo.Token, "svc-a", "/open/v1/works/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("NETWORK_PATH_REFUSED", pathErr.Code);
        Assert.Empty(svcA.Captured);
    }

    [Fact]
    public async Task A134_KestrelLoopbackListener_Ipv4Ipv6_WrongState_Cancel_Timeout_AndSingleFlightRefresh()
    {
        // 1. Direct KestrelOAuthLoopbackListener tests: IPv4 + wrong state returns 400 without resolving + port closes after callback!
        var listener = new KestrelOAuthLoopbackListener();
        int ipv4Port;
        await using (var session = await listener.StartAsync("expected-state-123", preferIpv6: false))
        {
            ipv4Port = session.Port;
            Assert.True(ipv4Port > 0);
            Assert.Equal($"http://127.0.0.1:{ipv4Port}/callback", session.RedirectUri);

            using var client = new HttpClient();
            // Wrong state -> 400 and wait task stays pending!
            var waitTask = session.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            using var badRes = await client.GetAsync(session.RedirectUri + "?code=stolen&state=wrong-state");
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            Assert.False(waitTask.IsCompleted);

            // Missing state -> 400 and wait task stays pending!
            using var noStateRes = await client.GetAsync(session.RedirectUri + "?code=stolen");
            Assert.Equal(HttpStatusCode.BadRequest, noStateRes.StatusCode);
            Assert.False(waitTask.IsCompleted);

            // Valid state -> 200 and resolves with code!
            using var goodRes = await client.GetAsync(session.RedirectUri + "?code=real-code&state=expected-state-123");
            Assert.Equal(HttpStatusCode.OK, goodRes.StatusCode);
            var result = await waitTask;
            Assert.True(result.Succeeded);
            Assert.Equal("real-code", result.Code);
        }
        // Immediately after disposal, port is closed (connection refused).
        await AssertPortClosedAsync(IPAddress.Loopback, ipv4Port);

        // 2. IPv6 [::1]:0 binding & immediate close on cancel (skip gracefully only if host has no IPv6 loopback).
        try
        {
            int ipv6Port;
            await using (var v6 = await listener.StartAsync("state-v6", preferIpv6: true))
            {
                ipv6Port = v6.Port;
                Assert.StartsWith("http://[::1]:", v6.RedirectUri);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
                var cancelled = await v6.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
                Assert.True(cancelled.Cancelled);
            }
            await AssertPortClosedAsync(IPAddress.IPv6Loopback, ipv6Port);
        }
        catch (SocketException)
        {
            // Environment without IPv6 loopback interface.
        }

        // 3. Timeout closes listener port automatically in ApplicationCenter.
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        var noopBrowser = new CapturingNoOpBrowserLauncher();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault, browser: noopBrowser, loginTimeout: TimeSpan.FromMilliseconds(250));
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var appKey = await InstallOrUpgradeAsync(center, MakeApp("timeoutapp",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));

        var startTimeout = await center.StartAccountConnectAsync(new AccountTargetRequest(appKey, "main"));
        Assert.Equal("pending", startTimeout.Phase);
        var authUri = Assert.Single(noopBrowser.LaunchedUris);
        var redirectUri = ParseQueryParam(authUri.Query, "redirect_uri");
        var timeoutPort = new Uri(redirectUri!).Port;
        var timedOut = await center.WaitAccountLoginAsync(startTimeout.LoginId!, TimeSpan.FromSeconds(5));
        Assert.Equal("timeout", timedOut.Phase);
        Assert.Equal("ACCOUNT_LOGIN_TIMEOUT", timedOut.ErrorCode);
        await AssertPortClosedAsync(IPAddress.Loopback, timeoutPort);

        // 4. Cancel closes listener port immediately too.
        var startCancel = await center.StartAccountConnectAsync(new AccountTargetRequest(appKey, "main"));
        var cancelUri = noopBrowser.LaunchedUris[^1];
        var cancelPort = new Uri(ParseQueryParam(cancelUri.Query, "redirect_uri")!).Port;
        var cancelledStatus = await center.CancelAccountLoginAsync(startCancel.LoginId!);
        Assert.Equal("cancelled", cancelledStatus.Phase);
        await AssertPortClosedAsync(IPAddress.Loopback, cancelPort);

        // 5. Concurrent single-flight refresh rotation (8 concurrent 401 refreshes across 2 sibling apps -> 0 invalid_grant replays!).
        var autoBrowser = new AutoApprovingBrowserLauncher();
        await using var runtime2 = new HostRuntime();
        await runtime2.StartAsync();
        await using var center2 = CreateCenter(runtime2, vault, browser: autoBrowser);
        await center2.StartAsync();
        var app2Key = await InstallOrUpgradeAsync(center2, MakeApp("timeoutapp2",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        await CompleteConnectAsync(center2, appKey);
        await CompleteConnectAsync(center2, app2Key);
        var open = await center2.OpenAsync(appKey);
        var open2 = await center2.OpenAsync(app2Key);

        // Warm up initial access tokens for both apps, then expire BOTH exact initial tokens simultaneously!
        Assert.Equal(200, (await center2.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/books/warm1", Method: "GET", Account: "main"), CancellationToken.None)).Status);
        Assert.Equal(200, (await center2.ProxyNetworkRequestAsync(
            new AppNetworkRequest(app2Key, open2.Generation, open2.Token, "svc-a", "/open/v1/books/warm2", Method: "GET", Account: "main"), CancellationToken.None)).Status);
        foreach (var cap in svcA.Captured)
            if (cap.RawBearerToken != null) svcA.RejectedTokens.TryAdd(cap.RawBearerToken, 0);

        // Fire 8 concurrent requests (4 from app1 + 4 from app2) all hitting 401 on expired tokens simultaneously!
        var tasks = Enumerable.Range(0, 8).Select(i =>
        {
            var isFirst = i % 2 == 0;
            var k = isFirst ? appKey : app2Key;
            var o = isFirst ? open : open2;
            return center2.ProxyNetworkRequestAsync(
                new AppNetworkRequest(k, o.Generation, o.Token, "svc-a", $"/open/v1/books/{i}", Method: "GET", Account: "main"),
                CancellationToken.None);
        }).ToArray();
        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(200, r.Status));
        Assert.Equal(0, idp.ReplayViolations);
        Assert.True(center2.AccountsState().Groups.Single().SignedIn);
    }

    [Fact]
    public async Task A135_TokenEchoRefusal_BodyHeaderVariantsAndMasterLeak_ZeroSecretsInLogsAndDisk()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var appKey = await InstallOrUpgradeAsync(center, MakeApp("echoapp",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/"], ["GET"])]));
        await CompleteConnectAsync(center, appKey);
        var open = await center.OpenAsync(appKey);

        // Access token echoed in response body (raw, urlencoded, base64, base64url) -> ACCOUNT_TOKEN_ECHO_REFUSED.
        foreach (var mode in new[] { "raw", "url", "b64", "b64url" })
        {
            var err = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
                new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/echo-body",
                    Query: JsonDocument.Parse($"{{\"mode\":\"{mode}\"}}").RootElement.Clone(), Method: "GET", Account: "main"),
                CancellationToken.None));
            Assert.Equal("ACCOUNT_TOKEN_ECHO_REFUSED", err.Code);
        }

        // Access token echoed in response header (X-Request-Id) -> ACCOUNT_TOKEN_ECHO_REFUSED.
        var hdrErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/echo-header", Method: "GET", Account: "main"),
            CancellationToken.None));
        Assert.Equal("ACCOUNT_TOKEN_ECHO_REFUSED", hdrErr.Code);

        // Master refresh token echoed in response body -> ACCOUNT_TOKEN_ECHO_REFUSED.
        var store = new ChunkedAccountSecretStore(vault.Open);
        Assert.True(store.TryResolve(CurrentKey(center, idp.Origin, "client-a"), out var masterRt));
        svcA.CustomEchoPayload = "leaked:" + masterRt;
        var rtErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/echo-custom", Method: "GET", Account: "main"),
            CancellationToken.None));
        Assert.Equal("ACCOUNT_TOKEN_ECHO_REFUSED", rtErr.Code);

        // Verify ZERO tokens appear in on-disk app-accounts.json, diagnostics, or export!
        var ledgerText = File.ReadAllText(Path.Combine(home, AccountLedgerRecord.File));
        var diagText = JsonSerializer.Serialize(center.NetworkDiagnostics(), DevelopmentProfile.Json);
        var exportText = JsonSerializer.Serialize(center.Export(appKey), DevelopmentProfile.Json);
        foreach (var secret in idp.AllIssuedSecrets)
        {
            Assert.DoesNotContain(secret, ledgerText, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, exportText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A136_ErrorClassification_InvalidGrantVsInvalidTargetInvalidScopeVsNetworkError()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var appKey = await InstallOrUpgradeAsync(center, MakeApp("errapp",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        await CompleteConnectAsync(center, appKey);
        var open = await center.OpenAsync(appKey);

        // 1. invalid_target -> stays signed in, returns ACCOUNT_CONSENT_REQUIRED!
        idp.OverrideNextRefreshError = "invalid_target";
        svcA.Force401Counter = 1;
        var targetErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", targetErr.Code);
        Assert.True(center.AccountsState().Groups.Single().SignedIn);

        // 2. invalid_scope -> stays signed in, returns ACCOUNT_CONSENT_REQUIRED!
        idp.OverrideNextRefreshError = "invalid_scope";
        svcA.Force401Counter = 1;
        var scopeErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", scopeErr.Code);
        Assert.True(center.AccountsState().Groups.Single().SignedIn);

        // 3. Network failure reaching IdP -> stays signed in (NOT treated as logged out!), returns NETWORK_UNREACHABLE!
        idp.SimulateTokenNetworkAbort = true;
        svcA.Force401Counter = 1;
        var netErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("NETWORK_UNREACHABLE", netErr.Code);
        Assert.True(center.AccountsState().Groups.Single().SignedIn);
        idp.SimulateTokenNetworkAbort = false;

        // 4. Remote revocation (invalid_grant) -> signs out (profile, issuer, client-a), fires notification, returns ACCOUNT_SIGNIN_REQUIRED!
        var notified = new List<(string Issuer, string ClientId)>();
        center.OnAccountStateChanged = (iss, cid) => notified.Add((iss, cid));
        idp.RevokeAllChainsForClient("client-a");
        svcA.Force401Counter = 1;
        var grantErr = await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(appKey, open.Generation, open.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None));
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", grantErr.Code);
        Assert.False(center.AccountsState().Groups.Single().SignedIn);
        Assert.Contains((idp.Origin, "client-a"), notified);
    }

    [Fact]
    public async Task A137_RevokeSingleApp_KeyRotation_UninstallReinstall_LastUninstallCleansMaster_AndSignOutOffline()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, vault);
        await center.StartAsync();

        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var pkg1 = MakeApp("sib1",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]);
        var pkg2 = MakeApp("sib2",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]);
        var key1 = await InstallOrUpgradeAsync(center, pkg1);
        var key2 = await InstallOrUpgradeAsync(center, pkg2);

        await CompleteConnectAsync(center, key1);
        await CompleteConnectAsync(center, key2);

        var open1 = await center.OpenAsync(key1);
        var open2 = await center.OpenAsync(key2);

        // Single-app revoke blocks sib1 without affecting sib2!
        center.RevokeAppAccount(new AccountTargetRequest(key1, "main"));
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", (await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key1, open1.Generation, open1.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None))).Code);
        Assert.Equal(200, (await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key2, open2.Generation, open2.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None)).Status);

        // Re-grant sib1, then test publisher key rotation revocation keeps sib2 working!
        await CompleteConnectAsync(center, key1);
        var id1 = center.State().Applications.Single(a => a.Key == key1);
        center.RevokeAppConsentsForKeyRotation(key1, id1.Id + "@" + id1.Installation.Fingerprint);
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", (await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key1, open1.Generation, open1.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None))).Code);
        Assert.Equal(200, (await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key2, open2.Generation, open2.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None)).Status);

        // Re-grant sib1, then uninstall sib1: master stays intact because sib2 still uses (idp, client-a); reinstall sib1 does NOT restore consent (D-8)!
        await CompleteConnectAsync(center, key1);
        await UninstallAsync(center, key1);
        var store = new ChunkedAccountSecretStore(vault.Open);
        var triple = CurrentKey(center, idp.Origin, "client-a");
        Assert.True(store.TryResolve(triple, out _));
        Assert.Equal(200, (await center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key2, open2.Generation, open2.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None)).Status);

        await InstallOrUpgradeAsync(center, pkg1);
        var open1Again = await center.OpenAsync(key1);
        Assert.Equal("ACCOUNT_CONSENT_REQUIRED", (await Assert.ThrowsAsync<HostError>(() => center.ProxyNetworkRequestAsync(
            new AppNetworkRequest(key1, open1Again.Generation, open1Again.Token, "svc-a", "/open/v1/books/1", Method: "GET", Account: "main"), CancellationToken.None))).Code);

        // Uninstall BOTH apps -> last app uninstall deletes master credential AND calls remote /revoke!
        var revokesBefore = idp.RevokeCount;
        await UninstallAsync(center, key1);
        await UninstallAsync(center, key2);
        Assert.False(store.TryResolve(triple, out _));
        Assert.Equal(revokesBefore + 1, idp.RevokeCount);

        // Reinstall sib2, login, then test sign-out when remote /revoke is offline -> local cleared + note returned!
        await InstallOrUpgradeAsync(center, pkg2);
        await CompleteConnectAsync(center, key2);
        idp.FailRevoke = true;
        var res = await center.SignOutAccountAsync(new AccountSignOutRequest(idp.Origin, "client-a"));
        Assert.True(res.LocalCleared);
        Assert.False(res.RemoteRevoked);
        Assert.False(string.IsNullOrEmpty(res.RemoteNote));
        Assert.False(store.TryResolve(triple, out _));
    }

    [Fact]
    public async Task UninstallDuringLogin_EndsTheLogin_AndALateCallbackLeavesNothingForAReinstall()
    {
        await using var idp = await FakeOAuthProvider.StartAsync();
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var vault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var browser = new CapturingNoOpBrowserLauncher();
        await using var center = CreateCenter(runtime, vault, browser);
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var pkg = MakeApp("late",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-a", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]);
        var key = await InstallOrUpgradeAsync(center, pkg);
        var start = await center.StartAccountConnectAsync(new AccountTargetRequest(key, "main"));
        Assert.Equal("pending", start.Phase);
        var asked = Uri.UnescapeDataString(browser.LaunchedUris.Single().Query);
        Assert.Contains("scope=openid offline_access books:read", asked);

        await UninstallAsync(center, key);
        Assert.Equal("cancelled", center.GetAccountLoginStatus(start.LoginId!).Phase);
        using var http = new HttpClient();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(browser.LaunchedUris.Single()));

        await InstallOrUpgradeAsync(center, pkg);
        var group = Assert.Single(center.AccountsState().Groups);
        Assert.False(group.SignedIn);
        Assert.False(Assert.Single(group.Apps).Consented);
        Assert.Equal(0, vault.EntryCount);
    }

    [Fact]
    public async Task A138_ChunkedVault_10KBRefreshToken_Respects4096Ceiling_AndDiscoverySecurity()
    {
        // 1. 10,000-byte refresh token stored without relaxing the 4,096-byte per-entry ceiling!
        var vault = new InMemoryAccountSecretVault();
        var store = new ChunkedAccountSecretStore(vault.Open);
        var triple = new AccountTriple("prof-1", "https://id.example.com", "client-big");
        var hugeToken = "rt_huge_" + new string('A', 10_000) + "_end";

        store.Save(triple, hugeToken);
        Assert.True(vault.MaxStoredEntryLength <= ChunkedAccountSecretStore.PlatformEntryMaxBytes);
        Assert.True(vault.EntryCount > 1);
        Assert.True(store.TryResolve(triple, out var resolved));
        Assert.Equal(hugeToken, resolved);

        // Rotate to a short token -> old chunks are cleaned up cleanly (back to 1 entry).
        store.Save(triple, "rt_short_123");
        Assert.Equal(1, vault.EntryCount);
        Assert.True(store.TryResolve(triple, out var shortResolved));
        Assert.Equal("rt_short_123", shortResolved);

        // Clear -> zero leftover entries.
        store.Clear(triple);
        Assert.Equal(0, vault.EntryCount);
        Assert.False(store.TryResolve(triple, out _));

        // 2. End-to-end oversized refresh token via FakeOAuthProvider + ApplicationCenter.
        await using var idp = await FakeOAuthProvider.StartAsync();
        idp.OversizedRefreshToken = true;
        await using var svcA = await FakeBusinessService.StartAsync(idp);
        var liveVault = new InMemoryAccountSecretVault();
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = CreateCenter(runtime, liveVault);
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(idp.Origin, true));
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(svcA.Origin, true));

        var key = await InstallOrUpgradeAsync(center, MakeApp("bigrt",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", idp.Origin, "client-big", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        await CompleteConnectAsync(center, key);
        Assert.True(liveVault.MaxStoredEntryLength <= 4096);
        Assert.True(liveVault.EntryCount > 1);

        // 3. Discovery cross-origin endpoint & redirect refusal!
        await using var badIdp = await FakeOAuthProvider.StartAsync();
        badIdp.CorruptCrossOriginTokenEndpoint = true;
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(badIdp.Origin, true));
        var badKey = await InstallOrUpgradeAsync(center, MakeApp("baddisc",
            network: [new("svc-a", svcA.Origin, ["/open/v1/"], ["GET"])],
            accounts: [new("main", badIdp.Origin, "client-bad", "svc-a", null, ["books:read"], ["/open/v1/books/"], ["GET"])]));
        var discErr = await Assert.ThrowsAsync<HostError>(() => center.StartAccountConnectAsync(new AccountTargetRequest(badKey, "main")));
        Assert.Equal("ACCOUNT_DISCOVERY_INVALID", discErr.Code);

        badIdp.CorruptCrossOriginTokenEndpoint = false;
        badIdp.RedirectDiscovery = true;
        var redirErr = await Assert.ThrowsAsync<HostError>(() => center.StartAccountConnectAsync(new AccountTargetRequest(badKey, "main")));
        Assert.Equal("ACCOUNT_DISCOVERY_INVALID", redirErr.Code);
    }

    [Fact]
    public async Task A139_HttpRoutes_AuthEnforcement_UiOnlyMutationsAndLgReadOnly()
    {
        var vault = new InMemoryAccountSecretVault();
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var settings = new ShellSettings(home);
        var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
        await using var center = new ApplicationCenter(home, runtime, services, health)
        {
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountLoopbackListener = new KestrelOAuthLoopbackListener(),
            AccountBrowserLauncher = new AutoApprovingBrowserLauncher()
        };
        await center.StartAsync();
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        await using var terminals = new TerminalHub([Environment.ProcessPath!]);
        await using var app = LocalServer.Create(access, 0, health);
        using var rearview = new RearviewLedger(home, health);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        HostRoutes.MapAll(app, access, center, terminals, settings, new RailSettings(home), health, cleaner, rearview, remoteStore, remoteTunnel, teams);

        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(address);
            using var http = new HttpClient { BaseAddress = uri };

            var cliToken = File.ReadAllText(Path.Combine(home, DevelopmentProfile.OwnerKey)).Trim();

            // Redeem one-time ticket for a UI session token.
            var ticket = access.Issue()!;
            using var sessReq = new HttpRequestMessage(HttpMethod.Post, "/api/session")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json")
            };
            sessReq.Headers.Add("X-Longe-Client", "ui");
            sessReq.Headers.Add("Origin", address);
            using var sessRes = await http.SendAsync(sessReq);
            Assert.Equal(HttpStatusCode.OK, sessRes.StatusCode);
            var uiToken = JsonDocument.Parse(await sessRes.Content.ReadAsStringAsync()).RootElement.GetProperty("session").GetString()!;

            // GET /api/accounts readable by both lg and ui.
            using (var getLg = new HttpRequestMessage(HttpMethod.Get, "/api/accounts"))
            {
                getLg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cliToken);
                getLg.Headers.Add("X-Longe-Client", "lg");
                using var r = await http.SendAsync(getLg);
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            }

            // ALL account mutations and login polling MUST deny X-Longe-Client: lg with 403 DENIED!
            var uiOnlyPostEndpoints = new[]
            {
                ("/api/accounts/consent-preview", "{\"appKey\":\"0000000000000000000000000000000000000000000000000000000000000000\",\"slotId\":\"main\"}"),
                ("/api/accounts/connect", "{\"appKey\":\"0000000000000000000000000000000000000000000000000000000000000000\",\"slotId\":\"main\"}"),
                ("/api/accounts/login/test123/cancel", "{}"),
                ("/api/accounts/revoke-app", "{\"appKey\":\"0000000000000000000000000000000000000000000000000000000000000000\",\"slotId\":\"main\"}"),
                ("/api/accounts/sign-out", "{\"issuer\":\"https://id.example.com\",\"clientId\":\"client-a\"}")
            };
            foreach (var (ep, body) in uiOnlyPostEndpoints)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, ep)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cliToken);
                req.Headers.Add("X-Longe-Client", "lg");
                using var r = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            }

            using (var pollLg = new HttpRequestMessage(HttpMethod.Get, "/api/accounts/login/test123"))
            {
                pollLg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cliToken);
                pollLg.Headers.Add("X-Longe-Client", "lg");
                using var r = await http.SendAsync(pollLg);
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            }

            // UI client reaches /api/accounts/sign-out cleanly (even on unsigned triple).
            using (var uiSignOut = new HttpRequestMessage(HttpMethod.Post, "/api/accounts/sign-out")
            {
                Content = new StringContent("{\"issuer\":\"https://id.example.com\",\"clientId\":\"client-a\"}", Encoding.UTF8, "application/json")
            })
            {
                uiSignOut.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
                uiSignOut.Headers.Add("X-Longe-Client", "ui");
                uiSignOut.Headers.Add("Origin", address);
                using var r = await http.SendAsync(uiSignOut);
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task AssertPortClosedAsync(IPAddress address, int port)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                using var tcp = new TcpClient(address.AddressFamily);
                await tcp.ConnectAsync(address, port);
                await Task.Delay(30);
            }
            catch (SocketException)
            {
                return;
            }
        }
        Assert.Fail($"Expected loopback port {address}:{port} to be closed.");
    }

    private static string? ParseQueryParam(string query, string name)
    {
        var trimmed = query.TrimStart('?');
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            if (string.Equals(Uri.UnescapeDataString(part[..idx]), name, StringComparison.Ordinal))
                return Uri.UnescapeDataString(part[(idx + 1)..]);
        }
        return null;
    }

    // ---- Test Doubles: Auto-approving browser launcher, Fake OAuth Provider, Fake Business Service ----

    private sealed class AutoApprovingBrowserLauncher : ISystemBrowserLauncher
    {
        public List<Uri> LaunchedUris { get; } = [];

        public Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
        {
            LaunchedUris.Add(authorizeUri);
            _ = Task.Run(async () =>
            {
                try
                {
                    using var handler = new HttpClientHandler { AllowAutoRedirect = true };
                    using var http = new HttpClient(handler);
                    using var _ = await http.GetAsync(authorizeUri, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }, CancellationToken.None);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingNoOpBrowserLauncher : ISystemBrowserLauncher
    {
        public List<Uri> LaunchedUris { get; } = [];
        public Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
        {
            LaunchedUris.Add(authorizeUri);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOAuthProvider : IAsyncDisposable
    {
        internal sealed record AuthCode(
            string ClientId, string RedirectUri, string CodeChallenge, string[] Scopes, string[] Resources, bool Used);

        internal sealed class RefreshChain
        {
            public required string Subject { get; init; }
            public required string ChainId { get; init; }
            public required string ClientId { get; init; }
            public required HashSet<string> ApprovedResources { get; init; }
            public required HashSet<string> ApprovedScopes { get; init; }
            public required string CurrentRefreshToken { get; set; }
            public HashSet<string> UsedRefreshTokens { get; } = new(StringComparer.Ordinal);
            public bool Revoked { get; set; }
        }

        internal sealed record IssuedAccessToken(string Token, string ClientId, string Audience, string[] Scopes, string Subject);

        private readonly WebApplication app;
        private readonly Lock gate = new();
        private readonly Dictionary<string, AuthCode> codes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RefreshChain> tokenToChain = new(StringComparer.Ordinal);
        private readonly List<RefreshChain> allChains = [];
        private readonly Dictionary<string, IssuedAccessToken> accessTokens = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<string> allSecrets = [];

        public string Origin { get; }
        public int RevokeCount { get; private set; }
        public int ReplayViolations { get; private set; }
        public string Subject { get; set; } = "user-42";
        public bool OversizedRefreshToken { get; set; }
        public bool CorruptCrossOriginTokenEndpoint { get; set; }
        public bool RedirectDiscovery { get; set; }
        public bool FailRevoke { get; set; }
        public bool SimulateTokenNetworkAbort { get; set; }
        public string? OverrideNextRefreshError { get; set; }
        public IReadOnlyCollection<string> AllIssuedSecrets => allSecrets.ToArray();

        private FakeOAuthProvider(WebApplication app, string origin)
        {
            this.app = app;
            Origin = origin;
        }

        public bool IsAnyRefreshToken(string value)
        {
            lock (gate) return tokenToChain.ContainsKey(value);
        }

        public IssuedAccessToken? ValidateAccessToken(string token)
        {
            lock (gate) return accessTokens.TryGetValue(token, out var found) ? found : null;
        }

        public void RevokeAllChainsForClient(string clientId)
        {
            lock (gate)
            {
                foreach (var c in allChains.Where(x => x.ClientId == clientId))
                    c.Revoked = true;
            }
        }

        public static async Task<FakeOAuthProvider> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();

            FakeOAuthProvider? self = null;

            app.MapGet("/.well-known/openid-configuration", (HttpContext ctx) =>
            {
                if (self!.RedirectDiscovery)
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = self.Origin + "/other-discovery";
                    return Results.Empty;
                }
                var tokEp = self.CorruptCrossOriginTokenEndpoint ? "https://evil.example/token" : self.Origin + "/token";
                return Results.Text(JsonSerializer.Serialize(new
                {
                    issuer = self.Origin,
                    authorization_endpoint = self.Origin + "/authorize",
                    token_endpoint = tokEp,
                    revocation_endpoint = self.Origin + "/revoke",
                    userinfo_endpoint = self.Origin + "/userinfo"
                }), "application/json");
            });

            app.MapGet("/authorize", (HttpContext ctx) =>
            {
                var q = ctx.Request.Query;
                var clientId = q["client_id"].ToString();
                var redirectUri = q["redirect_uri"].ToString();
                var state = q["state"].ToString();
                var challenge = q["code_challenge"].ToString();
                var method = q["code_challenge_method"].ToString();
                var scopes = q["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var resources = q["resource"].Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).ToArray();

                if (method != "S256" || string.IsNullOrEmpty(challenge) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(redirectUri))
                    return Results.BadRequest("invalid_authorize_request");

                var code = "code_" + Guid.NewGuid().ToString("N");
                lock (self!.gate)
                {
                    self.codes[code] = new AuthCode(clientId, redirectUri, challenge, scopes, resources, false);
                }
                var sep = redirectUri.Contains('?') ? '&' : '?';
                return Results.Redirect($"{redirectUri}{sep}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            });

            app.MapPost("/token", async (HttpContext ctx) =>
            {
                if (self!.SimulateTokenNetworkAbort)
                {
                    ctx.Abort();
                    return Results.Empty;
                }
                var form = await ctx.Request.ReadFormAsync();
                var grantType = form["grant_type"].ToString();
                var clientId = form["client_id"].ToString();

                if (grantType == "authorization_code")
                {
                    var code = form["code"].ToString();
                    var redirectUri = form["redirect_uri"].ToString();
                    var verifier = form["code_verifier"].ToString();
                    var reqResource = form["resource"].ToString();
                    AuthCode? stored;
                    lock (self.gate)
                    {
                        if (!self.codes.TryGetValue(code, out stored) || stored.Used)
                            return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);
                        self.codes[code] = stored with { Used = true };
                    }
                    if (stored.ClientId != clientId || stored.RedirectUri != redirectUri)
                        return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);
                    var expectedChallenge = ApplicationCenter.ComputePkceS256Challenge(verifier);
                    if (expectedChallenge != stored.CodeChallenge)
                        return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);

                    // OpenIddict: no `offline_access`, no refresh token.
                    if (!stored.Scopes.Contains("offline_access"))
                        return Results.Text("{\"access_token\":\"at_only\",\"token_type\":\"Bearer\",\"expires_in\":300}", "application/json");

                    var rt = self.NewRefreshToken();
                    var aud = string.IsNullOrEmpty(reqResource) ? stored.Resources.FirstOrDefault() ?? self.Origin : reqResource;
                    var at = self.NewAccessToken(clientId, aud, stored.Scopes, self.Subject);
                    lock (self.gate)
                    {
                        var chain = new RefreshChain
                        {
                            Subject = self.Subject,
                            ChainId = Guid.NewGuid().ToString("N"),
                            ClientId = clientId,
                            ApprovedResources = new HashSet<string>(stored.Resources, StringComparer.Ordinal),
                            ApprovedScopes = new HashSet<string>(stored.Scopes, StringComparer.Ordinal),
                            CurrentRefreshToken = rt
                        };
                        self.allChains.Add(chain);
                        self.tokenToChain[rt] = chain;
                    }
                    return Results.Text(JsonSerializer.Serialize(new
                    {
                        access_token = at,
                        token_type = "Bearer",
                        expires_in = 300,
                        refresh_token = rt,
                        scope = string.Join(' ', stored.Scopes)
                    }), "application/json");
                }

                if (grantType == "refresh_token")
                {
                    var rt = form["refresh_token"].ToString();
                    var reqResource = form["resource"].ToString();
                    var reqScopes = form["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    lock (self.gate)
                    {
                        if (self.OverrideNextRefreshError is { } forcedErr)
                        {
                            self.OverrideNextRefreshError = null;
                            return Results.Text(JsonSerializer.Serialize(new { error = forcedErr }), "application/json", statusCode: 400);
                        }

                        if (!self.tokenToChain.TryGetValue(rt, out var chain) || chain.Revoked)
                            return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);

                        // Replay or wrong client_id -> revoke ENTIRE chain & return invalid_grant!
                        if (chain.UsedRefreshTokens.Contains(rt) || chain.CurrentRefreshToken != rt)
                        {
                            chain.Revoked = true;
                            self.ReplayViolations++;
                            return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);
                        }
                        if (chain.ClientId != clientId)
                        {
                            chain.Revoked = true;
                            return Results.Text("{\"error\":\"invalid_grant\"}", "application/json", statusCode: 400);
                        }
                        // Unconsented audience -> invalid_target (chain stays alive!)
                        if (!string.IsNullOrEmpty(reqResource) && !chain.ApprovedResources.Contains(reqResource))
                            return Results.Text("{\"error\":\"invalid_target\"}", "application/json", statusCode: 400);
                        // Unconsented scope -> invalid_scope (chain stays alive!)
                        if (reqScopes.Any(sc => !chain.ApprovedScopes.Contains(sc)))
                            return Results.Text("{\"error\":\"invalid_scope\"}", "application/json", statusCode: 400);

                        // Single-use refresh token rotation!
                        chain.UsedRefreshTokens.Add(rt);
                        var nextRt = self.NewRefreshToken();
                        chain.CurrentRefreshToken = nextRt;
                        self.tokenToChain[nextRt] = chain;
                        var at = self.NewAccessToken(clientId, reqResource, reqScopes, chain.Subject);
                        return Results.Text(JsonSerializer.Serialize(new
                        {
                            access_token = at,
                            token_type = "Bearer",
                            expires_in = 300,
                            refresh_token = nextRt,
                            scope = string.Join(' ', reqScopes)
                        }), "application/json");
                    }
                }

                return Results.Text("{\"error\":\"unsupported_grant_type\"}", "application/json", statusCode: 400);
            });

            app.MapPost("/revoke", async (HttpContext ctx) =>
            {
                if (self!.FailRevoke) return Results.StatusCode(503);
                var form = await ctx.Request.ReadFormAsync();
                var tok = form["token"].ToString();
                var clientId = form["client_id"].ToString();
                lock (self.gate)
                {
                    self.RevokeCount++;
                    if (self.tokenToChain.TryGetValue(tok, out var chain) && chain.ClientId == clientId)
                        chain.Revoked = true;
                }
                return Results.Ok();
            });

            app.MapGet("/userinfo", (HttpContext ctx) =>
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (!auth.StartsWith("Bearer ", StringComparison.Ordinal)) return Results.Unauthorized();
                var tok = self!.ValidateAccessToken(auth["Bearer ".Length..].Trim());
                if (tok == null) return Results.Unauthorized();
                return Results.Text(JsonSerializer.Serialize(new { sub = tok.Subject, name = "Reader Demo" }), "application/json");
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var origin = new Uri(addr).GetLeftPart(UriPartial.Authority);
            self = new FakeOAuthProvider(app, origin);
            return self;
        }

        private string NewRefreshToken()
        {
            var body = OversizedRefreshToken
                ? "rt_big_" + Guid.NewGuid().ToString("N") + "_" + new string('R', 9500)
                : "rt_" + Guid.NewGuid().ToString("N") + "_secret";
            allSecrets.Add(body);
            return body;
        }

        private string NewAccessToken(string clientId, string audience, string[] scopes, string subject)
        {
            var token = $"at_{clientId}_{Guid.NewGuid():N}+/=";
            allSecrets.Add(token);
            lock (gate)
            {
                accessTokens[token] = new IssuedAccessToken(token, clientId, audience, scopes, subject);
            }
            return token;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class FakeBusinessService : IAsyncDisposable
    {
        internal sealed record CapturedCall(
            string Method, string Path, string? RawBearerToken, string? TokenAud, string? TokenClientId, string[]? TokenScopes);

        private readonly WebApplication app;
        private readonly ConcurrentQueue<CapturedCall> captured = new();
        private int force401Counter;

        public string Origin { get; }
        public int AudienceMismatchCount { get; private set; }
        public string? CustomEchoPayload { get; set; }
        public ConcurrentDictionary<string, byte> RejectedTokens { get; } = new(StringComparer.Ordinal);
        public int Force401Counter
        {
            get => Volatile.Read(ref force401Counter);
            set => Volatile.Write(ref force401Counter, value);
        }
        public IReadOnlyList<CapturedCall> Captured => captured.ToArray();

        private FakeBusinessService(WebApplication app, string origin)
        {
            this.app = app;
            Origin = origin;
        }

        public static async Task<FakeBusinessService> StartAsync(FakeOAuthProvider idp)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();

            FakeBusinessService? self = null;
            app.Map("/{**rest}", (HttpContext ctx) =>
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                var rawToken = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth["Bearer ".Length..].Trim() : null;
                if (string.IsNullOrEmpty(rawToken)) return Results.Unauthorized();

                var validated = idp.ValidateAccessToken(rawToken);
                if (validated == null) return Results.Unauthorized();

                if (!string.Equals(validated.Audience, self!.Origin, StringComparison.Ordinal))
                {
                    self.AudienceMismatchCount++;
                    return Results.StatusCode(403);
                }

                if (self.RejectedTokens.ContainsKey(rawToken))
                    return Results.Unauthorized();

                if (Interlocked.Decrement(ref self.force401Counter) >= 0)
                    return Results.Unauthorized();
                Interlocked.CompareExchange(ref self.force401Counter, 0, -1);

                var path = ctx.Request.Path.Value ?? "/";
                self.captured.Enqueue(new CapturedCall(ctx.Request.Method, path, rawToken, validated.Audience, validated.ClientId, validated.Scopes));

                if (path == "/open/v1/echo-body")
                {
                    var mode = ctx.Request.Query["mode"].ToString();
                    var leaked = mode switch
                    {
                        "url" => Uri.EscapeDataString(rawToken),
                        "b64" => Convert.ToBase64String(Encoding.UTF8.GetBytes(rawToken)),
                        "b64url" => Convert.ToBase64String(Encoding.UTF8.GetBytes(rawToken)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                        _ => rawToken
                    };
                    return Results.Text("{\"echo\":\"" + leaked + "\"}", "application/json");
                }
                if (path == "/open/v1/echo-header")
                {
                    ctx.Response.Headers["X-Request-Id"] = "hdr-" + rawToken;
                    return Results.Text("{\"ok\":true}", "application/json");
                }
                if (path == "/open/v1/echo-custom")
                {
                    return Results.Text("{\"echo\":\"" + (self.CustomEchoPayload ?? "") + "\"}", "application/json");
                }

                return Results.Text(JsonSerializer.Serialize(new
                {
                    ok = true,
                    service = self.Origin,
                    path,
                    aud = validated.Audience,
                    clientId = validated.ClientId
                }), "application/json");
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var origin = new Uri(addr).GetLeftPart(UriPartial.Authority);
            self = new FakeBusinessService(app, origin);
            return self;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
