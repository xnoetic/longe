using Longe.Worker;
using Longe.Worker.Storage;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLongeWorker(options =>
{
    var dbPath = builder.Configuration["LongeWorker:SqliteDbPath"];
    if (!string.IsNullOrWhiteSpace(dbPath))
        options.Storage.SqliteDbPath = dbPath;
});

var app = builder.Build();

// Ensure SQLite schema is initialized at startup (D-20 zero-container ready).
await app.Services.GetRequiredService<IWorkerStore>().InitializeAsync();

app.MapLongeWorkerEndpoints();
app.Run();

public partial class Program;
