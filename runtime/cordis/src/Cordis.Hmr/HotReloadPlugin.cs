using Cordis;

namespace Cordis.Hmr;

/// <summary>Composition row that provides the shared host hot-reload queue.</summary>
/// <summary>Configuration for the HMR composition row.</summary>
public sealed class HotReloadConfig
{
    /// <summary>Module roots; an empty list means configuration-only watching.</summary>
    public List<string> Root { get; set; } = ["."];

    /// <summary>Debounce interval in milliseconds.</summary>
    public int Debounce { get; set; } = 100;
}

/// <summary>Composition row that provides the shared host hot-reload queue.</summary>
public sealed class HotReloadPlugin(HotReloadConfig? config = null) : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var coordinator = new HotReloadCoordinator(
            TimeSpan.FromMilliseconds(Math.Max(0, config?.Debounce ?? 100)));
        context.Provide<IHotReload>(coordinator);
        context.Effect(coordinator.DisposeAsync);
    }
}
