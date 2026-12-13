namespace Cordis;

/// <summary>Stable identity categories carried by structured lifecycle failure metadata.</summary>
public enum LifecycleIdentityKind
{
    /// <summary>The process root or another runtime-wide authority.</summary>
    Runtime,

    /// <summary>The root startup attempt.</summary>
    Startup,

    /// <summary>One exact mounted plugin fiber.</summary>
    Fiber,

    /// <summary>One exact effect scope.</summary>
    Scope,

    /// <summary>One exact long-lived service instance.</summary>
    Service,

    /// <summary>One exact service registration.</summary>
    ServiceRegistration,

    /// <summary>A contained observer or projection.</summary>
    Observer,

    /// <summary>One composition update authority.</summary>
    Composition,

    /// <summary>一个 exact 动态包 owner。</summary>
    Package,

    /// <summary>一个 exact 编译产物。</summary>
    Artifact,
}

/// <summary>Lifecycle operations used for severity classification without parsing source labels.</summary>
public enum LifecycleOperationKind
{
    /// <summary>A contained observer or projection failed.</summary>
    Observer,

    /// <summary>Root startup failed.</summary>
    Startup,

    /// <summary>A plugin activation failed.</summary>
    Activation,

    /// <summary>A plugin restart failed.</summary>
    Restart,

    /// <summary>An exact lifecycle owner failed to dispose.</summary>
    Dispose,

    /// <summary>Cleanup integrity could not be established.</summary>
    Cleanup,

    /// <summary>A long-lived service failed to start.</summary>
    ServiceStart,

    /// <summary>A composition rollback failed.</summary>
    Rollback,

    /// <summary>A last-good hot-reload generation was restored.</summary>
    HotReload,

    /// <summary>退休 ALC 超过宽限期仍未回收，owner 必须 fenced。</summary>
    ArtifactRetention,
}

