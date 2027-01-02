using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M18 review regressions: each test pins one way a paired device could once do more than it was given.</summary>
public sealed partial class RemoteApprovalIntegrationTests
{
    [Fact]
    public async Task WideningDevicePermission_NeedsConfirmation_AndNarrowingDoesNot()
    {
        await using var h = new ApprovalHarness();
        var (id, _, _) = await h.PairAndAuthAsync("Phone", role: "viewer", maxMode: "ask");

        foreach (var widen in new[]
        {
            new RemoteDaemonDeviceUpdateInput(Role: "operator"),
            new RemoteDaemonDeviceUpdateInput(MaxMode: "full"),
        })
        {
            var refused = await Assert.ThrowsAsync<HostError>(() => h.Service.UpdateDeviceAsync(id, widen));
            Assert.Equal("DENIED", refused.Code);
        }
        var before = Assert.Single(h.Service.Status().Devices);
        Assert.Equal("viewer", before.Role);
        Assert.Equal("ask", RemoteDaemonPolicy.FormatAccessMode(before.EffectiveMaxMode));

        await h.Service.UpdateDeviceAsync(id, new RemoteDaemonDeviceUpdateInput(Role: "viewer"));
        var widened = await h.Service.UpdateDeviceAsync(id, new RemoteDaemonDeviceUpdateInput(MaxMode: "full", Confirmed: true));
        Assert.Equal("full", RemoteDaemonPolicy.FormatAccessMode(Assert.Single(widened.Devices).EffectiveMaxMode));
        Assert.Contains(widened.Notices, n => n.Message.Contains("权限已放宽", StringComparison.Ordinal));
        Assert.All(widened.Notices, n => Assert.False(string.IsNullOrWhiteSpace(n.Message)));
    }

    [Fact]
    public async Task RemoteMemory_CannotReadOrChangeEntriesOutsideTheProject()
    {
        await using var h = new ApprovalHarness();
        var (_, _, token) = await h.PairAndAuthAsync("Phone", maxMode: "full");
        var sid = await h.CreateRoutedSessionAsync(token);

        h.LocalInvoke("memorySave", new { action = "create", scopeKind = "global", content = "只属于本机的偏好" });
        var global = Assert.Single(h.LocalInvoke("memoryList", new { scope = "global" })
            .GetProperty("memories").EnumerateArray());
        var memoryId = global.GetProperty("memoryId").GetString();

        foreach (var (operation, input) in new (string, object)[]
        {
            ("memorySave", new { session = sid, action = "update", memoryId, content = "被远端改写" }),
            ("memorySave", new { session = sid, action = "settings", autoSaveEnabled = false }),
            ("memorySave", new { session = sid, action = "create", scopeKind = "global", content = "越权新建" }),
            ("memoryDelete", new { session = sid, action = "delete", memoryId }),
        })
        {
            var (status, body) = await h.PostWorkbenchAsync(token, "/remote/v1/workbench/command", operation, input,
                requestId: Guid.NewGuid().ToString("N"));
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("REMOTE_CONTENT_FORBIDDEN", body.GetProperty("code").GetString());
        }
        var after = Assert.Single(h.LocalInvoke("memoryList", new { scope = "global" })
            .GetProperty("memories").EnumerateArray());
        Assert.Equal("只属于本机的偏好", after.GetProperty("content").GetString());
    }

