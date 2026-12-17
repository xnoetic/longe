using Cordis;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.ZiweiChart;

public sealed class ZiweiChartPlugin : Plugin
{
    public override IReadOnlyList<Type> Inject { get; } = [typeof(IMetaphysicsCalendar)];

    protected override void Apply(Context context)
    {
        var service = new ZiweiChartService(context.Require<IMetaphysicsCalendar>());
        context.Effect(service.Dispose);
        context.Provide<IZiweiChartService>(service);
    }
}
