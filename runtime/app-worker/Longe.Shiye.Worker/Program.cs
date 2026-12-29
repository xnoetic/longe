using Longe.AppWorker;
using Longe.Shiye.Worker;

// M15-5 (#332), D-99, D-116. Shiye Notes background worker running in its own process with only its private directory.
return await WorkerConnection.RunAsync((home, _) =>
{
    var store = new ShiyeStore(home);
    return Task.FromResult<WorkerAnswer>(store.AnswerAsync);
});
