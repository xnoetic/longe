using Cordis;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review;

namespace Longe.Novel.Review.Local;

/// <summary>
/// novel-review 装配插件配置（可被组合 YAML/patch 覆盖）。
/// <see cref="ModelRoute"/> 形如 <c>provider/model</c>（如 <c>replay/novel-review-fixture</c>），
/// 与 novel-production 各自独立：审校与写稿可以走不同路由/回放队列。
/// 未配置时语义检查显式 unavailable（规则/占位检查仍执行），绝不伪造“已审过”。
/// </summary>
public sealed class NovelReviewOptions
{
    /// <summary>审校模型路由（<c>provider/model</c>）；null = 未配置。</summary>
    public string? ModelRoute { get; init; }

    /// <summary>可选采样温度。</summary>
    public float? Temperature { get; init; }

    /// <summary>可选单次输出上限。</summary>
    public int? MaxOutputTokensPerCall { get; init; }
}

/// <summary>
/// novel-review 装配插件。必需依赖 = core <see cref="INovelStore"/>；LLM 与上下文服务逐调用解析
/// （HMR 换实例后立刻生效，不缓存旧 runtime）；continuity 由本插件自持供提案校验使用。
/// </summary>
public sealed class NovelReviewPlugin : IPlugin, IConfigurablePlugin
{
    private NovelReviewOptions _options = new();

    /// <inheritdoc />
    public IReadOnlyList<Type> Inject { get; } = [typeof(INovelStore)];

    /// <summary>当前配置（测试/诊断用）。</summary>
    public NovelReviewOptions Options => _options;

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is null)
        {
            return;
        }

        if (config is NovelReviewOptions options)
        {
            _options = options;
            return;
        }

        throw new ArgumentException(
            $"unexpected novel-review config type {config.GetType().FullName}", nameof(config));
    }

    /// <inheritdoc />
    public ValueTask ApplyAsync(Cordis.Context context)
    {
        var store = context.Require<INovelStore>();
        NovelModelRoute? ResolveRoute()
            => NovelModelRoute.TryParse(_options.ModelRoute, _options.Temperature) is { } parsed
                ? parsed with { MaxOutputTokens = _options.MaxOutputTokensPerCall }
                : null;

        NovelModelStatus ProbeStatus()
            => LlmNovelGenerationModel.Probe(context.Get<ILlmClient>(), ResolveRoute());
        INovelGenerationModel? ResolveModel()
        {
            var llm = context.Get<ILlmClient>();
            return llm is null ? null : new LlmNovelGenerationModel(llm, ResolveRoute);
        }

        var continuity = new NovelContinuityService(store, ResolveModel, ProbeStatus);

        // 自动聚合：有维护服务就订阅 outbox（按事务聚合并持久水位），没有则只支持显式 Analyze。
        var aggregator = context.Get<INovelMaintenanceService>() is { } maintenance
            ? new NovelContinuityAggregator(
                continuity,
                maintenance,
                store,
                message => context.Events.EmitContained(
                    LifecycleEvents.Error,
                    new InvalidOperationException(message),
                    "novel/continuity-aggregator"))
            : null;
        if (aggregator is not null)
        {
            context.Effect(async () => await aggregator.DisposeAsync().ConfigureAwait(false));
            aggregator.Start();
        }

        var review = new NovelReviewService(store, ResolveModel, ProbeStatus);
        var proposal = new NovelRevisionProposalService(store, () => continuity);

        var continuityRegistration = context.Provide<IContinuityService>(continuity);
        context.Effect(() => continuityRegistration.DisposeAsync());
        var reviewRegistration = context.Provide<INovelReviewService>(review);
        context.Effect(() => reviewRegistration.DisposeAsync());
        var proposalRegistration = context.Provide<IRevisionProposalService>(proposal);
        context.Effect(() => proposalRegistration.DisposeAsync());
        return ValueTask.CompletedTask;
    }
}
