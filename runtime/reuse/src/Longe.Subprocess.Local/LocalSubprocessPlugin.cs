using Cordis;
using Longe.Http;
using Longe.Subprocess;

namespace Longe.Subprocess.Local;

/// <summary>Provides the local <see cref="ISubprocessRuntime"/>.</summary>
public sealed class LocalSubprocessPlugin : Plugin
{
    /// <inheritdoc />
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var runtime = new LocalSubprocessRuntime(
            (context.Get<IHttpEgressClientFactory>() ?? HttpEgressClientFactory.SharedDefault)
                .ChildEnvironment);
        context.Provide<ISubprocessRuntime>(runtime);
        context.Effect(runtime.DisposeAsync);
    }
}
