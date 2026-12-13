namespace Cordis;

/// <summary>
/// Marks a config property as carrying a secret value (upstream schemastery
/// <c>role('secret')</c>). The settings form projection lists the path in
/// <c>secrets[]</c> and strips the value from every wire-exposed view; writes
/// still reach the profile document untouched.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ConfigSecretAttribute : Attribute;
