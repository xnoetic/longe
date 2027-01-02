using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core;

// #224, R-10 (S-11, S-12), D-85, D-89.
// Host-independent pure functional compaction core shared by desktop Longe.Agent (M2)
// and server Longe.Worker (M10). Supports both zero-model deterministic local excerpts
// (LOCAL_BYTES) and optional upstream summary verification/backfill.

public enum ActiveWorkEventKind
{
    User = 0,
    Assistant = 1,
    Plan = 2,
    ApprovedPlan = 3,
    RevisePlan = 4,
    Answered = 5,
    Declined = 6,
    Published = 7,
    Summary = 8,
    ToolResult = 9,
    NeedsInput = 10,
    ExcludedColdReview = 100,
    ExcludedTriage = 101,
    ExcludedDeviation = 102,
    ExcludedNormsCheckup = 103,
    ExcludedLiupeiColdRead = 104
}

public sealed record ActiveWorkEvent(
    long Seq,
    ActiveWorkEventKind Kind,
    string Text,
    string[]? AttachmentIds = null,
    bool NeedsInput = false,
    bool IsExcludedAudit = false,
    SensitivityLevel Sensitivity = SensitivityLevel.Public,
    bool TrustedLocalProjection = false);

public sealed record ActiveWorkTodoItem(
    string Text,
    string Status,
    long SourceSeq,
    string[]? AttachmentIds = null);

public sealed record ActiveWorkFact(
    string Text,
    long SourceSeq,
    string[]? AttachmentIds = null);

public sealed record ActiveWorkSnapshot(
    long ThroughSeq,
    long RedactedThroughSeq,
    ActiveWorkFact? OriginalRequest,
    ActiveWorkFact[] Done,
    ActiveWorkFact[] InProgress,
    ActiveWorkFact[] NotDone,
    ActiveWorkFact[] PromisedNotDelivered,
    ActiveWorkFact[] WaitingOn,
    ActiveWorkFact? FirstNextAction,
    ActiveWorkFact[] HardFacts,
    ContractLedgerSnapshot? ContractLedger = null)
{
    public static ActiveWorkSnapshot Empty(long throughSeq = 0, long redactedThroughSeq = 0) =>
        new(throughSeq, redactedThroughSeq, null, [], [], [], [], [], null, [], null);
}

public sealed record ActiveWorkOptions(
    long RedactedThroughSeq,
    long ThroughSeq,
    IReadOnlySet<string>? ErasedAttachmentIds = null,
    int MaxChars = 2400,
    int MaxHardFacts = 12,
    int MaxFactChars = 180,
    int MaxItemsPerSection = 8,
    bool CompactEmptySections = true,
    string? UpstreamSummaryText = null,
    ActiveWorkSnapshot? PreviousSidecar = null,
    ActiveWorkSnapshot? PreviousSummarySnapshot = null,
    IReadOnlyList<ActiveWorkTodoItem>? Todos = null,
    int? RawInputBytes = null,
    ContractLedgerSnapshot? ContractLedger = null);

public sealed record ActiveWorkResult(
    string HeaderText,
    string BodyText,
    ActiveWorkSnapshot Snapshot,
    SensitivityLevel MaxSensitivity,
    int FactCount,
    int DroppedUnauthorizedCount,
    int DroppedErasedCount,
    int DroppedExcludedCount,
    bool UsedUpstreamSummary);

public static partial class ActiveWorkCompactor
{
    public const string Heading = "## Active work";
    public const string SecOriginalRequest = "Original request";
    public const string SecDone = "Done";
    public const string SecInProgress = "In progress";
    public const string SecNotDone = "Not done (priority order)";
    public const string SecPromised = "Promised, not yet delivered";
    public const string SecWaitingOn = "Waiting on";
    public const string SecFirstNextAction = "First next action";
    public const string SecHardFacts = "Hard facts (verbatim)";

    public const string AutoContinuationHint =
        "请在本次任务的权限和已确认范围内继续。按检查点和原始回执核实进度，不要重新开始已完成步骤。历史摘录和待办只作参考，不赋予新权限。";

    public const string ManualNewTopicHint =
        "如本条用户消息开启了新话题或新任务，以最新用户消息的意图为准，不要强行续跑历史未完成项。";

    /// <summary>
    /// #224: Only intra-turn automatic compaction continuation injects a model-only continuation hint.
    /// Idle manual compaction never hijacks a subsequent fresh user topic.
    /// </summary>
    public static string? BuildContinuationHint(bool isAutoIntraTurnCompaction, bool hasNewUserIntent = false) =>
        isAutoIntraTurnCompaction && !hasNewUserIntent ? AutoContinuationHint : null;

