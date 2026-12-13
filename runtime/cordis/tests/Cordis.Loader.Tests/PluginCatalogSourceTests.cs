using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>#215：catalog 来源维度、外部条目冲突规则、诊断分组与并发注册。</summary>
public sealed class PluginCatalogSourceTests
{
    private static IPlugin NoOp() => Plugin.From(_ => { });

    [Fact]
    public void Builtin_registration_carries_builtin_source()
    {
        var catalog = new PluginCatalog();
        catalog.Register("core", NoOp);

        var entry = Assert.Single(catalog.Entries, e => e.Name == "core");
        Assert.Same(PluginCatalogSource.Builtin, entry.Source);
        Assert.False(entry.Source.IsExternal);
        Assert.Null(entry.Source.PackageId);
        Assert.Null(entry.Source.Version);
    }

    [Fact]
    public void RegisterExternal_carries_package_source()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0", NoOp);

        var entry = Assert.Single(catalog.Entries);
        Assert.True(entry.Source.IsExternal);
        Assert.Equal("dev.example.notify", entry.Source.PackageId);
        Assert.Equal("1.2.0", entry.Source.Version);
        Assert.Equal("dev.example.notify@1.2.0", entry.Source.ToString());
    }

    [Fact]
    public void External_shadowing_builtin_fails_and_names_the_builtin()
    {
        var catalog = new PluginCatalog();
        catalog.Register("compaction", NoOp);

        var failure = Assert.Throws<InvalidOperationException>(
            () => catalog.RegisterExternal("compaction", "dev.example.pkg", "0.1.0", NoOp));

        // 消息必须指名被遮蔽的内建 name。
        Assert.Contains("compaction", failure.Message, StringComparison.Ordinal);
        Assert.Contains("builtin", failure.Message, StringComparison.OrdinalIgnoreCase);
        // 遮蔽被拒绝：内建条目仍为唯一权威，未被外部替换。
        var entry = Assert.Single(catalog.Entries, e => e.Name == "compaction");
        Assert.False(entry.Source.IsExternal);
    }

    [Fact]
    public void Two_packages_claiming_the_same_name_fail_and_name_both_packages()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("shared.name", "dev.example.first", "1.0.0", NoOp);

        var failure = Assert.Throws<InvalidOperationException>(
            () => catalog.RegisterExternal("shared.name", "dev.example.second", "2.0.0", NoOp));

        // 消息必须同时指名两个 packageId@version。
        Assert.Contains("dev.example.first@1.0.0", failure.Message, StringComparison.Ordinal);
        Assert.Contains("dev.example.second@2.0.0", failure.Message, StringComparison.Ordinal);
        // 冲突被拒绝：first 保持权威。
        var entry = Assert.Single(catalog.Entries, e => e.Name == "shared.name");
        Assert.Equal("dev.example.first", entry.Source.PackageId);
        Assert.Equal("1.0.0", entry.Source.Version);
    }

    [Fact]
    public void Same_package_reregistration_upgrades_version_in_place()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0", NoOp);

        // 同 packageId 重注册（版本升级）允许，替换自身条目。
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.3.0", NoOp);

        var entry = Assert.Single(catalog.Entries, e => e.Name == "dev.example.notify.notify");
        Assert.Equal("dev.example.notify", entry.Source.PackageId);
        Assert.Equal("1.3.0", entry.Source.Version);
    }

    [Fact]
    public void Unknown_name_diagnostic_groups_builtin_and_external_by_package()
    {
        var catalog = new PluginCatalog();
        catalog.Register("core-a", NoOp);
        catalog.Register("core-b", NoOp);
        catalog.RegisterExternal("dev.pkg.one.tool", "dev.pkg.one", "1.0.0", NoOp);
        catalog.RegisterExternal("dev.pkg.one.other", "dev.pkg.one", "1.0.0", NoOp);
        catalog.RegisterExternal("dev.pkg.two.tool", "dev.pkg.two", "2.5.0", NoOp);

        var failure = Assert.Throws<ArgumentException>(
            () => catalog.Create("missing", null));

        // builtin 一组、external 名按 packageId@version 分组；builtin 组在前。
        var message = failure.Message;
        Assert.Contains("(builtin): core-a, core-b", message, StringComparison.Ordinal);
        Assert.Contains("dev.pkg.one@1.0.0: dev.pkg.one.other, dev.pkg.one.tool", message, StringComparison.Ordinal);
        Assert.Contains("dev.pkg.two@2.5.0: dev.pkg.two.tool", message, StringComparison.Ordinal);
        // builtin 组排在外部组之前。
        Assert.True(
            message.IndexOf("(builtin)", StringComparison.Ordinal)
                < message.IndexOf("dev.pkg.one@1.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public void Empty_catalog_unknown_name_diagnostic_reports_none_registered()
    {
        var catalog = new PluginCatalog();

        var failure = Assert.Throws<ArgumentException>(() => catalog.Create("missing", null));

        Assert.Contains("(none registered)", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_registration_of_distinct_names_is_safe()
    {
        var catalog = new PluginCatalog();
        const int perThread = 200;

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Task.Run(async () =>
        {
            await barrier.Task;
            for (var i = 0; i < perThread; i++)
            {
                catalog.RegisterExternal($"dev.pkg.a.tool{i}", "dev.pkg.a", "1.0.0", NoOp);
                _ = catalog.Entries;
            }
        });

        var second = Task.Run(async () =>
        {
            await barrier.Task;
            for (var i = 0; i < perThread; i++)
            {
                catalog.Register($"builtin-{i}", NoOp);
                _ = catalog.Names;
            }
        });

        barrier.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(perThread * 2, catalog.Entries.Count);
        Assert.Equal(perThread, catalog.Entries.Count(e => e.Source.IsExternal));
        Assert.Equal(perThread, catalog.Entries.Count(e => !e.Source.IsExternal));
    }
}

// ---- UnregisterExternal：热卸载路径的 fail-closed 守卫 ----

public sealed class PluginCatalogUnregisterExternalTests
{
    private static IPlugin NoOp() => Plugin.From(_ => { });

    [Fact]
    public void UnregisterExternal_removes_the_matching_entry()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0", NoOp);

        catalog.UnregisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0");

        Assert.DoesNotContain(catalog.Entries, e => e.Name == "dev.example.notify.notify");
    }

    [Fact]
    public void UnregisterExternal_missing_entry_is_an_idempotent_noop()
    {
        var catalog = new PluginCatalog();

        // 从未注册过：no-op，不抛。
        catalog.UnregisterExternal("dev.example.gone.tool", "dev.example.gone", "1.0.0");
        Assert.Empty(catalog.Entries);
    }

    [Fact]
    public void UnregisterExternal_builtin_entry_fails_closed()
    {
        var catalog = new PluginCatalog();
        catalog.Register("core", NoOp);

        var failure = Assert.Throws<InvalidOperationException>(
            () => catalog.UnregisterExternal("core", "dev.example.pkg", "0.1.0"));

        Assert.Contains("builtin", failure.Message, StringComparison.OrdinalIgnoreCase);
        // 内建条目未被删除。
        var entry = Assert.Single(catalog.Entries, e => e.Name == "core");
        Assert.False(entry.Source.IsExternal);
    }

    [Fact]
    public void UnregisterExternal_foreign_package_entry_fails_closed_and_keeps_the_owner()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("shared.name", "dev.example.owner", "1.0.0", NoOp);

        // 不同 packageId 试图注销他包条目：fail closed，消息指名权威包与请求方。
        var failure = Assert.Throws<InvalidOperationException>(
            () => catalog.UnregisterExternal("shared.name", "dev.example.intruder", "2.0.0"));

        Assert.Contains("dev.example.owner@1.0.0", failure.Message, StringComparison.Ordinal);
        Assert.Contains("dev.example.intruder", failure.Message, StringComparison.Ordinal);

        var entry = Assert.Single(catalog.Entries, e => e.Name == "shared.name");
        Assert.Equal("dev.example.owner", entry.Source.PackageId);
        Assert.Equal("1.0.0", entry.Source.Version);
    }

    [Fact]
    public void UnregisterExternal_superseded_version_is_a_noop()
    {
        var catalog = new PluginCatalog();
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0", NoOp);
        // 版本升级已在 catalog 内 in-place 替换；注销旧版本不得删除新版本条目。
        catalog.RegisterExternal("dev.example.notify.notify", "dev.example.notify", "1.3.0", NoOp);

        catalog.UnregisterExternal("dev.example.notify.notify", "dev.example.notify", "1.2.0");

        var entry = Assert.Single(catalog.Entries, e => e.Name == "dev.example.notify.notify");
        Assert.Equal("1.3.0", entry.Source.Version);
    }
}
