using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Auth;

// D-88, R-1, R-8, R-10. Zero-dependency RFC 7519 HS256 JWT & Host-signed short-lived ticket signer/verifier
// using constant-time HMAC-SHA256 verification and strict plane/issuer/audience/expiry checks.

public sealed record DataPlaneTokenClaims(
    string TenantId,
    string ClientAppId,
    string AccountId,
    long AuthGeneration,
    DateTimeOffset ExpiresAtUtc);

public sealed record AdminPlaneTokenClaims(
    WorkerAdminKind AdminKind,
    string AdminId,
    string TenantId,
    DateTimeOffset ExpiresAtUtc);

public sealed record TokenValidationOutcome<T>(
    bool IsValid,
    T? Claims,
    string? ErrorCode,
    string? ErrorMessage,
    string? ObservedTokenPlane = null);

public sealed class JwtTokenService(WorkerAuthOptions options, TimeProvider? timeProvider = null)
{
    private const string DataPlaneType = "data";
    private const string AdminPlaneType = "admin";
    private static readonly byte[] HeaderBytes = CoreDigest.Utf8.GetBytes("""{"alg":"HS256","typ":"JWT"}""");
    private static readonly string EncodedHeader = Base64UrlEncode(HeaderBytes);

    private readonly WorkerAuthOptions options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public string IssueDataPlaneToken(
        string tenantId,
        string clientAppId,
        string accountId,
        long authGeneration,
        TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(tenantId)) throw new ArgumentException("tenantId required.", nameof(tenantId));
        if (string.IsNullOrWhiteSpace(clientAppId)) throw new ArgumentException("clientAppId required.", nameof(clientAppId));
        if (string.IsNullOrWhiteSpace(accountId)) throw new ArgumentException("accountId required.", nameof(accountId));
        if (authGeneration < 0) throw new ArgumentOutOfRangeException(nameof(authGeneration));

        var now = clock.GetUtcNow();
        var exp = now.Add(lifetime);
        var payload = new Dictionary<string, object>
        {
            ["iss"] = options.Issuer,
            ["aud"] = options.DataPlaneAudience,
            ["typ"] = DataPlaneType,
            ["tid"] = tenantId,
            ["cid"] = clientAppId,
            ["sub"] = accountId,
            ["gen"] = authGeneration,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = exp.ToUnixTimeSeconds()
        };

