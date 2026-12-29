using System.Security.Cryptography;
using System.Text;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// M15 #333, M15-8, M15-9, Shiye R-11..R-13, Workbench R-61.
// Pure read-only extraction of one Q&A turn and its authoritative material provenance for Host-trusted
// longe.note.capture@1 dispatch.
// - Never exposes any Agent tool for capturing notes.
// - Never parses model answer prose for sourceKey, bookTitle, or sourcePointers.
// - Never writes to session .events journals (critical for incognito zero-trace guarantee).
// - Incognito sessions get an ephemeral in-memory random dedupeKey and null SessionPointer.

public sealed record CapturedTurnEntry(string Role, string Text);

public sealed record PreparedNoteCapture(
    string SessionId,
    long AnswerSeq,
    bool Incognito,
    string? SourceKey,
    string? BookTitle,
    string[] SourcePointers,
    CapturedTurnEntry[] Entries,
    string? SessionPointer,
    string DedupeKey,
    TurnMaterialSource[] UnsharedSources,
    bool TooLarge);

public sealed partial class AgentDesk
{
    private const int NoteCaptureMaxBytes = 64 * 1024;

    // Ephemeral RAM-only dedupe keys for incognito sessions: never persisted to disk, never contains sessionId,
    // disappears when the session/desk closes.
    private readonly Dictionary<(string SessionId, long AnswerSeq), string> incognitoCaptureKeys = [];

    /// <summary>M15 #333, Workbench R-61. Read-only preparation of one Q&amp;A answer for capture into Shiye Notes.
    /// Extracts question, answer and authoritative material provenance solely from the session journal (never from
    /// model output text), never mutates the journal, and enforces the 64 KiB no-truncation boundary.</summary>
    public PreparedNoteCapture PrepareNoteCapture(string sessionId, long answerSeq, string? bundledShiyeIdentity = null)
    {
        if (!Wire.ValidId(sessionId) || answerSeq <= 0)
            throw new DeskError("BAD_INPUT");

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(sessionId);
            var answerEntry = s.Events.FirstOrDefault(e => e.Seq == answerSeq && e.Item.Kind == "answer")
                ?? throw new DeskError("NO_SESSION");
            var taskId = answerEntry.Item.Task;
            Entry? acceptedEntry = null;
            if (!string.IsNullOrEmpty(taskId))
            {
                acceptedEntry = s.Events.LastOrDefault(e => e.Seq < answerSeq && e.Item.Kind == "accepted" && e.Item.Task == taskId);
            }
            acceptedEntry ??= s.Events.LastOrDefault(e => e.Seq < answerSeq && e.Item.Kind == "accepted");

            var entries = new List<CapturedTurnEntry>();
            if (acceptedEntry != null && !string.IsNullOrWhiteSpace(acceptedEntry.Item.Text))
                entries.Add(new CapturedTurnEntry("question", acceptedEntry.Item.Text));
            if (!string.IsNullOrWhiteSpace(answerEntry.Item.Text))
                entries.Add(new CapturedTurnEntry("answer", answerEntry.Item.Text));
            if (entries.Count == 0)
                throw new DeskError("BAD_INPUT");

            // Collect authoritative turn materials in strict order (NEVER from answerEntry.Item.Text!).
            var sources = new List<TurnMaterialSource>();
            var seenPointers = new HashSet<string>(StringComparer.Ordinal);
            void AddSource(TurnMaterialSource src)
            {
                if (string.IsNullOrWhiteSpace(src.ProviderIdentity) ||
                    string.IsNullOrWhiteSpace(src.ContainerId) ||
                    string.IsNullOrWhiteSpace(src.Pointer))
                    return;
                if (seenPointers.Add(src.Pointer))
                    sources.Add(src);
            }

            // 1. Authoritative MaterialSources attached to the accepted turn (e.g. #335 offer or synthetic sessions).
            if (acceptedEntry?.Item.MaterialSources is { Length: > 0 } attached)
            {
                foreach (var src in attached)
                    AddSource(src);
            }

            // 2. Authoritative referenced resource URIs on the accepted turn resolved against an actual resource grant.
            if (acceptedEntry?.Item.ReferencedUris is { Length: > 0 } uris)
            {
                var registry = EffectiveReferenceRegistry;
                foreach (var uri in uris)
                {
                    var parsed = ReferenceParser.ParseUri(uri, registry);
                    if (!parsed.Ok || parsed.Reference is not { IsItemAddress: true } refObj) continue;
                    if (!registry.TryGet(refObj.Kind, out var spec) || spec is not { UsesResourceGrant: true }) continue;
                    var grant = FindGrantForBook(s, refObj.Id, answerSeq);
                    if (grant == null || !spec.MatchesProvider(grant.AppIdentity)) continue;
                    var isShiye = !string.IsNullOrEmpty(bundledShiyeIdentity) &&
                        string.Equals(grant.AppIdentity, bundledShiyeIdentity, StringComparison.Ordinal);
                    AddSource(new TurnMaterialSource(
                        grant.AppIdentity,
                        grant.ResourceId,
                        grant.ResourceLabel,
                        uri,
                        grant.AppName,
                        AuthorizedToShiye: isShiye));
                }
            }

            // 3. Authoritative external resource reads executed in this turn via read_external_resource.
            if (!string.IsNullOrEmpty(taskId))
            {
                var readInTurn = s.Events.Any(e =>
                    e.Seq < answerSeq &&
                    e.Item.Task == taskId &&
                    e.Item.Kind == "tool" &&
                    ResourceGrantPolicy.IsReadTool(e.Item.Code));
                if (readInTurn)
                {
                    var grant = FindLatestGrantBefore(s, answerSeq);
                    if (grant != null)
                    {
                        var isShiye = !string.IsNullOrEmpty(bundledShiyeIdentity) &&
                            string.Equals(grant.AppIdentity, bundledShiyeIdentity, StringComparison.Ordinal);
                        var ptr = $"longe://note/{grant.ResourceId}";
                        AddSource(new TurnMaterialSource(
                            grant.AppIdentity,
                            grant.ResourceId,
                            grant.ResourceLabel,
                            ptr,
                            grant.AppName,
                            AuthorizedToShiye: isShiye));
                    }
                }
            }

            // M15-9 / #333: Multiple books -> primary sourceKey & bookTitle come from the FIRST authoritative source;
            // all remaining pointers stay in sourcePointers.
            string? sourceKey = null;
            string? bookTitle = null;
            if (sources.Count > 0)
            {
                sourceKey = $"{sources[0].ProviderIdentity}/{sources[0].ContainerId}";
                bookTitle = sources[0].BookTitle;
            }
            var sourcePointers = sources.Select(x => x.Pointer).ToArray();

            // Distinct non-Shiye provider apps whose materials are not authorized to Shiye require trusted confirmation.
            var unshared = new List<TurnMaterialSource>();
            var seenUnsharedProviders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var src in sources)
            {
                if (src.AuthorizedToShiye) continue;
                if (!string.IsNullOrEmpty(bundledShiyeIdentity) &&
                    string.Equals(src.ProviderIdentity, bundledShiyeIdentity, StringComparison.Ordinal))
                    continue;
                if (seenUnsharedProviders.Add(src.ProviderIdentity))
                    unshared.Add(src);
            }

