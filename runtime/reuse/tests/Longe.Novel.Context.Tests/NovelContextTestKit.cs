using System.Text.Json;
using Microsoft.Extensions.AI;
using Cordis;
using Longe.DurableTasks;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;
using LongePlugins.NovelCore;

namespace Longe.Novel.Context.Tests;

/// <summary>novel-context 定向测试基座：临时 home、真实 LocalNovelStore + 可信 scope/actor/构造 helper。</summary>
public abstract class NovelContextTestBase : IAsyncLifetime
{
    protected string Root { get; private set; } = string.Empty;

    protected NovelScope Scope { get; } = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/test");

    protected NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    protected NovelActor TaskActor => new(NovelActorKind.Task, "task:novel-projection");

    /// <summary>Agent 操作者（生成类提交用；必须 session: 前缀）。</summary>
    protected NovelActor Agent => new(NovelActorKind.Agent, "session:s-1");

    protected LocalNovelStore Store { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Root = Path.Combine(Path.GetTempPath(), "longe-novel-context-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Store = new LocalNovelStore(Path.Combine(Root, "novels"));
        Store.Startup();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Store.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    protected static NovelBlock Block(string id, string text, NovelBlockOwnership ownership = NovelBlockOwnership.Author)
        => new(id, text, ownership);

    /// <summary>一本书：大纲（作者硬约束）+ 第一章/第二章正文 + 卷/章/场景结构。</summary>
    protected async Task<NovelBookView> OpenBookAsync(string title = "雪落长街")
        => await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-1",
                title,
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "intent",
                        NovelDocumentKind.Outline,
                        "作者意图",
                        [Block("i1", "主角不得提前知道身世")]),
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "第一章正文，归乡。")]),
                    new NovelInitialDocument(
                        "ch2",
                        NovelDocumentKind.Manuscript,
                        "第二章",
                        [Block("c1", "第二章正文，揭示身世。")]),
                ],
                Structure:
                [
                    new NovelStructureNode("vol1", NovelStructureNodeKind.Volume, null, "000000", "第一卷"),
                    new NovelStructureNode("n1", NovelStructureNodeKind.Chapter, "vol1", "000000", "第一章", "ch1"),
                    new NovelStructureNode("n2", NovelStructureNodeKind.Chapter, "vol1", "000001", "第二章", "ch2"),
                ],
                IntentRevision: new NovelDocumentRef("intent", 1)),
            Scope,
            Author);

    protected async ValueTask<NovelSnapshot> SnapshotAsync(string bookId, string branch = "main")
        => (await Store.GetSnapshotAsync(bookId, branch, Scope, Author).ConfigureAwait(false))
            ?? throw new InvalidOperationException($"snapshot missing for {bookId}/{branch}");

    /// <summary>发布一条派生断言（来源固定为 ch1 的 c1）。</summary>
    protected async Task PublishClaimAsync(
        string bookId,
        string claimId,
        IReadOnlyList<NovelSourceRef> sources,
        NovelKnowledgeState? knowledge = null,
        string predicate = "经历")
    {
        var snapshot = (await SnapshotAsync(bookId))!;
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", "ch1"), Scope, Author))!;
        var patch = new NovelDerivedPatch(
            snapshot,
            new NovelDerivationCoverage(
                "fixture-v1",
                "fp-" + claimId,
                new Dictionary<string, long> { ["ch1"] = chapter.Revision },
                chapter.Blocks.Select(b => b.BlockId).ToList(),
                DateTimeOffset.UtcNow),
            Claims:
            [
                new StoryClaim(
                    claimId,
                    "lin",
                    predicate,
                    "身世是守夜人之后",
                    Kind: StoryClaimKind.Objective,
                    Status: StoryClaimStatus.Provisional,
                    Knowledge: knowledge is { } state
                        ? [new NovelActorKnowledge("lin", state)]
                        : null,
                    Sources: sources),
            ]);
        var result = await Store.PublishDerivedAsync(patch, "d-" + claimId, Scope, TaskActor);
        if (result.Status != NovelCommitStatus.Committed)
        {
            throw new InvalidOperationException($"fixture publish failed: {result.Status}/{result.Conflict?.Code}{result.Denied?.Code}");
        }
    }

    protected static NovelSourceRef Source(string documentId, string blockId, long revision, string quote)
        => new(documentId, blockId, revision, null, LongePlugins.NovelCore.NovelJson.HashText(quote));
}

/// <summary>假 <see cref="IDurableTasks"/>：requestId 幂等，记录创建调用。</summary>
internal sealed class FakeDurableTasks : IDurableTasks
{
    private readonly Dictionary<string, DurableTaskRecord> _records = new(StringComparer.Ordinal);

    internal List<DurableTaskCreateOptions> Creates { get; } = [];

    internal List<DurableTaskRecord> Records => [.. _records.Values];

    public ValueTask<DurableTaskRecord> CreateAsync(
        DurableTaskCreateOptions options,
        CancellationToken cancellation = default)
    {
        Creates.Add(options);
        if (options.RequestId is { } requestId
            && _records.Values.FirstOrDefault(r => r.RequestId == requestId) is { } existing)
        {
            return ValueTask.FromResult(existing);
        }

        var record = new DurableTaskRecord
        {
            Id = $"task-{_records.Count + 1}",
            Kind = options.Kind,
            RecordVersion = 1,
            DefinitionVersion = 1,
            Revision = 1,
            Etag = "etag-1",
            Owner = options.Owner,
            Background = options.Background,
            Input = options.Input.Clone(),
            State = DurableTaskStateKind.Pending,
            Checkpoint = new DurableTaskCheckpoint("extract", options.Input.Clone()),
            Authority = new DurableTaskAuthority("/tmp", "profile", "composition"),
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            RequestId = options.RequestId,
        };
        _records[record.Id] = record;
        return ValueTask.FromResult(record);
    }

