using System.ComponentModel.DataAnnotations;
using Cordis;

namespace Cordis.Loader.Tests;

public class CompositionLoaderTests : IAsyncLifetime
{
    private sealed record EchoOptions
    {
        [Required(AllowEmptyStrings = false)]
        public string Greeting { get; init; } = "";

        [Range(1, 60)]
        public int Timeout { get; init; } = 30;
    }

    private sealed record BoolOptions
    {
        public bool Value { get; init; }
    }

    private sealed record IntOptions
    {
        public int Value { get; init; }
    }

    private sealed record DoubleOptions
    {
        public double Value { get; init; }
    }

    private interface IEcho
    {
        string Greeting { get; }
    }

    private sealed record Echo(string Greeting) : IEcho;

    private sealed class ThrowingConfigPlugin : IPlugin, IConfigurablePlugin
    {
        public void AcceptConfig(object? config) => throw new InvalidOperationException("config failed");

        public ValueTask ApplyAsync(Context context) => default;
    }

    private readonly Context _context = new();
    private readonly string _directory;
    private readonly PluginCatalog _catalog;
    private readonly CompositionLoader _loader;
    private readonly List<EchoOptions> _echoConfigs = [];
    private int _plainMounts;
    private int _plainDisposals;

    public CompositionLoaderTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "longe-loader-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        _catalog = new PluginCatalog();
        _catalog.Register<EchoOptions>("echo", options => Plugin.From<EchoOptions>((context, _) =>
        {
            _echoConfigs.Add(options);
            context.Provide<IEcho>(new Echo(options.Greeting));
        }));
        _catalog.Register("plain", () => Plugin.From(context =>
        {
            _plainMounts++;
            context.Effect(() => _plainDisposals++);
        }));
        _catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("apply failed")));
        _catalog.Register("failing-provider", () => Plugin.From(context =>
        {
            context.Provide<IEcho>(new Echo("temporary"));
            throw new InvalidOperationException("apply failed");
        }));
        _catalog.Register<EchoOptions>("failing-config", _ => new ThrowingConfigPlugin());
        _loader = new CompositionLoader(_catalog);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Mounts_rows_in_document_order_with_validated_config()
    {
        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - id: plain-main
                name: plain
              - id: echo-main
                name: echo
                config:
                  greeting: hi
                  timeout: 5
            """);

        Assert.Equal(2, mounted.Count);
        Assert.True(mounted.All(handle => handle.IsActive));
        Assert.Equal(["plain-main", "echo-main"], mounted.Rows.Select(row => row.Id));
        Assert.Single(_echoConfigs);
        Assert.Equal("hi", _echoConfigs[0].Greeting);
        Assert.Equal(5, _echoConfigs[0].Timeout);
        Assert.Equal(1, _plainMounts);
        Assert.Equal("hi", _context.Require<IEcho>().Greeting);
    }

    [Fact]
    public async Task Mounts_a_provider_after_its_pending_dependent()
    {
        _catalog.Register("dependent", () => Plugin.From(_ => { }, typeof(IEcho)));
        _catalog.Register("provider", () => Plugin.From(context =>
            context.Provide<IEcho>(new Echo("provided"))));

        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - {id: dependent, name: dependent}
              - {id: provider, name: provider}
            """);

        Assert.Equal(2, mounted.Count);
        Assert.All(mounted, handle => Assert.True(handle.IsActive));
    }

    [Fact]
    public async Task Waits_for_async_provider_to_finish_dependent_activation()
    {
        var dependentStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDependent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _catalog.Register("async-dependent", () => Plugin.From(
            (Func<Context, ValueTask>)(async _ =>
            {
                dependentStarted.SetResult();
                await releaseDependent.Task;
            }),
            typeof(IEcho)));
        _catalog.Register("async-provider", () => Plugin.From(
            (Func<Context, ValueTask>)(async context =>
            {
                await Task.Yield();
                context.Provide<IEcho>(new Echo("provided asynchronously"));
            })));

        var load = _loader.LoadAsync(_context, """
            plugins:
              - {id: dependent, name: async-dependent}
              - {id: provider, name: async-provider}
            """).AsTask();
        await dependentStarted.Task;

        Assert.False(load.IsCompleted);
        releaseDependent.SetResult();
        var mounted = await load;

        Assert.All(mounted, handle => Assert.True(handle.IsActive));
    }

    [Fact]
    public async Task Missing_config_uses_defaults_and_still_validates()
    {
        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadAsync(
                _context,
                "plugins: [{id: echo-main, name: echo}]").AsTask());
        Assert.Contains("Greeting", failure.Message);

        var mounted = await _loader.LoadAsync(
            _context,
            "plugins: [{id: plain-main, name: plain}]");
        Assert.Single(mounted);
        Assert.Equal(1, _plainMounts);
    }

    [Fact]
    public async Task Disabled_rows_remain_rendered_but_do_not_mount()
    {
        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - id: echo-main
                name: echo
                disabled: true
                config: {greeting: no}
              - {id: plain-main, name: plain}
            """);

        Assert.Single(mounted);
        Assert.Equal(2, mounted.Rows.Count);
        Assert.True(mounted.Rows[0].Disabled);
        Assert.Contains("id: echo-main", mounted.Composition.Yaml);
        Assert.Contains("disabled: true", mounted.Composition.Yaml);
        Assert.Empty(_echoConfigs);
        Assert.Equal(1, _plainMounts);
    }

    [Fact]
    public async Task Disabled_rows_defer_plugin_resolution_until_enabled()
    {
        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - id: future-plugin
                name: not-installed
                disabled: true
                config: {schema: not-yet-known}
            """);

        Assert.Empty(mounted);
        Assert.Single(mounted.Rows);
        Assert.Equal("not-installed", mounted.Rows[0].Name);

        var failure = Assert.Throws<CompositionException>(() => _loader.Render(
            "plugins: [{id: future-plugin, name: not-installed, disabled: false}]"));
        Assert.Contains("not-installed", failure.Message);
    }

    [Fact]
    public async Task Validation_failures_report_row_and_member_names()
    {
        var range = await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadAsync(
                _context,
                "plugins: [{id: echo-main, name: echo, config: {greeting: x, timeout: 0}}]")
                .AsTask());
        Assert.Contains("echo-main", range.Message);
        Assert.Contains("Timeout", range.Message);

        var required = await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadAsync(
                _context,
                "plugins: [{id: echo-main, name: echo, config: {timeout: 1}}]")
                .AsTask());
        Assert.Contains("Greeting", required.Message);
    }

    [Theory]
    [InlineData("disabled: null")]
    [InlineData("disabled: 'false'")]
    [InlineData("name: 1")]
    public void Invalid_entry_options_name_the_source_line_and_column(string field)
    {
        var yaml = $"plugins:\n  - id: a:b\n    {field}\n";
        var failure = Assert.Throws<CompositionException>(() => _loader.Render(yaml, Array.Empty<CompositionPatchLayer>(), source: "invalid.yaml"));
        Assert.Contains("invalid.yaml:3:", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Binary_like_id_is_a_string_and_colons_are_allowed()
    {
        var rows = _loader.Render("plugins: [{id: 0b101, name: plain}, {id: a:b, name: plain}]");
        Assert.Equal(["0b101", "a:b"], rows.Select(row => row.Id).ToArray());
    }

    [Fact]
    public async Task Structural_and_patch_errors_fail_before_any_mount()
    {
        var invalidDocuments = new[]
        {
            "plugins: [{id: plain-main, name: plain}, {id: plain-main, name: plain}]",
            "plugins: [{id: plain-main, name: plain}, {id: unknown, name: nope}]",
            "plugins: [{id: plain-main, name: plain}]\npatches: [{id: missing, disabled: true}]",
            "plugins: [{id: plain-main, name: plain}]\npatches: [{id: plain-main, name: echo, disabled: true}]",
            "plugins: [{id: plain-main, name: plain}]\npatches: [{id: later, disabled: true}, {insert: [{id: later, name: plain}]}]",
            "plugins: [{id: plain-main, name: plain, disabled: perhaps}]",
            "plugins: [{id: plain-main, name: plain, disabled: \"true\"}]",
            "plugins: [{id: 123, name: plain}]",
            "plugins: [{id: plain-main, name: true}]",
            "plugins: [{id: plain-main, name: plain, config: {}}]",
            "plugins: [{name: plain}]",
            "plugin: []",
            "plugins: [{id: plain-main, name: plain, typo: 1}]",
        };

        foreach (var yaml in invalidDocuments)
        {
            await Assert.ThrowsAsync<CompositionException>(
                () => _loader.LoadAsync(_context, yaml).AsTask());
        }

        Assert.Equal(0, _plainMounts);
        Assert.Equal(0, _plainDisposals);
    }

    [Fact]
    public void Structural_scalar_tags_are_type_checked()
    {
        var invalidDocuments = new[]
        {
            "plugins: [{id: tagged-id, name: plain, disabled: !!str false}]",
            "plugins: [{id: !!int tagged-id, name: plain}]",
            "plugins: [{id: tagged-id, name: !!bool plain}]",
            "plugins: [{id: tagged-id, name: plain}]\npatches: [{id: !!int tagged-id, disabled: true}]",
            "plugins: [{id: tagged-id, name: plain}]\npatches: [{id: tagged-id, disabled: !!str false}]",
            "!!int plugins: []",
        };

        foreach (var yaml in invalidDocuments)
        {
            Assert.Throws<CompositionException>(() => _loader.Render(yaml));
        }

        var rendered = _loader.Render(
            "plugins: [{id: !!str 123, name: !!str plain, disabled: !!bool false}]");

        Assert.Equal("123", rendered[0].Id);
        Assert.Equal("plain", rendered[0].Name);
        Assert.False(rendered[0].Disabled);
    }

    [Theory]
    [InlineData("plugins: []\n!!str plugins: []")]
    [InlineData("plugins: [{id: first, !!str id: second, name: plain}]")]
    [InlineData(
        "plugins: [{id: main, name: plain}]\n" +
        "patches: [{id: main, !!str id: other, disabled: true}]")]
    public void Semantically_duplicate_structural_keys_are_rejected(string yaml)
    {
        var failure = Assert.Throws<CompositionException>(() => _loader.Render(yaml));

        Assert.Contains("Duplicate key", failure.Message);
    }

    [Fact]
    public void Case_insensitive_duplicate_config_keys_are_rejected()
    {
        var failure = Assert.Throws<CompositionException>(() => _loader.Render("""
            plugins:
              - id: echo-main
                name: echo
                config:
                  greeting: first
                  Greeting: second
            """));

        Assert.Contains("duplicate key", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("echo-main", failure.Message);
    }

    [Fact]
    public async Task Apply_and_config_acceptance_failures_clean_all_mounted_rows()
    {
        await Assert.ThrowsAsync<CompositionException>(() => _loader.LoadAsync(_context, """
            plugins:
              - {id: echo-main, name: echo, config: {greeting: mounted}}
              - {id: failing-main, name: failing}
            """).AsTask());
        Assert.False(_context.Has<IEcho>());

        var failure = await Assert.ThrowsAsync<CompositionException>(() => _loader.LoadAsync(_context, """
            plugins:
              - {id: plain-main, name: plain}
              - {id: failing-main, name: failing-config, config: {greeting: valid}}
            """).AsTask());

        Assert.IsType<PluginApplyException>(failure.InnerException);
        Assert.Equal(1, _plainMounts);
        Assert.Equal(1, _plainDisposals);
    }

    [Fact]
    public async Task Failed_mount_cannot_replace_a_service_owned_by_another_scope()
    {
        var original = new Echo("original");
        _context.Provide<IEcho>(original);

        await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadAsync(
                _context,
                "plugins: [{id: failing-main, name: failing-provider}]").AsTask());

        Assert.Same(original, _context.Require<IEcho>());
    }

    [Fact]
    public async Task Environment_variables_resolve_before_config_validation()
    {
        Environment.SetEnvironmentVariable("LONGE_LOADER_GREETING", "env-hi");
        try
        {
            await _loader.LoadAsync(_context, """
                plugins:
                  - id: echo-main
                    name: echo
                    config:
                      greeting: ${LONGE_LOADER_GREETING}
                """);

            Assert.Equal("env-hi", _context.Require<IEcho>().Greeting);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_LOADER_GREETING", null);
        }
    }

    [Fact]
    public async Task Quoted_null_remains_a_string_in_plugin_config()
    {
        await _loader.LoadAsync(_context, """
            plugins:
              - {id: echo-main, name: echo, config: {greeting: "null"}}
            """);

        Assert.Equal("null", _context.Require<IEcho>().Greeting);
    }

    [Fact]
    public void Canonical_config_keeps_string_null_distinct_from_null()
    {
        var stringNull = _loader.Render("""
            plugins:
              - id: future
                name: unavailable
                disabled: true
                config: {value: "null"}
            """);
        var nullValue = _loader.Render("""
            plugins:
              - id: future
                name: unavailable
                disabled: true
                config: {value: null}
            """);

        Assert.NotEqual(stringNull[0].ConfigYaml, nullValue[0].ConfigYaml);
        Assert.Contains("\"null\"", stringNull[0].ConfigYaml);
        Assert.Contains("value: null", nullValue[0].ConfigYaml);
    }

    [Theory]
    [InlineData("bool", "yes")]
    [InlineData("bool", "OFF")]
    [InlineData("int", "1_000")]
    [InlineData("double", ".inf")]
    [InlineData("double", "-.INF")]
    [InlineData("double", ".nan")]
    public void Explicit_string_tags_preserve_typed_scalar_binding(
        string pluginName,
        string scalar)
    {
        var catalog = new PluginCatalog();
        catalog.Register<BoolOptions>("bool", _ => Plugin.From(_ => { }));
        catalog.Register<IntOptions>("int", _ => Plugin.From(_ => { }));
        catalog.Register<DoubleOptions>("double", _ => Plugin.From(_ => { }));
        var loader = new CompositionLoader(catalog);

        var untagged = loader.Render(
            $"plugins: [{{id: scalar, name: {pluginName}, config: {{value: {scalar}}}}}]");
        Assert.Single(untagged);

        Assert.Throws<CompositionException>(() => loader.Render(
            $"plugins: [{{id: scalar, name: {pluginName}, config: {{value: !!str {scalar}}}}}]"));
    }

    [Fact]
    public async Task Target_patch_replaces_complete_config_without_moving_the_row()
    {
        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - id: echo-main
                name: echo
                config: {greeting: base, timeout: 10}
              - {id: plain-main, name: plain}
            patches:
              - id: echo-main
                name: echo
                config: {greeting: replacement}
            """);

        Assert.Equal(["echo-main", "plain-main"], mounted.Rows.Select(row => row.Id));
        Assert.Equal("replacement", _echoConfigs[0].Greeting);
        Assert.Equal(30, _echoConfigs[0].Timeout);
        Assert.DoesNotContain("timeout", mounted.Rows[0].ConfigYaml);
    }

    [Fact]
    public async Task Target_patch_can_replace_provider_name_without_moving_the_row()
    {
        _catalog.Register("provider-a", () => Plugin.From(context =>
            context.Provide<IEcho>(new Echo("provider-a"))));
        _catalog.Register("provider-b", () => Plugin.From(context =>
            context.Provide<IEcho>(new Echo("provider-b"))));

        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - {id: provider, name: provider-a}
              - {id: tail, name: plain}
            patches:
              - {id: provider, name: provider-a, replaceName: provider-b}
            """);

        Assert.Equal(["provider", "tail"], mounted.Rows.Select(row => row.Id));
        Assert.Equal("provider-b", mounted.Rows[0].Name);
        Assert.Equal("provider-b", _context.Require<IEcho>().Greeting);
    }

    [Fact]
    public async Task Insert_appends_rows_and_later_patch_can_target_the_inserted_id()
    {
        var mounted = await _loader.LoadAsync(_context, """
            plugins:
              - {id: plain-main, name: plain}
            patches:
              - insert:
                  - {id: echo-extra, name: echo, config: {greeting: inserted, timeout: 8}}
              - {id: echo-extra, name: echo, config: {greeting: patched}}
            """);

        Assert.Equal(["plain-main", "echo-extra"], mounted.Rows.Select(row => row.Id));
        Assert.Equal("patched", _context.Require<IEcho>().Greeting);
        Assert.Equal(30, _echoConfigs[0].Timeout);
    }

    [Fact]
    public async Task Includes_expand_depth_first_before_local_and_caller_layers()
    {
        WriteFile("base.yaml", """
            plugins:
              - {id: echo-main, name: echo, config: {greeting: base, timeout: 1}}
            patches:
              - {id: echo-main, config: {greeting: base-patched, timeout: 2}}
            """);
        WriteFile("middle.yaml", """
            include: [./base.yaml]
            plugins:
              - {id: plain-middle, name: plain}
            patches:
              - {id: echo-main, config: {greeting: middle, timeout: 3}}
            """);
        var top = WriteFile("top.yaml", """
            include: [./middle.yaml]
            plugins:
              - {id: plain-top, name: plain}
            patches:
              - {id: echo-main, config: {greeting: top}}
            """);

        var callerLayers = new[]
        {
            "patches: [{id: plain-middle, disabled: true}]",
            """
            - insert:
                - {id: plain-extra, name: plain, disabled: true}
            """,
        };
        var rendered = await _loader.RenderFileAsync(top, callerLayers);

        Assert.Equal(
            ["echo-main", "plain-middle", "plain-top", "plain-extra"],
            rendered.Select(row => row.Id));
        Assert.DoesNotContain("timeout", rendered[0].ConfigYaml);
        Assert.True(rendered[1].Disabled);
        Assert.False(rendered[2].Disabled);
        Assert.True(rendered[3].Disabled);

        var mounted = await _loader.LoadFileAsync(_context, top, callerLayers);
        Assert.Equal(2, mounted.Count);
        Assert.Equal("top", _context.Require<IEcho>().Greeting);
        Assert.Equal(30, _echoConfigs[0].Timeout);
    }

    [Fact]
    public async Task Source_aware_caller_patch_layers_keep_argument_order_and_real_diagnostics()
    {
        _catalog.Register("provider-a", () => Plugin.From(_ => { }));
        _catalog.Register("provider-b", () => Plugin.From(_ => { }));
        var composition = WriteFile(
            "source-aware.yaml",
            "plugins: [{id: provider, name: provider-a}]");
        var firstPath = Path.Combine(_directory, "first.patch.yaml");
        var secondPath = Path.Combine(_directory, "second.patch.yaml");
        var layers = new[]
        {
            new CompositionPatchLayer(
                firstPath,
                "patches: [{id: provider, name: provider-a, replaceName: provider-b}]"),
            new CompositionPatchLayer(
                secondPath,
                "patches: [{id: provider, name: provider-b, disabled: true}]"),
        };

        var rendered = await _loader.RenderFileAsync(composition, layers);

        var row = Assert.Single(rendered);
        Assert.Equal("provider-b", row.Name);
        Assert.True(row.Disabled);
        Assert.Equal(secondPath, row.Source);

        var malformedPath = Path.Combine(_directory, "malformed.patch.yaml");
        var malformed = await Assert.ThrowsAsync<CompositionException>(() => _loader.RenderFileAsync(
            composition,
            [new CompositionPatchLayer(malformedPath, "patches: [")]).AsTask());
        Assert.Contains(malformedPath, malformed.Message);

        foreach (var (name, yaml) in new[]
                 {
                     ("plugins.patch.yaml", "plugins: [{id: extra, name: plain}]"),
                     ("include.patch.yaml", "include: [./other.yaml]"),
                 })
        {
            var source = Path.Combine(_directory, name);
            var failure = await Assert.ThrowsAsync<CompositionException>(() => _loader.RenderFileAsync(
                composition,
                [new CompositionPatchLayer(source, yaml)]).AsTask());
            Assert.Contains(source, failure.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_compositions_and_includes_reject_invalid_utf8_before_mount(
        bool invalidInclude)
    {
        var invalidPath = Path.Combine(
            _directory,
            invalidInclude ? "invalid-include.yaml" : "invalid-root.yaml");
        var validPrefix = System.Text.Encoding.UTF8.GetBytes(
            "plugins: [{id: plain, name: plain}]\n# invalid: ");
        await File.WriteAllBytesAsync(invalidPath, [.. validPrefix, 0xc3, 0x28]);
        var composition = invalidInclude
            ? WriteFile("strict-root.yaml", "include: [./invalid-include.yaml]")
            : invalidPath;
        MountedComposition? unexpected = null;
        Exception? failure = null;
        try
        {
            unexpected = await _loader.LoadFileAsync(_context, composition);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (unexpected is not null)
            {
                await unexpected.DisposeAsync();
            }
        }

        Assert.NotNull(failure);
        Assert.Contains(Path.GetFullPath(invalidPath), failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, _plainMounts);
        using var exclusive = File.Open(
            invalidPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_compositions_and_includes_reject_utf16_bom_before_mount(
        bool invalidInclude)
    {
        var invalidPath = Path.Combine(
            _directory,
            invalidInclude ? "utf16-include.yaml" : "utf16-root.yaml");
        await File.WriteAllTextAsync(
            invalidPath,
            "plugins: [{id: plain, name: plain}]",
            System.Text.Encoding.Unicode);
        var composition = invalidInclude
            ? WriteFile("utf16-composition.yaml", "include: [./utf16-include.yaml]")
            : invalidPath;
        MountedComposition? unexpected = null;
        Exception? failure = null;
        try
        {
            unexpected = await _loader.LoadFileAsync(_context, composition);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (unexpected is not null)
            {
                await unexpected.DisposeAsync();
            }
        }

        Assert.NotNull(failure);
        Assert.Contains(Path.GetFullPath(invalidPath), failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, _plainMounts);
    }

    [Fact]
    public async Task Include_cycles_missing_files_and_inline_includes_are_errors()
    {
        var self = WriteFile("self.yaml", "include: [./self.yaml]");
        await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadFileAsync(_context, self).AsTask());

        var missing = WriteFile("missing.yaml", "include: [./does-not-exist.yaml]");
        await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadFileAsync(_context, missing).AsTask());

        await Assert.ThrowsAsync<CompositionException>(
            () => _loader.LoadAsync(_context, "include: [./whatever.yaml]").AsTask());
    }

    [Fact]
    public void Render_is_deterministic_and_uses_a_stable_normal_form()
    {
        const string yaml = """
            plugins:
              - id: echo-main
                name: echo
                disabled: true
                config:
                  greeting: hi
                  timeout: 4
              - {id: plain-main, name: plain}
            """;

        var first = _loader.Render(yaml);
        var second = _loader.Render(yaml);

        Assert.Equal(first.Yaml, second.Yaml);
        Assert.Equal("""
            plugins:
            - id: echo-main
              name: echo
              disabled: true
              config:
                greeting: hi
                timeout: 4
            - id: plain-main
              name: plain

            """.ReplaceLineEndings("\n"), first.Yaml);
    }

    [Fact]
    public void Patch_targeting_missing_plugin_row_is_skipped_with_warning()
    {
        var warnings = new List<string>();
        var loaderWithWarn = new CompositionLoader(_catalog, _ => null, warn: msg => warnings.Add(msg));
        const string compositionYaml = """
            plugins:
              - id: plain-main
                name: plain
            """;
        const string patchYaml = """
            patches:
              - id: plugin-missing-pkg-main
                disabled: true
            """;

        var rendered = loaderWithWarn.Render(compositionYaml, patchYaml);
        Assert.Single(rendered);
        Assert.Equal("plain-main", rendered[0].Id);
        Assert.Single(warnings);
        Assert.Contains("plugin-missing-pkg-main", warnings[0]);
    }

    [Fact]
    public void Patch_targeting_missing_builtin_row_still_fails()
    {
        const string compositionYaml = """
            plugins:
              - id: plain-main
                name: plain
            """;
        const string patchYaml = """
            patches:
              - id: non-existent-builtin
                disabled: true
            """;

        var ex = Assert.Throws<CompositionException>(() => _loader.Render(compositionYaml, patchYaml));
        Assert.Contains("non-existent-builtin", ex.Message);
    }
}
