namespace Cordis.Loader;

/// <summary>
/// Boot 发布的当前组合「未替换」文档源（K55/#772）：每次调用重新收集，
/// 文件层按 <see cref="CompositionPatchLayer.Source"/> 重读、<c>${ENV}</c>
/// 标记原样保留。消费方（如 <c>agentPresets/read</c>）借此下发声明原文，
/// 永不把绑定后的环境变量值泄露给浏览器。
/// </summary>
public interface ICompositionDocumentSource
{
    /// <summary>按当前组合源 + patch 层重新收集 rows。</summary>
    ValueTask<RowCollection> CollectAsync(CancellationToken cancellation = default);
}
