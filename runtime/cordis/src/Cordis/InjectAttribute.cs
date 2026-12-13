namespace Cordis;

/// <summary>
/// Declares service dependencies of a class-based plugin. Multiple attributes
/// are merged. Read by the <see cref="Plugin"/> base class.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class InjectAttribute : Attribute
{
    /// <summary>Declares the <paramref name="services"/> required by the plugin.</summary>
    public InjectAttribute(params Type[] services) => Services = services;

    /// <summary>The service keys the annotated plugin depends on.</summary>
    public Type[] Services { get; }
}
