using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// Opaque process-local revision token for one exact tool publication in a registry layer.
/// </summary>
public sealed class ToolRegistrationRevision : IEquatable<ToolRegistrationRevision>
{
    /// <summary>Creates a registration revision token.</summary>
    public ToolRegistrationRevision(
        string name,
        Guid tokenId,
        ToolImplementationIdentity? identity = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        TokenId = tokenId;
        Identity = identity;
    }

    /// <summary>Registered tool name.</summary>
    public string Name { get; }

    /// <summary>Process-unique revision token id.</summary>
    public Guid TokenId { get; }

    /// <summary>Detached implementation identity, if present.</summary>
    public ToolImplementationIdentity? Identity { get; }

    /// <inheritdoc />
    public bool Equals(ToolRegistrationRevision? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Name, other.Name, StringComparison.Ordinal)
            && TokenId.Equals(other.TokenId);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => Equals(obj as ToolRegistrationRevision);

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Name), TokenId);

    /// <inheritdoc />
    public override string ToString()
        => $"{Name}@{TokenId:N}";
}

/// <summary>
/// One tool publication item submitted as part of a transactional batch.
/// </summary>
public sealed class ToolPublicationEntry
{
    /// <summary>Creates a publication entry.</summary>
    public ToolPublicationEntry(
        AIFunction function,
        ToolRegistrationOptions? options = null,
        ToolImplementationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentException.ThrowIfNullOrEmpty(function.Name);
        Function = function;
        Options = options ?? new ToolRegistrationOptions();
        Identity = identity;
    }

    /// <summary>Tool function.</summary>
    public AIFunction Function { get; }

    /// <summary>Execution options.</summary>
    public ToolRegistrationOptions Options { get; }

    /// <summary>Optional detached runtime generation identity.</summary>
    public ToolImplementationIdentity? Identity { get; }
}

/// <summary>
/// Options for transactional tool batch publication.
/// </summary>
public sealed record ToolPublicationOptions
{
    /// <summary>
    /// Exact active revision that this publication atomically replaces. The authorized unit is
    /// this one exact tool: the batch must republish the same name, and any other batch entry
    /// may only introduce a name that is free in the target layer. Publication fails if the
    /// active revision in the target layer does not match, or if the batch would overwrite any
    /// name outside this single authorized replacement.
    /// </summary>
    public ToolRegistrationRevision? ReplacesRevision { get; init; }

    /// <summary>
    /// Whole-batch replacement membership: every exact active revision of a previously committed
    /// publication that this publication atomically replaces. All listed revisions must still be
    /// exactly active or the whole publication is rejected; batch entries may only overwrite names
    /// covered by this membership (all other conflicting names reject the batch); member names that
    /// the new batch drops are withdrawn in the same atomic promotion. Mutually exclusive with
    /// <see cref="ReplacesRevision"/>.
    /// </summary>
    public IReadOnlyList<ToolRegistrationRevision>? ReplacesBatch { get; init; }

    /// <summary>
    /// 本批发布的注册方 Cordis fiber 身份（<c>context.FiberId</c>），由
    /// <c>context.RegisterToolBatch</c> / <c>context.PrepareToolBatch</c> 写入。
    /// 批次级注册方身份优先于单条目 <see cref="ToolPublicationEntry.Options"/> 声明的
    /// <see cref="ToolRegistrationOptions.RegistrantFiberId"/>。只用于进程内
    /// 工具归属查询，不写入持久事件。
    /// </summary>
    public string? RegistrantFiberId { get; init; }
}

/// <summary>
/// Detached read-only snapshot of one effective tool registration: which exact
/// registrant contributed the resolved tool and in which visibility layer.
/// </summary>
/// <param name="Name">Ordinal tool name.</param>
/// <param name="RegistrantFiberId">
/// Cordis fiber identity of the registration owner（<c>context.FiberId</c>）; <see langword="null"/>
/// when registration-time fiber identity was unavailable (such as root context or direct call).
/// </param>
/// <param name="Scope">Owning visibility layer scope; null for the process-global layer.</param>
/// <param name="Revision">Exact active registration revision token.</param>
/// <param name="Identity">Detached implementation identity, when present.</param>
public sealed record ToolRegistrationDescriptor(
    string Name,
    string? RegistrantFiberId,
    AgentPipelineScope? Scope,
    ToolRegistrationRevision Revision,
    ToolImplementationIdentity? Identity);

/// <summary>Lifecycle state of a transactional tool batch publication handle.</summary>
public enum ToolBatchPublicationState
{
    /// <summary>Prepared but not yet committed or disposed.</summary>
    Prepared,

    /// <summary>Successfully published to the target registry layer.</summary>
    Committed,

    /// <summary>Terminal: rolled back before commit, or the committed publication was withdrawn.</summary>
    Disposed,

    /// <summary>Terminal: commit failed validation; nothing was published and the handle can never publish.</summary>
    Faulted,
}

