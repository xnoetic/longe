using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.AppWorker;

namespace Longe.GitHub.Worker;

// M19 #439, #441 (D-144 Q8, R-39, R-41, R-115, GitHub R-1..R-12).
// Zero-network local cache & draft worker for ai.longe.github:
// - Strictly isolates every GitHub account under <home>/partitions/<opaquePartitionId>/
// - Fails closed with GITHUB_CACHE_ERASING whenever <home>/erase-markers/<partitionId>.erasing exists
// - Enforces D-144 Q8: ONLY visibility == "public" may persist body/comments/diff to disk;
//   private / internal / unknown repos strip body/comments/diff and erase prior cached bodies on visibility change;
//   user unsent drafts are always persisted per partition/target and survive reloads
// - LRU cap per partition (120 PR/issue detail files)
// - Exposes closed-window read-only wiring interfaces: ai.longe.github.activity@1 & ai.longe.github.pr@1.
public sealed class GitHubCacheStore
{
    public const int MaxCachedDetailsPerPartition = 120;
    public const int MaxDraftBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private readonly string home;
    private readonly string partitionsRoot;
    private readonly string markersRoot;
    private readonly Lock gate = new();

    public GitHubCacheStore(string home)
    {
        this.home = Path.GetFullPath(home);
        partitionsRoot = Path.Combine(this.home, "partitions");
        markersRoot = Path.Combine(this.home, "erase-markers");
        Directory.CreateDirectory(partitionsRoot);
        Directory.CreateDirectory(markersRoot);
    }

