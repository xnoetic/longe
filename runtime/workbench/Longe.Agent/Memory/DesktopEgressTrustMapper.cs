using Longe.Agent.Core.Ports;

namespace Longe.Agent.Memory;

// M11 (#215), D-102, Memory R-1 §2, docs/memory-system.md §2.2, A-5, A-10.
// Desktop EgressTrustLevel mapping adapter unifying desktop model profiles with Longe.Agent.Core's
// sensitivity watermark contract:
// - Local practice or loopback endpoints (!Profile.External || EffectiveBaseUrl().IsLoopback) -> InternalOnly (Secret).
// - External cloud providers -> ExternalByok (Public) by default, unless explicitly marked StandardCloud or InternalOnly.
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
        try
        {
            if (profile.EffectiveBaseUrl().IsLoopback)
                return EgressTrustLevel.InternalOnly;
        }
        catch
        {
            return EgressTrustLevel.ExternalByok;
        }

        return profile.EgressTrustLevel ?? EgressTrustLevel.ExternalByok;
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
