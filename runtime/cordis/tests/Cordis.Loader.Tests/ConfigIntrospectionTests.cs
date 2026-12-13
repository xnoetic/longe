using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json.Nodes;

namespace Cordis.Loader.Tests;

public sealed class ConfigIntrospectionTests
{
    [Fact]
    public void Copy_entry_uses_real_type_and_rejects_host_delegates()
    {
        var catalog = new PluginCatalog();
        var package = PluginPackageIdentity.FromAssembly(typeof(CopyPlugin).Assembly);
        catalog.Register<Options>("copy", value => new CopyPlugin(value), package);
        catalog.Register("delegate", () => Plugin.From(_ => { }), package);
        var entry = catalog.DescribeCopyEntryPoint("copy");
        Assert.NotNull(entry);
        Assert.Equal(typeof(CopyPlugin).FullName, entry.Value.Type);
        Assert.Equal(typeof(Options).FullName, entry.Value.ConfigType);
        Assert.Null(catalog.DescribeCopyEntryPoint("delegate"));
    }

    public sealed class CopyPlugin(Options options) : Plugin
    {
        protected override void Apply(Context context) { _ = options.Greeting; }
    }

    [Fact]
    public void Copy_entry_without_valid_defaults_is_explicitly_unsupported()
    {
        var catalog = new PluginCatalog();
        var invoked = false;
        catalog.Register<RequiredOptions>("required", _ =>
        {
            invoked = true;
            return Plugin.From(_ => { });
        }, PluginPackageIdentity.FromAssembly(typeof(CopyPlugin).Assembly));

        Assert.Null(catalog.DescribeCopyEntryPoint("required"));
        Assert.False(invoked);
    }

    public sealed class RequiredOptions
    {
        [System.ComponentModel.DataAnnotations.Required]
        public string? Cwd { get; set; }
    }

