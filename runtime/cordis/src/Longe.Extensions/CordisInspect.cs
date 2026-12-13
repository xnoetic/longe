using Cordis;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>Stable machine-routable Cordis inspect failure codes (upstream <c>InspectErrorCode</c>).</summary>
public static class InspectErrorCodes
{
    /// <summary>Exception.Data key used by internal/direct APIs to preserve structured inspect codes.</summary>
    internal const string DataKey = "longe.inspect.code";

    /// <summary>No provider with the requested id is registered on the platform.</summary>
    public const string ProviderNotFound = "INSPECT_PROVIDER_NOT_FOUND";

    /// <summary>The provider declares no method with the requested name.</summary>
    public const string MethodNotFound = "INSPECT_METHOD_NOT_FOUND";

    /// <summary>The query names a target (entry, service, or event) that does not exist.</summary>
    public const string TargetNotFound = "INSPECT_TARGET_NOT_FOUND";

    /// <summary>The input violates the method's input schema.</summary>
    public const string InvalidInput = "INSPECT_INVALID_INPUT";

    /// <summary>The provider returned a non-JSON value or a value outside its output schema.</summary>
    public const string InvalidOutput = "INSPECT_INVALID_OUTPUT";

    /// <summary>No Harness page is connected, or the registry was disposed while waiting.</summary>
    public const string ClientUnavailable = "INSPECT_CLIENT_UNAVAILABLE";

    /// <summary>No valid Client response arrived within the query timeout.</summary>
    public const string Timeout = "INSPECT_TIMEOUT";

    /// <summary>A Host provider failed without its own structured error code.</summary>
    public const string Failed = "INSPECT_FAILED";

    internal static T Stamp<T>(T exception, string code)
        where T : Exception
    {
        exception.Data[DataKey] = code;
        return exception;
    }
}

/// <summary>Typed Cordis inspect failure carrying an <see cref="InspectErrorCodes"/> code (upstream <c>InspectError</c>).</summary>
public sealed class InspectException(string code, string message, Exception? inner = null)
    : HarnessException(code, message, inner)
{
    /// <inheritdoc />
    public override string ErrorName => "InspectError";
}

/// <summary>Stable machine-routable dynamic Cordis tool failure codes.</summary>
public static class DynamicCordisErrorCodes
{
    /// <summary>The target dynamic plugin does not exist or is not owned by the calling Session.</summary>
    public const string PluginNotFound = "CORDIS_PLUGIN_NOT_FOUND";

    /// <summary>The target immutable package does not exist on the plugin.</summary>
    public const string PackageNotFound = "CORDIS_PACKAGE_NOT_FOUND";

    /// <summary>The run/update mode does not match the plugin's current version state.</summary>
    public const string InvalidMode = "CORDIS_INVALID_MODE";

    /// <summary>Another activation or approval request is already in flight for the plugin.</summary>
    public const string TransitionInFlight = "CORDIS_TRANSITION_IN_FLIGHT";

    /// <summary>Compiling or defining the dynamic package failed.</summary>
    public const string DefineFailed = "CORDIS_DEFINE_FAILED";

    /// <summary>Activating, stopping, or removing the dynamic plugin failed.</summary>
    public const string OperationFailed = "CORDIS_OPERATION_FAILED";
}

/// <summary>Typed failure for dynamic Cordis management tools (<c>cordis_define</c>/<c>cordis_run</c>/<c>cordis_stop</c>/<c>cordis_undefine</c>/<c>cordis_inspect_self</c>).</summary>
public sealed class DynamicCordisException(string code, string message, Exception? inner = null)
    : HarnessException(code, message, inner)
{
    /// <inheritdoc />
    public override string ErrorName => "DynamicCordisError";
}

/// <summary>不携带 Exception、plugin 或 scope 引用的 fiber failure 摘要。</summary>
/// <param name="ExceptionTypeName">异常类型全名。</param>
/// <param name="Message">捕获时的诊断消息。</param>
public sealed record CordisFiberFailure(string ExceptionTypeName, string Message);

/// <summary>供工具与 Web consumer 使用的 detached immutable fiber 快照。</summary>
/// <param name="FiberId">root-unique fiber identity。</param>
/// <param name="PluginTypeName">插件类型名字符串。</param>
/// <param name="Inject">声明的服务依赖类型名。</param>
/// <param name="Missing">当前缺失的服务依赖类型名。</param>
/// <param name="Bucket">registry authority bucket。</param>
/// <param name="DesiredGeneration">最新请求 generation。</param>
/// <param name="CurrentGeneration">最新稳定 generation。</param>
/// <param name="Phase">authoritative lifecycle phase。</param>
/// <param name="Failure">可选 detached failure 摘要。</param>
public sealed record CordisFiberSnapshot(
    string FiberId,
    string PluginTypeName,
    IReadOnlyList<string> Inject,
    IReadOnlyList<string> Missing,
    FiberBucket Bucket,
    long DesiredGeneration,
    long CurrentGeneration,
    FiberPhase Phase,
    CordisFiberFailure? Failure);

/// <summary>
/// 只读 Inspect：经 Registry 的原子 runtime snapshot 观察实时 Cordis runtime，
/// 不返回 Exception、plugin、Type 或 scope ownership authority。
/// </summary>
public sealed class CordisInspect
{
    private readonly Cordis.Context _context;

    /// <summary>创建 inspector。</summary>
    /// <param name="context">root context。</param>
    public CordisInspect(Cordis.Context context)
    {
        _context = context;
    }

    /// <summary>列出当前 Registry 的 detached immutable fiber 快照。</summary>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>与一个原子 registry generation 对应的状态列表。</returns>
    public ValueTask<IReadOnlyList<CordisFiberSnapshot>> ListFibersAsync(
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var fibers = _context.Registry.SnapshotRuntime().Fibers
            .Select(fiber => new CordisFiberSnapshot(
                fiber.FiberId,
                fiber.PluginTypeName,
                Array.AsReadOnly(fiber.Inject.Select(TypeName).ToArray()),
                Array.AsReadOnly(fiber.Missing.Select(TypeName).ToArray()),
                fiber.Bucket,
                fiber.DesiredGeneration,
                fiber.CurrentGeneration,
                fiber.Phase,
                fiber.Failure is null
                    ? null
                    : new CordisFiberFailure(
                        fiber.Failure.ExceptionTypeName,
                        fiber.Failure.Message)))
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<CordisFiberSnapshot>>(
            Array.AsReadOnly(fibers));

        static string TypeName(Type type) => type.FullName ?? type.Name;
    }
}
