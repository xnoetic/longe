using System.Text.Json;

namespace Longe.Core;

public sealed partial class HostService
{
    private static string Hash<T>(T value)
    {
        var info = CoreJsonContext.Strict.GetTypeInfo(typeof(T)) as System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>
            ?? throw new NotSupportedException($"Type '{typeof(T).FullName}' is not registered in CoreJsonContext.");
        return VerifiedPackage.Hash(JsonSerializer.SerializeToUtf8Bytes(value, info));
    }

    private static bool LowerHex(string? s, int length) =>
        s != null && s.Length == length && s.All(char.IsAsciiHexDigitLower);

    internal static string Fingerprint(Command command) => Hash(command);

    internal static void RequireWellFormed(Command? input)
    {
        if (input == null || !LowerHex(input.RequestId,32) || input.Action is not { Length: > 0 and <= 32 } ||
            (input.Digest != null && !LowerHex(input.Digest,64))) throw new HostError("BAD_INPUT",400);
    }

    private void Publish(Registry r)
    {
        // Leave enough room for a final receipt and one retained app copy. Never produce
        // a record larger than this reader will accept, even on a long-lived debug profile.
        if (!r.Valid(source.Identity) || JsonSerializer.SerializeToUtf8Bytes(r,CoreJsonContext.Strict.Registry).Length >
            RegistryLimit - (r.Pending == null ? 0 : 2 * 1024 * 1024))
            throw new HostError("UNAVAILABLE",503);
        Store(DevelopmentProfile.Registry,r);
    }

    private static (string Seen, Receipt? Previous) Lookup(Registry r, Command command, string fingerprint)
    {
        bool Matches(Receipt item) => item.Actor == "user" && item.RequestId == command.RequestId;
        var found = r.Receipts.LastOrDefault(Matches);
        var pending = r.Pending?.Operation;
        var previous = found ?? (pending != null && Matches(pending) ? pending : null);
        var seen = previous == null ? "newRequest" : previous.Fingerprint != fingerprint ?
            "conflict" : found != null ? "sameReceipt" : "samePending";
        return (seen,previous);
    }

    // R-4. This lookup deliberately precedes validating the *current* activation and revision.
    // A lost reply must be recoverable even after upgrades, uninstall, restart or a failed trial.
    // A voided request (R-10) is found here too, so a late original only replays its void receipt.
    private static Receipt? Existing(Registry r, Command command, string fingerprint)
    {
        var (seen,previous) = Lookup(r,command,fingerprint);
        return Lifecycle.RequestGate(seen,r.Pending != null,command.Revision == r.Revision,
            command.Generation == r.Generation) switch
        {
            "execute" => null,
            "replay" => previous,
            "reconcile" => previous ?? throw new HostError("PENDING"),
            "stale" => throw new HostError("STALE"),
            _ => throw new HostError("CONFLICT")
        };
    }

    private Intent Begin(Registry r, Draft draft, string actor, string action, string requestId,
        string fingerprint, VerifiedPackage? package, int? data = null)
    {
        var phase = package != null ? "probing" : action is "disable" or "uninstall" ? "draining" : "checking";
        var operation = new Receipt(actor,requestId,fingerprint,action,phase,"PENDING",
            package?.Version,package?.Digest,r.Generation,r.Revision,Data:data);
        var intent = new Intent(operation,r.State,Registry.HashCopy(r.Active),Hash(draft),
            package == null ? null : Requirements(package.Requires),package?.ReliesOnMode ?? false);
        Publish(r with { Pending=intent });
        return intent;
    }

    // R-2..R-5. Every callback, including a *negative* ready response, goes through this check.
    // Old browser windows keep an inert copy. All calls into the profile require the live generation.
    private Receipt Finish(Intent intent, VerifiedPackage? candidate, bool ok, string reason, string? cause = null,
        Func<WiringNode,WiringConsent[]>? takeover = null)
    {
        var r = Required();
        if (r.Pending != intent || !r.CanReconcile(intent) || Hash(ReadDraft()) != intent.DraftHash)
            throw new HostError("STALE");
        var operation = intent.Operation;
        var target = Lifecycle.Transition(r.State,operation.Action,operation.Actor,ok)
            ?? throw new HostError("INVALID_COMMAND");
        if (ok && target == "active" && (candidate == null || operation.Digest != candidate.Digest ||
            operation.TargetVersion != candidate.Version)) throw new HostError("BAD_PACKAGE");

        var receipt = operation with
        {
            Phase=ok ? "applied" : "failed", Code=ok ? "OK" : reason,
            Generation=Lifecycle.Advance(r.Generation,target,ok), Revision=checked(r.Revision + 1),
            Reason=operation.Action == "damage" ? cause : null
        };
        var copy = !ok ? r.Active : target switch
        {
            "active" => candidate!.Bundle,
            "disabled" => r.Active,
            _ => null
        };
        // R-33. The declarations change in the same write as the package. An uninstall clears them, and that
        // write alone ends every consent. A repaired or disabled application keeps what it declared.
        var claims = !ok ? r.Wiring : target switch
        {
            "active" => Wiring.Carry(r.Wiring,candidate!.Application,receipt.Revision),
            "removed" => null,
            _ => r.Wiring
        };
        // R-34. What this install takes over is part of its receipt, so both are committed or neither is.
        if (ok && takeover?.Invoke(new WiringNode(source.Identity,target,false,false,receipt.Generation,receipt.Revision,
                source.Fingerprint,claims)) is { Length: > 0 } taken)
            receipt = receipt with { Takeover=taken };
        Publish(r with
        {
            Wiring=claims,
            State=target, Active=copy, Pending=null, Revision=receipt.Revision,
            // R-2. Only keep a separately verified recovery copy. Uninstall forgets both payloads.
            Recovery=target == "removed" ? null : ok && target == "active" ?
                (operation.Action is "upgrade" or "replace" ? r.Active : copy) : r.Recovery,
            Generation=receipt.Generation, Receipts=[..r.Receipts,receipt]
        });
        return receipt;
    }

