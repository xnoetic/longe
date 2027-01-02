using Longe.AppWorker;
using Longe.Ledger.Worker;

// D-143. Background program of the bundled Ledger (账本) app. Runs isolated and only touches its private folder.
return await WorkerConnection.RunAsync((home, _) => Task.FromResult<WorkerAnswer>(new LedgerStore(home).AnswerAsync));
