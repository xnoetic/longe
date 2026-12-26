using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Memory;

namespace Longe.Agent;

// M11 (#215), D-102, Memory R-1..R-8, A-1, A-3..A-12.
// Desktop AgentDesk integration for unified personal & project memory:
// - R-12 ProjectIdentity partition binding (revoking stops auto-recall; re-authorizing same folder re-attaches seamlessly);
// - Reference-only journal snapshots (`pinned_memory_snapshot`, `memory_recall_snapshot`) & zero-prose memory notices;
// - Desktop EgressTrustLevel mapping & unified live eviction gate on every turn and GroupTask failover;
// - Model tools `save_memory`, `propose_memory`, `search_past_sessions`;
// - Workbench memory management & pending-candidate operations guarded by Host IStorageGate.

internal sealed record MemoryListInput(
    string? Session = null,
    string? Scope = null,
    string? Category = null,
    bool IncludeArchived = true);

internal sealed record MemorySaveInput(
    string Action,
    string? Session = null,
    string? MemoryId = null,
    string? CandidateId = null,
    string? Content = null,
    string? Category = null,
    string? ScopeKind = null,
    string? ScopeId = null,
    bool? Pinned = null,
    string? SensitivityLevel = null,
    bool? AutoSaveEnabled = null,
    bool? CrossProjectArchiveSearch = null,
    string? TimeZoneId = null);

internal sealed record MemoryDeleteInput(
    string Action,
    string? Session = null,
    string? MemoryId = null,
    string? CandidateId = null);

internal sealed record MemoryMaintainInput(
    string Action,
    string? Session = null,
    string? ScopeKind = null,
    string? ScopeId = null,
    string? BatchId = null,
    bool ConfirmModifiedDiff = false,
    string? Format = null);

public sealed partial class AgentDesk
{
    private DesktopMemoryEngine? memoryEngine;

    private DesktopMemoryEngine Memory => memoryEngine ??= new DesktopMemoryEngine(
        binding.Store,
        binding.Space,
        CollectPastSessionsForArchiveSearch,
        time);

    /// <summary>
    /// R-1 §2 / A-1: Active memory partition for a desktop session.
    /// Uses R-12 ProjectIdentity (`s.Workspace`) ONLY while the project directory authorization is currently present;
    /// once authorization is removed, auto-recall falls back to Global; re-authorizing the same directory
    /// recomputes the identical R-12 digest and seamlessly re-attaches the original project memories.
    /// </summary>
    internal MemoryPartition ActiveMemoryPartition(Conversation? s)
    {
        if (s != null && !s.Tutorial && s.Workspace.Length > 0 && HasPresentWorkspace(s.Workspace, s.Tutorial))
            return MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, s.Workspace);

