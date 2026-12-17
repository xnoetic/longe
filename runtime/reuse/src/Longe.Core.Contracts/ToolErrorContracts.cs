using System.Reflection;
using System.Runtime.CompilerServices;

namespace Longe.Core;

/// <summary>
/// Structured error identity carried by a domain or tool failure so <c>ToolRegistry</c>
/// records a stable <c>{ name, code }</c> pair on <c>tool/result</c> (upstream <c>HarnessError</c>).
/// </summary>
public interface IToolStructuredFailure
{
    /// <summary>Stable error class name recorded as <c>error.name</c> (for example <c>FsError</c> or <c>ToolArgsError</c>).</summary>
    string ErrorName { get; }

    /// <summary>Stable machine-routable error code recorded as <c>error.code</c>.</summary>
    string ErrorCode { get; }
}

/// <summary>
/// Base exception for coded harness domain and tool failures (upstream <c>HarnessError</c>).
/// Subclasses supply a stable <see cref="ErrorName"/> and <see cref="Code"/> so <c>tool/result</c>
/// carries structured <c>{ name, code }</c> metadata without parsing messages.
/// </summary>
public abstract class HarnessException : Exception, IToolStructuredFailure
{
    /// <summary>Creates a coded harness failure.</summary>
    /// <param name="code">Non-empty stable machine-routable error code.</param>
    /// <param name="message">Human- and model-readable failure message.</param>
    /// <param name="inner">Optional underlying cause.</param>
    protected HarnessException(string code, string message, Exception? inner = null)
        : this(code, message, inner, allowEmptyCode: false)
    {
    }

    /// <summary>供传输协议明确区分空字符串与缺失错误码的领域异常使用。空码不生成工具错误元数据。</summary>
    protected HarnessException(string code, string message, Exception? inner, bool allowEmptyCode)
        : base(message, inner)
    {
        if (allowEmptyCode)
            ArgumentNullException.ThrowIfNull(code);
        else
            ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>Gets the stable machine-routable error code.</summary>
    public string Code { get; }

    /// <summary>Gets the canonical error identity name written to <c>tool/result.error.name</c>.</summary>
    public virtual string ErrorName => GetType().Name;

    /// <inheritdoc />
    string IToolStructuredFailure.ErrorCode => Code;
}

/// <summary>
/// Parameter validation failure for model tool calls (upstream <c>ToolArgsError</c>).
/// Always settles as <see cref="ToolFailureCodes.InvalidArguments"/> with <c>error.name = "ToolArgsError"</c>
/// and a model-visible message prefixed by <see cref="MessagePrefix"/>.
/// </summary>
public sealed class ToolArgsException : HarnessException
{
    /// <summary>Canonical durable error name for invalid tool arguments.</summary>
    public const string ErrorNameValue = "ToolArgsError";

    /// <summary>Canonical prefix on every <see cref="ToolFailureCodes.InvalidArguments"/> message.</summary>
    public const string MessagePrefix = "invalid arguments: ";

    /// <summary>Creates an argument validation failure with a normalized message prefix.</summary>
    /// <param name="message">Validation diagnostic (prefixed with <see cref="MessagePrefix"/> if not already).</param>
    /// <param name="inner">Optional underlying parse or conversion exception.</param>
    public ToolArgsException(string message, Exception? inner = null)
        : base(ToolFailureCodes.InvalidArguments, FormatMessage(message), inner)
    {
    }

    /// <summary>Creates an argument validation failure from one or more schema/constraint violations.</summary>
    /// <param name="violations">Non-empty violation list joined by <c>"; "</c>.</param>
    public ToolArgsException(IReadOnlyList<string> violations)
        : base(
            ToolFailureCodes.InvalidArguments,
            FormatMessage(string.Join("; ", violations ?? throw new ArgumentNullException(nameof(violations)))))
    {
        Violations = violations.ToArray();
    }

    /// <summary>Gets the individual violations when constructed from a violation list.</summary>
    public IReadOnlyList<string>? Violations { get; }

    /// <inheritdoc />
    public override string ErrorName => ErrorNameValue;

    /// <summary>Ensures <paramref name="message"/> begins with <see cref="MessagePrefix"/> exactly once.</summary>
    /// <param name="message">Raw or already-prefixed validation message.</param>
    /// <returns>Normalized message starting with <c>"invalid arguments: "</c>.</returns>
    public static string FormatMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.StartsWith(MessagePrefix, StringComparison.Ordinal)
            ? message
            : MessagePrefix + message;
    }
}

