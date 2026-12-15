using Cordis;
using Cordis.Console;
using Cordis.Loader;
using Cordis.Supervision;

// S-5. Exercise the actual console in a dedicated process on this Linux or macOS machine.
// There is no production reference to this fixture, no profile access or fixed service port.
if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) ||
    Environment.GetEnvironmentVariable("LONGE_CONSOLE_FIXTURE") != "1" ||
    !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
var catalog = new PluginCatalog();
catalog.Register("lifecycle-supervisor", () => new LifecycleSupervisorPlugin());
catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
// A-33. Only this private fixture can create these two in-memory providers. Repeating
// the first registration exercises the registry's real duplicate-service rejection.
catalog.Register("sample-source",() => Plugin.From(ctx =>
{
    ctx.Provide(new SampleSource());
}));
catalog.Register("sample-reader",() => Plugin.From(ctx =>
{
    ctx.Provide(new SampleReader(ctx.Require<SampleSource>()));
},typeof(SampleSource)));
await using var context = new Context();
var loader = new CompositionLoader(catalog, _ => null);
var management = new ConsoleManagement(context, loader, [..catalog.Names]);
context.Provide(management);
await using var mounted = await loader.LoadAsync(context,"""
    plugins:
      - { id: lifecycle-supervisor, name: lifecycle-supervisor }
      - { id: console, name: console, config: { host: "127.0.0.1", port: 0 } }
    """);
management.Attach(mounted);
await context.StartAsync();
Console.WriteLine("ready " + context.Require<IConsoleEndpoint>().Url);
await Console.Out.FlushAsync();
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
return await Console.In.ReadLineAsync(timeout.Token) == "stop" ? 0 : 1;

internal sealed class SampleSource { }
internal sealed record SampleReader(SampleSource Source);
