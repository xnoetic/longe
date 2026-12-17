using Cordis;

namespace LongePlugins.NovelProduction;

/// <summary>
/// 可安装的小说生产插件入口：转发到本包引用的 provider 插件（Inject 依赖图、
/// 配置与 apply 全部由子插件持有，随入口作用域回收）。
/// </summary>
public sealed class NovelProductionEntry : IPlugin, IConfigurablePlugin
{
    private readonly Longe.Novel.Production.Local.NovelProductionPlugin _inner = new();

    /// <inheritdoc />
    public IReadOnlyList<Type> Inject => _inner.Inject;

    /// <inheritdoc />
    public void AcceptConfig(object? config) => _inner.AcceptConfig(config);

    /// <inheritdoc />
    public ValueTask ApplyAsync(Context context) => _inner.ApplyAsync(context);
}
