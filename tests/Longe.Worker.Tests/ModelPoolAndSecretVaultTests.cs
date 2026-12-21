using System.Net;
using System.Security.Cryptography;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// A-10, S-9, R-4 §2, R-7 §1/§4, R-8 §1, D-88.
// Envelope-encrypted blind secret vault + Unified Model Pool:
// - Production mode forbids environment-variable KEK fallback (`PRODUCTION_ENV_KEK_FORBIDDEN`)
// - MountedKeyFileKekProvider + AES-256-GCM envelope encryption + (TenantId, AccountId, Slot) AAD isolation
// - Zero plaintext secret or internal endpoint URL echo in responses, traces, audit logs, or errors
// - Alias effective egress trust auto-computed as minimum across backing sources; manual upward inflation rejected
// - Primary source rate-limit failover re-checks per-actual-source egress watermark, skipping external backup (0 bytes sent)
// - Disabling provider, rotating secret slot, or tightening source egress cancels active in-flight calls immediately!
public sealed class ModelPoolAndSecretVaultTests
{
    [Fact]
    public async Task A10_EnvelopeSecretVault_ProductionForbidsEnvKek_AadIsolatesTenants_AndZeroPlaintextLeak()
    {
        // (1) Production mode MUST reject env-var KEK fallback (R-8 §1)!
        var prodEnvEx = Assert.Throws<AgentCoreException>(() =>
            WorkerKekProviderFactory.ResolveFromOptions(
                new WorkerKeyEncryptionOptions
                {
                    IsProduction = true,
                    EnvFallbackVariableName = "LONGE_WORKER_KEK"
                },
                envReader: _ => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.Equal("PRODUCTION_ENV_KEK_FORBIDDEN", prodEnvEx.Code);

        var prodMissingFileEx = Assert.Throws<AgentCoreException>(() =>
            WorkerKekProviderFactory.ResolveFromOptions(
                new WorkerKeyEncryptionOptions { IsProduction = true },
                envReader: _ => null));
        Assert.Equal("PRODUCTION_ENV_KEK_FORBIDDEN", prodMissingFileEx.Code);

        // (2) Production mode succeeds with a restricted mounted 32-byte key file!
        var keyPath = Path.Combine(Path.GetTempPath(), $"longe-kek-{Guid.NewGuid():N}.key");
        var dbPath = Path.Combine(Path.GetTempPath(), $"longe-vault-{Guid.NewGuid():N}.db");
        try
        {
            await File.WriteAllBytesAsync(keyPath, RandomNumberGenerator.GetBytes(32));
            var kek = WorkerKekProviderFactory.ResolveFromOptions(
                new WorkerKeyEncryptionOptions { IsProduction = true, MountedKeyFilePath = keyPath },
                envReader: _ => null);
            Assert.IsType<MountedKeyFileKekProvider>(kek);

            using var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath });
            await store.InitializeAsync();
            var vault = new EnvelopeSecretVault(store, kek, new WorkerActiveCallRegistry());

            var scopeA = new SecretScope("tenant-a", "_tenant", "openai-prod");
            const string rawSecret = "sk-TOP-SECRET-KEY-987654321";
            await vault.SetSecretAsync(scopeA, CoreDigest.Utf8.GetBytes(rawSecret));

            // Ciphertext stored in SQLite is envelope-encrypted (NEVER contains plaintext)!
            var rawRow = await store.GetEncryptedSecretAsync("tenant-a", "_tenant", "openai-prod");
            Assert.NotNull(rawRow);
            Assert.DoesNotContain(rawSecret, Convert.ToBase64String(rawRow!.Ciphertext));

            // Blind usage decrypts inside callback and redacts any secret echoed into exceptions!
            var len = await vault.UseSecretAsync(scopeA, s => Task.FromResult(s.Length));
            Assert.Equal(rawSecret.Length, len);

            var leakedEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                vault.UseSecretAsync<int>(scopeA, s => throw new InvalidOperationException($"upstream failed with key {s}")));
            Assert.DoesNotContain(rawSecret, leakedEx.Message);
            Assert.Contains("[REDACTED_SECRET]", leakedEx.Message);

            // (3) AAD isolation: copying encrypted row to tenant-b MUST fail AES-GCM tag verification!
            await store.UpsertEncryptedSecretAsync(rawRow with { TenantId = "tenant-b" });
            var aadEx = await Assert.ThrowsAsync<AgentCoreException>(() =>
                vault.UseSecretAsync(new SecretScope("tenant-b", "_tenant", "openai-prod"), s => Task.FromResult(s)));
            Assert.Equal("SECRET_AAD_MISMATCH", aadEx.Code);
        }
        finally
        {
            foreach (var p in new[] { keyPath, dbPath, dbPath + "-wal", dbPath + "-shm" })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact]
    public async Task A10_ModelPool_RejectsAliasTrustInflation_FailoverSkipsExternalOnHighSens_AndImmediateCancelOnDisableRotateTighten()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        const string internalSecret = "sk-INTERNAL-ONLY-KEY-55555";
        const string externalSecret = "sk-EXTERNAL-BYOK-KEY-77777";
        const string internalUrl = "https://secret-llm.corp.internal:8443/v1";
        const string externalUrl = "https://api.external-vendor.example/v1";

