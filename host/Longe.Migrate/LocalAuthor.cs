using Longe.Core;
using Longe.PluginArtifacts;

// S-9, R-24. The debug build's lg pack: the same local development key and the same decision as
// packing in the management UI, and only while developer mode is on. It never opens the mode.
internal static class LocalAuthor
{
    public static async Task PackAsync(string home, string directory, string destination)
    {
        if (OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(destination))
            throw new InvalidOperationException();
        var mode = DeveloperModeRecord.Read(home);
        // A-53. With the mode off there is no packing; the detail says why for lg.
        if (!mode.On) throw new HostError("DENIED",403,new { developerMode = false });
        var snapshot = await PluginArtifactArchive.ReadDirectoryAsync(directory);
        var hostFacts = new HostFacts(true,Admission.Registered,Admission.Registry)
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
