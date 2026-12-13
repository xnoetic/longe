namespace Cordis;

/// <summary>
/// Restricts a forked context to effect-owned contributions. A bounded context
/// may read root services and mount child plugins, but it cannot publish or
/// replace root services. Event subscriptions require an exact, process-local
/// authority entered through <see cref="Context.EnterRegistrationAuthority"/>.
/// </summary>
internal sealed class ContextRegistrationBoundary
{
    private sealed class Frame(ContextRegistrationBoundary boundary, Frame? parent)
    {
        public ContextRegistrationBoundary Boundary { get; } = boundary;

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
                    "context registration authorities must be disposed in LIFO order");
            }

            CurrentFrame.Value = parent;
        }
    }

    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    /// <summary>Creates a boundary owned by one exact process-local authority.</summary>
    /// <param name="authority">
    /// The reference-identity token required for allowed event registrations.
    /// </param>
    private readonly Func<Context, Type, object, object>? _bindService;

    internal ContextRegistrationBoundary(
        object authority,
        Func<Context, Type, object, object>? bindService = null)
    {
        Authority = authority ?? throw new ArgumentNullException(nameof(authority));
        _bindService = bindService;
    }

    /// <summary>Gets the exact authority bound to this context subtree.</summary>
    internal object Authority { get; }

    internal object BindService(Context context, Type key, object service)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(service);
        return _bindService?.Invoke(context, key, service) ?? service;
    }

    internal IDisposable Enter(object authority)
    {
        if (!ReferenceEquals(authority, Authority))
        {
            throw new InvalidOperationException(
                "registration authority does not match the bounded context");
        }

        var parent = CurrentFrame.Value;
        var frame = new Frame(this, parent);
        CurrentFrame.Value = frame;
        return new Restore(frame, parent);
    }

    internal void DemandEventRegistration()
    {
        if (!ReferenceEquals(CurrentFrame.Value?.Boundary, this))
        {
            throw new InvalidOperationException(
                "a bounded context cannot register a raw process-global event listener");
        }
    }

    internal void RejectServiceMutation()
        => throw new InvalidOperationException(
            "a bounded context cannot publish, replace, or remove a root service");

    internal void RejectRootAccess()
        => throw new InvalidOperationException(
            "a bounded context cannot escape to the process root");
}
