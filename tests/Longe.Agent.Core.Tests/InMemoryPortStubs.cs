using System.Collections.Concurrent;
using System.Security.Cryptography;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #185, D-88. Pure in-memory implementations of all 6 ports + scripted model client.
// Zero dependency on Longe.LocalStorage, OS keychain, or local filesystem project directories.

internal sealed class InMemoryStorageGatePort : IStorageGatePort
{
    public StorageGateState State { get; set; } = StorageGateState.Open;
    public bool IsPaused => State == StorageGateState.Paused;
    public int ReportedFailures { get; private set; }

    public StorageGateDecision CheckWrite(string operation) =>
        IsPaused
            ? new StorageGateDecision(false, State, "STORAGE_PAUSED", "存储已暂停。")
            : new StorageGateDecision(true, State);

    public bool ReportWriteFailure(Exception error, string domain)
    {
        ReportedFailures++;
        State = StorageGateState.Paused;
        return true;
    }
}

internal sealed class InMemorySessionStore : IAgentSessionStore
{
    private sealed class SessionRecord(string id, AgentPartitionKey origin)
    {
        public string Id { get; } = id;
        public AgentPartitionKey Origin { get; } = origin;
        public List<AgentSessionEntry> Entries { get; } = [];
        public Dictionary<string, IdempotentRequestReceipt> Receipts { get; } = new(StringComparer.Ordinal);
        public string HeadHash { get; set; } = SessionHashChain.GenesisHash;
        public long Revision { get; set; }
        public SensitivityLevel Watermark { get; set; } = SensitivityLevel.Public;
        public bool Archived { get; set; }
        public bool ReadOnly { get; set; }
        public AgentSessionDraft Draft { get; set; } = new(0, string.Empty, []);
        public string? ParentSessionId { get; set; }
        public long? ForkedThroughSeq { get; set; }
    }

    private readonly Dictionary<string, SessionRecord> sessions = new(StringComparer.Ordinal);
    private readonly object sync = new();

    private static string Key(AgentPartitionKey p, string id) => $"{p.TenantId}\0{p.ClientAppId}\0{p.AccountId}\0{id}";

