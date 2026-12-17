using Cordis;
using Longe.Core;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.MetaphysicsProfiles;

public sealed class MetaphysicsProfilesPlugin : Plugin
{
    protected override void Apply(Context context)
    {
        var profiles = new MetaphysicsProfileStore(context.Get<TimeProvider>() ?? TimeProvider.System);
        context.Effect(profiles.DisposeAsync);
        context.Provide<IMetaphysicsProfiles>(profiles);
        context.On<ISession>(CoreEvents.SessionDisposed, session => profiles.Clear(session));
    }
}
