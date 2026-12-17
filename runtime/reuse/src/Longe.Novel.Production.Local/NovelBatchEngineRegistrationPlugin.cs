using Cordis;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Context;
using Longe.Novel.Review;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 批次引擎当前是否已在 durable 注册表中登记（由 <see cref="NovelBatchEngineRegistrationPlugin"/>
/// 的子 scope 提供；registry 缺席/换代时随 scope 回收，服务可据此拒绝创建 orphan 任务）。
/// </summary>
/// <param name="Kind">已登记的任务类别。</param>
/// <param name="Version">已登记的定义版本。</param>
public sealed record NovelBatchEngineAvailability(string Kind, int Version);

/// <summary>
/// 把 <c>novel.production.batch</c> 定义登记到当前的 <see cref="IDurableTaskRegistry"/>。
/// </summary>
/// <remarks>
/// 这是一个<b>独立子插件</b>（optional 挂载），Inject = <see cref="INovelStore"/> +
/// <see cref="IDurableTaskRegistry"/>：registry 晚到或换代时由 Cordis 激活图重新挂载并重新登记，
/// registry 消失时本 scope 回收并撤销登记（注册即回收）。因此生产插件本身不缓存任何
/// runtime/registry 实例，也不会在 engine 未登记时创建任务。
/// </remarks>
internal sealed class NovelBatchEngineRegistrationPlugin(
    Func<Cordis.Context, NovelBatchEngine> engineFactory) : IPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<Type> Inject { get; } = [typeof(INovelStore), typeof(IDurableTaskRegistry)];

    /// <inheritdoc />
    public async ValueTask ApplyAsync(Cordis.Context context)
    {
        var registry = context.Require<IDurableTaskRegistry>();
        var engine = engineFactory(context);
        var registration = await registry.RegisterAsync(context, engine).ConfigureAwait(false);
        // 注册句柄挂到本 scope：registry 消失/换代时 scope 回收 → 撤销登记。
        context.Effect(() => registration.DisposeAsync());
        var availability = context.Provide(new NovelBatchEngineAvailability(engine.Kind, engine.Version));
        context.Effect(() => availability.DisposeAsync());
    }
}
