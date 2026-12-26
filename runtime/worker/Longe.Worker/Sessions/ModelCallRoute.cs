using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Sessions;

// R-7, R-8, S-9, S-13. Where one model call really goes. Kept apart from CoreModelRequest, which never carries credentials.

/// <summary>
/// Destination of a single model call: endpoint, upstream model name and the credential, if the source has one.
/// <see cref="ToString"/> omits endpoint and credential so the route can never leak through logs or messages.
/// </summary>
public sealed class ModelCallRoute(Uri endpoint, string modelName, string? credential = null)
{
    public Uri Endpoint { get; } = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
    public string ModelName { get; } = modelName ?? throw new ArgumentNullException(nameof(modelName));
    internal string? Credential { get; } = string.IsNullOrWhiteSpace(credential) ? null : credential.Trim();
    public bool HasCredential => Credential is not null;
    // A second HTTP transmission is another permission boundary, even for the same model.
    internal Func<CancellationToken, Task<bool>>? AllowRetry { get; init; }

    public override string ToString() => $"ModelCallRoute({ModelName})";
}

/// <summary>
/// Sends a model request to an explicit route. Used for every tenant source and every employee key; the deployment-wide
/// endpoint behind <see cref="ICoreModelClient"/> is never a substitute for a route.
/// </summary>
public interface IRoutedModelClient
{
    Task<CoreModelResponse> CompleteRoutedAsync(
        CoreModelRequest request,
        ModelCallRoute route,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default);
}

/// <summary>Deployment-level model settings (never tenant data).</summary>
public sealed class WorkerModelOptions
{
    /// <summary>Endpoint for tenants that have configured no model source of their own.</summary>
    public Uri? GlobalEndpoint { get; set; }

    /// <summary>
    /// R-7: What the deployment vouches for about <see cref="GlobalEndpoint"/>. Built-in aliases never exceed it. Unless
    /// stated otherwise the endpoint counts as external, so only Public content reaches it.
    /// </summary>
    public EgressTrustLevel GlobalTrustLevel { get; set; } = EgressTrustLevel.ExternalByok;

    /// <summary>S-13, R-12: Provider template name to endpoint. An employee key is only ever sent to a listed template.</summary>
    public Dictionary<string, Uri> ByokTemplates { get; } = new(StringComparer.OrdinalIgnoreCase);
}
