namespace Longe.Core;

/// <summary>R-22. The identity was verified before comparing versions. See Formal.LocalPackage.</summary>
public static class LocalPackage
{
    public static string VersionGate(Version3 current, Version3 candidate, bool sameDigest) =>
        current < candidate ? "upgrade" :
        candidate == current && !sameDigest ? "replace" : "VERSION_CONFLICT";
}