/// <summary>
/// Uncommitted handle returned from <see cref="IToolRegistry.PrepareBatch"/>.
/// Calling <see cref="Commit"/> publishes all prepared entries atomically; disposal and commit
/// contend inside the registry's single publication lock, so a handle that disposed before commit
/// can never publish afterwards and a handle that committed can never be disposed into a partial
/// withdrawal. Both transitions are terminal per direction: a second commit throws, a second
/// dispose is a no-op.
/// </summary>
public interface IToolBatchPublicationHandle : IDisposable
{
    /// <summary>Revision tokens assigned to the prepared entries.</summary>
    IReadOnlyList<ToolRegistrationRevision> Revisions { get; }

    /// <summary>Current lifecycle state of this publication.</summary>
    ToolBatchPublicationState State { get; }

    /// <summary>Atomically publishes all prepared entries to the target registry layer.</summary>
    /// <exception cref="InvalidOperationException">
    /// The handle already reached a terminal state (committed, disposed, or faulted), or the
    /// publication failed authorization; on authorization failure nothing is published.
    /// </exception>
    void Commit();
}

/// <summary>
/// Resolved tool registration and its bound revision.
/// </summary>
public sealed class ResolvedToolRegistration
{
    /// <summary>Creates a resolved registration snapshot.</summary>
    public ResolvedToolRegistration(
        AIFunction function,
        ToolRegistrationOptions options,
        ToolRegistrationRevision revision,
        ToolImplementationIdentity? identity)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(revision);
        Function = function;
        Options = options;
        Revision = revision;
        Identity = identity;
    }

    /// <summary>The invocable tool function.</summary>
    public AIFunction Function { get; }

    /// <summary>Execution metadata not exposed to the model.</summary>
    public ToolRegistrationOptions Options { get; }

    /// <summary>Exact catalog revision token.</summary>
    public ToolRegistrationRevision Revision { get; }

    /// <summary>Detached implementation identity, if present.</summary>
    public ToolImplementationIdentity? Identity { get; }
}

/// <summary>
/// Step-scoped lease over visible tool declarations.
/// </summary>
public interface IToolCatalogLease : IDisposable
{
    /// <summary>Detached declarations visible from this scope.</summary>
    IReadOnlyList<ToolSchemaSnapshot> Declarations { get; }

    /// <summary>Viewing pipeline scope.</summary>
    AgentPipelineScope? Scope { get; }

    /// <summary>Process-local owner captured when the lease was acquired.</summary>
    AgentOwnerToken? Owner { get; }

    /// <summary>Map of tool name to active revision token at acquisition time.</summary>
    IReadOnlyDictionary<string, ToolRegistrationRevision> Revisions { get; }

    /// <summary>Whether this lease has been disposed.</summary>
    bool IsDisposed { get; }

    /// <summary>
    /// Seals an immutable catalog view for model invocation.
    /// Selected tools must exist in <see cref="Declarations"/> with identical fingerprints.
    /// </summary>
    /// <param name="selection">
    /// Optional filtered or reordered subset. When <see langword="null"/>, all declarations are included.
    /// </param>
    /// <param name="invocationContext">
    /// Optional exact request context；when supplied the view rejects every foreign or revoked call。
    /// </param>
    /// <returns>An immutable sealed catalog view bound to this lease.</returns>
    ISealedToolCatalogView SealView(
        IReadOnlyList<ToolSchemaSnapshot>? selection = null,
        ToolInvocationContext? invocationContext = null);
}

/// <summary>
/// Atomic use lease over one validated call and its exact registration snapshot。The
/// registration is valid only until this lease is disposed。
/// </summary>
public interface IToolCatalogCallLease : IDisposable
{
    /// <summary>Exact selected registration, or null when the name is outside the sealed view。</summary>
    ResolvedToolRegistration? Registration { get; }
}

/// <summary>
/// Immutable sealed tool view bound to an acquired catalog lease.
/// </summary>
public interface ISealedToolCatalogView
{
    /// <summary>The sealed model-visible tool list.</summary>
    IReadOnlyList<ToolSchemaSnapshot> Tools { get; }

    /// <summary>Pipeline scope of the parent lease.</summary>
    AgentPipelineScope? Scope { get; }

    /// <summary>Owner token of the parent lease.</summary>
    AgentOwnerToken? Owner { get; }

    /// <summary>Underlying catalog lease.</summary>
    IToolCatalogLease Lease { get; }

    /// <summary>Checks whether a tool is included in this sealed view.</summary>
    bool Contains(string toolName);

    /// <summary>
    /// Atomically validates request authority and acquires the selected registration for one call。
    /// Revocation or lease disposal either wins before this method or waits for the returned use lease。
    /// </summary>
    /// <param name="call">Pending model call。</param>
    /// <returns>An exact registration use lease。</returns>
    IToolCatalogCallLease AcquireCall(ToolCall call);

}
