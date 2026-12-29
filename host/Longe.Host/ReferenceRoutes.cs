using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Longe.Core;

namespace Longe.Host;

// #228, Host R-56..R-59. Structured read-only reference resolution channel via WiringCenter.
// Strictly forbids Bash CLI resolution and guarantees unauthorized/nonexistent indistinguishability.
internal static class ReferenceRoutes
{
    // This wire shape cannot select a provider, project, caller permissions or a trust level.
    // R-59. A missing part of the lease is an unprivileged request. Keep strict rejection of
    // unknown JSON fields (including attempts to supply a scope or sensitivity limit).
    internal sealed record PointerRequest(string? Key=null, long Generation=0, string? Token=null,
        string? Session=null, string? Uri=null, bool Full=false, long? AcceptedSeq=null);

    internal sealed record PointerPayload(string Session, string Uri, bool Full, long? AcceptedSeq=null);
    internal sealed record ResolveBody(
        string? Uri,
        bool Full = false,
        string? UserKey = null,
        long UserGeneration = 0,
        string? ProviderKey = null,
        long ProviderGeneration = 0,
        string? Interface = null,
        string? CallerProject = null,
        string? CallerSession = null,
        bool CallerIncognito = false,
        string? ModelMaxSensitivity = null);

    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        app.MapPost("/api/references/resolve", async (PointerRequest input, HttpRequest request, CancellationToken cancellation) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            if (input.Key is {Length:>0} key && input.Generation>0 && input.Token is {Length:64} token &&
                input.Session is {Length:>0} session && input.Uri is {Length:>0} uri)
            {
                var body=JsonSerializer.SerializeToElement(new PointerPayload(session,uri,input.Full,input.AcceptedSeq),HostJsonContext.Strict.PointerPayload);
                try
                {
                    return LocalServer.JsonValue(await center.ResolveReferenceAsync(new(key,input.Generation,token,"resolveReference",body),cancellation));
                }
                catch (HostError) { /* A stale lease carries no evidence that the target still exists. */ }
            }
            return LocalServer.JsonValue(new ReferenceResolveResponse("missing",ReferencePolicy.MissingPlaceholder));
        });
    }

    internal static ReferenceResolveResponse ResolveViaWiring(
        ApplicationCenter center,
        ResolveBody input,
        Func<ParsedReference, (ReferenceTargetObject Target, bool HasResourceGrant, bool IsPageOnlyProvider, ProviderRunState ProviderRun)>? resolver,
        ReferenceRegistry? registry = null)
    {
        var reg = registry ?? ReferenceRegistry.Default;
        var parsed = ReferenceParser.ParseUri(input.Uri, reg);
        if (!parsed.Ok || parsed.Reference is not { } reference)
            return new("missing", ReferencePolicy.MissingPlaceholder);
        if (!reg.TryGet(reference.Kind, out var spec) || spec is null)
            return new("missing", ReferencePolicy.MissingPlaceholder);

        if (string.IsNullOrEmpty(input.UserKey) || string.IsNullOrEmpty(input.ProviderKey) || string.IsNullOrEmpty(input.Interface))
            return new("missing", ReferencePolicy.MissingPlaceholder);

        if (spec.Owner is not null)
        {
            var providerApp = center.State().Applications.FirstOrDefault(a =>
                string.Equals(a.Key, input.ProviderKey, StringComparison.Ordinal));
            if (providerApp is null || !spec.MatchesProvider(providerApp.Id, providerApp.Installation.Fingerprint))
                return new("missing", ReferencePolicy.MissingPlaceholder);
        }

        var status = center.CheckReferenceWiring(
            input.UserKey, input.ProviderKey, input.Interface, input.UserGeneration, input.ProviderGeneration);
        var wiringAuth = status switch
        {
            WiringStatus.Usable or WiringStatus.Stopped => WiringAuthState.Active,
            WiringStatus.Reconfirm => WiringAuthState.StaleGen,
            _ => WiringAuthState.Revoked
        };
        if (wiringAuth != WiringAuthState.Active)
            return new("missing", ReferencePolicy.MissingPlaceholder);

        var maxSens = SensitivityPolicy.TryParseTag(input.ModelMaxSensitivity) ?? SensitivityLevel.Public;
        if (resolver is null)
            return new("missing", ReferencePolicy.MissingPlaceholder);

        var entry = resolver(reference);
        var providerRun = status == WiringStatus.Stopped
            ? (entry.IsPageOnlyProvider ? ProviderRunState.PageClosed : ProviderRunState.WorkerDown)
            : entry.ProviderRun;
        var ctx = new ReferenceAccessContext(
            CallerProject: input.CallerProject ?? "",
            CallerSession: input.CallerSession ?? "",
            CallerIncognito: input.CallerIncognito,
            ModelMaxSensitivity: maxSens,
            SessionWatermark: SensitivityLevel.Public,
            HasResourceGrant: entry.HasResourceGrant,
            Wiring: wiringAuth,
            ProviderRun: providerRun,
            IsPageOnlyProvider: entry.IsPageOnlyProvider);

        return ReferencePolicy.ToResponse(reference, ctx, entry.Target, input.Full, reg);
    }
}