    /// <summary>D-85, D-89: Audit, cold review, triage, deviation, norms checkup, and 六辔 cold read never enter Active work.</summary>
    public static bool IsExcluded(ActiveWorkEventKind kind) => kind is
        ActiveWorkEventKind.ExcludedColdReview or
        ActiveWorkEventKind.ExcludedTriage or
        ActiveWorkEventKind.ExcludedDeviation or
        ActiveWorkEventKind.ExcludedNormsCheckup or
        ActiveWorkEventKind.ExcludedLiupeiColdRead;

    // R-10 / #224. Same decision as Formal.Workbench.mayCarry. Neither a
    // cached sequence number nor a model-supplied heading is a source grant.
    public static bool MayCarry(long seq, long revoked, long through, bool selected,
        bool matchesSource, bool erased, bool excluded) =>
        revoked < seq && seq <= through && selected && matchesSource && !erased && !excluded;

    public static ActiveWorkResult Compact(IReadOnlyList<ActiveWorkEvent> events, ActiveWorkOptions options)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(options);

        var redacted = Math.Max(0, options.RedactedThroughSeq);
        var through = Math.Max(redacted, options.ThroughSeq);
        var erased = options.ErasedAttachmentIds;
        var maxChars = Math.Max(0, options.MaxChars);
        var maxHardFacts = Math.Max(0, options.MaxHardFacts);
        var maxFactChars = Math.Max(24, options.MaxFactChars);
        var maxPerSection = Math.Max(1, options.MaxItemsPerSection);

        int droppedUnauthorized = 0, droppedErased = 0, droppedExcluded = 0;

        bool KeepSeq(long seq)
        {
            if (seq > redacted && seq <= through) return true;
            droppedUnauthorized++;
            return false;
        }

        bool KeepAttachments(string[]? ids)
        {
            if (ids is not { Length: > 0 } || erased is not { Count: > 0 }) return true;
            foreach (var id in ids)
            {
                if (erased.Contains(id))
                {
                    droppedErased++;
                    return false;
                }
            }
            return true;
        }

        // 1. Filter authorized events and compute authoritative sensitivity watermark strictly from kept events.
        var keptEvents = new List<ActiveWorkEvent>(events.Count);
        var sensitivityBySeq = new Dictionary<long, SensitivityLevel>();
        var maxSensitivity = SensitivityLevel.Public;

        foreach (var ev in events)
        {
            if (!Enum.IsDefined(ev.Kind) || IsExcluded(ev.Kind) || ev.IsExcludedAudit)
            {
                droppedExcluded++;
                continue;
            }
            if (!KeepSeq(ev.Seq)) continue;
            if (!KeepAttachments(ev.AttachmentIds)) continue;
            keptEvents.Add(ev);
            maxSensitivity = SensitivityPolicy.Raise(maxSensitivity, ev.Sensitivity);
            if (sensitivityBySeq.TryGetValue(ev.Seq, out var prevSens))
                sensitivityBySeq[ev.Seq] = SensitivityPolicy.Raise(prevSens, ev.Sensitivity);
            else
                sensitivityBySeq[ev.Seq] = ev.Sensitivity;
        }

        // Order deterministically by seq.
        keptEvents.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        // A model may supply reference narrative, never the source of a fact.
        var usedUpstream = !string.IsNullOrWhiteSpace(options.UpstreamSummaryText);
        var bySeq = keptEvents.ToLookup(ev => ev.Seq);
        var hardSources = keptEvents.Where(e => e.Kind != ActiveWorkEventKind.Summary)
            .SelectMany(e => ExtractHardFacts(e.Text, e.Seq, e.AttachmentIds)).ToArray();
        var hardKeys = hardSources.Select(f => (f.SourceSeq, f.Text)).ToHashSet();

