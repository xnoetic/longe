namespace Cordis.Console;

/// <summary>
/// #196 手动派发控制台的演示事件契约：只有声明了参数契约的 demo 事件允许手动派发，
/// 避免把任意 JsonElement 伪装成 listener 的真实载荷类型。
/// <list type="bullet">
/// <item><c>demo/emit</c> — 两个记录型 listener，emit/parallel 观察顺序与聚合。</item>
/// <item><c>demo/serial</c> — A 返回 null、B 返回非 null（bail）、C 永不应到达。</item>
/// <item><c>demo/fail</c> — listener 抛错：普通派发直接传播，contained 才路由 internal/error。</item>
/// <item><c>demo/waterfall</c> — 两个包裹 listener 演示 next() 嵌套与短路。</item>
/// <item><c>heartbeat/tick</c> — <c>[count:long]</c>；独立宿主的 heartbeat-printer 真实消费。</item>
/// </list>
/// </summary>
public static class ConsoleDemoEvents
{
    /// <summary>一个可手动派发事件的声明契约。</summary>
    /// <param name="Event">事件名。</param>
    /// <param name="Summary">参数契约的简短说明。</param>
    /// <param name="MinArgs">最少参数个数。</param>
    /// <param name="MaxArgs">最多参数个数。</param>
    public sealed record Contract(string Event, string Summary, int MinArgs, int MaxArgs);

    /// <summary>允许手动派发的事件白名单；不在表内的事件被 <c>not-demo-event</c> 拒绝。</summary>
    public static IReadOnlyList<Contract> Contracts { get; } =
    [
        new("demo/emit", "no declared args; two recording listeners", 0, 1),
        new("demo/serial", "no args; listener A returns null, B bails, C must stay unreached", 0, 0),
        new("demo/fail", "no args; listener throws InvalidOperationException", 0, 0),
        new("demo/waterfall", "no args; two wrapping listeners around the server terminal", 0, 0),
        new("heartbeat/tick", "[count:long]", 1, 1),
    ];

    /// <summary>按事件名查契约；不在白名单返回 null。</summary>
    public static Contract? Find(string name)
        => Contracts.FirstOrDefault(contract => string.Equals(contract.Event, name, StringComparison.Ordinal));
}

/// <summary>
/// 演示 listener 插件：以真实 fiber scope 注册全部 demo 事件监听器，
/// 让 SnapshotListeners 的 owner fiber 与派发 trace 指向真实归属。
/// </summary>
public sealed class ConsoleDemoPlugin : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var log = context.Get<IConsoleLog>();
        context.On("demo/emit", () => log?.Write("demo", "emit listener A ran"));
        context.On("demo/emit", () => log?.Write("demo", "emit listener B ran"));
        context.On("demo/serial", (Func<object?[], ValueTask<object?>>)(_ => new ValueTask<object?>(result: null)));
        context.On("demo/serial", (Func<object?[], ValueTask<object?>>)(_ => new ValueTask<object?>("bail:B")));
        context.On("demo/serial", (Func<object?[], ValueTask<object?>>)(_ =>
        {
            log?.Write("demo", "serial listener C reached — bail semantics broken");
            return new ValueTask<object?>("bail:C");
        }));
        context.On("demo/fail", (Func<object?[], ValueTask<object?>>)(_ =>
            throw new InvalidOperationException("demo listener failure")));
        context.OnWaterfall<object?>("demo/waterfall", async next => $"A({await next().ConfigureAwait(false)})");
        context.OnWaterfall<object?>("demo/waterfall", async next => $"B({await next().ConfigureAwait(false)})");
        log?.Write("demo", "demo listeners registered: demo/emit, demo/serial, demo/fail, demo/waterfall");
    }
}
