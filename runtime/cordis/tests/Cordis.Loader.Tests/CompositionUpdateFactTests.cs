using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>#67：可等待 config update 事务的有序事实流。</summary>
public class CompositionUpdateFactTests
{
    private interface IValue
    {
        string Text { get; }
    }

    private sealed record ValueService(string Text) : IValue;

    [Fact]
    public async Task Successful_update_reports_started_through_completed()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptionsLike>("value", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        var loader = new CompositionLoader(catalog);
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(
            CompositionUpdateEvents.Update,
            fact => facts.Add(fact));

        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        facts.Clear();

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: value-main, name: value, config: {value: new}}]"));

        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.Mounted,
                CompositionUpdatePhase.Completed,
            ],
            facts.Select(fact => fact.Phase));
        Assert.Single(facts.Select(fact => fact.UpdateId).Distinct());
        Assert.All(facts, fact => Assert.Null(fact.Failure));
        // update 返回时新 generation 已权威。
        Assert.Equal("new", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Failed_update_reports_rollback_and_restores_previous_generation()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptionsLike>("value", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("candidate apply failed")));
        var loader = new CompositionLoader(catalog);
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(
            CompositionUpdateEvents.Update,
            fact => facts.Add(fact));

        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        facts.Clear();

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render("""
                plugins:
                  - {id: value-main, name: value, config: {value: candidate}}
                  - {id: failing-main, name: failing}
                """)).AsTask());

        Assert.Contains("previous composition was restored", failure.Message);
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.RollingBack,
                CompositionUpdatePhase.RolledBack,
            ],
            facts.Select(fact => fact.Phase));
        var rollingBack = facts.Single(fact => fact.Phase == CompositionUpdatePhase.RollingBack);
        Assert.NotNull(rollingBack.Failure);
        // 抛出返回时旧 generation 已恢复，dependents 不处于混合状态。
        Assert.Equal("old", context.Require<IValue>().Text);
    }

    private sealed record ValueOptionsLike
    {
        public string Value { get; init; } = "";
    }
}
