using Longe.AppWorker;
using Longe.GitHub.Worker;

// M19 #439 (D-99, D-144, R-39, R-41, R-116).
// Bundled GitHub background worker running in its own process with zero network access and only its private directory.
return await WorkerConnection.RunAsync((home, _) =>
{
    var store = new GitHubCacheStore(home);
    return Task.FromResult<WorkerAnswer>(store.AnswerAsync);
});
