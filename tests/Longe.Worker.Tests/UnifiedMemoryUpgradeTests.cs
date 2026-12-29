using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Longe.Worker.Tests;

// M11 (#216), D-102, Memory R-1..R-8, S-1..S-10, A-2..A-12.
// End-to-end acceptance suite for the upgraded server Worker unified memory engine:
// - Zero-loss idempotent M10 -> M11 SQLite forward migration (A-12);
// - Hard (Tenant, ClientApp, Account) memory/candidate/archive/vector isolation vs crossClientSessionRead past-session search (A-2, A-10);
// - KV-Cache-friendly static System Prompt invariance, reference-only hash-chain snapshots (zero prose), unified live eviction,
//   compaction dedup reset, and cold-review stripping (A-3, A-4, A-5, A-6);
// - Dual-track `propose_memory` (3/turn, 50/partition CANDIDATE_QUEUE_FULL without silent eviction, external-origin warning,
//   user-only monotonic-floor promote) (A-7, A-8);
// - Conservative consolidation, 30-day soft archive LIFO/manual-edit diff restore, and offboarding physical purge (A-11);
// - Optional loopback HTTP embedding provider: (provider, model, dim) version isolation, RRF fusion, Turn-1 high-sensitivity
//   input/attachment zero-egress watermark gate, and HTTP 500 / timeout lexical fallback (A-12).
public sealed class UnifiedMemoryUpgradeTests
{
    [Fact]
    public async Task A12_LegacyM10SqliteForwardMigration_PreservesAllMemoriesAndBackfillsTokensIdempotently()
    {
        var legacyDbPath = Path.Combine(Path.GetTempPath(), $"longe-m10-legacy-{Guid.NewGuid():N}.db");
        try
        {
            // (1) Construct a genuine M10 SQLite database BEFORE M11 columns or candidate/vector tables exist.
            await using (var conn = new SqliteConnection($"Data Source={legacyDbPath};Mode=ReadWriteCreate"))
            {
                await conn.OpenAsync();
                await using var ddl = conn.CreateCommand();
                ddl.CommandText = """
                    CREATE TABLE tenants (
                        tenant_id TEXT PRIMARY KEY,
                        cross_client_session_read INTEGER NOT NULL DEFAULT 0,
                        personal_mcp_enabled INTEGER NOT NULL DEFAULT 0,
                        config_revision INTEGER NOT NULL DEFAULT 1,
                        updated_at_utc TEXT NOT NULL
                    );
                    CREATE TABLE accounts (
                        tenant_id TEXT NOT NULL,
                        account_id TEXT NOT NULL,
                        status TEXT NOT NULL DEFAULT 'active',
                        auth_generation INTEGER NOT NULL DEFAULT 1,
                        auto_save_memory INTEGER NOT NULL DEFAULT 1,
                        data_retained INTEGER NOT NULL DEFAULT 1,
                        updated_at_utc TEXT NOT NULL,
                        PRIMARY KEY (tenant_id, account_id)
                    );
                    CREATE TABLE memories (
                        memory_id TEXT PRIMARY KEY,
                        tenant_id TEXT NOT NULL,
                        client_app_id TEXT NOT NULL,
                        account_id TEXT NOT NULL,
                        content TEXT NOT NULL,
                        source_session_id TEXT NULL,
                        source_seq INTEGER NULL,
                        sensitivity_level INTEGER NOT NULL DEFAULT 0,
                        auto_saved INTEGER NOT NULL DEFAULT 0,
                        undone INTEGER NOT NULL DEFAULT 0,
                        created_at_utc TEXT NOT NULL,
                        updated_at_utc TEXT NOT NULL
                    );
                    INSERT INTO tenants VALUES ('tenant-a', 0, 0, 1, '2026-12-01T00:00:00.0000000Z');
                    INSERT INTO accounts VALUES ('tenant-a', 'emp-legacy', 'active', 1, 1, 1, '2026-12-01T00:00:00.0000000Z');
                    INSERT INTO memories VALUES (
                        'mem_legacy_01', 'tenant-a', 'client-a', 'emp-legacy',
                        '财务周报必须附带同比环比差异表', 'ses_old_1', 3, 1, 1, 0,
                        '2026-12-01T08:00:00.0000000Z', '2026-12-01T08:00:00.0000000Z'
                    );
                    INSERT INTO memories VALUES (
                        'mem_legacy_02', 'tenant-a', 'client-a', 'emp-legacy',
                        '对外邮件落款使用简体中文署名', NULL, NULL, 0, 0, 0,
                        '2026-12-02T09:00:00.0000000Z', '2026-12-02T09:00:00.0000000Z'
                    );
                    """;
                await ddl.ExecuteNonQueryAsync();
            }

            // (2) Boot M11 Worker against the M10 SQLite file and run InitializeAsync twice (idempotency check).
            await using var host = await WorkerTestHost.StartAsync(
                configureWorker: opt => opt.Storage.SqliteDbPath = legacyDbPath);
            await host.Store.InitializeAsync();

            var token = host.IssueDataToken("tenant-a", "client-a", "emp-legacy");

            // (3) Verify zero data loss & full provenance preservation via both HTTP API and IMemoryStorePort.
            using (var resp = await host.SendAsync(HttpMethod.Get, "/v1/memories", token))
            using (var doc = await WorkerTestHost.ParseJsonAsync(resp))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var arr = doc.RootElement.EnumerateArray().ToArray();
                Assert.Equal(2, arr.Length);
                var m1 = Assert.Single(arr, x => x.GetProperty("memoryId").GetString() == "mem_legacy_01");
                Assert.Equal("财务周报必须附带同比环比差异表", m1.GetProperty("content").GetString());
                Assert.Equal("ses_old_1", m1.GetProperty("sourceSessionId").GetString());
                Assert.Equal(3, m1.GetProperty("sourceSeq").GetInt64());
                Assert.True(m1.GetProperty("autoSaved").GetBoolean());
            }

            var unified1 = await host.Store.UnifiedMemories.GetMemoryByIdAsync("mem_legacy_01");
            Assert.NotNull(unified1);
            Assert.Equal(MemoryLifecycleStatus.Active, unified1!.Status);
            Assert.Equal(MemoryContentDigest.ComputeSha256("财务周报必须附带同比环比差异表"), unified1.ContentSha256);
            Assert.False(string.IsNullOrWhiteSpace(unified1.TokensText));

            // (4) Verify migrated legacy memory is immediately lexically recalled in a live M11 turn!
            var sid = await host.CreateSessionAsync(token, title: "迁移后周报");
            using (var turn = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
                new { requestId = "req-mig-1", userText = "帮我起草本周财务周报" }))
                Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
            await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed");

