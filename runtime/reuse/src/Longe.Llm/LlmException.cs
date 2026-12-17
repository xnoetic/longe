using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Longe.Core;

namespace Longe.Llm;

/// <summary>Stable provider-neutral failure codes emitted by LLM adapters.</summary>
public static class LlmErrorCodes
{
    private static readonly Regex StructuredContextOverflow = new(
        @"(?:^|[^a-z0-9])context[\s_-](?:length|window)[\s_-](?:exceed(?:ed|s)?|overflow(?:ed)?|limit[\s_-]exceeded)(?:$|[^a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MaximumContext = new(
        @"\b(?:maximum|max)(?:\s+(?:allowed|supported))?\s+context\s+(?:length|window)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TooLargeForContext = new(
        @"\b(?:request|prompt|input|messages?)\s+(?:is\s+|are\s+)?too\s+(?:large|long)\s+for\s+(?:(?:this|the)\s+)?(?:model(?:'s)?\s+)?context(?:\s+window)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TooLargeForModel = new(
        @"\b(?:input|prompt|request)\s+(?:is\s+)?too\s+(?:long|large)\s+for\s+(?:this|the)\s+model\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExceedsModelContext = new(
        @"\b(?:input|prompt|request|messages?)\b.{0,40}\b(?:exceed(?:s|ed)?|overflows?|is\s+larger\s+than)\b.{0,40}\b(?:the\s+)?(?:model(?:'s)?\s+)?context(?:\s+(?:length|window))?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex QuotaExceeded = new(
        @"\binsufficient[\s_-]+(?:quota|balance|credits?)\b|\b(?:quota|usage[\s_-]+limit)[\s_-]+(?:exceeded|exhausted|reached)\b|\bexceed(?:ed|s)?[\s_-]+(?:(?:your|the)[\s_-]+)?(?:current[\s_-]+)?quota\b|\b(?:balance|credits?)[\s_-]+(?:exhausted|depleted)\b|\bout[\s_-]+of[\s_-]+(?:credits?|budget)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The failure has not been classified by an adapter.</summary>
    public const string Unknown = "UNKNOWN";

    /// <summary>The caller canceled the request.</summary>
    public const string Aborted = "ABORTED";

    /// <summary>The request or stream exceeded its configured time budget.</summary>
    public const string Timeout = "TIMEOUT";

    /// <summary>The transport failed before a valid provider response was available.</summary>
    public const string Transport = "TRANSPORT";

    /// <summary>请求扩展准备、字段合并或 2xx acceptance 失败。</summary>
    public const string RequestExtension = "REQUEST_EXTENSION";

    /// <summary>The provider response was not valid for the requested protocol.</summary>
    public const string MalformedResponse = "MALFORMED_RESPONSE";

    /// <summary>提供方以拒答结束请求，默认不重试。</summary>
    public const string ContentRefused = "CONTENT_REFUSED";

    /// <summary>工具调用已完成，但参数不是合法的 JSON 对象。</summary>
    public const string InvalidToolArguments = "INVALID_TOOL_ARGUMENTS";

    /// <summary>The response stream ended before its terminal marker.</summary>
    public const string StreamClosed = "STREAM_CLOSED";

    /// <summary>The provider returned a successful response without content.</summary>
    public const string EmptyResponse = "EMPTY_RESPONSE";

    /// <summary>The provider rejected the supplied credentials.</summary>
    public const string Auth = "AUTH";

    /// <summary>The provider rate limit was reached.</summary>
    public const string RateLimit = "RATE_LIMIT";

    /// <summary>The request was rejected as invalid.</summary>
    public const string InvalidRequest = "INVALID_REQUEST";

    /// <summary>The provider context window was exceeded.</summary>
    public const string ContextWindowExceeded = "CONTEXT_WINDOW_EXCEEDED";

    /// <summary>
    /// The request requires durable image offload before it can be sent（dsh
    /// <c>IMAGE_OFFLOAD_REQUIRED</c>）：携带 <see cref="LlmException.OffloadImages"/>
    /// 需要的卸载数量，由 image/offload 监听器修复 surface 后零预算重试。
    /// </summary>
    public const string ImageOffloadRequired = "IMAGE_OFFLOAD_REQUIRED";

    /// <summary>The provider account quota or balance was exhausted.</summary>
    public const string Quota = "QUOTA";

    /// <summary>The provider returned a server-side failure.</summary>
    public const string Server = "SERVER";

    /// <summary>The caller requested a feature this adapter cannot represent.</summary>
    public const string Unsupported = "UNSUPPORTED";

    /// <summary>A durable replay envelope failed validation and cannot be trusted.</summary>
    public const string InvalidReplayState = "INVALID_REPLAY_STATE";

    /// <summary>A content shape has no representation in the requested wire protocol.</summary>
    public const string UnsupportedContent = "UNSUPPORTED_CONTENT";

    /// <summary>The requested reasoning effort is outside the protocol's supported set.</summary>
    public const string UnsupportedReasoningEffort = "UNSUPPORTED_REASONING_EFFORT";

    /// <summary>Recognizes provider detail that identifies model context overflow.</summary>
    /// <param name="detail">Provider error code, type, and message text.</param>
    /// <returns><see langword="true"/> only for explicit model context capacity failures.</returns>
    public static bool IsContextWindowExceeded(string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return StructuredContextOverflow.IsMatch(detail)
            || MaximumContext.IsMatch(detail)
            || TooLargeForContext.IsMatch(detail)
            || TooLargeForModel.IsMatch(detail)
            || ExceedsModelContext.IsMatch(detail);
    }

    /// <summary>Recognizes exhausted account quota without matching transient rate limits.</summary>
    /// <param name="detail">Provider error code, type, and message text.</param>
    /// <returns><see langword="true"/> only for terminal quota, balance, credit, or budget failures.</returns>
    public static bool IsQuotaExceeded(string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return QuotaExceeded.IsMatch(detail);
    }

    /// <summary>Builds the stable code for an otherwise-unclassified HTTP status.</summary>
    /// <param name="statusCode">The HTTP status code.</param>
    /// <returns>A code in the form <c>HTTP_nnn</c>.</returns>
    public static string Http(int statusCode)
    {
        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode));
        }

        return $"HTTP_{statusCode}";
    }
}