        return MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);
    }

    private static bool TryResolveToolTargetPartition(
        MemoryPartition active, string? requestedScope, out MemoryPartition target, out string? errorCode, out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;
        if (string.Equals(requestedScope, "global", StringComparison.OrdinalIgnoreCase))
        {
            target = MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);
            return true;
        }
        if (string.Equals(requestedScope, "project", StringComparison.OrdinalIgnoreCase))
        {
            if (active.ScopeKind != MemoryScopeKind.Project)
            {
                target = active;
                errorCode = "PROJECT_NOT_BOUND";
                errorMessage = "当前会话未绑定有效项目目录，不能写入 project 作用域记忆；请改用 global 或先绑定项目目录。";
                return false;
            }
            target = active;
            return true;
        }
        target = active;
        return true;
    }

    private static bool HasExternalOrToolContext(Conversation s, AttachmentStamp[]? files) =>
        (files is { Length: > 0 }) ||
        s.OwnEvents.Any(e => e.Item.Kind == "toolResult" || e.Item.Attachments is { Length: > 0 });

    private bool MemoryToolsEnabledFor(Conversation s, IModel model, string executor) =>
        executor == "longe" &&
        !s.Tutorial &&
        !s.Incognito &&
        !s.ReadOnly &&
        model.Profile.Dialogue &&
        LocalAgents.Seat(s.Model) == null;

    private MemoryProjectionResult? ProjectMemoryForJob(
        Job job,
        IReadOnlyList<MemorySnapshotRecord>? priorSnapshotsOverride = null,
        SensitivityLevel? sessionWatermarkOverride = null)
    {
        var s = job.Session;
        if (job.Executor != "longe" || s.Tutorial || s.Incognito || LocalAgents.Seat(s.Model) != null)
            return null;

        var effectiveMaxInput = job.Snapshot.Capacity > 0
            ? Math.Min(job.Snapshot.MaxInput, Math.Max(0, job.Snapshot.Capacity - job.Snapshot.Reserve))
            : job.Snapshot.MaxInput;

        var targetMaxLevel = DesktopEgressTrustMapper.MaxAllowedSensitivity(job.Model);
        var partition = ActiveMemoryPartition(s);

        return Memory.Projector.ProjectTurnAsync(new MemoryProjectionRequest(
            ActorPartition: partition,
            Mode: MemoryInjectionMode.NormalTurn,
            SessionIncognito: s.Incognito,
            CurrentTurnQuery: job.Question,
            EffectiveMaxInputBytes: effectiveMaxInput,
            TargetModelMaxLevel: targetMaxLevel,
            PriorSnapshots: priorSnapshotsOverride ?? s.MemorySnapshots,
            LastCompactionSummarySeq: s.LastSummarySeq,
            AsOfUtc: Now,
            SessionWatermark: sessionWatermarkOverride ?? s.WatermarkLevel)).GetAwaiter().GetResult();
    }

    private void ReprojectMemoryOnHandover(Job job)
    {
        var s = job.Session;
        if (job.Executor != "longe" || s.Tutorial || s.Incognito || LocalAgents.Seat(s.Model) != null)
            return;

        var newTargetMax = DesktopEgressTrustMapper.MaxAllowedSensitivity(job.Model);
        var midTurnProgress = job.Messages.Count > job.HistoryPrefixCount;
        var effectiveWatermark = midTurnProgress ? s.WatermarkLevel : job.PreTurnWatermark;

        // D-107 #1: Reject failover to a lower-trust source once prior turns or mid-turn steps already carry higher sensitivity.
        if (effectiveWatermark > newTargetMax)
            throw new DeskError("WATERMARK_EXCEEDED");

        if (job.MemoryProjection is null) return;

        // Rebuild ONLY the prefix [0..HistoryPrefixCount) from PreTurnHistoryRows + snapshots <= TurnStartSeq,
        // preserving any in-turn assistant/tool messages [HistoryPrefixCount..] and never duplicating job.Question.
        var suffix = job.Messages.Skip(job.HistoryPrefixCount).ToList();
        var preTurnSnapshots = s.MemorySnapshots.Where(snap => snap.SequenceNumber <= job.TurnStartSeq).ToArray();
        job.MemoryProjection = ProjectMemoryForJob(job, preTurnSnapshots, effectiveWatermark);

        job.Messages.Clear();
        job.Messages.AddRange(BuildHistoryLinesWithMemorySnapshots(
            job.PreTurnHistoryRows,
            job.MemoryProjection,
            job.Question,
            job.Files,
            tagSourceSeq: job.MemoryToolsEnabled,
            currentAcceptedSeq: job.AcceptedUserSeq,
            session: s));
        Materialize(job);
        job.HistoryPrefixCount = job.Messages.Count;
        if (suffix.Count > 0) job.Messages.AddRange(suffix);
    }

    private static bool IsGenuineUserTypedEntry(Conversation? session, long seq)
    {
        if (session is null || seq < 1 || seq > session.Events.Count) return false;
        var item = session.Events[(int)seq - 1].Item;
        // Authority.cs appends program-generated plan-acceptance `accepted` frames with ProjectPlan != null;
        // only entries with ProjectPlan == null were typed directly by the user.
        return item.Kind == "accepted" && item.ProjectPlan == null;
    }

    private static void TagCurrentTurnUserMessage(Job job)
    {
        if (!job.MemoryToolsEnabled || job.AcceptedUserSeq < 1 || job.HistoryPrefixCount < 1) return;
        var idx = job.HistoryPrefixCount - 1;
        if (idx >= job.Messages.Count) return;
        var line = job.Messages[idx];
        var prefix = $"[sourceSeq={job.AcceptedUserSeq}]\n";
        if (line.Role == "user" && !line.Content.StartsWith("[sourceSeq=", StringComparison.Ordinal))
            job.Messages[idx] = line with { Content = prefix + line.Content };
    }

    private static List<Line> BuildHistoryLinesWithMemorySnapshots(
        HistoryItem[] rows,
        MemoryProjectionResult? projection,
        string question,
        LineFile[]? files,
        bool tagSourceSeq = false,
        long currentAcceptedSeq = 0,
        Conversation? session = null)
    {
        var lines = new List<Line>(rows.Length + 6);
        var replayed = projection?.ReplayedSnapshots
            .Where(b => !string.IsNullOrEmpty(b.RenderedBlock))
            .OrderBy(b => b.SequenceNumber)
            .ToArray() ?? [];

        var snapIdx = 0;
        foreach (var row in rows)
        {
            // Place each surviving historical pinned/recall snapshot right before the historical turn that followed it.
            while (snapIdx < replayed.Length && replayed[snapIdx].SequenceNumber <= row.Seq)
            {
                lines.Add(new Line("user", replayed[snapIdx].RenderedBlock));
                snapIdx++;
            }
            var role = row.Kind is "accepted" or "answered" or "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend"
                ? "user" : "assistant";
            var content = tagSourceSeq && row.Kind == "accepted" && IsGenuineUserTypedEntry(session, row.Seq)
                ? $"[sourceSeq={row.Seq}]\n{row.Text}"
                : row.Text;
            lines.Add(new Line(
                role,
                content,
                Files: row.Files?.Select(f => new LineFile(f)).ToArray()));
        }

        while (snapIdx < replayed.Length)
        {
            lines.Add(new Line("user", replayed[snapIdx].RenderedBlock));
            snapIdx++;
        }

        if (!string.IsNullOrEmpty(projection?.NewPinnedBlock))
            lines.Add(new Line("user", projection.NewPinnedBlock));
        if (!string.IsNullOrEmpty(projection?.NewRecallBlock))
            lines.Add(new Line("user", projection.NewRecallBlock));

        var currentText = tagSourceSeq && currentAcceptedSeq > 0
            ? $"[sourceSeq={currentAcceptedSeq}]\n{question}"
            : question;
        lines.Add(new Line("user", currentText, Files: files));
        return lines;
    }

    private void CommitTurnMemorySnapshots(Conversation s, Job job)
    {
        var proj = job.MemoryProjection;
        if (proj is null || s.Incognito) return;

        var watermarkPersisted = false;
        if (proj.NewPinnedSnapshotRefs.Count > 0)
        {
            // Reference-only snapshot: NEVER writes memory prose into session .events file (R-4 §2, A-5).
            log.Append(s, new Note(
                MemorySnapshotCodec.PinnedSnapshotEntryKind,
                Task: job.Id,
                Generation: binding.Generation,
                Watermark: proj.HighestInjectedSensitivity,
                MemorySnapshot: proj.NewPinnedSnapshotRefs.ToArray()));
            watermarkPersisted = true;
        }

        if (proj.NewRecallSnapshotRefs.Count > 0)
        {
            log.Append(s, new Note(
                MemorySnapshotCodec.RecallSnapshotEntryKind,
                Task: job.Id,
                Generation: binding.Generation,
                Watermark: proj.HighestInjectedSensitivity,
                MemorySnapshot: proj.NewRecallSnapshotRefs.ToArray()));
            watermarkPersisted = true;
        }

        if (!watermarkPersisted && proj.HighestInjectedSensitivity > s.WatermarkLevel)
        {
            log.Append(s, new Note(
                "memoryWatermark",
                Task: job.Id,
                Generation: binding.Generation,
                Watermark: proj.HighestInjectedSensitivity));
        }

        if (proj.SkippedHighSensitivityCount > 0)
        {
            log.Append(s, new Note(
                "memoryNotice",
                Text: $"本次因当前模型信任级别限制，少带了 {proj.SkippedHighSensitivityCount} 条较高敏感级别的记忆。",
                Task: job.Id,
                Generation: binding.Generation,
                MemoryNotice: new MemoryNoticeRecord("skipped_high_sensitivity", SkippedCount: proj.SkippedHighSensitivityCount)));
        }
    }

    internal IReadOnlyList<PastSessionRecord> CollectPastSessionsForArchiveSearch(string? excludeSessionId)
    {
        string[] sessionIds;
        lock (sync)
        {
            sessionIds = log.List();
        }

        // Read past session journals outside `sync` using a read-only Journal instance so disk I/O
        // never blocks live workbench operations and never mutates the writer's cache.
        using var archiveLog = new Journal(binding.Store, binding.Identity, time, binding.Owners, binding.Space);
        var results = new List<PastSessionRecord>();
        foreach (var id in sessionIds)
        {
            if (!string.IsNullOrEmpty(excludeSessionId) && string.Equals(id, excludeSessionId, StringComparison.Ordinal))
                continue;

            Conversation s;
            try { s = archiveLog.Read(id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or JsonException)
            { continue; }

            if (s.Tutorial || s.Blank) continue;

            var partition = s.Workspace.Length > 0
                ? MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, s.Workspace)
                : MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);

            // Respect fork redaction & revoke boundaries so redacted/revoked history never leaks into archive search.
            var visibleAfterSeq = Math.Max(
                s.Origin?.RedactedThrough ?? 0,
                s.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);

            var snippets = s.Events
                .Where(e => e.Seq > visibleAfterSeq &&
                            e.Item.Kind is "accepted" or "answer" or "plan" or "summary" &&
                            !string.IsNullOrWhiteSpace(e.Item.Text))
                .Select(e => new PastSessionMessageSnippet(
                    e.Seq,
                    e.Item.Kind == "accepted" ? "user" : "assistant",
                    e.Item.Text,
                    e.Time))
                .ToArray();

            // Skip sessions with no surviving unredacted messages so auto-titles derived from revoked turns never leak.
            if (snippets.Length == 0) continue;

            var updated = s.Events.Count > 0 ? s.Events[^1].Time : Now;
            results.Add(new PastSessionRecord(
                SessionId: s.Id,
                Title: s.ListTitle,
                OwnerPartition: partition,
                Incognito: s.Incognito,
                WatermarkLevel: s.WatermarkLevel,
                UpdatedAtUtc: updated,
                Messages: snippets));
        }
        return results;
    }

    /// <summary>Executes `save_memory`, `propose_memory`, or `search_past_sessions` called by the model in a turn.</summary>
    private async Task<string> ExecuteDesktopMemoryToolAsync(Job job, ToolCall call, string stepKey)
    {
        var s = job.Session;

        if (call.Name == DesktopMemoryTools.SearchPastSessions)
        {
            var args = Contracts.Parse<DesktopMemoryTools.SearchPastSessionsArgs>(call);
            MemoryPartition actorPartition;
            bool allowCrossProject;
            bool incognito;
            SensitivityLevel targetMax;
            string currentSessionId;
            lock (sync)
            {
                Check(job);
                actorPartition = ActiveMemoryPartition(s);
                allowCrossProject = s.CrossProjectArchiveSearch;
                incognito = s.Incognito;
                targetMax = DesktopEgressTrustMapper.MaxAllowedSensitivity(job.Model);
                currentSessionId = s.Id;
                job.TurnHadExternalOrToolOutput = true;
            }

            // Execute disk-backed session scan OUTSIDE `lock (sync)`.
            var searchResult = await Memory.ArchiveSearch.SearchAsync(new PastSessionSearchRequest(
                ActorPartition: actorPartition,
                Query: args.Query,
                Limit: args.Limit,
                CurrentSessionIncognito: incognito,
                TargetModelMaxLevel: targetMax,
                CrossClientSessionRead: false,
                AllowCrossProjectFromHostPolicy: allowCrossProject,
                CurrentSessionId: currentSessionId)).ConfigureAwait(false);

            lock (sync)
            {
                Check(job);
                // D-107 #1 / Probe W2/P8: Monotonically raise session watermark when search matches higher-sensitivity sessions.
                var nextWatermark = searchResult.MaxMatchedSensitivityLevel > s.WatermarkLevel
                    ? searchResult.MaxMatchedSensitivityLevel
                    : (SensitivityLevel?)null;
                log.Append(s, new Note(
                    "toolResult",
                    $"过往会话检索命中 {searchResult.Matches.Count} 条" +
                        (searchResult.SkippedHighSensitivitySessions > 0
                            ? $"（跳过高敏 {searchResult.SkippedHighSensitivitySessions} 条）"
                            : ""),
                    job.Id,
                    Step: stepKey,
                    Generation: binding.Generation,
                    Watermark: nextWatermark));
            }
            return searchResult.RenderedFenceOutput;
        }

        if (call.Name == DesktopMemoryTools.SaveMemory)
        {
            var args = Contracts.Parse<DesktopMemoryTools.SaveMemoryArgs>(call);
            MemoryWriteOutcome outcome;
            lock (sync)
            {
                Check(job);
                binding.Space.RequireChange();
                var settings = Memory.Store.GetSettings(DesktopMemoryEngine.LocalProfileId);
                var actorPartition = ActiveMemoryPartition(s);
                if (!TryResolveToolTargetPartition(actorPartition, args.Scope, out var targetPartition, out var scopeErrCode, out var scopeErrMsg))
                {
                    outcome = new MemoryWriteOutcome(false, 422, ErrorCode: scopeErrCode, ErrorMessage: scopeErrMsg);
                }
                else
                {
                    // Strictly resolve committed sourceSeq from the session journal.
                    // ONLY `Kind == "accepted" && ProjectPlan == null` represents text typed directly by the user (`IsTypedByUser = true`).
                    MemorySourceMessageFact? sourceFact = null;
                    if (args.SourceSeq >= 1 && args.SourceSeq <= s.Events.Count)
                    {
                        var entry = s.Events[(int)args.SourceSeq - 1];
                        var kind = entry.Item.Kind;
                        var isUserTyped = kind == "accepted" && entry.Item.ProjectPlan == null;
                        var srcKind = isUserTyped
                            ? MemoryWriteSourceKind.UserTyped
                            : kind switch
                            {
                                "answered" => MemoryWriteSourceKind.InterviewOption,
                                "toolResult" => MemoryWriteSourceKind.ToolOutput,
                                "answer" or "plan" => MemoryWriteSourceKind.AssistantReply,
                                _ => MemoryWriteSourceKind.ToolOutput
                            };
                        var role = kind is "accepted" or "answered" ? "user" : kind == "toolResult" ? "tool" : "assistant";
                        sourceFact = new MemorySourceMessageFact(s.Id, entry.Seq, role, isUserTyped, srcKind, entry.Item.Text);
                    }

                    outcome = Memory.ProvenanceGate.DirectSaveAsync(new DirectSaveMemoryRequest(
                        ActorPartition: actorPartition,
                        TargetPartition: targetPartition,
                        SessionId: s.Id,
                        SourceSeq: args.SourceSeq,
                        CommittedSourceMessage: sourceFact,
                        ProposedContent: args.Content,
                        Category: DesktopMemoryTools.ParseCategory(args.Category, MemoryCategory.Preference),
                        SessionIncognito: s.Incognito,
                        AutoSaveEnabled: settings.AutoSaveEnabled,
                        SessionWatermark: s.WatermarkLevel,
                        TimeZoneId: DesktopMemoryEngine.LocalTimeZoneId())).GetAwaiter().GetResult();
                }

                if (outcome.Succeeded && outcome.Memory is { } saved)
                {
                    // Reference-only notice in journal: NEVER stores memory prose in .events (A-5, A-7).
                    log.Append(s, new Note(
                        "memorySaved",
                        Task: job.Id,
                        Step: stepKey,
                        Generation: binding.Generation,
                        MemoryNotice: new MemoryNoticeRecord(
                            Kind: "saved",
                            MemoryId: saved.MemoryId,
                            SourceSeq: saved.SourceSeq,
                            Category: saved.Category.ToString().ToLowerInvariant(),
                            ScopeKind: saved.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
                            ScopeId: saved.ScopeId,
                            SensitivityLevel: saved.SensitivityLevel.ToString())));
                    log.Append(s, new Note("toolResult", "已记住一条个人记忆", job.Id, Step: stepKey, Generation: binding.Generation));
                }
                else
                {
                    // Zero-prose rejection audit note for provenance / policy denials (R-2 §1, Probe D2).
                    log.Append(s, new Note(
                        "memoryRejected",
                        Task: job.Id,
                        Step: stepKey,
                        Code: outcome.ErrorCode,
                        Generation: binding.Generation,
                        MemoryNotice: new MemoryNoticeRecord(
                            Kind: "rejected",
                            SourceSeq: args.SourceSeq)));
                    log.Append(s, new Note("toolResult", $"直存拒收：{outcome.ErrorCode}", job.Id, Step: stepKey, Code: outcome.ErrorCode, Generation: binding.Generation));
                }
            }

            return JsonSerializer.Serialize(new
            {
                ok = outcome.Succeeded,
                statusCode = outcome.StatusCode,
                memoryId = outcome.Memory?.MemoryId,
                errorCode = outcome.ErrorCode,
                error = outcome.ErrorMessage
            }, CoreDigest.Json);
        }

        if (call.Name == DesktopMemoryTools.ProposeMemory)
        {
            var args = Contracts.Parse<DesktopMemoryTools.ProposeMemoryArgs>(call);
            MemoryWriteOutcome outcome;
            lock (sync)
            {
                Check(job);
                binding.Space.RequireChange();
                var settings = Memory.Store.GetSettings(DesktopMemoryEngine.LocalProfileId);
                var actorPartition = ActiveMemoryPartition(s);
                if (!TryResolveToolTargetPartition(actorPartition, args.Scope, out var targetPartition, out var scopeErrCode, out var scopeErrMsg))
                {
                    outcome = new MemoryWriteOutcome(false, 422, ErrorCode: scopeErrCode, ErrorMessage: scopeErrMsg);
                }
                else
                {
                    var seqs = args.SourceSeqs ?? [job.AcceptedUserSeq > 0 ? job.AcceptedUserSeq : s.Seq];
                    var sourceFacts = new List<MemorySourceMessageFact>(seqs.Length);
                    var refsIncludeNonUser = false;
                    foreach (var seq in seqs)
                    {
                        if (seq < 1 || seq > s.Events.Count)
                        {
                            refsIncludeNonUser = true;
                            continue;
                        }
                        var entry = s.Events[(int)seq - 1];
                        var kind = entry.Item.Kind;
                        var isUserTyped = kind == "accepted" && entry.Item.ProjectPlan == null;
                        if (!isUserTyped) refsIncludeNonUser = true;
                        var srcKind = isUserTyped
                            ? MemoryWriteSourceKind.UserTyped
                            : kind switch
                            {
                                "answered" => MemoryWriteSourceKind.InterviewOption,
                                "toolResult" => MemoryWriteSourceKind.ToolOutput,
                                "answer" or "plan" => MemoryWriteSourceKind.AssistantReply,
                                _ => MemoryWriteSourceKind.ToolOutput
                            };
                        var role = kind is "accepted" or "answered" ? "user" : kind == "toolResult" ? "tool" : "assistant";
                        sourceFacts.Add(new MemorySourceMessageFact(s.Id, entry.Seq, role, isUserTyped, srcKind, entry.Item.Text));
                    }

                    var originKind = job.TurnHadExternalOrToolOutput && refsIncludeNonUser
                        ? MemorySourceOriginKind.ToolOrExternal
                        : job.TurnHadExternalOrToolOutput || refsIncludeNonUser
                            ? MemorySourceOriginKind.Mixed
                            : MemorySourceOriginKind.UserMultiTurn;

                    outcome = Memory.ProvenanceGate.ProposeAsync(new ProposeMemoryRequest(
                        ActorPartition: actorPartition,
                        TargetPartition: targetPartition,
                        SessionId: s.Id,
                        ProposedContent: args.Content,
                        Category: DesktopMemoryTools.ParseCategory(args.Category, MemoryCategory.Lesson),
                        Reason: args.Reason ?? "总结自当前对话",
                        SourceOriginKind: originKind,
                        SourceSeqs: seqs,
                        SessionIncognito: s.Incognito,
                        AutoSaveEnabled: settings.AutoSaveEnabled,
                        CurrentTurnProposalCount: job.TurnProposalCount,
                        SessionWatermark: s.WatermarkLevel,
                        TimeZoneId: DesktopMemoryEngine.LocalTimeZoneId(),
                        SourceMessages: sourceFacts,
                        SessionHadExternalOrToolOutput: job.TurnHadExternalOrToolOutput)).GetAwaiter().GetResult();
                }

                if (outcome.Succeeded && outcome.Candidate is { } cand)
                {
                    job.TurnProposalCount++;
                    // Reference-only notice in journal: live candidate text is fetched from SQLite on Snapshot().
                    log.Append(s, new Note(
                        "memoryProposed",
                        Task: job.Id,
                        Step: stepKey,
                        Generation: binding.Generation,
                        MemoryNotice: new MemoryNoticeRecord(
                            Kind: "proposed",
                            CandidateId: cand.CandidateId,
                            Category: cand.Category.ToString().ToLowerInvariant(),
                            ScopeKind: cand.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
                            ScopeId: cand.ScopeId,
                            SensitivityLevel: cand.SensitivityLevel.ToString(),
                            SourceOriginKind: cand.SourceOriginKind.ToString())));
                    log.Append(s, new Note("toolResult", "已提交 1 条建议记住（待用户确认）", job.Id, Step: stepKey, Generation: binding.Generation));
                }
                else
                {
                    log.Append(s, new Note("toolResult", $"建议记住未受理：{outcome.ErrorCode}", job.Id, Step: stepKey, Code: outcome.ErrorCode, Generation: binding.Generation));
                }
            }

            return JsonSerializer.Serialize(new
            {
                ok = outcome.Succeeded,
                statusCode = outcome.StatusCode,
                candidateId = outcome.Candidate?.CandidateId,
                errorCode = outcome.ErrorCode,
                error = outcome.ErrorMessage
            }, CoreDigest.Json);
        }

        await Task.CompletedTask;
        throw new DeskError("DENIED");
    }

    // ========================================================================
    // Workbench UI Operations: memoryList / memorySave / memoryDelete / memoryMaintain
    // ========================================================================

    private object MemoryList(MemoryListInput input)
    {
        Conversation? s = !string.IsNullOrWhiteSpace(input.Session) && Wire.ValidId(input.Session)
            ? TryReadSession(input.Session) : null;
        var activePartition = ActiveMemoryPartition(s);
        var settings = Memory.Store.GetSettings(DesktopMemoryEngine.LocalProfileId);

        var allMemories = Memory.Store.ListMemoriesAsync(new MemoryQueryFilter(
            OwnerPartition: activePartition,
            IncludeArchived: input.IncludeArchived,
            IncludeAllDesktopScopes: true)).GetAwaiter().GetResult();

        var activeList = allMemories.Where(m => m.Status == MemoryLifecycleStatus.Active).ToArray();
        var archivedList = allMemories.Where(m => m.Status == MemoryLifecycleStatus.ArchivedSuperseded).ToArray();

        // Filter view by requested scope/category for convenience while still computing full pinned quota.
        IEnumerable<MemoryRecord> filtered = activeList;
        if (string.Equals(input.Scope, "global", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(m => m.ScopeKind == MemoryScopeKind.Global);
        else if (string.Equals(input.Scope, "project", StringComparison.OrdinalIgnoreCase) && s is { Workspace.Length: > 0 })
            filtered = filtered.Where(m => m.ScopeKind == MemoryScopeKind.Project && m.ScopeId == s.Workspace);

        if (!string.IsNullOrWhiteSpace(input.Category) && !string.Equals(input.Category, "all", StringComparison.OrdinalIgnoreCase))
        {
            var cat = DesktopMemoryTools.ParseCategory(input.Category, MemoryCategory.Context);
            filtered = filtered.Where(m => m.Category == cat);
        }

        var pinnedActive = activeList
            .Where(m => m.Pinned && MemoryPolicyDecisions.CanAccessPartition(
                activePartition, m.ToPartition(MemoryHostKind.Desktop), MemoryOp.Read, false, false, false))
            .ToArray();
        var pinnedBytes = pinnedActive.Length == 0
            ? 0
            : CoreDigest.Utf8ByteCount(Memory.Projector.RenderFenceBlock(MemorySnapshotKind.Pinned, pinnedActive));

        var candidates = Memory.Store.ListCandidatesAsync(activePartition, includeAllDesktopScopes: true)
            .GetAwaiter().GetResult();

        var batches = archivedList
            .Where(m => !string.IsNullOrWhiteSpace(m.ConsolidationBatchId))
            .GroupBy(m => m.ConsolidationBatchId!, StringComparer.Ordinal)
            .Select(g => new
            {
                batchId = g.Key,
                archivedAtUtc = g.Max(x => x.ArchivedAtUtc ?? x.UpdatedAtUtc),
                supersededBy = g.First().SupersededBy,
                count = g.Count(),
                items = g.Select(FormatMemoryDto).ToArray()
            })
            .OrderByDescending(b => b.archivedAtUtc)
            .ToArray();

        return new
        {
            autoSaveEnabled = settings.AutoSaveEnabled,
            sessionIncognito = s?.Incognito ?? false,
            crossProjectArchiveSearch = s?.CrossProjectArchiveSearch ?? false,
            activeScopeKind = activePartition.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
            activeScopeId = activePartition.NormalizedScopeId,
            activeProjectName = s?.Project,
            pinnedBytesUsed = pinnedBytes,
            pinnedBytesLimit = MemoryPolicyDecisions.PinnedCoreMaxBytes,
            candidateQueueLimit = MemoryPolicyDecisions.DefaultPartitionCandidateQueueLimit,
            memories = filtered.Select(FormatMemoryDto).ToArray(),
            candidates = candidates.Select(FormatCandidateDto).ToArray(),
            archivedBatches = batches
        };
    }

    private object MemorySave(MemorySaveInput input)
    {
        binding.Space.RequireChange();
        Conversation? s = !string.IsNullOrWhiteSpace(input.Session) && Wire.ValidId(input.Session)
            ? TryReadSession(input.Session) : null;
        var activePartition = ActiveMemoryPartition(s);

        switch (input.Action)
        {
            case "settings":
            {
                var current = Memory.Store.GetSettings(DesktopMemoryEngine.LocalProfileId);
                var updated = current with
                {
                    AutoSaveEnabled = input.AutoSaveEnabled ?? current.AutoSaveEnabled
                };
                Memory.Store.SaveSettings(DesktopMemoryEngine.LocalProfileId, updated, Now);
                if (s != null && input.CrossProjectArchiveSearch.HasValue && !s.ReadOnly && !s.Archived)
                {
                    log.Append(s, new Note("memoryScope", input.CrossProjectArchiveSearch.Value ? "cross" : "project"));
                }
                return new { ok = true, autoSaveEnabled = updated.AutoSaveEnabled, crossProjectArchiveSearch = s?.CrossProjectArchiveSearch ?? false };
            }

            case "create":
            {
                var content = Wire.Plain(input.Content, 8000).Trim();
                var scopeKind = string.Equals(input.ScopeKind, "project", StringComparison.OrdinalIgnoreCase)
                    ? MemoryScopeKind.Project
                    : MemoryScopeKind.Global;
                var scopeId = scopeKind == MemoryScopeKind.Project
                    ? (!string.IsNullOrWhiteSpace(input.ScopeId) ? input.ScopeId.Trim() : activePartition.NormalizedScopeId)
                    : string.Empty;
                if (scopeKind == MemoryScopeKind.Project && string.IsNullOrEmpty(scopeId))
                    throw new DeskError("WORKSPACE");

                var requestedSens = ParseSensitivityOrDefault(input.SensitivityLevel, SensitivityLevel.Public);
                if (s != null && !s.Incognito)
                    requestedSens = SensitivityPolicy.Raise(requestedSens, s.WatermarkLevel);

                var tz = string.IsNullOrWhiteSpace(input.TimeZoneId) ? DesktopMemoryEngine.LocalTimeZoneId() : input.TimeZoneId;
                var anchors = MemoryTimeAnchorParser.Parse(content, Now, tz);
                var record = new MemoryRecord(
                    MemoryId: $"mem_{Guid.NewGuid():N}",
                    TenantId: MemoryPartition.DesktopTenantId,
                    ClientAppId: MemoryPartition.DesktopClientAppId,
                    AccountId: DesktopMemoryEngine.LocalProfileId,
                    ScopeKind: scopeKind,
                    ScopeId: scopeId,
                    Category: DesktopMemoryTools.ParseCategory(input.Category, MemoryCategory.Context),
                    Content: content,
                    ContentSha256: MemoryContentDigest.ComputeSha256(content),
                    Pinned: input.Pinned ?? false,
                    PinOrder: 0,
                    SourceSessionId: s is { Incognito: false } ? s.Id : null,
                    SourceSeq: null,
                    SensitivityLevel: requestedSens,
                    AutoSaved: false,
                    TimeZoneId: anchors.TimeZoneId,
                    OriginAnchorsJson: anchors.ToJson(),
                    Status: MemoryLifecycleStatus.Active,
                    SupersededBy: null,
                    ConsolidationBatchId: null,
                    ArchivedAtUtc: null,
                    TokensText: MemoryTokenizer.BuildTokensText(content),
                    CreatedAtUtc: Now,
                    UpdatedAtUtc: Now);
                if (record.Pinned && WouldExceedPinnedBudget(activePartition, record))
                    return new { ok = false, errorCode = "PINNED_BUDGET_EXCEEDED", error = "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容后再置顶。" };
                Memory.Store.CreateMemoryAsync(record).GetAwaiter().GetResult();
                return new { ok = true, memory = FormatMemoryDto(record) };
            }

            case "update":
            {
                if (string.IsNullOrWhiteSpace(input.MemoryId)) throw new DeskError("BAD_INPUT");
                var existing = Memory.Store.GetMemoryByIdAsync(input.MemoryId).GetAwaiter().GetResult()
                    ?? throw new DeskError("NO_SESSION");
                if (existing.Status != MemoryLifecycleStatus.Active)
                    return new { ok = false, errorCode = "MEMORY_ARCHIVED", error = "归档记忆只读，请先还原整理批次。" };
                var nextContent = input.Content != null ? Wire.Plain(input.Content, 8000).Trim() : existing.Content;
                var nextCategory = input.Category != null
                    ? DesktopMemoryTools.ParseCategory(input.Category, existing.Category)
                    : existing.Category;
                var nextPinned = input.Pinned ?? existing.Pinned;
                var nextSens = input.SensitivityLevel != null
                    ? ParseSensitivityOrDefault(input.SensitivityLevel, existing.SensitivityLevel)
                    : existing.SensitivityLevel;
                // D-107 #3: Editing a committed memory cannot lower its sensitivity level.
                if (!MemoryPolicyDecisions.CanEditSensitivity(existing.SensitivityLevel, nextSens))
                    return new
                    {
                        ok = false,
                        errorCode = MemoryPolicyDecisions.ErrorSensitivityDowngradeDenied,
                        error = "已提交的高敏记忆不可在原地降敏；如需降敏，请彻底删除该条目后重新创建。"
                    };

                var anchorsJson = existing.OriginAnchorsJson;
                var tz = existing.TimeZoneId;
                if (!string.Equals(nextContent, existing.Content, StringComparison.Ordinal))
                {
                    var prevAnchors = OriginAnchorMetadata.TryParseJson(existing.OriginAnchorsJson);
                    var mergedAnchors = MemoryTimeAnchorParser.MergeAnchorsPreservingUnchanged(
                        prevAnchors,
                        additionalPriorAnchors: null,
                        nextContent,
                        Now,
                        input.TimeZoneId ?? existing.TimeZoneId);
                    anchorsJson = mergedAnchors.ToJson();
                    tz = mergedAnchors.TimeZoneId;
                }

                // Guarantee strictly monotonic updated_at_utc even within the same clock tick so manual edits
                // on a consolidation product always trigger diff confirmation (R-7 §3).
                var nextUpdatedAt = Now > existing.UpdatedAtUtc ? Now : existing.UpdatedAtUtc.AddTicks(1);
                var updated = existing with
                {
                    Content = nextContent,
                    ContentSha256 = MemoryContentDigest.ComputeSha256(nextContent),
                    Category = nextCategory,
                    Pinned = nextPinned,
                    SensitivityLevel = nextSens,
                    TimeZoneId = tz,
                    OriginAnchorsJson = anchorsJson,
                    TokensText = MemoryTokenizer.BuildTokensText(nextContent),
                    UpdatedAtUtc = nextUpdatedAt
                };
                if (updated.Pinned && WouldExceedPinnedBudget(activePartition, updated))
                    return new { ok = false, errorCode = "PINNED_BUDGET_EXCEEDED", error = "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容后再置顶。" };
                if (Memory.Store.UpdateMemoryAsync(updated, expectedUpdatedAt: existing.UpdatedAtUtc).GetAwaiter().GetResult() is null)
                    return new { ok = false, errorCode = "MEMORY_CHANGED", error = "记忆已更改，请刷新后重试。" };
                return new { ok = true, memory = FormatMemoryDto(updated) };
            }

            case "promote":
            {
                if (string.IsNullOrWhiteSpace(input.CandidateId)) throw new DeskError("BAD_INPUT");
                var existingCand = Memory.Store.GetCandidateByIdAsync(input.CandidateId).GetAwaiter().GetResult();
                // Allow promoting from the memory manager across desktop scopes owned by this local profile.
                var actorForPromote = existingCand != null && existingCand.ScopeKind == MemoryScopeKind.Project
                    ? MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, existingCand.ScopeId)
                    : activePartition;

                // Probe D2: Enforce the 2 KiB Pinned Core budget before promoting with Pinned=true.
                if (input.Pinned == true && existingCand != null)
                {
                    var previewContent = string.IsNullOrWhiteSpace(input.Content)
                        ? existingCand.Content
                        : Wire.Plain(input.Content, 8000).Trim();
                    var previewCategory = input.Category != null
                        ? DesktopMemoryTools.ParseCategory(input.Category, existingCand.Category)
                        : existingCand.Category;
                    var previewRecord = new MemoryRecord(
                        MemoryId: $"preview_{Guid.NewGuid():N}",
                        TenantId: existingCand.TenantId,
                        ClientAppId: existingCand.ClientAppId,
                        AccountId: existingCand.AccountId,
                        ScopeKind: existingCand.ScopeKind,
                        ScopeId: existingCand.ScopeId,
                        Category: previewCategory,
                        Content: previewContent,
                        ContentSha256: MemoryContentDigest.ComputeSha256(previewContent),
                        Pinned: true,
                        PinOrder: 0,
                        SourceSessionId: existingCand.SourceSessionId,
                        SourceSeq: null,
                        SensitivityLevel: existingCand.SensitivityLevel,
                        AutoSaved: false,
                        TimeZoneId: existingCand.TimeZoneId,
                        OriginAnchorsJson: existingCand.OriginAnchorsJson,
                        Status: MemoryLifecycleStatus.Active,
                        SupersededBy: null,
                        ConsolidationBatchId: null,
                        ArchivedAtUtc: null,
                        TokensText: string.Empty,
                        CreatedAtUtc: Now,
                        UpdatedAtUtc: Now);
                    if (WouldExceedPinnedBudget(actorForPromote, previewRecord))
                        return new { ok = false, errorCode = "PINNED_BUDGET_EXCEEDED", error = "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容后再置顶。" };
                }

                var outcome = Memory.ProvenanceGate.PromoteCandidateAsync(new PromoteCandidateRequest(
                    ActorPartition: actorForPromote,
                    CandidateId: input.CandidateId,
                    Actor: MemoryPromoteActor.UserExplicit,
                    EditedContent: input.Content,
                    EditedCategory: input.Category != null ? DesktopMemoryTools.ParseCategory(input.Category, MemoryCategory.Lesson) : null,
                    Pinned: input.Pinned,
                    RequestedSensitivityLevel: input.SensitivityLevel != null
                        ? ParseSensitivityOrDefault(input.SensitivityLevel, SensitivityLevel.Public)
                        : null,
                    TimeZoneId: input.TimeZoneId)).GetAwaiter().GetResult();

                if (!outcome.Succeeded)
                    return new { ok = false, statusCode = outcome.StatusCode, errorCode = outcome.ErrorCode, error = outcome.ErrorMessage };
                return new { ok = true, memory = FormatMemoryDto(outcome.Memory!) };
            }

            default:
                throw new DeskError("BAD_INPUT");
        }
    }

    private object MemoryDelete(MemoryDeleteInput input)
    {
        // Host R-27 / R-7 §3: Physical deletion & candidate ignore remain open even when storage is paused.
        switch (input.Action)
        {
            case "delete":
            case "undo":
            {
                if (string.IsNullOrWhiteSpace(input.MemoryId)) throw new DeskError("BAD_INPUT");
                var existing = Memory.Store.GetMemoryByIdAsync(input.MemoryId).GetAwaiter().GetResult();
                if (existing is null) return new { ok = false, errorCode = "MEMORY_NOT_FOUND" };
                var owner = existing.ToPartition(MemoryHostKind.Desktop);
                var outcome = Memory.ProvenanceGate.UndoOrDeleteMemoryAsync(owner, input.MemoryId).GetAwaiter().GetResult();
                return new { ok = outcome.Succeeded, memoryId = input.MemoryId, errorCode = outcome.ErrorCode };
            }

            case "ignore":
            {
                if (string.IsNullOrWhiteSpace(input.CandidateId)) throw new DeskError("BAD_INPUT");
                var existing = Memory.Store.GetCandidateByIdAsync(input.CandidateId).GetAwaiter().GetResult();
                if (existing is null) return new { ok = false, errorCode = "CANDIDATE_NOT_FOUND" };
                var owner = existing.ToPartition(MemoryHostKind.Desktop);
                var outcome = Memory.ProvenanceGate.IgnoreCandidateAsync(owner, input.CandidateId, MemoryPromoteActor.UserExplicit).GetAwaiter().GetResult();
                return new { ok = outcome.Succeeded, candidateId = input.CandidateId, errorCode = outcome.ErrorCode };
            }

            default:
                throw new DeskError("BAD_INPUT");
        }
    }

    private object MemoryMaintain(MemoryMaintainInput input)
    {
        Conversation? s = !string.IsNullOrWhiteSpace(input.Session) && Wire.ValidId(input.Session)
            ? TryReadSession(input.Session) : null;
        var activePartition = ActiveMemoryPartition(s);

        switch (input.Action)
        {
            case "export":
            {
                // Host R-27: export stays open even when storage is paused.
                var all = Memory.Store.ListMemoriesAsync(new MemoryQueryFilter(
                    activePartition, IncludeArchived: true, IncludeAllDesktopScopes: true)).GetAwaiter().GetResult();
                var candidates = Memory.Store.ListCandidatesAsync(activePartition, includeAllDesktopScopes: true).GetAwaiter().GetResult();
                if (string.Equals(input.Format, "markdown", StringComparison.OrdinalIgnoreCase))
                {
                    var sb = new StringBuilder("# Longe 个人记忆导出\n\n");
                    foreach (var m in all.Where(x => x.Status == MemoryLifecycleStatus.Active))
                        sb.Append(MemoryPromptProjector.FormatMemoryLine(m));
                    return new { ok = true, format = "markdown", content = sb.ToString() };
                }
                return new
                {
                    ok = true,
                    format = "json",
                    exportedAtUtc = Now,
                    memories = all.Select(FormatMemoryDto).ToArray(),
                    candidates = candidates.Select(FormatCandidateDto).ToArray()
                };
            }

            case "consolidate":
            {
                binding.Space.RequireChange();
                // Purge expired 30-day soft archives opportunistically on user-initiated consolidation (R-7 §3).
                Memory.Store.PurgeExpiredArchivesAsync(Now.AddDays(-MemoryPolicyDecisions.SoftArchiveRetentionDays)).GetAwaiter().GetResult();

                var target = string.Equals(input.ScopeKind, "project", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(input.ScopeId)
                    ? MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, input.ScopeId.Trim())
                    : string.Equals(input.ScopeKind, "global", StringComparison.OrdinalIgnoreCase)
                        ? MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId)
                        : activePartition;

                // D-107 #5 / A-11: Phase 2 conflict consolidation runs ONLY on explicit user "整理记忆",
                // gated strictly by the active dialogue model's EgressTrustLevel.
                IModel? consolidationModel = s != null && !s.Tutorial && !s.Incognito ? Resolve(s) : null;
                if (consolidationModel != null && (!consolidationModel.Profile.Dialogue || LocalAgents.Seat(consolidationModel.Selection) != null))
                    consolidationModel = null;

                var consolidator = consolidationModel != null
                    ? Memory.CreateConsolidator(new DesktopMemoryClusterMerger(consolidationModel, s?.Id ?? "consolidate"))
                    : Memory.Consolidator;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var result = consolidator.ConsolidateAsync(new ConsolidationRequest(
                    ActorPartition: target,
                    TargetPartition: target,
                    SessionIncognito: s?.Incognito ?? false,
                    AllowModelAssistedMerge: consolidationModel != null,
                    ConsolidatorModelMaxSensitivity: consolidationModel != null
                        ? DesktopEgressTrustMapper.MaxAllowedSensitivity(consolidationModel)
                        : SensitivityLevel.Public,
                    AsOfUtc: Now), cts.Token).GetAwaiter().GetResult();
                return new
                {
                    ok = result.Succeeded,
                    batchId = result.BatchId,
                    deduplicatedCount = result.DeduplicatedCount,
                    mergedClusterCount = result.MergedClusterCount,
                    expiredStatusReminderCount = result.ExpiredStatusReminderCount,
                    expiredStatusMemoryIds = result.ExpiredStatusMemoryIds,
                    skippedHighSensitivityClusterCount = result.SkippedHighSensitivityClusterCount,
                    errorCode = result.ErrorCode,
                    error = result.ErrorMessage
                };
            }

            case "restore":
            {
                binding.Space.RequireChange();
                if (string.IsNullOrWhiteSpace(input.BatchId)) throw new DeskError("BAD_INPUT");
                var archived = Memory.Store.ListMemoriesAsync(new MemoryQueryFilter(
                    activePartition, IncludeArchived: true, IncludeAllDesktopScopes: true)).GetAwaiter().GetResult()
                    .Where(m => m.Status == MemoryLifecycleStatus.ArchivedSuperseded &&
                                string.Equals(m.ConsolidationBatchId, input.BatchId, StringComparison.Ordinal))
                    .ToArray();
                var restorePartition = archived.Length > 0
                    ? archived[0].ToPartition(MemoryHostKind.Desktop)
                    : activePartition;
                var res = Memory.Consolidator.RestoreBatchAsync(new ConsolidationRestoreRequest(
                    ActorPartition: restorePartition,
                    BatchId: input.BatchId,
                    UserConfirmedModifiedProductDiff: input.ConfirmModifiedDiff)).GetAwaiter().GetResult();
                return new
                {
                    ok = res.Succeeded,
                    restoredCount = res.RestoredCount,
                    requiresLifoPrecedingBatch = res.RequiresLifoPrecedingBatch,
                    blockingLaterBatchId = res.BlockingLaterBatchId,
                    requiresManualDiffConfirmation = res.RequiresManualDiffConfirmation,
                    modifiedProductSummary = res.ModifiedProductSummary,
                    errorCode = res.ErrorCode,
                    error = res.ErrorMessage
                };
            }

            default:
                throw new DeskError("BAD_INPUT");
        }
    }

    private bool WouldExceedPinnedBudget(MemoryPartition activePartition, MemoryRecord candidate)
    {
        var checkPartition = candidate.ScopeKind == MemoryScopeKind.Project
            ? MemoryPartition.ForDesktopProject(DesktopMemoryEngine.LocalProfileId, candidate.ScopeId)
            : activePartition;
        var all = Memory.Store.ListMemoriesAsync(new MemoryQueryFilter(
            checkPartition, IncludeArchived: false, IncludeAllDesktopScopes: true)).GetAwaiter().GetResult();
        var pinned = all
            .Where(m => m.Status == MemoryLifecycleStatus.Active && m.Pinned &&
                !string.Equals(m.MemoryId, candidate.MemoryId, StringComparison.Ordinal) &&
                MemoryPolicyDecisions.CanAccessPartition(checkPartition, m.ToPartition(MemoryHostKind.Desktop), MemoryOp.Read, false, false, false))
            .Append(candidate)
            .OrderBy(m => m.PinOrder)
            .ThenByDescending(m => m.UpdatedAtUtc)
            .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
            .ToArray();
        var rendered = Memory.Projector.RenderFenceBlock(MemorySnapshotKind.Pinned, pinned);
        return CoreDigest.Utf8ByteCount(rendered) > MemoryPolicyDecisions.PinnedCoreMaxBytes;
    }

    private object ProjectMemorySummaryForSnapshot(Conversation s)
    {
        var active = ActiveMemoryPartition(s);
        var settings = Memory.Store.GetSettings(DesktopMemoryEngine.LocalProfileId);
        var pendingCount = Memory.Store.ListCandidatesAsync(active, includeAllDesktopScopes: true).GetAwaiter().GetResult().Count;
        return new
        {
            incognito = s.Incognito,
            autoSaveEnabled = settings.AutoSaveEnabled,
            crossProjectArchiveSearch = s.CrossProjectArchiveSearch,
            watermark = s.WatermarkLevel.ToString(),
            pendingCandidateCount = pendingCount,
            activeScopeKind = active.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
            activeScopeId = active.NormalizedScopeId
        };
    }

    private Conversation? TryReadSession(string sessionId)
    {
        try { return log.Read(sessionId); }
        catch (DeskError) { return null; }
    }

    private static SensitivityLevel ParseSensitivityOrDefault(string? raw, SensitivityLevel fallback) =>
        SensitivityPolicy.TryParseTag(raw) ?? fallback;

    private static object FormatMemoryDto(MemoryRecord m) => new
    {
        memoryId = m.MemoryId,
        scopeKind = m.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
        scopeId = m.ScopeId,
        category = m.Category.ToString().ToLowerInvariant(),
        content = m.Content,
        contentSha256 = m.ContentSha256,
        pinned = m.Pinned,
        pinOrder = m.PinOrder,
        sourceSessionId = m.SourceSessionId,
        sourceSeq = m.SourceSeq,
        sensitivityLevel = m.SensitivityLevel.ToString(),
        autoSaved = m.AutoSaved,
        timeZoneId = m.TimeZoneId,
        originAnchors = OriginAnchorMetadata.TryParseJson(m.OriginAnchorsJson),
        status = m.Status switch
        {
            MemoryLifecycleStatus.ArchivedSuperseded => "archived_superseded",
            MemoryLifecycleStatus.PendingCandidate => "pending_candidate",
            _ => "active"
        },
        supersededBy = m.SupersededBy,
        consolidationBatchId = m.ConsolidationBatchId,
        archivedAtUtc = m.ArchivedAtUtc,
        createdAtUtc = m.CreatedAtUtc,
        updatedAtUtc = m.UpdatedAtUtc
    };

    private static object FormatCandidateDto(MemoryCandidateRecord c) => new
    {
        candidateId = c.CandidateId,
        scopeKind = c.ScopeKind == MemoryScopeKind.Project ? "project" : "global",
        scopeId = c.ScopeId,
        category = c.Category.ToString().ToLowerInvariant(),
        content = c.Content,
        reason = c.Reason,
        sourceOriginKind = c.SourceOriginKind switch
        {
            MemorySourceOriginKind.ToolOrExternal => "tool_or_external",
            MemorySourceOriginKind.Mixed => "mixed",
            _ => "user_multi_turn"
        },
        requiresExternalOriginWarning = c.RequiresExternalOriginWarning,
        externalOriginWarningText = c.RequiresExternalOriginWarning ? MemoryPolicyDecisions.ExternalOriginWarningText : null,
        sourceSessionId = c.SourceSessionId,
        sensitivityLevel = c.SensitivityLevel.ToString(),
        timeZoneId = c.TimeZoneId,
        originAnchors = OriginAnchorMetadata.TryParseJson(c.OriginAnchorsJson),
        proposedAtUtc = c.ProposedAtUtc
    };
}
