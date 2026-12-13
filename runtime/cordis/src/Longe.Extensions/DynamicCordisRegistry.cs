using Longe.Core;

namespace Longe.Extensions;

/// <summary>Registry, identity mints, and pending approval index.</summary>
public sealed class DynamicCordisRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DynamicCordisPlugin> _plugins = new(StringComparer.Ordinal);

    // 创建顺序：Dictionary 枚举在删除+新增后不再保序（复用空槽）——单独维护顺序键。
    private readonly List<string> _creationOrder = [];
    private readonly Dictionary<string, DynamicCordisPendingRequest> _pendingRequests = new(StringComparer.Ordinal);
    private int _nextPlugin = 1;
    private int _nextPackage = 1;
    private int _nextRun = 1;
    private int _nextApproval = 1;

    /// <summary>
    /// Mint a semantic plugin ID without reusing a prior suffix.
    /// </summary>
    /// <param name="prefix">Validated lowercase semantic prefix proposed by the model.</param>
    /// <returns>A process-unique Plugin ID.</returns>
    public string MintPluginId(string prefix)
    {
        lock (_gate)
        {
            string id;
            do
            {
                id = $"{prefix}-{_nextPlugin++}";
            }
            while (_plugins.ContainsKey(id));
            return id;
        }
    }

    /// <summary>
    /// Mint an immutable package ID.
    /// </summary>
    /// <returns>A process-unique Package ID.</returns>
    public string MintPackageId()
    {
        lock (_gate)
        {
            return $"pkg-{_nextPackage++}";
        }
    }

    /// <summary>
    /// Mint an activation ID.
    /// </summary>
    /// <returns>A process-unique Plugin Run ID.</returns>
    public string MintPluginRunId()
    {
        lock (_gate)
        {
            return $"run-{_nextRun++}";
        }
    }

    /// <summary>
    /// Mint an approval ID.
    /// </summary>
    /// <returns>A process-unique approval request ID.</returns>
    public string MintApprovalRequestId()
    {
        lock (_gate)
        {
            return $"approval-{_nextApproval++}";
        }
    }

    /// <summary>
    /// Add one stable plugin.
    /// </summary>
    /// <param name="plugin">Plugin record to retain under its stable ID.</param>
    public void Add(DynamicCordisPlugin plugin)
    {
        lock (_gate)
        {
            if (!_plugins.ContainsKey(plugin.PluginId))
            {
                _creationOrder.Add(plugin.PluginId);
            }
            _plugins[plugin.PluginId] = plugin;
        }
    }

    /// <summary>
    /// Read one plugin.
    /// </summary>
    /// <param name="id">Stable Plugin ID.</param>
    /// <returns>The Plugin record, or <see langword="null"/> when absent.</returns>
    public DynamicCordisPlugin? Get(string id)
    {
        lock (_gate)
        {
            return _plugins.TryGetValue(id, out var plugin) ? plugin : null;
        }
    }

    /// <summary>
    /// Delete one plugin and all package versions.
    /// </summary>
    /// <param name="id">Stable Plugin ID to remove.</param>
    /// <returns>Whether a Plugin record was removed.</returns>
    public bool Delete(string id)
    {
        lock (_gate)
        {
            if (_plugins.Remove(id))
            {
                _ = _creationOrder.Remove(id);
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Read all plugins in creation order.
    /// </summary>
    /// <returns>A snapshot of every Plugin record.</returns>
    public IReadOnlyList<DynamicCordisPlugin> All()
    {
        lock (_gate)
        {
            return _creationOrder.Select(id => _plugins[id]).ToArray();
        }
    }

    /// <summary>
    /// Read one session's plugins in creation order.
    /// </summary>
    /// <param name="sessionId">Owning session to filter by.</param>
    /// <returns>A snapshot of matching Plugin records.</returns>
    public IReadOnlyList<DynamicCordisPlugin> OfSession(SessionId sessionId)
    {
        lock (_gate)
        {
            return _creationOrder.Select(id => _plugins[id]).Where(plugin => plugin.SessionId == sessionId).ToArray();
        }
    }

    /// <summary>
    /// Publish one pending approval.
    /// </summary>
    /// <param name="id">Approval request ID.</param>
    /// <param name="pending">Resolver and Plugin metadata retained until settlement.</param>
    public void ArmRequest(string id, DynamicCordisPendingRequest pending)
    {
        lock (_gate)
        {
            _pendingRequests[id] = pending;
        }
    }

    /// <summary>
    /// Read one pending approval without claiming it.
    /// </summary>
    /// <param name="id">Approval request ID.</param>
    /// <returns>The pending request, or <see langword="null"/> when absent.</returns>
    public DynamicCordisPendingRequest? PeekRequest(string id)
    {
        lock (_gate)
        {
            return _pendingRequests.TryGetValue(id, out var pending) ? pending : null;
        }
    }

    /// <summary>
    /// Claim one pending approval; first answer wins.
    /// </summary>
    /// <param name="id">Approval request ID.</param>
    /// <returns>The claimed request, or <see langword="null"/> when already settled.</returns>
    public DynamicCordisPendingRequest? ClaimRequest(string id)
    {
        lock (_gate)
        {
            return _pendingRequests.Remove(id, out var pending) ? pending : null;
        }
    }

    /// <summary>
    /// Find a pending approval for one Plugin.
    /// </summary>
    /// <param name="pluginId">Stable Plugin ID.</param>
    /// <returns>Its approval request ID, or <see langword="null"/> when none is pending.</returns>
    public string? PendingRequestFor(string pluginId)
    {
        lock (_gate)
        {
            foreach (var (requestId, request) in _pendingRequests)
            {
                if (request.PluginId == pluginId)
                {
                    return requestId;
                }
            }

            return null;
        }
    }
}
