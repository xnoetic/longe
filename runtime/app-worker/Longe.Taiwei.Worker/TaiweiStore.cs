using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.AppWorker;

namespace Longe.Taiwei.Worker;

/// <summary>Host R-100 / R-101 / R-102 · D-122 · #376.
/// Taiwei private-directory worker:
/// - Persists user-editable duties (<c>duties-v1.json</c>, 4 dev + 3 writing initial rules; never overwritten on upgrade)
///   and internal operational state/ledger (<c>state-v1.json</c>, strictly private, never emitted as Longe events).
/// - Processes <c>longe.events@1</c> <c>deliverEvents</c> batches with zero model calls:
///   emits validated 7-field proposals with office attribution (<c>tianguan</c>/<c>dongguan</c>/<c>qiuguan</c>),
///   schedules persistent 1-hour wakes, self-withdraws resolved proposals, and compiles a pure-rule daily briefing.
/// </summary>
internal sealed class TaiweiStore
{
    internal const string EventsInterface = "longe.events@1";
    private const int MaxLedgerEntries = 200;
    private const int MaxSeenEventIds = 500;

    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions DiskJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private sealed class DutyRule
    {
        public string Id { get; set; } = "";
        public string Track { get; set; } = "dev"; // "dev" | "writing"
        public string OfficeId { get; set; } = "qiuguan"; // "tianguan" | "dongguan" | "qiuguan"
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public int DelayMinutes { get; set; } = 0;
        public string ProposalTitle { get; set; } = "";
        public string ProposalDraft { get; set; } = "";
        public string Consequence { get; set; } = "";
        public int ExpiryDays { get; set; } = 7;
        public string Destination { get; set; } = "open_pointer";
    }

    private sealed class DutiesDoc
    {
        public int Schema { get; set; } = 1;
        public long Revision { get; set; }
        public List<DutyRule> Duties { get; set; } = [];
    }

    private sealed class PendingTracker
    {
        public string Pointer { get; set; } = "";
        public string LastEventId { get; set; } = "";
        public string Kind { get; set; } = ""; // "review" | "typeset"
        public long ChangedAtMs { get; set; }
        public string? OriginProposalId { get; set; }
        public int OriginRound { get; set; }
    }

    private sealed class ActiveProposalRef
    {
        public string RuleId { get; set; } = "";
        public string TargetPointer { get; set; } = "";
        public string LastEventId { get; set; } = "";
    }

    private sealed class LedgerRow
    {
        public long AtMs { get; set; }
        public string OfficeId { get; set; } = "tianguan";
        public string Kind { get; set; } = "event"; // "event" | "proposal" | "wake" | "withdraw" | "duty"
        public string Summary { get; set; } = "";
        public string? Pointer { get; set; }
    }

    private sealed class StateDoc
    {
        public int Schema { get; set; } = 1;
        public long Revision { get; set; }
        public List<string> SeenEventIds { get; set; } = [];
        public Dictionary<string, PendingTracker> PendingReviews { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, PendingTracker> PendingTypesets { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> PublishedManuscripts { get; set; } = new(StringComparer.Ordinal);
        public List<ActiveProposalRef> ActiveProposals { get; set; } = [];
        public List<LedgerRow> Ledger { get; set; } = [];
        public int EventsHandled24h { get; set; }
        public int ProposalsEmitted { get; set; }
        public int ProposalsWithdrawn { get; set; }
        public long LastBatchAtMs { get; set; }
    }

    private readonly string home;
    private readonly string dutiesPath;
    private readonly string statePath;
    private readonly SemaphoreSlim gate = new(1, 1);

    internal TaiweiStore(string home)
    {
        this.home = home;
        dutiesPath = Path.Combine(home, "duties-v1.json");
        statePath = Path.Combine(home, "state-v1.json");
    }

    internal async Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        if (request.Interface == EventsInterface)
        {
            if (request.Operation != "deliverEvents")
                throw new InvalidOperationException(request.Operation);
            return await HandleDeliverEventsAsync(request.Input, stop).ConfigureAwait(false);
        }
        if (request.Interface != null)
            throw new InvalidOperationException(request.Interface);

        return request.Operation switch
        {
            "state" => await StateAsync(stop).ConfigureAwait(false),
            "briefing" => await BriefingAsync(stop).ConfigureAwait(false),
            "duties" => await DutiesAsync(stop).ConfigureAwait(false),
            "saveDuty" => await SaveDutyAsync(request.Input, stop).ConfigureAwait(false),
            "resetDuties" => await ResetDutiesAsync(request.Input, stop).ConfigureAwait(false),
            "ledger" => await LedgerAsync(request.Input, stop).ConfigureAwait(false),
            _ => throw new InvalidOperationException(request.Operation)
        };
    }