        // A cache may only prioritize items present in this particular view. Reuse
        // live attachment identifiers, never an allegedly cleaner cached list.
        ActiveWorkFact? Verified(ActiveWorkFact? fact, ActiveWorkEventKind? kind)
        {
            if (fact is null) return null;
            var sources = bySeq[fact.SourceSeq];
            var source = sources.FirstOrDefault(e => e.Kind != ActiveWorkEventKind.Summary &&
                (kind is null ? hardKeys.Contains((e.Seq, fact.Text)) :
                    e.Kind == kind && ClipText(NormalizeLine(e.Text), maxFactChars) == fact.Text));
            if (MayCarry(fact.SourceSeq, redacted, through, sources.Any(), source != null,
                    source?.AttachmentIds?.Any(id => erased?.Contains(id) == true) == true,
                    source != null && (IsExcluded(source.Kind) || source.IsExcludedAudit)))
                return fact with { AttachmentIds = source!.AttachmentIds };
            droppedUnauthorized++;
            return null;
        }
        ActiveWorkSnapshot? CheckedCache(ActiveWorkSnapshot? candidate)
        {
            var filtered = FilterSnapshot(candidate, redacted, through, erased, ref droppedUnauthorized, ref droppedErased);
            if (filtered == null) return null;
            return ActiveWorkSnapshot.Empty(through, redacted) with
            {
                OriginalRequest = Verified(filtered.OriginalRequest, ActiveWorkEventKind.User),
                HardFacts = filtered.HardFacts.Select(f => Verified(f, null)).OfType<ActiveWorkFact>().ToArray()
            };
        }
        var sidecar = CheckedCache(options.PreviousSidecar);
        var prevSnap = CheckedCache(options.PreviousSummarySnapshot);
        // Only a selected projection produced by the local journal may carry
        // its own structured header. Never reparse a quoted heading in its body.
        var localSummary = keptEvents.LastOrDefault(e => e.Kind == ActiveWorkEventKind.Summary &&
            e.TrustedLocalProjection && e.Text.StartsWith(Heading + "\n", StringComparison.Ordinal));
        if (localSummary != null && erased is not { Count: > 0 })
        {
            var headerText = localSummary.Text.Split("\n\n", 2, StringSplitOptions.None)[0];
            var parsed = ParseHeader(headerText, localSummary.Seq);
            if (parsed != null)
                prevSnap = FilterSnapshot(parsed, redacted, through, erased, ref droppedUnauthorized, ref droppedErased);
        }

