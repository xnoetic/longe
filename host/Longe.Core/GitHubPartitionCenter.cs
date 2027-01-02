using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Core;

/// <summary>R-116. Pending-erase marker record persisted under Host profile so crash-restart continues blocking reads.</summary>
public sealed record GitHubEraseMarkerLedger(int Schema, string[] ErasingPartitions)
{
    public const string File = "github-erasing-partitions.json";
    public static readonly GitHubEraseMarkerLedger Empty = new(1, []);
}

/// <summary>R-116. Unsent draft count preview for a GitHub account before sign-out.</summary>
public sealed record GitHubDraftCountView(int DraftCount, string? AccountDisplayName);

// M19 #439 (R-116, D-144 Q8). Host-side opaque GitHub account partition derivation,
// mandatory partition injection into Longe.GitHub.Worker calls, and crash-safe sign-out/revoke erasure.
public sealed partial class ApplicationCenter
{
    private readonly Lock githubPartitionGate = new();
    private readonly HashSet<string> githubErasingPartitions = new(StringComparer.Ordinal);

    /// <summary>R-116. Computes an opaque 32-hex partition ID bound to (profile, issuer, clientId, numeric subject).
    /// Pages never see raw account primary keys and cannot address another account's partition.</summary>
    public static string ComputeGitHubPartitionId(string profileId, string issuer, string clientId, string subject)
    {
        var raw = $"longe-gh-partition-v1\0{profileId}\0{issuer}\0{clientId}\0{subject}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32];
    }

    private Slot? FindGitHubAppSlot()
    {
        foreach (var pair in slots)
        {
            var id = pair.Value.Label.Identity.Split('@')[0];
            if (string.Equals(id, WellKnownAccountProviders.OfficialGitHubPackageId, StringComparison.Ordinal))
                return pair.Value;
        }
        return null;
    }

