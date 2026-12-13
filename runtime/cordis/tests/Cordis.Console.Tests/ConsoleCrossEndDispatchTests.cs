using System.Net.Http.Json;
using System.Text.Json;
using Cordis.Loader;
using Cordis.Supervision;

namespace Cordis.Console.Tests;

/// <summary>
/// Longe S-5, A-33 item 4. The developer console is the only place where a browser picks a .NET
/// dispatch mode. Its "emit" keeps the legacy EmitAsync contract: the first failure is returned
/// unwrapped and later listeners do not run. Pinned DSH <c>ctx.emit</c> would deliver to every
/// listener and aggregate, so the same word means a different contract on the two ends.
/// </summary>
public class ConsoleCrossEndDispatchTests
{
    private const string Composition = """
        plugins:
          - id: lifecycle-supervisor
            name: lifecycle-supervisor
          - id: console
            name: console
            config:
              host: "127.0.0.1"
              port: 0
          - id: demo-events
            name: console-demo-events
        """;

    private static async Task<(Context Context, MountedComposition Mounted, string Url)> BootAsync()
    {
        var catalog = new PluginCatalog();
        catalog.Register("lifecycle-supervisor", () => new LifecycleSupervisorPlugin());
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("console-demo-events", () => new ConsoleDemoPlugin());
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, Composition);
        management.Attach(mounted);
        await context.StartAsync();
        return (context, mounted, context.Require<IConsoleEndpoint>().Url);
    }

    private static async Task<JsonElement> Dispatch(HttpClient http, string url, string mode)
    {
        using var response = await http.PostAsJsonAsync(url + "/api/cordis/events/dispatch",
            new { @event = "demo/fail", mode });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Browser_selected_modes_keep_the_dotnet_contract_for_a_later_listener()
    {
        var (context, mounted, url) = await BootAsync();
        try
        {
            // Registered after the demo plugin, so it is the second listener of demo/fail.
            var later = 0;
            var contained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = context.On("demo/fail", () =>
            {
                Interlocked.Increment(ref later);
                contained.TrySetResult();
            });
            using var http = new HttpClient();

            var emit = await Dispatch(http, url, "emit");
            Assert.Equal("InvalidOperationException", emit.GetProperty("faultType").GetString());
            Assert.Equal("demo listener failure", emit.GetProperty("fault").GetString());
            Assert.True(emit.GetProperty("settled").GetBoolean());
            Assert.Equal(0, Volatile.Read(ref later));

            foreach (var mode in new[] { "serial", "bail" })
            {
                var stopped = await Dispatch(http, url, mode);
                Assert.Equal("InvalidOperationException", stopped.GetProperty("faultType").GetString());
                Assert.Equal(0, Volatile.Read(ref later));
            }

            var parallel = await Dispatch(http, url, "parallel");
            Assert.Equal("AggregateException", parallel.GetProperty("faultType").GetString());
            Assert.StartsWith("one or more listeners of event \"demo/fail\" failed",
                parallel.GetProperty("fault").GetString());
            Assert.Equal(1, Volatile.Read(ref later));

            contained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notified = await Dispatch(http, url, "contained");
            Assert.Equal(JsonValueKind.Null, notified.GetProperty("fault").ValueKind);
            Assert.False(notified.GetProperty("settled").GetBoolean());
            await contained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref later));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }
}
