using Cordis.Hmr;
using Cordis.Scripting;

namespace Cordis.Console.Tests;

/// <summary>
/// #194：<c>cordis/hmr-reload</c> 的 <see cref="HotReloadFact"/> 经 ledger mount
/// 聚合成 <c>hmr</c> 事实——kebab-case outcome、artifact generation 与投影失败
/// 消息进 ring，SSE 回放与 state 快照共用同一份。
/// </summary>
public sealed class ConsoleLedgerMountHmrTests
{
    private static DynamicPackageRegistry Packages()
        // 本测试不定义动态包；mount 回调只满足构造契约。
        => new((_, _) => throw new NotSupportedException("mount not used"));

    [Fact]
    public async Task Hot_reload_fact_lands_in_the_ledger_with_kebab_case_outcome()
    {
        await using var context = new Context();
        using var ledger = new ConsoleLedger();
        await using var mount = ConsoleLedgerMount.Mount(context, ledger, new ConsoleLog(), Packages());

        context.Events.EmitContained(HotReloadEvents.Reload,
            new HotReloadFact("/watched/plugin.cs", HotReloadOutcome.RestoredLastGood, 7, "apply boom"));

        var entry = Assert.Single(ledger.Snapshot().Entries, item => item.Event == "hmr");
        var data = entry.Data!.AsObject();
        Assert.Equal("/watched/plugin.cs", data["file"]!.GetValue<string>());
        Assert.Equal("restored-last-good", data["outcome"]!.GetValue<string>());
        Assert.Equal(7, data["generation"]!.GetValue<long>());
        Assert.Equal("apply boom", data["failure"]!.GetValue<string>());
        Assert.True(entry.Seq > 0);
    }

    [Fact]
    public async Task Hot_reload_success_fact_carries_no_failure_and_mount_generation()
    {
        await using var context = new Context();
        using var ledger = new ConsoleLedger();
        await using var mount = ConsoleLedgerMount.Mount(context, ledger, new ConsoleLog(), Packages());

        context.Events.EmitContained(HotReloadEvents.Reload,
            new HotReloadFact("/watched/plugin.cs", HotReloadOutcome.Mounted, 12, null));

        var data = Assert.Single(ledger.Snapshot().Entries, item => item.Event == "hmr").Data!.AsObject();
        Assert.Equal("mounted", data["outcome"]!.GetValue<string>());
        Assert.Equal(12, data["generation"]!.GetValue<long>());
        Assert.Null(data["failure"]);
    }

    [Fact]
    public async Task Unmount_and_failures_without_mount_report_null_generation()
    {
        await using var context = new Context();
        using var ledger = new ConsoleLedger();
        await using var mount = ConsoleLedgerMount.Mount(context, ledger, new ConsoleLog(), Packages());

        context.Events.EmitContained(HotReloadEvents.Reload,
            new HotReloadFact("/watched/a.cs", HotReloadOutcome.Unmounted, null, null));
        context.Events.EmitContained(HotReloadEvents.Reload,
            new HotReloadFact("/watched/b.cs", HotReloadOutcome.ApplyFailed, null, "fenced"));

        var entries = ledger.Snapshot().Entries.Where(item => item.Event == "hmr").ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("unmounted", entries[0].Data!["outcome"]!.GetValue<string>());
        Assert.True(entries[0].Data!.AsObject().TryGetPropertyValue("generation", out var generation) && generation is null);
        Assert.Equal("apply-failed", entries[1].Data!["outcome"]!.GetValue<string>());
        Assert.Equal("fenced", entries[1].Data!["failure"]!.GetValue<string>());
    }
}
