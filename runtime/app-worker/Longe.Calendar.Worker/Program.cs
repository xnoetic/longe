using Longe.AppWorker;
using Longe.Calendar.Worker;

// D-99, D-121. Bundled Calendar background worker running in its own process with only its private directory.
return await WorkerConnection.RunAsync((home, _) =>
{
    var store = new CalendarStore(home);
    return Task.FromResult<WorkerAnswer>(store.AnswerAsync);
});
