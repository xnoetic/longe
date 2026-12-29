namespace Longe.Core;

/// <summary>The pure decisions shared by HostService and formal replay. See R-1..R-5.</summary>
public static class Lifecycle
{
    public static string Startup(string? state) => state switch
    {
        "fresh" or "active" or "disabled" or "removed" or "repair" => "management",
        _ => "diagnostics"
    };

    // D-27 / R-9. Launching Longe may prepare one explicitly designated bundled application.
    // Installing it still requires the same signed preview, trial, generation and receipt.
    public static string Home(string? state, bool trusted, bool running) => (state, trusted, running) switch
    {
        ("fresh", true, false) => "prepare",
        ("active", true, true) => "open",
        _ => "management"
    };

    // R-44, D-100. Longe installs another bundled application by itself only while the workbench is open, and
    // only one that was never installed. It authorizes the same trial flow as "prepare", once.
    public static bool Beside(string home, string? state, bool trusted) => home == "open" && state == "fresh" && trusted;

    // R-1/R-2. A null target is an unauthorized command, not an unsuccessful attempt.
    public static string? Transition(string state, string action, string actor, bool ok)
    {
        var target = (state, action, actor) switch
        {
            ("fresh", "install", "user") => "active",
            ("active", "damage", "host") => "repair",
            ("active", "upgrade", "user") => "active",
            // R-22. Same-version replacement in developer mode: trial, receipt and a new generation.
            ("active", "replace", "user") => "active",
            ("active", "disable", "user") => "disabled",
            ("active" or "disabled" or "repair", "uninstall", "user") => "removed",
            ("disabled", "enable", "user") => "active",
            ("removed", "reinstall", "user") => "active",
            ("repair", "restore", "user") => "active",
            _ => null
        };
        if (target is null || ok) return target;
        return state == "fresh" ? "repair" : state;
    }

    // R-2. Verification supplies the first four facts. The ready signal is from a separate trial.
    internal static bool Preflight(bool identity, bool signature, bool digest, bool compatible) =>
        identity && signature && digest && compatible;

    public static bool Eligible(bool identity, bool signature, bool digest, bool compatible, bool ready) =>
        Preflight(identity, signature, digest, compatible) && ready;

    // R-3. Never reuse an old epoch, even for a restore to a numerically lower version.
    public static long Advance(long generation, string? target, bool ok)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        return ok && target == "active" ? checked(generation + 1) : generation;
    }

    // R-7. The process authorizes each call at the target, never by matching generation alone.
    public static bool CanCall(bool issued, bool identity, bool generation, bool live, bool allowed) =>
        issued && identity && generation && live && allowed;

    // R-4/R-5. Look up an operation identity BEFORE checking the submitted snapshot.
    public static string RequestGate(string seen, bool busy, bool sameRevision, bool sameGeneration) => seen switch
    {
        "sameReceipt" => "replay",
        "samePending" => "reconcile",
        "newRequest" when busy => "reconcile",
        "newRequest" => sameRevision && sameGeneration ? "execute" : "stale",
        _ => "reject"
    };

    // R-10. Mapping: voidGate. Voiding is allowed on exactly the facts that would let the
    // original request execute, so the void and a late original are mutually exclusive.
    public static string VoidGate(string seen, bool busy, bool sameRevision, bool sameGeneration) => seen switch
    {
        "sameReceipt" => "replay",
        "samePending" => "reconcile",
        "newRequest" when busy => "reconcile",
        "newRequest" => sameRevision && sameGeneration ? "void" : "expired",
        _ => "reject"
    };
}
