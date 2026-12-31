using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M15 #333, M15-8, M15-9, Shiye R-11..R-13, Host R-29, R-36, R-39.
// Host-trusted wiring orchestration for longe.note.capture@1 on behalf of bundled Agent Workbench:
// - Inspects bundled Shiye installation & wiring status (ready / not_installed / disabled / wiring_missing / wiring_reconfirm / provider_stopped).
// - Performs user-confirmed in-place install / enable / wiring confirmation before executing a single capture.
// - Dispatches via real longe.note.capture@1 wiring consent with Host-verified callerIdentity (never spoofable by caller input).
// - Leaves zero Rearview (足迹) entries when capturing from an incognito session.

public sealed record ShiyeCaptureWiringStatus(
    string State,
    string? ShiyeKey,
    string? ShiyeIdentity,
    string ShiyeName,
    string ShiyePublisher,
    long ShiyeRevision,
    string? WorkbenchKey,
    long WorkbenchRevision,
    long WorkbenchGeneration);

public sealed record NoteCaptureEntryPayload(string Role, string Text);

public sealed record NoteCapturePayload(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BookTitle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? SourcePointers,
    NoteCaptureEntryPayload[] Entries,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionPointer,
    string DedupeKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Deleted = null);

public sealed partial class ApplicationCenter
{
    public const string WorkbenchPackageId = "ai.longe.workbench";

    public string? BundledWorkbenchIdentity()
    {
        if (extensions == null) return null;
        foreach (var item in extensions.Included)
        {
            if (!item.Home) continue;
            var pkg = Admitted(item);
            if (pkg?.Application?.PackageId == WorkbenchPackageId)
                return pkg.Owner;
        }
        return null;
    }

    public string? BundledShiyeAppIdentity() => BundledShiyeIdentity();

    /// <summary>M15 #333. Resolves real app display name and publisher for a verified <c>appIdentity</c>,
    /// used by the trusted Host UI when confirming cross-app material transfer into Shiye.</summary>
    public (string Name, string Publisher) DescribeAppIdentity(string appIdentity)
    {
        if (string.IsNullOrWhiteSpace(appIdentity)) return ("未知应用", "");
        lock (crossApp)
        {
            var key = Key(appIdentity);
            if (slots.TryGetValue(key, out var slot))
            {
                var st = slot.Service.Describe(out var meta);
                return (meta?.Name ?? slot.Label.Name, st.Publisher ?? Split(appIdentity).Publisher);
            }
            var (pkg, pub) = Split(appIdentity);
            return (pkg, pub);
        }
    }

    private BundledPackage? FindBundledShiyePackage()
    {
        if (extensions == null) return null;
        foreach (var item in extensions.Included)
        {
            var pkg = Admitted(item);
            if (pkg?.Application?.PackageId == ShiyePackageId)
                return item;
        }
        return null;
    }

    /// <summary>M15 #333, Shiye R-13. Read-only inspection of bundled Shiye install &amp; wiring status for
    /// <c>longe.note.capture@1</c> from bundled Workbench. Zero side effects.</summary>
    public ShiyeCaptureWiringStatus ShiyeCaptureStatus()
    {
        if (unavailable)
            return new("unavailable", null, null, "拾页笔记", "", 0, null, 0, 0);
        lock (crossApp)
        {
            var wbId = BundledWorkbenchIdentity();
            var shiyePkg = FindBundledShiyePackage();
            var shiyeId = BundledShiyeIdentity();
            if (wbId == null || shiyeId == null || shiyePkg == null)
                return new("unavailable", null, null, "拾页笔记", "", 0, null, 0, 0);
            var wbKey = Key(wbId);
            if (!slots.TryGetValue(wbKey, out var wbSlot))
                return new("unavailable", Key(shiyeId), shiyeId, "拾页笔记", shiyePkg.Publisher, 0, wbKey, 0, 0);
            var wbNode = wbSlot.Service.WiringNode(serving: true);
            if (wbNode.State != "active" || wbNode.Pending)
                return new("unavailable", Key(shiyeId), shiyeId, "拾页笔记", shiyePkg.Publisher, 0, wbKey, wbNode.Revision, wbNode.Generation);

            var shiyeKey = Key(shiyeId);
            if (storage?.Snapshot.AdmissionPaused == true)
                return new("storage_paused", shiyeKey, shiyeId, "拾页笔记", shiyePkg.Publisher, 0, wbKey, wbNode.Revision, wbNode.Generation);

            if (!slots.TryGetValue(shiyeKey, out var shiyeSlot))
                return new("not_installed", shiyeKey, shiyeId, "拾页笔记", shiyePkg.Publisher, 0, wbKey, wbNode.Revision, wbNode.Generation);

            var shiyeState = shiyeSlot.Service.Describe(out var meta);
            var shiyeName = meta?.Name ?? shiyeSlot.Label.Name;
            var shiyePub = shiyeState.Publisher ?? shiyePkg.Publisher;
            var shiyeRev = shiyeState.Revision ?? 0;

            if (shiyeState.State is "fresh" or "removed")
                return new("not_installed", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);
            if (shiyeState.State == "disabled")
                return new("disabled", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);
            if (shiyeState.State != "active" || shiyeState.Pending != null)
                return new("provider_stopped", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);

            var ledger = wiring;
            if (ledger == null)
                return new("unavailable", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);

            var provider = Side(shiyeId, provider: true);
            var consent = ledger.Consents.FirstOrDefault(c =>
                c.User == wbId && c.Provider == shiyeId &&
                c.Interface == Admission.NoteCaptureInterface && Wiring.Live(wbNode, provider, c));
            if (consent == null)
                return new("wiring_missing", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);
            if (Wiring.Widened(wbNode, provider, consent))
                return new("wiring_reconfirm", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);
            if (!provider.Up)
                return new("provider_stopped", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);

            return new("ready", shiyeKey, shiyeId, shiyeName, shiyePub, shiyeRev, wbKey, wbNode.Revision, wbNode.Generation);
        }
    }

