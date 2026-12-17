using Microsoft.Extensions.AI;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 小说生成模型的路由配置（组合 YAML/patch 可改；缺省无路由 = 显式不可用，不猜默认模型）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ILlmClient"/> 在场不等于模型可用：发行默认 providers 为空，任何未经配置的
/// 调用都会在路由解析处失败。因此 <see cref="Provider"/>/<see cref="Model"/> 必须显式配置，
/// 只有两者都非空才视为可用（<see cref="LlmNovelGenerationModel.Probe"/> 据此如实呈现）。
/// </para>
/// <para>
/// 该记录每次调用都重新求值（resolver），因此热更新配置只影响后续调用，不影响在途请求。
/// </para>
/// </remarks>
/// <param name="Provider">provider/route 标识（如 <c>deepseek</c> 或虚拟路由 id）。</param>
/// <param name="Model">该 route 下的模型 id（如 <c>deepseek-chat</c>）。</param>
/// <param name="Temperature">可选采样温度。</param>
/// <param name="MaxOutputTokens">可选单次输出上限（请求未给上限时使用）。</param>
public sealed record NovelModelRoute(
    string Provider,
    string Model,
    float? Temperature = null,
    int? MaxOutputTokens = null)
{
    /// <summary>构造经校验的单次调用配置（<see cref="LlmCallConfig"/> 负责参数合法性）。</summary>
    /// <param name="maxOutputTokens">本次调用的输出上限；null 时退回路由缺省。</param>
    public LlmCallConfig ToCallConfig(int? maxOutputTokens = null)
        => new(
            Provider,
            Model,
            Temperature,
            maxOutputTokens: maxOutputTokens ?? MaxOutputTokens);

    /// <summary>解析 <c>route/model</c> 形式（首段为 provider）。</summary>
    public static NovelModelRoute? TryParse(string? routeAndModel, float? temperature = null)
    {
        if (string.IsNullOrWhiteSpace(routeAndModel))
        {
            return null;
        }

        var text = routeAndModel.Trim();
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        return slash <= 0 || slash == text.Length - 1
            ? null
            : new NovelModelRoute(text[..slash], text[(slash + 1)..], temperature);
    }
}

/// <summary>
/// 基于 <see cref="ILlmClient"/> 的生成模型适配（one-shot；无流式、无工具循环）。
/// 每次调用都从 resolver 取当次路由并构造 <see cref="LlmCallConfig"/> 校验，
/// 未配置路由即抛 <see cref="NovelProductionErrorCodes.LlmUnavailable"/>，不用固定文本冒充产出。
/// </summary>
public sealed class LlmNovelGenerationModel : INovelGenerationModel
{
    private readonly ILlmClient _client;
    private readonly Func<NovelModelRoute?> _routeResolver;

    /// <summary>构造适配器（resolver 逐调用求值）。</summary>
    /// <param name="client">组合内 LLM 客户端。</param>
    /// <param name="routeResolver">当次路由配置解析器（未配置返回 null）。</param>
    public LlmNovelGenerationModel(ILlmClient client, Func<NovelModelRoute?> routeResolver)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(routeResolver);
        _client = client;
        _routeResolver = routeResolver;
    }

    /// <inheritdoc />
    public async ValueTask<string> GenerateAsync(
        NovelGenerationRequest request, CancellationToken cancellation = default)
    {
        var route = _routeResolver()
            ?? throw new NovelException(
                NovelProductionErrorCodes.LlmUnavailable,
                "no novel model route configured (set the plugin's model route to provider/model)");
        var config = route.ToCallConfig(request.MaxOutputTokens);
        // 直接使用 LlmCallConfig 的官方约定：ModelId = 纯 model，
        // AdditionalProperties["longe:provider"] = route（正是 MultiProviderClient.ResolveRoute 读取的形状）。
        var options = config.CreateChatOptions([]);
        var response = await _client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, request.SystemPrompt),
            new ChatMessage(ChatRole.User, request.UserPrompt),
        ], options, cancellation).ConfigureAwait(false);
        return response.Text ?? string.Empty;
    }

    /// <summary>
    /// 探测可用性：客户端缺席 → <c>llm-client-absent</c>；有客户端但未配置路由 →
    /// <c>llm-route-not-configured</c>（发行默认 providers 为空的情形）。
    /// </summary>
    /// <param name="client">组合内客户端（可空）。</param>
    /// <param name="route">当次路由配置（可空）。</param>
    public static NovelModelStatus Probe(ILlmClient? client, NovelModelRoute? route)
    {
        if (client is null)
        {
            return NovelModelStatus.Unavailable("llm-client-absent");
        }

        if (route is null || string.IsNullOrWhiteSpace(route.Provider) ||
            string.IsNullOrWhiteSpace(route.Model))
        {
            return NovelModelStatus.Unavailable("llm-route-not-configured");
        }

        return NovelModelStatus.AvailableOn(route.Provider, route.Model);
    }
}
