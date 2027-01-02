using System.Text.Json;

namespace Longe.Core;

// R-1..R-5. Only the explicit initializer allocates a fresh profile. A missing or unreadable
// registry is not a fresh profile. The signed package, pending operation, counters and receipts
// are committed by a single atomic file replacement, separate from user content.
public sealed record Draft(int Schema, string Identity, string Text, long Revision)
{
    public static Draft Empty(string identity) => new(1, identity, "", 0);
    internal bool ReadableBy(string identity) => Schema == 1 && Identity == identity &&
        Text is { Length: <= 24000 } && Revision is >= 0 and < Registry.MaxInteger;
}

public sealed record Intent(Receipt Operation, string SourceState, string SourceHash, string DraftHash,
    // R-18, R-21. While unresolved the candidate may become the enabled package: what it requires,
    // one "packageId@publisher >=a <b" per line.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Requires = null,
    // D-131. Accept an outstanding intent written by older hosts. Never use this field in a decision.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    [property: System.Text.Json.Serialization.JsonPropertyName("dev")]
    bool LegacyDev = false);

public sealed record Registry(
    int Schema, string Identity, string State, long Revision, long Generation, SignedBundle? Active,
    Intent? Pending, Receipt[] Receipts, SignedBundle? Recovery = null,
    // R-33. The interfaces the package on record opens and wants, each with the revision it started at.
    // Absent when it declares none, so records of earlier packages read and write as before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    WiringClaims? Wiring = null)
{
    internal const long MaxInteger = 9007199254740991L; // JSON numbers crossing the browser boundary.
    public static Registry NewProfile(string identity) =>
        new(1, identity, "fresh", 0, 0, null, null, []);

    // R-31, R-33. This record as wiring sees it. Whether anything is there to answer is not recorded.
    internal WiringNode Node(string fingerprint, bool serving = false) =>
        new(Identity,State,Pending != null,serving,Generation,Revision,fingerprint,Wiring,
            Receipts.LastOrDefault(x => x is { Action:"uninstall",Phase:"applied" })?.Revision ?? 0);

    internal static string HashCopy(SignedBundle? bundle) =>
        VerifiedPackage.Hash(JsonSerializer.SerializeToUtf8Bytes(bundle, CoreJsonContext.Strict.SignedBundle));

    internal bool Valid(string identity)
    {
        if (Schema != 1 || Identity != identity || Lifecycle.Startup(State) == "diagnostics" ||
            Revision is < 0 or >= MaxInteger || Generation < 0 || Generation > Revision ||
            Receipts is null || Receipts.LongLength != Revision ||
            (State is "fresh" or "removed") && (Active is not null || Recovery is not null) ||
            (State is "active" or "disabled") && Generation == 0 ||
            Wiring is { } claims && (State is "fresh" or "removed" || !claims.Valid(Revision)))
            return false;

        long rev = 0;
        long generation = 0;
        var state = "fresh";
        var seen = new HashSet<(string, string)>();
        foreach (var receipt in Receipts)
        {
            // R-13, R-25. A repair reason belongs only to the Host's damage receipt.
            if (receipt?.Reason is { } reason && (receipt.Action != "damage" || reason.Length is 0 or > 40)) return false;
            // R-15, D-74 second point. A recorded data version belongs only to an uninstall receipt.
            if (receipt?.Data is { } kept && (receipt.Action != "uninstall" || kept is < 1 or > 1_000_000)) return false;
            // R-34. Only an install that took effect takes over, and only for the application itself. The generation
            // here is the one before this receipt.
            if (receipt?.Takeover is { } taken && (receipt.Phase != "applied" || !Longe.Core.Wiring.Installs(receipt.Action,generation) ||
                taken.Length == 0 || !taken.All(c => c is { Valid:true } && c.Provider == identity))) return false;
            if (receipt is null || receipt.RequestId is null || receipt.Fingerprint is not { Length: 64 } ||
                !seen.Add((receipt.Actor,receipt.RequestId)) || receipt.Revision != ++rev ||
                receipt.Phase is not ("applied" or "failed" or "voided")) return false;
            if (receipt.Phase == "voided")
            {
                // R-10. A voided user request never ran: state and generation stay as they were.
                if (receipt is not { Actor:"user", Code:"VOIDED" } || receipt.Generation != generation) return false;
                continue;
            }
            var success = receipt.Phase == "applied";
            // D-9. Read the first receipt of a pre-D-9 profile without admitting bootstrap as a command.
            var initial = rev == 1 && identity == PreviousProfile.Identity &&
                receipt is { Action:"bootstrap", Actor:"host" };
            var next = initial ? Lifecycle.Transition(state,"install","user",success) :
                Lifecycle.Transition(state,receipt.Action,receipt.Actor,success);
            if (next == null || (receipt.Code == "OK") != success || receipt.Code == "VOIDED") return false;
            generation = Lifecycle.Advance(generation,next,success);
            if (receipt.Generation != generation) return false;
            state = next;
        }
        // Replaying from "fresh" also proves that a fresh record holds voided receipts only.
        if (Generation != generation || State != state) return false;
        if (Pending == null) return true;
        var p = Pending.Operation;
        return p != null && p.RequestId is { Length: 32 } && p.Fingerprint is { Length: 64 }
            && !seen.Contains((p.Actor,p.RequestId)) && p.Code == "PENDING"
            && p.Phase is "probing" or "draining" or "checking" or "reconciling"
            && Lifecycle.Transition(State,p.Action,p.Actor,true) != null;
    }

    internal bool CanReconcile(Intent intent) =>
        intent.SourceState == State && intent.SourceHash == HashCopy(Active)
        && intent.Operation.Generation == Generation && intent.Operation.Revision == Revision;
}
