namespace Longe.Worker.Auth;

// D-88, R-8 §2, S-2, A-2.
// Real-time single-use enterprise token exchange contract.
// Worker NEVER caches long-lived user login tokens and NEVER substitutes a service account.

public enum TokenExchangePurpose
{
    Interactive = 0,
    Routine = 1
}

public sealed record TokenExchangeRequest(
    string TenantId,
    string AccountId,
    long AuthGeneration,
    string TargetTool,
    TokenExchangePurpose Purpose,
    string? RoutineId = null);

public sealed record TokenExchangeResult(
    bool Succeeded,
    string? SingleUseToken = null,
    DateTimeOffset? ExpiresAtUtc = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool ReauthRequired = false)
{
    public static TokenExchangeResult Ok(string singleUseToken, DateTimeOffset expiresAtUtc) =>
        new(true, singleUseToken, expiresAtUtc);

    public static TokenExchangeResult Reauth(string? detail = null) =>
        new(
            Succeeded: false,
            SingleUseToken: null,
            ExpiresAtUtc: null,
            ErrorCode: "REAUTH_REQUIRED",
            ErrorMessage: string.IsNullOrWhiteSpace(detail) ? "需重新登录后继续" : $"需重新登录后继续：{detail}",
            ReauthRequired: true);

    public static TokenExchangeResult Denied(string errorCode, string errorMessage) =>
        new(
            Succeeded: false,
            SingleUseToken: null,
            ExpiresAtUtc: null,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            ReauthRequired: false);
}

public interface ITokenExchangeClient
{
    Task<TokenExchangeResult> ExchangeAsync(
        TokenExchangeRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Ambient per-call single-use delegated token carrier so enterprise tool providers receive
/// strictly the freshly exchanged single-use token without storing it in session state (R-8 §2).
/// </summary>
public static class DelegatedToolTokenScope
{
    private static readonly AsyncLocal<string?> CurrentToken = new();

    public static string? Current => CurrentToken.Value;

    public static IDisposable Enter(string singleUseToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(singleUseToken);
        var prior = CurrentToken.Value;
        CurrentToken.Value = singleUseToken;
        return new ScopeGuard(prior);
    }

    private sealed class ScopeGuard(string? prior) : IDisposable
    {
        public void Dispose() => CurrentToken.Value = prior;
    }
}
