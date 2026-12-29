using System.Reflection;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

/// <summary>Real store selected by the test build with hooks around each call, to place a race at an exact point.</summary>
public class InterceptedStore : DispatchProxy, IDisposable
{
    private static readonly MethodInfo WrapMethod = typeof(InterceptedStore).GetMethod(nameof(WrapAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private IWorkerStore inner = null!;

    public Func<string, object?[], Task>? Before { get; set; }
    public Func<string, object?[], Task>? After { get; set; }

    public static void Register(IServiceCollection services) =>
        services.AddSingleton<IWorkerStore>(sp =>
        {
            var proxy = Create<IWorkerStore, InterceptedStore>();
#if LONGE_TEST_POSTGRES
            ((InterceptedStore)(object)proxy).inner = new PostgresWorkerStoreAdapter(
                sp.GetRequiredService<IPostgresConnectionFactory>(), sp.GetRequiredService<TimeProvider>());
#else
            ((InterceptedStore)(object)proxy).inner = new SqliteWorkerStore(
                sp.GetRequiredService<WorkerStorageOptions>(), sp.GetRequiredService<TimeProvider>());
#endif
            return proxy;
        });

    public static InterceptedStore Of(WorkerTestHost host) => (InterceptedStore)(object)host.Store;

    public static IWorkerStore Unwrap(IWorkerStore store) => (object)store is InterceptedStore proxy ? proxy.inner : store;

    public void Dispose() => (inner as IDisposable)?.Dispose();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var call = args ?? [];
        var returned = targetMethod!.ReturnType;
        if (returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Task<>))
            return WrapMethod.MakeGenericMethod(returned.GetGenericArguments()[0]).Invoke(this, [targetMethod, call]);
        return targetMethod.Invoke(inner, call);
    }

    private async Task<T> WrapAsync<T>(MethodInfo method, object?[] args)
    {
        if (Before is { } before)
            await before(method.Name, args);
        var result = await (Task<T>)method.Invoke(inner, args)!;
        if (After is { } after)
            await after(method.Name, args);
        return result;
    }
}
