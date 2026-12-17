using Cordis;
using Longe.Core;
using Longe.Meeting;
using Longe.Session.Projection;
using Longe.Plugin.Meeting;

namespace LongePlugins.Meeting;

/// <summary>
/// 会议模式的状态半边：登记 <c>meeting/*</c> 事件词汇（optional、不进 surface）并注册
/// clientVisible 的 <c>meeting</c> 投影（<see cref="MeetingProjectionFold"/>）。
/// 本插件不发事件、不注册工具；与 <see cref="MeetingToolsPlugin"/> 分条是因为它们
/// 生命周期可能不同（composition 可只要状态不要工具——例如只回放投影的宿主）。
/// </summary>
public sealed class MeetingStatePlugin : Plugin
{
    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } =
        [typeof(SessionEventCatalog), typeof(ISessionProjectionRegistry)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var catalog = context.Require<SessionEventCatalog>();
        var projections = context.Require<ISessionProjectionRegistry>();

        // RegisterScoped 与插件 scope 绑定：卸载即撤回词汇登记。
        foreach (var type in MeetingEvents.All)
        {
            var lease = catalog.RegisterScoped(type);
            context.Effect(lease.Dispose);
        }

        var registration = projections.Register(MeetingProjectionFold.CreateDefinition());
        context.Effect(registration.Dispose);
    }
}