    public Task<AgentSessionSnapshot> CreateSessionAsync(
        AgentPartitionKey partition,
        string sessionId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            var key = Key(partition, sessionId);
            if (sessions.ContainsKey(key))
                throw new AgentCoreException("CONFLICT", "会话已存在。");

            var rec = new SessionRecord(sessionId, partition);
            var entryHash = SessionHashChain.ComputeEntryHash(sessionId, 1, SessionHashChain.GenesisHash, "created", "{}");
            rec.Entries.Add(new AgentSessionEntry(1, DateTimeOffset.UtcNow, "created", "{}", SessionHashChain.GenesisHash, entryHash));
            rec.HeadHash = entryHash;
            rec.Revision = 1;
            sessions[key] = rec;
            return Task.FromResult(ToSnapshot(rec, 0));
        }
    }

    public Task<AgentSessionSnapshot?> GetSnapshotAsync(
        AgentPartitionKey partition,
        string sessionId,
        long afterSeq = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(sessions.TryGetValue(Key(partition, sessionId), out var rec)
                ? ToSnapshot(rec, afterSeq)
                : null);
        }
    }

    public Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(
        AgentPartitionKey partition,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            IReadOnlyList<AgentSessionSnapshot> list = sessions.Values
                .Where(s => s.Origin == partition)
                .Select(s => ToSnapshot(s, 0))
                .ToArray();
            return Task.FromResult(list);
        }
    }

    public Task<SessionAppendResult> AppendEntryAsync(
        AgentPartitionKey partition,
        string sessionId,
        long expectedRevision,
        string kind,
        string payloadJson,
        string? requestId = null,
        string? requestFingerprint = null,
        string? taskId = null,
        SensitivityLevel? raiseWatermark = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sessionId), out var rec))
                return Task.FromResult(new SessionAppendResult(false, false, null, 0, string.Empty, 0, "NO_SESSION"));

            if (rec.Revision != expectedRevision)
            {
                return Task.FromResult(new SessionAppendResult(
                    Committed: false,
                    OptimisticConcurrencyConflict: true,
                    Entry: null,
                    CurrentSeq: rec.Entries.Count,
                    CurrentHeadHash: rec.HeadHash,
                    CurrentRevision: rec.Revision,
                    FailureCode: "STALE_REVISION"));
            }

            var nextSeq = rec.Entries.Count + 1;
            var prev = rec.HeadHash;
            var entryHash = SessionHashChain.ComputeEntryHash(sessionId, nextSeq, prev, kind, payloadJson, requestId, taskId);
            var entry = new AgentSessionEntry(nextSeq, DateTimeOffset.UtcNow, kind, payloadJson, prev, entryHash, requestId, requestFingerprint, taskId);
            rec.Entries.Add(entry);
            rec.HeadHash = entryHash;
            rec.Revision++;
            if (raiseWatermark.HasValue)
                rec.Watermark = SensitivityPolicy.Raise(rec.Watermark, raiseWatermark.Value);

            return Task.FromResult(new SessionAppendResult(
                Committed: true,
                OptimisticConcurrencyConflict: false,
                Entry: entry,
                CurrentSeq: rec.Entries.Count,
                CurrentHeadHash: rec.HeadHash,
                CurrentRevision: rec.Revision));
        }
    }

    public Task<IdempotentRequestReceipt?> LookupRequestAsync(
        AgentPartitionKey partition,
        string sessionId,
        string requestId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sessionId), out var rec))
                return Task.FromResult<IdempotentRequestReceipt?>(null);
            return Task.FromResult(rec.Receipts.TryGetValue(requestId, out var receipt) ? receipt : null);
        }
    }

    public Task<IdempotentRequestReceipt> CommitRequestReceiptAsync(
        AgentPartitionKey partition,
        string sessionId,
        IdempotentRequestReceipt receipt,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sessionId), out var rec))
                throw new AgentCoreException("NO_SESSION");
            rec.Receipts[receipt.RequestId] = receipt;
            return Task.FromResult(receipt);
        }
    }

    public Task<AgentSessionDraft> SaveDraftAsync(
        AgentPartitionKey partition,
        string sessionId,
        long expectedDraftVersion,
        string text,
        IReadOnlyList<string>? attachmentIds = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sessionId), out var rec))
                throw new AgentCoreException("NO_SESSION");
            if (rec.Draft.Version != expectedDraftVersion)
                throw new AgentCoreException("DRAFT_CHANGED");
            rec.Draft = new AgentSessionDraft(rec.Draft.Version + 1, text, attachmentIds is null ? [] : [..attachmentIds]);
            return Task.FromResult(rec.Draft);
        }
    }

    public Task<AgentSessionSnapshot> ForkSessionAsync(
        AgentPartitionKey partition,
        string sourceSessionId,
        string targetSessionId,
        long throughSeq,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sourceSessionId), out var src))
                throw new AgentCoreException("NO_SESSION");
            var targetKey = Key(partition, targetSessionId);
            if (sessions.ContainsKey(targetKey))
                throw new AgentCoreException("CONFLICT");
            if (throughSeq < 1 || throughSeq > src.Entries.Count)
                throw new AgentCoreException("STALE");

            var child = new SessionRecord(targetSessionId, partition)
            {
                // R-7: Fork inherits the source session's sensitivity watermark monotonically.
                Watermark = src.Watermark,
                ParentSessionId = sourceSessionId,
                ForkedThroughSeq = throughSeq
            };

            var prev = SessionHashChain.GenesisHash;
            foreach (var entry in src.Entries.Take((int)throughSeq))
            {
                var hash = SessionHashChain.ComputeEntryHash(targetSessionId, entry.Seq, prev, entry.Kind, entry.PayloadJson, null, entry.TaskId);
                child.Entries.Add(entry with { PrevHash = prev, EntryHash = hash, RequestId = null, RequestFingerprint = null });
                prev = hash;
            }
            child.HeadHash = prev;
            child.Revision = child.Entries.Count;
            sessions[targetKey] = child;
            return Task.FromResult(ToSnapshot(child, 0));
        }
    }

    public Task VerifyHashChainAsync(AgentPartitionKey partition, string sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!sessions.TryGetValue(Key(partition, sessionId), out var rec))
                throw new AgentCoreException("NO_SESSION");
            SessionHashChain.VerifyChain(sessionId, rec.Entries);
            return Task.CompletedTask;
        }
    }

    private static AgentSessionSnapshot ToSnapshot(SessionRecord rec, long afterSeq) =>
        new(
            SessionId: rec.Id,
            OriginPartition: rec.Origin,
            Seq: rec.Entries.Count,
            HeadHash: rec.HeadHash,
            Revision: rec.Revision,
            SensitivityWatermark: rec.Watermark,
            Archived: rec.Archived,
            ReadOnly: rec.ReadOnly,
            Draft: rec.Draft,
            Entries: rec.Entries.Where(e => e.Seq > afterSeq).ToArray(),
            ParentSessionId: rec.ParentSessionId,
            ForkedThroughSeq: rec.ForkedThroughSeq);
}

