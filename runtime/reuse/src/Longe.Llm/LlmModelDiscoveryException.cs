namespace Longe.Llm;

/// <summary>Stable failure codes emitted by <see cref="ILlmModelDiscovery"/>.</summary>
public static class LlmModelDiscoveryErrorCodes
{
    /// <summary>The request does not identify a usable configured route or draft.</summary>
    public const string InvalidRequest = "LLM_DISCOVERY_INVALID_REQUEST";

    /// <summary>The requested provider protocol has no supported listing contract.</summary>
    public const string UnsupportedProtocol = "LLM_DISCOVERY_UNSUPPORTED_PROTOCOL";

    /// <summary>The endpoint returned a successful JSON value with no supported listing shape.</summary>
    public const string UnsupportedResponse = "LLM_DISCOVERY_UNSUPPORTED_RESPONSE";

    /// <summary>The provider returned a non-success HTTP response.</summary>
    public const string Http = "LLM_DISCOVERY_HTTP";

    /// <summary>The HTTP exchange failed before a response could be interpreted.</summary>
    public const string Transport = "LLM_DISCOVERY_TRANSPORT";

    /// <summary>The response was not valid JSON.</summary>
    public const string Json = "LLM_DISCOVERY_JSON";

    /// <summary>The caller canceled discovery.</summary>
    public const string Aborted = "LLM_DISCOVERY_ABORTED";

    /// <summary>The response exceeded the configured byte ceiling.</summary>
    public const string Oversize = "LLM_DISCOVERY_OVERSIZE";

    /// <summary>The configured route credential is missing or unusable.</summary>
    public const string Credential = "LLM_DISCOVERY_CREDENTIAL";
}

/// <summary>Stable, secret-free model discovery failure.</summary>
public sealed class LlmModelDiscoveryException : Exception
{
    /// <summary>Creates a model discovery failure.</summary>
    /// <param name="message">Secret-free diagnostic text that never embeds response bodies.</param>
    /// <param name="code">Stable machine-readable failure code.</param>
    /// <param name="statusCode">Provider HTTP status when available.</param>
    /// <param name="inner">Underlying transport or parser failure.</param>
    public LlmModelDiscoveryException(
        string message,
        string code,
        int? statusCode = null,
        Exception? inner = null)
        : base(ValidateMessage(message), inner)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("Discovery failure code cannot be blank.", nameof(code));
        }

        if (statusCode is not null && statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode));
        }

        Code = code;
        StatusCode = statusCode;
    }

    /// <summary>Gets the stable machine-readable code.</summary>
    public string Code { get; }

    /// <summary>Gets the provider HTTP status when available.</summary>
    public int? StatusCode { get; }

    private static string ValidateMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("Discovery failure message cannot be blank.", nameof(message));
        }

        return message;
    }
}
