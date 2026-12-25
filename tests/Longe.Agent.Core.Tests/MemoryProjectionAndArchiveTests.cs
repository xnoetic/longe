using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// M11 (#212, #213), D-102, Memory R-4, R-6, S-2, S-3, S-7, A-3, A-4, A-5, A-6, A-10.
// Tests KV-cache-friendly two-layer projection, reference-only hash-chain snapshots,
// unified pinned/recall live eviction gate (delete, undo, edit hash mismatch, watermark drop),
// compaction deduplication reset, cold review & Liupei cold read zero-memory stripping,
// and `search_past_sessions` boundaries (incognito, desktop/server scope, partition-only skip counts, 1 KiB / 8 KiB caps).

public sealed class MemoryProjectionAndArchiveTests
{
    private sealed class InMemoryArchiveSource(IReadOnlyList<PastSessionRecord> sessions) : ISessionArchiveSource
    {
        public Task<IReadOnlyList<PastSessionRecord>> ListCandidateSessionsAsync(
            MemoryPartition actorPartition,
            bool includeCrossClient,
            bool includeCrossProject,
            CancellationToken ct = default) =>
            Task.FromResult(sessions);
    }

    [Fact]
    public async Task Projector_A3_EnforcesPinned2KiBAndTotalBudgetCapsWhileRankingNewRelevantFirst()
    {
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var projA = MemoryPartition.ForDesktopProject("local-u1", "proj-a");

        // Create 15 large pinned memories to overflow 2 KiB pinned cap
        for (var i = 0; i < 15; i++)
        {
            await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory(
                $"mem_pin_{i:D2}", projA, MemoryCategory.Preference,
                $"置顶铁律编号 {i:D2}：" + new string('规', 90),
                now.AddDays(-i), SensitivityLevel.Public, pinned: true, pinOrder: i));
        }

