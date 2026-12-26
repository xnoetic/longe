using Longe.Agent.Core.Ports;

namespace Longe.Agent.Memory;

// M11 (#215), D-102, D-107 #6, Memory R-1 §2, docs/memory-system.md §2.2, A-5, A-10.
// Desktop EgressTrustLevel mapping adapter unifying desktop model profiles with Longe.Agent.Core's
// sensitivity watermark contract:
// - Explicit user-configured `profile.EgressTrustLevel` ALWAYS takes precedence (e.g. a loopback
//   LiteLLM proxy explicitly downgraded to `external-byok`).
// - When unset: local practice or loopback endpoints (`!Profile.External || EffectiveBaseUrl().IsLoopback`)
//   default to `InternalOnly` (`Secret`); remote providers default to `ExternalByok` (`Public`).
// - Smart-routing GroupModel -> minimum trust level across all backing sources; GroupTask re-evaluates per actual Current source.

internal static class DesktopEgressTrustMapper
{
    internal static EgressTrustLevel? ParseWireTrust(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "external-byok" or "external_byok" or "externalbyok" => EgressTrustLevel.ExternalByok,
        "standard-cloud" or "standard_cloud" or "standardcloud" => EgressTrustLevel.StandardCloud,
        "internal-only" or "internal_only" or "internalonly" => EgressTrustLevel.InternalOnly,
        _ => null
    };

    internal static string FormatWireTrust(EgressTrustLevel level) => level switch
    {
        EgressTrustLevel.InternalOnly => "internal-only",
        EgressTrustLevel.StandardCloud => "standard-cloud",
        _ => "external-byok"
    };

    internal static EgressTrustLevel ResolveForProfile(ProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        // D-107 #6 / Probe D1: Explicit user override ALWAYS takes precedence, including on loopback endpoints.
        if (profile.EgressTrustLevel.HasValue)
            return profile.EgressTrustLevel.Value;

        try
        {
            if (profile.EffectiveBaseUrl().IsLoopback)
                return EgressTrustLevel.InternalOnly;
        }
        catch
        {
            return EgressTrustLevel.ExternalByok;
        }

        return EgressTrustLevel.ExternalByok;
    }

    internal static EgressTrustLevel ResolveForModel(IModel? model)
    {
        if (model is null)
            return EgressTrustLevel.ExternalByok;

        if (!model.Profile.External)
            return EgressTrustLevel.InternalOnly;

        if (model is RouteModel route)
            return ResolveForProfile(route.RouteProfile);

        if (model is GroupTask groupTask)
            return ResolveForProfile(groupTask.Current.RouteProfile);

        if (model is GroupModel groupModel)
        {
            var backing = groupModel.Sources;
            if (backing.Count == 0)
                return EgressTrustLevel.ExternalByok;

            var min = EgressTrustLevel.InternalOnly;
            foreach (var src in backing)
            {
                var trust = ResolveForProfile(src.RouteProfile);
                if (trust < min) min = trust;
            }
            return min;
        }

        return EgressTrustLevel.ExternalByok;
    }

    internal static SensitivityLevel MaxAllowedSensitivity(IModel? model) =>
        SensitivityPolicy.MaxAllowedSensitivityFor(ResolveForModel(model));
}
