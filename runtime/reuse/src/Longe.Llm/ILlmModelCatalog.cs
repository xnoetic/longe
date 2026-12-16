namespace Longe.Llm;

/// <summary>
/// 模型容量目录的最小消费面：按 route/model 查上下文窗口。provider 目录
/// （<c>ILlmModelDirectory</c>）的宿主同时提供本面；core 运行时只依赖这个窄口，
/// 不反向引用 provider 实现包。
/// </summary>
public interface ILlmModelCatalog
{
    /// <summary>
    /// Returns the context window in tokens for one route/model pair, or
    /// <see langword="null"/> when the catalog does not know it（catalog-free
    /// gateway 或未知模型——调用方必须容忍缺失而不是编造）。
    /// </summary>
    long? ContextWindowOf(string route, string model);
}
