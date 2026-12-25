using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Longe.Worker.Storage;
using Microsoft.Data.Sqlite;

namespace Longe.PerfHarness;

// #236 (M12 01 PR-0): Deterministic synthetic large-store fixture generator.
// Generates ZERO real user data: all sessions, events, memories, apps, wirings and Worker rows
// come from a fixed PRNG seed and synthetic Chinese/English/code-identifier templates.
// Raw output directories stay strictly outside tracked git trees unless explicitly under artifacts/.

internal sealed record FixtureOptions(
    string OutputDir,
    int Sessions,
    int EventsPerSession,
    int Memories,
    int Apps,
    int Wirings,
    int Seed,
    string RepoRoot);

internal sealed record FixtureManifest(
    string Schema,
    int Seed,
    string GeneratedAtUtc,
    string WorkbenchOwnerIdentity,
    int DesktopSessions,
    int DesktopEventsPerSession,
    int DesktopTotalEvents,
    long DesktopSessionDirBytes,
    int DesktopApps,
    int DesktopWirings,
    int M11Memories,
    int M11Candidates,
    long M11DbBytes,
    int WorkerSessions,
    int WorkerEntries,
    int WorkerMemories,
    long WorkerDbBytes,
    string[] SampleSessionIds,
    string[] SampleProjectIds,
    string[] SearchHitTerms);

internal static class FixtureGenerator
{
    private const UnixFileMode DirMode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly string[] ChineseTopics =
    [
        "发布说明先写影响面再列改动清单",
        "桌面客户端首帧先出纯色窗口再创建网页视图",
        "统一记忆系统默认使用零依赖词法检索与二元组",
        "支付接口冻结前核对幂等键与版本号",
        "冷复核阶段必须剥离全部置顶与历史召回快照",
        "磁盘写入暂停时记忆写入与整理必须明确拒绝",
        "签名公证流程先由里到外重签再提交磁盘镜像",
        "多项目记忆按身份摘要硬隔离避免串味",
        "服务端离职清理立即物理删除会话记忆与密钥",
        "会话哈希链完整性校验拒绝未终结损坏记录"
    ];

    private static readonly string[] EnglishTerms =
    [
        "release_checklist", "explainQueryPlan", "sqlite_autoindex", "phys_footprint",
        "os_signpost", "session_entries", "tokens_text", "memory_candidates",
        "JournalProjection", "cold_review", "idempotency_key", "hash_chain"
    ];

    private static readonly string[] Categories = ["preference", "context", "lesson", "status"];

    private sealed record CatalogHeader(byte[] PublicKey, SignedBundle Bundle, string Editor, byte[] EditorSignature, JsonElement SkillsSignature = default);