        // 50 older unrelated memories
        for (var i = 0; i < 50; i++)
        {
            await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory(
                $"mem_old_{i:D2}", projA, MemoryCategory.Context,
                $"早期会议记录编号 {i:D2}：" + new string('旧', 120),
                now.AddDays(-30 - i), SensitivityLevel.Public));
        }

        // Newly added relevant memory
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory(
            "mem_new_verify", projA, MemoryCategory.Lesson,
            "发版前必须跑本机验证 bash build/verify.sh", now, SensitivityLevel.Public));

        var projector = new MemoryPromptProjector(store, new LexicalMemoryRetriever(store));
        var res = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            ActorPartition: projA,
            Mode: MemoryInjectionMode.NormalTurn,
            SessionIncognito: false,
            CurrentTurnQuery: "发版前必须跑什么本机验证",
            EffectiveMaxInputBytes: 64 * 1024, // 10% = 6553 bytes (< 32 KiB)
            TargetModelMaxLevel: SensitivityLevel.Public,
            PriorSnapshots: [],
            AsOfUtc: now));

        Assert.True(res.PinnedBytesUsed <= MemoryPolicyDecisions.PinnedCoreMaxBytes);
        Assert.True(res.TotalMemoryBytesUsed <= res.TotalMemoryBudgetBytes);
        Assert.Equal(LayeredPromptAssembler.ComputePersonalMemoryBudget(64 * 1024), res.TotalMemoryBudgetBytes);
        Assert.NotEmpty(res.NewRecallSnapshotRefs);
        Assert.Equal("mem_new_verify", res.NewRecallSnapshotRefs[0].MemoryId);
        Assert.Contains("发版前必须跑本机验证", res.NewRecallBlock);
    }

    [Fact]
    public async Task Projector_A4_PreservesPrefixOnUnrecalledEditEvictsEditedRecalledAndResetsDedupAfterCompaction()
    {
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var partition = MemoryPartition.ForServer("t-1", "app-a", "u-1");
        var assembler = new LayeredPromptAssembler();

        var m1 = MemoryCoreTests.MakeMemory("mem_deploy", partition, MemoryCategory.Lesson,
            "发布流程必须先跑本机验证和签名检查", now.AddDays(-1));
        var m2 = MemoryCoreTests.MakeMemory("mem_style", partition, MemoryCategory.Preference,
            "周报采用三行结论格式", now.AddDays(-2));
        await store.CreateMemoryAsync(m1);
        await store.CreateMemoryAsync(m2);

        var projector = new MemoryPromptProjector(store, new LexicalMemoryRetriever(store));

        // Static System Prompt stays completely invariant across turns
        var sysT1 = assembler.AssembleStaticPrefix(
            LayeredPromptAssembler.DefaultLayer0SafetyBase, "业务说明", null, [], 128 * 1024);

        // Turn 1: recalls mem_deploy
        var t1 = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "发布流程本机验证", 128 * 1024,
            SensitivityLevel.Secret, PriorSnapshots: [], AsOfUtc: now));
        Assert.Single(t1.NewRecallSnapshotRefs, r => r.MemoryId == "mem_deploy");
        var turn1Block = t1.NewRecallBlock!;

        // Reference-only snapshot serialized to session log contains ZERO memory prose
        var snapJson = MemorySnapshotCodec.SerializeRefs(t1.NewRecallSnapshotRefs);
        Assert.DoesNotContain("发布流程必须先跑本机验证", snapJson);
        Assert.Contains("mem_deploy", snapJson);
        Assert.Contains(m1.ContentSha256, snapJson);

        var snapshots = new List<MemorySnapshotRecord>
        {
            new(SequenceNumber: 2, Kind: MemorySnapshotKind.Recall, Entries: MemorySnapshotCodec.DeserializeRefs(snapJson))
        };

        // Turn 3a: Add a brand-new memory AND edit unrecalled mem_style -> Turn 4 replay of Turn 1 is BYTE-IDENTICAL!
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("mem_extra", partition, MemoryCategory.Context,
            "新增测试环境端口 8088", now));
        await store.UpdateMemoryAsync(m2 with
        {
            Content = "周报改用五点清单格式",
            ContentSha256 = MemoryContentDigest.ComputeSha256("周报改用五点清单格式"),
            TokensText = MemoryTokenizer.BuildTokensText("周报改用五点清单格式"),
            UpdatedAtUtc = now.AddMinutes(1)
        });

        var sysT4 = assembler.AssembleStaticPrefix(
            LayeredPromptAssembler.DefaultLayer0SafetyBase, "业务说明", null, [], 128 * 1024);
        Assert.Equal(sysT1.SystemPrompt, sysT4.SystemPrompt);

        var t4a = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "发布流程本机验证", 128 * 1024,
            SensitivityLevel.Secret, PriorSnapshots: snapshots, AsOfUtc: now.AddMinutes(2)));

        // Prefix byte-for-byte identical (KV Cache hit!) and mem_deploy deduplicated from re-recall
        Assert.Equal(turn1Block, t4a.ReplayedSnapshots[0].RenderedBlock);
        Assert.DoesNotContain(t4a.NewRecallSnapshotRefs, r => r.MemoryId == "mem_deploy");

        // Turn 3b: Edit ALREADY-RECALLED mem_deploy -> old snapshot reference is evicted (no stale prose!),
        // dedup屏蔽 lifted, and NEW prose is re-recalled on Turn 4b!
        const string updatedDeployText = "发布流程必须先跑本机验证、签名检查与灰度回滚演练";
        await store.UpdateMemoryAsync(m1 with
        {
            Content = updatedDeployText,
            ContentSha256 = MemoryContentDigest.ComputeSha256(updatedDeployText),
            TokensText = MemoryTokenizer.BuildTokensText(updatedDeployText),
            UpdatedAtUtc = now.AddMinutes(3)
        });

        var t4b = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "发布流程本机验证", 128 * 1024,
            SensitivityLevel.Secret, PriorSnapshots: snapshots, AsOfUtc: now.AddMinutes(4)));

        Assert.Equal(string.Empty, t4b.ReplayedSnapshots[0].RenderedBlock); // old ref evicted!
        Assert.Equal(1, t4b.ReplayedSnapshots[0].EvictedCount);
        Assert.Single(t4b.NewRecallSnapshotRefs, r => r.MemoryId == "mem_deploy");
        Assert.Contains("灰度回滚演练", t4b.NewRecallBlock);

        // Turn 5: After compaction_summary at seq 10, prior snapshot at seq 2 no longer suppresses recall!
        var t5AfterCompaction = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "发布流程本机验证", 128 * 1024,
            SensitivityLevel.Secret,
            PriorSnapshots:
            [
                new(SequenceNumber: 2, Kind: MemorySnapshotKind.Recall, Entries: t4b.NewRecallSnapshotRefs)
            ],
            LastCompactionSummarySeq: 10,
            AsOfUtc: now.AddMinutes(5)));

        Assert.Single(t5AfterCompaction.NewRecallSnapshotRefs, r => r.MemoryId == "mem_deploy");
    }

    [Fact]
    public async Task Projector_A5_A6_UnifiedEvictionGateDropsDeletedAndOverWatermarkPinnedAndRecallAndStripsColdReview()
    {
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var partition = MemoryPartition.ForDesktopProject("local-u1", "proj-a");

        var pinConf = MemoryCoreTests.MakeMemory("mem_pin_conf", partition, MemoryCategory.Preference,
            "核心置顶机密规范：生产数据库仅限内网只读", now, SensitivityLevel.Confidential, pinned: true);
        var recConf = MemoryCoreTests.MakeMemory("mem_rec_conf", partition, MemoryCategory.Lesson,
            "结算接口机密故障码 PAY_9001 应对手册", now, SensitivityLevel.Confidential, pinned: false);
        await store.CreateMemoryAsync(pinConf);
        await store.CreateMemoryAsync(recConf);

        var projector = new MemoryPromptProjector(store, new LexicalMemoryRetriever(store));

        // Turn 1 on InternalOnly model (Secret ceiling): both pinned and recalled Confidential items injected
        var t1 = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "结算接口 PAY_9001", 128 * 1024,
            SensitivityLevel.Secret, PriorSnapshots: [], AsOfUtc: now));
        Assert.Single(t1.NewPinnedSnapshotRefs, r => r.MemoryId == "mem_pin_conf");
        Assert.Single(t1.NewRecallSnapshotRefs, r => r.MemoryId == "mem_rec_conf");

        // Snapshot JSONs carry ZERO prose
        var pinSnapJson = MemorySnapshotCodec.SerializeRefs(t1.NewPinnedSnapshotRefs);
        var recSnapJson = MemorySnapshotCodec.SerializeRefs(t1.NewRecallSnapshotRefs);
        Assert.DoesNotContain("生产数据库", pinSnapJson);
        Assert.DoesNotContain("PAY_9001", recSnapJson);

        var priorSnapshots = new MemorySnapshotRecord[]
        {
            new(1, MemorySnapshotKind.Pinned, MemorySnapshotCodec.DeserializeRefs(pinSnapJson)),
            new(2, MemorySnapshotKind.Recall, MemorySnapshotCodec.DeserializeRefs(recSnapJson))
        };

        // Turn 2a (A-5): Switch to ExternalByok (Public ceiling) -> BOTH pinned & recalled Confidential evicted + skip count returned!
        var t2LowTrust = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "结算接口 PAY_9001", 128 * 1024,
            SensitivityLevel.Public, PriorSnapshots: priorSnapshots, AsOfUtc: now.AddMinutes(1)));

        Assert.All(t2LowTrust.ReplayedSnapshots, b =>
        {
            Assert.Empty(b.SurvivingMemories);
            Assert.Equal(string.Empty, b.RenderedBlock);
            Assert.Equal(1, b.SkippedHighSensitivityCount);
        });
        Assert.Null(t2LowTrust.NewPinnedBlock);
        Assert.Null(t2LowTrust.NewRecallBlock);
        Assert.True(t2LowTrust.SkippedHighSensitivityCount >= 2);

        // Turn 2b (A-5): Physically delete both memories -> InternalOnly model also gets 0 surviving memories!
        await store.DeleteMemoryPermanentlyAsync("mem_pin_conf");
        await store.DeleteMemoryPermanentlyAsync("mem_rec_conf");
        var t2Deleted = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
            partition, MemoryInjectionMode.NormalTurn, false, "结算接口 PAY_9001", 128 * 1024,
            SensitivityLevel.Secret, PriorSnapshots: priorSnapshots, AsOfUtc: now.AddMinutes(2)));
        Assert.All(t2Deleted.ReplayedSnapshots, b => Assert.Equal(string.Empty, b.RenderedBlock));
        Assert.Null(t2Deleted.NewRecallBlock);

        // A-6: Cold review (desktop, server) and Liupei cold read ALWAYS produce strictly 0 memories!
        await store.CreateMemoryAsync(pinConf with { SensitivityLevel = SensitivityLevel.Public });
        await store.CreateMemoryAsync(recConf with { SensitivityLevel = SensitivityLevel.Public });
        foreach (var coldMode in new[]
        {
            MemoryInjectionMode.DesktopColdReview,
            MemoryInjectionMode.ServerColdReview,
            MemoryInjectionMode.LiupeiColdRead
        })
        {
            var coldRes = await projector.ProjectTurnAsync(new MemoryProjectionRequest(
                partition, coldMode, false, "结算接口 PAY_9001", 128 * 1024,
                SensitivityLevel.Secret, PriorSnapshots: priorSnapshots, AsOfUtc: now.AddMinutes(3)));
            Assert.Empty(coldRes.ReplayedSnapshots);
            Assert.Empty(coldRes.NewPinnedSnapshotRefs);
            Assert.Empty(coldRes.NewRecallSnapshotRefs);
            Assert.Null(coldRes.NewPinnedBlock);
            Assert.Null(coldRes.NewRecallBlock);
            Assert.Equal(0, coldRes.TotalMemoryBytesUsed);
        }
    }

    [Fact]
    public async Task PastSessionSearch_A10_EnforcesToolSchemaIncognitoScopeWatermarkPartitionCountsAndByteCaps()
    {
        // 1. Tool schema MUST NOT expose crossProject / crossClient / incognito parameters to the model
        using var schemaDoc = JsonDocument.Parse(PastSessionSearchToolContract.ParametersJsonSchema);
        var props = schemaDoc.RootElement.GetProperty("properties");
        var propNames = props.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
        Assert.Equal(["limit", "query"], propNames);

        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var deskProjA = MemoryPartition.ForDesktopProject("local-u1", "proj-a");
        var deskProjB = MemoryPartition.ForDesktopProject("local-u1", "proj-b");
        var deskGlobal = MemoryPartition.ForDesktopGlobal("local-u1");

        var desktopSessions = new[]
        {
            new PastSessionRecord("s_projA_pub", "项目 A 错误排查", deskProjA, Incognito: false, SensitivityLevel.Public, now.AddDays(-1),
                [new PastSessionMessageSnippet(1, "assistant", "查出错误码 ERR_SIGN_404，原因：" + new string('详', 600), now.AddDays(-1))]),
            new PastSessionRecord("s_projA_incog", "无痕会话", deskProjA, Incognito: true, SensitivityLevel.Public, now,
                [new PastSessionMessageSnippet(1, "user", "无痕查出错误码 ERR_SIGN_404", now)]),
            new PastSessionRecord("s_projA_secret", "项目 A 机密排障", deskProjA, Incognito: false, SensitivityLevel.Confidential, now,
                [new PastSessionMessageSnippet(1, "user", "机密环境错误码 ERR_SIGN_404", now)]),
            new PastSessionRecord("s_projB_pub", "项目 B 排障", deskProjB, Incognito: false, SensitivityLevel.Public, now,
                [new PastSessionMessageSnippet(1, "user", "项目 B 错误码 ERR_SIGN_404", now)]),
            new PastSessionRecord("s_projB_secret", "项目 B 机密排障", deskProjB, Incognito: false, SensitivityLevel.Secret, now,
                [new PastSessionMessageSnippet(1, "user", "项目 B 绝密错误码 ERR_SIGN_404", now)]),
            new PastSessionRecord("s_global_pub", "未绑定会话", deskGlobal, Incognito: false, SensitivityLevel.Public, now.AddDays(-2),
                [new PastSessionMessageSnippet(1, "user", "全局记录 ERR_SIGN_404 处理办法", now.AddDays(-2))])
        };

        var deskSearch = new SessionArchiveSearchService(new InMemoryArchiveSource(desktopSessions));

        // Desktop default (AllowCrossProjectFromHostPolicy=false, targetModel=Public):
        // - Returns s_projA_pub + s_global_pub
        // - Excludes incognito (s_projA_incog)
        // - Excludes Project B (both pub and secret)
        // - SkippedHighSensitivitySessions == 1 (ONLY s_projA_secret; MUST NOT leak s_projB_secret!)
        // - Excerpt truncated <= 1 KiB at UTF-8 rune boundary; total output <= 8 KiB
        var deskRes = await deskSearch.SearchAsync(new PastSessionSearchRequest(
            ActorPartition: deskProjA,
            Query: "ERR_SIGN_404",
            Limit: 5,
            CurrentSessionIncognito: false,
            TargetModelMaxLevel: SensitivityLevel.Public,
            AllowCrossProjectFromHostPolicy: false));

        Assert.Equal(2, deskRes.Matches.Count);
        Assert.Contains(deskRes.Matches, m => m.SessionId == "s_projA_pub");
        Assert.Contains(deskRes.Matches, m => m.SessionId == "s_global_pub");
        Assert.DoesNotContain(deskRes.Matches, m => m.SessionId == "s_projA_incog");
        Assert.DoesNotContain(deskRes.Matches, m => m.SessionId == "s_projB_pub");
        Assert.Equal(1, deskRes.SkippedHighSensitivitySessions);
        Assert.All(deskRes.Matches, m => Assert.True(CoreDigest.Utf8ByteCount(m.Excerpt) <= MemoryPolicyDecisions.PastSessionExcerptMaxBytes));
        Assert.True(deskRes.TotalOutputBytes <= MemoryPolicyDecisions.PastSessionTotalMaxBytes);
        Assert.Contains("source=\"tool_output\"", deskRes.RenderedFenceOutput);

        // Returned tool excerpt CANNOT pass save_memory verbatim user-typed provenance gate!
        var toolFact = new MemorySourceMessageFact(
            "curr-sess", 5, "tool", IsTypedByUser: false, MemoryWriteSourceKind.ToolOutput, deskRes.RenderedFenceOutput);
        var verify = MemoryProvenanceGate.VerifyVerbatim(toolFact, "curr-sess", "ERR_SIGN_404");
        Assert.False(verify.Verified);
        Assert.Equal(MemoryProvenanceGate.ErrorNonUserSource, verify.ErrorCode);

        // Server cross-client switch tests & cross-account/cross-tenant adversary checks
        var srvAppA = MemoryPartition.ForServer("t-1", "app-a", "u-1");
        var srvAppB = MemoryPartition.ForServer("t-1", "app-b", "u-1");
        var srvOtherUser = MemoryPartition.ForServer("t-1", "app-a", "u-2");
        var srvOtherTenant = MemoryPartition.ForServer("t-2", "app-a", "u-1");

        var serverSessions = new[]
        {
            new PastSessionRecord("srv_a", "App A 会话", srvAppA, false, SensitivityLevel.Public, now,
                [new PastSessionMessageSnippet(1, "user", "合同审批错误码 ERR_502", now)]),
            new PastSessionRecord("srv_b", "App B 会话", srvAppB, false, SensitivityLevel.Public, now,
                [new PastSessionMessageSnippet(1, "user", "App B 合同审批错误码 ERR_502", now)]),
            new PastSessionRecord("srv_b_secret", "App B 机密", srvAppB, false, SensitivityLevel.Secret, now,
                [new PastSessionMessageSnippet(1, "user", "App B 机密 ERR_502", now)]),
            new PastSessionRecord("srv_other_user", "他账户会话", srvOtherUser, false, SensitivityLevel.Secret, now,
                [new PastSessionMessageSnippet(1, "user", "他账户 ERR_502", now)]),
            new PastSessionRecord("srv_other_tenant", "他租户会话", srvOtherTenant, false, SensitivityLevel.Secret, now,
                [new PastSessionMessageSnippet(1, "user", "他租户 ERR_502", now)])
        };

        var srvSearch = new SessionArchiveSearchService(new InMemoryArchiveSource(serverSessions));

        // Switch OFF -> only srv_a; skipped count is 0 (does NOT leak srv_b_secret / other user / other tenant!)
        var srvOff = await srvSearch.SearchAsync(new PastSessionSearchRequest(
            srvAppA, "ERR_502", 10, false, SensitivityLevel.Public, CrossClientSessionRead: false));
        Assert.Single(srvOff.Matches, m => m.SessionId == "srv_a");
        Assert.Equal(0, srvOff.SkippedHighSensitivitySessions);

        // Switch ON -> returns srv_a + read-only srv_b with originClientAppId="app-b"; skipped count == 1 (srv_b_secret only!)
        var srvOn = await srvSearch.SearchAsync(new PastSessionSearchRequest(
            srvAppA, "ERR_502", 10, false, SensitivityLevel.Public, CrossClientSessionRead: true));
        Assert.Equal(2, srvOn.Matches.Count);
        var crossHit = Assert.Single(srvOn.Matches, m => m.SessionId == "srv_b");
        Assert.Equal("app-b", crossHit.OriginClientAppId);
        Assert.True(crossHit.ReadOnly);
        Assert.Equal(1, srvOn.SkippedHighSensitivitySessions);
        Assert.DoesNotContain(srvOn.Matches, m => m.SessionId is "srv_other_user" or "srv_other_tenant");
    }

    [Fact]
    public async Task PastSessionSearch_Enforces8KiBTotalOutputCapAcrossTenLongMatches()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var p = MemoryPartition.ForDesktopGlobal("local-u1");
        var sessions = Enumerable.Range(0, 12).Select(i =>
            new PastSessionRecord(
                $"sess_{i:D2}", $"长会话 {i:D2}", p, false, SensitivityLevel.Public, now.AddMinutes(-i),
                [new PastSessionMessageSnippet(1, "assistant", $"ERR_CAP_TEST " + new string('文', 500), now.AddMinutes(-i))]))
            .ToArray();

        var res = await new SessionArchiveSearchService(new InMemoryArchiveSource(sessions))
            .SearchAsync(new PastSessionSearchRequest(p, "ERR_CAP_TEST", Limit: 20, false, SensitivityLevel.Secret));

        Assert.True(res.Matches.Count <= MemoryPolicyDecisions.PastSessionMaxLimit);
        Assert.True(res.TotalOutputBytes <= MemoryPolicyDecisions.PastSessionTotalMaxBytes);
        Assert.True(CoreDigest.Utf8ByteCount(res.RenderedFenceOutput) <= MemoryPolicyDecisions.PastSessionTotalMaxBytes);
        Assert.True(res.Truncated);
    }
}
