using Cordis;
using Cordis.Console;
using Cordis.Loader;
using Cordis.Supervision;

// S-5. Exercise the actual console in a dedicated process on the isolated Linux worker.
// There is no production reference to this fixture, no profile access or fixed service port.
if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CALLTABLE_JOB_ID")) ||
    !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
var catalog = new PluginCatalog();
catalog.Register("lifecycle-supervisor", () => new LifecycleSupervisorPlugin());
catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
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
