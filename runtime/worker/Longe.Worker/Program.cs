using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Secrets;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// D-20, D-88, #186, #188, #189.
// Entry point supporting normal HTTP server startup AND minimal zero-container local CLI subcommands:
// - `--doctor` / `doctor`: validates local SQLite store + KEK configuration.
// - `--smoke` / `smoke`: runs a self-contained loopback smoke verification without containers.

if (args.Any(a => a is "--doctor" or "doctor"))
{
    var exitCode = await WorkerLocalCli.RunDoctorAsync(args).ConfigureAwait(false);
    Environment.Exit(exitCode);
    return;
}

if (args.Any(a => a is "--smoke" or "smoke"))
{
    var exitCode = await WorkerLocalCli.RunSmokeAsync().ConfigureAwait(false);
    Environment.Exit(exitCode);
    return;
}

var builder = WebApplication.CreateBuilder(args);

var modelEndpointUrl = builder.Configuration["LongeWorker:ModelEndpointUrl"];
if (!string.IsNullOrWhiteSpace(modelEndpointUrl) && Uri.TryCreate(modelEndpointUrl, UriKind.Absolute, out var modelUri))
    builder.Services.AddSingleton<Longe.Agent.Core.ICoreModelClient>(new Longe.Worker.Sessions.HttpCoreModelClient(modelUri));

