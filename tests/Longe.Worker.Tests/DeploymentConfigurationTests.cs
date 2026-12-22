using System.Net;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Longe.Worker.Tests;

// R-1, R-7, R-8. Outside Development a missing or malformed deployment setting stops startup.
public sealed class DeploymentConfigurationTests
{
    private static Dictionary<string, string?> Complete() => new()
    {
        ["LongeWorker:SqliteDbPath"] = "/data/worker.db",
        ["LongeWorker:MountedKeyFilePath"] = "/run/secrets/kek",
        ["LongeWorker:SigningKeyBase64"] = Convert.ToBase64String(new byte[32]),
        ["LongeWorker:TokenExchangeEndpointUrl"] = "https://sso.example.com/exchange",
        ["LongeWorker:TokenExchangeServiceAssertionToken"] = "assertion",
        ["LongeWorker:ModelEndpointUrl"] = "https://models.example.com/v1",
        ["LongeWorker:ByokTemplates:openai"] = "https://byok.example.com/v1"
    };

    private static WorkerOptions Apply(Dictionary<string, string?> settings, bool isDevelopment)
    {
        var options = new WorkerOptions();
        options.ApplyDeploymentSettings(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), isDevelopment);
        options.Auth.ValidateForStartup();
        return options;
    }

    [Fact]
    public void Production_CompleteSettings_AreApplied()
    {
        var options = Apply(Complete(), isDevelopment: false);
        Assert.True(options.KeyEncryption.IsProduction);
        Assert.Equal("/data/worker.db", options.Storage.SqliteDbPath);
        Assert.Equal("assertion", options.TokenExchange.ServiceAssertionToken);
        Assert.Equal("https://byok.example.com/v1", options.Models.ByokTemplates["OpenAI"].ToString());
        Assert.Equal(EgressTrustLevel.ExternalByok, options.Models.GlobalTrustLevel);
    }

    [Theory]
    [InlineData("SqliteDbPath", null)]
    [InlineData("MountedKeyFilePath", null)]
    [InlineData("SigningKeyBase64", null)]
    [InlineData("TokenExchangeServiceAssertionToken", null)]
    [InlineData("IsProduction", "yes")]
    [InlineData("IsProduction", "false")]
    [InlineData("ModelEndpointUrl", "not-a-url")]
    [InlineData("ModelEndpointUrl", "http://models.example.com/v1")]
    [InlineData("ModelEndpointTrustLevel", "secret")]
    [InlineData("TokenExchangeEndpointUrl", "sso")]
    [InlineData("TokenExchangeEndpointUrl", "https://169.254.169.254/latest")]
    [InlineData("ByokTemplates:openai", "")]
    [InlineData("EmbedSessionLifetimeSeconds", "5m")]
    [InlineData("PublicOrigin", "nope")]
    public void Production_MissingOrMalformedSetting_StopsStartup(string name, string? value)
    {
        var settings = Complete();
        settings[$"LongeWorker:{name}"] = value;
        var ex = Assert.Throws<InvalidOperationException>(() => Apply(settings, isDevelopment: false));
        Assert.Contains(name, ex.Message);
    }

    [Fact]
    public void Development_MayOmitSettings_ButMalformedOnesStillFail()
    {
        Assert.False(Apply([], isDevelopment: true).KeyEncryption.IsProduction);
        Assert.Throws<InvalidOperationException>(() => Apply(new() { ["LongeWorker:IsProduction"] = "yes" }, isDevelopment: true));
    }

    [Fact]
    public void Production_EnvironmentVariableMasterKey_StaysRefused()
    {
        var options = Apply(Complete(), isDevelopment: false);
        var ex = Assert.Throws<AgentCoreException>(() => WorkerKekProviderFactory.ResolveFromOptions(options.KeyEncryption, _ => "from-env"));
        Assert.Equal("PRODUCTION_ENV_KEK_FORBIDDEN", ex.Code);
    }

    [Theory]
    [InlineData("https://tools.example.com/mcp", true)]
    [InlineData("https://10.1.2.3/mcp", true)] // Enterprise intranet addresses are the normal case here.
    [InlineData("http://127.0.0.1:8080/mcp", true)]
    [InlineData("http://localhost:8080/mcp", true)]
    [InlineData("http://tools.example.com/mcp", false)]
    [InlineData("http://10.1.2.3/mcp", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    [InlineData("https://[fe80::1]/", false)]
    [InlineData("https://[::ffff:169.254.169.254]/", false)]
    [InlineData("https://[fd00:ec2::254]/", false)]
    [InlineData("https://metadata.google.internal/", false)]
    [InlineData("https://METADATA.google.internal./", false)]
    [InlineData("https://2852039166/", false)] // 169.254.169.254 as one number
    [InlineData("https://user:pw@tools.example.com/", false)]
    [InlineData("ftp://tools.example.com/", false)]
    [InlineData("", false)]
    public void R8_EndpointPolicy(string url, bool allowed) =>
        Assert.Equal(allowed, WorkerEndpointPolicy.Validate(url, out _) is not null);

    [Fact]
    public async Task R8_AdminCannotRegisterPlaintextOrMetadataEndpoints()
    {
        await using var s = await WorkerScenario.StartAsync();
        foreach (var endpointUrl in new[] { "http://tools.example.com/mcp", "https://169.254.169.254/mcp" })
        {
            (await s.AdminAsync(HttpMethod.Post, "enterprise-mcp/tools",
                new { toolName = "t", endpointUrl, description = "d", isWrite = false, defaultSensitivity = "internal" }, HttpStatusCode.BadRequest)).Dispose();
            (await s.AdminAsync(HttpMethod.Put, "model-pool/providers/p",
                new { templateId = "t", displayName = "p", endpointUrl, secretSlot = "", enabled = true }, HttpStatusCode.BadRequest)).Dispose();
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"token\"")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{\"token\":7}")]
    [InlineData("ABORT")]
    public async Task R8_TokenExchange_MalformedOrBrokenResponse_IsAFailureResult(string body)
    {
        await using var server = await LoopbackServer.StartAsync(async ctx =>
        {
            ctx.Response.ContentLength = body.Length + (body == "ABORT" ? 10 : 0);
            await ctx.Response.WriteAsync(body);
            await ctx.Response.Body.FlushAsync();
            if (body == "ABORT")
                ctx.Abort();
        });
        using var client = new HttpTokenExchangeClient(new TokenExchangeClientOptions { ExchangeEndpoint = new Uri(server.Url()) });
        var result = await client.ExchangeAsync(new TokenExchangeRequest("t", "a", 1, "tool", TokenExchangePurpose.Interactive, null));
        Assert.False(result.Succeeded);
    }
}
