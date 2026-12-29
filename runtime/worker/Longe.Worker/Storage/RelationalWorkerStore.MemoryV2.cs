using System.Data.Common;
using System.Globalization;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Storage;

// M11 (#216), D-102, Memory R-1..R-8, A-2, A-5, A-7, A-8, A-11, A-12.
// Idempotent forward migration from M10 `memories` schema to M11 unified memory schema +
// full `IMemoryStorePort` implementation over the active relational provider.

public abstract partial class RelationalWorkerStore
{
    private UnifiedMemoryPort? unifiedMemories;

    public IMemoryStorePort UnifiedMemories => unifiedMemories ??= new UnifiedMemoryPort(this);

    private protected async Task UpgradeMemoryV2TablesAsync(DbConnection conn, CancellationToken ct)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(memories);";
            await using var reader = await pragma.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                existingCols.Add(reader.GetString(1));
        }

        // Idempotent forward migration of M10 `memories` table (R-8 §2, A-12):
        // preserves every existing M10 memory and provenance audit field without loss.
        (string Column, string Ddl)[] migrations =
        [
            ("scope_kind", "ALTER TABLE memories ADD COLUMN scope_kind TEXT NOT NULL DEFAULT 'global';"),
            ("scope_id", "ALTER TABLE memories ADD COLUMN scope_id TEXT NOT NULL DEFAULT '';"),
            ("category", "ALTER TABLE memories ADD COLUMN category TEXT NOT NULL DEFAULT 'context';"),
            ("content_sha256", "ALTER TABLE memories ADD COLUMN content_sha256 TEXT NOT NULL DEFAULT '';"),
            ("pinned", "ALTER TABLE memories ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;"),
            ("pin_order", "ALTER TABLE memories ADD COLUMN pin_order INTEGER NOT NULL DEFAULT 0;"),
            ("time_zone_id", "ALTER TABLE memories ADD COLUMN time_zone_id TEXT NOT NULL DEFAULT 'UTC';"),
            ("origin_anchors_json", "ALTER TABLE memories ADD COLUMN origin_anchors_json TEXT NULL;"),
            ("status", "ALTER TABLE memories ADD COLUMN status TEXT NOT NULL DEFAULT 'active';"),
            ("superseded_by", "ALTER TABLE memories ADD COLUMN superseded_by TEXT NULL;"),
            ("consolidation_batch_id", "ALTER TABLE memories ADD COLUMN consolidation_batch_id TEXT NULL;"),
            ("archived_at_utc", "ALTER TABLE memories ADD COLUMN archived_at_utc TEXT NULL;"),
            ("tokens_text", "ALTER TABLE memories ADD COLUMN tokens_text TEXT NOT NULL DEFAULT '';")
        ];

        foreach (var (col, ddl) in migrations)
        {
            if (existingCols.Contains(col))
                continue;
            await using var alter = conn.CreateCommand();
            alter.CommandText = ddl;
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Create M11 indexes & new tables (`memory_candidates`, `memory_vectors`).
        await using (var ddlCmd = conn.CreateCommand())
        {
            ddlCmd.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_memories_owner_status
                    ON memories (tenant_id, client_app_id, account_id, status, scope_kind, scope_id);
                CREATE INDEX IF NOT EXISTS ix_memories_active_ordered
                    ON memories (tenant_id, client_app_id, account_id, status, updated_at_utc DESC, memory_id ASC)
                    WHERE undone = 0;
                CREATE INDEX IF NOT EXISTS ix_memories_batch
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
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    time_zone_id TEXT NOT NULL DEFAULT 'UTC',
                    origin_anchors_json TEXT NULL,
                    proposed_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_memory_candidates_owner
                    ON memory_candidates (tenant_id, client_app_id, account_id, proposed_at_utc DESC);

                CREATE TABLE IF NOT EXISTS memory_vectors (
                    memory_id TEXT NOT NULL,
                    embedding_provider TEXT NOT NULL,
                    embedding_model_id TEXT NOT NULL,
                    vector_dim INTEGER NOT NULL,
                    vector_blob BLOB NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (memory_id, embedding_provider, embedding_model_id, vector_dim)
                );

                CREATE INDEX IF NOT EXISTS ix_memory_vectors_lookup
                    ON memory_vectors (embedding_provider, embedding_model_id, vector_dim, memory_id);
                """;
            await ddlCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Backfill `content_sha256` and `tokens_text` for any migrated M10 memories.
        await BackfillMemoryIndexesAsync(conn, ct).ConfigureAwait(false);
    }

    private protected static async Task BackfillMemoryIndexesAsync(DbConnection conn, CancellationToken ct)
    {
        var toBackfill = new List<(string MemoryId, string Content)>();
        await using (var scan = conn.CreateCommand())
        {
            scan.CommandText = "SELECT memory_id, content FROM memories WHERE content_sha256 = '' OR tokens_text = '';";
            await using var reader = await scan.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                toBackfill.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (toBackfill.Count > 0)
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var (memId, content) in toBackfill)
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE memories SET content_sha256 = @sha, tokens_text = @tok WHERE memory_id = @id AND content = @original;";
                upd.Bind("@sha", MemoryContentDigest.ComputeSha256(content));
                upd.Bind("@tok", MemoryTokenizer.BuildTokensText(content));
                upd.Bind("@id", memId);
                upd.Bind("@original", content);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class UnifiedMemoryPort(RelationalWorkerStore owner) : IMemoryStorePort
    {
        public async Task<IReadOnlyList<MemoryRecord>> ListMemoriesAsync(MemoryQueryFilter filter, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(filter);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();

            var clauses = new List<string>
            {
                "tenant_id = @t",
                "client_app_id = @c",
                "account_id = @a",
                owner.Provider == WorkerDatabaseProvider.Sqlite ? "undone = 0" : "undone = FALSE"
            };
            cmd.Bind("@t", filter.OwnerPartition.TenantId);
            cmd.Bind("@c", filter.OwnerPartition.ClientAppId);
            cmd.Bind("@a", filter.OwnerPartition.AccountId);

            if (!filter.IncludeArchived)
                clauses.Add("status = 'active'");

            if (filter.Category.HasValue)
            {
                clauses.Add("category = @cat");
                cmd.Bind("@cat", FormatCategory(filter.Category.Value));
            }

            if (filter.PinnedOnly == true)
                clauses.Add("pinned = TRUE");

            cmd.CommandText = $"""
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                       sensitivity_level, auto_saved, time_zone_id, origin_anchors_json, status,
                       superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                FROM memories
                WHERE {string.Join(" AND ", clauses)}
                ORDER BY updated_at_utc DESC, memory_id ASC;
                """;

            var list = new List<MemoryRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                list.Add(ReadUnifiedMemory(reader));
            return list;
        }

        public async Task<MemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                       sensitivity_level, auto_saved, time_zone_id, origin_anchors_json, status,
                       superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                FROM memories
                WHERE memory_id = @id AND undone = FALSE;
                """;
            cmd.Bind("@id", memoryId);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadUnifiedMemory(reader) : null;
        }

        public async Task<IReadOnlyDictionary<string, MemoryRecord>> GetMemoriesByIdsAsync(IReadOnlyList<string> memoryIds, CancellationToken ct = default)
        {
            var map = new Dictionary<string, MemoryRecord>(StringComparer.Ordinal);
            if (memoryIds is null || memoryIds.Count == 0)
                return map;

            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(memoryIds.Count);
            for (var i = 0; i < memoryIds.Count; i++)
            {
                var p = $"@id{i}";
                paramNames.Add(p);
                cmd.Bind(p, memoryIds[i]);
            }

            cmd.CommandText = $"""
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                       sensitivity_level, auto_saved, time_zone_id, origin_anchors_json, status,
                       superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                FROM memories
                WHERE undone = FALSE AND memory_id IN ({string.Join(", ", paramNames)});
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var rec = ReadUnifiedMemory(reader);
                map[rec.MemoryId] = rec;
            }
            return map;
        }

        public async Task CreateMemoryAsync(MemoryRecord record, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(record);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, record.TenantId, record.AccountId, ct).ConfigureAwait(false);
                await InsertUnifiedMemoryAsync(conn, tx, record, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<MemoryRecord?> UpdateMemoryAsync(MemoryRecord record, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
        {
            ArgumentNullException.ThrowIfNull(record);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, record.TenantId, record.AccountId, ct).ConfigureAwait(false);

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memories SET
                        scope_kind = @sk, scope_id = @si, category = @cat, content = @content,
                        content_sha256 = @sha, pinned = @pin, pin_order = @po,
                        sensitivity_level = @sens, time_zone_id = @tz, origin_anchors_json = @anc,
                        status = @status, superseded_by = @sup, consolidation_batch_id = @batch,
                        archived_at_utc = @arch, tokens_text = @tok, updated_at_utc = @upd
                    WHERE memory_id = @id AND undone = FALSE AND status = 'active' AND @status = 'active'
                      AND tenant_id = @ownerTenant AND client_app_id = @ownerClient AND account_id = @ownerAccount
                      AND scope_kind = @sk AND scope_id = @si AND updated_at_utc = COALESCE(@expected, updated_at_utc);
                    """;
                cmd.Bind("@ownerTenant", record.TenantId);
                cmd.Bind("@ownerClient", record.ClientAppId);
                cmd.Bind("@ownerAccount", record.AccountId);
                cmd.Bind("@expected", expectedUpdatedAt.HasValue ? expectedUpdatedAt.Value : DBNull.Value);
                cmd.Bind("@id", record.MemoryId);
                cmd.Bind("@sk", FormatScope(record.ScopeKind));
                cmd.Bind("@si", record.ScopeId);
                cmd.Bind("@cat", FormatCategory(record.Category));
                cmd.Bind("@content", record.Content);
                cmd.Bind("@sha", record.ContentSha256);
                cmd.Bind("@pin", record.Pinned);
                cmd.Bind("@po", record.PinOrder);
                cmd.Bind("@sens", (int)record.SensitivityLevel);
                cmd.Bind("@tz", record.TimeZoneId);
                cmd.Bind("@anc", (object?)record.OriginAnchorsJson ?? DBNull.Value);
                cmd.Bind("@status", FormatStatus(record.Status));
                cmd.Bind("@sup", (object?)record.SupersededBy ?? DBNull.Value);
                cmd.Bind("@batch", (object?)record.ConsolidationBatchId ?? DBNull.Value);
                cmd.Bind("@arch", record.ArchivedAtUtc.HasValue ? record.ArchivedAtUtc.Value : DBNull.Value);
                cmd.Bind("@tok", record.TokensText);
                cmd.Bind("@upd", record.UpdatedAtUtc);
                var changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
                if (changed)
                {
                    await using var delVec = conn.CreateCommand();
                    delVec.Transaction = tx;
                    delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
                    delVec.Bind("@id", record.MemoryId);
                    await delVec.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return changed ? record : null;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<bool> DeleteMemoryPermanentlyAsync(string memoryId, CancellationToken ct = default) =>
            (await DeleteMemoryCascadeAsync(memoryId, ct).ConfigureAwait(false)).Count > 0;

        public async Task<IReadOnlySet<string>> DeleteMemoryCascadeAsync(string memoryId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                string? tenantId = null;
                string? accountId = null;
                await using (var find = conn.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT tenant_id, account_id FROM memories WHERE memory_id = @id;";
                    find.Bind("@id", memoryId);
                    await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        tenantId = reader.GetString(0);
                        accountId = reader.GetString(1);
                    }
                }

                if (tenantId is null || accountId is null)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return new HashSet<string>(StringComparer.Ordinal);
                }

                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, tenantId, accountId, ct).ConfigureAwait(false);

                // D-107 #4 / S-9: Deleting a merged product transitively purges all ArchivedSuperseded sources and their vectors.
                const string cascadeCte = """
                    WITH RECURSIVE cascade_ids(id, tenant, client, account, scope, sid) AS (
                        SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id
                        FROM memories WHERE memory_id = @id
                        UNION
                        SELECT m.memory_id, c.tenant, c.client, c.account, c.scope, c.sid
                        FROM memories m
                        INNER JOIN cascade_ids c ON m.superseded_by = c.id
                        WHERE m.status = 'archived_superseded'
                          AND m.tenant_id = c.tenant AND m.client_app_id = c.client AND m.account_id = c.account
                          AND m.scope_kind = c.scope AND m.scope_id = c.sid
                    )
                    """;
                await using (var dependents = conn.CreateCommand())
                {
                    dependents.Transaction = tx;
                    dependents.CommandText = cascadeCte + " DELETE FROM memory_vectors WHERE memory_id IN (SELECT id FROM cascade_ids);"
                        + cascadeCte + """
                         DELETE FROM memory_candidates
                         WHERE (candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id)
                            IN (SELECT * FROM cascade_ids);
                        """;
                    dependents.Bind("@id", memoryId);
                    await dependents.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var removed = new HashSet<string>(StringComparer.Ordinal);
                await using (var memories = conn.CreateCommand())
                {
                    memories.Transaction = tx;
                    memories.CommandText = cascadeCte + " DELETE FROM memories WHERE memory_id IN (SELECT id FROM cascade_ids) RETURNING memory_id;";
                    memories.Bind("@id", memoryId);
                    await using var ids = await memories.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await ids.ReadAsync(ct).ConfigureAwait(false))
                        removed.Add(ids.GetString(0));
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
                if (removed.Count > 0)
                    await CheckpointTruncateAsync(conn, CancellationToken.None).ConfigureAwait(false);
                return removed;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<IReadOnlyList<MemoryCandidateRecord>> ListCandidatesAsync(MemoryPartition ownerPartition, bool includeAllDesktopScopes = false, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                       sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
                FROM memory_candidates
                WHERE tenant_id = @t AND client_app_id = @c AND account_id = @a
                ORDER BY proposed_at_utc DESC, candidate_id ASC;
                """;
            cmd.Bind("@t", ownerPartition.TenantId);
            cmd.Bind("@c", ownerPartition.ClientAppId);
            cmd.Bind("@a", ownerPartition.AccountId);

            var list = new List<MemoryCandidateRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                list.Add(ReadCandidate(reader));
            return list;
        }

        public async Task<int> CountCandidatesAsync(MemoryPartition ownerPartition, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM memory_candidates
                WHERE tenant_id = @t AND client_app_id = @c AND account_id = @a;
                """;
            cmd.Bind("@t", ownerPartition.TenantId);
            cmd.Bind("@c", ownerPartition.ClientAppId);
            cmd.Bind("@a", ownerPartition.AccountId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        public async Task<MemoryCandidateRecord?> GetCandidateByIdAsync(string candidateId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                       sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
                FROM memory_candidates
                WHERE candidate_id = @id;
                """;
            cmd.Bind("@id", candidateId);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadCandidate(reader) : null;
        }

        public async Task CreateCandidateAsync(MemoryCandidateRecord candidate, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, candidate.TenantId, candidate.AccountId, ct).ConfigureAwait(false);
                await InsertCandidateAsync(conn, tx, candidate, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<bool> CreateCandidateAtomicAsync(MemoryCandidateRecord candidate, int maxPerPartition, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, candidate.TenantId, candidate.AccountId, ct).ConfigureAwait(false);

                await using (var countCmd = conn.CreateCommand())
                {
                    countCmd.Transaction = tx;
                    countCmd.CommandText = """
                        SELECT COUNT(*) FROM memory_candidates
                        WHERE tenant_id = @t AND client_app_id = @c AND account_id = @a;
                        """;
                    countCmd.Bind("@t", candidate.TenantId);
                    countCmd.Bind("@c", candidate.ClientAppId);
                    countCmd.Bind("@a", candidate.AccountId);
                    var current = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                    if (current >= maxPerPartition)
                    {
                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        return false;
                    }
                }

                await InsertCandidateAsync(conn, tx, candidate, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        private static async Task InsertCandidateAsync(DbConnection conn, DbTransaction tx, MemoryCandidateRecord candidate, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_candidates (
                    candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, content, reason, source_origin_kind, source_session_id, source_refs_json,
                    sensitivity_level, time_zone_id, origin_anchors_json, proposed_at_utc
                ) VALUES (
                    @id, @t, @c, @a, @sk, @si,
                    @cat, @content, @reason, @origin, @sess, @refs,
                    @sens, @tz, @anc, @prop
                );
                """;
            cmd.Bind("@id", candidate.CandidateId);
            cmd.Bind("@t", candidate.TenantId);
            cmd.Bind("@c", candidate.ClientAppId);
            cmd.Bind("@a", candidate.AccountId);
            cmd.Bind("@sk", FormatScope(candidate.ScopeKind));
            cmd.Bind("@si", candidate.ScopeId);
            cmd.Bind("@cat", FormatCategory(candidate.Category));
            cmd.Bind("@content", candidate.Content);
            cmd.Bind("@reason", candidate.Reason);
            cmd.Bind("@origin", FormatOrigin(candidate.SourceOriginKind));
            cmd.Bind("@sess", (object?)candidate.SourceSessionId ?? DBNull.Value);
            cmd.Bind("@refs", (object?)candidate.SourceRefsJson ?? DBNull.Value);
            cmd.Bind("@sens", (int)candidate.SensitivityLevel);
            cmd.Bind("@tz", candidate.TimeZoneId);
            cmd.Bind("@anc", (object?)candidate.OriginAnchorsJson ?? DBNull.Value);
            cmd.Bind("@prop", candidate.ProposedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<bool> DeleteCandidatePermanentlyAsync(string candidateId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                string? tenantId = null;
                string? accountId = null;
                await using (var find = conn.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT tenant_id, account_id FROM memory_candidates WHERE candidate_id = @id;";
                    find.Bind("@id", candidateId);
                    await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        tenantId = reader.GetString(0);
                        accountId = reader.GetString(1);
                    }
                }

                if (tenantId is null || accountId is null)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return false;
                }

                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, tenantId, accountId, ct).ConfigureAwait(false);

                int deleted;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM memory_candidates WHERE candidate_id = @id;";
                    cmd.Bind("@id", candidateId);
                    deleted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                if (deleted > 0)
                    await CheckpointTruncateAsync(conn, ct).ConfigureAwait(false);
                return deleted > 0;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<MemoryRecord?> PromoteCandidateAtomicallyAsync(string candidateId, MemoryRecord promotedMemory, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(promotedMemory);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, promotedMemory.TenantId, promotedMemory.AccountId, ct).ConfigureAwait(false);

                int deleted;
                await using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM memory_candidates WHERE candidate_id = @id;";
                    del.Bind("@id", candidateId);
                    deleted = await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // Probe W4: Single-winner atomic promotion — rollback and return null if concurrently consumed!
                if (deleted != 1)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return null;
                }

                await InsertUnifiedMemoryAsync(conn, tx, promotedMemory, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return promotedMemory;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public Task CommitConsolidationBatchAsync(ConsolidationBatchCommit commit, CancellationToken ct = default) =>
            CommitConsolidationBatchesAsync([commit], ct);

        public async Task<bool> CommitConsolidationBatchesAsync(IReadOnlyList<ConsolidationBatchCommit> commits, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(commits);
            if (commits.Count == 0) return true;

            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(
                    conn, tx, commits[0].MergedRecord.TenantId, commits[0].MergedRecord.AccountId, ct).ConfigureAwait(false);

                foreach (var commit in commits)
                {
                    if (commit.ExpectedSources is { Count: > 0 } expectations)
                    {
                        foreach (var exp in expectations)
                        {
                            await using var check = conn.CreateCommand();
                            check.Transaction = tx;
                            check.CommandText = "SELECT status, pinned, undone, content_sha256, updated_at_utc FROM memories WHERE memory_id = @id;";
                            check.Bind("@id", exp.MemoryId);
                            await using var r = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
                            if (!await r.ReadAsync(ct).ConfigureAwait(false) ||
                                !string.Equals(r.GetString(0), "active", StringComparison.OrdinalIgnoreCase) ||
                                r.GetBoolean(1) ||
                                r.GetBoolean(2) ||
                                !string.Equals(r.GetString(3), exp.ExpectedContentSha256, StringComparison.Ordinal) ||
                                // R-7. A sensitivity or category edit keeps the digest but always advances the version.
                                exp.Original is { } original &&
                                ReadUtc(r, 4) != original.UpdatedAtUtc)
                            {
                                await r.CloseAsync().ConfigureAwait(false);
                                await tx.RollbackAsync(ct).ConfigureAwait(false);
                                return false;
                            }
                        }
                    }

                    await InsertOrReplaceUnifiedMemoryAsync(conn, tx, commit.MergedRecord, ct).ConfigureAwait(false);

                    foreach (var srcId in commit.SupersededMemoryIds)
                    {
                        await using (var upd = conn.CreateCommand())
                        {
                            upd.Transaction = tx;
                            // Keep `updated_at_utc` unchanged during archive transition (matches LIFO restore invariant).
                            upd.CommandText = """
                                UPDATE memories SET
                                    status = 'archived_superseded',
                                    superseded_by = @sup,
                                    consolidation_batch_id = @batch,
                                    archived_at_utc = @arch
                                WHERE memory_id = @id AND status = 'active' AND pinned = FALSE AND undone = FALSE;
                                """;
                            upd.Bind("@sup", commit.MergedRecord.MemoryId);
                            upd.Bind("@batch", commit.BatchId);
                            upd.Bind("@arch", commit.ArchivedAtUtc);
                            upd.Bind("@id", srcId);
                            if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                            {
                                await tx.RollbackAsync(ct).ConfigureAwait(false);
                                return false;
                            }
                        }

                        // R-7 §3: Immediately purge vector rows of soft-archived entries.
                        await using (var delVec = conn.CreateCommand())
                        {
                            delVec.Transaction = tx;
                            delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
                            delVec.Bind("@id", srcId);
                            await delVec.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                    }
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<IReadOnlyList<MemoryRecord>> ListArchivedByBatchAsync(MemoryPartition ownerPartition, string batchId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                       category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                       sensitivity_level, auto_saved, time_zone_id, origin_anchors_json, status,
                       superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                FROM memories
                WHERE tenant_id = @t AND client_app_id = @c AND account_id = @a
                  AND status = 'archived_superseded' AND consolidation_batch_id = @batch
                ORDER BY created_at_utc ASC, memory_id ASC;
                """;
            cmd.Bind("@t", ownerPartition.TenantId);
            cmd.Bind("@c", ownerPartition.ClientAppId);
            cmd.Bind("@a", ownerPartition.AccountId);
            cmd.Bind("@batch", batchId);

            var list = new List<MemoryRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                list.Add(ReadUnifiedMemory(reader));
            return list;
        }

        public Task<bool> CommitConsolidationRestoreAsync(ConsolidationRestoreCommit restore, CancellationToken ct = default) =>
            CommitConsolidationRestoresAsync([restore], ct);

        public async Task<bool> CommitConsolidationRestoresAsync(IReadOnlyList<ConsolidationRestoreCommit> restores, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(restores);
            if (restores.Count == 0) return true;

            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                // Resolve owning (tenant_id, account_id) inside the transaction to enforce R-9 write gate.
                string? probeId = restores[0].RestoreSourceMemoryIds.FirstOrDefault() ?? restores[0].MergedMemoryId;
                if (!string.IsNullOrWhiteSpace(probeId))
                {
                    await using var find = conn.CreateCommand();
                    find.Transaction = tx;
                    find.CommandText = "SELECT tenant_id, account_id FROM memories WHERE memory_id = @id;";
                    find.Bind("@id", probeId);
                    await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var tid = reader.GetString(0);
                        var aid = reader.GetString(1);
                        await reader.CloseAsync().ConfigureAwait(false);
                        await RelationalWorkerStore.EnsureAccountAcceptsWritesAsync(conn, tx, tid, aid, ct).ConfigureAwait(false);
                    }
                }

                foreach (var restore in restores)
                {
                    if (restore.ExpectedMergedUpdatedAtUtc is { } expected)
                    {
                        await using (var delVec = conn.CreateCommand())
                        {
                            delVec.Transaction = tx;
                            delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
                            delVec.Bind("@id", restore.MergedMemoryId);
                            await delVec.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                        await using (var delMerged = conn.CreateCommand())
                        {
                            delMerged.Transaction = tx;
                            delMerged.CommandText = """
                                DELETE FROM memories
                                WHERE memory_id = @id AND undone = FALSE AND status = 'active' AND updated_at_utc = @expected;
                                """;
                            delMerged.Bind("@id", restore.MergedMemoryId);
                            delMerged.Bind("@expected", expected);
                            if (await delMerged.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
                        }
                    }

                    foreach (var srcId in restore.RestoreSourceMemoryIds)
                    {
                        await using var upd = conn.CreateCommand();
                        upd.Transaction = tx;
                        // Preserve `updated_at_utc` across restore so chained LIFO restores do not falsely flag manual edit.
                        upd.CommandText = """
                            UPDATE memories SET
                                status = 'active',
                                superseded_by = NULL,
                                consolidation_batch_id = NULL,
                                archived_at_utc = NULL
                            WHERE memory_id = @id AND undone = FALSE AND status = 'archived_superseded'
                              AND consolidation_batch_id = @batch AND superseded_by = @product
                              AND NOT EXISTS (SELECT 1 FROM memories WHERE memory_id = @product);
                            """;
                        upd.Bind("@id", srcId);
                        upd.Bind("@batch", restore.BatchId);
                        upd.Bind("@product", restore.MergedMemoryId);
                        if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
                    }
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<int> PurgeExpiredArchivesAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM memories
                    WHERE status = 'archived_superseded'
                      AND archived_at_utc IS NOT NULL
                      AND archived_at_utc <= @cutoff;
                    """;
                cmd.Bind("@cutoff", cutoffUtc);
                var purged = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                if (purged > 0)
                    await CheckpointTruncateAsync(conn, ct).ConfigureAwait(false);
                return purged;
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task UpsertVectorAsync(MemoryVectorRecord vector, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
        {
            ArgumentNullException.ThrowIfNull(vector);
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                // R-7 §3. Another instance may be deleting this row. Deletion holds the account lock first, so take
                // the same lock before the conditional insert. Otherwise a late vector could outlive its memory.
                string? tenantId = null;
                string? accountId = null;
                await using (var source = conn.CreateCommand())
                {
                    source.Transaction = tx;
                    source.CommandText = "SELECT tenant_id, account_id FROM memories WHERE memory_id = @id;";
                    source.Bind("@id", vector.MemoryId);
                    await using var r = await source.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await r.ReadAsync(ct).ConfigureAwait(false))
                        (tenantId, accountId) = (r.GetString(0), r.GetString(1));
                }
                if (tenantId is null || accountId is null) return;
                await ReadAccountByConnAsync(conn, tenantId, accountId, ct, tx).ConfigureAwait(false);

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memory_vectors (
                        memory_id, embedding_provider, embedding_model_id, vector_dim, vector_blob,
                        content_sha256, updated_at_utc
                    )
                    SELECT @id, @prov, @model, @dim, @blob, @sha, @upd
                    FROM memories
                    WHERE memory_id = @id AND status = 'active' AND undone = FALSE AND content_sha256 = @sha
                      AND updated_at_utc = COALESCE(@expected, updated_at_utc)
                    ON CONFLICT(memory_id, embedding_provider, embedding_model_id, vector_dim) DO UPDATE SET
                        vector_blob = excluded.vector_blob,
                        content_sha256 = excluded.content_sha256,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Bind("@id", vector.MemoryId);
                cmd.Bind("@expected", expectedUpdatedAt.HasValue ? expectedUpdatedAt.Value : DBNull.Value);
                cmd.Bind("@prov", vector.EmbeddingProvider);
                cmd.Bind("@model", vector.EmbeddingModelId);
                cmd.Bind("@dim", vector.VectorDim);
                cmd.Bind("@blob", EncodeFloats(vector.Vector));
                cmd.Bind("@sha", vector.ContentSha256);
                cmd.Bind("@upd", vector.UpdatedAtUtc);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task DeleteVectorsForMemoryAsync(string memoryId, CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
                cmd.Bind("@id", memoryId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        public async Task<IReadOnlyList<MemoryVectorRecord>> ListActiveVectorsAsync(
            MemoryPartition ownerPartition,
            string embeddingProvider,
            string embeddingModelId,
            int vectorDim,
            CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            // R-5 §2, A-12: Strictly join Active memories with exact (provider, model_id, vector_dim) & matching content_sha256!
            cmd.CommandText = """
                SELECT v.memory_id, v.embedding_provider, v.embedding_model_id, v.vector_dim, v.vector_blob,
                       v.content_sha256, v.updated_at_utc
                FROM memory_vectors v
                INNER JOIN memories m ON m.memory_id = v.memory_id
                WHERE m.tenant_id = @t AND m.client_app_id = @c AND m.account_id = @a
                  AND v.embedding_provider = @prov AND v.embedding_model_id = @model AND v.vector_dim = @dim
                  AND m.status = 'active' AND m.undone = FALSE AND m.content_sha256 = v.content_sha256;
                """;
            cmd.Bind("@t", ownerPartition.TenantId);
            cmd.Bind("@c", ownerPartition.ClientAppId);
            cmd.Bind("@a", ownerPartition.AccountId);
            cmd.Bind("@prov", embeddingProvider);
            cmd.Bind("@model", embeddingModelId);
            cmd.Bind("@dim", vectorDim);

            var list = new List<MemoryVectorRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var dim = reader.GetInt32(3);
                var blob = (byte[])reader.GetValue(4);
                var vec = DecodeFloats(blob, dim);
                if (vec.Length == dim)
                {
                    list.Add(new MemoryVectorRecord(
                        MemoryId: reader.GetString(0),
                        EmbeddingProvider: reader.GetString(1),
                        EmbeddingModelId: reader.GetString(2),
                        VectorDim: dim,
                        Vector: vec,
                        ContentSha256: reader.GetString(5),
                        UpdatedAtUtc: ReadUtc(reader, 6)));
                }
            }
            return list;
        }

        public async Task<MemoryPurgeReceipt> PurgePartitionDataAsync(
            string tenantId,
            string? clientAppId,
            string accountId,
            CancellationToken ct = default)
        {
            await owner.InitializeAsync(ct).ConfigureAwait(false);
            await owner.writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var conn = await owner.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                var clientClause = clientAppId is null ? string.Empty : " AND client_app_id = @c";

                int delVectors;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM memory_vectors WHERE memory_id IN (SELECT memory_id FROM memories WHERE tenant_id = @t AND account_id = @a{clientClause});";
                    cmd.Bind("@t", tenantId);
                    cmd.Bind("@a", accountId);
                    if (clientAppId is not null) cmd.Bind("@c", clientAppId);
                    delVectors = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                int delCandidates;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM memory_candidates WHERE tenant_id = @t AND account_id = @a{clientClause};";
                    cmd.Bind("@t", tenantId);
                    cmd.Bind("@a", accountId);
                    if (clientAppId is not null) cmd.Bind("@c", clientAppId);
                    delCandidates = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                int delArchived;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM memories WHERE tenant_id = @t AND account_id = @a{clientClause} AND status = 'archived_superseded';";
                    cmd.Bind("@t", tenantId);
                    cmd.Bind("@a", accountId);
                    if (clientAppId is not null) cmd.Bind("@c", clientAppId);
                    delArchived = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                int delMemories;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM memories WHERE tenant_id = @t AND account_id = @a{clientClause};";
                    cmd.Bind("@t", tenantId);
                    cmd.Bind("@a", accountId);
                    if (clientAppId is not null) cmd.Bind("@c", clientAppId);
                    delMemories = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                await CheckpointTruncateAsync(conn, ct).ConfigureAwait(false);
                return new MemoryPurgeReceipt(
                    TenantId: tenantId,
                    ClientAppId: clientAppId,
                    AccountId: accountId,
                    DeletedMemories: delMemories,
                    DeletedCandidates: delCandidates,
                    DeletedArchived: delArchived,
                    DeletedVectors: delVectors,
                    PurgedAtUtc: owner.clock.GetUtcNow());
            }
            finally
            {
                owner.writeGate.Release();
            }
        }

        private static async Task InsertUnifiedMemoryAsync(DbConnection conn, DbTransaction tx, MemoryRecord r, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                    sensitivity_level, auto_saved, undone, time_zone_id, origin_anchors_json, status,
                    superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                ) VALUES (
                    @id, @t, @c, @a, @sk, @si,
                    @cat, @content, @sha, @pin, @po, @sess, @sseq,
                    @sens, @auto, FALSE, @tz, @anc, @status,
                    @sup, @batch, @arch, @tok, @cre, @upd
                );
                """;
            BindMemoryParams(cmd, r);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        private static async Task InsertOrReplaceUnifiedMemoryAsync(DbConnection conn, DbTransaction tx, MemoryRecord r, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, content, content_sha256, pinned, pin_order, source_session_id, source_seq,
                    sensitivity_level, auto_saved, undone, time_zone_id, origin_anchors_json, status,
                    superseded_by, consolidation_batch_id, archived_at_utc, tokens_text, created_at_utc, updated_at_utc
                ) VALUES (
                    @id, @t, @c, @a, @sk, @si,
                    @cat, @content, @sha, @pin, @po, @sess, @sseq,
                    @sens, @auto, FALSE, @tz, @anc, @status,
                    @sup, @batch, @arch, @tok, @cre, @upd
                )
                ON CONFLICT(memory_id) DO UPDATE SET
                    scope_kind = excluded.scope_kind,
                    scope_id = excluded.scope_id,
                    category = excluded.category,
                    content = excluded.content,
                    content_sha256 = excluded.content_sha256,
                    pinned = excluded.pinned,
                    pin_order = excluded.pin_order,
                    source_session_id = excluded.source_session_id,
                    source_seq = excluded.source_seq,
                    sensitivity_level = excluded.sensitivity_level,
                    auto_saved = excluded.auto_saved,
                    undone = excluded.undone,
                    time_zone_id = excluded.time_zone_id,
                    origin_anchors_json = excluded.origin_anchors_json,
                    status = excluded.status,
                    superseded_by = excluded.superseded_by,
                    consolidation_batch_id = excluded.consolidation_batch_id,
                    archived_at_utc = excluded.archived_at_utc,
                    tokens_text = excluded.tokens_text,
                    created_at_utc = excluded.created_at_utc,
                    updated_at_utc = excluded.updated_at_utc
                WHERE memories.tenant_id = excluded.tenant_id AND
                      memories.client_app_id = excluded.client_app_id AND
                      memories.account_id = excluded.account_id;
                """;
            BindMemoryParams(cmd, r);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        private static void BindMemoryParams(DbCommand cmd, MemoryRecord r)
        {
            cmd.Bind("@id", r.MemoryId);
            cmd.Bind("@t", r.TenantId);
            cmd.Bind("@c", r.ClientAppId);
            cmd.Bind("@a", r.AccountId);
            cmd.Bind("@sk", FormatScope(r.ScopeKind));
            cmd.Bind("@si", r.ScopeId);
            cmd.Bind("@cat", FormatCategory(r.Category));
            cmd.Bind("@content", r.Content);
            cmd.Bind("@sha", r.ContentSha256);
            cmd.Bind("@pin", r.Pinned);
            cmd.Bind("@po", r.PinOrder);
            cmd.Bind("@sess", (object?)r.SourceSessionId ?? DBNull.Value);
            cmd.Bind("@sseq", (object?)r.SourceSeq ?? DBNull.Value);
            cmd.Bind("@sens", (int)r.SensitivityLevel);
            cmd.Bind("@auto", r.AutoSaved);
            cmd.Bind("@tz", r.TimeZoneId);
            cmd.Bind("@anc", (object?)r.OriginAnchorsJson ?? DBNull.Value);
            cmd.Bind("@status", FormatStatus(r.Status));
            cmd.Bind("@sup", (object?)r.SupersededBy ?? DBNull.Value);
            cmd.Bind("@batch", (object?)r.ConsolidationBatchId ?? DBNull.Value);
            cmd.Bind("@arch", r.ArchivedAtUtc.HasValue ? r.ArchivedAtUtc.Value : DBNull.Value);
            cmd.Bind("@tok", r.TokensText);
            cmd.Bind("@cre", r.CreatedAtUtc);
            cmd.Bind("@upd", r.UpdatedAtUtc);
        }

        private static MemoryRecord ReadUnifiedMemory(DbDataReader r) =>
            new(
                MemoryId: r.GetString(0),
                TenantId: r.GetString(1),
                ClientAppId: r.GetString(2),
                AccountId: r.GetString(3),
                ScopeKind: ParseScope(r.GetString(4)),
                ScopeId: r.GetString(5),
                Category: ParseCategory(r.GetString(6)),
                Content: r.GetString(7),
                ContentSha256: r.GetString(8),
                Pinned: r.GetBoolean(9),
                PinOrder: r.GetInt32(10),
                SourceSessionId: r.IsDBNull(11) ? null : r.GetString(11),
                SourceSeq: r.IsDBNull(12) ? null : r.GetInt64(12),
                SensitivityLevel: (SensitivityLevel)r.GetInt32(13),
                AutoSaved: r.GetBoolean(14),
                TimeZoneId: r.GetString(15),
                OriginAnchorsJson: r.IsDBNull(16) ? null : r.GetString(16),
                Status: ParseStatus(r.GetString(17)),
                SupersededBy: r.IsDBNull(18) ? null : r.GetString(18),
                ConsolidationBatchId: r.IsDBNull(19) ? null : r.GetString(19),
                ArchivedAtUtc: r.IsDBNull(20) ? null : ReadUtc(r, 20),
                TokensText: r.GetString(21),
                CreatedAtUtc: ReadUtc(r, 22),
                UpdatedAtUtc: ReadUtc(r, 23));

        private static MemoryCandidateRecord ReadCandidate(DbDataReader r) =>
            new(
                CandidateId: r.GetString(0),
                TenantId: r.GetString(1),
                ClientAppId: r.GetString(2),
                AccountId: r.GetString(3),
                ScopeKind: ParseScope(r.GetString(4)),
                ScopeId: r.GetString(5),
                Category: ParseCategory(r.GetString(6)),
                Content: r.GetString(7),
                Reason: r.GetString(8),
                SourceOriginKind: ParseOrigin(r.GetString(9)),
                SourceSessionId: r.IsDBNull(10) ? null : r.GetString(10),
                SourceRefsJson: r.IsDBNull(11) ? null : r.GetString(11),
                SensitivityLevel: (SensitivityLevel)r.GetInt32(12),
                TimeZoneId: r.GetString(13),
                OriginAnchorsJson: r.IsDBNull(14) ? null : r.GetString(14),
                ProposedAtUtc: ReadUtc(r, 15));

        private static string FormatScope(MemoryScopeKind s) => s == MemoryScopeKind.Project ? "project" : "global";
        private static MemoryScopeKind ParseScope(string s) => string.Equals(s, "project", StringComparison.OrdinalIgnoreCase) ? MemoryScopeKind.Project : MemoryScopeKind.Global;

        internal static string FormatCategory(MemoryCategory c) => c switch
        {
            MemoryCategory.Preference => "preference",
            MemoryCategory.Lesson => "lesson",
            MemoryCategory.Status => "status",
            _ => "context"
        };

        internal static MemoryCategory ParseCategory(string s) => s.ToLowerInvariant() switch
        {
            "preference" => MemoryCategory.Preference,
            "lesson" => MemoryCategory.Lesson,
            "status" => MemoryCategory.Status,
            _ => MemoryCategory.Context
        };

        internal static string FormatStatus(MemoryLifecycleStatus s) => s switch
        {
            MemoryLifecycleStatus.PendingCandidate => "pending_candidate",
            MemoryLifecycleStatus.ArchivedSuperseded => "archived_superseded",
            _ => "active"
        };

        internal static MemoryLifecycleStatus ParseStatus(string s) => s.ToLowerInvariant() switch
        {
            "pending_candidate" => MemoryLifecycleStatus.PendingCandidate,
            "archived_superseded" => MemoryLifecycleStatus.ArchivedSuperseded,
            _ => MemoryLifecycleStatus.Active
        };

        private static string FormatOrigin(MemorySourceOriginKind o) => o switch
        {
            MemorySourceOriginKind.ToolOrExternal => "tool_or_external",
            MemorySourceOriginKind.Mixed => "mixed",
            _ => "user_multi_turn"
        };

        private static byte[] EncodeFloats(float[] vector)
        {
            var bytes = new byte[vector.Length * sizeof(float)];
            Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static float[] DecodeFloats(byte[] bytes, int expectedDim)
        {
            if (expectedDim <= 0 || bytes.Length != expectedDim * sizeof(float))
                return [];
            var result = new float[expectedDim];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        private static MemorySourceOriginKind ParseOrigin(string s) => s.ToLowerInvariant() switch
        {
            "tool_or_external" => MemorySourceOriginKind.ToolOrExternal,
            "mixed" => MemorySourceOriginKind.Mixed,
            _ => MemorySourceOriginKind.UserMultiTurn
        };
    }
}
