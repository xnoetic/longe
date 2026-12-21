using Cordis;

namespace Longe.OfficeToPdf;

/// <summary>
/// 挂载 officeToPdf 能力（上游 <c>@deepseek-ai/dsh-office-to-pdf</c> 的 cordis
/// 插件入口）：向组合提供共享的 <see cref="OfficeToPdfProvider"/>，卸载时按
/// remoteLifetime → 队列 → 在飞 render → 转换器 的顺序收尾。
/// </summary>
public sealed class OfficeToPdfPlugin(
    OfficeToPdfOptions? options = null,
    OfficeToPdfProvider.ConverterFactory? converterFactory = null) : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var provider = new OfficeToPdfProvider(options ?? new OfficeToPdfOptions(), converterFactory);
        context.Provide(provider);
        context.Provide<IOfficeToPdf>(provider);
        context.Effect(provider.DisposeAsync);
    }
}
