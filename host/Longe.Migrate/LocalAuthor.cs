using Longe.Core;
using Longe.PluginArtifacts;

// S-9, R-24. lg pack shares the debug profile’s signing key and admission checks.
internal static class LocalAuthor
{
    public static async Task PackAsync(string home, string directory, string destination)
    {
        if (OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(destination))
            throw new InvalidOperationException();
        DevelopmentProfile.ValidateMarker(home);
        var snapshot = await PluginArtifactArchive.ReadDirectoryAsync(directory);
        var hostFacts = HostFacts.Current with
        {
            LoopbackOrigins = AppNetworkLoopbackStore.Read(home)
        };
        var package = LocalKey.Pack(home,snapshot,hostFacts,owner:true);
        using var file = new FileStream(destination,new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        System.Text.Json.JsonSerializer.Serialize(file,package,DevelopmentProfile.Json);
        file.Flush(true);
    }
}