builder.Services.AddLongeWorker(options =>
{
    var dbPath = builder.Configuration["LongeWorker:SqliteDbPath"];
    if (!string.IsNullOrWhiteSpace(dbPath))
        options.Storage.SqliteDbPath = dbPath;

    var mountedKey = builder.Configuration["LongeWorker:MountedKeyFilePath"];
    if (!string.IsNullOrWhiteSpace(mountedKey))
        options.KeyEncryption.MountedKeyFilePath = mountedKey;

    if (bool.TryParse(builder.Configuration["LongeWorker:IsProduction"], out var isProd))
        options.KeyEncryption.IsProduction = isProd;

    // R-1: only a development host may fall back to an ephemeral random signing key;
    // every other environment must supply LongeWorker:SigningKeyBase64 (>= 32 bytes) or startup fails.
    options.Auth.RequireConfiguredSigningKey = !builder.Environment.IsDevelopment();

    var signingKeyB64 = builder.Configuration["LongeWorker:SigningKeyBase64"];
    if (!string.IsNullOrWhiteSpace(signingKeyB64))
        options.Auth.SigningKeyBytes = Convert.FromBase64String(signingKeyB64.Trim());

    // S-14, A-18: Worker public origin (the only basis of the same-origin embed exemption; Host header is never trusted).
    var publicOrigin = builder.Configuration["LongeWorker:PublicOrigin"];
    if (!string.IsNullOrWhiteSpace(publicOrigin))
    {
        if (!Longe.Worker.Embed.WorkerEmbedAuthService.TryNormalizeOrigin(publicOrigin, out var normalizedPublicOrigin))
            throw new InvalidOperationException("LongeWorker:PublicOrigin must be an exact http(s)://host[:port] origin.");
        options.Auth.WorkerPublicOrigin = normalizedPublicOrigin;
    }

    // S-14, R-1: registered embed host clients — each with its own ticket secret and owned tenants:
    //   LongeWorker:EmbedClients:<clientAppId>:SecretBase64 = <base64, >= 32 bytes>
    //   LongeWorker:EmbedClients:<clientAppId>:Tenants      = "tenant-a,tenant-b" (or Tenants:0, Tenants:1, ...)
    foreach (var clientSection in builder.Configuration.GetSection("LongeWorker:EmbedClients").GetChildren())
    {
        var secretB64 = clientSection["SecretBase64"];
        if (string.IsNullOrWhiteSpace(secretB64))
            throw new InvalidOperationException($"LongeWorker:EmbedClients:{clientSection.Key}:SecretBase64 is required.");
        var tenantsSection = clientSection.GetSection("Tenants");
        var tenants = tenantsSection.GetChildren().Any()
            ? tenantsSection.GetChildren().Select(c => c.Value ?? string.Empty)
            : (tenantsSection.Value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        options.Auth.RegisterEmbedClient(clientSection.Key, Convert.FromBase64String(secretB64.Trim()), tenants);
    }

    if (int.TryParse(builder.Configuration["LongeWorker:EmbedSessionLifetimeSeconds"], out var embedSecs) && embedSecs > 0)
        options.Auth.EmbedSessionLifetime = TimeSpan.FromSeconds(embedSecs);

    var tokenExchangeUrl = builder.Configuration["LongeWorker:TokenExchangeEndpointUrl"];
    if (!string.IsNullOrWhiteSpace(tokenExchangeUrl) && Uri.TryCreate(tokenExchangeUrl, UriKind.Absolute, out var teUri))
        options.TokenExchange.ExchangeEndpoint = teUri;

    // S-12, R-11: employment verification and the routine scheduler.
    WorkerRoutineConfiguration.Apply(options, builder.Configuration, builder.Environment.IsDevelopment());
});

var app = builder.Build();

// Ensure SQLite schema is initialized at startup (D-20 zero-container ready).
await app.Services.GetRequiredService<IWorkerStore>().InitializeAsync();

app.MapLongeWorkerEndpoints();
app.Run();

public partial class Program;

internal static class WorkerLocalCli
{
    public static async Task<int> RunDoctorAsync(string[] args)
    {
        var dbPath = ExtractOption(args, "--db") ?? Path.Combine(Path.GetTempPath(), $"longe-worker-doctor-{Guid.NewGuid():N}.db");
        var keyFile = ExtractOption(args, "--kek-file");
        var isProd = args.Contains("--production", StringComparer.OrdinalIgnoreCase);
        var tempDb = ExtractOption(args, "--db") is null;

        try
        {
            var kekOpts = new WorkerKeyEncryptionOptions
            {
                IsProduction = isProd,
                MountedKeyFilePath = keyFile
            };
            var kek = WorkerKekProviderFactory.ResolveFromOptions(kekOpts);

            using var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath });
            await store.InitializeAsync().ConfigureAwait(false);
            var tenant = await store.EnsureTenantAsync("doctor-tenant").ConfigureAwait(false);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command = "doctor",
                status = "ok",
                sqliteProvider = store.Provider.ToString().ToLowerInvariant(),
                kekId = kek.KeyId,
                productionGuard = isProd,
                tenantRevision = tenant.ConfigRevision
            }, CoreDigest.Json));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                command = "doctor",
                status = "failed",
                error = ex.Message
            }, CoreDigest.Json));
            return 1;
        }
        finally
        {
            if (tempDb)
                CleanupSqlite(dbPath);
        }
    }

    public static async Task<int> RunSmokeAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"longe-worker-smoke-{Guid.NewGuid():N}.db");
        WebApplication? app = null;

        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Smoke" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddSingleton<ICoreModelClient>(new SmokeEchoModelClient());
            builder.Services.AddSingleton<ITokenExchangeClient>(new SmokeTokenExchangeClient());
            builder.Services.AddLongeWorker(opt =>
            {
                opt.Storage.SqliteDbPath = dbPath;
            });

            app = builder.Build();
            var store = app.Services.GetRequiredService<IWorkerStore>();
            await store.InitializeAsync().ConfigureAwait(false);
            app.MapLongeWorkerEndpoints();
            await app.StartAsync().ConfigureAwait(false);

            var baseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
            using var http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };

            // 1. Healthz
            using var healthResp = await http.GetAsync("/healthz").ConfigureAwait(false);
            healthResp.EnsureSuccessStatusCode();

            // 2. Seed tenant account & issue tokens
            await store.UpsertAccountAsync("smoke-tenant", "emp-smoke", WorkerAccountStatus.Active, authGeneration: 1).ConfigureAwait(false);
            var jwt = app.Services.GetRequiredService<JwtTokenService>();
            var adminToken = jwt.IssueAdminPlaneToken(WorkerAdminKind.TenantAdmin, "admin-smoke", "smoke-tenant", TimeSpan.FromMinutes(5));
            var dataToken = jwt.IssueDataPlaneToken("smoke-tenant", "smoke-client", "emp-smoke", authGeneration: 1, TimeSpan.FromMinutes(5));

            // 3. Blind secret vault write + status check (never echoes plaintext)
            using (var secResp = await SendJsonAsync(http, HttpMethod.Put, "/admin/v1/tenants/smoke-tenant/secrets/primary-key", adminToken, new { value = "sk-smoke-blind-secret" }).ConfigureAwait(false))
            {
                secResp.EnsureSuccessStatusCode();
                var body = await secResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (body.Contains("sk-smoke-blind-secret", StringComparison.Ordinal))
                    throw new InvalidOperationException("Smoke failed: plaintext secret echoed!");
            }

            // 4. Profile publish + Layer 0 immutability rejection
            using (var l0Resp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/profiles/default/publish", adminToken, new { clearLayer0 = true }).ConfigureAwait(false))
            {
                if ((int)l0Resp.StatusCode != 400)
                    throw new InvalidOperationException($"Smoke failed: expected 400 LAYER0_IMMUTABLE, got {l0Resp.StatusCode}");
            }

            using (var pubResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/profiles/default/publish", adminToken, new
            {
                layer1Prompt = "You are a smoke-test enterprise assistant.",
                allowedModelAliases = new[] { "internal-default" }
            }).ConfigureAwait(false))
            {
                pubResp.EnsureSuccessStatusCode();
            }

            // 5. Skill import + stale catalog rejection
            using (var skillResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/skills", adminToken, new
            {
                skillId = "weekly-report",
                name = "Weekly Report",
                version = "1.0.0",
                description = "Format weekly summaries.",
                triggerMode = "manual",
                content = "# Weekly Report\nSummarize cleanly."
            }).ConfigureAwait(false))
            {
                skillResp.EnsureSuccessStatusCode();
            }

            // 6. Create session & verify stale skill catalog rejected while valid turn succeeds
            string sessionId;
            using (var sessResp = await SendJsonAsync(http, HttpMethod.Post, "/v1/sessions", dataToken, new { title = "Smoke Session" }).ConfigureAwait(false))
            {
                sessResp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await sessResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
            }

            using (var staleResp = await SendJsonAsync(http, HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", dataToken, new
            {
                requestId = "smoke-stale-1",
                userText = "hello",
                skillCatalogRevision = 999,
                selectedSkillIds = new[] { "weekly-report" }
            }).ConfigureAwait(false))
            {
                if ((int)staleResp.StatusCode != 409)
                    throw new InvalidOperationException($"Smoke failed: expected 409 STALE_SKILL_CATALOG, got {staleResp.StatusCode}");
            }

            using (var turnResp = await SendJsonAsync(http, HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", dataToken, new
            {
                requestId = "smoke-ok-1",
                userText = "ping smoke"
            }).ConfigureAwait(false))
            {
                if ((int)turnResp.StatusCode != 202)
                    throw new InvalidOperationException($"Smoke failed: expected 202 Accepted, got {turnResp.StatusCode}");
            }

            // 7. Suspend -> old token rejected -> Restore (gen=2) -> Offboard -> Restore rejected (409)
            using (var suspResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/accounts/emp-smoke/suspend", adminToken, new { }).ConfigureAwait(false))
                suspResp.EnsureSuccessStatusCode();

            using (var blockedResp = await SendJsonAsync(http, HttpMethod.Get, "/v1/sessions", dataToken, null).ConfigureAwait(false))
            {
                if ((int)blockedResp.StatusCode != 401)
                    throw new InvalidOperationException($"Smoke failed: expected 401 after suspend, got {blockedResp.StatusCode}");
            }

            using (var restResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/accounts/emp-smoke/restore", adminToken, new { }).ConfigureAwait(false))
                restResp.EnsureSuccessStatusCode();

            using (var offResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/accounts/emp-smoke/offboard", adminToken, new { }).ConfigureAwait(false))
                offResp.EnsureSuccessStatusCode();

            using (var irrevResp = await SendJsonAsync(http, HttpMethod.Post, "/admin/v1/tenants/smoke-tenant/accounts/emp-smoke/restore", adminToken, new { }).ConfigureAwait(false))
            {
                if ((int)irrevResp.StatusCode != 409)
                    throw new InvalidOperationException($"Smoke failed: expected 409 ACCOUNT_OFFBOARDED_IRREVERSIBLE, got {irrevResp.StatusCode}");
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command = "smoke",
                status = "pass",
                checks = new[]
                {
                    "healthz",
                    "blind_secret_vault",
                    "layer0_immutability_and_profile_publish",
                    "skill_catalog_and_stale_rejection",
                    "session_turn_execution",
                    "account_suspend_restore_offboard_irreversible"
                }
            }, CoreDigest.Json));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { command = "smoke", status = "failed", error = ex.Message }, CoreDigest.Json));
            return 1;
        }
        finally
        {
            if (app is not null)
            {
                await app.StopAsync().ConfigureAwait(false);
                await app.DisposeAsync().ConfigureAwait(false);
            }
            CleanupSqlite(dbPath);
        }
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient http, HttpMethod method, string path, string bearer, object? body)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: CoreDigest.Json);
        return await http.SendAsync(req).ConfigureAwait(false);
    }

    private static string? ExtractOption(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static void CleanupSqlite(string dbPath)
    {
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
                // Ignore temp file cleanup error.
            }
        }
    }

    private sealed class SmokeEchoModelClient : ICoreModelClient
    {
        public async Task<CoreModelResponse> CompleteAsync(CoreModelRequest request, Func<string, CancellationToken, Task> onTextDelta, CancellationToken ct = default)
        {
            var reply = $"smoke-ok:{request.Messages[^1].Content}";
            await onTextDelta(reply, ct).ConfigureAwait(false);
            return new CoreModelResponse(reply, [], new CoreModelUsage(8, 4));
        }
    }

    private sealed class SmokeTokenExchangeClient : ITokenExchangeClient
    {
        public Task<TokenExchangeResult> ExchangeAsync(TokenExchangeRequest request, CancellationToken ct = default) =>
            Task.FromResult(TokenExchangeResult.Ok($"smoke-sut-{request.AccountId}", DateTimeOffset.UtcNow.AddSeconds(30)));
    }
}
