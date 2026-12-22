using Longe.Worker.Storage;

namespace Longe.Worker.Mcp;

/// <summary>
/// 04-protocol, R-2 §4: Settles cards a previous process left `executing`. Hosted services registered by the application
/// start before the web server, so no request can see or claim such a card first.
/// </summary>
public sealed class WorkerStartupRecoveryService(IWorkerStore store, WorkerConfirmationCardService cards) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await cards.RecoverInterruptedWritesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
