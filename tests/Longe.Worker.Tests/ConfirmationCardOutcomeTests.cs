using System.Net;
using System.Text.Json;
using Longe.Worker.Mcp;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// R-2 §3, R-4 §2, R-8 §2, R-9 §3 and the restart rule of 04-protocol.
// - A dispatched write without a definite answer is `unknown`, listed for reconciliation and never repeatable.
// - A claimed card whose write was never sent goes back to `pending` (or `voided` for an inactive account).
// - Cards left `executing` by a dead process become `unknown` at startup.
public sealed class ConfirmationCardOutcomeTests
{
    public static TheoryData<string> AmbiguousAnswers => new() { "abort", "500", "503", "408", "302" };

    [Theory]
    [MemberData(nameof(AmbiguousAnswers))]
    public async Task R9_AmbiguousWriteAnswer_IsUnknown_Audited_AndInOffboardReceipt(string answer)
    {
        var hits = 0;
        await using var enterprise = await LoopbackServer.StartAsync(McpEndpoint.AnsweringCallsWith(async ctx =>
        {
            Interlocked.Increment(ref hits);
            if (answer == "abort")
            {
                ctx.Abort();
                return;
            }
            ctx.Response.StatusCode = int.Parse(answer, System.Globalization.CultureInfo.InvariantCulture);
            await ctx.Response.CompleteAsync();
        }).HandleAsync);
        await using var s = await WorkerScenario.StartAsync();
        await s.RegisterToolAsync("w1", enterprise.Url("/w"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");

        using (var approve = await s.ApproveAsync(sessionId, card))
        {
            Assert.False(approve.IsSuccessStatusCode);
            var text = await approve.Content.ReadAsStringAsync();
            Assert.Contains("WRITE_OUTCOME_UNKNOWN", text);
            Assert.DoesNotContain("127.0.0.1", text);
        }

        Assert.Equal("unknown", await s.DecisionStatusAsync(card.DecisionId));
        Assert.Contains("write.reconciliation_unknown", await s.AuditTextAsync());

        using (var again = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(1, hits);

        using var receipt = await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/offboard", new { });
        Assert.Contains(card.DecisionId, receipt.RootElement.GetProperty("unknownWrites").GetRawText());
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(422)]
    public async Task R2_DefiniteRejection_IsFailed(int status)
    {
        await using var enterprise = await LoopbackServer.StartAsync(McpEndpoint.AnsweringCallsWith(ctx =>
        {
            ctx.Response.StatusCode = status;
            return ctx.Response.WriteAsync("""{"jsonrpc":"2.0","error":{"code":-32000,"message":"refused"}}""");
        }).HandleAsync);
        await using var s = await WorkerScenario.StartAsync();
        await s.RegisterToolAsync("w1", enterprise.Url("/w"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");
        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal(status, (int)approve.StatusCode);
        Assert.Equal("failed", await s.DecisionStatusAsync(card.DecisionId));
    }

    [Fact]
    public async Task R9_SettlementError_NeverRelabelsCommittedWrite()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("w1", mcp.Endpoint("/mcp/write-doc"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");

        await using (var db = new SqliteConnection($"Data Source={s.Host.SqliteDbPath}"))
        {
            await db.OpenAsync();
            await using var table = db.CreateCommand();
            table.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE '%entries%' LIMIT 1";
            var entries = (string)(await table.ExecuteScalarAsync())!;
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"CREATE TRIGGER refuse_settle BEFORE INSERT ON {entries} WHEN NEW.kind = 'tool_result' BEGIN SELECT RAISE(ABORT, 'disk trouble'); END";
            await cmd.ExecuteNonQueryAsync();
        }

        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.DoesNotContain("disk trouble", await approve.Content.ReadAsStringAsync());
        Assert.Equal(1, mcp.TotalWriteCalls);
        Assert.Contains(await s.DecisionStatusAsync(card.DecisionId), new[] { "completed", "unknown" });
        Assert.Contains("write.settlement_incomplete", await s.AuditTextAsync());
    }

    [Fact]
    public async Task R8_TokenExchangeThrows_CardReturnsToPending_AndCanBeRetried()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("w1", mcp.Endpoint("/mcp/write-doc"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");

        s.Host.TokenExchange.BeforeIssue = (_, _) => throw new HttpRequestException("reset by idp.internal:443");
        using (var refused = await s.ApproveAsync(sessionId, card))
        {
            Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
            Assert.DoesNotContain("idp.internal", await refused.Content.ReadAsStringAsync());
        }
        Assert.Equal("pending", await s.DecisionStatusAsync(card.DecisionId));

        s.Host.TokenExchange.BeforeIssue = null;
        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal(1, mcp.TotalWriteCalls);
    }

    [Fact]
    public async Task R8_ClientDisconnectAfterClaim_ReleasesTheCard()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("w1", mcp.Endpoint("/mcp/write-doc"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");

        using var client = new CancellationTokenSource();
        s.Host.TokenExchange.BeforeIssue = async (_, _) =>
        {
            await client.CancelAsync();
            // Ignores the request token on purpose: the disconnect is then seen by the re-check that follows.
            await Task.Delay(300, CancellationToken.None);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.ApproveAsync(sessionId, card, client.Token));

        for (var i = 0; i < 100 && await s.DecisionStatusAsync(card.DecisionId) == "executing"; i++)
            await Task.Delay(50);
        Assert.Equal("pending", await s.DecisionStatusAsync(card.DecisionId));
        Assert.Equal(0, mcp.TotalWriteCalls);
    }

    [Fact]
    public async Task R9_AccountSuspendedWhileExchangeThrows_CardIsVoided()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("w1", mcp.Endpoint("/mcp/write-doc"), isWrite: true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");
        s.Host.TokenExchange.BeforeIssue = async (_, _) =>
        {
            (await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/suspend", new { })).Dispose();
            throw new HttpRequestException("reset");
        };
        using (await s.ApproveAsync(sessionId, card)) { }
        Assert.Equal("voided", await s.DecisionStatusAsync(card.DecisionId));
        Assert.Equal(0, mcp.TotalWriteCalls);
    }

    [Fact]
    public async Task R9_LeftoverExecutingCard_BecomesUnknownAtStartup()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"longe-worker-test-{Guid.NewGuid():N}.db");
        string decisionId;
        using (var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath }))
        {
            await store.InitializeAsync();
            await store.SeedAccountAsync(WorkerScenario.Tenant, WorkerScenario.Account);
            decisionId = "dec_leftover";
            var now = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);
            await store.CreateSessionAsync(TestRecords.Session("sess_leftover", now));
            await store.SaveDecisionAsync(TestRecords.Decision(decisionId, "sess_leftover", "executing", now));
        }

        await using var s = await WorkerScenario.StartAsync(o => o.Storage.SqliteDbPath = dbPath);
        Assert.Equal("unknown", await s.DecisionStatusAsync(decisionId));
        Assert.Contains("write.reconciliation_unknown", await s.AuditTextAsync());
        using var receipt = await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/offboard", new { });
        Assert.Contains(decisionId, receipt.RootElement.GetProperty("unknownWrites").GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R4_ToolRemovedFromProfile_BlocksPendingCard(bool duringExchange)
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("w1", mcp.Endpoint("/mcp/write-doc"), isWrite: true);
        await s.PublishAsync(new { enabledToolNames = new[] { "w1" } });
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "w1");

        if (duringExchange)
            s.Host.TokenExchange.BeforeIssue = (_, _) => s.PublishAsync(new { enabledToolNames = new[] { "other" } });
        else
            await s.PublishAsync(new { enabledToolNames = new[] { "other" } });

        using (var approve = await s.ApproveAsync(sessionId, card))
        {
            Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
            Assert.Equal("TOOL_DISABLED", await WorkerScenario.ErrorCodeAsync(approve));
        }
        Assert.Equal(0, mcp.TotalWriteCalls);
        Assert.Equal("voided", await s.DecisionStatusAsync(card.DecisionId));
    }
}