internal sealed class InMemoryArtifactStore : IAgentArtifactStore
{
    private readonly ConcurrentDictionary<string, (StoredArtifactMeta Meta, byte[] Bytes)> items = new(StringComparer.Ordinal);
    private static string Key(AgentPartitionKey p, string sid, string aid) => $"{p.TenantId}\0{p.ClientAppId}\0{p.AccountId}\0{sid}\0{aid}";

    public Task<StoredArtifactMeta> PutAsync(
        AgentPartitionKey partition,
        string sessionId,
        string artifactId,
        string mediaType,
        ReadOnlyMemory<byte> content,
        SensitivityLevel sensitivity = SensitivityLevel.Internal,
        string? name = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = content.ToArray();
        var meta = new StoredArtifactMeta(artifactId, sessionId, mediaType, CoreDigest.Sha256Hex(bytes), bytes.Length, false, sensitivity, name);
        items[Key(partition, sessionId, artifactId)] = (meta, bytes);
        return Task.FromResult(meta);
    }

    public Task<StoredArtifactContent?> ReadAsync(AgentPartitionKey partition, string sessionId, string artifactId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!items.TryGetValue(Key(partition, sessionId, artifactId), out var entry) || entry.Meta.Erased)
            return Task.FromResult<StoredArtifactContent?>(null);
        return Task.FromResult<StoredArtifactContent?>(new StoredArtifactContent(entry.Meta, [..entry.Bytes]));
    }

    public Task<bool> EraseAsync(AgentPartitionKey partition, string sessionId, string artifactId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var k = Key(partition, sessionId, artifactId);
        if (!items.TryGetValue(k, out var entry)) return Task.FromResult(false);
        items[k] = (entry.Meta with { Erased = true, ByteLength = 0 }, []);
        return Task.FromResult(true);
    }
}

internal sealed class InMemoryProviderSettingsStore : IAgentProviderSettingsStore
{
    private readonly ConcurrentDictionary<string, ProviderSettingsSnapshot> store = new(StringComparer.Ordinal);

    public Task<ProviderSettingsSnapshot> GetSettingsAsync(string tenantId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(store.GetValueOrDefault(tenantId) ?? new ProviderSettingsSnapshot(0, [], []));
    }

    public Task<ProviderSettingsSnapshot> SaveSettingsAsync(string tenantId, long expectedRevision, ProviderSettingsSnapshot next, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var current = store.GetValueOrDefault(tenantId);
        if ((current?.Revision ?? 0) != expectedRevision)
            throw new AgentCoreException("STALE_REVISION");
        var saved = next with { Revision = expectedRevision + 1 };
        store[tenantId] = saved;
        return Task.FromResult(saved);
    }
}

internal sealed class InMemoryStoragePort : IAgentStoragePort
{
    public InMemoryStorageGatePort MutableGate { get; } = new();
    public InMemorySessionStore MutableSessions { get; } = new();
    public InMemoryArtifactStore MutableArtifacts { get; } = new();
    public InMemoryProviderSettingsStore MutableProviderSettings { get; } = new();

    public IStorageGatePort Gate => MutableGate;
    public IAgentSessionStore Sessions => MutableSessions;
    public IAgentArtifactStore Artifacts => MutableArtifacts;
    public IAgentProviderSettingsStore ProviderSettings => MutableProviderSettings;
    public IAgentDocumentStore? Documents => null; // Server Phase 1: disabled
}

internal sealed class InMemorySecretVaultPort : ISecretVaultPort
{
    private readonly ConcurrentDictionary<SecretScope, (byte[] Ciphertext, byte[] Aad)> secrets = new();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public Task SetSecretAsync(SecretScope scope, ReadOnlyMemory<byte> secretUtf8, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        var aad = scope.BuildAadBytes();
        var plain = secretUtf8.ToArray();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag, aad);
        CryptographicOperations.ZeroMemory(plain);

