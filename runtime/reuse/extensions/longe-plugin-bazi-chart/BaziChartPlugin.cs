using Cordis;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.BaziChart;

public sealed class BaziChartPlugin : Plugin
{
    public override IReadOnlyList<Type> Inject { get; } = [typeof(IMetaphysicsCalendar)];

    protected override void Apply(Context context)
    {
        var service = new BaziChartService(context.Require<IMetaphysicsCalendar>());
        context.Effect(service.Dispose);
        context.Provide<IBaziChartService>(service);
    }
}