    private async Task<Receipt> TrialAsync(Intent intent, VerifiedPackage candidate, Draft draft, Commit? commit)
    {
        // Process launch/IO errors of uncertain outcome leave the durable intent for reconciliation.
        // R-38. Only here is a candidate's worker started once. The startup re-check never starts one.
        var ready = await probe.StartAsync(candidate,draft) &&
            (candidate.Application?.Worker == null || background != null && await background(candidate));
        Receipt Complete(Func<WiringNode,WiringConsent[]>? takeover)
        {
            lock (gate) return Finish(intent,candidate,candidate.CanActivate(ready),"NOT_READY",takeover:takeover);
        }
        return commit == null ? Complete(null) : commit(Complete);
    }

    /// <summary>R-34, R-36. Wraps the write that ends a trial, so the caller can hold the cross-application
    /// lock around it and add what the install takes over.</summary>
    internal delegate Receipt Commit(Func<Func<WiringNode,WiringConsent[]>?,Receipt> finish);

    // A-12. Take data and the chosen payload from one view. No window can swap in a second
    // payload or reuse an old successful trial after an intervening edit.
    internal (VerifiedPackage Package,Draft Copy) TrialSource(Command input, VerifiedPackage? selected)
    {
        lock (gate)
        {
            var r = Required();
            if (input.Revision != r.Revision || input.Generation != r.Generation) throw new HostError("STALE");
            var plan = Prepare(r,input.Action,Installed(r),selected);
            if (!plan.Offer.Allowed) throw new HostError(plan.Offer.Code,409,plan.Offer.Detail);
            if (plan.Candidate == null || input.Digest != plan.Offer.Digest) throw new HostError("STALE");
            return (plan.Candidate,ReadDraft());
        }
    }

    // R-21. `crossCheck` decides the cross-application rules inside this same update, after this
    // application's own checks and before the intent is published. The caller holds the
    // cross-application lock until this method returns its task.
    internal async Task<Receipt> ApplyAsync(Command input, VerifiedPackage? selected = null,
        Func<Draft,bool>? verifyTrial = null, Func<string,VerifiedPackage?,HostError?>? crossCheck = null,
        Commit? commit = null)
    {
        Intent intent;
        VerifiedPackage? candidate;
        Draft draft;
        lock (gate)
        {
            RequireWellFormed(input);
            var r = Required();
            var fingerprint = Hash(input);
            var replay = Existing(r,input,fingerprint);
            if (replay != null)
                return replay.Code == "PENDING" ? Outstanding(r,Content())! : replay;
            // R-27. After the replay above, so a lost reply is still answered while paused.
            storage?.Require(StorageWork.Change);
            draft = ReadDraft();
            var installed = Installed(r);
            if (r.State == "active" && installed == null) throw new HostError("READ_ONLY");
            var plan = Prepare(r,input.Action,installed,selected);
            if (!plan.Offer.Allowed) throw new HostError(plan.Offer.Code,409,plan.Offer.Detail);
            if (plan.Offer.Digest != input.Digest) throw new HostError("STALE");
            candidate = plan.Candidate;
            if (crossCheck?.Invoke(input.Action,candidate) is { } refused) throw refused;
            // The owner reports whether its page opened. This is never used as evidence of
            // package identity, permission, or validity of the current installation.
            var pageReady = candidate == null || verifyTrial == null || verifyTrial(draft);
            // R-15, D-74 second point. Uninstalling records the data version of the content it leaves.
            var data = input.Action == "uninstall" ? installed?.Contract.Data ??
                VerifiedPackage.DataVersion(r.Active ?? r.Recovery,source.Facts().Contracts) : null;
            intent = Begin(r,draft,"user",input.Action,input.RequestId,fingerprint,candidate,data);
            // Draft operations are synchronous under this gate. No outstanding writer can
            // outlive deactivation. The next write must see the new state and generation.
            if (candidate == null) return Finish(intent,null,true,"OK");
            if (!pageReady) return Finish(intent,candidate,false,"NOT_READY");
        }
        return await TrialAsync(intent,candidate,draft,commit);
    }