        var packed = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, packed, 0, 12);
        Buffer.BlockCopy(tag, 0, packed, 12, 16);
        Buffer.BlockCopy(cipher, 0, packed, 28, cipher.Length);
        secrets[scope] = (packed, aad);
        return Task.CompletedTask;
    }

    public Task DeleteSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        secrets.TryRemove(scope, out _);
        return Task.CompletedTask;
    }

    public Task DeleteScopeAsync(string tenantId, string accountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var k in secrets.Keys.Where(s => s.TenantId == tenantId && s.AccountId == accountId).ToArray())
            secrets.TryRemove(k, out _);
        return Task.CompletedTask;
    }

    public Task<bool> HasSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        return Task.FromResult(secrets.ContainsKey(scope));
    }

    public async Task<T> UseSecretAsync<T>(SecretScope scope, Func<string, Task<T>> blindAction, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        if (!secrets.TryGetValue(scope, out var record))
            throw new AgentCoreException("NO_CREDENTIAL", "凭据不存在。");

        var packed = record.Ciphertext;
        var nonce = packed.AsSpan(0, 12);
        var tag = packed.AsSpan(12, 16);
        var cipher = packed.AsSpan(28);
        var plain = new byte[cipher.Length];
        try
        {
            using (var aes = new AesGcm(key, 16))
                aes.Decrypt(nonce, cipher, tag, plain, scope.BuildAadBytes());
            var secret = CoreDigest.Utf8.GetString(plain);
            return await blindAction(secret).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}

internal sealed class InMemorySkillSourcePort : ISkillSourcePort
{
    private SkillCatalogSnapshot current;

    public InMemorySkillSourcePort(long revision = 1, params SkillPackageDescriptor[] skills)
    {
        current = BuildSnapshot(revision, skills);
    }

    public SkillCatalogSnapshot Current => current;

    public void UpdateCatalog(long nextRevision, params SkillPackageDescriptor[] skills)
    {
        current = BuildSnapshot(nextRevision, skills);
    }

    public Task<SkillCatalogSnapshot> GetCatalogAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(current);
    }

    public SkillSelectionValidationResult ValidateSelection(
        long submittedRevision,
        string? submittedDigest,
        IReadOnlyList<string> selectedSkillIds) =>
        SkillCatalogValidator.Validate(current, submittedRevision, submittedDigest, selectedSkillIds);

    public static SkillPackageDescriptor CreateSkill(
        string id,
        string name,
        string version,
        string description,
        SkillTriggerMode mode,
        string content) =>
        new(id, name, version, description, mode, content, CoreDigest.Sha256Hex(content), CoreDigest.Utf8ByteCount(content));

    private static SkillCatalogSnapshot BuildSnapshot(long revision, IReadOnlyList<SkillPackageDescriptor> skills) =>
        new(revision, SkillCatalogValidator.ComputeCatalogDigest(revision, skills), skills);
}

internal sealed class ScriptedCoreModelClient : ICoreModelClient
{
    private readonly Queue<Func<CoreModelRequest, Func<string, CancellationToken, Task>, CancellationToken, Task<CoreModelResponse>>> handlers = new();
    public List<CoreModelRequest> RecordedRequests { get; } = [];

    public void EnqueueText(string text, params string[] streamChunks)
    {
        var chunks = streamChunks.Length > 0 ? streamChunks : [text];
        handlers.Enqueue(async (_, onDelta, ct) =>
        {
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                await onDelta(chunk, ct).ConfigureAwait(false);
            }
            return new CoreModelResponse(text, [], new CoreModelUsage(100, 40));
        });
    }

    public void EnqueueToolCalls(string leadText, params CoreToolCall[] calls)
    {
        handlers.Enqueue(async (_, onDelta, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(leadText))
                await onDelta(leadText, ct).ConfigureAwait(false);
            return new CoreModelResponse(leadText, calls, new CoreModelUsage(120, 30));
        });
    }

    public void EnqueueCustom(Func<CoreModelRequest, Func<string, CancellationToken, Task>, CancellationToken, Task<CoreModelResponse>> handler)
    {
        handlers.Enqueue(handler);
    }

    public async Task<CoreModelResponse> CompleteAsync(
        CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        RecordedRequests.Add(request);
        if (handlers.Count == 0)
            throw new InvalidOperationException("No scripted response left in ScriptedCoreModelClient.");
        var handler = handlers.Dequeue();
        return await handler(request, onTextDelta, ct).ConfigureAwait(false);
    }
}

internal sealed class FakeEnterpriseToolProvider : IToolProvider
{
    private readonly IReadOnlyList<ToolDescriptor> descriptors;
    private readonly Func<ToolExecutionRequest, CancellationToken, Task<RawToolInvocationOutput>> handler;

    public string ProviderId { get; }
    public int InvocationCount { get; private set; }
    public List<ToolExecutionRequest> Invocations { get; } = [];

    public FakeEnterpriseToolProvider(
        string providerId,
        IReadOnlyList<ToolDescriptor> descriptors,
        Func<ToolExecutionRequest, CancellationToken, Task<RawToolInvocationOutput>> handler)
    {
        ProviderId = providerId;
        this.descriptors = descriptors;
        this.handler = handler;
    }

    public IReadOnlyList<ToolDescriptor> DescribeTools() => descriptors;

    public Task<RawToolInvocationOutput> InvokeRawAsync(ToolExecutionRequest request, CancellationToken ct = default)
    {
        InvocationCount++;
        Invocations.Add(request);
        return handler(request, ct);
    }
}
