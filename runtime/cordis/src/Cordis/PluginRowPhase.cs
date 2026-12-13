namespace Cordis;

/// <summary>Direct lifecycle projection of one plugin row's root fiber.</summary>
public enum PluginRowPhase
{
    /// <summary>Mounted but waiting for injected dependencies.</summary>
    Pending,

    /// <summary>The current activation is applying.</summary>
    Loading,

    /// <summary>The current activation is published.</summary>
    Active,

    /// <summary>The current activation failed.</summary>
    Failed,

    /// <summary>The applied scope is being reclaimed.</summary>
    Unloading,

    /// <summary>The mount reached its terminal state.</summary>
    Disposed,
}