            string? sessionPointer;
            string dedupeKey;
            if (s.Incognito)
            {
                // #333: Incognito omits sessionPointer and uses a RAM-only random dedupeKey (no sessionId).
                sessionPointer = null;
                if (!incognitoCaptureKeys.TryGetValue((s.Id, answerSeq), out dedupeKey!))
                {
                    dedupeKey = "ephemeral:" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                    incognitoCaptureKeys[(s.Id, answerSeq)] = dedupeKey;
                }
            }
            else
            {
                sessionPointer = $"longe://session/{s.Id}";
                dedupeKey = $"{sessionPointer}#{answerSeq}";
            }

            var tooLarge = EstimateCapturedBytes(entries, sourcePointers, sessionPointer) > NoteCaptureMaxBytes;
            return new PreparedNoteCapture(
                s.Id,
                answerSeq,
                s.Incognito,
                sourceKey,
                bookTitle,
                sourcePointers,
                [.. entries],
                sessionPointer,
                dedupeKey,
                [.. unshared],
                tooLarge);
        }
    }

    private static ResourceGrantMeta? FindGrantForBook(Conversation s, string bookId, long beforeSeq) =>
        s.Events.LastOrDefault(e =>
            e.Seq < beforeSeq &&
            e.Item.Kind == "resourceGranted" &&
            e.Item.ResourceGrant?.ResourceId == bookId)?.Item.ResourceGrant;

    private static ResourceGrantMeta? FindLatestGrantBefore(Conversation s, long beforeSeq) =>
        s.Events.LastOrDefault(e =>
            e.Seq < beforeSeq &&
            e.Item.Kind == "resourceGranted" &&
            e.Item.ResourceGrant != null)?.Item.ResourceGrant;

    private static int EstimateCapturedBytes(
        List<CapturedTurnEntry> entries,
        string[] sourcePointers,
        string? sessionPointer)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            sb.Append("【").Append(entries[i].Role == "question" ? "问" : "答").AppendLine("】");
            sb.AppendLine(entries[i].Text);
        }
        if (sourcePointers.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("出处：");
            foreach (var ptr in sourcePointers)
                sb.Append("- ").AppendLine(ptr);
        }
        if (!string.IsNullOrEmpty(sessionPointer))
        {
            sb.AppendLine();
            sb.Append("来源会话：").AppendLine(sessionPointer);
        }
        return Encoding.UTF8.GetByteCount(sb.ToString().TrimEnd());
    }

    /// <summary>M15 #333. Internal test/synthetic helper to append a synthetic Q&amp;A turn with explicit
    /// <see cref="TurnMaterialSource"/> provenance before #335 lands. Never exposed to models or untrusted pages.</summary>
    internal long RecordSyntheticProvenanceTurn(
        string sessionId,
        string question,
        string answer,
        TurnMaterialSource[]? materialSources = null)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(sessionId);
            var taskId = Wire.Id();
            var reqId = Wire.Id();
            var accepted = log.Append(s, new Note(
                "accepted",
                Text: question,
                Task: taskId,
                Phase: JobState.Accepted,
                Request: reqId,
                Executor: "longe",
                MaterialSources: materialSources is { Length: > 0 } ? materialSources : null));
            _ = accepted;
            var ans = log.Append(s, new Note(
                "answer",
                Text: answer,
                Task: taskId,
                Phase: JobState.Completed,
                Executor: "longe"));
            return ans.Seq;
        }
    }
}
