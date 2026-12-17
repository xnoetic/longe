using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// D-43 / R-33 / S-65. Host /api/usage route boundary: requires X-Longe-Client: ui, models@1 lease,
// <= 64 KiB JSON body with strict whitelist, and revokes immediately on workbench disable.
public sealed partial class CenterScenarios
{
    [Fact]
    public async Task R33_Usage_route_enforces_ui_client_lease_size_limit_and_revocation()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, new BuiltinServices(home));
        await center.StartAsync();

        var withModels = Choose(center, Make("usage-desk", api: 2, data: 2, scopes: ["sessions@1", "agent@1", "models@1"]));
        var noModels = Choose(center, Make("usage-nomodels", api: 2, data: 2, scopes: ["sessions@1", "agent@1"]));
        await center.ApplyAsync(withModels);
        await center.ApplyAsync(noModels);

        var lease = await center.OpenAsync(withModels.Key);
        var noModelsLease = await center.OpenAsync(noModels.Key);

        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access,0);
        UsageRoutes.Map(app, center);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var ticket = access.Issue()!;
            var sessionToken = access.Exchange(ticket)!;
            var ownerToken = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));

            using var client = new HttpClient { BaseAddress = new Uri(address) };
            async Task<HttpResponseMessage> Post(string body, string? clientHeader = "ui", string? bearer = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/usage")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? sessionToken);
                req.Headers.Add("Origin", address);
                if (clientHeader != null) req.Headers.Add("X-Longe-Client", clientHeader);
                return await client.SendAsync(req);
            }

            // 1. Missing X-Longe-Client is unauthorized (401), and lg debug CLI is forbidden (403).
            var stateBody = JsonSerializer.Serialize(new { key = lease.Key, generation = lease.Generation, token = lease.Token, input = new { operation = "state" } });
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post(stateBody, clientHeader: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(stateBody, clientHeader: "lg", bearer: ownerToken)).StatusCode);

            // 2. Valid UI call returns all 13 providers and empty accounts.
            var ok = await Post(JsonSerializer.Serialize(new { key = lease.Key, generation = lease.Generation, token = lease.Token, operation = "usage", input = new { operation = "state" } }));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            using var okDoc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
            Assert.Equal(13, okDoc.RootElement.GetProperty("providers").GetArrayLength());
            Assert.Equal(0, okDoc.RootElement.GetProperty("accounts").GetArrayLength());

            // 3. Unknown envelope field is rejected with 400.
            var badEnvelope = await Post(JsonSerializer.Serialize(new { key = lease.Key, generation = lease.Generation, token = lease.Token, extra = 1, input = new { operation = "state" } }));
            Assert.Equal(HttpStatusCode.BadRequest, badEnvelope.StatusCode);

            // 4. Oversize body (> 64 KiB) is rejected with 413.
            var huge = "{\"key\":\"" + lease.Key + "\",\"generation\":1,\"token\":\"" + lease.Token + "\",\"input\":{\"operation\":\"state\",\"pad\":\"" + new string('x', 70000) + "\"}}";
            var tooLarge = await Post(huge);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);

            // 5. App without models@1 capability is denied.
            var noCap = await Post(JsonSerializer.Serialize(new { key = noModelsLease.Key, generation = noModelsLease.Generation, token = noModelsLease.Token, input = new { operation = "state" } }));
            Assert.Equal(HttpStatusCode.Forbidden, noCap.StatusCode);

            // 6. Invoking "usage" through the untrusted app channel is denied.
            await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(new ServiceRequest(lease.Key, lease.Generation, lease.Token, "usage", JsonSerializer.SerializeToElement(new { operation = "state" }))));

            // 7. Disabling workbench immediately revokes the lease for /api/usage.
            await center.ApplyAsync(Request(center, withModels.Key, "disable"));
            var revoked = await Post(JsonSerializer.Serialize(new { key = lease.Key, generation = lease.Generation, token = lease.Token, input = new { operation = "state" } }));
            Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
