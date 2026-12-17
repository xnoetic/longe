namespace Longe.Core;

/// <summary>R-16. One dependency: the depended-on application's identity and a version range.</summary>
public sealed record Requirement(string Target, VersionRange Range);

/// <summary>One application as the cross-application check sees it. <c>Deps</c> of an application with
/// an unresolved operation is the union of the in-use and pending packages' dependencies (R-18).</summary>
public sealed record DependencyNode(string Id, string State, bool Pending, Version3 Version,
    IReadOnlyList<Requirement> Deps, bool Dev)
{
    /// <summary>Enabled, or with an unresolved operation that may enable it (R-18).</summary>
    public bool Enabled => State == "active" || Pending;
}

/// <summary>The package an action would make enabled.</summary>
public sealed record DependencyCandidate(Version3 Version, IReadOnlyList<Requirement> Deps, bool Dev);

public sealed record DependencyVerdict(string Code, IReadOnlyList<string> Detail)
{
    public bool Ok => Code == "OK";
    internal static readonly DependencyVerdict Pass = new("OK", []);
}

/// <summary>R-16..R-21. Pure cross-application checks, decided together with the state change they
/// approve inside one cross-application critical section. Mapping: Formal.Dependencies.</summary>
public static class Dependencies
{
    /// <summary>R-16 (present). Active, nothing unresolved, the in-use version inside the range.</summary>
    public static bool Present(IReadOnlyList<DependencyNode> world, Requirement d) =>
        world.Any(b => b.Id == d.Target && b.State == "active" && !b.Pending && d.Range.Contains(b.Version));

    /// <summary>R-20 (awaitingRepair). The depended-on application is being repaired.</summary>
    public static bool AwaitingRepair(IReadOnlyList<DependencyNode> world, Requirement d) =>
        world.Any(b => b.Id == d.Target && b.State == "repair");

    // R-21 (devTarget). The depended-on application relies on developer mode and is enabled.
    private static bool DevTarget(IReadOnlyList<DependencyNode> world, Requirement d) =>
        world.Any(b => b.Id == d.Target && b.Enabled && b.Dev);

    /// <summary>R-17, R-21 (unmet). In the order the package lists them.</summary>
    public static IReadOnlyList<Requirement> Unmet(IReadOnlyList<DependencyNode> world, string id, DependencyCandidate p) =>
        p.Deps.Where(d => d.Target == id || !Present(world, d) || !p.Dev && DevTarget(world, d)).ToArray();

    /// <summary>R-18 (dependents). Enabled applications with a dependency on <paramref name="id"/>, in world order.</summary>
    public static IReadOnlyList<DependencyNode> Dependents(IReadOnlyList<DependencyNode> world, string id) =>
        world.Where(a => a.Id != id && a.Enabled && a.Deps.Any(d => d.Target == id)).ToArray();

    /// <summary>R-19, R-21 (refusing). Dependents that would not accept <paramref name="p"/>.</summary>
    public static IReadOnlyList<string> Refusing(IReadOnlyList<DependencyNode> world, string id, DependencyCandidate p) =>
        Dependents(world, id).Where(a => a.Deps.Any(d => d.Target == id && (!d.Range.Contains(p.Version) || p.Dev && !a.Dev)))
            .Select(a => a.Id).ToArray();

    // Mapping: edge. Both ends enabled, the first depends on the second.
    private static IEnumerable<string> Successors(IReadOnlyList<DependencyNode> world, string id)
    {
        var enabled = world.Where(n => n.Enabled).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (!enabled.Contains(id)) yield break;
        foreach (var target in world.Where(n => n.Id == id && n.Enabled).SelectMany(n => n.Deps).Select(d => d.Target)
                     .Distinct(StringComparer.Ordinal))
            if (enabled.Contains(target)) yield return target;
    }

    // Mapping: reach w |w| a a. A walk back to the start exists iff one of at most |w| edges does.
    private static bool OnCycle(IReadOnlyList<DependencyNode> world, string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(Successors(world, id));
        while (stack.Count > 0)
        {
            var next = stack.Pop();
            if (next == id) return true;
            if (!seen.Add(next)) continue;
            foreach (var s in Successors(world, next)) stack.Push(s);
        }
        return false;
    }

    /// <summary>R-21 (onCycle). Applications on a dependency cycle among enabled applications, in world order.</summary>
    public static IReadOnlyList<string> Cycle(IReadOnlyList<DependencyNode> world) =>
        world.Where(n => OnCycle(world, n.Id)).Select(n => n.Id).ToArray();

    // Mapping: turnOn, turnOff and apply.
    public static IReadOnlyList<DependencyNode> Activate(IReadOnlyList<DependencyNode> world, string id, DependencyCandidate p) =>
        world.Select(n => n.Id == id ? n with { State = "active", Pending = false, Version = p.Version, Deps = p.Deps, Dev = p.Dev } : n)
            .ToArray();

    public static IReadOnlyList<DependencyNode> Deactivate(IReadOnlyList<DependencyNode> world, string id, bool removed) =>
        world.Select(n => n.Id == id ? n with { State = removed ? "absent" : "disabled", Pending = false } : n).ToArray();

    /// <summary>R-17, R-19, R-21 (judge, activate). Install, upgrade, enable, restore and same-version
    /// reinstall. While M4-28 is open: this application's dependencies first, then its dependents, then cycles.</summary>
    public static DependencyVerdict JudgeActivation(IReadOnlyList<DependencyNode> world, string id, DependencyCandidate p)
    {
        var unmet = Unmet(world, id, p);
        if (unmet.Count > 0) return new("DEPENDENCY_UNMET", unmet.Select(d => d.Target).ToArray());
        var refusing = Refusing(world, id, p);
        if (refusing.Count > 0) return new("DEPENDED_ON", refusing);
        var cycle = Cycle(Activate(world, id, p));
        return cycle.Count > 0 ? new("DEPENDENCY_CYCLE", cycle) : DependencyVerdict.Pass;
    }

    /// <summary>R-18 (judge, deactivate). Disable and uninstall, whatever the target's own state.</summary>
    public static DependencyVerdict JudgeDeactivation(IReadOnlyList<DependencyNode> world, string id)
    {
        var dependents = Dependents(world, id);
        return dependents.Count == 0 ? DependencyVerdict.Pass : new("DEPENDED_ON", dependents.Select(a => a.Id).ToArray());
    }

    /// <summary>R-13, R-14, R-20, R-25 (recheck). An enabled application whose in-use package no longer
    /// passes admission goes to repair. Unresolved operations stay pending for R-5; nothing else changes.</summary>
    public static IReadOnlyList<DependencyNode> Recheck(IReadOnlyList<DependencyNode> world, Func<DependencyNode, bool> pass) =>
        world.Select(n => n.State == "active" && !n.Pending && !pass(n) ? n with { State = "repair" } : n).ToArray();
}
