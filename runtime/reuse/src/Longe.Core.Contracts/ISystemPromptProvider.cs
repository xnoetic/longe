namespace Longe.Core;

/// <summary>Registers scoped prompt sections and assembles one model-request snapshot.</summary>
public interface ISystemPromptProvider
{
    /// <summary>Registers a section in one global or scoped layer.</summary>
    /// <param name="section">The immutable contribution definition.</param>
    /// <param name="scope">Owning visibility scope, or <see langword="null"/> for global.</param>
    /// <returns>An idempotent subscription that removes this exact registration.</returns>
    IDisposable Register(PromptSection section, AgentPipelineScope? scope = null);

    /// <summary>Registers a separately-scoped dynamic user-context provider.</summary>
    IDisposable RegisterContext(PromptContextProvider provider, AgentPipelineScope? scope = null);

    /// <summary>Registers a scope-filtered prompt assembly listener.</summary>
    /// <param name="scope">Visible Agent scope, or <see langword="null"/> for every assembly.</param>
    /// <param name="listener">Around listener that must invoke its continuation to delegate.</param>
    /// <param name="prepend">Whether to run before existing assembly listeners.</param>
    /// <returns>An idempotent subscription that removes this exact listener.</returns>
    IDisposable RegisterAssemblyListener(
        AgentPipelineScope? scope,
        PromptAssemblyListener listener,
        bool prepend = false);

    /// <summary>Resolves visible sections and runs the prompt assembly waterfall.</summary>
    /// <param name="context">Per-assembly scope, tools, catalog authority, invocation context, and cancellation.</param>
    /// <returns>A detached model-request prompt snapshot.</returns>
    ValueTask<PromptAssemblySnapshot> AssembleAsync(PromptAssemblyContext? context = null);

    /// <summary>Refreshes dynamic user context while preserving the assembled static prefix.</summary>
    ValueTask<PromptAssemblySnapshot> RefreshContextAsync(
        PromptAssemblySnapshot assembled,
        PromptAssemblyContext context);

    /// <summary>
    /// 查询中央 section 位次表（唯一权威）。表本身不公开导出；跨包调用方一律经本方法取值，
    /// 外部插件仍可向 <see cref="PromptSection"/> 传任意 int。
    /// </summary>
    /// <param name="name">具名段落。</param>
    /// <exception cref="ArgumentException">枚举未定义该名字（含反射构造的非法值）。</exception>
    int GetSectionOrder(PromptSectionOrder name);

    /// <summary>查询 runtime-context 位次表（persona 及其 runtime-context 段）。</summary>
    /// <param name="name">具名 runtime-context 槽位。</param>
    /// <exception cref="ArgumentException">枚举未定义该名字（含反射构造的非法值）。</exception>
    int GetContextOrder(PromptContextOrder name);
}
