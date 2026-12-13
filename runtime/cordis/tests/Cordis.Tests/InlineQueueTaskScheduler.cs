namespace Cordis.Tests;

internal sealed class InlineQueueTaskScheduler : TaskScheduler
{
    protected override IEnumerable<Task>? GetScheduledTasks() => null;

    protected override void QueueTask(Task task) => TryExecuteTask(task);

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        => TryExecuteTask(task);
}
