using System.Text.Json;

namespace Longe.Credentials;

/// <summary>
/// 可 JSON round-trip 的持久 credential record 判别联合。<c>api-key</c> 携带可选直接
/// key 与/或 environment mapping；<c>grant</c> 携带由 owning adapter 解释与刷新的
/// opaque JSON payload。record 值绝不进入日志、SessionEvent、descriptor 或 snapshot。
/// </summary>
public abstract class CredentialRecord
{
    private CredentialRecord()
    {
    }

    /// <summary>Gets the discriminating wire tag.</summary>
    public abstract string Kind { get; }

    /// <summary>直接持有的 API key record；key 值只存在于 managed 文档。</summary>
    public sealed class ApiKey : CredentialRecord
    {
        /// <summary>创建一个 api-key record；直接 key 与 environment mapping 至少提供一个。</summary>
        public ApiKey(string? key, string? environmentName)
        {
            if (key is null && environmentName is null)
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "an api-key record requires a direct key or an environment mapping");
            }

            if (key is { Length: 0 })
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "an api-key record cannot carry an empty key");
            }

            if (environmentName is not null && !IsPosixName(environmentName))
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "an api-key environment mapping must be a POSIX environment variable name");
            }

            Key = key;
            EnvironmentName = environmentName;
        }

        /// <summary>Gets the direct key, when stored locally.</summary>
        public string? Key { get; }

        /// <summary>Gets the mapped POSIX environment variable name, when the key lives in the environment.</summary>
        public string? EnvironmentName { get; }

        /// <inheritdoc />
        public override string Kind => "api-key";
    }

    /// <summary>由 owning adapter 拥有的 opaque JSON grant payload。</summary>
    public sealed class Grant : CredentialRecord
    {
        /// <summary>创建一个 grant record；payload 必须是 JSON object 并被深拷贝分离。</summary>
        public Grant(JsonElement payload)
        {
            if (payload.ValueKind != JsonValueKind.Object)
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "a grant payload must be a JSON object");
            }

            Payload = payload.Clone();
        }

        /// <summary>创建一个 grant record；先验证文本可解析为 JSON object。</summary>
        public Grant(string payloadJson)
        {
            ArgumentException.ThrowIfNullOrEmpty(payloadJson);
            JsonElement payload;
            try
            {
                payload = JsonDocument.Parse(payloadJson).RootElement;
            }
            catch (JsonException ex)
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "a grant payload must be valid JSON", ex);
            }

            if (payload.ValueKind != JsonValueKind.Object)
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    "a grant payload must be a JSON object");
            }

            Payload = payload.Clone();
        }

        /// <summary>Gets the detached opaque payload.</summary>
        public JsonElement Payload { get; }

        /// <inheritdoc />
        public override string Kind => "grant";
    }

    internal static bool IsPosixName(string value)
        => value.Length > 0
            && (char.IsAsciiLetter(value[0]) || value[0] == '_')
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
