using Longe.Worker.Storage;

namespace Longe.Worker.Routines;

// F-5, S-12, R-11, A-15.
// Polls for due routine slots. Each poll only starts runs, so a slow run or a failing routine never delays the others.
// One Worker process owns the SQLite store; closing abandoned runs at startup relies on that.
public sealed class WorkerRoutineScheduler(
    WorkerRoutineService routines,
    IWorkerStore store,
    RoutineSchedulerOptions options,
    TimeProvider clock,
    ILogger<WorkerRoutineScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("Routine scheduler is disabled.");
            return;
        }

        var running = new HashSet<Task>();
        var recovered = false;
        using var timer = new PeriodicTimer(options.PollInterval, clock);
        try
        {
            do
            {
                try
                {
                    if (!recovered)
                    {
                        await store.CloseAbandonedRoutineRunsAsync("服务异常中断，本次结果未知，不自动重跑", stoppingToken).ConfigureAwait(false);
                        recovered = true;
                    }

                    running.RemoveWhere(static run => run.IsCompleted);
                    running.UnionWith(await routines.StartDueSlotsAsync(clock.GetUtcNow(), null, stoppingToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Routine poll failed; retrying at the next interval.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }

        // Runs observe the same token and record themselves as interrupted before the process exits.
        await Task.WhenAll(running).ConfigureAwait(false);
    }
}