        return Sign(payload);
    }

    public string IssueAdminPlaneToken(
        WorkerAdminKind adminKind,
        string adminId,
        string? tenantId,
        TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(adminId)) throw new ArgumentException("adminId required.", nameof(adminId));
        if (adminKind == WorkerAdminKind.TenantAdmin && string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException("TenantId is mandatory for tenant_admin tokens (R-1).", nameof(tenantId));
        if (lifetime <= TimeSpan.Zero || lifetime > options.MaxAdminTokenLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime), $"Admin token lifetime must be within (0, {options.MaxAdminTokenLifetime}] (R-1, R-10).");

        var now = clock.GetUtcNow();
        var exp = now.Add(lifetime);
        var payload = new Dictionary<string, object>
        {
            ["iss"] = options.Issuer,
            ["aud"] = options.AdminPlaneAudience,
            ["typ"] = AdminPlaneType,
            ["role"] = adminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ["tid"] = tenantId ?? string.Empty,
            ["sub"] = adminId,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = exp.ToUnixTimeSeconds()
        };

        return Sign(payload);
    }

    public TokenValidationOutcome<DataPlaneTokenClaims> ValidateDataPlaneToken(string token)
    {
        if (!TryVerifySignatureAndParse(token, out var root, out var errCode, out var errMsg))
            return new(false, null, errCode, errMsg);

        var plane = TryGetString(root, "typ");
        if (!string.Equals(plane, DataPlaneType, StringComparison.Ordinal))
        {
            var code = string.Equals(plane, AdminPlaneType, StringComparison.Ordinal)
                ? "ADMIN_TOKEN_ON_DATA_PLANE"
                : "INVALID_TOKEN_PLANE";
            return new(false, null, code, "管理面令牌不得访问数据面接口（R-1、R-10）。", plane);
        }

        if (!ValidateStandardClaims(root, options.DataPlaneAudience, out var expUtc, out errCode, out errMsg))
            return new(false, null, errCode, errMsg, plane);

        var tid = TryGetString(root, "tid");
        var cid = TryGetString(root, "cid");
        var sub = TryGetString(root, "sub");
        if (string.IsNullOrWhiteSpace(tid) || string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(sub) ||
            !TryGetInt64(root, "gen", out var gen) || gen < 0)
        {
            return new(false, null, "INVALID_TOKEN_CLAIMS", "数据面令牌缺少必填主体声明。", plane);
        }

        return new(true, new DataPlaneTokenClaims(tid, cid, sub, gen, expUtc), null, null, plane);
    }

    public TokenValidationOutcome<AdminPlaneTokenClaims> ValidateAdminPlaneToken(string token)
    {
        if (!TryVerifySignatureAndParse(token, out var root, out var errCode, out var errMsg))
            return new(false, null, errCode, errMsg);

        var plane = TryGetString(root, "typ");
        if (!string.Equals(plane, AdminPlaneType, StringComparison.Ordinal))
        {
            var code = string.Equals(plane, DataPlaneType, StringComparison.Ordinal)
                ? "DATA_TOKEN_ON_ADMIN_PLANE"
                : "INVALID_TOKEN_PLANE";
            return new(false, null, code, "普通账户数据面令牌禁止访问管理面接口（R-1、R-10）。", plane);
        }

        if (!ValidateStandardClaims(root, options.AdminPlaneAudience, out var expUtc, out errCode, out errMsg))
            return new(false, null, errCode, errMsg, plane);

        // R-1 / R-10: reject admin tokens whose declared lifetime exceeds the cap, even if correctly signed.
        var issuedAtUtc = TryGetInt64(root, "iat", out var iatUnix)
            ? DateTimeOffset.FromUnixTimeSeconds(iatUnix)
            : (DateTimeOffset?)null;
        if (issuedAtUtc is null || expUtc - issuedAtUtc.Value > options.MaxAdminTokenLifetime)
            return new(false, null, "ADMIN_TOKEN_LIFETIME_EXCEEDED", "管理面令牌缺少签发时间或有效期超过上限（R-1、R-10）。", plane);

        var role = TryGetString(root, "role");
        var sub = TryGetString(root, "sub");
        var tid = TryGetString(root, "tid") ?? string.Empty;

        WorkerAdminKind kind;
        if (string.Equals(role, "tenant_admin", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(tid))
                return new(false, null, "INVALID_TOKEN_CLAIMS", "租户管理员令牌缺少不可伪造的 tid 声明（R-1）。", plane);
            kind = WorkerAdminKind.TenantAdmin;
        }
        else if (string.Equals(role, "platform_ops", StringComparison.Ordinal))
        {
            kind = WorkerAdminKind.PlatformOps;
        }
        else
        {
            return new(false, null, "INVALID_ADMIN_ROLE", "未知管理面角色。", plane);
        }

        if (string.IsNullOrWhiteSpace(sub))
            return new(false, null, "INVALID_TOKEN_CLAIMS", "管理面令牌缺少主体标识 sub。", plane);

        return new(true, new AdminPlaneTokenClaims(kind, sub, tid, expUtc), null, null, plane);
    }

    private string Sign(Dictionary<string, object> payload)
    {
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload, CoreDigest.Json);
        var encodedPayload = Base64UrlEncode(payloadJson);
        var signingInput = $"{EncodedHeader}.{encodedPayload}";
        var sig = HMACSHA256.HashData(options.SigningKeyBytes, Encoding.ASCII.GetBytes(signingInput));
        return $"{signingInput}.{Base64UrlEncode(sig)}";
    }

    private bool TryVerifySignatureAndParse(
        string token,
        out JsonElement root,
        out string errorCode,
        out string errorMessage)
    {
        root = default;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(token))
        {
            errorCode = "MISSING_TOKEN";
            errorMessage = "缺少认证令牌。";
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
        {
            errorCode = "MALFORMED_TOKEN";
            errorMessage = "认证令牌格式无效。";
            return false;
        }

        if (!TryBase64UrlDecode(parts[0], out var headerBytes) ||
            !TryBase64UrlDecode(parts[1], out var payloadBytes) ||
            !TryBase64UrlDecode(parts[2], out var actualSig))
        {
            errorCode = "MALFORMED_TOKEN";
            errorMessage = "认证令牌编码无效。";
            return false;
        }

        var signingInput = $"{parts[0]}.{parts[1]}";
        var expectedSig = HMACSHA256.HashData(options.SigningKeyBytes, Encoding.ASCII.GetBytes(signingInput));
        if (actualSig.Length != expectedSig.Length ||
            !CryptographicOperations.FixedTimeEquals(actualSig, expectedSig))
        {
            errorCode = "INVALID_SIGNATURE";
            errorMessage = "认证令牌签名校验失败。";
            return false;
        }

        try
        {
            using var headerDoc = JsonDocument.Parse(headerBytes);
            var alg = TryGetString(headerDoc.RootElement, "alg");
            if (!string.Equals(alg, "HS256", StringComparison.Ordinal))
            {
                errorCode = "UNSUPPORTED_ALG";
                errorMessage = "不支持的令牌签名算法。";
                return false;
            }

            using var payloadDoc = JsonDocument.Parse(payloadBytes);
            if (payloadDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errorCode = "MALFORMED_TOKEN";
                errorMessage = "令牌载荷必须是 JSON 对象。";
                return false;
            }

            root = payloadDoc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            errorCode = "MALFORMED_TOKEN";
            errorMessage = "令牌 JSON 解析失败。";
            return false;
        }
    }

    private bool ValidateStandardClaims(
        JsonElement root,
        string expectedAudience,
        out DateTimeOffset expUtc,
        out string errorCode,
        out string errorMessage)
    {
        expUtc = default;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        var iss = TryGetString(root, "iss");
        if (!string.Equals(iss, options.Issuer, StringComparison.Ordinal))
        {
            errorCode = "INVALID_ISSUER";
            errorMessage = "令牌签发者不匹配。";
            return false;
        }

        var aud = TryGetString(root, "aud");
        if (!string.Equals(aud, expectedAudience, StringComparison.Ordinal))
        {
            errorCode = "INVALID_AUDIENCE";
            errorMessage = "令牌目标受众不匹配。";
            return false;
        }

        if (!TryGetInt64(root, "exp", out var expUnix))
        {
            errorCode = "MISSING_EXP";
            errorMessage = "令牌缺少过期时间 exp。";
            return false;
        }

        var now = clock.GetUtcNow();
        expUtc = DateTimeOffset.FromUnixTimeSeconds(expUnix);
        if (now > expUtc.Add(options.ClockSkew))
        {
            errorCode = "TOKEN_EXPIRED";
            errorMessage = "认证令牌已过期。";
            return false;
        }

        if (TryGetInt64(root, "nbf", out var nbfUnix))
        {
            var nbfUtc = DateTimeOffset.FromUnixTimeSeconds(nbfUnix);
            if (now < nbfUtc.Subtract(options.ClockSkew))
            {
                errorCode = "TOKEN_NOT_YET_VALID";
                errorMessage = "认证令牌尚未生效。";
                return false;
            }
        }

        return true;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryGetInt64(JsonElement obj, string name, out long value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        try
        {
            var padded = input.Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod == 2) padded += "==";
            else if (mod == 3) padded += "=";
            else if (mod != 0) return false;

            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
