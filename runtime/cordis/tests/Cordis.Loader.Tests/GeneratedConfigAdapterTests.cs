using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Cordis.Loader.Tests;

// #239 (M12 P4). Verifies that Cordis.Loader.Generator emits compile-time reflection-free
// IConfigAdapter implementations for both PluginCatalog.Register<TConfig> auto-discovery
// (e.g. ConfigBindingTests.Options) and explicit [CordisConfig] attributes, handling binding,
// [YamlMember] aliases, unknown-property rejection, volatile materialization, DataAnnotations
// validation, defaults and schema export solely via YamlDotNet.RepresentationModel.
public sealed class GeneratedConfigAdapterTests
{
    [CordisConfig]
    public sealed class GeneratedNamedOptions
    {
        [YamlMember(Alias = "yaml-name")]
        public int Count { get; set; }

        [Range(0, 10)]
        public VolatileRef<int> Live { get; set; } = VolatileRef<int>.Create(0);

        public JsonElement Extra { get; set; }
    }

    [Fact]
    public void Registered_and_annotated_config_types_have_compile_time_generated_adapters()
    {
        // Auto-discovered via catalog.Register<ConfigBindingTests.Options>(...)
        Assert.True(ConfigAdapterRegistry.TryGet(typeof(ConfigBindingTests.Options), out var optionsAdapter));
        Assert.NotNull(optionsAdapter);
        // Explicitly annotated via [CordisConfig]
        Assert.True(ConfigAdapterRegistry.TryGet(typeof(GeneratedNamedOptions), out var namedAdapter));
        Assert.NotNull(namedAdapter);

        // JSON binding + [YamlMember] alias + unknown property rejection
        using var json = JsonDocument.Parse("""{"yaml-name":"42","live":5,"extra":{"ok":true}}""");
        var named = Assert.IsType<GeneratedNamedOptions>(namedAdapter.BindJson(json.RootElement));
        Assert.Equal(42, named.Count);
        Assert.Equal(5, named.Live.Get());
        Assert.True(named.Extra.GetProperty("ok").GetBoolean());

        using var bad = JsonDocument.Parse("""{"count":42}""");
        Assert.Throws<YamlException>(() => namedAdapter.BindJson(bad.RootElement));

        // YAML binding via YamlDotNet.RepresentationModel only
        var fromYaml = Assert.IsType<ConfigBindingTests.Options>(optionsAdapter.BindYaml("""
            text: hello
            whole: 18446744073709551615
            amount: 12.5
            floating: 1.25
            nested:
              count: 3
            live: 7
            """));
        Assert.Equal("hello", fromYaml.Text);
        Assert.Equal(ulong.MaxValue, fromYaml.Whole);
        Assert.Equal(12.5m, fromYaml.Amount);
        Assert.Equal(3, fromYaml.Nested.Count);
        Assert.Equal(7, fromYaml.Live.Get());

        // Volatile materialization & DataAnnotations validation without ValidationContext reflection
        optionsAdapter.MaterializeVolatile(fromYaml);
        Assert.NotNull(fromYaml.Missing);
        Assert.Null(fromYaml.Missing.Get());
        var validResults = new List<ValidationResult>();
        Assert.True(optionsAdapter.Validate(fromYaml, validResults));

        fromYaml.Live = VolatileRef<int>.Create(-1);
        var invalidResults = new List<ValidationResult>();
        Assert.False(optionsAdapter.Validate(fromYaml, invalidResults));
        Assert.Single(invalidResults);

        // Schema & defaults export
        Assert.NotNull(optionsAdapter.ExportDefaults());
        var schema = optionsAdapter.ExportSchema();
        Assert.Equal("object", schema["type"]?.GetValue<string>());
    }
}
