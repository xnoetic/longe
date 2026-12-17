namespace Longe.Core;

/// <summary>
/// Identifies one agent pipeline visibility layer independently of its Cordis
/// effect owner. Instances use reference identity.
/// </summary>
public sealed class AgentPipelineScope
{
    /// <summary>Creates a root or child visibility layer.</summary>
    /// <param name="parent">The next broader layer, or <see langword="null"/> for a root.</param>
    /// <param name="sessionId">
    /// The authoritative owning session. When supplied without <paramref name="session"/>,
    /// the parent session is inherited only when it has this exact identity.
    /// </param>
    /// <param name="session">
    /// The initiating session. Its identity is authoritative when supplied; when both
    /// values are absent, the complete parent identity is inherited.
    /// </param>
    /// <param name="owner">
    /// The exact runtime owner. Child layers may inherit but cannot replace a
    /// parent owner.
    /// </param>
    public AgentPipelineScope(
        AgentPipelineScope? parent = null,
        SessionId? sessionId = null,
        ISession? session = null,
        AgentOwnerToken? owner = null)
    {
        Parent = parent;
        if (owner is not null
            && parent?.Owner is not null
            && !ReferenceEquals(owner, parent.Owner))
        {
            throw new ArgumentException(
                "owner must match the parent pipeline owner",
                nameof(owner));
        }

        Owner = owner ?? parent?.Owner;
        if (sessionId is not null && session is not null && sessionId.Value != session.Id)
        {
            throw new ArgumentException(
                "sessionId must match the initiating session identity",
                nameof(sessionId));
        }

        if (session is not null)
        {
            Session = session;
            SessionId = session.Id;
            return;
        }

        if (sessionId is not null)
        {
            SessionId = sessionId;
            Session = parent?.Session?.Id == sessionId.Value ? parent.Session : null;
            return;
        }

        Session = parent?.Session;
        SessionId = parent?.SessionId;
    }

    /// <summary>Gets the next broader visibility layer.</summary>
    public AgentPipelineScope? Parent { get; }

    /// <summary>Gets the authoritative session identity inherited by this pipeline layer.</summary>
    public SessionId? SessionId { get; }

    /// <summary>Gets the initiating session inherited by this visibility layer, when available.</summary>
    public ISession? Session { get; }

    /// <summary>Gets the exact process-local owner inherited by this pipeline layer.</summary>
    public AgentOwnerToken? Owner { get; }
}

/// <summary>保留一次调用使用的 exact Agent 层及其 parent generation；释放必须幂等。</summary>
public interface IAgentPipelineSnapshot : IAsyncDisposable
{
    /// <summary>取得含 exact Session/Owner 的调用层；Parent 指向保留的 generation，未配置时为 null。</summary>
    AgentPipelineScope Scope { get; }
}

/// <summary>Host-only access to the exact pipeline scope currently bound to a live Agent generation.</summary>
public interface IAgentPipelineScopeAccessor
{
    /// <summary>取得只用于 runtime capability 安装的 exact current pipeline scope。</summary>
    AgentPipelineScope PipelineScope { get; }

    /// <summary>
    /// 取得当前进行中 <see cref="IAgentPipelineBinding.CommitPipelineAsync"/> 的目标 pipeline scope；
    /// 非重绑窗口内为 <see langword="null"/>。供在 <see cref="CoreEvents.AgentPipelineRebinding"/>
    /// 派发开始后、管线切换落位前才完成订阅的设施补挂目标 scope（#1005）。
    /// </summary>
    AgentPipelineScope? PendingPipelineScope => null;
}

/// <summary>Observes the beginning of an admitted step through its exact retained pipeline lease.</summary>
public interface IAgentPipelineStepObserver
{
    /// <summary>Called after entered messages commit and before the step body starts.</summary>
    ValueTask OnStepStartingAsync(ISession session, CancellationToken cancellation);
}

