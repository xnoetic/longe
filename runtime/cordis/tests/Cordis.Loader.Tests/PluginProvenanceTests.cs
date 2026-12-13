namespace Cordis.Loader.Tests;

public sealed class PluginProvenanceTests
{
    private const string Yaml = "plugins: [{ id: provider, name: provider }]";

    [Fact]
    public async Task Catalog_replacement_never_relabels_an_existing_mount_or_frozen_candidate()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        var oldPackage = new PluginPackageIdentity("original", "1");
        var newPackage = new PluginPackageIdentity("replacement", "2");
        catalog.Register("provider", () => Plugin.From(_ => { }), oldPackage);
        var loader = new CompositionLoader(catalog);
        await using var mounted = await loader.LoadAsync(context, Yaml);
        var frozen = loader.Render(Yaml);
        var before = Assert.Single(mounted.SnapshotRows());
        catalog.Register("provider", () => Plugin.From(_ => { }), newPackage);
        Assert.Equal(oldPackage, Assert.Single(mounted.SnapshotRows()).Package);
        await mounted.ReplaceAsync(frozen);
        Assert.Same(before.Handle, Assert.Single(mounted.SnapshotRows()).Handle);
        await mounted.ReplaceAsync(loader.Render(Yaml));
        var after = Assert.Single(mounted.SnapshotRows());
        Assert.Equal(newPackage, after.Package);
        Assert.NotSame(before.Handle, after.Handle);
        Assert.Equal(oldPackage, before.Package);
    }

    [Fact]
    public async Task Loose_and_disabled_rows_do_not_claim_a_package()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("loose", () => Plugin.From(_ => { }));
        catalog.Register("known", () => Plugin.From(_ => { }), new("known", "1"));
        await using var mounted = await new CompositionLoader(catalog).LoadAsync(context,
            "plugins: [{ id: loose, name: loose }, { id: off, name: known, disabled: true }]");
        var rows = mounted.SnapshotRows();
        Assert.All(rows, row => Assert.Null(row.Package));
        Assert.NotNull(rows[0].Handle);
        Assert.Null(rows[1].Handle);
    }

    [Fact]
    public void Factory_re_registration_cannot_change_the_returned_candidate_package()
    {
        var catalog = new PluginCatalog();
        var oldPackage = new PluginPackageIdentity("original", "1");
        catalog.Register("provider", () =>
        {
            catalog.Register("provider", () => Plugin.From(_ => { }), new("replacement", "2"));
            return Plugin.From(_ => { });
        }, oldPackage);
        Assert.Equal(oldPackage, catalog.CreateWithProvenance("provider", null).Package);
        Assert.Equal("replacement", catalog.CreateWithProvenance("provider", null).Package!.Name);
    }
}
