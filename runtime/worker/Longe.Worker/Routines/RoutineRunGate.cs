namespace Longe.Worker.Routines;

// F-5, R-11. FIFO concurrency gate whose limit can change while runs are in flight (tenant policy edits).
internal sealed class RoutineRunGate(int limit)
{
    private readonly object sync = new();
    private readonly LinkedList<TaskCompletionSource> waiters = new();
    private int limit = Math.Max(1, limit);
    private int running;

    public void SetLimit(int value)
    {
        lock (sync)
        {
            limit = Math.Max(1, value);
            Admit();
        }
    }

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            waiters.AddLast(turn);
            Admit();
        }
        // If admission and cancellation race, whichever completes the source first wins; Admit skips cancelled waiters.
        await using (ct.Register(() => turn.TrySetCanceled(ct)).ConfigureAwait(false))
            await turn.Task.ConfigureAwait(false);
        return new Permit(this);
    }

    private void Admit()
    {
        while (running < limit && waiters.First is { } next)
        {
            waiters.RemoveFirst();
            if (next.Value.TrySetResult())
                running++;
        }
    }

    private void Leave()
    {
        lock (sync)
        {
            running--;
            Admit();
        }
    }

    private sealed class Permit(RoutineRunGate gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Leave();
        }
    }
}