    private async Task<JsonElement> HandleDeliverEventsAsync(JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var dutiesDoc = LoadOrInitDuties();
            var state = LoadState();
            var dutyById = dutiesDoc.Duties.ToDictionary(d => d.Id, StringComparer.Ordinal);
            var nowMs = input.TryGetProperty("sentAtMs", out var sEl) && sEl.ValueKind == JsonValueKind.Number
                ? sEl.GetInt64()
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var proposals = new List<object>();
            var withdraws = new List<string>();
            var wakes = new List<object>();

            void AddLedger(string office, string kind, string summary, string? pointer = null)
            {
                state.Ledger.Insert(0, new LedgerRow
                {
                    AtMs = nowMs,
                    OfficeId = office,
                    Kind = kind,
                    Summary = summary,
                    Pointer = pointer
                });
                if (state.Ledger.Count > MaxLedgerEntries)
                    state.Ledger.RemoveRange(MaxLedgerEntries, state.Ledger.Count - MaxLedgerEntries);
            }

            void EmitProposal(DutyRule rule, string pointer, string eventId, string? originProp, int originRound, string? extraNote = null)
            {
                if (!rule.Enabled) return;
                var draft = string.IsNullOrWhiteSpace(extraNote) ? rule.ProposalDraft : $"{rule.ProposalDraft}\n{extraNote}";
                proposals.Add(new
                {
                    ruleId = rule.Id,
                    targetPointer = pointer,
                    lastEventId = eventId,
                    title = rule.ProposalTitle,
                    evidencePointers = new[] { pointer },
                    draft,
                    consequence = rule.Consequence,
                    expiryDays = Math.Clamp(rule.ExpiryDays, 1, 30),
                    destination = rule.Destination,
                    officeId = rule.OfficeId,
                    originProposalId = originProp,
                    originRound
                });
                state.ActiveProposals.Add(new ActiveProposalRef
                {
                    RuleId = rule.Id,
                    TargetPointer = pointer,
                    LastEventId = eventId
                });
                state.ProposalsEmitted++;
                AddLedger(rule.OfficeId, "proposal", $"呈报：{rule.ProposalTitle}", pointer);
            }

            void WithdrawMatching(string ruleId, string pointer)
            {
                var matches = state.ActiveProposals
                    .Where(p => p.RuleId == ruleId && p.TargetPointer == pointer)
                    .ToList();
                if (matches.Count == 0) return;
                foreach (var m in matches)
                {
                    // EventCatalogCenter accepts IdentityKey suffix match via exact identity keys or rule|ptr keys.
                    // We send exact identity keys? Wait: worker does not know appKey, so EventCatalogCenter matches
                    // exact ProposalId / IdentityKey OR if prefixed with "*" ruleId|targetPointer|lastEventId!
                    withdraws.Add($"*|{m.RuleId}|{m.TargetPointer}|{m.LastEventId}");
                    state.ActiveProposals.Remove(m);
                    state.ProposalsWithdrawn++;
                }
                AddLedger("tianguan", "withdraw", $"用户已自行处理，撤回规则 {ruleId} 对应呈报", pointer);
            }

            // Collect events from both initial snapshot (if present) and incremental events array.
            var allEvents = new List<JsonElement>();
            if (input.TryGetProperty("snapshot", out var snapEl) && snapEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var arrName in new[] { "openBoardCards", "waitingSessions", "uncheckedEditedSessions", "unresolvedChecks" })
                {
                    if (snapEl.TryGetProperty(arrName, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var item in arr.EnumerateArray()) allEvents.Add(item);
                }
            }
            if (input.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in evArr.EnumerateArray()) allEvents.Add(item);
            }

