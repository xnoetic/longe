using System.Text.Json;

namespace Longe.Credentials;

/// <summary>持久 credential record 的稳定失败码补充。</summary>
public static class CredentialRecordErrorCodes
{
    /// <summary>record 的 key、载荷或 shape 不合法。</summary>
    public const string BadRecord = "CREDENTIALS_BAD_RECORD";

    /// <summary>managed 文档本身损坏或版本不受支持。</summary>
    public const string BadDocument = "CREDENTIALS_BAD_DOCUMENT";

    /// <summary>另一个 writer 持有排他区间。</summary>
    public const string Conflict = "CREDENTIALS_CONFLICT";
}

/// <summary>
/// 持久 credential record 的地址：格式 <c>&lt;registered-owner&gt;/&lt;owner-id&gt;</c>。
/// 两个 segment 都是稳定的小写连字符标识；owner 是拥有 payload 的插件注册名。
/// </summary>
public sealed class CredentialKey
{
    /// <summary>创建一个 record key。</summary>
    public CredentialKey(string owner, string ownerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ArgumentException.ThrowIfNullOrEmpty(ownerId);
        if (!IsSegment(owner) || !IsSegment(ownerId))
        {
            throw new CredentialException(
                CredentialRecordErrorCodes.BadRecord,
                $"malformed credential key \"{owner}/{ownerId}\"");
        }

        Owner = owner;
        OwnerId = ownerId;
    }

    /// <summary>解析 <c>owner/owner-id</c> 形式的 key。</summary>
    public static CredentialKey Parse(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || value.IndexOf('/', slash + 1) >= 0)
        {
            throw new CredentialException(
                CredentialRecordErrorCodes.BadRecord,
                $"malformed credential key \"{value}\"");
        }

        return new CredentialKey(value[..slash], value[(slash + 1)..]);
    }

    /// <summary>Gets the owning plugin's registered name.</summary>
    public string Owner { get; }

    /// <summary>Gets the owner-scoped identifier.</summary>
    public string OwnerId { get; }

    /// <summary>Gets the full <c>owner/owner-id</c> address.</summary>
    public string Full => $"{Owner}/{OwnerId}";

    /// <inheritdoc />
    public override string ToString() => $"credential-record:{Full}";

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is CredentialKey other
            && string.Equals(Owner, other.Owner, StringComparison.Ordinal)
            && string.Equals(OwnerId, other.OwnerId, StringComparison.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
        => StringComparer.Ordinal.GetHashCode(Full);

    // 上游 KEY_SEGMENT_PATTERN = ^[a-z][a-z0-9-]*$：首字符必须小写字母，尾随与连续
    // '-' 合法——解析同一 store 必须与上游双向一致，否则一端写出的 key 在另一端整文档拒绝。
    private static bool IsSegment(string value)
        => value.Length > 0
            && char.IsAsciiLetterLower(value[0])
            && value.All(c => char.IsAsciiLetterOrDigit(c) && !char.IsAsciiLetterUpper(c) || c == '-');
}
