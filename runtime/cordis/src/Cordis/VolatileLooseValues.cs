namespace Cordis;

/// <summary>
/// Marks a volatile config property's durable domain (upstream schemastery
/// <c>z.union(...).loose()</c>): a written scalar outside this set is normalized
/// to unset instead of failing validation — the host holds no default, so the
/// client applies its own. Stored values inside the set describe verbatim,
/// including legacy spellings listed here that are never offered as options.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class VolatileLooseValuesAttribute : Attribute
{
    /// <summary>Creates the attribute with the accepted durable values.</summary>
    public VolatileLooseValuesAttribute(params object?[] values) => Values = values;

    /// <summary>The accepted durable values for the annotated field.</summary>
    public object?[] Values { get; }
}
