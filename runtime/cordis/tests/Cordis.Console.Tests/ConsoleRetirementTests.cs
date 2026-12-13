using System.Text;
using System.Text.Json;

namespace Cordis.Console.Tests;

public class ConsoleRetirementTests
{
    [Fact]
    public void Embedded_and_served_assets_match_the_exact_recorded_set()
    {
        var assembly = typeof(ConsoleClientAssets).Assembly;
        using var stream = assembly.GetManifestResourceStream("consoleclient/.manifest.json")!;
        using var manifest = JsonDocument.Parse(stream);
        var paths = manifest.RootElement.GetProperty("files").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Equal(paths.Select(path => "consoleclient/" + path).Append("consoleclient/.manifest.json").Order(StringComparer.Ordinal),
            assembly.GetManifestResourceNames().Where(name => name.StartsWith("consoleclient/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(paths, path => Assert.NotNull(ConsoleClientAssets.Read(path)));
        Assert.Null(ConsoleClientAssets.Read(".manifest.json"));
        Assert.Null(ConsoleClientAssets.Read("unrecorded.js"));
        Assert.Null(ConsoleClientAssets.Read("unrecorded.html"));
    }

    [Fact]
    public void Shared_console_embeds_new_platform_and_no_Longe_assemblies()
    {
        var assembly = typeof(ConsoleApi).Assembly;
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name => name.Name!.StartsWith("Longe.", StringComparison.Ordinal));
        Assert.DoesNotContain("Cordis.Console.index.html", assembly.GetManifestResourceNames());
        Assert.Contains("__LONGE_CLIENT_BOOT__", ConsoleClientAssets.Index());
        var module = Encoding.UTF8.GetString(ConsoleClientAssets.Read("console.js")!);
        Assert.Contains("ui-slots/ui-renderer/ui-primitives/ui-theme/locale", module);
        Assert.DoesNotContain("/api/rpc", module);
        Assert.DoesNotContain("/api/downlink", module);
    }
}
