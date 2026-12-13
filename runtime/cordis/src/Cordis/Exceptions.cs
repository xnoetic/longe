namespace Cordis;

/// <summary>Thrown when a required service is not present in the registry.</summary>
public sealed class ServiceNotFoundException : InvalidOperationException
{
    /// <summary>Creates an error for the missing <paramref name="serviceType"/>.</summary>
    public ServiceNotFoundException(Type serviceType)
        : base($"Service '{serviceType.FullName}' is not registered in this context tree.")
        => ServiceType = serviceType;

    /// <summary>The service key that was required.</summary>
    public Type ServiceType { get; }
}

/// <summary>Thrown when a plugin's <see cref="IPlugin.ApplyAsync"/> faults.</summary>
public sealed class PluginApplyException : Exception
{
    /// <summary>Creates an apply error for <paramref name="plugin"/>.</summary>
    /// <param name="plugin">The plugin whose activation failed.</param>
    /// <param name="inner">The apply failure and any associated cleanup failure.</param>
    /// <param name="cleanupFailed">
    /// Whether reclaiming the failed activation also reported an error.
    /// </param>
    public PluginApplyException(IPlugin plugin, Exception inner, bool cleanupFailed = false)
        : base($"Plugin '{plugin.GetType().FullName}' failed to apply.", inner)
    {
        Plugin = plugin;
        CleanupFailed = cleanupFailed;
    }

    /// <summary>The plugin whose apply or rollback failed.</summary>
    public IPlugin Plugin { get; }

    /// <summary>Whether reclaiming the failed activation also reported an error.</summary>
    public bool CleanupFailed { get; }
}