    /// <summary>Returns the opaque partition ID for the currently active signed-in GitHub account, if any.</summary>
    internal string? ActiveGitHubPartitionId(string? issuer = null, string? clientId = null)
    {
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) return null;
            master = accountLedger.Masters.FirstOrDefault(m =>
                !m.Dormant &&
                !string.IsNullOrEmpty(m.Subject) &&
                (issuer != null ? string.Equals(m.Issuer, issuer, StringComparison.Ordinal) : ResolveBuiltInProvider(m.Issuer) != null) &&
                (clientId == null || string.Equals(m.ClientId, clientId, StringComparison.Ordinal)));
        }
        return master?.Subject is { Length: > 0 } sub
            ? ComputeGitHubPartitionId(ProfileId, master.Issuer, master.ClientId, sub)
            : null;
    }

    internal bool IsGitHubPartitionErasing(string partitionId)
    {
        lock (githubPartitionGate)
        {
            if (githubErasingPartitions.Contains(partitionId)) return true;
        }
        if (FindGitHubAppSlot() is { } slot)
        {
            var marker = Path.Combine(slot.Worker.Home, "erase-markers", partitionId + ".erasing");
            if (File.Exists(marker)) return true;
        }
        return false;
    }

    private void LoadGitHubEraseMarkers()
    {
        var path = Path.Combine(home, GitHubEraseMarkerLedger.File);
        if (!File.Exists(path)) return;
        try
        {
            var ledger = DevelopmentProfile.Load<GitHubEraseMarkerLedger>(home, GitHubEraseMarkerLedger.File, 128 * 1024);
            lock (githubPartitionGate)
            {
                githubErasingPartitions.Clear();
                foreach (var p in ledger.ErasingPartitions ?? [])
                {
                    if (!string.IsNullOrEmpty(p)) githubErasingPartitions.Add(p);
                }
            }
        }
        catch
        {
            // R-116: which partitions were waiting is now unknown. The per-partition marker files next to the data
            // still say so and are read on every access; keep the damaged list instead of overwriting it.
            try { File.Move(path, path + ".damaged-" + NetworkClock.GetUtcNow().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)); }
            catch { }
        }
    }

    private void SaveGitHubEraseMarkersLocked()
    {
        var record = new GitHubEraseMarkerLedger(1, githubErasingPartitions.Order(StringComparer.Ordinal).ToArray());
        DevelopmentProfile.Store(home, GitHubEraseMarkerLedger.File, record);
    }

    /// <summary>R-116. Called during startup recovery to complete any partition erasures interrupted by a Host crash.</summary>
    internal async Task SweepPendingGitHubPartitionErasuresAsync()
    {
        string[] pending;
        lock (githubPartitionGate) pending = githubErasingPartitions.ToArray();
        if (FindGitHubAppSlot() is { } slot)
        {
            var markersDir = Path.Combine(slot.Worker.Home, "erase-markers");
            if (Directory.Exists(markersDir))
            {
                var diskMarkers = Directory.GetFiles(markersDir, "*.erasing")
                    .Select(f => Path.GetFileNameWithoutExtension(f))
                    .Where(n => !string.IsNullOrEmpty(n));
                pending = pending.Concat(diskMarkers).Distinct(StringComparer.Ordinal).ToArray();
            }
        }
        foreach (var pid in pending)
        {
            // One partition that cannot be deleted yet stays marked and unreadable; it must not stop the Host
            // from starting or the others from being erased.
            try { await CompleteGitHubPartitionEraseAsync(pid, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
    }

    /// <summary>R-116. Marks a partition pending-erase atomically BEFORE stopping the worker or deleting files
    /// so any concurrent or post-crash read fails closed with GITHUB_CACHE_ERASING, then deletes ONLY that partition.</summary>
    internal async Task EraseGitHubPartitionAsync(
        string issuer, string clientId, string? subject, CancellationToken cancellationToken = default, bool simulateCrashBeforeDelete = false)
    {
        if (string.IsNullOrEmpty(subject)) return;
        var pid = ComputeGitHubPartitionId(ProfileId, issuer, clientId, subject);

        MarkGitHubPartitionErasing(pid);
        if (simulateCrashBeforeDelete) return;
        await CompleteGitHubPartitionEraseAsync(pid, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>R-116, step 1. Persists the pending-erase marker in the Host ledger and beside the data, before
    /// anything else of the sign-out happens: a crash at any later point still finds the partition closed.</summary>
    private string MarkGitHubPartitionErasing(string issuer, string clientId, string subject)
    {
        var pid = ComputeGitHubPartitionId(ProfileId, issuer, clientId, subject);
        MarkGitHubPartitionErasing(pid);
        return pid;
    }

    private void MarkGitHubPartitionErasing(string pid)
    {
        lock (githubPartitionGate)
        {
            githubErasingPartitions.Add(pid);
            SaveGitHubEraseMarkersLocked();
        }
        if (FindGitHubAppSlot() is not { } slot) return;
        var markersDir = Path.Combine(slot.Worker.Home, "erase-markers");
        Directory.CreateDirectory(markersDir);
        var markerFile = Path.Combine(markersDir, pid + ".erasing");
        var tmp = markerFile + ".tmp";
        File.WriteAllText(tmp, DateTimeOffset.UtcNow.ToString("O"), new UTF8Encoding(false));
        File.Move(tmp, markerFile, overwrite: true);
    }

    internal async Task CompleteGitHubPartitionEraseAsync(string partitionId, CancellationToken cancellationToken = default)
    {
        if (FindGitHubAppSlot() is { } slot)
        {
            // Step 2: Quiesce/stop worker and wait for private dir lock release (even if page is closed).
            await slot.Worker.HoldAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var _ = await RestAsync(slot.Worker.LockFile, cancellationToken).ConfigureAwait(false);
                // Step 3: Physically delete ONLY this account's partition folder.
                var partDir = Path.Combine(slot.Worker.Home, "partitions", partitionId);
                if (Directory.Exists(partDir))
                    Directory.Delete(partDir, recursive: true);

                // Step 4: Remove on-disk marker after physical deletion succeeded.
                var markerFile = Path.Combine(slot.Worker.Home, "erase-markers", partitionId + ".erasing");
                if (File.Exists(markerFile)) File.Delete(markerFile);
            }
            finally
            {
                slot.Worker.Release();
            }
        }

        lock (githubPartitionGate)
        {
            if (githubErasingPartitions.Remove(partitionId))
                SaveGitHubEraseMarkersLocked();
        }
    }

    /// <summary>R-116. Rewrites worker input for ai.longe.github so the page can NEVER forge or target
    /// another account's partitionId, and fails closed with GITHUB_CACHE_ERASING while erasure is in progress.</summary>
    internal JsonElement InjectGitHubWorkerPartition(string appIdentity, JsonElement input)
    {
        var appId = appIdentity.Split('@')[0];
        if (!string.Equals(appId, WellKnownAccountProviders.OfficialGitHubPackageId, StringComparison.Ordinal))
            return input;

        var pid = ActiveGitHubPartitionId();
        if (string.IsNullOrEmpty(pid))
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        if (IsGitHubPartitionErasing(pid))
            throw new HostError("GITHUB_CACHE_ERASING", 409);

        var obj = input.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(input.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();
        obj["partitionId"] = pid;
        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return doc.RootElement.Clone();
    }

    /// <summary>R-116. Reads unsent draft count for a GitHub account before sign-out confirmation.</summary>
    public GitHubDraftCountView GetGitHubDraftCount(AccountSignOutRequest input)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !AppNetworkPolicy.IsValidOrigin(input.Issuer) || !AppAccountPolicy.IsValidClientId(input.ClientId))
            throw new HostError("BAD_INPUT", 400);

        PersistedAccountMaster? target;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) return new GitHubDraftCountView(0, null);
            target = accountLedger.Masters.FirstOrDefault(m => m.InGroup(input.Issuer, input.ClientId) &&
                (input.AccountId == null ? !m.Dormant : m.LocalId == input.AccountId));
        }
        if (target?.Subject is not { Length: > 0 } sub)
            return new GitHubDraftCountView(0, target?.DisplayName);

        var pid = ComputeGitHubPartitionId(ProfileId, target.Issuer, target.ClientId, sub);
        if (IsGitHubPartitionErasing(pid) || FindGitHubAppSlot() is not { } slot)
            return new GitHubDraftCountView(0, target.DisplayName);

        var draftsDir = Path.Combine(slot.Worker.Home, "partitions", pid, "drafts");
        var count = Directory.Exists(draftsDir) ? Directory.GetFiles(draftsDir, "*.json").Length : 0;
        return new GitHubDraftCountView(count, target.DisplayName);
    }

    /// <summary>M19 #441 (D-144 Q4). Returns the bundled GitHub app worker's private directory so Host-trusted
    /// CalendarVibeService can read closed-window activity snapshots without opening the GitHub app window.</summary>
    public string? GitHubWorkerHome()
    {
        var slot = FindGitHubAppSlot();
        return slot != null && Directory.Exists(slot.Worker.Home) ? slot.Worker.Home : null;
    }
}
