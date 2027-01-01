using Longe.AppWorker;
using Longe.Whiteboard.Worker;

// The background program of the whiteboard. It runs in a process of its own and only sees its private folder.
return await WorkerConnection.RunAsync((home, _) => Task.FromResult<WorkerAnswer>(new WhiteboardStore(home).AnswerAsync));