    public Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        return Task.FromResult(request.Interface switch
        {
            null => HandleOwnOperation(request.Operation, request.Input),
            "ai.longe.github.activity@1" => HandleActivityInterface(request.Operation, request.Input),
            "ai.longe.github.pr@1" => HandlePrInterface(request.Operation, request.Input),
            _ => Refused("INTERFACE_NOT_DECLARED", "未声明的接口。")
        });
    }

    private JsonElement HandleOwnOperation(string op, JsonElement input) => op switch
    {
        "state" => OwnState(input),
        "saveInbox" => SaveInbox(input),
        "getInbox" => GetInbox(input),
        "savePrCache" => SavePrCache(input),
        "getPrCache" => GetPrCache(input),
        "purgeRepoCache" => PurgeRepoCache(input),
        "saveActivitySnapshot" => SaveActivitySnapshot(input),
        "getActivitySnapshot" => GetActivitySnapshot(input),
        "saveDraft" => SaveDraft(input),
        "getDraft" => GetDraft(input),
        "deleteDraft" => DeleteDraft(input),
        "countDrafts" => CountDrafts(input),
        "getUiPrefs" => GetUiPrefs(input),
        "saveUiPrefs" => SaveUiPrefs(input),
        _ => Refused("INTERFACE_NOT_DECLARED", "未知操作。")
    };

    private JsonElement HandleActivityInterface(string op, JsonElement input) => op switch
    {
        "status" => InterfaceActivityStatus(input),
        "queryDailyActivity" => InterfaceQueryDailyActivity(input),
        _ => Refused("INTERFACE_NOT_DECLARED", "未知活动接口操作。")
    };

    private JsonElement HandlePrInterface(string op, JsonElement input) => op switch
    {
        "getCachedPr" => InterfaceGetCachedPr(input),
        "listCachedItems" => InterfaceListCachedItems(input),
        _ => Refused("INTERFACE_NOT_DECLARED", "未知 PR 缓存接口操作。")
    };

    // ---- Partition & Erase Marker Helpers (R-115) ----

    public static bool IsValidPartitionId(string? id) =>
        id is { Length: >= 16 and <= 64 } &&
        id.All(c => c is (>= 'a' and <= 'f') or (>= '0' and <= '9'));

    private string MarkerPath(string partitionId) => Path.Combine(markersRoot, partitionId + ".erasing");
    private string PartitionDir(string partitionId) => Path.Combine(partitionsRoot, partitionId);

    private bool IsErasing(string partitionId) => File.Exists(MarkerPath(partitionId));

    private string? RequirePartition(JsonElement input, out JsonElement? refused)
    {
        var pid = ReadStr(input, "partitionId");
        if (!IsValidPartitionId(pid))
        {
            refused = Refused("BAD_INPUT", "缺少有效账户分区标识。");
            return null;
        }
        if (IsErasing(pid!))
        {
            refused = Refused("GITHUB_CACHE_ERASING", "该账户分区正在擦除中。");
            return null;
        }
        refused = null;
        return pid;
    }

    private string EnsurePartitionDir(string partitionId)
    {
        var dir = PartitionDir(partitionId);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "details"));
        Directory.CreateDirectory(Path.Combine(dir, "drafts"));
        return dir;
    }

    // ---- Own Operations ----

    private JsonElement OwnState(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var dir = PartitionDir(pid!);
            var inbox = ReadJsonObject(Path.Combine(dir, "inbox.json"));
            var activity = ReadJsonObject(Path.Combine(dir, "activity.json"));
            var prefs = ReadJsonObject(Path.Combine(dir, "prefs.json"));
            var draftCount = CountDraftFiles(dir);
            var cachedCount = Directory.Exists(Path.Combine(dir, "details"))
                ? Directory.GetFiles(Path.Combine(dir, "details"), "*.json").Length : 0;

            return ToElement(new JsonObject
            {
                ["partitionId"] = pid,
                ["draftCount"] = draftCount,
                ["cachedDetailCount"] = cachedCount,
                ["inboxFetchedAt"] = inbox?["fetchedAt"]?.DeepClone(),
                ["activityFetchedAt"] = activity?["fetchedAt"]?.DeepClone(),
                ["prefs"] = prefs ?? new JsonObject(),
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement SaveInbox(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var dir = EnsurePartitionDir(pid!);
            var fetchedAt = ReadStr(input, "fetchedAt") ?? DateTimeOffset.UtcNow.ToString("O");
            var accountLogin = ReadStr(input, "accountLogin") ?? "";
            var etag = ReadStr(input, "etag");

            var cleanItems = new JsonArray();
            if (input.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    // Inbox only stores metadata (title, state, labels, repo, visibility, number, updatedAt) — NEVER bodies!
                    cleanItems.Add(new JsonObject
                    {
                        ["category"] = ReadStr(item, "category") ?? "review",
                        ["owner"] = ReadStr(item, "owner") ?? "",
                        ["repo"] = ReadStr(item, "repo") ?? "",
                        ["kind"] = ReadStr(item, "kind") ?? "pull",
                        ["number"] = ReadInt(item, "number") ?? 0,
                        ["title"] = Truncate(ReadStr(item, "title") ?? "", 300),
                        ["state"] = ReadStr(item, "state") ?? "open",
                        ["author"] = ReadStr(item, "author") ?? "",
                        ["visibility"] = NormalizeVisibility(ReadStr(item, "visibility")),
                        ["updatedAt"] = ReadStr(item, "updatedAt") ?? "",
                        ["headSha"] = ReadStr(item, "headSha") ?? "",
                        ["labels"] = CopyStringArray(item, "labels"),
                        ["unread"] = ReadBool(item, "unread")
                    });
                }
            }

            var payload = new JsonObject
            {
                ["fetchedAt"] = fetchedAt,
                ["accountLogin"] = accountLogin,
                ["etag"] = etag,
                ["items"] = cleanItems
            };
            WriteJsonAtomic(Path.Combine(dir, "inbox.json"), payload);
            return ToElement(new JsonObject
            {
                ["ok"] = true,
                ["count"] = cleanItems.Count,
                ["fetchedAt"] = fetchedAt,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement GetInbox(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var inbox = ReadJsonObject(Path.Combine(PartitionDir(pid!), "inbox.json"));
            return ToElement(new JsonObject
            {
                ["fetchedAt"] = inbox?["fetchedAt"]?.DeepClone(),
                ["accountLogin"] = inbox?["accountLogin"]?.DeepClone(),
                ["etag"] = inbox?["etag"]?.DeepClone(),
                ["items"] = inbox?["items"]?.DeepClone() ?? new JsonArray(),
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    /// <summary>D-144 Q8, R-115. Persists PR/Issue detail cache.
    /// ONLY visibility == "public" may persist body/comments/diff; private/internal/unknown strip content
    /// and overwrite any previously cached public body if the repo changed visibility.</summary>
    private JsonElement SavePrCache(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var owner = ReadStr(input, "owner");
            var repo = ReadStr(input, "repo");
            var kind = ReadStr(input, "kind") ?? "pull";
            var number = ReadInt(input, "number");
            if (!ValidSegment(owner) || !ValidSegment(repo) || kind is not ("pull" or "issues") || number is not > 0)
                return Refused("BAD_INPUT", "无效的仓库或编号。");

            var dir = EnsurePartitionDir(pid!);
            var vis = NormalizeVisibility(ReadStr(input, "visibility"));
            var allowBody = string.Equals(vis, "public", StringComparison.Ordinal);

            var payload = new JsonObject
            {
                ["owner"] = owner,
                ["repo"] = repo,
                ["kind"] = kind,
                ["number"] = number.Value,
                ["visibility"] = vis,
                ["title"] = Truncate(ReadStr(input, "title") ?? "", 300),
                ["state"] = ReadStr(input, "state") ?? "open",
                ["author"] = ReadStr(input, "author") ?? "",
                ["authorId"] = ReadStr(input, "authorId") ?? "",
                ["headSha"] = ReadStr(input, "headSha") ?? "",
                ["baseRef"] = ReadStr(input, "baseRef") ?? "",
                ["headRef"] = ReadStr(input, "headRef") ?? "",
                ["merged"] = ReadBool(input, "merged"),
                ["etag"] = ReadStr(input, "etag"),
                ["fetchedAt"] = ReadStr(input, "fetchedAt") ?? DateTimeOffset.UtcNow.ToString("O"),
                ["labels"] = CopyStringArray(input, "labels"),
                ["bodyPersisted"] = allowBody,
                // D-144 Q8: strictly omit body/comments/diff for private/internal/unknown repos!
                ["bodyMarkdown"] = allowBody ? Truncate(ReadStr(input, "bodyMarkdown") ?? "", 40_000) : null,
                ["comments"] = allowBody ? CopyComments(input) : new JsonArray(),
                ["diffSummary"] = allowBody ? CopyDiffSummary(input) : new JsonArray()
            };

            var filePath = DetailFilePath(dir, owner!, repo!, kind, number.Value);
            WriteJsonAtomic(filePath, payload);
            EnforceDetailLru(Path.Combine(dir, "details"));

            return ToElement(new JsonObject
            {
                ["ok"] = true,
                ["bodyPersisted"] = allowBody,
                ["visibility"] = vis,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement GetPrCache(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var owner = ReadStr(input, "owner");
            var repo = ReadStr(input, "repo");
            var kind = ReadStr(input, "kind") ?? "pull";
            var number = ReadInt(input, "number");
            if (!ValidSegment(owner) || !ValidSegment(repo) || kind is not ("pull" or "issues") || number is not > 0)
                return Refused("BAD_INPUT", "无效的仓库或编号。");

            var path = DetailFilePath(PartitionDir(pid!), owner!, repo!, kind, number.Value);
            var item = ReadJsonObject(path);
            if (item != null)
            {
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
            }
            return ToElement(new JsonObject
            {
                ["found"] = item != null,
                ["item"] = item,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    /// <summary>M19 #439. Removes all cached details for a repository when GitHub returns 403/404.</summary>
    private JsonElement PurgeRepoCache(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var owner = ReadStr(input, "owner");
            var repo = ReadStr(input, "repo");
            if (!ValidSegment(owner) || !ValidSegment(repo))
                return Refused("BAD_INPUT", "无效的仓库名。");

            var removed = 0;
            var detailsDir = Path.Combine(PartitionDir(pid!), "details");
            var prefix = $"{SafeKey(owner!)}__{SafeKey(repo!)}__";
            if (Directory.Exists(detailsDir))
            {
                foreach (var f in Directory.GetFiles(detailsDir, "*.json"))
                {
                    if (Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal))
                    {
                        try { File.Delete(f); removed++; } catch { }
                    }
                }
            }
            return ToElement(new JsonObject
            {
                ["ok"] = true,
                ["removed"] = removed,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement SaveActivitySnapshot(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var dir = EnsurePartitionDir(pid!);
            var fetchedAt = ReadStr(input, "fetchedAt") ?? DateTimeOffset.UtcNow.ToString("O");
            var accountLogin = ReadStr(input, "accountLogin") ?? "";

            var daysOut = new JsonArray();
            if (input.TryGetProperty("days", out var daysEl) && daysEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var day in daysEl.EnumerateArray())
                {
                    if (day.ValueKind != JsonValueKind.Object) continue;
                    var date = ReadStr(day, "date");
                    if (string.IsNullOrEmpty(date) || date.Length != 10) continue;
                    var entries = new JsonArray();
                    if (day.TryGetProperty("entries", out var entEl) && entEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var e in entEl.EnumerateArray())
                        {
                            if (e.ValueKind != JsonValueKind.Object) continue;
                            entries.Add(new JsonObject
                            {
                                ["kind"] = ReadStr(e, "kind") ?? "commit",
                                ["host"] = ReadStr(e, "host") ?? "github.com",
                                ["repo"] = Truncate(ReadStr(e, "repo") ?? "", 160),
                                ["title"] = Truncate(ReadStr(e, "title") ?? "", 240),
                                ["sha"] = ReadStr(e, "sha"),
                                ["number"] = ReadInt(e, "number"),
                                ["state"] = ReadStr(e, "state"),
                                ["visibility"] = NormalizeVisibility(ReadStr(e, "visibility")),
                                ["timestamp"] = ReadStr(e, "timestamp") ?? ""
                            });
                        }
                    }
                    daysOut.Add(new JsonObject
                    {
                        ["date"] = date,
                        ["entries"] = entries
                    });
                }
            }

            var payload = new JsonObject
            {
                ["fetchedAt"] = fetchedAt,
                ["accountLogin"] = accountLogin,
                ["days"] = daysOut
            };
            WriteJsonAtomic(Path.Combine(dir, "activity.json"), payload);
            return ToElement(new JsonObject
            {
                ["ok"] = true,
                ["fetchedAt"] = fetchedAt,
                ["dayCount"] = daysOut.Count,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement GetActivitySnapshot(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var snapshot = ReadJsonObject(Path.Combine(PartitionDir(pid!), "activity.json"));
            return ToElement(new JsonObject
            {
                ["fetchedAt"] = snapshot?["fetchedAt"]?.DeepClone(),
                ["accountLogin"] = snapshot?["accountLogin"]?.DeepClone(),
                ["days"] = snapshot?["days"]?.DeepClone() ?? new JsonArray(),
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement SaveDraft(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var targetKey = ReadStr(input, "targetKey");
            var body = ReadStr(input, "body") ?? "";
            var kind = ReadStr(input, "kind") ?? "comment";
            if (!ValidDraftKey(targetKey)) return Refused("BAD_INPUT", "草稿键不合法。");
            if (Encoding.UTF8.GetByteCount(body) > MaxDraftBytes) return Refused("BAD_INPUT", "草稿超出大小上限。");

            var dir = EnsurePartitionDir(pid!);
            var updatedAt = DateTimeOffset.UtcNow.ToString("O");
            var file = DraftFilePath(dir, targetKey!);
            if (string.IsNullOrWhiteSpace(body))
            {
                if (File.Exists(file)) File.Delete(file);
                return ToElement(new JsonObject
                {
                    ["ok"] = true,
                    ["deleted"] = true,
                    ["updatedAt"] = updatedAt,
                    ["refused"] = null,
                    ["detail"] = null
                });
            }

            WriteJsonAtomic(file, new JsonObject
            {
                ["targetKey"] = targetKey,
                ["kind"] = kind,
                ["body"] = body,
                ["updatedAt"] = updatedAt
            });
            return ToElement(new JsonObject
            {
                ["ok"] = true,
                ["deleted"] = false,
                ["updatedAt"] = updatedAt,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement GetDraft(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var targetKey = ReadStr(input, "targetKey");
            if (!ValidDraftKey(targetKey)) return Refused("BAD_INPUT", "草稿键不合法。");
            var draft = ReadJsonObject(DraftFilePath(PartitionDir(pid!), targetKey!));
            return ToElement(new JsonObject
            {
                ["found"] = draft != null,
                ["draft"] = draft,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement DeleteDraft(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var targetKey = ReadStr(input, "targetKey");
            if (!ValidDraftKey(targetKey)) return Refused("BAD_INPUT", "草稿键不合法。");
            var file = DraftFilePath(PartitionDir(pid!), targetKey!);
            if (File.Exists(file)) File.Delete(file);
            return ToElement(new JsonObject { ["ok"] = true, ["refused"] = null, ["detail"] = null });
        }
    }

    private JsonElement CountDrafts(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            return ToElement(new JsonObject
            {
                ["count"] = CountDraftFiles(PartitionDir(pid!)),
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement GetUiPrefs(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var prefs = ReadJsonObject(Path.Combine(PartitionDir(pid!), "prefs.json")) ?? new JsonObject();
            return ToElement(new JsonObject { ["prefs"] = prefs, ["refused"] = null, ["detail"] = null });
        }
    }

    private JsonElement SaveUiPrefs(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var dir = EnsurePartitionDir(pid!);
            var existing = ReadJsonObject(Path.Combine(dir, "prefs.json")) ?? new JsonObject();
            if (input.TryGetProperty("mergeHintDismissed", out var mh) && mh.ValueKind is JsonValueKind.True or JsonValueKind.False)
                existing["mergeHintDismissed"] = mh.GetBoolean();
            if (input.TryGetProperty("activeTab", out var tab) && tab.ValueKind == JsonValueKind.String)
                existing["activeTab"] = tab.GetString();
            WriteJsonAtomic(Path.Combine(dir, "prefs.json"), existing);
            return ToElement(new JsonObject { ["ok"] = true, ["prefs"] = existing, ["refused"] = null, ["detail"] = null });
        }
    }

    // ---- Cross-Application Read-Only Wiring Interfaces (Closed-Window Readable!) ----

    private JsonElement InterfaceActivityStatus(JsonElement input)
    {
        lock (gate)
        {
            var pid = ReadStr(input, "partitionId");
            if (!string.IsNullOrEmpty(pid) && IsErasing(pid))
                return Refused("GITHUB_CACHE_ERASING", "该账户分区正在擦除中。");

            var snapshots = CollectReadableSnapshots(pid);
            var latestFetched = snapshots
                .Select(s => s["fetchedAt"]?.GetValue<string>())
                .Where(s => !string.IsNullOrEmpty(s))
                .OrderByDescending(s => s, StringComparer.Ordinal)
                .FirstOrDefault();

            var accounts = new JsonArray();
            foreach (var s in snapshots)
            {
                var login = s["accountLogin"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(login)) accounts.Add(login);
            }

            return ToElement(new JsonObject
            {
                ["available"] = snapshots.Count > 0,
                ["accountCount"] = snapshots.Count,
                ["accounts"] = accounts,
                ["fetchedAt"] = latestFetched,
                ["authorizedReposOnlyNotice"] = "只含已授权仓库，打开 GitHub 应用刷新",
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement InterfaceQueryDailyActivity(JsonElement input)
    {
        lock (gate)
        {
            var pid = ReadStr(input, "partitionId");
            if (!string.IsNullOrEmpty(pid) && IsErasing(pid))
                return Refused("GITHUB_CACHE_ERASING", "该账户分区正在擦除中。");

            var fromDate = ReadStr(input, "fromDate");
            var toDate = ReadStr(input, "toDate");
            var snapshots = CollectReadableSnapshots(pid);

            var byDate = new SortedDictionary<string, JsonArray>(StringComparer.Ordinal);
            string? latestFetched = null;
            foreach (var snap in snapshots)
            {
                var f = snap["fetchedAt"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(f) && (latestFetched == null || string.CompareOrdinal(f, latestFetched) > 0))
                    latestFetched = f;
                var login = snap["accountLogin"]?.GetValue<string>() ?? "";
                if (snap["days"] is not JsonArray days) continue;
                foreach (var node in days)
                {
                    if (node is not JsonObject dayObj) continue;
                    var d = dayObj["date"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(d)) continue;
                    if (!string.IsNullOrEmpty(fromDate) && string.CompareOrdinal(d, fromDate) < 0) continue;
                    if (!string.IsNullOrEmpty(toDate) && string.CompareOrdinal(d, toDate) > 0) continue;
                    if (!byDate.TryGetValue(d, out var bucket))
                    {
                        bucket = new JsonArray();
                        byDate[d] = bucket;
                    }
                    if (dayObj["entries"] is JsonArray ents)
                    {
                        foreach (var e in ents)
                        {
                            if (e is not JsonObject eo) continue;
                            var copy = (JsonObject)eo.DeepClone();
                            copy["accountLogin"] = login;
                            bucket.Add(copy);
                        }
                    }
                }
            }

            var daysOut = new JsonArray();
            foreach (var (date, entries) in byDate)
            {
                daysOut.Add(new JsonObject { ["date"] = date, ["entries"] = entries });
            }

            return ToElement(new JsonObject
            {
                ["fetchedAt"] = latestFetched,
                ["days"] = daysOut,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement InterfaceGetCachedPr(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var owner = ReadStr(input, "owner");
            var repo = ReadStr(input, "repo");
            var kind = ReadStr(input, "kind") ?? "pull";
            var number = ReadInt(input, "number");
            if (!ValidSegment(owner) || !ValidSegment(repo) || kind is not ("pull" or "issues") || number is not > 0)
                return Refused("BAD_INPUT", "无效的仓库或编号。");

            var item = ReadJsonObject(DetailFilePath(PartitionDir(pid!), owner!, repo!, kind, number.Value));
            return ToElement(new JsonObject
            {
                ["found"] = item != null,
                ["item"] = item,
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    private JsonElement InterfaceListCachedItems(JsonElement input)
    {
        lock (gate)
        {
            var pid = RequirePartition(input, out var err);
            if (err is { } refused) return refused;
            var inbox = ReadJsonObject(Path.Combine(PartitionDir(pid!), "inbox.json"));
            return ToElement(new JsonObject
            {
                ["fetchedAt"] = inbox?["fetchedAt"]?.DeepClone(),
                ["items"] = inbox?["items"]?.DeepClone() ?? new JsonArray(),
                ["refused"] = null,
                ["detail"] = null
            });
        }
    }

    // ---- Low-level Helpers ----

    private List<JsonObject> CollectReadableSnapshots(string? specificPartitionId)
    {
        var result = new List<JsonObject>();
        if (!string.IsNullOrEmpty(specificPartitionId))
        {
            if (IsValidPartitionId(specificPartitionId) && !IsErasing(specificPartitionId))
            {
                var snap = ReadJsonObject(Path.Combine(PartitionDir(specificPartitionId), "activity.json"));
                if (snap != null) result.Add(snap);
            }
            return result;
        }
        if (!Directory.Exists(partitionsRoot)) return result;
        foreach (var dir in Directory.GetDirectories(partitionsRoot).Order(StringComparer.Ordinal))
        {
            var pid = Path.GetFileName(dir);
            if (!IsValidPartitionId(pid) || IsErasing(pid)) continue;
            var snap = ReadJsonObject(Path.Combine(dir, "activity.json"));
            if (snap != null) result.Add(snap);
        }
        return result;
    }

    private static string DetailFilePath(string partDir, string owner, string repo, string kind, int number) =>
        Path.Combine(partDir, "details", $"{SafeKey(owner)}__{SafeKey(repo)}__{kind}__{number}.json");

    private static string DraftFilePath(string partDir, string targetKey) =>
        Path.Combine(partDir, "drafts", SafeKey(targetKey) + ".json");

    private static int CountDraftFiles(string partDir)
    {
        var d = Path.Combine(partDir, "drafts");
        return Directory.Exists(d) ? Directory.GetFiles(d, "*.json").Length : 0;
    }

    private static void EnforceDetailLru(string detailsDir)
    {
        if (!Directory.Exists(detailsDir)) return;
        var files = new DirectoryInfo(detailsDir).GetFiles("*.json");
        if (files.Length <= MaxCachedDetailsPerPartition) return;
        foreach (var stale in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxCachedDetailsPerPartition))
        {
            try { stale.Delete(); } catch { }
        }
    }

    private static bool ValidSegment(string? s) =>
        s is { Length: >= 1 and <= 128 } && s is not ("." or "..") &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool ValidDraftKey(string? s) =>
        s is { Length: >= 1 and <= 200 } &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or '#' or ':');

    private static string SafeKey(string s) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];

    private static string NormalizeVisibility(string? v) =>
        v?.Trim().ToLowerInvariant() switch
        {
            "public" => "public",
            "private" => "private",
            "internal" => "internal",
            _ => "unknown"
        };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static JsonArray CopyStringArray(JsonElement obj, string prop)
    {
        var arr = new JsonArray();
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    arr.Add(Truncate(s, 100));
            }
        }
        return arr;
    }

    private static JsonArray CopyComments(JsonElement input)
    {
        var arr = new JsonArray();
        if (input.TryGetProperty("comments", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            var count = 0;
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || ++count > 100) break;
                arr.Add(new JsonObject
                {
                    ["id"] = ReadStr(item, "id") ?? "",
                    ["author"] = ReadStr(item, "author") ?? "",
                    ["createdAt"] = ReadStr(item, "createdAt") ?? "",
                    ["bodyMarkdown"] = Truncate(ReadStr(item, "bodyMarkdown") ?? "", 8000)
                });
            }
        }
        return arr;
    }

    private static JsonArray CopyDiffSummary(JsonElement input)
    {
        var arr = new JsonArray();
        if (input.TryGetProperty("diffSummary", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            var count = 0;
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || ++count > 100) break;
                arr.Add(new JsonObject
                {
                    ["filename"] = Truncate(ReadStr(item, "filename") ?? "", 300),
                    ["status"] = ReadStr(item, "status") ?? "modified",
                    ["additions"] = ReadInt(item, "additions") ?? 0,
                    ["deletions"] = ReadInt(item, "deletions") ?? 0,
                    ["patch"] = Truncate(ReadStr(item, "patch") ?? "", 16_000)
                });
            }
        }
        return arr;
    }

    private static JsonObject? ReadJsonObject(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject; }
        catch { return null; }
    }

    private static void WriteJsonAtomic(string path, JsonObject obj)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static string? ReadStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() : null;

    private static int? ReadInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)
            ? n : null;

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private static JsonElement ToElement(JsonObject obj)
    {
        using var doc = JsonDocument.Parse(obj.ToJsonString(JsonOpts));
        return doc.RootElement.Clone();
    }

    private static JsonElement Refused(string code, string detail) =>
        ToElement(new JsonObject { ["refused"] = code, ["detail"] = detail });
}
