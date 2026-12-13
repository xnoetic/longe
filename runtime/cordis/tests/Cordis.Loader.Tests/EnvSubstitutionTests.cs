using Cordis.Loader;
using YamlDotNet.RepresentationModel;

namespace Cordis.Loader.Tests;

public class EnvSubstitutionTests
{
    private sealed class ValueOptions { public string Value { get; set; } = ""; }

    [Fact]
    public async Task Rendered_yaml_is_not_substituted_again_on_update()
    {
        // 回归（formal/lean/findings/loader-rendered-yaml-resubstitution.md）：权威 YAML 已是
        // 替换后的形式；修复前管理/reconcile 路径用 Render(current.Yaml, …) 对它再做一次替换，
        // 环境变量值里的 "${INNER}" 被二次展开——INNER 未设置时更新被拒，设置时值被静默改写。
        await using var context = new Cordis.Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", _ => Cordis.Plugin.From(_ => { }));
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PROMPT"] = "hi ${INNER}" };
        var loader = new CompositionLoader(catalog, name => env.GetValueOrDefault(name));
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: a, name: value, config: {value: '${PROMPT}'}}, {id: b, name: value}]");
        Assert.Contains("hi ${INNER}", mounted.Rows[0].ConfigYaml, StringComparison.Ordinal);

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.RenderFromRendered(current.Yaml,
                "patches: [{id: b, config: {value: '${PROMPT}'}}]"),
            mounted.Revision);
        Assert.Equal(CompositionUpdateOutcome.Completed, update.Outcome);
        Assert.Contains("hi ${INNER}", mounted.Rows[0].ConfigYaml, StringComparison.Ordinal);
        // 新 patch 层本身仍按作者输入替换一次。
        Assert.Contains("hi ${INNER}", mounted.Rows[1].ConfigYaml, StringComparison.Ordinal);

        // INNER 设置后 reconcile 也不得改写已渲染值。
        env["INNER"] = "leaked";
        await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, "patches: []", "longe", mounted.Revision);
        Assert.All(mounted.Rows, row => Assert.Contains("hi ${INNER}", row.ConfigYaml, StringComparison.Ordinal));
    }

    [Fact]
    public void Replaces_variables_and_fallbacks_in_nested_values()
    {
        Environment.SetEnvironmentVariable("LONGE_LOADER_SET", "wired");
        try
        {
            var root = (YamlMappingNode)Parse(@"
target: ${LONGE_LOADER_SET}
greeting: ${LONGE_LOADER_UNSET_1:-hello}
mixed: prefix-${LONGE_LOADER_SET}-suffix
nested:
  inner: ${LONGE_LOADER_UNSET_2:-deep}
");
            EnvSubstitution.Apply(root);

            Assert.Equal("wired", Scalar(root, "target"));
            Assert.Equal("hello", Scalar(root, "greeting"));
            Assert.Equal("prefix-wired-suffix", Scalar(root, "mixed"));
            var nested = (YamlMappingNode)root.Children[Key("nested")];
            Assert.Equal("deep", Scalar(nested, "inner"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_LOADER_SET", null);
        }
    }

    [Fact]
    public void Missing_variable_without_default_throws()
    {
        var root = (YamlMappingNode)Parse("a: ${LONGE_LOADER_UNSET_3}");

        var ex = Assert.Throws<CompositionException>(() => EnvSubstitution.Apply(root));
        Assert.Contains("LONGE_LOADER_UNSET_3", ex.Message);
    }

    [Fact]
    public void Shared_alias_nodes_are_substituted_once_and_remain_shared()
    {
        Environment.SetEnvironmentVariable("LONGE_LOADER_SHARED", "wired");
        try
        {
            var root = (YamlMappingNode)Parse("""
                defaults: &shared
                  value: ${LONGE_LOADER_SHARED}
                first: *shared
                second: *shared
                """);

            EnvSubstitution.Apply(root);

            var defaults = Assert.IsType<YamlMappingNode>(root.Children[Key("defaults")]);
            var first = Assert.IsType<YamlMappingNode>(root.Children[Key("first")]);
            var second = Assert.IsType<YamlMappingNode>(root.Children[Key("second")]);
            Assert.Same(defaults, first);
            Assert.Same(defaults, second);
            Assert.Equal("wired", Scalar(defaults, "value"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_LOADER_SHARED", null);
        }
    }

    [Fact]
    public void Value_alias_that_would_modify_a_mapping_key_is_rejected()
    {
        Environment.SetEnvironmentVariable("LONGE_LOADER_SHARED_KEY", "wired");
        try
        {
            var root = Assert.IsType<YamlMappingNode>(Parse("""
                ? &shared ${LONGE_LOADER_SHARED_KEY}
                : key-value
                copy: *shared
                """));
            var sharedKey = Assert.IsType<YamlScalarNode>(
                root.Children.Keys.Single(key => key is YamlScalarNode
                { Value: "${LONGE_LOADER_SHARED_KEY}" }));
            Assert.Same(sharedKey, root.Children[Key("copy")]);

            var failure = Assert.Throws<CompositionException>(() => EnvSubstitution.Apply(root));

            Assert.Contains("shared with a mapping key", failure.Message);
            Assert.Equal("${LONGE_LOADER_SHARED_KEY}", sharedKey.Value);
            Assert.True(root.Children.ContainsKey(sharedKey));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_LOADER_SHARED_KEY", null);
        }
    }

    [Theory]
    [InlineData("root: &cycle {self: *cycle}")]
    [InlineData("? &cycle\n  self: *cycle\n: value")]
    public void Cyclic_alias_graph_is_rejected(string yaml)
    {
        var root = Parse(yaml);

        var failure = Assert.Throws<CompositionException>(() => EnvSubstitution.Apply(root));

        Assert.Contains("cyclic YAML aliases", failure.Message);
    }

    [Fact]
    public void Preview_distinguishes_missing_fallback_from_empty_fallback()
    {
        var preview = EnvSubstitution.Preview("a: ${A}\nb: ${A:-}\n", _ => null);
        Assert.Equal(2, preview.Variables.Count);
        Assert.Equal("A", preview.Variables[0].Name);
        Assert.Null(preview.Variables[0].Fallback);
        Assert.Null(preview.Variables[0].Resolved);
        Assert.Equal("A", preview.Variables[1].Name);
        Assert.Equal("", preview.Variables[1].Fallback);
        Assert.Equal("", preview.Variables[1].Resolved);
    }

    private static YamlNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents[0].RootNode;
    }

    private static YamlScalarNode Key(string name) => new(name);

    private static string Scalar(YamlMappingNode map, string key)
    {
        var value = map.Children[Key(key)];
        return value is YamlScalarNode scalar ? scalar.Value! : value.ToString();
    }
}
