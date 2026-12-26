using System.Globalization;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.LocalStorage;
using Microsoft.Data.Sqlite;

namespace Longe.Agent.Memory;

// M11 (#215), D-102, Memory R-1 §2, R-7 §3, R-8 §1, A-1, A-12.
// Local owner-protected SQLite memory store residing inside the Host's private personal data directory
// (NEVER inside any user project workspace directory), guarded by Host `IStorageGate` and D-24 directory checks.

public sealed record DesktopMemorySettings(
    bool AutoSaveEnabled = true,
    bool DefaultCrossProjectArchiveSearch = false);

internal sealed class DesktopSqliteMemoryStore : IMemoryStorePort, IDisposable
{
    private readonly string directoryPath;
    private readonly string databasePath;
    private readonly string connectionString;
    private readonly IStorageGate storageGate;
    private readonly object sync = new();
    private bool initialized;
    private bool disposed;

    internal string DatabasePath => databasePath;

    internal DesktopSqliteMemoryStore(string storeRoot, IStorageGate storageGate)
    {
        this.storageGate = storageGate ?? throw new ArgumentNullException(nameof(storageGate));
        directoryPath = Path.Combine(Wire.Absolute(storeRoot), "memory");
        databasePath = Path.Combine(directoryPath, "memory-v1.db");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
    }

    private void RequireDirectorySafe(bool forWrite)
    {
        if (disposed) throw new DeskError("READ_ONLY");
        if (forWrite) storageGate.RequireChange();

        if (LocalPathProbe.InspectKind(directoryPath) is null)
        {
            if (!forWrite) return;
            OwnerOnlyPath.EnsureDirectory(directoryPath);
        }

        OwnerOnlyPath.ValidateDirectory(directoryPath, false);
        LocalPathProbe.RequireOwnerControlledDirectoryChain(directoryPath);
    }

    private SqliteConnection? TryOpenRead()
    {
        RequireDirectorySafe(forWrite: false);
        if (LocalPathProbe.InspectKind(databasePath) is null)
            return null;

        var conn = new SqliteConnection(connectionString);
        conn.Open();
        ApplyReadPragmas(conn);
        EnsureSchemaIfNeeded(conn, allowCreate: false);
        return conn;
    }

    private SqliteConnection OpenWrite()
    {
        RequireDirectorySafe(forWrite: true);
        try
        {
            var conn = new SqliteConnection(connectionString);
            conn.Open();
            ApplyPragmas(conn);
            EnsureSchemaIfNeeded(conn, allowCreate: true);
            return conn;
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            if (storageGate.Report(ex, "memory"))
                throw new DeskError(StorageRules.Code);
            throw;
        }
    }

    private SqliteConnection? TryOpenDelete()
    {
        RequireDirectorySafe(forWrite: false);
        if (LocalPathProbe.InspectKind(databasePath) is null)
            return null;

        var conn = new SqliteConnection(connectionString);
        conn.Open();
        ApplyPragmas(conn);
        EnsureSchemaIfNeeded(conn, allowCreate: false);
        return conn;
    }