    // R-10, S-4. Mapping: voidGate. Decided under the same gate as Existing and Begin, so the
    // original request either was accepted first (answer its receipt) or finds this void receipt
    // when it arrives late. Never both. A single "not found" in the window is not evidence: the
    // journal is read here, in the same exclusive update that records the void.
    internal Receipt Void(Command input)
    {
        lock (gate)
        {
            RequireWellFormed(input);
            var r = Required();
            var fingerprint = Hash(input);
            var (seen,previous) = Lookup(r,input,fingerprint);
            switch (Lifecycle.VoidGate(seen,r.Pending != null,input.Revision == r.Revision,
                input.Generation == r.Generation))
            {
                case "void":
                    storage?.Require(StorageWork.Change);
                    break;
                case "replay":
                    return previous!;
                case "reconcile":
                    return previous != null ? Outstanding(r,Content())! : throw new HostError("PENDING");
                case "expired":
                    // The confirmation can no longer execute: the revision never goes back.
                    throw new HostError("STALE");
                default:
                    throw new HostError("CONFLICT");
            }
            // No state, generation, package or draft changes. The revision moves on so that every
            // other confirmation made against the same view is stale as well.
            var receipt = new Receipt("user",input.RequestId,fingerprint,input.Action,"voided","VOIDED",
                null,input.Digest,r.Generation,checked(r.Revision + 1));
            Publish(r with { Revision=receipt.Revision, Receipts=[..r.Receipts,receipt] });
            return receipt;
        }
    }

    // S-1, R-5. The only durable app effects live in a single atomically replaced registry. A
    // matching old snapshot plus the exclusive lease proves that no cutover was committed. If the
    // evidence differs we cannot infer a result, so the operation stays pending.
    internal bool Reconcile()
    {
        lock (gate)
        {
            var snapshot = Snapshot();
            var draft = Content();
            if (snapshot?.Pending is not { } interrupted || draft == null ||
                !snapshot.CanReconcile(interrupted) || Hash(draft) != interrupted.DraftHash) return true;
            if (storage?.Snapshot.AdmissionPaused == true) return false;
            Finish(interrupted,null,false,"NOT_READY");
            return true;
        }
    }

    // R-23. Closing developer mode disables this application with the user's own disable receipt,
    // inside the caller's cross-application update. Nothing to do unless it is enabled.
    internal Receipt? DisableForClose()
    {
        lock (gate)
        {
            var r = Required();
            if (r.Pending != null) throw new HostError("PENDING");
            if (r.State != "active") return null;
            var draft = ReadDraft();
            var command = new Command(Guid.NewGuid().ToString("N"),"disable",r.Revision,r.Generation,null);
            return Finish(Begin(r,draft,"user","disable",command.RequestId,Hash(command),null),null,true,"OK");
        }
    }

    // S-1. Called only by process startup under an exclusive profile lease, before accepting
    // any HTTP request. No constructor or GET handler attempts startup or reconciliation.
    // R-28. While storage is paused the start is read only. Returns false when a record still has to
    // be written. The caller starts this application again after a successful recheck.
    public async Task<bool> StartAsync()
    {
        var paused = storage?.Snapshot.AdmissionPaused == true;
        Registry original;
        Draft draft;
        VerifiedPackage? package;
        if (!Reconcile()) return false;
        lock (gate)
        {
            var snapshot = Snapshot();
            var content = Content();
            if (snapshot == null || content == null || snapshot.Pending != null) return true;
            draft = content;
            original = snapshot;
            if (original.State != "active") return true;
            package = Installed(original);
        }

        if (package != null && package.CanActivate(await probe.StartAsync(package,draft))) return true;
        if (paused) return false;
        // R-13, R-14, R-22, R-25. The repair reason: why the copy no longer passes, or that it did not start.
        var cause = package == null ? source.Diagnose(original.Active) ?? "BAD_PACKAGE" : "NOT_READY";
        lock (gate)
        {
            // Re-check storage admission pause under gate after the async startup probe (R-28).
            if (storage?.Snapshot.AdmissionPaused == true) return false;
            if (Hash(Required()) != Hash(original) || ReadDraft() != draft) throw new HostError("STALE");
            Finish(HostIntent(original,draft,"damage",null),null,true,"OK",cause);
        }
        return true;
    }

    private Intent HostIntent(Registry r, Draft draft, string action, VerifiedPackage? candidate)
    {
        var id = Guid.NewGuid().ToString("N");
        var key = Hash(new Command(id,action,r.Revision,r.Generation,candidate?.Digest));
        return Begin(r,draft,"host",action,id,key,candidate);
    }
}
