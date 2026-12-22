using System.Collections.Concurrent;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.ControlPlane;

// F-3, F-4, D-88, R-4 §2, R-7, R-8, R-9, A-7, A-10, A-13a.
// Tracks live in-flight turns, model calls, and tool invocations so boundary tightening
// (provider disable, secret rotation, source egress cap tightening, tool disable) and
// account suspend/offboard cancel affected in-flight operations IMMEDIATELY.

public sealed record ActiveCallMetadata(
    string CallId,
    string TenantId,
    string AccountId,
    string SessionId,
    string TaskId,
    string Kind,
    string? ProviderId = null,
    string? SourceId = null,
    string? SecretSlot = null,
    string? SecretOwnerAccountId = null,
    string? ToolName = null,
    SensitivityLevel CurrentWatermark = SensitivityLevel.Public);

public sealed class ActiveCallLease : IDisposable
{
    private readonly Action onDispose;
    private readonly CancellationTokenSource linkedCts;
    private int disposed;
    private volatile string? cancellationReason;

    internal ActiveCallLease(
        ActiveCallMetadata metadata,
        CancellationTokenSource linkedCts,
        Action onDispose)
    {
        Metadata = metadata;
        this.linkedCts = linkedCts;
        this.onDispose = onDispose;
    }

    public ActiveCallMetadata Metadata { get; }
    public CancellationToken Token => linkedCts.Token;
    public string? CancellationReason => cancellationReason;

    internal void CancelWithReason(string reason)
    {
        Interlocked.CompareExchange(ref cancellationReason, reason, null);
        try
        {
            if (Volatile.Read(ref disposed) == 0)
                linkedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Call already completed concurrently.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        onDispose();
        linkedCts.Dispose();
    }
}

public sealed class WorkerActiveCallRegistry
{
    private readonly ConcurrentDictionary<string, ActiveCallLease> active = new(StringComparer.Ordinal);

    public int ActiveCount => active.Count;

    public ActiveCallLease Register(ActiveCallMetadata metadata, CancellationToken outerToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        var lease = new ActiveCallLease(metadata, linked, () => active.TryRemove(metadata.CallId, out _));
        active[metadata.CallId] = lease;
        return lease;
    }

    public int CancelByProvider(string tenantId, string providerId, string reason = "PROVIDER_DISABLED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.ProviderId, providerId, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    public int CancelBySource(string tenantId, string sourceId, string reason = "SOURCE_DISABLED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.SourceId, sourceId, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// R-4 §2, R-7, A-10: Tightening a source's egress trust level immediately cancels every
    /// in-flight call on that source whose watermark exceeds the new allowed maximum sensitivity.
    /// </summary>
    public int CancelBySourceEgressTightened(
        string tenantId,
        string sourceId,
        SensitivityLevel newMaxSensitivity,
        string reason = "SOURCE_EGRESS_TIGHTENED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.SourceId, sourceId, StringComparison.Ordinal) &&
                (int)lease.Metadata.CurrentWatermark > (int)newMaxSensitivity)
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// R-8, A-10: Rotating or deleting a secret slot immediately cancels every active call bound to it.
    /// </summary>
    public int CancelBySecretSlot(
        string tenantId,
        string secretOwnerAccountId,
        string slot,
        string reason = "SECRET_ROTATED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (!string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal))
                continue;
            if (!string.Equals(lease.Metadata.SecretSlot, slot, StringComparison.Ordinal))
                continue;
            if (lease.Metadata.SecretOwnerAccountId is not null &&
                !string.Equals(lease.Metadata.SecretOwnerAccountId, secretOwnerAccountId, StringComparison.Ordinal))
                continue;

            lease.CancelWithReason(reason);
            count++;
        }
        return count;
    }

    /// <summary>R-4 §2, A-7: Disabling a tool immediately cancels in-flight calls invoking that tool.</summary>
    public int CancelByTool(string tenantId, string toolName, string reason = "TOOL_DISABLED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.ToolName, toolName, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>In-flight calls of one tenant that are bound to a tool name.</summary>
    public IReadOnlyList<ActiveCallMetadata> ListToolCalls(string tenantId) =>
        active.Values
            .Select(l => l.Metadata)
            .Where(m => m.ToolName is not null && string.Equals(m.TenantId, tenantId, StringComparison.Ordinal))
            .ToArray();

    public bool CancelCall(string callId, string reason)
    {
        if (!active.TryGetValue(callId, out var lease))
            return false;
        lease.CancelWithReason(reason);
        return true;
    }

    /// <summary>R-9, A-13a: Account suspend/offboard immediately cancels all active turns and calls for (T, A).</summary>
    public int CancelByAccount(string tenantId, string accountId, string reason = "ACCOUNT_INACTIVE")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.AccountId, accountId, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    public int CancelBySession(string sessionId, string reason = "SESSION_STOPPED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.SessionId, sessionId, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>R-4 §2, R-12, S-13, A-17: Disabling tenant Personal MCP immediately aborts all in-flight personal MCP calls.</summary>
    public int CancelByPersonalMcp(string tenantId, string reason = "PERSONAL_MCP_DISABLED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.Kind, "personal_mcp", StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>R-12, A-17: Deleting a personal MCP server immediately aborts its in-flight calls.</summary>
    public int CancelByPersonalMcpServer(string tenantId, string accountId, string serverId, string reason = "PERSONAL_MCP_DELETED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.AccountId, accountId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.Kind, "personal_mcp", StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.ProviderId, serverId, StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>R-4 §2, R-12, S-13, A-17: Disabling tenant BYOK immediately aborts all in-flight BYOK model calls.</summary>
    public int CancelByByok(string tenantId, string reason = "BYOK_DISABLED")
    {
        var count = 0;
        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.Kind, "personal_byok", StringComparison.Ordinal))
            {
                lease.CancelWithReason(reason);
                count++;
            }
        }
        return count;
    }

    /// <summary>R-11, S-12, A-15: Checks whether a target session currently has an active turn running.</summary>
    public bool HasActiveTurnForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        foreach (var lease in active.Values)
        {
            if (string.Equals(lease.Metadata.SessionId, sessionId, StringComparison.Ordinal) &&
                string.Equals(lease.Metadata.Kind, "turn", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
