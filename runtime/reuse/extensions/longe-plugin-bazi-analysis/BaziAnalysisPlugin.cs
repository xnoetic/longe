using Cordis;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.BaziAnalysis;

public sealed class BaziAnalysisPlugin : Plugin
{
    public override IReadOnlyList<Type> Inject { get; } = [typeof(IBaziChartService)];

    protected override void Apply(Context context)
    {
        var service = new BaziAnalysisService(context.Require<IBaziChartService>());
        var explanation = new ExplanationService(() => context.Get<IMetaphysicsExplanationProvider>());
        context.Effect(service.Dispose);
        context.Effect(explanation.Dispose);
        context.Provide<IBaziAnalysisService>(service);
        context.Provide<IMetaphysicsExplanationService>(explanation);
    }
}