            var req = Assert.Single(host.ModelClient.CapturedRequests);
            Assert.DoesNotContain("<personal_memory", req.SystemPrompt);
            Assert.Contains("财务周报必须附带同比环比差异表", string.Join("\n", req.Messages.Select(m => m.Content)));
        }
        finally
        {
            foreach (var p in new[] { legacyDbPath, legacyDbPath + "-wal", legacyDbPath + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }

    [Fact]
    public async Task A2_A10_CrossClientMemoryHardIsolation_WhilePastSessionSearchHonorsCrossClientReadAndTagsOrigin()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var tokenA = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var tokenB = host.IssueDataToken("tenant-a", "client-b", "emp-jia");

        // Enable crossClientSessionRead = true for tenant-a!
        using (var pol = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/cross-client-session-read", adminToken,
            new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, pol.StatusCode);

        // Seed memory & candidate & sessions in client-a.
        using (var m = await host.SendAsync(HttpMethod.Post, "/v1/memories", tokenA,
            new { content = "CLIENT_A_SECRET_MEMORY_偏好", category = "preference", pinned = true }))
            Assert.Equal(HttpStatusCode.Created, m.StatusCode);

        // Client A normal session (public), high-sensitivity session (secret), and incognito session.
        var sesAPub = await host.CreateSessionAsync(tokenA, title: "客户A公开项目复盘");
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sesAPub}/turns", tokenA,
            new { requestId = "ca-1", userText = "我们完成了极光网关灰度发布方案验证" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(tokenA, sesAPub, 0, f => f.EventType == "turn.completed");

        var sesASecret = await host.CreateSessionAsync(tokenA, title: "客户A机密薪酬", initialWatermark: SensitivityLevel.Secret);
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sesASecret}/turns", tokenA,
            new { requestId = "ca-2", userText = "极光网关机密预算 888 万" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(tokenA, sesASecret, 0, f => f.EventType == "turn.completed");

        var sesAIncog = await host.CreateSessionAsync(tokenA, title: "客户A无痕", incognito: true);
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sesAIncog}/turns", tokenA,
            new { requestId = "ca-3", userText = "极光网关无痕草稿绝不可检索" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(tokenA, sesAIncog, 0, f => f.EventType == "turn.completed");

        // (1) Hard memory isolation: client-b sees ZERO of client-a's memories even with crossClientSessionRead=true!
        using (var listB = await host.SendAsync(HttpMethod.Get, "/v1/memories", tokenB))
        using (var doc = await WorkerTestHost.ParseJsonAsync(listB))
            Assert.Empty(doc.RootElement.EnumerateArray());

        // (2) In client-b targeting external-cloud (max Public), invoke `search_past_sessions("极光网关")`:
        // - MUST return sesAPub tagged with originClientAppId="client-a";
        // - MUST skip sesASecret (skippedHighSensitivitySessions == 1) and NEVER leak its content;
        // - MUST exclude sesAIncog completely;
        // - MUST NOT inject client-a's pinned memory into client-b!
        host.ModelClient.ClearCaptured();
        var sesB = await host.CreateSessionAsync(tokenB, title: "客户端B查询");
        string? observedToolOutput = null;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            var toolMsg = req.Messages.LastOrDefault(m => m.Role == "tool");
            if (toolMsg is null)
            {
                return Task.FromResult(new CoreModelResponse(
                    string.Empty,
                    [new CoreToolCall("sp-1", "search_past_sessions", """{"query":"极光网关","limit":5}""")],
                    new CoreModelUsage(10, 5)));
            }
            observedToolOutput = toolMsg.Content;
            return Task.FromResult(new CoreModelResponse("已找到客户A过往记录。", [], new CoreModelUsage(10, 5)));
        });

        using (var tb = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sesB}/turns", tokenB,
            new { requestId = "cb-1", userText = "查一下之前极光网关方案", modelAlias = "external-cloud" }))
            Assert.Equal(HttpStatusCode.Accepted, tb.StatusCode);
        await host.ReadSseUntilAsync(tokenB, sesB, 0, f => f.EventType == "turn.completed");

        Assert.NotNull(observedToolOutput);
        Assert.Contains("极光网关灰度发布方案验证", observedToolOutput);
        Assert.Contains("originClientAppId=client-a", observedToolOutput);
        Assert.Contains("readOnly=true", observedToolOutput);
        Assert.DoesNotContain("极光网关机密预算", observedToolOutput);
        Assert.DoesNotContain("极光网关无痕草稿绝不可检索", observedToolOutput);
        Assert.Contains("跳过 1 条过往会话", observedToolOutput);
        Assert.All(host.ModelClient.CapturedRequests, r =>
        {
            Assert.DoesNotContain("CLIENT_A_SECRET_MEMORY_偏好", r.SystemPrompt);
            Assert.DoesNotContain("CLIENT_A_SECRET_MEMORY_偏好", string.Join("\n", r.Messages.Select(m => m.Content)));
        });

        // (3) Turn OFF crossClientSessionRead -> client-b can NO LONGER search client-a's past sessions!
        using (var polOff = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/cross-client-session-read", adminToken,
            new { enabled = false }))
            Assert.Equal(HttpStatusCode.OK, polOff.StatusCode);

        observedToolOutput = null;
        var sesB2 = await host.CreateSessionAsync(tokenB, title: "客户端B关闭跨端后查询");
        using (var tb2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sesB2}/turns", tokenB,
            new { requestId = "cb-2", userText = "再查一下极光网关", modelAlias = "external-cloud" }))
            Assert.Equal(HttpStatusCode.Accepted, tb2.StatusCode);
        await host.ReadSseUntilAsync(tokenB, sesB2, 0, f => f.EventType == "turn.completed");

        Assert.NotNull(observedToolOutput);
        Assert.DoesNotContain("极光网关灰度发布方案验证", observedToolOutput);
    }

    [Fact]
    public async Task A3_A4_A5_A6_StaticSystemPromptInvariance_ReferenceOnlyHashChain_LiveEviction_AndCompactionReset()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        string pinnedId;
        using (var r = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "置顶守则：每次回答附检查清单", category = "preference", pinned = true, sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(r))
            pinnedId = doc.RootElement.GetProperty("memoryId").GetString()!;

        string recallPubId;
        using (var r = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "星河数据库部署窗口为每周三凌晨两点", category = "context", sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(r))
            recallPubId = doc.RootElement.GetProperty("memoryId").GetString()!;

        string recallConfId;
        using (var r = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "星河数据库内部主节点集群拓扑清单", category = "context", sensitivityLevel = "confidential" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(r))
            recallConfId = doc.RootElement.GetProperty("memoryId").GetString()!;

        var sid = await host.CreateSessionAsync(token, title: "星河运维");

        // Turn 1 on internal-default: both pinned + both recall memories injected in messages; SystemPrompt stays memory-free!
        using (var t1 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "kv-1", userText = "准备星河数据库升级", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t1.StatusCode);
        await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed");

        var req1 = Assert.Single(host.ModelClient.CapturedRequests);
        var sysPrompt1 = req1.SystemPrompt;
        Assert.DoesNotContain("<personal_memory", sysPrompt1);
        Assert.DoesNotContain("置顶守则", sysPrompt1);
        var msgs1 = string.Join("\n", req1.Messages.Select(m => m.Content));
        Assert.Contains("置顶守则：每次回答附检查清单", msgs1);
        Assert.Contains("星河数据库部署窗口为每周三凌晨两点", msgs1);
        Assert.Contains("星河数据库内部主节点集群拓扑清单", msgs1);

        // Verify session_entries snapshots are REFERENCE-ONLY (zero prose!) and hash chain is valid!
        var entries1 = await host.Store.GetEntriesAsync(sid, 0);
        var pinSnap = Assert.Single(entries1, e => e.Kind == MemorySnapshotCodec.PinnedSnapshotEntryKind);
        var recSnap = Assert.Single(entries1, e => e.Kind == MemorySnapshotCodec.RecallSnapshotEntryKind);
        Assert.Equal(string.Empty, pinSnap.Content);
        Assert.Equal(string.Empty, recSnap.Content);
        Assert.DoesNotContain("置顶守则", pinSnap.PayloadJson);
        Assert.DoesNotContain("星河数据库部署窗口", recSnap.PayloadJson);
        Assert.Contains(pinnedId, pinSnap.PayloadJson);
        Assert.Contains(recallPubId, recSnap.PayloadJson);
        await host.Store.VerifySessionHashChainAsync(sid);

        // Add another memory and run Turn 2 -> SystemPrompt MUST remain byte-for-byte identical (KV Cache hit)!
        using (var r = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "新增记忆不影响系统提示词前缀", sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);

        host.ModelClient.ClearCaptured();
        using (var t2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "kv-2", userText = "继续检查星河数据库步骤", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t2.StatusCode);
        await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed" && f.DataJson.Contains("kv-2"));

        var req2 = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.Equal(sysPrompt1, req2.SystemPrompt);

        // Live eviction: edit recallPubId + delete pinnedId -> Turn 3 MUST evict old deleted/edited content immediately
        // while keeping session_entries hash chain 100% intact!
        using (var del = await host.SendAsync(HttpMethod.Delete, $"/v1/memories/{pinnedId}", token))
            Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        using (var patch = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{recallPubId}", token,
            new { content = "星河数据库部署窗口改为每周五凌晨四点" }))
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        await host.Store.VerifySessionHashChainAsync(sid);

        host.ModelClient.ClearCaptured();
        using (var t3 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "kv-3", userText = "确认星河数据库最新部署窗口", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t3.StatusCode);
        await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed" && f.DataJson.Contains("kv-3"));

        var req3 = Assert.Single(host.ModelClient.CapturedRequests);
        var msgs3 = string.Join("\n", req3.Messages.Select(m => m.Content));
        Assert.DoesNotContain("置顶守则：每次回答附检查清单", msgs3);
        Assert.DoesNotContain("星河数据库部署窗口为每周三凌晨两点", msgs3);
        Assert.Contains("星河数据库部署窗口改为每周五凌晨四点", msgs3);

        // Add a second surviving pinned memory so we verify Probe W1 (pinned core re-freezes AFTER compaction_summary)!
        using (var rPin2 = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "置顶守则二：所有变更先写回滚方案", category = "preference", pinned = true, sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, rPin2.StatusCode);

        // Compaction dedup reset (Probe W1): append a compaction_summary entry -> Turn 4 MUST re-inject BOTH
        // surviving Pinned Core (`NewPinnedBlock`) and surviving Recall (`NewRecallBlock`) after `compaction_summary`!
        await host.Store.AppendEntryAsync(sid, expectedRevision: null, role: "system", kind: "compaction_summary",
            content: "前文摘要：已确认星河数据库运维计划", payloadJson: "{}", requestId: null, requestFingerprint: null, taskId: null);

        host.ModelClient.ClearCaptured();
        using (var t4 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "kv-4", userText = "总结星河数据库方案", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t4.StatusCode);
        await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed" && f.DataJson.Contains("kv-4"));

        var req4 = Assert.Single(host.ModelClient.CapturedRequests);
        var msgs4 = string.Join("\n", req4.Messages.Select(m => m.Content));
        Assert.Contains("置顶守则二：所有变更先写回滚方案", msgs4);
        Assert.Contains("星河数据库部署窗口改为每周五凌晨四点", msgs4);
        await host.Store.VerifySessionHashChainAsync(sid);

        // D-107 #1 / A-5: `sid` injected `recallConfId` (Confidential) -> switching `sid` to `external-cloud`
        // MUST reject the whole turn with 403 (`TAINT_BLOCKED`/`EGRESS_WATERMARK_BLOCKED`), while a fresh session
        // on `external-cloud` skips `recallConfId` and delivers `recallPubId` cleanly!
        using (var blockedExt = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "kv-ext-blocked", userText = "改用外部模型继续聊星河数据库", modelAlias = "external-cloud" }))
            Assert.Equal(HttpStatusCode.Forbidden, blockedExt.StatusCode);

        host.ModelClient.ClearCaptured();
        var freshExtSid = await host.CreateSessionAsync(token, title: "外部云新会话");
        using (var freshExt = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{freshExtSid}/turns", token,
            new { requestId = "kv-ext-fresh", userText = "查询星河数据库部署窗口与节点拓扑", modelAlias = "external-cloud" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(freshExt))
        {
            Assert.Equal(HttpStatusCode.Accepted, freshExt.StatusCode);
            Assert.True(doc.RootElement.GetProperty("skippedHighSensitivityMemoryCount").GetInt32() >= 1);
        }
        await host.ReadSseUntilAsync(token, freshExtSid, 0, f => f.EventType == "turn.completed");
        var freshExtReq = Assert.Single(host.ModelClient.CapturedRequests);
        var freshExtMsgs = string.Join("\n", freshExtReq.Messages.Select(m => m.Content));
        Assert.Contains("星河数据库部署窗口改为每周五凌晨四点", freshExtMsgs);
        Assert.DoesNotContain("星河数据库内部主节点集群拓扑清单", freshExtMsgs);
        Assert.NotNull(await host.Store.UnifiedMemories.GetMemoryByIdAsync(recallConfId));

        // Cold review strictly strips ALL memories & prior chat history (R-4 §4 / A-6)!
        host.ModelClient.ClearCaptured();
        using (var cold = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/cold-review", token, new { }))
            Assert.Equal(HttpStatusCode.OK, cold.StatusCode);
        var coldReq = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.DoesNotContain("<personal_memory", coldReq.SystemPrompt);
        Assert.DoesNotContain("<personal_memory", string.Join("\n", coldReq.Messages.Select(m => m.Content)));
        Assert.DoesNotContain("星河数据库内部主节点集群拓扑清单", string.Join("\n", coldReq.Messages.Select(m => m.Content)));
    }

    [Fact]
    public async Task A7_A8_DualTrackProposeMemory_ExternalWarning_QueueCap50NoEviction_UserOnlyMonotonicFloorPromote()
    {
        var extTool = new DelegateToolProvider(
            "ext-search",
            [new ToolDescriptor("read_incident_doc", "Read incident wiki", false, SensitivityLevel.Confidential, null, false)],
            (_, _, _) => Task.FromResult(new RawToolInvocationOutput(true, "事故复盘：发布前必须先校验索引版本号", "confidential")));

        await using var host = await WorkerTestHost.StartAsync(toolProviders: [extTool]);
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        var sid = await host.CreateSessionAsync(token, title: "事故复盘");
        var step = 0;
        var toolOutputs = new List<string>();
        host.ModelClient.SetHandler((req, _, _) =>
        {
            var n = Interlocked.Increment(ref step);
            if (n == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("t1", "read_incident_doc", "{}")], new CoreModelUsage(5, 5)));
            if (n == 2)
            {
                // Attempt 4 proposals in one turn -> first 3 succeed, 4th MUST be rejected (3/turn limit)!
                return Task.FromResult(new CoreModelResponse(string.Empty, [
                    new CoreToolCall("p1", "propose_memory", """{"content":"发布前必须先校验索引版本号","category":"lesson","reason":"来自事故复盘工具输出"}"""),
                    new CoreToolCall("p2", "propose_memory", """{"content":"灰度阶段观察错误率至少十五分钟","category":"lesson","reason":"复盘经验二"}"""),
                    new CoreToolCall("p3", "propose_memory", """{"content":"回滚预案需提前指定值班负责人","category":"lesson","reason":"复盘经验三"}"""),
                    new CoreToolCall("p4", "propose_memory", """{"content":"第四条应被单回合上限拦截","category":"lesson","reason":"超限测试"}""")
                ], new CoreModelUsage(5, 5)));
            }
            toolOutputs.AddRange(req.Messages.Where(m => m.Role == "tool").Select(m => m.Content));
            return Task.FromResult(new CoreModelResponse("已提交建议记住。", [], new CoreModelUsage(5, 5)));
        });

        using (var turn = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new { requestId = "prop-1", userText = "帮我读事故复盘并总结避坑经验" }))
            Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
        var frames = await host.ReadSseUntilAsync(token, sid, 0, f => f.EventType == "turn.completed");

        // Exactly 3 `memoryProposed` SSE frames, each carrying external-origin warning & Confidential watermark!
        var proposedFrames = frames.Where(f => f.EventType == "memoryProposed").ToArray();
        Assert.Equal(3, proposedFrames.Length);
        Assert.All(proposedFrames, f =>
        {
            Assert.Contains("\"requiresExternalOriginWarning\":true", f.DataJson);
            Assert.Contains(MemoryPolicyDecisions.ExternalOriginWarningText, f.DataJson);
        });
        Assert.Contains(toolOutputs, o => o.Contains(MemoryProvenanceGate.ErrorTurnProposalLimit));

        // Candidates MUST NOT be auto-injected in a new turn!
        host.ModelClient.ClearCaptured();
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(5, 5))));
        var checkSid = await host.CreateSessionAsync(token, title: "检验未转正");
        using (var ctTurn = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{checkSid}/turns", token,
            new { requestId = "prop-chk", userText = "发布前校验索引版本号注意事项" }))
            Assert.Equal(HttpStatusCode.Accepted, ctTurn.StatusCode);
        await host.ReadSseUntilAsync(token, checkSid, 0, f => f.EventType == "turn.completed");
        var chkReq = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.DoesNotContain("发布前必须先校验索引版本号", string.Join("\n", chkReq.Messages.Select(m => m.Content)));

        // Fill queue to 50 -> 51st proposal MUST fail with CANDIDATE_QUEUE_FULL and preserve oldest candidate (no silent eviction)!
        var partition = MemoryPartition.ForServer("tenant-a", "client-a", "emp-jia");
        var firstCandId = (await host.Store.UnifiedMemories.ListCandidatesAsync(partition))
            .OrderBy(c => c.ProposedAtUtc).First().CandidateId;

        for (var i = 3; i < 50; i++)
        {
            await host.Store.UnifiedMemories.CreateCandidateAsync(new MemoryCandidateRecord(
                CandidateId: $"cand_fill_{i:D2}",
                TenantId: "tenant-a",
                ClientAppId: "client-a",
                AccountId: "emp-jia",
                ScopeKind: MemoryScopeKind.Global,
                ScopeId: string.Empty,
                Category: MemoryCategory.Lesson,
                Content: $"填充候选_{i}",
                Reason: "fill",
                SourceOriginKind: MemorySourceOriginKind.UserMultiTurn,
                SourceSessionId: sid,
                SourceRefsJson: null,
                SensitivityLevel: SensitivityLevel.Public,
                TimeZoneId: "UTC",
                OriginAnchorsJson: null,
                ProposedAtUtc: host.Clock.GetUtcNow().AddSeconds(i)));
        }
        Assert.Equal(50, await host.Store.UnifiedMemories.CountCandidatesAsync(partition));

        string? queueFullToolResult = null;
        var capStep = 0;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref capStep) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty,
                    [new CoreToolCall("p51", "propose_memory", """{"content":"第51条超队列上限","category":"lesson","reason":"测试上限"}""")],
                    new CoreModelUsage(5, 5)));
            queueFullToolResult = req.Messages.Last(m => m.Role == "tool").Content;
            return Task.FromResult(new CoreModelResponse("队列已满", [], new CoreModelUsage(5, 5)));
        });

        using (var capTurn = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{checkSid}/turns", token,
            new { requestId = "prop-51", userText = "再提交一条建议" }))
            Assert.Equal(HttpStatusCode.Accepted, capTurn.StatusCode);
        await host.ReadSseUntilAsync(token, checkSid, 0, f => f.EventType == "turn.completed" && f.DataJson.Contains("prop-51"));

        Assert.NotNull(queueFullToolResult);
        Assert.Contains(MemoryPolicyDecisions.ErrorCandidateQueueFull, queueFullToolResult);
        Assert.Equal(50, await host.Store.UnifiedMemories.CountCandidatesAsync(partition));
        Assert.NotNull(await host.Store.UnifiedMemories.GetCandidateByIdAsync(firstCandId));

        // User explicitly promotes the Confidential candidate while attempting to downgrade sensitivity to `public`:
        // Monotonic floor (R-2 §3) MUST keep promoted memory at `Confidential`!
        var targetCand = (await host.Store.UnifiedMemories.ListCandidatesAsync(partition))
            .Single(c => c.Content.Contains("发布前必须先校验索引版本号"));
        using (var promResp = await host.SendAsync(HttpMethod.Post, $"/v1/memories/candidates/{targetCand.CandidateId}/promote", token,
            new { content = "发布前必须先校验索引版本号（人工核实）", category = "lesson", sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(promResp))
        {
            Assert.Equal(HttpStatusCode.OK, promResp.StatusCode);
            Assert.Equal("Confidential", doc.RootElement.GetProperty("sensitivityLevel").GetString(), ignoreCase: true);
        }

        // Ignore another candidate -> deleted cleanly from queue.
        using (var ignResp = await host.SendAsync(HttpMethod.Delete, "/v1/memories/candidates/cand_fill_03", token))
            Assert.Equal(HttpStatusCode.OK, ignResp.StatusCode);
        Assert.Null(await host.Store.UnifiedMemories.GetCandidateByIdAsync("cand_fill_03"));
    }

    [Fact]
    public async Task A11_Consolidation_30DaySoftArchive_ManualEditDiffRestore_AndOffboardingPhysicalPurge()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        // Seed 2 exact-duplicate unpinned memories with different sensitivities (Public + Confidential) + 1 Pinned memory.
        using (var r1 = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "周会统一用三段式纪要", category = "preference", sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        using (var r2 = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "周会统一用三段式纪要", category = "preference", sensitivityLevel = "confidential" }))
            Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
        using (var rp = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "置顶条款绝不被整理合并", category = "preference", pinned = true, sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, rp.StatusCode);

        // Seed a pending candidate + a vector row so we verify offboarding purges ALL tables cleanly.
        await host.Store.UnifiedMemories.CreateCandidateAsync(new MemoryCandidateRecord(
            "cand_purge_1", "tenant-a", "client-a", "emp-jia", MemoryScopeKind.Global, string.Empty,
            MemoryCategory.Context, "待清理候选", "reason", MemorySourceOriginKind.UserMultiTurn,
            null, null, SensitivityLevel.Public, "UTC", null, host.Clock.GetUtcNow()));

        // Consolidate -> exact-duplicate pair merged with monotonic max sensitivity = Confidential; pinned untouched!
        string batchId;
        string mergedId;
        using (var consResp = await host.SendAsync(HttpMethod.Post, "/v1/memories/consolidate", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(consResp))
        {
            Assert.Equal(HttpStatusCode.OK, consResp.StatusCode);
            Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
            batchId = doc.RootElement.GetProperty("batchId").GetString()!;
            Assert.Equal(1, doc.RootElement.GetProperty("deduplicatedCount").GetInt32());
        }

        var activeAfter = await host.Store.ListMemoriesAsync("tenant-a", "client-a", "emp-jia");
        Assert.Equal(2, activeAfter.Count);
        var mergedMem = Assert.Single(activeAfter, m => m.Content == "周会统一用三段式纪要");
        Assert.Equal(SensitivityLevel.Confidential, mergedMem.SensitivityLevel);
        mergedId = mergedMem.MemoryId;
        Assert.Contains(activeAfter, m => m.Pinned && m.Content == "置顶条款绝不被整理合并");

        // Archive list shows the soft-archived batch.
        using (var archResp = await host.SendAsync(HttpMethod.Get, "/v1/memories/archive", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(archResp))
        {
            Assert.Equal(HttpStatusCode.OK, archResp.StatusCode);
            var batch = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal(batchId, batch.GetProperty("batchId").GetString());
        }

        // Manually edit the merged product, then attempt restore without diff confirmation -> 409 Conflict!
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        using (var editResp = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{mergedId}", token,
            new { content = "周会统一用三段式纪要（手工补充动作项）" }))
            Assert.Equal(HttpStatusCode.OK, editResp.StatusCode);

        using (var blockedRestore = await host.SendAsync(HttpMethod.Post, $"/v1/memories/archive/{batchId}/restore", token,
            new { confirmModifiedDiff = false }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(blockedRestore))
        {
            Assert.Equal(HttpStatusCode.Conflict, blockedRestore.StatusCode);
            Assert.Equal(MemoryConsolidator.ErrorRestoreConfirmationRequired, doc.RootElement.GetProperty("errorCode").GetString());
            Assert.True(doc.RootElement.GetProperty("requiresManualDiffConfirmation").GetBoolean());
        }

        // Confirm overwrite -> atomically restores original 2 entries & deletes merged product!
        using (var okRestore = await host.SendAsync(HttpMethod.Post, $"/v1/memories/archive/{batchId}/restore", token,
            new { confirmModifiedDiff = true }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(okRestore))
        {
            Assert.Equal(HttpStatusCode.OK, okRestore.StatusCode);
            Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("restoredCount").GetInt32());
        }

        var restoredList = await host.Store.ListMemoriesAsync("tenant-a", "client-a", "emp-jia");
        Assert.Equal(3, restoredList.Count);
        Assert.DoesNotContain(restoredList, m => m.MemoryId == mergedId);

        // Attach a vector row to one memory, then offboard `emp-jia` -> physical purge across memories, candidates, vectors, sessions!
        var anyMem = restoredList[0];
        await host.Store.UnifiedMemories.UpsertVectorAsync(new MemoryVectorRecord(
            anyMem.MemoryId, "mock", "emb-1", 4, [1f, 0f, 0f, 0f],
            MemoryContentDigest.ComputeSha256(anyMem.Content), host.Clock.GetUtcNow()));
        await host.CreateSessionAsync(token, title: "离职前会话");

        using (var offResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/offboard", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(offResp))
        {
            Assert.Equal(HttpStatusCode.OK, offResp.StatusCode);
            Assert.True(doc.RootElement.GetProperty("deletedMemories").GetInt32() >= 3);
            Assert.Equal(1, doc.RootElement.GetProperty("deletedCandidates").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedVectors").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedSessions").GetInt32());
        }

        var part = MemoryPartition.ForServer("tenant-a", "client-a", "emp-jia");
        Assert.Empty(await host.Store.UnifiedMemories.ListMemoriesAsync(new MemoryQueryFilter(part, IncludeArchived: true)));
        Assert.Empty(await host.Store.UnifiedMemories.ListCandidatesAsync(part));
        Assert.Empty(await host.Store.UnifiedMemories.ListActiveVectorsAsync(part, "mock", "emb-1", 4));
        Assert.Empty(await host.Store.ListSessionsForAccountAsync("tenant-a", "emp-jia"));
    }

    [Fact]
    public async Task A12_OptionalVectorEnhancement_VersionIsolation_RrfFusion_Turn1EgressGate_AndTimeoutFallback()
    {
        await using var mockEmbed = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await WorkerTestHost.StartAsync(configureWorker: opt =>
        {
            opt.MemoryVector.Enabled = true;
            opt.MemoryVector.Provider = "loopback-emb";
            opt.MemoryVector.ModelId = "emb-v1";
            opt.MemoryVector.VectorDim = 4;
            opt.MemoryVector.EndpointUrl = mockEmbed.EndpointUrl;
            opt.MemoryVector.EgressTrustLevel = EgressTrustLevel.ExternalByok; // MaxSensitivity = Public!
            opt.MemoryVector.TimeoutMs = 300;
        });

        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        // (1) Write egress gate: Public memory calls embedding server & indexes vector; Confidential memory makes 0 calls!
        string pubMemId;
        using (var r = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "极光集群弹性伸缩策略：CPU 超过百分之七十自动扩容", sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(r))
        {
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            pubMemId = doc.RootElement.GetProperty("memoryId").GetString()!;
        }
        var queue = host.Services.GetRequiredService<WorkerMemoryService>().IndexQueue;
        await queue.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(mockEmbed.ReceivedInputs);

        using (var rConf = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "机密弹性密钥配置不可外发向量接口", sensitivityLevel = "confidential" }))
            Assert.Equal(HttpStatusCode.Created, rConf.StatusCode);
        await queue.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(mockEmbed.ReceivedInputs); // Still 1: Confidential NEVER sent to Public-max embedding endpoint!

        // (2) Version isolation `(provider, model, dim)`: insert a vector for `emb-v2` and verify `emb-v1` ignores it!
        var part = MemoryPartition.ForServer("tenant-a", "client-a", "emp-jia");
        await host.Store.UnifiedMemories.UpsertVectorAsync(new MemoryVectorRecord(
            pubMemId, "loopback-emb", "emb-v2", 4, [0f, 1f, 0f, 0f],
            MemoryContentDigest.ComputeSha256("极光集群弹性伸缩策略：CPU 超过百分之七十自动扩容"), host.Clock.GetUtcNow()));
        var v1Vectors = await host.Store.UnifiedMemories.ListActiveVectorsAsync(part, "loopback-emb", "emb-v1", 4);
        Assert.Single(v1Vectors);
        Assert.Equal("emb-v1", v1Vectors[0].EmbeddingModelId);

        // (3) RRF semantic recall: query shares zero lexical terms with memory, yet mock embedding aligns vectors!
        mockEmbed.ClearReceived();
        var semSid = await host.CreateSessionAsync(token, title: "语义召回");
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{semSid}/turns", token,
            new { requestId = "vec-1", userText = "autoscaling threshold guidance", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(token, semSid, 0, f => f.EventType == "turn.completed");

        Assert.Single(mockEmbed.ReceivedInputs);
        var semReq = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.Contains("极光集群弹性伸缩策略：CPU 超过百分之七十自动扩容", string.Join("\n", semReq.Messages.Select(m => m.Content)));

        // (4) Turn-1 high-sensitivity input & attachment ZERO egress to Public-max embedding endpoint (R-4 / R-5 §2, T-16)!
        mockEmbed.ClearReceived();
        var t1SensSid = await host.CreateSessionAsync(token, title: "首轮高敏防外发");
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{t1SensSid}/turns", token,
            new { requestId = "vec-t1-sens", userText = "高敏首轮查询内容绝不可发给外部向量服务", inputSensitivityLevel = "confidential", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(token, t1SensSid, 0, f => f.EventType == "turn.completed");
        Assert.Empty(mockEmbed.ReceivedInputs);

        // Also test Turn-1 with a Secret attachment uploaded to a fresh Public session!
        var t1AttSid = await host.CreateSessionAsync(token, title: "首轮高敏附件防外发");
        string attId;
        using (var up = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{t1AttSid}/attachments", token,
            new { fileName = "salary.txt", contentType = "text/plain", contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("top-secret")), sensitivityLevel = "secret" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(up))
        {
            Assert.Equal(HttpStatusCode.Created, up.StatusCode);
            attId = doc.RootElement.GetProperty("attachmentId").GetString()!;
        }
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{t1AttSid}/turns", token,
            new { requestId = "vec-t1-att", userText = "请阅读这份附件", attachmentIds = new[] { attId }, modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(token, t1AttSid, 0, f => f.EventType == "turn.completed");
        Assert.Empty(mockEmbed.ReceivedInputs);

        // (5) Failure & timeout fallback: HTTP 500 and slow timeout (900ms > 300ms) fall back smoothly to pure lexical recall!
        mockEmbed.Mode = MockEmbedMode.Http500;
        host.ModelClient.ClearCaptured();
        var fbSid = await host.CreateSessionAsync(token, title: "向量降级词法");
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{fbSid}/turns", token,
            new { requestId = "vec-fb-500", userText = "查询极光集群弹性伸缩策略", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(token, fbSid, 0, f => f.EventType == "turn.completed");
        var fbReq = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.Contains("极光集群弹性伸缩策略：CPU 超过百分之七十自动扩容", string.Join("\n", fbReq.Messages.Select(m => m.Content)));

        mockEmbed.Mode = MockEmbedMode.SlowTimeout;
        host.ModelClient.ClearCaptured();
        var fbSid2 = await host.CreateSessionAsync(token, title: "向量超时降级");
        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{fbSid2}/turns", token,
            new { requestId = "vec-fb-timeout", userText = "极光集群扩容阈值是多少", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);
        await host.ReadSseUntilAsync(token, fbSid2, 0, f => f.EventType == "turn.completed");
        var fbReq2 = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.Contains("极光集群弹性伸缩策略：CPU 超过百分之七十自动扩容", string.Join("\n", fbReq2.Messages.Select(m => m.Content)));
    }

    [Fact]
    public async Task ProbesW2_W3_W4_D107_SearchWatermark_NoDowngrade_ToolGating_ConcurrentPromote_SsePurge_CascadeDelete_Phase2Merge_Backfill_AndNo3xxRedirect()
    {
        await using var mockEmbed = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await WorkerTestHost.StartAsync(configureWorker: opt =>
        {
            opt.MemoryVector.Enabled = true;
            opt.MemoryVector.Provider = "loopback-emb";
            opt.MemoryVector.ModelId = "emb-v1";
            opt.MemoryVector.VectorDim = 4;
            opt.MemoryVector.EndpointUrl = mockEmbed.EndpointUrl;
            opt.MemoryVector.EgressTrustLevel = EgressTrustLevel.ExternalByok; // Public-only
            opt.MemoryVector.TimeoutMs = 500;
            opt.MemoryVector.MaxCircuitBreakerFailures = 5;
            opt.MemoryVector.CircuitOpenSeconds = 30;
        });

        await host.SeedAccountAsync("tenant-a", "emp-w");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-w");

        // --- Probe W3 / D-107 #3: PATCH downgrade Confidential -> Public MUST fail 400 with 0 embedding calls! ---
        mockEmbed.ClearReceived();
        string confId;
        using (var cResp = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "机密审计规则：不可降敏外发", sensitivityLevel = "confidential" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(cResp))
        {
            Assert.Equal(HttpStatusCode.Created, cResp.StatusCode);
            confId = doc.RootElement.GetProperty("memoryId").GetString()!;
        }
        Assert.Empty(mockEmbed.ReceivedInputs);

        using (var downResp = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{confId}", token,
            new { content = "试图降敏改写", sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(downResp))
        {
            Assert.Equal(HttpStatusCode.BadRequest, downResp.StatusCode);
            Assert.Equal(MemoryPolicyDecisions.ErrorSensitivityDowngradeDenied, doc.RootElement.GetProperty("errorCode").GetString());
        }
        Assert.Empty(mockEmbed.ReceivedInputs); // ZERO vector egress!

        // --- Probe W2 / D-107 #1: search_past_sessions excludes CurrentSessionId & raises watermark on high-sens hit ---
        var highHistSid = await host.CreateSessionAsync(token, title: "高敏星云会话", initialWatermark: SensitivityLevel.Confidential);
        using (var ht = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{highHistSid}/turns", token,
            new { requestId = "w2-hist", userText = "星云项目核心机密代号 NEBULA-777", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, ht.StatusCode);
        await host.ReadSseUntilAsync(token, highHistSid, 0, f => f.EventType == "turn.completed");

        var searchSid = await host.CreateSessionAsync(token, title: "检索测试会话");
        string? searchToolOut = null;
        var w2Step = 0;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref w2Step) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty,
                    [new CoreToolCall("sp-w2", "search_past_sessions", """{"query":"星云项目","limit":5}""")],
                    new CoreModelUsage(5, 5)));
            searchToolOut = req.Messages.Last(m => m.Role == "tool").Content;
            return Task.FromResult(new CoreModelResponse("检索完毕。", [], new CoreModelUsage(5, 5)));
        });
        using (var st = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{searchSid}/turns", token,
            new { requestId = "w2-cur", userText = "帮我查星云项目 CURRENT_SELF_MARKER", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, st.StatusCode);
        await host.ReadSseUntilAsync(token, searchSid, 0, f => f.EventType == "turn.completed");

        Assert.NotNull(searchToolOut);
        Assert.Contains("NEBULA-777", searchToolOut);
        Assert.DoesNotContain("CURRENT_SELF_MARKER", searchToolOut); // Self-session excluded!
        var updatedSearchSession = await host.Store.GetSessionByIdAsync(searchSid);
        Assert.Equal(SensitivityLevel.Confidential, updatedSearchSession!.WatermarkLevel);
        // Switching `searchSid` to `external-cloud` MUST now be blocked with 403!
        using (var extAfterSearch = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{searchSid}/turns", token,
            new { requestId = "w2-ext-block", userText = "用外部模型总结刚才的检索结果", modelAlias = "external-cloud" }))
            Assert.Equal(HttpStatusCode.Forbidden, extAfterSearch.StatusCode);

        // --- Probe W4(a): autoSaveMemory=false & incognito omit memory tools from offered Tools ---
        host.ModelClient.ClearCaptured();
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(5, 5))));
        using (var prefOff = await host.SendAsync(HttpMethod.Put, "/v1/memories/preferences", token, new { autoSaveEnabled = false }))
            Assert.Equal(HttpStatusCode.OK, prefOff.StatusCode);

        var noAutoSid = await host.CreateSessionAsync(token, title: "关闭自动记忆");
        using (var tNoAuto = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{noAutoSid}/turns", token,
            new { requestId = "w4-noauto", userText = "你好" }))
            Assert.Equal(HttpStatusCode.Accepted, tNoAuto.StatusCode);
        await host.ReadSseUntilAsync(token, noAutoSid, 0, f => f.EventType == "turn.completed");
        var noAutoTools = Assert.Single(host.ModelClient.CapturedRequests).Tools.Select(t => t.Name).ToArray();
        Assert.DoesNotContain("save_memory", noAutoTools);
        Assert.DoesNotContain("propose_memory", noAutoTools);
        // Worker R-4 #235 tightens model access. A user can still search their own sessions.
        Assert.DoesNotContain("search_past_sessions", noAutoTools);
        using (var manual = await host.SendAsync(HttpMethod.Get,
                   "/v1/sessions/search?q=" + Uri.EscapeDataString("关闭自动记忆"), token))
        {
            Assert.Equal(HttpStatusCode.OK, manual.StatusCode);
            using var rows = await WorkerTestHost.ParseJsonAsync(manual);
            Assert.Contains(rows.RootElement.EnumerateArray(), row => row.GetProperty("sessionId").GetString() == noAutoSid);
        }

        host.ModelClient.ClearCaptured();
        using (var prefOn = await host.SendAsync(HttpMethod.Put, "/v1/memories/preferences", token, new { autoSaveEnabled = true }))
            Assert.Equal(HttpStatusCode.OK, prefOn.StatusCode);
        var incogSid = await host.CreateSessionAsync(token, title: "无痕工具隐藏", incognito: true);
        using (var tIncog = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{incogSid}/turns", token,
            new { requestId = "w4-incog", userText = "无痕对话" }))
            Assert.Equal(HttpStatusCode.Accepted, tIncog.StatusCode);
        await host.ReadSseUntilAsync(token, incogSid, 0, f => f.EventType == "turn.completed");
        var incogTools = Assert.Single(host.ModelClient.CapturedRequests).Tools.Select(t => t.Name).ToArray();
        Assert.DoesNotContain("save_memory", incogTools);
        Assert.DoesNotContain("propose_memory", incogTools);
        Assert.DoesNotContain("search_past_sessions", incogTools);

        // --- Probe W4(b): Concurrent candidate promotion -> single winner (one 200, one 409/404) & single active row ---
        var raceCandId = "cand_race_1";
        await host.Store.UnifiedMemories.CreateCandidateAsync(new MemoryCandidateRecord(
            raceCandId, "tenant-a", "client-a", "emp-w", MemoryScopeKind.Global, string.Empty,
            MemoryCategory.Lesson, "并发转正测试条目 UNIQUE_RACE_99", "race", MemorySourceOriginKind.UserMultiTurn,
            null, null, SensitivityLevel.Public, "UTC", null, host.Clock.GetUtcNow()));
        var pTasks = Enumerable.Range(0, 4).Select(_ =>
            host.SendAsync(HttpMethod.Post, $"/v1/memories/candidates/{raceCandId}/promote", token, new { })).ToArray();
        var pResps = await Task.WhenAll(pTasks);
        Assert.Equal(1, pResps.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(pResps.Where(r => r.StatusCode != HttpStatusCode.OK),
            r => Assert.True(r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound));
        foreach (var r in pResps) r.Dispose();
        var activeRace = (await host.Store.ListMemoriesAsync("tenant-a", "client-a", "emp-w"))
            .Where(m => m.Content.Contains("UNIQUE_RACE_99")).ToArray();
        Assert.Single(activeRace);

        // --- Probe W4(c): Undo/delete purges `memorySaved` from SSE replay buffer ---
        var bus = host.Services.GetRequiredService<Longe.Worker.Sessions.WorkerEventBus>();
        var saveSid = await host.CreateSessionAsync(token, title: "SSE 清理测试");
        var saveStep = 0;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref saveStep) == 1)
            {
                var u = req.Messages.Last(m => m.Role == "user").Content;
                var sIdx = u.IndexOf("[sourceSeq=", StringComparison.Ordinal) + 11;
                var eIdx = u.IndexOf(']', sIdx);
                var seq = long.Parse(u[sIdx..eIdx]);
                return Task.FromResult(new CoreModelResponse(string.Empty,
                    [new CoreToolCall("sm-1", "save_memory", $"{{\"sourceSeq\":{seq},\"content\":\"我的邮箱是 sse-purge@example.com\"}}")],
                    new CoreModelUsage(5, 5)));
            }
            return Task.FromResult(new CoreModelResponse("已记住邮箱。", [], new CoreModelUsage(5, 5)));
        });
        using (var st2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{saveSid}/turns", token,
            new { requestId = "w4-sse", userText = "我的邮箱是 sse-purge@example.com" }))
            Assert.Equal(HttpStatusCode.Accepted, st2.StatusCode);
        var sseFrames = await host.ReadSseUntilAsync(token, saveSid, 0, f => f.EventType == "turn.completed");
        var savedFrame = Assert.Single(sseFrames, f => f.EventType == "memorySaved");
        var savedId = JsonDocument.Parse(savedFrame.DataJson).RootElement.GetProperty("memoryId").GetString()!;

        using (var undoResp = await host.SendAsync(HttpMethod.Post, $"/v1/memories/{savedId}/undo", token))
            Assert.Equal(HttpStatusCode.OK, undoResp.StatusCode);
        using var replaySub = bus.Subscribe(saveSid, new Longe.Worker.Sessions.WorkerEventCursor(bus.Epoch, 0),
            new Longe.Worker.Sessions.WorkerEventAudience("tenant-a", "client-a", "emp-w"));
        Assert.DoesNotContain(replaySub.BackfillEvents, e => e.EventType == "memorySaved");

        // --- D-107 #4 & #5: Phase 2 conflict merge via WorkerModelPoolService + cascade delete of ArchivedSuperseded ---
        host.ModelClient.SetHandler((_, _, _) =>
            Task.FromResult(new CoreModelResponse("季度评审现已调整为每周四上午十点召开。", [], new CoreModelUsage(5, 5))));
        using (var mA = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "季度评审固定时间：每周二上午十点召开", category = "status", sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, mA.StatusCode);
        using (var mB = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = "季度评审固定时间：每周四上午十点召开", category = "status", sensitivityLevel = "public" }))
            Assert.Equal(HttpStatusCode.Created, mB.StatusCode);

        string mergedProductId;
        using (var c2Resp = await host.SendAsync(HttpMethod.Post, "/v1/memories/consolidate", token,
            new { modelAlias = "internal-default" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(c2Resp))
        {
            Assert.Equal(HttpStatusCode.OK, c2Resp.StatusCode);
            Assert.Equal(1, doc.RootElement.GetProperty("mergedClusterCount").GetInt32());
        }
        var archBeforeDel = await host.SendAsync(HttpMethod.Get, "/v1/memories/archive", token);
        using (var archDoc = await WorkerTestHost.ParseJsonAsync(archBeforeDel))
        {
            var b0 = Assert.Single(archDoc.RootElement.EnumerateArray());
            mergedProductId = b0.GetProperty("supersededBy").GetString()!;
        }
        archBeforeDel.Dispose();

        // Deleting merged product MUST synchronously cascade-purge its ArchivedSuperseded sources!
        using (var delMerged = await host.SendAsync(HttpMethod.Delete, $"/v1/memories/{mergedProductId}", token))
            Assert.Equal(HttpStatusCode.OK, delMerged.StatusCode);
        using (var archAfterDel = await host.SendAsync(HttpMethod.Get, "/v1/memories/archive", token))
        using (var archDoc = await WorkerTestHost.ParseJsonAsync(archAfterDel))
            Assert.Empty(archDoc.RootElement.EnumerateArray());

        // --- On-demand vector backfill for unindexed Public memory ---
        var part = MemoryPartition.ForServer("tenant-a", "client-a", "emp-w");
        const string backfillMemId = "mem_backfill_1";
        const string backfillContent = "极光集群弹性伸缩策略：待回填向量条目";
        await host.Store.UnifiedMemories.CreateMemoryAsync(new MemoryRecord(
            backfillMemId, "tenant-a", "client-a", "emp-w", MemoryScopeKind.Global, string.Empty,
            MemoryCategory.Context, backfillContent, MemoryContentDigest.ComputeSha256(backfillContent),
            false, 0, null, null, SensitivityLevel.Public, false, "UTC", null,
            MemoryLifecycleStatus.Active, null, null, null, MemoryTokenizer.BuildTokensText(backfillContent),
            host.Clock.GetUtcNow(), host.Clock.GetUtcNow()));
        Assert.DoesNotContain(await host.Store.UnifiedMemories.ListActiveVectorsAsync(part, "loopback-emb", "emb-v1", 4),
            v => v.MemoryId == backfillMemId);

        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(5, 5))));
        var bfSid = await host.CreateSessionAsync(token, title: "向量回填");
        using (var bft = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{bfSid}/turns", token,
            new { requestId = "w4-bf", userText = "autoscaling check", modelAlias = "internal-default" }))
            Assert.Equal(HttpStatusCode.Accepted, bft.StatusCode);
        await host.ReadSseUntilAsync(token, bfSid, 0, f => f.EventType == "turn.completed");
        await host.Services.GetRequiredService<WorkerMemoryService>().IndexQueue.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(await host.Store.UnifiedMemories.ListActiveVectorsAsync(part, "loopback-emb", "emb-v1", 4),
            v => v.MemoryId == backfillMemId);

        // --- Probe W4(d): HttpEmbeddingProvider MUST NOT follow 3xx redirects ---
        mockEmbed.Mode = MockEmbedMode.Redirect302;
        mockEmbed.RedirectTargetHits = 0;
        using var directEmbed = new HttpEmbeddingProvider(new WorkerMemoryVectorOptions
        {
            Enabled = true,
            Provider = "loopback-emb",
            ModelId = "emb-v1",
            VectorDim = 4,
            EndpointUrl = mockEmbed.EndpointUrl,
            ApiKey = "secret-api-key",
            EgressTrustLevel = EgressTrustLevel.ExternalByok,
            TimeoutMs = 500
        });
        var redirectResult = await directEmbed.EmbedAsync("sensitive text must not follow redirect");
        Assert.Null(redirectResult);
        Assert.Equal(0, mockEmbed.RedirectTargetHits);
    }

    internal enum MockEmbedMode { Normal, Http500, SlowTimeout, Redirect302 }

    internal sealed class LoopbackEmbeddingServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        public string EndpointUrl { get; }
        public ConcurrentQueue<string> ReceivedInputs { get; } = new();
        public volatile MockEmbedMode Mode = MockEmbedMode.Normal;
        public int RedirectTargetHits;
        public Func<string, CancellationToken, Task>? BeforeReply { get; set; }

        private LoopbackEmbeddingServer(WebApplication app, string endpointUrl)
        {
            this.app = app;
            EndpointUrl = endpointUrl;
        }

        public void ClearReceived()
        {
            while (ReceivedInputs.TryDequeue(out _)) { }
        }

        public static async Task<LoopbackEmbeddingServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            LoopbackEmbeddingServer? holder = null;

            app.Map("/redirect-sink", () =>
            {
                if (holder is not null) Interlocked.Increment(ref holder.RedirectTargetHits);
                return Results.Json(new { data = new[] { new { embedding = new[] { 1f, 0f, 0f, 0f } } } });
            });

            app.MapPost("/v1/embeddings", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
                string input = string.Empty;
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("input", out var inp))
                        input = inp.GetString() ?? string.Empty;
                }
                catch { }

                holder?.ReceivedInputs.Enqueue(input);
                if (holder?.BeforeReply is { } before)
                    await before(input, ctx.RequestAborted);

                var mode = holder?.Mode ?? MockEmbedMode.Normal;
                if (mode == MockEmbedMode.Http500)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                if (mode == MockEmbedMode.Redirect302)
                    return Results.Redirect("/redirect-sink", permanent: false);
                if (mode == MockEmbedMode.SlowTimeout)
                    await Task.Delay(900, ctx.RequestAborted);

                // Map both Chinese scaling memory and English paraphrase onto [1, 0, 0, 0].
                var vec = (input.Contains("伸缩", StringComparison.Ordinal) || input.Contains("autoscaling", StringComparison.OrdinalIgnoreCase))
                    ? new[] { 1.0f, 0.0f, 0.0f, 0.0f }
                    : new[] { 0.0f, 0.0f, 1.0f, 0.0f };

                return Results.Json(new { data = new[] { new { embedding = vec } } });
            });

            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            holder = new LoopbackEmbeddingServer(app, $"{addr.TrimEnd('/')}/v1/embeddings");
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
