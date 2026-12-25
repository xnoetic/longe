using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// #228, Host R-51..R-54, A-102, A-104. Real WiringCenter + LocalServer structured reference resolve tests.
public sealed partial class CenterScenarios
{
    [Fact]
    public async Task A104_ReferenceResolveRouteEnforcesWiringAuthAndServesReferencesJs()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks, notes) = (await Put(center, UserApp()), await Put(center, NotesApp()));
        var userLease = await center.OpenAsync(tasks);
        var providerLease = await center.OpenAsync(notes);

        var registry = ReferenceRegistry.Default.WithExtensions([
            new ReferenceKindSpec("note", "笔记", "longe://note/", ReferenceScope.Project, "笔记扩展指针", BuiltIn: false)
        ]);

        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0);
        WiringRoutes.Map(app, access, center);
        ReferenceRoutes.Map(app, center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var session = access.Exchange(access.Issue()!)!;

        using var client = new HttpClient { BaseAddress = new Uri(address) };

        // Unauthenticated HTTP POST to /api/references/resolve is rejected with 401.
        using (var unauth = new HttpRequestMessage(HttpMethod.Post, "/api/references/resolve")
        {
            Content = new StringContent("{\"uri\":\"longe://note/n1\"}", Encoding.UTF8, "application/json")
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(unauth)).StatusCode);
        }

        // Authenticated HTTP POST without a registered resolver fails closed to (MISSING).
        using (var authed = new HttpRequestMessage(HttpMethod.Post, "/api/references/resolve")
        {
            Content = new StringContent("{\"uri\":\"longe://note/n1\"}", Encoding.UTF8, "application/json")
        })
        {
            authed.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            authed.Headers.Add("Origin", address);
            authed.Headers.Add("X-Longe-Client", "ui");
            var resp = await client.SendAsync(authed);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("(MISSING)", body.GetProperty("code").GetString());
        }

        // Shared pure JS parser is served from the explicit allowlist.
        var jsResp = await client.GetAsync("/references.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        Assert.Contains("parseReferenceUri", await jsResp.Content.ReadAsStringAsync());

        // Real WiringCenter integration: before confirmation -> indistinguishable (MISSING).
        var bodyReq = new ReferenceRoutes.ResolveBody(
            Uri: "longe://note/n1",
            UserKey: tasks, UserGeneration: userLease.Generation,
            ProviderKey: notes, ProviderGeneration: providerLease.Generation,
            Interface: Reading,
            CallerProject: "p1", CallerSession: "s1", CallerIncognito: false,
            ModelMaxSensitivity: "internal");

        (ReferenceTargetObject Target, bool HasResourceGrant, bool IsPageOnlyProvider, ProviderRunState ProviderRun) Lookup(ParsedReference p) => (
            new ReferenceTargetObject(p.Id == "n1", p.Kind, "p1", "s1", false, SensitivityLevel.Internal, "标题", "正文"),
            true,
            true,
            ProviderRunState.Running);

        var beforeConfirmExisting = JsonSerializer.Serialize(ReferenceRoutes.ResolveViaWiring(center, bodyReq, Lookup, registry));
        var beforeConfirmMissing = JsonSerializer.Serialize(ReferenceRoutes.ResolveViaWiring(center, bodyReq with { Uri = "longe://note/none" }, Lookup, registry));
        Assert.Equal(beforeConfirmExisting, beforeConfirmMissing);
        Assert.Contains("(MISSING)", beforeConfirmExisting);

        // Confirm wiring while pure-page provider has NOT opened a ready page -> PROVIDER_STOPPED with action="open".
        center.ConfirmWiring(Between(center, tasks, notes));
        var userPage = center.AttendWiring(tasks, userLease.Generation, userLease.Token, _ => { });
        try
        {
            var stopped = ReferenceRoutes.ResolveViaWiring(center, bodyReq, Lookup, registry);
            Assert.Equal("providerStopped", stopped.Status);
            Assert.Equal("PROVIDER_STOPPED", stopped.Code);
            Assert.Equal("open", stopped.Action);
            Assert.Null(stopped.Content);

            // Stale provider generation collapses immediately to (MISSING).
            var staleGen = ReferenceRoutes.ResolveViaWiring(
                center, bodyReq with { ProviderGeneration = providerLease.Generation + 99 }, Lookup, registry);
            Assert.Equal("(MISSING)", staleGen.Code);

            // Provider opens ready page -> returns authorized card.
            var providerPage = center.AttendWiring(notes, providerLease.Generation, providerLease.Token, _ => { });
            center.ReadyWiring(providerPage);
            try
            {
                var ok = ReferenceRoutes.ResolveViaWiring(center, bodyReq, Lookup, registry);
                Assert.Equal("card", ok.Status);
                Assert.Equal("OK", ok.Code);
                Assert.Equal("标题", ok.Title);

                // Revoke wiring -> immediate collapse back to (MISSING).
                center.RevokeWiring(Between(center, tasks, notes));
                var revoked = ReferenceRoutes.ResolveViaWiring(center, bodyReq, Lookup, registry);
                Assert.Equal("(MISSING)", revoked.Code);
            }
            finally
            {
                center.LeaveWiring(providerPage);
            }
        }
        finally
        {
            center.LeaveWiring(userPage);
        }
    }
}
