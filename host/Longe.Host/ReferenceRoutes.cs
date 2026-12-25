using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Longe.Core;

namespace Longe.Host;

// #228, Host R-51..R-54. Structured read-only reference resolution channel via WiringCenter.
// Strictly forbids Bash CLI resolution and guarantees unauthorized/nonexistent indistinguishability.
internal static class ReferenceRoutes
{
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
        app.MapPost("/api/references/resolve", (ResolveBody input) =>
            Results.Json(ResolveViaWiring(center, input, resolver: null)));
    }

    internal static ReferenceResolveResponse ResolveViaWiring(
        ApplicationCenter center,
        ResolveBody input,
        Func<ParsedReference, (ReferenceTargetObject Target, bool HasResourceGrant, bool IsPageOnlyProvider, ProviderRunState ProviderRun)>? resolver,
        ReferenceRegistry? registry = null)
    {
        var parsed = ReferenceParser.ParseUri(input.Uri, registry);
        if (!parsed.Ok || parsed.Reference is not { } reference)
            return new("missing", ReferencePolicy.MissingPlaceholder);

        if (string.IsNullOrEmpty(input.UserKey) || string.IsNullOrEmpty(input.ProviderKey) || string.IsNullOrEmpty(input.Interface))
            return new("missing", ReferencePolicy.MissingPlaceholder);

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

        return ReferencePolicy.ToResponse(reference, ctx, entry.Target, input.Full);
    }
}
