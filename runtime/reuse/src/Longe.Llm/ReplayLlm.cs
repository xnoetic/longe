using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>Scripted in-process LLM used by keyless published compositions.</summary>
public sealed class ReplayLlm : ILlmClient, ILlmInputCapabilities, ILlmProviderDirectory, ILlmModelCatalog, ILlmRequestPreparation
{
    private const string DefaultProvider = "replay";
    private const string DefaultModel = "replay-model";
    private static readonly ChatClientMetadata Metadata = new(
        DefaultProvider,
        new Uri("https://replay.invalid"),
        DefaultModel);
    private readonly object _gate = new();
    private readonly Queue<ReplayTurn> _turns = [];
    private readonly Dictionary<ReplayRoute, Queue<ReplayTurn>> _routedTurns = [];
    private sealed record PreparedReplay(ReplayLlm Owner, ReplayRoute Route);

    /// <inheritdoc />
    public ValueTask<LlmPreparedRequest> PrepareAsync(LlmCallConfig config, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        cancellation.ThrowIfCancellationRequested();
        var route = new ReplayRoute(config.Provider, config.Model);
        lock (_gate)
            if (route != new ReplayRoute(DefaultProvider, DefaultModel) && !_routedTurns.ContainsKey(route))
                throw new LlmException("replay route is not declared", LlmErrorCodes.InvalidRequest);
        var state = new PreparedReplay(this, route);
        var metadata = new ChatClientMetadata(route.Provider, Metadata.ProviderUri, route.Model);
        return ValueTask.FromResult(new LlmPreparedRequest(config,
            new LlmInputCapabilities(AdmitsImages(route.Provider, route.Model) == true),
            type => type == typeof(ChatClientMetadata) ? metadata : type == typeof(PreparedReplay) ? state : null));
    }