    public static async Task<FixtureManifest> GenerateAsync(FixtureOptions options)
    {
        var outDir = Path.GetFullPath(options.OutputDir);
        EnsureSafeOutputPath(outDir, options.RepoRoot);
        if (Directory.Exists(outDir))
            Directory.Delete(outDir, recursive: true);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(outDir);
        else
        {
            Directory.CreateDirectory(outDir, DirMode700);
            File.SetUnixFileMode(outDir, DirMode700);
        }

        var rng = new Random(options.Seed);
        var baseTime = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var workbenchOwner = ReadBundledWorkbenchOwner(options.RepoRoot);
        var projectIds = Enumerable.Range(0, 8)
            .Select(i => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"synthetic-project-{i}-seed-{options.Seed}"))))
            .ToArray();

        // 1. Desktop Host profile + synthetic installed apps + wirings.
        var profileDir = Path.Combine(outDir, "desktop-profile");
        var (appsCreated, wiringsCreated) = GenerateDesktopProfile(profileDir, options.Apps, options.Wirings, baseTime);

        // 2. Desktop hash-chained .events + .head sessions (2,048 sessions, 24,576+ events).
        var sessionsDir = Path.Combine(profileDir, "workbench-sessions-v1");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(sessionsDir);
        else
        {
            Directory.CreateDirectory(sessionsDir, DirMode700);
            File.SetUnixFileMode(sessionsDir, DirMode700);
        }

        var (sampleIds, totalEvents, sessionDirBytes) = GenerateDesktopSessions(
            sessionsDir, workbenchOwner, projectIds, options.Sessions, options.EventsPerSession, baseTime, rng);

        // 3. M11 desktop memory contract SQLite DB (docs/memory-system.md §6.1 / §8.1).
        var m11DbPath = Path.Combine(outDir, "desktop-memory-contract.db");
        var m11Candidates = await GenerateM11MemoryContractDbAsync(
            m11DbPath, projectIds, options.Memories, baseTime, rng).ConfigureAwait(false);
        var m11DbBytes = new FileInfo(m11DbPath).Length;

        // 4. Longe.Worker SQLite DB built via real SqliteWorkerStore.
        var workerDbPath = Path.Combine(outDir, "worker.db");
        var (workerEntries, workerDbBytes) = await GenerateWorkerDbAsync(
            workerDbPath, options.Sessions, options.EventsPerSession, options.Memories, baseTime, rng).ConfigureAwait(false);

        var manifest = new FixtureManifest(
            Schema: "longe-pr0-fixture-v1",
            Seed: options.Seed,
            GeneratedAtUtc: baseTime.ToString("O", CultureInfo.InvariantCulture),
            WorkbenchOwnerIdentity: workbenchOwner,
            DesktopSessions: options.Sessions,
            DesktopEventsPerSession: options.EventsPerSession,
            DesktopTotalEvents: totalEvents,
            DesktopSessionDirBytes: sessionDirBytes,
            DesktopApps: appsCreated,
            DesktopWirings: wiringsCreated,
            M11Memories: options.Memories,
            M11Candidates: m11Candidates,
            M11DbBytes: m11DbBytes,
            WorkerSessions: options.Sessions,
            WorkerEntries: workerEntries,
            WorkerMemories: options.Memories,
            WorkerDbBytes: workerDbBytes,
            SampleSessionIds: sampleIds,
            SampleProjectIds: projectIds,
            SearchHitTerms: ["release_checklist", "支付接口", "explainQueryPlan"]);

        var manifestPath = Path.Combine(outDir, "fixture-manifest.json");
        await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        })).ConfigureAwait(false);

        return manifest;
    }

    private static void EnsureSafeOutputPath(string outDir, string repoRoot)
    {
        var normalizedOut = Path.GetFullPath(outDir);
        var normalizedRepo = Path.GetFullPath(repoRoot);
        var artifactsDir = Path.Combine(normalizedRepo, "artifacts");
        var insideRepo = normalizedOut.StartsWith(normalizedRepo + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                         string.Equals(normalizedOut, normalizedRepo, StringComparison.Ordinal);
        var insideArtifacts = normalizedOut.StartsWith(artifactsDir + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                              string.Equals(normalizedOut, artifactsDir, StringComparison.Ordinal);
        if (insideRepo && !insideArtifacts)
            throw new InvalidOperationException($"Refusing to write raw synthetic fixtures inside tracked repo directory: {normalizedOut}");
    }

    private static string ReadBundledWorkbenchOwner(string repoRoot)
    {
        var catalogPath = Path.Combine(repoRoot, "apps", "development-catalog.json");
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException($"Missing bundled catalog: {catalogPath}");
        var bytes = File.ReadAllBytes(catalogPath);
        var catalog = JsonSerializer.Deserialize<CatalogHeader>(bytes, DevelopmentProfile.Json)
            ?? throw new InvalidDataException("Invalid development-catalog.json");
        var verified = VerifiedPackage.Inspect(catalog.Bundle, catalog.PublicKey);
        return verified.Owner;
    }

    private static (int Apps, int Wirings) GenerateDesktopProfile(string profileDir, int appCount, int wiringCount, DateTimeOffset baseTime)
    {
        DevelopmentProfile.InitializeHost(profileDir);
        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = author.ExportSubjectPublicKeyInfo();
        var fingerprint = Wire.Hash(spki);
        var spkiPath = Path.Combine(profileDir, VerifiedPackage.TrustFile);
        File.WriteAllBytes(spkiPath, spki);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(spkiPath, FileMode600);
        DevelopmentProfile.Store(profileDir, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));

        var apps = Math.Max(2, appCount);
        var appInfos = new List<(string Identity, string Key, string Iface, string Digest)>(apps);
        var appsRoot = Path.Combine(profileDir, "applications");

        for (var i = 0; i < apps; i++)
        {
            var packageId = $"perf.synthetic.app{i}";
            var identity = $"{packageId}@{fingerprint}";
            var key = Wire.Hash(Encoding.UTF8.GetBytes(identity));
            var iface = $"{packageId}.service@1";
            var operations = new[] { new InterfaceOperation("readItem", "read", ["id"], ["value"]) };
            var provided = new[] { new ProvidedInterface(iface, operations) };
            var digest = Interfaces.Digest(provided[0]);

            // Wire each app to up to two peer apps' interfaces so wiring records are genuine & valid.
            var consumed = new List<ConsumedInterface>();
            for (var offset = 1; offset <= 2 && apps > 2; offset++)
            {
                var targetIdx = (i + offset) % apps;
                var targetIface = $"perf.synthetic.app{targetIdx}.service@1";
                consumed.Add(new ConsumedInterface(targetIface, ["readItem"], "one"));
            }

            var manifest = new ApplicationManifest(
                PackageId: packageId,
                Name: $"合成应用 {i}",
                Version: "1.0.0",
                Kind: "bundle",
                Entry: $"app{i}.html",
                Contract: ">=1.0.0 <2.0.0",
                Capabilities: ["data.read"],
                Provides: provided,
                Consumes: consumed.Count > 0 ? [.. consumed] : null);

            var manifestJson = JsonSerializer.Serialize(manifest, DevelopmentProfile.Json);
            var files = new Dictionary<string, byte[]>
            {
                [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifestJson),
                [manifest.Entry] = Encoding.UTF8.GetBytes($"<!doctype html><html><body>Synthetic app {i}</body></html>")
            };
            var archiveBytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
            var signature = author.SignData(archiveBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var bundle = new SignedBundle(manifestJson, Convert.ToBase64String(signature), Archive: Convert.ToBase64String(archiveBytes));

            var appDir = Path.Combine(appsRoot, key);
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(appDir);
            else
            {
                Directory.CreateDirectory(appDir, DirMode700);
                File.SetUnixFileMode(appDir, DirMode700);
            }

            var claims = new WiringClaims(
                Capabilities: ["data.read"],
                Offers: [new OfferClaim(iface, digest, 1)],
                Uses: consumed.Select(c => new UseClaim(c.Interface, c.Many, c.Scope, 1)).ToArray());

            var receipt = new Receipt(
                Actor: "user",
                RequestId: DeterministicHexId(900_000 + i),
                Fingerprint: fingerprint,
                Action: "install",
                Phase: "applied",
                Code: "OK",
                TargetVersion: "1.0.0",
                Digest: Wire.Hash(archiveBytes),
                Generation: 1,
                Revision: 1);

            var registry = new Registry(
                Schema: 1,
                Identity: identity,
                State: "active",
                Revision: 1,
                Generation: 1,
                Active: bundle,
                Pending: null,
                Receipts: [receipt],
                Recovery: null,
                Wiring: claims);

            DevelopmentProfile.Store(appDir, "identity.json", new AppLabel(identity, manifest.Name));
            DevelopmentProfile.Store(appDir, DevelopmentProfile.Registry, registry);
            DevelopmentProfile.Store(appDir, DevelopmentProfile.Draft, Draft.Empty(identity));
            appInfos.Add((identity, key, iface, digest));
        }

        // Build valid WiringLedger consents matching the declared provides/consumes.
        var consents = new List<WiringConsent>();
        var settled = new List<WiringLink>();
        long serial = 0;
        for (var i = 0; i < appInfos.Count && consents.Count < wiringCount; i++)
        {
            for (var offset = 1; offset <= 2 && consents.Count < wiringCount && appInfos.Count > 2; offset++)
            {
                var target = appInfos[(i + offset) % appInfos.Count];
                var user = appInfos[i];
                if (user.Identity == target.Identity) continue;
                consents.Add(new WiringConsent(
                    User: user.Identity,
                    Provider: target.Identity,
                    Interface: target.Iface,
                    Digest: target.Digest,
                    Scope: ["readItem"],
                    UserKey: user.Key,
                    ProviderKey: target.Key,
                    UserCapabilities: ["data.read"],
                    ProviderCapabilities: ["data.read"],
                    UserAt: 1,
                    ProviderAt: 1,
                    Serial: serial++));
                settled.Add(new WiringLink(user.Identity, target.Identity, target.Iface));
            }
        }

        DevelopmentProfile.Store(profileDir, WiringLedger.File, new WiringLedger(serial, [.. consents], [.. settled]));
        return (appInfos.Count, consents.Count);
    }

    private sealed record JournalEnvelope(int Version, string Owner, string Session, string Previous, Entry Event);
    private sealed record JournalFrame(string Hash, byte[] Payload);
    private sealed record JournalCursor(int Version, string Owner, string Session, long Seq, string Hash);

    private static (string[] SampleIds, int TotalEvents, long DirBytes) GenerateDesktopSessions(
        string sessionsDir,
        string owner,
        string[] projectIds,
        int sessionCount,
        int eventsPerSession,
        DateTimeOffset baseTime,
        Random rng)
    {
        var minEvents = Math.Max(10, eventsPerSession);
        var sampleIds = new List<string>(8);
        var totalEvents = 0;
        long totalBytes = 0;
        var frameBuf = new MemoryStream(8192);

        for (var i = 0; i < sessionCount; i++)
        {
            var id = DeterministicHexId(i + 1);
            if (sampleIds.Count < 8 && (i == 0 || i == sessionCount / 4 || i == sessionCount / 2 || i == sessionCount - 1))
                sampleIds.Add(id);

            var hasProject = i % 5 == 0;
            var projectId = hasProject ? projectIds[i % projectIds.Length] : null;
            var projectName = hasProject ? $"synthetic-proj-{i % projectIds.Length}" : null;
            var pinned = i % 37 == 0;
            var archived = i % 43 == 0;
            var topic = ChineseTopics[i % ChineseTopics.Length];
            var eng = EnglishTerms[i % EnglishTerms.Length];
            var head = "";
            long seq = 0;
            var sessionTime = baseTime.AddMinutes(i * 7);
            frameBuf.SetLength(0);

            void Push(Note note, int secOffset)
            {
                seq++;
                var entry = new Entry(seq, sessionTime.AddSeconds(secOffset), note);
                var payload = JsonSerializer.SerializeToUtf8Bytes(new JournalEnvelope(1, owner, id, head, entry), Wire.Json);
                var hash = Wire.Hash(payload);
                var line = Wire.Utf8.GetBytes(Wire.Text(new JournalFrame(hash, payload)) + "\n");
                frameBuf.Write(line);
                head = hash;
                totalEvents++;
            }

            // Valid event sequence matching Records.cs Conversation.Validate / Apply invariants.
            Push(new Note("created", Model: "", Workspace: projectId, Project: projectName), 0);
            Push(new Note("route", "已使用离线练习模型", Model: "practice", References: [], Effort: ""), 1);

            var turnIndex = 0;
            var t = 2;
            while (seq < minEvents - (pinned || archived ? 1 : 0))
            {
                var remaining = minEvents - (pinned || archived ? 1 : 0) - seq;
                var taskId = DeterministicHexId(100_000 + i * 16 + turnIndex);
                var reqId = DeterministicHexId(200_000 + i * 16 + turnIndex);
                var fp = Wire.Hash(Encoding.UTF8.GetBytes($"{id}:{turnIndex}"));
                if (remaining >= 4)
                {
                    var isHit = i % 10 == 0 && turnIndex == 0;
                    var userText = isHit
                        ? $"请整理 {topic}（关键词：{eng}，session={i}）"
                        : $"合成任务 {i}-{turnIndex}：{topic} 与 {EnglishTerms[(i + turnIndex) % EnglishTerms.Length]}";
                    Push(new Note("accepted", userText, Task: taskId, Phase: JobState.Accepted, Request: reqId, Fingerprint: fp, DraftVersion: 0), t++);
                    Push(new Note("started", "", Task: taskId, Phase: JobState.Running), t++);
                    Push(new Note("answer", $"已收到合成任务 {i}-{turnIndex}。建议核对 {eng} 与 {ChineseTopics[(i + 1) % ChineseTopics.Length]}。", Task: taskId), t++);
                    Push(new Note("completed", "已完成", Task: taskId, Phase: JobState.Completed), t++);
                    turnIndex++;
                }
                else
                {
                    Push(new Note("draft", $"未发送草稿 {i}-{rng.Next(1000, 9999)}"), t++);
                }
            }

            if (pinned) Push(new Note("pin"), t++);
            else if (archived) Push(new Note("archive"), t++);

            var eventsPath = Path.Combine(sessionsDir, id + ".events");
            var headPath = Path.Combine(sessionsDir, id + ".head");
            var eventsBytes = frameBuf.ToArray();
            var headBytes = JsonSerializer.SerializeToUtf8Bytes(new JournalCursor(1, owner, id, seq, head), Wire.Json);
            File.WriteAllBytes(eventsPath, eventsBytes);
            File.WriteAllBytes(headPath, headBytes);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(eventsPath, FileMode600);
                File.SetUnixFileMode(headPath, FileMode600);
            }
            totalBytes += eventsBytes.Length + headBytes.Length;
        }

        // Verify the first, middle and last sessions through the real Journal validator.
        using var verifier = new Journal(sessionsDir, owner, TimeProvider.System);
        foreach (var sampleId in sampleIds)
        {
            var conv = verifier.Read(sampleId);
            if (conv.Seq < minEvents)
                throw new InvalidOperationException($"Generated session {sampleId} has unexpected seq {conv.Seq}");
        }

        return ([.. sampleIds], totalEvents, totalBytes);
    }

    private static async Task<int> GenerateM11MemoryContractDbAsync(
        string dbPath,
        string[] projectIds,
        int memoryCount,
        DateTimeOffset baseTime,
        Random rng)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE memories (
                    memory_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    scope_kind TEXT NOT NULL,
                    scope_id TEXT NOT NULL,
                    category TEXT NOT NULL,
                    pinned INTEGER NOT NULL DEFAULT 0,
                    pin_order INTEGER NOT NULL DEFAULT 0,
                    content TEXT NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    tokens_text TEXT NOT NULL,
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL DEFAULT 'active',
                    superseded_by TEXT NULL,
                    consolidation_batch_id TEXT NULL,
                    archived_at_utc TEXT NULL,
                    time_zone_id TEXT NOT NULL DEFAULT 'Asia/Shanghai',
                    origin_anchors_json TEXT NOT NULL DEFAULT '{}',
                    source_session_id TEXT NULL,
                    source_seq INTEGER NULL,
                    auto_saved INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memories_scope_status_updated
                    ON memories (tenant_id, client_app_id, account_id, status, scope_kind, scope_id, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_pinned_active
                    ON memories (tenant_id, client_app_id, account_id, status, pinned, scope_kind, scope_id, pin_order ASC, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_unpinned_active
                    ON memories (tenant_id, client_app_id, account_id, status, pinned, scope_kind, scope_id, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_archived_expiry
                    ON memories (status, archived_at_utc)
                    WHERE status = 'archived_superseded' AND archived_at_utc IS NOT NULL;

                CREATE TABLE memory_candidates (
                    candidate_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    scope_kind TEXT NOT NULL,
                    scope_id TEXT NOT NULL,
                    content TEXT NOT NULL,
                    category TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    source_origin_kind TEXT NOT NULL,
                    source_session_id TEXT NULL,
                    source_refs_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    time_zone_id TEXT NOT NULL DEFAULT 'Asia/Shanghai',
                    origin_anchors_json TEXT NOT NULL DEFAULT '{}',
                    proposed_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memory_candidates_partition_proposed
                    ON memory_candidates (tenant_id, client_app_id, account_id, proposed_at_utc DESC, candidate_id ASC);

                CREATE TABLE memory_vectors (
                    memory_id TEXT PRIMARY KEY REFERENCES memories(memory_id) ON DELETE CASCADE,
                    embedding_provider TEXT NOT NULL,
                    embedding_model_id TEXT NOT NULL,
                    vector_dim INTEGER NOT NULL,
                    vector_blob BLOB NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memory_vectors_model
                    ON memory_vectors (embedding_provider, embedding_model_id, vector_dim, memory_id);
                """;
            await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, pinned, pin_order, content, content_sha256, tokens_text,
                    sensitivity_level, status, archived_at_utc, source_session_id, source_seq,
                    auto_saved, created_at_utc, updated_at_utc)
                VALUES (
                    $mid, 'local-desktop', 'desktop-workbench', 'profile-pr0', $sk, $sid,
                    $cat, $pin, $pinOrder, $content, $sha, $tokens,
                    $sens, $status, $archivedAt, $srcSession, 3, $autoSaved, $ts, $updated)
                """;
            var pMid = cmd.Parameters.Add("$mid", SqliteType.Text);
            var pSk = cmd.Parameters.Add("$sk", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
            var pPin = cmd.Parameters.Add("$pin", SqliteType.Integer);
            var pPinOrder = cmd.Parameters.Add("$pinOrder", SqliteType.Integer);
            var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
            var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
            var pTokens = cmd.Parameters.Add("$tokens", SqliteType.Text);
            var pSens = cmd.Parameters.Add("$sens", SqliteType.Integer);
            var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
            var pArchivedAt = cmd.Parameters.Add("$archivedAt", SqliteType.Text);
            var pSrc = cmd.Parameters.Add("$srcSession", SqliteType.Text);
            var pAuto = cmd.Parameters.Add("$autoSaved", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pUpd = cmd.Parameters.Add("$updated", SqliteType.Text);

            for (var i = 0; i < memoryCount; i++)
            {
                var isGlobal = i % 3 == 0;
                var archived = i % 10 == 0;
                var pinned = !archived && i % 40 == 0;
                var topic = ChineseTopics[i % ChineseTopics.Length];
                var eng = EnglishTerms[i % EnglishTerms.Length];
                var extra = EnglishTerms[rng.Next(EnglishTerms.Length)];
                var content = $"{topic}；排查参考 {eng} 与 {extra}（合成条目 #{i}）";
                var tokensText = LexicalBm25Reference.BuildTokensText(content);
                var ts = baseTime.AddHours(i % 1400).ToString("O", CultureInfo.InvariantCulture);

                pMid.Value = $"mem_{i:D5}";
                pSk.Value = isGlobal ? "global" : "project";
                pSid.Value = isGlobal ? "" : projectIds[i % projectIds.Length];
                pCat.Value = Categories[i % Categories.Length];
                pPin.Value = pinned ? 1 : 0;
                pPinOrder.Value = pinned ? i : 0;
                pContent.Value = content;
                pSha.Value = Wire.Hash(Encoding.UTF8.GetBytes(content));
                pTokens.Value = tokensText;
                pSens.Value = i % 4;
                pStatus.Value = archived ? "archived_superseded" : "active";
                pArchivedAt.Value = archived ? baseTime.AddDays(-(i % 45)).ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;
                pSrc.Value = DeterministicHexId((i % 256) + 1);
                pAuto.Value = i % 2;
                pTs.Value = ts;
                pUpd.Value = ts;
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        const int candidateCount = 32;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_candidates (
                    candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    content, category, reason, source_origin_kind, sensitivity_level, proposed_at_utc)
                VALUES (
                    $cid, 'local-desktop', 'desktop-workbench', 'profile-pr0', $sk, $sid,
                    $content, $cat, 'multi-turn synthetic summary', $origin, $sens, $ts)
                """;
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
            var pSk = cmd.Parameters.Add("$sk", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
            var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
            var pOrigin = cmd.Parameters.Add("$origin", SqliteType.Text);
            var pSens = cmd.Parameters.Add("$sens", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            string[] origins = ["user_multi_turn", "tool_or_external", "mixed"];
            for (var i = 0; i < candidateCount; i++)
            {
                var isGlobal = i % 2 == 0;
                pCid.Value = $"cand_{i:D3}";
                pSk.Value = isGlobal ? "global" : "project";
                pSid.Value = isGlobal ? "" : projectIds[i % projectIds.Length];
                pContent.Value = $"待确认合成建议 {i}：{ChineseTopics[i % ChineseTopics.Length]}";
                pCat.Value = Categories[i % Categories.Length];
                pOrigin.Value = origins[i % origins.Length];
                pSens.Value = i % 4;
                pTs.Value = baseTime.AddMinutes(i * 15).ToString("O", CultureInfo.InvariantCulture);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        await tx.CommitAsync().ConfigureAwait(false);
        await using (var analyze = conn.CreateCommand())
        {
            analyze.CommandText = "ANALYZE; PRAGMA wal_checkpoint(TRUNCATE);";
            await analyze.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        return candidateCount;
    }

    private static async Task<(int TotalEntries, long DbBytes)> GenerateWorkerDbAsync(
        string dbPath,
        int sessionCount,
        int entriesPerSession,
        int memoryCount,
        DateTimeOffset baseTime,
        Random rng)
    {
        using (var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath }))
            await store.InitializeAsync().ConfigureAwait(false);

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        await conn.OpenAsync().ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc) VALUES ($tid, 0, 1, $now)";
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            cmd.Parameters.AddWithValue("$now", baseTime.ToString("O", CultureInfo.InvariantCulture));
            for (var t = 0; t < 2; t++)
            {
                pTid.Value = $"tenant-{t}";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO accounts (tenant_id, account_id, status, auth_generation, auto_save_memory, data_retained, updated_at_utc)
                VALUES ($tid, $aid, 'active', 1, 1, 1, $now)
                """;
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            var pAid = cmd.Parameters.Add("$aid", SqliteType.Text);
            cmd.Parameters.AddWithValue("$now", baseTime.ToString("O", CultureInfo.InvariantCulture));
            for (var t = 0; t < 2; t++)
            for (var a = 0; a < 4; a++)
            {
                pTid.Value = $"tenant-{t}";
                pAid.Value = $"account-{a}";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            // Dedicated account for purge benchmark (never steals rows from main read benchmarks).
            pTid.Value = "tenant-0";
            pAid.Value = "account-purge";
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var entriesPer = Math.Max(4, entriesPerSession);
        var totalEntries = 0;
        await using (var sesCmd = conn.CreateCommand())
        await using (var entCmd = conn.CreateCommand())
        {
            sesCmd.Transaction = tx;
            sesCmd.CommandText = """
                INSERT INTO sessions (
                    session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                    watermark_level, incognito, revision, archived, draft_text, draft_version,
                    draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc)
                VALUES (
                    $sid, $tid, $cid, $aid, 'default', $title,
                    $wm, 0, $rev, 0, '', 0, '[]', NULL, NULL, $created, $updated)
                """;
            var pSid = sesCmd.Parameters.Add("$sid", SqliteType.Text);
            var pTid = sesCmd.Parameters.Add("$tid", SqliteType.Text);
            var pCid = sesCmd.Parameters.Add("$cid", SqliteType.Text);
            var pAid = sesCmd.Parameters.Add("$aid", SqliteType.Text);
            var pTitle = sesCmd.Parameters.Add("$title", SqliteType.Text);
            var pWm = sesCmd.Parameters.Add("$wm", SqliteType.Integer);
            var pRev = sesCmd.Parameters.Add("$rev", SqliteType.Integer);
            var pCr = sesCmd.Parameters.Add("$created", SqliteType.Text);
            var pUp = sesCmd.Parameters.Add("$updated", SqliteType.Text);

            entCmd.Transaction = tx;
            entCmd.CommandText = """
                INSERT INTO session_entries (
                    session_id, seq, role, kind, content, payload_json,
                    request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc)
                VALUES (
                    $sid, $seq, $role, $kind, $content, $payload,
                    NULL, NULL, NULL, $prev, $hash, NULL, $ts)
                """;
            var eSid = entCmd.Parameters.Add("$sid", SqliteType.Text);
            var eSeq = entCmd.Parameters.Add("$seq", SqliteType.Integer);
            var eRole = entCmd.Parameters.Add("$role", SqliteType.Text);
            var eKind = entCmd.Parameters.Add("$kind", SqliteType.Text);
            var eContent = entCmd.Parameters.Add("$content", SqliteType.Text);
            var ePayload = entCmd.Parameters.Add("$payload", SqliteType.Text);
            var ePrev = entCmd.Parameters.Add("$prev", SqliteType.Text);
            var eHash = entCmd.Parameters.Add("$hash", SqliteType.Text);
            var eTs = entCmd.Parameters.Add("$ts", SqliteType.Text);

            for (var i = 0; i < sessionCount; i++)
            {
                var sid = $"ses-{i:D5}";
                var topic = ChineseTopics[i % ChineseTopics.Length];
                var eng = EnglishTerms[i % EnglishTerms.Length];
                var created = baseTime.AddMinutes(i * 5);
                var updated = created.AddSeconds(entriesPer);
                pSid.Value = sid;
                pTid.Value = $"tenant-{i % 2}";
                pCid.Value = $"client-{i % 3}";
                pAid.Value = $"account-{i % 4}";
                pTitle.Value = $"{topic} ({eng} #{i})";
                pWm.Value = i % 4;
                pRev.Value = entriesPer + 1;
                pCr.Value = created.ToString("O", CultureInfo.InvariantCulture);
                pUp.Value = updated.ToString("O", CultureInfo.InvariantCulture);
                await sesCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                var prev = SessionHashChain.GenesisHash;
                for (var s = 1; s <= entriesPer; s++)
                {
                    var isUser = s % 2 == 1;
                    var kind = isUser ? "turn_accepted" : "assistant_message";
                    var content = isUser
                        ? $"请处理合成任务 {i}-{s}：{topic} {eng}"
                        : $"合成答复 {i}-{s}：核对 {EnglishTerms[rng.Next(EnglishTerms.Length)]}";
                    var payload = JsonSerializer.Serialize(new { text = content }, CoreDigest.Json);
                    var hash = SessionHashChain.ComputeEntryHash(sid, s, prev, kind, payload, null, null);
                    eSid.Value = sid;
                    eSeq.Value = s;
                    eRole.Value = isUser ? "user" : "assistant";
                    eKind.Value = kind;
                    eContent.Value = content;
                    ePayload.Value = payload;
                    ePrev.Value = prev;
                    eHash.Value = hash;
                    eTs.Value = created.AddSeconds(s).ToString("O", CultureInfo.InvariantCulture);
                    await entCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    prev = hash;
                    totalEntries++;
                }
            }
        }

        await using (var memCmd = conn.CreateCommand())
        {
            memCmd.Transaction = tx;
            memCmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, content,
                    source_session_id, source_seq, sensitivity_level, auto_saved, undone, created_at_utc, updated_at_utc)
                VALUES (
                    $mid, $tid, $cid, $aid, $content, $ssid, 1, $sens, 0, 0, $ts, $ts)
                """;
            var pMid = memCmd.Parameters.Add("$mid", SqliteType.Text);
            var pTid = memCmd.Parameters.Add("$tid", SqliteType.Text);
            var pCid = memCmd.Parameters.Add("$cid", SqliteType.Text);
            var pAid = memCmd.Parameters.Add("$aid", SqliteType.Text);
            var pContent = memCmd.Parameters.Add("$content", SqliteType.Text);
            var pSsid = memCmd.Parameters.Add("$ssid", SqliteType.Text);
            var pSens = memCmd.Parameters.Add("$sens", SqliteType.Integer);
            var pTs = memCmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < memoryCount; i++)
            {
                pMid.Value = $"mem-{i:D5}";
                pTid.Value = $"tenant-{i % 2}";
                pCid.Value = $"client-{i % 3}";
                pAid.Value = $"account-{i % 4}";
                pContent.Value = $"{ChineseTopics[i % ChineseTopics.Length]} ({EnglishTerms[i % EnglishTerms.Length]} #{i})";
                pSsid.Value = $"ses-{i % sessionCount:D5}";
                pSens.Value = i % 4;
                pTs.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                await memCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        // Seed 64 rows in account-purge so purge benchmark measures real multi-table deletion.
        await using (var ps = conn.CreateCommand())
        await using (var pm = conn.CreateCommand())
        {
            ps.Transaction = tx;
            ps.CommandText = """
                INSERT INTO sessions (session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                    watermark_level, incognito, revision, archived, draft_text, draft_version, draft_attachments_json, created_at_utc, updated_at_utc)
                VALUES ($sid, 'tenant-0', 'client-0', 'account-purge', 'default', 'purge test', 0, 0, 1, 0, '', 0, '[]', $ts, $ts)
                """;
            pm.Transaction = tx;
            pm.CommandText = """
                INSERT INTO memories (memory_id, tenant_id, client_app_id, account_id, content,
                    sensitivity_level, auto_saved, undone, created_at_utc, updated_at_utc)
                VALUES ($mid, 'tenant-0', 'client-0', 'account-purge', 'purge memory', 0, 0, 0, $ts, $ts)
                """;
            var ts = baseTime.ToString("O", CultureInfo.InvariantCulture);
            ps.Parameters.AddWithValue("$ts", ts);
            pm.Parameters.AddWithValue("$ts", ts);
            var pSid = ps.Parameters.Add("$sid", SqliteType.Text);
            var pMid = pm.Parameters.Add("$mid", SqliteType.Text);
            for (var i = 0; i < 64; i++)
            {
                pSid.Value = $"ses-purge-{i:D3}";
                pMid.Value = $"mem-purge-{i:D3}";
                await ps.ExecuteNonQueryAsync().ConfigureAwait(false);
                await pm.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        await tx.CommitAsync().ConfigureAwait(false);
        await using (var analyze = conn.CreateCommand())
        {
            analyze.CommandText = "ANALYZE; PRAGMA wal_checkpoint(TRUNCATE);";
            await analyze.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        return (totalEntries, new FileInfo(dbPath).Length);
    }

    private static string DeterministicHexId(int index) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"longe-pr0-id:{index}")))[..32];
}
