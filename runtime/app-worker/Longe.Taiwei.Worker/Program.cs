using Longe.AppWorker;
using Longe.Taiwei.Worker;

// D-99, D-122 (#376). Bundled Taiwei background worker running in its own process with only its private directory.
return await WorkerConnection.RunAsync((home, _) =>
{
    var store = new TaiweiStore(home);
    return Task.FromResult<WorkerAnswer>(store.AnswerAsync);
});