    internal void Settle(string id, DurableTaskOutcome outcome, JsonElement? output)
        => _records[id] = _records[id] with
        {
            State = DurableTaskStateKind.Terminal,
            Outcome = outcome,
            Output = output,
        };

    public ValueTask AbortAsync(string id, string? reason = null, CancellationToken cancellation = default)
        => ValueTask.CompletedTask;

    public ValueTask<DurableTaskRecord?> GetAsync(string id, CancellationToken cancellation = default)
        => ValueTask.FromResult<DurableTaskRecord?>(_records.TryGetValue(id, out var record) ? record : null);

    public ValueTask<IReadOnlyList<DurableTaskRecord>> ListAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default)
        => ValueTask.FromResult<IReadOnlyList<DurableTaskRecord>>(
            _records.Values.Where(r => filter.Kind is null || r.Kind == filter.Kind).ToList());

    public ValueTask<DurableTaskRecord> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellation = default)
        => ValueTask.FromResult(_records[id]);

    public ValueTask<IReadOnlyList<DurableTaskOutcomeView>> OutcomesAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default)
        => ValueTask.FromResult<IReadOnlyList<DurableTaskOutcomeView>>([]);
}

/// <summary>假 durable 步骤上下文：先写者胜 memo + 记录返回的步骤裁决。</summary>
internal sealed class FakeDurableContext : IDurableTaskContext
{
    private readonly Dictionary<string, JsonElement> _memos = new(StringComparer.Ordinal);

    internal FakeDurableContext(string taskId, IReadOnlyDictionary<string, JsonElement>? seededMemos = null)
    {
        TaskId = taskId;
        if (seededMemos is not null)
        {
            foreach (var pair in seededMemos)
            {
                _memos[pair.Key] = pair.Value;
            }
        }
    }

    public string TaskId { get; }

    public long Generation => 3;

    public CancellationToken CancellationToken => CancellationToken.None;

    internal Dictionary<string, JsonElement> Memos => _memos;

    public ValueTask CommitAsync(DurableTaskStepResult next, CancellationToken cancellation = default)
        => ValueTask.CompletedTask;

    public ValueTask SleepUntilAsync(DateTimeOffset utcDateTime, CancellationToken cancellation = default)
        => ValueTask.CompletedTask;

    public ValueTask<JsonElement> MemoAsync(string key, JsonElement candidateValue, CancellationToken cancellation = default)
    {
        if (_memos.TryGetValue(key, out var existing))
        {
            return ValueTask.FromResult(existing.Clone());
        }

        _memos[key] = candidateValue.Clone();
        return ValueTask.FromResult(candidateValue.Clone());
    }
}

/// <summary>确定性 fixture 提取器：记录调用次数，返回固定 patch 或固定失败。</summary>
internal sealed class StubExtractor : IBiographyExtractor
{
    private readonly Func<NovelExtractionRequest, NovelExtractionResult> _produce;

    internal StubExtractor(Func<NovelExtractionRequest, NovelExtractionResult> produce, string version = "stub-v1")
    {
        _produce = produce;
        ExtractorVersion = version;
    }

    internal int Calls { get; private set; }

    public string ExtractorVersion { get; }

    public bool IsAvailable { get; init; } = true;

    public ValueTask<NovelExtractionResult> ExtractAsync(
        NovelExtractionRequest request,
        CancellationToken cancellation = default)
    {
        Calls++;
        return ValueTask.FromResult(_produce(request));
    }
}

/// <summary>假 <see cref="ILlmClient"/>：按脚本返回文本或抛出。</summary>
internal sealed class StubChatClient(string? reply, Exception? failure = null) : ILlmClient
{
    internal List<(string? Model, IReadOnlyList<ChatMessage> Messages)> Calls { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((options?.ModelId, messages.ToList()));
        if (failure is not null)
        {
            throw failure;
        }

        return Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, reply ?? string.Empty)]));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>假定义注册表：按 (kind, version) 登记，owner scope 回收即撤销。</summary>
internal sealed class FakeDurableTaskRegistry : IDurableTaskRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Kind, int Version), IDurableTaskDefinition> _definitions = new();

    internal IReadOnlyDictionary<(string Kind, int Version), IDurableTaskDefinition> Definitions
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<(string Kind, int Version), IDurableTaskDefinition>(_definitions);
            }
        }
    }

    public ValueTask<IDurableTaskRegistration> RegisterAsync(
        Cordis.Context owner,
        IDurableTaskDefinition definition,
        CancellationToken cancellation = default)
    {
        var key = (definition.Kind, definition.Version);
        lock (_gate)
        {
            if (!_definitions.TryAdd(key, definition))
            {
                throw new InvalidOperationException($"definition '{key}' already registered");
            }
        }

        var registration = new Registration(this, key);
        owner.Effect(registration.DisposeAsync);
        return ValueTask.FromResult<IDurableTaskRegistration>(registration);
    }

    private void Remove((string Kind, int Version) key)
    {
        lock (_gate)
        {
            _definitions.Remove(key);
        }
    }

    private sealed class Registration(FakeDurableTaskRegistry registry, (string Kind, int Version) key)
        : IDurableTaskRegistration
    {
        private int _disposed;

        public string Kind => key.Kind;

        public int Version => key.Version;

        public bool IsSealed => Volatile.Read(ref _disposed) != 0;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                registry.Remove(key);
            }

            return ValueTask.CompletedTask;
        }
    }
}