/// <summary>
/// Structured correlation attached as the optional third argument of
/// <see cref="LifecycleEvents.Error"/>. The source-label argument remains
/// unchanged for compatibility, while consumers can classify and deduplicate
/// by exact identity, captured generation, operation, and incident id.
/// </summary>
public sealed record LifecycleCorrelation
{
    /// <summary>Creates immutable metadata for one lifecycle incident observation.</summary>
    /// <param name="incidentId">Stable id shared by every path reporting the same incident.</param>
    /// <param name="identityKind">Kind of exact lifecycle owner.</param>
    /// <param name="identity">Stable exact owner identity.</param>
    /// <param name="generation">Generation captured when the operation was requested.</param>
    /// <param name="operation">Operation represented by this observation.</param>
    public LifecycleCorrelation(
        string incidentId,
        LifecycleIdentityKind identityKind,
        string identity,
        long generation,
        LifecycleOperationKind operation = LifecycleOperationKind.Observer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(incidentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        IncidentId = incidentId;
        IdentityKind = identityKind;
        Identity = identity;
        Generation = generation;
        Operation = operation;
    }

    /// <summary>Stable id shared by every path reporting the same incident.</summary>
    public string IncidentId { get; }

    /// <summary>Kind of exact lifecycle owner.</summary>
    public LifecycleIdentityKind IdentityKind { get; }

    /// <summary>Stable exact owner identity.</summary>
    public string Identity { get; }

    /// <summary>Generation captured when the operation was requested.</summary>
    public long Generation { get; }

    /// <summary>Operation represented by this observation.</summary>
    public LifecycleOperationKind Operation { get; init; }

    /// <summary>动态包 stable id；与 exact owner Identity 区分。</summary>
    public string? PackageId { get; init; }

    /// <summary>包操作捕获的 generation，不从当前可变 authority 反推。</summary>
    public long? PackageGeneration { get; init; }

    /// <summary>编译产物 detached 来源。</summary>
    public string? ArtifactId { get; init; }

    /// <summary>tracker 分配的 exact artifact generation。</summary>
    public long? ArtifactGeneration { get; init; }

    /// <summary>Returns the same incident correlation viewed through another operation path.</summary>
    /// <param name="operation">The reporting path's operation.</param>
    public LifecycleCorrelation WithOperation(LifecycleOperationKind operation)
        => operation == Operation
            ? this
            : this with { Operation = operation };
}

/// <summary>不递归派发事件的最终诊断出口；stderr/Trace 失败不得改变生命周期结果。</summary>
public static class LifecycleFallback
{
    // 只传播 bool 防重入标记，不携带 producer 的 ExecutionContext 或任何 live graph。
    private static readonly AsyncLocal<bool> s_writing = new();
    private static readonly System.Reflection.FieldInfo? s_message = typeof(Exception).GetField(
        "_message", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Threading.Channels.Channel<string> s_pending =
        System.Threading.Channels.Channel.CreateBounded<string>(new System.Threading.Channels.BoundedChannelOptions(64)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
    private static int s_started;

    /// <summary>只读取 BCL exception 的原始消息字段；绝不调用可重入/阻塞的虚拟格式化方法。</summary>
    public static void Write(string component, Exception failure)
    {
        if (s_writing.Value) return;
        s_writing.Value = true;
        try
        {
            Offer(component, Describe(failure));
        }
        catch { Offer(component, "Exception summary unavailable."); }
        finally { s_writing.Value = false; }
    }

    /// <summary>有界单 worker 投递 detached 文本；host writer 阻塞不阻塞生命周期或派生无界 tasks。</summary>
    public static void Write(string component, string failure)
    {
        if (s_writing.Value) return;
        Offer(component, failure);
    }

    /// <summary>返回有界 detached 原始消息；不调用 Exception 的虚拟 Message/ToString，也不缓存其 Type。</summary>
    public static string Describe(Exception failure)
    {
        try
        {
            // Task.Exception 外层是 AggregateException；只展开有界首个 leaf，不调用其虚拟 Message。
            for (var depth = 0; depth < 16 && failure is AggregateException aggregate
                && aggregate.InnerExceptions.Count > 0; depth++)
                failure = aggregate.InnerExceptions[0];
            return Bound(s_message?.GetValue(failure) as string ?? failure.GetType().FullName ?? "Exception");
        }
        catch { return "Exception summary unavailable."; }
    }

    private static void Offer(string component, string failure)
    {
        s_pending.Writer.TryWrite($"[cordis:fallback] {Bound(component)}: {Bound(failure)}");
        if (Interlocked.Exchange(ref s_started, 1) == 0)
        {
            using (ExecutionContext.SuppressFlow()) { _ = Task.Run(DrainAsync); }
        }
    }

    private static async Task DrainAsync()
    {
        await foreach (var text in s_pending.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            s_writing.Value = true;
            try
            {
                try { Console.Error.WriteLine(text); } catch { }
                try { System.Diagnostics.Trace.TraceError(text); } catch { }
            }
            finally { s_writing.Value = false; }
        }
    }

    private static string Bound(string value) => value.Length <= 4096 ? value : value[..4096];
}

/// <summary>
/// Well-known lifecycle event names, mirroring cordis' built-in events.
/// </summary>
public static class LifecycleEvents
{
    /// <summary>Emitted on the root context when <see cref="Context.StartAsync"/> is called.</summary>
    public const string Ready = "ready";

    /// <summary>Emitted on a context when its effect scope is disposed. Args: the disposed <see cref="Context"/>.</summary>
    public const string Dispose = "dispose";

    /// <summary>
    /// Emitted when a context forks. Args: the new child <see cref="Context"/>.
    /// Emission is contained (<see cref="EventService.EmitContained"/>): it does not block
    /// <see cref="Context.Fork"/>, and listener failures are routed to <see cref="Error"/>
    /// when listened, or traced, rather than propagating to the forking caller.
    /// </summary>
    public const string Fork = "fork";

    /// <summary>Emitted when a service is registered. Args: the service key <see cref="Type"/>.</summary>
    public const string Service = "service";

    /// <summary>Emitted when a service's startup callback completes successfully.
    /// Args: the concrete service type full name (string).</summary>
    public const string ServiceStarted = "service/started";

    /// <summary>
    /// Error sink used by explicit contained notifications and framework components.
    /// Ordinary dispatch never routes listener failures here implicitly.
    /// Args: <see cref="Exception"/>, source label (string), and optional
    /// <see cref="LifecycleCorrelation"/> metadata.
    /// </summary>
    public const string Error = "internal/error";
}