/// <summary>
/// Owns one process-local parent pipeline generation. A retained lease keeps
/// its exact scope and all scoped capabilities alive until the retained lease
/// is released.
/// </summary>
public interface IAgentPipelineLease : IAsyncDisposable
{
    /// <summary>Gets the exact parent visibility scope owned by this generation.</summary>
    AgentPipelineScope Scope { get; }

    /// <summary>Retains the same generation for one independently released request snapshot.</summary>
    /// <returns>A new lease over the same exact generation and scope.</returns>
    IAgentPipelineLease Retain();
}

/// <summary>
/// A pipeline lease prepared inside an Agent publication transaction. The
/// generation stays provisional until the publisher has completed every
/// attach and announcement stage; disposing it before that cut rolls back all
/// process-local publication authority.
/// </summary>
public interface IAgentPipelinePublication : IAgentPipelineLease
{
    /// <summary>
    /// Commits the process-local publication authority after the Agent has
    /// passed every fallible publication stage. Implementations must be
    /// idempotent and non-cancellable once invoked.
    /// </summary>
    ValueTask CommitPublicationAsync();
}

/// <summary>Allows an exact live Agent to replace the parent used by future requests.</summary>
public interface IAgentPipelineBinding
{
    /// <summary>
    /// Transfers ownership of <paramref name="replacement"/> to the method on
    /// invocation and
    /// atomically binds future request snapshots to it. Requests that already
    /// retained the previous generation continue on that generation. The
    /// implementation must release the replacement if cancellation or
    /// validation prevents the binding cut.
    /// </summary>
    /// <param name="replacement">The new generation lease whose ownership is transferred.</param>
    /// <param name="cancellation">Cancellation before the replacement cut.</param>
    ValueTask RebindPipelineAsync(
        IAgentPipelineLease replacement,
        CancellationToken cancellation = default);

    /// <summary>
    /// Runs a durable selection commit and installs its replacement as one cut
    /// against future request snapshots. Cancellation may win before
    /// <paramref name="commit"/> starts; once the commit succeeds, the new
    /// pipeline must be installed even if cancellation is then requested.
    /// </summary>
    /// <param name="replacement">The new generation lease whose ownership is transferred.</param>
    /// <param name="commit">Durable commit executed while future snapshots are excluded.</param>
    /// <param name="cancellation">Cancellation allowed only before the durable commit begins.</param>
    ValueTask CommitPipelineAsync(
        IAgentPipelineLease replacement,
        Func<CancellationToken, ValueTask> commit,
        CancellationToken cancellation = default);
}

/// <summary>
/// Carries the exact pipeline visibility scope while one dynamically mounted
/// plugin generation applies. Scope-owning registration helpers inherit this
/// ambient value; direct registries reject an implicit global registration so
/// a generation cannot leak capabilities into the process root.
/// </summary>
public static class AgentPipelineRegistrationScope
{
    private sealed class Frame(AgentPipelineScope scope, Frame? parent)
    {
        public AgentPipelineScope Scope { get; } = scope;

        public Frame? Parent { get; } = parent;
    }

    private sealed class Restore(Frame frame, Frame? parent) : IDisposable
    {
        private Frame? _frame = frame;

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _frame, null);
            if (owned is null)
            {
                return;
            }

            if (!ReferenceEquals(CurrentFrame.Value, owned))
            {
                throw new InvalidOperationException(
                    "agent pipeline registration scopes must be disposed in LIFO order");
            }

