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
catch (HostError refused)
{
    // R-6, R-24. lg reports the same code and itemized detail as the management UI.
    Console.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { code = refused.Code, detail = refused.Detail },
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        }));
    return 4;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Local development operation failed: " + ex.GetType().Name);
    return 1;
}
