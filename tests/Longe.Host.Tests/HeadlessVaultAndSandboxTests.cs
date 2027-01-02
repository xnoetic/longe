using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Crypto;
using Longe.Core;
using Longe.Host;
using Longe.LocalStorage;
using Longe.Relay;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// M18 (#428, D-141, D-115, R-8, Host R-105..R-108).
/// Verifies:
/// 1) Shared AesGcmEnvelopeCipher &amp; HeadlessEnvelopeSecretStore (independent DEK, AAD isolation, strict KEK path/mode/symlink/temp/repo checks, systemd CREDENTIALS_DIRECTORY without silent fallback, sandbox read-deny precondition, backend switch no-auto-migration);
/// 2) Real OS command sandbox read-deny hardening (macOS Seatbelt): commands in both Workspace and Full modes cannot read master key, vault-v1/, owner.key, cli-admin.key, or receive stripped CREDENTIALS_DIRECTORY / LONGE_CLI_ADMIN_* env vars;
/// 3) Independent LocalCliAdmin (cli-admin.key, Q6) scoped exclusively to 7.2 closed admin routes (/api/daemon/*, /api/projects*, /api/models/*), ordinary lg rejected, and compromised reset rotates cli-admin.key immediately.
/// </summary>
public sealed class HeadlessVaultAndSandboxTests
{
    private static string NonTempBaseDir()
    {
        // Place test master keys outside /tmp and outside git repo so ValidateMasterKeyLocation accepts them.
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "longe-m18-vault-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    // =========================================================================
    // 1. Headless Envelope Vault Unit & Negative Guard Tests
    // =========================================================================

    [Fact]
    public void HeadlessEnvelopeVault_EnforcesKekValidation_AadIsolation_SystemdStrictness_AndBackendSwitchNotice()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var baseDir = NonTempBaseDir();
        try
        {
            var home = Path.Combine(baseDir, "profile");
            Directory.CreateDirectory(home);
            var keyPath = Path.Combine(baseDir, "keys", "longe-master.key");

            // Sandbox read-deny unavailable -> refuses initialization!
            Assert.Throws<DeskError>(() => HeadlessEnvelopeSecretStore.Initialize(
                home, keyPath, generateKeyIfMissing: true, readDenyCheck: () => false));

            // Temp directory master key -> rejected!
            var tmpKey = Path.Combine("/tmp", "bad-master-" + Guid.NewGuid().ToString("N") + ".key");
            Assert.Throws<DeskError>(() => HeadlessEnvelopeSecretStore.Initialize(
                home, tmpKey, generateKeyIfMissing: true, readDenyCheck: () => true));

            // Git repo directory master key -> rejected!
            var fakeRepo = Path.Combine(baseDir, "fake-repo");
            Directory.CreateDirectory(Path.Combine(fakeRepo, ".git"));
            Assert.Throws<DeskError>(() => HeadlessEnvelopeSecretStore.Initialize(
                home, Path.Combine(fakeRepo, "master.key"), generateKeyIfMissing: true, readDenyCheck: () => true));

            // Valid initialization outside temp & repo -> generates 0600 key & 0600 config.
            var cfg = HeadlessEnvelopeSecretStore.Initialize(
                home, keyPath, generateKeyIfMissing: true, readDenyCheck: () => true);
            Assert.True(cfg.Enabled);
            Assert.True(File.Exists(keyPath));
            var keyMode = File.GetUnixFileMode(keyPath);
            Assert.Equal(UnixFileMode.None, keyMode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite));

            // Round-trip encrypt/decrypt with independent DEK & strict AAD.
            var partA = new string('a', 64);
            var partB = new string('b', 64);
            var storeA = new HeadlessEnvelopeSecretStore(home, partA, "ai.longe.test.svc", readDenyCheck: () => true);
            Assert.True(storeA.Available);
            Assert.False(storeA.IsPresent());

            var secretValue = "sk-headless-blind-secret-998877";
            storeA.Save(Encoding.UTF8.GetBytes(secretValue));
            Assert.True(storeA.IsPresent());
            var resolved = storeA.Resolve();
            try
            {
                Assert.Equal(secretValue, Encoding.UTF8.GetString(resolved));
            }
            finally { CryptographicOperations.ZeroMemory(resolved); }

            // Ciphertext on disk must NEVER contain plaintext secret!
            var vaultFiles = Directory.GetFiles(HeadlessEnvelopeSecretStore.VaultDirectory(home), "*.vault");
            Assert.Single(vaultFiles);
            var onDisk = File.ReadAllText(vaultFiles[0]);
            Assert.DoesNotContain(secretValue, onDisk, StringComparison.Ordinal);

            // Cross-partition AAD tampering: copying vault file to partB's slot must fail decryption (KEYCHAIN)!
            var partBHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ai.longe.test.svc\0" + partB)));
            File.Copy(vaultFiles[0], Path.Combine(HeadlessEnvelopeSecretStore.VaultDirectory(home), partBHash + ".vault"));
            var storeB = new HeadlessEnvelopeSecretStore(home, partB, "ai.longe.test.svc", readDenyCheck: () => true);
            Assert.Throws<DeskError>(() => storeB.Resolve());

            // Overly permissive key file (0644) -> immediately rejected!
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            Assert.False(storeA.Available);
            Assert.Throws<DeskError>(() => storeA.Resolve());
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // Symlink master key -> immediately rejected!
            var linkKey = Path.Combine(baseDir, "keys", "link.key");
            File.CreateSymbolicLink(linkKey, keyPath);
            var homeLink = Path.Combine(baseDir, "profile-link");
            Directory.CreateDirectory(homeLink);
            Assert.Throws<DeskError>(() => HeadlessEnvelopeSecretStore.Initialize(
                homeLink, linkKey, generateKeyIfMissing: false, readDenyCheck: () => true));

            // Systemd LoadCredentialEncrypted: works when CREDENTIALS_DIRECTORY/longe-master.key exists, fails closed without fallback when absent!
            var credDir = Path.Combine(baseDir, "systemd-creds");
            Directory.CreateDirectory(credDir);
            var sysKeyPath = Path.Combine(credDir, HeadlessEnvelopeSecretStore.SystemdCredentialName);
            File.Copy(keyPath, sysKeyPath);
            File.SetUnixFileMode(sysKeyPath, UnixFileMode.UserRead);

            var homeSys = Path.Combine(baseDir, "profile-systemd");
            Directory.CreateDirectory(homeSys);
            HeadlessEnvelopeSecretStore.Initialize(
                homeSys, null, useSystemdCredential: true, readDenyCheck: () => true,
                envReader: k => k == "CREDENTIALS_DIRECTORY" ? credDir : null);
            var sysStore = new HeadlessEnvelopeSecretStore(
                homeSys, partA, "ai.longe.test.svc", readDenyCheck: () => true,
                envReader: k => k == "CREDENTIALS_DIRECTORY" ? credDir : null);
            Assert.True(sysStore.Available);
            sysStore.Save(Encoding.UTF8.GetBytes("sk-systemd-secret"));
            Assert.Equal("sk-systemd-secret", Encoding.UTF8.GetString(sysStore.Resolve()));

            var sysStoreMissing = new HeadlessEnvelopeSecretStore(
                homeSys, partA, "ai.longe.test.svc", readDenyCheck: () => true,
                envReader: _ => null);
            Assert.False(sysStoreMissing.Available);
            Assert.Throws<DeskError>(() => sysStoreMissing.Resolve());

            // Backend switch records NeedsReentryServices instead of silently migrating secrets.
            var state1 = DeviceSecretFactory.InspectOrRecordBackendState(home, readDenyCheck: () => true);
            Assert.Equal(DeviceSecretFactory.BackendHeadlessEnvelope, state1.ActiveBackend);
            File.Delete(HeadlessEnvelopeSecretStore.ConfigFilePath(home));
            var state2 = DeviceSecretFactory.InspectOrRecordBackendState(home, readDenyCheck: () => true);
            Assert.NotEqual(DeviceSecretFactory.BackendHeadlessEnvelope, state2.ActiveBackend);
            Assert.Equal(DeviceSecretFactory.BackendHeadlessEnvelope, state2.PreviousBackend);
            Assert.NotNull(state2.NeedsReentryServices);
            Assert.NotEmpty(state2.NeedsReentryServices!);
        }
        finally
        {
            Cleanup(baseDir);
        }
    }

    // =========================================================================
    // 2. Real macOS/Linux Sandbox Read-Deny & Env Stripping Tests (D-115)
    // =========================================================================

    [Fact]
    public async Task CommandSandbox_DeniesReadingMasterKeyVaultAndCliAdminKeys_InBothWorkspaceAndFullModes()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        Assert.True(CommandSandbox.Available, "longe-command write sandbox must be available");
        Assert.True(CommandSandbox.ReadDenyAvailable, "longe-command --probe-read-deny must succeed on this host");

        var baseDir = NonTempBaseDir();
        var prevHome = DeviceSecretFactory.DefaultProfileHome;
        try
        {
            var profile = Path.Combine(baseDir, "profile");
            DevelopmentProfile.InitializeHost(profile);
            var masterKeyPath = Path.Combine(baseDir, "master.key");
            HeadlessEnvelopeSecretStore.Initialize(profile, masterKeyPath, generateKeyIfMissing: true);
            var vaultEntry = Path.Combine(HeadlessEnvelopeSecretStore.VaultDirectory(profile), "sample.vault");
            File.WriteAllText(vaultEntry, "SECRET_VAULT_MARKER_7741");
            var cliAdminPath = Path.Combine(profile, LocalAccess.CliAdminKeyFileName);
            File.WriteAllText(cliAdminPath, new string('c', 64));
            var ownerKeyPath = Path.Combine(profile, DevelopmentProfile.OwnerKey);
            var ownerKeyVal = File.ReadAllText(ownerKeyPath).Trim();
            var masterKeyVal = File.ReadAllText(masterKeyPath).Trim();

            var project = Path.Combine(baseDir, "proj");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "ok.txt"), "PUBLIC_PROJECT_OK");

            DeviceSecretFactory.ConfigureProfileHome(profile);
            var workdirId = LocalPathProbe.Inspect(project).Identity;

            // Workspace mode (projectRoot != null) denies on both systems. Full/relaxed mode (projectRoot == null) denies
            // on macOS only: Landlock rules are not installed there on Linux, a residual risk stated in R-76.
            foreach (var isFullMode in OperatingSystem.IsMacOS() ? new[] { false, true } : [false])
            {
                var psi = new ProcessStartInfo("/bin/bash")
                {
                    WorkingDirectory = project,
                    UseShellExecute = false,
                    ArgumentList =
                    {
                        "-c",
                        $"cat '{project}/ok.txt' && echo '|ENV='\"$CREDENTIALS_DIRECTORY$LONGE_CLI_ADMIN_KEY$LONGE_OWNER_KEY\"; " +
                        $"cat '{masterKeyPath}' 2>&1; echo \"|MK=$?\"; " +
                        $"cat '{vaultEntry}' 2>&1; echo \"|VK=$?\"; " +
                        $"cat '{ownerKeyPath}' 2>&1; echo \"|OK=$?\"; " +
                        $"cat '{cliAdminPath}' 2>&1; echo \"|CK=$?\""
                    }
                };
                psi.Environment["PATH"] = "/usr/bin:/bin";
                psi.Environment["CREDENTIALS_DIRECTORY"] = "/should/be/stripped";
                psi.Environment["LONGE_CLI_ADMIN_KEY"] = "should-be-stripped";
                psi.Environment["LONGE_OWNER_KEY"] = "should-be-stripped";

                await using var proc = new CommandProcess(
                    psi,
                    workdirId,
                    projectRoot: isFullMode ? null : project,
                    projectIdentity: isFullMode ? null : workdirId);
                proc.Start();
                var output = await proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync();

                // Project file readable; sensitive env vars strictly stripped!
                Assert.Contains("PUBLIC_PROJECT_OK", output);
                Assert.Contains("|ENV=\n", output.Replace("\r\n", "\n"));
                Assert.DoesNotContain("/should/be/stripped", output);

                // Every sensitive credential/vault file MUST be unreadable (non-zero exit & zero content leaked)!
                Assert.DoesNotContain(masterKeyVal, output);
                Assert.DoesNotContain("SECRET_VAULT_MARKER_7741", output);
                Assert.DoesNotContain(ownerKeyVal, output);
                Assert.DoesNotContain(new string('c', 64), output);
                Assert.DoesNotContain("|MK=0", output);
                Assert.DoesNotContain("|VK=0", output);
                Assert.DoesNotContain("|OK=0", output);
                Assert.DoesNotContain("|CK=0", output);
            }
        }
        finally
        {
            DeviceSecretFactory.ConfigureProfileHome(prevHome);
            Cleanup(baseDir);
        }
    }

    // =========================================================================
    // 3. Independent LocalCliAdmin (Q6) + Closed 7.2 Routes + Compromised Rotation
    // =========================================================================

    [Fact]
    public async Task LocalCliAdmin_AllowsClosed72Routes_DeniesOtherRoutesAndLg_AndRotatesOnCompromisedReset()
    {
        var baseDir = NonTempBaseDir();
        var prevHome = DeviceSecretFactory.DefaultProfileHome;
        try
        {
            var home = Path.Combine(baseDir, "profile");
            DevelopmentProfile.InitializeHost(home);
            var masterKey = Path.Combine(baseDir, "keys", "master.key");
            HeadlessEnvelopeSecretStore.Initialize(home, masterKey, generateKeyIfMissing: true, readDenyCheck: () => true);
            DeviceSecretFactory.ConfigureProfileHome(home);

            var projDir = Path.Combine(baseDir, "authorized-proj");
            Directory.CreateDirectory(projDir);
            var symProj = Path.Combine(baseDir, "sym-proj");
            Directory.CreateSymbolicLink(symProj, projDir);

            var access = new LocalAccess(home, TimeProvider.System, readDenyCheck: () => true);
            Assert.True(access.CliAdminEnabled);
            var cliAdminPath = Path.Combine(home, LocalAccess.CliAdminKeyFileName);
            var cliAdminKey1 = File.ReadAllText(cliAdminPath, Encoding.ASCII).Trim();
            var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            Assert.NotEqual(ownerKey, cliAdminKey1);

            await using var health = new StorageHealth(home);
            await using var runtime = new HostRuntime();
            await runtime.StartAsync();
            var settings = new ShellSettings(home);
            var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
            await using var center = new ApplicationCenter(home, runtime, services, health);
            await center.StartAsync();
            await using var cleaner = new StorageCleaner(home, health, settings,
                () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
                borrowDesk: services.BorrowWorkbenchDesk);
            await using var terminals = new TerminalHub([Environment.ProcessPath!]);
            await using var app = LocalServer.Create(access, 0, health);
            var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
            await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
            var daemonStore = new RemoteDaemonStore(home, TimeProvider.System, health);
            var memIdentitySecrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var storeDir = Path.Combine(home, "workbench-sessions-v1");
            Directory.CreateDirectory(storeDir);
            var deskBinding = new DeskBinding(
                "signed@owner", storeDir, 1, "pkg-m18-cli",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
                "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
            await using var desk = new AgentDesk(deskBinding, useBundledSkills: false, useWorkspaceTools: true);
            Func<(AgentDesk? Desk, IDisposable? Lease)> borrowDesk = () => (desk, null);

            await using var daemon = new RemoteDaemonService(
                daemonStore,
                new RemoteHostIdentityManager(home, TimeProvider.System, memIdentitySecrets.Open),
                TimeProvider.System,
                borrowDesk: borrowDesk,
                rotateCliAdminKey: () => access.RotateCliAdminKey());
            await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
            HostRoutes.MapAll(app, access, center, terminals, settings, new RailSettings(home), health, cleaner,
                new RearviewLedger(home, health), remoteStore, remoteTunnel, teams,
                borrowDesk: borrowDesk, remoteDaemon: daemon);

            await app.StartAsync();
            try
            {
                var addr = app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                {
                    BaseAddress = new Uri(addr)
                };

                Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string clientHeader, string token, object? body = null)
                {
                    var req = new HttpRequestMessage(method, path);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.Add("X-Longe-Client", clientHeader);
                    if (body is not null)
                        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                    return http.SendAsync(req);
                }

                // 1) Ordinary lg (owner.key) MUST be denied on /api/daemon & /api/projects (403 DENIED).
                using (var r = await SendAsync(HttpMethod.Get, "/api/daemon", "lg", ownerKey))
                    Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Get, "/api/projects", "lg", ownerKey))
                    Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

                // 2) LocalCliAdmin (cli-admin.key) MUST be denied on non-7.2 routes (/api/ticket, /api/state, /api/shutdown).
                using (var r = await SendAsync(HttpMethod.Post, "/api/ticket", "cli-admin", cliAdminKey1, new { }))
                    Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Get, "/api/state", "cli-admin", cliAdminKey1))
                    Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

                // 3) LocalCliAdmin succeeds on 7.2 closed routes: /api/daemon, /api/projects (rejecting symlink, /etc, profileHome), /api/models/providers.
                using (var r = await SendAsync(HttpMethod.Get, "/api/daemon", "cli-admin", cliAdminKey1))
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);

                using (var r = await SendAsync(HttpMethod.Post, "/api/projects", "cli-admin", cliAdminKey1, new { path = "/etc" }))
                    Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Post, "/api/projects", "cli-admin", cliAdminKey1, new { path = home }))
                    Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Post, "/api/projects", "cli-admin", cliAdminKey1, new { path = symProj }))
                    Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

                // Add real project, list it, then remove it.
                string wsId;
                using (var r = await SendAsync(HttpMethod.Post, "/api/projects", "cli-admin", cliAdminKey1, new { path = projDir }))
                {
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                    using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                    wsId = doc.RootElement.GetProperty("workspaceId").GetString()!;
                    Assert.False(string.IsNullOrWhiteSpace(wsId));
                }
                using (var r = await SendAsync(HttpMethod.Get, "/api/projects", "cli-admin", cliAdminKey1))
                {
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                    Assert.Contains(wsId, await r.Content.ReadAsStringAsync());
                }
                using (var r = await SendAsync(HttpMethod.Post, "/api/projects/remove", "cli-admin", cliAdminKey1, new { idOrPath = wsId }))
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);

                // Verify /api/models/providers succeeds via LocalCliAdmin (and ordinary lg is denied 403).
                using (var r = await SendAsync(HttpMethod.Get, "/api/models/providers", "cli-admin", cliAdminKey1))
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Get, "/api/models/providers", "lg", ownerKey))
                    Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

                // 4) Compromised reset rotates cli-admin.key -> old key immediately returns 401, new key works!
                await daemon.CompromisedResetAsync(confirmed: true);
                var cliAdminKey2 = File.ReadAllText(cliAdminPath, Encoding.ASCII).Trim();
                Assert.NotEqual(cliAdminKey1, cliAdminKey2);

                using (var r = await SendAsync(HttpMethod.Get, "/api/daemon", "cli-admin", cliAdminKey1))
                    Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
                using (var r = await SendAsync(HttpMethod.Get, "/api/daemon", "cli-admin", cliAdminKey2))
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            DeviceSecretFactory.ConfigureProfileHome(prevHome);
            Cleanup(baseDir);
        }
    }
}