            CurrentFrame.Value = parent;
        }
    }

    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    /// <summary>Gets the current dynamic-generation scope, or null outside generation apply.</summary>
    public static AgentPipelineScope? Current => CurrentFrame.Value?.Scope;

    /// <summary>Enters one exact dynamic-generation registration scope.</summary>
    /// <param name="scope">The generation scope inherited by registration helpers.</param>
    /// <returns>A LIFO token that restores the preceding ambient scope.</returns>
    public static IDisposable Enter(AgentPipelineScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var parent = CurrentFrame.Value;
        var frame = new Frame(scope, parent);
        CurrentFrame.Value = frame;
        return new Restore(frame, parent);
    }

    /// <summary>
    /// Resolves an optional helper argument against the active generation.
    /// Outside generation apply a null argument retains its ordinary global meaning.
    /// </summary>
    /// <param name="scope">An explicit visibility scope, or null.</param>
    /// <returns>The explicit scope, active generation scope, or null.</returns>
    public static AgentPipelineScope? Resolve(AgentPipelineScope? scope)
        => Resolve(boundAuthority: null, scope);

    /// <summary>
    /// Resolves an optional helper scope against a context-bound generation and
    /// the active apply frame. Explicit scopes must match both exact authorities;
    /// a helper cannot redirect a generation contribution into a foreign layer.
    /// </summary>
    /// <param name="boundAuthority">
    /// The authority carried by the calling Cordis context boundary, when any.
    /// </param>
    /// <param name="scope">An explicit visibility scope, or null.</param>
    /// <returns>The exact bound, active, explicit, or global scope.</returns>
    public static AgentPipelineScope? Resolve(
        object? boundAuthority,
        AgentPipelineScope? scope)
    {
        var bound = boundAuthority as AgentPipelineScope;
        if (boundAuthority is not null && bound is null)
        {
            throw new InvalidOperationException(
                "the context registration authority is not an agent pipeline scope");
        }

        var active = Current;
        if (bound is not null && active is not null && !ReferenceEquals(bound, active))
        {
            throw new InvalidOperationException(
                "the active and context-bound agent pipeline scopes do not match");
        }

        var expected = bound ?? active;
        if (expected is not null && scope is not null && !ReferenceEquals(expected, scope))
        {
            throw new InvalidOperationException(
                "a preset generation cannot register into a foreign agent pipeline scope");
        }

        return scope ?? expected;
    }

    /// <summary>
    /// Resolves a scope-owning registration helper while allowing layers nested
    /// inside the same generation. A bounded context may register into the exact
    /// bound generation or into a descendant agent layer created by that
    /// generation (matching the descendant tolerance of the bound tool registry),
    /// but never into a foreign generation or the process root.
    /// </summary>
    /// <param name="boundAuthority">
    /// The authority carried by the calling Cordis context boundary, when any.
    /// </param>
    /// <param name="scope">An explicit visibility scope, or null.</param>
    /// <returns>The explicit scope, active generation scope, or null.</returns>
    public static AgentPipelineScope? ResolveWithin(
        object? boundAuthority,
        AgentPipelineScope? scope)
    {
        var bound = boundAuthority as AgentPipelineScope;
        if (boundAuthority is not null && bound is null)
        {
            throw new InvalidOperationException(
                "the context registration authority is not an agent pipeline scope");
        }

        var active = Current;
        if (bound is not null && active is not null && !ReferenceEquals(bound, active))
        {
            throw new InvalidOperationException(
                "the active and context-bound agent pipeline scopes do not match");
        }

        var expected = bound ?? active;
        if (expected is null)
        {
            return scope;
        }

        if (scope is null)
        {
            return expected;
        }

        if (!IsWithin(scope, expected))
        {
            throw new InvalidOperationException(
                "a preset generation cannot register into a foreign agent pipeline scope");
        }

        return scope;
    }

    private static bool IsWithin(AgentPipelineScope candidate, AgentPipelineScope expected)
    {
        for (var current = candidate; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, expected))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Rejects a direct registry call that would turn an active generation into
    /// a process-global registration. Scope-owning helpers must call
    /// <see cref="Resolve"/> before entering the direct registry.
    /// </summary>
    /// <param name="scope">The direct registry scope argument.</param>
    public static void RejectImplicitGlobal(AgentPipelineScope? scope)
    {
        var active = Current;
        if (active is not null && !ReferenceEquals(scope, active))
        {
            throw new InvalidOperationException(
                scope is null
                    ? "a preset generation cannot register a process-global agent pipeline capability"
                    : "a preset generation cannot register into a foreign agent pipeline scope");
        }
    }
}