    [Fact]
    public async Task RemoteDevice_CannotSeatALocalAgent()
    {
        await using var h = new ApprovalHarness();
        var (_, _, token) = await h.PairAndAuthAsync("Phone", maxMode: "full");
        var sid = await h.CreateRoutedSessionAsync(token);
        var seq = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();
        var (status, body) = await h.PostWorkbenchAsync(token, "/remote/v1/workbench/command", "route", new
        {
            session = sid, expected = seq, model = LocalAgents.Prefix + LocalAgents.All[0].Id,
            references = Array.Empty<long>(), external = false
        });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("REMOTE_EXECUTOR_RESTRICTED", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task OversizedChange_IsCutForReview_AndCannotBeApprovedRemotely()
    {
        await using var h = new ApprovalHarness();
        var (_, _, token) = await h.PairAndAuthAsync("Phone", maxMode: "full");
        var sid = await h.CreateRoutedSessionAsync(token, initialLocalAccess: "ask");
        // The old text counts too: what the device cannot see in full, it cannot agree to replace.
        var big = Path.Combine(h.ProjectDir, "big.txt");
        var original = "head\n" + string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 3000));
        File.WriteAllText(big, original);
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("read", ProjectTools.ReadFile, JsonSerializer.Serialize(new { path = "big.txt", limit = 5 }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("big", ProjectTools.Edit,
                JsonSerializer.Serialize(new { path = "big.txt", old = "head", @new = "tail" }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("好的", [], new Usage(20, 10))));
        var task = await h.SubmitRemoteTurnAsync(token, sid, "写一个很大的文件");
        var pending = await h.WaitForPendingAsync(token, sid);
        Assert.NotNull(pending);
        Assert.True(pending!.ContentTruncated);

        RemoteApproveInput Decide(bool approve) => new(Guid.NewGuid().ToString("N"), sid, task, pending.DecisionId,
            Approve: approve, ExpectedKind: pending.Kind, ExpectedSeq: pending.ExpectedSeq,
            PayloadSha256: pending.PayloadSha256, Confirmed: true);
        var (refused, _) = await h.PostApproveAsync(token, Decide(true));
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Equal(original, File.ReadAllText(big));
        // Saying no needs no full view of the change.
        Assert.Equal(HttpStatusCode.OK, (await h.PostApproveAsync(token, Decide(false))).Status);
        await h.WaitIdleAsync(sid);
        Assert.Equal(original, File.ReadAllText(big));
    }

    [Fact]
    public async Task PendingReply_CarriesTheClampOfTheRunningTurn()
    {
        await using var h = new ApprovalHarness();
        var (_, _, token) = await h.PairAndAuthAsync("Phone", maxMode: "ask");
        var sid = await h.CreateRoutedSessionAsync(token, initialLocalAccess: "full");
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("w", ProjectTools.WriteFile, JsonSerializer.Serialize(new { path = "a.txt", content = "a" }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("好的", [], new Usage(20, 10))));
        await h.SubmitRemoteTurnAsync(token, sid, "写文件");
        Assert.NotNull(await h.WaitForPendingAsync(token, sid));

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{h.BaseUrl}/remote/v1/workbench/pending?sessionId={sid}");
        req.Headers.Authorization = new("Bearer", token);
        using var res = await h.Http.SendAsync(req);
        var turn = JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(),
            HostJsonContext.Strict.RemotePendingReply)!.Turn;
        Assert.Equal("full", turn!.StoredMode);
        Assert.Equal("ask", turn.EffectiveAccessMode);
        Assert.NotNull(turn.ClampReason);
    }

    [Fact]
    public async Task LongHistoryCatchup_IsDeliveredWhole_AndRevokedDeviceThenReceivesOnlyTheEnd()
    {
        await using var h = new ApprovalHarness();
        var (id, _, token) = await h.PairAndAuthAsync("Phone", maxMode: "full");
        var (_, _, other) = await h.PairAndAuthAsync("Tablet", maxMode: "full");
        var sid = await h.CreateRoutedSessionAsync(token);
        for (var round = 0; round < 12; round++)
        {
            var calls = Enumerable.Range(round * 8, 8).Select(n =>
            {
                File.WriteAllText(Path.Combine(h.ProjectDir, $"f{n}.txt"), $"file {n}\n");
                return new ToolCall($"r{n}", ProjectTools.ReadFile, JsonSerializer.Serialize(new { path = $"f{n}.txt" }));
            }).ToArray();
            h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", calls, new Usage(20, 10))));
        }
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("读完了", [], new Usage(20, 10))));
        await h.SubmitRemoteTurnAsync(token, sid, "读很多文件");
        await h.WaitIdleAsync(sid, 30000);
        var last = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();

        using var ws = await h.ConnectWsAsync(token, sid);
        var seqs = new List<long>();
        while (seqs.Count == 0 || seqs[^1] < last)
        {
            var frame = await ApprovalHarness.ReceiveWsAsync(ws, TimeSpan.FromSeconds(5));
            Assert.NotNull(frame);
            if (frame!.Op == "journal.event") seqs.Add(frame.CommittedSeq!.Value);
        }
        Assert.True(seqs.Count > 128, $"only {seqs.Count} frames");
        Assert.Equal(seqs.Distinct().Order(), seqs);

