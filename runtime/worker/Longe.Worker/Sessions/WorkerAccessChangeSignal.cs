namespace Longe.Worker.Sessions;

/// <summary>
/// R-1, R-9: Raised after something that decides who may read a session has changed (account status or generation, the
/// cross-client read switch). Open event streams then check their right to stay open instead of waiting for a frame.
/// </summary>
public sealed class WorkerAccessChangeSignal
{
    private TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes at the next change. Take it before checking access, so a change in between is not missed.</summary>
    public Task Next => Volatile.Read(ref next).Task;

    public void Raise() =>
        Interlocked.Exchange(ref next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
