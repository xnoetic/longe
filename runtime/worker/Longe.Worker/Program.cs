using Longe.Worker;
using Longe.Worker.Storage;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLongeWorker(options =>
{
    var dbPath = builder.Configuration["LongeWorker:SqliteDbPath"];
    if (!string.IsNullOrWhiteSpace(dbPath))
        options.Storage.SqliteDbPath = dbPath;

    // R-1: only a development host may fall back to an ephemeral random signing key;
    // every other environment must supply LongeWorker:SigningKeyBase64 (>= 32 bytes) or startup fails.
    options.Auth.RequireConfiguredSigningKey = !builder.Environment.IsDevelopment();
    var signingKey = builder.Configuration["LongeWorker:SigningKeyBase64"];
    if (!string.IsNullOrWhiteSpace(signingKey))
        options.Auth.SigningKeyBytes = Convert.FromBase64String(signingKey.Trim());
});

var app = builder.Build();

// Ensure SQLite schema is initialized at startup (D-20 zero-container ready).
await app.Services.GetRequiredService<IWorkerStore>().InitializeAsync();

app.MapLongeWorkerEndpoints();
app.Run();

public partial class Program;
