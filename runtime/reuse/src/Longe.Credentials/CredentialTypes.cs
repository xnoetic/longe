using System.Text.Json.Nodes;
using Longe.Core;
namespace Longe.Credentials;

/// <summary>Stable credential failure codes.</summary>
public static class CredentialErrorCodes
{
    /// <summary>An underlying storage I/O failure.</summary>
    public const string Io = "CREDENTIALS_IO";

    /// <summary>A credential reference or identifier is malformed.</summary>
    public const string BadRef = "CREDENTIALS_BAD_REF";

    /// <summary>受管凭据库已密封，当前没有可开封它的账户配置钥；不回退到环境变量层。</summary>
    public const string Locked = "CREDENTIALS_LOCKED";

    /// <summary>明文与密封文件同时存在（迁移被中断）；读写拒绝，需重新执行加密或解密收尾。</summary>
    public const string SealPending = "CREDENTIALS_SEAL_PENDING";
}

/// <summary>Structured credential failure.</summary>
public sealed class CredentialException : Exception, IRemoteMarkedFailure
{
    /// <summary>Creates a structured failure.</summary>
    public CredentialException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>Gets the stable failure code.</summary>
    public string Code { get; }

    /// <summary>Remote wire 码（#137）：域前缀 + kebab 化的稳定码。</summary>
    string IRemoteMarkedFailure.RemoteCode => $"credential/{RemoteFailures.Kebab(Code)}";

    /// <summary>按码收窄的 Remote details。</summary>
    JsonObject? IRemoteMarkedFailure.RemoteDetails => null;
}

/// <summary>
/// A serializable reference to a secret. Configurations and logs only ever hold
/// this reference — never the resolved value.
/// </summary>
public sealed class CredentialRef
{
    /// <summary>Creates a reference. <paramref name="envName"/> overrides the canonical environment name.</param>
    public CredentialRef(string id, string? envName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (!id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '/' or '.'))
        {
            throw new CredentialException(
                CredentialErrorCodes.BadRef, $"malformed credential id \"{id}\"");
        }

        if (envName is not null && !IsPosixEnvironmentName(envName))
        {
            throw new CredentialException(
                CredentialErrorCodes.BadRef,
                $"environment name \"{envName}\" is not a POSIX environment-variable identifier");
        }

        if (!IsPosixEnvironmentName(id.ToUpperInvariant().Replace('/', '_').Replace('.', '_').Replace('-', '_')))
        {
            throw new CredentialException(
                CredentialErrorCodes.BadRef,
                $"credential id \"{id}\" has no POSIX environment-variable spelling");
        }

        Id = id;
        EnvName = envName;
    }

    /// <summary>Gets the stable credential identifier (for example <c>deepseek/api-key</c>).</summary>
    public string Id { get; }

    /// <summary>Gets the explicit environment variable name, when pinned.</summary>
    public string? EnvName { get; }

    /// <summary>Gets the environment variable consulted first: the pinned name or the canonical one.</summary>
    public string EffectiveEnvName =>
        EnvName ?? Id.ToUpperInvariant().Replace('/', '_').Replace('.', '_').Replace('-', '_');

    /// <inheritdoc />
    public override string ToString() => $"credential:{Id}";

    private static bool IsPosixEnvironmentName(string value)
        => value.Length > 0
            && (char.IsAsciiLetter(value[0]) || value[0] == '_')
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}

/// <summary>Which layered source currently provides a credential.</summary>
public enum CredentialSource
{
    /// <summary>No source provides the credential.</summary>
    Absent,

    /// <summary>A process environment variable.</summary>
    Environment,

    /// <summary>The provider-managed file (the only writable source).</summary>
    ManagedFile,

    /// <summary>The project <c>.env</c> file.</summary>
    ProjectEnvFile,

    /// <summary>The user <c>.env</c> file under the Harness home.</summary>
    UserEnvFile,
}

/// <summary>A resolved secret. The value never appears in logs or events.</summary>
public sealed class CredentialResolution
{
    /// <summary>Creates a resolution.</summary>
    public CredentialResolution(CredentialSource source, string? value)
    {
        if (source == CredentialSource.Absent && value is not null)
        {
            throw new ArgumentException("an absent credential cannot carry a value", nameof(value));
        }

        Source = source;
        Value = value;
    }

    /// <summary>Gets the providing source.</summary>
    public CredentialSource Source { get; }

    /// <summary>Gets the secret value, or null when absent.</summary>
    public string? Value { get; }
}

/// <summary>A secret-free description of a credential reference.</summary>
public sealed class CredentialDescription
{
    /// <summary>Creates a description.</summary>
    public CredentialDescription(CredentialRef reference, CredentialSource source)
    {
        Reference = reference ?? throw new ArgumentNullException(nameof(reference));
        Source = source;
    }

    /// <summary>Gets the described reference.</summary>
    public CredentialRef Reference { get; }

    /// <summary>Gets the providing source, or <see cref="CredentialSource.Absent"/>.</summary>
    public CredentialSource Source { get; }

    /// <summary>Gets whether any source currently provides a value.</summary>
    public bool Found => Source != CredentialSource.Absent;

    /// <summary>
    /// Provider-generated masked preview of a stored value (dsh #7795); never the full value.
    /// Only the managed file layer produces one.
    /// </summary>
    public string? Masked { get; init; }

    /// <summary>
    /// 上游 <c>maskCredential</c>：保留 provider 前缀（到第一个 <c>-</c> 或 <c>_</c> 为止）与前 5、后 4 个码位，
    /// 只有至少 8 个码位被隐藏时才这样做，否则全部遮住；长度按码位保持不变。
    /// </summary>
    /// <param name="value">已存储的凭据。</param>
    /// <returns>同长度的遮罩预览，不含完整凭据。</returns>
    public static string Mask(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var chars = new List<string>();
        for (var index = 0; index < value.Length;)
        {
            var rune = System.Text.Rune.GetRuneAt(value, index);
            chars.Add(rune.ToString());
            index += rune.Utf16SequenceLength;
        }

        var providerEnd = chars.FindIndex(c => c is "-" or "_") + 1;
        var hidden = chars.Count - providerEnd - 5 - 4;
        if (hidden < 8) return new string('•', chars.Count);
        return string.Concat(chars.Take(providerEnd + 5)) + new string('•', hidden) + string.Concat(chars.Skip(chars.Count - 4));
    }
}
