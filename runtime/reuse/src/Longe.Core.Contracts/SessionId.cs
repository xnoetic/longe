namespace Longe.Core;

/// <summary>以原始、非空 UTF-16 字符串标识会话；比较不归一大小写或空白。</summary>
public readonly record struct SessionId
{
    /// <summary>保存原始标识，拒绝 null 与空字符串。</summary>
    /// <param name="value">任意非空 UTF-16 字符串。</param>
    public SessionId(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        Value = value;
    }

    /// <summary>未经转换的原始标识；default(SessionId) 不构成合法会话身份。</summary>
    public string Value { get; }

    /// <summary>Creates a new time-ordered session identifier.</summary>
    /// <returns>A new version 7 identifier.</returns>
    public static SessionId Create() => new(Guid.CreateVersion7().ToString());

    /// <summary>Parses and validates a session identifier.</summary>
    /// <param name="value">任意非空原始标识。</param>
    /// <returns>保留全部原始 code unit 的标识。</returns>
    public static SessionId Parse(string value) => new(value);

    /// <summary>返回原始标识；不执行格式或大小写转换。</summary>
    public override string ToString() => Value ?? string.Empty;
}
