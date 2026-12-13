using Cordis.Loader;

namespace Cordis.Console.Tests;

public class ConsolePortTests
{
    [Fact]
    public void Plugin_defaults_to_fixed_console_port()
    {
        Assert.Equal(8385, new ConsolePluginConfig().Port);
    }

    [Theory]
    [InlineData(null, 8385)]
    [InlineData("0", 0)]
    [InlineData("19085", 19085)]
    public async Task Console_composition_uses_fixed_default_or_explicit_override(
        string? configuredPort, int expectedPort)
    {
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        var loader = new CompositionLoader(catalog, name => name == "CORDIS_PORT" ? configuredPort : null);

        var file = Path.Combine(Path.GetTempPath(), $"cordis-port-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(file, """
                plugins:
                  - id: console
                    name: console
                    config:
                      host: "${CORDIS_HOST:-127.0.0.1}"
                      port: ${CORDIS_PORT:-8385}
                      rowId: console
                """);
            var composition = await loader.RenderFileAsync(file);

            var console = Assert.Single(composition, row => row.Id == "console");
            Assert.NotNull(console.ConfigYaml);
            Assert.Contains($"port: {expectedPort}", console.ConfigYaml.Split('\n'));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
