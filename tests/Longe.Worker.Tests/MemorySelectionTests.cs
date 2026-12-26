using System.Net;
using Longe.Agent.Core.Memory;

namespace Longe.Worker.Tests;

public sealed class MemorySelectionTests
{
    [Fact]
    public async Task RecallThenPin_PreservesExistingFenceAndHashChainWithoutAnotherSnapshot()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-286");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-286");
        const string marker = "北斗报表审查流程先核对合成标记 KEY286";
        using var created = await host.SendAsync(HttpMethod.Post, "/v1/memories", token,
            new { content = marker, category = "lesson", sensitivityLevel = "public" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = await WorkerTestHost.ParseJsonAsync(created);
        var id = doc.RootElement.GetProperty("memoryId").GetString();
        var session = await host.CreateSessionAsync(token);
        var blocks = new List<string>();
        for (var turn = 1; turn <= 3; turn++)
        {
            if (turn == 2)
            {
                using var update = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{id}", token, new { pinned = true });
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            }
            host.ModelClient.ClearCaptured();
            var requestId = $"recall-pin-{turn}";
            using var accepted = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session}/turns", token,
                new { requestId, userText = turn == 2 ? "继续" : "查询北斗报表审查流程", modelAlias = "internal-default" });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            await host.ReadSseUntilAsync(token, session, 0,
                f => f.EventType == "turn.completed" && f.DataJson.Contains(requestId));
            var request = Assert.Single(host.ModelClient.CapturedRequests);
            Assert.DoesNotContain(marker, request.SystemPrompt);
            blocks.Add(Assert.Single(request.Messages, m => m.Content.Contains(marker)).Content);
        }
        Assert.All(blocks, b => Assert.Equal(blocks[0], b));
        var entries = await host.Store.GetEntriesAsync(session, 0);
        Assert.Single(entries, e => e.Kind == MemorySnapshotCodec.RecallSnapshotEntryKind);
        Assert.DoesNotContain(entries, e => e.Kind == MemorySnapshotCodec.PinnedSnapshotEntryKind);
        await host.Store.VerifySessionHashChainAsync(session);
    }
}
