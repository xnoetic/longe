using Longe.Core;

// S-9. Only this explicit development command can create a local author key or sign a bundle.
try
{
    var home = DevelopmentProfile.Home();
    if (args is ["init"])
    {
        DevelopmentProfile.InitializeHost(home);
    }
    else if (args is ["pack", var directory, var destination])
    {
        await LocalAuthor.PackAsync(home,directory,destination);
    }
    else if (args is ["archive", var suffix] && Guid.TryParseExact(suffix, "D", out _))
    {
        using var lease = DevelopmentProfile.Acquire(home);
        if (File.Exists(Path.Combine(home, DevelopmentProfile.Endpoint))) return 1;
        Directory.Move(home, home + ".archive-" + suffix);
    }
    else
    {
        Console.Error.WriteLine("Usage: Longe.Migrate init | pack <directory> <file> | archive <uuid>");
        return 2;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Local development operation failed: " + ex.GetType().Name);
    return 1;
}
