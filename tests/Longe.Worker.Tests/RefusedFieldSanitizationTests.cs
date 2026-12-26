using System.Net;
using System.Text;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Sessions;
using Microsoft.AspNetCore.Http;

namespace Longe.Worker.Tests;

// Issue #282 (related to #227), Worker R-8.
// Verifies that Worker's HTTP model client inspects 400/422 bodies through RefusedFieldFallback
// with a strict 4 KiB bound, returning only closed field kinds and booleans, and NEVER leaking
// upstream error prose or endpoint URLs into client-visible AgentCoreException instances.
public sealed class RefusedFieldSanitizationTests
{
    private const string SecretToken = "UPSTREAM_RAW_ERROR_TOKEN_9A7B";
    private const string InternalUrl = "http://10.99.88.77:8443/internal-proxy/v1";

    [Theory]
    [InlineData(400, """{"error":{"message":"litellm.UnsupportedParamsError: anthropic does not support parameters: ['stream_options'], for model=claude (UPSTREAM_RAW_ERROR_TOKEN_9A7B http://10.99.88.77:8443/internal-proxy/v1)"}}""")]
    [InlineData(422, """{"detail":[{"type":"extra_forbidden","loc":["body","messages",0,"content",0,"cache_control"],"msg":"Extra inputs are not permitted (UPSTREAM_RAW_ERROR_TOKEN_9A7B http://10.99.88.77:8443/internal-proxy/v1)"}]}""")]
    [InlineData(400, """{"error":{"message":"Unsupported value: 'reasoning_effort' does not support 'xhigh' (UPSTREAM_RAW_ERROR_TOKEN_9A7B)"}}""")]
    public async Task R8_Http400And422_NeverLeakUpstreamBodyOrEndpointUrlIntoAgentCoreException(int statusCode, string upstreamBody)
    {
        await using var server = await LoopbackServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(upstreamBody);
        });

        using var client = new HttpRoutedModelClient();
        var endpoint = new Uri(server.Url("/v1/model-gateway"));
        var ex = await Assert.ThrowsAsync<AgentCoreException>(() => client.CompleteRoutedAsync(
            new CoreModelRequest("s1", "t1", "alias", SensitivityLevel.Public, "sys", [new CoreModelMessage("user", "hi")], []),
            new ModelCallRoute(endpoint, "claude-test"),
            static (_, _) => Task.CompletedTask));

        Assert.Equal($"MODEL_HTTP_{statusCode}", ex.Code);
        var rendered = ex.Code + "\n" + ex.Message + "\n" + ex;
        Assert.DoesNotContain(SecretToken, rendered);
        Assert.DoesNotContain(InternalUrl, rendered);
        Assert.DoesNotContain("stream_options", rendered);
        Assert.DoesNotContain("cache_control", rendered);
        Assert.DoesNotContain("127.0.0.1", rendered);
        Assert.DoesNotContain(endpoint.Port.ToString(), rendered);
    }

    [Fact]
    public async Task R8_InspectRefusalAsync_ReturnsClosedFieldsAndBoolOnly_AndEnforces4KiBBound()
    {
        // 400 naming stream_options -> closed enum + true
        using var r400 = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                $"Unsupported parameter: 'stream_options' ({SecretToken} {InternalUrl})",
                Encoding.UTF8,
                "application/json")
        };
        var p400 = await HttpRoutedModelClient.InspectRefusalAsync(r400, CancellationToken.None);
        Assert.True(p400.Matched);
        Assert.Equal([RefusedFieldKind.StreamOptions], p400.Fields);

        // 422 naming cache_control -> closed enum + true
        using var r422 = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"detail":[{"type":"extra_forbidden","loc":["body","messages",0,"cache_control"],"msg":"Extra inputs are not permitted"}]}""",
                Encoding.UTF8,
                "application/json")
        };
        var p422 = await HttpRoutedModelClient.InspectRefusalAsync(r422, CancellationToken.None);
        Assert.True(p422.Matched);
        Assert.Equal([RefusedFieldKind.CacheControl], p422.Fields);

        // Oversized body (> 4 KiB) with refusal field past 4 KiB -> bounded read ignores it
        var pastBound = new string('a', RefusedFieldFallback.MaxErrorBodyBytes + 256) + " Unsupported parameter: 'stream_options'";
        using var rBig = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(pastBound, Encoding.UTF8, "text/plain")
        };
        var pBig = await HttpRoutedModelClient.InspectRefusalAsync(rBig, CancellationToken.None);
        Assert.False(pBig.Matched);
        Assert.Empty(pBig.Fields);

        // Refused value -> false
        using var rValue = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("Unsupported value: 'reasoning_effort' does not support 'xhigh'", Encoding.UTF8, "text/plain")
        };
        var pValue = await HttpRoutedModelClient.InspectRefusalAsync(rValue, CancellationToken.None);
        Assert.False(pValue.Matched);
        Assert.Empty(pValue.Fields);

        // Non-400/422 status -> false even when body names a droppable field
        using var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("Unsupported parameter: 'stream_options'", Encoding.UTF8, "text/plain")
        };
        var p429 = await HttpRoutedModelClient.InspectRefusalAsync(r429, CancellationToken.None);
        Assert.False(p429.Matched);
        Assert.Empty(p429.Fields);
    }
}
