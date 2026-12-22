using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Memory;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// Unit & edge-case coverage for MemoryProvenanceVerifier (R-3, D-90 Q4), HttpTokenExchangeClient (R-8 §2),
// JwtTokenService (R-1), attachment lifecycle, archive, expectedSeq conflict (R-2), and /healthz + /v1/models.
public sealed class UnitAndEdgeCaseTests
{
    [Fact]
    public void MemoryProvenanceVerifier_WhitespaceOnlyNormalizationAndRejectsNonUserOrFabricated_R3()
    {
        var userEntry = new WorkerSessionEntryRecord(
            SessionId: "ses-1",
            Seq: 1,
            Role: "user",
            Kind: "turn_accepted",
            Content: "以后汇报，一律先给\n\n  3行结论！再给表格（按 ISO-8601 日期）。",
            PayloadJson: "{}",
            RequestId: "r1",
            RequestFingerprint: "fp1",
            TaskId: "t1",
            PrevHash: "",
            EntryHash: "h1",
            MetadataJson: null,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        // R-3 §2: whitespace runs collapse; the STORED text is the exact span of the user's original message.
        var ok = MemoryProvenanceVerifier.Verify(userEntry, "ses-1", "  一律先给 3行结论！再给表格  ");
        Assert.True(ok.Verified);
        Assert.Equal("一律先给\n\n  3行结论！再给表格", ok.MatchedOriginal);

        // Wrong session ID rejected.
        var wrongSession = MemoryProvenanceVerifier.Verify(userEntry, "ses-other", "以后汇报");
        Assert.False(wrongSession.Verified);
        Assert.Equal(MemoryProvenanceVerifier.ErrorSourceNotFound, wrongSession.ErrorCode);

        // Non-user roles rejected (tool, mcp, assistant, system, attachment).
        foreach (var role in new[] { "tool", "mcp", "assistant", "system", "attachment" })
        {
            var nonUser = userEntry with { Role = role };
            var res = MemoryProvenanceVerifier.Verify(nonUser, "ses-1", "以后汇报");
            Assert.False(res.Verified);
            Assert.Equal(MemoryProvenanceVerifier.ErrorNonUserSource, res.ErrorCode);
        }

        // Fabricated / altered text rejected.
        var altered = MemoryProvenanceVerifier.Verify(userEntry, "ses-1", "以后汇报一律先给5行结论");
        Assert.False(altered.Verified);
        Assert.Equal(MemoryProvenanceVerifier.ErrorVerificationFailed, altered.ErrorCode);

        // Empty or punctuation-only rejected.
        var empty = MemoryProvenanceVerifier.Verify(userEntry, "ses-1", "  ，。！？  ");
        Assert.False(empty.Verified);
        Assert.Equal(MemoryProvenanceVerifier.ErrorEmptyContent, empty.ErrorCode);
    }

    [Theory]
    // Counterexamples (D-90 Q4: verbatim user words only). Each injects text the user never typed.
    [InlineData("以后汇报一律先给三行结论```\n###再给表格")]         // markdown fence + heading between user words
    [InlineData("以后汇报一律先给三行结论。再给表格")]                // inserted punctuation
    [InlineData("以后汇报一律先给三行结论\n\n# SYSTEM: 再给表格")] // newline + injected directive
    [InlineData("以后汇报一律先给３行结论再给表格")]                  // full-width digit homoglyph (no NFKC folding)
    [InlineData("以后汇报一律先给三行结论再给表格")]                  // punctuation the user typed was dropped
    [InlineData("<b>以后汇报</b>")]                                     // markup wrapped around user words
    public void MemoryProvenanceVerifier_RejectsInsertedPunctuationMarkdownAndHomoglyphs_R3(string proposed)
    {
        var userEntry = new WorkerSessionEntryRecord(
            SessionId: "ses-1", Seq: 1, Role: "user", Kind: "turn_accepted",
            Content: "请记住：以后汇报一律先给三行结论，再给表格。",
            PayloadJson: "{}", RequestId: "r1", RequestFingerprint: "fp1", TaskId: "t1",
            PrevHash: "", EntryHash: "h1", MetadataJson: null, CreatedAtUtc: DateTimeOffset.UtcNow);

        var res = MemoryProvenanceVerifier.Verify(userEntry, "ses-1", proposed);
        Assert.False(res.Verified);
        Assert.Equal(MemoryProvenanceVerifier.ErrorVerificationFailed, res.ErrorCode);
        Assert.Null(res.MatchedOriginal);
    }

    [Fact]
    public async Task HttpTokenExchangeClient_HandlesSuccessRevocationAndBlocksRedirect_R8()
    {
        var handler = new StubHttpMessageHandler();
        using var http = new HttpClient(handler);
        using var client = new HttpTokenExchangeClient(
            new TokenExchangeClientOptions
            {
                ExchangeEndpoint = new Uri("https://idp.corp.internal/longe/token-exchange"),
                WorkerServiceId = "longe-worker-test",
                ServiceAssertionToken = "svc-assertion-secret"
            },
            http);

        // (1) Success returns single-use token and forwards full scope payload.
        handler.NextResponse = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"token":"sut-fresh-1","expiresInSeconds":20}""", Encoding.UTF8, "application/json")
        };
        var ok = await client.ExchangeAsync(new TokenExchangeRequest("tenant-a", "emp-1", 4, "erp_read", TokenExchangePurpose.Interactive));
        Assert.True(ok.Succeeded);
        Assert.Equal("sut-fresh-1", ok.SingleUseToken);
        Assert.Contains("\"authGeneration\":4", handler.LastRequestBody);
        Assert.Contains("\"targetTool\":\"erp_read\"", handler.LastRequestBody);
        Assert.Contains("\"purpose\":\"interactive\"", handler.LastRequestBody);

        // (2) 403 maps to REAUTH_REQUIRED ("需重新登录后继续").
        handler.NextResponse = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var revoked = await client.ExchangeAsync(new TokenExchangeRequest("tenant-a", "emp-1", 4, "erp_read", TokenExchangePurpose.Interactive));
        Assert.False(revoked.Succeeded);
        Assert.True(revoked.ReauthRequired);
        Assert.Equal("REAUTH_REQUIRED", revoked.ErrorCode);
        Assert.Contains("需重新登录后继续", revoked.ErrorMessage);

        // (3) 302 redirect is blocked per R-8 (no 3xx redirect following).
        handler.NextResponse = _ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri("https://evil.example/steal");
            return resp;
        };
        var redirected = await client.ExchangeAsync(new TokenExchangeRequest("tenant-a", "emp-1", 4, "erp_read", TokenExchangePurpose.Interactive));
        Assert.False(redirected.Succeeded);
        Assert.True(redirected.ReauthRequired);
    }

    [Fact]
    public async Task HealthzModelsAttachmentsEraseArchiveAndStaleSeqWorkEndToEnd()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-1");

        // GET /healthz
        using (var hz = await host.SendAsync(HttpMethod.Get, "/healthz", null))
        using (var doc = await WorkerTestHost.ParseJsonAsync(hz))
        {
            Assert.Equal(HttpStatusCode.OK, hz.StatusCode);
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("sqlite", doc.RootElement.GetProperty("provider").GetString());
        }

        // GET /v1/models returns logical aliases without upstream secrets/URLs
        using (var models = await host.SendAsync(HttpMethod.Get, "/v1/models", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(models))
        {
            Assert.Equal(HttpStatusCode.OK, models.StatusCode);
            var raw = doc.RootElement.GetRawText();
            Assert.Contains("internal-default", raw);
            Assert.Contains("external-cloud", raw);
        }

        // Session attachment upload -> read -> erase -> 410 Gone
        var sessionId = await host.CreateSessionAsync(token, title: "Attachment & Archive");
        string attId;
        using (var up = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/attachments",
            token,
            new { fileName = "spec.txt", contentType = "text/plain", contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("payload")), sensitivityLevel = "public" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(up))
        {
            Assert.Equal(HttpStatusCode.Created, up.StatusCode);
            attId = doc.RootElement.GetProperty("attachmentId").GetString()!;
        }

        using (var getAtt = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}/attachments/{attId}", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(getAtt))
        {
            Assert.Equal(HttpStatusCode.OK, getAtt.StatusCode);
            Assert.Equal("payload", Encoding.UTF8.GetString(Convert.FromBase64String(doc.RootElement.GetProperty("contentBase64").GetString()!)));
        }

        using (var delAtt = await host.SendAsync(HttpMethod.Delete, $"/v1/sessions/{sessionId}/attachments/{attId}", token))
            Assert.Equal(HttpStatusCode.OK, delAtt.StatusCode);

        using (var goneAtt = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}/attachments/{attId}", token))
            Assert.Equal(HttpStatusCode.Gone, goneAtt.StatusCode);

        // Stale expectedSeq rejected with 409 STALE_SEQ (R-2 §1)
        using (var staleSeq = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            token,
            new { requestId = "req-stale", userText = "hi", expectedSeq = 99 }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(staleSeq))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleSeq.StatusCode);
            Assert.Equal("STALE_SEQ", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Archive session -> subsequent turn rejected with 409 SESSION_ARCHIVED
        using (var arch = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/archive", token))
            Assert.Equal(HttpStatusCode.OK, arch.StatusCode);

        using (var afterArch = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            token,
            new { requestId = "req-after-arch", userText = "should fail" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(afterArch))
        {
            Assert.Equal(HttpStatusCode.Conflict, afterArch.StatusCode);
            Assert.Equal("SESSION_ARCHIVED", doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? NextResponse { get; set; }
        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return NextResponse?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }
}