    string? ILlmProviderDirectory.DefaultProvider => DefaultProvider;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LlmProviderInfo>> ListProvidersAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<LlmProviderInfo>>(_routedTurns.Keys.Append(new ReplayRoute(DefaultProvider, DefaultModel))
                .Distinct().GroupBy(route => route.Provider, StringComparer.Ordinal)
                .Select(group => new LlmProviderInfo(group.Key, group.Key == DefaultProvider ? "Replay" : group.Key, "replay",
                    group.Select(route => new LlmProviderModelInfo(route.Model, 128_000, 32_768,
                        route.Provider == DefaultProvider ? ["text", "image"] : ["text"], [])).ToArray()))
                .ToArray());
    }

    /// <inheritdoc />
    public LlmProviderInfo? DescribeProviderCapabilities(string provider)
    {
        lock (_gate)
            return _routedTurns.Keys.Append(new ReplayRoute(DefaultProvider, DefaultModel))
                .Distinct().GroupBy(route => route.Provider, StringComparer.Ordinal)
                .Select(group => new LlmProviderInfo(group.Key, group.Key == DefaultProvider ? "Replay" : group.Key, "replay",
                    group.Select(route => new LlmProviderModelInfo(route.Model, 128_000, 32_768,
                        route.Provider == DefaultProvider ? ["text", "image"] : ["text"], [])).ToArray()))
                .FirstOrDefault(item => item.Id == provider);
    }

    /// <inheritdoc />
    public long? ContextWindowOf(string route, string model)
    {
        lock (_gate)
            return route == DefaultProvider && model == DefaultModel
                || _routedTurns.ContainsKey(new ReplayRoute(route, model))
                    ? 128_000
                    : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<LlmConfigurableProviderInfo> ListConfigurableProviders() => [];

    /// <summary>Loads scripted turns from a JSON file.</summary>
    /// <param name="path">A JSON array of turn objects.</param>
    public void Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var loaded = new List<(ReplayRoute? Route, ReplayTurn Turn)>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var hasProvider = item.TryGetProperty("provider", out var providerElement);
            var hasModel = item.TryGetProperty("model", out var modelElement);
            if (hasProvider != hasModel)
            {
                throw new JsonException("Replay turn provider and model must be configured together.");
            }

            ReplayRoute? route = null;
            if (hasProvider)
            {
                var provider = providerElement.GetString();
                var model = modelElement.GetString();
                if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
                {
                    throw new JsonException("Replay turn provider and model must be non-empty.");
                }

                route = new ReplayRoute(provider, model);
            }

            var kind = item.TryGetProperty("kind", out var kindElement)
                ? kindElement.GetString()
                : "text";
            var turn = kind switch
            {
                "fail" => ReplayTurn.Fail(
                    item.GetProperty("code").GetString() ?? "UNKNOWN",
                    item.GetProperty("message").GetString() ?? "failed"),
                "tool" => ReplayTurn.Tool(
                    item.GetProperty("callId").GetString() ?? "call",
                    item.GetProperty("name").GetString() ?? "echo",
                    // arguments 承载真实 wire 的原始 arguments 文本：字符串形态取其值
                    // （GetRawText 会带外层引号、把文本二次编码成 JSON string），其它形态取原文。
                    item.TryGetProperty("arguments", out var arguments)
                        ? arguments.ValueKind == JsonValueKind.String
                            ? arguments.GetString() ?? "{}"
                            : arguments.GetRawText()
                        : "{}",
                    item.TryGetProperty("reasoningChunks", out var toolReasoningChunks)
                        ? toolReasoningChunks.EnumerateArray().Select(chunk => chunk.GetString() ?? "").ToArray()
                        : null),
                _ => ReplayTurn.Text(item.GetProperty("text").GetString() ?? "",
                    item.TryGetProperty("chunks", out var chunks) ? chunks.EnumerateArray().Select(chunk => chunk.GetString() ?? "").ToArray() : null,
                    item.TryGetProperty("delayMs", out var delay) ? delay.GetInt32() : 0,
                    item.TryGetProperty("reasoningChunks", out var reasoningChunks)
                        ? reasoningChunks.EnumerateArray().Select(chunk => chunk.GetString() ?? "").ToArray()
                        : null),
            };
            if (item.TryGetProperty("usage", out var usage))
            {
                var details = new UsageDetails
                {
                    InputTokenCount = usage.TryGetProperty("inputTokens", out var input) ? input.GetInt64() : null,
                    OutputTokenCount = usage.TryGetProperty("outputTokens", out var output) ? output.GetInt64() : null,
                    TotalTokenCount = usage.TryGetProperty("totalTokens", out var total) ? total.GetInt64() : null,
                    CachedInputTokenCount = usage.TryGetProperty("cacheReadTokens", out var cached) ? cached.GetInt64() : null,
                };
                // 与真实 wire 家族（WireCommon/ChatCompletionsWire）同一归一约定：
                // aggregate input 含 cache，cache 计数非负且不超过 aggregate 时才可证明
                // disjoint input；否则 web 用量投影只能保守省略 inputTokens。
                const long safe = 9_007_199_254_740_991;
                var cachedRead = details.CachedInputTokenCount ?? 0;
                if (details.InputTokenCount is >= 0 and <= safe
                    && cachedRead >= 0 && cachedRead <= details.InputTokenCount)
                {
                    details.AdditionalCounts = new()
                    {
                        ["uncachedInputTokens"] = details.InputTokenCount.Value - cachedRead,
                    };
                }

                turn.Usage = details;
            }
            loaded.Add((route, turn));
        }

        lock (_gate)
        {
            foreach (var (route, turn) in loaded)
            {
                if (route is null)
                {
                    _turns.Enqueue(turn);
                    continue;
                }

                if (!_routedTurns.TryGetValue(route, out var queue))
                {
                    queue = [];
                    _routedTurns.Add(route, queue);
                }

                queue.Enqueue(turn);
            }
        }
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellation = default)
    {
        var contents = new List<AIContent>();
        UsageDetails? usage = null;
        ChatFinishReason? finishReason = null;

        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellation).ConfigureAwait(false))
        {
            if (update.Contents is { Count: > 0 })
            {
                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usageContent)
                    {
                        usage = usageContent.Details;
                    }
                    else
                    {
                        contents.Add(content);
                    }
                }
            }

            if (update.FinishReason is not null)
            {
                finishReason = update.FinishReason;
            }
        }

        var responseMessage = new ChatMessage(ChatRole.Assistant, contents);
        var response = new ChatResponse(responseMessage)
        {
            FinishReason = finishReason,
            Usage = usage,
        };
        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await Task.Yield();
        var route = ResolveRoute(options);
        if (LlmPreparedRequest.From(options) is { } prepared
            && (prepared.GetService(typeof(PreparedReplay)) is not PreparedReplay state
                || !ReferenceEquals(state.Owner, this) || state.Route != route))
            throw new LlmException("replay prepared request does not match this client and route", LlmErrorCodes.InvalidRequest);
        ReplayTurn turn;
        lock (_gate)
        {
            if (_routedTurns.TryGetValue(route, out var routed) && routed.Count > 0)
            {
                turn = routed.Dequeue();
            }
            else if (route == new ReplayRoute(DefaultProvider, DefaultModel)
                && _turns.Count > 0)
            {
                turn = _turns.Dequeue();
            }
            else
            {
                throw new LlmException(
                    $"replay script exhausted for route {route.Provider}/{route.Model}",
                    LlmErrorCodes.EmptyResponse);
            }
        }

        if (turn.Failure is { } failure)
        {
            throw new LlmException(failure.Message, failure.Code);
        }

        if (turn.ReasoningChunks is { } reasoningChunks)
        {
            foreach (var reasoning in reasoningChunks)
            {
                cancellation.ThrowIfCancellationRequested();
                if (turn.DelayMs > 0) await Task.Delay(turn.DelayMs, cancellation).ConfigureAwait(false);
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(reasoning)]);
            }
        }

        if (turn.Chunks is { } chunks)
        {
            for (var index = 0; index < chunks.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (index > 0 && turn.DelayMs > 0) await Task.Delay(turn.DelayMs, cancellation).ConfigureAwait(false);
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunks[index]);
            }
        }
        else yield return new ChatResponseUpdate(ChatRole.Assistant, turn.Contents);
        if (turn.Usage is not null) yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(turn.Usage)]);
        yield return new ChatResponseUpdate
        {
            FinishReason = turn.Contents.Any(static content => content is FunctionCallContent)
                ? ChatFinishReason.ToolCalls
                : ChatFinishReason.Stop,
        };
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? key = null)
        => serviceType == typeof(ChatClientMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>显式测试回放 route 接受被 Host 验证的图片输入；不对其他 route 宣称能力。</summary>
    public bool? AdmitsImages(string provider, string model) => provider == DefaultProvider ? true : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private static ReplayRoute ResolveRoute(ChatOptions? options)
    {
        var provider = options?.AdditionalProperties?.TryGetValue(
            "longe:provider",
            out var route) == true
            ? route as string
            : null;
        return new ReplayRoute(
            string.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider,
            string.IsNullOrWhiteSpace(options?.ModelId) ? DefaultModel : options.ModelId);
    }

    private sealed record ReplayRoute(string Provider, string Model);

    private sealed class ReplayTurn
    {
        private ReplayTurn(AIContent[] contents, LlmException? failure)
        {
            Contents = contents;
            Failure = failure;
        }

        public AIContent[] Contents { get; }
        public LlmException? Failure { get; }

        public UsageDetails? Usage { get; set; }
        public string[]? Chunks { get; init; }
        public string[]? ReasoningChunks { get; init; }
        public int DelayMs { get; init; }

        public static ReplayTurn Text(string text, string[]? chunks = null, int delayMs = 0, string[]? reasoningChunks = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
            return new([new TextContent(text)], null) { Chunks = chunks, DelayMs = delayMs, ReasoningChunks = reasoningChunks };
        }

        public static ReplayTurn Tool(string callId, string name, string arguments, string[]? reasoningChunks = null)
        {
            var call = new FunctionCallContent(callId, name, new Dictionary<string, object?>());
            call.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LlmContentProperties.RawToolArguments] = arguments,
            };
            return new([call], null) { ReasoningChunks = reasoningChunks };
        }

        public static ReplayTurn Fail(string code, string message)
            => new([], new LlmException(message, code));
    }
}
