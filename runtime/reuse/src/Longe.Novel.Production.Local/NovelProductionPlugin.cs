using Cordis;
using Longe.DurableTasks;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// novel-production 装配插件配置（可被组合 YAML/patch 覆盖）。
/// </summary>
/// <remarks>
/// <see cref="ModelRoute"/> 形如 <c>provider/model</c>；未配置时本插件仍可安装，
/// 但 <see cref="INovelPlanningService.ModelStatus"/>/<see cref="INovelProductionService.ModelStatus"/>
/// 会如实报 <c>llm-route-not-configured</c>，所有需要模型的入口显式拒绝（不伪造产出）。
/// </remarks>
public sealed class NovelProductionOptions
{
    /// <summary>生成模型路由（<c>provider/model</c>）；null = 未配置。</summary>
    public string? ModelRoute { get; init; }

    /// <summary>可选采样温度。</summary>
    public float? Temperature { get; init; }

    /// <summary>可选单次输出上限（请求未指定时使用）。</summary>
    public int? MaxOutputTokensPerCall { get; init; }
}

/// <summary>
/// novel-production 装配插件。必需依赖 = core <see cref="INovelStore"/>（Inject：
/// 卸载/HMR 即回收本插件注册）；LLM / durable / review / context 为可选依赖，
/// 服务内部逐调用解析（<c>context.Get&lt;T&gt;()</c>），不缓存可被热替换的实例，
/// 服务缺席按真实不可用呈现，不静默降级伪造产出。
/// </summary>
public sealed class NovelProductionPlugin : IPlugin, IConfigurablePlugin
{
    private NovelProductionOptions _options = new();

    /// <inheritdoc />
    public IReadOnlyList<Type> Inject { get; } = [typeof(INovelStore)];

    /// <summary>读取当前配置（测试/诊断用；不参与运行时判定）。</summary>
    public NovelProductionOptions Options => _options;

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is null)
        {
            return;
        }

        if (config is NovelProductionOptions options)
        {
            _options = options;
            return;
        }

        throw new ArgumentException(
            $"unexpected novel-production config type {config.GetType().FullName}", nameof(config));
    }

    /// <inheritdoc />
    public async ValueTask ApplyAsync(Cordis.Context context)
    {
        var store = context.Require<INovelStore>();

        // 逐调用解析：HMR 换服务后后续调用绑定新实例，不缓存旧引用。
        NovelModelRoute? ResolveRoute()
        {
            var configured = _options.ModelRoute;
            return NovelModelRoute.TryParse(configured, _options.Temperature) is { } parsed
                ? parsed with { MaxOutputTokens = _options.MaxOutputTokensPerCall }
                : null;
        }

        NovelModelStatus ProbeStatus()
            => LlmNovelGenerationModel.Probe(context.Get<ILlmClient>(), ResolveRoute());

        INovelGenerationModel? ResolveModel()
        {
            var llm = context.Get<ILlmClient>();
            return llm is null ? null : new LlmNovelGenerationModel(llm, ResolveRoute);
        }

        Longe.Novel.Review.INovelReviewService? ResolveReview()
            => context.Get<Longe.Novel.Review.INovelReviewService>();
        IDurableTasks? ResolveDurable() => context.Get<IDurableTasks>();
        NovelBatchEngineAvailability? ResolveEngineRegistry()
            => context.Get<NovelBatchEngineAvailability>();
        Longe.Novel.Context.INovelContextService? ResolveContextService()
            => context.Get<Longe.Novel.Context.INovelContextService>();

        var planning = new NovelPlanningService(store, ResolveModel, ProbeStatus);
        var production = new NovelProductionService(
            store, ResolveDurable, ResolveModel, ProbeStatus, ResolveReview, ResolveContextService,
            ResolveEngineRegistry);

        var planningRegistration = context.Provide<INovelPlanningService>(planning);
        context.Effect(() => planningRegistration.DisposeAsync());
        var productionRegistration = context.Provide<INovelProductionService>(production);
        context.Effect(() => productionRegistration.DisposeAsync());

        // engine 登记是独立子插件：Inject = store + registry，registry 晚到/换代时重新挂载并重新登记，
        // registry 消失时随子 scope 回收撤销登记。这里不缓存任何 registry/runtime 实例。
        context.Plugin(
            new NovelBatchEngineRegistrationPlugin(child =>
            {
                var childStore = child.Require<INovelStore>();
                NovelModelStatus ChildProbe()
                    => LlmNovelGenerationModel.Probe(child.Get<ILlmClient>(), ResolveRoute());
                INovelGenerationModel? ChildModel()
                {
                    var llm = child.Get<ILlmClient>();
                    return llm is null ? null : new LlmNovelGenerationModel(llm, ResolveRoute);
                }

                return new NovelBatchEngine(
                    childStore,
                    ChildModel,
                    ChildProbe,
                    () => child.Get<Longe.Novel.Review.INovelReviewService>(),
                    () => child.Get<Longe.Novel.Context.INovelContextService>());
            }),
            PluginMountPolicy.Optional);
    }
}
