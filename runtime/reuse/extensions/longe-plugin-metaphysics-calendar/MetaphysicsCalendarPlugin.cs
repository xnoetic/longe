using Cordis;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.MetaphysicsCalendar;

/// <summary>历法 provider 的生存期完全属于插件 scope，不保留出生资料缓存或后台任务。</summary>
public sealed class MetaphysicsCalendarPlugin : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var service = new CalendarService();
        context.Effect(service.Dispose);
        context.Provide<IMetaphysicsCalendar>(service);
    }
}