    /// <summary>M15 #333, Shiye R-13. Executes ONLY explicitly user-confirmed in-place install, enable, or
    /// wiring confirmation for bundled Shiye before dispatching a capture. Never installs or wires without
    /// the matching confirmation flag.</summary>
    public async Task<(string WorkbenchKey, long WorkbenchGeneration, string ShiyeKey)> EnsureShiyeReadyForCaptureAsync(
        bool confirmInstall,
        bool confirmEnable,
        bool confirmWire,
        CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        storage?.Require(StorageWork.Change);

        var status = ShiyeCaptureStatus();
        if (status.State == "storage_paused") throw new HostError("STORAGE_PAUSED", 507);
        if (status.State == "provider_stopped") throw new HostError("PROVIDER_STOPPED", 409);
        if (status.State == "unavailable" || status.ShiyeKey == null || status.WorkbenchKey == null)
            throw new HostError("UNAVAILABLE", 503);

        if (status.State == "not_installed")
        {
            if (!confirmInstall) throw new HostError("NO_APP", 409);
            var bundled = FindBundledShiyePackage() ?? throw new HostError("NO_APP", 404);
            var preview = Inspect(bundled.Bundle);
            var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
            var decision = new Decision(preview.Key, change, bundled.Bundle, preview.Seal);
            var trial = PrepareTrial(decision);
            var receipt = await ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) }).ConfigureAwait(false);
            if (receipt.Phase != "applied") throw new HostError("PROVIDER_STOPPED", 409);
            status = ShiyeCaptureStatus();
        }
        else if (status.State == "disabled")
        {
            if (!confirmEnable) throw new HostError("DISABLED", 409);
            var slot = Resolve(status.ShiyeKey);
            var st = slot.Service.State();
            var change = new Command(Guid.NewGuid().ToString("N"), "enable", st.Revision ?? 0, st.Generation ?? 0, st.Digest);
            var decision = new Decision(status.ShiyeKey, change);
            var trial = PrepareTrial(decision);
            var receipt = await ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) }).ConfigureAwait(false);
            if (receipt.Phase != "applied") throw new HostError("PROVIDER_STOPPED", 409);
            status = ShiyeCaptureStatus();
        }

        if (status.State is "wiring_missing" or "wiring_reconfirm")
        {
            if (!confirmWire && !confirmInstall && !confirmEnable)
                throw new HostError(status.State == "wiring_reconfirm" ? "WIRING_RECONFIRM" : "WIRING_MISSING", 409);
            ConfirmWiring(new WiringChange(
                status.WorkbenchKey!,
                status.ShiyeKey!,
                Admission.NoteCaptureInterface,
                status.WorkbenchRevision,
                status.ShiyeRevision));
            status = ShiyeCaptureStatus();
        }

        if (status.State != "ready")
            throw new HostError(status.State == "provider_stopped" ? "PROVIDER_STOPPED" : "UNAVAILABLE", 409);

        token.ThrowIfCancellationRequested();
        return (status.WorkbenchKey!, status.WorkbenchGeneration, status.ShiyeKey!);
    }

    /// <summary>M15 #333, Shiye R-11..R-13, Host R-36, R-39. Host-trusted capture dispatch on behalf of bundled
    /// Workbench over the real <c>longe.note.capture@1</c> wiring consent. Injects verified <c>callerIdentity</c>
    /// and <c>callerTrustedProxy=true</c> on the Host-to-Worker channel, enforces 64 KiB without truncation, and
    /// omits Rearview (足迹) traces completely when <paramref name="incognito"/> is true.</summary>
    public async Task<JsonElement> CallNoteCaptureWiringAsync(
        string userKey,
        long userGeneration,
        string providerKey,
        JsonElement input,
        bool incognito = false,
        CancellationToken token = default)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new HostError("BAD_INPUT", 400);
        if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxBody)
            throw new HostError("CAPTURE_TOO_LARGE", 400);

        // R-51, R-52 & M15 #333 (incognito): zero Rearview footprint for incognito captures.
        var trail = incognito ? null : rearview?.Begin(RearviewWaypoint.AppWire);
        if (trail != null) rearview?.TouchCollapsed(trail, RearviewFamily.App);
        var receipt = RearviewSlotEvent.ObserveUnknown;
        try
        {
            Flight flight;
            lock (crossApp)
            {
                if (IsUnavailable || !IsKey(userKey) || !IsKey(providerKey)) throw new HostError("DENIED", 403);
                var wbId = BundledWorkbenchIdentity();
                if (wbId == null || !slots.TryGetValue(userKey, out var userSlot) || userSlot.Label.Identity != wbId)
                    throw new HostError("DENIED", 403);
                var userNode = userSlot.Service.WiringNode(serving: true);
                if (userNode.State != "active" || userNode.Pending || userNode.Generation != userGeneration)
                    throw new HostError("DENIED", 403);
                storage?.Require(StorageWork.Change);

                var ledger = wiring ?? throw new HostError("UNAVAILABLE", 503);
                var providerSlot = slots.TryGetValue(providerKey, out var ps) ? ps : throw new HostError("WIRING_MISSING", 404);
                var provider = Side(providerSlot.Label.Identity, provider: true);
                var consent = ledger.Consents.FirstOrDefault(c =>
                    c.User == userNode.Id && Key(c.Provider) == providerKey &&
                    c.Interface == Admission.NoteCaptureInterface && Wiring.Live(userNode, provider, c))
                    ?? throw new HostError("WIRING_MISSING", 404);
                if (Wiring.Widened(userNode, provider, consent)) throw new HostError("WIRING_RECONFIRM", 409);
                if (flights.Values.Count(f => f.Caller == null && f.User == userNode.Id) >= MaxFlights)
                    throw new HostError("UNAVAILABLE", 429);
                if (!provider.Up) throw new HostError("PROVIDER_STOPPED", 409);

                var dispatched = Wiring.Dispatch(userNode, provider, ledger, consent, userNode.Id)
                    ?? throw new HostError(Refusal(Wiring.Status(userNode, provider, consent), provider), 409);

                var worker = Worker(providerKey, provider.Generation);
                WiringPage? callee = null;
                AppLease providerLease;
                if (worker is { } w)
                {
                    providerLease = w.Lease;
                }
                else
                {
                    callee = ReadyPage(providerKey, provider.Generation) ?? throw new HostError("PROVIDER_STOPPED", 409);
                    providerLease = callee.Lease;
                }
                var structure = providerLease.Provides.FirstOrDefault(p => p.Interface == Admission.NoteCaptureInterface)?
                    .Operations.FirstOrDefault(o => o.Name == "capture")
                    ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
                if (structure.Effect != "write") throw new HostError("DENIED", 403);
                if (!Shaped(input, structure.Input) || (worker != null && !Written(input)))
                    throw new HostError("BAD_INPUT", 400);

                var call = new WiringCall(consent, userNode.Generation, provider.Generation);
                flight = new Flight(++flightSequence, userNode.Id, null, callee, worker?.Worker, call, Admission.NoteCaptureInterface, structure);
                flights.Add(flight.Id, flight);
                if (worker is { } target)
                    target.Worker.Call(Admission.NoteCaptureInterface, "capture", input.Clone(), WiringLimit,
                        (end, output) => AnswerWorker(flight, end, output),
                        callerIdentity: dispatched.CallerIdentity,
                        callerTrustedProxy: true);
                else
                    callee!.Deliver(new WiringRequest(flight.Id, Admission.NoteCaptureInterface, "capture", input.Clone(), dispatched.CallerIdentity));
            }
            JsonElement result;
            try { result = await flight.Done.Task.WaitAsync(WiringLimit, token).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                // Its answer is no longer wanted. Left in place it would count against the limit for good.
                lock (crossApp) flights.Remove(flight.Id);
                throw error is TimeoutException ? new HostError("PROVIDER_FAILED", 504) : new HostError("REVOKED", 403);
            }
            receipt = RearviewSlotEvent.ObserveOk;
            return result;
        }
        catch (HostError err)
        {
            if (err.Code != "WIRING_ENDED" && err.HttpStatus != 504) receipt = RearviewSlotEvent.ObserveFail;
            throw;
        }
        finally
        {
            if (trail != null)
            {
                rearview?.Mark(trail, RearviewWaypoint.AppWire, receipt);
                rearview?.MarkCollapsed(trail, RearviewFamily.App, receipt);
                rearview?.Finish(trail);
            }
        }
    }
}