    private static void ApplyReadPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
    }

    private static void ApplyPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        // R-7 §3 / S-9: Zero deleted B-tree pages and overflow pages immediately.
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
    }

    private static void CheckpointTruncate(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private void EnsureSchemaIfNeeded(SqliteConnection conn, bool allowCreate)
    {
        if (initialized || !allowCreate) return;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS memories (
                memory_id TEXT PRIMARY KEY,
                tenant_id TEXT NOT NULL,
                client_app_id TEXT NOT NULL,
                account_id TEXT NOT NULL,
                scope_kind TEXT NOT NULL DEFAULT 'global',
                scope_id TEXT NOT NULL DEFAULT '',
                category TEXT NOT NULL DEFAULT 'context',
                content TEXT NOT NULL,
                content_sha256 TEXT NOT NULL,
                pinned INTEGER NOT NULL DEFAULT 0,
                pin_order INTEGER NOT NULL DEFAULT 0,
                source_session_id TEXT NULL,
                source_seq INTEGER NULL,
                sensitivity_level TEXT NOT NULL DEFAULT 'Public',
                auto_saved INTEGER NOT NULL DEFAULT 0,
                time_zone_id TEXT NOT NULL DEFAULT 'UTC',
                origin_anchors_json TEXT NULL,
                status TEXT NOT NULL DEFAULT 'active',
                superseded_by TEXT NULL,
                consolidation_batch_id TEXT NULL,
                archived_at_utc TEXT NULL,
                tokens_text TEXT NOT NULL DEFAULT '',
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_memories_owner_status
                ON memories (tenant_id, client_app_id, account_id, status, scope_kind, scope_id);
            -- #236: serve the global + project OR in presentation order without a temp sort.
            CREATE INDEX IF NOT EXISTS idx_memories_owner_ordered
                ON memories (tenant_id, client_app_id, account_id, status, updated_at_utc DESC, memory_id ASC);
            CREATE INDEX IF NOT EXISTS idx_memories_owner_pinned_ordered
                ON memories (tenant_id, client_app_id, account_id, status, pinned, updated_at_utc DESC, memory_id ASC);
            CREATE INDEX IF NOT EXISTS idx_memories_archived_expiry
                ON memories (archived_at_utc) WHERE status = 'archived_superseded';
            CREATE INDEX IF NOT EXISTS idx_memories_batch
                ON memories (tenant_id, client_app_id, account_id, consolidation_batch_id);

            CREATE TABLE IF NOT EXISTS memory_candidates (
                candidate_id TEXT PRIMARY KEY,
                tenant_id TEXT NOT NULL,
                client_app_id TEXT NOT NULL,
                account_id TEXT NOT NULL,
                scope_kind TEXT NOT NULL DEFAULT 'global',
                scope_id TEXT NOT NULL DEFAULT '',
                category TEXT NOT NULL DEFAULT 'context',
                content TEXT NOT NULL,
                reason TEXT NOT NULL DEFAULT '',
                source_origin_kind TEXT NOT NULL DEFAULT 'user_multi_turn',
                source_session_id TEXT NULL,
                source_refs_json TEXT NULL,
                sensitivity_level TEXT NOT NULL DEFAULT 'Public',
                time_zone_id TEXT NOT NULL DEFAULT 'UTC',
                origin_anchors_json TEXT NULL,
                proposed_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_candidates_owner_ordered
                ON memory_candidates (tenant_id, client_app_id, account_id, proposed_at_utc DESC, candidate_id ASC);
            CREATE INDEX IF NOT EXISTS idx_candidates_owner
                ON memory_candidates (tenant_id, client_app_id, account_id, scope_kind, scope_id);

            CREATE TABLE IF NOT EXISTS memory_vectors (
                memory_id TEXT PRIMARY KEY,
                embedding_provider TEXT NOT NULL,
                embedding_model_id TEXT NOT NULL,
                vector_dim INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                content_sha256 TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                FOREIGN KEY (memory_id) REFERENCES memories(memory_id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_vectors_version
                ON memory_vectors (embedding_provider, embedding_model_id, vector_dim);

            CREATE TABLE IF NOT EXISTS memory_settings (
                profile_id TEXT PRIMARY KEY,
                auto_save_enabled INTEGER NOT NULL DEFAULT 1,
                default_cross_project_archive_search INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        initialized = true;
    }

    internal DesktopMemorySettings GetSettings(string profileId)
    {
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return new DesktopMemorySettings();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT auto_save_enabled, default_cross_project_archive_search
                FROM memory_settings WHERE profile_id = $pid;
                """;
            cmd.Parameters.AddWithValue("$pid", profileId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return new DesktopMemorySettings();
            return new DesktopMemorySettings(
                AutoSaveEnabled: reader.GetInt32(0) != 0,
                DefaultCrossProjectArchiveSearch: reader.GetInt32(1) != 0);
        }
    }

    internal DesktopMemorySettings SaveSettings(string profileId, DesktopMemorySettings settings, DateTimeOffset nowUtc)
    {
        lock (sync)
        {
            try
            {
                using var conn = OpenWrite();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO memory_settings (profile_id, auto_save_enabled, default_cross_project_archive_search, updated_at_utc)
                    VALUES ($pid, $auto, $cross, $now)
                    ON CONFLICT(profile_id) DO UPDATE SET
                        auto_save_enabled = excluded.auto_save_enabled,
                        default_cross_project_archive_search = excluded.default_cross_project_archive_search,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Parameters.AddWithValue("$pid", profileId);
                cmd.Parameters.AddWithValue("$auto", settings.AutoSaveEnabled ? 1 : 0);
                cmd.Parameters.AddWithValue("$cross", settings.DefaultCrossProjectArchiveSearch ? 1 : 0);
                cmd.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
                cmd.ExecuteNonQuery();
                return settings;
            }
            catch (Exception ex) when (ex is IOException or SqliteException)
            {
                if (storageGate.Report(ex, "memory"))
                    throw new DeskError(StorageRules.Code);
                throw;
            }
        }
    }

    // #236: the EQP gate and benchmark prepare the exact production command, including scope filters.
    internal static void PrepareMemoryList(SqliteCommand cmd, MemoryQueryFilter filter)
    {
        var where = new List<string>
        {
            "tenant_id = $t",
            "client_app_id = $c",
            "account_id = $a"
        };
        cmd.Parameters.AddWithValue("$t", filter.OwnerPartition.TenantId);
        cmd.Parameters.AddWithValue("$c", filter.OwnerPartition.ClientAppId);
        cmd.Parameters.AddWithValue("$a", filter.OwnerPartition.AccountId);

        if (!filter.IncludeArchived)
            where.Add("status = 'active'");

        if (!filter.IncludeAllDesktopScopes && filter.OwnerPartition.HostKind == MemoryHostKind.Desktop)
        {
            if (filter.OwnerPartition.ScopeKind == MemoryScopeKind.Project)
            {
                where.Add("(scope_kind = 'global' OR (scope_kind = 'project' AND scope_id = $sid))");
                cmd.Parameters.AddWithValue("$sid", filter.OwnerPartition.NormalizedScopeId);
            }
            else
            {
                where.Add("scope_kind = 'global'");
            }
        }

        if (filter.Category.HasValue)
        {
            where.Add("category = $cat");
            cmd.Parameters.AddWithValue("$cat", FormatCategory(filter.Category.Value));
        }

        if (filter.PinnedOnly.HasValue)
        {
            where.Add("pinned = $pin");
            cmd.Parameters.AddWithValue("$pin", filter.PinnedOnly.Value ? 1 : 0);
        }

        cmd.CommandText = $"""
            SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                   category, content, content_sha256, pinned, pin_order, source_session_id,
                   source_seq, sensitivity_level, auto_saved, time_zone_id, origin_anchors_json,
                   status, superseded_by, consolidation_batch_id, archived_at_utc, tokens_text,
                   created_at_utc, updated_at_utc
            FROM memories
            WHERE {string.Join(" AND ", where)}
            ORDER BY updated_at_utc DESC, memory_id ASC;
            """;
    }

    public Task<IReadOnlyList<MemoryRecord>> ListMemoriesAsync(MemoryQueryFilter filter, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<IReadOnlyList<MemoryRecord>>([]);

            using var cmd = conn.CreateCommand();
            PrepareMemoryList(cmd, filter);

            var list = new List<MemoryRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadMemory(reader));
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(list);
        }
    }

    public Task<MemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<MemoryRecord?>(null);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id,
                       source_seq, sensitivity_level, auto_saved, time_zone_id, origin_anchors_json,
                       status, superseded_by, consolidation_batch_id, archived_at_utc, tokens_text,
                       created_at_utc, updated_at_utc
                FROM memories WHERE memory_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", memoryId);
            using var reader = cmd.ExecuteReader();
            return Task.FromResult(reader.Read() ? ReadMemory(reader) : null);
        }
    }

    public Task<IReadOnlyDictionary<string, MemoryRecord>> GetMemoriesByIdsAsync(
        IReadOnlyList<string> memoryIds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var map = new Dictionary<string, MemoryRecord>(StringComparer.Ordinal);
        if (memoryIds.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, MemoryRecord>>(map);

        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<IReadOnlyDictionary<string, MemoryRecord>>(map);

            using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(memoryIds.Count);
            for (var i = 0; i < memoryIds.Count; i++)
            {
                var p = $"$id{i}";
                paramNames.Add(p);
                cmd.Parameters.AddWithValue(p, memoryIds[i]);
            }

            cmd.CommandText = $"""
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id,
                       source_seq, sensitivity_level, auto_saved, time_zone_id, origin_anchors_json,
                       status, superseded_by, consolidation_batch_id, archived_at_utc, tokens_text,
                       created_at_utc, updated_at_utc
                FROM memories WHERE memory_id IN ({string.Join(",", paramNames)});
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var rec = ReadMemory(reader);
                map[rec.MemoryId] = rec;
            }
            return Task.FromResult<IReadOnlyDictionary<string, MemoryRecord>>(map);
        }
    }

    public Task CreateMemoryAsync(MemoryRecord record, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExecuteWrite(conn => { InsertMemory(conn, null, record); return true; });
            return Task.CompletedTask;
        }
    }

    public Task<MemoryRecord?> UpdateMemoryAsync(MemoryRecord record, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var updated = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memories SET
                        scope_kind = $sk, scope_id = $si, category = $cat, content = $content,
                        content_sha256 = $sha, pinned = $pin, pin_order = $po,
                        sensitivity_level = $sens, time_zone_id = $tz, origin_anchors_json = $anc,
                        status = $status, superseded_by = $sup, consolidation_batch_id = $batch,
                        archived_at_utc = $arch, tokens_text = $tok, updated_at_utc = $upd
                    WHERE memory_id = $id AND status = 'active' AND $status = 'active'
                      AND tenant_id = $ownerTenant AND client_app_id = $ownerClient AND account_id = $ownerAccount
                      AND scope_kind = $sk AND scope_id = $si AND ($expected IS NULL OR updated_at_utc = $expected);
                    """;
                cmd.Parameters.AddWithValue("$ownerTenant", record.TenantId);
                cmd.Parameters.AddWithValue("$ownerClient", record.ClientAppId);
                cmd.Parameters.AddWithValue("$ownerAccount", record.AccountId);
                cmd.Parameters.AddWithValue("$expected", expectedUpdatedAt.HasValue ? FormatUtc(expectedUpdatedAt.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("$id", record.MemoryId);
                cmd.Parameters.AddWithValue("$sk", FormatScope(record.ScopeKind));
                cmd.Parameters.AddWithValue("$si", record.ScopeId);
                cmd.Parameters.AddWithValue("$cat", FormatCategory(record.Category));
                cmd.Parameters.AddWithValue("$content", record.Content);
                cmd.Parameters.AddWithValue("$sha", record.ContentSha256);
                cmd.Parameters.AddWithValue("$pin", record.Pinned ? 1 : 0);
                cmd.Parameters.AddWithValue("$po", record.PinOrder);
                cmd.Parameters.AddWithValue("$sens", record.SensitivityLevel.ToString());
                cmd.Parameters.AddWithValue("$tz", record.TimeZoneId);
                cmd.Parameters.AddWithValue("$anc", (object?)record.OriginAnchorsJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$status", FormatStatus(record.Status));
                cmd.Parameters.AddWithValue("$sup", (object?)record.SupersededBy ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$batch", (object?)record.ConsolidationBatchId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$arch", record.ArchivedAtUtc.HasValue ? FormatUtc(record.ArchivedAtUtc.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("$tok", record.TokensText);
                cmd.Parameters.AddWithValue("$upd", FormatUtc(record.UpdatedAtUtc));
                if (cmd.ExecuteNonQuery() == 0)
                    return false;
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM memory_vectors WHERE memory_id = $id;";
                del.Parameters.AddWithValue("$id", record.MemoryId);
                del.ExecuteNonQuery();
                tx.Commit();
                return true;
            });
            return Task.FromResult(updated ? record : null);
        }
    }

    public async Task<bool> DeleteMemoryPermanentlyAsync(string memoryId, CancellationToken ct = default) =>
        (await DeleteMemoryCascadeAsync(memoryId, ct).ConfigureAwait(false)).Count > 0;

    public Task<IReadOnlySet<string>> DeleteMemoryCascadeAsync(string memoryId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            // Host R-27 / R-7 §3 / D-107 #4: Deletion stays open even when storage is paused;
            // deleting a merged product cascades to transitively superseded ArchivedSuperseded sources and their vectors.
            using var conn = TryOpenDelete();
            if (conn is null) return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
            using var tx = conn.BeginTransaction();
            const string cascadeCte = """
                WITH RECURSIVE cascade_ids(id, tenant, client, account, scope, sid) AS (
                    SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id
                    FROM memories WHERE memory_id = $id
                    UNION
                    SELECT m.memory_id, c.tenant, c.client, c.account, c.scope, c.sid
                    FROM memories m
                    INNER JOIN cascade_ids c ON m.superseded_by = c.id
                    WHERE m.status = 'archived_superseded'
                      AND m.tenant_id = c.tenant AND m.client_app_id = c.client AND m.account_id = c.account
                      AND m.scope_kind = c.scope AND m.scope_id = c.sid
                )
                """;
            using (var dependents = conn.CreateCommand())
            {
                dependents.Transaction = tx;
                dependents.CommandText = cascadeCte + " DELETE FROM memory_vectors WHERE memory_id IN (SELECT id FROM cascade_ids);"
                    + cascadeCte + """
                     DELETE FROM memory_candidates
                     WHERE (candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id)
                        IN (SELECT * FROM cascade_ids);
                    """;
                dependents.Parameters.AddWithValue("$id", memoryId);
                dependents.ExecuteNonQuery();
            }

            var removed = new HashSet<string>(StringComparer.Ordinal);
            using (var memories = conn.CreateCommand())
            {
                memories.Transaction = tx;
                memories.CommandText = cascadeCte + " DELETE FROM memories WHERE memory_id IN (SELECT id FROM cascade_ids) RETURNING memory_id;";
                memories.Parameters.AddWithValue("$id", memoryId);
                using var ids = memories.ExecuteReader();
                while (ids.Read())
                    removed.Add(ids.GetString(0));
            }
            tx.Commit();
            if (removed.Count > 0) CheckpointTruncate(conn);
            return Task.FromResult<IReadOnlySet<string>>(removed);
        }
    }

    // #236: the EQP gate and benchmark prepare the exact production command, including scope filters.
    internal static void PrepareCandidateList(SqliteCommand cmd, MemoryPartition ownerPartition, bool includeAllDesktopScopes)
    {
        var scopeClause = "";
        if (!includeAllDesktopScopes && ownerPartition.HostKind == MemoryHostKind.Desktop)
        {
            if (ownerPartition.ScopeKind == MemoryScopeKind.Project)
            {
                scopeClause = " AND (scope_kind = 'global' OR (scope_kind = 'project' AND scope_id = $sid))";
                cmd.Parameters.AddWithValue("$sid", ownerPartition.NormalizedScopeId);
            }
            else
            {
                scopeClause = " AND scope_kind = 'global'";
            }
        }

        cmd.CommandText = $"""
            SELECT candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                   category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                   sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
            FROM memory_candidates
            WHERE tenant_id = $t AND client_app_id = $c AND account_id = $a{scopeClause}
            ORDER BY proposed_at_utc DESC, candidate_id ASC;
            """;
        cmd.Parameters.AddWithValue("$t", ownerPartition.TenantId);
        cmd.Parameters.AddWithValue("$c", ownerPartition.ClientAppId);
        cmd.Parameters.AddWithValue("$a", ownerPartition.AccountId);
    }

    public Task<IReadOnlyList<MemoryCandidateRecord>> ListCandidatesAsync(
        MemoryPartition ownerPartition, bool includeAllDesktopScopes = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<IReadOnlyList<MemoryCandidateRecord>>([]);

            using var cmd = conn.CreateCommand();
            PrepareCandidateList(cmd, ownerPartition, includeAllDesktopScopes);

            var list = new List<MemoryCandidateRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadCandidate(reader));
            return Task.FromResult<IReadOnlyList<MemoryCandidateRecord>>(list);
        }
    }

    public Task<int> CountCandidatesAsync(MemoryPartition ownerPartition, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult(0);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM memory_candidates
                WHERE tenant_id = $t AND client_app_id = $c AND account_id = $a
                  AND scope_kind = $sk AND scope_id = $si;
                """;
            cmd.Parameters.AddWithValue("$t", ownerPartition.TenantId);
            cmd.Parameters.AddWithValue("$c", ownerPartition.ClientAppId);
            cmd.Parameters.AddWithValue("$a", ownerPartition.AccountId);
            cmd.Parameters.AddWithValue("$sk", FormatScope(ownerPartition.ScopeKind));
            cmd.Parameters.AddWithValue("$si", ownerPartition.NormalizedScopeId);
            return Task.FromResult(Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
    }

    public Task<MemoryCandidateRecord?> GetCandidateByIdAsync(string candidateId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<MemoryCandidateRecord?>(null);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                       sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
                FROM memory_candidates WHERE candidate_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", candidateId);
            using var reader = cmd.ExecuteReader();
            return Task.FromResult(reader.Read() ? ReadCandidate(reader) : null);
        }
    }

    public Task CreateCandidateAsync(MemoryCandidateRecord candidate, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExecuteWrite(conn =>
            {
                InsertCandidate(conn, null, candidate);
                return true;
            });
            return Task.CompletedTask;
        }
    }

    public Task<bool> CreateCandidateAtomicAsync(MemoryCandidateRecord candidate, int maxPerPartition, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var created = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                using (var countCmd = conn.CreateCommand())
                {
                    countCmd.Transaction = tx;
                    countCmd.CommandText = """
                        SELECT COUNT(*) FROM memory_candidates
                        WHERE tenant_id = $t AND client_app_id = $c AND account_id = $a
                          AND scope_kind = $sk AND scope_id = $si;
                        """;
                    countCmd.Parameters.AddWithValue("$t", candidate.TenantId);
                    countCmd.Parameters.AddWithValue("$c", candidate.ClientAppId);
                    countCmd.Parameters.AddWithValue("$a", candidate.AccountId);
                    countCmd.Parameters.AddWithValue("$sk", FormatScope(candidate.ScopeKind));
                    countCmd.Parameters.AddWithValue("$si", candidate.ScopeId);
                    var current = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                    if (current >= maxPerPartition)
                    {
                        tx.Rollback();
                        return false;
                    }
                }
                InsertCandidate(conn, tx, candidate);
                tx.Commit();
                return true;
            });
            return Task.FromResult(created);
        }
    }

    private static void InsertCandidate(SqliteConnection conn, SqliteTransaction? tx, MemoryCandidateRecord candidate)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO memory_candidates (
                candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
            ) VALUES (
                $id, $t, $c, $a, $sk, $si,
                $cat, $content, $reason, $origin, $sess, $refs,
                $sens, $tz, $anc, $prop
            );
            """;
        cmd.Parameters.AddWithValue("$id", candidate.CandidateId);
        cmd.Parameters.AddWithValue("$t", candidate.TenantId);
        cmd.Parameters.AddWithValue("$c", candidate.ClientAppId);
        cmd.Parameters.AddWithValue("$a", candidate.AccountId);
        cmd.Parameters.AddWithValue("$sk", FormatScope(candidate.ScopeKind));
        cmd.Parameters.AddWithValue("$si", candidate.ScopeId);
        cmd.Parameters.AddWithValue("$cat", FormatCategory(candidate.Category));
        cmd.Parameters.AddWithValue("$content", candidate.Content);
        cmd.Parameters.AddWithValue("$reason", candidate.Reason);
        cmd.Parameters.AddWithValue("$origin", FormatSourceOrigin(candidate.SourceOriginKind));
        cmd.Parameters.AddWithValue("$sess", (object?)candidate.SourceSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$refs", (object?)candidate.SourceRefsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sens", candidate.SensitivityLevel.ToString());
        cmd.Parameters.AddWithValue("$tz", candidate.TimeZoneId);
        cmd.Parameters.AddWithValue("$anc", (object?)candidate.OriginAnchorsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$prop", FormatUtc(candidate.ProposedAtUtc));
        cmd.ExecuteNonQuery();
    }

    public Task<bool> DeleteCandidatePermanentlyAsync(string candidateId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenDelete();
            if (conn is null) return Task.FromResult(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM memory_candidates WHERE candidate_id = $id;";
            cmd.Parameters.AddWithValue("$id", candidateId);
            var deleted = cmd.ExecuteNonQuery() > 0;
            if (deleted) CheckpointTruncate(conn);
            return Task.FromResult(deleted);
        }
    }

    public Task<MemoryRecord?> PromoteCandidateAtomicallyAsync(
        string candidateId, MemoryRecord promotedMemory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var won = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                int deleted;
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM memory_candidates WHERE candidate_id = $id;";
                    del.Parameters.AddWithValue("$id", candidateId);
                    deleted = del.ExecuteNonQuery();
                }
                if (deleted != 1)
                {
                    tx.Rollback();
                    return false;
                }
                InsertMemory(conn, tx, promotedMemory);
                tx.Commit();
                return true;
            });
            return Task.FromResult<MemoryRecord?>(won ? promotedMemory : null);
        }
    }

    public Task CommitConsolidationBatchAsync(ConsolidationBatchCommit commit, CancellationToken ct = default) =>
        CommitConsolidationBatchesAsync([commit], ct);

    public Task<bool> CommitConsolidationBatchesAsync(
        IReadOnlyList<ConsolidationBatchCommit> commits, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (commits.Count == 0) return Task.FromResult(true);
        lock (sync)
        {
            var ok = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                foreach (var commit in commits)
                {
                    if (commit.ExpectedSources is { Count: > 0 } expectations)
                    {
                        foreach (var exp in expectations)
                        {
                            using var check = conn.CreateCommand();
                            check.Transaction = tx;
                            check.CommandText = "SELECT status, pinned, content_sha256 FROM memories WHERE memory_id = $id;";
                            check.Parameters.AddWithValue("$id", exp.MemoryId);
                            using var r = check.ExecuteReader();
                            if (!r.Read() ||
                                !string.Equals(r.GetString(0), "active", StringComparison.OrdinalIgnoreCase) ||
                                r.GetInt32(1) != 0 ||
                                !string.Equals(r.GetString(2), exp.ExpectedContentSha256, StringComparison.Ordinal))
                            {
                                r.Close();
                                tx.Rollback();
                                return false;
                            }
                        }
                    }

                    InsertMemory(conn, tx, commit.MergedRecord);
                    foreach (var srcId in commit.SupersededMemoryIds)
                    {
                        using (var upd = conn.CreateCommand())
                        {
                            upd.Transaction = tx;
                            // Preserve updated_at_utc during archival lifecycle transition (R-7 §3 LIFO/manual-edit accuracy).
                            upd.CommandText = """
                                UPDATE memories
                                SET status = 'archived_superseded',
                                    superseded_by = $sup,
                                    consolidation_batch_id = $batch,
                                    archived_at_utc = $arch
                                WHERE memory_id = $id AND status = 'active' AND pinned = 0;
                                """;
                            upd.Parameters.AddWithValue("$sup", commit.MergedRecord.MemoryId);
                            upd.Parameters.AddWithValue("$batch", commit.BatchId);
                            upd.Parameters.AddWithValue("$arch", FormatUtc(commit.ArchivedAtUtc));
                            upd.Parameters.AddWithValue("$id", srcId);
                            if (upd.ExecuteNonQuery() != 1)
                            {
                                tx.Rollback();
                                return false;
                            }
                        }
                        using (var vec = conn.CreateCommand())
                        {
                            vec.Transaction = tx;
                            vec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = $id;";
                            vec.Parameters.AddWithValue("$id", srcId);
                            vec.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
                return true;
            });
            return Task.FromResult(ok);
        }
    }

    public Task<IReadOnlyList<MemoryRecord>> ListArchivedByBatchAsync(
        MemoryPartition ownerPartition, string batchId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<IReadOnlyList<MemoryRecord>>([]);

            using var cmd = conn.CreateCommand();
            var scopeClause = ownerPartition.HostKind == MemoryHostKind.Desktop
                ? " AND scope_kind = $sk AND scope_id = $si"
                : "";
            cmd.CommandText = $"""
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id,
                       source_seq, sensitivity_level, auto_saved, time_zone_id, origin_anchors_json,
                       status, superseded_by, consolidation_batch_id, archived_at_utc, tokens_text,
                       created_at_utc, updated_at_utc
                FROM memories
                WHERE tenant_id = $t AND client_app_id = $c AND account_id = $a{scopeClause}
                  AND status = 'archived_superseded' AND consolidation_batch_id = $batch
                ORDER BY created_at_utc ASC, memory_id ASC;
                """;
            cmd.Parameters.AddWithValue("$t", ownerPartition.TenantId);
            cmd.Parameters.AddWithValue("$c", ownerPartition.ClientAppId);
            cmd.Parameters.AddWithValue("$a", ownerPartition.AccountId);
            if (ownerPartition.HostKind == MemoryHostKind.Desktop)
            {
                cmd.Parameters.AddWithValue("$sk", FormatScope(ownerPartition.ScopeKind));
                cmd.Parameters.AddWithValue("$si", ownerPartition.NormalizedScopeId);
            }
            cmd.Parameters.AddWithValue("$batch", batchId);

            var list = new List<MemoryRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadMemory(reader));
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(list);
        }
    }

    public Task<bool> CommitConsolidationRestoreAsync(ConsolidationRestoreCommit restore, CancellationToken ct = default) =>
        CommitConsolidationRestoresAsync([restore], ct);

    public Task<bool> CommitConsolidationRestoresAsync(
        IReadOnlyList<ConsolidationRestoreCommit> restores, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (restores.Count == 0) return Task.FromResult(true);
        lock (sync)
        {
            var restored = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                foreach (var restore in restores)
                {
                    if (restore.ExpectedMergedUpdatedAtUtc is { } expected)
                    {
                        using (var v = conn.CreateCommand())
                        {
                            v.Transaction = tx;
                            v.CommandText = "DELETE FROM memory_vectors WHERE memory_id = $id;";
                            v.Parameters.AddWithValue("$id", restore.MergedMemoryId);
                            v.ExecuteNonQuery();
                        }
                        using (var del = conn.CreateCommand())
                        {
                            del.Transaction = tx;
                            del.CommandText = """
                                DELETE FROM memories
                                WHERE memory_id = $id AND status = 'active' AND updated_at_utc = $expected;
                                """;
                            del.Parameters.AddWithValue("$id", restore.MergedMemoryId);
                            del.Parameters.AddWithValue("$expected", FormatUtc(expected));
                            if (del.ExecuteNonQuery() != 1) return false;
                        }
                    }
                    foreach (var srcId in restore.RestoreSourceMemoryIds)
                    {
                        using var upd = conn.CreateCommand();
                        upd.Transaction = tx;
                        // Preserve original updated_at_utc so LIFO chained restores never false-positive as manual edits.
                        upd.CommandText = """
                            UPDATE memories
                            SET status = 'active',
                                superseded_by = NULL,
                                consolidation_batch_id = NULL,
                                archived_at_utc = NULL
                            WHERE memory_id = $id AND status = 'archived_superseded'
                              AND consolidation_batch_id = $batch AND superseded_by = $product
                              AND NOT EXISTS (SELECT 1 FROM memories WHERE memory_id = $product);
                            """;
                        upd.Parameters.AddWithValue("$id", srcId);
                        upd.Parameters.AddWithValue("$batch", restore.BatchId);
                        upd.Parameters.AddWithValue("$product", restore.MergedMemoryId);
                        if (upd.ExecuteNonQuery() != 1) return false;
                    }
                }
                tx.Commit();
                return true;
            });
            return Task.FromResult(restored);
        }
    }

    public Task<int> PurgeExpiredArchivesAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var count = ExecuteWrite(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DELETE FROM memories
                    WHERE status = 'archived_superseded' AND archived_at_utc IS NOT NULL AND archived_at_utc <= $cut;
                    """;
                cmd.Parameters.AddWithValue("$cut", FormatUtc(cutoffUtc));
                var purged = cmd.ExecuteNonQuery();
                if (purged > 0) CheckpointTruncate(conn);
                return purged;
            });
            return Task.FromResult(count);
        }
    }

    public Task UpsertVectorAsync(MemoryVectorRecord vector, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExecuteWrite(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO memory_vectors (
                        memory_id, embedding_provider, embedding_model_id, vector_dim,
                        vector_blob, content_sha256, updated_at_utc
                    )
                    SELECT $id, $p, $m, $d, $blob, $sha, $upd
                    FROM memories
                    WHERE memory_id = $id AND status = 'active' AND content_sha256 = $sha
                      AND ($expected IS NULL OR updated_at_utc = $expected)
                    ON CONFLICT(memory_id) DO UPDATE SET
                        embedding_provider = excluded.embedding_provider,
                        embedding_model_id = excluded.embedding_model_id,
                        vector_dim = excluded.vector_dim,
                        vector_blob = excluded.vector_blob,
                        content_sha256 = excluded.content_sha256,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Parameters.AddWithValue("$id", vector.MemoryId);
                cmd.Parameters.AddWithValue("$expected", expectedUpdatedAt.HasValue ? FormatUtc(expectedUpdatedAt.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("$p", vector.EmbeddingProvider);
                cmd.Parameters.AddWithValue("$m", vector.EmbeddingModelId);
                cmd.Parameters.AddWithValue("$d", vector.VectorDim);
                cmd.Parameters.AddWithValue("$blob", EncodeVector(vector.Vector));
                cmd.Parameters.AddWithValue("$sha", vector.ContentSha256);
                cmd.Parameters.AddWithValue("$upd", FormatUtc(vector.UpdatedAtUtc));
                cmd.ExecuteNonQuery();
                return true;
            });
            return Task.CompletedTask;
        }
    }

    public Task DeleteVectorsForMemoryAsync(string memoryId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExecuteWrite(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM memory_vectors WHERE memory_id = $id;";
                cmd.Parameters.AddWithValue("$id", memoryId);
                cmd.ExecuteNonQuery();
                return true;
            });
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<MemoryVectorRecord>> ListActiveVectorsAsync(
        MemoryPartition ownerPartition,
        string embeddingProvider,
        string embeddingModelId,
        int vectorDim,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            using var conn = TryOpenRead();
            if (conn is null) return Task.FromResult<IReadOnlyList<MemoryVectorRecord>>([]);

            using var cmd = conn.CreateCommand();
            var scopeClause = "";
            if (ownerPartition.HostKind == MemoryHostKind.Desktop)
            {
                if (ownerPartition.ScopeKind == MemoryScopeKind.Project)
                {
                    scopeClause = " AND (m.scope_kind = 'global' OR (m.scope_kind = 'project' AND m.scope_id = $sid))";
                    cmd.Parameters.AddWithValue("$sid", ownerPartition.NormalizedScopeId);
                }
                else
                {
                    scopeClause = " AND m.scope_kind = 'global'";
                }
            }

            cmd.CommandText = $"""
                SELECT v.memory_id, v.embedding_provider, v.embedding_model_id, v.vector_dim,
                       v.vector_blob, v.content_sha256, v.updated_at_utc
                FROM memory_vectors v
                INNER JOIN memories m ON m.memory_id = v.memory_id
                WHERE m.tenant_id = $t AND m.client_app_id = $c AND m.account_id = $a{scopeClause}
                  AND m.status = 'active'
                  AND v.embedding_provider = $p AND v.embedding_model_id = $m AND v.vector_dim = $d;
                """;
            cmd.Parameters.AddWithValue("$t", ownerPartition.TenantId);
            cmd.Parameters.AddWithValue("$c", ownerPartition.ClientAppId);
            cmd.Parameters.AddWithValue("$a", ownerPartition.AccountId);
            cmd.Parameters.AddWithValue("$p", embeddingProvider);
            cmd.Parameters.AddWithValue("$m", embeddingModelId);
            cmd.Parameters.AddWithValue("$d", vectorDim);

            var list = new List<MemoryVectorRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var blob = (byte[])reader.GetValue(4);
                list.Add(new MemoryVectorRecord(
                    MemoryId: reader.GetString(0),
                    EmbeddingProvider: reader.GetString(1),
                    EmbeddingModelId: reader.GetString(2),
                    VectorDim: reader.GetInt32(3),
                    Vector: DecodeVector(blob),
                    ContentSha256: reader.GetString(5),
                    UpdatedAtUtc: ParseUtc(reader.GetString(6))));
            }
            return Task.FromResult<IReadOnlyList<MemoryVectorRecord>>(list);
        }
    }

    public Task<MemoryPurgeReceipt> PurgePartitionDataAsync(
        string tenantId, string? clientAppId, string accountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var receipt = ExecuteWrite(conn =>
            {
                using var tx = conn.BeginTransaction();
                var clientClause = clientAppId is null ? "" : " AND client_app_id = $c";

                int CountAndDelete(string sql)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.Parameters.AddWithValue("$t", tenantId);
                    cmd.Parameters.AddWithValue("$a", accountId);
                    if (clientAppId is not null) cmd.Parameters.AddWithValue("$c", clientAppId);
                    return cmd.ExecuteNonQuery();
                }

                var delVec = CountAndDelete($"""
                    DELETE FROM memory_vectors WHERE memory_id IN (
                        SELECT memory_id FROM memories WHERE tenant_id = $t AND account_id = $a{clientClause}
                    );
                    """);
                var delArch = CountAndDelete($"DELETE FROM memories WHERE tenant_id = $t AND account_id = $a{clientClause} AND status = 'archived_superseded';");
                var delMem = CountAndDelete($"DELETE FROM memories WHERE tenant_id = $t AND account_id = $a{clientClause};");
                var delCand = CountAndDelete($"DELETE FROM memory_candidates WHERE tenant_id = $t AND account_id = $a{clientClause};");
                tx.Commit();
                CheckpointTruncate(conn);
                return new MemoryPurgeReceipt(tenantId, clientAppId, accountId, delMem, delCand, delArch, delVec, DateTimeOffset.UtcNow);
            });
            return Task.FromResult(receipt);
        }
    }

    private T ExecuteWrite<T>(Func<SqliteConnection, T> action)
    {
        try
        {
            using var conn = OpenWrite();
            return action(conn);
        }
        catch (DeskError) { throw; }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            if (storageGate.Report(ex, "memory"))
                throw new DeskError(StorageRules.Code);
            throw;
        }
    }

    private static void InsertMemory(SqliteConnection conn, SqliteTransaction? tx, MemoryRecord record)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO memories (
                memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                category, content, content_sha256, pinned, pin_order, source_session_id,
                source_seq, sensitivity_level, auto_saved, time_zone_id, origin_anchors_json,
                status, superseded_by, consolidation_batch_id, archived_at_utc, tokens_text,
                created_at_utc, updated_at_utc
            ) VALUES (
                $id, $t, $c, $a, $sk, $si,
                $cat, $content, $sha, $pin, $po, $sess,
                $seq, $sens, $auto, $tz, $anc,
                $status, $sup, $batch, $arch, $tok,
                $cre, $upd
            );
            """;
        cmd.Parameters.AddWithValue("$id", record.MemoryId);
        cmd.Parameters.AddWithValue("$t", record.TenantId);
        cmd.Parameters.AddWithValue("$c", record.ClientAppId);
        cmd.Parameters.AddWithValue("$a", record.AccountId);
        cmd.Parameters.AddWithValue("$sk", FormatScope(record.ScopeKind));
        cmd.Parameters.AddWithValue("$si", record.ScopeId);
        cmd.Parameters.AddWithValue("$cat", FormatCategory(record.Category));
        cmd.Parameters.AddWithValue("$content", record.Content);
        cmd.Parameters.AddWithValue("$sha", record.ContentSha256);
        cmd.Parameters.AddWithValue("$pin", record.Pinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$po", record.PinOrder);
        cmd.Parameters.AddWithValue("$sess", (object?)record.SourceSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seq", record.SourceSeq.HasValue ? record.SourceSeq.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$sens", record.SensitivityLevel.ToString());
        cmd.Parameters.AddWithValue("$auto", record.AutoSaved ? 1 : 0);
        cmd.Parameters.AddWithValue("$tz", record.TimeZoneId);
        cmd.Parameters.AddWithValue("$anc", (object?)record.OriginAnchorsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", FormatStatus(record.Status));
        cmd.Parameters.AddWithValue("$sup", (object?)record.SupersededBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$batch", (object?)record.ConsolidationBatchId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$arch", record.ArchivedAtUtc.HasValue ? FormatUtc(record.ArchivedAtUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$tok", record.TokensText);
        cmd.Parameters.AddWithValue("$cre", FormatUtc(record.CreatedAtUtc));
        cmd.Parameters.AddWithValue("$upd", FormatUtc(record.UpdatedAtUtc));
        cmd.ExecuteNonQuery();
    }

    private static MemoryRecord ReadMemory(SqliteDataReader r) => new(
        MemoryId: r.GetString(0),
        TenantId: r.GetString(1),
        ClientAppId: r.GetString(2),
        AccountId: r.GetString(3),
        ScopeKind: ParseScope(r.GetString(4)),
        ScopeId: r.GetString(5),
        Category: ParseCategory(r.GetString(6)),
        Content: r.GetString(7),
        ContentSha256: r.GetString(8),
        Pinned: r.GetInt32(9) != 0,
        PinOrder: r.GetInt32(10),
        SourceSessionId: r.IsDBNull(11) ? null : r.GetString(11),
        SourceSeq: r.IsDBNull(12) ? null : r.GetInt64(12),
        SensitivityLevel: Enum.TryParse<SensitivityLevel>(r.GetString(13), ignoreCase: true, out var sl) ? sl : SensitivityLevel.Secret,
        AutoSaved: r.GetInt32(14) != 0,
        TimeZoneId: r.GetString(15),
        OriginAnchorsJson: r.IsDBNull(16) ? null : r.GetString(16),
        Status: ParseStatus(r.GetString(17)),
        SupersededBy: r.IsDBNull(18) ? null : r.GetString(18),
        ConsolidationBatchId: r.IsDBNull(19) ? null : r.GetString(19),
        ArchivedAtUtc: r.IsDBNull(20) ? null : ParseUtc(r.GetString(20)),
        TokensText: r.GetString(21),
        CreatedAtUtc: ParseUtc(r.GetString(22)),
        UpdatedAtUtc: ParseUtc(r.GetString(23)));

    private static MemoryCandidateRecord ReadCandidate(SqliteDataReader r) => new(
        CandidateId: r.GetString(0),
        TenantId: r.GetString(1),
        ClientAppId: r.GetString(2),
        AccountId: r.GetString(3),
        ScopeKind: ParseScope(r.GetString(4)),
        ScopeId: r.GetString(5),
        Category: ParseCategory(r.GetString(6)),
        Content: r.GetString(7),
        Reason: r.GetString(8),
        SourceOriginKind: ParseSourceOrigin(r.GetString(9)),
        SourceSessionId: r.IsDBNull(10) ? null : r.GetString(10),
        SourceRefsJson: r.IsDBNull(11) ? null : r.GetString(11),
        SensitivityLevel: Enum.TryParse<SensitivityLevel>(r.GetString(12), ignoreCase: true, out var sl) ? sl : SensitivityLevel.Secret,
        TimeZoneId: r.GetString(13),
        OriginAnchorsJson: r.IsDBNull(14) ? null : r.GetString(14),
        ProposedAtUtc: ParseUtc(r.GetString(15)));

    private static byte[] EncodeVector(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] DecodeVector(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * sizeof(float));
        return floats;
    }

    private static string FormatUtc(DateTimeOffset dt) => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseUtc(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static string FormatScope(MemoryScopeKind s) => s == MemoryScopeKind.Project ? "project" : "global";
    private static MemoryScopeKind ParseScope(string s) => string.Equals(s, "project", StringComparison.OrdinalIgnoreCase) ? MemoryScopeKind.Project : MemoryScopeKind.Global;
    private static string FormatCategory(MemoryCategory c) => c switch
    {
        MemoryCategory.Preference => "preference",
        MemoryCategory.Lesson => "lesson",
        MemoryCategory.Status => "status",
        _ => "context"
    };
    private static MemoryCategory ParseCategory(string s) => s.ToLowerInvariant() switch
    {
        "preference" => MemoryCategory.Preference,
        "lesson" => MemoryCategory.Lesson,
        "status" => MemoryCategory.Status,
        _ => MemoryCategory.Context
    };
    private static string FormatStatus(MemoryLifecycleStatus s) => s switch
    {
        MemoryLifecycleStatus.PendingCandidate => "pending_candidate",
        MemoryLifecycleStatus.ArchivedSuperseded => "archived_superseded",
        _ => "active"
    };
    private static MemoryLifecycleStatus ParseStatus(string s) => s.ToLowerInvariant() switch
    {
        "pending_candidate" => MemoryLifecycleStatus.PendingCandidate,
        "archived_superseded" => MemoryLifecycleStatus.ArchivedSuperseded,
        _ => MemoryLifecycleStatus.Active
    };
    private static string FormatSourceOrigin(MemorySourceOriginKind k) => k switch
    {
        MemorySourceOriginKind.ToolOrExternal => "tool_or_external",
        MemorySourceOriginKind.Mixed => "mixed",
        _ => "user_multi_turn"
    };
    private static MemorySourceOriginKind ParseSourceOrigin(string s) => s.ToLowerInvariant() switch
    {
        "tool_or_external" => MemorySourceOriginKind.ToolOrExternal,
        "mixed" => MemorySourceOriginKind.Mixed,
        _ => MemorySourceOriginKind.UserMultiTurn
    };

    public void Dispose()
    {
        lock (sync) disposed = true;
    }
}