/// <summary>Stable codes for missing ambient/invocation tool execution context.</summary>
public static class ToolContextErrorCodes
{
    /// <summary>Required session, agent, turn, or service context is unavailable for this tool call.</summary>
    public const string Unavailable = "TOOL_CONTEXT_UNAVAILABLE";
}

/// <summary>
/// Raised when a tool is invoked without its required live session, agent, turn, or capability context
/// (upstream <c>ToolContextUnavailableError</c>).
/// </summary>
public sealed class ToolContextUnavailableException : HarnessException
{
    /// <summary>Canonical durable error name.</summary>
    public const string ErrorNameValue = "ToolContextUnavailableError";

    /// <summary>Creates a context-unavailable failure.</summary>
    /// <param name="message">Diagnostic describing the missing context.</param>
    /// <param name="inner">Optional underlying cause.</param>
    public ToolContextUnavailableException(string message, Exception? inner = null)
        : base(ToolContextErrorCodes.Unavailable, message, inner)
    {
    }

    /// <inheritdoc />
    public override string ErrorName => ErrorNameValue;
}

/// <summary>Stable durable codes for pre-execute approval failures (upstream <c>ApprovalError</c>).</summary>
public static class ApprovalErrorCodes
{
    /// <summary>Canonical durable error name for approval failures.</summary>
    public const string ErrorName = "ApprovalError";

    /// <summary>The user or policy explicitly rejected the approval request.</summary>
    public const string Rejected = "APPROVAL_REJECTED";

    /// <summary>The approval request was cancelled without caller abort.</summary>
    public const string Cancelled = "APPROVAL_CANCELLED";

    /// <summary>No approval service, live session/agent, or answerer was available.</summary>
    public const string Unavailable = "APPROVAL_UNAVAILABLE";
}

/// <summary>
/// Structural and cross-ALC extraction for <see cref="IToolStructuredFailure"/>.
/// </summary>
public static class ToolStructuredFailures
{
    private sealed record Accessor(PropertyInfo? NameProperty, PropertyInfo? CodeProperty);

    private static readonly ConditionalWeakTable<Type, Accessor> Accessors = new();

    /// <summary>Extracts durable <see cref="ToolFailureInfo"/> when <paramref name="exception"/> carries structured error metadata.</summary>
    public static bool TryGetFailureInfo(Exception? exception, out ToolFailureInfo? info)
    {
        var current = Unwrap(exception);
        if (current is null)
        {
            info = null;
            return false;
        }

        if (current is IToolStructuredFailure typed
            && !string.IsNullOrEmpty(typed.ErrorName)
            && !string.IsNullOrEmpty(typed.ErrorCode))
        {
            info = new ToolFailureInfo(typed.ErrorName, typed.ErrorCode);
            return true;
        }

        var accessor = Accessors.GetValue(current.GetType(), static type =>
        {
            var nameProp = type.GetProperty("ErrorName", BindingFlags.Public | BindingFlags.Instance);
            var codeProp = type.GetProperty("ErrorCode", BindingFlags.Public | BindingFlags.Instance)
                ?? (nameProp is not null ? type.GetProperty("Code", BindingFlags.Public | BindingFlags.Instance) : null);
            return new Accessor(
                nameProp?.PropertyType == typeof(string) ? nameProp : null,
                codeProp?.PropertyType == typeof(string) ? codeProp : null);
        });

        if (accessor.NameProperty?.GetValue(current) is string name && name.Length > 0
            && accessor.CodeProperty?.GetValue(current) is string code && code.Length > 0)
        {
            info = new ToolFailureInfo(name, code);
            return true;
        }

        info = null;
        return false;
    }

    /// <summary>Returns whether <paramref name="exception"/> declares <see cref="ToolFailureCodes.InvalidArguments"/>.</summary>
    public static bool IsArgumentFailure(Exception? exception)
        => TryGetFailureInfo(exception, out var info)
            && string.Equals(info!.Code, ToolFailureCodes.InvalidArguments, StringComparison.Ordinal);

    private static Exception? Unwrap(Exception? exception)
        => exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
}
