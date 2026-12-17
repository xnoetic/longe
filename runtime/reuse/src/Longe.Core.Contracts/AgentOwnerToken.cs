using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

internal enum AgentOwnerTokenKind
{
    Agent,
    Host,
}

/// <summary>
/// Opaque, process-local authority for resources owned by one exact live Agent
/// publication or one explicitly created non-Agent host.
/// </summary>
[JsonConverter(typeof(AgentOwnerTokenJsonConverter))]
public sealed class AgentOwnerToken
{
    private sealed class Operation(AgentOwnerToken owner) : IDisposable
    {
        private AgentOwnerToken? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ExitOperation();
        }
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _retirementCancellation = new();
    private TaskCompletionSource _settled = CompletedSignal();
    private readonly AgentOwnerTokenKind _kind;
    private int _operations;
    private bool _active;
    private bool _publicationClaimed;
    private bool _retired;

    internal AgentOwnerToken(AgentOwnerTokenKind kind, bool active)
    {
        _kind = kind;
        _active = active;
    }

    /// <summary>Gets whether this capability still accepts new operations.</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    /// <summary>
    /// Admits one short resource operation, or fails when owner teardown has begun.
    /// Dispose the returned handle after the operation has either registered its
    /// resource or completed without one.
    /// </summary>
    /// <returns>A handle that releases the admission.</returns>
    public IDisposable EnterOperation()
    {
        lock (_gate)
        {
            if (!_active)
            {
                throw new ObjectDisposedException(
                    nameof(AgentOwnerToken),
                    "the runtime owner no longer accepts operations");
            }

            if (_operations++ == 0)
            {
                _settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        return new Operation(this);
    }

    /// <summary>Waits until every operation admitted before retirement has exited.</summary>
    /// <returns>A wait that completes at the admission boundary.</returns>
    public ValueTask WhenOperationsSettledAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_settled.Task);
        }
    }

    /// <summary>owner 开始 retirement 时取消，用于中止在途外部资源操作；取消只代表停止准入，不代表完整 disposal 已排空，也不构成授权证明。</summary>
    public CancellationToken RetirementCancellation => _retirementCancellation.Token;

    internal void Retire()
    {
        Task? cancellation = null;
        lock (_gate)
        {
            _active = false;
            if (!_retired)
            {
                _retired = true;
                cancellation = _retirementCancellation.CancelAsync();
            }
        }

        if (cancellation is not null)
        {
            _ = ObserveRetirementCancellationAsync(cancellation);
        }
    }

    internal void ActivateForAgentPublication()
    {
        lock (_gate)
        {
            if (_kind != AgentOwnerTokenKind.Agent)
            {
                throw new InvalidOperationException(
                    "an explicit host runtime owner cannot be published as an Agent");
            }

            if (_retired)
            {
                throw new InvalidOperationException(
                    "a retired runtime owner cannot be published");
            }

            if (_publicationClaimed)
            {
                throw new InvalidOperationException(
                    "the runtime owner is already bound to an Agent publication");
            }

            _publicationClaimed = true;
            _active = true;
        }
    }

    private static async Task ObserveRetirementCancellationAsync(Task cancellation)
    {
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Retirement cancellation 只是信号，不是 teardown failure authority。
        }
    }

    private void ExitOperation()
    {
        TaskCompletionSource? settled = null;
        lock (_gate)
        {
            if (--_operations == 0)
            {
                settled = _settled;
            }
        }

        settled?.TrySetResult();
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }
}

/// <summary>Controls the admission lifetime of one opaque runtime owner token.</summary>
public sealed class AgentOwnerLease : IAsyncDisposable
{
    private int _retired;

    private AgentOwnerLease(AgentOwnerTokenKind kind, bool active)
    {
        Token = new AgentOwnerToken(kind, active);
    }

    /// <summary>Gets this lease's exact process-local capability.</summary>
    public AgentOwnerToken Token { get; }

    /// <summary>
    /// Creates a prepared owner for one Agent publication. The token remains
    /// inactive until an Agent registry publishes the exact Agent instance.
    /// </summary>
    /// <returns>An independently retired owner lease.</returns>
    public static AgentOwnerLease CreateAgent() => new(AgentOwnerTokenKind.Agent, active: false);

    /// <summary>Creates a fresh owner for one explicit non-Agent host lifetime.</summary>
    /// <returns>An independently retired owner lease.</returns>
    public static AgentOwnerLease CreateHost() => new(AgentOwnerTokenKind.Host, active: true);

    /// <summary>Atomically prevents this owner from admitting new operations.</summary>
    public void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0)
        {
            Token.Retire();
        }
    }

    /// <summary>Retires the owner and waits for already admitted operations.</summary>
    public async ValueTask DisposeAsync()
    {
        Retire();
        await Token.WhenOperationsSettledAsync().ConfigureAwait(false);
    }
}

internal sealed class AgentOwnerTokenJsonConverter : JsonConverter<AgentOwnerToken>
{
    public override AgentOwnerToken? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
        => throw new NotSupportedException("runtime owner tokens cannot be deserialized");

    public override void Write(
        Utf8JsonWriter writer,
        AgentOwnerToken value,
        JsonSerializerOptions options)
        => throw new NotSupportedException("runtime owner tokens cannot be serialized");
}