/// <summary>
/// Provider-neutral failure raised when one model request cannot complete.
/// The machine-readable <see cref="Code"/> is authoritative; message text is
/// intended only for diagnostics.
/// </summary>
public sealed class LlmException : Exception, IRemoteMarkedFailure
{
    /// <summary>Creates a provider failure with structured protocol facts.</summary>
    /// <param name="message">Human-readable diagnostic text.</param>
    /// <param name="code">Stable provider-neutral failure code.</param>
    /// <param name="statusCode">HTTP status returned by the provider, when available.</param>
    /// <param name="requestId">Provider request id, when available.</param>
    /// <param name="providerRetryAfterMs">Positive provider-requested delay in milliseconds.</param>
    /// <param name="offloadImages">Positive count of image occurrences that must be durably offloaded before retry.</param>
    /// <param name="inner">The underlying transport or parser exception.</param>
    public LlmException(
        string message,
        string code = LlmErrorCodes.Unknown,
        int? statusCode = null,
        string? requestId = null,
        double? providerRetryAfterMs = null,
        int? offloadImages = null,
        Exception? inner = null)
        : base(ValidateMessage(message), inner)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("LLM failure code cannot be blank.", nameof(code));
        }

        if (statusCode is not null && (statusCode < 100 || statusCode > 599))
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "HTTP status must be between 100 and 599.");
        }

        if (requestId is not null && string.IsNullOrWhiteSpace(requestId))
        {
            throw new ArgumentException("Provider request id cannot be blank.", nameof(requestId));
        }

        if (providerRetryAfterMs is not null
            && (!double.IsFinite(providerRetryAfterMs.Value)
                || providerRetryAfterMs.Value <= 0
                || providerRetryAfterMs.Value > TimeSpan.MaxValue.TotalMilliseconds))
        {
            throw new ArgumentOutOfRangeException(
                nameof(providerRetryAfterMs),
                "Retry-After must be a positive finite delay representable by TimeSpan.");
        }

        if (offloadImages is not null && offloadImages <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offloadImages),
                "An offload-required failure must name at least one image occurrence.");
        }

        Code = code;
        StatusCode = statusCode;
        RequestId = requestId;
        ProviderRetryAfterMs = providerRetryAfterMs;
        OffloadImages = offloadImages;
    }

    /// <summary>Gets the stable machine-readable failure code.</summary>
    public string Code { get; }

    /// <summary>Remote wire 码（#137）：域前缀 + kebab 化的稳定码。</summary>
    string IRemoteMarkedFailure.RemoteCode => $"llm/{RemoteFailures.Kebab(Code)}";

    /// <summary>
    /// 按码收窄的 Remote details：HTTP status、provider request id 与 Retry-After
    /// 延迟上 wire，远端才能按 provider 语义退避，而不是只拿到一条消息。
    /// </summary>
    JsonObject? IRemoteMarkedFailure.RemoteDetails
    {
        get
        {
            if (StatusCode is null && RequestId is null && ProviderRetryAfterMs is null && OffloadImages is null)
            {
                return null;
            }

            var details = new JsonObject();
            if (StatusCode is { } status) details["statusCode"] = status;
            if (RequestId is { } request) details["requestId"] = request;
            if (ProviderRetryAfterMs is { } retryAfter) details["retryAfterMs"] = retryAfter;
            if (OffloadImages is { } offloadImages) details["offloadImages"] = offloadImages;
            return details;
        }
    }

    /// <summary>Gets the HTTP status returned by the provider, when available.</summary>
    public int? StatusCode { get; }

    /// <summary>Gets the provider request id, when available.</summary>
    public string? RequestId { get; }

    /// <summary>Gets the validated provider-requested retry delay in milliseconds.</summary>
    public double? ProviderRetryAfterMs { get; }

    /// <summary>
    /// Gets the count of image occurrences that must be durably offloaded before this
    /// request can be resent. Only meaningful with
    /// <see cref="LlmErrorCodes.ImageOffloadRequired"/>.
    /// </summary>
    public int? OffloadImages { get; }

    /// <summary>Gets the provider-requested retry delay as a .NET duration.</summary>
    public TimeSpan? RetryAfter
        => ProviderRetryAfterMs is { } milliseconds
            ? TimeSpan.FromMilliseconds(milliseconds)
            : null;

    /// <summary>Gets whether the failure represents caller cancellation.</summary>
    public bool IsCallerCancellation => Code == LlmErrorCodes.Aborted;

    private static string ValidateMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("LLM failure message cannot be blank.", nameof(message));
        }

        return message;
    }
}