    [Fact]
    public void Exporting_schema_and_defaults_does_not_pin_collectible_config_assembly()
    {
        var reference = ExportAndUnload();
        for (var attempt = 0; attempt < 30 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(reference.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExportAndUnload()
    {
        var context = new AssemblyLoadContext("config-defaults", isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(ConfigIntrospectionTests).Assembly.Location);
        var type = assembly.GetType(typeof(Options).FullName!)!;
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("sample", "dev.test", "1.0.0", type, _ => Plugin.From(_ => { }, []));
        Assert.NotNull(catalog.ExportConfigSchema("sample"));
        Assert.Equal("hello", catalog.ExportConfigDefaults("sample")!["Greeting"]!.GetValue<string>());
        var reference = new WeakReference(context);
        context.Unload();
        return reference;
    }

    public sealed class Options
    {
        [System.ComponentModel.DefaultValue(Choice.First)]
        public Choice Selection { get; set; }
        public string Greeting { get; set; } = "hello";
    }

    public enum Choice { First, Second }

    public sealed class AllowedValuesConfig
    {
        [System.ComponentModel.DataAnnotations.AllowedValues(1, 2, 3)]
        public int IntChoice { get; set; }

        [System.ComponentModel.DataAnnotations.AllowedValues(true, false)]
        public bool BoolChoice { get; set; }

        [System.ComponentModel.DataAnnotations.AllowedValues("a", null)]
        public string? NullableStringChoice { get; set; }
    }

    public sealed class VolatileAndJsonElementConfig : System.ComponentModel.DataAnnotations.IValidatableObject
    {
        public VolatileRef<string?> OptionalName { get; set; } = null!;

        [System.ComponentModel.DataAnnotations.Required]
        public VolatileRef<int> RequiredCount { get; set; } = null!;

        public System.Text.Json.JsonElement Details { get; set; }

        public IEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> Validate(
            System.ComponentModel.DataAnnotations.ValidationContext validationContext)
        {
            if (OptionalName is null)
            {
                yield return new System.ComponentModel.DataAnnotations.ValidationResult(
                    "OptionalName volatile reference was not materialized.", [nameof(OptionalName)]);
            }
        }
    }

    public sealed class ThrowingConstructorPlugin : Plugin
    {
        public ThrowingConstructorPlugin()
        {
            throw new NotSupportedException("cannot construct default instance");
        }

        protected override void Apply(Context context) { }
    }

    [Fact]
    public void Allowed_values_projects_primitive_types_instead_of_strings()
    {
        var def = ConfigTypeProjector.Project(typeof(AllowedValuesConfig), "cfg");
        Assert.NotNull(def);

        var props = def.Definitions["cfg"]["properties"]!.AsObject();
        var intEnum = props["IntChoice"]!["anyOf"]![0]!["enum"]!.AsArray();
        Assert.Equal([1, 2, 3], intEnum.Select(x => x!.GetValue<int>()));

        var boolEnum = props["BoolChoice"]!["anyOf"]![0]!["enum"]!.AsArray();
        Assert.Equal([true, false], boolEnum.Select(x => x!.GetValue<bool>()));

        var strEnum = props["NullableStringChoice"]!["anyOf"]![0]!["enum"]!.AsArray();
        Assert.Equal(2, strEnum.Count);
        Assert.Equal("a", strEnum[0]!.GetValue<string>());
        Assert.Null(strEnum[1]);
    }

    public sealed class ConstrainedConfig
    {
        [System.ComponentModel.DataAnnotations.MinLength(3)]
        [System.ComponentModel.DataAnnotations.MaxLength(8)]
        public string Name { get; set; } = "abcd";

        [System.ComponentModel.DataAnnotations.MinLength(1)]
        [System.ComponentModel.DataAnnotations.MaxLength(4)]
        public List<string>? Tags { get; set; } = ["x"];

        [System.ComponentModel.DataAnnotations.AllowedValues("a", "b")]
        public string Mode { get; set; } = "a";

        [System.ComponentModel.DataAnnotations.Range(1, 10)]
        public int Level { get; set; } = 1;

        [System.ComponentModel.DataAnnotations.StringLength(5, MinimumLength = 2)]
        [System.ComponentModel.DataAnnotations.RegularExpression("^[a-z]+$")]
        public string Code { get; set; } = "ab";
    }

    [Fact]
    public void Workbench_schema_advertises_the_same_constraints_as_the_composition_projector()
    {
        var catalog = new PluginCatalog();
        catalog.Register<ConstrainedConfig>("constrained", _ => Plugin.From(_ => { }));
        var exported = catalog.ExportConfigSchema("constrained")!["properties"]!.AsObject();

        var projection = ConfigTypeProjector.Project(typeof(ConstrainedConfig), "cfg");
        Assert.NotNull(projection);
        var projected = projection.Definitions["cfg"]["properties"]!.AsObject();

        string[] keywords = ["minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems", "pattern", "enum"];
        foreach (var property in new[] { "Name", "Tags", "Mode", "Level", "Code" })
        {
            var projectedCore = projected[property]!["anyOf"] is JsonArray alternatives
                ? alternatives[0]!.AsObject()
                : projected[property]!.AsObject();
            var exportedNode = exported[property]!.AsObject();
            foreach (var keyword in keywords)
            {
                Assert.True(
                    JsonNode.DeepEquals(projectedCore[keyword], exportedNode[keyword]),
                    $"{property}.{keyword}: projector={projectedCore[keyword]?.ToJsonString()} workbench={exportedNode[keyword]?.ToJsonString()}");
            }
        }

        Assert.Equal(3, exported["Name"]!["minLength"]!.GetValue<int>());
        Assert.Equal(8, exported["Name"]!["maxLength"]!.GetValue<int>());
        Assert.Equal(1, exported["Tags"]!["minItems"]!.GetValue<int>());
        Assert.Equal(4, exported["Tags"]!["maxItems"]!.GetValue<int>());
        Assert.Null(exported["Tags"]!["minLength"]);
        Assert.Equal(["a", "b"], exported["Mode"]!["enum"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(1.0, exported["Level"]!["minimum"]!.GetValue<double>());
        Assert.Equal(10.0, exported["Level"]!["maximum"]!.GetValue<double>());
        Assert.Equal(2, exported["Code"]!["minLength"]!.GetValue<int>());
        Assert.Equal("^[a-z]+$", exported["Code"]!["pattern"]!.GetValue<string>());
    }

    [Fact]
    public void Validate_config_yaml_supports_volatile_and_jsonelement()
    {
        var catalog = new PluginCatalog();
        catalog.Register<VolatileAndJsonElementConfig>("v-plugin", _ => Plugin.From(_ => { }));

        // Volatile and JsonElement members should deserialize via their converters without throw and materialize
        var issues = catalog.ValidateConfigYaml("v-plugin", "optionalName: hello\nrequiredCount: 5\ndetails: { key: 123 }");
        Assert.Empty(issues);

        // When omitted, volatile references are materialized as non-null references
        // so [Required] on VolatileRef<int> and IValidatableObject check on OptionalName succeed
        var issues2 = catalog.ValidateConfigYaml("v-plugin", "details: 123");
        Assert.Empty(issues2);
    }

    [Fact]
    public void Describe_copy_entry_point_returns_null_when_plugin_ctor_throws_or_metadata_missing()
    {
        var catalog = new PluginCatalog();
        // Registering an external plugin whose factory uses Activator.CreateInstance throwing TargetInvocationException
        catalog.RegisterExternal(
            "throwing",
            "dev.test",
            "1.0.0",
            null,
            _ => (IPlugin)Activator.CreateInstance(typeof(ThrowingConstructorPlugin))!);
        Assert.Null(catalog.DescribeCopyEntryPoint("throwing"));

        // Registering a dynamic plugin without provenance metadata attributes
        catalog.RegisterExternal("no-meta", "dev.test", "1.0.0", null, _ => Plugin.From(_ => { }));
        Assert.Null(catalog.DescribeCopyEntryPoint("no-meta"));
    }

    [Fact]
    public void Collect_records_invalid_top_level_key_in_patch_layer_and_handles_complex_mapping_keys()
    {
        var loader = new CompositionLoader(new PluginCatalog());
        var collection = loader.Collect(
            """
            plugins:
              - id: first
                name: alpha
                config:
                  ? [a, b]
                  : complex-val
            """,
            [new CompositionPatchLayer("bad-patch.yaml", "plugins: []")]);

        var row = Assert.Single(collection.Rows);
        Assert.Equal("first", row.Id);
        Assert.NotNull(row.Config);
        Assert.Equal("complex-val", row.Config!["[\"a\",\"b\"]"]?.GetValue<string>());

        var error = Assert.Single(collection.Diagnostics, d => d.Level == "error");
        Assert.Contains("bad-patch.yaml", error.Message);
    }
}
