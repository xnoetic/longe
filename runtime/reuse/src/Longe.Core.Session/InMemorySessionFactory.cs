using Cordis;
using Longe.Core;

namespace Longe.Core.Session;

/// <summary>Creates unpublished in-memory sessions bound to one Cordis context.</summary>
public sealed class InMemorySessionFactory(Context context) : ISessionFactory
{
    /// <inheritdoc />
    public ISession Create(
        SessionId? id = null,
        IEnumerable<SessionEvent>? seed = null,
        SessionLogOffset? inheritedEventCount = null,
        SessionHeader? header = null,
        bool deferHeaderFinalization = false,
        string? requestedCwd = null,
        SessionSubagentOrigin? requestedSubagentOrigin = null)
    {
        // 旧插件实例不得借用 reactivation 后注册的新 catalog，连 seed 枚举都晚于代际检查。
        ObjectDisposedException.ThrowIf(context.Scope.IsDisposed, this);
        return new InMemorySession(
            context,
            id,
            seed,
            inheritedEventCount,
            context.Get<SessionEventCatalog>(),
            header: header,
            deferHeaderFinalization: header is null && deferHeaderFinalization,
            requestedCwd: requestedCwd,
            requestedSubagentOrigin: requestedSubagentOrigin);
    }
}
