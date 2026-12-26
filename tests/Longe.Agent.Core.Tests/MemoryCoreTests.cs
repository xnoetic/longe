using System.Collections.Concurrent;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// M11 (#210), D-102 (1A, 3A), Memory R-1, R-3, R-5, S-1, S-2, S-4, S-6, A-3, A-7, A-9.
// Unit tests for shared memory models, explicit-timezone relative time anchoring, and zero-dependency
// offline lexical retrieval (CJK bigrams, code identifiers, category decay, project boost, zero-hit degradation).

public sealed class MemoryCoreTests
{
    [Fact]
    public void MemoryCoreAssemblyRemainsZeroDependencyOnLocalStorage()
    {
        var referenced = typeof(MemoryPolicyDecisions).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.DoesNotContain(referenced, n => string.Equals(n, "Longe.LocalStorage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, n => string.Equals(n, "Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TimeAnchor_A7_AsiaShanghai0100_UsesLocalCalendarDateNotUtcAndDoesNotMutateContent()
    {
        // 2026-12-25 01:00+08:00 == 2026-12-24 17:00 UTC (previous calendar day in UTC!)
        var shanghaiEarlyMorningUtc = new DateTimeOffset(2026, 12, 24, 17, 0, 0, TimeSpan.Zero);
        const string content = "明天前先冻结支付接口，本周五前完成发版验收";

        var metaShanghai = MemoryTimeAnchorParser.Parse(content, shanghaiEarlyMorningUtc, "Asia/Shanghai");
        Assert.Equal("2026-12-25", metaShanghai.BaseDate);
        Assert.Equal("Asia/Shanghai", metaShanghai.TimeZoneId);
        Assert.Equal(2, metaShanghai.Anchors.Count);
        Assert.Equal(new OriginAnchorEntry("明天", "2026-12-26"), metaShanghai.Anchors[0]);
        Assert.Equal(new OriginAnchorEntry("本周五", "2026-12-25"), metaShanghai.Anchors[1]);

        // Contrast with UTC at the exact same instant -> baseDate is 2026-12-24, "明天" is 2026-12-25
        var metaUtc = MemoryTimeAnchorParser.Parse(content, shanghaiEarlyMorningUtc, "UTC");
        Assert.Equal("2026-12-24", metaUtc.BaseDate);
        Assert.Equal(new OriginAnchorEntry("明天", "2026-12-25"), metaUtc.Anchors[0]);

        // Round-trip JSON deterministically without mutating original content
        var json = metaShanghai.ToJson();
        var parsed = OriginAnchorMetadata.TryParseJson(json);
        Assert.NotNull(parsed);
        Assert.Equal("2026-12-25", parsed!.BaseDate);
        Assert.Equal("Asia/Shanghai", parsed.TimeZoneId);
        Assert.Equal(2, parsed.Anchors.Count);
    }

    [Fact]
    public void TimeAnchor_ResolvesEnglishAndChineseWeekdaysAndMonthBoundaries()
    {
        // Wednesday 2026-12-23 12:00 UTC
        var baseUtc = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var meta = MemoryTimeAnchorParser.Parse(
            "Ship tomorrow, freeze next Friday, review by end of month, 下周三复盘, 本月底结账",
            baseUtc,
            "UTC");

        Assert.Equal("2026-12-23", meta.BaseDate);
        Assert.Contains(meta.Anchors, a => a.Phrase.Equals("tomorrow", StringComparison.OrdinalIgnoreCase) && a.ResolvedDate == "2026-12-24");
        Assert.Contains(meta.Anchors, a => a.Phrase.Equals("next Friday", StringComparison.OrdinalIgnoreCase) && a.ResolvedDate == "2027-01-01");
        Assert.Contains(meta.Anchors, a => a.Phrase.Equals("end of month", StringComparison.OrdinalIgnoreCase) && a.ResolvedDate == "2026-12-31");
        Assert.Contains(meta.Anchors, a => a.Phrase == "下周三" && a.ResolvedDate == "2026-12-30");
        Assert.Contains(meta.Anchors, a => a.Phrase == "本月底" && a.ResolvedDate == "2026-12-31");
    }

    [Fact]
    public void TimeAnchor_InvalidAndDirectoryLikeTimeZoneFallsBackDeterministicallyToUtc()
    {
        var baseUtc = new DateTimeOffset(2026, 12, 25, 0, 30, 0, TimeSpan.Zero);
        var meta = MemoryTimeAnchorParser.Parse("今天上线", baseUtc, "Mars/Olympus_Mons");
        Assert.Equal("UTC", meta.TimeZoneId);
        Assert.Equal("2026-12-25", meta.BaseDate);
        Assert.Single(meta.Anchors, a => a.Phrase == "今天" && a.ResolvedDate == "2026-12-25");

        // Probe P10: directory-like Unix zone path ("Asia/") throws SecurityException on macOS/Linux; must fallback to UTC.
        var dirMeta = MemoryTimeAnchorParser.Parse("今天上线", baseUtc, "Asia/");
        Assert.Equal("UTC", dirMeta.TimeZoneId);
        Assert.Equal("2026-12-25", dirMeta.BaseDate);
    }

    [Fact]
    public void TimeAnchor_P10_AvoidsFalsePositivesAndResolvesCommonChineseAndEnglishExpressions()
    {
        // Friday 2026-12-25 10:00+08:00
        var baseUtc = new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero);

        // False positives MUST produce 0 anchors
        Assert.Empty(MemoryTimeAnchorParser.Parse("6月底前完成旧库迁移", baseUtc, "Asia/Shanghai").Anchors);
        Assert.Empty(MemoryTimeAnchorParser.Parse("每月底都要对账", baseUtc, "Asia/Shanghai").Anchors);
        Assert.Empty(MemoryTimeAnchorParser.Parse("每个月底出报表", baseUtc, "Asia/Shanghai").Anchors);
        Assert.Empty(MemoryTimeAnchorParser.Parse("以后天天先跑本机验证", baseUtc, "Asia/Shanghai").Anchors);
        Assert.Empty(MemoryTimeAnchorParser.Parse("然后天津分公司同步跟进", baseUtc, "Asia/Shanghai").Anchors);
        Assert.Empty(MemoryTimeAnchorParser.Parse("说明天线信号参数即可", baseUtc, "Asia/Shanghai").Anchors);

        // Accurate multi-week and last-month-end resolution
        var mNextNext = MemoryTimeAnchorParser.Parse("下下周三发版", baseUtc, "Asia/Shanghai");
        Assert.Single(mNextNext.Anchors, a => a.Phrase == "下下周三" && a.ResolvedDate == "2027-01-06");

        var mLastMonthEnd = MemoryTimeAnchorParser.Parse("上个月底结账", baseUtc, "Asia/Shanghai");
        Assert.Single(mLastMonthEnd.Anchors, a => a.Phrase == "上个月底" && a.ResolvedDate == "2026-11-30");

        // Common expressions previously missed in Probe P10
        Assert.Single(MemoryTimeAnchorParser.Parse("下星期三开会", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-30");
        Assert.Single(MemoryTimeAnchorParser.Parse("这星期五发布", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-25");
        Assert.Single(MemoryTimeAnchorParser.Parse("礼拜一复盘", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-28");
        Assert.Single(MemoryTimeAnchorParser.Parse("周五前交付", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-25");
        Assert.Single(MemoryTimeAnchorParser.Parse("三天后验收", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-28");
        Assert.Single(MemoryTimeAnchorParser.Parse("两周后切换", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2027-01-08");
        Assert.Single(MemoryTimeAnchorParser.Parse("年底前封版", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-31");
        Assert.Single(MemoryTimeAnchorParser.Parse("下周上线", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-28");
        Assert.Single(MemoryTimeAnchorParser.Parse("ship in 3 days", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-28");
        Assert.Single(MemoryTimeAnchorParser.Parse("finish by Friday", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-25");
        Assert.Single(MemoryTimeAnchorParser.Parse("deploy next week", baseUtc, "Asia/Shanghai").Anchors, a => a.ResolvedDate == "2026-12-28");

        // Phrase-granular preservation when appending a new phrase on a later day
        var mondayUtc = new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.Zero);
        var wednesdayUtc = new DateTimeOffset(2026, 12, 23, 2, 0, 0, TimeSpan.Zero);
        var orig = MemoryTimeAnchorParser.Parse("明天发布前核对证书", mondayUtc, "Asia/Shanghai");
        var merged = MemoryTimeAnchorParser.MergeAnchorsPreservingUnchanged(
            orig, null, "明天发布前核对证书，下周三复盘", wednesdayUtc, "Asia/Shanghai");
        Assert.Contains(merged.Anchors, a => a.Phrase == "明天" && a.ResolvedDate == "2026-12-22");
        Assert.Contains(merged.Anchors, a => a.Phrase == "下周三" && a.ResolvedDate == "2026-12-30");
    }

    [Fact]
    public async Task LexicalRetriever_P9_ChitchatAndFollowUpQueriesReturnZeroFalsePositives()
    {
        var store = new InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var globalP = MemoryPartition.ForDesktopGlobal("local-u1");

        string[] devMemories =
        [
            "连续集成流水线继承配置时必须锁定 dotnet SDK 版本",
            "发版前必须跑本机验证 bash build/verify.sh",
            "支付接口采用幂等键与版本乐观锁防止重复扣款",
            "macOS 签名公证失败排查先核对证书链",
            "数据库迁移脚本必须幂等且向下兼容旧版读取",
            "代码评审结论先给三行总结再列问题清单",
            "前端排版遵循 DESIGN.md OKLCH 令牌体系",
            "本机开发禁止启动 Docker 容器，重负载走远端主机"
        ];
        for (var i = 0; i < devMemories.Length; i++)
            await store.CreateMemoryAsync(MakeMemory($"mem_dev_{i}", globalP, MemoryCategory.Lesson, devMemories[i], now.AddDays(-i)));

        var retriever = new LexicalMemoryRetriever(store);
        string[] chitchatQueries =
        [
            "继续",
            "好的，就这样改吧",
            "可以，按你说的来",
            "先不用管这个",
            "不要这样写，换一种",
            "把上面的整理一下发我",
            "行吧，谢谢",
            "ok",
            "yes please continue"
        ];

        foreach (var q in chitchatQueries)
        {
            var res = await retriever.RetrieveAsync(new MemoryRetrievalRequest(globalP, q, SensitivityLevel.Secret, AsOfUtc: now));
            Assert.Empty(res.Hits);
        }
    }

    [Fact]
    public void Tokenizer_SplitsCodeIdentifiersAndCjkBigrams()
    {
        var tokens = MemoryTokenizer.Tokenize("macOS 签名公证失败时检查 OrderService_v2 和 camelCaseFlag");

        Assert.Contains("macos", tokens);
        Assert.Contains("签名", tokens);
        Assert.Contains("名公", tokens);
        Assert.Contains("公证", tokens);
        Assert.Contains("证失", tokens);
        Assert.Contains("失败", tokens);
        Assert.Contains("orderservice_v2", tokens);
        Assert.Contains("order", tokens);
        Assert.Contains("service", tokens);
        Assert.Contains("v2", tokens);
        Assert.Contains("camelcaseflag", tokens);
        Assert.Contains("camel", tokens);
        Assert.Contains("case", tokens);
        Assert.Contains("flag", tokens);
    }

    [Fact]
    public async Task LexicalRetriever_A9_OfflineBilingualAndCodeRecallIsDeterministicAndZeroNoiseOnContinue()
    {
        var store = new InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var projA = MemoryPartition.ForDesktopProject("local-u1", "proj-a");

        await store.CreateMemoryAsync(MakeMemory("mem_notarize", projA, MemoryCategory.Lesson,
            "macOS 签名公证失败排查：先检查 Developer ID 证书链和 notarytool 凭据", now.AddDays(-2)));
        await store.CreateMemoryAsync(MakeMemory("mem_grpc", projA, MemoryCategory.Context,
            "OrderServiceV2 使用 gRPC 协议并启用 ERR_CERT_EXPIRED 告警", now.AddDays(-1)));
        await store.CreateMemoryAsync(MakeMemory("mem_pref", MemoryPartition.ForDesktopGlobal("local-u1"),
            MemoryCategory.Preference, "回答一律先给三行结论再列清单", now.AddDays(-30)));

        var retriever = new LexicalMemoryRetriever(store);

        // Chinese phrase recall via CJK bigrams
        var res1 = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            projA, "怎么处理签名公证失败", SensitivityLevel.Secret, AsOfUtc: now));
        var res2 = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            projA, "怎么处理签名公证失败", SensitivityLevel.Secret, AsOfUtc: now));

        Assert.NotEmpty(res1.Hits);
        Assert.Equal("mem_notarize", res1.Hits[0].Record.MemoryId);
        // Byte-identical deterministic ordering across repeated queries
        Assert.Equal(
            res1.Hits.Select(h => (h.Record.MemoryId, h.Score)),
            res2.Hits.Select(h => (h.Record.MemoryId, h.Score)));

        // Code identifier recall
        var codeRes = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            projA, "OrderServiceV2 报 ERR_CERT_EXPIRED 怎么修", SensitivityLevel.Secret, AsOfUtc: now));
        Assert.NotEmpty(codeRes.Hits);
        Assert.Equal("mem_grpc", codeRes.Hits[0].Record.MemoryId);

        // Zero-keyword follow-up ("继续") returns strictly 0 hits without stuffing unrelated memories
        var emptyRes = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            projA, "继续", SensitivityLevel.Secret, AsOfUtc: now));
        Assert.Empty(emptyRes.Hits);
    }

    [Fact]
    public async Task LexicalRetriever_A1_A3_EnforcesProjectIsolationBoostDecayWatermarkAndNewRelevantOverOld()
    {
        var store = new InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var globalP = MemoryPartition.ForDesktopGlobal("local-u1");
        var projA = MemoryPartition.ForDesktopProject("local-u1", "proj-a");
        var projB = MemoryPartition.ForDesktopProject("local-u1", "proj-b");

        // 50 older unrelated memories
        for (var i = 0; i < 50; i++)
        {
            await store.CreateMemoryAsync(MakeMemory(
                $"mem_old_{i:D2}", globalP, MemoryCategory.Context,
                $"早期项目历史记录第 {i} 号，讨论普通办公采购和会议室预定细节",
                now.AddDays(-60 - i)));
        }

        // Brand-new relevant memory about release verification
        await store.CreateMemoryAsync(MakeMemory(
            "mem_release", projA, MemoryCategory.Lesson,
            "发版前必须跑本机验证 bash build/verify.sh 并核对产物摘要", now.AddMinutes(-5)));

        // Project B memory with identical topic MUST be hard-excluded when querying from Project A
        await store.CreateMemoryAsync(MakeMemory(
            "mem_proj_b_secret", projB, MemoryCategory.Lesson,
            "发版前必须跑本机验证（项目 B 专用密钥流程）", now));

        // High-sensitivity memory in Project A MUST be skipped for ExternalByok (Public ceiling)
        await store.CreateMemoryAsync(MakeMemory(
            "mem_proj_a_high", projA, MemoryCategory.Lesson,
            "发版前必须跑本机验证且核对机密生产凭据", now, SensitivityLevel.Confidential));

        // Archived and Pending entries MUST be excluded
        await store.CreateMemoryAsync(MakeMemory(
            "mem_archived", projA, MemoryCategory.Lesson,
            "发版前必须跑本机验证旧归档", now, status: MemoryLifecycleStatus.ArchivedSuperseded));

        var retriever = new LexicalMemoryRetriever(store);
        var result = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            ActorPartition: projA,
            QueryText: "发版前需要做什么本机验证",
            TargetModelMaxLevel: SensitivityLevel.Public,
            TopK: 8,
            AsOfUtc: now));

        Assert.NotEmpty(result.Hits);
        Assert.Equal("mem_release", result.Hits[0].Record.MemoryId);
        Assert.DoesNotContain(result.Hits, h => h.Record.MemoryId == "mem_proj_b_secret");
        Assert.DoesNotContain(result.Hits, h => h.Record.MemoryId == "mem_proj_a_high");
        Assert.DoesNotContain(result.Hits, h => h.Record.MemoryId == "mem_archived");
        Assert.Equal(1, result.SkippedHighSensitivityCount);
    }

    [Fact]
    public async Task LexicalRetriever_CategoryDecayAndScopeBoostAndDeterministicTieBreak()
    {
        var store = new InMemoryMemoryStore();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var globalP = MemoryPartition.ForDesktopGlobal("local-u1");
        var projA = MemoryPartition.ForDesktopProject("local-u1", "proj-a");

        // Preference has no decay; 90-day-old Status decays heavily (half-life 14 days)
        await store.CreateMemoryAsync(MakeMemory("mem_pref_old", globalP, MemoryCategory.Preference,
            "部署脚本统一走 pnpm 流水线", now.AddDays(-90)));
        await store.CreateMemoryAsync(MakeMemory("mem_status_old", globalP, MemoryCategory.Status,
            "部署脚本统一走 pnpm 流水线", now.AddDays(-90)));

        var retriever = new LexicalMemoryRetriever(store);
        var decayRes = await retriever.RetrieveAsync(new MemoryRetrievalRequest(
            globalP, "部署脚本 pnpm 流水线", SensitivityLevel.Secret, AsOfUtc: now));

        Assert.Equal(2, decayRes.Hits.Count);
        Assert.Equal("mem_pref_old", decayRes.Hits[0].Record.MemoryId);
        Assert.True(decayRes.Hits[0].Score > decayRes.Hits[1].Score * 10);

        // Current project gets 1.25x boost over identical global memory
        var store2 = new InMemoryMemoryStore();
        await store2.CreateMemoryAsync(MakeMemory("mem_a_global", globalP, MemoryCategory.Context,
            "接口协议走 gRPC 传输", now));
        await store2.CreateMemoryAsync(MakeMemory("mem_z_project", projA, MemoryCategory.Context,
            "接口协议走 gRPC 传输", now));

        var boostRes = await new LexicalMemoryRetriever(store2).RetrieveAsync(
            new MemoryRetrievalRequest(projA, "接口协议 gRPC", SensitivityLevel.Secret, AsOfUtc: now));
        Assert.Equal(2, boostRes.Hits.Count);
        Assert.Equal("mem_z_project", boostRes.Hits[0].Record.MemoryId);

        // Exact tie breaks by UpdatedAtUtc DESC then MemoryId ASC
        var store3 = new InMemoryMemoryStore();
        await store3.CreateMemoryAsync(MakeMemory("mem_b", globalP, MemoryCategory.Preference, "构建命令 dotnet test", now));
        await store3.CreateMemoryAsync(MakeMemory("mem_a", globalP, MemoryCategory.Preference, "构建命令 dotnet test", now));
        await store3.CreateMemoryAsync(MakeMemory("mem_c_newer", globalP, MemoryCategory.Preference, "构建命令 dotnet test", now.AddSeconds(1)));

        var tieRes = await new LexicalMemoryRetriever(store3).RetrieveAsync(
            new MemoryRetrievalRequest(globalP, "构建命令 dotnet test", SensitivityLevel.Secret, AsOfUtc: now.AddSeconds(5)));
        Assert.Equal(["mem_c_newer", "mem_a", "mem_b"], tieRes.Hits.Select(h => h.Record.MemoryId).ToArray());
    }

    internal static MemoryRecord MakeMemory(
        string id,
        MemoryPartition partition,
        MemoryCategory category,
        string content,
        DateTimeOffset timestamp,
        SensitivityLevel level = SensitivityLevel.Public,
        MemoryLifecycleStatus status = MemoryLifecycleStatus.Active,
        bool pinned = false,
        int pinOrder = 0) =>
        new(
            MemoryId: id,
            TenantId: partition.TenantId,
            ClientAppId: partition.ClientAppId,
            AccountId: partition.AccountId,
            ScopeKind: partition.ScopeKind,
            ScopeId: partition.NormalizedScopeId,
            Category: category,
            Content: content,
            ContentSha256: MemoryContentDigest.ComputeSha256(content),
            Pinned: pinned,
            PinOrder: pinOrder,
            SourceSessionId: "sess-1",
            SourceSeq: 1,
            SensitivityLevel: level,
            AutoSaved: false,
            TimeZoneId: "UTC",
            OriginAnchorsJson: null,
            Status: status,
            SupersededBy: null,
            ConsolidationBatchId: null,
            ArchivedAtUtc: status == MemoryLifecycleStatus.ArchivedSuperseded ? timestamp : null,
            TokensText: MemoryTokenizer.BuildTokensText(content),
            CreatedAtUtc: timestamp,
            UpdatedAtUtc: timestamp);

    internal sealed class InMemoryMemoryStore : IMemoryStorePort
    {
        public ConcurrentDictionary<string, MemoryRecord> Memories { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, MemoryCandidateRecord> Candidates { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, MemoryVectorRecord> Vectors { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<MemoryRecord>> ListMemoriesAsync(MemoryQueryFilter filter, CancellationToken ct = default)
        {
            var items = Memories.Values
                .Where(m =>
                    string.Equals(m.TenantId, filter.OwnerPartition.TenantId, StringComparison.Ordinal) &&
                    string.Equals(m.ClientAppId, filter.OwnerPartition.ClientAppId, StringComparison.Ordinal) &&
                    string.Equals(m.AccountId, filter.OwnerPartition.AccountId, StringComparison.Ordinal))
                .Where(m => filter.IncludeArchived || m.Status == MemoryLifecycleStatus.Active)
                .Where(m => !filter.Category.HasValue || m.Category == filter.Category.Value)
                .Where(m => !filter.PinnedOnly.HasValue || m.Pinned == filter.PinnedOnly.Value)
                .OrderByDescending(m => m.UpdatedAtUtc)
                .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(items);
        }

        public Task<MemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default) =>
            Task.FromResult(Memories.TryGetValue(memoryId, out var r) ? r : null);

        public Task<IReadOnlyDictionary<string, MemoryRecord>> GetMemoriesByIdsAsync(IReadOnlyList<string> memoryIds, CancellationToken ct = default)
        {
            var map = new Dictionary<string, MemoryRecord>(StringComparer.Ordinal);
            foreach (var id in memoryIds)
            {
                if (Memories.TryGetValue(id, out var r))
                    map[id] = r;
            }
            return Task.FromResult<IReadOnlyDictionary<string, MemoryRecord>>(map);
        }

        public Task CreateMemoryAsync(MemoryRecord record, CancellationToken ct = default)
        {
            Memories[record.MemoryId] = record;
            return Task.CompletedTask;
        }

        public Task<MemoryRecord?> UpdateMemoryAsync(MemoryRecord record, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
        {
            if (!Memories.TryGetValue(record.MemoryId, out var current) ||
                current.Status != MemoryLifecycleStatus.Active || record.Status != MemoryLifecycleStatus.Active ||
                expectedUpdatedAt.HasValue && current.UpdatedAtUtc != expectedUpdatedAt)
                return Task.FromResult<MemoryRecord?>(null);
            Memories[record.MemoryId] = record;
            return Task.FromResult<MemoryRecord?>(record);
        }

        private readonly object storeLock = new();

        public async Task<bool> DeleteMemoryPermanentlyAsync(string memoryId, CancellationToken ct = default) =>
            (await DeleteMemoryCascadeAsync(memoryId, ct).ConfigureAwait(false)).Count > 0;

        public Task<IReadOnlySet<string>> DeleteMemoryCascadeAsync(string memoryId, CancellationToken ct = default)
        {
            lock (storeLock)
            {
                var toDelete = new HashSet<string>(StringComparer.Ordinal);
                if (!Memories.ContainsKey(memoryId))
                    return Task.FromResult<IReadOnlySet<string>>(toDelete);
                toDelete.Add(memoryId);
                var expanded = true;
                while (expanded)
                {
                    expanded = false;
                    foreach (var m in Memories.Values)
                    {
                        if (m.Status == MemoryLifecycleStatus.ArchivedSuperseded &&
                            m.SupersededBy is not null &&
                            toDelete.Contains(m.SupersededBy) &&
                            toDelete.Add(m.MemoryId))
                        {
                            expanded = true;
                        }
                    }
                }

                foreach (var id in toDelete)
                {
                    Memories.TryRemove(id, out _);
                    Vectors.TryRemove(id, out _);
                    Candidates.TryRemove(id, out _);
                }
                return Task.FromResult<IReadOnlySet<string>>(toDelete);
            }
        }

        public Task<IReadOnlyList<MemoryCandidateRecord>> ListCandidatesAsync(
            MemoryPartition ownerPartition, bool includeAllDesktopScopes = false, CancellationToken ct = default)
        {
            var items = Candidates.Values
                .Where(c =>
                    string.Equals(c.TenantId, ownerPartition.TenantId, StringComparison.Ordinal) &&
                    string.Equals(c.ClientAppId, ownerPartition.ClientAppId, StringComparison.Ordinal) &&
                    string.Equals(c.AccountId, ownerPartition.AccountId, StringComparison.Ordinal))
                .OrderByDescending(c => c.ProposedAtUtc)
                .ThenBy(c => c.CandidateId, StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult<IReadOnlyList<MemoryCandidateRecord>>(items);
        }

        public Task<int> CountCandidatesAsync(MemoryPartition ownerPartition, CancellationToken ct = default)
        {
            var count = Candidates.Values.Count(c =>
                string.Equals(c.TenantId, ownerPartition.TenantId, StringComparison.Ordinal) &&
                string.Equals(c.ClientAppId, ownerPartition.ClientAppId, StringComparison.Ordinal) &&
                string.Equals(c.AccountId, ownerPartition.AccountId, StringComparison.Ordinal));
            return Task.FromResult(count);
        }

        public Task<MemoryCandidateRecord?> GetCandidateByIdAsync(string candidateId, CancellationToken ct = default) =>
            Task.FromResult(Candidates.TryGetValue(candidateId, out var c) ? c : null);

        public Task CreateCandidateAsync(MemoryCandidateRecord candidate, CancellationToken ct = default)
        {
            Candidates[candidate.CandidateId] = candidate;
            return Task.CompletedTask;
        }

        public Task<bool> CreateCandidateAtomicAsync(MemoryCandidateRecord candidate, int maxPerPartition, CancellationToken ct = default)
        {
            lock (storeLock)
            {
                var count = Candidates.Values.Count(c =>
                    string.Equals(c.TenantId, candidate.TenantId, StringComparison.Ordinal) &&
                    string.Equals(c.ClientAppId, candidate.ClientAppId, StringComparison.Ordinal) &&
                    string.Equals(c.AccountId, candidate.AccountId, StringComparison.Ordinal));
                if (count >= maxPerPartition)
                    return Task.FromResult(false);
                Candidates[candidate.CandidateId] = candidate;
                return Task.FromResult(true);
            }
        }

        public Task<bool> DeleteCandidatePermanentlyAsync(string candidateId, CancellationToken ct = default) =>
            Task.FromResult(Candidates.TryRemove(candidateId, out _));

        public Task<MemoryRecord?> PromoteCandidateAtomicallyAsync(
            string candidateId, MemoryRecord promotedMemory, CancellationToken ct = default)
        {
            lock (storeLock)
            {
                if (!Candidates.TryRemove(candidateId, out _))
                    return Task.FromResult<MemoryRecord?>(null);
                Memories[promotedMemory.MemoryId] = promotedMemory;
                return Task.FromResult<MemoryRecord?>(promotedMemory);
            }
        }

        public Task CommitConsolidationBatchAsync(ConsolidationBatchCommit commit, CancellationToken ct = default) =>
            CommitConsolidationBatchesAsync([commit], ct);

        public Task<bool> CommitConsolidationBatchesAsync(IReadOnlyList<ConsolidationBatchCommit> commits, CancellationToken ct = default)
        {
            lock (storeLock)
            {
                foreach (var commit in commits)
                {
                    if (commit.ExpectedSources is not null)
                    {
                        foreach (var exp in commit.ExpectedSources)
                        {
                            if (!Memories.TryGetValue(exp.MemoryId, out var cur) ||
                                cur.Status != MemoryLifecycleStatus.Active ||
                                cur.Pinned ||
                                !string.Equals(cur.ContentSha256, exp.ExpectedContentSha256, StringComparison.Ordinal))
                            {
                                return Task.FromResult(false);
                            }
                        }
                    }
                }

                foreach (var commit in commits)
                {
                    Memories[commit.MergedRecord.MemoryId] = commit.MergedRecord;
                    foreach (var srcId in commit.SupersededMemoryIds)
                    {
                        if (Memories.TryGetValue(srcId, out var existing))
                        {
                            Memories[srcId] = existing with
                            {
                                Status = MemoryLifecycleStatus.ArchivedSuperseded,
                                SupersededBy = commit.MergedRecord.MemoryId,
                                ConsolidationBatchId = commit.BatchId,
                                ArchivedAtUtc = commit.ArchivedAtUtc
                            };
                        }
                        Vectors.TryRemove(srcId, out _);
                    }
                }
                return Task.FromResult(true);
            }
        }

        public Task<IReadOnlyList<MemoryRecord>> ListArchivedByBatchAsync(
            MemoryPartition ownerPartition, string batchId, CancellationToken ct = default)
        {
            var items = Memories.Values
                .Where(m =>
                    string.Equals(m.TenantId, ownerPartition.TenantId, StringComparison.Ordinal) &&
                    string.Equals(m.ClientAppId, ownerPartition.ClientAppId, StringComparison.Ordinal) &&
                    string.Equals(m.AccountId, ownerPartition.AccountId, StringComparison.Ordinal) &&
                    m.Status == MemoryLifecycleStatus.ArchivedSuperseded &&
                    string.Equals(m.ConsolidationBatchId, batchId, StringComparison.Ordinal))
                .ToArray();
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(items);
        }

        public Task<bool> CommitConsolidationRestoreAsync(ConsolidationRestoreCommit restore, CancellationToken ct = default) =>
            CommitConsolidationRestoresAsync([restore], ct);

        public Task<bool> CommitConsolidationRestoresAsync(IReadOnlyList<ConsolidationRestoreCommit> restores, CancellationToken ct = default)
        {
            lock (storeLock)
            {
                foreach (var restore in restores)
                {
                    Memories.TryGetValue(restore.MergedMemoryId, out var product);
                    if (product?.UpdatedAtUtc != restore.ExpectedMergedUpdatedAtUtc ||
                        product is { Status: not MemoryLifecycleStatus.Active } ||
                        restore.RestoreSourceMemoryIds.Any(id => !Memories.TryGetValue(id, out var source) ||
                            source.Status != MemoryLifecycleStatus.ArchivedSuperseded ||
                            source.ConsolidationBatchId != restore.BatchId || source.SupersededBy != restore.MergedMemoryId))
                        return Task.FromResult(false);
                }
                foreach (var restore in restores)
                {
                    if (restore.ExpectedMergedUpdatedAtUtc is not null)
                    {
                        Memories.TryRemove(restore.MergedMemoryId, out _);
                        Vectors.TryRemove(restore.MergedMemoryId, out _);
                    }

                    foreach (var id in restore.RestoreSourceMemoryIds)
                    {
                        if (Memories.TryGetValue(id, out var existing))
                        {
                            Memories[id] = existing with
                            {
                                Status = MemoryLifecycleStatus.Active,
                                SupersededBy = null,
                                ConsolidationBatchId = null,
                                ArchivedAtUtc = null
                            };
                        }
                    }
                }
            }
            return Task.FromResult(true);
        }

        public Task<int> PurgeExpiredArchivesAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
        {
            var expired = Memories.Values
                .Where(m => m.Status == MemoryLifecycleStatus.ArchivedSuperseded &&
                            m.ArchivedAtUtc.HasValue && m.ArchivedAtUtc.Value <= cutoffUtc)
                .Select(m => m.MemoryId)
                .ToArray();
            foreach (var id in expired)
            {
                Memories.TryRemove(id, out _);
                Vectors.TryRemove(id, out _);
            }
            return Task.FromResult(expired.Length);
        }

        public Task UpsertVectorAsync(MemoryVectorRecord vector, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
        {
            if (Memories.TryGetValue(vector.MemoryId, out var live) && live.Status == MemoryLifecycleStatus.Active &&
                live.ContentSha256 == vector.ContentSha256 && (!expectedUpdatedAt.HasValue || live.UpdatedAtUtc == expectedUpdatedAt))
                Vectors[vector.MemoryId] = vector;
            return Task.CompletedTask;
        }

        public Task DeleteVectorsForMemoryAsync(string memoryId, CancellationToken ct = default)
        {
            Vectors.TryRemove(memoryId, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MemoryVectorRecord>> ListActiveVectorsAsync(
            MemoryPartition ownerPartition,
            string embeddingProvider,
            string embeddingModelId,
            int vectorDim,
            CancellationToken ct = default)
        {
            var items = Vectors.Values
                .Where(v =>
                    string.Equals(v.EmbeddingProvider, embeddingProvider, StringComparison.Ordinal) &&
                    string.Equals(v.EmbeddingModelId, embeddingModelId, StringComparison.Ordinal) &&
                    v.VectorDim == vectorDim &&
                    Memories.TryGetValue(v.MemoryId, out var m) &&
                    m.Status == MemoryLifecycleStatus.Active &&
                    string.Equals(m.TenantId, ownerPartition.TenantId, StringComparison.Ordinal) &&
                    string.Equals(m.ClientAppId, ownerPartition.ClientAppId, StringComparison.Ordinal) &&
                    string.Equals(m.AccountId, ownerPartition.AccountId, StringComparison.Ordinal))
                .ToArray();
            return Task.FromResult<IReadOnlyList<MemoryVectorRecord>>(items);
        }

        public Task<MemoryPurgeReceipt> PurgePartitionDataAsync(
            string tenantId,
            string? clientAppId,
            string accountId,
            CancellationToken ct = default)
        {
            bool Matches(string t, string c, string a) =>
                string.Equals(t, tenantId, StringComparison.Ordinal) &&
                string.Equals(a, accountId, StringComparison.Ordinal) &&
                (clientAppId is null || string.Equals(c, clientAppId, StringComparison.Ordinal));

            var delMem = 0;
            var delArch = 0;
            var delVec = 0;
            foreach (var m in Memories.Values.Where(x => Matches(x.TenantId, x.ClientAppId, x.AccountId)).ToArray())
            {
                if (Memories.TryRemove(m.MemoryId, out _))
                {
                    if (m.Status == MemoryLifecycleStatus.ArchivedSuperseded) delArch++;
                    else delMem++;
                }
                if (Vectors.TryRemove(m.MemoryId, out _)) delVec++;
            }

            var delCand = 0;
            foreach (var c in Candidates.Values.Where(x => Matches(x.TenantId, x.ClientAppId, x.AccountId)).ToArray())
            {
                if (Candidates.TryRemove(c.CandidateId, out _)) delCand++;
            }

            return Task.FromResult(new MemoryPurgeReceipt(
                tenantId, clientAppId, accountId, delMem, delCand, delArch, delVec, DateTimeOffset.UtcNow));
        }
    }
}
