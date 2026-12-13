using System.ComponentModel.DataAnnotations;
using Cordis;

namespace Cordis.Loader.Tests;

public sealed class StartupAuditTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("factory")]
    [InlineData("sync")]
    [InlineData("async")]
    [InlineData("schema")]
    public async Task Optional_failure_keeps_healthy_sibling_and_reports_original_error(string kind)
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        await using var mounted = await loader.LoadAsync(context, $"plugins: [{{id: broken, name: {kind}}}, {{id: healthy, name: healthy}}]");
        var warnings = new List<string>();
        await StartupAudit.AuditAsync(mounted, context, new HashSet<string>(), "test", warnings.Add);
        Assert.True(mounted.HandlesById["healthy"].IsActive);
        Assert.Contains("broken (" + kind + "):", Assert.Single(warnings));
        var failure = await Assert.ThrowsAsync<StartupException>(async () =>
            await StartupAudit.AuditAsync(mounted, context, new HashSet<string> { "broken" }, "test"));
        Assert.True(Assert.Single(failure.Entries).Required);
        Assert.IsType<AggregateException>(failure.InnerException);
    }

    [Fact]
    public async Task Missing_service_settles_and_required_consumer_rejects_startup()
    {
        await using var context = new Context();
        var catalog = Catalog();
        catalog.Register("consumer", () => Plugin.From(_ => { }, inject: [typeof(IMissing)]));
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: consumer, name: consumer}, {id: healthy, name: healthy}]").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<StartupException>(async () =>
            await StartupAudit.AuditAsync(mounted, context, new HashSet<string> { "consumer" }, "test"));
        Assert.Null(error.InnerException);
        Assert.Contains("IMissing", Assert.IsType<StartupEntryOutcome.Pending>(Assert.Single(error.Entries).Outcome).Missing);
        Assert.True(mounted.HandlesById["healthy"].IsActive);
    }

    [Fact]
    public async Task Absent_and_disabled_required_rows_do_not_fail_or_warn()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(Catalog(), _ => null, bestEffortStartup: true);
        await using var mounted = await loader.LoadAsync(context, "plugins: [{id: disabled, name: missing, disabled: true}]");
        var warnings = new List<string>();
        await StartupAudit.AuditAsync(mounted, context, new HashSet<string> { "absent", "disabled" }, "test", warnings.Add);
        Assert.Empty(warnings);
    }

    private interface IMissing;

    [Fact]
    public async Task Successful_replacement_releases_initial_mount_failure_metadata()
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        const string yaml = "plugins: [{id: broken, name: factory}]";
        await using var mounted = await loader.LoadAsync(context, yaml);
        Assert.Single(mounted.MountFailures);
        catalog.Register("factory", () => Plugin.From(_ => { }));
        await mounted.ReplaceAsync(new CompositionLoader(catalog).Render(yaml));
        Assert.True(mounted.HandlesById["broken"].IsActive);
        Assert.Empty(mounted.MountFailures);
    }

    [Fact]
    public async Task Unsupported_config_expression_is_a_failed_row_and_never_executes()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(Catalog(), _ => null, bestEffortStartup: true);
        await using var mounted = await loader.LoadAsync(context,
            "plugins: [{id: broken, name: schema, config: !!js 'throw new Error()'}, {id: healthy, name: healthy}]");
        var warnings = new List<string>();
        await StartupAudit.AuditAsync(mounted, context, new HashSet<string>(), "test", warnings.Add);
        Assert.Contains("broken", Assert.Single(warnings));
        Assert.True(mounted.HandlesById["healthy"].IsActive);
    }

    [Fact]
    public async Task Unsupported_disabled_expression_rejects_configuration_instead_of_disabling_row()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(Catalog(), _ => null, bestEffortStartup: true);
        await Assert.ThrowsAsync<CompositionException>(async () => await loader.LoadAsync(context,
            "plugins: [{id: broken, name: healthy, disabled: !!js 'throw new Error()'}]"));
        Assert.Empty(context.Registry.SnapshotRuntime().Fibers);
    }

    private sealed record Options
    {
        [Required] public string? Value { get; init; }
    }

    private static PluginCatalog Catalog()
    {
        var catalog = new PluginCatalog();
        catalog.Register("healthy", () => Plugin.From(_ => { }));
        catalog.Register("factory", () => throw new InvalidOperationException("factory boom"));
        catalog.Register("sync", () => Plugin.From((Action<Context>)(_ => throw new InvalidOperationException("sync boom"))));
        catalog.Register("async", () => Plugin.From(async _ => { await Task.Yield(); throw new InvalidOperationException("async boom"); }));
        catalog.Register<Options>("schema", _ => Plugin.From(_ => { }));
        return catalog;
    }
}