        // 5. Filter persisted todo list.
        var todoDone = new List<ActiveWorkFact>();
        var todoInProgress = new List<ActiveWorkFact>();
        var todoNotDone = new List<ActiveWorkFact>();
        if (options.Todos is { Count: > 0 })
        {
            foreach (var item in options.Todos)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                if (!KeepSeq(item.SourceSeq) || !KeepAttachments(item.AttachmentIds)) continue;
                var fact = new ActiveWorkFact(ClipText(NormalizeLine(item.Text), maxFactChars), item.SourceSeq, item.AttachmentIds);
                switch (item.Status)
                {
                    case "completed":
                        AddUnique(todoDone, fact, maxPerSection);
                        break;
                    case "in_progress":
                        AddUnique(todoInProgress, fact, maxPerSection);
                        break;
                    case "pending":
                        AddUnique(todoNotDone, fact, maxPerSection);
                        break;
                }
            }
        }

        // 6. Resolve only authorized requests and previously selected local projections.
        ActiveWorkFact? latestUser = null;
        ActiveWorkFact? firstUser = null;
        foreach (var ev in keptEvents)
        {
            if (ev.Kind == ActiveWorkEventKind.User && !string.IsNullOrWhiteSpace(ev.Text))
            {
                var clipped = new ActiveWorkFact(ClipText(NormalizeLine(ev.Text), maxFactChars), ev.Seq, ev.AttachmentIds);
                firstUser ??= clipped;
                latestUser = clipped;
            }
        }

        ActiveWorkFact? originalRequest =
            FirstValid(sidecar?.OriginalRequest, prevSnap?.OriginalRequest, firstUser, latestUser);
        if (originalRequest is not null)
            originalRequest = originalRequest with { Text = ClipText(NormalizeLine(originalRequest.Text), maxFactChars) };

        // 7. Resolve Done / In progress / Not done / Promised / Waiting on with deterministic backfill priority:
        //    sidecar -> previous summary -> todos -> authorized events.
        var done = new List<ActiveWorkFact>();
        var inProgress = new List<ActiveWorkFact>();
        var notDone = new List<ActiveWorkFact>();
        var promised = new List<ActiveWorkFact>();
        var waitingOn = new List<ActiveWorkFact>();

        // A newer todo list is a replacement, including an explicit empty list.
        MergeSection(done, todoDone, prevSnap?.Done, maxPerSection, maxFactChars);
        MergeSection(inProgress, todoInProgress, options.Todos == null ? prevSnap?.InProgress : null, maxPerSection, maxFactChars);
        MergeSection(notDone, todoNotDone, options.Todos == null ? prevSnap?.NotDone : null, maxPerSection, maxFactChars);
        MergeSection(promised, null, prevSnap?.PromisedNotDelivered, maxPerSection, maxFactChars);
        MergeSection(waitingOn, null, prevSnap?.WaitingOn, maxPerSection, maxFactChars);

        // Extract approved plans / waiting-on questions from authorized events when missing.
        foreach (var ev in keptEvents)
        {
            if (ev.Kind == ActiveWorkEventKind.ApprovedPlan && !string.IsNullOrWhiteSpace(ev.Text))
                AddUnique(done, new ActiveWorkFact(ClipText(NormalizeLine(ev.Text), maxFactChars), ev.Seq, ev.AttachmentIds), maxPerSection);
            else if ((ev.NeedsInput || ev.Kind == ActiveWorkEventKind.NeedsInput) && !string.IsNullOrWhiteSpace(ev.Text))
                AddUnique(waitingOn, new ActiveWorkFact(ClipText(NormalizeLine(ev.Text), maxFactChars), ev.Seq, ev.AttachmentIds), maxPerSection);
            else if (ev.Kind == ActiveWorkEventKind.Plan && !string.IsNullOrWhiteSpace(ev.Text) && promised.Count < maxPerSection)
                AddUnique(promised, new ActiveWorkFact(ClipText(NormalizeLine(ev.Text), maxFactChars), ev.Seq, ev.AttachmentIds), maxPerSection);
        }

        // Remove items from Not done if already completed in Done.
        if (done.Count > 0 && notDone.Count > 0)
        {
            var doneKeys = done.Select(f => NormalizeKey(f.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            notDone.RemoveAll(f => doneKeys.Contains(NormalizeKey(f.Text)));
            inProgress.RemoveAll(f => doneKeys.Contains(NormalizeKey(f.Text)));
        }

        // 8. Resolve First next action.
        ActiveWorkFact? firstNext = FirstValid(
            options.Todos == null ? prevSnap?.FirstNextAction : null,
            inProgress.FirstOrDefault(),
            notDone.FirstOrDefault(),
            waitingOn.FirstOrDefault());
        if (firstNext is not null)
            firstNext = firstNext with { Text = ClipText(NormalizeLine(firstNext.Text), maxFactChars) };

        // 9. Extract, deduplicate, retire, and cap verbatim Hard facts from authorized sources.
        //    Priority order: sidecar -> previous summary -> authorized events (later events may retire/supersede earlier ones!).
        var hardFactSlots = new List<(string? Slot, string NormKey, ActiveWorkFact Fact)>();
        var retiredValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectHardFact(ActiveWorkFact fact)
        {
            if (string.IsNullOrWhiteSpace(fact.Text)) return;
            var text = ClipText(NormalizeLine(fact.Text), maxFactChars);
            if (retiredValues.Contains(NormalizeKey(text))) return;
            var slot = DetectFactSlot(text);
            var key = NormalizeKey(text);
            if (slot is not null)
            {
                var idx = hardFactSlots.FindIndex(x => string.Equals(x.Slot, slot, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    // Later sequence supersedes earlier slot value (hard-fact retirement).
                    if (fact.SourceSeq >= hardFactSlots[idx].Fact.SourceSeq)
                        hardFactSlots[idx] = (slot, key, fact with { Text = text });
                    return;
                }
            }
            var dupIdx = hardFactSlots.FindIndex(x => string.Equals(x.NormKey, key, StringComparison.OrdinalIgnoreCase));
            if (dupIdx >= 0)
            {
                // Keep the earliest sourceSeq for identical text so repeated compaction stays stable.
                if (fact.SourceSeq < hardFactSlots[dupIdx].Fact.SourceSeq)
                    hardFactSlots[dupIdx] = (slot, key, fact with { Text = text });
                return;
            }
            hardFactSlots.Add((slot, key, fact with { Text = text }));
        }

        // First scan authorized events for explicit retirement markers before merging older snapshots.
        foreach (var ev in keptEvents)
        {
            if (ev.Kind == ActiveWorkEventKind.Summary) continue;
            foreach (var retired in ExtractRetiredFactTokens(ev.Text))
                retiredValues.Add(NormalizeKey(retired));
        }

        if (sidecar?.HardFacts is { Length: > 0 })
            foreach (var f in sidecar.HardFacts) CollectHardFact(f);
        if (prevSnap?.HardFacts is { Length: > 0 })
            foreach (var f in prevSnap.HardFacts) CollectHardFact(f);
        foreach (var extracted in hardSources)
            CollectHardFact(extracted);

        // Sort deterministically: keep latest facts if over cap, then output in stable insertion/seq order.
        var hardFacts = hardFactSlots
            .Where(x => !retiredValues.Contains(x.NormKey))
            .Select(x => x.Fact)
            .ToArray();
        if (hardFacts.Length > maxHardFacts)
            hardFacts = hardFacts[^maxHardFacts..];

        // The ledger is projected from the journal on every run. A cached one may predate a later check.
        // 10. Render ## Active work block with empty-section folding and compact budget.
        var contractLedger = ContractLedgerRenderer.FilterForBoundary(
            options.ContractLedger, redacted, through);
        if (contractLedger is not null)
            maxSensitivity = SensitivityPolicy.Raise(maxSensitivity, contractLedger.Sensitivity);

        var snapshot = new ActiveWorkSnapshot(
            ThroughSeq: through,
            RedactedThroughSeq: redacted,
            OriginalRequest: originalRequest,
            Done: [.. done],
            InProgress: [.. inProgress],
            NotDone: [.. notDone],
            PromisedNotDelivered: [.. promised],
            WaitingOn: [.. waitingOn],
            FirstNextAction: firstNext,
            HardFacts: hardFacts,
            ContractLedger: contractLedger);

        var header = RenderHeader(snapshot, options.CompactEmptySections, maxChars);

        // Build body text: pinned ## Active work header followed by optional upstream summary narrative (if provided).
        string body;
        if (usedUpstream)
        {
            var remainder = StripExistingHeader(options.UpstreamSummaryText!);
            body = string.IsNullOrWhiteSpace(remainder)
                ? header
                : string.IsNullOrWhiteSpace(header)
                    ? remainder
                    : header + "\n\n" + remainder;
        }
        else
        {
            body = header;
        }

        // Ensure sensitivity of any kept fact from a seq also lifts maxSensitivity.
        foreach (var seq in EnumerateSnapshotSeqs(snapshot))
        {
            if (sensitivityBySeq.TryGetValue(seq, out var sens))
                maxSensitivity = SensitivityPolicy.Raise(maxSensitivity, sens);
        }

        var factCount =
            (snapshot.OriginalRequest is null ? 0 : 1) +
            snapshot.Done.Length +
            snapshot.InProgress.Length +
            snapshot.NotDone.Length +
            snapshot.PromisedNotDelivered.Length +
            snapshot.WaitingOn.Length +
            (snapshot.FirstNextAction is null ? 0 : 1) +
            snapshot.HardFacts.Length;

        return new ActiveWorkResult(
            HeaderText: header,
            BodyText: body,
            Snapshot: snapshot,
            MaxSensitivity: maxSensitivity,
            FactCount: factCount,
            DroppedUnauthorizedCount: droppedUnauthorized,
            DroppedErasedCount: droppedErased,
            DroppedExcludedCount: droppedExcluded,
            UsedUpstreamSummary: usedUpstream);
    }

    public static ActiveWorkSnapshot? FilterSnapshot(
        ActiveWorkSnapshot? snapshot,
        long redactedThroughSeq,
        long throughSeq,
        IReadOnlySet<string>? erasedAttachmentIds)
    {
        int du = 0, de = 0;
        return FilterSnapshot(snapshot, redactedThroughSeq, throughSeq, erasedAttachmentIds, ref du, ref de);
    }

    private static ActiveWorkSnapshot? FilterSnapshot(
        ActiveWorkSnapshot? snapshot,
        long redactedThroughSeq,
        long throughSeq,
        IReadOnlySet<string>? erasedAttachmentIds,
        ref int droppedUnauthorized,
        ref int droppedErased)
    {
        if (snapshot is null) return null;

        int du = 0, de = 0;
        bool Keep(ActiveWorkFact? fact)
        {
            if (fact is null || string.IsNullOrWhiteSpace(fact.Text)) return false;
            if (fact.SourceSeq <= Math.Max(redactedThroughSeq, snapshot.RedactedThroughSeq) ||
                fact.SourceSeq > Math.Min(throughSeq, snapshot.ThroughSeq))
            {
                du++;
                return false;
            }
            if (fact.AttachmentIds is { Length: > 0 } && erasedAttachmentIds is { Count: > 0 })
            {
                foreach (var id in fact.AttachmentIds)
                {
                    if (erasedAttachmentIds.Contains(id))
                    {
                        de++;
                        return false;
                    }
                }
            }
            return true;
        }

        ActiveWorkFact[] KeepAll(ActiveWorkFact[]? items) =>
            items is not { Length: > 0 } ? [] : items.Where(Keep).ToArray();

        var filteredContract = ContractLedgerRenderer.FilterForBoundary(
            snapshot.ContractLedger,
            Math.Max(snapshot.RedactedThroughSeq, redactedThroughSeq),
            Math.Min(snapshot.ThroughSeq, throughSeq));
        if (snapshot.ContractLedger is not null && filteredContract is null)
            du++;

        var filtered = new ActiveWorkSnapshot(
            ThroughSeq: Math.Min(snapshot.ThroughSeq, throughSeq),
            RedactedThroughSeq: Math.Max(snapshot.RedactedThroughSeq, redactedThroughSeq),
            OriginalRequest: Keep(snapshot.OriginalRequest) ? snapshot.OriginalRequest : null,
            Done: KeepAll(snapshot.Done),
            InProgress: KeepAll(snapshot.InProgress),
            NotDone: KeepAll(snapshot.NotDone),
            PromisedNotDelivered: KeepAll(snapshot.PromisedNotDelivered),
            WaitingOn: KeepAll(snapshot.WaitingOn),
            FirstNextAction: Keep(snapshot.FirstNextAction) ? snapshot.FirstNextAction : null,
            HardFacts: KeepAll(snapshot.HardFacts),
            ContractLedger: filteredContract);
        droppedUnauthorized += du;
        droppedErased += de;
        return filtered;
    }

    public static ActiveWorkSnapshot? ParseHeader(string? summaryText, long defaultSourceSeq)
    {
        if (string.IsNullOrWhiteSpace(summaryText)) return null;
        var normalized = summaryText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = normalized.IndexOf(Heading, StringComparison.Ordinal);
        if (start < 0) return null;

        var lines = normalized[start..].Split('\n');
        ActiveWorkFact? original = null;
        ActiveWorkFact? firstNext = null;
        var done = new List<ActiveWorkFact>();
        var inProgress = new List<ActiveWorkFact>();
        var notDone = new List<ActiveWorkFact>();
        var promised = new List<ActiveWorkFact>();
        var waitingOn = new List<ActiveWorkFact>();
        var hardFacts = new List<ActiveWorkFact>();

        string? currentSection = null;
        for (int i = 1; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0) continue;
            if (raw.StartsWith("## ", StringComparison.Ordinal) || raw.StartsWith("历史摘录", StringComparison.Ordinal))
                break;
            if (raw.StartsWith("### ", StringComparison.Ordinal))
            {
                currentSection = raw[4..].Trim();
                continue;
            }
            if (!raw.StartsWith("- ", StringComparison.Ordinal))
                break;
            raw = raw[2..].Trim();
            if (raw.Length == 0 || currentSection is null) continue;

            var (seq, cleanText) = StripSeqTag(raw, defaultSourceSeq);
            if (string.IsNullOrWhiteSpace(cleanText)) continue;
            var fact = new ActiveWorkFact(cleanText, seq);
            switch (currentSection)
            {
                case SecOriginalRequest: original ??= fact; break;
                case SecDone: done.Add(fact); break;
                case SecInProgress: inProgress.Add(fact); break;
                case SecNotDone: notDone.Add(fact); break;
                case SecPromised: promised.Add(fact); break;
                case SecWaitingOn: waitingOn.Add(fact); break;
                case SecFirstNextAction: firstNext ??= fact; break;
                case SecHardFacts: hardFacts.Add(fact); break;
            }
        }

        if (original is null && firstNext is null && done.Count == 0 && inProgress.Count == 0 &&
            notDone.Count == 0 && promised.Count == 0 && waitingOn.Count == 0 && hardFacts.Count == 0)
            return null;

        return new ActiveWorkSnapshot(
            ThroughSeq: defaultSourceSeq,
            RedactedThroughSeq: 0,
            OriginalRequest: original,
            Done: [.. done],
            InProgress: [.. inProgress],
            NotDone: [.. notDone],
            PromisedNotDelivered: [.. promised],
            WaitingOn: [.. waitingOn],
            FirstNextAction: firstNext,
            HardFacts: [.. hardFacts]);
    }

    public static string RenderHeader(ActiveWorkSnapshot snapshot, bool compactEmptySections = true, int maxChars = 2400)
    {
        // The Active work section stays first: readers and the erasure path identify a local summary by it.
        // The contract block follows, with its own share of the budget that free text cannot use up.
        var contractBlock = ContractLedgerRenderer.RenderBlock(snapshot.ContractLedger, maxChars:
            Math.Min(maxChars, Math.Clamp(maxChars / 2, 160, ContractLedgerRenderer.DefaultMaxChars)));
        var totalChars = maxChars;
        if (contractBlock.Length > 0) maxChars = Math.Max(0, maxChars - contractBlock.Length - 2);

        var sb = new StringBuilder();
        sb.Append(Heading);

        var wroteAny = false;
        void AppendSingle(string title, ActiveWorkFact? fact)
        {
            if (fact is null || string.IsNullOrWhiteSpace(fact.Text))
            {
                if (!compactEmptySections)
                {
                    sb.Append("\n### ").Append(title);
                    wroteAny = true;
                }
                return;
            }
            var block = $"\n### {title}\n- {fact.Text}";
            if (sb.Length + block.Length > maxChars && wroteAny) return;
            sb.Append(block);
            wroteAny = true;
        }

        void AppendList(string title, ActiveWorkFact[] items)
        {
            if (items.Length == 0)
            {
                if (!compactEmptySections)
                {
                    sb.Append("\n### ").Append(title);
                    wroteAny = true;
                }
                return;
            }
            var sectionHeader = $"\n### {title}";
            var sectionBody = new StringBuilder();
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                var line = $"\n- {item.Text}";
                if (sb.Length + sectionHeader.Length + sectionBody.Length + line.Length > maxChars && wroteAny)
                    break;
                sectionBody.Append(line);
            }
            if (sectionBody.Length == 0) return;
            sb.Append(sectionHeader).Append(sectionBody);
            wroteAny = true;
        }

        AppendSingle(SecOriginalRequest, snapshot.OriginalRequest);
        AppendList(SecDone, snapshot.Done);
        AppendList(SecInProgress, snapshot.InProgress);
        AppendList(SecNotDone, snapshot.NotDone);
        AppendList(SecPromised, snapshot.PromisedNotDelivered);
        AppendList(SecWaitingOn, snapshot.WaitingOn);
        AppendSingle(SecFirstNextAction, snapshot.FirstNextAction);
        AppendList(SecHardFacts, snapshot.HardFacts);

        if (!wroteAny && compactEmptySections)
            return contractBlock;

        var rendered = sb.ToString();
        if (rendered.Length > maxChars)
        {
            if (maxChars <= Heading.Length) return contractBlock;
            var end = maxChars - 1;
            if (end > 0 && char.IsHighSurrogate(rendered[end - 1])) end--;
            rendered = rendered[..end] + "…";
        }
        if (contractBlock.Length == 0) return rendered;
        System.Diagnostics.Debug.Assert(rendered.Length + 2 + contractBlock.Length <= totalChars);
        return rendered + "\n\n" + contractBlock;
    }

    // A local summary opens with Active work, or with the contract block when nothing else is pinned.
    public static bool StartsWithHeader(string text) =>
        text.StartsWith(Heading + "\n", StringComparison.Ordinal) ||
        text.StartsWith(ContractLedgerRenderer.Heading + "\n", StringComparison.Ordinal);

    public static string StripExistingHeader(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!normalized.Contains(Heading, StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains(ContractLedgerRenderer.Heading, StringComparison.OrdinalIgnoreCase))
            return text.Trim();

        var result = new List<string>();
        bool inHeader = false;
        foreach (var line in normalized.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(Heading, StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(ContractLedgerRenderer.Heading, StringComparison.OrdinalIgnoreCase))
            {
                inHeader = true;
                continue;
            }
            if (inHeader && (trimmed.Length == 0 || trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("### ", StringComparison.Ordinal))) continue;
            inHeader = false;
            result.Add(line);
        }
        return string.Join('\n', result).Trim();
    }

    public static IReadOnlyList<ActiveWorkFact> ExtractHardFacts(string? text, long sourceSeq, string[]? attachmentIds = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list = new List<ActiveWorkFact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string value)
        {
            var clean = NormalizeLine(value);
            if (clean.Length == 0 || !seen.Add(clean)) return;
            list.Add(new ActiveWorkFact(clean, sourceSeq, attachmentIds));
        }

        // Labeled hard facts take precedence so slot-based retirement works deterministically.
        foreach (Match m in LabeledBranchRegex().Matches(text))
            Add("branch: " + m.Groups["val"].Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in BranchTokenRegex().Matches(text))
            if (!m.Value.Contains("://", StringComparison.Ordinal))
                Add("branch: " + m.Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in LabeledWorktreeRegex().Matches(text))
            Add("worktree: " + m.Groups["val"].Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in PathTokenRegex().Matches(text))
            Add("path: " + m.Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in LabeledCommitRegex().Matches(text))
            Add("commit: " + m.Groups["val"].Value.ToLowerInvariant());
        foreach (Match m in LabeledVersionRegex().Matches(text))
            Add("version: " + m.Groups["val"].Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in LabeledBuildRegex().Matches(text))
            Add("build: " + m.Groups["val"].Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ','));
        foreach (Match m in IssuePrRegex().Matches(text))
            Add(m.Value.Trim());

        return list;
    }

    private static IEnumerable<string> ExtractRetiredFactTokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (Match m in RetiredFactRegex().Matches(text))
        {
            var token = m.Groups["val"].Value.Trim('`', '"', '\'', ' ', '，', '。', '；', ',');
            if (token.Length > 0)
            {
                yield return token;
                if (!token.Contains(':'))
                {
                    yield return "branch: " + token;
                    yield return "commit: " + token;
                    yield return "version: " + token;
                    yield return "build: " + token;
                    yield return "path: " + token;
                    yield return "worktree: " + token;
                }
            }
        }
    }

    private static string? DetectFactSlot(string fact)
    {
        var idx = fact.IndexOf(':');
        if (idx <= 0 || idx > 12) return null;
        var prefix = fact[..idx].Trim().ToLowerInvariant();
        return prefix is "branch" or "worktree" or "commit" or "version" or "build" ? prefix : null;
    }

    private static ActiveWorkFact? FirstValid(params ActiveWorkFact?[] candidates)
    {
        foreach (var c in candidates)
            if (c is not null && !string.IsNullOrWhiteSpace(c.Text)) return c;
        return null;
    }

    private static void MergeSection(
        List<ActiveWorkFact> target,
        List<ActiveWorkFact>? first,
        ActiveWorkFact[]? second,
        int maxItems,
        int maxFactChars)
    {
        void AddAll(IEnumerable<ActiveWorkFact>? items)
        {
            if (items is null) return;
            foreach (var item in items)
            {
                if (target.Count >= maxItems) return;
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                var normalized = item with { Text = ClipText(NormalizeLine(item.Text), maxFactChars) };
                AddUnique(target, normalized, maxItems);
            }
        }
        AddAll(first);
        AddAll(second);
    }

    private static void AddUnique(List<ActiveWorkFact> target, ActiveWorkFact fact, int maxItems)
    {
        if (target.Count >= maxItems) return;
        var key = NormalizeKey(fact.Text);
        if (target.Any(existing => string.Equals(NormalizeKey(existing.Text), key, StringComparison.OrdinalIgnoreCase)))
            return;
        target.Add(fact);
    }

    private static IEnumerable<long> EnumerateSnapshotSeqs(ActiveWorkSnapshot s)
    {
        if (s.OriginalRequest is not null) yield return s.OriginalRequest.SourceSeq;
        if (s.FirstNextAction is not null) yield return s.FirstNextAction.SourceSeq;
        foreach (var f in s.Done) yield return f.SourceSeq;
        foreach (var f in s.InProgress) yield return f.SourceSeq;
        foreach (var f in s.NotDone) yield return f.SourceSeq;
        foreach (var f in s.PromisedNotDelivered) yield return f.SourceSeq;
        foreach (var f in s.WaitingOn) yield return f.SourceSeq;
        foreach (var f in s.HardFacts) yield return f.SourceSeq;
    }

    private static (long Seq, string Text) StripSeqTag(string line, long defaultSeq)
    {
        var m = LeadingSeqTagRegex().Match(line);
        if (m.Success && long.TryParse(m.Groups["seq"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return (parsed, m.Groups["text"].Value.Trim());
        return (defaultSeq, line);
    }

    private static string NormalizeLine(string text)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    private static string NormalizeKey(string text) => NormalizeLine(text).Trim();

    /// <summary>Surrogate-safe clipping counted in Unicode scalar values (runes).</summary>
    public static string ClipText(string text, int maxRunes)
    {
        if (string.IsNullOrEmpty(text) || maxRunes <= 0) return string.Empty;
        var count = 0;
        var sb = new StringBuilder(Math.Min(text.Length, maxRunes * 2));
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxRunes)
                return sb.Append('…').ToString();
            sb.Append(rune.ToString());
            count++;
        }
        return text;
    }

    [GeneratedRegex(@"(?:branch|分支)\s*[:：]\s*(?<val>[A-Za-z0-9._/\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledBranchRegex();

    [GeneratedRegex(@"\b(?:feat|fix|chore|docs|refactor|test|release|hotfix)/[A-Za-z0-9._\-/]+", RegexOptions.CultureInvariant)]
    private static partial Regex BranchTokenRegex();

    [GeneratedRegex(@"(?:worktree|工作树)\s*[:：]\s*(?<val>/[A-Za-z0-9._\-/]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledWorktreeRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9:/])(?:/Users/|/tmp/|/private/|/var/|/home/)[A-Za-z0-9._\-/]+", RegexOptions.CultureInvariant)]
    private static partial Regex PathTokenRegex();

    [GeneratedRegex(@"(?:commit|sha|提交)\s*[:：]?\s*`?(?<val>[0-9a-f]{7,40})`?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledCommitRegex();

    [GeneratedRegex(@"(?:version|版本)\s*[:：]\s*`?(?<val>v?\d+\.\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?)`?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledVersionRegex();

    [GeneratedRegex(@"(?:build|构建号?)\s*[:：#]?\s*`?(?<val>[A-Za-z0-9._\-]+)`?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledBuildRegex();

    [GeneratedRegex(@"\bPR\s*#\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IssuePrRegex();

    [GeneratedRegex(@"(?:retired|superseded|已废弃|已弃用|已删除分支)\s*[:：]?\s*`?(?<val>[A-Za-z0-9._/\-]+)`?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetiredFactRegex();

    [GeneratedRegex(@"^#(?<seq>\d+)\s+(?<text>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingSeqTagRegex();
}