        // Store blind secrets — verify responses NEVER echo plaintext!
        using (var s1 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/secrets/slot-internal", adminToken, new { value = internalSecret }))
        {
            Assert.Equal(HttpStatusCode.OK, s1.StatusCode);
            Assert.DoesNotContain(internalSecret, await s1.Content.ReadAsStringAsync());
        }
        using (var s2 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/secrets/slot-external", adminToken, new { value = externalSecret }))
        {
            Assert.Equal(HttpStatusCode.OK, s2.StatusCode);
            Assert.DoesNotContain(externalSecret, await s2.Content.ReadAsStringAsync());
        }

        // Register providers — verify admin responses NEVER echo internal URL or secrets!
        using (var p1 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/providers/prov-internal", adminToken, new
        {
            templateId = "openai-compatible",
            displayName = "Internal Enterprise LLM",
            endpointUrl = internalUrl,
            secretSlot = "slot-internal",
            enabled = true
        }))
        {
            Assert.Equal(HttpStatusCode.OK, p1.StatusCode);
            var raw = await p1.Content.ReadAsStringAsync();
            Assert.DoesNotContain(internalUrl, raw);
            Assert.DoesNotContain(internalSecret, raw);
        }

        using (var p2 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/providers/prov-external", adminToken, new
        {
            templateId = "openai-compatible",
            displayName = "External Backup LLM",
            endpointUrl = externalUrl,
            secretSlot = "slot-external",
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, p2.StatusCode);

        // Register sources: primary = InternalOnly (priority 1), backup = ExternalByok (priority 2)
        using (var src1 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/sources/src-internal", adminToken, new
        {
            providerId = "prov-internal",
            modelName = "corp-internal-70b",
            egressTrustLevel = "internalOnly",
            effectiveMaxInputBytes = 128 * 1024,
            priority = 1,
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, src1.StatusCode);

        using (var src2 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/sources/src-external", adminToken, new
        {
            providerId = "prov-external",
            modelName = "ext-backup-model",
            egressTrustLevel = "externalByok",
            effectiveMaxInputBytes = 128 * 1024,
            priority = 2,
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, src2.StatusCode);

        // (1) Attempting to manually inflate alias egress trust to `internalOnly` MUST be REJECTED (R-7 §1, A-10)!
        using (var inflate = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/aliases/smart-route", adminToken, new
        {
            displayName = "Smart Route",
            sourceIds = new[] { "src-internal", "src-external" },
            requestedEgressTrustLevel = "internalOnly"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(inflate))
        {
            Assert.Equal(HttpStatusCode.BadRequest, inflate.StatusCode);
            Assert.Equal("ALIAS_TRUST_CANNOT_BE_INFLATED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Valid alias creation auto-computes effective trust = ExternalByok / Public (minimum across sources)!
        using (var okAlias = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/aliases/smart-route", adminToken, new
        {
            displayName = "Smart Route",
            sourceIds = new[] { "src-internal", "src-external" }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(okAlias))
        {
            Assert.Equal(HttpStatusCode.OK, okAlias.StatusCode);
            Assert.Equal("externalByok", doc.RootElement.GetProperty("effectiveEgressTrust").GetString());
            Assert.Equal("public", doc.RootElement.GetProperty("effectiveMaxSensitivity").GetString());
        }

        // Data-plane GET /v1/models and Admin GET /providers + /audit NEVER leak secrets or internal URLs!
        using (var dpModels = await host.SendAsync(HttpMethod.Get, "/v1/models", jiaToken))
        {
            var raw = await dpModels.Content.ReadAsStringAsync();
            Assert.Contains("smart-route", raw);
            Assert.DoesNotContain(internalSecret, raw);
            Assert.DoesNotContain(externalSecret, raw);
            Assert.DoesNotContain(internalUrl, raw);
            Assert.DoesNotContain(externalUrl, raw);
        }

        using (var auditResp = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/audit", adminToken))
        {
            var raw = await auditResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(internalSecret, raw);
            Assert.DoesNotContain(externalSecret, raw);
            Assert.DoesNotContain(internalUrl, raw);
        }

        // (2) Primary rate-limit failover on a Secret session:
        // Primary (`src-internal`) returns 429 transient error -> router evaluates `src-external` (`ExternalByok`),
        // re-checks CanEgress(Secret, Public, false) == false -> SKIPS `src-external` (0 calls!) -> EGRESS_WATERMARK_BLOCKED!
        var secretSession = await host.CreateSessionAsync(jiaToken, title: "High Sens Smart Route", initialWatermark: SensitivityLevel.Secret);
        var attemptedSources = new List<string>();
        host.ModelClient.SetHandler((_, _, _) =>
        {
            var ctx = ModelSourceExecutionScope.Current!;
            attemptedSources.Add(ctx.SourceId);
            if (ctx.SourceId == "src-internal")
                throw new ModelSourceTransientException("RATE_LIMITED", "429 Too Many Requests", 429);
            return Task.FromResult(new CoreModelResponse("SHOULD_NEVER_REACH_EXTERNAL", [], new CoreModelUsage(1, 1)));
        });

        using (var subFailover = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{secretSession}/turns", jiaToken, new
        {
            requestId = "req-a10-failover",
            userText = "高敏数据测试切源重判",
            modelAlias = "smart-route"
        })) Assert.Equal(HttpStatusCode.Accepted, subFailover.StatusCode);

        var failoverFrames = await host.ReadSseUntilAsync(jiaToken, secretSession, 0, f => f.EventType == "turn.failed");
        var failedEvt = failoverFrames.Single(f => f.EventType == "turn.failed");
        Assert.Contains("EGRESS_WATERMARK_BLOCKED", failedEvt.DataJson);
        Assert.DoesNotContain(internalSecret, failedEvt.DataJson);
        Assert.DoesNotContain(internalUrl, failedEvt.DataJson);
        // Strictly tried ONLY `src-internal`; ZERO bytes sent to `src-external`!
        Assert.Equal(new[] { "src-internal" }, attemptedSources);

        // (3) Immediate in-flight cancellation on (a) Provider Disable, (b) Secret Rotation, (c) Source Egress Tightening!
        await VerifyImmediateInFlightCancelAsync(
            host, jiaToken, adminToken, "cancel-provider", "PROVIDER_DISABLED",
            () => host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/model-pool/providers/prov-internal/disable", adminToken, new { }));

        // Re-enable provider for secret rotation test
        using (var reEnable = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/model-pool/providers/prov-internal/enable", adminToken, new { }))
            Assert.Equal(HttpStatusCode.OK, reEnable.StatusCode);

        await VerifyImmediateInFlightCancelAsync(
            host, jiaToken, adminToken, "cancel-rotate", "SECRET_ROTATED",
            () => host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/secrets/slot-internal/rotate", adminToken, new { value = "sk-ROTATED-NEW-KEY-99999" }));

        await VerifyImmediateInFlightCancelAsync(
            host, jiaToken, adminToken, "cancel-egress", "SOURCE_EGRESS_TIGHTENED",
            () => host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/sources/src-internal", adminToken, new
            {
                providerId = "prov-internal",
                modelName = "corp-internal-70b",
                egressTrustLevel = "externalByok", // Tightened from InternalOnly -> ExternalByok!
                effectiveMaxInputBytes = 128 * 1024,
                priority = 1,
                enabled = true
            }));
    }

    private static async Task VerifyImmediateInFlightCancelAsync(
        WorkerTestHost host,
        string jiaToken,
        string adminToken,
        string reqSuffix,
        string expectedReasonCode,
        Func<Task<HttpResponseMessage>> triggerAdminTightening)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new CoreModelResponse("never", [], new CoreModelUsage(1, 1));
        });

        var sess = await host.CreateSessionAsync(jiaToken, title: $"Cancel {reqSuffix}", initialWatermark: SensitivityLevel.Secret);
        using (var sub = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sess}/turns", jiaToken, new
        {
            requestId = $"req-{reqSuffix}",
            userText = "长调用测试立即中止",
            modelAlias = "smart-route"
        })) Assert.Equal(HttpStatusCode.Accepted, sub.StatusCode);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var adminResp = await triggerAdminTightening())
            Assert.Equal(HttpStatusCode.OK, adminResp.StatusCode);

        var frames = await host.ReadSseUntilAsync(jiaToken, sess, 0, f => f.EventType is "turn.failed" or "turn.stopped");
        var terminal = frames.Last();
        Assert.Equal("turn.failed", terminal.EventType);
        Assert.Contains(expectedReasonCode, terminal.DataJson);
    }
}
