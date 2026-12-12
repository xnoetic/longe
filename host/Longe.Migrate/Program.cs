using Longe.Core;

// Version 1 supports new directories only. Unknown existing schemas require an explicit future migration.
try
{
    var home = DevelopmentProfile.Home();
    if (args is ["init"])
    {
        DevelopmentProfile.Initialize(home, Registry.NewProfile(), Draft.Empty());
    }
    else if (args is ["archive", var suffix] && Guid.TryParseExact(suffix, "D", out _))
    {
        using var lease = DevelopmentProfile.Acquire(home);
        if (File.Exists(Path.Combine(home, DevelopmentProfile.Endpoint))) return 1;
        Directory.Move(home, home + ".archive-" + suffix);
    }
    else
    {
        Console.Error.WriteLine("Usage: Longe.Migrate init | archive <uuid>");
        return 2;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Unable to initialize or archive the local profile: " + ex.GetType().Name);
    return 1;
}
