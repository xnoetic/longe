using Longe.Sandbox;

namespace Longe.Shell;

/// <summary>
/// The shell capability seam every runtime plugs (dsh <c>ShellExecutor</c>):
/// <see cref="Resolve"/>/request<see cref="Execute"/> split. Composition-owned;
/// consumers bind the registered instance per call. Tools must tolerate the
/// binding changing between calls.
/// </summary>
public interface IShellExecutor
{
    /// <summary>
    /// Fills request defaults (workdir, timeout, output budget) into a spec
    /// <see cref="Execute"/> consumes. Purely synchronous; raising
    /// <see cref="ShellException"/> for infrastructure problems belongs to
    /// <see cref="Execute"/>, never to <c>Resolve</c>.
    /// </summary>
    ShellExecSpec Resolve(ShellExecRequest request);

    /// <summary>
    /// The sandbox mode the executor applies by default, or
    /// <see langword="null"/> when it cannot confine (dsh <c>sandboxMode</c>;
    /// <c>undefined</c> = unconfined).
    /// </summary>
    SandboxPolicy? SandboxMode { get; }

    /// <summary>
    /// Starts the command from a <see cref="Resolve"/>d spec and returns the
    /// live process handle. <paramref name="cancellation"/> (the upstream
    /// request <c>signal</c>) is the caller's abort channel. A spawn that
    /// fails before any process exists yields a <see cref="ShellProcessStatus.Killed"/>
    /// handle whose stderr carries <c>spawn failed: …</c> and whose
    /// <see cref="IShellExecution.ResultAsync"/> throws the original
    /// <see cref="ShellException"/>; the deadline expiring before the spawn
    /// completes yields an already-settled timed-out handle.
    /// </summary>
    ValueTask<IShellExecution> Execute(ShellExecSpec spec, CancellationToken cancellation = default);
}