            var seenSet = new HashSet<string>(state.SeenEventIds, StringComparer.Ordinal);
            foreach (var ev in allEvents)
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                var eventId = Str(ev, "eventId");
                var kind = Str(ev, "kind");
                var pointer = Str(ev, "pointer");
                if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(pointer))
                    continue;
                if (!seenSet.Add(eventId))
                    continue; // Idempotent against redelivered eventIds!
                state.SeenEventIds.Add(eventId);
                if (state.SeenEventIds.Count > MaxSeenEventIds)
                    state.SeenEventIds.RemoveRange(0, state.SeenEventIds.Count - MaxSeenEventIds);

                var originProp = Str(ev, "originProposalId");
                var originRound = Int(ev, "originRound");
                state.EventsHandled24h++;

                switch (kind)
                {
                    case "turn.completed":
                    {
                        var term = Str(ev, "terminalState") ?? "";
                        var changedFiles = Bool(ev, "changedFiles");
                        var ranCheck = Bool(ev, "ranCheckAfterWrite");

                        // Dev Rule 1: changed files without verification -> propose start_host_verify.
                        if (changedFiles && !ranCheck && dutyById.TryGetValue("dev.changed_unverified", out var rVerify))
                        {
                            EmitProposal(rVerify, pointer, eventId, originProp, originRound);
                        }
                        // Dev Rule 4: failed/interrupted/limit turn -> propose open_new_session.
                        if (term is "failed" or "interrupted" or "step_limit" or "budget_limit" &&
                            dutyById.TryGetValue("dev.stalled_turn", out var rStalled))
                        {
                            EmitProposal(rStalled, pointer, eventId, originProp, originRound, $"终止状态：{term}");
                        }
                        AddLedger("dongguan", "event", $"回合结束（{term}，改文件={changedFiles}）", pointer);
                        break;
                    }

                    case "project.files_changed":
                    {
                        var src = Str(ev, "changeSource") ?? "workbench_turn";
                        var cnt = Int(ev, "changedFileCount");
                        // Dev Rule 2: changed files (workbench OR external_git) -> schedule 1h wake; if still unreviewed -> propose cold review!
                        if (dutyById.TryGetValue("dev.changed_unreviewed", out var rReview) && rReview.Enabled)
                        {
                            var delayMin = Math.Clamp(rReview.DelayMinutes > 0 ? rReview.DelayMinutes : 60, 5, 43200);
                            state.PendingReviews[pointer] = new PendingTracker
                            {
                                Pointer = pointer,
                                LastEventId = eventId,
                                Kind = "review",
                                ChangedAtMs = nowMs,
                                OriginProposalId = originProp,
                                OriginRound = originRound
                            };
                            wakes.Add(new
                            {
                                wakeId = "review:" + pointer,
                                fireAtMs = nowMs + delayMin * 60_000L,
                                pointer,
                                reasonTag = "dev.changed_unreviewed"
                            });
                            AddLedger("qiuguan", "wake", $"检测到变动（来源 {src}，{cnt} 项），已约 {delayMin} 分钟后复查是否未审查", pointer);
                        }
                        break;
                    }

                    case "check.completed":
                    {
                        var checkKind = Str(ev, "checkKind") ?? "";
                        var passed = Bool(ev, "checkPassed");
                        var unresolved = Int(ev, "unresolvedFindingCount");

                        if (checkKind == "host_verify")
                        {
                            WithdrawMatching("dev.changed_unverified", pointer);
                        }
                        else if (checkKind == "cold_review")
                        {
                            state.PendingReviews.Remove(pointer);
                            var projKey = Str(ev, "projectKey");
                            if (!string.IsNullOrEmpty(projKey))
                                state.PendingReviews.Remove($"longe://project/{projKey}");
                            WithdrawMatching("dev.changed_unreviewed", pointer);
                        }
                        else if (checkKind == "typeset")
                        {
                            state.PendingTypesets.Remove(pointer);
                            WithdrawMatching("writing.edited_untypeset", pointer);
                        }

                        // Dev Rule 3: unresolved findings or failed check -> propose create_board_card.
                        if ((!passed || unresolved > 0) && dutyById.TryGetValue("dev.review_findings_untriaged", out var rTriage))
                        {
                            EmitProposal(rTriage, pointer, eventId, originProp, originRound, $"检查类型：{checkKind}，未处理项：{Math.Max(1, unresolved)}");
                        }
                        AddLedger("qiuguan", "event", $"检查完成（{checkKind}，通过={passed}，待处理={unresolved}）", pointer);
                        break;
                    }

                    case "app.object_changed":
                    {
                        var changeKind = Str(ev, "objectChangeKind") ?? "";
                        if (pointer.StartsWith("longe://manuscript/", StringComparison.Ordinal))
                        {
                            if (changeKind == "deleted")
                            {
                                state.PendingTypesets.Remove(pointer);
                                state.PublishedManuscripts.Remove(pointer);
                                WithdrawMatching("writing.edited_untypeset", pointer);
                                WithdrawMatching("writing.published_then_edited", pointer);
                            }
                            else
                            {
                                // Writing Rule 6: edited manuscript -> schedule 1h wake for untypeset check.
                                if (dutyById.TryGetValue("writing.edited_untypeset", out var rTypeset) && rTypeset.Enabled)
                                {
                                    var delayMin = Math.Clamp(rTypeset.DelayMinutes > 0 ? rTypeset.DelayMinutes : 60, 5, 43200);
                                    state.PendingTypesets[pointer] = new PendingTracker
                                    {
                                        Pointer = pointer,
                                        LastEventId = eventId,
                                        Kind = "typeset",
                                        ChangedAtMs = nowMs,
                                        OriginProposalId = originProp,
                                        OriginRound = originRound
                                    };
                                    wakes.Add(new
                                    {
                                        wakeId = "typeset:" + pointer,
                                        fireAtMs = nowMs + delayMin * 60_000L,
                                        pointer,
                                        reasonTag = "writing.edited_untypeset"
                                    });
                                    AddLedger("qiuguan", "wake", $"书稿已变动，已约 {delayMin} 分钟后核对是否排版校验", pointer);
                                }
                                // Writing Rule 7: published manuscript edited again -> propose checking update!
                                if (changeKind == "updated" && state.PublishedManuscripts.Contains(pointer) &&
                                    dutyById.TryGetValue("writing.published_then_edited", out var rPubEdit))
                                {
                                    EmitProposal(rPubEdit, pointer, eventId, originProp, originRound);
                                }
                            }
                        }
                        break;
                    }

                    case "publish.completed":
                    {
                        var status = Str(ev, "publishStatus") ?? "";
                        if (status == "succeeded")
                        {
                            state.PublishedManuscripts.Add(pointer);
                            WithdrawMatching("writing.published_then_edited", pointer);
                        }
                        AddLedger("dongguan", "event", $"外发结果：{status}", pointer);
                        break;
                    }

                    case "taskboard.changed":
                    {
                        var col = Str(ev, "boardColumn") ?? "";
                        var deadline = Str(ev, "boardDeadline");
                        var reminded = Bool(ev, "boardReminded");
                        var overdue = Bool(ev, "boardOverdue");
                        if (col == "done")
                        {
                            WithdrawMatching("writing.deadline_halfway_untouched", pointer);
                        }
                        else if (col == "todo" && !string.IsNullOrWhiteSpace(deadline) && (reminded || overdue) &&
                                 dutyById.TryGetValue("writing.deadline_halfway_untouched", out var rHalf))
                        {
                            // Writing Rule 5: card with deadline still untouched in todo after halfway reminder.
                            EmitProposal(rHalf, pointer, eventId, originProp, originRound, $"截止期：{deadline}");
                        }
                        break;
                    }

                    case "wake.scheduled":
                    {
                        // Fire pending 1h review check if user has not reviewed yet.
                        if (state.PendingReviews.TryGetValue(pointer, out var revTracker))
                        {
                            state.PendingReviews.Remove(pointer);
                            if (dutyById.TryGetValue("dev.changed_unreviewed", out var rReview))
                                EmitProposal(rReview, pointer, eventId, revTracker.OriginProposalId, revTracker.OriginRound);
                        }
                        // Fire pending 1h typeset check if user has not run typeset yet.
                        if (state.PendingTypesets.TryGetValue(pointer, out var tsTracker))
                        {
                            state.PendingTypesets.Remove(pointer);
                            if (dutyById.TryGetValue("writing.edited_untypeset", out var rTypeset))
                                EmitProposal(rTypeset, pointer, eventId, tsTracker.OriginProposalId, tsTracker.OriginRound);
                        }
                        break;
                    }
                }
            }

            state.LastBatchAtMs = nowMs;
            state.Revision++;
            SaveStateAtomic(state);

            return Wire(new
            {
                proposals = proposals.Count > 0 ? proposals.ToArray() : null,
                withdrawProposalKeys = withdraws.Count > 0 ? withdraws.ToArray() : null,
                scheduleWakes = wakes.Count > 0 ? wakes.ToArray() : null
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> StateAsync(CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var duties = LoadOrInitDuties();
            var state = LoadState();
            return Wire(new
            {
                revision = state.Revision,
                dutiesRevision = duties.Revision,
                enabledDutyCount = duties.Duties.Count(d => d.Enabled),
                totalDutyCount = duties.Duties.Count,
                pendingReviewCount = state.PendingReviews.Count,
                pendingTypesetCount = state.PendingTypesets.Count,
                eventsHandled24h = state.EventsHandled24h,
                proposalsEmitted = state.ProposalsEmitted,
                proposalsWithdrawn = state.ProposalsWithdrawn,
                lastBatchAtMs = state.LastBatchAtMs
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> BriefingAsync(CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var duties = LoadOrInitDuties();
            var state = LoadState();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var cutoff = nowMs - 24L * 3600 * 1000;
            var recent = state.Ledger.Where(l => l.AtMs >= cutoff).Take(25).ToArray();
            return Wire(new
            {
                generatedAtMs = nowMs,
                mode = "pure_rules_zero_model",
                summary = $"过去 24 小时已巡看 {state.EventsHandled24h} 条结构化事件：呈报 {state.ProposalsEmitted} 条、自撤回 {state.ProposalsWithdrawn} 条；当前有 {state.PendingReviews.Count} 项改动待复查审查、{state.PendingTypesets.Count} 份书稿待核对排版。",
                devEnabled = duties.Duties.Count(d => d.Track == "dev" && d.Enabled),
                writingEnabled = duties.Duties.Count(d => d.Track == "writing" && d.Enabled),
                pendingReviews = state.PendingReviews.Keys.Take(10).ToArray(),
                pendingTypesets = state.PendingTypesets.Keys.Take(10).ToArray(),
                highlights = recent
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DutiesAsync(CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var doc = LoadOrInitDuties();
            return Wire(new { revision = doc.Revision, duties = doc.Duties });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> SaveDutyAsync(JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var id = Str(input, "id");
            if (string.IsNullOrWhiteSpace(id)) return Wire(new { refused = "bad_input", detail = "缺少职责编号。" });
            var doc = LoadOrInitDuties();
            var rule = doc.Duties.FirstOrDefault(d => d.Id == id);
            if (rule == null) return Wire(new { refused = "not_found", detail = "未找到对应职责项。" });

            if (input.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                rule.Enabled = en.GetBoolean();
            if (input.TryGetProperty("delayMinutes", out var dm) && dm.ValueKind == JsonValueKind.Number && dm.TryGetInt32(out var mins))
                rule.DelayMinutes = Math.Clamp(mins, 0, 43200);
            if (Str(input, "proposalTitle") is { Length: > 0 and <= 80 } title)
                rule.ProposalTitle = title.Trim();
            if (Str(input, "proposalDraft") is { Length: <= 4000 } draft)
                rule.ProposalDraft = draft;

            doc.Revision++;
            SaveDutiesAtomic(doc);
            return Wire(new { revision = doc.Revision, duty = rule });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> ResetDutiesAsync(JsonElement _, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var cur = LoadOrInitDuties();
            var next = new DutiesDoc { Schema = 1, Revision = cur.Revision + 1, Duties = DefaultDuties() };
            SaveDutiesAtomic(next);
            return Wire(new { revision = next.Revision, duties = next.Duties });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> LedgerAsync(JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var limit = Math.Clamp(Int(input, "limit", 50), 1, 100);
            var state = LoadState();
            return Wire(new { revision = state.Revision, entries = state.Ledger.Take(limit).ToArray() });
        }
        finally { gate.Release(); }
    }

    private DutiesDoc LoadOrInitDuties()
    {
        if (File.Exists(dutiesPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<DutiesDoc>(File.ReadAllBytes(dutiesPath), DiskJson);
                if (loaded is { Schema: 1, Duties.Count: > 0 }) return loaded;
            }
            catch { }
        }
        var fresh = new DutiesDoc { Schema = 1, Revision = 1, Duties = DefaultDuties() };
        SaveDutiesAtomic(fresh);
        return fresh;
    }

    private StateDoc LoadState()
    {
        if (File.Exists(statePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<StateDoc>(File.ReadAllBytes(statePath), DiskJson);
                if (loaded is { Schema: 1 }) return loaded;
            }
            catch { }
        }
        return new StateDoc();
    }

    private void SaveDutiesAtomic(DutiesDoc doc) => WriteAtomic(dutiesPath, doc);
    private void SaveStateAtomic(StateDoc state) => WriteAtomic(statePath, state);

    private static void WriteAtomic<T>(string path, T doc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, DiskJson);
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static List<DutyRule> DefaultDuties() =>
    [
        // 研发 4 条（Host R-102 · #376）
        new()
        {
            Id = "dev.changed_unverified",
            Track = "dev",
            OfficeId = "qiuguan",
            Name = "改完未跑核对",
            Description = "会话修改了文件但尚未做宿主核对时，呈报发起一次核对。",
            Enabled = true,
            DelayMinutes = 0,
            ProposalTitle = "改动尚未核对，建议执行宿主核对",
            ProposalDraft = "检测到本回合修改了项目文件且尚未运行核对命令，建议进入宿主核对确认结果。",
            Consequence = "打开对应会话的宿主核对入口，不会自动执行命令。",
            ExpiryDays = 7,
            Destination = "start_host_verify"
        },
        new()
        {
            Id = "dev.changed_unreviewed",
            Track = "dev",
            OfficeId = "qiuguan",
            Name = "改完 1 小时仍未审查",
            Description = "工作台或外部 Git 盯盘发现项目改动后等 1 小时，仍未做独立审查则呈报发起冷审。",
            Enabled = true,
            DelayMinutes = 60,
            ProposalTitle = "改动已过 1 小时仍未审查，建议做独立冷审",
            ProposalDraft = "项目文件已有变动且 1 小时内未见独立审查记录，建议以独立只读身份做一次冷审。",
            Consequence = "打开冷审入口由你确认模型与范围，不会自动外发代码。",
            ExpiryDays = 7,
            Destination = "start_cold_review"
        },
        new()
        {
            Id = "dev.review_findings_untriaged",
            Track = "dev",
            OfficeId = "qiuguan",
            Name = "检查发现未收进看板",
            Description = "核对失败或审查有未处理发现时，呈报在任务看板记一张待办卡。",
            Enabled = true,
            DelayMinutes = 0,
            ProposalTitle = "核对/审查存在待处理项，建议收入任务看板",
            ProposalDraft = "最近一次核对或独立审查仍有未处理问题，建议创建任务卡跟踪收口。",
            Consequence = "在宿主任务看板新建一张「归我」的待办卡。",
            ExpiryDays = 7,
            Destination = "create_board_card"
        },
        new()
        {
            Id = "dev.stalled_turn",
            Track = "dev",
            OfficeId = "tianguan",
            Name = "会话异常中止提醒跟进",
            Description = "会话因失败、中断或达到步数/额度上限停下时，呈报新开会话继续衔接。",
            Enabled = true,
            DelayMinutes = 0,
            ProposalTitle = "会话未正常收尾，建议打开新会话衔接处理",
            ProposalDraft = "上一轮会话未正常完成，建议带着此草案开启新会话复查并继续收口。",
            Consequence = "打开工作台新会话并预填草案，不会自动发送消息。",
            ExpiryDays = 7,
            Destination = "open_new_session"
        },
        // 写作 3 条（Host R-102 · #376）
        new()
        {
            Id = "writing.deadline_halfway_untouched",
            Track = "writing",
            OfficeId = "tianguan",
            Name = "写作任务过半未动",
            Description = "带截止期的待办卡过了半程提醒仍未开工时，呈报打开该任务卡检查计划。",
            Enabled = true,
            DelayMinutes = 0,
            ProposalTitle = "任务已过提醒点仍在待办，建议查看排期",
            ProposalDraft = "该任务卡已过提醒点且仍在待办列，建议查看并决定开工、改期或拆分。",
            Consequence = "直接打开对应的任务看板卡片。",
            ExpiryDays = 7,
            Destination = "open_pointer"
        },
        new()
        {
            Id = "writing.edited_untypeset",
            Track = "writing",
            OfficeId = "qiuguan",
            Name = "书稿改完 1 小时未排版校验",
            Description = "拾页书稿修改后等 1 小时，若尚未排版校验则呈报打开书稿去校验。",
            Enabled = true,
            DelayMinutes = 60,
            ProposalTitle = "书稿改完已过 1 小时，建议做一次排版校验",
            ProposalDraft = "检测到拾页书稿内容更新且 1 小时内尚未做排版校验，建议打开拾页核对版式。",
            Consequence = "打开拾页笔记对应书稿，不会自动外发。",
            ExpiryDays = 7,
            Destination = "open_pointer"
        },
        new()
        {
            Id = "writing.published_then_edited",
            Track = "writing",
            OfficeId = "dongguan",
            Name = "外发后书稿又被修改",
            Description = "已成功外发的书稿再次被改动时，呈报打开书稿确认是否需要更新线上版本。",
            Enabled = true,
            DelayMinutes = 0,
            ProposalTitle = "已外发书稿有新改动，建议确认是否更新发布",
            ProposalDraft = "该书稿在最近一次成功外发后又有修改，建议打开拾页检查是否需要发布新版本。",
            Consequence = "打开拾页笔记对应书稿，外发需你本人确认。",
            ExpiryDays = 14,
            Destination = "open_pointer"
        }
    ];

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool Bool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;

    private static int Int(JsonElement obj, string name, int fallback = 0) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : fallback;

    private static JsonElement Wire(object value) =>
        JsonSerializer.SerializeToElement(value, WireJson);
}
