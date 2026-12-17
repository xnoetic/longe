using Cordis;

namespace LongePlugins.NovelReview;

/// <summary>
/// 可安装的 novel-review 插件入口：把宿主 provider（<see cref="Longe.Novel.Review.Local.NovelReviewPlugin"/>）
/// 作为子插件挂到当前 scope 上，回收随 scope 一起发生。
/// </summary>
/// <remarks>
/// 本包只负责装配点：连续性账本、审校与修订提案的真实实现都在
/// <c>Longe.Novel.Review.Local</c>（宿主 Default ALC 提供的 provider 程序集），
/// 因此包装层不持有任何业务状态，也不复制 provider 的配置语义（配置原样透传）。
/// </remarks>
public sealed class NovelReviewEntry : Plugin, IConfigurablePlugin
{
    private object? _config;

    /// <inheritdoc />
    public void AcceptConfig(object? config) => _config = config;

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        context.Plugin(new Longe.Novel.Review.Local.NovelReviewPlugin(), _config);
    }
}
