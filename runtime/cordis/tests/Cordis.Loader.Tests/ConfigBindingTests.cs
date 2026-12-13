using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Cordis.Loader.Tests;

[CollectionDefinition("Config binding unload", DisableParallelization = true)]
public sealed class ConfigBindingUnloadCollection;

[Collection("Config binding unload")]
public sealed class ConfigBindingTests
{
    private const string Payload = """
        {"text":"a\/b\u4e2d\ud83d\ude00\n\t\"\\","whole":18446744073709551615,
         "amount":1234567890.1234567890123456789,"floating":1.25e-100,"optional":null,
         "nested":{"count":7},"live":5,"details":{"big":18446744073709551615,
         "precise":1234567890.1234567890123456789,"exponent":1.25e100,"nil":null,"literal":"null"}}
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Creating_with_json_does_not_pin_collectible_config_assembly(int iteration)
    {
        // 保持与旧实现等价的 options 存活，避免 STJ 惰性淘汰造成修复前偶发误通过。
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        _ = JsonSerializer.Deserialize<int>("1", options);
        var reference = CreateAndUnload(iteration);
        for (var attempt = 0; attempt < 30 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(reference.IsAlive);
        GC.KeepAlive(options);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndUnload(int iteration)
    {
        var context = new AssemblyLoadContext($"config-binding-{iteration}", isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(ConfigBindingTests).Assembly.Location);
        var type = assembly.GetType(typeof(Options).FullName!)!;
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("sample", "dev.test", "1.0.0", type, value =>
        {
            Assert.Equal("a/b中😀\n\t\"\\", type.GetProperty(nameof(Options.Text))!.GetValue(value));
            Assert.Equal(5, ((IVolatile)type.GetProperty(nameof(Options.Live))!.GetValue(value)!).Get());
            return Plugin.From(_ => { });
        });
        using var json = JsonDocument.Parse(Payload);
        Assert.NotNull(catalog.CreateWithProvenance("sample", json.RootElement).Plugin);
        var reference = new WeakReference(context);
        context.Unload();
        return reference;
    }

    [Fact]
    public async Task Json_escapes_numbers_null_nested_and_volatile_match_composition_binding()
    {
        var instances = new List<Options>();
        var catalog = new PluginCatalog();
        catalog.Register<Options>("sample", value =>
        {
            instances.Add(value);
            return Plugin.From(_ => { });
        });
        using var json = JsonDocument.Parse(Payload);
        catalog.CreateWithProvenance("sample", json.RootElement);
        await using var context = new Context();
        await using var mounted = await new CompositionLoader(catalog).LoadAsync(context,
            """
            plugins:
              - id: sample
                name: sample
                config:
                  text: "a/b中😀\n\t\"\\"
                  whole: 18446744073709551615
                  amount: 1234567890.1234567890123456789
                  floating: 1.25e-100
                  optional: null
                  nested: { count: 7 }
                  live: 5
                  details: { big: 18446744073709551615, precise: 1234567890.1234567890123456789, exponent: 1.25e100, nil: null, literal: "null" }
            """);
        Assert.Equal(2, instances.Count);
        foreach (var value in instances)
        {
            Assert.Equal(json.RootElement.GetProperty("text").GetString(), value.Text);
            Assert.Equal(ulong.MaxValue, value.Whole);
            Assert.Equal(1234567890.1234567890123456789m, value.Amount);
            Assert.Equal(1.25e-100, value.Floating);
            Assert.Null(value.Optional);
            Assert.Equal(7, value.Nested.Count);
            Assert.Equal(5, value.Live.Get());
            Assert.NotNull(value.Missing);
            Assert.Null(value.Missing.Get());
            Assert.True(JsonElement.DeepEquals(json.RootElement.GetProperty("details"), value.Details));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Json_uses_yaml_names_converters_and_scalar_rules_for_every_assembly(bool collectible)
    {
        var context = collectible ? new AssemblyLoadContext("binding-semantics", true) : null;
        try
        {
            var type = context is null ? typeof(NamedOptions)
                : context.LoadFromAssemblyPath(typeof(ConfigBindingTests).Assembly.Location)
                    .GetType(typeof(NamedOptions).FullName!)!;
            using var valid = JsonDocument.Parse("""{"yaml-name":"12","converted":13}""");
            var value = ConfigBinder.Bind(valid.RootElement, type);
            Assert.Equal(12, type.GetProperty(nameof(NamedOptions.Count))!.GetValue(value));
            Assert.Equal(13, type.GetProperty(nameof(NamedOptions.Converted))!.GetValue(value));
            using var unknown = JsonDocument.Parse("""{"json-name":12}""");
            Assert.Throws<YamlException>(() => ConfigBinder.Bind(unknown.RootElement, type));
        }
        finally { context?.Unload(); }
    }

    [Fact]
    public void Catalog_keeps_defaults_null_rejection_and_validation_before_factory()
    {
        var calls = 0;
        var catalog = new PluginCatalog();
        catalog.Register<Options>("sample", _ => { calls++; return Plugin.From(_ => { }); });
        catalog.CreateWithProvenance("sample", null);
        using var nil = JsonDocument.Parse("null");
        Assert.Throws<ArgumentException>(() => catalog.CreateWithProvenance("sample", nil.RootElement));
        using var invalid = JsonDocument.Parse("""{"live":-1}""");
        Assert.Throws<ValidationException>(() => catalog.CreateWithProvenance("sample", invalid.RootElement));
        Assert.Single(catalog.ValidateConfigYaml("sample", "live: -1"));
        Assert.Equal(1, calls);
    }

    public sealed class Options
    {
        public string Text { get; set; } = "";
        public ulong Whole { get; set; }
        public decimal Amount { get; set; }
        public double Floating { get; set; }
        public string? Optional { get; set; }
        public NestedOptions Nested { get; set; } = new();
        [Range(0, 10)] public VolatileRef<int> Live { get; set; } = VolatileRef<int>.Create(0);
        public VolatileRef<string?> Missing { get; set; } = null!;
        public JsonElement Details { get; set; }
    }

    public sealed class NestedOptions
    {
        public int Count { get; set; }
    }

    public sealed class NamedOptions
    {
        [JsonPropertyName("json-name")]
        [YamlMember(Alias = "yaml-name")]
        public int Count { get; set; }
        [JsonConverter(typeof(RejectingConverter))]
        public int Converted { get; set; }
    }

    public sealed class RejectingConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new InvalidOperationException("STJ converter must not participate in config binding.");
        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }
}
