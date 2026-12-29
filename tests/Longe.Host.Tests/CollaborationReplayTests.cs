using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Longe.Agent;
using Longe.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

public sealed partial class CenterScenarios
{
    // CA-15 / CA-17. A response can be lost after the real Host consumes a single-use
    // ticket. The trace contains only outcomes. Replaying it cannot reopen a session.
    [Fact]
    public async Task CA17_LostSessionReply_ReplaysOnlySanitizedReceipts()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0);
        var calls = 0;
        var dropped = false;
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/api/session" && Interlocked.Increment(ref calls) == 1)
            {
                context.Response.OnStarting(() =>
                {
                    dropped = context.Response.StatusCode == 200;
                    context.Abort();
                    return Task.CompletedTask;
                });
            }
            await next(context);
        });
        await app.StartAsync();
        var ticket = access.Issue()!;
        var trace = new List<RecordedReceiptEvent>();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10)
            };
            client.DefaultRequestHeaders.Add("X-Longe-Client", "ui");
            client.DefaultRequestHeaders.Add("Origin", address);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                client.PostAsJsonAsync("/api/session", new { ticket }));
            Assert.True(dropped);
            trace.Add(new(1, "first", "session-test", "exchange", "REPLY_LOST",
                Wire.Hash(JsonSerializer.SerializeToUtf8Bytes(new { delivered = false })), DateTimeOffset.UtcNow));
            // Explicit negative probe, distinct from replay. No second session can be created.
            using var duplicate = await client.PostAsJsonAsync("/api/session", new { ticket });
            Assert.Equal(HttpStatusCode.Unauthorized, duplicate.StatusCode);
            trace.Add(new(2, "duplicate", "session-test", "exchange", "ALREADY_CONSUMED",
                Wire.Hash(JsonSerializer.SerializeToUtf8Bytes(new { status = (int)duplicate.StatusCode })), DateTimeOffset.UtcNow));
        }
        finally { await app.StopAsync(); }

        Assert.DoesNotContain(ticket, Wire.Text(trace.ToArray()), StringComparison.Ordinal);
        var replay = EventReplayEngine.Replay([.. trace]);
        Assert.Empty(replay.Divergences);
        Assert.Equal(2, replay.ReceiptsReplayed);
        Assert.Equal(0, replay.ExternalRequestsIssued);
        Assert.Equal(2, calls);
    }
}
