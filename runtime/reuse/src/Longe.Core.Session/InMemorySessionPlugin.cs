using Cordis;
using Longe.Core;

namespace Longe.Core.Session;

/// <summary>Provides one scope-owned <see cref="InMemorySession"/>.</summary>
public sealed class InMemorySessionPlugin : Plugin
{
    private readonly bool _deferHeaderFinalization;
    private readonly SessionEventType[] _extensionTypes;
    private readonly KnownSessionEvent[] _knownVocabulary;

    /// <summary>Creates the Session provider.</summary>
    /// <param name="deferHeaderFinalization">
    /// Whether the root Session reserves header creation for a later publication authority.
    /// Standalone non-persistent hosts leave this disabled.
    /// </param>
    /// <param name="extensionTypes">发行组合已知的持久词汇；不随可选 producer 卸载。</param>
    /// <param name="knownVocabulary">发行版本固化的已知事件词汇条目。</param>
    public InMemorySessionPlugin(
        bool deferHeaderFinalization = false,
        IEnumerable<SessionEventType>? extensionTypes = null,
        IEnumerable<KnownSessionEvent>? knownVocabulary = null)
    {
        _deferHeaderFinalization = deferHeaderFinalization;
        _extensionTypes = extensionTypes?.ToArray() ?? [];
        _knownVocabulary = knownVocabulary?.ToArray() ?? [];
    }

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var catalog = new SessionEventCatalog(_extensionTypes, _knownVocabulary);
        context.Provide(catalog);
        context.Provide<ISession>(new InMemorySession(
            context,
            catalog: catalog,
            deferHeaderFinalization: _deferHeaderFinalization));
        context.Provide<ISessionFactory>(new InMemorySessionFactory(context));
    }
}
