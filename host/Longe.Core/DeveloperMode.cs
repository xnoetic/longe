namespace Longe.Core;

/// <summary>R-47. What a start finds on disk about the switch.</summary>
public enum DeveloperModeStored { Missing, On, Off, Unreadable }

/// <summary>R-22, R-23, R-47. The developer-mode switch as a pure decision over all applications.
/// Mapping: Formal.DeveloperMode. Who may ask is established by authentication: only the owner's
/// management session counts as <c>owner</c>.</summary>
public static class DeveloperMode
{
    /// <summary>R-47, D-101 (boot). The mode a start reads: on for a profile that never chose, what the owner last
    /// chose otherwise, and closed when the record cannot be read.</summary>
    public static bool Boot(DeveloperModeStored stored) => stored is DeveloperModeStored.Missing or DeveloperModeStored.On;

    /// <summary>R-23 (busy). Applications relying on developer mode with an unresolved operation.</summary>
    public static IReadOnlyList<string> Busy(IReadOnlyList<DependencyNode> world) =>
        world.Where(n => n.Dev && n.Pending).Select(n => n.Id).ToArray();

    /// <summary>R-23 (closeOne). Disable enabled applications relying on developer mode, keeping content.
    /// Applications under repair stay under repair; others are unchanged.</summary>
    public static DependencyNode CloseOne(DependencyNode node) =>
        node.Dev && node.State == "active" ? node with { State = "disabled" } : node;

    /// <summary>R-22, R-23 (switch). Only a confirmed owner request changes the switch. Turning off is
    /// refused with PENDING while an application relying on it has an unresolved operation.</summary>
    public static (bool Mode, IReadOnlyList<DependencyNode> World, string Outcome, IReadOnlyList<string> Detail) Switch(
        bool mode, IReadOnlyList<DependencyNode> world, bool owner, bool confirmed, bool turnOn)
    {
        if (!owner || !confirmed) return (mode, world, "refused", []);
        if (turnOn) return (true, world, "done", []);
        var busy = Busy(world);
        return busy.Count > 0 ? (mode, world, "PENDING", busy) : (false, world.Select(CloseOne).ToArray(), "done", []);
    }

    /// <summary>R-22 third item (versionGate). The same version with other content reinstalls only
    /// while developer mode is on; identical content is not another package.</summary>
    public static string VersionGate(bool mode, Version3 current, Version3 candidate, bool sameDigest) =>
        current < candidate ? "upgrade" :
        candidate == current && !sameDigest && mode ? "replace" : "VERSION_CONFLICT";

    /// <summary>R-22 (reliesOnMode). Signed by the local development key or listing experimental
    /// interfaces. A trusted publisher's formal-only package does not, even when reinstalled in the mode.</summary>
    public static bool ReliesOnMode(Signer signer, IReadOnlyList<string> experimental) =>
        signer == Signer.Local || experimental.Count > 0;
}
