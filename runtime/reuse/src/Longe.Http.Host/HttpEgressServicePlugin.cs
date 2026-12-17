using Cordis;

namespace Longe.Http.Host;

/// <summary>Publishes one process-owned outbound HTTP factory to the composition graph.</summary>
public sealed class HttpEgressServicePlugin(
    IHttpEgressClientFactory factory,
    bool ownsFactory = false) : IPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<Type> Inject => [];

    /// <inheritdoc />
    public ValueTask ApplyAsync(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(factory);
        if (ownsFactory && factory is IDisposable disposable)
        {
            context.OnDispose(disposable.Dispose);
        }

        _ = context.Provide<IHttpEgressClientFactory>(factory);
        return ValueTask.CompletedTask;
    }
}