        // The next turn streams while the device is revoked. Nothing of it may follow the revocation.
        var started = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        h.Model.Enqueue(async (_, emit, ct) =>
        {
            started.SetResult();
            await go.Task.WaitAsync(ct);
            for (var i = 0; i < 50; i++) { emit("吊销之后的内容"); await Task.Delay(2, ct); }
            return new Completion("吊销之后的内容", [], new Usage(20, 10));
        });
        await h.SubmitRemoteTurnAsync(other, sid, "继续");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Service.RevokeDeviceAsync(id, new RemoteDaemonRevokeInput(Confirmed: true));
        go.SetResult();
        var rest = new List<RemoteStreamServerFrame>();
        while (await ApprovalHarness.ReceiveWsAsync(ws, TimeSpan.FromSeconds(3)) is { } frame) rest.Add(frame);
        Assert.DoesNotContain(rest, f => (f.Delta + f.AccumulatedText + f.Text).Contains("吊销之后", StringComparison.Ordinal));
        Assert.Equal("REMOTE_DEVICE_REVOKED", rest[^1].Code);
        Assert.NotEqual(WebSocketState.Open, ws.State);
    }

    [Fact]
    public async Task StreamReauth_RefusesTheSessionOfAnotherDevice()
    {
        await using var h = new ApprovalHarness();
        var (_, _, token) = await h.PairAndAuthAsync("Phone");
        var (_, _, other) = await h.PairAndAuthAsync("Tablet", maxMode: "full");
        var sid = await h.CreateRoutedSessionAsync(token);
        using var ws = await h.ConnectWsAsync(token, sid);
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new RemoteStreamClientMessage("reauth", SessionToken: other),
            HostJsonContext.Compact.RemoteStreamClientMessage), WebSocketMessageType.Text, true, CancellationToken.None);
        var frames = new List<RemoteStreamServerFrame>();
        while (await ApprovalHarness.ReceiveWsAsync(ws, TimeSpan.FromSeconds(3)) is { } frame) frames.Add(frame);
        Assert.DoesNotContain(frames, f => f.Op == "reauth_ok");
        Assert.Equal("REMOTE_SESSION_STALE", frames[^1].Code);
    }

    [Fact]
    public async Task CompromisedRevocation_ReturnsTheNewLocalAdminKey()
    {
        await using var h = new ApprovalHarness();
        var (id, _, _) = await h.PairAndAuthAsync("Stolen");
        var status = await h.Service.RevokeDeviceAsync(id, new RemoteDaemonRevokeInput(Compromised: true, Confirmed: true));
        Assert.Contains(id, status.Compromised!.RevokedDeviceIds);
        Assert.False(string.IsNullOrWhiteSpace(status.Compromised.CliAdminKey));
        Assert.Null(h.Service.Status().Compromised);
    }

    [Fact]
    public void CliAdminProof_MatchesOnlyTheHolderOfTheKey_AndRefusesMalformedChallenges()
    {
        var home = Path.Combine(Path.GetTempPath(), "longe-m18-proof-" + Guid.NewGuid().ToString("N"));
        try
        {
            DevelopmentProfile.InitializeHost(home);
            var access = new LocalAccess(home, TimeProvider.System, readDenyCheck: () => true);
            var key = Encoding.ASCII.GetBytes(File.ReadAllText(Path.Combine(home, LocalAccess.CliAdminKeyFileName)).Trim());
            var challenge = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(key,
                Encoding.ASCII.GetBytes("cli-admin:" + challenge + ":" + access.Instance))), access.CliAdminProof(challenge));
            Assert.NotEqual(access.CliAdminProof(challenge), access.CliAdminProof(new string('0', 48)));
            foreach (var bad in new[] { null, "", "abc", challenge.ToUpperInvariant() + "!", new string('g', 48) })
                Assert.Null(access.CliAdminProof(bad));
            // Without a working read-deny rule the key is not trusted, so nothing is proven with it.
            Assert.Null(new LocalAccess(home, TimeProvider.System, readDenyCheck: () => false).CliAdminProof(challenge));
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); }
    }
}
